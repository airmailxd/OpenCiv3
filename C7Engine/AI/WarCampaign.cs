using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using C7Engine.AI.Advanced;
using C7Engine.AI.UnitAI;
using C7Engine.Pathing;
using C7GameData;
using C7GameData.Save;
using Serilog;

namespace C7Engine.AI {
	// An AI heuristic for taking cities: rather than sending every attacker
	// at the enemy on its own (see CombatAI), which spends them one at a
	// time against fortified defenders, the AI picks one enemy city, gathers
	// enough attackers (and siege engines, and a defender to cover them) in
	// its own city nearest to it, marches them there together, bombards, and
	// attacks with the best odds until the city falls. Then it garrisons the
	// city and goes on to the next.
	//
	// The stack attacks a city only when, all together, its attackers can
	// expect to wear down every defender (with a margin); short of that it
	// waits a turn or two for those catching up and then falls back together
	// to one of our cities, where the hurt heal before it sets out again
	// with more. An army, if we have one, leads the attack. In AI trials
	// this, with hurt units healing (see RestAI) and the same rule for lone
	// attackers (see CombatAI), made civs about as strong on Continents and
	// stronger on Pangaea (about 4 more cities each in 200 turns).
	//
	// It runs campaigns in the wars the AI is in, and also starts them in
	// peacetime when Civ3's own war plotting picks a target (see
	// StockWarPlotting), declaring war only once the attackers are gathered
	// (WarPriority no longer declares wars itself).
	// In AI trials (AiTrialTest), civs playing this way took about 3 more
	// cities each in 200 turns.
	public static class WarCampaign {
		private static readonly ILogger log = Log.ForContext(typeof(WarCampaign));

		// Not in Kings & Nomads, whose horde takes cities its own way (see
		// KingsAndNomadsAI): the two would fight over the same units.
		public static bool Enabled(Player player) {
			return !player.isHuman && !player.IsIndependent && !KingsAndNomadsAI.IsActive(EngineStorage.gameData) && !Civ3War.On(player)
				&& !Conquest.On(player);
		}

		private enum Phase {
			Gather,
			March,
			Siege,
			// Too weak to take the target: the stack goes back to a city of
			// ours together, to heal and wait for more attackers.
			Retreat,
		}

		private sealed class Campaign {
			public Player enemy;
			public City target;
			public Phase phase;
			public int phaseStartTurn;
			// Where the gathered units stand together, once they set out.
			public Tile stackTile;
			public readonly List<MapUnit> units = new();
			// How many times an assault on the target failed.
			public int failures;
			// What we last saw of the target's defenders: their hit points,
			// and the hits one of our attackers can expect to deal them, or
			// -1 if we haven't seen them.
			public double knownDefenderHitPoints = -1;
			public double knownHitsEach;
			// Turns in a row the stack has sat outside the target without the
			// force to take it.
			public int shortTurns;
			// The city the stack is falling back to.
			public Tile retreatTo;
			// Whether giving the campaign up should hold off the next one
			// (see CooldownTurns): not when it ended because it won, or to
			// meet a more pressing danger.
			public bool cooldown = true;
			// Whether this is an early rush (see EarlyRush): a small stack
			// at a weakly held city while the civ is still expanding.
			public bool rush;
			// Whether this rush is an archer rush (see ArcherRush): a
			// rush that also goes on to the rival's next near city.
			public bool archer;
			// Whether it is the phase-plan script's war (see PhasePlan): an
			// archer rush of the script's size, on any known city of the
			// target on our landmass.
			public bool script;
			// Whether it is on the prey the plan named once land ran out
			// (see PreyWar).
			public bool prey;
			// Whether it is a horde (see HordeWar), and whether the horde has
			// set out once (after which it presses on with fewer).
			public bool horde;
			public bool massed;
			// The turn the horde last took (or razed) a city of theirs.
			public int lastCaptureTurn = -1;
			// The units left to hold the prey's cities we took against a
			// flip back, which the campaign doesn't take back (not saved).
			public readonly HashSet<MapUnit> holding = new();
		}

		// HEURISTIC: how many failed attempts on a target (assaults that
		// ran out of attackers, marches that stalled, falling back for want
		// of force) end the campaign. In AI trials, allowing a third did no
		// better.
		private const int MaxFailures = 2;

		private static readonly ConditionalWeakTable<Player, Campaign> campaigns = new();

		// The units ordered to attack during this player's turn. A move the
		// engine turns down changes nothing, so each unit attacks at most
		// once a turn, or a refused order would be repeated forever.
		private static readonly HashSet<MapUnit> triedToAttack = new();
		private static readonly ConditionalWeakTable<Player, StrongBox<int>> nextCampaignTurn = new();

		// HEURISTIC: how many turns to wait after giving up a campaign before
		// starting another in a war we are in. It doesn't hold off plotting
		// a new war (see MaybeStartCampaign).
		private const int CooldownTurns = 20;
		// HEURISTIC: how long to wait for the attackers to gather.
		private const int MaxGatherTurns = 25;
		// The conquest script's army: when it may go with four fifths, and
		// when it gives up. HEURISTIC (UNVERIFIED).
		private const int ConquestGoAfterTurns = 20;
		private const int ConquestMaxGatherTurns = 80;
		// HEURISTIC: under Rising Tide, the turns a civ fighting for the
		// heart waits for its attackers before going with most of them.
		private const int HeartGatherTurns = 3;
		// HEURISTIC: how long to sit outside a city without taking it.
		private const int MaxSiegeTurns = 12;
		// HEURISTIC: in an all-out assault, the attacks not worth making.
		private const double MinAssaultOdds = 0.05;
		// HEURISTIC: in an all-out attack on enemies in the stack's way on
		// the march, likewise.
		private const double MinMarchOdds = 0.2;
		// HEURISTIC: how long the march may take.
		private const int MaxMarchTurns = 15;

		// A unit taking part in a campaign. The campaign moves it, so the
		// ordinary unit AI leaves it alone (see PlayerAI.DoUnitActions).
		public sealed class MemberAI : C7GameData.UnitAI {
			C7GameData.UnitAI.MoveResult C7GameData.UnitAI.PlayTurnImpl(Player player, MapUnit unit) {
				return C7GameData.UnitAI.Result.Done;
			}

			public string SummarizePlan() {
				return "WarCampaign member";
			}

			public void UpdateOnDeath() { }
		}

		private static int Turn => EngineStorage.gameData?.turn ?? 0;

		internal static bool IsAttacker(MapUnit u) {
			return u.IsLandUnit() && !u.IsArmy() && !u.IsLeader() && !u.IsNuclearWeapon() && u.CanAttack()
				&& u.unitType.attack > u.unitType.defense && !u.unitType.isSettler && !u.unitType.isWorker;
		}

		// An army with members to fight with.
		private static bool IsFightingArmy(MapUnit u) {
			return u.IsArmy() && u.IsLandUnit() && u.PassengerCount() > 0;
		}

		// A unit of the stack that attacks: an attacker or an army.
		private static bool IsFighter(MapUnit u) {
			return IsAttacker(u) || IsFightingArmy(u);
		}

		// The unit's hit points as a share of what it has when healthy (for
		// an army, its members').
		private static double Health(MapUnit u) {
			int max = u.CompositeMaxHitPoints();
			return max > 0 ? (double)u.CompositeHitPoints() / max : 0;
		}

		internal static bool IsBombarder(MapUnit u) {
			return u.IsLandUnit() && !u.IsArmy() && !u.IsNuclearWeapon() && u.unitType.bombard > 0 && u.unitType.attack == 0;
		}

		private static bool IsEscort(MapUnit u) {
			return u.IsLandUnit() && !u.IsArmy() && !u.IsLeader() && u.CanDefendOnLand()
				&& u.unitType.defense > u.unitType.attack && !u.unitType.isSettler && !u.unitType.isWorker;
		}

		// Whether a city should build more attackers for a campaign.
		public static bool WantsAttackers(Player player) {
			if (!campaigns.TryGetValue(player, out Campaign c)) {
				return false;
			}
			// Total war builds until the stack outweighs the victim's
			// defence, and goes on refilling it.
			if (TotalWar.On(player) && c.target != null && StagingCity(player, c) is City base_) {
				return TotalWar.WantsMoreStack(player, c.units, base_.location) || c.units.Count(IsAttacker) < NeededAttackers(player, c) + Spare(c);
			}
			return c.units.Count(IsAttacker) < NeededAttackers(player, c) + Spare(c);
		}

		// The attackers beyond the number needed that a campaign takes: none
		// for a rush, which is small and quick.
		private static int Spare(Campaign c) {
			return c.rush ? 0 : 2;
		}

		// Whether the player has a horde planned or under way (see HordeWar).
		public static bool HasHordeCampaign(Player player) {
			return campaigns.TryGetValue(player, out Campaign c) && c.horde;
		}

		// Whether the player's horde has massed and set out (see HordeWar).
		public static bool HordeMassed(Player player) {
			return campaigns.TryGetValue(player, out Campaign c) && c.horde && c.massed;
		}

		public static bool HasHordeCampaignAgainst(Player player, Player enemy) {
			return campaigns.TryGetValue(player, out Campaign c) && c.horde && c.enemy == enemy;
		}

		// Whether a horde is short of the defenders it marches with,
		// counting none being built.
		public static bool WantsHordeEscort(Player player) {
			return campaigns.TryGetValue(player, out Campaign c) && c.horde && c.units.Count(IsEscort) < HordeWar.Escorts;
		}

		// Whether the player has an early rush planned or under way.
		public static bool HasRush(Player player) {
			return campaigns.TryGetValue(player, out Campaign c) && c.rush;
		}

