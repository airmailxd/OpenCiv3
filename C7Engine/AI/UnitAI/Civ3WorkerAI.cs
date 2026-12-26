using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using C7Engine.AI;
using C7Engine.Pathing;
using C7GameData;
using C7GameData.AIData;

namespace C7Engine {
	// The Standard AI's workers, by Civ3's own rules (see Civ3Style): the
	// worker's move, FUN_0045ea70, and the city's choices it asks for, which
	// job a tile needs (0x437630), which of its tiles is best worth a worker
	// (0x437d60) and how many are done (0x4382a0). A worker looks after one
	// city, its home, and in turn
	//  - runs from enemies within three tiles;
	//  - joins its city to a luxury or strategic resource in its land;
	//  - brings water to a city that needs it to grow, and clears pollution;
	//  - improves the best of the city's tiles, until a few more than the
	//    city has citizens are done;
	//  - joins up other resources, our other cities and other civs' capitals;
	//  - helps a city with fewer than three workers;
	//  - founds a colony, builds a radar tower, fortifies the chokepoints our
	//    defenders hold (see Civ3Chokepoints), roads whatever is left;
	//  - and with nothing to do at all joins its city, or is disbanded.
	//
	// It never builds airfields or outposts, nor does this.
	//
	// One thing is different: where Civ3 compares the lengths of the ways
	// to several tiles, this compares the distances, as the crow flies, and
	// takes the first it can reach.
	public partial class WorkerAI {
		// Turns it off, for trials against it.
		public const string Civ3WorkersOff = "no-civ3-workers";

		internal static bool PlaysCiv3(MapUnit unit, Player player) {
			return Civ3Style.On(player) && unit.workerAutomation == null && !AiExperiments.Has(player, Civ3WorkersOff);
		}

		// How near an enemy frightens a worker (Civ3 looks at 49 tiles).
		private const int Civ3DangerDistance = 3;
		// A worker in danger outside our land and farther than this from our
		// cities is given up, one captured from another civ sooner.
		private const int Civ3GiveUpDistance = 6;
		private const int Civ3GiveUpCaptiveDistance = 4;
		// A city with this many workers gets no more from others.
		private const int Civ3WorkersPerCity = 3;
		// How many ways to look for before giving up on a kind of road.
		private const int Civ3RoadsTried = 4;
		// The rules' river bonus to defence, in percent.
		private const int Civ3RiverDefence = 25;

		// The city each worker looks after, which it keeps from job to job.
		// It isn't saved: a worker takes the nearest city after a load.
		private sealed class Civ3Home {
			public City city;
		}
		private static readonly ConditionalWeakTable<MapUnit, Civ3Home> civ3Homes = new();

		private static City Civ3HomeOf(MapUnit unit) {
			return civ3Homes.TryGetValue(unit, out Civ3Home home) ? home.city : null;
		}

		// What the choice of one worker's next job looks at, or, with no
		// worker, whether a city could use one (see Civ3TileForAWorker).
		private sealed class Civ3Look {
			public readonly MapUnit unit;
			public readonly Player player;
			public readonly GameData gameData;
			public readonly TradeNetwork network;
			public readonly PathingAlgorithm algorithm;
			// Where our enemies' soldiers are.
			private readonly List<Tile> enemies;
			// Workers on or on their way to each tile, those building a road
			// or colony to it, and those each city has.
			private readonly Dictionary<Tile, int> workersAt = new();
			private readonly Dictionary<Tile, int> roadsTo = new();
			private readonly Dictionary<City, int> workersOf = new();
			private readonly Dictionary<Tile, Terraform> jobs;

			public readonly TerrainImprovement irrigation;
			public readonly TerrainImprovement mine;
			public readonly TerrainImprovement road;

			public Civ3Look(MapUnit unit, Player player) {
				this.unit = unit;
				this.player = player;
				gameData = EngineStorage.gameData;
				network = gameData.GetTradeNetwork();
				algorithm = unit == null ? null : PathingAlgorithmChooser.GetAlgorithm(unit);
				irrigation = gameData.terrainImprovements.Find(i => i?.key == Tile.TileOverlays.IRRIGATION);
				mine = gameData.terrainImprovements.Find(i => i?.key == Tile.TileOverlays.MINE);
				road = gameData.terrainImprovements.Find(i => i?.key == Tile.TileOverlays.ROAD);
				jobs = unit != null && planningCaches.TryGetValue(player, out PlanningCache cache) ? cache.Civ3Jobs(unit.unitType) : new();

				AIFogOfWar.Refresh(player);
				enemies = Civ3Enemies(player).ToList();
				foreach (MapUnit u in player.units) {
					if (!u.unitType.isWorker) {
						continue;
					}
					Count(workersAt, u.location);
					if (Civ3HomeOf(u) is City home) {
						Count(workersOf, home);
					}
					if (u == unit || u.currentAI is not WorkerAI { data: WorkerAIData plan } || plan.destination == null) {
						continue;
					}
					if (plan.civ3Step is Civ3WorkerStep.RoadTo || plan.buildColony) {
						Count(roadsTo, plan.destination);
					} else if (plan.destination != u.location) {
						Count(workersAt, plan.destination);
					}
				}
			}

