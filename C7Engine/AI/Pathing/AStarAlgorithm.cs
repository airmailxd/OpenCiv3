using System;
using System.Collections.Generic;
using C7GameData;

namespace C7Engine.Pathing {
	// An implementation fo the A* path searching algorithm.
	//
	// See https://en.wikipedia.org/wiki/A*_search_algorithm and
	// https://github.com/yairm210/Unciv/blob/master/core/src/com/unciv/logic/map/AStar.kt
	// for some useful details.
	//
	// Per-tile search data is kept in pooled arrays (see PathSearchContext)
	// rather than dictionaries, stale heap entries are skipped instead of
	// being re-expanded, and the (expensive) passability check runs at most
	// once per tile per search, and only for edges that would improve the
	// best known cost of the tile.
	public class AStarAlgorithm : PathingAlgorithm {
		// The unit this search was created for (see PathingAlgorithmChooser).
		// We walk the tile neighbors directly, with the same moves and costs
		// as UnitWalker, use an admissible and consistent heuristic computed
		// per search, and check passability with the unit's CanEnter* methods.
		private readonly MapUnit unit;

		// Whether AI land units' searches also use LandmarkHeuristic. Only
		// turned off by tests that compare against the plain heuristic.
		internal static bool UseLandmarks = true;

		// Added to the cost of each step onto a tile outside the unit's
		// owner's territory, so that the path keeps to our own land where
		// it can (see SettlerAI). Zero for the plain shortest path. Only
		// adding to step costs keeps the heuristic a lower bound, so the
		// paths found are still the cheapest by these costs.
		public float OutsideTerritoryCost;

		// If set, added to the cost of each step onto a tile, such as to
		// keep a settler away from enemies (see SettlerAI). Like
		// OutsideTerritoryCost, it must not be negative.
		public Func<Tile, float> StepPenalty;

		// Creates an A* search specialized for moving the given unit.
		public AStarAlgorithm(MapUnit unit) {
			this.unit = unit;
		}

		public override TilePath PathFrom(Tile start, Tile destination, MapUnit unit) {
			return PathFrom(start, destination, unit, double.PositiveInfinity);
		}

		// Like PathFrom, but gives up (returning an empty path) if the path
		// to the destination costs more than `maxCost`. The cost of a path is
		// the sum of its steps' UnitWalker.EdgeCost: the fraction of the
		// unit's movement points each step uses, capped at 1. That is close
		// to, but not the same as, the number of turns the path takes, since
		// it ignores movement points left unused at the end of a turn.
		public TilePath PathFrom(Tile start, Tile destination, MapUnit unit, double maxCost) {
			// Exit early if the AI can't possibly get there, such as when
			// starting and ending on different continents. Don't waste time
			// checking every tile on the continent just to discover the path is
			// impossible.
			if (destination == null || destination == Tile.NONE || PathingShortcuts.IsTriviallyUnreachable(start, destination, unit)) {
				return TilePath.EmptyPath(destination);
			}

			PathSearchContext ctx = PathSearchContext.Rent(start.map);
			try {
				int found = Search(ctx, start, destination, unit, maxCost);
				return found >= 0 ? ctx.MakePath(found, destination) : TilePath.EmptyPath(destination);
			} finally {
				PathSearchContext.Return(ctx);
			}
		}

		public override int FindFirstReachable(Tile start, IReadOnlyList<Tile> candidates, MapUnit unit, out TilePath path) {
			return FindFirstReachable(start, candidates, unit, null, true, out path);
		}

		public override int FindFirstReachable(Tile start, IReadOnlyList<Tile> candidates, MapUnit unit, ReachableTiles reachable, out TilePath path) {
			return FindFirstReachable(start, candidates, unit, reachable, true, out path);
		}

		// Doesn't search again for the path to a candidate that was found to
		// be reachable by a failed search for an earlier one.
		public override int FindFirstReachableIndex(Tile start, IReadOnlyList<Tile> candidates, MapUnit unit) {
			return FindFirstReachable(start, candidates, unit, null, false, out _);
		}