		// Whether the player has an archer rush planned or under way.
		public static bool HasArcherRush(Player player) {
			return campaigns.TryGetValue(player, out Campaign c) && c.archer;
		}

		// Whether the player's campaign is the phase-plan script's.
		public static bool HasPhaseCampaign(Player player) {
			return campaigns.TryGetValue(player, out Campaign c) && c.script;
		}

		// Whether the player's campaign is on the plan's prey (see PreyWar).
		public static bool HasPreyCampaign(Player player) {
			return campaigns.TryGetValue(player, out Campaign c) && c.prey;
		}

		// Whether the phase-plan script's campaign has left its gathering
		// city (so the war is on or about to be).
		public static bool PhaseCampaignMarching(Player player) {
			return campaigns.TryGetValue(player, out Campaign c) && c.script && c.phase != Phase.Gather;
		}

		// Whether an archer rush is short of its defender, counting none
		// being built (see ChooseProducible).
		public static bool WantsEscort(Player player) {
			return campaigns.TryGetValue(player, out Campaign c) && c.archer && c.units.Count(IsEscort) < ArcherRush.Escorts;
		}

		// The city an early rush gathers in, or null without one (see
		// ChooseProducible, for its barracks).
		public static City RushStagingCity(Player player) {
			return campaigns.TryGetValue(player, out Campaign c) && c.rush && c.target != null ? StagingCity(player, c) : null;
		}

		// Whether a campaign has fewer than max bombarders, counting those
		// being built.
		public static bool WantsBombarders(Player player, int max) {
			if (!campaigns.TryGetValue(player, out Campaign c)) {
				return false;
			}
			int building = player.cities.Count(city => city.itemBeingProduced is UnitPrototype u && u.bombard > 0 && u.attack == 0);
			return c.units.Count(IsBombarder) + building < max;
		}

		public static bool WantsBombarders(Player player) {
			if (!campaigns.TryGetValue(player, out Campaign c)) {
				return false;
			}
			int building = player.cities.Count(city => city.itemBeingProduced is UnitPrototype u && u.bombard > 0 && u.attack == 0);
			return c.units.Count(IsBombarder) + building < 2;
		}

		// The city a campaign gathers its units in, or null without a
		// campaign: units bought near it join the campaign soonest (see
		// DevelopmentAI.HurryProduction).
		public static City CampaignStagingCity(Player player) {
			if (Conquest.On(player)) {
				return Conquest.StagingCity(player);
			}
			return campaigns.TryGetValue(player, out Campaign c) && c.target != null ? StagingCity(player, c) : null;
		}

		// The enemy and city a campaign is after, and the city it gathers
		// in, for working out the way there (see RightOfPassageAI). False
		// without a campaign.
		internal static bool TryGetCampaign(Player player, out Player enemy, out City target, out City staging, out List<MapUnit> units) {
			enemy = null;
			target = null;
			staging = null;
			units = null;
			if (!campaigns.TryGetValue(player, out Campaign c) || c.target == null) {
				return false;
			}
			enemy = c.enemy;
			target = c.target;
			staging = StagingCity(player, c);
			units = c.units;
			return staging != null;
		}

		// Whether we have a campaign planned or under way against them, from
		// the first turn of gathering: no trading with them meanwhile.
		public static bool IsPlannedTarget(Player player, Player enemy) {
			return Civ3War.Plots(player, enemy) || Conquest.IsVictim(player, enemy) || (campaigns.TryGetValue(player, out Campaign c) && c.enemy == enemy);
		}

		// Whether we have a campaign planned or under way against anyone.
		public static bool HasCampaign(Player player) {
			return campaigns.TryGetValue(player, out Campaign c) && c.enemy != null;
		}

		public static bool HasCampaignAgainst(Player player, Player enemy) {
			return campaigns.TryGetValue(player, out Campaign c) && c.enemy == enemy && c.phase != Phase.Gather;
		}

		public static async Task PlayTurn(Player player, GameData gameData) {
			if (!Enabled(player) || player.cities.Count == 0) {
				return;
			}
			AIFogOfWar.Refresh(player);
			TotalWar.Update(player, gameData);
			if (campaigns.TryGetValue(player, out Campaign existing) && TotalWar.On(player) && TotalWar.Victim(player) != existing.enemy) {
				// The war it fought to the end is over (or given up).
				EndCampaign(player, existing, false);
			}
			if (!campaigns.TryGetValue(player, out Campaign campaign)) {
				campaign = MaybeStartCampaign(player, gameData);
				if (campaign == null) {
					return;
				}
				campaigns.AddOrUpdate(player, campaign);
			}

			triedToAttack.Clear();
			if (!await PlayCampaign(player, gameData, campaign)) {
				EndCampaign(player, campaign, campaign.cooldown);
			}
		}

		private static void EndCampaign(Player player, Campaign campaign, bool cooldown) {
			log.Information("{Player} ends its campaign against {Enemy}", player, campaign.enemy);
			foreach (MapUnit u in campaign.units) {
				Release(u);
			}
			campaign.units.Clear();
			campaigns.Remove(player);
			if (campaign.horde && cooldown) {
				HordeWar.StartCooldown(player);
			}
			if (campaign.rush) {
				// Won or lost, back to settlers for a good while.
				nextCampaignTurn.AddOrUpdate(player, new StrongBox<int>(Turn + EarlyRush.CooldownTurns));
			} else if (cooldown && !TotalWar.On(player)) {
				StartCooldown(player);
			}
		}

		internal static void StartCooldown(Player player) {
			nextCampaignTurn.AddOrUpdate(player, new StrongBox<int>(Turn + CooldownTurns));
		}

		// The campaign and cooldown as saved (see AiSaveState).
		internal static SaveWarCampaign Save(Player player) {
			if (!campaigns.TryGetValue(player, out Campaign c) || c.enemy == null || c.target == null) {
				return null;
			}
			return new SaveWarCampaign {
				enemy = c.enemy.id,
				target = c.target.id,
				phase = c.phase.ToString(),
				phaseStartTurn = c.phaseStartTurn,
				stackTile = c.stackTile != null ? new TileLocation(c.stackTile) : null,
				units = c.units.Where(u => PlayerAI.IsStillOurs(u, player)).Select(u => u.id).ToList(),
				failures = c.failures,
				knownDefenderHitPoints = c.knownDefenderHitPoints,
				knownHitsEach = c.knownHitsEach,
				shortTurns = c.shortTurns,
				retreatTo = c.retreatTo != null ? new TileLocation(c.retreatTo) : null,
				cooldown = c.cooldown,
				script = c.script,
			};
		}

		internal static int? CooldownUntil(Player player) {
			return nextCampaignTurn.TryGetValue(player, out StrongBox<int> next) ? next.Value : null;
		}

		// Takes up a saved campaign again. Unit AIs aren't saved, so the
		// members are made members again here. A campaign whose enemy or
		// target is gone is dropped: the next turn plans afresh.
		internal static void Restore(Player player, GameData gameData, SaveWarCampaign saved, int? cooldownUntil) {
			campaigns.Remove(player);
			nextCampaignTurn.Remove(player);
			if (cooldownUntil is int until) {
				nextCampaignTurn.AddOrUpdate(player, new StrongBox<int>(until));
			}
			if (saved == null) {
				return;
			}
			Player enemy = saved.enemy == null ? null : gameData.players.Find(p => p.id == saved.enemy);
			City target = saved.target == null ? null : gameData.cities.Find(city => city.id == saved.target);
			if (enemy == null || target == null) {
				return;
			}
			Campaign c = new() {
				enemy = enemy,
				target = target,
				phase = Enum.TryParse(saved.phase, out Phase phase) ? phase : Phase.Gather,
				phaseStartTurn = saved.phaseStartTurn,
				stackTile = TileAt(gameData, saved.stackTile),
				failures = saved.failures,
				knownDefenderHitPoints = saved.knownDefenderHitPoints,
				knownHitsEach = saved.knownHitsEach,
				shortTurns = saved.shortTurns,
				retreatTo = TileAt(gameData, saved.retreatTo),
				cooldown = saved.cooldown,
				script = saved.script,
				rush = saved.script,
				archer = saved.script,
			};
			// Not saved: a campaign not yet at war on the plan's prey is
			// taken to be the prey's.
			c.prey = !c.script && !AtWarWith(player, enemy) && PreyWar.Prey(player, gameData) == enemy;
			// Nor whether it is a horde: with the switch on, it is taken to
			// be one, already massed once at war.
			c.horde = !c.script && HordeWar.On(player);
			c.massed = c.horde && AtWarWith(player, enemy);
			// A stack whose tiles didn't load gathers again.
			if ((c.phase != Phase.Gather && c.stackTile == null) || (c.phase == Phase.Retreat && c.retreatTo == null)) {
				c.phase = Phase.Gather;
			}
			// In the saved order, which decides ties in which unit goes first.
			Dictionary<ID, MapUnit> ours = new();
			foreach (MapUnit u in player.units) {
				ours.TryAdd(u.id, u);
			}
			foreach (ID id in saved.units ?? []) {
				if (ours.TryGetValue(id, out MapUnit u) && !c.units.Contains(u)) {
					u.currentAI = new MemberAI();
					c.units.Add(u);
				}
			}
			campaigns.AddOrUpdate(player, c);
		}

		private static Tile TileAt(GameData gameData, TileLocation? location) {
			if (location is not TileLocation l) {
				return null;
			}
			Tile tile = gameData.map.tileAt(l.X, l.Y);
			return Tile.IsTileValid(tile) ? tile : null;
		}

		private static void Release(MapUnit u) {
			if (u.currentAI is MemberAI) {
				u.currentAI = null;
			}
			u.Wake();
		}