			private static void Count<T>(Dictionary<T, int> counts, T key) {
				counts[key] = counts.GetValueOrDefault(key) + 1;
			}

			public int WorkersAt(Tile t) => workersAt.GetValueOrDefault(t);
			public int RoadsTo(Tile t) => roadsTo.GetValueOrDefault(t);
			public int WorkersOf(City c) => workersOf.GetValueOrDefault(c);
			public bool AnyRoadTo(Func<Tile, bool> which) => roadsTo.Keys.Any(which);

			public bool InDanger(Tile t) => enemies.Any(e => Civ3Frightens(e, t));

			public Terraform JobOn(Tile t) {
				if (!jobs.TryGetValue(t, out Terraform job)) {
					job = Civ3Job(this, t);
					jobs[t] = job;
				}
				return job;
			}

			// Without a worker, whether one that can do everything could.
			public bool CanDo(Terraform job, Tile t) {
				return unit != null ? unit.CanPerformTerraformAction(job, t) : !t.HasCity() && job.MeetsRequirements(player, t);
			}

			public Terraform Can(Tile t, Func<Terraform, bool> which) {
				foreach (Terraform job in gameData.Terraforms) {
					if (which(job) && CanDo(job, t)) {
						return job;
					}
				}
				return null;
			}

			public Terraform CanBuild(Tile t, string key) => Can(t, job => job.Improvement?.key == key);

			// Whether a road leads from the tile to the city.
			public bool Joined(City city, Tile t) => t == city.location || network.JoinedToCity(player, city, t);

			public bool HasResource(City city, Resource r) => city.GetAvailableResources(gameData).ContainsKey(r);

			// A luxury or strategic resource the player knows about.
			public Resource Tradable(Tile t) {
				Resource r = t.Resource;
				return r != null && r != Resource.NONE && r.Category is ResourceCategory.LUXURY or ResourceCategory.STRATEGIC
					&& player.KnowsAboutResource(r) ? r : null;
			}

			// Our land on the worker's landmass.
			private List<Tile> ourLand;
			public List<Tile> OurLand() {
				if (ourLand == null) {
					HashSet<Tile> seen = new();
					ourLand = new();
					foreach (City c in player.cities) {
						foreach (Tile t in c.GetTilesWithinBorders()) {
							if (t.continent == unit.location.continent && t.IsLand() && t.OwningPlayer() == player && seen.Add(t)) {
								ourLand.Add(t);
							}
						}
					}
				}
				return ourLand;
			}
		}

		// Where the soldiers of our enemies are, as far as we see.
		private static IEnumerable<Tile> Civ3Enemies(Player player) {
			return EngineStorage.gameData.players.Where(other => other != player && AIThreat.IsHostile(player, other))
				.SelectMany(other => other.units)
				.Where(u => u.IsLandUnit() && u.unitType.attack + u.unitType.defense > 0 && AIFogOfWar.SeesUnitsOn(player, u.location))
				.Select(u => u.location);
		}

		// Civ3 FUN_0044b760.
		private static bool Civ3Frightens(Tile enemy, Tile t) {
			return enemy != t && enemy.continent == t.continent && enemy.RankDistanceTo(t) <= Civ3DangerDistance;
		}

