using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using C7Engine.AI.UnitAI;
using C7Engine.Pathing;
using C7GameData;
using C7GameData.AIData;
using static C7GameData.PlayerRelationship;

namespace C7Engine.AI.Advanced {
	// Conquest by sea. Once the soldiers on a landmass have nothing left to
	// attack there, or many of them stand idle, they go overseas. A convoy
	// gathers in the port nearest to its goal, with ships built for it where
	// there are too few, sails together, and puts everyone ashore next to a
	// coastal city of the civ that gives the most for the soldiers it would
	// cost. From then on they fight like any other stack (see Conquest). The
	// first city taken is the port the next convoys bring more to.
	//
	// Once an island is ours they board again, for the next goal or for home.
	//
	// A couple of ships look for other lands meanwhile: we can't attack cities
	// we have never seen.
	internal static partial class Conquest {
		public const string SeaSwitch = "sea-conquest";
		public const string SeaForceKnob = "SeaForce";
		public const string HomeOnlyKnob = "HomeOnly";

		private static bool Sails(Player us) => AiExperiments.Has(us, SeaSwitch);

		// Soldiers going by ship together.
		private sealed class Convoy {
			public readonly List<MapUnit> ships = new(), units = new();
			// The city to take, or the one of ours to bring them to, and whom
			// they are to fight there.
			public City target;
			public Player enemy;
			// Where they gather.
			public City port;
			// Where the ships stop, and the land the soldiers step onto. No
			// land if they go to a city of ours.
			public Tile water, landing;
			public bool sailing;
			public int since;
			// Soldiers fetched from where nothing is left to take.
			public bool returning;
		}

		// The fewest and most attackers in a convoy, how many more for each
		// city beyond the first, and the idle ones from which a second one
		// gathers beside it.
		private const int LeastLanding = 6, MostLanding = 24, LandingACity = 3, ManyIdle = 40;
		// How many times over they must expect to clear the first garrison (see
		// Odds).
		private const float LandingOdds = 2;
		// The most convoys to gather at once.
		private const int MostGathering = 5, MostWithForce = 10;
		// The turns a convoy gathers before it sails with those there are.
		private const int GatherTurns = 25;
		// Until when it waits for all of them, and the share it does without for
		// each turn from then on.
		private const int PatientTurns = 3;
		private const float LessATurn = .04f;
		private const int MostTurnsAtSea = 40;
		// The turns between two looks for somewhere to go.
		private const int LookTurns = 3;

		////////////////////////////////////////////////////////////////////
		// Ships

		private const int ScoutShips = 2;

		// Sends ships with nothing else to do to find other lands, in war as
		// in peace.
		private static void Scout(State s, Player us) {
			if (SeaExplorers.On(us) && StrangersLeft(us)) {
				s.scoutPort = null;
				return;
			}
			int scouts = us.units.Count(u => u.currentAI is ExplorerAI && SeaRoutes.IsTransport(u));
			foreach (MapUnit ship in us.units.Where(SeaRoutes.IsTransport).ToList()) {
				if (scouts >= ScoutShips) {
					break;
				}
				if (ship.currentAI is ExplorerAI or FerryAI or WarCampaign.MemberAI || ship.PassengerCount() > 0 || !ship.movementPoints.canMove
						|| FerryAI.SettlerWaitingForTransport(ship, us) != null) {
					continue;
				}
				if (ExplorerAI.MaybeMakeAiData(ship, us) is ExplorerAIData data) {
					ship.Wake();
					ship.currentAI = new ExplorerAI(data);
					++scouts;
				}
			}
			// One is built if there is none and there is something to find.
			s.scoutPort = null;
			UnitPrototype type = BestShip(s, us);
			if (type != null && !us.units.Exists(SeaRoutes.IsTransport)) {
				City port = us.cities.Where(c => c.location.NeighborsOcean()).OrderByDescending(c => c.CurrentProductionYield().useful).ThenBy(c => c.id.ToString()).FirstOrDefault();
				if (port != null && PlayerAI.HasTileToExploreCached(type.GetInstance(ID.None(type.name), type, us, location: port.location), us)) {
					s.scoutPort = port;
				}
			}
		}

		// Whether there are civs in the game we haven't met.
		private static bool StrangersLeft(Player us) => EngineStorage.gameData.players.Exists(p => p != us && !p.IsIndependent && !p.defeated && !us.playerRelationships.ContainsKey(p.id));

		// What another ship is worth to a city that could build it.
		public static float ShipWorth(Player us, City city, UnitPrototype ship) {
			if (!On(us) || !Sails(us) || !states.TryGetValue(us, out State s)) {
				return 0;
			}
			int cost = us.ShieldCost(ship);
			if (s.shipsWanted > 0 && s.shipyards.Contains(city)) {
				return 9 * cost;
			}
			return city == s.scoutPort ? (StrangersLeft(us) ? 5 : 1.5f) * cost : 0;
		}