		private static bool AtWarWith(Player player, Player other) {
			return player.playerRelationships.TryGetValue(other.id, out PlayerRelationship r) && r.AtWar();
		}

		// Whether we are at war with them or may declare it.
		internal static bool CanFight(Player player, Player other) {
			return AtWarWith(player, other) || CanDeclareWarOn(player, other);
		}

		internal static bool CanDeclareWarOn(Player player, Player other) {
			return player != other && !other.IsIndependent && !other.defeated
				&& player.playerRelationships.TryGetValue(other.id, out PlayerRelationship relationship) && !relationship.AtWar()
				&& !EngineStorage.gameData.AreInLockedPeace(player, other)
			&& !StockWarPlotting.InPeaceCooldown(EngineStorage.gameData, player, other);
		}

		// Returns false if the campaign should be given up.
		private static async Task<bool> PlayCampaign(Player player, GameData gameData, Campaign c) {
			c.units.RemoveAll(u => !PlayerAI.IsStillOurs(u, player) || u.currentAI is not MemberAI);

			// A stack falling back gets home before the campaign is given up.
			if (c.enemy.defeated) {
				c.cooldown = false;
				return false;
			}
			if (c.failures >= MaxFailures && c.phase != Phase.Retreat) {
				return false;
			}
			bool atWar = AtWarWith(player, c.enemy);

			// A civ planning a war that is attacked by someone else keeps
			// its plan: Civ3's plotting weighs being at war only in the roll
			// to plot (StockWarPlotting.RollsToPlot), and the engine's rule
			// that it dropped the plan to meet the other war is gone
			// (owner's decision, 2026-10-20).
			// Peace was made since the march began.
			if (!atWar && c.phase != Phase.Gather) {
				return false;
			}
			// Before war, only a campaign we may still declare.
			if (!atWar && !CanDeclareWarOn(player, c.enemy)) {
				return false;
			}
			if (c.prey) {
				// Before the war, the plan has turned away from them:
				// dropped, no harm done.
				if (!atWar && !PreyWar.StillPrey(player, gameData, c.enemy)) {
					c.cooldown = false;
					return false;
				}
				// The war goes badly: no more pressing it (the plan turns
				// to defence, see RulePlanner.PlanWar).
				if (atWar && PreyWar.GoingBadly(player, c.enemy)) {
					return false;
				}
			}
			if (c.horde) {
				if (!atWar && !HordeWar.StillVictim(player, c.enemy)) {
					c.cooldown = false;
					return false;
				}
				// The war goes badly, by its losses and length: no more
				// pressing it, unless it has just taken a city. A civ it
				// took nothing from is left alone a while (HordeWar.Bar).
				if (atWar && !HordeWar.JustTookACity(c.lastCaptureTurn, Turn) && HordeWar.GoingBadly(gameData, player, c.enemy)) {
					if (c.lastCaptureTurn < 0) {
						HordeWar.Bar(player, c.enemy);
					}
					return false;
				}
			}

			// The target fell, to us or someone else: garrison it if ours,
			// and go on to the next.
			if (c.target.owner != c.enemy || !gameData.cities.Contains(c.target)) {
				if (c.target.owner == player) {
					Garrison(player, c, c.target);
				}
				City next = c.script ? PickScriptCity(player, c.enemy) : c.archer ? PickArcherTarget(player, c.enemy)
					: c.horde ? HordeWar.PickTarget(player, c.enemy) : c.prey ? PickPreyTarget(player, c.enemy) : PickTarget(player, c.enemy);
				// An archer rush goes on only with attackers left to do it.
				if (c.archer && c.units.Count(u => IsAttacker(u) && Health(u) >= ReadyHealth) < (c.script ? PhasePlan.AttackersToContinue(player, gameData) : ArcherRush.AttackersToContinue)) {
					next = null;
				}
				if (next == null) {
					// Nothing more to take from them within reach: done, not
					// failed.
					c.cooldown = false;
					return false;
				}
				c.target = next;
				c.failures = 0;
				c.knownDefenderHitPoints = -1;
				SetPhase(c, Phase.Gather);
			}

			Recruit(player, c);

			if (c.phase == Phase.Gather) {
				return await Gather(player, gameData, c, atWar);
			}

			// Units not with the stack catch up with it, or, when it falls
			// back, go straight to where it's going.
			Tile meet = c.phase == Phase.Retreat ? c.retreatTo : c.stackTile;
			foreach (MapUnit u in c.units.ToList()) {
				if (u.location != c.stackTile && u.location != meet) {
					await MoveTowards(player, u, meet);
				}
			}

			if (c.phase == Phase.March) {
				await March(player, c);
			}
			if (c.phase == Phase.Siege) {
				await Siege(player, c);
			}
			if (c.phase == Phase.Retreat) {
				await Retreat(player, c);
			}

			// Nothing left to attack with: what's left (the stack's defender,
			// its siege engines) goes home together.
			if (c.phase != Phase.Gather && c.phase != Phase.Retreat
					&& !c.units.Any(u => IsFighter(u) && PlayerAI.IsStillOurs(u, player))) {
				StartRetreat(player, c);
			}
			if (c.failures >= MaxFailures && c.phase != Phase.Retreat) {
				return false;
			}

			// Units with the stack fortify, unless they still can move.
			foreach (MapUnit u in c.units) {
				if (PlayerAI.IsStillOurs(u, player) && u.location == c.stackTile && !u.isFortified) {
					u.Fortify();
				}
			}
			return true;
		}

		private static void SetPhase(Campaign c, Phase phase) {
			c.phase = phase;
			c.phaseStartTurn = Turn;
		}

		// Leaves a defender in a city we took: our escort if there is one,
		// or else an attacker. A war on the plan's prey leaves enough to
		// hold it against a flip back (see HoldAgainstFlip).
		private static void Garrison(Player player, Campaign c, City city) {
			KeepOne(player, c, city);
			if (c.prey || c.horde) {
				HoldAgainstFlip(player, c, city);
			}
		}

		private static void KeepOne(Player player, Campaign c, City city) {
			if (city.location.unitsOnTile.Any(u => u.owner == player && u.CanDefendOnLand() && u.currentAI is not MemberAI)) {
				return;
			}
			MapUnit keeper = c.units.Where(u => u.location == city.location && u.CanDefendOnLand()).OrderByDescending(u => IsEscort(u) ? 1 : 0)
				.ThenByDescending(u => u.unitType.defense).FirstOrDefault();
			if (keeper == null) {
				return;
			}
			c.units.Remove(keeper);
			keeper.currentAI = new DefenderAI(DefenderAI.MakeAiDataForDefendInPlace(keeper, player));
			keeper.Fortify();
			log.Information("{Player} took {City}; {Unit} garrisons it", player, city.name, keeper);

			// A city enemies could strike next turn keeps a second defender
			// if one is there to spare.
			if (AIThreat.Assess(player).EnemyCanReach(city.location)) {
				MapUnit second = c.units.Where(u => u.location == city.location && u.CanDefendOnLand() && !IsFightingArmy(u))
					.OrderByDescending(u => u.unitType.defense).FirstOrDefault();
				if (second != null && c.units.Count(IsFighter) > 1) {
					c.units.Remove(second);
					second.currentAI = new DefenderAI(DefenderAI.MakeAiDataForDefendInPlace(second, player));
					second.Fortify();
				}
			}
		}

		// Units of a war on the plan's prey stay in a city it took until the
		// garrison holds its chance of flipping back to them to
		// PreyWar.MaxHeldFlipChance; if MaxFlipGarrison units wouldn't, it
		// keeps PlannedGarrison (units in a city that flips are lost with
		// it). On the replays, every capture that flipped back had been
		// left with one unit as the stack went on, and flipped 2 to 4
		// turns later. Defenders stay first, then the most hurt, then the
		// weakest attackers; only units that count against a flip (with
		// attack and defence, see CultureFlip.Garrison).
		private static void HoldAgainstFlip(Player player, Campaign c, City city) {
			int want = PreyWar.GarrisonAgainstFlip(EngineStorage.gameData, player, c.enemy, city);
			if (want == int.MaxValue) {
				want = PreyWar.PlannedGarrison;
			}
			// Those already holding it, the defender just left there among
			// them, stay.
			List<MapUnit> holders = city.location.unitsOnTile.Where(u => u.owner == player && u.currentAI is not MemberAI && CountsAgainstFlip(u)).ToList();
			c.holding.UnionWith(holders);
			int have = holders.Count;
			List<MapUnit> spare = c.units.Where(u => u.location == city.location && CountsAgainstFlip(u))
				.OrderByDescending(u => IsEscort(u) ? 1 : 0).ThenBy(Health).ThenBy(u => u.unitType.attack).ThenBy(u => u.id.ToString()).ToList();
			foreach (MapUnit u in spare) {
				if (have >= want) {
					break;
				}
				c.units.Remove(u);
				u.currentAI = new DefenderAI(DefenderAI.MakeAiDataForDefendInPlace(u, player));
				u.Fortify();
				c.holding.Add(u);
				++have;
			}
		}

		private static bool CountsAgainstFlip(MapUnit u) {
			return u.IsLandUnit() && !u.IsArmy() && u.unitType.attack >= 1 && u.unitType.defense >= 1 && u.CanDefendOnLand();
		}

