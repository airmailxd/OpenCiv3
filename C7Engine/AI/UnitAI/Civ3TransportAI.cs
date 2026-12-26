using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using C7Engine.Pathing;
using C7GameData;
using Serilog;

namespace C7Engine.AI.UnitAI {
	// How Civ3's AI carries its soldiers over the sea:
	// Unit_ai_move_naval_transport (Civ3 FUN_0045c380), and
	// Unit_find_transport (0x44ee40) for who goes aboard.
	//
	// While we fight or plot against anyone, attackers a port can spare board
	// a transport there, and defenders as long as fewer of them are aboard
	// than attackers. The ship sails once all aboard can move, however few
	// they are, for the nearest landmass with a city we are after (a tiny one
	// counts as twice as far), and puts them ashore on the free tile nearest
	// that city. Units that may attack from a ship can land in a fight.
	//
	// Settlers board first, half as many as the ship holds, and then any
	// soldier the port can spare. With a settler and a soldier aboard the ship
	// looks for the best city site by its sea, among those within a turn, or
	// else within eight, or else anywhere, and puts them ashore right on it
	// (see SettlerAI for how settlers get to the port). Empty ones wait in
	// port, one to a landmass, and a civ with no warship fights with those
	// left over.
	//
	// The engine's own: no one boards a ship that has nowhere to land them,
	// where Civ3 would have them board and get off again.
	public class Civ3TransportAI : C7GameData.UnitAI {
		private static readonly ILogger log = Log.ForContext<Civ3TransportAI>();

		// Turns it off, for trials against it.
		public const string Off = "no-civ3-landings";

		// Turns the settlers' part of it off: they sail as in FerryAI, and
		// idle transports explore.
		public const string SettlersOff = "no-civ3-settlers-at-sea";

		internal static bool On(Player player) => Civ3War.On(player) && !AiExperiments.Has(player, Off);

		internal static bool TakesSettlers(Player player) => On(player) && !AiExperiments.Has(player, SettlersOff);

		// Landmasses with fewer tiles count as twice as far (Civ3's 0x15).
		private const int TinyLandmass = 21;

		private TilePath path;
		private string plan = "waiting";

		// Plays the ship while it stands in for a warship.
		private Civ3WarAI warship;

		// Where it takes its settlers.
		private Tile site;

		internal sealed class Landing {
			public City target;
			// The water the ship stops on, and the land next to it.
			public Tile water, shore;
		}

		private sealed class Outlook {
			public int turn = -1;
			public Tile from;
			public Landing landing;
			public int siteTurn = -1;
			public Tile siteFrom;
			public bool hasSite;
		}

		private static readonly ConditionalWeakTable<MapUnit, Outlook> outlooks = new();

		// Takes on one of our transports that has soldiers aboard, or could
		// take some to an enemy. Null otherwise.
		internal static Civ3TransportAI MaybeMake(MapUnit ship, Player player) {
			return On(player) && IsTroopship(ship) && (TakesSettlers(player) || HasWork(ship)) ? new Civ3TransportAI() : null;
		}

		private static bool IsTroopship(MapUnit unit) => SeaRoutes.IsTransport(unit) && !unit.IsLoaded();

		private static bool HasWork(MapUnit ship) => ship.PassengerCount() > 0 || CanInvade(ship);

		// Whether the unit is a soldier at sea, who goes where the ship goes.
		internal static bool IsAtSea(MapUnit unit) {
			return unit.IsLoaded() && unit.IsLandUnit() && On(unit.owner) && unit.Carrier() is MapUnit ship && SeaRoutes.IsTransport(ship);
		}

		// Whether the ship has somewhere to land soldiers. Asked by each unit
		// that might board it, so worked out once a turn.
		private static bool CanInvade(MapUnit ship) {
			Outlook outlook = outlooks.GetOrCreateValue(ship);
			int turn = EngineStorage.gameData.turn;
			if (outlook.turn != turn || outlook.from != ship.location) {
				outlook.turn = turn;
				outlook.from = ship.location;
				outlook.landing = FindLanding(ship);
			}
			return outlook.landing != null;
		}

