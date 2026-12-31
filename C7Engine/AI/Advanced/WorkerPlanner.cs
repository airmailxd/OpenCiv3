using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using C7Engine.Pathing;
using C7GameData;
using Serilog;

namespace C7Engine.AI.Advanced {
	// What the Advanced AI's workers do: of all the jobs in the empire, each
	// goes for the one that brings the most for the turns it takes, the way
	// there included.
	//
	// What to make of a tile depends on the city that will work it. For each
	// city the plan picks the tiles it will work once it has grown as far as
	// it can, and what to make of each, so that together they just feed the
	// city and make the most besides. On most land that comes to what players
	// say, "mine green, irrigate brown": a city that stops at 6 citizens has
	// no use for the food of irrigated grassland. (The Advanced AI used to
	// irrigate all it could once out of Despotism, over its own mines, and
	// made half the shields a citizen that its rivals did.) Where corruption
	// takes nearly all, food is worth more: it keeps specialists.
	//
	// UNVERIFIED: the numbers here are the AI's judgement, tuned in games,
	// not Civ3's rules.
	internal static class WorkerPlanner {
		private static readonly ILogger log = Log.ForContext(typeof(WorkerPlanner));

		public const string Switch = "planned-workers";
		// What a turn's work on the railroads that join our cities is worth, in
		// shields.
		public const string RailNetKnob = "RailNet";
		// The same for the roads before that. ("Having more roads and irrigation =
		// more population = more military support": the project owner, 2026-12-30.)
		public const string RoadNetKnob = "RoadNet";
		// How many turns before a better government comes the workers count on what
		// tiles will yield under it. ("I noticed our Advanced AI irrigates grassland
		// in despotism. This does nothing because of the despotism penalty": the
		// project owner, 2026-12-30.)
		public const string AheadKnob = "RuleAhead";
		// How much more the work around the productive core is worth than elsewhere.
		// ("Humans create a 'Productive Core' and focus on tile improvement in those
		// cities first": the project owner, 2026-12-30.)
		public const string CoreKnob = "CoreFirst";
		// How much more a shield counts for what is done first than for what is done
		// at all. (By turn 90 of the project owner's own games half of the tiles
		// their citizens worked had mines, a quarter of the Advanced AI's on the
		// same maps, and they made half as many shields again.)
		public const string ShieldsKnob = "ShieldsSoon";
		// The least a food counts for in a town that can grow while there is land to
		// settle, in shields. (A town of one to three citizens gathers two or three
		// food a turn and needs forty for a settler, who takes only thirty shields.
		// So wheat and cattle want irrigation then, not the mine that the town will
		// need once it is full.)
		public const string SettlingKnob = "SettlingFood";

		// The share of what it makes that a town must keep for its shields to be
		// worth more than its food, which feeds specialists: below, it is a far one.
		internal const float Corrupt = .35f;

		public static bool On(Player player) => player != null && player.IsAdvancedAi && !player.isHuman && AiExperiments.Has(player, Switch)
			&& BuildPlanner.On(player);

		// Whether a worker stays at a job it has begun on its way elsewhere. ("It's
		// never good to waste worker moves": the project owner, 2026-12-30.)
		public const string FinishKnob = "FinishJobs";
		public static bool FinishesJobs(Player player) => On(player) && AdvancedTuning.Get(player, FinishKnob) >= .5;

		// Whether an enemy could catch a worker of ours there next turn, by
		// the roads it may use, or out of a city we can't look into (AIThreat
		// counts neither). Some 30 workers a game used to be taken, most of
		// them on our own land, and each is a citizen lost (measured with
		// tools/ai-ladder).
		public static bool IsUnsafe(Player player, Tile tile) => On(player)
			&& Conquest.Danger.ForWorkers(player).Threatens(tile) && !AIThreat.IsDefended(player, tile);

		// The way to somewhere safer that it can get to today, if anyone could
		// catch the worker where it is.
		public static TilePath Shelter(Player player, MapUnit unit) => On(player) && unit.workerAutomation == null ? Conquest.ShelterFor(player, unit) : null;