		// Starts a campaign against the enemy we are at war with, or, at
		// peace, against the civ Civ3's war plotting picks.
		private static Campaign MaybeStartCampaign(Player player, GameData gameData) {
			Player enemy = null;
			City target = null;
			float best = float.MinValue;
			// The cooldown after a campaign holds off only the next campaign
			// in a war we are already in, so that its attackers fight on
			// their own for a while (see CombatAI). It no longer holds off
			// plotting a new war (owner's decision, 2026-10-20: "Defer to
			// Civ3's logic on AI war starting").
			bool coolingDown = nextCampaignTurn.TryGetValue(player, out StrongBox<int> next) && Turn < next.Value
				&& !TideAI.FightsForTheHeart(player);
			// Total war fights its victim and nobody else, with no cooldown.
			Player victim = TotalWar.Victim(player);
			bool totalWar = TotalWar.On(player);
			// Switch horde-war: a horde on the best victim on our landmass,
			// at war or not (see HordeWar).
			if (!totalWar && HordeWar.On(player) && !HordeWar.CoolingDown(player)
					&& HordeWar.PickVictim(player, gameData, out City first) is Player hordeVictim) {
				log.Information("{Player} plans a horde against {Enemy}, starting with {City}", player, hordeVictim, first.name);
				Campaign h = new() { enemy = hordeVictim, target = first, horde = true, massed = AtWarWith(player, hordeVictim) };
				SetPhase(h, Phase.Gather);
				return h;
			}
			foreach (Player p in gameData.players) {
				if (totalWar ? p != victim || !AtWarWith(player, p) : coolingDown || p == player || p.IsIndependent || p.defeated || !AtWarWith(player, p)) {
					continue;
				}
				City t = PickTarget(player, p, out float score);
				if (t != null && score > best) {
					best = score;
					enemy = p;
					target = t;
				}
			}

			bool rush = false;
			bool archer = false;
			if (enemy == null && !coolingDown && !totalWar && ArcherRush.On(player)) {
				enemy = PickArcherRushTarget(player, gameData, out target);
				rush = archer = enemy != null;
			}
			if (enemy == null && !coolingDown && !totalWar && EarlyRush.On(player) && EarlyRush.Expanding(player)) {
				enemy = PickRushTarget(player, gameData, out target);
				rush = enemy != null;
			}
			bool script = false;
			if (enemy == null && !coolingDown && !totalWar && PhasePlan.Mustering(player)) {
				enemy = PickScriptTarget(player, gameData, out target);
				rush = archer = script = enemy != null;
			}

			// Switch prey-war: the prey the plan names, without waiting on
			// Civ3's plotting rolls (see PreyWar).
			bool prey = false;
			if (enemy == null && !coolingDown && !totalWar && PreyWar.Prey(player, gameData) is Player named) {
				target = PickPreyTarget(player, named);
				if (target != null) {
					enemy = named;
					prey = true;
				}
			}

			if (enemy == null && totalWar && victim != null && CanDeclareWarOn(player, victim)) {
				// Not at war yet: the stack gathers first, then declares.
				enemy = victim;
				target = PickTarget(player, victim);
			} else if (enemy == null && !totalWar) {
				enemy = PlotWar(player, gameData, out target);
				if (enemy != null && target == null) {
					// No city of theirs our land units can march on (they
					// are overseas, or we know none of their cities). The
					// engine has no seaborne campaigns to wait for, so the
					// war is declared now and fought by whatever the unit AI
					// can do: warships, bombers, units that find a way there.
					player.DeclareWarOn(enemy, gameData.turn);
					log.Information("{Player} declared war on {Enemy}, which it cannot reach by land", player, enemy);
					MsgWarDeclaration.Announce(player, enemy);
					return null;
				}
			}

			if (enemy == null || target == null) {
				return null;
			}
			log.Information("{Player} plans a campaign against {Enemy}, starting with {City}", player, enemy, target.name);
			Campaign c = new() { enemy = enemy, target = target, rush = rush, archer = archer, script = script, prey = prey };
			SetPhase(c, Phase.Gather);
			return c;
		}

		// The civ Civ3's war plotting picks to go to war with this turn, or
		// null, and the city of theirs our land units would march on first,
		// or null if there is none (see StockWarPlotting). These are the
		// rolls to plot a war at all, and then the best target score among
		// the civs not left out. Only Civ3's own gates apply (owner's
		// decision, 2026-10-20). The engine's own are gone: no plotting
		// below 3 cities, none for 20 turns after a campaign, none while at
		// war with a civ within reach by land (Civ3 has its own one in 16
		// roll for being at war), and targets only among civs with a city
		// on our landmass within 14 tiles. In Civ3 a civ with no city on a
		// continent we share is a target too, at half score (see
		// StockWarPlotting.TargetScore).
		//
		// The war is declared once the attackers are gathered, with no check
		// of our strength against theirs: the stock code has none
		// (Flintlock, who read it, CFC thread 703785, page 2: "War is
		// declared only when the attack actually happens"), and its target
		// score favours the stronger civs (compendium 08, section 3.4.1).
		// The 1.3 times the target's strength we used to need turned down
		// 10 of 18 plotted wars on Continents and 22 of 29 on Pangaea in AI
		// trials (8 games of 200 turns, every civ AI).
		internal static Player PlotWar(Player player, GameData gameData, out City target) {
			target = null;
			// Under Rising Tide, a civ shut out of the deep land doesn't
			// wait on the rolls: it goes for the rival holding the deepest
			// city it can march on (see TideAI.FightsForTheHeart).
			if (TideAI.FightsForTheHeart(player)) {
				Player rival = gameData.players.Where(p => CanDeclareWarOn(player, p) && p.cities.Count > 0)
					.OrderByDescending(p => TideAI.DeepestRivalCityWaves(player, p))
					.ThenByDescending(p => StockWarPlotting.TargetScore(gameData, player, p)).FirstOrDefault();
				if (rival != null && TideAI.DeepestRivalCityWaves(player, rival) >= TideAI.DeepestCityWaves(player) + TideAI.HeartWarDepthNeeded(player)) {
					target = PickTarget(player, rival);
					if (target != null) {
						return rival;
					}
				}
			}
			if (!StockWarPlotting.RollsToPlot(gameData, player)) {
				return null;
			}
			Player enemy = null;
			int best = int.MinValue;
			foreach (Player p in gameData.players) {
				if (!CanDeclareWarOn(player, p) || p.cities.Count == 0 || StockWarPlotting.Excluded(gameData, player, p)) {
					continue;
				}
				int score = StockWarPlotting.TargetScore(gameData, player, p);
				// Civ3 picks no victim whose score isn't above 0 (FUN_0043b360).
				if (score > best && (score > 0 || !Civ3War.On(player))) {
					best = score;
					enemy = p;
				}
			}
			if (enemy != null) {
				target = PickTarget(player, enemy);
			}
			return enemy;
		}

		// For an early rush (see EarlyRush), the civ we have the tech on, and
		// its capital or city of size 3 or more nearest and weakest, with
		// no more defenders than we can take with a handful of attackers.
		// Null if there is none.
		private static Player PickRushTarget(Player player, GameData gameData, out City target) {
			target = null;
			Player enemy = null;
			float best = 0;
			foreach (Player p in gameData.players) {
				if (p.isBarbarians || !CanDeclareWarOn(player, p) || p.cities.Count == 0 || !EarlyRush.Outteched(player, p)) {
					continue;
				}
				foreach (City city in p.cities) {
					if (city.residents.Count < EarlyRush.MinTargetSize || !AIFogOfWar.KnowsTile(player, city.location)) {
						continue;
					}
					int distance = player.cities.Where(c => c.location.continent == city.location.continent)
						.Select(c => c.location.DistanceTo(city.location)).DefaultIfEmpty(int.MaxValue).Min();
					if (distance == int.MaxValue) {
						continue;
					}
					int defenders = EstimateDefenders(player, city);
					if (AIFogOfWar.SeesUnitsOn(player, city.location) && defenders > EarlyRush.MaxVisibleDefenders) {
						continue;
					}
					float score = (city.IsCapital() ? EarlyRush.CapitalFactor : 1) * (2 + city.residents.Count) / (1 + defenders) / (1 + distance / 4f);
					if (score > best) {
						best = score;
						enemy = p;
						target = city;
					}
				}
			}
			return enemy;
		}

		// For an archer rush (see ArcherRush), the civ with a city near us
		// that our best attack beats the defence of, and the nearest such
		// city of the civ nearest to us. Null if there is none.
		private static Player PickArcherRushTarget(Player player, GameData gameData, out City target) {
			target = null;
			Player enemy = null;
			int best = int.MaxValue;
			foreach (Player p in gameData.players) {
				if (!ArcherRush.Wants(gameData, player, p) || !CanDeclareWarOn(player, p)) {
					continue;
				}
				City city = PickArcherTarget(player, p);
				int distance = city == null ? int.MaxValue : ArcherRush.DistanceTo(player, city);
				if (distance < best) {
					best = distance;
					enemy = p;
					target = city;
				}
			}
			return enemy;
		}

		// The city of theirs an archer rush takes: the capital if it is
		// within the radius, else the nearest one that is. No city is too
		// small: it is taken or razed (see ArcherRush).
		private static City PickArcherTarget(Player player, Player enemy) {
			return enemy.cities.Where(c => AIFogOfWar.KnowsTile(player, c.location) && ArcherRush.DistanceTo(player, c) <= ArcherRush.Radius)
				.OrderByDescending(c => c.IsCapital()).ThenBy(c => ArcherRush.DistanceTo(player, c)).ThenBy(c => c.id.ToString()).FirstOrDefault();
		}

		// For the phase-plan script (see PhasePlan), the weakest rival we can
		// declare war on with a known city on our landmass, and that city.
		// Null if there is none.
		internal static Player PickScriptTarget(Player player, GameData gameData, out City target) {
			target = null;
			Player enemy = null;
			float weakest = float.MaxValue;
			foreach (Player p in gameData.players) {
				if (p.isBarbarians || !CanDeclareWarOn(player, p) || p.cities.Count == 0
						|| player.strategicPlan?.StanceToward(p.id) == RivalStance.Friend) {
					continue;
				}
				City city = PickScriptCity(player, p);
				float strength = p.CalculateMilitaryStrength();
				if (city != null && strength < weakest) {
					weakest = strength;
					enemy = p;
					target = city;
				}
			}
			return enemy;
		}

