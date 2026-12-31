using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using C7Engine.AI;
using C7Engine.AI.UnitAI;
using C7Engine.Pathing;
using C7GameData;
using C7GameData.AIData;
using Serilog;

namespace C7Engine {
	public class SettlerAI : UnitAI {
		private static ILogger log = Log.ForContext<SettlerAI>();
		public SettlerAIData data;

		public static SettlerAIData MakeAiData(MapUnit unit, Player player) {
			SettlerAIData settlerAiData = new SettlerAIData();
			settlerAiData.goal = SettlerAIData.SettlerGoal.BUILD_CITY;
			// Under Rising Tide the first city goes a few tiles inland if the
			// land there lasts longer (see TideAI), but no further: every
			// turn without a city is lost. A civ whose cities the sea has
			// all taken looks further, for land that lasts a little less.
			Tile firstSite = Tile.NONE;
			if (player.cities.Count == 0 && TideAI.IsOn()) {
				firstSite = SettlerLocationAI.FindSettlerLocation(unit.location, player, maxDistance: TideAI.FirstCityMaxWalk);
				if (firstSite == Tile.NONE) {
					firstSite = SettlerLocationAI.FindSettlerLocation(unit.location, player, tideWaves: TideAI.MinKeptSiteWaves);
				}
			}
			if (firstSite != Tile.NONE && firstSite != unit.location) {
				settlerAiData.destination = firstSite;
				ChooseRoute(unit, player, settlerAiData);
				log.Information($"Set AI for unit {unit.id} of {unit.owner.civilization.name} to found the first city inland at {firstSite}");
			} else if (player.cities.Count == 0 && AI.Advanced.FirstCity.Site(player, unit.location) is Tile better && better != unit.location
					&& !player.units.Exists(u => u != unit && u.currentAI is SettlerAI)) {
				// The Advanced AI's first settler may walk to a much better
				// place close by.
				settlerAiData.destination = better;
				ChooseRoute(unit, player, settlerAiData);
				log.Information($"Set AI for unit {unit.id} of {unit.owner.civilization.name} to found the first city at {better}");
			} else if (player.cities.Count == 0 && CanFoundCityHere(unit, player)
					&& !(player.IsAdvancedAi && player.units.Exists(u => u != unit && u.currentAI is SettlerAI { data.destination: Tile to } && to != Tile.NONE && to.DistanceTo(unit.location) <= 2))) {
				//If it's the starting settler, have it settle in place.  Otherwise, use an AI to find a location.
				settlerAiData.destination = unit.location;
				log.Information("No cities yet!  Set AI for unit to settler AI with destination of " + settlerAiData.destination);
			} else if (Civ3TransportAI.TakesSettlers(player)) {
				PlanAsCiv3(unit, player, settlerAiData);
			} else {
				bool routed = AI.Advanced.Voyages.On(player);
				settlerAiData.destination = routed ? AI.Advanced.Voyages.ChooseSite(unit, player, settlerAiData) : SettlerLocationAI.FindSettlerLocation(unit.location, player);
				// As in FindNewDestination, under Rising Tide.
				if (settlerAiData.destination == Tile.NONE && TideAI.IsOn()) {
					settlerAiData.destination = SettlerLocationAI.FindSettlerLocation(unit.location, player, tideWaves: TideAI.MinKeptSiteWaves);
					routed = false;
				}
				if (settlerAiData.destination == Tile.NONE) {
					//This is possible if all tiles within 4 tiles of a city are either not land, or already claimed
					//by another colonist.  Longer-term, the AI shouldn't be building settlers if that is the case,
					//but right now we'll just spike the football to stop the clock and avoid building immediately next to another city.
					settlerAiData.goal = SettlerAIData.SettlerGoal.JOIN_CITY;
					log.Information($"Set AI for unit {unit.id} of {unit.owner.civilization.name} to JOIN_CITY due to lack of locations to settle");
					if (player.IsAdvancedAi) {
						AI.Advanced.Empire.NowhereToSettle(player, unit.location);
					}
				} else {
					if (!routed) {
						ChooseRoute(unit, player, settlerAiData);
					}
					log.Information($"Set AI for unit {unit.id} of {unit.owner.civilization.name} to BUILD_CITY with destination of " + settlerAiData.destination);
				}

				// TODO: return the ranked list, so we can check paths here and avoid duplicate calculations.
			}
			return settlerAiData;
		}