		// Whether the worker would end its turn there, going along the path.
		public static bool EndsUnsafe(Player player, MapUnit unit, TilePath path) {
			if (path == null || !On(player)) {
				return false;
			}
			MovementPoints left = unit.movementPoints;
			Tile at = unit.location;
			foreach (Tile t in path.path) {
				if (!left.canMove) {
					break;
				}
				left.onUnitMove(TilePath.GetMovementCost(player, at, at.DirectionTo(t), t, unit.unitType));
				at = t;
			}
			return at != unit.location && IsUnsafe(player, at);
		}

		// What our first source of a luxury, or of iron and the like, brings a turn
		// to so many cities, in shields.
		internal static float WorthOfSource(Resource resource, int cities) => resource.Category == ResourceCategory.LUXURY ? 1 + .8f * cities : 4 + .5f * cities;

		// What finishing it brings over the horizon, in shields, and the turns
		// it takes a common worker.
		public sealed record Job(Tile tile, Terraform terraform, float worth, float turns);

		// The turns a gain is counted over.
		private const float Horizon = 45;

		private static readonly ConditionalWeakTable<Player, Plan> plans = new();

		private static Plan Of(Player player, MapUnit worker) {
			if (!plans.TryGetValue(player, out Plan plan) || plan.turn != EngineStorage.gameData.turn || plan.cities != player.cities.Count) {
				plan = new Plan(player, worker);
				plans.AddOrUpdate(player, plan);
			}
			return plan;
		}

		// The best job for the worker, of those at tiles no other is about,
		// and the way there; or null.
		public static (Tile tile, Terraform terraform, TilePath path)? Choose(MapUnit unit, Player player, HashSet<Tile> reserved, ReachableTiles reachable) {
			float speed = Speed(unit);
			List<(Job job, float rate)> rated = new();
			foreach (Job job in Of(player, unit).jobs) {
				if (!reserved.Contains(job.tile)) {
					rated.Add((job, job.worth / (Travel(unit, job.tile) + job.turns / speed + .3f)));
				}
			}
			rated.Sort((a, b) => b.rate.CompareTo(a.rate));
			List<Job> best = new();
			foreach ((Job job, float _) in rated) {
				if (unit.CanPerformTerraformAction(job.terraform, job.tile)) {
					best.Add(job);
					if (best.Count >= MostTried) {
						break;
					}
				}
			}
			if (best.Count == 0) {
				return null;
			}
			int index = PathingAlgorithmChooser.GetAlgorithm(unit).FindFirstReachable(unit.location, best.Select(j => j.tile).ToList(), unit, reachable, out TilePath path);
			return index < 0 ? null : (best[index].tile, best[index].terraform, path);
		}

		private const int MostTried = 12;

		// What to do where the worker is, on its way elsewhere: a job here if
		// it is as good as the one it is going to.
		public static Terraform OnTheWay(MapUnit unit, Player player, Tile destination, Terraform target) {
			Plan plan = Of(player, unit);
			if (!plan.byTile.TryGetValue(unit.location, out List<Job> here)) {
				return null;
			}
			float speed = Speed(unit), rate = 0;
			if (plan.byTile.TryGetValue(destination, out List<Job> there) && there.Find(j => j.terraform == target) is Job goal) {
				rate = goal.worth / (Travel(unit, destination) + goal.turns / speed + .3f);
			}
			foreach (Job job in here.OrderByDescending(j => j.worth / j.turns)) {
				if (job.worth / (job.turns / speed + .3f) >= rate * .85f && unit.CanPerformTerraformAction(job.terraform, job.tile)
						&& !unit.location.unitsOnTile.Exists(u => u != unit && u.WorkerJob != null)) {
					return job.terraform;
				}
			}
			return null;
		}

		// The turns of work there are that are well worth doing.
		public static float TurnsOfWork(Player player) {
			MapUnit worker = player.units.Find(u => u.unitType.isWorker);
			return worker == null ? 0 : Of(player, worker).jobs.Where(j => j.worth / (j.turns + TypicalTravel) >= GoodRate).Sum(j => j.turns + TypicalTravel);
		}

