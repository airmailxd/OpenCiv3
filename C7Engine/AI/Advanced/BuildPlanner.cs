using System;
using System.Collections.Generic;
using System.Linq;
using C7Engine.AI.UnitAI;
using C7Engine.Pathing;
using C7GameData;

namespace C7Engine.AI.Advanced {
	// What the Advanced AI's cities build. Every option is rated by what it
	// brings back for the shields it takes: its worth over the next
	// PlanHorizon turns, in shields, over the shields it uses up (those
	// wasted waiting for a citizen to be born included). So a Temple is built
	// where a citizen would otherwise be idle, a Library where there are
	// beakers to add half to, and neither for its own sake.
	//
	// The empire's needs set what units are worth: settlers while there is
	// land worth settling, one for each site, from the cities that can finish
	// them soonest; workers for the tiles the citizens work; guards by how
	// exposed each city is; and an army the treasury can pay for (see
	// WarPlanner).
	//
	// All cities are planned together once a turn (switching costs nothing in
	// Civ3 but the shields beyond the new item's cost).
	//
	// UNVERIFIED: the numbers here are the AI's judgement, tuned in games
	// (see tools/ai-ladder), not Civ3's rules.
	internal static class BuildPlanner {
		private static readonly Serilog.ILogger log = Serilog.Log.ForContext(typeof(BuildPlanner));

		public const string Switch = "planned-builds";
		public const string HorizonKnob = "PlanHorizon";
		public const string SettlerWorthKnob = "SettlerWorth";
		public const string ArmyShareKnob = "ArmyShare";
		public const string WarArmyShareKnob = "WarArmyShare";
		public const string EarlyWorkersKnob = "EarlyWorkers";
		public const string WorkerTurnsKnob = "WorkerTurns";
		public const string CityUnitsKnob = "CityUnits";
		public const string ArmyShieldsKnob = "ArmyShields";
		public const string SoftArmyKnob = "SoftArmy";
		public const string NearBuildsKnob = "NearBuilds";
		public const string BarracksKnob = "BarracksWorth";
		public const string FreeingKnob = "FreeingWorth";
		public const string CultureWorthKnob = "CultureWorth";
		public const string CultureLateKnob = "CultureLate";
		public const string LandPlentyKnob = "LandPlenty";
		public const string LandWorthKnob = "LandWorth";
		public const string LandEarlyKnob = "LandEarly";
		public const string SpareShieldKnob = "SpareShield";

		public const string CommerceWorthKnob = "CommerceWorth";

		// What gold and beakers are worth in shields: more while we are after
		// the first better government.
		public static float CommerceWorth(Player player) {
			float worth = (float)AdvancedTuning.Get(player, CommerceWorthKnob), rule = (float)AdvancedTuning.Get(player, ResearchPlanner.RuleWorthKnob);
			return rule > worth && ResearchPlanner.RacesToRule(player) ? rule : worth;
		}

		public const string ScienceWorthKnob = "ScienceWorth";

		public static bool On(Player player) => player != null && player.IsAdvancedAi && AiExperiments.Has(player, Switch);

		// For the ladder's logs: what each city chose from.
		internal static Action<City, string> onPlanned;

		// Plans every city's build.
		public static void PlayTurn(Player player) {
			if (!On(player) || player.cities.Count == 0) {
				return;
			}
			Plan plan = new(Empire.Refresh(player));
			plans.AddOrUpdate(player, plan);
			plan.Everything();
		}

		private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Player, Plan> plans = new();

		// The ratings of a single city's options: for one just founded, or
		// one that has just finished something.
		public static List<(IProducible option, float score)> Rate(City city, Player player, List<IProducible> options) {
			Empire empire = Empire.Of(player);
			if (!plans.TryGetValue(player, out Plan plan) || plan.empire != empire) {
				plan = new Plan(empire);
				plans.AddOrUpdate(player, plan);
			}
			return plan.Rate(empire[city], options);
		}

		// Whether the city was last set to make settlers or workers, and what
		// one is worth.
		public static bool IsMaking(City city, out UnitPrototype unit, out float worth) {
			unit = null;
			worth = 0;
			if (plans.TryGetValue(city.owner, out Plan plan) && plan.Making(city) is (UnitPrototype type, float value)) {
				(unit, worth) = (type, value);
			}
			return unit != null;
		}

		// How many workers we have more than we keep for the work there is, by the
		// last plan.
		internal static float SpareWorkers(Player player) =>
			plans.TryGetValue(player, out Plan plan) ? player.units.Count(u => u.unitType.isWorker) - Joiners.Shortfall(player) - Joiners.Kept(player, plan.workersNeeded) : 0;

		// How much each shield brings that goes into what the city was last set
		// to build.
		public static float ScoreOf(City city) => plans.TryGetValue(city.owner, out Plan plan) && plan.scores.TryGetValue(city, out float score) ? score : 0;

		// Whether that is a guard for a place that has none who will do.
		public static bool MakesGuard(City city) => plans.TryGetValue(city.owner, out Plan plan) && plan.makingGuards.TryGetValue(city, out UnitPrototype guard) && city.itemBeingProduced == guard;

		// What the last soldier that keeps order in the city is worth a turn,
		// as when one is built for it: now, and once the city has grown.
		public static float WorthOfOrder(CityFacts c) => plans.TryGetValue(c.city.owner, out Plan plan) ? -plan.ContentWorth(c, -1) : -c.Model.WorthOfFaces(-1, 0);

		// The tech for granaries, if we lack it and a town of ours would build
		// one before its next settler.
		internal static Tech TechForGranaries(Player player) {
			GameData gameData = EngineStorage.gameData;
			if (!On(player) || gameData.turn > Plan.LastForesight || gameData.unitPrototypes.Find(u => u.isSettler) is not UnitPrototype settler
					|| gameData.Buildings.Find(b => b.doublesCityGrowthRate && !b.IsGreatWonder() && !b.isSmallWonder && b.requiredTech != null && !player.knownTechs.Contains(b.requiredTech.id)) is not Building granary) {
				return null;
			}
			Empire empire = Empire.Of(player);
			if (!plans.TryGetValue(player, out Plan plan) || plan.empire != empire) {
				plan = new Plan(empire);
				plans.AddOrUpdate(player, plan);
			}
			return empire.cities.Exists(c => plan.WantsGranary(c, settler, granary)) ? granary.requiredTech : null;
		}

		// The army the cities were last planned for.
		public static WarPlanner.Needs War(Player player) => plans.TryGetValue(player, out Plan plan) ? plan.war : null;

		// The settlers each city on the landmass could still find land for,
		// when it was last planned.
		public static float SitesPerCity(Player player, int continent) =>
			plans.TryGetValue(player, out Plan plan) && plan.sitesPerCity.TryGetValue(continent, out float sites) ? sites : 0;

		// What the building would bring all the cities that would build it, in
		// shields, less its cost: for valuing the tech that allows it.
		public static float WorthToEmpire(Empire empire, Building building) {
			if (!plans.TryGetValue(empire.player, out Plan plan) || plan.empire != empire) {
				plan = new Plan(empire);
				plans.AddOrUpdate(empire.player, plan);
			}
			int cost = empire.player.ShieldCost(building);
			plan.landCounts = false;
			float worth = empire.cities.Where(c => !c.Has(b => b == building)).Sum(c => Math.Max(0, plan.WorthOf(c, building) - cost));
			plan.landCounts = true;
			return worth;
		}

		public const string PayCareKnob = "PayCare";
		public const string MakersKnob = "WorkerMakers";
		public const string FillKnob = "FillExactly";
		public const string SettlerTurnsKnob = "SettlerTurns";
		public const string EarlyScoutsKnob = "EarlyScouts";

		internal sealed class Plan {
			public readonly Empire empire;
			private readonly Player player;
			private readonly GameData gameData;
			private readonly float horizon;
			private readonly float commerceWorth;
			private readonly float freeing;
			private readonly float landWorth;
			// Not for the techs that bring buildings with culture: with it,
			// Literature and Construction came before a better government, and we
			// left Despotism thirty turns late.
			internal bool landCounts = true;
			public readonly WarPlanner.Needs war;
			// How good what each city builds is for its shields.
			public readonly Dictionary<City, float> scores = new();