		// The city of theirs the script's war takes: the nearest known one
		// on a landmass of ours (no radius, the roads lead there), its
		// capital among equals.
		internal static City PickScriptCity(Player player, Player enemy) {
			return enemy.cities.Where(c => AIFogOfWar.KnowsTile(player, c.location) && ArcherRush.DistanceTo(player, c) != int.MaxValue)
				.OrderBy(c => ArcherRush.DistanceTo(player, c)).ThenByDescending(c => c.IsCapital()).ThenBy(c => c.id.ToString()).FirstOrDefault();
		}

		private static City PickTarget(Player player, Player enemy) {
			return PickTarget(player, enemy, out _);
		}

		// The enemy city most worth taking: big, weakly held and near.
		private static City PickTarget(Player player, Player enemy, out float bestScore) {
			bestScore = float.MinValue;
			City best = null;
			bool heart = TideAI.FightsForTheHeart(player);
			foreach (City city in enemy.cities) {
				if (!AIFogOfWar.KnowsTile(player, city.location)) {
					continue;
				}
				int distance = int.MaxValue;
				foreach (City ours in player.cities) {
					if (ours.location.continent == city.location.continent) {
						distance = Math.Min(distance, ours.location.DistanceTo(city.location));
					}
				}
				// Only a city on a landmass where we have one: our land
				// units march there. There is no cap on the distance
				// (owner's decision, 2026-10-20): the score below favours
				// the near.
				if (distance == int.MaxValue) {
					continue;
				}
				float value = 2 + city.residents.Count;
				float cost = 1 + EstimateDefenders(player, city);
				float score = value / cost / (1 + distance / 4f);
				if (heart) {
					score *= TideAI.HeartCityFactor(player, city);
				}
				if (score > bestScore) {
					bestScore = score;
					best = city;
				}
			}
			return best;
		}

		// For a war on the plan's prey (see PreyWar), the city of theirs most
		// worth taking and keeping: as PickTarget, but its defenders are
		// weighed with the city's defence bonuses (walls, size, hills), and
		// the city with the chance we keep it, given how likely it is to
		// flip back (PreyWar.KeepChance). A city that would flip back too
		// readily even with a full garrison isn't taken at all. Null if
		// none is worth it.
		private static City PickPreyTarget(Player player, Player enemy) {
			GameData gameData = EngineStorage.gameData;
			float bestScore = float.MinValue;
			City best = null;
			foreach (City city in enemy.cities) {
				if (!AIFogOfWar.KnowsTile(player, city.location)) {
					continue;
				}
				int distance = int.MaxValue;
				foreach (City ours in player.cities) {
					if (ours.location.continent == city.location.continent) {
						distance = Math.Min(distance, ours.location.DistanceTo(city.location));
					}
				}
				if (distance == int.MaxValue || !PreyWar.WorthKeeping(gameData, player, city)) {
					continue;
				}
				float value = 2 + city.residents.Count;
				float cost = 1 + EstimateDefenders(player, city) * (float)PreyWar.DefenceFactor(city);
				float score = value / cost / (1 + distance / 4f) * (float)PreyWar.KeepChance(gameData, player, city);
				if (score > bestScore) {
					bestScore = score;
					best = city;
				}
			}
			return best;
		}

		internal static int EstimateDefenders(Player player, City city) {
			if (AIFogOfWar.SeesUnitsOn(player, city.location)) {
				return city.location.unitsOnTile.Count(u => u.CanDefendOnLand());
			}
			return Math.Max(2, 1 + city.residents.Count / 3);
		}

		// The hits an attacker can expect to deal the defender before it
		// dies: it wins each round with some chance, and dies after losing as
		// many rounds as it has hit points. Even a lost fight wears the
		// defender down for the next attacker.
		// An army fights on with each of its members in turn, so it lasts
		// for all their hit points.
		internal static double ExpectedHits(MapUnit attacker, MapUnit defender) {
			TileDirection? from = CombatAI.AttackDirection(attacker, defender);
			double attack = attacker.StrengthVersus(defender, CombatRole.Attack, from);
			double defense = defender.StrengthVersus(attacker, CombatRole.Defense, from);
			if (attack <= 0) {
				return 0;
			}
			if (defense <= 0) {
				return 100;
			}
			double roundOdds = attack / (attack + defense);
			return Math.Max(1, attacker.CompositeHitPoints()) * roundOdds / (1 - roundOdds);
		}

		// The hit points of the enemy units on the tile that can defend it.
		// Units in an army are counted through the army.
		internal static int DefenderHitPoints(Player player, Tile tile) {
			int result = 0;
			foreach (MapUnit u in tile.unitsOnTile) {
				if (!u.IsLoaded() && !u.owner.IsAtPeaceWith(player) && u.CanDefendOnLand()) {
					result += Math.Max(1, u.CompositeHitPoints());
				}
			}
			return result;
		}

		// The hits the units can expect to deal the tile's defenders, each
		// against the defender that would face it.
		private static double ForceAgainst(IEnumerable<MapUnit> units, Tile tile) {
			double hits = 0;
			foreach (MapUnit u in units) {
				MapUnit defender = tile.FindTopDefender(u);
				hits += MapUnit.IsMapUnitValid(defender) ? ExpectedHits(u, defender) : 100;
			}
			return hits;
		}

		// HEURISTIC: how many more hits than the defenders have left the
		// attackers must expect to deal before they storm a city.
		private const double AssaultMargin = 1.3;

		// Whether the attackers, all together, can expect to wear down every
		// defender of the city.
		private static bool AssaultWorthwhile(Player player, List<MapUnit> stack, Tile city) {
			List<MapUnit> able = stack.Where(u => PlayerAI.IsStillOurs(u, player) && IsFighter(u) && u.movementPoints.canMove
				&& u.CanAttackAgainThisTurn() && !triedToAttack.Contains(u)).ToList();
			return ForceAgainst(able, city) >= AssaultMargin * DefenderHitPoints(player, city);
		}

		// Whether the campaign's fighters, all of them, healthy or not, here
		// or on their way, could expect to take the tile.
		private static bool CampaignStrongEnough(Player player, Campaign c, Tile tile, double margin) {
			List<MapUnit> fighters = c.units.Where(u => PlayerAI.IsStillOurs(u, player) && IsFighter(u)).ToList();
			return ForceAgainst(fighters, tile) >= margin * DefenderHitPoints(player, tile);
		}

		// Notes what the target's defenders are like while we can see them,
		// for planning when we no longer can.
		private static void RememberDefenders(Player player, Campaign c) {
			Tile city = c.target.location;
			if (!AIFogOfWar.SeesUnitsOn(player, city)) {
				return;
			}
			c.knownDefenderHitPoints = DefenderHitPoints(player, city);
			MapUnit sample = c.units.Where(IsAttacker).OrderByDescending(u => u.unitType.attack).FirstOrDefault();
			MapUnit defender = sample == null ? null : city.FindTopDefender(sample);
			c.knownHitsEach = MapUnit.IsMapUnitValid(defender) ? ExpectedHits(sample, defender) * sample.maxHitPoints / Math.Max(1, sample.hitPointsRemaining) : 0;
		}

		// How many attackers to gather: enough to expect to wear down every
		// defender, by our best attacker's odds against their best defender.
		private static int NeededAttackers(Player player, Campaign c) {
			if (c.script) {
				return PhasePlan.ArmySize(player, EngineStorage.gameData, EstimateDefenders(player, c.target));
			}
			if (c.archer) {
				return ArcherRush.Attackers;
			}
			Tile city = c.target.location;
			double hitsEach = 3;
			double defenderHitPoints = 3 * Math.Max(1, EstimateDefenders(player, c.target));
			MapUnit sample = c.units.Where(IsAttacker).OrderByDescending(u => u.unitType.attack).FirstOrDefault();
			if (sample != null && AIFogOfWar.SeesUnitsOn(player, city)) {
				MapUnit defender = city.FindTopDefender(sample);
				if (MapUnit.IsMapUnitValid(defender)) {
					hitsEach = ExpectedHits(sample, defender);
					defenderHitPoints = DefenderHitPoints(player, city);
				}
			} else if (c.knownDefenderHitPoints >= 0) {
				// The defenders we saw last time: a stack that fell back
				// for want of attackers comes back with enough.
				defenderHitPoints = Math.Max(defenderHitPoints, c.knownDefenderHitPoints);
				if (c.knownHitsEach > 0) {
					hitsEach = c.knownHitsEach;
				}
			}
			// Bombardment softens the defenders, but doesn't stand in for
			// attackers: counted as taking a fifth off the defenders, it had
			// campaigns with siege engines storm cities with too few, and in
			// AI trials (paired, 16 games of 6 civs and 300 turns, half the
			// civs building siege engines) cost those civs 1.2 cities on
			// Continents; counted as nothing, they were no worse there and
			// had 1.3 more cities on Pangaea (see ChooseProducible.SiegeBonus).
			int needed = (int)Math.Ceiling(AssaultMargin * defenderHitPoints / Math.Max(0.5, hitsEach)) + 1;
			// An army counts for (at least) as many attackers as it has
			// members.
			int armyMembers = c.units.Where(IsFightingArmy).Sum(a => a.PassengerCount());
			// The plan's prey: we pick the time, so we wait for a stack that
			// can take a city held better than we guess (see PreyWar), and
			// after taking one, it waits in its new city for the stack to
			// fill up again, which holds the city meanwhile.
			if (c.prey) {
				needed = Math.Max(needed, PreyWar.MinAttackersFor(player) + armyMembers);
			}
			// A horde masses its full size before it first sets out, and
			// then presses on, waiting in each city it takes for
			// PressAttackers (see HordeWar).
			if (c.horde) {
				needed = Math.Max(needed, (c.massed ? HordeWar.PressAttackers : HordeWar.HordeSize(player, c.enemy)) + armyMembers);
				return Math.Clamp(needed - armyMembers, armyMembers > 0 ? 1 : 3, HordeWar.MaxHorde);
			}
			return Math.Clamp(needed - armyMembers, armyMembers > 0 ? 1 : 3, c.rush ? EarlyRush.Attackers : c.script && PhasePlan.Conquest(player) ? PhasePlan.ConquestMostAttackers : MaxAttackers);
		}

