using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using C7GameData;

namespace C7Engine.AI.Advanced {
	// How soon the soldiers of others could be in each of our towns.
	//
	// "Interior cities surrounded by multiple other cities don't really need a
	// defender. Keep track of the tech level of all the civs and the highest
	// movement unit available to gauge the threat on a given city" (the project
	// owner, 2026-12-30). On our land they walk: they can't use our roads. So
	// the fastest soldier anyone near us knows how to make sets how deep a town
	// has to lie for him to spend a night on our land before he is there, where
	// we see him, and a guard comes by road or rail.
	internal static partial class Garrisons {
		// How many turns off the first of them must be for a town to need no guard
		// of its own, until we know railroads; 0: every town has one.
		public const string BareKnob = "BareTowns";
		// Whether, while barbarians may still come, it must be able to make one in
		// time as well.
		public const string RaidKnob = "RaidGuards";

		// Whether the town can do without a guard: no one could be there before one
		// comes from the next town. The capital, a town that resists, and one that
		// soldiers could land at always keep one. (But none is kept so that a town
		// doesn't go over to a neighbour of more culture: a soldier lowers the chance
		// of that by one part in 500 to 8,000 a turn, see CultureFlip. With such
		// guards we had 1.5 towns less of 38 on turn 200: 340 games on the project
		// owner's own maps.)
		private static bool NeedsNone(CityFacts c) => c.EnemiesNear == 0 && c.SoldiersNear == 0 && !c.city.IsCapital() && !c.city.IsInResistance
			&& IsDeep(c.empire, c.city.location) && MakesOneInTime(c);

		// Whether the town could make a guard once it sees raiders coming, should
		// there still be land for them to come from. (As long as the empire is small
		// nobody comes from the next town: India's three stood bare from turn 24 to
		// 42 while its one Warrior went scouting, and barbarians killed a settler in
		// one and a worker in another; seen with tools/ai-ladder --like.)
		private static bool MakesOneInTime(CityFacts c) {
			Player us = c.empire.player;
			Reach reach = Reach.Of(us);
			if (AdvancedTuning.Get(us, RaidKnob) < .5 || !reach.HasRaiders(c.city.location.continent)) {
				return true;
			}
			return (reach.TurnsTo(c.city) - 2) * c.shields >= c.empire.PriceOfGuard;
		}

		// For the logs: what each town keeps its guards for.
		private static void LogPosts(Player player, Plan plan) {
			if (!log.IsEnabled(Serilog.Events.LogEventLevel.Debug)) {
				return;
			}
			Empire empire = Empire.Of(player);
			bool ships = empire.Rivals.Any(empire.HasTransports);
			string Why(CityFacts c) => c.city.IsCapital() ? "capital" : c.EnemiesNear > 0 ? "enemies near" : c.SoldiersNear > 0 ? "strangers near" : c.city.IsInResistance ? "resists"
				: !MakesOneInTime(c) ? "raiders" : Reach.Of(player).TurnsTo(c.city) < 2 ? "a turn off" : ships && c.city.location.NeighborsOcean() ? "coast"
				: KeepsOrder(c) ? "order" : "nothing";
			(int total, int allowed, int cost) = player.TotalUnitsAllowedUnitsAndSupportCost();
			ILookup<Tile, MapUnit> posts = plan.posts.ToLookup(p => p.Value, p => p.Key);
			log.Debug("{Player} pays {Cost} for {Total} units, {Allowed} are free. Towns by what they need a guard for, and the guards they have: {Towns}. {Lent} lent, {Reserves} in reserve, {Free} with no post", player, cost, total, allowed,
				string.Join("; ", empire.cities.GroupBy(Why).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()}: {string.Join(", ", g.SelectMany(c => posts[c.city.location]).GroupBy(u => u.unitType.name).Select(u => $"{u.Count()} {u.Key}"))}")),
				plan.lent.Count, plan.reserves.Count, string.Join(", ", player.units.Where(u => Empire.IsSoldier(u.unitType) && !Empire.IsSiege(u.unitType) && !plan.posts.ContainsKey(u)).GroupBy(u => $"{u.unitType.name} {u.currentAI?.GetType().Name}").Select(g => $"{g.Count()} {g.Key}")));
		}

		// The turns until the first soldier of others could be in the town: 1 if on
		// their next turn.
		internal static int TurnsOff(Player us, City city) => Reach.Of(us).TurnsTo(city);