		// Where Civ3's settlers go (0x4619a0): to the best site within a few
		// turns; or else aboard a transport that will take them, here or in
		// the nearest port of ours on the landmass; or else to the nearest
		// site on the landmass; or else home, until a transport comes. A
		// civ with nowhere to settle on the whole map, or twice the cities it
		// can run well, has them join a city (see JoinCityAsCiv3).
		private static void PlanAsCiv3(MapUnit unit, Player player, SettlerAIData data) {
			data.port = null;
			data.ferry = null;
			data.landing = null;
			data.pathToDestination = null;
			data.destination = null;
			bool enough = player.cities.Count >= 2 * Math.Max(1, player.GetAdjustedOptimalCityNumber(EngineStorage.gameData));
			Dictionary<Tile, float> scores = enough ? new()
				: SettlerLocationAI.GetScoredSettlerCandidates(unit.location, player, data.unreachableDestinations);
			if (enough || (scores.Count == 0 && (!EndsAsCiv3(player) || !SettlerLocationAI.IsLandLeft(player)))) {
				data.goal = SettlerAIData.SettlerGoal.JOIN_CITY;
				log.Information($"Settler {unit.id} of {player.civilization.name} has nowhere to settle and joins a city");
				return;
			}
			PathingAlgorithm algorithm = PathingAlgorithmChooser.GetAlgorithm(unit);
			Dictionary<Tile, float> ashore = scores.Where(s => s.Key.continent == unit.location.continent).ToDictionary(s => s.Key, s => s.Value);
			Tile site = Civ3Sites.ChooseNear(unit.location, player, ashore);
			if (site == null) {
				List<Tile> ports = player.cities.Where(c => c.location.continent == unit.location.continent && Civ3TransportAI.ShipFor(unit, c) != null)
					.Select(c => c.location).OrderBy(t => t.DistanceTo(unit.location)).ToList();
				if (ports.Contains(unit.location)) {
					data.goal = SettlerAIData.SettlerGoal.SAIL;
					data.destination = unit.location;
					return;
				}
				if (ports.Count > 0 && algorithm.FindFirstReachable(unit.location, ports, unit, out TilePath toPort) >= 0) {
					data.goal = SettlerAIData.SettlerGoal.SAIL;
					data.destination = toPort.destination;
					data.pathToDestination = toPort;
					log.Information($"Settler {unit.id} makes for the transport at {data.destination}");
					return;
				}
				site = ashore.Count > 0 ? Civ3Sites.Choose(unit.location, player, ashore) : null;
			}
			if (site == null) {
				data.goal = SettlerAIData.SettlerGoal.SAIL;
				log.Information($"Settler {unit.id} waits for a transport");
				return;
			}
			data.goal = SettlerAIData.SettlerGoal.BUILD_CITY;
			data.destination = site;
			data.pathToDestination = algorithm.PathFrom(unit.location, site, unit);
			log.Information($"Settler {unit.id} goes to found a city at {site}");
		}

		// Boards a transport, or goes where there is one, or waits.
		private C7GameData.UnitAI.MoveResult GoToSea(MapUnit unit, Player player) {
			City port = data.destination?.cityAtTile;
			if (port == null || port.owner != player || Civ3TransportAI.ShipFor(unit, port) == null) {
				PlanAsCiv3(unit, player, data);
				if (data.goal != SettlerAIData.SettlerGoal.SAIL) {
					return C7GameData.UnitAI.Result.InProgress;
				}
				port = data.destination?.cityAtTile;
			}
			if (port != null && unit.location == port.location && Civ3TransportAI.ShipFor(unit, port) is MapUnit ship) {
				// Its escort boards by itself, as any soldier there does.
				if (data.escort?.currentAI is EscortAI escort) {
					escort.data.unitToEscort = null;
					data.escort.currentAI = null;
					data.escort.Wake();
				}
				data.escort = null;
				unit.Wake();
				unit.BoardTransport(ship);
				log.Information($"Settler {unit.id} boards {ship}");
				unit.movementPoints.onConsumeAll();
				return C7GameData.UnitAI.Result.InProgress;
			}
			if (port == null && (unit.location.cityAtTile?.owner == player || !EndsAsCiv3(player))) {
				unit.movementPoints.onConsumeAll();
				return C7GameData.UnitAI.Result.InProgress;
			}
			if (WaitForEscort(unit, player) is C7GameData.UnitAI.MoveResult waits) {
				return waits;
			}
			if (port == null) {
				if (GoHome(unit, player) is C7GameData.UnitAI.MoveResult home) {
					return home;
				}
				unit.movementPoints.onConsumeAll();
				return C7GameData.UnitAI.Result.InProgress;
			}
			C7GameData.UnitAI.MoveResult moved = this.TryToMoveAlongPath(unit, ref data.pathToDestination);
			if (moved.Result == C7GameData.UnitAI.Result.Error) {
				data.destination = null;
				unit.movementPoints.onConsumeAll();
				return C7GameData.UnitAI.Result.InProgress;
			}
			return moved;
		}

