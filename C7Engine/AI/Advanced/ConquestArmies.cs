using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using C7Engine.AI.UnitAI;
using C7GameData;

namespace C7Engine.AI.Advanced {
	// Armies: three soldiers who fight as one, with all their hit points, a
	// share of each other's strength, and an attack for every move they have
	// (see MapUnit.ArmyStrengthBonus). Three Cavalry beat a garrison that would
	// cost a dozen of them one by one, and are healed a day or two later.
	//
	// So our great leaders form armies. Once one has won a fight, our most
	// productive city gets the Military Academy, and makes armies from then on.
	// They go first where they are nearly sure to win, and leave the hurt to the
	// others.
	//
	// An army may take in soldiers only in the city it was made in, before it
	// first leaves it (see MapUnit.CanTakeMembersHere). So it is made where
	// soldiers are at hand, and doesn't leave before it is full. (Owner,
	// 2026-12-28: "sometimes armies are left unfilled". Of 32 armies in the
	// ladder's first 60 games 23 were, and seven had nobody in them.)
	//
	// UNVERIFIED: the numbers here are the AI's judgement, tuned in games,
	// not Civ3's rules.
	internal static partial class Conquest {
		public const string ArmiesKnob = "Armies";
		public const string ArmyOddsKnob = "ArmyOdds";

		private static bool WithArmies(Player us) => AdvancedTuning.Get(us, ArmiesKnob) >= .5;

		// The least chance to win at which an army attacks: all its members are
		// lost with it.
		private static float ArmyOdds(Player us) => WithArmies(us) ? (float)AdvancedTuning.Get(us, ArmyOddsKnob) : .7f;

		// Whether the leader is to form an army, rather than hurry a building.
		// There must be work for it on that landmass, and soldiers to fill it.
		internal static bool KeepsLeader(MapUnit u, Player us) => On(us) && WithArmies(us) && u.IsLeader() && !u.isScientificLeader && us.CanSupportAnotherArmy() && u.location != null
			&& us.cities.Exists(c => c.location.continent == u.location.continent) && HasFoes(us, u.location.continent)
			&& us.units.Count(o => o.location != null && o.location.continent == u.location.continent && !o.IsArmy() && !o.IsLoaded() && IsFighter(o)) >= LeastFillers;

		private const int LeastFillers = 3;

		// Whether someone else's cities are left there, for our soldiers to take.
		private static bool HasFoes(Player us, int land) => EngineStorage.gameData.players.Exists(p => p != us && !p.IsIndependent && !p.defeated && Within(us, p).Exists(c => c.location.continent == land));

		// With two in it, an army waits so many turns for more, if nobody can be
		// found; with fewer it doesn't leave at all.
		private const int FillTurns = 25;
		// How far off they are called from, in turns.
		private const int CallTurns = 10;
		// How good they must be beside our best attackers.
		private const float FillersShare = .6f;

		private static bool IsFilling(State s, MapUnit army) => army.IsArmy() && WithArmies(army.owner) && army.CanTakeMembersHere() && army.FreeCapacity() > 0
			&& (army.PassengerCount() < 2 || !s.raised.TryGetValue(army, out int since) || Turn - since < FillTurns);

		private static async Task RaiseArmies(State s, Player us) {
			s.called.Clear();
			if (!WithArmies(us)) {
				return;
			}
			foreach (MapUnit leader in us.units.Where(u => KeepsLeader(u, us)).ToList()) {
				await Lead(s, us, leader);
			}
			foreach (MapUnit army in us.units.Where(u => u.IsArmy() && u.hitPointsRemaining > 0 && u.CanTakeMembersHere() && u.FreeCapacity() > 0).ToList()) {
				s.raised.TryAdd(army, Turn);
				await Fill(s, us, army);
			}
		}

		private const float LeadTurns = 12;

		// The leader goes where most soldiers are at hand, and forms an army.
		private static async Task Lead(State s, Player us, MapUnit leader) {
			Reach reach = new(us, leader.location, most: LeadTurns);
			float moves = Math.Max(1, leader.MaxMovementPoints());
			(City city, float score) best = (null, float.MinValue);
			foreach (City c in us.cities.Where(c => c.location.continent == leader.location.continent)) {
				float turns = c.location == leader.location ? 0 : reach.CostOf(c.location) / moves;
				float score = Math.Min(3, Fillers(s, us, c.location).Count) - (float.IsInfinity(turns) ? 4 + c.location.DistanceTo(leader.location) / moves : turns);
				if (score > best.score) {
					best = (c, score);
				}
			}
			if (best.city == null) {
				return;
			}
			leader.Wake();
			if (leader.location != best.city.location) {
				await Go(us, leader, best.city.location);
			}
			if (PlayerAI.IsStillOurs(leader, us) && leader.location == best.city.location && leader.FormArmy() is MapUnit army) {
				log.Information("{Player} forms an army in {City}", us, best.city.name);
				s.raised[army] = Turn;
			}
		}