			// Still wanted, less what the cities planned so far build.
			private int workersWanted;
			private int attackersWanted, siegeWanted, escortsWanted;
			private int soldiersAffordable;
			private int shipsWanted;
			// The units of our own kind being built, that may start our golden
			// age.
			private int heralds;
			// The units our government still keeps for free.
			private int freeUnits;
			private readonly HashSet<City> settling = new();
			private readonly HashSet<City> makingWorkers = new();
			// The town that makes a guard before anything else.
			private readonly HashSet<City> guardFirst = new();
			// The workers there is work for.
			public readonly int workersNeeded;
			// The cities that make one to join another (see Joiners), and what
			// each is worth.
			private readonly Dictionary<City, float> makingJoiners = new();
			private readonly HashSet<City> armyCities;
			public readonly Dictionary<int, float> sitesPerCity = new();
			// The small wonders cities planned so far build: only the first to
			// finish one gets it.
			private readonly HashSet<Building> begun = new();
			// The boats to look for other civs that no city planned so far builds.
			private int boatsMissing;
			// The places short of a guard (see Garrisons), less those the cities
			// planned so far build.
			private readonly List<Garrisons.Gap> gaps;
			// The cities planned so far that build one, and what.
			public readonly Dictionary<City, UnitPrototype> makingGuards = new();

			public Plan(Empire empire) {
				this.empire = empire;
				player = empire.player;
				gameData = empire.gameData;
				horizon = (float)AdvancedTuning.Get(player, HorizonKnob);
				scienceWorth = (float)AdvancedTuning.Get(player, ScienceWorthKnob);
				commerceWorth = CommerceWorth(player);
				freeing = (float)AdvancedTuning.Get(player, FreeingKnob);
				landWorth = LandWorth(player, empire.turn);
				cultureWorth = CultureWorth(player, gameData);
				FindGrowingBorders();
				war = WarPlanner.NeedsOf(empire);
				workersNeeded = WorkersWanted();
				workersWanted = workersNeeded - AtWork;
				gaps = FindGaps();
				CountSoldiers();
				armyCities = ArmyCities();
				shipsWanted = Conquest.ShipsWanted(player);
				boatsMissing = SeaExplorers.Missing(player);
			}

			private readonly float scienceWorth;

			// Land counts for the victory at the end; early on, soldiers and
			// settlers win more of it. (At 60 shields a tile for 200 one town in four had
			// a Temple by turn 200, for two in five. A player without the AI's bonuses did
			// better so, but with them it held .9% of the land less on turn 150, give or
			// take .4: 480 games of tools/ai-ladder.)
			private const int EarlyTurn = 100, LateTurn = 200;

			private static float LandWorth(Player player, int turn) {
				float early = (float)AdvancedTuning.Get(player, LandEarlyKnob), late = Math.Clamp((turn - EarlyTurn) / (float)(LateTurn - EarlyTurn), 0, 1);
				return (float)AdvancedTuning.Get(player, LandWorthKnob) * (early + (1 - early) * late);
			}

			private readonly float cultureWorth;

			// Early on culture pushes the borders out. Late in the game a third as many
			// Cathedrals and Colosseums did as well (from 108 positions on turn 200,
			// twice each: 154 of 216 games won instead of 149), unless a rival is about
			// to win by its culture.
			private static float CultureWorth(Player player, GameData gameData) {
				float usual = (float)AdvancedTuning.Get(player, gameData.turn < LateTurn ? CultureWorthKnob : CultureLateKnob);
				return CultureRace.Rival(player, gameData) == null ? usual : Math.Max(usual, (float)AdvancedTuning.Get(player, CultureRace.Knob));
			}

			// The settler or worker the city is to make.
			public (UnitPrototype, float)? Making(City city) {
				bool settler = settling.Contains(city), joiner = makingJoiners.ContainsKey(city);
				if (!settler && !joiner && !makingWorkers.Contains(city)) {
					return null;
				}
				if (gameData.unitPrototypes.Find(p => settler ? p.isSettler && p.actions.Contains(UnitAction.BuildCity) : p.isWorker) is not UnitPrototype unit) {
					return null;
				}
				return (unit, settler ? (float)AdvancedTuning.Get(player, SettlerWorthKnob) : joiner ? makingJoiners[city] : WorkerWorth);
			}

			////////////////////////////////////////////////////////////////
			// The empire's needs

			// The most productive cities, up to a share of what all of them
			// make, build the army; the rest build up the empire. Those near the
			// front come first, if the knob says so.
			private HashSet<City> ArmyCities() {
				bool peace = war.urgency == WarPlanner.Urgency.Peace;
				float share = peace ? .35f : (float)AdvancedTuning.Get(player, ArmyShieldsKnob), near = peace ? 0 : (float)AdvancedTuning.Get(player, NearBuildsKnob);
				float left = share * empire.cities.Sum(c => c.shields);
				HashSet<City> result = new();
				foreach (CityFacts c in empire.cities.OrderByDescending(c => near <= 0 ? c.shields : c.shields / (1 + near * Conquest.WalkToFront(player, c.city))).ThenBy(c => c.city.id.ToString())) {
					if (left <= 0) {
						break;
					}
					if (c.shields < (peace ? 4 : 2)) {
						continue;
					}
					left -= c.shields;
					result.Add(c.city);
				}
				return result;
			}

			// Whether the city is one of those.
			public bool BuildsArmy(City city) => armyCities.Contains(city);

			// The workers wanted: enough to improve within WorkerTurns the
			// tiles the citizens work, and will soon.
			private const float JobTurns = 9;
			private float WorkerTurns => (float)AdvancedTuning.Get(player, WorkerTurnsKnob);

			private int WorkersWanted() {
				if (WorkerPlanner.On(player)) {
					return Math.Clamp((int)Math.Ceiling(WorkerPlanner.TurnsOfWork(player) / WorkerTurns), LeastWorkers(), (int)Math.Ceiling(empire.cities.Count * 1.6f));
				}
				int jobs = 0;
				foreach (CityFacts c in empire.cities) {
					int soon = Math.Min(c.cap, c.size + 2);
					int improved = 0, tiles = 0;
					foreach (Tile t in c.city.GetWorkableTiles()) {
						if (t.cityAtTile != null || !t.IsLand()) {
							continue;
						}
						if (t.HasRoad() && t.overlays.terrainImprovementByLayer.ContainsKey(TerrainImprovement.Layer.ResourceDevelopment)) {
							++improved;
						}
						++tiles;
					}
					jobs += Math.Max(0, Math.Min(soon, tiles) - improved);
				}
				int cities = empire.cities.Count;
				int wanted = (int)Math.Ceiling(jobs * JobTurns / WorkerTurns);
				return Math.Clamp(wanted, LeastWorkers(), (int)Math.Ceiling(cities * 1.6f));
			}

			// The workers that come before more settlers: a settler's city adds
			// one tile at first, a worker improves one every dozen turns.
			private int LeastWorkers() {
				int cities = empire.cities.Count;
				float share = (float)AdvancedTuning.Get(player, EarlyWorkersKnob);
				return cities <= 1 ? 1 : (int)Math.Floor(cities * (cities < 6 ? share : cities < 12 ? share * 1.3f : share * 1.6f));
			}

			// Whether the city lies where an army may come for it, so that
			// only real defenders count.
			private bool Threatened(CityFacts c) => c.EnemyNear || empire.atWar && WarPlanner.Exposed(empire, c.city);

			private int GuardsOf(CityFacts c) => Threatened(c) ? c.RealGuards : c.Guards;

			private List<Garrisons.Gap> FindGaps() {
				Garrisons.Plan plan = Garrisons.Assign(player);
				if (Conquest.On(player)) {
					escortsWanted = war.escorts - plan.spare - player.units.Count(u => u.currentAI is WarCampaign.MemberAI && Empire.IsDefender(u.unitType));
				}
				return plan.gaps.ToList();
			}