		// How far a kind of transport carries how many for its shields.
		internal static float Carries(UnitPrototype ship) => ship.capacity * ship.movement / (float)Math.Max(1, ship.shieldCost);

		// The best transport our ports can build now, or null. (Not
		// SeaRoutes.BuildableTransport: that may be one its successor has
		// replaced.)
		private static UnitPrototype BestShip(State s, Player us) {
			if (s.shipTurn == Turn) {
				return s.ship;
			}
			s.shipTurn = Turn;
			s.ship = null;
			foreach (City c in us.cities.Where(c => c.location.NeighborsOcean()).OrderByDescending(c => c.CurrentProductionYield().useful).ThenBy(c => c.id.ToString()).Take(3)) {
				foreach (IProducible option in c.ListProductionOptions(EngineStorage.gameData)) {
					if (option is UnitPrototype u && SeaRoutes.IsTransport(u) && (s.ship == null || Carries(u) > Carries(s.ship))) {
						s.ship = u;
					}
				}
			}
			return s.ship;
		}

		// How many more ships are wanted now.
		public static int ShipsWanted(Player us) => On(us) && states.TryGetValue(us, out State s) ? Math.Max(s.shipsWanted, s.scoutPort != null ? 1 : 0) : 0;

		// Whether there are lands or civs our ships can't get to yet, and
		// little left to conquer where our soldiers can walk.
		public static bool WantsWiderSeas(Player us) {
			if (!On(us) || !Sails(us) || !states.TryGetValue(us, out State s) || s.wars.Exists(w => Within(us, w.enemy).Count > 2)) {
				return false;
			}
			HashSet<int> reached = SeaRoutes.ReachableLandmasses(us), ours = us.cities.Select(c => c.location.continent).ToHashSet();
			return StrangersLeft(us) || EngineStorage.gameData.players.Exists(p => p != us && !p.IsIndependent && !p.defeated
				&& p.cities.Exists(c => !ours.Contains(c.location.continent) && !reached.Contains(c.location.continent) && AIFogOfWar.KnowsTile(us, c.location)));
		}

		// How far ships sail to every water tile and city of ours they can get
		// to, from the nearest of the ports, and which that is.
		private sealed class Sailing {
			public readonly Dictionary<Tile, (int steps, City port)> reached = new(ReferenceEqualityComparer.Instance);

			public Sailing(Player us, IEnumerable<(Tile tile, City port)> from) {
				UnitPrototype type = BestShip(states.GetOrCreateValue(us), us);
				Queue<(Tile tile, int open, int steps, City port)> line = new();
				Crossings.Seen seen = new();
				MapUnit ship = null;
				foreach ((Tile tile, City port) in from) {
					ship ??= us.units.Find(SeaRoutes.IsTransport) ?? type?.GetInstance(ID.None(type.name), type, us, location: tile);
					if (ship != null && reached.TryAdd(tile, (0, port))) {
						seen.Add(tile, 0);
						line.Enqueue((tile, 0, 0, port));
					}
				}
				int widest = ship == null ? 0 : Crossings.Widest(ship);
				while (line.TryDequeue(out var at)) {
					foreach ((Tile n, int open) in Crossings.Onward(ship, at.tile, at.open, widest)) {
						if (seen.Add(n, open)) {
							// (No one stops where the ship might sink.)
							if (open == 0) {
								reached.TryAdd(n, (at.steps + 1, at.port));
							}
							line.Enqueue((n, open, at.steps + 1, at.port));
						}
					}
				}
			}
		}

		private static async Task SailTo(State s, Player us, MapUnit ship, Tile to) {
			if (ship.location == to || !ship.movementPoints.canMove) {
				return;
			}
			if (MindsWarships(us)) {
				await SailWarily(s, us, ship, to);
				return;
			}
			TilePath path = Crossings.On(us) ? Crossings.Route(ship, to) : PathingAlgorithmChooser.GetAlgorithm(ship).PathFrom(ship.location, to, ship);
			while (path != null && path.PathLength() > 0 && ship.movementPoints.canMove && PlayerAI.IsStillOurs(ship, us)) {
				Tile next = path.PeekNext();
				if (!ship.CanEnterPeacefully(next) || Crossings.On(us) && Crossings.Waits(ship, path)) {
					return;
				}
				path.Next();
				Tile before = ship.location;
				if (!await ship.Move(ship.location.DirectionTo(next)) || ship.location == before) {
					return;
				}
			}
		}

		////////////////////////////////////////////////////////////////////
		// Where to

		private sealed record Goal(City target, Player enemy, City port, Tile water, Tile landing, float score);

		// Whether every one of the units can step onto the tile.
		private static bool CanLand(Tile t, List<MapUnit> units) => t != Tile.NONE && t.IsLand() && !t.HasCity() && units.TrueForAll(u => u.CanEnterPeacefully(t));

