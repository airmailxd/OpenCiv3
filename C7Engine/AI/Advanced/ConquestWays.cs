using System;
using System.Collections.Generic;
using System.Linq;
using C7Engine.AI.UnitAI;
using C7Engine.Pathing;
using C7GameData;
using static C7GameData.PlayerRelationship;

namespace C7Engine.AI.Advanced {
	// How far it is to the enemy's cities, by the way soldiers would really
	// take. In a straight line a city may be near that lies behind a mountain
	// range siege engines can't cross, or on the far side of a bay.
	internal static partial class Conquest {
		// Who travels: soldiers on foot, those with two or more moves, or a
		// stack with siege engines, which only cross mountains, jungle and
		// marsh along a road.
		private enum Gait { Foot, Fast, Wheels }

		// The turns from our cities to every tile near them, and which city
		// each is nearest to.
		private sealed class Ways {
			public const float Furthest = 22;

			private readonly Dictionary<Tile, (float turns, City from)> found = new(ReferenceEqualityComparer.Instance);

			// With starts, the turns it takes to get to each of our cities first;
			// with a city, from that one only.
			public Ways(Player us, Gait gait, Dictionary<City, float> starts = null, City only = null) {
				UnitPrototype type = TypeFor(gait);
				float moves = gait == Gait.Fast ? 2 : 1;
				PriorityQueue<Tile, float> open = new();
				foreach (City c in only == null ? us.cities : [only]) {
					// A city in resistance is a poor place to gather.
					float start = (c.resisters > 0 ? 2 : 0) + (starts?.GetValueOrDefault(c) ?? 0);
					found[c.location] = (start, c);
					open.Enqueue(c.location, start);
				}
				while (open.TryDequeue(out Tile t, out float at)) {
					(float turns, City from) = found[t];
					if (at > turns) {
						continue;
					}
					foreach ((TileDirection dir, Tile n) in t.neighbors) {
						if (n == Tile.NONE || !n.IsLand() || n.HasCity() && n.cityAtTile.owner != us || !type.CanMoveBetween(t, n)) {
							continue;
						}
						float then = at + UnitWalker.EdgeCost(us, t, dir, n, moves, type);
						if (n.unitsOnTile.Count > 0 && n.unitsOnTile[0].owner != us && AIFogOfWar.SeesUnitsOn(us, n)) {
							// Strangers stand in the way; enemies can be fought.
							if (n.unitsOnTile[0].owner.IsAtPeaceWith(us)) {
								continue;
							}
							then += 1;
						}
						if (then > (starts == null ? Furthest : Furthest + FarOff) || found.TryGetValue(n, out var known) && known.turns <= then) {
							continue;
						}
						found[n] = (then, from);
						open.Enqueue(n, then);
					}
				}
			}

			public static UnitPrototype TypeFor(Gait gait) {
				List<UnitPrototype> all = EngineStorage.gameData.unitPrototypes;
				return gait == Gait.Wheels && all.Find(u => Empire.IsSiege(u) && u.isWheeled) is UnitPrototype gun ? gun
					: all.Find(u => Empire.IsSoldier(u) && !u.isWheeled && !u.allTerrainAsRoads && u.ignoreMovementCost.Count == 0 && (u.movement > 1) == (gait == Gait.Fast)) ?? all.Find(Empire.IsSoldier);
			}

			// The turns between our cities, where the land around them meets.
			public Dictionary<City, Dictionary<City, float>> Between(Player us) {
				Dictionary<City, Dictionary<City, float>> between = us.cities.ToDictionary(c => c, _ => new Dictionary<City, float>());
				UnitPrototype type = TypeFor(Gait.Foot);
				foreach ((Tile t, (float turns, City from) here) in found) {
					foreach ((TileDirection dir, Tile n) in t.neighbors) {
						if (n != Tile.NONE && found.TryGetValue(n, out var there) && there.from != here.from && type.CanMoveBetween(t, n)) {
							float turns = here.turns + UnitWalker.EdgeCost(us, t, dir, n, 1, type) + there.turns;
							if (turns < between[here.from].GetValueOrDefault(there.from, float.MaxValue)) {
								between[here.from][there.from] = between[there.from][here.from] = turns;
							}
						}
					}
				}
				return between;
			}