			// What a unit from the city would be worth as a guard where one is
			// missing most, and where that is.
			private float GuardWorth(CityFacts c, UnitPrototype u, out Garrisons.Gap where) {
				where = null;
				float best = 0;
				foreach (Garrisons.Gap gap in gaps) {
					if (u.defense < gap.least || gap.tile.continent != c.city.location.continent) {
						continue;
					}
					// An attacker who stands in for the guard could go to war.
					float worth = Math.Max(gap.worth, attackersWanted > 0 ? gap.frees * war.worth * freeing : 0)
						* (float)Math.Pow(.975, gap.tile.DistanceTo(c.city.location) / (float)Math.Max(1, u.movement));
					if (worth > best) {
						(best, where) = (worth, gap);
					}
				}
				return best;
			}

			private void CountSoldiers() {
				// As many more as we can keep if so much of our trade may go into
				// their pay.
				(int total, int free, _) = empire.Support;
				double share = AdvancedTuning.Get(player, war.urgency >= WarPlanner.Urgency.Preparing ? WarArmyShareKnob : ArmyShareKnob);
				soldiersAffordable = free + (int)(empire.cities.Sum(c => c.commerce) * share / Math.Max(1, player.government?.unitCost ?? 1)) - total;
				freeUnits = free - total;
				// Attackers who stand in for guards aren't with the army.
				int posted = player.units.Count(u => Empire.IsAttacker(u.unitType) && Garrisons.HasPost(u));
				attackersWanted = Math.Max(0, war.attackers - empire.attackers + posted);
				siegeWanted = Math.Max(0, war.siege - empire.siege);
			}

			// What keeping one more unit costs over the horizon, in shields. The
			// last free places are wanted for others.
			private float KeepingCost() => player.government.unitCost * commerceWorth * horizon * Math.Clamp(1 - freeUnits / 6f, 0, 1);

			// How much of that a worker or a ship must be worth on top.
			private float PayForUnit() => (float)AdvancedTuning.Get(player, PayCareKnob) * KeepingCost();

			////////////////////////////////////////////////////////////////
			// All cities together

			public void Everything() {
				if (log.IsEnabled(Serilog.Events.LogEventLevel.Debug)) {
					log.Debug("{Player} builds for {Urgency}: {Attackers} attackers, {Siege} guns and {Escorts} escorts to come at {Worth} a shield, pay for {Affordable}; the army's towns: {Cities}",
						player, war.urgency, attackersWanted, siegeWanted, escortsWanted, war.worth, soldiersAffordable, string.Join(", ", empire.cities.Where(c => armyCities.Contains(c.city)).Select(c => $"{c.city.name} {c.shields}")));
				}
				Dictionary<CityFacts, List<IProducible>> options = new();
				foreach (CityFacts c in empire.cities) {
					if (!c.city.hurriedThisTurn && !c.city.IsInResistance) {
						options[c] = c.city.ListProductionOptions(gameData).ToList();
					}
				}
				AssignShip(options);
				guardFirst.UnionWith(options.Keys.Where(NeedsGuardFirst).Select(c => c.city));
				if (AtWork < LeastWorkers()) {
					AssignWorkers(options, LeastWorkers() - AtWork, true);
				}
				AssignSettlers(options);
				AssignWorkers(options, workersWanted);
				AssignJoiners(options);
				// The most productive cities choose first, so that the army is
				// theirs to build.
				foreach (CityFacts c in empire.cities.OrderByDescending(c => c.shields).ThenBy(c => c.city.id.ToString())) {
					if (!options.TryGetValue(c, out List<IProducible> list) || list.Count == 0) {
						continue;
					}
					List<(IProducible option, float score)> rated = Rate(c, list);
					(IProducible best, float score) = rated.MaxBy(r => r.score);
					if (score <= 0) {
						// On a war footing not even Wealth can be made. (The first
						// on the list was a settler, who joined the city again: some
						// two thousand of them in one game; seen with
						// tools/ai-ladder.) More soldiers then, as many as we can
						// keep; else what takes longest costs the least to keep. (But
						// no ship: a town on a lake built one there.)
						best = (soldiersAffordable > 0 && AdvancedTuning.Get(player, Conquest.FootingKnob) > 0
								? list.OfType<UnitPrototype>().Where(u => Empire.IsAttacker(u) && u.populationCost == 0).MaxBy(u => WarPlanner.AttackerWorth(empire, u)) : null)
							?? list.OfType<UnitPrototype>().Where(u => u.populationCost == 0 && !u.IsSeaUnit()).MaxBy(u => u.shieldCost) ?? best;
					}
					// (Our gold goes by what he is rated, all the same.)
					if (guardFirst.Contains(c.city) && CheapestGuard(list) is UnitPrototype guard) {
						(best, score) = (guard, FirstGuardRating);
					}
					if (best != c.city.itemBeingProduced) {
						// Don't dither: what is under way is kept unless
						// something is clearly better.
						float now = rated.Find(r => r.option == c.city.itemBeingProduced).score;
						if (c.city.itemBeingProduced == null || score > now * 1.1f || now <= 0) {
							c.city.ChangeProduction(best);
						}
					}
					scores[c.city] = rated.Find(r => r.option == c.city.itemBeingProduced).score;
					if (c.city.itemBeingProduced is not UnitPrototype { isWorker: true }) {
						makingJoiners.Remove(c.city);
					}
					Took(c, c.city.itemBeingProduced);
					onPlanned?.Invoke(c.city, string.Join(", ", rated.OrderByDescending(r => r.score).Take(4).Select(r => $"{r.option.name} {r.score:0.00}")));
				}
			}

			// The spaceship comes before all else: it wins the game.
			private void AssignShip(Dictionary<CityFacts, List<IProducible>> options) {
				foreach ((CityFacts c, IProducible item, int turns) in Spaceship.Assign(empire, options)) {
					if (item == c.city.itemBeingProduced || c.city.ChangeProduction(item)) {
						options.Remove(c);
						scores[c.city] = item is Building { IsSpaceshipPart: true } ? ShipScore : 0;
						Took(c, item);
						onPlanned?.Invoke(c.city, $"{item.name} for the ship, in {turns} turns");
					}
				}
			}

			private const float ShipScore = 99;

			// Counts what a city builds against what is still wanted.
			private void Took(CityFacts c, IProducible item) {
				if (item is Building { isSmallWonder: true } wonder) {
					begun.Add(wonder);
				}
				if (item is Building { culturePerTurn: > 0 }) {
					ClaimAround(c.city);
				}
				if (item is not UnitPrototype unit) {
					return;
				}
				boatsMissing -= unit.IsSeaUnit() && SeaExplorers.IsBoat(player, unit) ? 1 : 0;
				if (SeaRoutes.IsTransport(unit)) {
					--shipsWanted;
				}
				if (unit.startsGoldenAge) {
					++heralds;
				}
				if (Empire.IsSoldier(unit)) {
					--soldiersAffordable;
					--freeUnits;
					if (Empire.IsSiege(unit)) {
						--siegeWanted;
					} else if (Empire.IsAttacker(unit)) {
						--attackersWanted;
					} else {
						if (GuardWorth(c, unit, out Garrisons.Gap gap) > 0) {
							gaps.Remove(gap);
							makingGuards[c.city] = unit;
						} else {
							--escortsWanted;
						}
					}
				}
			}

			// How long until the city could spare the citizens for the unit:
			// it must keep at least one.
			internal static int TurnsToSpare(CityFacts c, int citizens) {
				int missing = citizens + 1 - c.size;
				if (missing <= 0) {
					return 0;
				}
				if (c.food <= 0) {
					return 200;
				}
				int box = c.city.FoodNeededToGrow();
				int need = box - c.city.foodStored + (missing - 1) * box;
				return (need + c.food - 1) / c.food;
			}

			private int TurnsToBuild(CityFacts c, IProducible item) {
				int left = player.ShieldCost(item) - c.city.shieldsStored;
				return left <= 0 ? 1 : (left + Math.Max(1, c.shields) - 1) / Math.Max(1, c.shields);
			}

