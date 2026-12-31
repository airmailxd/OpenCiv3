using System;
using System.Collections.Generic;
using System.Linq;
using C7Engine.AI.UnitAI;
using C7GameData;
using C7GameData.AIData;

namespace C7Engine.AI.Advanced {
	// Straits. A Galley may sink only where it ends its turn, so it can cross as
	// much open sea as it has moves for, from coast to coast, as players do from
	// the day they have one. The usual paths keep it out of such water altogether
	// (see MapUnit.PathAvoids): alone on a small island the Advanced AI stayed
	// there for the rest of the game, with free islets two tiles of sea away that
	// the project owner had settled by turn 90. (Four of 126 of their games,
	// replayed with tools/ai-ladder --like.)
	internal static class Crossings {
		public const string Knob = "Crossings";

		public static bool On(Player us) => us != null && us.IsAdvancedAi && AdvancedTuning.Get(us, Knob) >= .5;

		// How many tiles it could sink on the ship may pass in a row: with the last
		// of its moves it is out of them again.
		public static int Widest(MapUnit ship) => On(ship.owner) ? Math.Max(0, ship.MaxMovementPoints() - 1) : 0;

		// The tiles the ship may sail on to, with how many it could sink on it has
		// then passed in a row.
		public static IEnumerable<(Tile tile, int open)> Onward(MapUnit ship, Tile at, int open, int widest) {
			foreach (Tile n in at.neighbors.Values) {
				if (n == Tile.NONE) {
					continue;
				}
				if (SeaRoutes.Sailable(ship, n)) {
					yield return (n, 0);
				} else if (open < widest && n.IsWater() && !n.HasCity() && AIFogOfWar.KnowsTile(ship.owner, n)) {
					yield return (n, open + 1);
				}
			}
		}

		// Tiles in the order in which ships get to them, each again if it is
		// reached with fewer unsafe ones behind it than before.
		public sealed class Seen {
			private readonly Dictionary<Tile, int> least = new(ReferenceEqualityComparer.Instance);

			// Whether that is news.
			public bool Add(Tile t, int open) {
				if (least.TryGetValue(t, out int before) && before <= open) {
					return false;
				}
				least[t] = open;
				return true;
			}
		}

		// The way to the first of the places that the ship can get to, or null.
		// (Once it has found the very first of them it needs to look no further.)
		public static TilePath Route(MapUnit ship, IReadOnlyList<Tile> places, out int index) {
			Dictionary<(Tile tile, int open), (Tile tile, int open)> before = new() { [(ship.location, 0)] = (null, 0) };
			Dictionary<Tile, (Tile tile, int open)> found = new(ReferenceEqualityComparer.Instance) { [ship.location] = (ship.location, 0) };
			Seen seen = new();
			seen.Add(ship.location, 0);
			int widest = Widest(ship);
			Queue<(Tile tile, int open)> line = new([(ship.location, 0)]);
			while (places.Count > 0 && !found.ContainsKey(places[0]) && line.TryDequeue(out var at)) {
				foreach ((Tile n, int open) in Onward(ship, at.tile, at.open, widest)) {
					if (!MayEnter(ship, n) || !seen.Add(n, open)) {
						continue;
					}
					before[(n, open)] = at;
					found.TryAdd(n, (n, open));
					line.Enqueue((n, open));
				}
			}
			for (index = 0; index < places.Count; ++index) {
				if (!found.TryGetValue(places[index], out var stop)) {
					continue;
				}
				Stack<Tile> way = new();
				while (stop.tile != ship.location) {
					way.Push(stop.tile);
					stop = before[stop];
				}
				return new TilePath(places[index], new Queue<Tile>(way));
			}
			index = -1;
			return null;
		}

		public static TilePath Route(MapUnit ship, Tile to) => Route(ship, [to], out _);

		private static bool MayEnter(MapUnit ship, Tile t) => t.unitsOnTile.Count == 0 || !AIFogOfWar.SeesUnitsOn(ship.owner, t) || ship.CanEnterPeacefully(t);

		// Whether the ship had better wait for the morning before it goes on: with
		// the moves it has left it wouldn't be across by nightfall.
		public static bool Waits(MapUnit ship, TilePath path) {
			if (!ship.IsUnsafeWater(path.PeekNext()) || ship.IsInUnsafeWater()) {
				return false;
			}
			int steps = 0;
			foreach (Tile t in path.path) {
				++steps;
				if (!MayEnter(ship, t)) {
					return true;
				}
				if (!ship.IsUnsafeWater(t)) {
					return steps > (int)ship.movementPoints.remaining;
				}
			}
			return true;
		}

		// The next step on the way (as UnitAiExtension.TryToMoveAlongPath, which
		// keeps to safe water).
		public static C7GameData.UnitAI.MoveResult Step(MapUnit ship, ref TilePath path) {
			if (!ship.movementPoints.canMove) {
				return C7GameData.UnitAI.Result.InProgress;
			}
			if (!CanGoOn(ship, path)) {
				path = path == null || path.destination == null || path.destination == Tile.NONE ? null : Route(ship, path.destination);
				if (!CanGoOn(ship, path)) {
					return C7GameData.UnitAI.Result.Error;
				}
			}
			if (Waits(ship, path)) {
				ship.movementPoints.onConsumeAll();
				return C7GameData.UnitAI.Result.InProgress;
			}
			return C7GameData.UnitAI.MoveResult.MoveRequested(ship.Move(ship.location.DirectionTo(path.Next())));
		}

		private static bool CanGoOn(MapUnit ship, TilePath path) => path != null && path.PathLength() > 0
			&& ship.location.neighbors.Values.Contains(path.PeekNext()) && ship.CanEnterPeacefully(path.PeekNext());
	}
}