		// The worker's next step.
		private static WorkerAIData Civ3Plan(MapUnit unit, Player player) {
			civ3Homes.TryGetValue(unit, out Civ3Home assigned);
			int land = unit.location.continent;
			City city = assigned?.city;
			if (city == null || !player.cities.Contains(city)) {
				city = Nearest(player.cities.Where(c => c.location.continent == land), c => c.location, unit.location);
			}
			Civ3Look look = new(unit, player);
			if (city == null) {
				Civ3Assign(unit, null);
				return player.cities.Count > 0 ? Civ3Step(unit, unit.location, Civ3WorkerStep.GiveUp) : null;
			}
			bool wasAssigned = assigned?.city == city;

			// A luxury or strategic resource in the city's land that the
			// city lacks and nobody is building a road to.
			List<Tile> wanted = city.GetTilesWithinBorders()
				.Where(t => t.continent == land && t.OwningPlayer() == player && look.Tradable(t) is Resource r && !look.Joined(city, t)
					&& !look.HasResource(city, r) && look.RoadsTo(t) == 0)
				.OrderBy(t => t.DistanceTo(city.location)).ToList();
			if (Civ3Road(look, city, wanted, keepHome: true) is WorkerAIData toResource) {
				return toResource;
			}

			// Water for a city that could grow but barely feeds itself.
			if (!KnowsIrrigationEverywhere(player) && city.FoodGrowthPerTurn() < 2 && city.CanGrowPopulationByOne(look.gameData)
					&& !BringsWater(look, city.location, true) && Civ3Water(look, city) is WorkerAIData water) {
				Civ3Assign(unit, city);
				return water;
			}

			// Pollution on the city's land.
			if (city.location.GetTilesWithinRankDistance(2).Any(t => t.HasDamage() && t.owningCity == city)
					&& Civ3CleanUp(look) is WorkerAIData cleanUp) {
				return cleanUp;
			}

			// The best of the city's tiles, unless it isn't worked and enough
			// are done already.
			Tile best = Civ3BestTile(look, city);
			if (best != null && (NeedsWork(best) || Civ3Improved(look, city) <= city.residents.Count + 1 + (city.IsCapital() ? 1 : 0))
					&& Civ3GoTo(look, best) is WorkerAIData improve) {
				Civ3Assign(unit, city);
				return improve;
			}

			// Any other resource in our land; those the city lacks count as
			// half as far.
			List<Tile> others = look.OurLand().Where(t => look.Tradable(t) != null && !look.Joined(city, t) && look.RoadsTo(t) == 0)
				.OrderBy(t => t.DistanceTo(city.location) / (look.HasResource(city, t.Resource) ? 1f : 2f)).ToList();
			if (Civ3Road(look, city, others, keepHome: false) is WorkerAIData toOther) {
				return toOther;
			}

			// Our cities that aren't joined to this one.
			List<Tile> cities = player.cities.Where(c => c != city && c.location.continent == land && !look.Joined(city, c.location)
					&& look.RoadsTo(c.location) == 0)
				.Select(c => c.location).OrderBy(t => t.DistanceTo(city.location)).ToList();
			if (Civ3Road(look, city, cities, keepHome: false) is WorkerAIData toCity) {
				return toCity;
			}

			// Then those of a civ we know and aren't at war with, to join its
			// capital to ours, one worker for each civ.
			if (look.network.ConnectedToCapital(player, city)) {
				List<Tile> foreign = new();
				foreach (Player them in look.gameData.players) {
					if (them == player || them.IsIndependent || !player.playerRelationships.ContainsKey(them.id) || AIThreat.IsHostile(player, them)
							|| look.network.CapitalsConnected(player, them) || look.AnyRoadTo(t => t.cityAtTile?.owner == them && t.continent == land)) {
						continue;
					}
					foreign.AddRange(them.cities.Where(c => c.location.continent == land && player.tileKnowledge.knownTiles.Contains(c.location)
						&& look.network.ConnectedToCapital(them, c)).Select(c => c.location));
				}
				foreign.Sort((a, b) => a.DistanceTo(city.location).CompareTo(b.DistanceTo(city.location)));
				if (Civ3Road(look, city, foreign, keepHome: false) is WorkerAIData toThem) {
					return toThem;
				}
			}

			// The best tile of a city of ours with few workers.
			List<(City city, Tile tile)> helped = new();
			foreach (City c in player.cities) {
				if (c == city || c.location.continent != land || look.WorkersOf(c) >= Civ3WorkersPerCity || Civ3BestTile(look, c) is not Tile t) {
					continue;
				}
				if (best == null || NeedsWork(t) || Civ3Improved(look, c) < c.residents.Count) {
					helped.Add((c, t));
				}
			}
			helped = helped.OrderBy(h => (h.tile.DistanceTo(unit.location) + 1) * (look.WorkersOf(h.city) + 1)).ToList();
			if (helped.Count > 0 && Civ3GoTo(look, helped.ConvertAll(h => h.tile), out int chosen) is WorkerAIData help) {
				Civ3Assign(unit, helped[chosen].city);
				return help;
			}

			// A colony on a strategic resource the city lacks.
			bool colonies = player.cities.Count(c => c.location.continent == land) > 1 && look.network.ConnectedToCapital(player, city)
				&& unit.unitType.actions.Contains(UnitAction.BuildColony);
			List<Tile> sites = !colonies ? new() : player.tileKnowledge.knownTiles
				.Where(t => t.continent == land && t.CanTakeColony(player) && look.RoadsTo(t) == 0).ToList();
			if (Civ3Colony(look, city, sites.Where(t => t.Resource.Category == ResourceCategory.STRATEGIC && !look.HasResource(city, t.Resource))
					.OrderBy(t => t.DistanceTo(city.location)).ToList()) is WorkerAIData colony) {
				return colony;
			}

			// The city's best tile after all, if it has few workers.
			if (best != null && (player.cities.Count == 1 || look.WorkersOf(city) < Civ3WorkersPerCity + (wasAssigned ? 1 : 0))
					&& Civ3GoTo(look, best) is WorkerAIData atLast) {
				Civ3Assign(unit, city);
				return atLast;
			}

			if (Civ3Tower(look) is WorkerAIData tower) {
				Civ3Assign(unit, null);
				return tower;
			}
			// A colony on any resource; those the city lacks count as an
			// eighth as far.
			if (Civ3Colony(look, city, sites.OrderBy(t => t.DistanceTo(city.location) / (look.HasResource(city, t.Resource) ? 1f : 8f)).ToList()) is WorkerAIData any) {
				return any;
			}
			if (Civ3CleanUp(look) is WorkerAIData mopUp) {
				return mopUp;
			}

			if (Civ3Fortify(look) is WorkerAIData fortify) {
				Civ3Assign(unit, null);
				return fortify;
			}

			// A road or railroad anywhere in our land.
			List<Tile> bare = look.OurLand().Where(t => (t == unit.location || look.WorkersAt(t) < 2)
					&& look.Can(t, job => job.Improvement?.layer == TerrainImprovement.Layer.Roads) != null)
				.OrderBy(t => t == unit.location ? 0 : (t.DistanceTo(unit.location) + 1) * (look.WorkersAt(t) + 1)).ToList();
			if (Civ3GoTo(look, bare, out _, t => look.Can(t, job => job.Improvement?.layer == TerrainImprovement.Layer.Roads)) is WorkerAIData roads) {
				Civ3Assign(unit, null);
				return roads;
			}

			// Nothing to do.
			if (unit.location == city.location) {
				return Civ3Step(unit, unit.location, Civ3WorkerStep.GiveUp);
			}
			Civ3Assign(unit, city);
			return Civ3GoTo(look, city.location) ?? Civ3Step(unit, unit.location, Civ3WorkerStep.Wait);
		}