			// The sites open for each city we have on the landmass.
			private float LandFor(int continent) {
				if (!sitesPerCity.TryGetValue(continent, out float land)) {
					int sites = empire.SitesOn(continent).Count(s => s.worth >= MinSiteWorth);
					sitesPerCity[continent] = land = Math.Max(0, sites - empire.idleSettlers) / (float)Math.Max(1, empire.cities.Count(c => c.city.location.continent == continent));
				}
				return land;
			}

			// The cities that can finish a settler soonest build one for each
			// site worth settling that none is on its way to.
			private void AssignSettlers(Dictionary<CityFacts, List<IProducible>> options) {
				int idle = empire.idleSettlers;
				// The sites open for each city we have, from which land is
				// plentiful.
				float landPlenty = (float)AdvancedTuning.Get(player, LandPlentyKnob);
				int maxSettlerTurns = AdvancedTuning.GetInt(player, SettlerTurnsKnob);
				foreach (var landmass in empire.cities.GroupBy(c => c.city.location.continent)) {
					List<Empire.Site> sites = empire.SitesOn(landmass.Key).Where(s => s.worth >= MinSiteWorth).OrderByDescending(s => s.worth).ToList();
					sitesPerCity[landmass.Key] = Math.Max(0, sites.Count - idle) / (float)landmass.Count();
					int overseas = 0;
					if (sites.Count == 0 && landmass.Any(c => c.city.location.NeighborsOcean())) {
						// Overseas, a couple at a time: they need ships.
						overseas = Math.Max(0, Math.Min(Islanders.CrewsAtATime(player), empire.SitesOverseas().Count(s => s.worth >= MinSiteWorth)) - empire.sailingSettlers);
					}
					int wanted = sites.Count + overseas - idle;
					if (wanted <= 0) {
						continue;
					}
					bool armyFirst = war.urgency != WarPlanner.Urgency.Peace && attackersWanted > 0 && landmass.Count() > 3 && sites.Count < landmass.Count() * landPlenty;
					List<(CityFacts city, int turns)> able = new();
					foreach (CityFacts c in landmass) {
						if (!options.TryGetValue(c, out List<IProducible> list) || list.Find(o => o is UnitPrototype { isSettler: true }) is not UnitPrototype settler) {
							continue;
						}
						if (overseas > 0 && !c.city.location.NeighborsOcean() || makingWorkers.Contains(c.city)) {
							continue;
						}
						// First things first.
						if (c.SoldiersNear > 0 && gaps.Exists(g => g.tile == c.city.location) || guardFirst.Contains(c.city)) {
							continue;
						}
						// The army's cities are left to it once land runs short.
						if (armyFirst && armyCities.Contains(c.city)) {
							continue;
						}
						int turns = Math.Max(TurnsToBuild(c, settler), TurnsToSpare(c, settler.populationCost));
						if (turns <= maxSettlerTurns) {
							able.Add((c, turns));
						}
					}
					List<Tile> goals = (sites.Count > 0 ? sites : empire.SitesOverseas().Where(s => s.worth >= MinSiteWorth)).Select(s => s.tile).ToList();
					// (That they came from the towns nearest to the sites, or from fewer
					// towns at once while the others made workers, as in the project
					// owner's own games, brought nothing.)
					foreach (CityFacts c in able.OrderBy(a => a.turns).ThenByDescending(a => a.city.food).ThenBy(a => a.city.city.id.ToString()).Select(a => a.city)
							.Where(c => Voyages.Reaches(player, c.city, goals)).Take(wanted)) {
						settling.Add(c.city);
					}
				}
			}

			// Whether the town makes a guard before anything else: the only one of an
			// empire without a soldier, if he is cheap and next to none of what is in
			// the box would be lost by it. (The Greeks walked into the empty capital
			// of the Dutch on turn 19; seen with tools/ai-ladder --like. That every
			// bare town did so while barbarians were about brought nothing.)
			private bool NeedsGuardFirst(CityFacts c) => empire.cities.Count == 1 && empire.PriceOfGuard <= CheapGuard && c.city.shieldsStored - empire.PriceOfGuard <= MostLost
				&& !player.units.Exists(u => u.CanDefendOnLand() && Empire.IsSoldier(u.unitType));

			// The shields a town may lose by making its guard or a scout first, and the
			// most he may cost.
			private const int MostLost = 3, CheapGuard = 20;
			private const float FirstGuardRating = 50;

			private UnitPrototype CheapestGuard(List<IProducible> options) => options.OfType<UnitPrototype>().Where(u => Empire.IsSoldier(u) && u.defense > 0 && u.populationCost == 0)
				.OrderBy(u => player.ShieldCost(u)).ThenByDescending(u => u.defense).FirstOrDefault();

			private const float MinSiteWorth = .3f;
			private const int MaxWorkerTurns = 15;

			// What a turn is worth, in shields, that a worker is ready sooner; and what
			// a shield is worth in a town that builds no army.
			private const float TurnWithoutWorker = 1, SpareShields = .5f;

			// Workers come from the cities that miss a citizen least: those
			// that can't grow, then those where he makes least or grows again soonest.
			// ("Humans create a 'Productive Core' and focus on tile improvement in those
			// cities first, using workers created in the periphery": the project owner,
			// 2026-12-30. The city that had one ready soonest used to make him, and that
			// was mostly one of the core.)
			private void AssignWorkers(Dictionary<CityFacts, List<IProducible>> options, int most, bool atOnce = false) {
				bool byLoss = AdvancedTuning.Get(player, MakersKnob) >= .5 && CitizenPlanner.On(player), exact = AdvancedTuning.Get(player, FillKnob) >= .5;
				int wanted = Math.Min(most, Math.Max(1, empire.cities.Count / 3)) - makingWorkers.Count;
				if (wanted <= 0) {
					return;
				}
				// (Leaving the army's cities out while attackers are missing cost us half a
				// town by turn 100, give or take .2, and brought nothing later: 480 games of
				// tools/ai-ladder.)
				List<(CityFacts city, float loss)> able = new();
				foreach (CityFacts c in empire.cities) {
					if (settling.Contains(c.city) && empire.cities.Count > 1 || makingWorkers.Contains(c.city) || guardFirst.Contains(c.city) || c.EnemyNear
							|| !options.TryGetValue(c, out List<IProducible> list) || list.Find(o => o is UnitPrototype { isWorker: true }) is not UnitPrototype worker) {
						continue;
					}
					int turns = Math.Max(TurnsToBuild(c, worker), TurnsToSpare(c, worker.populationCost));
					// (A far town has little else to do.)
					bool far = byLoss && c.kept < WorkerPlanner.Corrupt;
					if (turns > MaxWorkerTurns * (far ? 2 : 1)) {
						continue;
					}
					if (byLoss) {
						// (With what is in the box beyond his price, which would be lost.)
						int used = Math.Max(player.ShieldCost(worker), exact ? c.city.shieldsStored + c.shields : 0);
						able.Add((c, Joiners.LossOf(empire, c) + turns * TurnWithoutWorker * (far ? .5f : 1) + used * (armyCities?.Contains(c.city) == true ? 1 : SpareShields)));
						continue;
					}
					float regrow = !c.canGrow ? 0 : c.food <= 0 ? 40 : c.city.FoodNeededToGrow() / (float)c.food;
					able.Add((c, regrow + turns + (c.size < 3 ? 5 : 0)));
				}
				foreach ((CityFacts c, float _) in able.OrderBy(a => a.loss).ThenBy(a => a.city.city.id.ToString()).Take(wanted)) {
					makingWorkers.Add(c.city);
				}
			}

			// The workers not on the way to join a city, as many of our own as do
			// their work.
			private int AtWork => empire.workers - Joiners.Bound(player) - (int)Joiners.Shortfall(player);