		// Walks to the destination, or goes by sea when that is quicker by
		// SeaRoutes.TurnsSavedToSail turns or more, or the only way there.
		// (An AI heuristic, not a Civ3 rule.) Returns about how many turns that
		// takes, int.MaxValue if there is no way.
		internal static int ChooseRoute(MapUnit unit, Player player, SettlerAIData data) {
			data.port = null;
			data.ferry = null;
			data.landing = null;
			data.waitingSinceTurn = -1;

			PathingAlgorithm algorithm = PathingAlgorithmChooser.GetAlgorithm(unit);
			TilePath walk = algorithm.PathFrom(unit.location, data.destination, unit);
			data.pathToDestination = walk;
			int walkTurns = walk != null && walk.PathLength() > 0
				? walk.PathCost(player, unit.location, unit.MaxMovementPoints(), unit.movementPoints.remaining)
				: int.MaxValue;

			// Sailing can't save enough turns on a short walk.
			if (walkTurns <= SeaRoutes.TurnsSavedToSail) {
				return walkTurns;
			}
			int maxTurns = walkTurns == int.MaxValue ? int.MaxValue : walkTurns - SeaRoutes.TurnsSavedToSail + 1;
			SeaRoutes.Voyage voyage = SeaRoutes.PlanVoyage(unit, data.destination, maxTurns);
			if (voyage == null) {
				return walkTurns;
			}
			data.port = voyage.port;
			data.landing = voyage.landing;
			data.pathToDestination = voyage.port.location == unit.location ? null : algorithm.PathFrom(unit.location, voyage.port.location, unit);
			log.Information("Settler {Unit} will sail from {Port} to land at {Landing}, about {Turns} turns rather than {WalkTurns}",
				unit.id, voyage.port, voyage.landing, voyage.turns, walkTurns == int.MaxValue ? "never" : walkTurns);
			return voyage.turns;
		}

		public SettlerAI(SettlerAIData d) {
			data = d;
		}

		public void UpdateOnDeath() {
			// When we're destroyed, clear out our reference to the unit we're
			// being escorted by, and clear our their reference to us.
			if (data.escort != null && data.escort.currentAI is EscortAI escortAi) {
				escortAi.data.unitToEscort = null;
			}
			data.escort = null;
			if (data.ferry?.currentAI is FerryAI ferryAi && ferryAi.data.settler != null) {
				ferryAi.data.settler = null;
			}
			data.ferry = null;
		}

		C7GameData.UnitAI.MoveResult UnitAI.PlayTurnImpl(Player player, MapUnit unit) {
			// Aboard a ferry, which does the moving. Whether the site is still
			// open is looked at again ashore.
			if (unit.IsLoaded() && (data.port != null || data.goal == SettlerAIData.SettlerGoal.SAIL)) {
				unit.movementPoints.onConsumeAll();
				return C7GameData.UnitAI.Result.InProgress;
			}
			// An escort slowed by rough ground that has fallen further behind
			// than we look for one is let go, and we go on alone (as a
			// settler with no escort to hand does) rather than drawing it on
			// across the map. (An AI heuristic.)
			// The Standard AI's waits for its escort instead (see
			// WaitForEscort).
			if (data.escort != null && !Civ3War.On(player) && data.escort.location.DistanceTo(unit.location) > ESCORT_SEARCH_DISTANCE) {
				log.Information($"Settler {unit.id} leaves behind its escort {data.escort.id}");
				if (data.escort.currentAI is EscortAI escortAi) {
					escortAi.data.unitToEscort = null;
				}
				data.escort = null;
			}
			switch (data.goal) {
				case SettlerAIData.SettlerGoal.BUILD_CITY:
					// The site may have been spoiled on the way (a city
					// founded near it, borders grown over it). Finding
					// another keeps our escort and the sites already ruled
					// out, which a new plan would lose.
					if (!SettlerLocationAI.IsStillValidSite(data.destination, player)) {
						log.Information("Seeking new destination for settler " + unit.id + " headed to " + data.destination);
						return FindNewDestination(unit, player);
					}

					if (unit.location == data.destination) {
						// The same rules as for a human's settler, and no
						// founding cities inside another civ's borders.
						if (!CanFoundCityHere(unit, player)) {
							log.Information("Settler " + unit.id + " can't build a city at " + data.destination + ", seeking a new destination");
							return FindNewDestination(unit, player);
						}
						log.Information("Building city with " + unit);
						//TODO: This should use a message, and the message handler should cause the disbanding to happen.
						CityInteractions.BuildCity(unit.location, player, unit.owner.GetNextCityName(), unit.nationality);
						unit.RemoveFromPlay();
						return C7GameData.UnitAI.Result.Done;
					}
					// Take a spare unit nearby as an escort; it catches up.
					// With none to spare, a settler going by land sets off
					// alone rather than waiting (owner's decision,
					// 2026-10-12: "if no escort is available, send the
					// settler alone"), while one going by sea still waits
					// in port for a defender to land with it.
					// It walks to the port in any case, and waits there (where
					// the port builds a defender for it, see ChooseProducible)
					// no longer than for a transport.
					if (data.escort == null && !TryToTakeEscort(unit, player) && data.port != null && unit.location == data.port.location) {
						int now = EngineStorage.gameData.turn;
						if (data.waitingSinceTurn < 0) {
							data.waitingSinceTurn = now;
						} else if (now - data.waitingSinceTurn > SeaRoutes.MaxTurnsWaitingForTransport) {
							log.Information($"Settler {unit.id} waited too long for an escort at {data.port}");
							return GiveUpSailing(unit, player);
						}
						log.Information($"Settler {unit.id} is waiting for an escort to sail with");
						unit.movementPoints.onConsumeAll();
						return C7GameData.UnitAI.Result.InProgress;
					}
					if (WaitForEscort(unit, player) is C7GameData.UnitAI.MoveResult waits) {
						return waits;
					}
					if (C7Engine.AI.Advanced.Garrisons.Shelter(unit, player, data) is TilePath shelter) {
						C7GameData.UnitAI.MoveResult run = this.TryToMoveAlongPath(unit, ref shelter);
						if (run.Result != C7GameData.UnitAI.Result.Error) {
							return run;
						}
					}
					if (C7Engine.AI.Advanced.Garrisons.WaitsForEscort(unit, player, data)) {
						unit.movementPoints.onConsumeAll();
						return C7GameData.UnitAI.Result.InProgress;
					}
					if (data.port != null) {
						return GoToPort(unit, player);
					} else {
						// Civ3's settlers go straight there, whoever's land
						// it is: WaitForEscort is all the care they take.
						if (!Civ3War.On(player)) {
							AIThreat threat = AIThreat.Assess(player);
							if (!PlanSafeRoute(unit, player, data.destination, threat)) {
								log.Information($"Settler {unit.id} would have to cross enemy land to reach {data.destination}, retargeting");
								return FindNewDestination(unit, player);
							}
							if (StayClearOfEnemies(unit, player, threat) is C7GameData.UnitAI.MoveResult held) {
								return held;
							}
						} else {
							data.pathToDestination ??= PathingAlgorithmChooser.GetAlgorithm(unit).PathFrom(unit.location, data.destination, unit);
						}
						C7GameData.UnitAI.MoveResult moveResult = this.TryToMoveAlongPath(unit, ref data.pathToDestination);
						if (moveResult.Result == C7GameData.UnitAI.Result.Error) {
							return FindNewDestination(unit, player);
						}
						return moveResult;
					}
				case SettlerAIData.SettlerGoal.JOIN_CITY:
					return JoinCity(unit, player);
				case SettlerAIData.SettlerGoal.SAIL:
					return GoToSea(unit, player);
			}

			return C7GameData.UnitAI.Result.Done;
		}