		private static T Nearest<T>(IEnumerable<T> from, Func<T, Tile> where, Tile to) where T : class {
			return from.OrderBy(x => where(x).DistanceTo(to)).FirstOrDefault();
		}

		// A tile Civ3 improves however many others are done.
		private static bool NeedsWork(Tile t) {
			return t.personWorkingTile != null || t.HasDamage();
		}

		private static void Civ3Assign(MapUnit unit, City city) {
			civ3Homes.GetOrCreateValue(unit).city = city;
		}

		private static WorkerAIData Civ3Step(MapUnit unit, Tile destination, Civ3WorkerStep step, TilePath path = null, Terraform job = null) {
			WorkerAIData plan = MakePlan(unit, destination, job, path);
			plan.civ3Step = step;
			return plan;
		}

		// To the tile, where the worker chooses again, or its job if it is
		// there.
		private static WorkerAIData Civ3GoTo(Civ3Look look, Tile t) => Civ3GoTo(look, new List<Tile> { t }, out _);

		private static WorkerAIData Civ3GoTo(Civ3Look look, List<Tile> tiles, out int chosen, Func<Tile, Terraform> jobOn = null) {
			Tile here = look.unit.location;
			TilePath path = null;
			chosen = tiles.Count == 0 ? -1 : tiles[0] == here ? 0 : look.algorithm.FindFirstReachable(here, tiles, look.unit, out path);
			if (chosen < 0) {
				return null;
			}
			if (tiles[chosen] != here) {
				return Civ3Step(look.unit, tiles[chosen], Civ3WorkerStep.GoTo, path);
			}
			Terraform job = (jobOn ?? look.JobOn)(here);
			return Civ3Step(look.unit, here, job == null ? Civ3WorkerStep.Wait : Civ3WorkerStep.Job, job: job);
		}

