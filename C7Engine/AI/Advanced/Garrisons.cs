using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using C7Engine.AI.UnitAI;
using C7GameData;
using C7GameData.AIData;
using Serilog;

namespace C7Engine.AI.Advanced {
	// Which of the Advanced AI's soldiers hold which cities, planned for all
	// of them together every turn. A soldier with a post stays there, or goes
	// there, and does nothing else; only the others explore, escort settlers,
	// hunt barbarians or march. (Before, each soldier found its own errand,
	// and a city's guards could all leave it on the same turn, with an enemy
	// next to it. The Standard AI walks into any city it finds empty.)
	//
	// Places no one can fill are gaps, for the cities to build guards for
	// (see BuildPlanner). Soldiers with no post who cost more to keep than
	// they bring are let go.
	//
	// UNVERIFIED: the numbers here are the AI's judgement, tuned in games,
	// not Civ3's rules.
	internal static class Garrisons {
		private static readonly ILogger log = Log.ForContext(typeof(Garrisons));

		public const string Switch = "planned-guards";
		public const string FrontKnob = "FrontDistance";
		public const string AgeKnob = "GuardAge";
		public const string KeepKnob = "KeepGuards";
		public const string RelieveKnob = "RelieveAttackers";
		public const string SecondStandInKnob = "SecondStandIn";
		public const string LoneWaitKnob = "LoneWait";
		public const string WaryKnob = "WaryGuard";
		public const string MostKnob = "MostGuards";
		public const string SurplusKnob = "LetGoSurplus";
		public const string AheadKnob = "GuardsAhead";
		public const string CareKnob = "GuardCare";
		public const string FreeKnob = "FreeSoldiers";
		public const string BorderKnob = "BorderRisk";
		public const string SparesKnob = "SpareWarriors";

		public static bool On(Player player) => BuildPlanner.On(player) && AiExperiments.Has(player, Switch);

		// A place short of a guard: the least defence that will do, what one
		// is worth there, in shields, and what the attacker cost that it would
		// let go to the war.
		public sealed record Gap(Tile tile, int least, float worth, int frees = 0);

		public sealed class Plan {
			public readonly Dictionary<MapUnit, Tile> posts = new(ReferenceEqualityComparer.Instance);
			public readonly List<Gap> gaps = new();
			// Those posted to go along with a settler being built.
			public readonly List<MapUnit> waiting = new();
			// Proper defenders with no post.
			public int spare;
			// Of those, the ones the army is to take along, and the rest.
			public readonly HashSet<MapUnit> lent = new(ReferenceEqualityComparer.Instance);
			public readonly List<MapUnit> reserves = new();
		}

		private static readonly ConditionalWeakTable<Player, Plan> plans = new();

		// Whether the unit has a post to hold, and may do nothing else.
		public static bool HasPost(MapUnit unit) => unit.owner != null && unit.owner.IsAdvancedAi && plans.TryGetValue(unit.owner, out Plan plan) && plan.posts.ContainsKey(unit) && On(unit.owner);

		// Digs in a unit at its post, should anything have woken it.
		public static void Hold(MapUnit unit) {
			if (!unit.isFortified && plans.TryGetValue(unit.owner, out Plan plan) && plan.posts.TryGetValue(unit, out Tile post) && post == unit.location) {
				unit.Fortify();
			}
		}