		// The best tile next to the city to put the units ashore on, and the
		// water to do it from: good to defend, not across a river, and not
		// far for the ships.
		private static (Tile water, Tile landing, int steps, City port)? FindLanding(City city, Sailing sea, List<MapUnit> units) {
			(Tile, Tile, int, City)? best = null;
			double bestScore = double.MinValue;
			foreach (Tile t in city.location.neighbors.Values) {
				if (!CanLand(t, units)) {
					continue;
				}
				double place = (double)t.overlayTerrainType.defenseBonus.amount * 8 - (CombatAI.CrossesRiver(t, city.location) ? 2 : 0);
				foreach (Tile w in t.neighbors.Values) {
					if (w == Tile.NONE || !w.IsWater() || !sea.reached.TryGetValue(w, out var way)) {
						continue;
					}
					double score = place - way.steps / 3.0;
					if (score > bestScore) {
						(best, bestScore) = ((w, t, way.steps, way.port), score);
					}
				}
			}
			return best;
		}

		// The most fighters to bring to a landmass: a few for each city to take
		// and, where whole civs live, enough to be clearly stronger than they
		// are. (Forty at most were sent to a continent of forty cities, and
		// hundreds stood idle at home; seen with tools/ai-ladder.)
		private static int MostThere(Player us, int land, List<City> targets) {
			int most = Math.Min(40, 6 + 2 * targets.Count);
			float edge = (float)AdvancedTuning.Get(us, SeaForceKnob);
			if (edge <= 0) {
				return most;
			}
			float might = targets.Select(t => t.owner).Distinct().Sum(p => p.CalculateMilitaryStrength() * p.cities.Count(c => c.location.continent == land) / (float)p.cities.Count);
			float each = us.units.Where(IsFighter).Select(u => StrengthOf(u.unitType)).DefaultIfEmpty(1).Average();
			return Math.Max(most, (int)Math.Ceiling(edge * might / each));
		}

		// Where the units would do the most: at one of our cities overseas
		// with enemies left on its landmass, or against a coastal city.
		private static Goal ChooseGoal(State s, Player us, Sailing sea, List<MapUnit> units, List<City> targets, int home) {
			Goal best = null;
			HashSet<int> held = us.cities.Select(c => c.location.continent).ToHashSet();
			// More for those already fighting there comes first.
			foreach (var land in targets.GroupBy(t => t.location.continent).Where(g => g.Key != home)) {
				int there = us.units.Count(u => IsFighter(u) && u.location?.continent == land.Key) + s.convoys.Where(c => c.target.location?.continent == land.Key).Sum(c => c.units.Count(IsFighter));
				if (there >= MostThere(us, land.Key, land.ToList())) {
					continue;
				}
				foreach (City c in us.cities.Where(c => c.location.continent == land.Key && c.resisters == 0 && sea.reached.ContainsKey(c.location))) {
					(int steps, City port) = sea.reached[c.location];
					City near = land.MinBy(t => t.location.DistanceTo(c.location));
					float score = 10 / (1 + (steps / 4f + near.location.DistanceTo(c.location)) / 20f);
					if (best == null || score > best.score) {
						best = new Goal(c, near.owner, port, c.location, null, score);
					}
				}
			}
			if (best != null) {
				return best;
			}
			List<MapUnit> fighters = units.Where(IsFighter).ToList();
			if (fighters.Count == 0) {
				return null;
			}
			float attack = (float)fighters.Average(u => u.CombatBaseStrength(CombatRole.Attack));
			int hp = Math.Max(1, (int)fighters.Average(u => u.CompositeHitPoints()));
			foreach (Player p in EngineStorage.gameData.players) {
				if (p == us || p.IsIndependent || p.defeated || !MayFight(us, p) || !(AtWar(us, p) || WarCampaign.CanDeclareWarOn(us, p) && !TooStrong(us, p))
						|| (s.barredUntil.TryGetValue(p, out int until) && Turn < until)) {
					continue;
				}
				float ours = Math.Max(1, us.CalculateMilitaryStrength()), theirs = Math.Max(1, p.CalculateMilitaryStrength());
				List<City> known = p.cities.Where(c => c.location.continent != home && !held.Contains(c.location.continent) && AIFogOfWar.KnowsTile(us, c.location)).ToList();
				foreach (City c in known) {
					// (A city of one is no more once taken.)
					if (c.residents.Count < 2 || !c.location.NeighborsOcean() || FindLanding(c, sea, units) is not (Tile water, Tile landing, int steps, City port)) {
						continue;
					}
					List<Defender> garrison = GarrisonOf(s, us, c);
					if (Odds(units, garrison) < 1.6f * Margin(us)) {
						continue;
					}
					float worth = 0, cost = 40;
					foreach (City o in known.Where(o => o.location.continent == c.location.continent && o.location.DistanceTo(c.location) <= 12)) {
						List<Defender> there = GarrisonOf(s, us, o);
						float each = Math.Max(.3f, Hits(attack, hp, there.Count == 0 ? 1 : there.Average(d => d.strength)));
						float near = 1 / (1 + o.location.DistanceTo(c.location) / 8f);
						worth += (2 + o.residents.Count) * near;
						cost += (12 + there.Sum(d => d.hp) / each * 30) * near;
					}
					float score = worth / cost * Math.Clamp(ours / theirs, .3f, 2) / (1 + steps / 40f) / (1 + garrison.Sum(d => d.hp) / 12f) * (AtWar(us, p) ? 1.5f : 1);
					if (best == null || score > best.score) {
						best = new Goal(c, p, port, water, landing, score);
					}
				}
			}
			return best;
		}