		private const float TypicalTravel = 1.2f;
		private const float GoodRate = 2.5f;

		// How fast it works beside a common worker of ours.
		private static float Speed(MapUnit unit) => Math.Max(.25f, unit.workerSpeed() / Plan.CommonSpeed(unit.owner));

		internal static float Travel(MapUnit unit, Tile tile) {
			int distance = unit.location.DistanceTo(tile);
			return distance * (tile.HasRoad() && unit.location.HasRoad() ? .45f : .85f);
		}

		private sealed class Plan {
			public readonly int turn, cities;
			public readonly List<Job> jobs = new();
			public readonly Dictionary<Tile, List<Job>> byTile = new(ReferenceEqualityComparer.Instance);

			private readonly Player player;
			private readonly GameData gameData;
			private readonly Empire empire;
			private readonly float commerceWorth;
			private readonly float speed;
			// How much what tiles yield once the government no longer takes the
			// third counts beside what they yield now: for what to make of them, and
			// for how soon.
			private readonly float later = 1, laterJobs = 1;
			private readonly HashSet<Tile> taken = new(ReferenceEqualityComparer.Instance);
			private readonly Terraform mine, irrigation, road, railroad, clearForest, clearWetlands, clean;

			public static float CommonSpeed(Player player) {
				float speed = Math.Max(1, player.government?.workerRate ?? 2);
				if (player.KnowsTechWhere(t => t.DoublesWorkerRate)) {
					speed *= 2;
				}
				if (player.civilization?.traits.Contains(Civilization.Trait.Industrious) == true) {
					speed = (float)Math.Floor(speed * 1.5f);
				}
				return speed;
			}

			public Plan(Player player, MapUnit worker) {
				this.player = player;
				gameData = EngineStorage.gameData;
				turn = gameData.turn;
				cities = player.cities.Count;
				empire = Empire.Of(player);
				commerceWorth = BuildPlanner.CommerceWorth(player);
				speed = CommonSpeed(player);
				float ahead = (float)AdvancedTuning.Get(player, AheadKnob);
				if (player.government.hasTilePenalty) {
					later = ahead <= 0 ? 1 : Math.Clamp(1 - ResearchPlanner.TurnsToRule(player, gameData) / ahead, 0, 1);
					laterJobs = ahead <= 0 ? .5f : later;
				}
				foreach (Terraform t in gameData.Terraforms) {
					if (!worker.unitType.terraformActions.Contains(t) || !player.HasTech(t.RequiredTech)) {
						continue;
					}
					switch (t.Improvement?.key) {
						case Tile.TileOverlays.MINE: mine = t; break;
						case Tile.TileOverlays.IRRIGATION: irrigation = t; break;
						case Tile.TileOverlays.ROAD: road = t; break;
						case Tile.TileOverlays.RAILROAD: railroad = t; break;
						case null when t.Name == "Clear Forest": clearForest = t; break;
						case null when t.Name == "Clear Wetlands": clearWetlands = t; break;
						case null when t.Name == "Clear Damage": clean = t; break;
					}
				}
				foreach (CityFacts c in empire.cities.OrderByDescending(c => c.kept).ThenBy(c => c.city.id.ToString())) {
					PlanCity(c);
				}
				if (worker.IsLandUnit() && road != null) {
					JoinUp(worker);
					JoinCities(worker);
				}
				foreach (Job job in jobs) {
					if (!byTile.TryGetValue(job.tile, out List<Job> list)) {
						byTile[job.tile] = list = new();
					}
					list.Add(job);
				}
			}

			private float Turns(Terraform job, Tile tile, TerrainType terrain = null) => Math.Max(1, (float)Math.Ceiling((terrain ?? tile.overlayTerrainType).movementCost * job.TurnsToComplete / speed));

			private void Add(Tile tile, Terraform job, float worth, float turns) {
				if (job != null && worth > .5f) {
					jobs.Add(new Job(tile, job, worth, turns));
				}
			}

			////////////////////////////////////////////////////////////////
			// What tiles can be made to give