			// Once no land is left to settle, the cities that lose the least with a
			// citizen make workers for the places in others where one brings the
			// most (see Joiners), those left out that spare workers will fill.
			private void AssignJoiners(Dictionary<CityFacts, List<IProducible>> options) {
				if (!Joiners.On(player)) {
					return;
				}
				int spare = Math.Max(0, AtWork - Joiners.Kept(player, workersNeeded));
				foreach (var landmass in empire.cities.GroupBy(c => c.city.location.continent)) {
					if (sitesPerCity.GetValueOrDefault(landmass.Key) > 0) {
						continue;
					}
					List<Joiners.Place> places = Joiners.PlacesOn(empire, landmass.Key).Skip(spare).ToList();
					if (places.Count == 0) {
						continue;
					}
					List<(CityFacts city, float loss)> able = new();
					foreach (CityFacts c in landmass) {
						if (settling.Contains(c.city) || makingWorkers.Contains(c.city) || c.EnemyNear || !options.TryGetValue(c, out List<IProducible> list)
								|| list.Find(o => o is UnitPrototype { isWorker: true }) is not UnitPrototype worker
								|| Math.Max(TurnsToBuild(c, worker), TurnsToSpare(c, worker.populationCost)) > MaxWorkerTurns) {
							continue;
						}
						able.Add((c, Joiners.LossOf(empire, c)));
					}
					int next = 0;
					foreach ((CityFacts c, float loss) in able.OrderBy(a => a.loss).ThenBy(a => a.city.city.id.ToString())) {
						// (No town gives a citizen while it is to get one.)
						if (places.Take(next + 1).Any(p => p.city == c)) {
							continue;
						}
						float gain = places[next].worth * (float)AdvancedTuning.Get(player, Joiners.Knob) - loss;
						if (gain <= 0) {
							break;
						}
						makingJoiners[c.city] = gain;
						if (++next >= places.Count) {
							break;
						}
					}
				}
			}

			////////////////////////////////////////////////////////////////
			// One city

			public List<(IProducible option, float score)> Rate(CityFacts c, List<IProducible> options) {
				Units units = new(this, c, options);
				List<(IProducible, float)> result = new(options.Count);
				foreach (IProducible option in options) {
					result.Add((option, Rate(c, option, units)));
				}
				if (settling.Contains(c.city) && options.Find(o => o is UnitPrototype { isSettler: true }) is UnitPrototype settler) {
					FillTheWait(c, settler, result);
				}
				return result;
			}

			private float Rate(CityFacts c, IProducible option, Units units) {
				(float worth, int wait) = option switch {
					UnitPrototype unit => Conquest.WorthForArmies(empire, c, unit) is float army ? (army, 0) : units.Worth(unit),
					Building building => (begun.Contains(building) ? 0 : Conquest.WorthForArmies(empire, c, building) ?? Worth(c, building), 0),
					// Wealth: a gold for every so many shields.
					_ => (player.ShieldCost(option) * commerceWorth / Math.Max(1, player.rules.ShieldCostPerGold), 0),
				};
				if (worth <= 0) {
					return option is Inflow ? InflowRating : 0;
				}
				// Shields beyond the cost are lost.
				int turns = Math.Max(wait, TurnsToBuild(c, option));
				float used = Math.Max(player.ShieldCost(option), c.city.shieldsStored + c.shields * Math.Max(1, turns));
				return option is Inflow ? InflowRating : worth / Math.Max(1, used) * (float)Math.Pow(.985, turns);
			}

			// Wealth comes before what is hardly of use.
			private const float InflowRating = .1f;

			// A settler that must wait for the city to grow leaves shields to
			// spare: something else is built with them first, if there is time for
			// both. (Whatever is in the box beyond the price of the other is lost,
			// and the settler begins with an empty one. A capital with 38 shields,
			// eight more than its first settler takes, made a Warrior of them, and
			// the settler came five turns late; every thirtieth shield of the first
			// eighty turns was lost that way. Seen with tools/ai-ladder.)
			private void FillTheWait(CityFacts c, UnitPrototype settler, List<(IProducible option, float score)> rated) {
				int stored = c.city.shieldsStored, cost = player.ShieldCost(settler);
				// The shields made by each turn until it can go.
				List<int> made = Foresees() ? new Settling(this, c, settler).ShieldsByTurn()
					: Enumerable.Range(0, TurnsToSpare(c, settler.populationCost) + 1).Select(t => t * c.shields).ToList();
				bool exact = AdvancedTuning.Get(player, FillKnob) >= .5;
				bool Fits(IProducible option) {
					int price = player.ShieldCost(option);
					if (!exact) {
						return price <= stored + made[^1] - cost + c.shields;
					}
					int turns = made.FindIndex(m => stored + m >= price);
					return turns >= 0 && made[^1] - made[Math.Max(turns, Math.Min(1, made.Count - 1))] + c.shields >= cost;
				}
				// The first few soldiers go before the first settler though he waits: they
				// find the others, and whoever knows more of them learns more. (With two
				// we had a town more on turn 120, of 20, and made a fifth more beakers: 256
				// games on the project owner's own maps, where they had met twice as many
				// civs by turn 60 as we had.)
				UnitPrototype scout = empire.turn < ScoutsUntil && empire.cities.Count == 1 && player.units.Count(u => Empire.IsSoldier(u.unitType)) < AdvancedTuning.GetInt(player, EarlyScoutsKnob)
					? CheapestGuard(rated.Select(r => r.option).ToList()) : null;
				if (scout != null && (player.ShieldCost(scout) > CheapGuard || stored - player.ShieldCost(scout) > MostLost)) {
					scout = null;
				}
				float best = 0;
				for (int i = 0; i < rated.Count; ++i) {
					(IProducible option, float score) = rated[i];
					if (option != settler && option.populationCost == 0 && (Fits(option) || option == scout) && score > best) {
						best = score;
					}
				}
				for (int i = 0; i < rated.Count; ++i) {
					(IProducible option, float score) = rated[i];
					if (option is Building { doublesCityGrowthRate: true } b && Foresees() && !c.Has(x => x.doublesCityGrowthRate) && new Settling(this, c, settler).WantsNow(b)) {
						rated[i] = (option, 60);
					} else if (option == settler) {
						rated[i] = (option, best >= FillerRating ? 4 : 50);
					} else if (option.populationCost == 0 && (Fits(option) || option == scout) && best >= FillerRating) {
						rated[i] = (option, score + 10);
					}
				}
			}

			private const float FillerRating = .5f;
			private const int ScoutsUntil = 40;

			private bool Foresees() => empire.turn <= LastForesight;
			// The turn after which land is too short for this to matter.
			internal const int LastForesight = 120;

			// Whether a granary would come before the city's next settler if we
			// could build it.
			internal bool WantsGranary(CityFacts c, UnitPrototype settler, Building granary) =>
				!c.Has(b => b.doublesCityGrowthRate) && c.canGrow && new Settling(this, c, settler).WantsNow(granary);

			// How a city would do that makes settlers from now on, played
			// through turn by turn: it grows, makes one whenever it has the
			// citizens and the shields, and has shields left over while it
			// waits for citizens. Food holds back most cities (a settler takes
			// two citizens, forty food), and a granary halves that.
			private sealed class Settling {
				private const int Turns = 60;
				// What a turn's delay costs: the number of our cities doubles
				// about every twenty-three turns while there is land.
				private const float Delay = .97f;

				private readonly CityFacts c;
				private readonly UnitPrototype settler;
				private readonly int cost, box, sites;
				private readonly float worth, spareShield;
				private readonly Dictionary<(int, bool), (int food, int shields)> yields = new();

				public Settling(Plan plan, CityFacts c, UnitPrototype settler) {
					this.c = c;
					this.settler = settler;
					cost = Math.Max(1, plan.player.ShieldCost(settler));
					box = Math.Max(1, c.city.FoodNeededToGrow());
					float land = plan.LandFor(c.city.location.continent);
					// Early on much of the land is still to be found.
					sites = Math.Max(plan.empire.turn < 60 ? 4 : 0, (int)Math.Ceiling(land));
					worth = (float)AdvancedTuning.Get(plan.player, SettlerWorthKnob);
					spareShield = (float)AdvancedTuning.Get(plan.player, SpareShieldKnob);
					granaryCost = b => Math.Max(1, plan.player.ShieldCost(b));
				}

