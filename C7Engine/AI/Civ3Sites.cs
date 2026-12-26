using System;
using System.Collections.Generic;
using System.Linq;
using C7GameData;

namespace C7Engine.AI {
	// How Civ3's AI values a tile as a city site, and which site a settler
	// goes to. Civ3 Match_ai_eval_city_location (0x444250) and the settler's
	// move (FUN_004619a0).
	//
	// The tiles are counted by what they could make once improved, and the
	// site's distance from the nearest city outweighs them: 8 points for
	// each step nearer or farther than 5, by the distance borders use
	// (Tile.RankDistanceTo), where a tile making 3 food and a shield is worth
	// 2. So Civ3's AI spaces its cities 5 apart, with few shared tiles, and
	// fills the gaps left over afterwards.
	//
	// Any site scoring above 0 is settled, and the score never falls below 1
	// for a site that passes the checks in IsOpenSite.
	public static class Civ3Sites {
		internal const int BaseScore = 1000000;
		internal const int PreferredDistance = 5;
		internal const int DistanceWeight = 8;

		// A site is refused with more than this many of its 21 tiles in some
		// city's radius already, or more than this many of the outer 12 in
		// another civ's land.
		internal const int MaxSharedTiles = 9;
		internal const int MaxForeignTiles = 3;

		// Settlers within this distance (by RankDistanceTo) of a site another
		// settler of ours is going to leave it alone. Civ3 FUN_0044f4a0.
		internal const int SettlerClaimDistance = 5;

		// A body of water has fish enough to count a shield more (an offshore
		// platform's) and to build ships on with more tiles than this.
		private const int LakeSize = 20;

		// What the scores of one decision share.
		public sealed class Context {
			public readonly Player player;
			// The tiles in the radius of any city.
			public readonly HashSet<Tile> worked = new();
			public readonly List<City> cities = new();
			public readonly HashSet<Resource> capitalHas;
			public readonly TerrainImprovement irrigation;
			public readonly TerrainImprovement mine;
			public readonly TerrainImprovement road;

			public Context(Player player) {
				this.player = player;
				GameData gameData = EngineStorage.gameData;
				foreach (Player p in gameData?.players ?? new List<Player>()) {
					foreach (City c in p.cities) {
						cities.Add(c);
						foreach (Tile t in c.location.GetTilesWithinRankDistance(2)) {
							worked.Add(t);
						}
					}
				}
				City capital = player.cities.Find(c => c.IsCapital());
				capitalHas = capital == null ? null : capital.GetAvailableResources(gameData).Keys.ToHashSet();
				irrigation = Improvement(gameData, Tile.TileOverlays.IRRIGATION);
				mine = Improvement(gameData, Tile.TileOverlays.MINE);
				road = Improvement(gameData, Tile.TileOverlays.ROAD);
			}

			private static TerrainImprovement Improvement(GameData gameData, string key) {
				return gameData?.terrainImprovements?.Find(i => i?.key == key);
			}
		}

		// Whether Civ3's AI would found a city here at all, beside the rules
		// checked by SettlerLocationAI (a free tile between cities, no other
		// civ's land).
		public static bool IsOpenSite(Tile site, Context context) {
			int shared = 0, foreign = 0;
			foreach (Tile t in site.GetTilesWithinRankDistance(2)) {
				if (context.worked.Contains(t)) {
					++shared;
				}
				if (site.RankDistanceTo(t) == 2 && t.OwningPlayer() is Player owner && owner != context.player) {
					++foreign;
				}
			}
			return shared <= MaxSharedTiles && foreign <= MaxForeignTiles;
		}