			private enum Use { None, Mine, Irrigation }

			// What to make of a tile, and what it then gives a turn, as things
			// are now and once the government no longer takes the third of any
			// yield.
			private readonly record struct Option(Use use, bool cleared, int food, int shields, int commerce, int foodNow, int shieldsNow, int commerceNow);

			private sealed class Field {
				public Tile tile;
				public List<Option> options = new();
				public Option now;
				// The turns to make each option of it, the road left out.
				public Func<Option, float> turns;
				public Option target;
			}

			private int Strip(Tile t, Tile.Yield y) {
				int bonus = 0;
				foreach (TerrainImprovement ti in t.overlays.terrainImprovementByLayer.Values) {
					bonus += ti.GetYieldBonus(t.overlayTerrainType, y.type);
				}
				return y.baseYield - bonus;
			}

			private Field FieldAt(Tile t, City city) {
				Field f = new() { tile = t };
				if (t.IsWater()) {
					int food = t.FoodYield(city).yield, shields = t.ProductionYield(city).yield, commerce = t.CommerceYield(city).yield;
					f.now = new Option(Use.None, false, food, shields, commerce, food, shields, commerce);
					f.options.Add(f.now);
					f.turns = _ => 0;
					return f;
				}
				TerrainType terrain = t.overlayTerrainType, ground = t.baseTerrainType;
				int rawFood = Strip(t, t.FoodYield(player)), rawShields = Strip(t, t.ProductionYield(player)), rawCommerce = Strip(t, t.CommerceYield(player));
				bool rail = t.HasRailroad(), hasRoad = t.HasRoad();
				Use use = t.HasIrrigation() ? Use.Irrigation : t.overlays.ImprovementAtLayer(TerrainImprovement.Layer.ResourceDevelopment)?.key == Tile.TileOverlays.MINE ? Use.Mine : Use.None;
				Option Make(Use u, bool cleared, bool withRoad) {
					TerrainType on = cleared ? ground : terrain;
					int food = rawFood, shields = rawShields, commerce = rawCommerce;
					if (cleared) {
						food += ground.baseFoodProduction - terrain.baseFoodProduction;
						shields += ground.baseShieldProduction - terrain.baseShieldProduction + (t.isBonusShield && ground.IsGrassland ? 1 : 0);
						commerce += ground.baseCommerceProduction - terrain.baseCommerceProduction;
					}
					if (u == Use.Irrigation) {
						food += (irrigation?.Improvement.GetYieldBonus(on, Tile.YieldType.Food) ?? 1) + (rail ? 1 : 0);
					} else if (u == Use.Mine) {
						shields += (mine?.Improvement.GetYieldBonus(on, Tile.YieldType.Production) ?? 1) + (rail ? 1 : 0);
					}
					if (withRoad && road != null) {
						commerce += road.Improvement.GetYieldBonus(on, Tile.YieldType.Commerce);
					}
					if (commerce > 0 && player.government.hasTradeBonus) {
						++commerce;
					}
					bool third = player.government.hasTilePenalty;
					int Now(int y) => third && y > 2 ? y - 1 : y;
					return new Option(u, cleared, food, shields, commerce, Now(food), Now(shields), Now(commerce));
				}
				f.now = Make(use, false, hasRoad);
				f.options.Add(Make(use, false, true));
				if (use != Use.Mine && mine != null && mine.Improvement.GetYieldBonus(terrain, Tile.YieldType.Production) > 0) {
					f.options.Add(Make(Use.Mine, false, true));
				}
				if (use != Use.Irrigation && irrigation != null && t.CanBeIrrigated(irrigation.Improvement, player)) {
					f.options.Add(Make(Use.Irrigation, false, true));
				}
				Terraform clear = terrain.allowedFoliageAction == TerrainType.Civ3FoliageAction.ClearForest ? clearForest
					: terrain.allowedFoliageAction == TerrainType.Civ3FoliageAction.ClearWetlands ? clearWetlands : null;
				if (clear != null && ground != terrain) {
					if (mine != null && mine.Improvement.GetYieldBonus(ground, Tile.YieldType.Production) > 0) {
						f.options.Add(Make(Use.Mine, true, true));
					}
					if (irrigation != null && irrigation.Improvement.GetYieldBonus(ground, Tile.YieldType.Food) > 0 && (t.BordersRiver() || t.NeighborsFreshWater())) {
						f.options.Add(Make(Use.Irrigation, true, true));
					}
				}
				f.turns = o => {
					float turns = o.cleared ? Turns(clear, t) : 0;
					if (o.use != use) {
						turns += Turns(o.use == Use.Mine ? mine : irrigation, t, o.cleared ? ground : terrain);
					}
					return turns;
				};
				return f;
			}