				private readonly Func<Building, int> granaryCost;

				private (int food, int shields) Yield(int size, bool granary) {
					if (!yields.TryGetValue((size, granary), out var made)) {
						yields[(size, granary)] = made = c.Model.Settling(size, Math.Max(1, settler.populationCost) * box * (granary ? .5f : 1), cost);
					}
					return made;
				}

				private void Grow(ref int size, ref int food, bool granary, int more) {
					food = Math.Max(0, food + more);
					if (food >= box) {
						if (size < c.cap) {
							++size;
							food = granary ? box / 2 : 0;
						} else {
							food = box;
						}
					}
				}

				// The shields it will have made by each turn until it can spare
				// the citizens for a settler.
				public List<int> ShieldsByTurn() {
					int size = c.size, food = c.city.foodStored;
					bool granary = c.city.HasGranary();
					List<int> made = [0];
					while (made.Count <= Turns && size <= settler.populationCost) {
						(int f, int s) = Yield(size, granary);
						made.Add(made[^1] + s);
						Grow(ref size, ref food, granary, f);
					}
					return made;
				}

				// Whether its granary should come before the next settler.
				public bool WantsNow(Building granary) {
					int price = granaryCost(granary);
					float now = Worth(price, 0);
					return sites > 1 && now > Worth(price, -1) * 1.02f && now >= Worth(price, 1);
				}

				// What it makes in the coming turns, with a granary after so
				// many settlers, or none.
				private float Worth(int price, int granaryAfter) {
					int size = c.size, food = c.city.foodStored, shields = c.city.shieldsStored, made = 0;
					bool granary = false;
					float total = 0, now = 1;
					for (int t = 0; t < Turns; ++t) {
						now *= Delay;
						(int f, int s) = Yield(size, granary);
						shields += s;
						Grow(ref size, ref food, granary, f);
						if (!granary && granaryAfter >= 0 && made >= granaryAfter) {
							if (shields >= price) {
								granary = true;
								shields = 0;
							}
						} else if (made < sites && size > settler.populationCost && shields >= cost) {
							size -= settler.populationCost;
							shields = 0;
							++made;
							total += worth * now;
						} else if (shields > cost) {
							total += (shields - cost) * spareShield * now;
							shields = cost;
						}
					}
					return total;
				}
			}

			private const float WorkerWorth = 130;

			// What one more citizen at work, or no longer idle, is worth a
			// turn.
			private float CitizenWorth(CityFacts c) => .3f + 1.9f * c.kept;

			// How many more citizens the city will soon have.
			private int GrowthSoon(CityFacts c) => !c.canGrow || c.food <= 0 || settling.Contains(c.city) ? 0
				: Math.Clamp((int)Math.Ceiling(15f * c.food / c.city.FoodNeededToGrow()), 0, Math.Max(0, c.cap - c.size));

			// How many more content citizens the city could use soon.
			private float ContentWanted(CityFacts c) {
				(int slack, int entertainers) = c.Order;
				return Math.Max(0, 2 * entertainers + GrowthSoon(c) - Math.Max(slack, -entertainers));
			}

			// What so many more content citizens would bring a turn: the city
			// put to work with them and without, as it is and as it soon will
			// be.
			internal float ContentWorth(CityFacts c, float faces) {
				if (!CitizenPlanner.On(player)) {
					return Math.Min(faces, ContentWanted(c)) * CitizenWorth(c) * .75f;
				}
				int more = faces < 0 ? (int)Math.Floor(faces) : (int)Math.Floor(faces + .5f);
				if (more == 0) {
					return 0;
				}
				int soon = GrowthSoon(c);
				float now = c.Model.WorthOfFaces(more, 0);
				return soon == 0 ? now : (now + c.Model.WorthOfFaces(more, soon)) / 2;
			}

			public float WorthOf(CityFacts c, Building b) => Worth(c, b);

			private float Upkeep(Building b) => b.maintenanceCost * commerceWorth;

			// What the building brings the city over the horizon, in shields.
			private float Worth(CityFacts c, Building b) {
				if (b.isCenterOfEmpire || b.IsGreatWonder() || b.IsSpaceshipPart) {
					return WonderWorth(c, b);
				}
				// (Every civ may build its ship from then on: see Spaceship.)
				if (b.buildSpaceshipParts && Spaceship.On(player, gameData)) {
					return 0;
				}
				// (Not for its culture alone in another city than the best for it.)
				if (b.isForbiddenPalace && SecondCentre.On(player) && SecondCentreGain(c, b) <= 0) {
					return 0;
				}
				float gain = 0;
				CommerceBreakdown commerce = c.city.CurrentCommerceYieldRaw(respectCivilDisorder: false);
				float science = (player.scienceRate / 10f + .55f) / 2, taxes = (player.taxRate / 10f + .35f) / 2;

				if (b.increasesResearch || b.doublesResearch) {
					gain += (b.doublesResearch ? 1 : .5f) * c.commerce * science * commerceWorth * scienceWorth;
				}
				if (b.increasesTax) {
					gain += .5f * c.commerce * taxes * commerceWorth;
				}
				if (b.goldPerTurn > 0 || b.goldPerWorkedCoastTile > 0 || b.doublesBuildingGold) {
					List<CityBuilding> have = c.city.EffectiveBuildings();
					gain += (c.city.BuildingGold(new(have) { new CityBuilding { building = b } }) - c.city.BuildingGold(have)) * commerceWorth;
				}
				float faces = b.contentFacesInCity - b.unhappyFacesInCity;
				if (b.increasesLuxuryTrade) {
					int luxuries = City.CountedLuxuries(c.city.GetLuxuries(gameData).Count);
					faces += (luxuries / 2) * ((luxuries + 1) / 2) + (luxuries + 1) / 2 - luxuries;
				}
				if (b.increasesLuxury) {
					faces += .5f * c.commerce * player.luxuryRate / 10f;
				}
				if (faces != 0) {
					gain += ContentWorth(c, faces);
				}
				if (b.productionBonusPercent > 0) {
					List<CityBuilding> have = c.city.EffectiveBuildings();
					int before = City.ProductionBonusPercent(have);
					int after = City.ProductionBonusPercent(new(have) { new CityBuilding { building = b } });
					gain += c.shields * 100f / (100 + before) * (after - before) / 100f;
				}
				if (b.reducesCorruption && !c.city.capital) {
					gain += CorruptionSaved(c);
				}
				if (b.isForbiddenPalace) {
					gain += SecondCentre.On(player) ? SecondCentreGain(c, b) : ForbiddenPalaceGain(c);
				}
				if (b.doublesCityGrowthRate && !c.Has(x => x.doublesCityGrowthRate)) {
					gain += GranaryGain(c);
				}
				if (b.allowsCitySize2 || b.allowsCitySize3) {
					gain += RoomToGrowGain(c, b);
				}
				if (b.HasFlag(C7GameData.Save.SaveBuilding.Flag.IncreasesFoodInWater)) {
					gain += HarborGain(c);
				}
				if (b.HasFlag(C7GameData.Save.SaveBuilding.Flag.IncreasesShieldsInWater)) {
					gain += WaterWorked(c) * c.kept;
				}
				if (b.HasFlag(C7GameData.Save.SaveBuilding.Flag.IncreasesTradeInWater)) {
					gain += WaterWorked(c) * c.kept * commerceWorth;
				}
				if (b.providesVeteranGroundUnits && !c.Has(x => x.providesVeteranGroundUnits)) {
					gain += BarracksGain(c);
				}
				if (b.providesWalls) {
					gain += c.size > player.rules.MaximumLevel1CitySize ? 0 : Garrisons.WallsWorth(c) / horizon;
				}
				if (b.culturePerTurn > 0) {
					gain += CultureGain(c, b);
				}
				if (b.isSmallWonder && !b.isForbiddenPalace) {
					gain += SmallWonderGain(c, b);
				}
				if (b.pollution > 0) {
					gain -= .3f * b.pollution;
				}
				if (gain <= 0) {
					return 0;
				}
				return (gain - Upkeep(b)) * horizon;
			}