		// The transport in the city that the unit goes aboard, or null.
		internal static MapUnit ShipFor(MapUnit unit, City port) {
			if (!On(unit.owner) || port.owner != unit.owner || !port.location.NeighborsWater() || !unit.IsLoadable()) {
				return null;
			}
			foreach (MapUnit ship in port.location.unitsOnTile) {
				if (ship.owner != unit.owner || !IsTroopship(ship) || ship.currentAI is FerryAI || ship.hitPointsRemaining < ship.maxHitPoints || !ship.CanLoad(unit)) {
					continue;
				}
				List<MapUnit> aboard = ship.Passengers();
				int settlers = aboard.Count(u => u.unitType.isSettler);
				if (unit.unitType.isSettler) {
					if (TakesSettlers(unit.owner) && settlers < ship.Capacity() / 2 && HasSiteFor(ship, unit)) {
						return ship;
					}
					continue;
				}
				if (settlers > 0) {
					if (TakesSettlers(unit.owner) && IsSoldier(unit)) {
						return ship;
					}
					continue;
				}
				if (!StockWarPlotting.IsOffensive(unit) && !unit.IsArmy()
						&& aboard.Count(StockWarPlotting.IsDefensive) >= aboard.Count(StockWarPlotting.IsOffensive)) {
					continue;
				}
				if (CanInvade(ship)) {
					return ship;
				}
			}
			return null;
		}

		private static bool IsSoldier(MapUnit unit) => StockWarPlotting.IsOffensive(unit) || StockWarPlotting.IsDefensive(unit);

		// Whether the ship has anywhere to take the settler, worked out once
		// a turn.
		private static bool HasSiteFor(MapUnit ship, MapUnit settler) {
			Outlook outlook = outlooks.GetOrCreateValue(ship);
			int turn = EngineStorage.gameData.turn;
			if (outlook.siteTurn != turn || outlook.siteFrom != ship.location) {
				outlook.siteTurn = turn;
				outlook.siteFrom = ship.location;
				outlook.hasSite = FindSite(ship, new() { settler }) != null;
			}
			return outlook.hasSite;
		}

		internal sealed class Site {
			public Tile tile, water;
			public int turns;
		}

		// The tile the ship makes for with settlers aboard, if it does, which
		// other settlers leave alone (see Civ3Sites.SettlerClaimDistance).
		internal static Tile SiteOf(MapUnit ship) {
			return ship.currentAI is Civ3TransportAI { site: Tile site } && ship.Passengers().Any(u => u.unitType.isSettler) ? site : null;
		}

		// The best place by the ship's sea for a city: of those it reaches
		// this turn, or else in 8 turns, or else at all. Null if none.
		internal static Site FindSite(MapUnit ship, List<MapUnit> aboard) {
			Player player = ship.owner;
			Dictionary<Tile, int> sail = SeaRoutes.SailingDistances(ship);
			Site[] best = new Site[3];
			int[] most = new int[3];
			foreach ((Tile t, float score) in SettlerLocationAI.GetScoredSettlerCandidates(ship.location, player, claimant: ship)) {
				if (SiteAt(t, ship, aboard, sail) is not Site found) {
					continue;
				}
				for (int stage = found.turns <= 1 ? 0 : found.turns <= 8 ? 1 : 2; stage < 3; ++stage) {
					if (score > most[stage]) {
						most[stage] = (int)score;
						best[stage] = found;
					}
				}
			}
			return best[0] ?? best[1] ?? best[2];
		}

		// How the ship puts settlers ashore on the tile, or null if it can't.
		private static Site SiteAt(Tile t, MapUnit ship, List<MapUnit> aboard, Dictionary<Tile, int> sail) {
			Tile water = null;
			foreach (Tile n in t.neighbors.Values) {
				if (n != Tile.NONE && n.IsWater() && sail.TryGetValue(n, out int distance) && (water == null || distance < sail[water])) {
					water = n;
				}
			}
			if (water == null || t.IsImpassable() || t.unitsOnTile.Any(u => u.owner != ship.owner && u.IsSeenBy(ship.owner))
					|| !aboard.Any(u => u.unitType.isSettler && u.unitType.CanMoveBetween(u.location, t))) {
				return null;
			}
			int moves = Math.Max(1, ship.MaxMovementPoints());
			int beyond = sail[water] - (int)ship.movementPoints.remaining;
			return new Site { tile = t, water = water, turns = beyond <= 0 ? 1 : 1 + (beyond + moves - 1) / moves };
		}