		// The soldiers on the landmass with nothing to do there. The best
		// defender of each city stays, if nobody else does.
		private static List<MapUnit> FreeSoldiers(State s, Player us, int land) {
			HashSet<MapUnit> busy = s.stacks.SelectMany(k => k.units).Concat(s.convoys.SelectMany(c => c.units)).ToHashSet(), pool = s.pool.ToHashSet();
			List<MapUnit> free = us.units.Where(u => u.location != null && u.location.continent == land && (IsFighter(u) || IsGun(u) || IsEscort(u)) && !u.IsArmy() && !busy.Contains(u)
					&& (IsGun(u) || Health(u) >= ReadyHealth(us)) && (pool.Contains(u) ? u.location.cityAtTile?.owner == us : CanJoin(us, u)))
				.OrderByDescending(u => (IsGun(u) ? u.unitType.bombard : IsEscort(u) ? u.unitType.defense : u.CombatBaseStrength(CombatRole.Attack)) * Health(u)).ThenBy(u => u.id.ToString()).ToList();
			HashSet<MapUnit> going = free.ToHashSet();
			foreach (City c in us.cities.Where(c => c.location.continent == land)) {
				List<MapUnit> guards = c.location.unitsOnTile.Where(u => u.owner == us && !u.IsLoaded() && u.CanDefendOnLand()).ToList();
				if (guards.TrueForAll(going.Contains)) {
					free.Remove(guards.OrderByDescending(u => u.unitType.defense * Health(u)).ThenBy(u => u.unitType.attack).ThenBy(u => u.id.ToString()).FirstOrDefault());
				}
			}
			return free;
		}

		private static void PlanConvoy(State s, Player us, List<City> targets) {
			int gathering = s.convoys.Count(c => !c.sailing && !c.returning);
			if (gathering >= Math.Clamp(s.pool.Count(IsFighter) / ManyIdle, 2, AdvancedTuning.Get(us, SeaForceKnob) > 0 ? MostWithForce : MostGathering) || Turn - s.lookedOverseas < LookTurns || (BestShip(s, us) == null && !us.units.Exists(SeaRoutes.IsTransport))) {
				return;
			}
			s.lookedOverseas = Turn;
			foreach (int land in us.cities.GroupBy(c => c.location.continent).OrderByDescending(g => g.Count()).Select(g => g.Key).ToList()) {
				if (targets.Exists(t => t.location.continent == land) && s.idle < IdleTurns) {
					continue;
				}
				// While others live where most of our cities are, the army is
				// needed there.
				if (land == KeptTo(s, us)) {
					continue;
				}
				List<MapUnit> free = FreeSoldiers(s, us, land);
				if (free.Count(IsFighter) < (gathering > 0 ? ManyIdle / 2 : LeastLanding)) {
					continue;
				}
				Sailing sea = SailingFrom(us, land);
				if (ChooseGoal(s, us, sea, Force(free, MostLanding), targets, land) is not Goal goal) {
					continue;
				}
				if (gathering == 0) {
					s.shipyards.Clear();
				}
				Embark(s, us, goal, sea, Enough(s, us, goal, free));
				return;
			}
		}

		private static Sailing SailingFrom(Player us, int land) => new(us, us.cities.Where(c => c.location.continent == land && c.location.NeighborsOcean()).Select(c => (c.location, c)));

		// So many attackers of those there are, with siege engines and defenders
		// to match.
		private static List<MapUnit> Force(List<MapUnit> free, int attackers) {
			List<MapUnit> force = free.Where(IsFighter).Take(attackers).ToList();
			int fighters = force.Count;
			force.AddRange(free.Where(IsGun).Take(fighters / 2));
			force.AddRange(free.Where(IsEscort).Take(Math.Max(2, fighters / 3)));
			return force;
		}

		// As many as the goal takes. (Thirty soldiers went for an island with a
		// single city, which took ships for thirty.)
		private static List<MapUnit> Enough(State s, Player us, Goal goal, List<MapUnit> free) {
			int land = goal.target.location.continent, cities = goal.enemy.cities.Count(c => c.location.continent == land && AIFogOfWar.KnowsTile(us, c.location));
			int attackers = Math.Clamp(LeastLanding + LandingACity * (cities - 1), LeastLanding, MostLanding);
			if (goal.landing != null) {
				List<Defender> garrison = GarrisonOf(s, us, goal.target);
				while (attackers < MostLanding && Odds(Force(free, attackers), garrison) < LandingOdds * Margin(us)) {
					++attackers;
				}
			}
			return Force(free, attackers);
		}

