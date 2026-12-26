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
	// The engine's own: settlers sail as in FerryAI, idle transports explore,
	// and no one boards a ship that has nowhere to land them, where Civ3
	// would have them board and get off again.
	public class Civ3TransportAI : C7GameData.UnitAI {
		private static readonly ILogger log = Log.ForContext<Civ3TransportAI>();

		// Turns it off, for trials against it.
		public const string Off = "no-civ3-landings";

		internal static bool On(Player player) => Civ3War.On(player) && !AiExperiments.Has(player, Off);

		// Landmasses with fewer tiles count as twice as far (Civ3's 0x15).
		private const int TinyLandmass = 21;

		private TilePath path;
		private string plan = "waiting";

		internal sealed class Landing {
			public City target;
			// The water the ship stops on, and the land next to it.
			public Tile water, shore;
		}

		private sealed class Outlook {
			public int turn = -1;
			public Tile from;
			public Landing landing;
		}

		private static readonly ConditionalWeakTable<MapUnit, Outlook> outlooks = new();

		// Takes on one of our transports that has soldiers aboard, or could
		// take some to an enemy. Null otherwise.
		internal static Civ3TransportAI MaybeMake(MapUnit ship, Player player) {
			return On(player) && IsTroopship(ship) && HasWork(ship) ? new Civ3TransportAI() : null;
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
				if (aboard.Any(u => u.unitType.isSettler)) {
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
			if (aboard.Count == 0 && !CanInvade(ship)) {
				return C7GameData.UnitAI.Result.Done;
			}
			City port = ship.location.cityAtTile is City c && c.owner == player ? c : null;
			bool hurt = ship.hitPointsRemaining < ship.maxHitPoints;
			if (port != null && hurt) {
				plan = "healing";
				return Wait(ship);
			}
			if (aboard.Count == 0) {
				return AwaitTroops(ship, player, port);
			}
			// Those who boarded this turn, or are hurt and in port, hold it up.
			if (port != null && aboard.Any(u => !u.movementPoints.canMove || u.hasAttackedThisTurn)) {
				plan = "loading";
				return Wait(ship);
			}
			Landing landing = FindLanding(ship);
			if (landing == null) {
				plan = "taking them home";
				if (port == null) {
					return SailHome(ship, player);
				}
				foreach (MapUnit u in aboard) {
					u.UnboardTransport(ship);
					u.currentAI = null;
				}
				return Wait(ship);
			}
			plan = $"to land by {landing.target.name}";
			if (ship.location == landing.water) {
				return C7GameData.UnitAI.MoveResult.MoveRequested(PutAshore(player, ship, landing));
			}
			return Sail(ship, landing.water);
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
			int capital = player.cities.Find(c => c.IsCapital())?.location.continent ?? -1;
			int worth(City c) => (sail[c.location] + 100 / player.cities.Count(o => o.location.continent == c.location.continent))
				* (c.location.continent != capital ? 2 : 1);
			City berth = player.cities.Where(c => c != port && sail.ContainsKey(c.location) && others(c) == 0).MinBy(worth);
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

		private static async Task<bool> PutAshore(Player player, MapUnit ship, Landing landing) {
			TileDirection direction = ship.location.DirectionTo(landing.shore);
			// Those that may fight their way ashore go first, then the
			// attackers.
			foreach (MapUnit u in ship.Passengers().OrderByDescending(u => u.unitType.isAmphibious).ThenByDescending(StockWarPlotting.IsOffensive).ToList()) {
				if (!PlayerAI.IsStillOurs(u, player) || !u.movementPoints.canMove) {
					continue;
				}
				bool foe = landing.shore.HasCity() && landing.shore.cityAtTile.owner != player || landing.shore.unitsOnTile.Any(o => o.owner != player && o.IsSeenBy(player));
				if (foe && !u.unitType.isAmphibious) {
					continue;
				}
				if (landing.shore.cityAtTile is City city && Civ3War.Plots(player, city.owner)) {
					Civ3War.Declare(player, city.owner);
				}
				if (!u.CanEnter(landing.shore)) {
					continue;
				}
				u.Wake();
				await u.Move(direction);
				if (PlayerAI.IsStillOurs(u, player)) {
					u.currentAI = null;
				}
			}
			log.Information("{Ship} landed at {Shore} by {City}, with {Left} still aboard", ship, landing.shore, landing.target.name, ship.PassengerCount());
			if (PlayerAI.IsStillOurs(ship, player)) {
				ship.SkipTurn();
				return true;
			}
			return false;
		}
	}
}