		// Before the army and the other units move.
		public static async Task PlayTurn(Player player) {
			if (!On(player) || player.cities.Count == 0) {
				return;
			}
			// A new settler finds its site first, so that it isn't without an
			// escort while the soldiers beside it make plans of their own.
			foreach (MapUnit s in player.units.ToList()) {
				if (s.currentAI == null && s.unitType.isSettler && !s.IsLoaded()) {
					s.currentAI = PlayerAI.GetAIForUnit(s, player);
				}
			}
			Plan plan = Assign(player);
			await Trim(player, plan);
			await Voyages.LetShipsGo(player);
			foreach ((MapUnit unit, Tile post) in plan.posts.ToList()) {
				if (!PlayerAI.IsStillOurs(unit, player)) {
					continue;
				}
				if (unit.location != post) {
					unit.Wake();
					unit.currentAI = new DefenderAI(new DefenderAIData { goal = DefenderAIData.DefenderGoal.DEFEND_CITY, destination = post, defender = unit });
					await Conquest.Go(player, unit, post);
					if (!PlayerAI.IsStillOurs(unit, player)) {
						continue;
					}
				} else if (unit.currentAI is not DefenderAI at || at.data.destination != post) {
					unit.currentAI = new DefenderAI(DefenderAI.MakeAiDataForDefendInPlace(unit, player));
				}
				if (!unit.isFortified && (unit.location == post || unit.movementPoints.canMove)) {
					unit.Fortify();
				}
			}
		}

		////////////////////////////////////////////////////////////////////
		// The plan

		// The chance to win at which a soldier attacks by itself.
		public const double LoneChance = .58;

		private const int MaxTurnsAway = 12;
		// How near a soldier must be to go along with a settler.
		private const int EscortDistance = 3;
		// The turns before a settler is done from which its escort waits.
		private const int EscortWaits = 15;
		// The turns our first soldiers all go scouting.
		private const int ScoutingTurns = 10;

		private static bool MayGuard(MapUnit u) => u.CanDefendOnLand() && u.unitType.defense > 0 && u.hitPointsRemaining > 0 && !u.IsLoaded() && !u.IsLockedInArmy() && !u.IsArmy()
			&& !u.IsLeader() && !u.unitType.isKing && !u.unitType.isWorker && !u.unitType.isSettler && !Empire.IsSiege(u.unitType) && u.location != null
			&& u.currentAI is not WarCampaign.MemberAI and not EscortAI { data.unitToEscort: not null } and not FerryAI;

		private static bool IsReal(MapUnit u) => u.unitType.defense > 1;

		// The least defence of a guard where an army may come: a Spearman is
		// no match for Cavalry.
		private static int LeastDefence(Empire empire) => Math.Max(2, (int)Math.Ceiling(empire.OurBestDefence / AdvancedTuning.Get(empire.player, AgeKnob) - .001));

		// Attackers and scouts only stand in for a guard.
		private static bool StandsIn(MapUnit u) => Empire.IsAttacker(u.unitType) || u.currentAI is ExplorerAI;

