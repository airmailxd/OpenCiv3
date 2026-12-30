using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using C7Engine.AI.UnitAI;
using C7GameData;
using Serilog;

namespace C7Engine.AI.Advanced {
	// Boats that look for the civs we haven't met. Every civ we know makes the
	// techs it has cheaper for us, and has others to trade: with all of them
	// met by turn 100 the Advanced AI knew seven techs more at turn 200 on
	// Continents, and won far more often (measured with tools/ai-ladder on
	// Demigod).
	//
	// As a player does, they follow the coasts first and then go out to sea,
	// where a boat may sink each night (see MapUnit_Sinking.cs). What it has
	// seen until then stays known, so the next one goes further. And they read
	// the water: Coast lies only next to land, Sea mostly two tiles from it and
	// Ocean never within two (counted on 48 maps of Standard size), so Sea with
	// no land that we know of beside it means land beyond.
	internal static class SeaExplorers {
		private static readonly ILogger log = Log.ForContext(typeof(SeaExplorers));

		public const string BoatsKnob = "Boats";
		public const string FromKnob = "BoatsFrom";
		public const string WorthKnob = "BoatWorth";

		// How often a tile is land with strangers on it, by its steps from all land
		// we know (24 Continents maps of Standard size at turns 60 and 85): two
		// continents are seldom near each other, and they stretch from north to
		// south.
		private static readonly float[] Shares = [0, 0, 0, .003f, .01f, .015f, .015f, .02f, .035f, .07f, .1f, .155f, .2f, .26f, .3f, .33f, .355f, .38f, .4f, .42f, .5f];
		// What is left of that on a Pangaea while there is land to explore.
		private const float PangaeaShare = .2f;
		// Land comes in pieces: the more tiles in sight may each be land, the more
		// often one of them is, but so many count for one.
		private const float TilesALand = 10;
		// The odds that an unknown tile as far from known water as from known land
		// is more of that land (see LandExplorers).
		private const float LandOdds = .24f;
		// How often land that the water tells of has strangers, and how often one
		// more stretch of a shore that isn't ours.
		private const float HintShare = .6f, ShoreShare = .15f;
		// The same for our own coast, which may lead to where the sea is narrow.
		private const float CoastShare = .06f;
		// How far the open sea is looked over.
		private const int LookAhead = 24;
		// The moves of a boat fit for the open sea, and how many we keep until we
		// can build one: mostly they follow the coasts.
		private const int SeaMoves = 3, SmallBoats = 2;
		// The turns a boat keeps away from where it couldn't pass.
		private const int BlockedTurns = 10;
		// What a night at even odds of sinking counts for when a way is chosen,
		// in turns.
		private const float NightTurns = 6;
		// What a turn of a boat and one that is lost are worth, beside finding a
		// stranger: sixty turns, or sixteen boats.
		private const float TurnPrice = .015f, BoatPrice = .06f;
		// What a turn that it takes to build one counts for, beside one at sea.
		private const float WaitTurn = .33f;
		// The least a trip must be worth to a boat, and to build one, and the
		// furthest it may go.
		private const float LeastTrip = -.15f;
		private const float LeastNew = 0, MostTurns = 40;
		// What is left of a trip's worth where another boat goes, and how near
		// that is.
		private const float SharedTrip = .3f;
		private const int SharedDistance = 5;
		// How much less another boat is worth after each we lost.
		private const float LossDiscount = .97f;
		// The chance that a boat that comes through finds someone later on.
		private const float LaterChance = .2f;
		// How much less a boat is worth for each turn it needs more than another.
		private const float LaterTurn = .97f;

		private sealed class State {
			public readonly List<MapUnit> boats = new();
			// Where our boats have looked from, and where they couldn't pass and
			// until when they don't try again.
			public readonly HashSet<int> seenFrom = new();
			public readonly Dictionary<int, int> blocked = new();
			public int lost, missing;
			// How likely the next boat finds someone from each port.
			public readonly Dictionary<(City city, UnitPrototype type), float> ports = new();
		}