		// The soldiers there that are fit for an army, the best first. (Those in
		// one can't be given better weapons later.)
		private static List<MapUnit> Fillers(State s, Player us, Tile at) {
			float least = LeastForArmy(us, at.continent);
			return at.unitsOnTile.Where(u => IsFiller(us, u, least)).OrderByDescending(u => ForArmy(u.unitType)).ThenByDescending(u => u.hasProducedLeader).ThenBy(u => MayLead(us, u))
				.ThenByDescending(u => u.maxHitPoints).ThenByDescending(u => u.hitPointsRemaining).ThenBy(u => u.id.ToString()).ToList();
		}

		// How good a soldier is in an army: it is as fast as the slowest in it,
		// and attacks once for every move.
		private static float ForArmy(UnitPrototype type) => type.attack * (1 + type.movement) / 2f;

		// The least that will do: near the best we have there, if there are enough
		// of them.
		private static float LeastForArmy(Player us, int land) {
			List<float> all = us.units.Where(u => !u.IsArmy() && !u.IsLoaded() && u.location != null && u.location.continent == land && IsFighter(u) && u.unitType.CanJoinArmy()).Select(u => ForArmy(u.unitType)).OrderDescending().ToList();
			return all.Count == 0 ? 0 : FillersShare * all[Math.Min(all.Count, LeastFillers) - 1];
		}

		private static bool IsFiller(Player us, MapUnit u, float least) => u.owner == us && !u.IsArmy() && IsFighter(u) && u.unitType.CanJoinArmy() && !u.IsLoaded() && ForArmy(u.unitType) >= least
			&& (u.currentAI is WarCampaign.MemberAI || CanJoin(us, u));

		// Fills it with the soldiers there, and calls those near by for the places
		// that are left.
		private static async Task Fill(State s, Player us, MapUnit army) {
			Board(s, us, army);
			int free = army.FreeCapacity();
			if (free > 0 && IsFilling(s, army)) {
				float least = LeastForArmy(us, army.location.continent);
				Reach reach = new(us, army.location, most: 3 * CallTurns);
				HashSet<MapUnit> busy = s.stacks.Where(k => k.phase != Phase.Muster).SelectMany(k => k.units).ToHashSet();
				foreach (MapUnit u in us.units.Where(u => u.location != army.location && !busy.Contains(u) && !s.called.Contains(u) && IsFiller(us, u, least) && reach.TurnsOf(u) <= CallTurns)
						.OrderBy(reach.TurnsOf).ThenByDescending(u => u.unitType.attack).ThenBy(u => u.id.ToString()).Take(free).ToList()) {
					Leave(s, u);
					u.currentAI ??= new WarCampaign.MemberAI();
					s.called.Add(u);
					await Go(us, u, army.location);
				}
				Board(s, us, army);
			}
			if (army.currentAI is not WarCampaign.MemberAI) {
				army.currentAI = new WarCampaign.MemberAI();
			}
			log.Debug("{Player} has an army of {Count} in {City}: {Members}", us, army.PassengerCount(), army.location.cityAtTile?.name, string.Join(", ", army.Passengers().Select(u => $"{u.unitType.name} {u.hitPointsRemaining}")));
		}

		private static void Board(State s, Player us, MapUnit army) {
			foreach (MapUnit u in Fillers(s, us, army.location).Take(army.FreeCapacity())) {
				Leave(s, u);
				s.called.Remove(u);
				u.Wake();
				u.currentAI = null;
				u.BoardTransport(army);
			}
		}

		private static void Leave(State s, MapUnit u) {
			s.pool.Remove(u);
			s.stacks.ForEach(k => k.units.Remove(u));
		}

		////////////////////////////////////////////////////////////////////
		// In battle

		// Has the unit attack the tile. An army, or a Tank, can go on as long as
		// it has moves left.
		private static async Task Attack(Player us, MapUnit u, Tile tile) {
			tried.Add(u);
			float moves = u.movementPoints.remaining;
			await u.Move(u.location.DirectionTo(tile));
			if (WithArmies(us) && u.unitType.hasBlitz && PlayerAI.IsStillOurs(u, us) && u.movementPoints.remaining < moves - .01f) {
				tried.Remove(u);
			}
		}