		// Whether the Standard AI's settler stays where it is for now, as
		// Civ3's does (0x4619a0): with another civ's soldiers or the
		// barbarians' within 4 tiles, it goes on only with an escort on its
		// tile that can move and has no wounds to heal. Without any there it
		// makes for a city if they are within 3 tiles, and otherwise waits.
		// It also waits for an escort on its way to it, as its units do for
		// theirs. With nobody near and no escort to hand it goes alone.
		private C7GameData.UnitAI.MoveResult? WaitForEscort(MapUnit unit, Player player) {
			if (!Civ3War.On(player)) {
				return null;
			}
			MapUnit escort = data.escort;
			bool here = escort != null && escort.location == unit.location;
			if (here && escort.movementPoints.canMove && (escort.hitPointsRemaining >= escort.maxHitPoints || escort.HealRateAt(escort.location) <= 0)) {
				return null;
			}
			bool coming = escort != null && !here;
			// One killed, or given something else to do, isn't coming.
			if (coming && (escort.hitPointsRemaining <= 0 || escort.currentAI is not EscortAI theirs || theirs.data?.unitToEscort != unit)) {
				data.escort = null;
				coming = false;
			}
			if (!coming && !Civ3War.StrangersNear(player, unit.location, 4, atWar: false)) {
				return null;
			}
			if (!here && unit.location.cityAtTile?.owner != player && Civ3War.StrangersNear(player, unit.location, 3, atWar: false)
					&& MakeForSafety(unit, player) is C7GameData.UnitAI.MoveResult flee) {
				return flee;
			}
			log.Information($"Settler {unit.id} waits for an escort");
			unit.movementPoints.onConsumeAll();
			return C7GameData.UnitAI.Result.InProgress;
		}

		// What a step outside our territory costs an unescorted settler on
		// top of its moves, in turns of movement (a step on open ground costs
		// a settler one): a settler alone takes up to this many more steps
		// within our borders to save a step outside them.
		private const float OUTSIDE_TERRITORY_STEP_COST = 2;

		// HEURISTIC: what a step onto the land of a civ we're at war with
		// costs a settler on top of its moves: it goes a long way around
		// rather than through, escorted or not.
		private const float HOSTILE_TERRITORY_STEP_COST = 30;

		// HEURISTIC: likewise for a step onto a tile an enemy we can see
		// could reach next turn.
		private const float ENEMY_REACH_STEP_COST = 4;

