using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using C7GameData;
using Serilog;

namespace C7Engine.AI.Advanced {
	// The Advanced AI's ship to Alpha Centauri: how it wins when the land can't
	// all be taken. (It never built a part of one. On the fifth and sixth rungs
	// of the ladder a rival's ship ended a quarter of the games; in two of five
	// of those we held our whole continent and made twice what the winner made,
	// and in most we had the resources and, some twenty turns before, all the
	// techs. All ten parts cost what our cities make in two to five turns;
	// measured with tools/ai-ladder.)
	//
	// UNVERIFIED: when it is begun and which city builds what is the AI's
	// judgement, not Civ3's rules (see SpaceRace for those).
	internal static class Spaceship {
		public const string Knob = "Spaceship";

		// What gold and beakers are worth in shields while the ship is how we mean
		// to win (see IsGoal), or 0.
		public const string TradeKnob = "ShipTrade";
		// From the industrial era on: how much of the usual a tech counts for that
		// the ship can do without.
		public const string AheadKnob = "ShipAhead";
		// Whether shields are made for a part while its tech is being learned.
		public const string StockKnob = "ShipStock";
		// The turns before our ship should be ready from which only what still pays
		// by then is built, and guards of what is left; 0: never.
		public const string StretchKnob = "LastStretch";

		private static readonly ILogger log = Log.ForContext(typeof(Spaceship));

		public static bool On(Player player, GameData gameData) => player != null && player.IsAdvancedAi && BuildPlanner.On(player)
			&& AdvancedTuning.Get(player, Knob) >= .5 && SpaceRace.SpaceRaceAllowed(gameData);

		// The parts our ship still lacks, the dearest first.
		private static List<Building> Missing(Player player, GameData gameData) => SpaceRace.PartTypes(gameData)
			.Where(p => SpaceRace.PartsBuilt(player, p.spaceshipPart) < SpaceRace.PartsNeeded(gameData, p.spaceshipPart))
			.OrderByDescending(p => p.shieldCost).ToList();

		// What lets everyone build parts (the Apollo Program), if no one has
		// built it yet.
		private static Building Opener(GameData gameData) => SpaceRace.ApolloProgramBuilt(gameData) ? null : gameData.Buildings.Find(b => b.buildSpaceshipParts);

		// The techs we still have to learn for the ship; null if it isn't for us
		// or they are more than an era away.
		public static HashSet<Tech> Way(Player player, GameData gameData) {
			if (!On(player, gameData)) {
				return null;
			}
			HashSet<Tech> way = new();
			foreach (Building b in Missing(player, gameData).Append(Opener(gameData))) {
				if (b?.requiredTech == null) {
					continue;
				}
				if (ResearchPlanner.PathTo(player, gameData, b.requiredTech) is not HashSet<Tech> path) {
					return null;
				}
				way.UnionWith(path);
			}
			return way;
		}

		// Those of them we go straight for: all, once we are in the era of the
		// last. They bring the best soldiers of that era too.
		public static HashSet<Tech> Steps(Player player, GameData gameData) => Way(player, gameData) is HashSet<Tech> way && way.Count > 0
			&& way.All(t => Player.EraIndex(t.EraCivilopediaName) <= player.EraIndex()) ? way : null;

		private sealed class Goal {
			public int turn = int.MinValue;
			public bool ship;
			public int launchTurn = int.MinValue;
			public int launch;
		}

		private static readonly ConditionalWeakTable<Player, Goal> goals = new();

		// Whether the ship is how we mean to win for now: its techs are in sight,
		// and we are taking no one's cities. The beakers are what it waits for
		// then. (On the fifth and sixth rungs of the ladder we knew all its techs
		// on turn 370, when a rival launched on 335; on turn 300 we made nearly
		// twice the shields of the leader in techs and as much trade, but in two
		// games of three had a government whose tiles bring no trade of their
		// own.)
		public static bool IsGoal(Player player) {
			if (AdvancedTuning.Get(player, TradeKnob) <= 0) {
				return false;
			}
			GameData gameData = EngineStorage.gameData;
			Goal goal = goals.GetOrCreateValue(player);
			if (goal.turn != gameData.turn) {
				goal.turn = gameData.turn;
				goal.ship = player.EraIndex() >= FirstEra && player.cities.Count > 0 && !Conquest.IsConquering(player) && Way(player, gameData) is { Count: > 0 };
			}
			return goal.ship;
		}

		// The industrial era: the next is that of the ship.
		private const int FirstEra = 2;

		// What gold and beakers are worth in shields for the ship's sake.
		public static float TradeWorth(Player player) => IsGoal(player) ? (float)AdvancedTuning.Get(player, TradeKnob) : 0;

		// How much of the usual the way to a tech counts for, if the ship can do
		// without some of it.
		public static float Detour(Player player, HashSet<Tech> way, HashSet<Tech> path) => way == null || path.IsSubsetOf(way) ? 1 : (float)AdvancedTuning.Get(player, AheadKnob);