		// Whether an army takes on whoever would meet it there: when it is nearly
		// sure to win, and won't be left in the open with few hit points.
		private static bool Dares(Player us, MapUnit army, Tile tile, float chance) {
			if (!WithArmies(us)) {
				return chance >= ArmyOdds(us);
			}
			MapUnit defender = tile.FindTopDefender(army);
			bool last = !MapUnit.IsMapUnitValid(defender) || tile.unitsOnTile.Count(u => u.owner != us && !u.IsLoaded() && u.CanDefendOnLand() && u.CombatBaseStrength(CombatRole.Defense) > 0) <= 1;
			if (last && tile.HasCity()) {
				// Then it goes in, and the city is worth a greater risk.
				return chance >= Math.Min(LastOdds, ArmyOdds(us));
			}
			if (chance < ArmyOdds(us)) {
				return false;
			}
			if (last || army.movementPoints.remaining >= 2 || army.location.cityAtTile?.owner == us) {
				return true;
			}
			TileDirection? from = CombatAI.AttackDirection(army, defender);
			float attack = (float)army.StrengthVersus(defender, CombatRole.Attack, from), defence = (float)defender.StrengthVersus(army, CombatRole.Defense, from);
			return army.CompositeHitPoints() - defender.CompositeHitPoints() * defence / Math.Max(.1f, attack) >= .5f * army.CompositeMaxHitPoints();
		}

		// The chance at which an army goes for a city's last defender.
		private const float LastOdds = .8f;
		// The share of its hit points below which it keeps out of the enemy's
		// way.
		private const float SpentShare = .6f;

		// A badly hurt army that still has moves left doesn't spend the night
		// where someone could finish it off: it goes to a city where nobody can
		// come, or else to one that others hold.
		private static async Task SpareArmies(State s, Player us) {
			if (!WithArmies(us)) {
				return;
			}
			Danger danger = Danger.Renew(us);
			foreach (MapUnit army in us.units.Where(u => u.IsArmy() && u.PassengerCount() > 0 && !u.IsLoaded() && u.movementPoints.canMove && u.location != null && Health(u) < SpentShare && danger.Threatens(u.location)).ToList()) {
				Dictionary<Tile, (float used, Tile before)> found = ReachToday(us, army);
				int Holds(Tile t) => !danger.Threatens(t) ? 9 : t.unitsOnTile.Count(u => u != army && u.owner == us && !u.IsLoaded() && u.CanDefendOnLand());
				Tile best = found.Keys.Where(t => t.cityAtTile?.owner == us).OrderByDescending(Holds).ThenByDescending(t => t.cityAtTile.constructed_buildings.Exists(b => b.building.providesVeteranGroundUnits))
					.ThenBy(t => found[t].used).ThenBy(t => t.Id.ToString()).FirstOrDefault();
				if (best == null || best == army.location || army.location.cityAtTile?.owner == us && Holds(best) <= Holds(army.location) + 1) {
					continue;
				}
				string from = army.location.cityAtTile?.name ?? army.location.ToString();
				army.Wake();
				foreach (Tile next in StepsTo(found, best)) {
					if (!army.movementPoints.canMove || HasEnemy(us, next) || !army.CanEnter(next) || !await army.Move(army.location.DirectionTo(next)) || army.location != next) {
						break;
					}
				}
				foreach (Stack k in s.stacks.Where(k => k.units.Contains(army) && k.at != army.location).ToList()) {
					LeaveBehind(s, k, [army]);
				}
				log.Debug("{Player} takes a hurt army ({Hp} of {Of}) from {From} back to {To}", us, army.CompositeHitPoints(), army.CompositeMaxHitPoints(), from, army.location.cityAtTile?.name ?? army.location.ToString());
				if (PlayerAI.IsStillOurs(army, us) && !army.isFortified) {
					army.Fortify();
				}
			}
		}

		// The hits an army can expect to deal in a day, one defender after the
		// other. They count for more than others', as there is little luck in them:
		// it only attacks where it is nearly sure to win.
		private const float LittleLuck = 1.3f;

		private static float HitsToday(Player us, MapUnit army, float defence, int each) {
			float attack = (float)army.CombatBaseStrength(CombatRole.Attack), hp = army.CompositeHitPoints(), hits = 0;
			for (int i = 0; i < Math.Max(1, (int)army.movementPoints.remaining - 1); ++i) {
				float chance = hp < 1 ? 0 : Empire.ChanceToWin(attack, (int)hp, defence, each);
				if (chance < ArmyOdds(us)) {
					break;
				}
				hits += each * chance * LittleLuck;
				hp -= each * defence / Math.Max(.1f, attack);
			}
			return hits;
		}

		////////////////////////////////////////////////////////////////////
		// What the cities make for them

		// What a shield is worth that goes into the Military Academy, into an army
		// and so on (soldiers are worth up to six in a war; see BuildPlanner).
		private const float AcademyWorth = 9, ArmyUnitWorth = 8, PentagonWorth = 6, EpicWorth = 4;
		// The least shields a city makes them with.
		private const int LeastShields = 12;