		// A settler without an escort goes the way with the fewest moves
		// outside our territory, where it could be captured, rather than
		// the shortest (owner's decision, 2026-10-12: "make unescorted
		// settlers prioritize minimal moves past owned territory"). In
		// wartime, or with enemies about, any settler keeps out of the land
		// of civs we're at war with and away from enemy units where it can.
		// The path is found again each step, as the borders, the enemies
		// and its escort may change.
		//
		// Returns false if, at war, even the safest way there crosses enemy
		// land: no escort makes that safe, so the settler should go
		// elsewhere.
		private bool PlanSafeRoute(MapUnit unit, Player player, Tile destination, AIThreat threat) {
			// An escort not with us yet (one taken from a few tiles away
			// trails behind) doesn't protect us.
			bool alone = data.escort == null || data.escort.location != unit.location;
			bool atWar = PlayerRelationship.IsInAnyWar(player, EngineStorage.gameData.players);
			if (!alone && !atWar && !threat.AnyEnemies) {
				return true;
			}
			AStarAlgorithm algorithm = new(unit) { OutsideTerritoryCost = alone ? OUTSIDE_TERRITORY_STEP_COST : 0 };
			if (atWar || threat.AnyEnemies) {
				algorithm.StepPenalty = t => (AIThreat.IsHostileTerritory(player, t) ? HOSTILE_TERRITORY_STEP_COST : 0)
					+ (threat.EnemyCanReach(t) ? ENEMY_REACH_STEP_COST : 0);
			}
			TilePath path = algorithm.PathFrom(unit.location, destination, unit);
			if (path == null || path.PathLength() <= 0) {
				return true;
			}
			data.pathToDestination = path;
			return !atWar || !path.path.Any(t => AIThreat.IsHostileTerritory(player, t));
		}

		// HEURISTIC: how many defenders must be with a settler for it to walk
		// where enemies could reach it. One can be beaten and the settler
		// taken.
		private const int DEFENDERS_TO_RISK_ENEMIES = 2;

		// HEURISTIC: how many turns a settler waits for enemies in its way
		// to leave before it looks for a site elsewhere.
		private const int MAX_TURNS_HELD_BY_ENEMIES = 5;

		// The turn the settler started waiting for enemies to leave, or -1.
		private int heldSinceTurn = -1;

		// The path to the city the settler is running to, while it is.
		private TilePath refugePath;

		// Keeps the settler out of reach of enemies we can see, unless it has
		// defenders enough with it: rather than take its next step where an
		// enemy could catch it, it waits where it is if that's safe, and
		// otherwise goes back to the nearest of our cities. Returns null if
		// it may go on.
		private C7GameData.UnitAI.MoveResult? StayClearOfEnemies(MapUnit unit, Player player, AIThreat threat) {
			Tile next = data.pathToDestination?.PeekNext() ?? Tile.NONE;
			if (!threat.AnyEnemies || next == Tile.NONE || DefendersWith(unit, player) >= DEFENDERS_TO_RISK_ENEMIES
					|| !threat.EnemyCanReach(next)) {
				heldSinceTurn = -1;
				refugePath = null;
				return null;
			}

			bool safeHere = unit.location.cityAtTile?.owner == player || !threat.EnemyCanReach(unit.location);
			if (!safeHere && MakeForSafety(unit, player) is C7GameData.UnitAI.MoveResult flee) {
				return flee;
			}

			int turn = EngineStorage.gameData.turn;
			if (heldSinceTurn < 0) {
				heldSinceTurn = turn;
			} else if (turn - heldSinceTurn >= MAX_TURNS_HELD_BY_ENEMIES) {
				heldSinceTurn = -1;
				log.Information($"Settler {unit.id} waited too long for enemies to clear the way to {data.destination}");
				return FindNewDestination(unit, player);
			}
			log.Information($"Settler {unit.id} waits for enemies near {next} to leave");
			unit.movementPoints.onConsumeAll();
			return C7GameData.UnitAI.Result.InProgress;
		}

		// The units of ours on the settler's tile that can defend it.
		private static int DefendersWith(MapUnit unit, Player player) {
			return unit.location.unitsOnTile.Count(u => u.owner == player && u.CanDefendOnLand()
				&& !u.unitType.isSettler && !u.unitType.isWorker);
		}

		// Moves the settler towards the nearest of our cities it can reach.
		// Returns null if there is none.
		private C7GameData.UnitAI.MoveResult? MakeForSafety(MapUnit unit, Player player) {
			if (refugePath == null || refugePath.destination?.cityAtTile?.owner != player) {
				List<Tile> cities = player.cities.Select(c => c.location).OrderBy(t => t.DistanceTo(unit.location)).ToList();
				if (cities.Count == 0
						|| PathingAlgorithmChooser.GetAlgorithm(unit).FindFirstReachable(unit.location, cities, unit, out TilePath path) < 0) {
					refugePath = null;
					return null;
				}
				refugePath = path;
				log.Information($"Settler {unit.id} goes back to {path.destination.cityAtTile} out of the enemy's way");
			}
			C7GameData.UnitAI.MoveResult result = this.TryToMoveAlongPath(unit, ref refugePath);
			if (result.Result == C7GameData.UnitAI.Result.Error) {
				refugePath = null;
				return null;
			}
			return result;
		}

		// How far, in tiles, a settler looks for a spare unit to escort it.
		private const int ESCORT_SEARCH_DISTANCE = 3;