			// The turns to the tile, and from where.
			public (float turns, City from) To(Tile tile) => found.TryGetValue(tile, out var way) ? way : (float.PositiveInfinity, null);

			// The turns to a tile next to a city of someone else's.
			public (float turns, City from) To(City city) {
				(float turns, City from) best = (float.PositiveInfinity, null);
				foreach (Tile n in city.location.neighbors.Values) {
					if (n != Tile.NONE && found.TryGetValue(n, out var way) && way.turns < best.turns) {
						best = way;
					}
				}
				return best;
			}
		}

		public const string TerrainKnob = "TerrainCare";

		// The turns it takes to fight through an enemy on the way.
		private const float FightTurns = 1.5f;
		// And what it costs to begin the war there rather than at a city.
		private const float WarningTurns = 3;

		public const string PassFoesKnob = "PassFoes";
		private static bool PassesFoes(Player us) => AdvancedTuning.Get(us, PassFoesKnob) >= .5;

		// The way for a stack to one of the tiles, by the turns there and what
		// is added for each tile. It goes through enemies in the open, to be
		// fought, but around strangers, and rather over hills and through
		// woods than over open ground outside our land: whoever moves one tile
		// a turn loses no time by it. Null if there is none.
		private static TilePath WayThrough(Player us, Tile start, Dictionary<Tile, float> goals, MapUnit lead, Player foe = null) => WayThrough(us, start, goals, lead, out _, foe);

		private static TilePath WayThrough(Player us, Tile start, Dictionary<Tile, float> goals, MapUnit lead, out List<Tile> steps, Player foe = null) {
			steps = new();
			float care = (float)AdvancedTuning.Get(us, TerrainKnob);
			UnitPrototype type = lead.unitType;
			float moves = Math.Max(1, lead.MaxMovementPoints()), bestTotal = float.MaxValue, least = goals.Count == 0 ? 0 : goals.Values.Min();
			Tile best = null;
			Dictionary<Tile, (float turns, Tile before)> found = new(ReferenceEqualityComparer.Instance) { [start] = (0, null) };
			PriorityQueue<Tile, float> open = new();
			open.Enqueue(start, 0);
			while (open.TryDequeue(out Tile t, out float at)) {
				if (at + least >= bestTotal) {
					break;
				}
				if (at > found[t].turns) {
					continue;
				}
				if (t != start && goals.TryGetValue(t, out float more) && at + more < bestTotal) {
					(best, bestTotal) = (t, at + more);
				}
				foreach ((TileDirection dir, Tile n) in t.neighbors) {
					if (n == Tile.NONE || !n.IsLand() || n.HasCity() && n.cityAtTile.owner != us || !type.CanMoveBetween(t, n)) {
						continue;
					}
					float then = at + UnitWalker.EdgeCost(us, t, dir, n, moves, type);
					if (n.OwningPlayer() != us) {
						then += care * Math.Max(0, .5f - (float)n.overlayTerrainType.defenseBonus.amount);
					}
					if (n.unitsOnTile.Count > 0 && n.unitsOnTile[0].owner != us && AIFogOfWar.SeesUnitsOn(us, n)) {
						if (n.unitsOnTile[0].owner.IsAtPeaceWith(us)) {
							// Those we are about to attack can be fought, but then
							// they are warned.
							if (n.unitsOnTile[0].owner != foe || !PassesFoes(us)) {
								continue;
							}
							then += WarningTurns;
						}
						then += FightTurns;
					}
					if (then > 2 * Ways.Furthest || found.TryGetValue(n, out var known) && known.turns <= then) {
						continue;
					}
					found[n] = (then, t);
					open.Enqueue(n, then);
				}
			}
			if (best == null) {
				return null;
			}
			for (Tile t = best; t != start; t = found[t].before) {
				steps.Add(t);
			}
			steps.Reverse();
			return new TilePath(best, new Queue<Tile>(steps));
		}