		private int FindFirstReachable(Tile start, IReadOnlyList<Tile> candidates, MapUnit unit, ReachableTiles reachable, bool wantPath,
				out TilePath path) {
			if (unit.IsWaterUnit() && unit.owner.PathsByExploredMap) {
				return FirstReachableByExploredMap(start, candidates, unit, wantPath, out path);
			}

			// Which water bodies a water unit can reach only depends on the
			// start, so it is worked out at most once for all the candidates.
			PathingShortcuts.WaterBodies waterBodies = null;

			path = null;

			// An earlier failed search from here already tells which tiles
			// are reachable, just as one does below.
			if (reachable != null && reachable.Knows(start, unit)) {
				int known = FirstReachableFromExpanded(reachable.search, start, candidates, 0, unit, ref waterBodies, out path);
				if (known >= 0 && path == null && wantPath) {
					path = SearchForPath(start, candidates[known], unit);
				}
				return known;
			}

			int first = -1;
			for (int i = 0; i < candidates.Count; ++i) {
				Tile c = candidates[i];
				if (c == null || c == Tile.NONE) {
					continue;
				}
				if (c == start) {
					path = TilePath.EmptyPath(start);
					return i;
				}
				if (!PathingShortcuts.IsTriviallyUnreachable(start, c, unit, ref waterBodies)) {
					first = i;
					break;
				}
			}
			if (first < 0) {
				return -1;
			}

			// Usually the best candidate is reachable, and a targeted A* search
			// finds it quickly.
			int next;
			PathSearchContext ctx = PathSearchContext.Rent(start.map);
			try {
				int found = Search(ctx, start, candidates[first], unit, double.PositiveInfinity);
				if (found >= 0) {
					path = ctx.MakePath(found, candidates[first]);
					return first;
				}

				// Otherwise the failed search has expanded every tile reachable
				// from the start, so we can tell which candidates are reachable
				// without searching for each of them.
				next = FirstReachableFromExpanded(ctx, start, candidates, first + 1, unit, ref waterBodies, out path);

				// Which tiles were reachable doesn't depend on the tile the
				// search was for (see IsReachableFromExpanded), so the caller
				// may keep it for later questions.
				if (reachable != null) {
					reachable.Dispose();
					(reachable.start, reachable.unit, reachable.search) = (start, unit, ctx);
					ctx = null;
				}
			} finally {
				if (ctx != null) {
					PathSearchContext.Return(ctx);
				}
			}

			if (next >= 0 && path == null && wantPath) {
				path = SearchForPath(start, candidates[next], unit);
			}
			return next;
		}

		// The same for ships whose paths go by what their owner has explored.
		// Whether land strips block them depends on whether the destination was
		// explored, so it takes two searches to tell which candidates they can
		// reach: a failed one for an explored tile answers for all explored
		// ones, and one for an unexplored tile for the others.
		private int FirstReachableByExploredMap(Tile start, IReadOnlyList<Tile> candidates, MapUnit ship, bool wantPath, out TilePath path) {
			PathingShortcuts.WaterBodies waterBodies = null;
			PathSearchContext toExplored = null, toUnexplored = null;
			path = null;
			try {
				for (int i = 0; i < candidates.Count; ++i) {
					Tile c = candidates[i];
					if (c == null || c == Tile.NONE) {
						continue;
					}
					if (c == start) {
						path = TilePath.EmptyPath(start);
						return i;
					}
					ref PathSearchContext failed = ref ship.owner.HasExploredTile(c) ? ref toExplored : ref toUnexplored;
					if (failed != null) {
						if (IsReachableFromExpanded(failed, start, c, ship, ref waterBodies)) {
							path = wantPath ? SearchForPath(start, c, ship) : null;
							return i;
						}
						continue;
					}
					PathSearchContext ctx = PathSearchContext.Rent(start.map);
					int found = Search(ctx, start, c, ship, double.PositiveInfinity);
					if (found >= 0) {
						path = ctx.MakePath(found, c);
						PathSearchContext.Return(ctx);
						return i;
					}
					failed = ctx;
				}
				return -1;
			} finally {
				if (toExplored != null) {
					PathSearchContext.Return(toExplored);
				}
				if (toUnexplored != null) {
					PathSearchContext.Return(toUnexplored);
				}
			}
		}