		// Where the ship would land what it carries (or would carry), or null.
		internal static Landing FindLanding(MapUnit ship) {
			Player player = ship.owner;
			GameData gameData = EngineStorage.gameData;
			HashSet<int> lands = gameData.cities.Where(c => !c.owner.IsIndependent && Civ3War.IsEnemy(player, c.owner, true)).Select(c => c.location.continent).ToHashSet();
			if (lands.Count == 0) {
				return null;
			}
			Dictionary<Tile, int> sail = SeaRoutes.SailingDistances(ship);
			List<MapUnit> aboard = ship.Passengers();
			Landing best = null;
			int bestDistance = int.MaxValue;
			foreach (int land in lands) {
				if (Civ3War.TargetCity(player, land) is not City target || LandingBy(target, player, sail, aboard) is not Landing landing) {
					continue;
				}
				int distance = sail[landing.water] * (gameData.map.ContinentSize(land) < TinyLandmass ? 2 : 1);
				if (distance < bestDistance) {
					best = landing;
					bestDistance = distance;
				}
			}
			return best;
		}

		private static Landing LandingBy(City target, Player player, Dictionary<Tile, int> sail, List<MapUnit> aboard) {
			Tile shore = null, water = null;
			int nearest = int.MaxValue;
			foreach ((Tile sea, int distance) in sail) {
				if (!sea.IsWater()) {
					continue;
				}
				foreach (Tile t in sea.neighbors.Values) {
					if (t == Tile.NONE || !t.IsLand() || t.continent != target.location.continent) {
						continue;
					}
					int away = t.DistanceTo(target.location);
					if (away > nearest || (t == shore && sail[water] <= distance) || !CanLandOn(t, player, aboard)) {
						continue;
					}
					if (away < nearest || sail[water] > distance) {
						(nearest, shore, water) = (away, t, sea);
					}
				}
			}
			return shore == null ? null : new Landing { target = target, shore = shore, water = water };
		}

		// Whether soldiers can go ashore there: no one else is on it, or some
		// aboard may attack from the ship and we fight or plot against them.
		private static bool CanLandOn(Tile t, Player player, List<MapUnit> aboard) {
			if (t.IsImpassable() || !AIFogOfWar.KnowsTile(player, t)) {
				return false;
			}
			Player there = t.cityAtTile?.owner ?? t.unitsOnTile.FirstOrDefault(u => u.owner != player && u.IsSeenBy(player))?.owner;
			if (there == null || there == player) {
				return !t.HasCity() && (aboard.Count == 0 || aboard.Any(u => u.unitType.CanMoveBetween(u.location, t)));
			}
			return Civ3War.IsEnemy(player, there, true) && aboard.Any(u => u.unitType.isAmphibious && u.unitType.attack > 0);
		}

		public string SummarizePlan() => "Civ3TransportAI: " + plan;

		public void UpdateOnDeath() { }