			// What less corruption and waste would bring: a building against
			// them in the city.
			private float CorruptionSaved(CityFacts c) {
				int have = c.Count(x => x.reducesCorruption);
				int optimal = player.GetAdjustedOptimalCityNumber(gameData);
				float with = (c.city.CalculateDistanceCorruption(gameData, have + 1)
					+ c.city.CalculateRankCorruption(optimal, gameData.map.optimalNumberOfCities, have + 1)) * gameData.rules.CorruptionRate;
				with = Math.Clamp(with, 0, Math.Max(0, (8 - have) / 10f));
				float saved = Math.Max(0, c.city.corruption - with);
				// The city will grow into it.
				float size = Math.Max(c.size, Math.Min(c.cap, c.size + 2)) / (float)Math.Max(1, c.size);
				return saved * (c.shields + c.waste + (c.commerce + c.corrupted) * commerceWorth) * Math.Min(1.5f, size);
			}

			// The Forbidden Palace is for the best city for it alone (see
			// SecondCentre).
			private (CityFacts city, float gain)? centre;
			private bool centreChosen;

			private float SecondCentreGain(CityFacts c, Building b) {
				if (!centreChosen) {
					(centreChosen, centre) = (true, SecondCentre.Best(empire, b, commerceWorth));
				}
				return centre?.city == c ? centre.Value.gain * (float)AdvancedTuning.Get(player, SecondCentre.Knob) : 0;
			}

			// A second centre: every city nearer to it than to the Palace
			// loses less, and the empire bears more cities.
			private float ForbiddenPalaceGain(CityFacts c) {
				List<City> centres = player.citiesWithCorruptionWonders;
				if (centres.Count == 0 || centres.Contains(c.city)) {
					return 0;
				}
				float max = (c.city.location.map.numTilesWide + c.city.location.map.numTilesTall) / 4;
				float gain = 0;
				foreach (CityFacts other in empire.cities) {
					int now = centres.Min(x => x.location.RankDistanceTo(other.city.location));
					int then = c.city.location.RankDistanceTo(other.city.location);
					float saved = .08f + Math.Max(0, now - then) / max * gameData.rules.CorruptionRate;
					gain += Math.Min(saved, other.city.corruption) * (other.shields + other.waste + (other.commerce + other.corrupted) * commerceWorth);
				}
				// The city itself keeps all but a tenth or two.
				return gain;
			}

			// A granary halves the food each new citizen takes.
			private float GranaryGain(CityFacts c) {
				if (!c.canGrow || c.food <= 0) {
					return 0;
				}
				float food = Math.Max(c.food, c.FoodPotential * .75f);
				if (settling.Contains(c.city) || makingWorkers.Contains(c.city)) {
					// All of it feeds settlers and workers for as long as there
					// is land.
					int sites = empire.SitesOn(c.city.location.continent).Count(s => s.worth >= MinSiteWorth);
					return food * Math.Clamp(sites / 6f, .4f, 2);
				}
				int room = Math.Min(c.cap, 12) - c.size;
				if (room <= 0) {
					return 0;
				}
				// The citizens come in half the time.
				float turnsEach = c.city.FoodNeededToGrow() / food;
				float citizenTurns = room * (room + 1) / 2f * turnsEach / 2;
				return Math.Min(citizenTurns, room * horizon / 2) * CitizenWorth(c) / horizon;
			}

			// An aqueduct or hospital: the citizens the city could then feed.
			private float RoomToGrowGain(CityFacts c, Building b) {
				Rules rules = player.rules;
				int limit = b.allowsCitySize2 ? rules.GrowthLimitWithoutAqueduct : rules.GrowthLimitWithoutHospital;
				if (c.cap != limit || c.size < limit - 1) {
					return 0;
				}
				int more = b.allowsCitySize2 ? rules.GrowthLimitWithoutHospital - limit : 8;
				float food = Math.Max(1, c.FoodPotential);
				float perCitizen = (b.allowsCitySize2 ? rules.FoodNeededToGrowForLevel2Cities : rules.FoodNeededToGrowForLevel3Cities) / food;
				// The average over the horizon of citizens born one by one.
				float average = Math.Min(more, horizon / perCitizen) / 2;
				if (horizon > perCitizen * more) {
					average = more - more * more * perCitizen / 2 / horizon;
				}
				(int slack, int _) = c.Order;
				float happy = slack > 2 ? 1 : .7f;
				return average * (CitizenWorth(c) + .3f) * happy + UnitsPaidFor(b) * (float)AdvancedTuning.Get(player, CityUnitsKnob) * Math.Max(0, 1 - perCitizen / horizon);
			}

			// The gold a turn saved, in shields, once the building has made a
			// city of a town, or a metropolis of a city: it pays for more units
			// or, under some governments, for fewer.
			private float UnitsPaidFor(Building b) {
				Government g = player.government;
				int more = b.allowsCitySize2 ? g.freeUnitsPerCity - g.freeUnitsPerTown : g.freeUnitsPerMetropolis - g.freeUnitsPerCity;
				return g.allUnitsFree ? 0 : more * g.unitCost * commerceWorth * Math.Clamp(1 - freeUnits / 6f, 0, 1);
			}

			private static int WaterWorked(CityFacts c) => c.city.residents.Count(r => r.tileWorked != null && r.tileWorked != Tile.NONE && r.tileWorked.IsWater());

			// A harbour: a food on each water tile worked, or that would be.
			private float HarborGain(CityFacts c) {
				int worked = WaterWorked(c);
				int unworked = c.city.GetWorkableTiles().Count(t => t.IsWater() && t.personWorkingTile == null);
				int soon = Math.Min(unworked, Math.Max(0, Math.Min(c.cap, c.size + 3) - c.size) + c.Order.entertainers);
				float food = worked + soon * .5f;
				float gain = food * (c.canGrow ? 1 : .4f);
				// It joins cities overseas to the capital's trade.
				if (empire.cities.Exists(o => o.city.location.continent != c.city.location.continent) && !c.Has(x => x.allowsWaterTrade)) {
					bool first = !empire.cities.Exists(o => o != c && o.city.location.continent == c.city.location.continent && o.Has(x => x.allowsWaterTrade));
					gain += first ? 4 : 0;
				}
				return gain;
			}

			// Veterans win about a third more of their fights: for a city that
			// builds the army.
			private float BarracksGain(CityFacts c) {
				if (!armyCities.Contains(c.city) || (attackersWanted <= 0 && !empire.atWar)) {
					return 0;
				}
				// Worth as much as the army they make better, for the share of
				// the time the city works on it.
				float army = (float)AdvancedTuning.Get(player, BarracksKnob) * war.worth;
				return c.shields * .3f * (war.urgency >= WarPlanner.Urgency.Preparing ? Math.Max(1, army) : .5f);
			}

			// Culture keeps cities from going over to a neighbour with more of
			// it, soldiers and all (see CultureFlip: the chance goes by the
			// two civs' totals), and pushes the borders out. (Worth a third as much it
			// took a tech from us by turn 200, give or take .4, and brought no town more:
			// 480 games of tools/ai-ladder.)
			private float CultureGain(CityFacts c, Building b) {
				return b.culturePerTurn * cultureWorth + (landCounts ? LandGain(c, b) : 0);
			}

			// The land the borders would grow over sooner than without the
			// building. It counts for Domination as much as a conquered
			// city's, and comes cheaper: nearly all our cities would hold no
			// more than the nine tiles they were founded or taken with
			// (measured with tools/ai-ladder), and a Temple gives twelve more.
			private float LandGain(CityFacts c, Building b) {
				int level = c.city.GetBorderExpansionLevel();
				if (landWorth <= 0 || level > MostBorders) {
					return 0;
				}
				int perTurn = c.city.GetCulturePerTurn();
				float missing = Math.Max(0, (float)Math.Pow(player.rules.BorderFactor, level) - c.city.GetCulture());
				// The share of the horizon that they are wider for.
				float Wider(int culture) => culture <= 0 ? 0 : Math.Max(0, 1 - missing / culture / horizon);
				float sooner = Wider(perTurn + b.culturePerTurn) - Wider(perTurn);
				return sooner <= 0 ? 0 : LandToGain(c.city).Count(t => !claims.TryGetValue(t, out City by) || by == c.city) * landWorth * sooner / horizon;
			}