		// A road (or railroad) between the city and the first of the tiles
		// there can be one to. The worker starts from the city's end of it,
		// or from the tile if it is there already.
		private static WorkerAIData Civ3Road(Civ3Look look, City city, List<Tile> tiles, bool keepHome) {
			MapUnit unit = look.unit;
			foreach (Tile t in tiles.Take(Civ3RoadsTried)) {
				if (Civ3RoadPath(look, city.location, t) == null) {
					continue;
				}
				if (keepHome && unit.location == t && Civ3RoadPath(look, t, city.location) is TilePath home) {
					Civ3Assign(unit, city);
					return Civ3Step(unit, city.location, Civ3WorkerStep.RoadTo, home);
				}
				if (look.Joined(city, unit.location) && Civ3RoadPath(look, unit.location, t) is TilePath path) {
					Civ3Assign(unit, keepHome ? city : null);
					return Civ3Step(unit, t, Civ3WorkerStep.RoadTo, path);
				}
				if (unit.location != city.location && Civ3GoTo(look, city.location) is WorkerAIData toCity) {
					Civ3Assign(unit, city);
					return toCity;
				}
			}
			return null;
		}

		// The way for a road, or null if there's none we may build: what
		// lacks a road on it must be ours or nobody's.
		private static TilePath Civ3RoadPath(Civ3Look look, Tile from, Tile to) {
			AStarAlgorithm algorithm = new(look.unit) {
				StepPenalty = t => t.OwningPlayer() is Player owner && owner != look.player ? ForeignRoadStepCost : 0,
			};
			TilePath path = algorithm.PathFrom(from, to, look.unit);
			if (path?.path == null || path.PathLength() <= 0) {
				return null;
			}
			foreach (Tile t in path.path) {
				if (!t.HasCity() && !t.HasRoad() && ((t.OwningPlayer() is Player owner && owner != look.player) || RoadTerraform(look.unit, t) == null)) {
					return null;
				}
			}
			return path;
		}

		private static WorkerAIData Civ3Colony(Civ3Look look, City city, List<Tile> sites) {
			WorkerAIData plan = Civ3Road(look, city, sites, keepHome: true);
			if (plan?.civ3Step == Civ3WorkerStep.RoadTo) {
				plan.buildColony = true;
			}
			return plan;
		}

		// The nearest pollution in our land nobody is seeing to.
		private static WorkerAIData Civ3CleanUp(Civ3Look look) {
			Terraform job = C7Action.ToTerraform(C7Action.UnitClearDamage);
			if (job == null) {
				return null;
			}
			Tile here = look.unit.location;
			List<Tile> tiles = look.OurLand().Where(t => t.HasDamage() && (t == here || look.WorkersAt(t) == 0) && !look.InDanger(t)
					&& look.unit.CanPerformTerraformAction(job, t))
				.OrderBy(t => t.DistanceTo(here)).ToList();
			WorkerAIData plan = Civ3GoTo(look, tiles, out _, _ => job);
			if (plan != null) {
				Civ3Assign(look.unit, null);
			}
			return plan;
		}

		// Irrigation one tile nearer the city: from the city outwards over
		// what can be irrigated, the first tile water reaches now.
		private static WorkerAIData Civ3Water(Civ3Look look, City city) {
			HashSet<Tile> seen = new() { city.location };
			Queue<Tile> open = new();
			open.Enqueue(city.location);
			while (open.Count > 0) {
				foreach (Tile t in open.Dequeue().neighbors.Values) {
					if (t == Tile.NONE || !t.IsLand() || t.HasCity() || t.OwningPlayer() != look.player || !seen.Add(t)
							|| look.irrigation == null || look.irrigation.GetYieldBonus(t.overlayTerrainType, Tile.YieldType.Food) <= 0) {
						continue;
					}
					if (look.CanBuild(t, Tile.TileOverlays.IRRIGATION) is Terraform irrigate) {
						if (look.InDanger(t)) {
							return null;
						}
						return Civ3GoTo(look, new List<Tile> { t }, out _, _ => irrigate);
					}
					open.Enqueue(t);
				}
			}
			return null;
		}

		private static bool KnowsIrrigationEverywhere(Player player) {
			return player.KnowsTechWhere(t => t.EnablesIrrigationEverywhere);
		}

		// Whether the tile could pass water on: it is by fresh water, or next
		// to irrigation, or, with throughCities, to a city that could.
		// Civ3 FUN_005e7890.
		private static bool BringsWater(Civ3Look look, Tile t, bool throughCities) {
			if (t.BordersRiver() || t.NeighborsFreshWater()) {
				return true;
			}
			return t.neighbors.Values.Any(n => n != Tile.NONE
				&& (n.HasIrrigation() || (throughCities && n.HasCity() && BringsWater(look, n, false))));
		}

		// How many of the city's tiles have all they need. Civ3 0x4382a0.
		private static int Civ3Improved(Civ3Look look, City city) {
			return city.location.GetTilesWithinRankDistance(2).Count(t => t != city.location && t.continent == city.location.continent && !t.HasCity()
				&& t.OwningPlayer() == look.player && look.JobOn(t) == null);
		}