		C7GameData.UnitAI.MoveResult C7GameData.UnitAI.PlayTurnImpl(Player player, MapUnit ship) {
			List<MapUnit> aboard = ship.Passengers();
			bool settles = TakesSettlers(player);
			if (aboard.Count == 0 && !settles && !CanInvade(ship)) {
				return C7GameData.UnitAI.Result.Done;
			}
			City port = ship.location.cityAtTile is City c && c.owner == player ? c : null;
			bool hurt = ship.hitPointsRemaining < ship.maxHitPoints;
			if (port != null && hurt) {
				plan = "healing";
				return Wait(ship);
			}
			if (aboard.Count == 0) {
				return settles ? AwaitAnyone(ship, player, port) : AwaitTroops(ship, player, port);
			}
			if (settles && port != null && aboard.Any(u => u.unitType.isSettler) && !aboard.Any(IsSoldier)) {
				// Settlers don't sail alone.
				PutOff(ship, aboard.Where(u => u.unitType.isSettler));
				aboard = ship.Passengers();
				if (aboard.Count == 0) {
					plan = "waiting for a guard for its settlers";
					return Wait(ship);
				}
			}
			// Those who boarded this turn, or are hurt and in port, hold it up.
			if (port != null && aboard.Any(u => !u.movementPoints.canMove || u.hasAttackedThisTurn)) {
				plan = "loading";
				return Wait(ship);
			}
			if (settles && aboard.Any(u => u.unitType.isSettler)) {
				if (ChooseSite(ship, player, aboard) is Site goal && (!hurt || goal.turns <= 1)) {
					site = goal.tile;
					plan = $"to settle {site}";
					if (ship.location == goal.water || (ship.location.IsWater() && ship.location.neighbors.Values.Contains(site))) {
						return C7GameData.UnitAI.MoveResult.MoveRequested(PutAshore(player, ship, site, site.ToString()));
					}
					return Sail(ship, goal.water);
				}
				site = null;
				if (port == null) {
					plan = "taking its settlers home";
					return SailHome(ship, player);
				}
				PutOff(ship, aboard.Where(u => u.unitType.isSettler));
				aboard = ship.Passengers();
				if (aboard.Count == 0) {
					return Wait(ship);
				}
			}
			Landing landing = FindLanding(ship);
			if (landing == null) {
				plan = "taking them home";
				if (port == null) {
					return SailHome(ship, player);
				}
				PutOff(ship, aboard);
				return Wait(ship);
			}
			plan = $"to land by {landing.target.name}";
			if (ship.location == landing.water) {
				return C7GameData.UnitAI.MoveResult.MoveRequested(PutAshore(player, ship, landing.shore, landing.target.name));
			}
			return Sail(ship, landing.water);
		}

		// The site it was making for while that is still open, and otherwise
		// the best now.
		private Site ChooseSite(MapUnit ship, Player player, List<MapUnit> aboard) {
			if (site != null && SettlerLocationAI.IsStillValidSite(site, player)
					&& SiteAt(site, ship, aboard, SeaRoutes.SailingDistances(ship)) is Site same) {
				return same;
			}
			site = null;
			return FindSite(ship, aboard);
		}

		private static void PutOff(MapUnit ship, IEnumerable<MapUnit> units) {
			foreach (MapUnit u in units.ToList()) {
				u.UnboardTransport(ship);
				u.Wake();
				u.currentAI = null;
			}
		}

		// An empty transport stays in port on a landmass with no other, or
		// goes to one. Those left over fight as warships while the civ has
		// none, and otherwise wait in any port with no transport.
		private C7GameData.UnitAI.MoveResult AwaitAnyone(MapUnit ship, Player player, City port) {
			plan = "waiting for passengers";
			site = null;
			bool transportIn(City c) => c.location.unitsOnTile.Any(u => u != ship && u.owner == player && SeaRoutes.IsTransport(u));
			HashSet<int> served = player.cities.Where(transportIn).Select(c => c.location.continent).ToHashSet();
			if (port != null && !served.Contains(port.location.continent)) {
				return Wait(ship);
			}
			Dictionary<Tile, int> sail = SeaRoutes.SailingDistances(ship);
			if (Berth(ship, player, sail, c => !served.Contains(c.location.continent)) is City lone) {
				return Sail(ship, lone.location);
			}
			if (ship.unitType.attack > 0 && ship.unitType.defense > 0 && Civ3WarAI.ShipsOn(player) && !HasWarships(player)) {
				plan = "standing in for a warship";
				return C7GameData.UnitAI.MoveResult.MoveRequested(Fight(ship, player));
			}
			if (port != null && !transportIn(port)) {
				return Wait(ship);
			}
			City berth = Berth(ship, player, sail, c => c != port && !transportIn(c));
			return berth != null ? Sail(ship, berth.location) : port != null ? Wait(ship) : SailHome(ship, player);
		}

		private static bool HasWarships(Player player) {
			return player.units.Any(Civ3WarAI.PlaysShip) || player.cities.Any(c => c.itemBeingProduced is UnitPrototype type && !SeaRoutes.IsTransport(type)
				&& type.flags.Contains(C7GameData.Save.SaveUnitPrototype.Flag.AINavalPower));
		}

