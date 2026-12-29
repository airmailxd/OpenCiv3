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
	// Scouts that walk on until there is nobody left to meet on our landmass.
	// The others look for sites for cities and hardly ever go further than some
	// 20 tiles from home: on Pangaea two of the seven civs, all of them on our
	// own land, were still strangers on turn 85 (48 maps, measured with
	// tools/ai-ladder). What each civ met is worth is told in SeaExplorers.
	//
	// They go where a stranger may live: where land is likely, by what lies
	// nearer to a tile, land that we know or water, and with room for his borders
	// among what we haven't seen.
	internal static class LandExplorers {
		private static readonly ILogger log = Log.ForContext(typeof(LandExplorers));

		public const string WalkersKnob = "Wayfarers";
		public const string FromKnob = "WayfarersFrom";

		// What touching a stranger's border is worth, beside a step through land
		// where one may live: there is a civ for each 200 tiles of land, and a
		// scout notices those within four tiles of its way.
		private const float ContactWorth = 20;
		// The odds that an unknown tile as far from known water as from known
		// land is land; they go with the square of how much further the water is
		// (fitted on 48 maps of Standard size at turns 20, 40 and 60).
		private const float LandOdds = .24f;
		// What a tile further on counts for, beside the one before it, and how
		// far we look ahead.
		private const float Further = .9f;
		private const int LookAhead = 15;
		// Where one tile is land the next is likely to be too: the odds of a way
		// over several fall more slowly than those of each would.
		private const double WayOn = .4;
		// How likely a stranger's home is there for each step from the nearest
		// tile that we know: we would have seen its borders.
		private static readonly float[] Room = [0, .15f, .4f, 1];
		// Where a civ we know lives there is less to find: within so many tiles
		// of its cities.
		private const float KnownCiv = .3f;
		private const int KnownCivTiles = 6;
		// The turns added to every trip, so that a little next door doesn't come
		// before much a few steps away.
		private const float TripTurns = 5;
		// The least a trip must bring a turn.
		private const float LeastRate = .0005f;
		// What is left of a trip's worth where another scout goes, and how near
		// that is.
		private const float SharedTrip = .3f;
		private const int SharedDistance = 8;
		// What going by a camp or an enemy counts for, in turns.
		private const float DangerTurns = 4;
		// The turns a scout keeps away from where it couldn't pass.
		private const int BlockedTurns = 5;

		private sealed class State {
			public readonly List<MapUnit> walkers = new();
			public readonly HashSet<int> seenFrom = new();
			public readonly Dictionary<int, int> blocked = new();
			// Whether the last to look found nothing left to explore.
			public bool done;
		}

		private static readonly ConditionalWeakTable<Player, State> states = new();

		public static bool On(Player us) => Broker.On(us) && AdvancedTuning.GetInt(us, WalkersKnob) > 0;

		public static bool Has(MapUnit unit) => unit.currentAI is WayfarerAI;

		// Whether all of our landmass has been seen, as far as scouts can go.
		public static bool IsDone(Player us) => states.TryGetValue(us, out State s) && s.done;

		// To everybody else it is one more explorer; its turn is played here.
		private sealed class WayfarerAI : ExplorerAI, C7GameData.UnitAI {
			public WayfarerAI(MapUnit unit) : base(new ExplorerAIData { explorer = unit, destination = unit.location }) { }

			C7GameData.UnitAI.MoveResult C7GameData.UnitAI.PlayTurnImpl(Player player, MapUnit unit) => C7GameData.UnitAI.Result.InProgress;
		}

		public static async Task PlayTurn(Player us) {
			if (!On(us)) {
				return;
			}
			State s = states.GetOrCreateValue(us);
			s.walkers.RemoveAll(u => !PlayerAI.IsStillOurs(u, us) || u.currentAI is not (WayfarerAI or RestAI));
			if (!SeaExplorers.StrangersLeft(us)) {
				foreach (MapUnit u in s.walkers) {
					u.currentAI = null;
				}
				s.walkers.Clear();
				return;
			}
			Dictionary<MapUnit, int> targets = new(ReferenceEqualityComparer.Instance);
			foreach (MapUnit walker in s.walkers.ToList()) {
				await Walk(s, us, walker, targets);
			}
			int most = AdvancedTuning.GetInt(us, WalkersKnob);
			while (s.walkers.Count < most && EngineStorage.gameData.turn >= AdvancedTuning.GetInt(us, FromKnob)) {
				// The scout that has the best way to go.
				Chart chart = new(s, us);
				MapUnit next = us.units.Where(u => u.currentAI is ExplorerAI and not WayfarerAI && IsFit(us, u)).OrderBy(u => u.id.ToString())
					.Select(u => (unit: u, trip: chart.BestTrip(u, targets.Values))).Where(c => c.trip != null).OrderByDescending(c => c.trip.rate).FirstOrDefault().unit;
				if (next == null) {
					return;
				}
				s.walkers.Add(next);
				await Walk(s, us, next, targets);
			}
		}

		private static bool IsFit(Player us, MapUnit u) => u.IsLandUnit() && !u.IsArmy() && !u.IsLoaded() && u.hitPointsRemaining > 0 && !RestAI.ShouldRest(u, us);

		private static async Task Walk(State s, Player us, MapUnit walker, Dictionary<MapUnit, int> targets) {
			if (!IsFit(us, walker)) {
				// It heals first (see RestAI).
				return;
			}
			walker.Wake();
			WayfarerAI ai = new(walker);
			walker.currentAI = ai;
			Chart chart = null;
			Trip trip = null;
			int step = 0, known = -1, refused = 0;
			while (walker.movementPoints.canMove && PlayerAI.IsStillOurs(walker, us)) {
				// It thinks again whenever it has seen something new.
				if (trip == null || step >= trip.way.Count || known != us.tileKnowledge.knownTiles.Count) {
					known = us.tileKnowledge.knownTiles.Count;
					chart = new(s, us);
					s.seenFrom.Add(chart.IndexOf(walker.location));
					trip = chart.BestTrip(walker, targets.Where(t => t.Key != walker).Select(t => t.Value));
					step = 0;
					s.done = trip == null;
					if (trip == null || trip.way.Count == 0) {
						// Nothing to find from here.
						s.walkers.Remove(walker);
						walker.currentAI = null;
						return;
					}
					targets[walker] = trip.target;
					ai.data.destination = chart.TileAt(trip.target);
					log.Debug("{Player} sends its {Unit} at {At}: {Trip}", us, walker.unitType.name, walker.location, trip);
				}
				Tile next = chart.TileAt(trip.way[step]), before = walker.location;
				if (!walker.CanEnterPeacefully(next) || !await walker.Move(before.DirectionTo(next)) || walker.location == before) {
					s.blocked[trip.way[step]] = EngineStorage.gameData.turn + BlockedTurns;
					trip = null;
					if (++refused > 3) {
						return;
					}
					continue;
				}
				s.seenFrom.Add(chart.IndexOf(walker.location));
				++step;
				if (!SeaExplorers.StrangersLeft(us)) {
					return;
				}
			}
		}

		private sealed class Trip {
			public int target;
			public List<int> way = new();
			public float rate, worth, turns;
			public string at;

			public override string ToString() => $"to {at} in {turns:0.0} turns, worth {worth:0.00}, rate {rate:0.0000}";
		}

		// What we know of the land, and where more of it may lie.
		private sealed class Chart {
			private readonly State s;
			private readonly Player us;
			private readonly GameMap map;
			private readonly SeaExplorers.Net net;
			private readonly bool[] known, walks, contact, danger;
			// How much land where a stranger may live a scout is about to pass that
			// goes on from each unknown tile, further tiles counting less.
			private readonly float[] beyond;

			public Chart(State s, Player us) {
				this.s = s;
				this.us = us;
				map = EngineStorage.gameData.map;
				net = SeaExplorers.NetOf(map);
				int count = map.tiles.Count, turn = EngineStorage.gameData.turn;
				known = new bool[count];
				walks = new bool[count];
				contact = new bool[count];
				danger = new bool[count];
				List<int> theirs = new();
				for (int i = 0; i < count; ++i) {
					Tile t = map.tiles[i];
					known[i] = us.tileKnowledge.isTileKnown(t);
					if (!known[i]) {
						continue;
					}
					walks[i] = t.IsLand() && (!t.HasCity() || t.cityAtTile.owner == us) && !t.hasBarbarianCamp && s.blocked.GetValueOrDefault(i, -1) < turn;
					Player owner = t.owningCity?.owner;
					if (SeaExplorers.IsStranger(us, owner)) {
						foreach (int n in net.near[i]) {
							contact[n] = true;
						}
					}
					if (t.HasCity() && owner != us && owner != null) {
						theirs.Add(i);
					}
					if (t.hasBarbarianCamp || t.HasCity() && owner != null && owner != us && !owner.IsAtPeaceWith(us)) {
						danger[i] = true;
						foreach (int n in net.near[i]) {
							danger[n] = true;
						}
					}
				}
				int[] toLand = net.Steps(Enumerable.Range(0, count).Where(i => known[i] && map.tiles[i].IsLand()), _ => true, LookAhead);
				int[] toWater = net.Steps(Enumerable.Range(0, count).Where(i => known[i] && !map.tiles[i].IsLand()), _ => true, LookAhead);
				int[] toThem = net.Steps(theirs, _ => true, KnownCivTiles);
				int[] toKnown = net.Steps(Enumerable.Range(0, count).Where(i => known[i]), _ => true, Room.Length - 1);
				float[] passes = new float[count], home = new float[count];
				for (int i = 0; i < count; ++i) {
					if (known[i]) {
						continue;
					}
					float ratio = Math.Min(toWater[i], LookAhead) / (float)Math.Min(toLand[i], LookAhead), odds = LandOdds * ratio * ratio;
					float land = odds / (1 + odds);
					passes[i] = (float)Math.Pow(land, WayOn);
					home[i] = land * Room[Math.Min(toKnown[i], Room.Length - 1)] * (toThem[i] <= KnownCivTiles ? KnownCiv : 1);
				}
				beyond = new float[count];
				float[] later = new float[count];
				for (int round = 0; round < LookAhead; ++round) {
					for (int i = 0; i < count; ++i) {
						if (!known[i]) {
							float next = 0;
							foreach (int n in net.near[i]) {
								next = Math.Max(next, beyond[n]);
							}
							later[i] = passes[i] * (home[i] + Further * next);
						}
					}
					(beyond, later) = (later, beyond);
				}
			}

			public int IndexOf(Tile t) => map.tileCoordsToIndex(t.XCoordinate, t.YCoordinate);
			public Tile TileAt(int i) => map.tiles[i];

			// The trip that brings the most a turn.
			public Trip BestTrip(MapUnit walker, IEnumerable<int> others) {
				List<int> elsewhere = others.ToList();
				int moves = Math.Max(1, walker.MaxMovementPoints()), count = map.tiles.Count, start = IndexOf(walker.location);
				float[] turns = new float[count];
				int[] before = new int[count];
				bool[] done = new bool[count];
				Array.Fill(turns, float.PositiveInfinity);
				turns[start] = 0;
				before[start] = -1;
				PriorityQueue<int, float> open = new();
				open.Enqueue(start, 0);
				Trip best = null;
				while (open.TryDequeue(out int at, out _)) {
					if (done[at]) {
						continue;
					}
					done[at] = true;
					if (best != null && ContactWorth / (turns[at] + TripTurns) <= best.rate) {
						break;
					}
					if (at != start) {
						float worth = contact[at] && !s.seenFrom.Contains(at) ? ContactWorth : 0;
						foreach (int n in net.near[at]) {
							worth = Math.Max(worth, beyond[n]);
						}
						if (elsewhere.Exists(o => SeaExplorers.StepsBetween(map, at, o) <= SharedDistance)) {
							worth *= SharedTrip;
						}
						float rate = worth / (turns[at] + TripTurns);
						if (rate >= LeastRate && (best == null || rate > best.rate)) {
							best = new Trip { target = at, rate = rate, worth = worth, turns = turns[at], at = map.tiles[at].ToString() };
						}
					}
					foreach (int n in net.near[at]) {
						if (walks[n] && !done[n]) {
							float there = turns[at] + Math.Min(moves, Math.Max(1, map.tiles[n].MovementCost())) / (float)moves + (danger[n] ? DangerTurns : 0);
							if (there < turns[n]) {
								turns[n] = there;
								before[n] = at;
								open.Enqueue(n, there);
							}
						}
					}
				}
				for (int at = best?.target ?? start; at != start; at = before[at]) {
					best.way.Add(at);
				}
				best?.way.Reverse();
				return best;
			}
		}
	}
}