		// The job the tile needs next, or null: a radar tower, cleaning up,
		// clearing, a road, a railroad, then irrigation or a mine. One is
		// built over the other if it suits the tile better. Civ3 0x437630.
		private static Terraform Civ3Job(Civ3Look look, Tile t) {
			if (!t.IsLand() || t.HasCity() || t.OwningPlayer() != look.player) {
				return null;
			}
			City city = t.owningCity;
			if (city != null && !city.location.IsCoveredByRadarOf(look.player) && !t.IsCoveredByRadarOf(look.player)
					&& look.CanBuild(t, Tile.TileOverlays.RADAR_TOWER) is Terraform tower) {
				return tower;
			}
			if (t.HasDamage() && C7Action.ToTerraform(C7Action.UnitClearDamage) is Terraform clean && look.CanDo(clean, t)) {
				return clean;
			}
			if (IsBetterCleared(look, t)
					&& look.Can(t, job => job.UIAction is C7Action.UnitClearForest or C7Action.UnitClearWetlands) is Terraform clear) {
				return clear;
			}
			if (look.CanBuild(t, Tile.TileOverlays.ROAD) is Terraform road) {
				return road;
			}
			if (look.CanBuild(t, Tile.TileOverlays.RAILROAD) is Terraform rail) {
				return rail;
			}
			Terraform irrigate = look.CanBuild(t, Tile.TileOverlays.IRRIGATION);
			Terraform mine = look.CanBuild(t, Tile.TileOverlays.MINE);
			bool irrigated = t.HasIrrigation(), mined = HasMine(t);
			if ((irrigate != null || irrigated) && (mine != null || mined)) {
				return Civ3Irrigates(look, t) ? irrigate : mine;
			}
			return irrigate ?? mine;
		}

		// For tests.
		internal static Terraform Civ3JobOn(MapUnit unit, Tile t) => new Civ3Look(unit, unit.owner).JobOn(t);

		private static bool HasMine(Tile t) => t.overlays.HasImprovementWithKey(Tile.TileOverlays.MINE, TerrainImprovement.Layer.ResourceDevelopment);

		private static int Bonus(TerrainImprovement improvement, TerrainType terrain, Tile.YieldType yield) {
			return improvement == null ? 0 : improvement.GetYieldBonus(terrain, yield);
		}

		// Whether the tile is worth more without its forest, jungle or marsh:
		// all it could make then, or if that is the same, its food. So Civ3's
		// AI cuts down the forests on grassland and plains. Civ3 0x42d720.
		private static bool IsBetterCleared(Civ3Look look, Tile t) {
			TerrainType now = t.overlayTerrainType, then = t.baseTerrainType;
			if (now == then) {
				return false;
			}
			(int all, int food) Worth(TerrainType terrain) {
				int irrigation = Bonus(look.irrigation, terrain, Tile.YieldType.Food);
				return (terrain.baseFoodProduction + terrain.baseShieldProduction + terrain.baseCommerceProduction
						+ Bonus(look.road, terrain, Tile.YieldType.Commerce) + Math.Max(irrigation, Bonus(look.mine, terrain, Tile.YieldType.Production))
						+ (terrain.IsGrassland && t.isBonusShield ? 1 : 0),
					terrain.baseFoodProduction + irrigation);
			}
			(int all, int food) before = Worth(now), after = Worth(then);
			return after.all > before.all || (after.all == before.all && after.food > before.food);
		}

		// Whether the tile is to be irrigated rather than mined: whichever
		// adds more, and if they add the same, by what the tile makes, or
		// else in a pattern of alternating rows. Civ3 0x42d390.
		private static bool Civ3Irrigates(Civ3Look look, Tile t) {
			TerrainType terrain = t.overlayTerrainType;
			int irrigation = Bonus(look.irrigation, terrain, Tile.YieldType.Food);
			if (!t.HasIrrigation() && look.CanBuild(t, Tile.TileOverlays.IRRIGATION) == null) {
				irrigation = 0;
			}
			int mine = Bonus(look.mine, terrain, Tile.YieldType.Production);
			if (irrigation <= 0 || irrigation < mine) {
				return false;
			}
			if (irrigation > mine) {
				return true;
			}
			if (HasMine(t)) {
				return false;
			}
			if (t.HasIrrigation()) {
				return true;
			}
			bool resource = t.Resource != null && t.Resource != Resource.NONE;
			int food = terrain.baseFoodProduction + (resource ? t.Resource.FoodBonus : 0);
			int shields = terrain.baseShieldProduction + (resource ? t.Resource.ShieldsBonus : 0) + (terrain.IsGrassland && t.isBonusShield ? 1 : 0);
			if (look.player.government.hasTilePenalty && food <= 2 && shields > 2) {
				return false;
			}
			int eaten = City.FoodPerCitizen(look.gameData.rules);
			if (food != eaten) {
				return food < eaten;
			}
			if (shields > 1 || t.YCoordinate % 2 != 0) {
				return true;
			}
			int around = 0;
			foreach ((int dx, int dy) in new[] { (1, -1), (1, 1), (-1, 1), (-1, -1) }) {
				Tile n = t.map.tileAt(t.XCoordinate + dx, t.YCoordinate + dy);
				if (n != Tile.NONE && n.IsLand() && Civ3Irrigates(look, n)) {
					++around;
				}
			}
			return around < 3;
		}

