using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using C7GameData;
using C7GameData.Save;
using static C7GameData.PlayerRelationship;

namespace C7Engine.AI.UnitAI {
	// How Civ3's AI flies its bombers (Unit_ai_move_air_bombard_unit,
	// 0x458a50) and its fighters (Unit_ai_move_air_defense_unit, 0x459bb0).
	//
	// Bombers gather at the bases within reach of a city our army is at, and
	// bomb whatever in range is worth most for the fighters and missiles that
	// guard it. With no such city they bomb from where they are, or move up
	// to the base nearest any enemy. Fighters gather where foreign bombers
	// can reach, one in each city on watch, and the others bomb.
	//
	// Bases are cities with defenders enough and carriers. Civ3's AI builds
	// no airfields and bases nothing at them.
	//
	// A helicopter (Unit_ai_move_air_transport, 0x45bf00) drops whoever is
	// aboard near the city we are after on a landmass in range, and otherwise
	// goes to the city from which it could, with most soldiers in it. The
	// soldiers board by themselves (Civ3WarAI.BoardHelicopterHere).
	internal static class Civ3AirAI {
		// Turns it off, for trials against it.
		public const string Off = "no-civ3-air";

		// A bomber beyond this many others at a base looks for another.
		private const int CrowdedBase = 2;

		internal static bool On(Player player) => Civ3War.On(player) && !AiExperiments.Has(player, Off);

		private static bool Is(MapUnit u, SaveUnitPrototype.Flag strategy) => u.unitType.flags.Contains(strategy);

		internal static async Task PlayTurn(Player player, MapUnit unit) {
			if (!unit.movementPoints.canMove || unit.hitPointsRemaining <= 0) {
				return;
			}
			AIFogOfWar.Refresh(player);
			if (!unit.IsAtAirBase()) {
				if (Bases(player, unit).MinBy(t => t.DistanceTo(unit.location)) is Tile home) {
					unit.Rebase(home);
				}
			} else if (unit.hitPointsRemaining < unit.maxHitPoints) {
				Unload(unit);
				unit.Fortify();
			} else if (IsHelicopter(unit)) {
				PlayHelicopter(player, unit);
			} else if (Is(unit, SaveUnitPrototype.Flag.AIAirDefense) && unit.unitType.actions.Contains(UnitAction.Intercept)) {
				await PlayFighter(player, unit);
			} else {
				await PlayBomber(player, unit);
			}
		}

		// ---- Bases ----

		// Whether a city has the defenders to keep aircraft safe (the city's
		// eleventh virtual function, 0x436d50): all it wants, or one less
		// with no enemy within three tiles, and never under two.
		internal static bool IsSafe(City city, Player player) {
			int wanted = Civ3Production.WantedDefenders(city, player) - (Civ3War.StrangersNear(player, city.location, 3, atWar: true) ? 0 : 1);
			return Civ3WarAI.Defenders(player, city.location) >= Math.Max(2, wanted);
		}

		private static bool IsSafeHere(Player player, MapUnit unit) => unit.IsLoaded() || unit.location.cityAtTile is not City city || IsSafe(city, player);

		// Where the aircraft is or can get to, and be safe.
		private static List<Tile> Bases(Player player, MapUnit unit) {
			List<Tile> bases = player.cities.Where(c => (c.location == unit.location || unit.CanRebaseTo(c.location)) && IsSafe(c, player)).Select(c => c.location).ToList();
			foreach (MapUnit ship in player.units) {
				if (ship.unitType.canCarryAircraft && !ship.location.HasCity() && !bases.Contains(ship.location)
						&& (ship.location == unit.location || unit.CanRebaseTo(ship.location))) {
					bases.Add(ship.location);
				}
			}
			return bases;
		}

		private static int Others(MapUnit unit, Tile t, SaveUnitPrototype.Flag strategy) => t.unitsOnTile.Count(u => u != unit && u.owner == unit.owner && Is(u, strategy));

		// ---- Bombers ----

		private static async Task PlayBomber(Player player, MapUnit unit) {
			Tile target = BestTarget(player, unit);
			List<Tile> bases = Bases(player, unit);
			if (FrontBase(player, unit, bases) is Tile front) {
				if (front != unit.location) {
					unit.Rebase(front);
					return;
				}
			} else if ((target == null || !IsSafeHere(player, unit)) && ForwardBase(player, unit, bases) is Tile forward && forward != unit.location) {
				unit.Rebase(forward);
				return;
			}
			if (target != null) {
				await Bomb(player, unit, target);
			} else {
				unit.Fortify();
			}
		}