		private static void Embark(State s, Player us, Goal goal, Sailing sea, List<MapUnit> force, bool returning = false) {
			Convoy convoy = new() { target = goal.target, enemy = goal.enemy, port = goal.port, water = goal.water, landing = goal.landing, since = Turn, returning = returning };
			convoy.units.AddRange(force);
			s.pool.RemoveAll(force.Contains);
			foreach (MapUnit u in force) {
				u.currentAI = new WarCampaign.MemberAI();
				u.Wake();
			}
			// (The ships nearest to an island are those that brought them.)
			s.convoys.Insert(returning ? 0 : s.convoys.Count, convoy);
			if (!MindsWarships(us)) {
				s.shipyards.UnionWith(us.cities.Where(c => c.location.NeighborsOcean() && sea.reached.ContainsKey(c.location)));
			}
			if (goal.landing != null && s.WarOn(goal.enemy) == null) {
				s.wars.Add(new War { enemy = goal.enemy, chosen = Turn, atWar = AtWar(us, goal.enemy), lastGain = Turn, since = Turn });
			}
			log.Information("{Player} gathers {Count} units in {Port} to sail to {City} of {Enemy}", us, force.Count, goal.port.name, goal.target.name, goal.target.owner);
		}

		////////////////////////////////////////////////////////////////////
		// On from an island

		// The fewest soldiers a ship is sent for, and the most ships at once.
		private const int LeastFetched = 3, MostFetching = 4;

		// Where most of our cities are.
		private static int HomeLand(Player us) => us.cities.GroupBy(c => c.location.continent).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key;

		// Soldiers with nothing left to take where they are go on to the next
		// goal overseas, or home. (Owner, 2026-12-28: "large stacks of units got
		// stuck on tiny islands after taking them". It was so in 17 of the
		// ladder's first 60 games: new convoys always gathered at home.)
		private static void FetchSoldiers(State s, Player us, List<City> targets) {
			if (BestShip(s, us) == null && !us.units.Exists(SeaRoutes.IsTransport)) {
				return;
			}
			int home = HomeLand(us);
			foreach (int land in us.cities.Select(c => c.location.continent).Where(l => l != home).Distinct().ToList()) {
				if (HasFoes(us, land) || s.convoys.Exists(c => !c.sailing && c.port.location.continent == land)) {
					continue;
				}
				List<MapUnit> free = FreeSoldiers(s, us, land);
				if (free.Count < LeastFetched) {
					continue;
				}
				Sailing sea = SailingFrom(us, land);
				if (free.Count(IsFighter) >= LeastLanding && ChooseGoal(s, us, sea, Force(free, MostLanding), targets, land) is Goal next) {
					Embark(s, us, next, sea, Enough(s, us, next, free));
					continue;
				}
				City to = us.cities.Where(c => c.location.continent != land && (c.location.continent == home || targets.Exists(t => t.location.continent == c.location.continent)) && c.resisters == 0 && sea.reached.ContainsKey(c.location))
					.OrderBy(c => sea.reached[c.location].steps).ThenBy(c => c.id.ToString()).FirstOrDefault();
				if (to != null) {
					Embark(s, us, new Goal(to, null, sea.reached[to.location].port, to.location, null, 0), sea, free, returning: true);
				}
			}
		}

		////////////////////////////////////////////////////////////////////
		// The voyage

		private static async Task PlaySea(State s, Player us, List<City> targets) {
			s.shipsWanted = 0;
			if (!Sails(us)) {
				return;
			}
			if (MindsWarships(us)) {
				s.shipyards.Clear();
			}
			// Some have fallen since the turn began. (Those who had just taken the
			// last town on an island were to sail to our town there, that is, not
			// at all, and waited for ships for the rest of the game.)
			targets = targets.Where(t => t.owner != us && t.location.cityAtTile == t).ToList();
			BringHomeTheLost(s, us);
			PlanConvoy(s, us, targets);
			FetchSoldiers(s, us, targets);
			foreach (Convoy c in s.convoys.ToList()) {
				await EngineStorage.YieldIfFrameBudgetSpent();
				if (!c.sailing) {
					await Gather(s, c, us);
				} else {
					await Voyage(s, c, us);
				}
			}
			// Empty ships go home, and are anyone's there.
			foreach (MapUnit ship in s.homing.ToList()) {
				if (!PlayerAI.IsStillOurs(ship, us) || ship.currentAI is not WarCampaign.MemberAI || s.convoys.Exists(c => c.ships.Contains(ship))) {
					s.homing.Remove(ship);
					continue;
				}
				if (ship.location.cityAtTile?.owner != us && HomePort(us, ship) is Tile home) {
					await SailTo(s, us, ship, home);
				}
				if (!PlayerAI.IsStillOurs(ship, us) || ship.location.cityAtTile?.owner == us) {
					s.homing.Remove(ship);
					ship.currentAI = null;
				}
			}
		}