		// The techs still to learn for the ship, if others are to stand back for
		// them; else null.
		public static HashSet<Tech> First(Player player, GameData gameData) => player.EraIndex() >= FirstEra && AdvancedTuning.Get(player, AheadKnob) < 1 ? Way(player, gameData) : null;

		// The turns until our ship should be ready, if they are no more than
		// LastStretch says and we lack nothing for it; else int.MaxValue. The game
		// is over then, so that what pays later is of no use any more, and the ship
		// is lost with the capital. (On a map of the sixth rung we had half the
		// parts on turn 320, a neighbour with six times our army and one Infantry
		// in each city, while they built Factories and Research Labs. He took all
		// eighteen in four turns; seen with tools/ai-ladder.)
		public static int Launch(Empire empire) {
			int most = AdvancedTuning.GetInt(empire.player, StretchKnob);
			if (most <= 0) {
				return int.MaxValue;
			}
			Goal goal = goals.GetOrCreateValue(empire.player);
			if (goal.launchTurn != empire.gameData.turn) {
				(goal.launchTurn, goal.launch) = (empire.gameData.turn, TurnsToLaunch(empire));
			}
			return goal.launch <= most ? goal.launch : int.MaxValue;
		}

		private static int TurnsToLaunch(Empire empire) {
			Player player = empire.player;
			GameData gameData = empire.gameData;
			if (empire.cities.Count == 0 || Way(player, gameData) is not HashSet<Tech> way) {
				return int.MaxValue;
			}
			List<Building> parts = Missing(player, gameData);
			if (LacksGoods(player, gameData, parts)) {
				return int.MaxValue;
			}
			// What is under way stays where it is; the dearest of the rest go to
			// the best cities.
			Dictionary<Building, int> begun = empire.cities.Where(c => c.city.itemBeingProduced is Building b && parts.Contains(b))
				.GroupBy(c => (Building)c.city.itemBeingProduced).ToDictionary(g => g.Key, g => g.Min(c => TurnsFor(player, c, g.Key)));
			List<int> made = empire.cities.Select(c => Math.Max(1, c.shields)).OrderByDescending(s => s).ToList();
			float learn = TurnsToLearn(player, gameData, way), last = 0;
			// (Nothing can be begun before someone has opened the race.)
			float Known(Building b) => b.requiredTech == null || player.knownTechs.Contains(b.requiredTech.id) ? 0 : learn;
			float open = Opener(gameData) is not Building opener ? 0 : Known(opener) + player.ShieldCost(opener) / (float)made[0];
			int next = 0;
			foreach (Building part in parts) {
				float turns = begun.TryGetValue(part, out int left) ? left
					: Math.Max(open, Known(part)) + player.ShieldCost(part) / (float)made[next++ % made.Count];
				last = Math.Max(last, turns);
			}
			return (int)Math.Min(9999, Math.Ceiling(last));
		}

		// Whether we lack what one of the parts is made of.
		private static bool LacksGoods(Player player, GameData gameData, List<Building> parts) {
			if (player.cities.Find(c => c.IsCapital()) is not City capital) {
				return true;
			}
			Dictionary<Resource, int> have = capital.GetAvailableResources(gameData);
			return parts.Exists(p => p.requiredResources.Any(r => !have.ContainsKey(r)));
		}

		private static float TurnsToLearn(Player player, GameData gameData, HashSet<Tech> way) => way.Sum(t => gameData.TechCostFor(t, player)) / (float)Math.Max(1, player.BeakersPerTurn());

		// Whether we keep the tech to ourselves: with it a rival could build a
		// part of its own ship.
		public static bool Keeps(Player player, GameData gameData, Tech tech) => On(player, gameData)
			&& gameData.Buildings.Exists(b => (b.IsSpaceshipPart || b.buildSpaceshipParts) && b.requiredTech == tech);

		// The turns until the city would have built it.
		private static int TurnsFor(Player player, CityFacts c, Building b) {
			int left = player.ShieldCost(b) - c.city.shieldsStored, made = Math.Max(1, c.shields);
			return left <= 0 ? 1 : (left + made - 1) / made;
		}

