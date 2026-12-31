using System;
using System.Collections.Generic;
using System.Linq;
using C7GameData;

namespace C7Engine.AI.Advanced {
	// A civ with an island to itself. There is no neighbour to take land from or to
	// trade with, so once its own sites are settled it stands still until it has
	// ships. A person learns to build them before the island is full: in the
	// project owner's own games of that kind the first town on the next islet
	// stands between turns 86 and 98. We had Map Making around turn 125, after the
	// better government, and sat on eleven towns to the end. (Seen with
	// tools/ai-ladder --like.)
	internal static class Islanders {
		// How many turns each open site at home is reckoned to keep us busy; 0: ships
		// wait for their turn like any other tech.
		public const string Knob = "IslandSite";

		// The turns from the tech to the first landing: a ship and a settler are to be
		// built, and to sail.
		private const int TurnsToSail = 12;
		// The least a site must be worth to count (see BuildPlanner).
		private const float LeastSite = .3f;
		// How many settlers for other lands are under way at a time, on an island
		// that is full and elsewhere: they need ships.
		private const int Crews = 4, UsualCrews = 2;

		public static bool On(Player us) => us != null && us.IsAdvancedAi && AdvancedTuning.Get(us, Knob) > 0;

		// Whether we have seen all of our land and share it with no one. (With every
		// civ met nobody looks any further, see LandExplorers; and on an islet that is
		// in sight from the start nobody ever sets out.)
		public static bool Alone(Player us) {
			if (us.cities.Count == 0) {
				return false;
			}
			HashSet<int> home = us.cities.Select(c => c.location.continent).ToHashSet();
			return !EngineStorage.gameData.players.Exists(p => p != us && !p.IsIndependent && !p.defeated
					&& p.cities.Exists(c => home.Contains(c.location.continent) && AIFogOfWar.KnowsTile(us, c.location)))
				&& (LandExplorers.IsDone(us) || !SeaExplorers.StrangersLeft(us) || HasSeenAllOf(us, home));
		}

		private static bool HasSeenAllOf(Player us, HashSet<int> home) => EngineStorage.gameData.map.tiles.TrueForAll(t => !t.IsLand() || !home.Contains(t.continent)
			|| !AIFogOfWar.KnowsTile(us, t) || t.neighbors.Values.All(n => n == Tile.NONE || AIFogOfWar.KnowsTile(us, n)));

		// The techs still to learn for the first ship that carries settlers, if it is
		// time for it; or null.
		public static HashSet<Tech> WayToShips(Player us, GameData gameData, Func<IEnumerable<Tech>, float> turnsToLearn) {
			if (!On(us) || SeaRoutes.BuildableTransport(us) != null || !us.cities.Exists(c => c.location.NeighborsOcean()) || !Alone(us)) {
				return null;
			}
			HashSet<Tech> best = null;
			float soonest = float.MaxValue;
			foreach (UnitPrototype ship in gameData.unitPrototypes) {
				if (!SeaRoutes.IsTransport(ship) || ship.unproducible || ship.requiredTech == null || !ship.IsProducibleBy(us.civilization)) {
					continue;
				}
				HashSet<Tech> path = ResearchPlanner.PathTo(us, gameData, ship.requiredTech);
				if (path == null || path.Count == 0 || path.Any(t => Conquest.HoldsOff(us, t))) {
					continue;
				}
				float turns = turnsToLearn(path);
				if (turns < soonest) {
					(best, soonest) = (path, turns);
				}
			}
			return best != null && OpenSites(us) * AdvancedTuning.Get(us, Knob) <= soonest + TurnsToSail ? best : null;
		}

		private static int OpenSites(Player us) {
			Empire empire = Empire.Of(us);
			return us.cities.Select(c => c.location.continent).Distinct().Sum(land => empire.SitesOn(land).Count(s => s.worth >= LeastSite));
		}

		// How many settlers for other lands may be under way at a time.
		public static int CrewsAtATime(Player us) => On(us) && Alone(us) ? Crews : UsualCrews;
	}
}