		// Whether no soldier of another civ can be at the place for so many turns,
		// by land or by sea.
		//
		// (Nothing is deep any more once there are railroads: whoever takes one
		// town is in the next on the same turn. And by then towns pay for their
		// guards, who count for the strength we go to war with: without them the
		// civ thought itself weaker than it was, waited longer and took a town less
		// by turn 240; 318 games from turn 200 on.)
		internal static bool IsDeep(Empire empire, Tile tile) {
			Player us = empire.player;
			int turns = AdvancedTuning.GetInt(us, BareKnob);
			if (turns <= 0 || !tile.IsLand() || HasRailroads(us)) {
				return false;
			}
			List<Player> strangers = empire.Rivals.Where(p => !empire.IsTied(p) || Empire.IsPerson(p)).ToList();
			if (tile.NeighborsOcean() && strangers.Exists(empire.HasTransports)) {
				return false;
			}
			// (A person takes one town after another in a single turn, by the roads
			// of those already taken. With a right of passage they ride by our own to
			// the next tile, and declare war there. And with ships they can land
			// wherever nobody stands.)
			Reach reach = Reach.Of(us);
			List<Player> people = strangers.Where(p => Empire.IsPerson(p)
				&& (MayPass(us, p) || empire.HasTransports(p) || p.cities.Exists(c => c.location.continent == tile.continent) || reach.SeesSoldiersOf(p, tile.continent))).ToList();
			int off = reach.TurnsTo(tile);
			return people.Count == 0 ? off >= turns : off > Math.Max(turns, TurnsFromPeople) && !people.Exists(p => MayPass(us, p));
		}

		// How many turns off a person's soldiers must be at least.
		private const int TurnsFromPeople = 2;

		private static bool MayPass(Player us, Player them) => PlayerRelationship.HaveActiveRightOfPassage(us, them);

		private static bool HasRailroads(Player us) => EngineStorage.gameData.Terraforms.Exists(t => t.Improvement?.key == Tile.TileOverlays.RAILROAD && us.HasTech(t.RequiredTech));

		// Whether whoever keeps order there is worth his pay for that alone.
		private static bool KeepsOrder(CityFacts c) {
			Government government = c.empire.player.government;
			return government.militaryPoliceLimit > 0 && c.Police > 0 && c.Police <= government.militaryPoliceLimit
				&& BuildPlanner.WorthOfOrder(c) >= government.unitCost * BuildPlanner.CommerceWorth(c.empire.player);
		}

		internal sealed class Reach {
			// What nobody can reach at all.
			public const int Never = 99;

			private static readonly ConditionalWeakTable<Player, Reach> cache = new();

			private readonly Player us;
			private readonly int turn, cities;
			private readonly GameMap map;
			// The moves the quickest of them needs to each tile, by the tiles'
			// numbers.
			private readonly float[] used;
			// The moves of the fastest soldiers there may be on each landmass.
			private readonly Dictionary<int, int> speeds = new();
			// The landmasses with land that no one owns or watches.
			private readonly HashSet<int> wild = new();

			// Whether barbarians may be about, or a camp of theirs.
			public bool HasRaiders(int continent) => wild.Contains(continent);

			public static Reach Of(Player us) {
				int turn = EngineStorage.gameData.turn;
				if (!cache.TryGetValue(us, out Reach r) || r.turn != turn || r.cities != us.cities.Count) {
					cache.AddOrUpdate(us, r = new Reach(us, EngineStorage.gameData));
				}
				return r;
			}

			// The turns until the first of them could walk into the town, if nobody
			// stood in his way: 1 if on their next turn.
			public int TurnsTo(City city) => TurnsTo(city.location);

			public int TurnsTo(Tile tile) {
				float moves = used[map.tileCoordsToIndex(tile.XCoordinate, tile.YCoordinate)];
				return moves >= float.MaxValue ? Never : Math.Max(1, (int)MathF.Ceiling(moves / Speed(tile.continent) - .001f));
			}

			public int Speed(int continent) => speeds.GetValueOrDefault(continent, 1);