			////////////////////////////////////////////////////////////////
			// A city's tiles

			// The share of what it makes that a town of the productive core keeps, and
			// one that has no part in it.
			private const float CoreKeeps = .8f, OuterKeeps = .5f;

			private void PlanCity(CityFacts c) {
				List<Field> fields = new();
				foreach (Tile t in c.city.GetWorkableTiles()) {
					if (t.HasCity() || (t.personWorkingTile != null && t.personWorkingTile.city != c.city) || taken.Contains(t)) {
						continue;
					}
					if (t.HasDamage()) {
						if (clean != null) {
							Add(t, clean, (t.personWorkingTile != null ? 1.5f : .3f) * c.kept * Horizon, Turns(clean, t));
						}
						continue;
					}
					fields.Add(FieldAt(t, c.city));
				}
				if (fields.Count == 0) {
					return;
				}
				int most = Math.Min(Math.Min(c.cap, fields.Count), Math.Max(6, c.size + 6));
				bool growing = c.canGrow && c.size < c.cap;
				float settling = growing ? Math.Min(1, BuildPlanner.SitesPerCity(player, c.city.location.continent)) * (float)AdvancedTuning.Get(player, SettlingKnob) : 0;
				float idleFood = Math.Max(settling, c.kept < Corrupt ? .85f : .1f);
				int center = c.city.location.FoodYield(c.city).yield;
				float Food(Option o) => o.foodNow + later * (o.food - o.foodNow);
				float Worth(Option o, float food) => c.kept * (o.shieldsNow + later * (o.shields - o.shieldsNow) + commerceWorth * (o.commerceNow + later * (o.commerce - o.commerceNow))) + food * Food(o);

				// The least worth of food at which the city feeds itself.
				List<Field> chosen = null;
				for (float food = idleFood; ; food += .2f) {
					foreach (Field f in fields) {
						// What is there stays unless something is better by half
						// a shield.
						f.target = f.options[0];
						float best = Worth(f.target, food) + (f.target.use != Use.None ? .5f : 0);
						foreach (Option o in f.options.Skip(1)) {
							// Clearing takes long: it has to be worth it.
							float worth = Worth(o, food) - (o.cleared ? .3f : 0);
							if (worth > best) {
								(f.target, best) = (o, worth);
							}
						}
					}
					chosen = fields.OrderByDescending(f => Worth(f.target, food)).ThenByDescending(f => f.tile.personWorkingTile != null).ThenBy(f => f.tile.Id.ToString()).Take(most).ToList();
					if (food > 5 || center + chosen.Sum(f => Food(f.target)) >= 2 * most) {
						break;
					}
				}

				// What the jobs bring now: a growing city is glad of food.
				float foodNow = Math.Max(settling, c.kept < Corrupt ? .85f : growing ? 1.4f : .25f);
				float first = 1 + (float)AdvancedTuning.Get(player, CoreKnob) * Math.Clamp((c.kept - OuterKeeps) / (CoreKeeps - OuterKeeps), 0, 1);
				float shield = (float)AdvancedTuning.Get(player, ShieldsKnob);
				float WorthNow(Option o) => c.kept * (shield * (o.shieldsNow + laterJobs * (o.shields - o.shieldsNow)) + commerceWorth * (o.commerceNow + laterJobs * (o.commerce - o.commerceNow)))
					+ foodNow * (o.foodNow + laterJobs * (o.food - o.foodNow));
				float turnsToGrow = c.food > 0 && growing ? c.city.FoodNeededToGrow() / (float)c.food : 60;
				int waiting = 0;
				foreach (Field f in chosen.OrderByDescending(f => f.tile.personWorkingTile != null)) {
					taken.Add(f.tile);
					bool worked = f.tile.personWorkingTile != null;
					// Tiles no one works yet are for the citizens to come.
					float share = worked ? 1 : Math.Max(.08f, 1 - ++waiting * turnsToGrow / Horizon);
					AddJobs(c, f, share * first, WorthNow);
				}
				foreach (Field f in fields) {
					if (!chosen.Contains(f)) {
						Chop(c, f);
						AddJobs(c, f, .04f, WorthNow);
					}
				}
			}

