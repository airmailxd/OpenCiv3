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

			public Ways(Player us, Gait gait) {
				UnitPrototype type = TypeFor(gait);
				float moves = gait == Gait.Fast ? 2 : 1;
				HashSet<Tile> closed = Closed(us);
				PriorityQueue<Tile, float> open = new();
				foreach (City c in us.cities) {
					// A city in resistance is a poor place to gather.
					float start = c.resisters > 0 ? 2 : 0;
					found[c.location] = (start, c);
					open.Enqueue(c.location, start);
				}
				while (open.TryDequeue(out Tile t, out float at)) {
					(float turns, City from) = found[t];
					if (at > turns) {
						continue;
					}
					foreach ((TileDirection dir, Tile n) in t.neighbors) {
						if (n == Tile.NONE || !n.IsLand() || n.HasCity() && n.cityAtTile.owner != us || !type.CanMoveBetween(t, n) || closed.Contains(n)) {
							continue;
						}
						float then = at + UnitWalker.EdgeCost(us, t, dir, n, moves, type);
						if (n.unitsOnTile.Count > 0 && n.unitsOnTile[0].owner != us && AIFogOfWar.SeesUnitsOn(us, n)) {
							// Enemies can be fought. Strangers go on, or are enemies too
							// once we attack them. (Behind a border they had soldiers on
							// all along, every city of a civ was out of reach: an army of
							// two hundred had nobody to attack for sixty turns.)
							if (!n.unitsOnTile[0].owner.IsAtPeaceWith(us)) {
								then += 1;
							} else if (DaysForStrangers(us) <= 0) {
								continue;
							} else {
								then += at < StrangersStay ? StrangerWait : StrangerTurns;
							}
						}
						if (then > Furthest || found.TryGetValue(n, out var known) && known.turns <= then) {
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
		// Strangers so many turns down the way will have moved on before we come.
		private const float StrangersStay = 2, StrangerTurns = .5f;
		// Those nearer a stack waits for, but the less gladly the longer it has been
		// on its way. (As walls they turned it back every other day where several
		// civs fought over a neighbour's land: one of sixteen soldiers walked to and
		// fro before its own gates for a week.)
		private const float StrangerWait = 1.5f, StrangerWaitADay = .5f;

		// The way for a stack to one of the tiles, by the turns there and what
		// is added for each tile. It goes through enemies in the open, to be
		// fought, but around strangers, and rather over hills and through
		// woods than over open ground outside our land: whoever moves one tile
		// a turn loses no time by it. Null if there is none. (`wait`: what a tile
		// with strangers near by costs, in turns; 0: there is no way through.)
		private static TilePath WayThrough(Player us, Tile start, Dictionary<Tile, float> goals, MapUnit lead, Player foe = null, float wait = 0) => WayThrough(us, start, goals, lead, out _, foe, wait);

		private static TilePath WayThrough(Player us, Tile start, Dictionary<Tile, float> goals, MapUnit lead, out List<Tile> steps, Player foe = null, float wait = 0) {
			steps = new();
			float care = (float)AdvancedTuning.Get(us, TerrainKnob);
			UnitPrototype type = lead.unitType;
			float moves = Math.Max(1, lead.MaxMovementPoints()), bestTotal = float.MaxValue, least = goals.Count == 0 ? 0 : goals.Values.Min();
			Tile best = null;
			Dictionary<Tile, (float turns, Tile before)> found = new(ReferenceEqualityComparer.Instance) { [start] = (0, null) };
			HashSet<Tile> closed = Closed(us);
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
					if (n == Tile.NONE || !n.IsLand() || n.HasCity() && n.cityAtTile.owner != us || !type.CanMoveBetween(t, n) || closed.Contains(n)) {
						continue;
					}
					float then = at + UnitWalker.EdgeCost(us, t, dir, n, moves, type);
					if (n.OwningPlayer() != us) {
						then += care * Math.Max(0, .5f - (float)n.overlayTerrainType.defenseBonus.amount);
					}
					if (n.unitsOnTile.Count > 0 && n.unitsOnTile[0].owner != us && AIFogOfWar.SeesUnitsOn(us, n)) {
						bool peace = n.unitsOnTile[0].owner.IsAtPeaceWith(us);
						if (peace && n.unitsOnTile[0].owner != foe) {
							if (at < StrangersStay && wait <= 0) {
								continue;
							}
							then += at < StrangersStay ? wait : StrangerTurns;
						} else {
							// Those we are about to attack can be fought, but then
							// they are warned.
							then += FightTurns + (peace ? WarningTurns : 0);
						}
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

		private static float WaitFor(Stack k) => StrangerWait + StrangerWaitADay * Math.Max(0, Turn - k.since);

		// Whether soldiers of a civ that is neither our enemy nor the one we are
		// about to attack stand there: no one else gets onto the tile.
		private static bool HasStrangers(Player us, Tile t, Player foe) => t.unitsOnTile.Exists(u => u.owner != us && u.owner != foe && u.owner.IsAtPeaceWith(us));

		private static int DaysForStrangers(Player us) => AdvancedTuning.GetInt(us, StrangersKnob);

		// The tiles strangers have stood on for so long that no way leads over them
		// for now, as far as we know.
		private static HashSet<Tile> Closed(Player us) => (states.TryGetValue(us, out State s) ? s.closed : [])
			.Where(x => Turn < x.Value && (!AIFogOfWar.SeesUnitsOn(us, x.Key) || HasStrangers(us, x.Key, null))).Select(x => x.Key).ToHashSet();

		// Whether the stack has waited long enough for those on the next tile of its
		// way.
		private static bool IsHeldUp(Player us, Stack k, TilePath path) => path != null && path.PathLength() > 0 && k.heldBy != null && path.PeekNext() == k.heldBy
			&& DaysForStrangers(us) is int days and > 0 && Turn - k.heldSince >= days && HasStrangers(us, k.heldBy, null);

		// The way of a stack that strangers have held up for too long: around them, if
		// there is one; else over the same tile, once we are at war with them, if we
		// are strong enough for that; else none. (One Horseman of a third civ stood on
		// the only land bridge to our enemy, and ninety soldiers waited before him for
		// twenty-four turns, until the war was given up; seen with tools/ai-ladder.)
		private static TilePath PastStrangers(State s, Player us, Stack k, TilePath path, Func<TilePath> way) {
			Tile barred = k.heldBy;
			k.heldBy = null;
			// (Those on the tiles beside it have stood there as long. The enemy's own
			// it fights, unless it is on its way home.)
			Player foe = k.phase == Phase.Withdraw ? null : k.enemy;
			List<Tile> shut = new();
			TilePath around = path;
			do {
				shut.Add(around.PeekNext());
				s.closed[around.PeekNext()] = Turn + NoWayTurns;
				around = way();
			} while (around != null && around.PathLength() > 0 && HasStrangers(us, around.PeekNext(), foe));
			s.ways.Clear();
			if (around != null) {
				return around;
			}
			Player who = barred.unitsOnTile.Find(u => u.owner != us && u.owner.IsAtPeaceWith(us)).owner;
			if (k.phase == Phase.Withdraw || !MayFight(us, who) || Outmatched(us, who) || Odds(Body(k, us), DefendersOn(us, barred, who)) < BreakThrough) {
				log.Information("{Player} has waited for {Strangers} at {Tile} long enough", us, who, barred);
				return null;
			}
			log.Information("{Player} declares war on {Strangers}, who bar the only way to {City} at {Tile}", us, who, k.target.name, barred);
			shut.ForEach(t => s.closed.Remove(t));
			Begin(s, us, who);
			return path;
		}

		// The way to the best tile to attack the target from: near, good to
		// defend, and not across a river.
		private static TilePath WayTo(Player us, Stack k, MapUnit lead) {
			Dictionary<Tile, float> goals = new(ReferenceEqualityComparer.Instance);
			foreach (Tile t in k.target.location.neighbors.Values) {
				if (t != Tile.NONE && t.IsLand() && !t.HasCity() && (!HasStrangers(us, t, k.enemy) || k.at.DistanceTo(t) > StrangersStay)) {
					goals[t] = 1.5f - Math.Min(1.5f, (float)t.overlayTerrainType.defenseBonus.amount * 2) + (CombatAI.CrossesRiver(t, k.target.location) ? 1.5f : 0);
				}
			}
			return WayThrough(us, k.at, goals, lead, k.enemy, WaitFor(k));
		}

		// Worked out again after so many turns, or when we have won or lost a
		// city.
		private const int WaysTurns = 3;

		private static Ways WaysOf(Player us, Gait gait) {
			State s = states.GetOrCreateValue(us);
			if (Turn - s.waysTurn >= WaysTurns || Turn < s.waysTurn || !s.waysFrom.SetEquals(us.cities)) {
				s.ways.Clear();
				s.waysTurn = Turn;
				s.waysFrom.Clear();
				s.waysFrom.UnionWith(us.cities);
			}
			if (!s.ways.TryGetValue(gait, out Ways ways)) {
				s.ways[gait] = ways = new Ways(us, gait);
			}
			return ways;
		}

		// The turns' walk beyond which it doesn't matter how far it is.
		private const float FarOff = 40;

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

		// The longest march we send a stack on: the near cities come first, and once
		// they are ours the others are near. Beyond the usual limit only a turn
		// further than to the nearest that no stack is after yet. (Those left over
		// used to wait until that one had fallen. As they go on to the next, two
		// towns more were ours on turn 200, of 43: 256 games on the project owner's
		// own maps.)
		private static float LongestMarch(State s, Player us, List<City> open) {
			float most = (float)AdvancedTuning.Get(us, NearKnob);
			return most <= 0 ? MaxDistance : Math.Clamp(open.Select(c => Distance(us, c)).DefaultIfEmpty(0).Min() + 1, most, MaxDistance);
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