		// Posts the soldiers as things stand now.
		public static Plan Assign(Player player) {
			Empire empire = Empire.Of(player);
			Plan plan = new();
			List<MapUnit> free = new();
			Dictionary<Tile, List<MapUnit>> inCity = new(ReferenceEqualityComparer.Instance);
			// The very first go scouting: no one is near enough yet to come
			// for the city (see HumanOpening).
			if (empire.turn < ScoutingTurns && empire.cities.Count == 1 && !empire.atWar && empire.cities[0].EnemiesNear == 0) {
				plans.AddOrUpdate(player, plan);
				return plan;
			}
			foreach (MapUnit u in player.units) {
				if (!MayGuard(u)) {
					continue;
				}
				if (u.location.cityAtTile?.owner == player) {
					if (!inCity.TryGetValue(u.location, out List<MapUnit> list)) {
						inCity[u.location] = list = new();
					}
					list.Add(u);
				} else if (u.currentAI is not ExplorerAI and not CombatAI) {
					free.Add(u);
				}
			}

			// Those in a city that needs them stay.
			// Any soldier may fill it, or no attacker.
			List<(Gap gap, bool empty, bool any)> gaps = new();
			int modern = LeastDefence(empire);
			(int army, int armyLeast) = Conquest.EscortsMissing(player);
			int lent = 0;
			bool relieve = AdvancedTuning.Get(player, RelieveKnob) >= .5, careful = IsCareful(player);
			// While there is someone to conquer the attackers hold only cities
			// with no one else in them, or with the enemy near. (Of 20 Swordsmen
			// given to it on turn 96 the AI kept 5 as second guards or beside a
			// Warrior for the next 30 turns; measured with tools/ai-ladder.)
			bool spared = AdvancedTuning.Get(player, FreeKnob) >= .5 && Conquest.Victim(player) != null;
			bool seconds = !spared && AdvancedTuning.Get(player, SecondStandInKnob) >= .5;
			// The army's defenders that no stack has called.
			List<MapUnit> resting = relieve ? Conquest.IdleEscorts(player) : [];
			foreach (CityFacts c in empire.cities) {
				Tile tile = c.city.location;
				(int wanted, bool real) = Wanted(c);
				bool exposed = Exposed(c);
				int least = !real ? 1 : exposed ? modern : 2;
				// The best defenders where an army may come, and the cheapest
				// that will do elsewhere.
				List<MapUnit> here = (inCity.GetValueOrDefault(tile) ?? []).OrderBy(StandsIn).ThenBy(u => real ? -u.unitType.defense : u.unitType.defense)
					.ThenByDescending(u => u.CompositeHitPoints()).ThenBy(u => u.id.ToString()).ToList();
				int have = 0, standIns = 0;
				// Attackers have better to do than to stand in for a second.
				int mostStandIns = seconds || c.SoldiersNear > 0 ? wanted : 1;
				List<int> attackers = new();
				foreach (MapUnit u in here) {
					bool counts = !StandsIn(u) && u.unitType.defense >= least;
					// The army needs it more than a city with another.
					if (lent < army && counts && have >= 1 && u.unitType.defense >= armyLeast && c.SoldiersNear == 0 && !(careful && exposed && have < wanted)) {
						++lent;
						plan.lent.Add(u);
						continue;
					}
					if (have >= wanted || (!counts && have + standIns >= (Empire.IsAttacker(u.unitType) ? mostStandIns : wanted))) {
						if (u.currentAI is not ExplorerAI) {
							free.Add(u);
						}
						continue;
					}
					plan.posts[u] = tile;
					if (counts) {
						++have;
					} else {
						++standIns;
						if (Empire.IsAttacker(u.unitType)) {
							attackers.Add(player.ShieldCost(u.unitType));
						}
					}
				}
				for (int i = have; i < wanted; ++i) {
					// The last to be missed is the first an attacker stands in for.
					gaps.Add((new Gap(tile, least, GapWorth(c, i, standIns), wanted - 1 - i < attackers.Count ? attackers[wanted - 1 - i] : 0), have + standIns == 0,
						!spared || have + standIns == 0 || c.SoldiersNear > 0));
				}
				// One more waits for the settler the city is making.
				if (c.city.itemBeingProduced is UnitPrototype { isSettler: true } settler && BuildPlanner.Plan.TurnsToSpare(c, settler.populationCost) <= EscortWaits) {
					MapUnit waiting = here.Find(u => !StandsIn(u) && !plan.posts.ContainsKey(u));
					if (waiting != null) {
						free.Remove(waiting);
						plan.posts[waiting] = tile;
						plan.waiting.Add(waiting);
					} else {
						gaps.Add((new Gap(tile, 1, FirstGuardWorth), false, !spared));
					}
				}
			}
			// A settler takes a soldier near it along; otherwise one goes to
			// the new city, or the port the settler sails from (it waits for
			// one there), from further off.
			foreach (MapUnit s in player.units) {
				if (s.currentAI is not SettlerAI { data: { goal: SettlerAIData.SettlerGoal.BUILD_CITY, escort: null } data } || data.destination == null || data.destination == Tile.NONE || s.IsLoaded()) {
					continue;
				}
				MapUnit near = free.Concat(plan.waiting).Where(u => u.location.continent == s.location.continent && u.location.DistanceTo(s.location) <= EscortDistance && u.movementPoints.canMove
						&& !(spared && Empire.IsAttacker(u.unitType)))
					.OrderBy(StandsIn).ThenBy(u => u.location.DistanceTo(s.location)).ThenBy(u => u.id.ToString()).FirstOrDefault();
				if (near != null) {
					free.Remove(near);
					if (plan.waiting.Remove(near)) {
						plan.posts.Remove(near);
					}
					near.Wake();
					near.currentAI = new EscortAI(new EscortAIData { unitToEscort = s });
					data.escort = near;
				} else {
					gaps.Add((new Gap(data.port?.location ?? data.destination, 1, FirstGuardWorth), true, !spared));
				}
			}

			// The rest go where they are missed most, from the nearest: first to
			// the cities with no one in them, then to relieve an attacker, then
			// to the army.
			bool toArmy = lent >= army;
			foreach ((Gap gap, bool empty, bool any) in gaps.OrderByDescending(g => g.empty).ThenByDescending(g => relieve && g.gap.frees > 0).ThenByDescending(g => g.gap.worth)) {
				if (!empty && !toArmy && !(relieve && gap.frees > 0)) {
					toArmy = true;
					foreach (MapUnit u in free.Where(u => !StandsIn(u) && u.unitType.defense >= armyLeast).OrderByDescending(u => u.unitType.defense).ThenBy(u => u.id.ToString()).Take(army - lent).ToList()) {
						free.Remove(u);
						plan.lent.Add(u);
						++lent;
					}
				}
				MapUnit best = Nearest(free, gap, gap.least, any) ?? (gap.least > 1 && empty ? Nearest(free, gap, 2, any) ?? Nearest(free, gap, 1, any) : null);
				if ((empty || gap.frees > 0) && (best == null || StandsIn(best)) && gap.tile.cityAtTile?.owner == player && Nearest(resting, gap, gap.least, any) is MapUnit escort) {
					best = escort;
					resting.Remove(escort);
				}
				if (best == null) {
					plan.gaps.Add(gap);
					continue;
				}
				free.Remove(best);
				plan.posts[best] = gap.tile;
				if (best.unitType.defense < gap.least || StandsIn(best)) {
					plan.gaps.Add(gap with { worth = gap.worth / 2, frees = Empire.IsAttacker(best.unitType) ? player.ShieldCost(best.unitType) : 0 });
				}
			}
			plan.reserves.AddRange(free.Where(u => IsReal(u) && !StandsIn(u)));
			plan.spare = lent + plan.reserves.Count;
			if (AdvancedTuning.Get(player, KeepKnob) >= .5) {
				PostReserves(plan, free, empire);
			}
			plans.AddOrUpdate(player, plan);
			return plan;
		}