			// The borders that culture is made for: the next growth would take
			// a thousand points.
			private const int MostBorders = 2;

			// The tiles that a city of ours will soon have within its borders,
			// by what it has or builds.
			private readonly Dictionary<Tile, City> claims = new(ReferenceEqualityComparer.Instance);
			private readonly Dictionary<City, List<Tile>> toGain = new();

			private void FindGrowingBorders() {
				if (landWorth <= 0) {
					return;
				}
				foreach (CityFacts c in empire.cities.Where(c => c.city.GetCulturePerTurn() > 0)) {
					ClaimAround(c.city);
				}
				foreach (CityFacts c in empire.cities.Where(c => c.city.itemBeingProduced is Building { culturePerTurn: > 0 })) {
					ClaimAround(c.city);
				}
			}

			private void ClaimAround(City city) {
				if (landWorth > 0 && city.GetBorderExpansionLevel() <= MostBorders) {
					foreach (Tile t in LandToGain(city)) {
						claims.TryAdd(t, city);
					}
				}
			}

			// What the city's borders would grow over next: tiles that are no
			// one's, or that a rival's city holds from further off (Law III of
			// GameData.ResolveTileOwnershipConflict).
			private List<Tile> LandToGain(City city) {
				if (!toGain.TryGetValue(city, out List<Tile> tiles)) {
					tiles = city.location.GetTilesWithinRankDistance(city.GetBorderExpansionLevel() + 1).Where(t => t != Tile.NONE && t.IsCountedForDomination()
						&& t.OwningPlayer() != player && (t.owningCity == null || t.owningCity.location.RankDistanceTo(t) > city.location.RankDistanceTo(t))).ToList();
					toGain[city] = tiles;
				}
				return tiles;
			}

			private float SmallWonderGain(CityFacts c, Building b) {
				if (b.treasuryEarnsInterest) {
					return Math.Min(player.gold * player.rules.TreasuryInterestRate, player.rules.MaxInterest) * commerceWorth;
				}
				if (b.increasesLeaderChance || b.allowsBuildArmy || b.allowsLargerArmies || b.allowsEnemyTerritoryHealing) {
					return empire.atWar && c.shields >= 15 ? 2 : 0;
				}
				return 0;
			}

			// Great wonders are for a productive city with nothing better to
			// do (see WonderPlanner).
			private float WonderWorth(CityFacts c, Building b) {
				return 0;
			}

			////////////////////////////////////////////////////////////////
			// Units

			// The units one city could build: the best of each kind.
			private sealed class Units {
				private readonly Plan plan;
				private readonly CityFacts c;
				private readonly UnitPrototype defender, attacker, siege, police, transport;

				public Units(Plan plan, CityFacts c, List<IProducible> options) {
					this.plan = plan;
					this.c = c;
					Player player = plan.player;
					foreach (IProducible option in options) {
						if (option is UnitPrototype ship && SeaRoutes.IsTransport(ship) && (transport == null || Conquest.Carries(ship) > Conquest.Carries(transport))) {
							transport = ship;
						}
						if (option is not UnitPrototype u || !Empire.IsSoldier(u) || u.populationCost > 0) {
							continue;
						}
						if (Empire.IsSiege(u)) {
							if (siege == null || u.bombard * 1f / u.shieldCost > siege.bombard * 1f / siege.shieldCost || (u.bombard > siege.bombard && u.shieldCost <= siege.shieldCost * 1.5f)) {
								siege = u;
							}
							continue;
						}
						if (Empire.IsDefender(u) && (defender == null || u.defense > defender.defense || (u.defense == defender.defense && u.shieldCost < defender.shieldCost))) {
							defender = u;
						}
						// Whoever keeps order guards the city too: not Cavalry
						// where Infantry costs about the same. (Attackers would be
						// called to the army, and the city would build another.)
						if (u.attack > 0 && Empire.IsDefender(u) && (police == null || PriceOfOrder(u) < PriceOfOrder(police))) {
							police = u;
						}
						if (Empire.IsAttacker(u) && (attacker == null || WarPlanner.AttackerWorth(plan.empire, u) > WarPlanner.AttackerWorth(plan.empire, attacker))) {
							attacker = u;
						}
					}
				}

				private static float PriceOfOrder(UnitPrototype u) => u.shieldCost / (1 + .1f * u.defense);

				// What the unit is worth, and the turns until the city could
				// spare its citizens.
				public (float worth, int wait) Worth(UnitPrototype u) {
					Player player = plan.player;
					Empire empire = plan.empire;
					// (On a lake a ship gets nowhere.)
					if (u.IsSeaUnit() && !c.city.location.NeighborsOcean()) {
						return (0, 0);
					}
					if (u.isSettler) {
						if (!plan.settling.Contains(c.city)) {
							return (0, 0);
						}
						return ((float)AdvancedTuning.Get(player, SettlerWorthKnob), TurnsToSpare(c, u.populationCost));
					}
					if (u.isWorker) {
						return plan.makingWorkers.Contains(c.city) ? (WorkerWorth - plan.PayForUnit(), TurnsToSpare(c, u.populationCost))
							: plan.makingJoiners.TryGetValue(c.city, out float joins) ? (joins, TurnsToSpare(c, u.populationCost)) : (0, 0);
					}
					float boat = u.IsSeaUnit() && plan.boatsMissing > 0 ? SeaExplorers.WorthOf(player, c.city, u) : 0;
					if (SeaRoutes.IsTransport(u)) {
						return (Math.Max(boat, u == transport ? WarPlanner.TransportWorth(empire, c.city, u, plan.shipsWanted > 0) : 0) - plan.PayForUnit(), 0);
					}
					float worth = Math.Max(boat - plan.PayForUnit(), Conquest.HeraldWorth(empire, c, u, plan.heralds));
					if (!Empire.IsSoldier(u)) {
						return (worth, 0);
					}
					// The cheapest unit will do for a guard where only bandits come.
					if (u == defender || u == police) {
						worth = Math.Max(worth, plan.GuardWorth(c, u, out _));
					}
					// Soldiers keep order, up to the government's limit.
					bool free = plan.soldiersAffordable > 0;
					int limit = player.government.militaryPoliceLimit;
					if (u == police && u.attack > 0 && c.Police < limit && free) {
						worth = Math.Max(worth, plan.ContentWorth(c, 1) * plan.horizon - plan.KeepingCost());
					}
					// The first soldiers find the land and its huts.
					if (u == police && empire.turn < 50 && empire.cities.Count < 4 && Explorers(player) + plan.GuardsOf(c) < 3 + empire.cities.Count) {
						worth = Math.Max(worth, 60);
					}
					float army = 0;
					// The other cities help where they have nothing much better
					// to build.
					float part = plan.armyCities.Contains(c.city) ? 1 : (float)AdvancedTuning.Get(player, SoftArmyKnob);
					if (free && part > 0) {
						// Whichever the army is shorter of comes first.
						if (u == attacker && plan.attackersWanted > 0) {
							army = plan.war.worth * (.75f + .5f * plan.attackersWanted / Math.Max(1, plan.war.attackers));
						} else if (u == siege && plan.siegeWanted > 0) {
							army = plan.war.worth * (.75f + .5f * plan.siegeWanted / Math.Max(1, plan.war.siege));
						} else if (u == defender && u.defense > 1 && plan.escortsWanted > 0) {
							army = plan.war.worth * (.75f + .5f * plan.escortsWanted / Math.Max(1, plan.war.escorts));
						}
					}
					if (army > 0) {
						worth = Math.Max(worth, army * part * player.ShieldCost(u));
					}
					return (worth, 0);
				}

				private static int Explorers(Player player) => player.units.Count(x => x.currentAI is ExplorerAI);
			}
		}
	}
}