		// HEURISTIC: the most attackers a campaign gathers.
		private const int MaxAttackers = 16;

		private static City StagingCity(Player player, Campaign c) {
			City best = null;
			int bestDistance = int.MaxValue;
			foreach (City city in player.cities) {
				if (city.location.continent != c.target.location.continent) {
					continue;
				}
				int d = city.location.DistanceTo(c.target.location);
				if (d < bestDistance) {
					bestDistance = d;
					best = city;
				}
			}
			return best;
		}

		// Number of units in the city that can defend it and aren't in a
		// campaign.
		private static int HomeDefenders(Player player, Tile tile, MapUnit except) {
			int n = 0;
			foreach (MapUnit u in tile.unitsOnTile) {
				if (u != except && u.owner == player && u.CanDefendOnLand() && u.currentAI is not MemberAI) {
					++n;
				}
			}
			return n;
		}

		// Takes attackers, siege engines and a defender to cover them from
		// among our units on the target's continent, leaving every city
		// at least one defender.
		private static void Recruit(Player player, Campaign c) {
			int continent = c.target.location.continent;
			int needed = NeededAttackers(player, c);
			int attackers = c.units.Count(IsAttacker);
			int bombarders = c.units.Count(IsBombarder);
			int escorts = c.units.Count(IsEscort);
			int armies = c.units.Count(IsFightingArmy);
			City stackBase = TotalWar.On(player) ? StagingCity(player, c) : null;
			foreach (MapUnit u in player.units.ToList()) {
				if (u.currentAI is MemberAI || u.location.continent != continent || u.IsLoaded() || c.holding.Contains(u)
					|| u.currentAI is EscortAI || u.currentAI is FerryAI || IsJoiningArmy(u, player)) {
					continue;
				}
				bool take;
				if (IsFightingArmy(u)) {
					// An army leads the attack: it can take on a city's
					// best defenders and live. Only one that's filled up and
					// healthy.
					if (armies >= MaxArmies || Health(u) < ReadyHealth
						|| u.PassengerCount() < Math.Min(2, u.Capacity())) {
						continue;
					}
					c.units.Add(u);
					u.currentAI = new MemberAI();
					u.Wake();
					++armies;
					log.Information("{Player} has {Army} lead its campaign against {City}", player, u, c.target.name);
					continue;
				}
				if (IsAttacker(u)) {
					// Total war takes attackers until the stack outweighs the
					// victim's defence, not just the number a siege needs.
					take = attackers < needed + Spare(c)
						|| (stackBase != null && TotalWar.WantsMoreStack(player, c.units, stackBase.location));
				} else if (IsBombarder(u)) {
					take = bombarders < 3;
				} else if (IsEscort(u)) {
					// The escort needs a real defender to stay behind.
					take = escorts < (c.horde ? HordeWar.Escorts : 1) && u.location.cityAtTile?.owner == player
						&& u.location.unitsOnTile.Count(x => x != u && IsEscort(x) && x.owner == player && x.currentAI is not MemberAI) >= 1;
				} else {
					continue;
				}
				if (!take) {
					continue;
				}
				if (u.location.cityAtTile?.owner == player && HomeDefenders(player, u.location, u) < 1) {
					continue;
				}
				c.units.Add(u);
				u.currentAI = new MemberAI();
				u.Wake();
				if (IsAttacker(u)) {
					++attackers;
				} else if (IsBombarder(u)) {
					++bombarders;
				} else {
					++escorts;
				}
			}
		}

		// HEURISTIC: the most armies one campaign takes.
		private const int MaxArmies = 2;
		// HEURISTIC: the share of its hit points a unit needs to set out.
		private const double ReadyHealth = 0.7;

		// Whether the unit is on its way to join an army (see ArmyAI.Recruit).
		private static bool IsJoiningArmy(MapUnit u, Player player) {
			return u.currentAI is DefenderAI d && d.data.destination is Tile t && t != Tile.NONE
				&& t.unitsOnTile.Any(x => x.IsArmy() && x.owner == player);
		}

		private static async Task<bool> Gather(Player player, GameData gameData, Campaign c, bool atWar) {
			City staging = StagingCity(player, c);
			if (staging == null) {
				return false;
			}
			foreach (MapUnit u in c.units.ToList()) {
				if (u.location != staging.location) {
					await MoveTowards(player, u, staging.location);
				}
			}
			c.units.RemoveAll(u => !PlayerAI.IsStillOurs(u, player));
			if (atWar) {
				await Sortie(player, c, staging.location);
				c.units.RemoveAll(u => !PlayerAI.IsStillOurs(u, player));
			}

			List<MapUnit> ready = c.units.Where(u => u.location == staging.location && Health(u) >= ReadyHealth).ToList();
			int readyAttackers = ready.Count(IsAttacker);
			int needed = NeededAttackers(player, c);
			int waited = Turn - c.phaseStartTurn;
			// At war, after a while we go with most of what we need: the
			// stack won't attack without the force to win anyway, but more
			// may join it on the way, and seeing the defenders may show
			// fewer are needed.
			int enough = Math.Max(3, needed * 2 / 3);
			bool go = readyAttackers >= needed || (atWar && waited >= MaxGatherTurns / 2 && readyAttackers >= enough);
			// The conquest script's large army is given longer to gather, and
			// goes with four fifths of it after a while (see PhasePlan).
			bool conquest = c.script && PhasePlan.Conquest(player);
			if (conquest && !atWar && waited >= ConquestGoAfterTurns && readyAttackers >= needed * 4 / 5) {
				go = true;
			}
			// And it declares only when its best attacker has the odds of a
			// round against their best defender fortified in the city (20
			// Archers, attack 2, lost the first war, then two more, against
			// fortified Spearmen of an AI with Emperor's bonuses).
			if (conquest && !atWar && go && PhasePlan.ConquestOdds(player, c.target) < AdvancedTuning.Get(player, "ConquestOdds")) {
				go = false;
			}
			// The plan's prey, likewise before the war (see PreyWar).
			if (c.prey && !atWar && waited >= PreyWar.GoAfterTurnsFor(player) && readyAttackers >= enough) {
				go = true;
			}
			// A horde, before its war (see HordeWar).
			if (c.horde && !atWar && waited >= HordeWar.GoAfterTurns && readyAttackers >= Math.Ceiling(HordeWar.GoShare * needed)) {
				go = true;
			}
			// Fighting for the heart of a drowning land, there is no time to
			// wait for more (see TideAI.FightsForTheHeart).
			if (TideAI.FightsForTheHeart(player) && waited >= HeartGatherTurns && readyAttackers >= enough) {
				go = true;
			}
			// The plan's prey, before the war: the stack waits a while for
			// its siege engines on their way, rather than leave them behind.
			if (c.prey && !atWar && go && waited < PreyWar.GoAfterTurnsFor(player)
					&& c.units.Any(u => IsBombarder(u) && u.location != staging.location && PlayerAI.IsStillOurs(u, player))) {
				go = false;
			}
			// An archer rush waits a while for its defender.
			if (c.archer && go && ready.Count(IsEscort) < ArcherRush.Escorts && waited < ArcherRush.EscortWaitTurns) {
				go = false;
			}
			// Total war holds the declaration, and the march, until the
			// stack is the multiple of the victim's defence it asks for.
			if (TotalWar.On(player)) {
				go = go && TotalWar.StackReady(player, c.enemy, ready, staging.location);
				if (!go) {
					if (Turn % 10 == 0) {
						log.Information("{Player} total war: {Ready} ready ({Attackers} attackers) at {Staging} against {Enemy}, needs {Needed} attackers, wants {Want:0.#} attack for {Defence:0.#} defence", player, ready.Count, readyAttackers, staging.name, c.enemy, needed, TotalWar.WantedAttack(player, c.enemy, staging.location), TotalWar.DefenceNear(player, c.enemy, staging.location));
					}
					foreach (MapUnit u in c.units) {
						if (u.location == staging.location && !u.isFortified) {
							u.Fortify();
						}
					}
					return true;
				}
			}
			if (!go) {
				if (c.prey && waited % 5 == 0) {
					log.Information("{Player} gathers against {Enemy} at {Staging}: {Ready} of {Needed} attackers ready, {Members} units in all, turn {Waited}",
						player, c.enemy, staging.name, readyAttackers, needed, c.units.Count, waited);
				}
				foreach (MapUnit u in c.units) {
					if (u.location == staging.location && !u.isFortified) {
						u.Fortify();
					}
				}
				// At war, a campaign that can't gather even most of what it
				// needs in that time gives up for a while, so its attackers
				// fight on their own (see CombatAI) rather than wait in the
				// city all war.
				return waited < (c.horde && !atWar ? HordeWar.MaxGatherTurns : conquest ? ConquestMaxGatherTurns : MaxGatherTurns);
			}
			c.massed = true;

			// The stack never leaves its staging city empty: with no
			// defender of its own left there, its best defender stays. An
			// empty city can be walked into, and flips with nothing to stop
			// it (see CultureFlip.Garrison).
			if (staging.owner == player && HomeDefenders(player, staging.location, null) < 1) {
				MapUnit keeper = ready.Where(u => u.CanDefendOnLand() && !u.IsArmy())
					.OrderByDescending(u => u.unitType.defense).ThenBy(u => IsAttacker(u) ? 1 : 0).FirstOrDefault();
				if (keeper != null) {
					ready.Remove(keeper);
					c.units.Remove(keeper);
					keeper.currentAI = new DefenderAI(DefenderAI.MakeAiDataForDefendInPlace(keeper, player));
					keeper.Fortify();
					readyAttackers = ready.Count(IsAttacker);
					log.Information("{Player} leaves {Unit} to hold {City} as its stack marches", player, keeper, staging.name);
				}
			}

			if (!atWar) {
				player.DeclareWarOn(c.enemy, gameData.turn);
				log.Information("{Player} declared war on {Enemy} to take {City}{Total}", player, c.enemy, c.target.name, TotalWar.On(player) ? " (total war)" : "");
				MsgWarDeclaration.Announce(player, c.enemy);
			}
			log.Information("{Player} marches {Count} units ({Attackers} attackers) from {From} on {City}", player, ready.Count, readyAttackers, staging.name, c.target.name);
			c.stackTile = staging.location;
			SetPhase(c, Phase.March);
			// The units not ready stay behind until they are, and then
			// catch up.
			await March(player, c);
			if (c.phase == Phase.Siege) {
				await Siege(player, c);
			}
			return true;
		}