			private Reach(Player us, GameData gameData) {
				(this.us, turn, cities, map) = (us, gameData.turn, us.cities.Count, gameData.map);
				used = new float[map.tiles.Count];
				Array.Fill(used, float.MaxValue);
				HashSet<int> ours = us.cities.Select(c => c.location.continent).ToHashSet();
				List<Player> others = gameData.players.Where(p => p != us && !p.defeated && MayCome(us, p)).ToList();
				foreach (int land in ours) {
					speeds[land] = 1;
				}
				bool landings = false, raiders = others.Exists(p => p.isBarbarians);
				foreach (Player p in others) {
					int moves = MovesOf(gameData, p);
					bool lands = Empire.IsPerson(p) && Empire.Of(us).HasTransports(p);
					landings |= lands;
					// (Raiders come out of any land nobody watches.)
					foreach (int land in p.isBarbarians || lands ? ours : LandsOf(p).Where(ours.Contains)) {
						speeds[land] = Math.Max(speeds[land], moves);
					}
					foreach (MapUnit u in p.units.Where(u => u.unitType.movement > moves && IsSoldierInSight(u) && ours.Contains(u.location.continent))) {
						speeds[u.location.continent] = Math.Max(speeds[u.location.continent], u.unitType.movement);
					}
				}
				PriorityQueue<int, float> open = new();
				for (int i = 0; i < map.tiles.Count; ++i) {
					if (map.tiles[i] is not Tile t || !t.IsLand() || !ours.Contains(t.continent)) {
						continue;
					}
					// (Landing takes a whole turn.)
					if (MayBeAt(t, others)) {
						used[i] = 0;
						if (raiders && t.OwningPlayer() == null) {
							wild.Add(t.continent);
						}
					} else if (landings && t.NeighborsOcean()) {
						used[i] = speeds[t.continent];
					} else {
						continue;
					}
					open.Enqueue(i, used[i]);
				}
				while (open.TryDequeue(out int i, out float at)) {
					Tile t = map.tiles[i];
					if (at > used[i] || t.cityAtTile?.owner == us) {
						continue;
					}
					float speed = speeds[t.continent];
					foreach ((TileDirection dir, Tile n) in t.neighbors) {
						if (n == Tile.NONE || !n.IsLand() || n.IsImpassable() || GameMap.IsLandStrip(t, n)) {
							continue;
						}
						// (Whoever has a move left may take any step.)
						float left = speed - at % speed;
						float then = at + Math.Min(left, n.OwningPlayer() == us ? n.MovementCost() : TilePath.GetMovementCost(us, t, dir, n));
						int to = map.tileCoordsToIndex(n.XCoordinate, n.YCoordinate);
						if (then < used[to] - .001f) {
							used[to] = then;
							open.Enqueue(to, then);
						}
					}
				}
			}

			// Whether the civ's soldiers may come for our towns: not those an
			// alliance or a pact binds to us, unless a person leads them.
			private static bool MayCome(Player us, Player p) => p.isBarbarians ? EngineStorage.gameData.barbarianInfo?.barbarianActivity != BarbarianActivity.None
				: !p.IsIndependent && p.cities.Count > 0 && (Empire.IsPerson(p) || !Empire.Of(us).IsTied(p));

			// Where the civ lives, and where we see its soldiers.
			private HashSet<int> LandsOf(Player p) {
				HashSet<int> lands = p.cities.Where(c => AIFogOfWar.KnowsTile(us, c.location)).Select(c => c.location.continent).ToHashSet();
				foreach (MapUnit u in p.units) {
					if (IsSoldierInSight(u)) {
						lands.Add(u.location.continent);
					}
				}
				return lands;
			}

			public bool SeesSoldiersOf(Player p, int continent) => p.units.Exists(u => u.location?.continent == continent && IsSoldierInSight(u));

			private bool IsSoldierInSight(MapUnit u) => u.location != null && u.location != Tile.NONE && u.IsLandUnit() && u.CanAttack() && !u.IsLoaded()
				&& AIFogOfWar.SeesUnitsOn(us, u.location) && u.IsSeenBy(us);

			// Whether one of them may stand there now: on the land of others, where
			// we don't look, or where we see him.
			private bool MayBeAt(Tile t, List<Player> others) {
				Player owner = t.OwningPlayer();
				return owner != us && (owner != null && others.Contains(owner) || !AIFogOfWar.SeesUnitsOn(us, t))
					|| t.unitsOnTile.Count > 0 && t.unitsOnTile[0].owner != us && others.Contains(t.unitsOnTile[0].owner) && t.unitsOnTile.Exists(IsSoldierInSight);
			}

			// The moves of the fastest attacker the civ knows how to make. (Raiders
			// come on foot at first, and on horseback later.)
			private static int MovesOf(GameData gameData, Player p) {
				if (p.isBarbarians) {
					BarbarianInfo info = gameData.barbarianInfo;
					return Math.Max(info?.basicBarbarian?.movement ?? 1, BarbarianInteractions.AdvancedBarbariansAvailable(gameData) ? info?.advancedBarbarian?.movement ?? 1 : 1);
				}
				int most = 1;
				foreach (UnitPrototype u in gameData.unitPrototypes) {
					if (u.movement > most && u.attack > 0 && Empire.IsSoldier(u) && !u.unproducible && u.IsProducibleBy(p.civilization)
							&& (u.requiredTech == null || p.knownTechs.Contains(u.requiredTech.id))) {
						most = u.movement;
					}
				}
				return most;
			}
		}
	}
}
