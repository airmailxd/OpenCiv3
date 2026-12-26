using System.Collections.Generic;
using System.Runtime.CompilerServices;
using C7GameData;

namespace C7Engine.AI {
	// The tiles Civ3 marks on the map for its AI to hold: isthmuses and
	// straits (0x5e2420, run when a map is made or loaded; it sets bit 23 of a
	// tile's flags).
	//
	// A tile is one if its landmass or water lies on both sides of it, and
	// without it falls into parts of which one has more than 25 tiles and is
	// more than 25 short of the whole. Land joins in all eight directions,
	// water only across the edges of tiles.
	//
	// The AI founds cities on them (Civ3Sites), keeps a defender or a warship
	// on each (Civ3WarAI) and fortifies them (WorkerAI.Civ3Plan).
	internal static class Civ3Chokepoints {
		// Turns off what the AI does with them, for trials against it.
		public const string Off = "no-civ3-chokepoints";

		private const int LeastPart = 25;

		private static readonly TileDirection[] Edges = { TileDirection.NORTHEAST, TileDirection.SOUTHEAST, TileDirection.SOUTHWEST, TileDirection.NORTHWEST };
		// The corner between each edge and the next.
		private static readonly TileDirection[] Corners = { TileDirection.EAST, TileDirection.SOUTH, TileDirection.WEST, TileDirection.NORTH };

		private sealed class Marks {
			public readonly HashSet<Tile> tiles = new();
			public readonly Dictionary<int, List<Tile>> byContinent = new();
		}

		private static readonly ConditionalWeakTable<GameMap, Marks> maps = new();

		internal static bool On(Player player) => Civ3Style.On(player) && !AiExperiments.Has(player, Off);

		internal static bool Is(GameMap map, Tile tile) => map != null && maps.GetValue(map, Find).tiles.Contains(tile);

		// Those of a landmass or a body of water.
		internal static IReadOnlyList<Tile> Of(GameMap map, int continent) {
			return maps.GetValue(map, Find).byContinent.TryGetValue(continent, out List<Tile> tiles) ? tiles : new List<Tile>();
		}

		// Whether the civ would hold this one: it is ours, nobody's or an
		// enemy's.
		internal static bool IsOursToHold(Player player, Tile tile) {
			Player lord = tile.OwningPlayer();
			return lord == null || lord == player || PlayerRelationship.AtWar(player, lord);
		}

		private static Marks Find(GameMap map) {
			Marks marks = new();
			int count = map.tiles.Count;
			Dictionary<Tile, int> index = new(count);
			for (int i = 0; i < count; ++i) {
				index[map.tiles[i]] = i;
			}
			// The tiles one can go to from each without leaving its landmass or
			// water.
			int[][] ways = new int[count][];
			List<int> next = new(8);
			for (int i = 0; i < count; ++i) {
				Tile t = map.tiles[i];
				next.Clear();
				if (t.IsWater()) {
					foreach (TileDirection edge in Edges) {
						if (At(t, edge) is Tile n && n.IsWater()) {
							next.Add(index[n]);
						}
					}
				} else {
					foreach (Tile n in t.neighbors.Values) {
						if (n != Tile.NONE && !n.IsWater()) {
							next.Add(index[n]);
						}
					}
				}
				ways[i] = next.ToArray();
			}

			// The number of the search that last came by each tile.
			int[] seen = new int[count];
			int[] open = new int[count];
			for (int i = 0; i < count; ++i) {
				Tile t = map.tiles[i];
				int size = map.ContinentSize(t.continent);
				if (size <= 2 * LeastPart || !IsBetween(map, t)) {
					continue;
				}
				int search = i + 1;
				seen[i] = search;
				foreach (Tile start in t.neighbors.Values) {
					if (start == Tile.NONE || start.continent != t.continent) {
						continue;
					}
					int first = index[start], found = 1;
					seen[first] = search;
					open[0] = first;
					for (int done = 0; done < found; ++done) {
						foreach (int n in ways[open[done]]) {
							if (seen[n] != search) {
								seen[n] = search;
								open[found++] = n;
							}
						}
					}
					if (found > LeastPart && found < size - LeastPart) {
						marks.tiles.Add(t);
						if (!marks.byContinent.TryGetValue(t.continent, out List<Tile> there)) {
							marks.byContinent[t.continent] = there = new();
						}
						there.Add(t);
						break;
					}
				}
			}
			return marks;
		}

		private static Tile At(Tile t, TileDirection direction) {
			return t.neighbors.TryGetValue(direction, out Tile n) && n != Tile.NONE ? n : null;
		}

		// Whether something else lies along at least two separate edges of
		// the tile. Two next to each other count as one if the corner between
		// them is something else too. Civ3 forgets that the map goes round when
		// it looks at those corners, so at the seam they always are.
		private static bool IsBetween(GameMap map, Tile t) {
			bool Other(TileDirection direction) => At(t, direction) is not Tile n || n.continent != t.continent;
			bool OtherCorner(TileDirection direction) => Other(direction)
				|| (direction == TileDirection.EAST && t.XCoordinate + 2 >= map.numTilesWide) || (direction == TileDirection.WEST && t.XCoordinate < 2);
			int sides = 0;
			for (int i = 0; i < Edges.Length; ++i) {
				if (Other(Edges[i])) {
					++sides;
					if (Other(Edges[(i + 1) % Edges.Length]) && OtherCorner(Corners[i])) {
						--sides;
					}
				}
			}
			return sides >= 2;
		}
	}
}