		// After a failed search, the first candidate from index `from` on
		// that is reachable, or -1. `path` is set only for the start itself.
		private int FirstReachableFromExpanded(PathSearchContext ctx, Tile start, IReadOnlyList<Tile> candidates, int from, MapUnit pathUnit,
				ref PathingShortcuts.WaterBodies waterBodies, out TilePath path) {
			path = null;
			for (int i = from; i < candidates.Count; ++i) {
				Tile c = candidates[i];
				if (c == null || c == Tile.NONE) {
					continue;
				}
				if (c == start) {
					path = TilePath.EmptyPath(start);
					return i;
				}
				if (IsReachableFromExpanded(ctx, start, c, pathUnit, ref waterBodies)) {
					return i;
				}
			}
			return -1;
		}

		// The path to a candidate known to be reachable, searched for
		// directly rather than repeating PathFrom's shortcut checks.
		private TilePath SearchForPath(Tile start, Tile destination, MapUnit pathUnit) {
			PathSearchContext ctx = PathSearchContext.Rent(start.map);
			try {
				int found = Search(ctx, start, destination, pathUnit, double.PositiveInfinity);
				return found >= 0 ? ctx.MakePath(found, destination) : TilePath.EmptyPath(destination);
			} finally {
				PathSearchContext.Return(ctx);
			}
		}

		// After an exhaustive search, returns true if a path to `c` exists:
		// either the search expanded it, or it can be entered from a tile the
		// search expanded. Intermediate tiles are always checked for peaceful
		// entry, and only the destination with CanEnterAsDestination, so the tiles
		// expanded by a failed search are exactly those reachable with
		// peaceful moves (plus the start).
		private bool IsReachableFromExpanded(PathSearchContext ctx, Tile start, Tile c, MapUnit pathUnit, ref PathingShortcuts.WaterBodies waterBodies) {
			if (PathingShortcuts.IsTriviallyUnreachable(start, c, pathUnit, ref waterBodies)) {
				return false;
			}

			int id = ctx.PeekId(c);
			if (id >= 0 && (ctx.flags[id] & PathSearchContext.CLOSED) != 0) {
				return true;
			}

			Player owner = unit.owner;
			if (!CanWalkOnto(c, owner, owner.PathsByExploredMap, unit.IsLandUnit(), unit.IsWaterUnit())) {
				return false;
			}
			bool checkStep = (unit.unitType.isWheeled || unit.IsLandUnit())
				&& !(owner.PathsByExploredMap && !owner.HasExploredTile(c));

			bool applyLandStrip = pathUnit.IsWaterUnit() && (pathUnit.owner.HasExploredTile(c) || !pathUnit.owner.PathsByExploredMap);
			bool adjacentToExpanded = false;
			foreach (Tile n in c.neighbors.Values) {
				if (n == Tile.NONE) {
					continue;
				}
				int nid = ctx.PeekId(n);
				if (nid < 0 || (ctx.flags[nid] & PathSearchContext.CLOSED) == 0) {
					continue;
				}
				if (applyLandStrip && GameMap.IsLandStrip(n, c)) {
					continue;
				}
				if (checkStep && !unit.unitType.CanMoveBetween(n, c)) {
					continue;
				}
				adjacentToExpanded = true;
				break;
			}

			return adjacentToExpanded && CanEnterAsDestination(c) && !unit.PathAvoids(c, c);
		}

		// The terrain part of UnitWalker's edge filter.
		private static bool CanWalkOnto(Tile neighbor, Player owner, bool byExploredMap, bool isLandUnit, bool isWaterUnit) {
			if (byExploredMap && !owner.HasExploredTile(neighbor)) {
				return true;
			}
			if (isLandUnit) {
				return neighbor.IsLand();
			}
			if (isWaterUnit) {
				return neighbor.IsWater() || (neighbor.cityAtTile != null && neighbor.cityAtTile.owner == owner);
			}
			return false;
		}