		private static readonly ConditionalWeakTable<Player, State> states = new();

		public static bool On(Player us) => Broker.On(us) && AdvancedTuning.GetInt(us, BoatsKnob) > 0;

		// The civs in the game we haven't met.
		public static bool StrangersLeft(Player us) => EngineStorage.gameData.players.Exists(p => IsStranger(us, p));

		internal static bool IsStranger(Player us, Player p) => p != null && p != us && !p.IsIndependent && !p.defeated && p.cities.Count > 0 && !us.playerRelationships.ContainsKey(p.id);

		// Whether it is one of ours that is out looking. (Conquest has other work
		// for transports.)
		public static bool Has(MapUnit unit) => unit.currentAI is BoatAI;

		// A boat's turn is played here, so there is nothing left to do for it.
		private sealed class BoatAI : C7GameData.UnitAI {
			C7GameData.UnitAI.MoveResult C7GameData.UnitAI.PlayTurnImpl(Player player, MapUnit unit) => C7GameData.UnitAI.Result.InProgress;

			public string SummarizePlan() => "looks for other civs";

			public void UpdateOnDeath() { }
		}

		public static async Task PlayTurn(Player us) {
			if (!On(us)) {
				return;
			}
			State s = states.GetOrCreateValue(us);
			s.lost += s.boats.RemoveAll(b => !PlayerAI.IsStillOurs(b, us));
			s.ports.Clear();
			if (!StrangersLeft(us)) {
				await Retire(s, us);
				return;
			}
			int most = us.cities.Exists(c => c.location.NeighborsOcean() && c.ListProductionOptions(EngineStorage.gameData).OfType<UnitPrototype>().Any(u => IsBoat(u) && u.movement >= SeaMoves))
				? AdvancedTuning.GetInt(us, BoatsKnob) : Math.Min(SmallBoats, AdvancedTuning.GetInt(us, BoatsKnob));
			s.boats.RemoveAll(b => b.currentAI is FerryAI or WarCampaign.MemberAI || b.PassengerCount() > 0);
			foreach (MapUnit u in us.units.Where(u => IsFree(us, u)).OrderByDescending(u => u.MaxMovementPoints()).ThenBy(u => u.id.ToString()).ToList()) {
				if (s.boats.Count < most && !s.boats.Contains(u)) {
					s.boats.Add(u);
				}
			}
			Dictionary<MapUnit, int> targets = new(ReferenceEqualityComparer.Instance);
			foreach (MapUnit boat in s.boats.ToList()) {
				await Sail(s, us, boat, targets);
			}
			s.missing = most - s.boats.Count;
			log.Debug("{Player} has {Boats} of {Most} boats out, {Idle} idle ships, {Others} at other work", us, s.boats.Count, most,
				us.units.Count(u => !s.boats.Contains(u) && IsFree(us, u)), string.Join(", ", us.units.Where(u => u.IsWaterUnit() && !s.boats.Contains(u) && !IsFree(us, u)).GroupBy(u => u.currentAI?.GetType().Name ?? "none").Select(g => $"{g.Count()} {g.Key}")));
			if (s.missing > 0 && EngineStorage.gameData.turn >= AdvancedTuning.GetInt(us, FromKnob)) {
				FindPorts(s, us, targets);
			}
		}

		// A ship with nothing else to do.
		internal static bool IsFree(Player us, MapUnit u) => u.IsWaterUnit() && !u.IsArmy() && !u.IsLoaded() && u.PassengerCount() == 0 && !NavalAI.IsWarship(u)
			&& u.currentAI is not (FerryAI or WarCampaign.MemberAI) && (!SeaRoutes.IsTransport(u) || FerryAI.SettlerWaitingForTransport(u, us) == null);