		// The city's tile with a job to do that will make the most: 5.6 for a
		// food, 4.4 for a shield and 1 for a commerce, twice as much for one
		// that would bring water on towards a dry city. One with pollution
		// comes before all, and at most two workers go to one tile. Civ3
		// 0x437d60.
		private static Tile Civ3BestTile(Civ3Look look, City city) {
			Tile best = null;
			int most = 0;
			foreach (Tile t in city.location.GetTilesWithinRankDistance(2)) {
				if (t == city.location || !t.IsLand() || t.OwningPlayer() != look.player || (look.unit != null && t != look.unit.location && look.WorkersAt(t) > 1)
						|| look.JobOn(t) is not Terraform job || look.InDanger(t)) {
					continue;
				}
				if (job.UIAction == C7Action.UnitClearDamage) {
					return t;
				}
				int score = Civ3TileWorth(look, city, t);
				if (job.Improvement?.key == Tile.TileOverlays.RADAR_TOWER) {
					score += Civ3TowerWorth(look, t, false);
				}
				if (score > most) {
					most = score;
					best = t;
				}
			}
			return best;
		}

		// The best of the city's tiles for a worker, whichever are seeing to
		// it already, or null. Civ3 asks this of a city that might build one.
		internal static Tile Civ3TileForAWorker(City city) {
			return Civ3BestTile(new Civ3Look(null, city.owner), city);
		}

		private static int Civ3TileWorth(Civ3Look look, City city, Tile t) {
			TerrainType terrain = IsBetterCleared(look, t) ? t.baseTerrainType : t.overlayTerrainType;
			bool irrigated = Civ3Irrigates(look, t);
			bool resource = t.Resource != null && t.Resource != Resource.NONE;
			int food = terrain.baseFoodProduction + (resource ? t.Resource.FoodBonus : 0)
				+ (irrigated ? Bonus(look.irrigation, terrain, Tile.YieldType.Food) : 0);
			int shields = terrain.baseShieldProduction + (resource ? t.Resource.ShieldsBonus : 0) + (terrain.IsGrassland && t.isBonusShield ? 1 : 0)
				+ (irrigated ? 0 : Bonus(look.mine, terrain, Tile.YieldType.Production));
			int commerce = terrain.baseCommerceProduction + (resource ? t.Resource.CommerceBonus : 0) + (t.BordersRiver() ? 1 : 0)
				+ Bonus(look.road, terrain, Tile.YieldType.Commerce);
			if (look.player.government.hasTilePenalty) {
				food -= food > 2 ? 1 : 0;
				shields -= shields > 2 ? 1 : 0;
				commerce -= commerce > 2 ? 1 : 0;
			}
			int worth = (int)(food * 4 * 1.4f);
			worth = (int)(shields * 4 * 1.1f + worth) + commerce;
			if (irrigated && !BringsWater(look, city.location, true) && (BringsWater(look, t, true) || KnowsIrrigationEverywhere(look.player))) {
				worth *= 2;
			}
			return worth;
		}

		// How good a tile is for a radar tower: easily defended, at our
		// borders (counted for a worker looking all over our land), and with
		// few other towers near.
		private static int Civ3TowerWorth(Civ3Look look, Tile t, bool borders) {
			int worth = 1000 + (int)Math.Round(t.overlayTerrainType.defenseBonus.amount * 100) + (t.BordersRiver() ? Civ3RiverDefence : 0);
			if (borders) {
				worth += 100 * t.neighbors.Values.Count(n => n != Tile.NONE && n.OwningPlayer() != look.player);
			}
			int towers = 1;
			foreach (Tile n in t.GetTilesWithinRankDistance(4)) {
				if (n.RadarTowerOwner() == look.player) {
					towers += t.RankDistanceTo(n) <= 3 ? 4 : 1;
				}
			}
			return worth / towers;
		}