		// What the building or army is worth to the city, or null if it has
		// nothing to do with armies.
		internal static float? WorthForArmies(Empire empire, CityFacts c, IProducible item) {
			Player us = empire.player;
			bool army = item is UnitPrototype { isArmy: true };
			Building b = item as Building;
			if (!On(us) || !WithArmies(us) || !army && !(b is { isSmallWonder: true } && (b.allowsBuildArmy || b.allowsLargerArmies || b.increasesLeaderChance))) {
				return null;
			}
			int cost = us.ShieldCost(item), support = Math.Max(1, us.rules.CitiesNeededToSupportAnArmy), land = c.city.location.continent;
			if (us.cities.Count < 2 * support || !HasFoes(us, land)) {
				return 0;
			}
			if (army) {
				// Whoever is to fight in it must be there too.
				int unfilled = us.units.Count(u => u.IsArmy() && u.CanTakeMembersHere() && u.FreeCapacity() > 0);
				int soldiers = us.units.Count(u => !u.IsArmy() && !u.IsLoaded() && u.location != null && u.location.continent == land && IsFighter(u));
				return us.CanSupportAnotherArmy() && unfilled <= 1 && soldiers >= 4 + LeastFillers * (unfilled + 1) ? ArmyUnitWorth * cost : 0;
			}
			List<CityFacts> best = ArmyCities(empire);
			int rank = best.IndexOf(c);
			if (rank < 0 || c.shields < LeastShields && rank > 0) {
				return 0;
			}
			if (b.allowsBuildArmy) {
				return rank == 0 ? AcademyWorth * cost : 0;
			}
			// The city that makes the armies has no time for the others.
			return rank is 0 or > 3 ? 0 : (b.allowsLargerArmies ? PentagonWorth : EpicWorth) * cost;
		}

		// What a shield is worth in the city that makes the armies, while we may
		// have more of them.
		internal static float WorthOfAnArmysShield(Player us, CityFacts c) =>
			On(us) && WithArmies(us) && us.CanSupportAnotherArmy() && c.Has(b => b.allowsBuildArmy) ? ArmyUnitWorth : 0;

		public const string ArmyGoldKnob = "ArmyGold";

		// The town making an army that gold is to finish: only the one with the
		// Academy can make them, and by itself it takes some twenty turns for each.
		// "Army builds in the Military Academy city can be rushed with cash. If you
		// can spare the gold this can be a very powerful investment" (SirPleb,
		// https://forums.civfanatics.com/threads/the-basics-of-armies.99688/, #7).
		private static City ArmyUnderWay(Player us) => !On(us) || !WithArmies(us) || AdvancedTuning.Get(us, ArmyGoldKnob) <= 0
				|| us.government.hurryingType != Government.HurryProductionType.PaidLabor ? null
			: us.cities.Find(c => c.itemBeingProduced is UnitPrototype { isArmy: true } && c.shieldsStored > 0 && !c.hurriedThisTurn && c.TurnsUntilProductionFinished() > 1);

		// The gold that finishes it.
		internal static int ArmyFund(Player us) => ArmyUnderWay(us) is City c ? c.HurryGoldCost() : 0;

		// The taxes a turn that go into it.
		internal static int ArmyTaxes(Player us) {
			int missing = ArmyFund(us) is int cost and > 0 ? BudgetPlanner.KeepForArms(us) + cost - us.gold : 0;
			return missing <= 0 ? 0 : Math.Min(missing, (int)(AdvancedTuning.Get(us, ArmyGoldKnob) * BudgetPlanner.MostTaxes(us)));
		}

		// Finishes it once the treasury can pay for the rest.
		internal static void HurryArmy(Player us) {
			if (ArmyUnderWay(us) is not City city || us.gold - city.HurryGoldCost() < BudgetPlanner.KeepForArms(us) || city.GetHurryProductionDetails() is not { errorMessage: null, goldCost: > 0 } details) {
				return;
			}
			log.Information("{Player} finishes an army in {City} for {Gold} gold of {Treasury}", us, city.name, details.goldCost, us.gold);
			city.HurryProduction();
		}

		// The cities that would make them, the best first: the one that has the
		// Academy, or is at it, and then the most productive that no enemy is near.
		private static List<CityFacts> ArmyCities(Empire empire) => empire.cities.Where(c => (c.SoldiersNear == 0 || c.Has(b => b.allowsBuildArmy)) && HasFoes(empire.player, c.city.location.continent))
			.OrderByDescending(c => c.Has(b => b.allowsBuildArmy) ? 2 : c.city.itemBeingProduced is Building { allowsBuildArmy: true } ? 1 : 0).ThenByDescending(c => c.shields).ThenBy(c => c.city.id.ToString()).Take(4).ToList();
	}
}