		// With everyone met the boats that carry nobody cost only their pay.
		private static async Task Retire(State s, Player us) {
			foreach (MapUnit boat in s.boats.ToList()) {
				(int total, int allowed, int cost) = us.TotalUnitsAllowedUnitsAndSupportCost();
				boat.currentAI = null;
				if (!SeaRoutes.IsTransport(boat) && total > allowed && cost > 0) {
					await boat.Disband();
				}
			}
			s.boats.Clear();
		}

		////////////////////////////////////////////////////////////////////
		// Building them

		// What the ship is worth to a city that can build it.
		public static float WorthOf(Player us, City city, UnitPrototype ship) {
			return On(us) && states.TryGetValue(us, out State s) && s.ports.TryGetValue((city, ship), out float chance)
				? (float)AdvancedTuning.Get(us, WorthKnob) * chance * MathF.Pow(LossDiscount, s.lost) : 0;
		}

		private static bool IsBoat(UnitPrototype u) => u.IsSeaUnit() && !u.isArmy && !NavalAI.IsWarship(u) && u.populationCost == 0;

		// Whether a city at work on it makes a boat, and how many more we want.
		public static bool IsBoat(Player us, UnitPrototype ship) => On(us) && states.TryGetValue(us, out State s) && s.ports.Keys.Any(p => p.type == ship);

		public static int Missing(Player us) => On(us) && states.TryGetValue(us, out State s) && s.ports.Count > 0 ? s.missing : 0;

		// How soon a boat from each port would find something, beside the best: a
		// small one is built sooner, a fast one crosses the open sea in fewer
		// nights.
		private static void FindPorts(State s, Player us, Dictionary<MapUnit, int> targets) {
			List<(City city, UnitPrototype type)> ports = new();
			foreach (City c in us.cities.Where(c => c.location.NeighborsOcean())) {
				ports.AddRange(c.ListProductionOptions(EngineStorage.gameData).OfType<UnitPrototype>()
					.Where(IsBoat).Select(u => (c, u)));
			}
			if (ports.Count == 0) {
				return;
			}
			Chart chart = new(s, us);
			foreach (IGrouping<UnitPrototype, City> kind in ports.GroupBy(p => p.type, p => p.city)) {
				MapUnit boat = kind.Key.GetInstance(ID.None(kind.Key.name), kind.Key, us, location: kind.First().location);
				int cost = us.ShieldCost(kind.Key), moves = Math.Max(1, boat.MaxMovementPoints());
				float Wait(City c) => Math.Clamp(MathF.Ceiling((cost - c.shieldsStored) / Math.Max(1f, c.CurrentProductionYield().useful)), 1, 20);
				Trip trip = chart.BestTrip(boat, kind.Select(c => (chart.IndexOf(c.location), moves, Wait(c), c)), targets.Values);
				if (trip == null || trip.value < LeastNew) {
					continue;
				}
				float chance = Math.Min(1, trip.survival * trip.worth + trip.after * LaterChance);
				s.ports[(trip.port, kind.Key)] = chance;
				log.Debug("{Player} wants a {Ship} from {City}, {Lost} lost: {Trip}", us, kind.Key.name, trip.port.name, s.lost, trip);
				// The others go there too, or find something else on the way.
				int[] steps = chart.StepsTo(trip.target);
				foreach (City c in kind) {
					int way = steps[chart.IndexOf(c.location)];
					if (c != trip.port && way < int.MaxValue) {
						s.ports[(c, kind.Key)] = chance * MathF.Pow(LaterTurn, Math.Max(0, Wait(c) + way / (float)moves - trip.days - Wait(trip.port)));
					}
				}
			}
		}

		////////////////////////////////////////////////////////////////////
		// Sailing them