		// The way to the best tile to attack the target from: near, good to
		// defend, and not across a river.
		private static TilePath WayTo(Player us, Stack k, MapUnit lead) {
			Dictionary<Tile, float> goals = new(ReferenceEqualityComparer.Instance);
			foreach (Tile t in k.target.location.neighbors.Values) {
				if (t != Tile.NONE && t.IsLand() && !t.HasCity() && !t.unitsOnTile.Exists(u => u.owner != us && u.owner.IsAtPeaceWith(us) && (u.owner != k.enemy || !PassesFoes(us)))) {
					goals[t] = 1.5f - Math.Min(1.5f, (float)t.overlayTerrainType.defenseBonus.amount * 2) + (CombatAI.CrossesRiver(t, k.target.location) ? 1.5f : 0);
				}
			}
			return WayThrough(us, k.at, goals, lead, k.enemy);
		}

		// Worked out again after so many turns, or when we have won or lost a
		// city.
		private const int WaysTurns = 3;

		private static Ways WaysOf(Player us, Gait gait) {
			State s = states.GetOrCreateValue(us);
			if (Turn - s.waysTurn >= WaysTurns || Turn < s.waysTurn || !s.waysFrom.SetEquals(us.cities)) {
				s.ways.Clear();
				s.campWays.Clear();
				s.supplied = null;
				s.waysTurn = Turn;
				s.waysFrom.Clear();
				s.waysFrom.UnionWith(us.cities);
			}
			if (!s.ways.TryGetValue(gait, out Ways ways)) {
				s.ways[gait] = ways = new Ways(us, gait);
			}
			return ways;
		}

		public const string CampsKnob = "Camps";
		// The most of our cities where soldiers stand that are looked at as
		// places to set out from.
		private const int MostCamps = 4;

		// Where a stack against the city may gather: in our city nearest to it,
		// or where many of our soldiers stand already. (Of the stacks called
		// between turns 150 and 200 more than half had no one yet where they were
		// to gather, and waited 2 turns before a march of 5; measured with
		// tools/ai-ladder.)
		private static IEnumerable<(float march, City from)> StartsFor(State s, Player us, Gait gait, City city, List<City> camps) {
			(float march, City from) nearest = WaysOf(us, gait).To(city);
			yield return nearest;
			foreach (City camp in camps) {
				if (camp != nearest.from && camp.location.continent == city.location.continent) {
					if (!s.campWays.TryGetValue((gait, camp), out Ways ways)) {
						s.campWays[(gait, camp)] = ways = new Ways(us, gait, only: camp);
					}
					yield return ways.To(city);
				}
			}
		}

		private static List<City> CampsOf(Player us, List<MapUnit> pool) => AdvancedTuning.Get(us, CampsKnob) < .5 ? []
			: pool.Where(u => IsFighter(u) && u.location.cityAtTile?.owner == us).GroupBy(u => u.location.cityAtTile).Where(g => g.Count() >= Company)
				.OrderByDescending(g => g.Count()).ThenBy(g => g.Key.id.ToString()).Take(MostCamps).Select(g => g.Key).ToList();

		public const string SupplyKnob = "SupplyCare";
		private static bool MindsSupply(Player us) => AdvancedTuning.Get(us, SupplyKnob) >= .5;

		// The turns' walk beyond which it doesn't matter how far it is.
		private const float FarOff = 40;