		// Makes the nearest of our spare soldiers within
		// ESCORT_SEARCH_DISTANCE tiles, on the settler's landmass, the
		// settler's escort. A soldier is spare if it's exploring or
		// defending, but not if it's the only defender of a city.
		internal bool TryToTakeEscort(MapUnit unit, Player player) {
			MapUnit best = null;
			int bestDistance = int.MaxValue;
			foreach (MapUnit u in player.units) {
				if (u == unit || u.hitPointsRemaining <= 0 || u.IsLoaded() || u.IsLeader() || u.IsArmy()
						|| !u.CanDefendOnLand() || !DevelopmentAI.IsMilitaryLandUnit(u.unitType)
						|| !(u.currentAI == null || u.currentAI is C7Engine.AI.UnitAI.DefenderAI || u.currentAI is ExplorerAI
							|| (u.currentAI is C7Engine.AI.UnitAI.Civ3WarAI && StockWarPlotting.IsDefensive(u)))
						|| u.location.continent != unit.location.continent || C7Engine.AI.Advanced.Garrisons.HasPost(u) || C7Engine.AI.Advanced.LandExplorers.Has(u)) {
					continue;
				}
				int distance = u.location.DistanceTo(unit.location);
				if (distance > ESCORT_SEARCH_DISTANCE || distance >= bestDistance) {
					continue;
				}
				if (u.location.cityAtTile != null && !u.location.unitsOnTile.Any(o => o != u && o.owner == player && o.CanDefendOnLand())) {
					continue;
				}
				// Nor a King (Regicide), nor the King's guard in Kings &
				// Nomads (see KingsAndNomadsAI.GuardsTheKing).
				if ((u.unitType.isKing && KingsAndNomadsAI.PlaysFor(player)) || KingsAndNomadsAI.GuardsTheKing(u, player)) {
					continue;
				}
				best = u;
				bestDistance = distance;
			}
			if (best == null) {
				return false;
			}
			best.Wake();
			best.currentAI = new EscortAI(new EscortAIData { unitToEscort = unit });
			data.escort = best;
			log.Information($"Settler {unit.id} takes {best.id} {best} as its escort");
			return true;
		}

		// Going by sea: walk to the port, and wait there for a transport,
		// which takes the settler and its escort aboard and puts them ashore
		// (see FerryAI).
		private C7GameData.UnitAI.MoveResult GoToPort(MapUnit unit, Player player) {
			if (data.port.owner != player) {
				return GiveUpSailing(unit, player);
			}

			Tile port = data.port.location;
			if (unit.location != port) {
				data.waitingSinceTurn = -1;
				if (!Civ3War.On(player)) {
					AIThreat threat = AIThreat.Assess(player);
					PlanSafeRoute(unit, player, port, threat);
					if (StayClearOfEnemies(unit, player, threat) is C7GameData.UnitAI.MoveResult held) {
						return held;
					}
				}
				C7GameData.UnitAI.MoveResult moveResult = this.TryToMoveAlongPath(unit, ref data.pathToDestination);
				if (moveResult.Result == C7GameData.UnitAI.Result.Error) {
					return GiveUpSailing(unit, player);
				}
				return moveResult;
			}

			int turn = EngineStorage.gameData.turn;
			if (data.waitingSinceTurn < 0) {
				data.waitingSinceTurn = turn;
			} else if (turn - data.waitingSinceTurn > SeaRoutes.MaxTurnsWaitingForTransport) {
				log.Information($"Settler {unit.id} waited too long for a transport at {data.port}");
				return GiveUpSailing(unit, player);
			}

			// Take one of our idle transports if there is one; otherwise
			// the port builds one (see ChooseProducible).
			if (!FerryAI.HasLiveFerry(data, player)) {
				data.ferry = null;
				MapUnit ship = SeaRoutes.TransportsReaching(player, port).FirstOrDefault();
				if (ship != null) {
					data.ferry = ship;
					ship.currentAI = new FerryAI(new FerryAIData { settler = unit });
					log.Information($"Settler {unit.id} takes {ship} to sail from {data.port}");
				}
			}
			unit.movementPoints.onConsumeAll();
			return C7GameData.UnitAI.Result.InProgress;
		}

		// The voyage is off: walk if we can, or find somewhere else.
		private C7GameData.UnitAI.MoveResult GiveUpSailing(MapUnit unit, Player player) {
			if (data.ferry?.currentAI is FerryAI ferryAi) {
				ferryAi.data.settler = null;
			}
			data.port = null;
			data.ferry = null;
			data.landing = null;
			data.waitingSinceTurn = -1;
			data.pathToDestination = PathingAlgorithmChooser.GetAlgorithm(unit).PathFrom(unit.location, data.destination, unit);
			if (data.pathToDestination == null || data.pathToDestination.PathLength() <= 0) {
				return FindNewDestination(unit, player);
			}
			return C7GameData.UnitAI.Result.InProgress;
		}

		// Whether the settler may found a city where it stands.
		private static bool CanFoundCityHere(MapUnit unit, Player player) {
			Player territoryOwner = unit.location.OwningPlayer();
			return unit.canBuildCity() && (territoryOwner == null || territoryOwner == player);
		}