		private static WorkerAIData Civ3Tower(Civ3Look look) {
			Tile here = look.unit.location;
			List<Tile> sites = look.OurLand().Where(t => (t == here || look.WorkersAt(t) == 0)
					&& look.CanBuild(t, Tile.TileOverlays.RADAR_TOWER) != null && !t.IsCoveredByRadarOf(look.player))
				.Select(t => (tile: t, worth: Civ3TowerWorth(look, t, true)))
				.OrderByDescending(x => x.worth).ThenBy(x => x.tile.DistanceTo(here)).Select(x => x.tile).ToList();
			return Civ3GoTo(look, sites, out _, t => look.CanBuild(t, Tile.TileOverlays.RADAR_TOWER));
		}

		// A fortress, or a barricade on one, on a chokepoint in our land that a
		// defender of ours holds.
		private static WorkerAIData Civ3Fortify(Civ3Look look) {
			if (!Civ3Chokepoints.On(look.player)) {
				return null;
			}
			Tile here = look.unit.location;
			Terraform Works(Tile t) => look.CanBuild(t, Tile.TileOverlays.BARRICADE) ?? look.CanBuild(t, Tile.TileOverlays.FORTRESS);
			List<Tile> sites = Civ3Chokepoints.Of(look.gameData.map, here.continent)
				.Where(t => t.OwningPlayer() == look.player && AI.UnitAI.Civ3WarAI.Defenders(look.player, t) > 0 && (t == here || look.WorkersAt(t) < 2) && Works(t) != null)
				.OrderBy(t => t == here ? 0 : (t.DistanceTo(here) + 1) * (look.WorkersAt(t) + 1)).ToList();
			return Civ3GoTo(look, sites, out _, Works);
		}

		// For tests: what the worker would build on the chokepoint it is on.
		internal static Terraform Civ3FortOn(MapUnit unit) {
			return Civ3Fortify(new Civ3Look(unit, unit.owner)) is WorkerAIData plan && plan.destination == unit.location ? plan.workerMove : null;
		}

		private UnitAI.MoveResult PlayCiv3(Player player, MapUnit unit) {
			AIFogOfWar.Refresh(player);
			if (Civ3Enemies(player).Any(e => Civ3Frightens(e, unit.location))) {
				City nearest = Nearest(player.cities.Where(c => c.location.continent == unit.location.continent), c => c.location, unit.location);
				if (unit.location.OwningPlayer() != player && (nearest == null
						|| nearest.location.RankDistanceTo(unit.location) > (unit.IsCaptive() ? Civ3GiveUpCaptiveDistance : Civ3GiveUpDistance))) {
					log.Information("{Unit} is given up to the enemy", unit);
					unit.RemoveFromPlay();
					return UnitAI.Result.Done;
				}
				Civ3Assign(unit, null);
				if (unit.location.cityAtTile?.owner != player && MakeForCity(player, unit, "runs from the enemy to") is UnitAI.MoveResult flee) {
					return flee;
				}
				unit.movementPoints.onConsumeAll();
				return UnitAI.Result.InProgress;
			}
			if (data == null) {
				return Idle(player, unit);
			}
			switch (data.civ3Step) {
				case Civ3WorkerStep.Job:
					return unit.location == data.destination ? PerformWorkerMove(unit, data.workerMove) : UnitAI.Result.Error;
				case Civ3WorkerStep.GoTo:
					// Once there it chooses again.
					return unit.location == data.destination ? UnitAI.Result.Done : this.TryToMoveAlongPath(unit, ref data.pathToDestination);
				case Civ3WorkerStep.RoadTo:
					if (RoadHere(unit) is Terraform road) {
						return PerformWorkerMove(unit, road);
					}
					if (unit.location == data.destination) {
						return data.buildColony ? FoundColony(unit) : UnitAI.Result.Done;
					}
					return this.TryToMoveAlongPath(unit, ref data.pathToDestination);
				case Civ3WorkerStep.GiveUp:
					// Its city takes it in, unless it is full or hungry.
					if (unit.CanJoinCity()) {
						unit.JoinCity();
					} else {
						log.Information("{Unit} has nothing to do and is disbanded", unit);
						unit.RemoveFromPlay();
					}
					return UnitAI.Result.Done;
				default:
					return Idle(player, unit);
			}
		}

		// The road, or railroad, the tile lacks.
		private static Terraform RoadHere(MapUnit unit) {
			Tile here = unit.location;
			if (here.HasCity() || (here.OwningPlayer() is Player owner && owner != unit.owner)) {
				return null;
			}
			if (!here.HasRoad()) {
				return RoadTerraform(unit, here);
			}
			return C7Action.ToTerraform(C7Action.UnitBuildRailroad) is Terraform rail && unit.CanPerformTerraformAction(rail, here) ? rail : null;
		}
	}
}