		// The defenders left over stand by where an army may come, by turns:
		// there the next city taken, or the next guard lost, is near.
		private static void PostReserves(Plan plan, List<MapUnit> free, Empire empire) {
			List<CityFacts> front = empire.cities.Where(Exposed).ToList();
			if (front.Count == 0) {
				return;
			}
			Dictionary<Tile, int> have = plan.posts.Values.GroupBy(t => t).ToDictionary(g => g.Key, g => g.Count());
			foreach (MapUnit u in free.Where(u => IsReal(u) && !StandsIn(u) && u.currentAI is not ExplorerAI).OrderByDescending(u => u.unitType.defense).ThenBy(u => u.id.ToString()).ToList()) {
				CityFacts best = null;
				float bestWorth = 0;
				foreach (CityFacts c in front) {
					float turns = u.location.DistanceTo(c.city.location) / (float)Math.Max(1, u.MaxMovementPoints());
					if (c.city.location.continent != u.location.continent || turns > MaxTurnsAway) {
						continue;
					}
					int there = have.GetValueOrDefault(c.city.location);
					float worth = (IsCareful(empire.player) ? WorthOf(c, there) : GapWorth(c, 1, 0) / Math.Max(1, there)) * (float)Math.Pow(.95, turns);
					if (worth > bestWorth) {
						(best, bestWorth) = (c, worth);
					}
				}
				if (best != null) {
					free.Remove(u);
					plan.posts[u] = best.city.location;
					have[best.city.location] = have.GetValueOrDefault(best.city.location) + 1;
				}
			}
		}