			private void AddJobs(CityFacts c, Field f, float share, Func<Option, float> worth) {
				Tile t = f.tile;
				if (t.IsWater()) {
					return;
				}
				TerrainType terrain = t.overlayTerrainType;
				Option target = f.target, asIs = f.options[0];
				float gain = worth(target) - worth(asIs);
				float turns = f.turns(target);
				if (turns > 0 && gain > 0) {
					float total = gain * Horizon * share;
					if (target.cleared) {
						Terraform clear = terrain.allowedFoliageAction == TerrainType.Civ3FoliageAction.ClearForest ? clearForest : clearWetlands;
						float first = Turns(clear, t);
						Add(t, clear, total * first / turns + (clear == clearForest && !t.hasHadForestCleared ? ForestShields : 0), first);
					} else {
						Add(t, target.use == Use.Mine ? mine : irrigation, total, turns);
					}
				}
				if (!t.HasRoad() && road != null) {
					// The commerce, and the ground is quicker to cross.
					float commerce = c.kept * commerceWorth * (asIs.commerce - f.now.commerce) + .12f;
					Add(t, road, commerce * Horizon * Math.Max(share, .06f), Turns(road, t));
				} else if (railroad != null && t.HasRoad() && !t.HasRailroad()) {
					float more = asIs.use == Use.Mine ? c.kept : asIs.use == Use.Irrigation ? worth(asIs with { food = asIs.food + 1, foodNow = asIs.foodNow + 1 }) - worth(asIs) : 0;
					Add(t, railroad, (more * share + .15f) * Horizon, Turns(railroad, t));
				}
			}

			// The ten shields a forest gives when first cleared, near enough.
			private const float ForestShields = 9;

			// A forest no one will work is worth its shields.
			private void Chop(CityFacts c, Field f) {
				if (clearForest != null && f.tile.overlayTerrainType.allowedFoliageAction == TerrainType.Civ3FoliageAction.ClearForest && !f.tile.hasHadForestCleared) {
					Add(f.tile, clearForest, ForestShields, Turns(clearForest, f.tile));
				}
			}

			////////////////////////////////////////////////////////////////
			// Roads

			// What a step onto another civ's land adds to the cost of a road:
			// it could be cut.
			private const float ForeignStepCost = 2;