		// While gathering, the attackers in the staging city strike enemies
		// that come next to it when the odds are very good, rather than sit
		// there while the enemy pillages or gathers to attack the city.
		private static async Task Sortie(Player player, Campaign c, Tile from) {
			List<MapUnit> here = c.units.Where(u => u.location == from).ToList();
			if (here.Count == 0) {
				return;
			}
			foreach (Tile t in from.neighbors.Values) {
				while (t != Tile.NONE && t.unitsOnTile.Any(u => AIThreat.IsHostile(player, u.owner) && u.IsSeenBy(player))
						&& await AttackIfGoodOdds(player, here, t, SureOdds)) {
				}
			}
		}

		private static bool HasArmedEnemy(Player player, Tile tile) {
			foreach (MapUnit u in tile.unitsOnTile) {
				if (!u.owner.IsAtPeaceWith(player) && u.CanDefendOnLand()) {
					return true;
				}
			}
			return false;
		}

		private static bool IsNeighbor(Tile a, Tile b) {
			foreach (Tile n in a.neighbors.Values) {
				if (n == b) {
					return true;
				}
			}
			return false;
		}

		// The tile next to the target the stack attacks from: one it can
		// get to, preferring good defensive terrain. A tile enemy units
		// stand on will do if need be: the stack fights its way there.
		// HEURISTIC: what attacking across a river costs a rally tile, in
		// tiles of distance.
		private const int RiverRallyPenalty = 6;

		private static Tile RallyTile(Player player, Campaign c, MapUnit lead, out TilePath path) {
			List<Tile> candidates = c.target.location.neighbors.Values
				.Where(t => t != Tile.NONE && t.IsLand() && !t.HasCity() && t.continent == c.target.location.continent
					&& !t.unitsOnTile.Any(u => u.owner != player && u.owner.IsAtPeaceWith(player)))
				.OrderByDescending(t => t.overlayTerrainType.defenseBonus.amount * 4 - t.DistanceTo(c.stackTile)
					- (t.unitsOnTile.Any(u => u.owner != player) ? 10 : 0)
					// A tile that doesn't attack across a river.
					- (CombatAI.CrossesRiver(t, c.target.location) ? RiverRallyPenalty : 0))
				.ToList();
			int index = PathingAlgorithmChooser.GetAlgorithm(lead).FindFirstReachable(c.stackTile, candidates, lead, out path);
			return index < 0 ? null : candidates[index];
		}

		// Moves the units on the stack tile together, at the pace of the
		// slowest, to a tile next to the target.
		private static async Task March(Player player, Campaign c) {
			if (IsNeighbor(c.stackTile, c.target.location)) {
				SetPhase(c, Phase.Siege);
				return;
			}
			RememberDefenders(player, c);
			// Once we can see the defenders, a stack that couldn't take the
			// city even with everyone who's on the way doesn't go and stand
			// outside it.
			if (AIFogOfWar.SeesUnitsOn(player, c.target.location) && HasArmedEnemy(player, c.target.location)
					&& !CampaignStrongEnough(player, c, c.target.location, HopelessMargin)) {
				log.Information("{Player} sees {City} is too strongly held, and falls back", player, c.target.name);
				StartRetreat(player, c);
				return;
			}
			if (Turn - c.phaseStartTurn > MaxMarchTurns) {
				++c.failures;
				SetPhase(c, Phase.Gather);
				return;
			}
			List<MapUnit> stack = c.units.Where(u => u.location == c.stackTile).OrderBy(u => u.MaxMovementPoints()).ToList();
			if (stack.Count == 0) {
				// The stack was destroyed (or pushed off its tile): the
				// fighter left nearest the target becomes the new stack, so
				// the others gather on it rather than walk to a tile that may
				// now hold the enemy.
				MapUnit nearest = c.units.Where(u => IsFighter(u) && PlayerAI.IsStillOurs(u, player))
					.OrderBy(u => u.location.DistanceTo(c.target.location)).FirstOrDefault();
				if (nearest == null) {
					StartRetreat(player, c);
				} else {
					c.stackTile = nearest.location;
				}
				return;
			}
			MapUnit lead = stack[0];
			Tile rally = RallyTile(player, c, lead, out TilePath path);
			if (rally == null || path == null) {
				// No way there: give the target up.
				++c.failures;
				SetPhase(c, Phase.Gather);
				return;
			}

			await MoveStack(player, c, stack, path);

			if (IsNeighbor(c.stackTile, c.target.location)) {
				SetPhase(c, Phase.Siege);
			} else if (Turn - c.phaseStartTurn > MaxMarchTurns) {
				++c.failures;
				SetPhase(c, Phase.Gather);
			}
		}

		// Moves the stack (the campaign's units on its tile, slowest first)
		// along the path together as far as the slowest can go, fighting
		// its way past enemies in the way when it's strong enough to.
		private static async Task MoveStack(Player player, Campaign c, List<MapUnit> stack, TilePath path) {
			MapUnit lead = stack[0];
			while (path.PathLength() > 0 && lead.movementPoints.canMove && PlayerAI.IsStillOurs(lead, player)) {
				Tile next = path.PeekNext();
				if (next.unitsOnTile.Any(u => !u.owner.IsAtPeaceWith(player))) {
					// Someone is in the way: attack if the odds are good.
					if (!await (c.horde ? HordeAttack(player, stack, next, AssaultWorthwhile(player, stack, next)) : ClearTheWay(player, stack, next))
							|| HasArmedEnemy(player, next)) {
						break;
					}
					// The stack keeps together: if the attack used up a
					// unit's moves, nobody goes on without it this turn.
					if (stack.Any(u => PlayerAI.IsStillOurs(u, player) && u.location == c.stackTile && !u.movementPoints.canMove)) {
						break;
					}
					continue;
				}
				path.Next();
				bool leadArrived = false;
				foreach (MapUnit u in stack) {
					if (!PlayerAI.IsStillOurs(u, player) || u.location != c.stackTile || !u.movementPoints.canMove) {
						continue;
					}
					await u.Move(u.location.DirectionTo(next));
					if (u == lead && u.location == next) {
						leadArrived = true;
					}
				}
				if (!leadArrived) {
					break;
				}
				c.stackTile = next;
				stack = stack.Where(u => PlayerAI.IsStillOurs(u, player) && u.location == next).ToList();
				if (stack.Count == 0) {
					break;
				}
			}
		}

		// Below this many expected hits per defender hit point, not even
		// everyone in the campaign could take the city: they don't expect to
		// wear down every defender. Bombardment doesn't lower it (see
		// NeededAttackers).
		private const double HopelessMargin = 1.0;

		// HEURISTIC: an attack the stack makes even without the force to win
		// the whole fight: it's very likely to kill a defender.
		private const double SureOdds = 0.7;

		// Attacks enemies in the stack's way: all out if the stack can expect
		// to beat every unit there, and otherwise only at very good odds, so
		// it doesn't spend itself on a stack it can't destroy. Returns
		// whether it attacked.
		private static async Task<bool> ClearTheWay(Player player, List<MapUnit> stack, Tile tile) {
			bool enough = AssaultWorthwhile(player, stack, tile);
			return await AttackIfGoodOdds(player, stack, tile, enough ? MinMarchOdds : SureOdds);
		}

		// The least an army's odds must be for it to attack: losing it loses
		// all its members.
		private const double MinArmyOdds = 0.6;

		// Attacks the tile with the unit of the stack that has the best odds
		// against its defender, if they are at least minOdds. An army goes
		// first when its odds are good: its hit points last through more
		// than one defender. Returns whether it attacked.
		private static async Task<bool> AttackIfGoodOdds(Player player, List<MapUnit> stack, Tile tile, double minOdds) {
			MapUnit best = null;
			double bestOdds = minOdds;
			bool bestIsArmy = false;
			foreach (MapUnit u in stack) {
				bool army = IsFightingArmy(u);
				if (!PlayerAI.IsStillOurs(u, player) || !(IsAttacker(u) || army) || !u.movementPoints.canMove || !u.CanAttackAgainThisTurn()
					|| !IsNeighbor(u.location, tile) || triedToAttack.Contains(u)) {
					continue;
				}
				MapUnit defender = tile.FindTopDefender(u);
				double odds = MapUnit.IsMapUnitValid(defender) ? CombatAI.EstimateChanceToWin(u, defender) : 1;
				if (army) {
					if (odds >= Math.Max(minOdds, MinArmyOdds) && (!bestIsArmy || odds >= bestOdds)) {
						bestOdds = odds;
						best = u;
						bestIsArmy = true;
					}
				} else if (!bestIsArmy && odds >= bestOdds) {
					bestOdds = odds;
					best = u;
				}
			}
			if (best == null) {
				return false;
			}
			triedToAttack.Add(best);
			await best.Move(best.location.DirectionTo(tile));
			return true;
		}