		private static async Task Sail(State s, Player us, MapUnit boat, Dictionary<MapUnit, int> targets) {
			boat.Wake();
			boat.currentAI = new BoatAI();
			int refused = 0;
			Chart chart = null;
			Trip trip = null;
			int step = 0, known = -1;
			while (boat.movementPoints.canMove && PlayerAI.IsStillOurs(boat, us)) {
				// It thinks again whenever it has seen something new.
				if (trip == null || step >= trip.way.Count || known != us.tileKnowledge.knownTiles.Count) {
					known = us.tileKnowledge.knownTiles.Count;
					chart = new(s, us);
					s.seenFrom.Add(chart.IndexOf(boat.location));
					trip = chart.BestTrip(boat, [(chart.IndexOf(boat.location), Math.Max(1, (int)boat.movementPoints.remaining), 0f, null)], targets.Where(t => t.Key != boat).Select(t => t.Value));
					step = 0;
					if (trip == null) {
						// Nothing to find from here.
						log.Debug("{Player} finds nothing for its {Ship} at {At}", us, boat.unitType.name, boat.location);
						s.boats.Remove(boat);
						boat.currentAI = null;
						return;
					}
					targets[boat] = trip.target;
					log.Debug("{Player} sends its {Ship} at {At}: {Trip}", us, boat.unitType.name, boat.location, trip);
				}
				if (step >= trip.way.Count || trip.way[step] < 0) {
					// It waits for the morning.
					return;
				}
				Tile next = chart.TileAt(trip.way[step]);
				if (!boat.CanEnterPeacefully(next)) {
					s.blocked[trip.way[step]] = EngineStorage.gameData.turn + BlockedTurns;
					trip = null;
					if (++refused > 8) {
						return;
					}
					continue;
				}
				Tile before = boat.location;
				if (!await boat.Move(before.DirectionTo(next)) || boat.location == before) {
					s.blocked[trip.way[step]] = EngineStorage.gameData.turn + BlockedTurns;
					return;
				}
				s.seenFrom.Add(chart.IndexOf(boat.location));
				++step;
				if (!StrangersLeft(us)) {
					return;
				}
			}
		}

		// Where a boat goes: the way there, tile by tile with -1 for a night, and
		// what it is about to bring a turn.
		private sealed class Trip {
			public int target;
			public List<int> way = new();
			public City port;
			public float value, worth, survival, after;
			public int days;
			public string at;

			public override string ToString() => $"to {at} in {days} days, worth {worth:0.000}, {survival:0.00} to get there, value {value:0.000}";
		}

		// The tiles next to each and those at two steps, by their index.
		internal sealed class Net {
			public readonly int[][] near, ring;

			public Net(GameMap map) {
				near = map.tiles.Select(t => t.neighbors.Values.Where(n => n != Tile.NONE).Select(n => map.tileCoordsToIndex(n.XCoordinate, n.YCoordinate)).ToArray()).ToArray();
				ring = new int[near.Length][];
				for (int i = 0; i < near.Length; ++i) {
					HashSet<int> beyond = near[i].SelectMany(n => near[n]).ToHashSet();
					beyond.ExceptWith(near[i]);
					beyond.Remove(i);
					ring[i] = beyond.Order().ToArray();
				}
			}

			// How many steps it is to each tile from the nearest of some, over
			// tiles that allow it.
			public int[] Steps(IEnumerable<int> from, Func<int, bool> over, int most = int.MaxValue) {
				int[] steps = new int[near.Length];
				Array.Fill(steps, int.MaxValue);
				Queue<int> open = new();
				foreach (int i in from) {
					steps[i] = 0;
					open.Enqueue(i);
				}
				while (open.TryDequeue(out int i)) {
					if (steps[i] >= most) {
						continue;
					}
					foreach (int n in near[i]) {
						if (steps[n] == int.MaxValue && over(n)) {
							steps[n] = steps[i] + 1;
							open.Enqueue(n);
						}
					}
				}
				return steps;
			}
		}

		private static readonly ConditionalWeakTable<GameMap, Net> nets = new();

		internal static Net NetOf(GameMap map) => nets.GetValue(map, m => new Net(m));