		// The base with a city our army is at in range: the one that wants
		// bombers most.
		private static Tile FrontBase(Player player, MapUnit unit, List<Tile> bases) {
			GameData gameData = EngineStorage.gameData;
			List<City> sieges = gameData.cities.Where(c => c.owner != player && !c.owner.IsIndependent && AtWar(player, c.owner)).Select(c => c.location.continent).Distinct()
				.Select(land => Civ3War.TargetCity(player, land)).Where(c => c != null && AtWar(player, c.owner) && Civ3WarAI.UnderSiege(player, c)).ToList();
			Tile best = null;
			int bestWorth = 0;
			foreach (Tile t in bases) {
				foreach (City siege in sieges.Where(c => c.location.DistanceTo(t) <= unit.OperationalRange())) {
					int land = siege.location.continent;
					int wanted = player.cities.Count(c => c.location.continent == land) + 1 + (Civ3War.Invaded(player, land) ? 1 : 0);
					int worth = Math.Max(1, 2 * wanted - Others(unit, t, SaveUnitPrototype.Flag.AIAirBombard));
					if (worth > bestWorth) {
						(best, bestWorth) = (t, worth);
					}
				}
			}
			return best;
		}

		// The base nearest any enemy city that is not crowded.
		private static Tile ForwardBase(Player player, MapUnit unit, List<Tile> bases) {
			List<Tile> enemies = EngineStorage.gameData.cities.Where(c => c.owner != player && !c.owner.IsIndependent && AtWar(player, c.owner)
				&& AIFogOfWar.KnowsTile(player, c.location)).Select(c => c.location).ToList();
			return enemies.Count == 0 ? null
				: bases.Where(t => Others(unit, t, SaveUnitPrototype.Flag.AIAirBombard) <= CrowdedBase).MinBy(t => enemies.Min(e => e.DistanceTo(t)));
		}

		private static List<MapUnit> Interceptors(Player player) {
			return EngineStorage.gameData.players.Where(p => p != player && !p.defeated && AtWar(player, p))
				.SelectMany(p => p.units).Where(u => u.IsAirUnit() && u.isOnAirSuperiority && AIFogOfWar.SeesUnitsOn(player, u.location)).ToList();
		}

		// The enemy fighters and missile batteries that guard the tile (Civ3
		// 0x44d240).
		private static int Guards(Tile t, List<MapUnit> interceptors) {
			return interceptors.Count(u => u.location.DistanceTo(t) <= u.InterceptionRadius())
				+ (t.cityAtTile is City c && c.constructed_buildings.Any(b => b.building.airPower > 0) ? 1 : 0);
		}

		// The tile in range most worth bombing, for each interceptor and
		// missile battery that guards it and one.
		internal static Tile BestTarget(Player player, MapUnit unit) {
			if (!unit.CanFlyMission(UnitAction.Bombing) || !unit.CanAttackAgainThisTurn() || !IsInAnyWar(player, EngineStorage.gameData.players)) {
				return null;
			}
			List<MapUnit> interceptors = Interceptors(player);
			Civ3WarAI eyes = new(unit, player);
			Tile best = null;
			double bestValue = 0;
			foreach (Tile t in unit.location.GetTilesWithinRankDistance(unit.OperationalRange())) {
				if (t.OwningPlayer() is null && t.unitsOnTile.Count == 0) {
					continue;
				}
				double value = eyes.BombardValue(t, inSight: true);
				if (value <= bestValue) {
					continue;
				}
				value /= Guards(t, interceptors) + 1;
				if (value > bestValue) {
					(best, bestValue) = (t, value);
				}
			}
			return best;
		}

		// Bombs the tile; a city we are not after ourselves by precision
		// strike, with an aircraft that can.
		private static async Task Bomb(Player player, MapUnit unit, Tile target) {
			unit.Wake();
			AiExperiments.onFlight?.Invoke(player, AiExperiments.Flight.Bombing);
			if (target.cityAtTile is City city && unit.CanPrecisionBombTile(target) && Civ3War.TargetCity(player, target.continent) != city
					&& (city.residents.Count > 1 || city.constructed_buildings.Count > 0)) {
				await unit.PrecisionBomb(target);
			} else {
				await unit.AirBomb(target);
			}
		}

		// ---- Fighters ----