		private static MapUnit Nearest(List<MapUnit> free, Gap gap, int least, bool any) {
			MapUnit best = null;
			float bestTurns = MaxTurnsAway;
			foreach (MapUnit u in free) {
				if (u.location.continent != gap.tile.continent || u.unitType.defense < least || !any && Empire.IsAttacker(u.unitType)) {
					continue;
				}
				float turns = u.location.DistanceTo(gap.tile) / (float)Math.Max(1, u.MaxMovementPoints());
				// An attacker has better things to do.
				if (StandsIn(u)) {
					turns += 6;
				}
				if (turns < bestTurns) {
					(best, bestTurns) = (u, turns);
				}
			}
			return best;
		}

		// The guards the city needs, and whether they must be proper
		// defenders. The Standard AI's soldiers come one or two at a time, and
		// an Archer beats a Spearman in a town once in three.
		private static (int wanted, bool real) Wanted(CityFacts c) {
			int n = c.SoldiersNear;
			if (IsCareful(c.empire.player)) {
				int most = AdvancedTuning.GetInt(c.empire.player, MostKnob), wanted = 0;
				while (wanted < most && WorthOf(c, wanted) >= LeastWorth * c.empire.GuardCost) {
					++wanted;
				}
				return wanted > 0 ? (wanted, true) : (c.BanditsNear >= 3 ? 2 : 1, c.RivalDistance <= CloseBy + 1);
			}
			if (n > 0) {
				return (Math.Clamp(1 + (int)Math.Ceiling(.45f * n), 2, Math.Max(2, AdvancedTuning.GetInt(c.empire.player, MostKnob))), true);
			}
			float danger = Danger(c);
			if (danger >= .3f) {
				return (AtTheFront(c) && c.size >= 3 || c.EnemyDistance <= CloseBy || Wary(c) > 0 && c.MenaceDistance <= CloseBy ? 2 : 1, true);
			}
			return (c.BanditsNear >= 3 ? 2 : 1, danger >= .1f);
		}

		private const int CloseBy = 5, InReach = 10;

		// Whether an enemy city is near enough for a second guard, or walls.
		public static bool AtTheFront(CityFacts c) => c.SoldiersNear > 0 || c.EnemyDistance <= AdvancedTuning.Get(c.empire.player, FrontKnob);

		// What walls are worth to the city, in shields.
		public static float WallsWorth(CityFacts c) {
			if (!IsCareful(c.empire.player)) {
				return (c.empire.atWar || c.SoldiersNear > 0) && AtTheFront(c) ? GapWorth(c, 1, 0) : 0;
			}
			return AdvancedTuning.Get(c.empire.player, CareKnob) is double care && Exposed(c)
				? (float)care * Periods * Price(c) * (Risk(c, 1, false) - Risk(c, 1, true)) : 0;
		}

		// Whether an army may come for the city before long.
		public static bool IsExposed(Player player, City city) => city != null && Exposed(Empire.Of(player)[city]);

		private static bool Exposed(CityFacts c) => IsCareful(c.empire.player) ? WorthOf(c, 0) >= LeastWorth * c.empire.GuardCost : Danger(c) >= .3f;

		// What an upgrade of a soldier at its post is worth to the city he
		// holds, in shields: where only up-to-date ones will do, that of one
		// guard more.
		public static float UpgradeWorth(Player player, MapUnit unit, UnitPrototype better) {
			if (!IsCareful(player) || !HasPost(unit) || unit.location.cityAtTile is not City city || city.owner != player) {
				return 0;
			}
			Empire empire = Empire.Of(player);
			int least = LeastDefence(empire);
			return unit.unitType.defense >= least || better.defense < least || !Exposed(empire[city]) ? 0
				: WorthOf(empire[city], city.location.unitsOnTile.Count(u => u.owner == player && HasPost(u) && !StandsIn(u) && u.unitType.defense >= least));
		}

		////////////////////////////////////////////////////////////////////
		// What a guard is worth

		// Whether guards are weighed by what our cities have come to, near
		// whom, and held by how many (see Risk).
		private static bool IsCareful(Player player) => AdvancedTuning.Get(player, CareKnob) > 0;