		internal static int StepsBetween(GameMap map, int a, int b) {
			Tile s = map.tiles[a], t = map.tiles[b];
			return (Math.Abs(map.CalculateXDelta(s.XCoordinate, t.XCoordinate)) + Math.Abs(s.YCoordinate - t.YCoordinate) + 1) / 2;
		}

		// What we know of the seas, and where land may lie that we don't.
		private sealed class Chart {
			private readonly State s;
			private readonly GameMap map;
			private readonly Net net;
			private readonly bool[] known, sails;
			// How likely strangers live on each unknown tile, how likely it is a
			// boat can go there, and how likely it finds someone from any tile with
			// what it sees there.
			private readonly float[] likely, opens, finds;
			// Of each unknown tile: whether it could be land, and how much the
			// water we know tells of land there.
			private readonly bool[] maybe;
			private readonly float[] hint;
			// The water next to what a stranger owns.
			private readonly bool[] contact;
			// The land we know that, as far as we know, isn't joined to ours.
			private readonly bool[] other;

			public Chart(State s, Player us) {
				this.s = s;
				map = EngineStorage.gameData.map;
				net = NetOf(map);
				int count = map.tiles.Count;
				known = new bool[count];
				sails = new bool[count];
				maybe = new bool[count];
				hint = new float[count];
				contact = new bool[count];
				for (int i = 0; i < count; ++i) {
					Tile t = map.tiles[i];
					known[i] = us.tileKnowledge.isTileKnown(t);
					sails[i] = known[i] && (t.HasCity() ? t.cityAtTile.owner == us : t.IsWater()) && s.blocked.GetValueOrDefault(i, -1) < EngineStorage.gameData.turn;
				}
				for (int i = 0; i < count; ++i) {
					Tile t = map.tiles[i];
					if (known[i]) {
						if (IsStranger(us, t.owningCity?.owner)) {
							foreach (int n in net.near[i]) {
								contact[n] = true;
							}
						}
						continue;
					}
					maybe[i] = !net.near[i].Any(n => known[n] && (map.tiles[n].baseTerrainType.IsSea || map.tiles[n].baseTerrainType.IsOcean))
						&& !net.ring[i].Any(n => known[n] && map.tiles[n].baseTerrainType.IsOcean);
				}
				int[] toLand = net.Steps(Enumerable.Range(0, count).Where(i => known[i] && map.tiles[i].IsLand()), _ => true, Shares.Length - 1);
				int[] toWater = net.Steps(Enumerable.Range(0, count).Where(i => known[i] && !map.tiles[i].IsLand()), _ => true, Shares.Length - 1);
				float overseas = map.generation?.landform == "Pangaea" && !LandExplorers.IsDone(us) ? PangaeaShare : 1;
				likely = new float[count];
				opens = new float[count];
				for (int i = 0; i < count; ++i) {
					if (!known[i]) {
						int land = Math.Min(toLand[i], Shares.Length - 1);
						float polar = Math.Abs(map.tiles[i].YCoordinate * 2f / map.numTilesTall - 1);
						likely[i] = maybe[i] ? Shares[land] * overseas * Math.Clamp((.85f - polar) * 3, .01f, 1) : 0;
						float ratio = Math.Min(toWater[i], Shares.Length - 1) / (float)Math.Max(1, land);
						opens[i] = 1 / (1 + LandOdds * ratio * ratio);
					}
				}
				for (int i = 0; i < count; ++i) {
					TerrainType water = map.tiles[i].baseTerrainType;
					if (!known[i] || !water.IsWater || water.IsOcean || map.tiles[i].isFreshWater || toLand[i] <= (water.IsSea ? 2 : 1)) {
						continue;
					}
					// The nearer it is to land we know, the likelier it is only
					// more of the same coast.
					float sure = toLand[i] >= NewLand ? 1 : !water.IsSea ? .05f : toLand[i] > 3 ? .5f : .15f;
					int[] where = (water.IsSea ? net.ring[i] : net.near[i]).Where(n => !known[n] && maybe[n]).ToArray();
					foreach (int n in where) {
						hint[n] = Math.Min(1, hint[n] + sure / where.Length);
					}
				}
				int[] ours = net.Steps(us.cities.Select(c => IndexOf(c.location)), n => known[n] && map.tiles[n].IsLand());
				other = new bool[count];
				for (int i = 0; i < count; ++i) {
					other[i] = known[i] && map.tiles[i].IsLand() && ours[i] == int.MaxValue;
				}
				finds = new float[count];
				for (int i = 0; i < count; ++i) {
					if (known[i] && !sails[i]) {
						continue;
					}
					float told = hint[i], sum = likely[i];
					foreach (int n in net.near[i]) {
						told += hint[n];
						sum += likely[n];
					}
					foreach (int n in net.ring[i]) {
						told += hint[n];
						sum += likely[n];
					}
					finds[i] = 1 - (1 - HintShare * Math.Min(1, told)) * MathF.Exp(-sum / TilesALand);
				}
			}

