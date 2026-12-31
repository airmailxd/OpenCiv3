using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using C7Engine.AI.UnitAI;
using C7GameData;
using static C7GameData.PlayerRelationship;

namespace C7Engine.AI.Advanced {
	// How our transports keep out of the way of the enemy's warships. Rivals
	// sank 20 to 36 of them a game on Demigod and Deity, nearly all alone and
	// within three tiles of our own towns, on the way from where they had been
	// built to where the army waited. (On one map 44 soldiers lay in port for 25
	// turns, and not one ship arrived. Seen with tools/ai-ladder.) Ships can't
	// attack a city, so in wartime ours sail from port to port. They spend a
	// night at sea only where no warship we see can get at them, or once they
	// have waited long enough, and are built where the army waits or close by.
	internal static partial class Conquest {
		public const string ShipCareKnob = "ShipCare";

		// The turns a ship waits in port for warships to go away.
		private const int MostInPort = 8;
		// In how many turns the ports nearest to a convoy should be able to
		// build its ships.
		private const int YardTurns = 8;

		private static bool MindsWarships(Player us) => AdvancedTuning.Get(us, ShipCareKnob) >= .5 && IsInAnyWar(us, EngineStorage.gameData.players);

		// Whether a warship of an enemy that we see could attack a ship that
		// spends the night there.
		private static bool IsHunted(State s, Player us, Tile night) {
			if (s.huntersTurn != Turn) {
				s.huntersTurn = Turn;
				s.hunters.Clear();
				s.hunters.AddRange(EngineStorage.gameData.players.Where(p => p != us && !p.defeated && AtWar(us, p)).SelectMany(p => p.units)
					.Where(u => u.location != null && NavalAI.IsWarship(u) && u.unitType.attack > 0 && AIFogOfWar.SeesUnitsOn(us, u.location)));
			}
			return night.cityAtTile == null && s.hunters.Exists(h => PlayerAI.IsStillOurs(h, h.owner) && h.location.DistanceTo(night) <= h.MaxMovementPoints());
		}

		// How far it is over water from everywhere to the tile.
		private static Sailing WaysTo(State s, Player us, Tile to) {
			if (s.seaWaysTurn != Turn) {
				s.seaWaysTurn = Turn;
				s.seaWays.Clear();
			}
			if (!s.seaWays.TryGetValue(to, out Sailing ways)) {
				s.seaWays[to] = ways = new Sailing(us, [(to, null)]);
			}
			return ways;
		}

		// The tiles a ship can get to with so many moves, and the way there.
		private static Dictionary<Tile, (int steps, Tile from)> WithinReach(Player us, MapUnit ship, int moves) {
			Dictionary<Tile, (int steps, Tile from)> reach = new(ReferenceEqualityComparer.Instance) { [ship.location] = (0, null) };
			Queue<Tile> open = new([ship.location]);
			while (open.TryDequeue(out Tile t)) {
				int steps = reach[t].steps;
				if (steps == moves) {
					break;
				}
				// (What it could sink on it only passes, see StopFor.)
				foreach ((Tile n, int _) in Crossings.Onward(ship, t, 0, Crossings.Widest(ship))) {
					if (!reach.ContainsKey(n) && (n.unitsOnTile.Count == 0 || !AIFogOfWar.SeesUnitsOn(us, n) || ship.CanEnterPeacefully(n))) {
						reach[n] = (steps + 1, t);
						open.Enqueue(n);
					}
				}
			}
			return reach;
		}

		// Where the ship spends the night on its way: the nearer to its goal the
		// better, in a port of ours if one is nearer than where it is now, and
		// where a warship could get at it only after a wait in port.
		private static Tile StopFor(State s, Player us, MapUnit ship, Tile to, Dictionary<Tile, (int steps, Tile from)> reach) {
			if (reach.ContainsKey(to)) {
				return to;
			}
			Sailing ways = WaysTo(s, us, to);
			int moves = Math.Max(1, ship.MaxMovementPoints());
			float patience = s.inPortSince.TryGetValue(ship, out int since) ? Math.Max(0, 1 - (Turn - since) / (float)MostInPort) : 1;
			Tile best = null;
			double least = double.MaxValue;
			foreach ((Tile t, (int steps, _)) in reach) {
				if (!ways.reached.TryGetValue(t, out var left)) {
					continue;
				}
				double score = left.steps + steps * .01 + (t.cityAtTile != null ? 0 : moves - 1 + (IsHunted(s, us, t) ? 3 * moves * patience : 0));
				if (score < least) {
					(best, least) = (t, score);
				}
			}
			return best;
		}

		// Where a ship of ours would spend this night on its way to the tile, or
		// null if it can't get there.
		internal static Tile NightStop(Player us, MapUnit ship, Tile to) => StopFor(states.GetOrCreateValue(us), us, ship, to, WithinReach(us, ship, MovesLeft(ship)));

		private static int MovesLeft(MapUnit ship) => ship.movementPoints.canMove ? Math.Max(1, (int)ship.movementPoints.remaining) : 0;

		private static async Task SailWarily(State s, Player us, MapUnit ship, Tile to) {
			var reach = WithinReach(us, ship, MovesLeft(ship));
			Tile stop = StopFor(s, us, ship, to, reach);
			if (stop == null || stop == ship.location) {
				s.inPortSince.TryAdd(ship, Turn);
				return;
			}
			s.inPortSince.Remove(ship);
			Stack<Tile> way = new();
			for (Tile t = stop; t != ship.location; t = reach[t].from) {
				way.Push(t);
			}
			while (way.TryPop(out Tile next) && PlayerAI.IsStillOurs(ship, us) && ship.movementPoints.canMove) {
				Tile before = ship.location;
				if (!ship.CanEnterPeacefully(next) || !await ship.Move(before.DirectionTo(next)) || ship.location == before) {
					return;
				}
			}
		}

		// Whether a convoy ready to sail had better stay in port for now.
		private static bool StaysInPort(State s, Player us, Convoy c) {
			if (!MindsWarships(us) || NightStop(us, c.ships[0], c.water) != c.port.location) {
				return false;
			}
			foreach (MapUnit ship in c.ships) {
				s.inPortSince.TryAdd(ship, Turn);
			}
			return true;
		}

		// Where the ships a convoy lacks are built: in its own port, and in
		// those nearest to it if that would take long.
		internal static IEnumerable<City> YardsNear(Player us, Tile port, int shields) {
			Sailing ways = WaysTo(states.GetOrCreateValue(us), us, port);
			float made = 0;
			foreach (City c in us.cities.Where(c => c.location.NeighborsOcean() && c.resisters == 0 && ways.reached.ContainsKey(c.location))
					.OrderBy(c => ways.reached[c.location].steps).ThenByDescending(c => c.CurrentProductionYield().useful).ThenBy(c => c.id.ToString())) {
				yield return c;
				made += c.CurrentProductionYield().useful * YardTurns;
				if (made >= shields) {
					yield break;
				}
			}
		}
	}
}