			// The roads that would join each of our cities, and the resources
			// in our borders, to the capital: every tile without one is worth
			// its share of what the whole road brings. We lay them on nobody's
			// land and our own.
			private void JoinUp(MapUnit worker) {
				City capital = player.cities.Find(c => c.IsCapital()) ?? player.cities.FirstOrDefault();
				if (capital == null) {
					return;
				}
				TradeNetwork network = gameData.GetTradeNetwork();
				AStarAlgorithm algorithm = new(worker) {
					StepPenalty = t => t.OwningPlayer() is Player owner && owner != player ? ForeignStepCost : 0,
				};
				Dictionary<Tile, float> worth = new(ReferenceEqualityComparer.Instance);
				void Road(Tile from, Tile to, float gain) {
					TilePath path = algorithm.PathFrom(from, to, worker);
					if (path == null || path.path.Count == 0) {
						return;
					}
					List<Tile> missing = path.path.Append(from).Where(t => t.IsLand() && !t.HasRoad() && !t.HasCity() && (t.OwningPlayer() is not Player owner || owner == player)).Distinct().ToList();
					float turns = missing.Sum(t => Turns(road, t));
					foreach (Tile t in missing) {
						// By the turns each takes: all are needed for any of it.
						worth[t] = Math.Max(worth.GetValueOrDefault(t), gain * Horizon * Turns(road, t) / turns);
					}
				}

				int continent = capital.location.continent;
				Dictionary<Resource, int> have = network.GetResourcesAvailableToCity(player, capital);
				int luxuries = have.Keys.Count(r => r.Category == ResourceCategory.LUXURY);
				List<Tile> joined = player.cities.Where(c => c.location.continent == continent && network.ConnectedToCapital(player, c)).Select(c => c.location).ToList();
				foreach (CityFacts c in empire.cities) {
					if (c.city == capital || c.city.location.continent != continent || network.ConnectedToCapital(player, c.city)) {
						continue;
					}
					float gain = .1f * (c.shields + c.waste + commerceWorth * (c.commerce + c.corrupted)) + Math.Min(luxuries, Math.Max(1, c.size - 1)) * .8f + .8f;
					Road(c.city.location, joined.MinBy(j => j.DistanceTo(c.city.location)) ?? capital.location, gain);
				}
				HashSet<Tile> seen = new(ReferenceEqualityComparer.Instance);
				foreach (City c in player.cities) {
					if (c.location.continent != continent) {
						continue;
					}
					foreach (Tile t in c.GetTilesWithinBorders()) {
						if (t.owningCity?.owner != player || t.Resource == null || t.Resource == Resource.NONE || !seen.Add(t) || !player.KnowsAboutResource(t.Resource)
								|| t.Resource.Category is not (ResourceCategory.LUXURY or ResourceCategory.STRATEGIC) || network.JoinedToCapital(player, t)) {
							continue;
						}
						bool another = have.ContainsKey(t.Resource);
						float gain = another ? .5f : WorthOfSource(t.Resource, cities);
						if (joined.MinBy(j => j.DistanceTo(t)) is Tile nearest) {
							Road(t, nearest, gain);
						}
					}
				}
				foreach ((Tile t, float gain) in worth) {
					AddTo(t, road, gain);
				}
			}

			// What a step along a road costs beside a turn's work on one.
			private const float RoadStep = .5f;

			private void AddTo(Tile t, Terraform job, float gain) {
				int i = jobs.FindIndex(j => j.tile == t && j.terraform == job);
				if (i >= 0) {
					jobs[i] = jobs[i] with { worth = jobs[i].worth + gain };
				} else {
					Add(t, job, gain, Turns(job, t));
				}
			}