		private static async Task PlayFighter(Player player, MapUnit unit) {
			// One in each city keeps watch.
			if (unit.location.cityAtTile is City city && IsSafe(city, player) && OnWatch(unit) < 1) {
				Watch(unit);
				return;
			}
			Tile best = null;
			int bestWorth = 0;
			foreach (Tile t in Bases(player, unit)) {
				int worth = (Threat(player, t) + 1) / (Others(unit, t, SaveUnitPrototype.Flag.AIAirDefense) + 1);
				if (worth > bestWorth) {
					(best, bestWorth) = (t, worth);
				}
			}
			if (best != null && best != unit.location) {
				unit.Rebase(best);
				return;
			}
			if (OnWatch(unit) >= Threat(player, unit.location) && BestTarget(player, unit) is Tile target) {
				await Bomb(player, unit, target);
			} else {
				Watch(unit);
			}
		}

		// ---- Helicopters ----

		// A smaller landmass counts for half.
		private const int TinyLand = 21;

		internal static bool IsHelicopter(MapUnit u) => Is(u, SaveUnitPrototype.Flag.AIAirTransport) && u.IsAirdroppingTransport();

		private static void PlayHelicopter(Player player, MapUnit unit) {
			unit.Wake();
			if (unit.CanAirdropFrom()) {
				List<MapUnit> interceptors = Interceptors(player);
				if (new Civ3WarAI(unit, player).BestDrop(t => Guards(t, interceptors) == 0) is Tile zone) {
					unit.Airdrop(zone);
					AiExperiments.onFlight?.Invoke(player, AiExperiments.Flight.Drop);
					AirdropAI.onAirdrop?.Invoke(unit, zone);
					return;
				}
			}
			GameData gameData = EngineStorage.gameData;
			List<City> targets = gameData.cities.Select(c => c.location.continent).Distinct()
				.Select(land => Civ3War.TargetCity(player, land)).Where(c => c != null).ToList();
			Tile best = null;
			int bestWorth = 0;
			foreach (City c in player.cities.Where(c => IsSafe(c, player) && (c.location == unit.location || unit.CanRebaseTo(c.location)))) {
				foreach (City target in targets.Where(t => t.location.DistanceTo(c.location) <= unit.OperationalRange())) {
					if (c.location == unit.location) {
						// It is well placed where it is.
						Unload(unit);
						unit.Fortify();
						return;
					}
					int worth = 1 + c.location.unitsOnTile.Count(u => u.owner == player && u.IsLandUnit() && (StockWarPlotting.IsOffensive(u) || StockWarPlotting.IsDefensive(u)));
					worth *= Others(unit, c.location, SaveUnitPrototype.Flag.AIAirTransport) == 0 ? 2 : 1;
					worth *= gameData.map.ContinentSize(target.location.continent) > TinyLand ? 2 : 1;
					if (worth > bestWorth) {
						(best, bestWorth) = (c.location, worth);
					}
				}
			}
			if (best != null) {
				unit.Rebase(best);
			}
			Unload(unit);
			if (best == null) {
				unit.Fortify();
			}
		}

		// Lets off whoever is aboard, in a city.
		private static void Unload(MapUnit unit) {
			if (IsHelicopter(unit) && unit.location.HasCity()) {
				foreach (MapUnit passenger in unit.Passengers().ToList()) {
					passenger.UnboardTransport(unit);
				}
			}
		}

		private static void Watch(MapUnit unit) {
			if (unit.CanFlyAirSuperiority()) {
				unit.FlyAirSuperiority();
			} else {
				unit.Fortify();
			}
		}

		private static int OnWatch(MapUnit unit) => unit.location.unitsOnTile.Count(u => u != unit && u.owner == unit.owner && u.isOnAirSuperiority);

		// The foreign bombers that can reach the tile: sixteen for each of
		// an enemy's, one for each other we see (Civ3 0x44d0a0).
		private static int Threat(Player player, Tile tile) {
			int threat = 0;
			foreach (Player other in EngineStorage.gameData.players) {
				if (other == player || other.defeated) {
					continue;
				}
				foreach (MapUnit u in other.units) {
					if (u.IsAirUnit() && u.unitType.bombard > 0 && u.location != null && u.location.DistanceTo(tile) <= u.OperationalRange()
							&& AIFogOfWar.SeesUnitsOn(player, u.location)) {
						threat += AtWar(player, other) ? 16 : 1;
					}
				}
			}
			return threat;
		}
	}
}