		// The chance that a city of ours falls within ten turns, held by so many
		// up-to-date guards. Fitted to 90,000 records of games against Emperor's
		// AIs from turn 90 to 400: near a civ at peace a city fell about half as
		// often as near an enemy, and of the 2,000 we lost after turn 240 two in
		// three went to a civ that struck first, and two in five in the first
		// five turns of the fighting. (Measured with tools/ai-ladder. A guard
		// more did a little less there than here, as most were posted where the
		// danger was greatest.)
		private static float Risk(CityFacts c, float guards, bool walls) {
			int near = c.SoldiersNear, enemy = c.EnemyDistance, stranger = c.StrangerDistance, turn = c.empire.turn;
			float odds, might = MathF.Log(Math.Clamp(c.MightNear, .1f, 6));
			if (near > 0 || enemy <= InReach) {
				odds = (enemy <= 3 ? -.9f : near > 0 || enemy <= 6 ? -1.35f : -2.4f) + .65f * might + (near > 3 ? 1.25f : near > 0 ? .8f : 0) - .8f * Math.Max(0, 240 - turn) / 100;
			} else if (stranger <= InReach) {
				odds = (stranger <= 3 ? -1.75f : stranger <= 6 ? -2.4f : -3.2f) + .4f * might - 1.5f * Math.Max(0, 260 - turn) / 100;
			} else {
				odds = -4.1f;
			}
			for (int i = 0; i < guards; ++i) {
				odds -= Math.Min(1, guards - i) * (i == 0 ? .85f : i == 1 ? near > 0 ? 1 : .5f : i == 2 ? near > 3 ? .5f : .25f : .15f);
			}
			odds -= .09f * c.size + (walls ? .45f : 0);
			return 1 / (1 + MathF.Exp(-odds));
		}

		// What a city is worth, in the shields an army spends to take one like
		// it late in the game, and the tens of turns a guard is of use to it.
		private const float TownPrice = 900, Periods = 3;

		private static float Price(CityFacts c) => TownPrice * (.4f + .15f * c.size) * (c.city.IsCapital() ? 2 : 1);

		// What one more up-to-date guard is worth to the city, with so many there.
		private static float WorthOf(CityFacts c, int have) {
			bool walls = c.Has(b => b.providesWalls);
			return (float)AdvancedTuning.Get(c.empire.player, CareKnob) * Periods * Price(c) * (Risk(c, have, walls) - Risk(c, have + 1, walls));
		}

		// What one more defender there for a night is worth, in shields: that is a
		// tenth of the time Risk speaks of.
		internal static float NightWorth(CityFacts c, float guards, float more) {
			bool walls = c.Has(b => b.providesWalls);
			return Price(c) * (Risk(c, guards, walls) - Risk(c, guards + more, walls)) / 10;
		}

		// The least a guard must be worth for each shield he costs.
		private const float LeastWorth = 1.5f;

		// The chance that an army comes for the city before long.
		private static float Danger(CityFacts c) => c.SoldiersNear > 0 ? .9f
			: c.EnemyDistance <= CloseBy ? .5f : c.EnemyDistance <= InReach ? .3f
			: Math.Max(c.StrangerDistance <= CloseBy + 1 && c.empire.turn >= BorderTurn ? (float)AdvancedTuning.Get(c.empire.player, BorderKnob) : c.RivalDistance <= CloseBy + 1 ? .1f : .04f,
				Wary(c) > 0 && c.MenaceDistance <= InReach ? Wary(c) : 0);

		// The turn from which neighbours at peace with us, that no alliance or
		// pact binds, may come for a city near theirs. (Of the towns we founded
		// about one a game was stormed between turns 85 and 170, nearly all of
		// them three to six tiles from a rival's town, held by a Warrior, in the
		// first days of a war; measured with tools/ai-ladder.)
		private const int BorderTurn = 80;

		private static float Wary(CityFacts c) => (float)AdvancedTuning.Get(c.empire.player, WaryKnob);

		// What the first guard of a city is worth where only bandits come.
		public const float FirstGuardWorth = 90;