			// The roads, and once we can lay them the railroads, that join our
			// cities on each landmass, by the ways that take the least work. By rail
			// units cross them for nothing, so that the whole army is at any front the
			// turn it is wanted there; a road makes three days' walk one. (In wars
			// after turn 250 the soldiers had eight to 24 turns to walk from one front
			// to the next, although two fifths of our land had railroads, laid where
			// the tiles yield more by them; measured with tools/ai-ladder. In the
			// first wars, on the project owner's maps, new soldiers had ten turns to
			// walk on average, up to 18, over land of ours without a road: half of the
			// army was on its way, and after the first strike a town fell every six
			// turns. The owner's towns had half as many road tiles again.)
			private void JoinCities(MapUnit worker) {
				City capital = player.cities.Find(c => c.IsCapital()) ?? player.cities.FirstOrDefault();
				if (capital == null) {
					return;
				}
				float rate = railroad == null ? 0 : (float)AdvancedTuning.Get(player, RailNetKnob);
				bool rails = false;
				if (rate > 0) {
					Dictionary<Resource, int> have = gameData.GetTradeNetwork().GetResourcesAvailableToCity(player, capital);
					rails = railroad.RequiredResources.TrueForAll(have.ContainsKey);
				}
				if (!rails && (rate = (float)AdvancedTuning.Get(player, RoadNetKnob)) <= 0) {
					return;
				}
				bool IsLaid(Tile t) => t.HasCity() || (rails ? t.HasRailroad() : t.HasRoad());
				// (A long way round by road is a long walk; by rail it is none.)
				float WorkOn(Tile t) => IsLaid(t) ? rails ? .01f : RoadStep : rails ? Turns(railroad, t) + (t.HasRoad() ? 0 : Turns(road, t)) : Turns(road, t) + RoadStep;
				HashSet<City> fronts = Conquest.Fronts(player).ToHashSet();
				foreach (IGrouping<int, City> land in player.cities.GroupBy(c => c.location.continent).Where(g => g.Count() > 1)) {
					City root = land.OrderByDescending(c => c.IsCapital()).ThenByDescending(c => c.residents.Count).ThenBy(c => c.id.ToString()).First();
					// From each tile of the net the next one towards the root.
					Dictionary<Tile, Tile> net = new(ReferenceEqualityComparer.Instance) { [root.location] = null };
					Dictionary<Tile, (float cost, Tile before)> found = new(ReferenceEqualityComparer.Instance) { [root.location] = (0, null) };
					HashSet<Tile> left = new(land.Where(c => c != root).Select(c => c.location), ReferenceEqualityComparer.Instance);
					PriorityQueue<Tile, float> open = new();
					open.Enqueue(root.location, 0);
					while (left.Count > 0 && open.TryDequeue(out Tile t, out float at)) {
						if (at > found[t].cost) {
							continue;
						}
						if (left.Remove(t)) {
							// The nearest city not joined yet: from now on its way
							// is part of the net, for others to start from.
							for (Tile b = t; !net.ContainsKey(b);) {
								Tile before = found[b].before;
								net[b] = before;
								found[b] = (0, before);
								open.Enqueue(b, 0);
								b = before;
							}
							continue;
						}
						foreach (Tile n in t.neighbors.Values) {
							if (n == Tile.NONE || !n.IsLand() || (n.OwningPlayer() != null && n.OwningPlayer() != player) || (n.HasCity() && n.cityAtTile.owner != player) || !worker.unitType.CanMoveBetween(t, n)) {
								continue;
							}
							float cost = at + WorkOn(n);
							if (!found.TryGetValue(n, out var known) || cost < known.cost) {
								found[n] = (cost, t);
								open.Enqueue(n, cost);
							}
						}
					}
					// The lines most cities are joined by come first, and the one
					// to the front.
					Dictionary<Tile, float> beyond = new(ReferenceEqualityComparer.Instance);
					float all = 0;
					foreach (City c in land) {
						float weight = fronts.Contains(c) ? 1 + land.Count() / 3f : 1;
						all += weight;
						for (Tile t = c.location; t != null && net.TryGetValue(t, out Tile next); t = next) {
							beyond[t] = beyond.GetValueOrDefault(t) + weight;
						}
					}
					if (log.IsEnabled(Serilog.Events.LogEventLevel.Debug)) {
						List<Tile> missing = beyond.Keys.Where(t => !IsLaid(t)).ToList();
						List<MapUnit> workers = player.units.Where(u => u.unitType.isWorker && u.location.continent == land.Key).ToList();
						log.Debug("{Player}'s {Kind} join {Cities} cities with {Left} not reached: {Missing} of {All} tiles missing, {Turns} turns' work; {Workers} workers, {Busy} at work, {Net} of them on these, {Others} on others", player, rails ? "railroads" : "roads",
							land.Count(), left.Count, missing.Count, beyond.Count, missing.Sum(WorkOn), workers.Count, workers.Count(u => u.WorkerJob != null), workers.Count(u => u.WorkerJob != null && missing.Contains(u.location)),
							workers.Count(u => u.WorkerJob == (rails ? railroad : road) && !missing.Contains(u.location)));
					}
					foreach ((Tile t, float weight) in beyond) {
						if (!IsLaid(t)) {
							Terraform job = t.HasRoad() ? railroad : road;
							AddTo(t, job, rate * (.6f + weight / all) * Turns(job, t));
						}
					}
				}
			}
		}
	}
}