		// Which cities build for the ship now, and what: what is under way stays
		// where it is, and each other part goes to the city that has it soonest,
		// the dearest first.
		public static List<(CityFacts city, IProducible item, int turns)> Assign(Empire empire, Dictionary<CityFacts, List<IProducible>> options) {
			List<(CityFacts city, IProducible item, int turns)> result = new();
			Player player = empire.player;
			GameData gameData = empire.gameData;
			if (!On(player, gameData)) {
				return result;
			}
			List<Building> parts = Missing(player, gameData);
			List<Building> later = [];
			if (Opener(gameData) is Building opener) {
				parts = OpensNow(empire, options, opener, parts) ? [opener] : [];
			} else if (AdvancedTuning.Get(player, StockKnob) >= .5) {
				later = parts.Where(p => p.requiredTech != null && !player.knownTechs.Contains(p.requiredTech.id)).ToList();
			}
			HashSet<CityFacts> taken = new();
			foreach (CityFacts c in options.Keys.Where(c => c.city.itemBeingProduced is Building b && parts.Contains(b)).ToList()) {
				Building part = (Building)c.city.itemBeingProduced;
				parts.Remove(part);
				taken.Add(c);
				result.Add((c, part, TurnsFor(player, c, part)));
			}
			foreach (Building part in parts) {
				CityFacts best = options.Where(o => !taken.Contains(o.Key) && o.Value.Contains(part) && o.Key.city.CanChangeProduction(part)).Select(o => o.Key)
					.OrderBy(c => TurnsFor(player, c, part) * (c.EnemyNear ? 2 : 1)).ThenBy(c => c.city.id.ToString()).FirstOrDefault();
				if (best != null) {
					taken.Add(best);
					result.Add((best, part, TurnsFor(player, best, part)));
				}
			}
			Stock(player, gameData, options, later, taken, result);
			if (result.Count > 0 && log.IsEnabled(Serilog.Events.LogEventLevel.Debug)) {
				(int built, int needed) = SpaceRace.Progress(gameData, player);
				log.Debug("{Player} builds its ship, {Built} of {Needed} parts done: {Parts}", player, built, needed,
					string.Join(", ", result.Select(r => $"{r.item.name} in {r.city.city.name} in {r.turns} turns")));
			}
			return result;
		}

		// Cities make the shields for a part beforehand, on something else as dear,
		// when they take as long as its tech does. Civ3's players do the same: "go
		// for the party lounge last as it needs most techs, and prebuild it with an
		// ICBM" (Ralph-x, https://forums.civfanatics.com/threads/tips-to-win-the-space-race.44998/).
		private static void Stock(Player player, GameData gameData, Dictionary<CityFacts, List<IProducible>> options, List<Building> later, HashSet<CityFacts> taken,
				List<(CityFacts city, IProducible item, int turns)> result) {
			if (later.Count == 0 || Tech.FindById(gameData.techs, player.currentlyResearchedTech) is not Tech now) {
				return;
			}
			int beakers = player.BeakersPerTurn(), first = player.EstimateTurnsToResearch(gameData, now, beakers);
			if (beakers <= 0) {
				return;
			}
			foreach (Building part in later) {
				// (Not for one far off: another tech may come first yet.)
				if (ResearchPlanner.PathTo(player, gameData, part.requiredTech) is not HashSet<Tech> path || path.Count(t => t != now) > 1) {
					continue;
				}
				int learned = first + (int)Math.Ceiling(path.Where(t => t != now).Sum(t => gameData.TechCostFor(t, player)) / (float)beakers);
				CityFacts best = options.Keys.Where(c => !taken.Contains(c)).OrderBy(c => TurnsFor(player, c, part) * (c.EnemyNear ? 2 : 1)).ThenBy(c => c.city.id.ToString()).FirstOrDefault();
				if (best == null || learned > TurnsFor(player, best, part) + 1 || StandIn(player, best, options[best], learned) is not IProducible item) {
					continue;
				}
				Dictionary<Resource, int> have = best.city.GetAvailableResources(gameData);
				if (part.requiredResources.All(have.ContainsKey)) {
					taken.Add(best);
					result.Add((best, item, learned));
				}
			}
		}

		// What the city builds until then: something it won't have finished by
		// that time, best of all a wonder, which is of use if it is. (But none that
		// brings votes on a leader of the world, or lets every civ build nuclear
		// weapons.)
		private static IProducible StandIn(Player player, CityFacts c, List<IProducible> options, int turns) {
			int stored = c.city.shieldsStored + (turns + 1) * c.shields;
			return options.Where(o => player.ShieldCost(o) > stored && o is not UnitPrototype { populationCost: > 0 } && o is not Building { allowsNuclearWeapons: true }
					&& o is not Building { allowDiplomaticVictory: true } && c.city.CanChangeProduction(o))
				.OrderByDescending(o => o == c.city.itemBeingProduced).ThenByDescending(o => o is Building b && b.IsGreatWonder()).ThenByDescending(o => player.ShieldCost(o)).ThenBy(o => o.name)
				.FirstOrDefault();
		}

		// The turns by which we begin it earlier than we must.
		private const int Leeway = 4;

		// Whether to build what opens the race now: from then on every civ may
		// build its ship, so not before it would hold ours up, nor if we lack
		// what a part is made of.
		private static bool OpensNow(Empire empire, Dictionary<CityFacts, List<IProducible>> options, Building opener, List<Building> parts) {
			Player player = empire.player;
			GameData gameData = empire.gameData;
			List<CityFacts> builders = options.Where(o => o.Value.Contains(opener)).Select(o => o.Key).ToList();
			if (builders.Count == 0 || Way(player, gameData) is not HashSet<Tech> way || LacksGoods(player, gameData, parts)) {
				return false;
			}
			float learn = TurnsToLearn(player, gameData, way);
			int build = builders.Min(c => TurnsFor(player, c, opener)) + builders.Min(c => player.ShieldCost(parts[0]) / Math.Max(1, c.shields));
			return learn <= build + Leeway;
		}
	}
}