		// Runs the search, returning the node id of the destination, or -1 if
		// it can't be reached. The context is left as the search left it.
		private int Search(PathSearchContext ctx, Tile start, Tile destination, MapUnit pathUnit, double maxCost) {
			// TODO: the possibility here is to create a building/improvement/tech effect like "canal"
			// (much like what the Panama canal is irl) that allows that kind of movement
			bool applyLandStrip = pathUnit.IsWaterUnit()
				&& (pathUnit.owner.HasExploredTile(destination) || !pathUnit.owner.PathsByExploredMap);

			Player owner = unit.owner;
			bool byExploredMap = owner.PathsByExploredMap;
			bool isLandUnit = unit.IsLandUnit();
			bool isWaterUnit = unit.IsWaterUnit();
			float movementPoints = unit.MaxMovementPoints();
			UnitPrototype type = unit.unitType;
			// Wheeled units can only take some steps along roads (see
			// UnitPrototype.CanMoveBetween), which depends on the tile they
			// come from, so it's checked per step rather than per tile. The
			// same goes for any land unit's steps onto terrain impassable to
			// everyone, which some mods have.
			bool checkSteps = type.isWheeled || isLandUnit;

			// The heuristic is DistanceTo times the cheapest possible step,
			// which never overestimates (see MovementCostFloor), scaled down a
			// hair so that float rounding can't make it inadmissible.
			float tileFloor = MovementCostFloor.MinimumTileCost(unit, start);
			double heuristicScale = MovementCostFloor.EdgeFloor(tileFloor, movementPoints) * (1 - 1e-6);

			// For AI land units, the larger of that and the landmark bound,
			// which stays useful where railroads make steps free.
			LandmarkHeuristic.Goal landmarks = UseLandmarks ? LandmarkHeuristic.ForSearch(unit, destination, movementPoints) : null;

			bool extraCosts = OutsideTerritoryCost > 0 || StepPenalty != null;

			// Note: ctx's arrays may be reallocated by ctx.Id, so they are
			// always accessed through ctx.
			int startId = ctx.Id(start);
			ctx.cost[startId] = 0;
			ctx.open.Enqueue(new PathSearchContext.Entry(startId, 0), 0);

			while (ctx.open.TryDequeue(out PathSearchContext.Entry entry, out _)) {
				int current = entry.node;

				// Skip stale entries for tiles we've since found a cheaper way to.
				if (entry.cost > ctx.cost[current]) {
					continue;
				}

				// The heuristic is consistent, so the first time a tile is
				// expanded we already have its cheapest path.
				if ((ctx.flags[current] & PathSearchContext.CLOSED) != 0) {
					continue;
				}
				ctx.flags[current] |= PathSearchContext.CLOSED;

				Tile currentTile = ctx.TileOf(current);

				// If this is the destination, we're done.
				if (currentTile == destination) {
					return current;
				}

				double currentCost = ctx.cost[current];

				foreach (KeyValuePair<TileDirection, Tile> pair in currentTile.neighbors) {
					Tile neighbor = pair.Value;
					if (neighbor == Tile.NONE) {
						continue;
					}
					// No step costs less than nothing, so one that couldn't
					// improve on what we know isn't looked at any further.
					int id = ctx.Id(neighbor);
					byte f = ctx.flags[id];
					if ((f & PathSearchContext.CLOSED) != 0 || currentCost >= ctx.cost[id]) {
						continue;
					}

					// What doesn't depend on the tile we come from is found
					// out once per search.
					if ((f & PathSearchContext.LOOKED_UP) == 0) {
						f = LookUp(ctx, id, neighbor, owner, byExploredMap, isLandUnit, isWaterUnit);
					}
					if ((f & PathSearchContext.WALKABLE) == 0) {
						continue;
					}
					if (extraCosts && currentCost + (ctx.outside[id] + ctx.penalty[id]) >= ctx.cost[id]) {
						continue;
					}

					if (applyLandStrip && GameMap.IsLandStrip(currentTile, neighbor)) {
						continue;
					}
					if (checkSteps && (f & PathSearchContext.UNEXPLORED) == 0 && !type.CanMoveBetween(currentTile, neighbor)) {
						continue;
					}

					float edgeCost = UnitWalker.EdgeCost(owner, currentTile, pair.Key, neighbor, movementPoints, type);
					if (extraCosts) {
						edgeCost += ctx.outside[id];
						edgeCost += ctx.penalty[id];
					}
					Relax(ctx, current, id, neighbor, destination, currentCost + edgeCost, maxCost, heuristicScale, landmarks);
				}
			}

			return -1;
		}