		// With nowhere left to found a city, the settler adds its people to
		// the nearest of our cities with room for them. (Which city to join,
		// and when, is an AI heuristic, not a Civ3 rule.) If none has room, it
		// waits a turn, and looks again for a city site or a city to join.
		// The Standard AI's does as Civ3's (see JoinCityAsCiv3).
		private C7GameData.UnitAI.MoveResult JoinCity(MapUnit unit, Player player) {
			if (EndsAsCiv3(player)) {
				return JoinCityAsCiv3(unit, player);
			}
			City here = unit.location.cityAtTile;
			if (here != null && here.owner == player && HasRoomToJoin(here, PopulationOf(unit), player) && !TideAI.DrownsWithin(here.location, TideAI.DoomedTileTurns)) {
				AddPopulation(here, unit);
				return C7GameData.UnitAI.Result.Done;
			}

			City destination = data.destination?.cityAtTile;
			if (destination == null || destination.owner != player || !HasRoomToJoin(destination, PopulationOf(unit), player)
				|| data.pathToDestination == null) {
				// Under Rising Tide, the city that will stand longest, and
				// none the sea will soon take (see TideAI).
				List<Tile> candidates = player.cities.Where(c => HasRoomToJoin(c, PopulationOf(unit), player) && !TideAI.DrownsWithin(c.location, TideAI.DoomedTileTurns))
					.OrderByDescending(c => TideAI.IsOn() ? TideAI.WavesUntilDrowned(c.location) : 0)
					.ThenBy(c => c.location.DistanceTo(unit.location)).Select(c => c.location).ToList();
				PathingAlgorithm algorithm = PathingAlgorithmChooser.GetAlgorithm(unit);
				TilePath path = null;
				int index = candidates.Count > 0 ? algorithm.FindFirstReachable(unit.location, candidates, unit, out path) : -1;
				if (index < 0) {
					log.Information($"Settler {unit.id} has no city to join, waiting");
					data.destination = null;
					data.pathToDestination = null;
					unit.movementPoints.onConsumeAll();
					return C7GameData.UnitAI.Result.Done;
				}
				data.destination = candidates[index];
				data.pathToDestination = path;
				log.Information($"Settler {unit.id} heading to join {data.destination.cityAtTile}");
			}

			C7GameData.UnitAI.MoveResult moveResult = this.TryToMoveAlongPath(unit, ref data.pathToDestination);
			if (moveResult.Result == C7GameData.UnitAI.Result.Error) {
				// Look for another way, or another city, next turn.
				data.pathToDestination = null;
				unit.movementPoints.onConsumeAll();
				return C7GameData.UnitAI.Result.InProgress;
			}
			return moveResult;
		}

		// Switch no-civ3-settler-end: a settler with nowhere to go walks to
		// the nearest city with room, and waits if there is none.
		public const string EndOff = "no-civ3-settler-end";

		private static bool EndsAsCiv3(Player player) => Civ3TransportAI.TakesSettlers(player) && !AiExperiments.Has(player, EndOff);

		// The turn the settler last looked for somewhere to settle, and its
		// way home.
		private int soughtOnTurn = -1;
		private TilePath homePath;

		// What Civ3's settler with nowhere to go does (0x4619a0): in one of
		// our cities it joins that city, or disbands if the city is at its
		// size cap or starving. Elsewhere it goes home, and disbands if it
		// can't. It looks for somewhere to settle again each turn.
		private C7GameData.UnitAI.MoveResult JoinCityAsCiv3(MapUnit unit, Player player) {
			int turn = EngineStorage.gameData.turn;
			if (soughtOnTurn != turn) {
				soughtOnTurn = turn;
				PlanAsCiv3(unit, player, data);
				if (data.goal != SettlerAIData.SettlerGoal.JOIN_CITY) {
					return C7GameData.UnitAI.Result.InProgress;
				}
			}
			if (unit.location.cityAtTile is City here && here.owner == player) {
				if (here.CanBeJoined()) {
					AddPopulation(here, unit);
					return C7GameData.UnitAI.Result.Done;
				}
			} else if (GoHome(unit, player) is C7GameData.UnitAI.MoveResult home) {
				return home;
			}
			log.Information($"Settler {unit.id} of {player.civilization.name} has nowhere to go and disbands");
			return C7GameData.UnitAI.MoveResult.MoveRequested(Disband(unit));
		}

		private static async Task<bool> Disband(MapUnit unit) {
			await unit.Disband();
			return false;
		}