		public static int Score(Tile site, Context context) {
			int shared = 0, occupied = 0, rivers = 0, resources = 0;
			// How many tiles make 3 food and a shield; 3 food and commerce;
			// 2 food and either; 1 food and either; and no food.
			int rich = 0, fed = 0, even = 0, poor = 0, barren = 0;
			foreach (Tile t in site.GetTilesWithinRankDistance(2)) {
				if (t.unitsOnTile.Any(u => u.owner != context.player && u.unitType.attack + u.unitType.defense > 0)) {
					++occupied;
				}
				if (context.worked.Contains(t)) {
					++shared;
					continue;
				}
				resources += ResourceScore(site, t, context);
				if (t.BordersRiver()) {
					++rivers;
				}

				(int food, int shields, int commerce) = Potential(site, t, context);
				bool either = shields > 0 || commerce > 0;
				if (food >= 3 && shields > 0) {
					++rich;
				} else if (food >= 3 && commerce > 0) {
					++fed;
				} else if (food >= 2 && either) {
					++even;
				} else if (food >= 1 && either) {
					++poor;
				} else if (food == 0) {
					++barren;
				}
			}

			int score = BaseScore + 2 * (rich - shared) + fed + even / 2 + poor / 3 - barren - occupied + resources + rivers;
			if (site.BordersRiver() || site.NeighborsFreshWater()) {
				score += 4;
			}
			if (site.NeighborsOcean()) {
				score += 8;
			}
			if (Civ3Chokepoints.On(context.player) && Civ3Chokepoints.Is(site.map, site)) {
				score += 4;
			}

			City nearest = null;
			int distance = int.MaxValue;
			foreach (City c in context.cities) {
				int d = site.RankDistanceTo(c.location);
				if (d < distance) {
					distance = d;
					nearest = c;
				}
			}
			if (nearest != null) {
				if (nearest.owner != context.player) {
					score -= 4;
				}
				score -= DistanceWeight * Math.Abs(distance - PreferredDistance);
			}
			return Math.Max(1, score);
		}

		// A bonus resource is worth 1. A luxury or strategic one is worth 4
		// next to the city and 2 in its outer ring, twice that if our capital
		// doesn't have it, and a luxury 1 more. Civ3 doesn't check that the
		// civ can see the resource yet, so its AI settles by iron and oil it
		// doesn't know of.
		private static int ResourceScore(Tile site, Tile t, Context context) {
			Resource resource = t.Resource;
			if (resource == null || resource == Resource.NONE || resource.Category == ResourceCategory.NONE) {
				return 0;
			}
			if (resource.Category == ResourceCategory.BONUS) {
				return 1;
			}
			int worth = site.RankDistanceTo(t) <= 1 ? 4 : 2;
			if (context.capitalHas != null && !context.capitalHas.Contains(resource)) {
				worth *= 2;
			}
			return worth + (resource.Category == ResourceCategory.LUXURY ? 1 : 0);
		}

		// What the tile would make with irrigation, a mine and a road all at
		// once, whatever is there now. The city's own tile makes 2 food.
		private static (int food, int shields, int commerce) Potential(Tile site, Tile t, Context context) {
			TerrainType terrain = t.overlayTerrainType;
			Resource resource = t.Resource;
			bool has = resource != null && resource != Resource.NONE;
			int food = 2;
			if (t != site) {
				food = terrain.baseFoodProduction + (has ? resource.FoodBonus : 0) + Bonus(context.irrigation, terrain, Tile.YieldType.Food);
				if (t.IsWater()) {
					// A harbour's.
					++food;
				}
			}
			int shields = terrain.baseShieldProduction + (has ? resource.ShieldsBonus : 0) + Bonus(context.mine, terrain, Tile.YieldType.Production);
			if (t.IsWater() && t.map != null && t.map.ContinentSize(t.continent) > LakeSize) {
				// An offshore platform's.
				++shields;
			}
			if (t.isBonusShield && terrain.IsGrassland) {
				++shields;
			}
			int commerce = terrain.baseCommerceProduction + (has ? resource.CommerceBonus : 0) + Bonus(context.road, terrain, Tile.YieldType.Commerce);
			return (food, shields, commerce);
		}

		private static int Bonus(TerrainImprovement improvement, TerrainType terrain, Tile.YieldType yield) {
			return improvement == null ? 0 : improvement.GetYieldBonus(terrain, yield);
		}

		// The site a settler here goes to: the best within 4 tiles (3 outside
		// our land), or else the nearest anywhere, the best of those as near.
		// Civ3 counts the turns to walk there as well (4, or 3 outside our
		// land), and measures the nearest by them; this goes by distance.
		public static Tile Choose(Tile start, Player player, Dictionary<Tile, float> scores) {
			// Sites on our own landmass come first; those overseas are for
			// when it is full.
			return ChooseNear(start, player, scores) ?? scores.Keys.OrderBy(t => t.continent == start.continent ? 0 : 1)
				.ThenBy(t => start.DistanceTo(t)).ThenByDescending(t => scores[t]).FirstOrDefault() ?? Tile.NONE;
		}

		// The best site near enough to walk to at once, or null.
		public static Tile ChooseNear(Tile start, Player player, Dictionary<Tile, float> scores) {
			int reach = start.OwningPlayer() == player ? 4 : 3;
			Tile best = null;
			foreach (Tile t in start.GetTilesWithinTileSquare(reach)) {
				if (t.continent == start.continent && scores.TryGetValue(t, out float score) && (best == null || score > scores[best])) {
					best = t;
				}
			}
			return best;
		}
	}
}