		// Soldiers aboard a ship that no convoy counts go to the nearest port. (A
		// game saved before convoys were doesn't tell where they were bound, and
		// they never came ashore again.)
		private static void BringHomeTheLost(State s, Player us) {
			foreach (MapUnit ship in us.units.Where(u => SeaRoutes.IsTransport(u) && u.currentAI is null or WarCampaign.MemberAI && u.PassengerCount() > 0 && !s.convoys.Exists(c => c.ships.Contains(u))).ToList()) {
				List<MapUnit> aboard = us.units.Where(u => u.IsLoadedIn(ship)).ToList();
				if (aboard.Exists(u => u.unitType.isSettler) || HomePort(us, ship)?.cityAtTile is not City home) {
					continue;
				}
				Convoy convoy = new() { target = home, port = home, water = home.location, sailing = true, returning = true, since = Turn };
				convoy.ships.Add(ship);
				convoy.units.AddRange(aboard);
				foreach (MapUnit u in aboard.Append(ship)) {
					u.currentAI = new WarCampaign.MemberAI();
				}
				s.convoys.Add(convoy);
			}
		}

		private static Tile HomePort(Player us, MapUnit ship) {
			Dictionary<Tile, int> steps = SeaRoutes.SailingDistances(ship);
			return us.cities.Select(c => c.location).Where(steps.ContainsKey).OrderBy(t => steps[t]).FirstOrDefault();
		}

		private static void Disperse(State s, Convoy c) {
			s.convoys.Remove(c);
			foreach (MapUnit u in c.units.Where(u => !u.IsLoaded())) {
				s.pool.Add(u);
			}
			s.homing.AddRange(c.ships);
		}

		private static bool IsGoal(Player us, Convoy c) => c.target?.location?.cityAtTile == c.target
			&& (c.landing == null ? c.target.owner == us : c.target.owner == c.enemy && (AtWar(us, c.enemy) || WarCampaign.CanDeclareWarOn(us, c.enemy)));