		// How many turns on foot soldiers have to each of our cities, beyond
		// those to the one that is easiest to reach: on average, by the shields
		// the cities they come from make. A town of ours behind another civ's
		// land is no place to begin a war from, however near its neighbors are.
		private static Dictionary<City, float> Supply(Player us) {
			Dictionary<City, Dictionary<City, float>> between = WaysOf(us, Gait.Foot).Between(us);
			Dictionary<City, float> walk = us.cities.ToDictionary(c => c, _ => 0f);
			float all = 0;
			foreach ((City home, float shields) in Empire.Of(us).cities.Where(c => between.ContainsKey(c.city)).Select(c => (c.city, 1f + c.shields))) {
				all += shields;
				Dictionary<City, float> turns = new() { [home] = 0 };
				PriorityQueue<City, float> open = new();
				open.Enqueue(home, 0);
				while (open.TryDequeue(out City c, out float at)) {
					if (at > turns[c]) {
						continue;
					}
					foreach ((City n, float more) in between[c]) {
						if (at + more < turns.GetValueOrDefault(n, FarOff)) {
							turns[n] = at + more;
							open.Enqueue(n, at + more);
						}
					}
				}
				foreach (City c in us.cities) {
					walk[c] += shields * turns.GetValueOrDefault(c, FarOff);
				}
			}
			float least = walk.Values.DefaultIfEmpty(0).Min();
			return walk.ToDictionary(x => x.Key, x => (x.Value - least) / Math.Max(1, all));
		}

		// The turns to a city of someone else's for soldiers from all over our
		// country, or from our nearest city if that is not to matter.
		private static float FullDistance(Player us, City city) {
			if (!MindsSupply(us)) {
				return Distance(us, city);
			}
			State s = states.GetOrCreateValue(us);
			WaysOf(us, Gait.Foot);
			if (s.supplied == null || s.suppliedTurn != s.waysTurn) {
				s.supplied = new Ways(us, Gait.Foot, Supply(us));
				s.suppliedTurn = s.waysTurn;
			}
			return s.supplied.To(city).turns;
		}

		// The turns' walk from one of our cities to the front on its landmass:
		// to our city from which the nearest of those we fight, or mean to, are
		// reached soonest. FarOff if there is none.
		public static float WalkToFront(Player us, City city) {
			State s = states.GetOrCreateValue(us);
			Ways ways = WaysOf(us, Gait.Foot);
			// (A war may begin after the first question of the turn.)
			List<Player> foes = s.wars.Select(w => w.enemy).Append(s.next).ToList();
			if (s.walks == null || s.walksTurn != s.waysTurn || !s.walksFoes.SequenceEqual(foes)) {
				s.walks = new(ReferenceEqualityComparer.Instance);
				s.walksTurn = s.waysTurn;
				s.walksFoes = foes;
				foreach (IGrouping<int, City> land in Foes(s, us).SelectMany(p => Within(us, p)).Where(c => Distance(us, c) <= MaxDistance).GroupBy(c => c.location.continent)) {
					Reach walk = new(us, ways.To(land.OrderBy(c => Distance(us, c)).ThenBy(c => c.id.ToString()).First()).from.location, most: FarOff);
					foreach (City c in us.cities.Where(c => c.location.continent == land.Key)) {
						s.walks[c] = walk.CostOf(c.location);
					}
				}
			}
			return Math.Min(FarOff, s.walks.GetValueOrDefault(city, FarOff));
		}

		// The turns our foot soldiers need to a city of someone else's, from
		// the city of ours nearest to it.
		private static float Distance(Player us, City city) => WaysOf(us, Gait.Foot).To(city).turns;

		// Our city nearest to the tile.
		private static City NearestCity(Player us, Tile tile) {
			if (WaysOf(us, Gait.Foot).To(tile).from is City from && from.owner == us) {
				return from;
			}
			City best = null;
			int bestDistance = int.MaxValue;
			foreach (City c in us.cities) {
				if (c.location.continent == tile.continent && c.location.DistanceTo(tile) < bestDistance) {
					(best, bestDistance) = (c, c.location.DistanceTo(tile));
				}
			}
			return best;
		}
	}
}