			// From how far from all land we know, in tiles, water that tells of
			// land tells of another one.
			private const int NewLand = 5;

			public int IndexOf(Tile t) => map.tileCoordsToIndex(t.XCoordinate, t.YCoordinate);
			public Tile TileAt(int i) => map.tiles[i];

			// How likely a boat finds strangers that goes on over the open sea from
			// each unknown tile, less what that costs, if it makes so many moves a
			// turn and lasts another tile with the given chance.
			private float[] Beyond(int moves, float lasts) {
				float[] now = new float[known.Length], next = new float[known.Length];
				List<int> unknown = Enumerable.Range(0, known.Length).Where(i => !known[i]).ToList();
				for (int round = 0; round < LookAhead; ++round) {
					float change = 0;
					foreach (int i in unknown) {
						float on = 0;
						foreach (int n in net.near[i]) {
							on = Math.Max(on, now[n]);
						}
						next[i] = opens[i] * (finds[i] + (1 - finds[i]) * GoingOn(on, moves, lasts));
						change = Math.Max(change, next[i] - now[i]);
					}
					(now, next) = (next, now);
					if (change < .001f) {
						break;
					}
				}
				return now;
			}

			private static float GoingOn(float next, int moves, float lasts) => Math.Max(0, lasts * next - TurnPrice / moves - PriceOf(moves) * (1 - lasts));

			// A boat with fewer moves is a smaller one.
			private static float PriceOf(int moves) => moves < SeaMoves ? BoatPrice / 2 : BoatPrice;

			// The same from a tile we know.
			private float WorthOf(int at, float[] beyond, int moves, float lasts, List<int> others) {
				if (s.seenFrom.Contains(at)) {
					return 0;
				}
				float worth = contact[at] ? 1 : finds[at];
				if (!contact[at]) {
					float on = 0;
					int land = 0;
					bool shore = false;
					foreach (int n in net.near[at].Concat(net.ring[at])) {
						land += !known[n] && maybe[n] ? 1 : 0;
						shore |= other[n];
					}
					foreach (int n in net.near[at]) {
						on = known[n] ? on : Math.Max(on, beyond[n]);
					}
					// Another shore is followed.
					worth += (shore ? ShoreShare : CoastShare) * Math.Min(1, land / 3f);
					worth = Math.Min(1, worth) + (1 - Math.Min(1, worth)) * GoingOn(on, moves, lasts);
				}
				return others.Exists(o => StepsBetween(map, at, o) <= SharedDistance) ? worth * SharedTrip : worth;
			}