		// Brings the soldiers and the ships to port, and sails once all are
		// there.
		private static async Task Gather(State s, Convoy c, Player us) {
			// (An older saved game may hold some that are bound for their own port.)
			if (c.port.owner != us || c.target == c.port || !IsGoal(us, c) || !c.units.Exists(u => c.returning || IsFighter(u))) {
				Disperse(s, c);
				return;
			}
			Tile port = c.port.location;
			UnitPrototype type = BestShip(s, us);
			int room = c.ships.Sum(x => x.Capacity());
			foreach (MapUnit ship in us.units.Where(u => SeaRoutes.IsTransport(u) && u.PassengerCount() == 0 && u.currentAI is not FerryAI && !s.convoys.Exists(o => o.ships.Contains(u)))
					.OrderBy(u => u.location.DistanceTo(port)).ToList()) {
				if (room >= c.units.Count || c.returning && c.ships.Count >= MostFetching) {
					break;
				}
				if (SeaRoutes.CanSailTo(ship, port)) {
					c.ships.Add(ship);
					ship.currentAI = new WarCampaign.MemberAI();
					ship.Wake();
					room += ship.Capacity();
				}
			}
			// (None is built for the way back, unless we have none at all.)
			int missing = type == null ? 0 : c.returning ? (us.units.Exists(SeaRoutes.IsTransport) ? 0 : 1) : (int)Math.Ceiling(Math.Max(0, c.units.Count - room) / (float)Math.Max(1, type.capacity));
			s.shipsWanted += missing;
			if (missing > 0 && MindsWarships(us)) {
				s.shipyards.UnionWith(YardsNear(us, port, missing * us.ShieldCost(type)));
			}
			foreach (MapUnit ship in c.ships) {
				await SailTo(s, us, ship, port);
			}
			foreach (MapUnit u in c.units.ToList()) {
				await Go(us, u, port);
			}
			c.units.RemoveAll(u => !PlayerAI.IsStillOurs(u, us));
			// (One may have run into a submarine.)
			c.ships.RemoveAll(u => !PlayerAI.IsStillOurs(u, us));
			room = c.ships.Sum(x => x.Capacity());
			bool all = room >= c.units.Count && c.units.TrueForAll(u => u.location == port) && c.ships.TrueForAll(x => x.location == port);
			if (log.IsEnabled(Serilog.Events.LogEventLevel.Debug)) {
				log.Debug("{Player} convoy to {City} in {Port} since {Since}: {Here} of {Count} units there, {ShipsHere} of {Ships} ships with room for {Room}; {Missing} {Type} wanted; away {Away}", us, c.target.name, c.port.name, c.since,
					c.units.Count(u => u.location == port), c.units.Count, c.ships.Count(x => x.location == port), Roster(c.ships), room, missing, type?.name, Roster(c.units.Where(u => u.location != port)));
			}
			if (!all && c.returning) {
				// A shipload at a time.
				List<MapUnit> first = c.ships.Where(x => x.location == port).ToList(), ready = c.units.Where(u => u.location == port).Take(first.Sum(x => x.Capacity())).ToList();
				if (first.Count == 0 || ready.Count == 0 || ready.Count < Math.Min(first.Sum(x => x.Capacity()), c.units.Count) && Turn - c.since < GatherTurns) {
					DigIn(c.units, us);
					return;
				}
				Convoy rest = new() { target = c.target, enemy = c.enemy, port = c.port, water = c.water, landing = c.landing, since = Turn, returning = true };
				rest.units.AddRange(c.units.Except(ready));
				rest.ships.AddRange(c.ships.Except(first));
				c.units.RemoveAll(rest.units.Contains);
				c.ships.RemoveAll(rest.ships.Contains);
				DigIn(rest.units, us);
				if (rest.units.Count > 0) {
					s.convoys.Add(rest);
				} else {
					s.homing.AddRange(rest.ships);
				}
			} else if (!all) {
				// The longer it takes, the fewer will do. (One convoy of 44 lay
				// in port for 25 turns, seven ships with it, for want of a berth
				// for the last two.)
				int berths = c.ships.Where(x => x.location == port).Sum(x => x.Capacity()), ready = Math.Min(berths, c.units.Count(u => u.location == port));
				bool most = AdvancedTuning.Get(us, SeaForceKnob) > 0 && Turn - c.since >= PatientTurns
					&& ready >= c.units.Count * Math.Max(.5f, 1 - LessATurn * (Turn - c.since));
				if (Turn - c.since < GatherTurns && !most) {
					DigIn(c.units, us);
					return;
				}
				// Those there are, as many as there is room for.
				foreach (MapUnit ship in c.ships.Where(x => x.location != port).ToList()) {
					c.ships.Remove(ship);
					s.homing.Add(ship);
				}
				room = c.ships.Sum(x => x.Capacity());
				List<MapUnit> stay = c.units.Where(u => u.location != port).ToList();
				List<MapUnit> here = c.units.Except(stay).ToList();
				int escorts = Math.Min(here.Count(IsEscort), Math.Max(1, room / 5)), guns = Math.Min(here.Count(IsGun), room / 4);
				List<MapUnit> go = here.Where(IsEscort).Take(escorts).Concat(here.Where(IsGun).Take(guns)).ToList();
				go.AddRange(here.Where(IsFighter).Take(room - go.Count));
				stay.AddRange(here.Except(go));
				c.units.RemoveAll(stay.Contains);
				s.pool.AddRange(stay);
			}
			if (c.ships.Count == 0 || c.units.Count(u => c.returning || IsFighter(u)) < (c.landing == null ? 1 : LeastLanding * 2 / 3) || (c.landing != null && Odds(c.units, GarrisonOf(s, us, c.target)) < 1.2f * Margin(us))) {
				log.Information("{Player} calls off the voyage to {City}", us, c.target.name);
				Disperse(s, c);
				return;
			}
			if (StaysInPort(s, us, c)) {
				DigIn(c.units, us);
				return;
			}
			// Some of each kind on every ship.
			int next = 0;
			foreach (MapUnit u in c.units.OrderBy(u => IsEscort(u) ? 0 : IsGun(u) ? 1 : 2)) {
				for (int i = 0; i < c.ships.Count && !u.IsLoaded(); ++i) {
					MapUnit ship = c.ships[next++ % c.ships.Count];
					if (ship.FreeCapacity() > 0) {
						u.BoardTransport(ship);
					}
				}
			}
			List<MapUnit> ashore = c.units.Where(u => !u.IsLoaded()).ToList();
			c.units.RemoveAll(ashore.Contains);
			s.pool.AddRange(ashore);
			c.sailing = true;
			c.since = Turn;
			s.shipsWanted -= missing;
			log.Information("{Player} sails from {Port} with {Ships} ships and {Count} units to {City} of {Owner}", us, c.port.name, c.ships.Count, c.units.Count, c.target.name, c.target.owner);
			await Voyage(s, c, us);
		}