		// A horde's attack on the tile (see HordeWar.DeathChance): the unit
		// of the stack least likely to die, among those at SureOdds or, in
		// an all-out assault the stack can expect to win, at no more than
		// HordeWar.MaxDeathChance; the better odds among equals. An army
		// also needs MinArmyOdds. Returns whether it attacked.
		private static async Task<bool> HordeAttack(Player player, List<MapUnit> stack, Tile tile, bool allOut) {
			MapUnit best = null;
			double bestDeath = double.MaxValue;
			double bestOdds = 0;
			foreach (MapUnit u in stack) {
				bool army = IsFightingArmy(u);
				if (!PlayerAI.IsStillOurs(u, player) || !(IsAttacker(u) || army) || !u.movementPoints.canMove || !u.CanAttackAgainThisTurn()
					|| !IsNeighbor(u.location, tile) || triedToAttack.Contains(u)) {
					continue;
				}
				MapUnit defender = tile.FindTopDefender(u);
				double odds = MapUnit.IsMapUnitValid(defender) ? CombatAI.EstimateChanceToWin(u, defender) : 1;
				double death = MapUnit.IsMapUnitValid(defender) ? HordeWar.DeathChance(u, defender, odds) : 0;
				if (army && odds < MinArmyOdds) {
					continue;
				}
				if (odds < SureOdds && !(allOut && death <= HordeWar.MaxDeathChance)) {
					continue;
				}
				if (death < bestDeath - 1e-9 || (Math.Abs(death - bestDeath) <= 1e-9 && odds > bestOdds)) {
					best = u;
					bestDeath = death;
					bestOdds = odds;
				}
			}
			if (best == null) {
				return false;
			}
			triedToAttack.Add(best);
			await best.Move(best.location.DirectionTo(tile));
			return true;
		}

		// HEURISTIC: how many turns a stack too weak to take the city waits
		// outside it for more attackers, and how many when more are on their
		// way.
		private const int ShortWaitTurns = 1;
		private const int ReinforcedWaitTurns = 4;

		private static async Task Siege(Player player, Campaign c) {
			Tile city = c.target.location;
			if (!IsNeighbor(c.stackTile, city)) {
				SetPhase(c, Phase.March);
				return;
			}
			List<MapUnit> stack = c.units.Where(u => u.location == c.stackTile).ToList();

			// Bombard first, to wear the defenders down.
			foreach (MapUnit u in stack) {
				if (IsBombarder(u) && u.movementPoints.canMove && HasArmedEnemy(player, city) && u.CanBombardTile(city)) {
					await u.Bombard(city);
				}
			}
			RememberDefenders(player, c);

			// Then attack, all out if together we can expect to take the
			// city, best odds first. Short of that, only attacks very likely
			// to win: trickling attackers in one at a time against a city we
			// can't take only loses them.
			while (HasArmedEnemy(player, city)
				&& await (c.horde ? HordeAttack(player, stack, city, AssaultWorthwhile(player, stack, city))
					: AttackIfGoodOdds(player, stack, city, AssaultWorthwhile(player, stack, city) ? MinAssaultOdds : SureOdds))) {
				stack.RemoveAll(u => !PlayerAI.IsStillOurs(u, player));
			}

			// An emptied city is taken by walking in.
			if (c.target.owner == c.enemy && !HasArmedEnemy(player, city)) {
				foreach (MapUnit u in stack) {
					if (PlayerAI.IsStillOurs(u, player) && u.location == c.stackTile && u.movementPoints.canMove && u.CanAttack()) {
						await u.Move(u.location.DirectionTo(city));
						break;
					}
				}
			}

			if (c.target.owner == player && c.horde) {
				// A horde razes a city it couldn't hold against a flip back
				// with what it has there (see HordeWar.ShouldRaze).
				int there = c.units.Count(u => PlayerAI.IsStillOurs(u, player) && (u.location == c.stackTile || u.location == city) && CountsAgainstFlip(u));
				c.lastCaptureTurn = Turn;
				if (HordeWar.ShouldRaze(EngineStorage.gameData, player, c.enemy, c.target, there)) {
					log.Information("{Player} razes {City}", player, c.target.name);
					CityInteractions.RazeCity(c.target);
					return;
				}
			}
			if (c.target.owner == player) {
				// Everyone moves in; PlayCampaign garrisons it next turn.
				foreach (MapUnit u in c.units) {
					if (PlayerAI.IsStillOurs(u, player) && u.location == c.stackTile && u.movementPoints.canMove) {
						await u.Move(u.location.DirectionTo(city));
					}
				}
				c.stackTile = city;
				Garrison(player, c, c.target);
				return;
			}

			// Not strong enough to take the city next turn, even with the
			// units about to catch up: wait a little for them, then fall back
			// together rather than stand exposed. (Units don't heal in enemy
			// territory, so waiting there doesn't help the hurt.)
			List<MapUnit> nextTurn = c.units.Where(u => PlayerAI.IsStillOurs(u, player) && IsFighter(u)
				&& u.location.DistanceTo(c.stackTile) <= 1).ToList();
			if (!HasArmedEnemy(player, city) || ForceAgainst(nextTurn, city) >= AssaultMargin * DefenderHitPoints(player, city)) {
				c.shortTurns = 0;
			} else {
				++c.shortTurns;
				bool reinforcements = c.units.Any(u => PlayerAI.IsStillOurs(u, player) && IsFighter(u) && u.location.DistanceTo(c.stackTile) > 1)
					&& CampaignStrongEnough(player, c, city, HopelessMargin);
				if (c.shortTurns > (reinforcements ? ReinforcedWaitTurns : ShortWaitTurns)) {
					log.Information("{Player} is too weak to take {City}, and falls back", player, c.target.name);
					StartRetreat(player, c);
					return;
				}
			}

			if (Turn - c.phaseStartTurn > MaxSiegeTurns) {
				StartRetreat(player, c);
			}
		}

		// Our city nearest the stack, preferring the staging city, that the
		// stack falls back to.
		private static Tile RetreatCity(Player player, Campaign c) {
			City staging = StagingCity(player, c);
			Tile from = c.stackTile ?? staging?.location;
			if (from == null) {
				return null;
			}
			City nearest = player.cities.Where(city => city.location.continent == from.continent)
				.OrderBy(city => city.location.DistanceTo(from)).FirstOrDefault();
			if (staging != null && nearest != null && staging.location.DistanceTo(from) <= nearest.location.DistanceTo(from) + 2) {
				return staging.location;
			}
			return nearest?.location ?? staging?.location;
		}

		// Gives up the attack on the target for now: the stack goes back to
		// one of our cities together, heals, and gathers more attackers.
		private static void StartRetreat(Player player, Campaign c) {
			++c.failures;
			c.shortTurns = 0;
			c.retreatTo = RetreatCity(player, c);
			if (c.retreatTo == null || c.stackTile == null) {
				SetPhase(c, Phase.Gather);
				return;
			}
			SetPhase(c, Phase.Retreat);
		}

		// Moves the stack back to the city it's falling back to, all
		// together, at the pace of the slowest.
		private static async Task Retreat(Player player, Campaign c) {
			if (c.retreatTo.cityAtTile?.owner != player) {
				c.retreatTo = RetreatCity(player, c);
			}
			if (c.retreatTo == null || c.stackTile == c.retreatTo || Turn - c.phaseStartTurn > MaxMarchTurns) {
				SetPhase(c, Phase.Gather);
				return;
			}
			List<MapUnit> stack = c.units.Where(u => u.location == c.stackTile).OrderBy(u => u.MaxMovementPoints()).ToList();
			if (stack.Count == 0) {
				SetPhase(c, Phase.Gather);
				return;
			}
			TilePath path = PathingAlgorithmChooser.GetAlgorithm(stack[0]).PathFrom(c.stackTile, c.retreatTo, stack[0]);
			if (path == null) {
				SetPhase(c, Phase.Gather);
				return;
			}
			await MoveStack(player, c, stack, path);
			if (c.stackTile == c.retreatTo) {
				SetPhase(c, Phase.Gather);
			}
		}

		// Moves a unit along a path towards the tile, as far as it can this
		// turn, attacking only what it is very likely to beat on the way.
		private static async Task MoveTowards(Player player, MapUnit u, Tile destination) {
			if (!u.movementPoints.canMove || u.location == destination) {
				return;
			}
			TilePath path = PathingAlgorithmChooser.GetAlgorithm(u).PathFrom(u.location, destination, u);
			if (path == null) {
				return;
			}
			while (path.PathLength() > 0 && u.movementPoints.canMove && PlayerAI.IsStillOurs(u, player)) {
				Tile next = path.PeekNext();
				if (next.unitsOnTile.Any(x => !x.owner.IsAtPeaceWith(player))) {
					if (!await AttackIfGoodOdds(player, [u], next, 0.65) || HasArmedEnemy(player, next)) {
						return;
					}
					continue;
				}
				if (!u.CanEnter(next)) {
					return;
				}
				path.Next();
				Tile before = u.location;
				if (!await u.Move(u.location.DirectionTo(next)) || u.location == before) {
					return;
				}
			}
		}
	}
}