		// Notes whether the search may walk onto the tile and whether its owner
		// has explored it, and what a step onto it costs on top of the moves.
		private byte LookUp(PathSearchContext ctx, int id, Tile tile, Player owner, bool byExploredMap, bool isLandUnit, bool isWaterUnit) {
			bool unexplored = byExploredMap && !owner.HasExploredTile(tile);
			bool walkable = unexplored || CanWalkOnto(tile, owner, false, isLandUnit, isWaterUnit);
			if (walkable) {
				ctx.outside[id] = OutsideTerritoryCost > 0 && tile.OwningPlayer() != owner ? OutsideTerritoryCost : 0;
				ctx.penalty[id] = StepPenalty?.Invoke(tile) ?? 0;
			}
			return ctx.flags[id] |= (byte)(PathSearchContext.LOOKED_UP | (walkable ? PathSearchContext.WALKABLE : 0) | (unexplored ? PathSearchContext.UNEXPLORED : 0));
		}

		private void Relax(PathSearchContext ctx, int from, int id, Tile neighbor, Tile destination, double newCost, double maxCost, double heuristicScale,
				LandmarkHeuristic.Goal landmarks) {
			// Only consider edges that improve on what we already know, and
			// only then pay for the passability check.
			if (newCost >= ctx.cost[id] || newCost > maxCost) {
				return;
			}
			if (!IsPassable(ctx, id, neighbor, destination)) {
				return;
			}

			ctx.cost[id] = newCost;
			ctx.parent[id] = from;
			double heuristic = Heuristic(neighbor, destination, heuristicScale);
			if (landmarks != null) {
				// Node ids are map indices for the map's tiles.
				heuristic = Math.Max(heuristic, landmarks.Estimate(id));
			}
			double estimate = newCost + heuristic;
			ctx.open.Enqueue(new PathSearchContext.Entry(id, newCost), estimate);
		}

		// Memoized per tile for the duration of the search.
		private bool IsPassable(PathSearchContext ctx, int id, Tile neighbor, Tile destination) {
			byte f = ctx.flags[id];
			if ((f & PathSearchContext.PASSABILITY_KNOWN) != 0) {
				return (f & PathSearchContext.PASSABLE) != 0;
			}

			bool passable = (neighbor == destination ? CanEnterAsDestination(neighbor) : unit.CanEnterPeacefully(neighbor))
				&& !unit.PathAvoids(neighbor, destination);

			ctx.flags[id] = (byte)(f | PathSearchContext.PASSABILITY_KNOWN | (passable ? PathSearchContext.PASSABLE : 0));
			return passable;
		}

		// Whether a path may end on the tile. Humans may path onto a tile that
		// would take a war declaration to enter, and are asked to confirm it,
		// but the AI never declares war by moving (Move refuses it), so for AI
		// units such a tile can't be reached.
		private bool CanEnterAsDestination(Tile tile) {
			return unit.owner.isHuman ? unit.CanEnterForcefully(tile) : unit.CanEnter(tile);
		}

		private static double Heuristic(Tile from, Tile to, double scale) {
			return scale == 0 ? 0 : from.DistanceTo(to) * scale;
		}
	}
}