			// The trip that is worth the most from any of the places: with
			// the moves left there, the turns until the boat can start and the
			// port it is from.
			public Trip BestTrip(MapUnit boat, IEnumerable<(int tile, int left, float wait, City port)> from, IEnumerable<int> others) {
				int moves = Math.Max(1, boat.MaxMovementPoints()), wide = moves + 1, count = map.tiles.Count * wide;
				double sinks = MapUnit.SinkChanceFor(boat.owner);
				// A night on the open sea, beside one at even odds.
				float night = (float)(Math.Log(1 - sinks) / Math.Log(.5)), lasts = MathF.Pow(.5f, night / moves);
				float[] beyond = Beyond(moves, lasts);
				bool[] risky = new bool[map.tiles.Count];
				for (int i = 0; i < risky.Length; ++i) {
					risky[i] = sails[i] && !map.tiles[i].HasCity() && boat.IsUnsafeWater(map.tiles[i]);
				}
				int[] home = StepsToSafety(risky, moves);
				float[] cost = new float[count], days = new float[count], nights = new float[count];
				int[] before = new int[count];
				Array.Fill(cost, float.PositiveInfinity);
				bool[] done = new bool[count], looked = new bool[map.tiles.Count];
				City[] ports = new City[count];
				PriorityQueue<int, float> open = new();
				foreach ((int tile, int left, float wait, City port) in from) {
					int at = tile * wide + Math.Min(left, moves);
					if (wait * WaitTurn < cost[at]) {
						cost[at] = days[at] = wait * WaitTurn;
						before[at] = -1;
						ports[at] = port;
						open.Enqueue(at, cost[at]);
					}
				}
				List<int> elsewhere = others.ToList();
				Trip best = null;
				int end = -1;
				while (open.TryDequeue(out int at, out float reached)) {
					if (done[at] || reached > cost[at]) {
						continue;
					}
					done[at] = true;
					if (cost[at] > MostTurns || best != null && 1 - TurnPrice * (cost[at] + 1) <= best.value) {
						break;
					}
					int tile = at / wide, left = at % wide;
					if (!looked[tile]) {
						looked[tile] = true;
						float worth = before[at] < 0 ? 0 : WorthOf(tile, beyond, moves, lasts, elsewhere);
						if (worth > 0) {
							float there = MathF.Pow(.5f, nights[at]), after = risky[tile] && home[tile] > left ? there * MathF.Pow(.5f, night) : there;
							float value = worth * there - TurnPrice * (days[at] + 1) - PriceOf(moves) * (1 - after);
							if (value > (best?.value ?? LeastTrip)) {
								best = new Trip { target = tile, port = ports[at], value = value, worth = worth, survival = there, after = after, days = (int)days[at], at = map.tiles[tile].ToString() };
								end = at;
							}
						}
					}
					void Reach(int to, float price, float day, float risk) {
						if (!done[to] && cost[at] + price < cost[to]) {
							cost[to] = cost[at] + price;
							days[to] = days[at] + day;
							nights[to] = nights[at] + risk;
							before[to] = at;
							ports[to] = ports[at];
							open.Enqueue(to, cost[to]);
						}
					}
					if (left < moves) {
						float risk = risky[tile] ? night : 0;
						Reach(tile * wide + moves, 1 + NightTurns * risk, 1, risk);
					}
					if (left > 0) {
						foreach (int n in net.near[tile]) {
							if (sails[n]) {
								Reach(n * wide + left - 1, .01f, 0, 0);
							}
						}
					}
				}
				for (int at = end; at >= 0 && before[at] >= 0; at = before[at]) {
					best.way.Add(before[at] / wide == at / wide ? -1 : at / wide);
				}
				best?.way.Reverse();
				return best;
			}

			// How many steps it is from each place boats can go to the tile.
			public int[] StepsTo(int target) => net.Steps([target], n => sails[n]);

			// How far it is from each tile to water where a boat is safe, up to
			// the given number of steps.
			private int[] StepsToSafety(bool[] risky, int most) => net.Steps(Enumerable.Range(0, risky.Length).Where(i => sails[i] && !risky[i]), n => sails[n], most);
		}
	}
}