		private static async Task Voyage(State s, Convoy c, Player us) {
			if (c.units.Count == 0 || c.ships.Count == 0) {
				s.homing.AddRange(c.ships);
				s.convoys.Remove(c);
				return;
			}
			if ((!IsGoal(us, c) || Turn - c.since > MostTurnsAtSea) && !Divert(s, c, us)) {
				return;
			}
			foreach (MapUnit ship in c.ships.ToList()) {
				await SailTo(s, us, ship, c.water);
			}
			c.ships.RemoveAll(u => !PlayerAI.IsStillOurs(u, us));
			c.units.RemoveAll(u => !PlayerAI.IsStillOurs(u, us));
			// Nobody goes ashore alone.
			if (c.ships.Count == 0 || !c.ships.TrueForAll(x => x.location == c.water)) {
				return;
			}
			if (c.landing == null) {
				foreach (MapUnit u in c.units) {
					if (c.ships.Find(u.IsLoadedIn) is MapUnit ship) {
						u.UnboardTransport(ship);
					}
				}
				log.Information("{Player} brings {Count} units to {City}", us, c.units.Count, c.target.name);
				s.pool.AddRange(c.units);
				s.homing.AddRange(c.ships);
				s.convoys.Remove(c);
				return;
			}
			if (!CanLand(c.landing, c.units)) {
				// Someone is in the way: beside them, if we can.
				Tile other = c.water.neighbors.Values.Where(t => CanLand(t, c.units) && t.continent == c.target.location.continent)
					.OrderBy(t => t.DistanceTo(c.target.location)).ThenByDescending(t => t.overlayTerrainType.defenseBonus.amount).FirstOrDefault();
				if (other == null) {
					Divert(s, c, us);
					return;
				}
				c.landing = other;
			}
			foreach (MapUnit u in c.units.OrderBy(u => IsEscort(u) ? 0 : 1).ToList()) {
				await u.Move(c.water.DirectionTo(c.landing));
			}
			List<MapUnit> ashore = c.units.Where(u => PlayerAI.IsStillOurs(u, us) && u.location == c.landing).ToList();
			if (ashore.Count > 0) {
				Stack k = s.stacks.Find(x => x.at == c.landing && x.target == c.target);
				if (k == null) {
					k = new Stack { target = c.target, enemy = c.enemy, at = c.landing, phase = IsNext(c.landing, c.target.location) ? Phase.Siege : Phase.March, since = Turn };
					s.stacks.Add(k);
				}
				k.units.AddRange(ashore);
				DigIn(ashore, us);
				c.units.RemoveAll(ashore.Contains);
				log.Information("{Player} lands {Count} units near {City} of {Enemy}", us, ashore.Count, c.target.name, c.enemy);
			}
			if (c.units.Count == 0) {
				s.homing.AddRange(c.ships);
				s.convoys.Remove(c);
			}
		}

		// Another goal for soldiers at sea, near where they are, or the way
		// home. Returns whether there is one.
		private static bool Divert(State s, Convoy c, Player us) {
			Sailing sea = new(us, [(c.ships[0].location, c.port)]);
			s.stacks.RemoveAll(k => k.units.Count == 0);
			Goal goal = ChooseGoal(s, us, sea, c.units, Targets(s, us), -1);
			if (goal != null && goal.landing != c.landing) {
				(c.target, c.enemy, c.water, c.landing) = (goal.target, goal.enemy, goal.water, goal.landing);
				if (goal.landing != null && s.WarOn(goal.enemy) == null) {
					s.wars.Add(new War { enemy = goal.enemy, chosen = Turn, atWar = AtWar(us, goal.enemy), lastGain = Turn, since = Turn });
				}
			} else {
				City home = us.cities.Where(x => sea.reached.ContainsKey(x.location)).OrderBy(x => sea.reached[x.location].steps).FirstOrDefault();
				if (home == null) {
					return false;
				}
				(c.target, c.water, c.landing) = (home, home.location, null);
			}
			c.since = Turn;
			log.Information("{Player} sends the convoy of {Count} units to {City} of {Owner} instead", us, c.units.Count, c.target.name, c.target.owner);
			return true;
		}

		////////////////////////////////////////////////////////////////////
		// Ashore with no city to go back to

		private static bool Stranded(Player us, Stack k) => k.at != null && !us.cities.Exists(c => c.location.continent == k.at.continent);

		// Such a stack goes for the city it is most likely to take. Returns
		// whether there is one.
		private static bool Retarget(State s, Stack k) {
			Player us = k.units.Find(u => u.owner != null && u.location != null && u.hitPointsRemaining > 0)?.owner;
			if (us == null || !Stranded(us, k) || k.units.Count(IsFighter) == 0) {
				return false;
			}
			City best = null;
			float bestScore = 0;
			foreach (Player p in EngineStorage.gameData.players) {
				if (p == us || p.IsIndependent || p.defeated || !(AtWar(us, p) || (s.WarOn(p) != null && WarCampaign.CanDeclareWarOn(us, p)))) {
					continue;
				}
				foreach (City c in p.cities.Where(c => c.location.continent == k.at.continent && AIFogOfWar.KnowsTile(us, c.location) && !(s.noWayUntil.TryGetValue(c, out int until) && Turn < until))) {
					float score = Math.Min(2, Odds(k.units, GarrisonOf(s, us, c))) * (3 + c.residents.Count) / (3 + c.location.DistanceTo(k.at)) * (c == k.target ? .5f : 1);
					if (score > bestScore) {
						(best, bestScore) = (c, score);
					}
				}
			}
			if (best == null) {
				return false;
			}
			log.Information("{Player}'s {Count} units ashore turn to {City} of {Enemy}", us, k.units.Count, best.name, best.owner);
			k.target = best;
			k.enemy = best.owner;
			Enter(k, IsNext(k.at, best.location) ? Phase.Siege : Phase.March);
			return true;
		}
	}
}