		// What one more guard is worth, with so many there and others only
		// standing in: the share of the city's worth it would save. Of our
		// cities with one to three soldiers near, 20% held by a single
		// defender fell within ten turns, 6% of those held by two, and 6% of
		// those held by three or more; with four soldiers near or more it was
		// 36%, 11% and 8% (141,000 records of tools/ai-ladder).
		public static float GapWorth(CityFacts c, int have, int standIns) {
			if (IsCareful(c.empire.player)) {
				return Math.Max(WorthOf(c, have), have > 0 ? 0 : standIns > 0 ? FirstGuardWorth / 3 : FirstGuardWorth);
			}
			float city = 150 + 60 * c.size + (c.city.IsCapital() ? 200 : 0);
			float danger = Danger(c);
			return have > 1 ? danger * city * (AdvancedTuning.Get(c.empire.player, MostKnob) > 4 ? .35f : .1f)
				: have > 0 ? danger * city * .35f
				: standIns > 0 ? Math.Max(FirstGuardWorth / 3, danger * city * .5f)
				: Math.Max(FirstGuardWorth, danger * city);
		}

		////////////////////////////////////////////////////////////////////
		// Settlers on their way

		private const int MostTurnsWaiting = 6;

		// Whether a settler should stay where it is this turn for its escort:
		// one on its way to it, or, with strangers about, one to be found (for
		// LoneWait turns: its city makes the next settler rather than an
		// escort, so that most wait for no one). A city founded with no one in
		// it is walked into by the first soldier that passes, and with it
		// comes a war.
		public static bool WaitsForEscort(MapUnit settler, Player player, SettlerAIData data) {
			if (!On(player) || data.port != null || settler.IsLoaded()) {
				return false;
			}
			bool coming = data.escort != null && data.escort.hitPointsRemaining > 0 && data.escort.currentAI is EscortAI e && e.data?.unitToEscort == settler;
			if (coming && data.escort.location == settler.location) {
				data.waitingSinceTurn = -1;
				return false;
			}
			if (!coming && (settler.location.cityAtTile?.owner != player || !StrangersNear(player, settler.location) && !StrangersNear(player, data.destination))) {
				return false;
			}
			int turn = EngineStorage.gameData.turn;
			if (data.waitingSinceTurn < 0) {
				data.waitingSinceTurn = turn;
			}
			return turn - data.waitingSinceTurn < (coming ? MostTurnsWaiting : AdvancedTuning.GetInt(player, LoneWaitKnob));
		}

		// Whether another civ's city or a stranger's soldiers we can see are
		// near enough to come upon a new city.
		private static bool StrangersNear(Player player, Tile tile) {
			foreach (Tile t in tile.GetTilesWithinRankDistance(6)) {
				if (t == Tile.NONE || !AIFogOfWar.KnowsTile(player, t)) {
					continue;
				}
				if (t.HasCity() && t.cityAtTile.owner != player) {
					return true;
				}
				if (t.unitsOnTile.Count > 0 && t.unitsOnTile[0].owner != player && AIFogOfWar.SeesUnitsOn(player, t) && t.unitsOnTile.Exists(u => u.IsLandUnit() && u.CanAttack() && u.IsSeenBy(player))) {
					return true;
				}
			}
			return false;
		}

		////////////////////////////////////////////////////////////////////
		// Those we can do without

		// Not all at once: things change.
		private const int MostATurn = 2;
		// The cities for each soldier kept though it has nothing to do: every
		// few turns one is missed somewhere.
		private const int CitiesAReserve = 6;