		private async Task<bool> Fight(MapUnit ship, Player player) {
			Tile from = ship.location;
			float moves = ship.movementPoints.remaining;
			warship ??= new Civ3WarAI(ship, player);
			bool alive = await warship.PlayTurnImpl(player, ship).PendingMove;
			if (alive && PlayerAI.IsStillOurs(ship, player) && ship.location == from && ship.movementPoints.remaining == moves) {
				ship.SkipTurn();
			}
			return alive && PlayerAI.IsStillOurs(ship, player);
		}

		// The nearest such port, and rather on a landmass with many of our
		// cities, and the capital's.
		private static City Berth(MapUnit ship, Player player, Dictionary<Tile, int> sail, Func<City, bool> suits) {
			int capital = player.cities.Find(c => c.IsCapital())?.location.continent ?? -1;
			int worth(City c) => (sail[c.location] + 100 / player.cities.Count(o => o.location.continent == c.location.continent))
				* (c.location.continent != capital ? 2 : 1);
			return player.cities.Where(c => sail.ContainsKey(c.location) && suits(c)).MinBy(worth);
		}

		// An empty transport waits in a port with no other: the nearest, and
		// rather on a landmass with many of our cities, and the capital's.
		private C7GameData.UnitAI.MoveResult AwaitTroops(MapUnit ship, Player player, City port) {
			plan = "waiting for troops";
			int others(City c) => c.location.unitsOnTile.Count(u => u != ship && u.owner == player && SeaRoutes.IsTransport(u));
			if (port != null && others(port) == 0) {
				return Wait(ship);
			}
			Dictionary<Tile, int> sail = SeaRoutes.SailingDistances(ship);
			City berth = Berth(ship, player, sail, c => c != port && others(c) == 0);
			return berth != null ? Sail(ship, berth.location) : port != null ? Wait(ship) : SailHome(ship, player);
		}

		private C7GameData.UnitAI.MoveResult SailHome(MapUnit ship, Player player) {
			Dictionary<Tile, int> sail = SeaRoutes.SailingDistances(ship);
			City home = player.cities.Where(c => sail.ContainsKey(c.location)).MinBy(c => sail[c.location]);
			return home != null ? Sail(ship, home.location) : Wait(ship);
		}

		private static C7GameData.UnitAI.MoveResult Wait(MapUnit ship) {
			ship.SkipTurn();
			return C7GameData.UnitAI.Result.InProgress;
		}

		private C7GameData.UnitAI.MoveResult Sail(MapUnit ship, Tile to) {
			if (path == null || path.destination != to || path.PathLength() <= 0) {
				path = PathingAlgorithmChooser.GetAlgorithm(ship).PathFrom(ship.location, to, ship);
			}
			C7GameData.UnitAI.MoveResult moved = this.TryToMoveAlongPath(ship, ref path);
			if (moved.Result == C7GameData.UnitAI.Result.Error) {
				path = null;
				return Wait(ship);
			}
			return moved;
		}

		private static async Task<bool> PutAshore(Player player, MapUnit ship, Tile shore, string where) {
			TileDirection direction = ship.location.DirectionTo(shore);
			// Those that may fight their way ashore go first, then the
			// attackers, and settlers last.
			foreach (MapUnit u in ship.Passengers().OrderBy(u => u.unitType.isSettler).ThenByDescending(u => u.unitType.isAmphibious).ThenByDescending(StockWarPlotting.IsOffensive).ToList()) {
				if (!PlayerAI.IsStillOurs(u, player) || !u.movementPoints.canMove) {
					continue;
				}
				bool foe = shore.HasCity() && shore.cityAtTile.owner != player || shore.unitsOnTile.Any(o => o.owner != player && o.IsSeenBy(player));
				if (foe && !u.unitType.isAmphibious) {
					continue;
				}
				if (shore.cityAtTile is City city && Civ3War.Plots(player, city.owner)) {
					Civ3War.Declare(player, city.owner);
				}
				if (!u.CanEnter(shore)) {
					continue;
				}
				u.Wake();
				await u.Move(direction);
				if (PlayerAI.IsStillOurs(u, player)) {
					u.currentAI = null;
				}
			}
			log.Information("{Ship} landed at {Shore} by {City}, with {Left} still aboard", ship, shore, where, ship.PassengerCount());
			if (PlayerAI.IsStillOurs(ship, player)) {
				ship.SkipTurn();
				return true;
			}
			return false;
		}
	}
}