		// Takes a step towards the nearest of our cities with someone to
		// defend it, or if it can get to none of those, the nearest (Civ3
		// 0x468120). Null if it can get to none.
		private C7GameData.UnitAI.MoveResult? GoHome(MapUnit unit, Player player) {
			if (homePath == null || homePath.destination?.cityAtTile?.owner != player) {
				List<Tile> cities = player.cities.OrderBy(c => Civ3WarAI.IsGuarded(c.location) ? 0 : 1)
					.ThenBy(c => c.location.DistanceTo(unit.location)).Select(c => c.location).ToList();
				if (cities.Count == 0 || PathingAlgorithmChooser.GetAlgorithm(unit).FindFirstReachable(unit.location, cities, unit, out TilePath path) < 0) {
					homePath = null;
					return null;
				}
				homePath = path;
				log.Information($"Settler {unit.id} goes home to {path.destination.cityAtTile}");
			}
			C7GameData.UnitAI.MoveResult moved = this.TryToMoveAlongPath(unit, ref homePath);
			if (moved.Result == C7GameData.UnitAI.Result.Error) {
				// Someone is in the way: it looks for another next turn.
				homePath = null;
				unit.movementPoints.onConsumeAll();
				return C7GameData.UnitAI.Result.InProgress;
			}
			return moved;
		}

		// Whether the AI will add the settler's people to the city.
		//
		// The Civ3 rule: a unit can't join a city at size 6 without fresh
		// water or an aqueduct, at size 12 without a hospital, or (since PTW
		// 1.01f) a starving city
		// (https://forums.civfanatics.com/threads/cant-get-settler-to-join-city.68722/).
		// The AI heuristic, not a Civ3 rule, is to stay within the first of
		// those caps even where a city could grow further, to keep this
		// simple; that never joins a city Civ3 would refuse.
		public static bool HasRoomToJoin(City city, int population, Player player) {
			int cap = C7Engine.AI.Advanced.BuildPlanner.On(player) ? C7Engine.AI.Advanced.CityFacts.SizeCap(city, player.rules) : player.rules.GrowthLimitWithoutAqueduct;
			return city.residents.Count + population <= cap && city.FoodGrowthPerTurn() >= 0;
		}

		private static int PopulationOf(MapUnit unit) {
			return Math.Max(1, unit.unitType.populationCost);
		}

		// Joins the city the way a human's unit does (see MapUnit.JoinCity),
		// without needing the Join City ability, which units in saves made
		// before it was imported lack.
		private static void AddPopulation(City city, MapUnit unit) {
			log.Information($"Settler {unit.id} joining {city}");
			unit.AddPopulationTo(city);
		}

		public string SummarizePlan() {
			return "SettlerAI: " + data.ToString();
		}

		// The destination became unreachable (issue #213); pick a new one, or
		// fall back to JOIN_CITY if nothing is left.
		// TODO: prefer path-checking at selection time over exclude-and-repick.
		public C7GameData.UnitAI.MoveResult FindNewDestination(MapUnit unit, Player player) {
			// The tiles around a site we can't use are usually no better
			// (the same pocket behind another civ's land, the same rival
			// city nearby), so they're ruled out with it rather than tried
			// one turn at a time.
			data.unreachableDestinations.Add(data.destination);
			if (data.destination != null && data.destination != Tile.NONE) {
				foreach (Tile t in data.destination.neighbors.Values) {
					if (t != Tile.NONE) {
						data.unreachableDestinations.Add(t);
					}
				}
			}
			log.Information($"Settler {unit.id} cannot reach {data.destination}, retargeting");

			// Any ferry booked for the old site is let go: the new route is
			// planned afresh (see ChooseRoute).
			if (data.ferry?.currentAI is FerryAI ferryAi && ferryAi.data.settler == unit) {
				ferryAi.data.settler = null;
			}
			data.ferry = null;
			if (Civ3TransportAI.TakesSettlers(player)) {
				PlanAsCiv3(unit, player, data);
				unit.movementPoints.onConsumeAll();
				return C7GameData.UnitAI.Result.InProgress;
			}

			bool routed = AI.Advanced.Voyages.On(player);
			Tile newDestination = routed ? AI.Advanced.Voyages.ChooseSite(unit, player, data) : SettlerLocationAI.FindSettlerLocation(unit.location, player, data.unreachableDestinations);
			// Under Rising Tide, with no site that lasts as long as we'd
			// like, one that lasts a little less: five citizens for some
			// turns are better than a settler waiting for the sea (see
			// TideAI).
			if (newDestination == Tile.NONE && TideAI.IsOn()) {
				newDestination = SettlerLocationAI.FindSettlerLocation(unit.location, player, data.unreachableDestinations, tideWaves: TideAI.MinKeptSiteWaves);
				routed = false;
			}
			if (newDestination == Tile.NONE) {
				data.goal = SettlerAIData.SettlerGoal.JOIN_CITY;
				data.port = null;
				data.landing = null;
				log.Information($"Settler {unit.id} has no reachable destination left, joining a city instead");
				if (player.IsAdvancedAi) {
					AI.Advanced.Empire.NoWayTo(player, data.unreachableDestinations);
					AI.Advanced.Empire.NowhereToSettle(player, unit.location);
				}
			} else {
				data.destination = newDestination;
				if (!routed) {
					ChooseRoute(unit, player, data);
				}
				log.Information($"Settler {unit.id} retargeting from an unreachable tile to {newDestination}");
			}

			// Consume movement so PlayTurn does not retry the failed move this turn.
			unit.movementPoints.onConsumeAll();
			return C7GameData.UnitAI.Result.InProgress;
		}
	}
}