		// Lets go of the soldiers in cities that cost more to keep than they
		// bring: those with no post, who please no one worth the gold. Units
		// the government keeps for free stay, and attackers, for the next war,
		// and proper defenders, for the next city: two in five of the Pikemen
		// and Musketmen built used to be let go here, and then built again,
		// a sixth of all the empire made (measured with tools/ai-ladder).
		private static async Task Trim(Player player, Plan plan) {
			bool keep = AdvancedTuning.Get(player, KeepKnob) >= .5;
			(int total, int allowed, int cost) = player.TotalUnitsAllowedUnitsAndSupportCost();
			if (cost <= 0 || total <= allowed || !CitizenPlanner.On(player)) {
				return;
			}
			float upkeep = player.government.unitCost * BuildPlanner.CommerceWorth(player);
			int limit = player.government.militaryPoliceLimit;
			List<(MapUnit unit, float loss)> idle = new();
			foreach (CityFacts c in Empire.Of(player).cities) {
				if (c.EnemyNear) {
					continue;
				}
				MapUnit weakest = c.city.location.unitsOnTile.Where(u => u.owner == player && MayGuard(u) && !StandsIn(u) && !plan.posts.ContainsKey(u) && !(keep && (IsReal(u) || plan.lent.Contains(u))))
					.OrderBy(u => u.unitType.defense).ThenBy(u => u.unitType.attack).ThenBy(u => u.id.ToString()).FirstOrDefault();
				if (weakest == null) {
					continue;
				}
				float loss = weakest.unitType.attack <= 0 || c.Police > limit ? 0 : keep ? BuildPlanner.WorthOfOrder(c) : -c.Model.WorthOfFaces(-1, 0);
				if (loss < (keep ? .7f : 1) * upkeep) {
					idle.Add((weakest, loss));
				}
			}
			int spare = keep ? idle.Count - 1 - player.cities.Count / CitiesAReserve : idle.Count;
			foreach ((MapUnit unit, float loss) in idle.OrderBy(i => i.loss).Take(Math.Min(Math.Min(MostATurn, spare), total - allowed))) {
				log.Debug("{Player} lets {Unit} go, worth {Loss:0.0} a turn", player, unit, loss);
				await unit.Disband();
			}
			if (AdvancedTuning.GetInt(player, SparesKnob) is >= 0 and int spares) {
				// Of the Warriors too, and of those still exploring, only a few
				// are kept with no post. (On turn 120 five of them a game cost
				// as much gold as five Knights would; measured with
				// tools/ai-ladder.)
				List<MapUnit> weak = player.units.Where(u => MayGuard(u) && !IsReal(u) && !Empire.IsAttacker(u.unitType) && !plan.posts.ContainsKey(u) && !plan.lent.Contains(u)
					&& (u.location.cityAtTile?.owner != player || !Empire.Of(player)[u.location.cityAtTile].EnemyNear)).OrderBy(u => u.currentAI is ExplorerAI).ThenBy(u => u.location.cityAtTile?.owner != player).ThenBy(u => u.id.ToString()).ToList();
				(total, allowed, _) = player.TotalUnitsAllowedUnitsAndSupportCost();
				foreach (MapUnit unit in weak.Take(Math.Min(Math.Min(MostATurn, total - allowed), weak.Count - spares)).ToList()) {
					log.Debug("{Player} lets {Unit} go, one of {Spare} with no post", player, unit, weak.Count);
					await unit.Disband();
				}
			}
			if (AdvancedTuning.Get(player, SurplusKnob) >= .5) {
				// The proper defenders beyond the posts, the army's and a few
				// for the next cities: the danger has passed.
				List<MapUnit> extra = plan.reserves.Concat(Conquest.IdleEscorts(player)).Where(u => PlayerAI.IsStillOurs(u, player) && u.location.cityAtTile?.owner == player).Distinct().ToList();
				(total, allowed, _) = player.TotalUnitsAllowedUnitsAndSupportCost();
				int most = Math.Min(Math.Min(MostATurn, total - allowed), extra.Count - 2 - player.cities.Count / CitiesAReserve);
				foreach (MapUnit unit in extra.Where(u => !Empire.Of(player)[u.location.cityAtTile].EnemyNear).OrderBy(u => u.unitType.defense).ThenBy(u => u.CompositeHitPoints()).ThenBy(u => u.id.ToString()).Take(Math.Max(0, most)).ToList()) {
					log.Debug("{Player} lets {Unit} go, one of {Extra} defenders with nothing to defend", player, unit, extra.Count);
					await unit.Disband();
				}
			}
		}
	}
}
