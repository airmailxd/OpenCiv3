using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using C7Engine;
using C7Engine.AI;
using C7Engine.AI.Advanced;
using C7Engine.AI.UnitAI;
using C7Engine.Pathing;
using C7GameData;
using C7GameData.AIData;
using C7GameData.Save;
using EngineTests.Utils;
using Xunit;
using static C7GameData.PlayerRelationship;

namespace EngineTests.AI;

// What the Advanced AI plans for itself: its cities' citizens and builds, its
// guards and settlers, its wars and its deals (see C7Engine/AI/Advanced).
public sealed class AdvancedPlannersTest : IClassFixture<SaveGameFixture>, IDisposable {
	private readonly SaveGameFixture fixture;
	private readonly C7GameData.GameData gameData;
	private readonly Player us;
	private readonly Player them;
	private readonly Player third;

	public AdvancedPlannersTest(SaveGameFixture fixture) {
		this.fixture = fixture;
		gameData = fixture.saveGame.ToGameData(fixture.behaviors);
		EngineStorage.InitializeGameDataForTests(gameData);
		EngineStorage.animationsEnabled = false;
		Player[] civs = gameData.players.Where(p => !p.isHuman && !p.IsIndependent).ToArray();
		(us, them, third) = (civs[0], civs[1], civs[2]);
		us.aiType = AiType.Advanced;
		// The cases' shields and turns are reckoned with the trials' share of
		// the level's bonuses; the rules are the same with all of them.
		AiBonuses.AdvancedShare = AiBonuses.LadderShare;
		SwitchOn();
		us.EnsureRelationshipExists(them);
		us.EnsureRelationshipExists(third);
		them.EnsureRelationshipExists(third);
	}

	public void Dispose() {
		AiBonuses.AdvancedShare = null;
		AdvancedTuning.Override("");
		while (EngineStorage.TryDequeueNextMessageToUI(out _)) { }
	}

	private void SwitchOn() => SwitchOn(us);

	private static void SwitchOn(Player player) {
		foreach (string behaviour in AdvancedTuning.BehavioursOn(player)) {
			AiExperiments.Enable(player, behaviour);
		}
	}

	// The game saved and loaded again, and our civ in it.
	private (C7GameData.GameData gameData, Player us) Reload() {
		C7GameData.GameData loaded = SaveGame.FromJSON(SaveGame.FromGameData(gameData).ToCompactJSON()).ToGameData(fixture.behaviors);
		EngineStorage.InitializeGameDataForTests(loaded);
		Player player = loaded.players.Single(p => p.id == us.id);
		SwitchOn(player);
		return (loaded, player);
	}

	private static string PlansOf(Player player) => JsonSerializer.Serialize(Conquest.Save(player), new JsonSerializerOptions { IncludeFields = true, Converters = { new IDJsonConverter() } });

	private UnitPrototype Unit(string name) => gameData.unitPrototypes.First(p => p.name == name);
	private Building Building(string name) => gameData.Buildings.First(b => b.name == name);

	private static bool IsOpenLand(Tile t) => t != Tile.NONE && t.IsLand() && !t.HasCity() && t.unitsOnTile.Count == 0 && !t.hasBarbarianCamp
		&& !t.IsImpassable() && t.OwningPlayer() == null;

	// Grassland and plains with room around for a city and more.
	private Tile Site(Func<Tile, bool> where = null) => gameData.map.tiles.First(t => IsOpenLand(t) && t.IsAllowCities()
		&& t.overlayTerrainType.Key is "grassland" or "plains" && t.GetTilesWithinRankDistance(3).All(IsOpenLand) && (where == null || where(t)));

	private City Found(Player owner, Tile site, int size = 1) {
		CityInteractions.BuildCity(site, owner, owner.civilization.name + owner.cities.Count);
		City city = site.cityAtTile;
		while (city.residents.Count < size) {
			city.residents.Add(new CityResident { citizenType = city.residents[0].citizenType, nationality = owner.civilization, city = city });
		}
		CityInteractions.ReassignAllCitizens(gameData, city);
		return city;
	}

	////////////////////////////////////////////////////////////////////////
	// Which game types

	// The League's fast game types, Rising Tide and Kings & Nomads keep the
	// older behaviours: the planners are made for Civ3's own game, at its own
	// pace.
	[Fact]
	public void ThePlannersLeaveOtherKindsOfGameAlone() {
		Assert.Contains(Conquest.Switch, AdvancedTuning.BehavioursOn(us));
		Assert.Contains(BuildPlanner.Switch, AdvancedTuning.BehavioursOn(us));
		int all = AdvancedTuning.BehavioursOn(us).Count();
		us.rules.RisingTide = true;
		Assert.Equal(all - 9, AdvancedTuning.BehavioursOn(us).Count());
		us.rules.RisingTide = false;
		us.rules.SettlersOnlyInConqueredCities = us.rules.FallenCitiesGoIndependent = true;  // Kings & Nomads
		Assert.Equal(all - 9, AdvancedTuning.BehavioursOn(us).Count());
		us.rules.SettlersOnlyInConqueredCities = us.rules.FallenCitiesGoIndependent = false;
		Assert.Equal(all, AdvancedTuning.BehavioursOn(us).Count());
		us.rules.AcceleratedProduction = true;
		Assert.DoesNotContain(Conquest.Switch, AdvancedTuning.BehavioursOn(us));
		Assert.DoesNotContain(BuildPlanner.Switch, AdvancedTuning.BehavioursOn(us));
		// The others stay on.
		Assert.Equal(all - 9, AdvancedTuning.BehavioursOn(us).Count());
	}

	////////////////////////////////////////////////////////////////////////
	// Citizens

	// A city just taken may have fewer citizens at work than a plan made
	// before takes away from it: this once ended a game.
	[Fact]
	public void ACityMayHaveFewerCitizensThanThePlanTakes() {
		City city = Found(us, Site(), 2);
		CityModel model = new(gameData, city);
		Assert.Equal(0, model.Best(us.luxuryRate, us.scienceRate, -5).labourers);
		Assert.True(float.IsFinite(model.WorthOfFaces(1, -5)));
	}

	[Fact]
	public void ACityThatMakesSettlersIsPutToWorkForFoodAndShields() {
		City city = Found(us, Site(t => t.GetTilesWithinRankDistance(1).Any(n => n.overlayTerrainType.Key == "plains")
			&& t.GetTilesWithinRankDistance(1).Any(n => n.overlayTerrainType.Key == "grassland")), 3);
		CityModel model = new(gameData, city);
		// The settler needs forty food and thirty shields: neither is left out
		// for the other.
		(int food, int shields) = model.Settling(3, 40, 30);
		Assert.True(food > 0 && shields > 0, $"{food} food, {shields} shields");
		// Where only shields count it would go hungry for them.
		Assert.True(model.Settling(3, 40_000, 1).shields > shields);
	}

	// Eight shields more than its settler takes and two turns until it can go:
	// a Warrior would take them all and leave the settler to begin anew. One
	// with ten turns to wait has time for both.
	[Theory]
	[InlineData("FillExactly=0", 38, 2, "Warrior")]
	[InlineData("FillExactly=1", 38, 2, "Settler")]
	[InlineData("FillExactly=1", 0, 20, "Warrior")]
	public void AWarriorComesBeforeASettlerOnlyIfThereIsTimeForBoth(string tuning, int stored, int turns, string expected) {
		City city = Found(us, Site(t => t.GetTilesWithinRankDistance(8).Count(IsOpenLand) > 120), 2);
		foreach (Tile t in city.location.GetTilesWithinRankDistance(8).Where(t => t != Tile.NONE)) {
			us.tileKnowledge.AddTilesToKnown(t);
		}
		Station(city.location, "Spearman", 1);
		Station(city.location, "Worker", 2);
		CitizenPlanner.Place(gameData, city);
		city.SetItemBeingProduced(Unit("Settler"));
		city.SetStoredShields(stored);
		int food = Math.Max(1, city.FoodGrowthPerTurn());
		city.foodStored = Math.Max(0, city.FoodNeededToGrow() - turns * food);
		AdvancedTuning.Override(tuning);
		string rated = "";
		Action<City, string> before = BuildPlanner.onPlanned;
		BuildPlanner.onPlanned = (c, text) => rated = c == city ? text : rated;
		try {
			BuildPlanner.PlayTurn(us);
		} finally {
			BuildPlanner.onPlanned = before;
		}
		Assert.True(city.itemBeingProduced.name == expected, $"{city.itemBeingProduced.name}: {rated} (food {city.foodStored} + {food}, box {city.shieldsStored})");
	}

	// An empire with no soldier at all makes one before its first settler, unless he
	// is dear or too many shields would be lost by it: anyone could walk into its
	// capital. No more gold is spent on him than on others.
	[Theory]
	[InlineData(0, false, null, "Warrior")]
	[InlineData(20, false, null, "Settler")]
	[InlineData(0, true, null, "Settler")]
	[InlineData(0, false, "Infantry", "Settler")]
	public void AnEmpireWithNoSoldierMakesOneFirst(int stored, bool held, string knows, string expected) {
		City city = OnlyTown(3);
		AdvancedTuning.Override("EarlyScouts=0");
		if (held) {
			Station(city.location, "Warrior", 1);
		}
		if (knows != null) {
			Learn(knows, city);
		}
		Assert.Equal(expected, FirstBuild(city, stored));
		Assert.True(expected == "Settler" || BuildPlanner.ScoreOf(city) < 25, $"{BuildPlanner.ScoreOf(city)}");
	}

	// Our only town, on open land, with no soldier in it.
	private City OnlyTown(int size) {
		City city = Found(us, Site(t => t.GetTilesWithinRankDistance(8).Count(IsOpenLand) > 120), size);
		foreach (Tile t in city.location.GetTilesWithinRankDistance(8).Where(t => t != Tile.NONE)) {
			us.tileKnowledge.AddTilesToKnown(t);
		}
		foreach (MapUnit u in us.units.ToList()) {
			u.RemoveFromPlay();
		}
		Station(city.location, "Worker", 2);
		return city;
	}

	private string FirstBuild(City city, int stored) {
		gameData.barbarianInfo.barbarianActivity = BarbarianActivity.Roaming;
		gameData.turn = 30;
		CitizenPlanner.Place(gameData, city);
		city.SetItemBeingProduced(Unit("Settler"));
		city.SetStoredShields(stored);
		city.foodStored = 0;
		BuildPlanner.PlayTurn(us);
		return city.itemBeingProduced.name;
	}

	// Two soldiers come before the first settler, to look for the others: but none
	// for whom half of his shields would be thrown away, and no dear one.
	[Theory]
	[InlineData(1, 0, null, "Warrior")]
	[InlineData(2, 0, null, "Settler")]
	[InlineData(1, 20, null, "Settler")]
	[InlineData(1, 0, "Infantry", "Settler")]
	public void TheFirstScoutsComeBeforeTheFirstSettler(int soldiers, int stored, string knows, string expected) {
		City city = OnlyTown(3);
		Station(city.location, "Warrior", soldiers);
		if (knows != null) {
			Learn(knows, city);
		}
		Assert.Equal(expected, FirstBuild(city, stored));
	}

	private (int shields, int food, int trade) MakesWith(City city, string tuning) {
		AdvancedTuning.Override(tuning);
		CitizenPlanner.Place(gameData, city);
		return (city.CurrentProductionYield().useful, city.FoodGrowthPerTurn(), city.TotalCommerce());
	}

	// Shields beyond what the item takes are thrown away, so in its last turn
	// the citizens make more of something else.
	[Fact]
	public void AnItemsLastTurnTakesNoMoreShieldsThanItNeeds() {
		static bool Grassland(Tile t) => t.overlayTerrainType.Key == "grassland";
		City city = Found(us, Site(t => t.neighbors.Values.Count(Grassland) >= 6), 2);
		// Three of its tiles have mines, three have roads.
		int i = 0;
		foreach (Tile t in city.location.neighbors.Values.Where(Grassland).Take(6)) {
			string kind = i++ < 3 ? Tile.TileOverlays.MINE : Tile.TileOverlays.ROAD;
			t.overlays.Add(gameData.terrainImprovements.First(ti => ti.key == kind));
		}
		UnitPrototype warrior = Unit("Warrior");
		city.SetItemBeingProduced(warrior);
		city.SetStoredShields(us.ShieldCost(warrior) - 2);
		(int shields, int food, int trade) usual = MakesWith(city, "RuleRace=0,ExactPlaces=0"), exact = MakesWith(city, "RuleRace=0,ExactPlaces=1");
		Assert.True(usual.shields > 2, $"{usual}");
		Assert.InRange(exact.shields, 2, usual.shields - 1);
		Assert.True(exact.food > usual.food || exact.trade > usual.trade, $"{usual} {exact}");
		// With the whole item before it, it makes no fewer.
		city.SetItemBeingProduced(Unit("Settler"));
		city.SetStoredShields(0);
		Assert.True(MakesWith(city, "RuleRace=0,ExactPlaces=1").shields >= 2);
	}

	// Nor does the box hold more food than it needs to grow.
	[Fact]
	public void ANearlyFullBoxTakesNoMoreFoodThanItHasRoomFor() {
		City city = Found(us, Site(), 2);
		city.SetItemBeingProduced(Building("Temple"));
		city.SetStoredShields(0);
		city.foodStored = city.FoodNeededToGrow() - 1;
		(int shields, int food, int trade) usual = MakesWith(city, "ExactPlaces=0"), exact = MakesWith(city, "ExactPlaces=1");
		Assert.True(usual.food > 1, $"{usual}");
		Assert.InRange(exact.food, 1, usual.food - 1);
		Assert.True(exact.shields > usual.shields || exact.trade > usual.trade, $"{usual} {exact}");
	}

	// Between two turns only the citizen just born is given work: the others
	// have places chosen for that very turn.
	[Fact]
	public void ANewcomerLeavesTheOthersWhereTheyAre() {
		City city = Found(us, Site(), 1);
		AdvancedTuning.Override("ExactPlaces=1");
		CitizenPlanner.Place(gameData, city);
		List<(CityResident, Tile)> before = city.residents.Select(r => (r, r.tileWorked)).ToList();
		CityResident born = new() { citizenType = city.residents[0].citizenType, nationality = us.civilization, city = city };
		city.residents.Add(born);
		CityTileAssignmentAI.AssignNewCitizenToTile(gameData, born, manageMoods: true);
		Assert.Equal(before, city.residents.Take(1).Select(r => (r, r.tileWorked)).ToList());
		Assert.Equal(born, born.tileWorked.personWorkingTile);
		Assert.NotEqual(City.Mood.Unhappy, city.RecalculateCitizenMoods(gameData));
	}

	// When several stop resisting at once, finding work for the first may set
	// the others to work too. They keep to one tile each: listed on two, one
	// of them once kept the next owner's governor busy for ever.
	[Fact]
	public void ACitizenAtWorkIsntGivenASecondTile() {
		City city = Found(us, Site(), 5);
		CityInteractions.ReassignAllCitizens(gameData, city);
		List<Tile> before = city.residents.Select(r => r.tileWorked).ToList();
		Assert.True(before.Count(t => t != Tile.NONE) > 1);
		foreach (CityResident r in city.residents.Where(r => r.tileWorked != Tile.NONE).ToList()) {
			// One tile is now better than all others.
			Tile better = city.GetWorkableTiles().First(t => t.personWorkingTile == null);
			better.overlays.Add(gameData.terrainImprovements.First(ti => ti.key == Tile.TileOverlays.MINE));
			CityTileAssignmentAI.AssignNewCitizenToTile(gameData, r);
		}
		Assert.Equal(before, city.residents.Select(r => r.tileWorked));
		Assert.All(gameData.map.tiles.Where(t => t.personWorkingTile != null), t => Assert.Equal(t, t.personWorkingTile.tileWorked));
	}

	// Beakers beyond a tech's price are lost too.
	[Theory]
	[InlineData(.5, true)]
	[InlineData(1.3, true)]
	[InlineData(1.3, false)]
	public void ATechsLastTurnGetsNoMoreBeakersThanItTakes(double turnsAtHalf, bool affords) {
		FoundTraders();
		Tech tech = Tech.FindById(gameData.techs, us.currentlyResearchedTech);
		us.turnsResearched = 10;
		(us.luxuryRate, us.scienceRate, us.taxRate) = (0, 5, 5);
		int half = us.BeakersPerTurn(), left = (int)(half * turnsAtHalf);
		us.beakers += gameData.TechCostFor(tech, us) - left;
		Assert.Equal(left, gameData.TechCostFor(tech, us));

		BudgetPlanner.PayExactly(us, gameData, 9, () => affords);
		Assert.Equal(10, us.scienceRate + us.taxRate);
		if (turnsAtHalf < 1) {
			Assert.InRange(us.scienceRate, 1, 4);
			Assert.True(us.BeakersPerTurn() >= left);
		} else if (affords) {
			Assert.True(us.scienceRate > 5, $"{left} of {half} at half");
			Assert.True(us.BeakersPerTurn() >= left);
		} else {
			Assert.Equal(5, us.scienceRate);
		}
	}

	// Four towns with roads all around them, and something to research.
	private void FoundTraders() {
		for (int i = 0; i < 4; ++i) {
			City city = Found(us, Site(), 6);
			foreach (Tile t in city.GetWorkableTiles()) {
				t.overlays.Add(gameData.terrainImprovements.First(ti => ti.key == Tile.TileOverlays.ROAD));
			}
			CityInteractions.ReassignAllCitizens(gameData, city);
		}
		us.SetCurrentlyResearchedTech(us.GetAvailableTechsToResearch(gameData.techs).First().id);
	}

	// Gold beyond the reserve is there to be spent on science, with no better
	// weapons to save for.
	[Fact]
	public void AFullTreasuryPaysForScience() {
		FoundTraders();
		// (However little the tech still takes.)
		AdvancedTuning.Override("ExactResearch=0");
		gameData.turn = 100;
		us.gold = 0;
		BudgetPlanner.SetRates(us, gameData);
		int science = us.scienceRate;
		Assert.True(us.CalculateGoldPerTurn() >= 0);
		us.gold = 1000;
		BudgetPlanner.SetRates(us, gameData);
		Assert.True(us.scienceRate > science, $"{us.scienceRate} after {science}");
	}

	////////////////////////////////////////////////////////////////////////
	// Governments

	// While Despotism is the best we know, nothing comes before the way to a
	// better government: neither in our own research nor as a free tech.
	[Fact]
	public void NothingComesBeforeTheFirstBetterGovernment() {
		Found(us, Site(), 3);
		Govern("Despotism");
		foreach (Government g in gameData.governments.Where(g => !g.hasTilePenalty && g.prerequisiteTech != null)) {
			us.knownTechs.Remove(g.prerequisiteTech);
		}
		Tech literature = Building("Library").requiredTech;
		foreach (Tech t in literature.Prerequisites) {
			us.knownTechs.UnionWith(ResearchPlanner.PathTo(us, gameData, t).Select(q => q.id));
		}
		us.knownTechs.Remove(literature.id);
		gameData.turn = 40;
		List<Tech> open = us.GetAvailableTechsToResearch(gameData.techs).ToList();
		Assert.Contains(literature, open);

		AdvancedTuning.Override("RuleRace=50,LibraryWorth=10");
		Assert.Null(ResearchPlanner.WayToRule(us, gameData, new ResearchPlanner.Values(us, gameData)));
		gameData.turn = 50;
		HashSet<Tech> way = ResearchPlanner.WayToRule(us, gameData, new ResearchPlanner.Values(us, gameData));
		Assert.DoesNotContain(literature, way);
		Assert.Contains(gameData.governments, g => !g.hasTilePenalty && way.Any(t => t.id == g.prerequisiteTech));
		Assert.Contains(ResearchPlanner.Choose(us, gameData, open), way);
		// The very first is chosen before the first turn.
		gameData.turn = 0;
		foreach (int from in new[] { 2, 1 }) {
			AdvancedTuning.Override("RuleRace=" + from + ",LibraryWorth=10");
			Assert.Equal(from == 1, ResearchPlanner.RacesToRule(us));
		}
		AdvancedTuning.Override("RuleRace=50,LibraryWorth=10");
		gameData.turn = 50;
		us.freeTechsRemaining = 1;
		Assert.Contains(ResearchPlanner.Choose(us, gameData, open), way);
		us.freeTechsRemaining = 0;

		// Once we know one, the revolution is all that is left to do.
		us.knownTechs.Add(gameData.governments.First(g => g.name == "Monarchy").prerequisiteTech);
		Assert.False(ResearchPlanner.RacesToRule(us));
	}

	// And gold and trade go to science.
	[Fact]
	public void TheRaceForABetterGovernmentTakesTheWholeTreasury() {
		FoundTraders();
		Govern("Despotism");
		foreach (Government g in gameData.governments.Where(g => !g.hasTilePenalty && g.prerequisiteTech != null)) {
			us.knownTechs.Remove(g.prerequisiteTech);
		}
		gameData.turn = 70;
		us.gold = 30;
		AdvancedTuning.Override("RuleRace=0,RulePurse=1,RuleWorth=1,ExactResearch=0");
		Assert.Equal(.5f, BuildPlanner.CommerceWorth(us));
		BudgetPlanner.SetRates(us, gameData);
		int science = us.scienceRate;
		Assert.True(us.CalculateGoldPerTurn() >= 0);
		AdvancedTuning.Override("RuleRace=1,RulePurse=1,RuleWorth=1,ExactResearch=0");
		Assert.Equal(1f, BuildPlanner.CommerceWorth(us));
		BudgetPlanner.SetRates(us, gameData);
		Assert.True(us.scienceRate > science, $"{us.scienceRate} after {science}");
		Assert.InRange(us.CalculateGoldPerTurn(), -20, 0);
	}

	// A Republic charges two for each soldier beyond the few free ones, so
	// those still to come count too: else its trade looks best, and the army
	// soon makes us change again.
	[Fact]
	public void AGovernmentIsChosenForTheArmyToCome() {
		City city = Found(us, Site(), 6);
		Government republic = gameData.governments.First(g => g.name == "Republic"), monarchy = gameData.governments.First(g => g.name == "Monarchy");
		while (us.units.Count(u => u.unitType.requiresSupport) < 6) {
			gameData.SpawnUnit(us, Unit("Warrior"), city.location);
		}
		float Edge() {
			// Worked out anew only every few turns.
			gameData.turn += 10;
			return GovernmentPlanner.Worth(us, gameData, republic) - GovernmentPlanner.Worth(us, gameData, monarchy);
		}
		float now = Edge();
		AdvancedTuning.Override("UnitsAhead=1");
		Assert.True(Edge() < now);
	}

	// Back in Despotism after an anarchy, we leave a government alone for a
	// while that we could have had.
	[Fact]
	public void AGovernmentTurnedDownGetsNoOtherRevolutionSoon() {
		City city = Found(us, Site(), 6);
		Government despotism = gameData.governments.First(g => g.name == "Despotism"), republic = gameData.governments.First(g => g.name == "Republic"), monarchy = gameData.governments.First(g => g.name == "Monarchy");
		us.government = despotism;
		us.knownTechs.Remove(republic.prerequisiteTech);
		us.knownTechs.Remove(monarchy.prerequisiteTech);
		// Twenty soldiers cost a Republic far more than its trade brings.
		AdvancedTuning.Override("UnitsAhead=0");
		while (us.units.Count(u => u.unitType.requiresSupport) < 20) {
			gameData.SpawnUnit(us, Unit("Warrior"), city.location);
		}
		us.knownTechs.Add(republic.prerequisiteTech);
		gameData.turn = 100;
		us.inAnarchyUntilTurn = 100;
		Assert.Equal(despotism, GovernmentPlanner.AfterAnarchy(us, gameData));
		// Were they gone it would be best, but it was turned down just now.
		foreach (MapUnit u in us.units.ToList()) {
			u.RemoveFromPlay();
		}
		gameData.turn = 110;
		Assert.Equal(republic, GovernmentPlanner.Best(us, gameData));
		Assert.Null(GovernmentPlanner.RevolutionTarget(us, gameData));
		gameData.turn = 130;
		Assert.Equal(republic, GovernmentPlanner.RevolutionTarget(us, gameData));
	}

	////////////////////////////////////////////////////////////////////////
	// Settlers and their escorts

	private SettlerAIData Heading(MapUnit settler, Tile to) {
		SettlerAIData data = new() { goal = SettlerAIData.SettlerGoal.BUILD_CITY, destination = to };
		settler.currentAI = new SettlerAI(data);
		return data;
	}

	// Among AIs a settler goes at once, and its escort after it. Only where a
	// person's soldiers are near does it wait for him.
	[Fact]
	public void ASettlerWaitsForTheEscortThatIsComing() {
		City city = Found(us, Site());
		MapUnit settler = gameData.SpawnUnit(us, Unit("Settler"), city.location);
		Tile near = city.location.GetTilesWithinRankDistance(2).First(t => t.DistanceTo(city.location) == 2 && IsOpenLand(t));
		gameData.SpawnUnit(them, Unit("Archer"), near);
		us.tileKnowledge.AddTilesToKnown(city.location);
		AIFogOfWar.Refresh(us);
		Tile next = city.location.neighbors.Values.First(t => t != Tile.NONE && t.IsLand());
		MapUnit warrior = gameData.SpawnUnit(us, Unit("Warrior"), next);
		SettlerAIData data = Heading(settler, city.location.GetTilesWithinRankDistance(3).First(t => t.DistanceTo(city.location) == 3));
		// None at all: it goes alone.
		Assert.False(Garrisons.WaitsForEscort(settler, us, data));
		data.escort = warrior;
		warrior.currentAI = new EscortAI(new EscortAIData { unitToEscort = settler });
		Assert.False(Garrisons.WaitsForEscort(settler, us, data));
		them.isHuman = true;
		data.waitingSinceTurn = -1;
		Assert.True(Garrisons.WaitsForEscort(settler, us, data));
		// But not for ever.
		gameData.turn += 6;
		Assert.False(Garrisons.WaitsForEscort(settler, us, data));
		gameData.turn -= 6;
		// Once it is there they go.
		MapUnit there = gameData.SpawnUnit(us, Unit("Warrior"), city.location);
		there.currentAI = new EscortAI(new EscortAIData { unitToEscort = settler });
		data.escort = there;
		Assert.False(Garrisons.WaitsForEscort(settler, us, data));
	}

	[Fact]
	public void WithPeopleAboutASettlerWaitsOnlyALittleForNoOne() {
		City city = Found(us, Site());
		MapUnit settler = gameData.SpawnUnit(us, Unit("Settler"), city.location);
		SettlerAIData data = Heading(settler, city.location.GetTilesWithinRankDistance(3).First(t => t.DistanceTo(city.location) == 3));
		Tile near = city.location.GetTilesWithinRankDistance(2).First(t => t.DistanceTo(city.location) == 2 && IsOpenLand(t));
		gameData.SpawnUnit(them, Unit("Archer"), near);
		// (They live far away.)
		Found(them, Site(t => t.DistanceTo(city.location) > 20));
		us.tileKnowledge.AddTilesToKnown(city.location);
		AIFogOfWar.Refresh(us);
		Assert.False(Garrisons.WaitsForEscort(settler, us, data));
		them.isHuman = true;
		data.waitingSinceTurn = -1;
		Assert.True(Garrisons.WaitsForEscort(settler, us, data));
		gameData.turn += 2;
		Assert.False(Garrisons.WaitsForEscort(settler, us, data));
	}

	// The first settler founds the capital where it stands, unless a place a
	// step or two away feeds a town far better.
	[Fact]
	public void TheFirstSettlerWalksOnlyToAMuchBetterPlace() {
		Tile start = Site(t => t.GetTilesWithinRankDistance(6).Count(IsOpenLand) > 100);
		foreach (Tile t in start.GetTilesWithinRankDistance(5).Where(t => t != Tile.NONE)) {
			us.tileKnowledge.AddTilesToKnown(t);
			// The same everywhere, but for wheat three tiles to the east.
			(t.baseTerrainType, t.overlayTerrainType, t.Resource) = (start.baseTerrainType, start.overlayTerrainType, Resource.NONE);
		}
		Assert.Equal(start, FirstCity.Site(us, start));
		Tile wheat = start.neighbors[TileDirection.EAST].neighbors[TileDirection.EAST].neighbors[TileDirection.EAST];
		foreach (Tile t in new[] { wheat, wheat.neighbors[TileDirection.NORTH], wheat.neighbors[TileDirection.SOUTH] }) {
			t.Resource = gameData.Resources.First(r => r.FoodBonus >= 2);
		}
		++gameData.turn;
		Tile site = FirstCity.Site(us, start);
		Assert.NotEqual(start, site);
		Assert.True(site.DistanceTo(start) <= 2 && site.RankDistanceTo(wheat) <= 2, $"{site}");
		AdvancedTuning.Override("FirstWalk=0");
		Assert.Equal(start, FirstCity.Site(us, start));
	}

	// A town that would build a granary before its next settler makes twice the
	// settlers with it, so the tech for it comes before all else, while there
	// is land.
	[Fact]
	public void TheTechForGranariesComesFirst() {
		AdvancedTuning.Override("GranaryTech=1");
		City city = Found(us, Site(t => t.GetTilesWithinRankDistance(8).Count(IsOpenLand) > 150), 1);
		foreach (Tile t in city.location.GetTilesWithinRankDistance(8).Where(t => t != Tile.NONE)) {
			us.tileKnowledge.AddTilesToKnown(t);
		}
		// With mines all around it food holds the town back, not shields.
		foreach (Tile t in city.location.neighbors.Values.Where(t => t != Tile.NONE && t.IsLand())) {
			t.overlays.Add(gameData.terrainImprovements.Single(ti => ti.key == Tile.TileOverlays.MINE));
		}
		Building granary = Building("Granary");
		us.knownTechs.Remove(granary.requiredTech.id);
		gameData.turn = 10;
		Assert.Equal(granary.requiredTech, BuildPlanner.TechForGranaries(us));
		Assert.Equal(granary.requiredTech, ResearchPlanner.Choose(us, gameData, us.GetAvailableTechsToResearch(gameData.techs).ToList()));
		gameData.turn = 130;
		Assert.Null(BuildPlanner.TechForGranaries(us));
	}

	// A city's only soldier has its post there, and none is left without one
	// while another has two.
	[Fact]
	public void EveryCityGetsAGuardBeforeAnyGetsTwo() {
		Tile site = Site(t => t.GetTilesWithinRankDistance(6).Count(IsOpenLand) > 80);
		City first = Found(us, site);
		City second = Found(us, site.GetTilesWithinRankDistance(6).First(t => t.DistanceTo(site) == 4 && IsOpenLand(t) && t.IsAllowCities() && t.continent == site.continent));
		gameData.turn = 40;
		AdvancedTuning.Override("BareTowns=0");
		foreach (MapUnit u in us.units.ToList()) {
			u.RemoveFromPlay();
		}
		MapUnit one = gameData.SpawnUnit(us, Unit("Spearman"), first.location), two = gameData.SpawnUnit(us, Unit("Spearman"), first.location);
		Garrisons.Plan plan = Garrisons.Assign(us);
		Assert.Equal(new HashSet<Tile> { first.location, second.location }, new HashSet<Tile> { plan.posts[one], plan.posts[two] });
		// With only one there is a gap to build for.
		two.RemoveFromPlay();
		Empire.Refresh(us);
		plan = Garrisons.Assign(us);
		Assert.Equal(first.location, plan.posts[one]);
		Assert.Contains(plan.gaps, g => g.tile == second.location);
	}

	// A town of ours with others of ours all around it, no soldiers but our
	// lookouts beyond them, and everything near in sight; and one of another
	// civ's far off on the same landmass, that we know of.
	private (City town, City theirs) Heartland() {
		Tile middle = Site(t => t.GetTilesWithinRankDistance(8).Count(IsOpenLand) > 150);
		City theirs = Found(them, Site(t => t.continent == middle.continent && t.DistanceTo(middle) > 25), 3);
		us.tileKnowledge.AddTilesToKnown(theirs.location);
		them.knownTechs.Clear();
		List<Tile> around = middle.GetTilesWithinRankDistance(4).Where(t => t.DistanceTo(middle) == 4 && IsOpenLand(t) && t.IsAllowCities() && t.continent == middle.continent).ToList();
		List<Tile> beyond = middle.GetTilesWithinRankDistance(7).Where(t => t.DistanceTo(middle) == 7 && IsOpenLand(t)).ToList();
		foreach (Tile t in around.Where(t => us.cities.TrueForAll(c => c.location.DistanceTo(t) > 2)).ToList()) {
			if (us.cities.TrueForAll(c => c.location.DistanceTo(t) > 2)) {
				Found(us, t);
			}
		}
		City town = Found(us, middle, 3);
		foreach (MapUnit u in gameData.players.SelectMany(p => p.units).ToList()) {
			u.RemoveFromPlay();
		}
		foreach (Tile t in beyond) {
			Station(t, "Warrior", 1);
			us.tileKnowledge.AddTilesToKnown(t);
		}
		foreach (City c in us.cities) {
			c.flipCooldown = 0;
			us.tileKnowledge.AddTilesToKnown(c.location);
		}
		gameData.barbarianInfo.barbarianActivity = BarbarianActivity.None;
		gameData.turn = 100;
		return (town, theirs);
	}

	// Whether the town has a guard, or is to get one, on the next turn.
	private bool IsHeld(City town) {
		++gameData.turn;
		Empire.Refresh(us);
		Garrisons.Plan plan = Garrisons.Assign(us);
		return plan.posts.ContainsValue(town.location) || plan.gaps.Exists(g => g.tile == town.location);
	}

	// A town deep in our own land needs no guard: whoever comes for it spends a
	// night on our land first, and a guard is there before him. "Interior cities
	// surrounded by multiple other cities don't really need a defender. Keep
	// track of the tech level of all the civs and the highest movement unit
	// available to gauge the threat on a given city" (the project owner,
	// 2026-12-30).
	[Theory]
	[InlineData(0, null, 0, true)]
	[InlineData(2, null, 0, false)]
	// Two steps off, one on foot needs two turns and one on horseback one.
	[InlineData(2, "Archer", 2, false)]
	[InlineData(3, "Archer", 2, true)]
	[InlineData(2, "Horseman", 2, true)]
	[InlineData(2, "Horseman", 3, false)]
	public void ATownDeepInOurLandNeedsNoGuard(int turns, string stranger, int distance, bool expected) {
		City town = Heartland().town;
		if (stranger != null) {
			them.knownTechs.Add(Unit(stranger).requiredTech.id);
			gameData.SpawnUnit(them, Unit(stranger), StepsFrom(town.location, distance));
		}
		AdvancedTuning.Override("BareTowns=" + turns);
		Assert.Equal(expected, IsHeld(town));
	}

	// Raiders come on foot at first, and on horseback once there are towns
	// enough to raid.
	[Fact]
	public void RaidersAreSoonerThereOnHorseback() {
		City town = Heartland().town;
		int TurnsOff() {
			++gameData.turn;
			return Garrisons.Reach.Of(us).TurnsTo(town);
		}
		gameData.SpawnUnit(gameData.players.Find(p => p.isBarbarians), gameData.barbarianInfo.basicBarbarian, StepsFrom(town.location, 2));
		Assert.True(TurnsOff() > 2);
		gameData.barbarianInfo.barbarianActivity = BarbarianActivity.Roaming;
		Assert.False(BarbarianInteractions.AdvancedBarbariansAvailable(gameData));
		Assert.Equal(2, TurnsOff());
		while (!BarbarianInteractions.AdvancedBarbariansAvailable(gameData)) {
			Found(them, gameData.map.tiles.First(t => IsOpenLand(t) && t.IsAllowCities() && t.DistanceTo(town.location) > 12 && t.neighbors.Values.All(n => !n.HasCity())));
		}
		Assert.Equal(1, TurnsOff());
	}

	// As long as there is wild land that barbarians can come from, a town stands
	// bare only if it could make a guard once it sees them.
	[Theory]
	[InlineData("RaidGuards=0", BarbarianActivity.Roaming, false, false)]
	[InlineData("RaidGuards=1", BarbarianActivity.Roaming, false, true)]
	[InlineData("RaidGuards=1", BarbarianActivity.Roaming, true, false)]
	[InlineData("RaidGuards=1", BarbarianActivity.None, false, false)]
	public void WhileRaidersMayComeATownMustBeAbleToMakeAGuardInTime(string tuning, BarbarianActivity raiders, bool cheap, bool expected) {
		City town = Heartland().town;
		gameData.barbarianInfo.barbarianActivity = raiders;
		if (cheap) {
			foreach (UnitPrototype u in gameData.unitPrototypes) {
				u.shieldCost = 1;
			}
		}
		AdvancedTuning.Override("BareTowns=2," + tuning);
		++gameData.turn;
		Assert.True(Garrisons.TurnsOff(us, town) > 2);
		Assert.Equal(expected, IsHeld(town));
	}

	// A town nobody guards is no shelter for a settler.
	[Theory]
	[InlineData("SettlersShelter=0", false, false)]
	[InlineData("SettlersShelter=1", false, true)]
	[InlineData("SettlersShelter=1", true, false)]
	public void ASettlerLeavesATownNobodyGuards(string tuning, bool guarded, bool expected) {
		City town = Heartland().town;
		MapUnit settler = gameData.SpawnUnit(us, Unit("Settler"), town.location);
		Tile raider = StepsFrom(town.location, 1), site = town.location.GetTilesWithinRankDistance(3).Where(t => t != Tile.NONE && t.IsLand()).MaxBy(t => t.DistanceTo(raider));
		SettlerAIData data = Heading(settler, site);
		gameData.SpawnUnit(gameData.players.Find(p => p.isBarbarians), gameData.barbarianInfo.basicBarbarian, raider);
		if (guarded) {
			Station(town.location, "Musketman", 2);
		}
		AdvancedTuning.Override(tuning);
		++gameData.turn;
		TilePath way = Garrisons.Shelter(settler, us, data);
		Assert.Equal(expected, way != null);
		if (expected) {
			Assert.True(way.destination.DistanceTo(raider) > 1);
		}
	}

	// A place from which every step to the tile costs one move.
	private static Tile StepsFrom(Tile tile, int steps) {
		static bool IsFlat(Tile t) => t.IsLand() && !t.HasCity() && t.overlayTerrainType.movementCost == 1 && t.unitsOnTile.Count == 0;
		List<Tile> at = [tile];
		for (int i = 1; i <= steps; ++i) {
			at = at.SelectMany(t => t.neighbors.Values).Where(t => IsFlat(t) && t.DistanceTo(tile) == i).Distinct().ToList();
		}
		return at[0];
	}

	// But the capital has one; and where a person lives on our landmass a town must
	// lie a turn deeper. That its people may go over to a neighbour is no reason.
	[Fact]
	public void SomeTownsDeepInOurLandAreHeldAllTheSame() {
		(City town, City theirs) = Heartland();
		AdvancedTuning.Override("BareTowns=2");
		Assert.True(us.cities[0].IsCapital());
		Assert.True(IsHeld(us.cities[0]));
		Assert.False(IsHeld(town));

		theirs.perPlayerCulture[them] = 1000;
		foreach (CityResident r in town.residents) {
			r.nationality = them.civilization;
		}
		Assert.False(IsHeld(town));
		foreach (CityResident r in town.residents) {
			r.nationality = us.civilization;
		}

		gameData.SpawnUnit(them, Unit("Warrior"), StepsFrom(town.location, 2));
		Assert.False(IsHeld(town));
		them.isHuman = true;
		Assert.True(IsHeld(town));
	}

	// Where a person could be in any of our towns the turn they declare war, each
	// has a guard: they come by our own roads with a right of passage. And once
	// there are railroads each has one against anybody.
	[Theory]
	[InlineData(false, false, false)]
	[InlineData(true, false, true)]
	[InlineData(false, true, true)]
	public void EveryTownIsHeldWhereAPersonCouldRide(bool passage, bool railroads, bool expected) {
		City town = Heartland().town;
		AdvancedTuning.Override("BareTowns=2");
		them.isHuman = true;
		us.knownTechs.Clear();
		if (passage) {
			RightOfPassage.Sign(gameData, us, them);
		}
		if (railroads) {
			us.knownTechs.Add(gameData.Terraforms.First(t => t.Improvement?.key == Tile.TileOverlays.RAILROAD).RequiredTech);
		}
		Assert.Equal(expected, IsHeld(town));
		them.isHuman = false;
		Assert.Equal(railroads, IsHeld(town));
	}

	// With ships a person can land beside a town that lies a step from the sea,
	// and be in it on the next turn.
	[Theory]
	[InlineData(true, true, true)]
	[InlineData(true, false, false)]
	[InlineData(false, true, false)]
	public void ATownAPersonCouldLandBesideIsHeld(bool person, bool ships, bool expected) {
		City town = Heartland().town;
		StepsFrom(town.location, 2).baseTerrainType = gameData.terrainTypes.First(t => t.Key == "coast");
		Assert.False(town.location.NeighborsOcean());
		AdvancedTuning.Override("BareTowns=2");
		us.knownTechs.Clear();
		them.isHuman = person;
		if (ships) {
			them.knownTechs.Add(Unit("Galley").requiredTech.id);
		}
		Assert.Equal(expected, IsHeld(town));
	}

	// An AI bound to us by a pact doesn't come for our towns; a person may.
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void ATownNearAnAllysSoldiersIsHeldIfAPersonLeadsThem(bool person) {
		City town = Heartland().town;
		AdvancedTuning.Override("BareTowns=2");
		us.knownTechs.Clear();
		them.isHuman = person;
		gameData.SpawnUnit(them, Unit("Horseman"), StepsFrom(town.location, 2));
		them.knownTechs.Add(Unit("Horseman").requiredTech.id);
		Pacts.SignMutualProtectionPact(gameData, us, them);
		Assert.Equal(person, IsHeld(town));
	}

	// A town near one of a neighbour that nothing keeps from attacking is worth
	// a proper guard before any war.
	[Fact]
	public void ABorderTownWantsAProperGuard() {
		Tile site = Site(t => t.GetTilesWithinRankDistance(6).Count(IsOpenLand) > 80);
		City ours = Found(us, site, 3), theirs = FoundAt(them, site, 5);
		us.tileKnowledge.AddTilesToKnown(theirs.location);
		foreach (MapUnit u in us.units.ToList()) {
			u.RemoveFromPlay();
		}
		Station(site, "Warrior", 1);
		float Gap(int turn, string tuning) {
			gameData.turn = turn;
			AdvancedTuning.Override(tuning);
			Empire.Refresh(us);
			return Garrisons.Assign(us).gaps.Where(g => g.tile == ours.location).Sum(g => g.worth);
		}
		float usual = Gap(100, "BorderRisk=0.1"), early = Gap(70, "BorderRisk=0.5"), wary = Gap(100, "BorderRisk=0.5");
		Assert.Equal(usual, early);
		Assert.True(wary > 3 * usual, $"{wary} against {usual}");
		Station(site, "Spearman", 1);
		Assert.Equal(0, Gap(100, "BorderRisk=0.5"));
	}

	// A person gathers an army by a town before declaring war on it, so the town
	// gets its guards while there is still peace. The AIs' soldiers tell nothing.
	[Theory]
	[InlineData(true, 4, false, true)]
	[InlineData(true, 2, false, false)]
	[InlineData(false, 4, false, false)]
	[InlineData(true, 4, true, false)]
	public void AnArmyGatheringByATownCallsForGuards(bool person, int soldiers, bool allied, bool expected) {
		Tile site = Site(t => t.GetTilesWithinRankDistance(6).Count(IsOpenLand) > 80);
		City ours = Found(us, site, 3);
		foreach (MapUnit u in us.units.ToList()) {
			u.RemoveFromPlay();
		}
		Station(site, "Spearman", 1);
		Tile near = site.GetTilesWithinRankDistance(2).First(t => t.RankDistanceTo(site) == 2 && IsOpenLand(t));
		for (int i = 0; i < soldiers; ++i) {
			gameData.SpawnUnit(them, Unit("Swordsman"), near);
		}
		us.tileKnowledge.AddTilesToKnown(near);
		gameData.turn = 100;
		them.isHuman = person;
		if (allied) {
			Pacts.SignMutualProtectionPact(gameData, us, them);
		}
		Empire empire = Empire.Refresh(us);
		Assert.Equal(expected ? soldiers : 0, empire[ours].SoldiersNear);
		Assert.Equal(expected, Garrisons.Assign(us).gaps.Exists(g => g.tile == site));
		Assert.Equal(expected, Garrisons.WallsWorth(empire[ours]) > 0);
	}

	// A person may come at any time, so a town near one of theirs has a proper
	// guard from the start.
	[Theory]
	[InlineData(true, 5, true)]
	[InlineData(true, 10, false)]
	[InlineData(false, 5, false)]
	public void ATownNearAPersonsIsHeldFromTheStart(bool person, int distance, bool expected) {
		Tile site = Site(t => t.GetTilesWithinRankDistance(6).Count(IsOpenLand) > 100);
		City ours = Found(us, site, 2);
		us.tileKnowledge.AddTilesToKnown(FoundAt(them, site, distance, 2).location);
		them.isHuman = person;
		gameData.turn = 30;
		Empire.Refresh(us);
		Assert.Equal(expected, Garrisons.IsExposed(us, ours));
	}

	// A person may also come by sea: our ports near theirs have a proper guard,
	// and an up-to-date one once we are at war.
	[Theory]
	[InlineData(false, true, true, false, false)]
	[InlineData(true, false, true, false, false)]
	[InlineData(true, true, false, false, true)]
	[InlineData(true, true, true, true, true)]
	public void PortsNearAPersonsAreHeld(bool person, bool ships, bool war, bool exposed, bool guarded) {
		bool IsPort(Tile t) => IsOpenLand(t) && t.IsAllowCities() && t.NeighborsOcean();
		List<Tile> ports = gameData.map.tiles.Where(IsPort).ToList();
		(Tile a, Tile b) = ports.Select(t => (t, ports.Find(o => o.continent != t.continent && o.DistanceTo(t) <= 15))).First(p => p.Item2 != null);
		City ours = Found(us, a, 3), theirs = Found(them, b, 3);
		foreach (MapUnit u in us.units.Concat(them.units).ToList()) {
			u.RemoveFromPlay();
		}
		us.tileKnowledge.AddTilesToKnown(b);
		Station(a, "Warrior", 1);
		gameData.turn = 100;
		Tech tech = Unit("Galley").requiredTech;
		them.knownTechs.Remove(tech.id);
		if (ships) {
			them.knownTechs.Add(tech.id);
		}
		them.isHuman = person;
		if (war) {
			DeclareWar(us, them, false, gameData.turn);
		}
		Empire.Refresh(us);
		Assert.Equal(exposed, Garrisons.IsExposed(us, ours));
		Assert.Equal(guarded, Garrisons.Assign(us).gaps.Exists(g => g.tile == a && g.least == 2));
	}

	// Its ships off our coast are taken to be half full of soldiers, and two of
	// them for an army even in peace.
	[Theory]
	[InlineData(true, 1, true, 3)]
	[InlineData(true, 2, true, 6)]
	[InlineData(true, 1, false, 0)]
	[InlineData(true, 2, false, 4)]
	[InlineData(false, 2, true, 0)]
	public void APersonsFleetCountsAsAnArmy(bool person, int ships, bool war, int soldiers) {
		Tile site = gameData.map.tiles.First(t => IsOpenLand(t) && t.IsAllowCities() && t.NeighborsOcean());
		City ours = Found(us, site, 3);
		Tile sea = site.neighbors.Values.First(t => t != Tile.NONE && t.IsWater() && !t.isFreshWater);
		for (int i = 0; i < ships; ++i) {
			gameData.SpawnUnit(them, Unit("Transport"), sea);
		}
		us.tileKnowledge.AddTilesToKnown(sea);
		gameData.turn = 100;
		them.isHuman = person;
		if (war) {
			DeclareWar(us, them, false, gameData.turn);
		}
		Assert.Equal(soldiers, Empire.Refresh(us)[ours].SoldiersNear);
	}

	// Of the soldiers we start with the worst defenders go scouting, however
	// they are listed, and good ones stay for the capital: a person may come
	// for it early.
	[Theory]
	[InlineData(1, false, 3, 2)]
	[InlineData(0, true, 3, 2)]
	[InlineData(0, false, 1, 0)]
	public void TheWorstDefendersGoScouting(int knob, bool person, int warriors, int stay) {
		AdvancedTuning.Override("WeakScouts=" + knob);
		ThePlayersAreAllAIs(but: person ? them : null);
		City home = Found(us, Site());
		foreach (MapUnit u in us.units.ToList()) {
			u.RemoveFromPlay();
		}
		gameData.turn = 1;
		Station(home.location, "Spearman", 5);
		Station(home.location, "Warrior", 3);
		List<MapUnit> scouts = new();
		foreach (MapUnit u in us.units) {
			u.currentAI = PlayerAI.GetAIForUnit(u, us);
			if (u.currentAI is ExplorerAI) {
				scouts.Add(u);
			}
		}
		Assert.Equal(warriors, scouts.Count(u => u.unitType.name == "Warrior"));
		Assert.Equal(stay, us.units.Count(u => u.unitType.name == "Spearman" && !scouts.Contains(u)));
	}

	private void ThePlayersAreAllAIs(Player but = null) {
		foreach (Player p in gameData.players) {
			p.isHuman = p == but;
		}
	}

	// A Warrior is no guard for a town near a rival's: a Spearman comes to
	// relieve it.
	[Theory]
	[InlineData(5, 120, true)]
	[InlineData(5, 30, false)]
	[InlineData(12, 120, false)]
	public void AWarriorIsRelievedNearARival(int distance, int worth, bool expected) {
		AdvancedTuning.Override("BorderGuard=" + worth);
		City ours = Found(us, Site(), 2);
		FoundAt(them, ours.location, distance, 3);
		SeeAllAbout(ours);
		gameData.turn = 60;
		Station(ours.location, "Warrior", 1);
		Empire.Refresh(us);
		Garrisons.Gap gap = Garrisons.Assign(us).gaps.Find(g => g.tile == ours.location);
		Assert.Equal(expected, gap != null && gap.least == 2 && gap.worth >= 100);
	}

	// The more of an enemy's soldiers are near a town, the more guards it wants,
	// up to a most.
	[Theory]
	[InlineData(0, 3, 1)]
	[InlineData(1, 3, 2)]
	[InlineData(6, 3, 3)]
	[InlineData(6, 5, 4)]
	public void ATownWithEnemiesNearWantsMoreGuards(int enemies, int most, int expected) {
		(City ours, City theirs) = AtWarNear(8, 3, "Spearman", 1);
		foreach (MapUnit u in us.units.ToList()) {
			u.RemoveFromPlay();
		}
		Tile near = ours.location.GetTilesWithinRankDistance(2).First(t => t.RankDistanceTo(ours.location) == 2 && IsOpenLand(t));
		us.tileKnowledge.AddTilesToKnown(near);
		for (int i = 0; i < enemies; ++i) {
			gameData.SpawnUnit(them, Unit("Swordsman"), near);
		}
		AdvancedTuning.Override("MostGuards=" + most);
		Assert.Equal(enemies, Empire.Refresh(us)[ours].SoldiersNear);
		Assert.Equal(expected, Garrisons.Assign(us).gaps.Count(g => g.tile == ours.location));
		// Those it has fill the first of them.
		Station(ours.location, "Infantry", 1);
		Empire.Refresh(us);
		Garrisons.Plan plan = Garrisons.Assign(us);
		Assert.Equal(expected - 1, plan.gaps.Count(g => g.tile == ours.location));
		Assert.Equal(ours.location, Assert.Single(plan.posts).Value);
	}

	// A guard from times gone by is no guard where an army may come, once we can
	// build much better ones.
	[Theory]
	[InlineData("Spearman", 1.6, true)]
	[InlineData("Spearman", 2, false)]
	[InlineData("Pikeman", 1.6, false)]
	public void AnOutdatedGuardIsReplaced(string guard, double age, bool expected) {
		(City ours, _) = AtWarNear(8, 3, "Spearman", 1);
		foreach (MapUnit u in us.units.ToList()) {
			u.RemoveFromPlay();
		}
		Learn("Musketman", ours);
		Station(ours.location, guard, 1);
		AdvancedTuning.Override("GuardReach=10,GuardAge=" + age.ToString(System.Globalization.CultureInfo.InvariantCulture));
		Empire.Refresh(us);
		Assert.Equal(4, Empire.Of(us).OurBestDefence);
		Assert.Equal(expected, Garrisons.Assign(us).gaps.Exists(g => g.tile == ours.location && g.least == 3));
	}

	// The civ knows how to build the unit; the resource it needs is in the city.
	private void Learn(string kind, City city, bool resource = true) {
		city.owner.knownTechs.Add(Unit(kind).requiredTech.id);
		foreach (Resource r in Unit(kind).requiredResources.Where(_ => resource)) {
			city.location.Resource = r;
			city.owner.knownTechs.Add(r.Prerequisite);
		}
		gameData.UpdateTileOwners();
		gameData.InvalidateCachedTradeNetwork();
	}

	// A town of ours held by a Spearman, and one of a civ at peace with us that can
	// build Marines, or lacks the Rubber.
	private City ATownHeldByASpearman(int distance, int soldiers, bool rubber) {
		Tile site = Site(t => t.GetTilesWithinRankDistance(6).Count(IsOpenLand) > 80
			&& t.GetTilesWithinRankDistance(distance).Any(o => o.DistanceTo(t) == distance && IsOpenLand(o) && o.IsAllowCities() && o.continent == t.continent));
		City ours = Found(us, site, 3), theirs = FoundAt(them, site, distance, 3);
		foreach (MapUnit u in us.units.Concat(them.units).ToList()) {
			u.RemoveFromPlay();
		}
		Learn("Musketman", ours);
		Station(site, "Spearman", 1);
		// They make an army of ours, but hold no town.
		Station(site, "Cannon", 20);
		us.tileKnowledge.AddTilesToKnown(theirs.location);
		gameData.turn = 200;
		them.knownTechs.Clear();
		Learn("Marine", theirs, rubber);
		for (int i = 0; i < soldiers; ++i) {
			gameData.SpawnUnit(them, Unit("Swordsman"), theirs.location);
		}
		return ours;
	}

	// Good soldiers are in all our towns a few turns after a person declares war,
	// who finds one held badly with a few of them too: our guards are a match for
	// them at peace as well.
	[Theory]
	[InlineData(12, 20, true, true)]
	[InlineData(12, 1, true, true)]
	// Too far away, or too weak.
	[InlineData(17, 20, true, false)]
	[InlineData(12, 20, false, false)]
	[InlineData(12, 20, true, false, false)]
	public void GuardsKeepUpWithAPersonsWeapons(int distance, int soldiers, bool rubber, bool expected, bool person = true) {
		City ours = ATownHeldByASpearman(distance, soldiers, rubber);
		them.isHuman = person;
		Empire empire = Empire.Refresh(us);
		Assert.Equal(4, empire.OurBestDefence);
		Assert.Equal(expected, Garrisons.Assign(us).gaps.Exists(g => g.tile == ours.location && g.least == 3));
	}

	// What a rival can build may need a resource, if it has it.
	[Theory]
	// Marines and Infantry need Rubber, Guerillas don't.
	[InlineData(true, 12, 10)]
	[InlineData(false, 1, 1)]
	public void ARivalsBestSoldiersMayNeedAResource(bool rubber, int attack, int defence) {
		ATownHeldByASpearman(12, 5, rubber);
		Assert.Equal(attack, Empire.Refresh(us).EnemyAttack);
		Assert.Equal(defence, Empire.BestDefence(gameData, them));
	}

	// Better arms for such a guard cost a quarter of what a new one does: they are
	// saved up for, and bought where there are Barracks.
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void GuardsGetBetterArmsAtPeaceNearAPerson(bool person) {
		City ours = ATownHeldByASpearman(12, 20, true);
		Govern("Republic");
		ours.AddBuilding(Building("Barracks"));
		them.isHuman = person;
		us.gold = 0;
		Empire.Refresh(us);
		Garrisons.Assign(us);
		Assert.Equal(person, Garrisons.ArmsTaxes(us) > 0);
		us.gold = 1000;
		Assert.Equal(0, Garrisons.ArmsTaxes(us));
		BudgetPlanner.Spend(us, gameData);
		Assert.Equal(person ? "Musketman" : "Spearman", us.units.Single(u => u.CanDefendOnLand() && u.unitType.defense > 1).unitType.name);
	}

	// An army of theirs stands by a town of ours that has no guard: it is as
	// strong as ours.
	private City UnderAttack(int soldiers, int size) {
		(City ours, City theirs) = AtWarNear(6, 6, "Spearman", 1);
		City town = Found(us, ours.location.GetTilesWithinRankDistance(6).First(t => t.DistanceTo(ours.location) == 4 && t.DistanceTo(theirs.location) >= 4 && IsOpenLand(t) && t.IsAllowCities()
			&& t.continent == ours.location.continent), size);
		Tile near = town.location.GetTilesWithinRankDistance(2).First(t => t.RankDistanceTo(town.location) == 2 && t.DistanceTo(ours.location) > 2 && IsOpenLand(t) && t.continent == town.location.continent);
		for (int i = 0; i < soldiers; ++i) {
			gameData.SpawnUnit(them, Unit("Cavalry"), near);
		}
		us.tileKnowledge.AddTilesToKnown(near);
		us.tileKnowledge.AddTilesToKnown(town.location);
		return town;
	}

	// While an army is at our towns the gold goes into guards for those that have
	// none, whatever they cost.
	[Theory]
	[InlineData(0, 6, false)]
	[InlineData(1, 6, true)]
	// A single raider is no army.
	[InlineData(1, 1, false)]
	public void WithAnArmyAtOurTownsAllGoldGoesIntoGuards(int alarm, int soldiers, bool expected) {
		City town = UnderAttack(soldiers, 3);
		// The war is an old one.
		gameData.turn += 40;
		Govern("Republic");
		AdvancedTuning.Override("Alarm=" + alarm);
		us.gold = 0;
		Assert.Equal(soldiers >= 3, Empire.Refresh(us).UnderFire);
		Learn("Infantry", town);
		town.AddBuilding(Building("Walls"));
		town.AddBuilding(Building("Granary"));
		town.SetStoredShields(70);
		BuildPlanner.PlayTurn(us);
		Assert.True(BuildPlanner.MakesGuard(town));
		Assert.Equal(expected, Garrisons.ArmsTaxes(us) > 0);
		us.gold = 1500;
		// (Science could use it.)
		us.scienceRate = Math.Max(0, us.maxRate - us.luxuryRate - 3);
		us.taxRate = 10 - us.luxuryRate - us.scienceRate;
		BudgetPlanner.Spend(us, gameData);
		Assert.Equal(expected, town.hurriedThisTurn);
	}

	// Nor is there a revolution then: in anarchy nobody makes or buys a guard.
	[Theory]
	[InlineData(0, 6, true)]
	[InlineData(1, 6, false)]
	[InlineData(1, 1, true)]
	public void NoRevolutionWhileAnArmyIsAtOurTowns(int calm, int soldiers, bool expected) {
		UnderAttack(soldiers, 3);
		gameData.turn += 40;
		Government republic = gameData.governments.First(g => g.name == "Republic");
		Govern("Feudalism");
		us.knownTechs.Add(republic.prerequisiteTech);
		foreach (Government g in gameData.governments.Where(g => g.prerequisiteTech != null && g != republic)) {
			us.knownTechs.Remove(g.prerequisiteTech);
		}
		AdvancedTuning.Override("CalmRule=" + calm);
		Empire.Refresh(us);
		Assert.Equal(republic, GovernmentPlanner.Best(us, gameData));
		Assert.Equal(expected ? republic : null, GovernmentPlanner.RevolutionTarget(us, gameData));
	}

	// A big town gives a guard for one citizen in the turn he is wanted, for a
	// town near by too. (The other AIs draft only where the enemy stands beside
	// it.)
	[Theory]
	[InlineData(0, 6, false)]
	[InlineData(1, 6, true)]
	// He would be worth less than the citizen, or no one is there to fear.
	[InlineData(5, 6, false)]
	[InlineData(1, 0, false)]
	public void GuardsAreDraftedForATownThatHasNone(int levy, int soldiers, bool expected) {
		City town = UnderAttack(soldiers, 3);
		gameData.turn += 40;
		City big = Found(us, town.location.GetTilesWithinRankDistance(6).First(t => t.DistanceTo(town.location) == 5 && us.cities.TrueForAll(c => c.location.DistanceTo(t) > 2)
			&& them.cities.TrueForAll(c => c.location.DistanceTo(t) > 6) && IsOpenLand(t) && t.IsAllowCities() && t.continent == town.location.continent), 9);
		Station(big.location, "Infantry", 1);
		Govern("Monarchy");
		us.knownTechs.Add(gameData.techs.First(t => t.HasFlag(SaveTech.Flag.EnablesConscription)).id);
		Learn("Musketman", big);
		// (The big town can't feed itself here.)
		AdvancedTuning.Override("BareTowns=0,GuardReach=10,Levy=" + levy);
		List<MapUnit> drafted = DraftAI.PlayTurn(us, gameData);
		Assert.Equal(expected, drafted.Count > 0);
		Assert.Equal(9 - drafted.Count, big.residents.Count);
		if (expected) {
			Assert.All(drafted, u => Assert.True(u.unitType.defense >= 3 && u.maxHitPoints == 2, u.ToString()));
			Assert.Equal(town.location, Garrisons.Assign(us).posts[drafted[0]]);
		}
	}

	// An attacker that stands in for a guard is sent back to the army as soon as
	// a defender can be spared, before any town gets a second guard.
	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	public void AnAttackerIsRelievedOfItsPost(int relieve) {
		(City ours, City theirs) = AtWarNear(4, 3, "Spearman", 1);
		City[] behind = new City[2];
		for (int i = 0; i < 2; ++i) {
			behind[i] = Found(us, ours.location.GetTilesWithinRankDistance(6).First(t => t.DistanceTo(ours.location) == 4 && t.DistanceTo(theirs.location) > 7 && IsOpenLand(t) && t.IsAllowCities()
				&& t.continent == ours.location.continent && (i == 0 || t.DistanceTo(behind[0].location) > 2)), 2);
		}
		Station(behind[0].location, "Infantry", 2);
		Station(behind[1].location, "Swordsman", 1);
		AdvancedTuning.Override("BareTowns=0,KeepGuards=0,RelieveAttackers=" + relieve);
		Empire.Refresh(us);
		Garrisons.Plan plan = Garrisons.Assign(us);
		int DefendersOf(City c) => plan.posts.Count(p => p.Key.unitType.name == "Infantry" && p.Value == c.location);
		Assert.Equal([relieve == 1 ? 1 : 2, 1, relieve], new[] { ours, behind[0], behind[1] }.Select(DefendersOf));
	}

	// Defenders with no post stand by in the towns an army may come for.
	[Theory]
	[InlineData(0, false)]
	[InlineData(1, true)]
	public void DefendersLeftOverStandByAtTheFront(int keep, bool expected) {
		(City ours, City theirs) = AtWarNear(4, 3, "Spearman", 1);
		City behind = Found(us, ours.location.GetTilesWithinRankDistance(6).First(t => t.DistanceTo(ours.location) == 5 && t.DistanceTo(theirs.location) > 8 && IsOpenLand(t) && t.IsAllowCities()
			&& t.continent == ours.location.continent), 2);
		Station(ours.location, "Infantry", 1);
		Station(behind.location, "Infantry", 4);
		AdvancedTuning.Override("BareTowns=0,KeepGuards=" + keep);
		Empire.Refresh(us);
		Garrisons.Plan plan = Garrisons.Assign(us);
		Assert.Contains(behind.location, plan.posts.Values);
		Assert.Equal(expected, plan.posts.Values.Count(t => t == ours.location) > 2);
		Assert.Equal(expected, plan.posts.Values.Count(t => t == behind.location) + plan.posts.Values.Count(t => t == ours.location) == us.units.Count);
	}

	// Defenders with nothing to defend are let go, a few at a time, once they
	// cost pay.
	[Theory]
	[InlineData(0, 20, false)]
	[InlineData(1, 20, true)]
	[InlineData(1, 3, false)]
	public async Task DefendersWithNothingToDefendAreLetGo(int lets, int defenders, bool expected) {
		City ours = Found(us, Site(), 2);
		foreach (MapUnit u in us.units.ToList()) {
			u.RemoveFromPlay();
		}
		Station(ours.location, "Spearman", defenders);
		gameData.turn = 100;
		AdvancedTuning.Override("KeepGuards=1,LetGoSurplus=" + lets);
		Empire.Refresh(us);
		await Garrisons.PlayTurn(us);
		Assert.Equal(expected, us.units.Count < defenders);
		Assert.InRange(us.units.Count, defenders - 2, defenders);
	}

	// But not those that cost more to build than to keep for a good while.
	[Theory]
	[InlineData("Spearman", 1, true)]
	[InlineData("Infantry", 1, false)]
	[InlineData("Infantry", 0, true)]
	public async Task ADefenderWorthItsPayIsKept(string kind, int inStep, bool goes) {
		City ours = Found(us, Site(), 2);
		foreach (MapUnit u in us.units.ToList()) {
			u.RemoveFromPlay();
		}
		Station(ours.location, kind, 20);
		gameData.turn = 100;
		AdvancedTuning.Override("KeepGuards=1,EscortsInStep=" + inStep);
		Empire.Refresh(us);
		await Garrisons.PlayTurn(us);
		Assert.Equal(goes, us.units.Count < 20);
	}

	private Government Under(string name) => us.government = gameData.governments.First(g => g.name == name);

	// An army that waits to become as strong as its rival's gets escorts for
	// the soldiers it has, not for all it wants, and keeps them.
	[Theory]
	[InlineData(0, 10, 100, true)]
	[InlineData(1, 10, 12, false)]
	[InlineData(1, 30, 12, true)]
	public async Task EscortsAreOrderedInStepWithTheArmy(int inStep, int spearmen, int most, bool goes) {
		Tile home = Site(t => t.GetTilesWithinRankDistance(6).Count(IsOpenLand) > 100);
		City ours = Found(us, home, 6);
		us.tileKnowledge.AddTilesToKnown(FoundAt(them, home, 5, 6).location);
		us.knownTechs.Add(Unit("Longbowman").requiredTech.id);
		Strengthen(them, 300);
		foreach (MapUnit u in us.units.ToList()) {
			u.RemoveFromPlay();
		}
		Station(ours.location, "Longbowman", 20);
		Station(ours.location, "Spearman", spearmen);
		gameData.turn = 250;
		AdvancedTuning.Override("KeepGuards=1,EscortsInStep=" + inStep);
		Conquest.Restore(us, gameData, new SaveConquest { next = them.id });
		WarPlanner.Needs needs = Conquest.NeedsOf(Empire.Refresh(us));
		Assert.True(needs.attackers > 100, $"{needs.attackers} attackers");
		Assert.InRange(needs.escorts, inStep == 1 ? 8 : 35, inStep == 1 ? most : 400);
		await Garrisons.PlayTurn(us);
		Assert.Equal(goes, us.units.Count(u => u.unitType.name == "Spearman") < spearmen);
	}

	// A town of six that has fresh water or none, with grassland around it that
	// is irrigated and has roads, and contented people.
	private City TownOfSix(bool water, Func<Tile, bool> where = null) {
		City town = Found(us, Site(t => (t.BordersRiver() || t.NeighborsFreshWater()) == water && (where == null || where(t))), 6);
		TerrainType grass = gameData.map.tiles.First(t => t.overlayTerrainType.IsGrassland).overlayTerrainType;
		gameData.UpdateTileOwners();
		foreach (Tile t in town.GetWorkableTiles().Where(t => t.IsLand())) {
			(t.baseTerrainType, t.overlayTerrainType) = (grass, grass);
			t.overlays.Clear();
			t.overlays.Add(gameData.terrainImprovements.First(ti => ti.key == Tile.TileOverlays.IRRIGATION));
			t.overlays.Add(gameData.terrainImprovements.First(ti => ti.key == Tile.TileOverlays.ROAD));
		}
		foreach (string building in new[] { "Temple", "Colosseum", "Cathedral" }) {
			town.AddBuilding(Building(building));
		}
		CityInteractions.ReassignAllCitizens(gameData, town);
		return town;
	}

	// One by a river in the Republic, with more units than it keeps for free,
	// and no land left to settle.
	private City TownBySomeRiver() {
		City town = TownOfSix(true);
		Station(town.location, "Spearman", 20);
		Govern("Republic");
		gameData.turn = 150;
		Empire.NoWayTo(us, gameData.map.tiles);
		return town;
	}

	private int Workers() => us.units.Count(u => u.unitType.isWorker);

	// In the Republic a city of seven keeps three units for free and a town of
	// six only one, and workers cost as much as soldiers: those we have no work
	// for join it.
	[Theory]
	[InlineData("Joiners=1", 4, true)]
	[InlineData("Joiners=0", 4, false)]
	[InlineData("Joiners=1", 1, false)]
	public async Task SpareWorkersMakeACityOfATown(string knob, int workers, bool expected) {
		City town = TownBySomeRiver();
		Station(town.location, "Worker", workers - Workers());
		int free = us.TotalUnitsAllowedUnitsAndSupportCost().Item2;
		AdvancedTuning.Override(knob);
		BuildPlanner.PlayTurn(us);
		await Joiners.PlayTurn(us);
		int joined = workers - Workers();
		Assert.Equal(6 + joined, town.residents.Count);
		Assert.Equal(expected, joined > 0);
		Assert.Equal(expected ? free + 2 : free, us.TotalUnitsAllowedUnitsAndSupportCost().Item2);
	}

	// Captives do half the work of our own workers, so more of them all stay.
	[Theory]
	[InlineData("1", 3)]
	[InlineData("0.5", 2)]
	public async Task CaptivesCountHalfAsWorkers(string counts, int joined) {
		City town = TownBySomeRiver();
		Station(town.location, "Worker", 5 - Workers());
		foreach (MapUnit u in us.units.Where(u => u.unitType.isWorker).SkipLast(1)) {
			u.nationality = them.civilization;
		}
		// (With so much work that both numbers of them matter.)
		AdvancedTuning.Override("Joiners=1,ShieldsSoon=1,CoreFirst=0,CaptiveWork=" + counts);
		BuildPlanner.PlayTurn(us);
		await Joiners.PlayTurn(us);
		Assert.Equal(6 + joined, town.residents.Count);
		Assert.Equal(5 - joined, Workers());
	}

	// A town that is full makes them for one with room to grow.
	[Theory]
	[InlineData("Joiners=1", true)]
	[InlineData("Joiners=0", false)]
	public void AFullTownMakesWorkersForOneWithRoom(string knob, bool expected) {
		City town = TownBySomeRiver();
		City full = TownOfSix(false, t => t.continent == town.location.continent);
		// Enough for the work there is.
		Station(town.location, "Worker", 3);
		Station(town.location, "Warrior", 1);
		Station(full.location, "Warrior", 1);
		AdvancedTuning.Override(knob);
		BuildPlanner.PlayTurn(us);
		Assert.Equal(expected, full.itemBeingProduced is UnitPrototype { isWorker: true });
		Assert.False(town.itemBeingProduced is UnitPrototype { isWorker: true });
	}

	// Workers come from the towns that lose the least with a citizen: "Humans
	// create a 'Productive Core' and focus on tile improvement in those cities
	// first, using workers created in the periphery" (the project owner,
	// 2026-12-30).
	[Theory]
	[InlineData("WorkerMakers=1", true)]
	[InlineData("WorkerMakers=0", false)]
	public void WorkersComeFromTheOuterTowns(string knob, bool expected) {
		City capital = TownOfSix(true);
		City far = Found(us, Site(t => t.continent == capital.location.continent && t.DistanceTo(capital.location) > 25), 4);
		Station(capital.location, "Spearman", 4);
		Station(far.location, "Spearman", 2);
		Empire.NoWayTo(us, gameData.map.tiles);
		AdvancedTuning.Override(knob);
		BuildPlanner.PlayTurn(us);
		Assert.True(Empire.Of(us)[far].kept < WorkerPlanner.Corrupt);
		Assert.Equal(expected, far.itemBeingProduced is UnitPrototype { isWorker: true });
		Assert.Equal(!expected, capital.itemBeingProduced is UnitPrototype { isWorker: true });
	}

	// Settlers come from a town that has one ready before long.
	[Theory]
	[InlineData("SettlerTurns=30", true)]
	[InlineData("SettlerTurns=5", false)]
	public void ASlowTownMakesNoSettlers(string turns, bool expected) {
		City town = Found(us, Site(t => t.GetTilesWithinRankDistance(8).Count(IsOpenLand) > 120), 3);
		us.tileKnowledge.AddTilesToKnown(town.location);
		foreach (Tile t in town.location.GetTilesWithinRankDistance(8).Where(t => t != Tile.NONE)) {
			us.tileKnowledge.AddTilesToKnown(t);
		}
		Station(town.location, "Spearman", 3);
		Station(town.location, "Worker", 3);
		AdvancedTuning.Override(turns);
		BuildPlanner.PlayTurn(us);
		Assert.Equal(expected, town.itemBeingProduced is UnitPrototype { isSettler: true });
	}

	// An Aqueduct also brings the pay of the units a city keeps for free and a
	// town doesn't, where units cost gold.
	[Theory]
	[InlineData("Republic", true)]
	[InlineData("Despotism", false)]
	public void AnAqueductPaysForUnits(string government, bool more) {
		City city = Found(us, Site(t => !t.BordersRiver() && !t.NeighborsFreshWater()), 6);
		foreach (Tile t in city.location.neighbors.Values) {
			t.overlays.Add(gameData.terrainImprovements.First(ti => ti.key == Tile.TileOverlays.IRRIGATION));
		}
		Govern(government);
		Station(city.location, "Spearman", 30);
		float Worth(int counts) {
			AdvancedTuning.Override("CityUnits=" + counts);
			Empire.Refresh(us);
			Empire empire = Empire.Of(us);
			return new BuildPlanner.Plan(empire).WorthOf(empire[city], gameData.Buildings.First(b => b.allowsCitySize2));
		}
		Assert.Equal(more, Worth(1) > Worth(0) + 1);
	}

	////////////////////////////////////////////////////////////////////////
	// Wars

	private void Strengthen(Player player, int soldiers) {
		Tile at = player.cities[0].location;
		for (int i = 0; i < soldiers; ++i) {
			gameData.SpawnUnit(player, Unit("Swordsman"), at);
		}
	}

	private Conquest.War WarOf(int turns) {
		gameData.turn = 200;
		return new Conquest.War { enemy = them, atWar = true, since = 200 - turns, lastGain = 200 - turns };
	}

	[Fact]
	public void TheStrongerCivKeepsAWarUp() {
		Found(us, Site(), 6);
		Found(them, Site(), 3);
		Strengthen(us, 8);
		Strengthen(them, 2);
		Conquest.War war = WarOf(15);
		// Heavy losses don't end it: we can afford them, and they can't.
		war.losses.Add((190, 9));
		war.losses.Add((195, 9));
		Assert.False(Conquest.IsHopeless(us, war));
		// No gain for very long does.
		Assert.True(Conquest.IsHopeless(us, WarOf(120)));
	}

	[Fact]
	public void TheWeakerCivGivesUpAWarThatCostsItMoreThanItBrings() {
		Found(us, Site(), 3);
		Found(them, Site(), 6);
		Strengthen(us, 2);
		Strengthen(them, 8);
		Conquest.War war = WarOf(15);
		Assert.False(Conquest.IsHopeless(us, war));
		war.losses.Add((190, 9));
		war.losses.Add((195, 9));
		Assert.True(Conquest.IsHopeless(us, war));
		// Not if it takes as many people as it loses.
		war.gains.Add((192, 12));
		Assert.False(Conquest.IsHopeless(us, war));
		// Nor in the first turns, when the enemy's soldiers all come.
		Conquest.War young = WarOf(5);
		young.losses.Add((198, 9));
		young.losses.Add((199, 9));
		Assert.False(Conquest.IsHopeless(us, young));
	}

	// Our city and one of theirs so far away, over open land, at war; the garrison
	// is all there is in theirs.
	private (City ours, City theirs) AtWarNear(int distance, int size, string garrison, int guards) {
		Tile home = Site(t => t.GetTilesWithinRankDistance(6).Count(IsOpenLand) > 100);
		City ours = Found(us, home, 6);
		City theirs = Found(them, home.GetTilesWithinRankDistance(distance).First(t => t.DistanceTo(home) == distance && IsOpenLand(t) && t.IsAllowCities() && t.continent == home.continent), size);
		foreach (MapUnit u in us.units.Concat(them.units).ToList()) {
			u.RemoveFromPlay();
		}
		for (int i = 0; i < guards; ++i) {
			gameData.SpawnUnit(them, Unit(garrison), theirs.location).Fortify();
		}
		// One keeps the town.
		gameData.SpawnUnit(us, Unit("Infantry"), home);
		gameData.turn = 250;
		DeclareWar(us, them, false, gameData.turn);
		us.tileKnowledge.AddTilesToKnown(home);
		us.tileKnowledge.AddTilesToKnown(theirs.location);
		return (ours, theirs);
	}

	private void Station(Tile at, string kind, int count) {
		for (int i = 0; i < count; ++i) {
			gameData.SpawnUnit(us, Unit(kind), at);
		}
	}

	// Soldiers with two moves don't gather and march first: they ride to a city
	// near by and storm it the same turn.
	[Fact]
	public async Task FastSoldiersStormACityTheSameTurn() {
		(City ours, City theirs) = AtWarNear(3, 4, "Warrior", 1);
		Station(ours.location, "Cavalry", 6);
		await Conquest.PlayTurn(us, gameData);
		Assert.Equal(us, theirs.owner);
	}

	// Siege engines that fire over two tiles wear a garrison down that the
	// horsemen alone would leave alone.
	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	public async Task ABatteryOpensTheWayForTheStrike(int battery) {
		(City ours, City theirs) = AtWarNear(2, 8, "Infantry", 4);
		Station(ours.location, "Cavalry", 12);
		Station(ours.location, "Artillery", 16);
		AdvancedTuning.Override("Battery=" + battery);
		await Conquest.PlayTurn(us, gameData);
		Assert.Equal(battery == 1 ? us : them, theirs.owner);
	}

	private City FoundAt(Player owner, Tile from, int distance, int size = 1) => Found(owner, from.GetTilesWithinRankDistance(distance).First(t => t.DistanceTo(from) == distance
		&& IsOpenLand(t) && t.IsAllowCities() && t.continent == from.continent), size);

	// Whoever takes the Great Library learns what two others know, but not one
	// who knows Education: that is left alone while the city may be had,
	// whether we could research it, buy it or be given it.
	[Fact]
	public void EducationWaitsWhileTheGreatLibraryCanBeTaken() {
		Building library = Building("The Great Library");
		Tech education = library.renderedObsoleteBy;
		Tile home = Site(t => t.GetTilesWithinRankDistance(6).Count(IsOpenLand) > 80);
		Found(us, home, 4);
		City theirs = FoundAt(them, home, 5, 5);
		us.knownTechs.UnionWith(ResearchPlanner.PathTo(us, gameData, education).Where(t => t != education).Select(t => t.id));
		us.eraCivilopediaName = education.EraCivilopediaName;
		foreach (Player p in new[] { them, third }) {
			p.knownTechs.UnionWith(gameData.techs.Where(t => Player.EraIndex(t.EraCivilopediaName) is >= 0 and <= 1).Select(t => t.id));
		}
		List<Tech> open = us.GetAvailableTechsToResearch(gameData.techs).ToList();
		Assert.Contains(education, open);
		TradeOffer Gift(Tech tech) => new() { techs = { tech } };
		Assert.False(Conquest.HoldsOff(us, education));
		Assert.True(us.WouldAcceptDealFrom(gameData, them, Gift(education), new TradeOffer()));

		theirs.AddBuilding(library);
		++gameData.turn;
		Assert.True(Conquest.HoldsOff(us, education));
		Assert.NotEqual(education, ResearchPlanner.Choose(us, gameData, open));
		Assert.False(us.WouldAcceptDealFrom(gameData, them, Gift(education), new TradeOffer()));
		Assert.True(us.WouldAcceptDealFrom(gameData, them, Gift(open.First(t => t != education)), new TradeOffer()));
		// With nothing else left to learn there is no point in waiting.
		Assert.Equal(education, ResearchPlanner.Choose(us, gameData, [education]));
		// Nor once it is late.
		gameData.turn = AdvancedTuning.GetInt(us, Conquest.LibraryHoldKnob);
		Assert.False(Conquest.HoldsOff(us, education));
	}

	// The library is a prize: of two neighbours alike, the one that has it is
	// attacked. And it teaches its new owner what was expected of it.
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task TheOwnerOfTheGreatLibraryIsTheOneToConquer(bool second) {
		Tile home = Site(t => t.GetTilesWithinRankDistance(8).Count(IsOpenLand) > 120);
		City ours = Found(us, home, 6);
		City[] towns = [FoundAt(them, home, 5, 4), FoundAt(third, home, 5, 4)];
		foreach (City c in towns) {
			c.owner.knownTechs.UnionWith(gameData.techs.Where(t => Player.EraIndex(t.EraCivilopediaName) == 0).Select(t => t.id));
			us.tileKnowledge.AddTilesToKnown(c.location);
			DeclareWar(us, c.owner, false, gameData.turn);
		}
		City prize = towns[second ? 1 : 0];
		prize.AddBuilding(Building("The Great Library"));
		us.knownTechs.Add(Unit("Longbowman").requiredTech.id);
		Station(home, "Longbowman", 12);
		gameData.turn = 100;
		await Conquest.PlayTurn(us, gameData);
		Assert.True(Conquest.IsVictim(us, prize.owner));
		Assert.False(Conquest.IsVictim(us, towns[second ? 0 : 1].owner));

		List<Tech> expected = us.TechsTwoCivsKnow(gameData);
		Assert.True(expected.Count > 10);
		ours.AddBuilding(Building("The Great Library"));
		Assert.Equal(expected, us.DoGreatLibraryUpdates(gameData));
	}

	// So is a town with iron in its land, if we know what it is good for and have
	// none.
	[Theory]
	[InlineData(true, false)]
	[InlineData(false, false)]
	[InlineData(true, true)]
	public async Task TheTownWithTheIronWeLackIsTheOneToConquer(bool second, bool haveIron) {
		Resource iron = gameData.Resources.First(r => r.Key == "Iron");
		Tile home = Site(t => t.GetTilesWithinRankDistance(8).Count(IsOpenLand) > 120);
		Found(us, home, 6);
		City[] towns = [FoundAt(them, home, 5, 4), FoundAt(third, home, 5, 4)];
		foreach (Tile t in home.GetTilesWithinRankDistance(8).Where(t => t != Tile.NONE)) {
			t.Resource = Resource.NONE;
		}
		foreach (City c in towns) {
			us.tileKnowledge.AddTilesToKnown(c.location);
			DeclareWar(us, c.owner, false, gameData.turn);
		}
		City prize = towns[second ? 1 : 0];
		prize.location.Resource = iron;
		if (haveIron) {
			home.Resource = iron;
		}
		us.knownTechs.Add(iron.Prerequisite);
		us.knownTechs.Add(Unit("Longbowman").requiredTech.id);
		gameData.InvalidateCachedTradeNetwork();
		Station(home, "Longbowman", 12);
		gameData.turn = 100;
		await Conquest.PlayTurn(us, gameData);
		bool[] victims = towns.Select(c => Conquest.IsVictim(us, c.owner)).ToArray();
		Assert.Single(victims, v => v);
		string with = $"{towns[0].owner} {victims[0]}, {towns[1].owner} {victims[1]}";
		if (!haveIron) {
			Assert.True(Conquest.IsVictim(us, prize.owner), with);
		} else {
			// Then it is no better than the other: the choice is the same with
			// the prize at either.
			AdvancedTuning.Override("GoodsWorth=0");
			++gameData.turn;
			await Conquest.PlayTurn(us, gameData);
			Assert.Equal(victims, towns.Select(c => Conquest.IsVictim(us, c.owner)));
		}
	}

	// No tech is bought by the turn from a neighbour we may attack, and in time
	// that may be one too strong for us now.
	[Fact]
	public void ANeighbourTooStrongForNowMayBeAttackedLater() {
		(City _, City theirs) = AtWarNear(4, 3, "Spearman", 2);
		Assert.True(Conquest.MayTurnOn(us, them));
		Strengthen(them, 60);
		gameData.turn = 100;
		Assert.True(Conquest.MayTurnOn(us, them));
		gameData.turn = 60;
		Assert.False(Conquest.MayTurnOn(us, them));
	}

	// How many soldiers of the kind are off to a city, not waiting for others.
	private int Marching(string kind) => us.units.Count(u => u.unitType.name == kind && Conquest.ErrandOf(u)?.StartsWith("March") == true);

	// Soldiers with nothing else to do go along with a stack that is still
	// gathering. (A garrison we don't see is taken to be of three.)
	[Theory]
	[InlineData(1, 4)]
	[InlineData(2, 7)]
	[InlineData(4, 13)]
	public async Task SpareSoldiersGoAlong(int most, int expected) {
		(City ours, City _) = AtWarNear(5, 4, "Warrior", 1);
		Station(ours.location, "Longbowman", 2);
		Station(ours.location.GetTilesWithinRankDistance(2).First(t => t.DistanceTo(ours.location) == 2 && IsOpenLand(t) && t.continent == ours.location.continent), "Longbowman", 12);
		AdvancedTuning.Override("MostAlong=" + most);
		await Conquest.PlayTurn(us, gameData);
		Assert.Equal(expected, us.units.Count(u => Conquest.ErrandOf(u)?.StartsWith("Muster") == true));
	}

	// No stack sets out that wouldn't clear the garrison so many times over.
	[Theory]
	[InlineData("SendMargin=1.4", true)]
	[InlineData("SendMargin=6", false)]
	public async Task AStackSetsOutWithEnough(string margin, bool expected) {
		(City ours, City _) = AtWarNear(5, 4, "Spearman", 2);
		Station(ours.location, "Longbowman", 7);
		AdvancedTuning.Override(margin);
		await Conquest.PlayTurn(us, gameData);
		Assert.Equal(expected, Marching("Longbowman") > 0);
	}

	// Where a single guard was seen there will be two by the time the stack is
	// there: it waits until it is enough for both.
	[Theory]
	[InlineData(0, true)]
	[InlineData(1, false)]
	public async Task AStackReckonsWithTheGuardsToCome(int arrivals, bool goes) {
		(City ours, City theirs) = AtWarNear(5, 4, "Infantry", 1);
		Station(ours.location, "Longbowman", 5);
		Conquest.Restore(us, gameData, new SaveConquest { seen = [Garrison(theirs, 1, 8)] });
		AdvancedTuning.Override("Arrivals=" + arrivals);
		await Conquest.PlayTurn(us, gameData);
		Assert.Equal(goes, Marching("Longbowman") > 0);
	}

	// What our soldiers saw of a garrison a turn ago.
	private SaveGarrison Garrison(City city, int guards, float strength) => new() { city = city.id, turn = gameData.turn - 1, strengths = Enumerable.Repeat(strength, guards).ToList(), hitPoints = Enumerable.Repeat(3, guards).ToList() };

	// Our soldiers don't pass a near town that is too strong for them to take a
	// far one: they wait until they are enough.
	[Theory]
	[InlineData(0, true)]
	[InlineData(4, false)]
	public async Task TheNearTownsComeFirst(int near, bool goes) {
		(City ours, City theirs) = AtWarNear(3, 4, "Infantry", 9);
		City far = Found(them, ours.location.GetTilesWithinRankDistance(9).First(t => t.DistanceTo(ours.location) >= 8 && t.DistanceTo(theirs.location) >= 4
			&& IsOpenLand(t) && t.IsAllowCities() && t.continent == ours.location.continent), 2);
		us.tileKnowledge.AddTilesToKnown(far.location);
		Station(ours.location, "Longbowman", 8);
		// (Someone has been at both lately.)
		Conquest.Restore(us, gameData, new SaveConquest { seen = [Garrison(theirs, 9, 5), Garrison(far, 1, 5)] });
		AdvancedTuning.Override("NearFirst=" + near);
		await Conquest.PlayTurn(us, gameData);
		Assert.Equal(goes, Marching("Longbowman") > 0);
	}

	// Soldiers of a civ we are at peace with that stand in a stack's way don't turn
	// it back: it waits until they have gone on, or passes by them.
	[Fact]
	public async Task AStackDoesNotTurnBackForStrangers() {
		(City ours, City theirs) = AtWarNear(6, 4, "Warrior", 1);
		Station(ours.location, "Longbowman", 8);
		await Conquest.PlayTurn(us, gameData);
		Assert.True(Marching("Longbowman") > 0);
		MapUnit soldier = us.units.First(u => Conquest.ErrandOf(u)?.StartsWith("March") == true);
		Player strangers = gameData.players.First(p => p != us && p != them && !p.IsIndependent);
		for (int day = 0; day < 4; ++day) {
			NextTurn();
			int off = soldier.location.DistanceTo(theirs.location);
			foreach (Tile t in soldier.location.neighbors.Values.Where(t => t.IsLand() && !t.HasCity() && t.unitsOnTile.Count == 0 && t.DistanceTo(theirs.location) < off)) {
				gameData.SpawnUnit(strangers, Unit("Spearman"), t);
			}
			await Conquest.PlayTurn(us, gameData);
			Assert.InRange(soldier.location.DistanceTo(theirs.location), 1, off);
		}
	}

	// It doesn't wait for ever. Those who stay on its only way are fought once they
	// have stood there for three days, if we are strong enough for a war with their
	// civ too; if not, it gives up on the city.
	[Theory]
	[InlineData(0, true)]
	[InlineData(40, false)]
	public async Task AStackWaitsForStrangersForThreeDays(int more, bool war) {
		(City ours, City _) = AtWarNear(6, 4, "Warrior", 1);
		SeeAllAbout(ours);
		Station(ours.location, "Longbowman", 12);
		await Conquest.PlayTurn(us, gameData);
		MapUnit soldier = us.units.First(u => Conquest.ErrandOf(u)?.StartsWith("March") == true);
		for (int i = 0; i < 4 && soldier.location.DistanceTo(ours.location) < 2; ++i) {
			NextTurn();
			await Conquest.PlayTurn(us, gameData);
		}
		foreach (Tile t in soldier.location.neighbors.Values.Where(t => t.IsLand())) {
			foreach (MapUnit u in t.unitsOnTile.ToList()) {
				u.RemoveFromPlay();
			}
			gameData.SpawnUnit(third, Unit("Warrior"), t);
		}
		for (int i = 0; i < more; ++i) {
			gameData.SpawnUnit(third, Unit("Infantry"), third.units[0].location);
		}
		Assert.False(AtWar(us, third));
		int days = 0;
		while (days < 8 && !AtWar(us, third) && Conquest.ErrandOf(soldier)?.StartsWith("March") == true) {
			++days;
			NextTurn();
			await Conquest.PlayTurn(us, gameData);
		}
		Assert.InRange(days, 3, 5);
		Assert.Equal(war, AtWar(us, third));
		Assert.Equal(war, Marching("Longbowman") > 0);
	}

	// A civ isn't out of reach because its own soldiers stand all around its towns.
	[Theory]
	[InlineData(0, false)]
	[InlineData(3, true)]
	public void ACivBehindItsSoldiersIsInReach(int days, bool expected) {
		Tile home = Site(t => t.GetTilesWithinRankDistance(6).Count(IsOpenLand) > 100);
		Found(us, home, 6);
		City theirs = Found(them, home.GetTilesWithinRankDistance(6).First(t => t.DistanceTo(home) == 6 && IsOpenLand(t) && t.IsAllowCities() && t.continent == home.continent), 4);
		foreach (MapUnit u in us.units.Concat(them.units).ToList()) {
			u.RemoveFromPlay();
		}
		gameData.turn = 250;
		us.tileKnowledge.AddTilesToKnown(theirs.location);
		foreach (Tile t in theirs.location.GetTilesWithinRankDistance(2).Where(t => t.IsLand() && !t.HasCity()).ToList()) {
			gameData.SpawnUnit(t.DistanceTo(theirs.location) == 1 ? them : us, Unit("Infantry"), t);
			us.tileKnowledge.AddTilesToKnown(t, false);
		}
		us.tileKnowledge.RecomputeActiveTiles();
		Assert.All(theirs.location.neighbors.Values.Where(t => t.IsLand()), t => Assert.True(AIFogOfWar.SeesUnitsOn(us, t)));
		AdvancedTuning.Override("StrangerDays=" + days);
		Assert.Equal(expected, Conquest.MayTurnOn(us, them));
	}

	// Defenders go with it, to take the blows in the field, and more of them
	// where a person plays, who would look for soldiers without any.
	[Theory]
	[InlineData(0, false, 0)]
	[InlineData(.5, false, .5)]
	[InlineData(0, true, .35)]
	[InlineData(.5, true, .5)]
	public async Task DefendersGoWithAStack(double share, bool person, double expected) {
		(City ours, City _) = AtWarNear(5, 4, "Warrior", 1);
		foreach (Player p in gameData.players) {
			p.isHuman = person && p == third;
		}
		Station(ours.location, "Longbowman", 8);
		Station(ours.location, "Infantry", 8);
		AdvancedTuning.Override("EscortShare=" + share.ToString(System.Globalization.CultureInfo.InvariantCulture));
		await Conquest.PlayTurn(us, gameData);
		int attackers = Marching("Longbowman");
		Assert.True(attackers > 3, $"{attackers}");
		Assert.InRange(Marching("Infantry") - attackers * expected, 0, 1.5);
	}

	// A city of some size that has just been taken is left two guards, whatever
	// there is to take next.
	[Theory]
	[InlineData(5, 2)]
	[InlineData(20, 1)]
	public async Task ACapturedCityIsLeftTwoGuards(int from, int guards) {
		(City ours, City theirs) = AtWarNear(3, 8, "Warrior", 1);
		City next = Found(them, theirs.location.GetTilesWithinRankDistance(4).First(t => t.DistanceTo(theirs.location) is >= 3 && t.DistanceTo(ours.location) >= 5 && IsOpenLand(t) && t.IsAllowCities() && t.continent == theirs.location.continent), 2);
		us.tileKnowledge.AddTilesToKnown(next.location);
		Station(ours.location, "Longbowman", 8);
		AdvancedTuning.Override("SecondGuard=" + from);
		for (int turn = 0; turn < 12 && theirs.owner == them; ++turn) {
			await Conquest.PlayTurn(us, gameData);
			NextTurn();
		}
		Assert.Equal(us, theirs.owner);
		await Conquest.PlayTurn(us, gameData);
		Assert.Equal(guards, theirs.location.unitsOnTile.Count(u => u.currentAI is DefenderAI));
	}

	// Those who have taken a town go straight on to the next the same turn, if
	// they are enough together, rather than gather anew.
	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	public async Task AStackGoesOnFromTheTownItHasTaken(int rolls) {
		(City ours, City theirs) = AtWarNear(3, 3, "Warrior", 1);
		City next = Found(them, theirs.location.GetTilesWithinRankDistance(4).First(t => t.DistanceTo(theirs.location) is >= 3 && t.DistanceTo(ours.location) >= 5 && IsOpenLand(t) && t.IsAllowCities() && t.continent == theirs.location.continent), 2);
		us.tileKnowledge.AddTilesToKnown(next.location);
		Station(ours.location, "Longbowman", 4);
		AdvancedTuning.Override("RollOn=" + rolls);
		for (int turn = 0; turn < 12 && theirs.owner == them; ++turn) {
			await Conquest.PlayTurn(us, gameData);
			if (theirs.owner == them) {
				NextTurn();
			}
		}
		Assert.Equal(us, theirs.owner);
		Assert.Equal(rolls == 1, Marching("Longbowman") > 0);
	}

	// Many weak soldiers take a town together, though each of them alone has
	// little chance against the best of its guards.
	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	public async Task ManyWeakSoldiersStormATownTogether(int overrun) {
		(City ours, City theirs) = AtWarNear(3, 3, "Rifleman", 1);
		Station(ours.location, "Archer", 24);
		AdvancedTuning.Override("Arrivals=0,Overrun=" + overrun);
		for (int turn = 0; turn < 12 && theirs.owner == them; ++turn) {
			await Conquest.PlayTurn(us, gameData);
			if (theirs.owner == them) {
				NextTurn();
			}
		}
		Assert.Equal(overrun == 1 ? us : them, theirs.owner);
	}

	// As many siege engines go along as bring all of the garrison down to their
	// last hit points in one turn: overnight they heal again.
	[Theory]
	[InlineData(1, 5)]
	[InlineData(2, 10)]
	public async Task SiegeEnginesGoAlongForOneDaysWork(int garrison, int expected) {
		(City ours, City theirs) = AtWarNear(5, 4, "Spearman", garrison);
		Station(ours.location, "Longbowman", 10);
		Station(ours.location, "Infantry", 4);
		Station(ours.location, "Catapult", 14);
		// A Catapult hits one of these half of the time.
		Conquest.Restore(us, gameData, new SaveConquest {
			seen = [new SaveGarrison { city = theirs.id, turn = gameData.turn, strengths = Enumerable.Repeat(4f, garrison).ToList(), hitPoints = Enumerable.Repeat(3, garrison).ToList() }],
		});
		AdvancedTuning.Override("Arrivals=0");
		await Conquest.PlayTurn(us, gameData);
		Assert.Equal(expected, Marching("Catapult"));
	}

	// Soldiers with nothing to attack spend the night in the towns an enemy may
	// come for, and not all in the one they would set out from.
	[Theory]
	[InlineData(0, 1)]
	[InlineData(1, 2)]
	public async Task TheIdleWatchOverTheTownsInDanger(int watch, int expected) {
		(City ours, City theirs) = AtWarNear(6, 7, "Infantry", 8);
		List<City> near = new();
		for (int i = 0; i < 2; ++i) {
			near.Add(Found(us, ours.location.GetTilesWithinRankDistance(3).First(t => t.DistanceTo(ours.location) is 2 or 3 && t.DistanceTo(theirs.location) is 4 or 5 && IsOpenLand(t) && t.IsAllowCities()
				&& near.TrueForAll(c => c.location.DistanceTo(t) is 2 or 3)), 3));
		}
		foreach (City c in near) {
			gameData.SpawnUnit(us, Unit("Spearman"), c.location).Fortify();
		}
		Station(ours.location, "Cavalry", 6);
		// We know that they can't take the town.
		Conquest.Restore(us, gameData, new SaveConquest { seen = [new SaveGarrison { city = theirs.id, turn = gameData.turn, strengths = Enumerable.Repeat(20f, 8).ToList(), hitPoints = Enumerable.Repeat(4, 8).ToList() }] });
		AdvancedTuning.Override("NightWatch=" + watch);
		await Conquest.PlayTurn(us, gameData);
		Assert.Equal(expected, near.Count(c => c.location.unitsOnTile.Exists(u => u.unitType.name == "Cavalry")));
	}

	// While there is a town to conquer the attackers hold no town that has a
	// guard, if only a Warrior.
	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	public async Task AttackersDontStandGuardWhileThereIsAWar(int free) {
		(City ours, City theirs) = AtWarNear(4, 4, "Warrior", 1);
		foreach (MapUnit u in us.units.ToList()) {
			u.RemoveFromPlay();
		}
		Station(ours.location, "Warrior", 1);
		Station(ours.location, "Longbowman", 6);
		us.knownTechs.Add(Unit("Longbowman").requiredTech.id);
		AdvancedTuning.Override("FreeSoldiers=" + free);
		await Conquest.PlayTurn(us, gameData);
		Assert.True(Conquest.IsVictim(us, them));
		// Two more have just been made.
		Station(ours.location, "Longbowman", 2);
		Garrisons.Plan plan = Garrisons.Assign(us);
		Assert.Equal(free == 1 ? 0 : 1, plan.posts.Keys.Count(u => u.unitType.name == "Longbowman"));
		Assert.Contains(plan.gaps, g => g.tile == ours.location);
	}

	// An enemy beside a town is attacked by the soldiers on foot too, if their
	// odds are good enough.
	[Theory]
	[InlineData("Archer", true)]
	[InlineData("Infantry", false)]
	public async Task SoldiersOnFootGoForAnEnemyBesideATown(string enemy, bool expected) {
		(City ours, City _) = AtWarNear(6, 4, "Infantry", 6);
		MapUnit stray = gameData.SpawnUnit(them, Unit(enemy), ours.location.neighbors.Values.First(t => t.IsLand() && !t.IsImpassable() && t.unitsOnTile.Count == 0));
		SeeAllAbout(ours);
		Station(ours.location, "Longbowman", 3);
		await Conquest.PlayTurn(us, gameData);
		Assert.Equal(expected, !them.units.Contains(stray));
	}

	// Overnight a soldier alone is no match for Cavalry in the open: it stays in
	// town, unless it is good enough, or others go along.
	[Theory]
	[InlineData("Longbowman", false, true, false)]
	[InlineData("Longbowman", true, true, true)]
	[InlineData("Infantry", false, true, true)]
	[InlineData("Longbowman", false, false, true)]
	public async Task NobodyLeavesTownAloneToBeCaughtOvernight(string kind, bool company, bool enemies, bool leaves) {
		(City ours, City theirs) = AtWarNear(8, 4, "Spearman", 1);
		City other = Found(us, ours.location.GetTilesWithinRankDistance(6).First(t => t.DistanceTo(ours.location) == 6 && t.DistanceTo(theirs.location) >= 4 && IsOpenLand(t) && t.IsAllowCities()
			&& t.continent == ours.location.continent));
		SeeAllAbout(ours);
		if (enemies) {
			// On both sides, so that no way out is safe.
			List<Tile> near = ours.location.GetTilesWithinRankDistance(2).Where(t => t.RankDistanceTo(ours.location) == 2 && t.IsLand() && !t.IsImpassable() && !t.HasCity() && t.unitsOnTile.Count == 0
				&& t.continent == ours.location.continent).ToList();
			gameData.SpawnUnit(them, Unit("Cavalry"), near[0]);
			gameData.SpawnUnit(them, Unit("Cavalry"), near.MaxBy(t => t.DistanceTo(near[0])));
		}
		MapUnit soldier = gameData.SpawnUnit(us, Unit(kind), ours.location);
		AIFogOfWar.Refresh(us);
		await Conquest.Go(us, soldier, other.location, company);
		Assert.Equal(leaves, soldier.location != ours.location);
	}

	// Soldiers on their way to the front go on through the open where nobody can
	// reach them, rather than turn back to the town they have just left.
	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	public async Task SoldiersOnTheirWayToTheFrontGoOn(int walkOn) {
		(City ours, City theirs) = AtWarNear(6, 6, "Infantry", 6);
		City home = Found(us, ours.location.GetTilesWithinRankDistance(8).Where(t => t.DistanceTo(ours.location) is >= 6 and <= 8 && IsOpenLand(t) && t.IsAllowCities() && t.continent == ours.location.continent)
			.OrderByDescending(t => t.DistanceTo(theirs.location)).First());
		Station(home.location, "Infantry", 1);
		Tile onTheWay = home.location.GetTilesWithinRankDistance(3).Where(t => t.DistanceTo(home.location) == 2 && IsOpenLand(t) && t.continent == home.location.continent).OrderBy(t => t.DistanceTo(ours.location)).First();
		MapUnit soldier = gameData.SpawnUnit(us, Unit("Longbowman"), onTheWay);
		us.tileKnowledge.AddTilesToKnown(onTheWay);
		AdvancedTuning.Override("WalkOn=" + walkOn);
		int before = onTheWay.DistanceTo(ours.location);
		await Conquest.PlayTurn(us, gameData);
		Assert.Equal(walkOn == 1, soldier.location.DistanceTo(ours.location) < before);
		Assert.Equal(walkOn == 0, soldier.location.DistanceTo(home.location) < 2);
	}

	// Soldiers that could be in a town the same day leave it alone while its
	// garrison is too much for them.
	[Theory]
	[InlineData(1, true)]
	[InlineData(5, false)]
	public async Task NobodyStormsATownHeldByTooMany(int guards, bool stormed) {
		(City ours, City theirs) = AtWarNear(3, 4, "Musketman", guards);
		Station(ours.location, "Cavalry", 6);
		// (Someone has been there lately.)
		Conquest.Restore(us, gameData, new SaveConquest {
			seen = [new SaveGarrison { city = theirs.id, turn = gameData.turn - 1, strengths = Enumerable.Repeat(5.4f, guards).ToList(), hitPoints = Enumerable.Repeat(3, guards).ToList() }],
		});
		await Conquest.PlayTurn(us, gameData);
		Assert.Equal(stormed ? us : them, theirs.owner);
		if (!stormed) {
			Assert.Equal(6, us.units.Count(u => u.unitType.name == "Cavalry" && u.hitPointsRemaining == u.maxHitPoints));
			Assert.Equal(guards, theirs.location.unitsOnTile.Count(u => u.hitPointsRemaining == u.maxHitPoints));
		}
	}

	// A stack far from home whose target is gone goes back together: one by one
	// its soldiers would be picked off.
	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	public async Task AStackWithNothingLeftToDoGoesHomeTogether(int together) {
		(City ours, City theirs) = AtWarNear(8, 6, "Infantry", 8);
		Tile at = theirs.location.neighbors.Values.First(t => t.IsLand() && !t.IsImpassable() && t.unitsOnTile.Count == 0 && t.DistanceTo(ours.location) < 8);
		Assert.Equal(them, at.OwningPlayer());
		Station(at, "Longbowman", 3);
		Station(at, "Musketman", 1);
		us.tileKnowledge.AddTilesToKnown(at);
		AdvancedTuning.Override("HomeTogether=" + together);
		List<MapUnit> stack = at.unitsOnTile.ToList();
		// Three Longbowmen can do nothing against eight Infantry.
		Conquest.Restore(us, gameData, new SaveConquest {
			wars = [new SaveConquestWar { enemy = them.id, chosen = gameData.turn - 5, since = gameData.turn - 5, lastGain = gameData.turn - 5, atWar = true }],
			stacks = [new SaveConquestStack { target = theirs.id, enemy = them.id, at = new TileLocation(at), phase = "Siege", since = gameData.turn - 1, due = gameData.turn, units = stack.Select(u => u.id).ToList() }],
		});
		await Conquest.PlayTurn(us, gameData);
		SaveConquest plans = Conquest.Save(us);
		Assert.Equal(together == 1, plans.stacks.Exists(k => k.phase == "Withdraw" && k.units.Count == 4));
		if (together == 1) {
			Assert.Single(stack.Select(u => u.location).Distinct());
			// They don't spend another night there first.
			Assert.True(stack[0].location.DistanceTo(ours.location) < at.DistanceTo(ours.location));
			Assert.Equal(PlansOf(us), PlansOf(Reload().us));
		}
	}

	// A Temple is worth more where its culture wins land, but not where all the land
	// around is ours already.
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void ATempleIsWorthTheLandItsBordersGrowOver(bool taken) {
		gameData.turn = 200;
		City town = Found(us, Site(t => t.GetTilesWithinRankDistance(6).Count(IsOpenLand) > 100), 3);
		if (taken) {
			foreach (Tile t in town.location.GetTilesWithinRankDistance(3).Where(t => t != Tile.NONE && t.OwningPlayer() == null).ToList()) {
				t.owningCity = us.cities.Find(c => c != town) ?? town;
			}
		}
		float Worth(string tuning) {
			AdvancedTuning.Override(tuning);
			Empire empire = Empire.Refresh(us);
			return new BuildPlanner.Plan(empire).WorthOf(empire[town], Building("Temple"));
		}
		float plain = Worth("LandWorth=0"), all = Worth("");
		if (taken) {
			Assert.Equal(plain, all, .01);
		} else {
			Assert.True(all > plain + 50);
		}
	}

	// In some game types buildings bring gold by themselves: in Eternal War a
	// Harbor does for each coast tile worked, and a Marketplace doubles it all.
	[Fact]
	public void TheGoldABuildingBringsByItselfCounts() {
		City town = Found(us, Site(), 3);
		Building fort = Building("Coastal Fortress"), bank = Building("Bank");
		(bank.increasesTax, bank.doublesBuildingGold) = (false, true);
		float Worth(Building b) {
			Empire empire = Empire.Refresh(us);
			return new BuildPlanner.Plan(empire).WorthOf(empire[town], b);
		}
		Assert.Equal((0, 0), (Worth(fort), Worth(bank)));
		fort.goldPerTurn = 3;
		float own = Worth(fort);
		Assert.True(own > 0);
		town.residents[0].tileWorked = gameData.map.tiles.First(t => t.baseTerrainType.IsCoast);
		fort.goldPerWorkedCoastTile = 1;
		Assert.True(Worth(fort) > own);
		Assert.Equal(0, Worth(bank));
		town.AddBuilding(fort);
		Assert.True(Worth(bank) > 0);
	}

	// A person puts someone cheap near our town, to have him struck by one of our
	// best and strike that one in the open then: nobody goes who would be lost for
	// so little.
	[Theory]
	[InlineData(false, "Cavalry", 2, "Warrior", 3, true)]
	[InlineData(true, "Cavalry", 2, "Warrior", 3, false)]
	[InlineData(true, "Cavalry", 2, "Warrior", 0, true)]
	[InlineData(true, "Cavalry", 2, "Artillery", 3, true)]
	[InlineData(true, "Cavalry", 1, "Warrior", 3, true)]
	[InlineData(true, "Marine", 1, "Warrior", 3, false)]
	[InlineData(true, "Marine", 1, "Warrior", 0, true)]
	public async Task NobodyIsLuredOutForLittle(bool person, string soldier, int distance, string bait, int behind, bool expected) {
		ThePlayersAreAllAIs(but: person ? them : null);
		(City ours, City theirs) = AtWarNear(8, 4, "Infantry", 6);
		SeeAllAbout(ours);
		bool IsFlat(Tile t) => t.IsLand() && !t.IsImpassable() && t.MovementCost() <= 1 && t.unitsOnTile.Count == 0 && !t.HasCity() && t.neighbors.Values.All(n => n.IsLand() && n.MovementCost() <= 1);
		Tile at = ours.location.GetTilesWithinRankDistance(3).Where(t => t.DistanceTo(ours.location) == distance && IsFlat(t)).OrderByDescending(t => t.DistanceTo(theirs.location)).First();
		MapUnit stray = gameData.SpawnUnit(them, Unit(bait), at);
		if (bait == "Artillery") {
			// (Someone has to be with it, or it would just be taken along.)
			gameData.SpawnUnit(them, Unit("Warrior"), at);
		}
		Tile back = at.neighbors.Values.Where(t => t.IsLand() && !t.IsImpassable() && t.unitsOnTile.Count == 0).OrderByDescending(t => t.DistanceTo(ours.location)).First();
		for (int i = 0; i < behind; ++i) {
			gameData.SpawnUnit(them, Unit("Modern Armor"), back);
		}
		Station(ours.location, soldier, 1);
		await Conquest.PlayTurn(us, gameData);
		Assert.Equal(expected, !them.units.Contains(stray));
	}

	// How far soldiers have to walk to where they fight, for the cities to be
	// picked that make them.
	[Fact]
	public async Task TheFrontIsWhereTheirNearestTownIs() {
		(City ours, City theirs) = AtWarNear(3, 4, "Warrior", 1);
		City behind = Found(us, ours.location.GetTilesWithinRankDistance(6).First(t => t.DistanceTo(ours.location) == 6 && t.DistanceTo(theirs.location) >= 8
			&& IsOpenLand(t) && t.IsAllowCities() && t.continent == ours.location.continent));
		us.knownTechs.Add(Unit("Longbowman").requiredTech.id);
		Station(ours.location, "Longbowman", 6);
		await Conquest.PlayTurn(us, gameData);
		Assert.True(Conquest.IsVictim(us, them));
		Assert.Equal(0, Conquest.WalkToFront(us, ours));
		Assert.InRange(Conquest.WalkToFront(us, behind), 3, 20);
	}

	// So the town near the front makes the soldiers, even if one far behind makes
	// a little more.
	[Theory]
	[InlineData("NearBuilds=0", false)]
	[InlineData("NearBuilds=0.3", true)]
	public async Task TheTownsNearTheFrontMakeTheArmy(string near, bool expected) {
		(City ours, City theirs) = AtWarNear(3, 4, "Warrior", 1);
		City behind = Found(us, ours.location.GetTilesWithinRankDistance(6).First(t => t.DistanceTo(ours.location) == 6 && t.DistanceTo(theirs.location) >= 8
			&& IsOpenLand(t) && t.IsAllowCities() && t.continent == ours.location.continent), 6);
		us.knownTechs.Add(Unit("Longbowman").requiredTech.id);
		Station(ours.location, "Longbowman", 6);
		await Conquest.PlayTurn(us, gameData);
		// One of the two makes enough for the whole army.
		AdvancedTuning.Override("ArmyShields=0.1," + near);
		Empire empire = Empire.Refresh(us);
		BuildPlanner.Plan plan = new(empire);
		Assert.InRange(empire[behind].shields, empire[ours].shields * .5, empire[ours].shields * 2);
		Assert.True(plan.BuildsArmy(ours) != plan.BuildsArmy(behind));
		Assert.Equal(expected || empire[ours].shields > empire[behind].shields, plan.BuildsArmy(ours));
	}

	// A war with few towns left to take in it doesn't keep us from another.
	[Theory]
	[InlineData(true, 0, true)]
	[InlineData(true, 1, false)]
	[InlineData(false, 1, true)]
	public void AWarNearlyWonLeavesRoomForAnother(bool begun, int few, bool busy) {
		AtWarNear(4, 3, "Spearman", 1);
		AdvancedTuning.Override("FewCities=" + few);
		Assert.Equal(busy, Conquest.KeepsBusy(us, new Conquest.War { enemy = them, atWar = begun }));
	}

	// Five Knights of ours, and a town with Barracks that far away by road where
	// they could become Cavalry.
	private City KnightsAndAnArsenal(int distance, int gold) {
		Tile home = Site(t => t.GetTilesWithinRankDistance(distance + 3).Count(IsOpenLand) > 80);
		Found(us, home, 6);
		City arsenal = FoundAt(us, home, distance, 3);
		foreach (MapUnit u in us.units.ToList()) {
			u.RemoveFromPlay();
		}
		arsenal.AddBuilding(Building("Barracks"));
		UnitPrototype cavalry = Unit("Cavalry");
		us.knownTechs.Add(cavalry.requiredTech.id);
		foreach ((Resource goods, Tile t) in cavalry.requiredResources.Zip(home.neighbors.Values.Where(t => t.IsLand() && !t.HasCity()))) {
			t.Resource = goods;
			us.knownTechs.Add(goods.Prerequisite);
		}
		TerrainImprovement road = gameData.terrainImprovements.First(ti => ti.key == Tile.TileOverlays.ROAD);
		foreach (Tile t in home.GetTilesWithinRankDistance(distance).Where(t => t.IsLand())) {
			t.overlays.Add(road);
		}
		gameData.UpdateTileOwners();
		gameData.InvalidateCachedTradeNetwork();
		Station(home, "Infantry", 1);
		Station(arsenal.location, "Infantry", 1);
		Station(home, "Knight", 5);
		// Riflemen are what the soldiers of the day have to beat.
		Found(them, Site(t => t.DistanceTo(home) > 30), 3);
		them.knownTechs.Add(Unit("Rifleman").requiredTech.id);
		us.gold = gold;
		gameData.turn = 150;
		Empire.Refresh(us);
		return arsenal;
	}

	// Soldiers with nothing to do walk to a town with Barracks for better
	// weapons, as many as we have the gold for, at peace too.
	[Theory]
	[InlineData(1, 1, 1000, 5)]
	[InlineData(1, 1, 0, 4)]
	[InlineData(1, 0, 1000, 0)]
	[InlineData(0, 1, 1000, 0)]
	public async Task IdleSoldiersFetchBetterWeapons(int rearm, int atPeace, int gold, int most) {
		City arsenal = KnightsAndAnArsenal(3, gold);
		AdvancedTuning.Override($"Rearm={rearm},ArmsAtPeace={atPeace}");
		await Conquest.PlayTurn(us, gameData);
		int rearming = us.units.Count(u => u.unitType.name == "Knight" && Conquest.IsRearming(us, u));
		Assert.InRange(rearming, Math.Min(1, most), most);
		Assert.True(gold == 0 || rearming == most, $"{rearming}");
		// They have a road there, and pay when they arrive.
		Assert.Equal(rearming, arsenal.location.unitsOnTile.Count(u => u.unitType.name == "Knight"));
		BudgetPlanner.Spend(us, gameData);
		Assert.Equal(gold > 0 ? most : 0, us.units.Count(u => u.unitType.name == "Cavalry"));
	}

	// Those who need more than a turn for it aren't sent elsewhere meanwhile.
	[Fact]
	public async Task SoldiersOnTheirWayToBetterWeaponsKeepWalking() {
		City arsenal = KnightsAndAnArsenal(8, 1000);
		List<MapUnit> knights = us.units.Where(u => u.unitType.name == "Knight").ToList();
		await Conquest.PlayTurn(us, gameData);
		Assert.All(knights, u => Assert.NotEqual(arsenal.location, u.location));
		Assert.All(knights, u => Assert.IsType<WarCampaign.MemberAI>(u.currentAI));
		NextTurn();
		await Conquest.PlayTurn(us, gameData);
		Assert.All(knights, u => Assert.Equal(arsenal.location, u.location));
		BudgetPlanner.Spend(us, gameData);
		Assert.All(knights, u => Assert.Equal("Cavalry", u.unitType.name));
		// With their new weapons they are free for anything else.
		NextTurn();
		await Conquest.PlayTurn(us, gameData);
		Assert.DoesNotContain(knights, u => Conquest.IsRearming(us, u) || u.currentAI is WarCampaign.MemberAI);
	}

	// Whether a civ is one to pick a war with depends on its army beside ours,
	// not on how big it is.
	[Theory]
	[InlineData(30, 1, false)]
	[InlineData(4, 12, true)]
	public void TheArmiesDecideWhomWeFight(int soldiers, int citizens, bool tooStrong) {
		Tile home = Site(t => t.GetTilesWithinRankDistance(6).Count(IsOpenLand) > 100);
		Found(us, home, citizens);
		us.tileKnowledge.AddTilesToKnown(FoundAt(them, home, 5, 6).location);
		foreach (MapUnit u in us.units.Concat(them.units).ToList()) {
			u.RemoveFromPlay();
		}
		us.knownTechs.Add(Unit("Longbowman").requiredTech.id);
		Strengthen(us, soldiers);
		Strengthen(them, 10);
		gameData.turn = 200;
		AdvancedTuning.Override("BuildUp=0");
		Empire.Refresh(us);
		Assert.Equal(tooStrong, Conquest.IsTooStrong(us, them));
	}

	// An army with nothing to attack wants less of an edge the longer it stands
	// idle: it only gets older.
	[Theory]
	[InlineData("Restless=0.04", false)]
	[InlineData("Restless=0", true)]
	public async Task AnIdleArmyBeginsAWarWithLessOfAnEdge(string restless, bool tooStrong) {
		Found(us, Site(), 6);
		Found(them, Site(), 6);
		Strengthen(us, 13);
		Strengthen(them, 10);
		gameData.turn = 120;
		AdvancedTuning.Override(restless);
		Assert.True(Conquest.IsTooStrong(us, them));
		for (int turn = 0; turn < 12; ++turn) {
			await Conquest.PlayTurn(us, gameData);
			NextTurn();
		}
		Assert.Equal(tooStrong, Conquest.IsTooStrong(us, them) && !AtWar(us, them));
	}

	// Whoever attacks a civ with a protection pact fights its partner too.
	[Theory]
	[InlineData(false, false)]
	[InlineData(true, true)]
	public void ACivsProtectorCountsWithIt(bool pact, bool tooStrong) {
		Found(us, Site(), 6);
		Found(them, Site(), 6);
		Found(third, Site(), 6);
		Strengthen(us, 20);
		Strengthen(them, 10);
		Strengthen(third, 10);
		gameData.turn = 120;
		if (pact) {
			Pacts.SignMutualProtectionPact(gameData, them, third);
		}
		Assert.Equal(tooStrong, Conquest.IsTooStrong(us, them));
	}

	// Of two rivals as near and as weak, the one with more cities elsewhere is
	// attacked: what it loses to us it can't win the game with.
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task TheBiggestRivalIsTheOneToConquer(bool second) {
		Tile home = Site(t => t.GetTilesWithinRankDistance(8).Count(IsOpenLand) > 120);
		Found(us, home, 6);
		Player[] rivals = [them, third];
		foreach (Player p in rivals) {
			us.tileKnowledge.AddTilesToKnown(FoundAt(p, home, 5, 4).location);
			DeclareWar(us, p, false, gameData.turn);
		}
		Player big = rivals[second ? 1 : 0];
		for (int i = 0; i < 4; ++i) {
			Found(big, Site(t => t.DistanceTo(home) > 25), 10);
		}
		foreach (MapUnit u in them.units.Concat(third.units).ToList()) {
			u.RemoveFromPlay();
		}
		us.knownTechs.Add(Unit("Longbowman").requiredTech.id);
		Station(home, "Longbowman", 12);
		gameData.turn = 100;
		await Conquest.PlayTurn(us, gameData);
		Assert.Equal([!second, second], rivals.Select(p => Conquest.IsVictim(us, p)));
	}

	// The better our weapons are against what guards their towns, the less of an
	// edge in numbers a war takes, and the more the worse they are.
	[Theory]
	[InlineData("Spearman", 1, false)]
	[InlineData("Spearman", 0, true)]
	[InlineData("Infantry", 1, true)]
	public void GoodWeaponsNeedLessOfAnEdge(string garrison, int care, bool tooStrong) {
		(City ours, City _) = AtWarNear(4, 3, garrison, 6);
		us.knownTechs.Add(Unit("Longbowman").requiredTech.id);
		// Garrisons we don't see are judged by what the civ can build.
		them.knownTechs.Clear();
		them.knownTechs.Add(Unit(garrison).requiredTech.id);
		while (us.CalculateMilitaryStrength() < 1.4 * them.CalculateMilitaryStrength()) {
			Station(ours.location, "Warrior", 1);
		}
		AdvancedTuning.Override("QualityEdge=" + care);
		Assert.Equal(tooStrong, Conquest.IsTooStrong(us, them));
	}

	// More cities for us, far from the others.
	private void FoundMore(int count) {
		for (int i = 0; i < count; ++i) {
			Found(us, Site(t => t.GetTilesWithinRankDistance(3).All(IsOpenLand)));
		}
	}

	// A great leader forms an army with the soldiers at hand, and the army goes
	// on attacking until the city is taken: one defender after the other.
	[Fact]
	public async Task ALeadersArmyTakesACityByItself() {
		(City ours, City theirs) = AtWarNear(2, 4, "Spearman", 3);
		FoundMore(3);
		Station(ours.location, "Cavalry", 3);
		Station(ours.location, "Leader", 1);
		await Conquest.PlayTurn(us, gameData);
		MapUnit army = Assert.Single(us.units, u => u.IsArmy());
		Assert.Equal(3, army.PassengerCount());
		Assert.DoesNotContain(us.units, u => u.IsLeader());
		Assert.Equal(us, theirs.owner);
		Assert.True(us.hasVictoriousArmy);
	}

	// It doesn't throw itself at a garrison that would likely beat it.
	[Fact]
	public async Task AnArmyLeavesAStrongGarrisonAlone() {
		(City ours, City theirs) = AtWarNear(2, 8, "Infantry", 4);
		FoundMore(3);
		Station(ours.location, "Knight", 3);
		Station(ours.location, "Leader", 1);
		await Conquest.PlayTurn(us, gameData);
		MapUnit army = Assert.Single(us.units, u => u.IsArmy());
		Assert.Equal(army.CompositeMaxHitPoints(), army.CompositeHitPoints());
		Assert.Equal(them, theirs.owner);
	}

	private MapUnit[] Riders(City at, int count) {
		Station(at.location, "Cavalry", count);
		return at.location.unitsOnTile.Where(u => u.unitType.name == "Cavalry").ToArray();
	}

	// An elite, who may bring us a great leader, leaves the first blow to others
	// though it is the strongest, and takes the fight that is nearly won.
	[Theory]
	[InlineData(1)]
	[InlineData(0)]
	public void AnEliteTakesTheFightThatIsNearlyWon(int care) {
		(City ours, City theirs) = AtWarNear(2, 4, "Infantry", 1);
		FoundMore(3);
		MapUnit[] riders = Riders(ours, 2);
		MapUnit elite = riders[1], guard = theirs.location.unitsOnTile.Single();
		elite.experienceLevel = gameData.experienceLevels.MaxBy(l => l.baseHitPoints);
		elite.hitPointsRemaining = elite.maxHitPoints;
		AdvancedTuning.Override("EliteCare=" + care);

		Assert.Equal(care == 1, Conquest.MayLead(us, elite));
		Assert.False(Conquest.MayLead(us, riders[0]));
		Assert.Equal(riders[1 - care], Conquest.NextUp(us, [riders[1], riders[0]], theirs.location));
		guard.hitPointsRemaining = 1;
		Assert.Equal(elite, Conquest.NextUp(us, [riders[1], riders[0]], theirs.location));
		// It has brought us one already: no more care is needed.
		guard.hitPointsRemaining = guard.maxHitPoints;
		elite.hasProducedLeader = true;
		Assert.False(Conquest.MayLead(us, elite));
		Assert.Equal(elite, Conquest.NextUp(us, [riders[1], riders[0]], theirs.location));
	}

	private void Govern(string name) => us.government = gameData.governments.First(g => g.name == name);

	// The golden age begins with the first victory of a unit of our own kind, so
	// that goes first where it would likely win, though others would be surer to.
	[Theory]
	[InlineData(1, true)]
	[InlineData(0, false)]
	public async Task AUnitOfOurOwnKindGoesFirstToStartOurGoldenAge(int golden, bool expected) {
		(City ours, City theirs) = AtWarNear(2, 4, "Warrior", 1);
		Govern("Monarchy");
		Station(ours.location, "Cavalry", 5);
		Station(ours.location, "Rider", 1);
		AdvancedTuning.Override("Golden=" + golden);
		Random dice = C7GameData.GameData.rng;
		C7GameData.GameData.rng = new LuckyDice();
		try {
			await Conquest.PlayTurn(us, gameData);
		} finally {
			C7GameData.GameData.rng = dice;
		}
		Assert.Equal(us, theirs.owner);
		Assert.Equal(expected, us.InGoldenAge);
	}

	// Every roll is the attacker's.
	private sealed class LuckyDice : Random {
		protected override double Sample() => 0;
	}

	// Cities build a few of them once there is a war to win, but not under
	// Despotism, which takes much of a golden age away, nor once we have had it.
	[Fact]
	public void AFewUnitsOfOurOwnKindAreBuiltForTheGoldenAge() {
		(City ours, _) = AtWarNear(3, 4, "Warrior", 1);
		UnitPrototype javelin = Unit("Javelin Thrower");
		float Worth(string kind = "Javelin Thrower", int building = 0) => Conquest.HeraldWorth(Empire.Refresh(us), Empire.Of(us).cities.First(c => c.city == ours), Unit(kind), building);
		Govern("Despotism");
		Assert.Equal(0, Worth());
		Govern("Monarchy");
		float worth = Worth();
		Assert.InRange(worth, javelin.shieldCost, 100 * javelin.shieldCost);
		Assert.Equal(0, Worth("Archer"));
		// Hoplites win when attacked, if at all: they aren't built for this.
		Assert.Equal(0, Worth("Hoplite"));
		Assert.Equal(0, Worth(building: 3));
		Station(ours.location, "Javelin Thrower", 1);
		MapUnit own = us.units.Single(u => u.unitType == javelin);
		Assert.True(Conquest.KeepsAsHerald(own));
		// Those overseas can't help here: they count neither for this one, which
		// would lose its type, nor for the next.
		Station(gameData.map.tiles.First(t => IsOpenLand(t) && t.continent != ours.location.continent), "Javelin Thrower", 3);
		Assert.True(Conquest.KeepsAsHerald(own));
		Assert.True(Worth() > 0);
		// Better weapons that can't be used against anyone are none.
		Assert.False(Conquest.StaysSoldier(Unit("Chasqui Scout"), Unit("Explorer")));
		Assert.True(Conquest.StaysSoldier(Unit("Horseman"), Unit("Knight")));
		Assert.True(Conquest.StaysSoldier(Unit("Catapult"), Unit("Trebuchet")));
		Assert.True(Conquest.GoldenTechWorth(Empire.Refresh(us), Unit("Rider")) > Conquest.GoldenTechWorth(Empire.Of(us), Unit("Hoplite")));
		Station(ours.location, "Javelin Thrower", 2);
		Assert.Equal(0, Worth());
		us.hadGoldenAge = true;
		Assert.False(Conquest.KeepsAsHerald(own));
		Assert.Equal(0, Conquest.GoldenTechWorth(Empire.Refresh(us), Unit("Rider")));
	}

	// Once an army has won, one city builds the Military Academy, the most
	// productive one, and armies after that.
	[Fact]
	public void TheBestCityMakesTheArmies() {
		(City ours, City theirs) = AtWarNear(6, 4, "Spearman", 1);
		FoundMore(8);
		us.knownTechs.UnionWith(gameData.techs.Select(t => t.id));
		us.hasVictoriousArmy = true;
		Building academy = gameData.Buildings.First(b => b.allowsBuildArmy);
		float?[] Worth(IProducible item) => Empire.Refresh(us).cities.Select(c => Conquest.WorthForArmies(Empire.Of(us), c, item)).ToArray();
		Assert.Single(Worth(academy), w => w > 0);
		City best = Empire.Of(us).cities.First(c => Conquest.WorthForArmies(Empire.Of(us), c, academy) > 0).city;
		Assert.Equal(Empire.Of(us).cities.Max(c => c.shields), Empire.Of(us)[best].shields);
		// With nobody to fight in it an army is no use.
		UnitPrototype army = Unit("Army");
		best.AddBuilding(academy);
		Assert.All(Worth(army), w => Assert.Equal(0, w));
		Station(ours.location, "Cavalry", 8);
		Assert.True(Conquest.WorthForArmies(Empire.Refresh(us), Empire.Of(us)[best], army) > 0);
	}

	// The Forbidden Palace is for one city alone: the one where it saves all of
	// ours the most, far from the Palace and among others, or one near that
	// which has it standing much sooner.
	[Fact]
	public void TheForbiddenPalaceGoesWhereItSavesMost() {
		Building palace = Building("Forbidden Palace");
		Tile home = gameData.map.tiles.Last(t => IsOpenLand(t) && t.IsAllowCities() && t.GetTilesWithinRankDistance(6).Count(IsOpenLand) > 80);
		City capital = Found(us, home, 6);
		List<City> near = [FoundAt(us, home, 3, 4), FoundAt(us, home, 5, 4)];
		List<City> far = new();
		for (int i = 0; i < 5; ++i) {
			far.Add(Found(us, Site(t => t.DistanceTo(home) > 20), 4));
		}
		Assert.True(capital.IsCapital());
		foreach (City c in us.cities) {
			c.CalculateCorruption(gameData);
		}

		float[] Worths(List<City> cities) {
			Empire empire = Empire.Refresh(us);
			BuildPlanner.Plan plan = new(empire);
			return cities.Select(c => plan.WorthOf(empire[c], palace)).ToArray();
		}
		Assert.All(Worths(near), w => Assert.Equal(0, w));
		Assert.Single(Worths(far), w => w > 0);
		City best = far[Array.FindIndex(Worths(far), w => w > 0)];

		// Another that has most of the shields already is as good a place.
		City quick = far.Where(c => c != best).MinBy(c => c.location.DistanceTo(best.location));
		quick.SetStoredShields(150);
		Assert.Equal(quick, SecondCentre.Best(Empire.Refresh(us), palace, 1).Value.city.city);
	}

	// Gold that would only pile up buys what brings less for it, but not while
	// science could use it or while there is little more than we keep.
	[Theory]
	[InlineData(0.3, 1000, true, true)]
	[InlineData(2.5, 1000, true, false)]
	[InlineData(0.3, 1000, false, false)]
	[InlineData(0.3, 40, true, false)]
	public void IdleGoldIsSpent(double least, int gold, bool allScience, bool spent) {
		gameData.turn = 100;
		Govern("Republic");
		City ours = Found(us, Site(), 5);
		AdvancedTuning.Override("IdleGold=" + least.ToString(System.Globalization.CultureInfo.InvariantCulture));
		BuildPlanner.PlayTurn(us);
		ours.SetStoredShields(1);
		us.gold = gold;
		us.luxuryRate = 0;
		us.scienceRate = allScience ? us.maxRate : us.maxRate - 3;
		us.taxRate = 10 - us.scienceRate;
		BudgetPlanner.Spend(us, gameData);
		Assert.Equal(spent, ours.hurriedThisTurn);
	}

	////////////////////////////////////////////////////////////////////////
	// What a human would take from us

	// A new turn: our units can move again.
	private void NextTurn() {
		++gameData.turn;
		foreach (MapUnit u in us.units) {
			u.movementPoints.reset(u.MaxMovementPoints());
		}
	}

	private static bool CanDefend(MapUnit u) => u.CanDefendOnLand() && !u.IsLoaded();

	// The siege engines anyone could walk up to and take tonight.
	private List<MapUnit> BareGuns() => us.units.Where(g => g.unitType.bombard > 0 && !CanDefend(g) && g.location.cityAtTile == null && !g.location.unitsOnTile.Exists(CanDefend)
		&& gameData.players.Where(p => p != us).SelectMany(p => p.units).Any(u => u.CanAttack() && u.location.DistanceTo(g.location) <= u.MaxMovementPoints())).ToList();

	// Our second town, so far from the first and not nearer to theirs.
	private City SecondTown(City first, City theirs, int distance) => Found(us, first.location.GetTilesWithinRankDistance(distance).First(t => t.DistanceTo(first.location) == distance
		&& t.IsAllowCities() && !t.HasCity() && t.unitsOnTile.Count == 0 && t.continent == first.location.continent && t.DistanceTo(theirs.location) >= first.location.DistanceTo(theirs.location)), 3);

	// With a person in the game, siege engines with nothing to do don't pile up in
	// a town by the border that one or two soldiers hold: those beyond what they
	// can answer for go to the next town that is safe, at peace too.
	[Theory]
	[InlineData(false, 1, 9)]
	[InlineData(true, 1, 1)]
	[InlineData(true, 3, 5)]
	[InlineData(true, 6, 9)]
	public async Task SiegeEnginesDontPileUpInAWeakTown(bool person, int soldiers, int stay) {
		ThePlayersAreAllAIs(but: person ? them : null);
		Tile home = Site(t => t.GetTilesWithinRankDistance(8).Count(IsOpenLand) > 120);
		City ours = Found(us, home, 5), theirs = FoundAt(them, home, 4, 4);
		foreach (MapUnit u in us.units.Concat(them.units).ToList()) {
			u.RemoveFromPlay();
		}
		City behind = Found(us, home.GetTilesWithinRankDistance(7).First(t => t.DistanceTo(home) >= 4 && t.DistanceTo(theirs.location) >= 8 && t.IsAllowCities() && IsOpenLand(t) && t.continent == home.continent), 3);
		foreach (Tile t in gameData.map.tiles) {
			us.tileKnowledge.AddTilesToKnown(t, false);
		}
		gameData.UpdateTileOwners();
		Station(home, "Pikeman", soldiers);
		Station(home, "Trebuchet", 9);
		Station(behind.location, "Pikeman", 1);
		foreach (Tile t in gameData.map.tiles.Where(t => t.IsLand() && t.DistanceTo(behind.location) < t.DistanceTo(theirs.location) && t.DistanceTo(home) <= 8 && !t.HasCity())) {
			t.overlays.Add(gameData.terrainImprovements.First(ti => ti.key == Tile.TileOverlays.ROAD));
		}
		gameData.turn = 150;
		for (int i = 0; i < 4; ++i) {
			await Conquest.PlayTurn(us, gameData);
			NextTurn();
		}
		Assert.Equal(stay, home.unitsOnTile.Count(u => u.unitType.name == "Trebuchet"));
		Assert.Equal(9, us.units.Count(u => u.unitType.name == "Trebuchet" && u.location.cityAtTile?.owner == us));
	}

	// We have been everywhere, and see who is in our own land, which goes four
	// tiles out from the city.
	private void SeeAllAbout(City city) {
		city.perPlayerCulture[us] = 1000;
		gameData.UpdateTileOwners();
		foreach (Tile t in gameData.map.tiles) {
			us.tileKnowledge.AddTilesToKnown(t, false);
		}
		us.tileKnowledge.RecomputeActiveTiles();
	}

	// Siege engines can't defend themselves. However long the way, they spend no
	// night where a foreign soldier could come and take them: neither an enemy's
	// nor one of a civ at peace with us, which may declare war for them.
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task SiegeEnginesSpendNoNightWhereTheyCouldBeTaken(bool enemies) {
		(City ours, City theirs) = AtWarNear(6, 4, "Infantry", 4);
		SeeAllAbout(ours);
		City second = SecondTown(ours, theirs, 5);
		gameData.SpawnUnit(us, Unit("Infantry"), second.location);
		// The strangers stand between our towns.
		Tile between = ours.location.GetTilesWithinRankDistance(3).First(t => IsOpenLand(t) || t.OwningPlayer() == us && !t.HasCity() && t.unitsOnTile.Count == 0
			&& t.DistanceTo(ours.location) == 3 && t.DistanceTo(second.location) <= 3);
		for (int i = 0; i < 3; ++i) {
			gameData.SpawnUnit(enemies ? them : third, Unit("Cavalry"), between);
		}
		Station(ours.location, "Cannon", 4);
		Station(second.location, "Cannon", 4);
		Station(ours.location, "Cavalry", 6);
		for (int turn = 0; turn < 8; ++turn) {
			await Conquest.PlayTurn(us, gameData);
			Assert.Empty(BareGuns());
			NextTurn();
		}
	}

	// Those that were left in the field come home, or a soldier goes to stand by
	// them.
	[Fact]
	public async Task SiegeEnginesLeftInTheFieldAreLookedAfter() {
		(City ours, City theirs) = AtWarNear(6, 4, "Infantry", 4);
		SeeAllAbout(ours);
		Tile StrangersAt(Tile field) => field.GetTilesWithinRankDistance(2).Find(t => t.DistanceTo(field) == 2 && t.IsLand() && t.OwningPlayer() == us && t.DistanceTo(ours.location) >= 2 && t.unitsOnTile.Count == 0);
		Tile field = ours.location.GetTilesWithinRankDistance(3).First(t => t.DistanceTo(ours.location) == 3 && t.IsLand() && t.continent == ours.location.continent
			&& t.DistanceTo(theirs.location) >= 4 && StrangersAt(t) != null);
		Station(field, "Cannon", 2);
		Station(ours.location, "Infantry", 3);
		gameData.SpawnUnit(third, Unit("Cavalry"), StrangersAt(field));
		us.tileKnowledge.RecomputeActiveTiles();
		Assert.Equal(2, BareGuns().Count);
		// (Infantry get there on the second day.)
		await Conquest.PlayTurn(us, gameData);
		NextTurn();
		await Conquest.PlayTurn(us, gameData);
		Assert.Empty(BareGuns());
		for (int turn = 0; turn < 4; ++turn) {
			NextTurn();
			await Conquest.PlayTurn(us, gameData);
			Assert.Empty(BareGuns());
		}
		Assert.All(us.units.Where(u => u.unitType.name == "Cannon"), g => Assert.Equal(ours, g.location.cityAtTile));
	}

	// A scout goes alone: he isn't called home every evening.
	[Fact]
	public async Task AScoutIsNotCalledHome() {
		(City ours, City theirs) = AtWarNear(6, 4, "Infantry", 4);
		SeeAllAbout(ours);
		Tile field = ours.location.GetTilesWithinRankDistance(3).First(t => t.DistanceTo(ours.location) == 3 && t.IsLand() && t.continent == ours.location.continent
			&& t.DistanceTo(theirs.location) >= 4);
		Station(field, "Scout", 1);
		Station(field, "Cannon", 1);
		Station(ours.location, "Infantry", 3);
		us.tileKnowledge.RecomputeActiveTiles();
		await Conquest.PlayTurn(us, gameData);
		Assert.Equal(field, us.units.First(u => u.unitType.name == "Scout").location);
	}

	// When they have fired and can't move, those who stand by them stay: not just
	// the best soldier by its name, who may be all but dead.
	[Fact]
	public async Task SiegeEnginesKeepSoundDefendersAboutThem() {
		(City ours, City theirs) = AtWarNear(6, 4, "Infantry", 4);
		SeeAllAbout(ours);
		Tile field = ours.location.GetTilesWithinRankDistance(3).First(t => t.DistanceTo(ours.location) == 3 && t.IsLand() && !t.HasCity() && t.unitsOnTile.Count == 0 && t.continent == ours.location.continent && t.DistanceTo(theirs.location) >= 4);
		Station(field, "Cannon", 8);
		Station(field, "Infantry", 1);
		field.unitsOnTile.Single(CanDefend).hitPointsRemaining = 1;
		Station(field, "Rifleman", 3);
		Tile near = field.GetTilesWithinRankDistance(2).First(t => t.DistanceTo(field) == 2 && t.IsLand() && !t.HasCity() && t.unitsOnTile.Count == 0 && t.DistanceTo(ours.location) >= 2);
		for (int i = 0; i < 3; ++i) {
			gameData.SpawnUnit(them, Unit("Cavalry"), near);
		}
		us.tileKnowledge.RecomputeActiveTiles();
		foreach (MapUnit gun in us.units.Where(u => u.unitType.name == "Cannon")) {
			gun.movementPoints.onConsumeAll();
		}
		for (int turn = 0; turn < 5; ++turn) {
			await Conquest.PlayTurn(us, gameData);
			Assert.All(us.units.Where(g => g.unitType.name == "Cannon" && g.location.cityAtTile == null), g => Assert.Contains(g.location.unitsOnTile, u => u.owner == us && CanDefend(u) && u.hitPointsRemaining >= 3));
			NextTurn();
		}
	}

	// In a war a soldier with nothing else to do stands by the workers an enemy
	// could come for tonight.
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task SoldiersStandByTheWorkersNearTheFront(bool war) {
		(City ours, City _) = AtWarNear(6, 4, "Infantry", 1);
		SeeAllAbout(ours);
		if (!war) {
			SignPeaceAfterWar(us, them, gameData);
		}
		Station(ours.location, "Infantry", 2);
		Tile field = ours.location.neighbors.Values.First(t => t.IsLand() && !t.HasCity());
		gameData.SpawnUnit(us, Unit("Worker"), field);
		gameData.SpawnUnit(them, Unit("Cavalry"), field.GetTilesWithinRankDistance(2).First(t => t.DistanceTo(field) == 2 && t.IsLand() && !t.HasCity() && t.unitsOnTile.Count == 0));
		us.tileKnowledge.RecomputeActiveTiles();
		await Conquest.CoverWorkers(us);
		Assert.Equal(war, field.unitsOnTile.Exists(CanDefend));
		Assert.Contains(ours.location.unitsOnTile, CanDefend);
	}

	// An army can take in soldiers only in the city it was made in, before it
	// leaves it: it waits there for the third.
	[Fact]
	public async Task AnArmyDoesNotLeaveBeforeItIsFull() {
		(City ours, City theirs) = AtWarNear(2, 4, "Spearman", 2);
		FoundMore(3);
		Station(ours.location, "Cavalry", 2);
		Station(ours.location, "Leader", 1);
		// The third is two days away.
		Tile field = ours.location.GetTilesWithinRankDistance(5).First(t => t.DistanceTo(ours.location) == 5 && IsOpenLand(t) && t.continent == ours.location.continent && t.DistanceTo(theirs.location) > 4);
		us.tileKnowledge.AddTilesToKnown(field);
		Station(field, "Cavalry", 1);
		await Conquest.PlayTurn(us, gameData);
		MapUnit army = Assert.Single(us.units, u => u.IsArmy());
		Assert.Equal((2, ours.location), (army.PassengerCount(), army.location));
		Assert.Equal(them, theirs.owner);
		for (int turn = 0; turn < 4 && theirs.owner == them; ++turn) {
			Assert.True(army.location == ours.location || army.PassengerCount() == 3);
			NextTurn();
			await Conquest.PlayTurn(us, gameData);
		}
		Assert.Equal(3, army.PassengerCount());
		Assert.Equal(us, theirs.owner);
	}

	// Not even with its first soldier hurt and an enemy near, unless the town may
	// well fall. (Armies were taken to a safer town on the day they were formed,
	// and had a single soldier for the rest of the game.)
	[Theory]
	[InlineData(1, true)]
	[InlineData(14, false)]
	public async Task AHurtArmyIsFilledBeforeItLeaves(int enemies, bool stays) {
		(City ours, City theirs) = AtWarNear(6, 4, "Infantry", 4);
		SeeAllAbout(ours);
		City behind = SecondTown(ours, theirs, 3);
		gameData.SpawnUnit(us, Unit("Infantry"), behind.location);
		FoundMore(2);
		Station(ours.location, "Cavalry", 1);
		ours.location.unitsOnTile.First(u => u.unitType.name == "Cavalry").hitPointsRemaining = 1;
		Station(ours.location, "Leader", 1);
		// The others are two days away.
		bool IsFree(Tile t) => t.IsLand() && !t.IsImpassable() && !t.HasCity() && t.unitsOnTile.Count == 0 && t.continent == ours.location.continent;
		Station(ours.location.GetTilesWithinRankDistance(6).First(t => t.DistanceTo(ours.location) is 5 or 6 && IsFree(t) && t.DistanceTo(theirs.location) > 6), "Cavalry", 2);
		Tile near = ours.location.GetTilesWithinRankDistance(2).First(t => t.DistanceTo(ours.location) == 2 && IsFree(t) && t.DistanceTo(behind.location) > 2);
		for (int i = 0; i < enemies; ++i) {
			gameData.SpawnUnit(them, Unit(enemies > 1 ? "Tank" : "Cavalry"), near);
		}
		us.tileKnowledge.RecomputeActiveTiles();
		await Conquest.PlayTurn(us, gameData);
		MapUnit army = Assert.Single(us.units, u => u.IsArmy());
		Assert.Equal(stays, army.location == ours.location);
		Assert.Equal(1, army.PassengerCount());
		if (stays) {
			for (int turn = 0; turn < 3; ++turn) {
				NextTurn();
				await Conquest.PlayTurn(us, gameData);
			}
			Assert.Equal(3, army.PassengerCount());
		}
	}

	// Nor is one made where there is nobody to fill it.
	[Fact]
	public async Task ALeaderWaitsForSoldiers() {
		(City ours, City _) = AtWarNear(2, 4, "Spearman", 2);
		FoundMore(3);
		Station(ours.location, "Cavalry", 1);
		Station(ours.location, "Leader", 1);
		await Conquest.PlayTurn(us, gameData);
		Assert.DoesNotContain(us.units, u => u.IsArmy());
		Assert.Single(us.units, u => u.IsLeader());
	}

	// A worker whom an enemy could catch goes where it is safest tonight, not
	// just to the nearest town: an empty one falls with whoever is in it.
	[Fact]
	public void AWorkerGoesWhereItIsSafest() {
		(City ours, City theirs) = AtWarNear(6, 4, "Infantry", 1);
		SeeAllAbout(ours);
		City empty = SecondTown(ours, theirs, 2);
		Tile field = ours.location.neighbors.Values.First(t => t.IsLand() && !t.HasCity() && t.DistanceTo(empty.location) == 1);
		MapUnit worker = gameData.SpawnUnit(us, Unit("Worker"), field);
		Assert.Null(Conquest.ShelterFor(us, worker));
		Tile near = field.GetTilesWithinRankDistance(2).First(t => t.DistanceTo(field) == 2 && t.IsLand() && !t.HasCity() && t.unitsOnTile.Count == 0);
		gameData.SpawnUnit(them, Unit("Cavalry"), near);
		++gameData.turn;
		Assert.Equal(ours.location, Conquest.ShelterFor(us, worker)?.destination);
	}

	////////////////////////////////////////////////////////////////////////
	// Overseas

	// Once an island is ours the soldiers who took it have nothing left to do
	// there: ships bring them home, but for a guard.
	[Fact]
	public async Task SoldiersAreFetchedFromAnIslandTheyHaveTaken() {
		(Tile home, City island) = AnIslandOfOurs();
		await TheCavalryComesHome(home);
		Assert.Contains(island.location.unitsOnTile, CanDefend);
	}

	// Nor do they stay if the island's last town but ours falls to them only now:
	// they once gathered in our town there to sail to that very town.
	[Fact]
	public async Task SoldiersAreFetchedOnceTheyHaveTakenTheIslandsLastTown() {
		(Tile home, City island) = AnIslandOfOurs(roomForTwo: true);
		City last = Found(them, island.location.GetTilesWithinRankDistance(3).First(t => IsTownSite(t) && t.continent == island.location.continent && t.DistanceTo(island.location) >= 2), 3);
		foreach (MapUnit u in them.units.ToList()) {
			u.RemoveFromPlay();
		}
		gameData.SpawnUnit(them, Unit("Warrior"), last.location).Fortify();
		foreach (Tile t in island.location.GetTilesWithinRankDistance(5).Where(t => t != Tile.NONE)) {
			us.tileKnowledge.AddTilesToKnown(t);
		}
		DeclareWar(us, them, false, gameData.turn);
		await TheCavalryComesHome(home, guards: 1);
		Assert.Equal(us, last.location.cityAtTile?.owner);
	}

	// A game saved with such a convoy lets its soldiers go home too.
	[Fact]
	public async Task AConvoyBoundForItsOwnPortIsDissolved() {
		(Tile home, City island) = AnIslandOfOurs();
		SaveConvoy convoy = new() { target = island.id, port = island.id, water = new TileLocation(island.location), returning = true, since = gameData.turn, units = us.units.Where(u => u.unitType.name == "Cavalry").Select(u => u.id).ToList() };
		Conquest.Restore(us, gameData, new SaveConquest { convoys = [convoy] });
		await TheCavalryComesHome(home);
	}

	private static bool IsTownSite(Tile t) => IsOpenLand(t) && t.IsAllowCities();

	// Our two towns at home with a Transport, and an island town with nine
	// Cavalry; if need be with room for another town near it. (No island of the
	// test map has that: a piece of the coast far away stands for one.)
	private (Tile home, City island) AnIslandOfOurs(bool roomForTwo = false) {
		bool IsPort(Tile t) => IsTownSite(t) && t.NeighborsOcean();
		Tile home = gameData.map.tiles.Where(IsPort).GroupBy(t => t.continent).OrderByDescending(g => g.Count()).First().First();
		Found(us, home, 6);
		foreach (MapUnit u in us.units.ToList()) {
			u.RemoveFromPlay();
		}
		Found(us, home.GetTilesWithinRankDistance(5).First(t => t.DistanceTo(home) >= 3 && t.continent == home.continent && IsTownSite(t)));
		Station(home, "Transport", 1);
		MapUnit ship = us.units.First(SeaRoutes.IsTransport);
		Tile shore = gameData.map.tiles.First(t => IsPort(t) && (roomForTwo ? t.DistanceTo(home) > 25 && t.GetTilesWithinRankDistance(3).Count(IsTownSite) > 15 : t.continent != home.continent)
			&& t.neighbors.Values.Any(n => n != Tile.NONE && n.IsWater() && !n.isFreshWater && SeaRoutes.CanSailTo(ship, n)));
		foreach (Tile t in shore.GetTilesWithinRankDistance(6).Where(t => roomForTwo && t != Tile.NONE && t.IsLand())) {
			t.continent = 99;
		}
		City island = Found(us, shore, 3);
		foreach (City c in us.cities) {
			gameData.SpawnUnit(us, Unit("Infantry"), c.location);
		}
		Station(island.location, "Cavalry", 9);
		gameData.turn = 250;
		return (home, island);
	}

	// All of it but so many who guard what they took.
	private async Task TheCavalryComesHome(Tile home, int guards = 0) {
		List<MapUnit> away = null;
		for (int turn = 0; turn < 40 && away?.Count != guards; ++turn) {
			await Conquest.PlayTurn(us, gameData);
			Assert.DoesNotContain(Conquest.Save(us).convoys, c => c.target == c.port && !c.sailing);
			NextTurn();
			away = us.units.Where(u => u.unitType.name == "Cavalry" && (u.IsLoaded() || u.location.continent != home.continent)).ToList();
		}
		Assert.InRange(us.units.Count(u => u.unitType.name == "Cavalry"), 5, 9);
		Assert.Equal(guards, away.Count);
		Assert.All(away, u => Assert.True(!u.IsLoaded() && u.location.cityAtTile?.owner == us));
	}

	// A town of theirs on an island, size 4, that a ship from our port can get to,
	// and that port, at war.
	private (City port, City island) AtWarOverseas(string garrison) {
		bool IsPort(Tile t) => IsOpenLand(t) && t.IsAllowCities() && t.NeighborsOcean();
		Tile home = gameData.map.tiles.Where(IsPort).GroupBy(t => t.continent).OrderByDescending(g => g.Count()).First().First();
		City port = Found(us, home, 6);
		Station(home, "Transport", 1);
		MapUnit ship = us.units.First(SeaRoutes.IsTransport);
		City island = Found(them, gameData.map.tiles.First(t => IsPort(t) && t.continent != home.continent
			&& t.neighbors.Values.Any(IsOpenLand) && SeaRoutes.CanSailTo(ship, t.neighbors.Values.First(n => n != Tile.NONE && n.IsWater() && !n.isFreshWater))), 4);
		foreach (MapUnit u in us.units.Concat(them.units).ToList()) {
			u.RemoveFromPlay();
		}
		gameData.SpawnUnit(us, Unit("Infantry"), home).Fortify();
		gameData.SpawnUnit(them, Unit(garrison), island.location).Fortify();
		gameData.turn = 250;
		DeclareWar(us, them, false, gameData.turn);
		foreach (Tile t in island.location.GetTilesWithinRankDistance(3).Where(t => t != Tile.NONE)) {
			us.tileKnowledge.AddTilesToKnown(t);
		}
		return (port, island);
	}

	// A scout that walks on to meet the civs further off is left out of the army,
	// even one that can fight.
	[Fact]
	public async Task AScoutFarFromHomeIsNotDrafted() {
		(City ours, _) = AtWarNear(6, 3, "Warrior", 1);
		Player fourth = gameData.players.First(p => !p.isHuman && !p.IsIndependent && !p.defeated && p != us && p != them && p != third);
		Found(fourth, Site(t => t.continent == ours.location.continent && t.DistanceTo(ours.location) > 15));
		Station(ours.location, "Swordsman", 8);
		MapUnit scout = us.units.First(u => u.unitType.name == "Swordsman");
		scout.currentAI = new ExplorerAI(new ExplorerAIData { explorer = scout, destination = scout.location });
		for (int turn = 0; turn < 4; ++turn) {
			await LandExplorers.PlayTurn(us);
			await Conquest.PlayTurn(us, gameData);
			Assert.True(LandExplorers.Has(scout));
			Assert.Null(Conquest.ErrandOf(scout));
			NextTurn();
		}
		Assert.Contains(us.units, u => u.unitType.name == "Swordsman" && Conquest.ErrandOf(u) != null);
	}

	// A convoy doesn't lie in port for long because the last few soldiers have
	// no berth: with one ship for nine of them, six go.
	[Fact]
	public async Task AConvoySailsWithMostOfItsSoldiers() {
		(City port, City island) = AtWarOverseas("Warrior");
		Station(port.location, "Cavalry", 9);
		Station(port.location, "Transport", 1);
		for (int turn = 0; turn < 16 && !us.units.Exists(u => u.unitType.name == "Cavalry" && u.IsLoaded()); ++turn) {
			await Conquest.PlayTurn(us, gameData);
			NextTurn();
		}
		Assert.Equal(6, us.units.Count(u => u.unitType.name == "Cavalry" && u.location.continent != port.location.continent));
	}

	// A Transport in a port of ours, at war, and a port to sail to that it can't
	// reach in a turn; the steps to it are those over water.
	private (MapUnit ship, City port, City goal) ALongWayByCoast() {
		(City port, _) = AtWarOverseas("Warrior");
		Station(port.location, "Transport", 1);
		MapUnit ship = us.units.First(SeaRoutes.IsTransport);
		Dictionary<Tile, int> steps = SeaRoutes.SailingDistances(ship);
		City goal = Found(us, gameData.map.tiles.First(t => IsOpenLand(t) && t.IsAllowCities() && t.continent == port.location.continent && StepsTo(steps, t) == ship.MaxMovementPoints() + 3));
		return (ship, port, goal);
	}

	private static int StepsTo(Dictionary<Tile, int> steps, Tile land) => land.neighbors.Values.Where(steps.ContainsKey).Select(n => steps[n] + 1).DefaultIfEmpty(999).Min();

	// A game saved and loaded again plays its wars on: the same soldiers march
	// on the same city.
	[Fact]
	public async Task TheWarPlansSurviveASave() {
		(City ours, City theirs) = AtWarNear(6, 3, "Warrior", 2);
		Station(ours.location, "Swordsman", 10);
		Station(ours.location, "Catapult", 3);
		SeeAllAbout(theirs);
		for (int turn = 0; turn < 16 && !Conquest.Save(us).stacks.Exists(k => k.phase == "March"); ++turn) {
			await Conquest.PlayTurn(us, gameData);
			NextTurn();
		}
		SaveConquest before = Conquest.Save(us);
		SaveConquestStack marching = before.stacks.First(k => k.phase == "March");
		Assert.NotEmpty(marching.units);
		Assert.Equal(theirs.id, marching.target);
		string plans = PlansOf(us);
		(_, Player loaded) = Reload();
		Assert.Equal(plans, PlansOf(loaded));
		Assert.All(marching.units, id => Assert.IsType<WarCampaign.MemberAI>(loaded.units.Single(u => u.id == id).currentAI));
	}

	// Nor does it forget who holds a stack up, and since when, and which tiles are
	// closed because of such people.
	[Fact]
	public async Task WhatHoldsAStackUpSurvivesASave() {
		(City ours, City theirs) = AtWarNear(6, 3, "Warrior", 2);
		Station(ours.location, "Swordsman", 10);
		SeeAllAbout(theirs);
		for (int turn = 0; turn < 16 && !Conquest.Save(us).stacks.Exists(k => k.phase == "March"); ++turn) {
			await Conquest.PlayTurn(us, gameData);
			NextTurn();
		}
		SaveConquest plans = Conquest.Save(us);
		TileLocation barred = new(theirs.location.neighbors.Values.First(t => t.IsLand()));
		SaveConquestStack held = plans.stacks.First(k => k.phase == "March");
		(held.heldBy, held.heldSince) = (barred, gameData.turn - 2);
		plans.closed = [new SaveClosedTile { at = barred, until = gameData.turn + 5 }];
		Conquest.Restore(us, gameData, plans);
		SaveConquest loaded = Conquest.Save(Reload().us);
		Assert.Contains(loaded.stacks, k => k.heldBy.Equals(barred) && k.heldSince == held.heldSince);
		SaveClosedTile closed = Assert.Single(loaded.closed);
		Assert.Equal((barred, held.heldSince + 7), (closed.at, closed.until));
	}

	// A convoy at sea when the game is saved lands all the same.
	[Fact]
	public async Task AConvoyAtSeaSurvivesASave() {
		(City port, City island) = AtWarOverseas("Warrior");
		Station(port.location, "Cavalry", 6);
		Station(port.location, "Transport", 1);
		for (int turn = 0; turn < 16 && !us.units.Exists(u => u.unitType.name == "Cavalry" && u.IsLoaded()); ++turn) {
			await Conquest.PlayTurn(us, gameData);
			++gameData.turn;
		}
		Assert.Single(Conquest.Save(us).convoys, c => c.sailing);
		int home = port.location.continent;
		(C7GameData.GameData later, Player loaded) = Reload();
		for (int turn = 0; turn < 16 && loaded.units.Exists(u => u.unitType.name == "Cavalry" && u.IsLoaded()); ++turn) {
			foreach (MapUnit u in loaded.units) {
				u.movementPoints.reset(u.MaxMovementPoints());
			}
			await Conquest.PlayTurn(loaded, later);
			++later.turn;
		}
		Assert.All(loaded.units.Where(u => u.unitType.name == "Cavalry"), u => Assert.False(u.IsLoaded() || u.location.continent == home));
	}

	// A ship on its way to the port where its convoy gathers may run into a
	// submarine nobody saw: the soldiers wait for another.
	[Fact]
	public async Task AConvoyWaitsWhenItsOnlyShipIsLost() {
		(MapUnit first, City port, City goal) = ALongWayByCoast();
		Dictionary<Tile, int> steps = SeaRoutes.SailingDistances(first);
		first.RemoveFromPlay();
		MapUnit ship = gameData.SpawnUnit(us, Unit("Transport"), steps.Keys.First(t => t.IsWater() && steps[t] == 2));
		// (It can't win.)
		Unit("Submarine").defense = 100000;
		foreach (Tile t in ship.location.neighbors.Values.Where(t => t != Tile.NONE && t.IsWater() && !t.isFreshWater)) {
			gameData.SpawnUnit(them, Unit("Submarine"), t);
		}
		Station(port.location, "Cavalry", 1);
		MapUnit soldier = us.units.First(u => u.unitType.name == "Cavalry");
		SaveConvoy convoy = new() { target = goal.id, port = port.id, water = new TileLocation(goal.location), returning = true, since = gameData.turn, ships = [ship.id], units = [soldier.id] };
		Conquest.Restore(us, gameData, new SaveConquest { convoys = [convoy] });
		await Conquest.PlayTurn(us, gameData);
		Assert.DoesNotContain(ship, us.units);
		Assert.Equal(port.location, soldier.location);
		Assert.Single(Conquest.Save(us).convoys, c => c.units.Contains(soldier.id) && !c.sailing);
	}

	// Soldiers at sea whose convoy nobody remembers (a game saved before convoys
	// were) are brought to a port of ours.
	[Fact]
	public async Task SoldiersForgottenAtSeaAreBroughtHome() {
		(City port, _) = AtWarOverseas("Warrior");
		Tile sea = gameData.map.tiles.First(t => t.IsWater() && !t.isFreshWater && t.DistanceTo(port.location) == 3 && t.unitsOnTile.Count == 0);
		MapUnit ship = gameData.SpawnUnit(us, Unit("Transport"), sea);
		for (int i = 0; i < 4; ++i) {
			ship.Board(gameData.SpawnUnit(us, Unit("Cavalry"), sea));
		}
		for (int turn = 0; turn < 8; ++turn) {
			await PlayerAI.PlayTurn(us, gameData);
			NextTurn();
		}
		Assert.All(us.units.Where(u => u.unitType.name == "Cavalry"), u => Assert.False(u.IsLoaded()));
	}

	// In wartime a ship spends the night in a port on its way rather than at sea,
	// where any warship can sink it.
	[Fact]
	public void InWartimeShipsSailFromPortToPort() {
		AdvancedTuning.Override("ShipCare=1");
		(MapUnit ship, City port, City goal) = ALongWayByCoast();
		Assert.True(Conquest.NightStop(us, ship, goal.location).IsWater());
		Dictionary<Tile, int> there = SeaRoutes.SailingDistances(ship), left = SeaRoutes.SailingDistances(us, out _, goal);
		City between = Found(us, gameData.map.tiles.First(t => IsOpenLand(t) && t.IsAllowCities() && StepsTo(there, t) <= ship.MaxMovementPoints() && StepsTo(left, t) < left[port.location]));
		NextTurn();
		Assert.Equal(between.location, Conquest.NightStop(us, ship, goal.location));
	}

	// It waits in port while a warship could get at it where it would have to
	// spend the night, but not for ever.
	[Fact]
	public void AShipWaitsWhileAWarshipIsAbout() {
		AdvancedTuning.Override("ShipCare=1");
		(MapUnit ship, City port, City goal) = ALongWayByCoast();
		Tile night = Conquest.NightStop(us, ship, goal.location);
		Tile near = port.location.neighbors.Values.First(t => t != Tile.NONE && t.IsWater() && !t.isFreshWater && t.DistanceTo(night) <= Unit("Battleship").movement);
		MapUnit warship = gameData.SpawnUnit(them, Unit("Battleship"), near);
		AIFogOfWar.Refresh(us);
		NextTurn();
		Assert.Equal(port.location, Conquest.NightStop(us, ship, goal.location));
		warship.RemoveFromPlay();
		NextTurn();
		Assert.Equal(night, Conquest.NightStop(us, ship, goal.location));
	}

	// The ships a convoy lacks are built where the army waits, and in the ports
	// nearest to it if that would take long, not all along the coast.
	[Fact]
	public void ShipsAreBuiltWhereTheArmyWaits() {
		(_, City port, City goal) = ALongWayByCoast();
		Dictionary<Tile, int> steps = SeaRoutes.SailingDistances(us.units.First(SeaRoutes.IsTransport));
		City far = Found(us, gameData.map.tiles.First(t => IsOpenLand(t) && t.IsAllowCities() && t.continent == port.location.continent && StepsTo(steps, t) is > 15 and < 99));
		Assert.Equal([port], Conquest.YardsNear(us, port.location, 1));
		Assert.Equal([port, goal], Conquest.YardsNear(us, port.location, 8 * port.CurrentProductionYield().useful + 1));
		Assert.Equal([port, goal, far], Conquest.YardsNear(us, port.location, 9999));
	}

	// A person sees soldiers standing by their city, and strikes first or sends
	// them home: there none wait for the others.
	[Fact]
	public void NobodyWaitsLongByAPersonsCity() {
		Assert.Equal(8, Conquest.PoiseBefore(us, them));
		them.isHuman = true;
		Assert.Equal(1, Conquest.PoiseBefore(us, them));
		AdvancedTuning.Override("Poise=0");
		Assert.Equal(0, Conquest.PoiseBefore(us, them));
	}

	// While others have towns where most of ours are, the army is needed there
	// and no convoy leaves.
	[Theory]
	[InlineData("", false)]
	[InlineData("HomeOnly=0", true)]
	public async Task NoConvoyLeavesWhileOthersLiveAtHome(string tuning, bool sails) {
		(City port, _) = AtWarOverseas("Warrior");
		Found(third, Site(t => t.continent == port.location.continent && t.DistanceTo(port.location) > 25));
		us.tileKnowledge.AddTilesToKnown(third.cities[^1].location);
		Station(port.location, "Cavalry", 12);
		Station(port.location, "Transport", 1);
		AdvancedTuning.Override(tuning);
		bool sailed = false;
		for (int turn = 0; turn < 24 && !sailed; ++turn) {
			await Conquest.PlayTurn(us, gameData);
			sailed = us.units.Exists(u => u.unitType.name == "Cavalry" && u.IsLoaded());
			NextTurn();
		}
		Assert.Equal(sails, sailed);
	}

	// Our towns with a neighbour's near them, and on another landmass a small one
	// of ours with one of theirs near that. The army is at home.
	private (City neighbour, City overseas) OnTwoLands() {
		Tile home = Site(t => t.GetTilesWithinRankDistance(8).Count(IsOpenLand) > 120);
		Found(us, home, 6);
		Found(us, home.GetTilesWithinRankDistance(3).First(t => t.DistanceTo(home) == 3 && IsOpenLand(t) && t.IsAllowCities()));
		City neighbour = FoundAt(third, home, 5, 4);
		Tile away = Site(t => t.DistanceTo(home) > 25 && t.GetTilesWithinRankDistance(6).Count(IsOpenLand) > 60);
		foreach (Tile t in away.GetTilesWithinRankDistance(6).Where(t => t != Tile.NONE)) {
			t.continent = 99;
		}
		Found(us, away);
		City overseas = FoundAt(them, away, 5, 4);
		foreach (MapUnit u in us.units.Concat(them.units).Concat(third.units).ToList()) {
			u.RemoveFromPlay();
		}
		foreach (City c in us.cities.Append(neighbour).Append(overseas)) {
			gameData.SpawnUnit(c.owner, Unit("Warrior"), c.location).Fortify();
			us.tileKnowledge.AddTilesToKnown(c.location);
		}
		us.knownTechs.Add(Unit("Longbowman").requiredTech.id);
		Station(home, "Longbowman", 12);
		gameData.turn = 200;
		return (neighbour, overseas);
	}

	// So a civ the army doesn't get to is no victim for it either.
	[Theory]
	[InlineData("HomeOnly=0", true)]
	[InlineData("HomeOnly=1", false)]
	public async Task NobodyElsewhereIsAVictimWhileOthersLiveAtHome(string tuning, bool expected) {
		OnTwoLands();
		Strengthen(third, 60);
		AdvancedTuning.Override(tuning);
		for (int turn = 0; turn < 3; ++turn) {
			await Conquest.PlayTurn(us, gameData);
			NextTurn();
		}
		Assert.False(Conquest.IsVictim(us, third));
		Assert.Equal((expected, expected), (Conquest.IsVictim(us, them), Conquest.KeepsFree(us, them)));
	}

	// We'd rather have half as many soldiers again as a neighbour before we attack
	// it, and arm against it if we can have them in time: not if it arms faster than
	// we can.
	[Theory]
	[InlineData(40, 390, true)]
	[InlineData(40, 100, false)]
	[InlineData(0, 390, false)]
	public async Task WeArmAgainstAStrongerOneIfWeCanBeReadyInTime(int buildUp, int before, bool expected) {
		Tile home = Site(t => t.GetTilesWithinRankDistance(6).Count(IsOpenLand) > 100);
		Found(us, home, 12);
		us.tileKnowledge.AddTilesToKnown(FoundAt(them, home, 5, 6).location);
		FoundMore(9);
		Govern("Monarchy");
		us.knownTechs.Add(Unit("Longbowman").requiredTech.id);
		foreach (MapUnit u in us.units.Concat(them.units).ToList()) {
			u.RemoveFromPlay();
		}
		Strengthen(us, 14);
		Strengthen(them, 10);
		gameData.turn = 200;
		AdvancedTuning.Override($"BuildUp={buildUp},QualityEdge=0,Restless=0");
		Conquest.Restore(us, gameData, new SaveConquest { armies = [new SaveArmies { turn = 190, strength = { [them.id.ToString()] = before } }] });
		await Conquest.PlayTurn(us, gameData);
		Assert.True(Conquest.IsTooStrong(us, them));
		Assert.Equal(expected, Conquest.IsVictim(us, them));
		Assert.False(PlayerRelationship.AtWar(us, them));
	}

	// One we can't attack yet because we have just made peace is armed against
	// until then.
	[Theory]
	[InlineData(0, false)]
	[InlineData(1, true)]
	public async Task WeArmForTheWarAfterATreaty(int ahead, bool expected) {
		AtWarNear(5, 4, "Spearman", 2);
		SignPeaceAfterWar(us, them, gameData);
		us.knownTechs.Add(Unit("Longbowman").requiredTech.id);
		AdvancedTuning.Override("ArmAhead=" + ahead);
		await Conquest.PlayTurn(us, gameData);
		Assert.False(Conquest.IsVictim(us, them));
		Assert.True(Conquest.IsNext(us, them));
		Assert.Equal(expected ? WarPlanner.Urgency.Preparing : WarPlanner.Urgency.Peace, Conquest.NeedsOf(Empire.Refresh(us)).urgency);
	}

	// A war in which the army gets to nobody any more makes room for the next
	// after a few turns.
	[Fact]
	public async Task AWarWithNobodyInReachMakesRoomForTheNext() {
		OnTwoLands();
		DeclareWar(us, them, false, gameData.turn);
		Conquest.Restore(us, gameData, new SaveConquest { wars = [new SaveConquestWar { enemy = them.id, chosen = 200, since = 200, lastGain = 200, atWar = true }] });
		Assert.True(Conquest.IsVictim(us, them));
		for (int turn = 0; turn < 5; ++turn) {
			await Conquest.PlayTurn(us, gameData);
			NextTurn();
		}
		Assert.False(Conquest.IsVictim(us, them));
		Assert.True(Conquest.IsVictim(us, third));
	}

	// A ship on a lake gets nowhere: "One city built a boat by a single coast lake
	// tile, which is wasteful" (the project owner, 2026-12-30). On a war footing,
	// where not even Wealth can be made, it was what took the most shields.
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void NoShipIsBuiltOnALake(bool mobilized) {
		Tile site = Site(), lake = site.neighbors.Values.First();
		lake.baseTerrainType = lake.overlayTerrainType = gameData.map.tiles.First(t => t.IsWater()).overlayTerrainType;
		lake.isFreshWater = true;
		City town = Found(us, site, 3);
		us.knownTechs.Clear();
		us.knownTechs.Add(Unit("Galley").requiredTech.id);
		foreach (Building b in town.ListProductionOptions(gameData).OfType<Building>().Where(b => !b.IsGreatWonder() && !b.isSmallWonder).ToList()) {
			town.AddBuilding(b);
		}
		Station(town.location, "Warrior", 30);
		us.mobilized = mobilized;
		gameData.turn = 100;
		Assert.Contains(town.ListProductionOptions(gameData), o => o is UnitPrototype u && u.IsSeaUnit());
		BuildPlanner.PlayTurn(us);
		Assert.False(town.itemBeingProduced is UnitPrototype ship && ship.IsSeaUnit(), town.itemBeingProduced?.name);
	}

	// On a war footing nothing but soldiers can be begun until there is peace
	// or an enemy is no more. So we take it up only for a war at home that
	// takes many more of them, and not for one overseas.
	[Theory]
	[InlineData(true, 0, true)]
	[InlineData(true, 80, false)]
	[InlineData(false, 0, false)]
	public async Task AWarFootingIsForABigWarAtHome(bool atHome, int soldiers, bool expected) {
		(City ours, City theirs) = AtWarNear(6, 6, "Warrior", 4);
		if (!atHome) {
			// Most of our cities are on another continent, and none of theirs.
			const int overseas = 99;
			foreach (Tile t in Site(t => t.DistanceTo(ours.location) > 20).GetTilesWithinRankDistance(6)) {
				t.continent = overseas;
			}
			for (int i = 0; i < 2; ++i) {
				Found(us, Site(t => t.continent == overseas));
			}
		}
		us.knownTechs.Add(Unit("Longbowman").requiredTech.id);
		Station(ours.location, "Horseman", soldiers);
		await Conquest.PlayTurn(us, gameData);
		BuildPlanner.PlayTurn(us);
		foreach (City c in us.cities) {
			c.ChangeProduction(Unit("Longbowman"));
		}
		Assert.True(Conquest.IsVictim(us, them));
		Assert.Equal(expected, Conquest.Mobilizes(us));
	}

	////////////////////////////////////////////////////////////////////////
	// Deals

	private static MultiTurnDeal GoldFor(int gold, int turn) => new(DealType.Gold, DealSubType.GoldPerTurn, DealDetails.Outbound, gold, null, 20, turn);

	// We don't go to war on a civ we still pay for a tech, but may on one that
	// sends us a luxury for some gold a turn.
	[Fact]
	public void OnlyATechPaidForByTheTurnIsADebt() {
		Assert.False(Broker.Owes(us, them));
		RegisterMultiTurnDeal(us, them, GoldFor(9, 100));
		RegisterMultiTurnDeal(us, them, new MultiTurnDeal(DealType.Luxury, DealSubType.LuxuryPerTurn, DealDetails.Inbound, 0, "spices", 20, 100));
		Assert.False(Broker.Owes(us, them));
		RegisterMultiTurnDeal(us, them, GoldFor(8, 104));
		Assert.True(Broker.Owes(us, them));
		Assert.False(Broker.Owes(us, third));
		// A luxury we send for gold by the turn is none, one that they paid for
		// is.
		RegisterMultiTurnDeal(us, third, new MultiTurnDeal(DealType.Luxury, DealSubType.LuxuryPerTurn, DealDetails.Outbound, 0, "furs", 20, 100));
		RegisterMultiTurnDeal(us, third, new MultiTurnDeal(DealType.Gold, DealSubType.GoldPerTurn, DealDetails.Inbound, 5, null, 20, 100));
		Assert.False(Broker.Owes(us, third));
		RegisterMultiTurnDeal(us, third, new MultiTurnDeal(DealType.Luxury, DealSubType.LuxuryPerTurn, DealDetails.Outbound, 0, "spices", 20, 104));
		Assert.True(Broker.Owes(us, third));
	}

	// Two neighbours joined by roads, with a luxury twice by our town and not
	// at all by theirs.
	private (Resource luxury, City theirs) FoundLuxuryTraders() {
		Tile home = Site(t => t.GetTilesWithinRankDistance(6).Count(IsOpenLand) > 80);
		Found(us, home, 4);
		City theirs = FoundAt(them, home, 4, 4);
		foreach (Tile t in home.GetTilesWithinRankDistance(6).Where(t => t != Tile.NONE && t.IsLand())) {
			t.Resource = Resource.NONE;
			t.overlays.Add(gameData.terrainImprovements.First(ti => ti.key == Tile.TileOverlays.ROAD));
		}
		Resource luxury = gameData.Resources.First(r => r.Category == ResourceCategory.LUXURY);
		foreach (Tile t in home.neighbors.Values.Where(t => t.IsLand()).Take(2)) {
			t.Resource = luxury;
		}
		gameData.UpdateTileOwners();
		gameData.InvalidateCachedTradeNetwork();
		gameData.turn = 101;
		return (luxury, theirs);
	}

	// Two neighbours joined by roads, with iron twice by their town and none by
	// ours, which both know of.
	private Resource FoundIronTraders() {
		(_, City theirs) = FoundLuxuryTraders();
		Resource iron = gameData.Resources.First(r => r.Key == "Iron");
		foreach (Tile t in us.cities[0].location.neighbors.Values) {
			t.Resource = Resource.NONE;
		}
		foreach (Tile t in theirs.location.neighbors.Values.Where(t => t.IsLand()).Take(2)) {
			t.Resource = iron;
		}
		foreach (Player p in new[] { us, them }) {
			p.knownTechs.Add(iron.Prerequisite);
		}
		gameData.InvalidateCachedTradeNetwork();
		return iron;
	}

	// Iron that a neighbour has twice is bought for a few gold a turn, though
	// all we take in goes to science and we have nothing to send for it.
	[Theory]
	[InlineData(1)]
	[InlineData(2)]
	public void IronWeLackIsBought(int buys) {
		Resource iron = FoundIronTraders();
		(us.scienceRate, us.taxRate, us.luxuryRate) = (10, 0, 0);
		us.gold = 0;
		Assert.DoesNotContain(iron, TradeReport.CapitalResources(gameData, us).Keys);
		AdvancedTuning.Override("SwapResources=" + buys);
		Broker.PlayTurn(us, gameData);
		Assert.Equal(buys == 2, TradeReport.CapitalResources(gameData, us).ContainsKey(iron));
		// It ends for both sides, so we owe them nothing.
		Assert.False(Broker.Owes(us, them));
	}

	// Grassland gives no more food for being irrigated in Despotism, which takes
	// one from every tile that gives three: "This does nothing because of the
	// despotism penalty" (the project owner, 2026-12-30). So the workers turn to
	// it only when a better government is near.
	[Theory]
	[InlineData(0, false, true)]
	[InlineData(15, false, false)]
	[InlineData(15, true, true)]
	public void GrasslandIsLeftDryInDespotism(int ahead, bool monarchyKnown, bool irrigated) {
		TerrainType Terrain(Func<TerrainType, bool> which) => gameData.map.tiles.First(t => which(t.overlayTerrainType)).overlayTerrainType;
		TerrainType grass = Terrain(t => t.IsGrassland), hills = Terrain(t => t.IsHills);
		TerrainImprovement road = gameData.terrainImprovements.First(ti => ti.key == Tile.TileOverlays.ROAD);
		City town = Found(us, Site(t => t.BordersRiver()), 5);
		gameData.UpdateTileOwners();
		int n = 0;
		foreach (Tile t in town.location.GetTilesWithinRankDistance(2).Where(t => t.IsLand() && t != town.location)) {
			(t.baseTerrainType, t.overlayTerrainType) = (grass, ++n % 2 == 0 ? grass : hills);
			(t.Resource, t.isBonusShield) = (Resource.NONE, false);
			t.overlays.Clear();
			t.overlays.Add(road);
		}
		CityInteractions.ReassignAllCitizens(gameData, town);
		Govern("Despotism");
		us.knownTechs.Clear();
		foreach (Terraform t in gameData.Terraforms.Where(t => t.Improvement?.key is Tile.TileOverlays.IRRIGATION or Tile.TileOverlays.MINE && t.RequiredTech != null)) {
			us.knownTechs.Add(t.RequiredTech);
		}
		if (monarchyKnown) {
			us.knownTechs.Add(gameData.governments.First(g => g.name == "Monarchy").prerequisiteTech);
		}
		AdvancedTuning.Override("RuleAhead=" + ahead);
		MapUnit worker = gameData.SpawnUnit(us, Unit("Worker"), town.location);
		for (int i = 0; i < 6 && WorkerPlanner.Choose(worker, us, [], null) is (Tile tile, Terraform job, _); ++i, ++gameData.turn) {
			tile.overlays.Add(job.Improvement);
		}
		Assert.Equal(irrigated, town.location.GetTilesWithinRankDistance(2).Exists(t => t.HasIrrigation()));
	}

	// By turn 90 of the project owner's own games half of the tiles their
	// citizens work have mines, and they come before most of the roads.
	[Theory]
	[InlineData("ShieldsSoon=1", Tile.TileOverlays.ROAD)]
	[InlineData("ShieldsSoon=2", Tile.TileOverlays.MINE)]
	public void MinesComeSoonWhereShieldsCount(string tuning, string first) {
		TerrainType grass = gameData.map.tiles.First(t => t.overlayTerrainType.IsGrassland).overlayTerrainType;
		City town = Found(us, Site(), 3);
		gameData.UpdateTileOwners();
		foreach (Tile t in town.location.GetTilesWithinRankDistance(2).Where(t => t.IsLand() && t != town.location)) {
			(t.baseTerrainType, t.overlayTerrainType, t.Resource, t.isBonusShield) = (grass, grass, Resource.NONE, false);
			t.overlays.Clear();
		}
		CityInteractions.ReassignAllCitizens(gameData, town);
		Govern("Monarchy");
		foreach (Terraform t in gameData.Terraforms.Where(t => t.Improvement?.key is Tile.TileOverlays.ROAD or Tile.TileOverlays.MINE && t.RequiredTech != null)) {
			us.knownTechs.Add(t.RequiredTech);
		}
		AdvancedTuning.Override(tuning);
		MapUnit worker = gameData.SpawnUnit(us, Unit("Worker"), town.location);
		// (What was planned when the town was founded is out of date.)
		++gameData.turn;
		Empire.Refresh(us);
		(Tile _, Terraform job, _) = WorkerPlanner.Choose(worker, us, [], null).Value;
		Assert.Equal(first, job.Improvement.key);
	}

	// A town of one to three citizens has the shields for a settler long before
	// it has the citizens. So wheat gets irrigation as long as there is land to
	// settle, and not the mine that the town will want once it is full.
	[Theory]
	[InlineData("SettlingFood=0", Tile.TileOverlays.MINE)]
	[InlineData("SettlingFood=2.5", Tile.TileOverlays.IRRIGATION)]
	public void WheatIsIrrigatedWhileThereIsLandToSettle(string tuning, string expected) {
		TerrainType grass = gameData.map.tiles.First(t => t.overlayTerrainType.IsGrassland).overlayTerrainType;
		TerrainImprovement road = gameData.terrainImprovements.First(ti => ti.key == Tile.TileOverlays.ROAD);
		City town = Found(us, Site(t => t.BordersRiver() && t.GetTilesWithinRankDistance(8).Count(IsOpenLand) > 120), 2);
		gameData.UpdateTileOwners();
		foreach (Tile t in town.location.GetTilesWithinRankDistance(8).Where(t => t != Tile.NONE)) {
			us.tileKnowledge.AddTilesToKnown(t);
		}
		foreach (Tile t in town.location.GetTilesWithinRankDistance(2).Where(t => t.IsLand() && t != town.location)) {
			(t.baseTerrainType, t.overlayTerrainType, t.Resource, t.isBonusShield) = (grass, grass, Resource.NONE, false);
			t.overlays.Clear();
			t.overlays.Add(road);
		}
		Tile wheat = town.location.neighbors.Values.First(t => t.IsLand() && t.BordersRiver());
		wheat.Resource = gameData.Resources.First(r => r.Name == "Wheat");
		Govern("Despotism");
		us.knownTechs.Clear();
		foreach (Terraform t in gameData.Terraforms.Where(t => t.Improvement?.key is Tile.TileOverlays.IRRIGATION or Tile.TileOverlays.MINE && t.RequiredTech != null)) {
			us.knownTechs.Add(t.RequiredTech);
		}
		CityInteractions.ReassignAllCitizens(gameData, town);
		Assert.Contains(town.residents, r => r.tileWorked == wheat);
		AdvancedTuning.Override(tuning);
		BuildPlanner.PlayTurn(us);
		Assert.True(BuildPlanner.SitesPerCity(us, town.location.continent) >= 1);
		MapUnit worker = gameData.SpawnUnit(us, Unit("Worker"), town.location);
		// (What was planned when the town was founded is out of date.)
		++gameData.turn;
		(Tile tile, Terraform job, _) = WorkerPlanner.Choose(worker, us, [], null).Value;
		Assert.Equal((wheat, expected), (tile, job.Improvement.key));
	}

	// A worker stops on its way for a job as good as the one it goes to, and
	// thought again the next turn: four such jobs in ten were left half done.
	[Theory]
	[InlineData(0, false)]
	[InlineData(1, true)]
	public async Task AWorkerFinishesWhatItHasBegunOnItsWay(int finishes, bool stays) {
		Terraform Job(string key) => gameData.Terraforms.First(t => t.Improvement?.key == key);
		City town = Found(us, Site(t => t.GetTilesWithinRankDistance(5).All(IsOpenLand)), 3);
		gameData.UpdateTileOwners();
		us.knownTechs.UnionWith(gameData.techs.Select(t => t.id));
		Tile beside = town.location.neighbors.Values.First(t => t.IsLand()), far = StepsFrom(town.location, 4);
		Assert.Null(far.OwningPlayer());
		MapUnit worker = gameData.SpawnUnit(us, Unit("Worker"), far);
		(worker.WorkerJob, worker.WorkerProgressTowardsJob) = (Job(Tile.TileOverlays.MINE), 2);
		worker.currentAI = new WorkerAI(new WorkerAIData {
			worker = worker,
			destination = beside,
			workerMove = Job(Tile.TileOverlays.ROAD),
			pathToDestination = PathingAlgorithmChooser.GetAlgorithm(worker).PathFrom(far, beside, worker),
		});
		AdvancedTuning.Override("FinishJobs=" + finishes);
		await worker.currentAI.PlayTurn(us, worker);
		Assert.Equal(stays, worker.location == far);
		Assert.Equal(stays, worker.WorkerJob == Job(Tile.TileOverlays.MINE));
	}

	// "Humans create a 'Productive Core' and focus on tile improvement in those
	// cities first" (the project owner, 2026-12-30): workers come to it from
	// further off than to a town that loses half of what it makes.
	[Fact]
	public void TheCoreIsImprovedFirst() {
		City capital = Found(us, Site(t => t.GetTilesWithinRankDistance(8).Count(IsOpenLand) > 120), 5);
		City outer = Found(us, Site(t => t.continent == capital.location.continent && t.DistanceTo(capital.location) > 20), 5);
		int apart = outer.location.DistanceTo(capital.location);
		gameData.UpdateTileOwners();
		us.knownTechs.UnionWith(gameData.techs.Select(t => t.id));
		Govern("Monarchy");
		Empire empire = Empire.Refresh(us);
		Assert.True(empire[capital].kept > .8 && empire[outer].kept < .5);
		List<Tile> between = gameData.map.tiles.Where(t => IsOpenLand(t) && t.continent == capital.location.continent
			&& t.DistanceTo(capital.location) + t.DistanceTo(outer.location) <= apart + 1).ToList();
		int GoToTheCore(string first) {
			AdvancedTuning.Override("RoadNet=0,CoreFirst=" + first);
			++gameData.turn;
			int n = 0;
			foreach (Tile t in between) {
				MapUnit worker = gameData.SpawnUnit(us, Unit("Worker"), t);
				if (WorkerPlanner.Choose(worker, us, [], null) is (Tile tile, _, _) && tile.DistanceTo(capital.location) < tile.DistanceTo(outer.location)) {
					++n;
				}
				worker.RemoveFromPlay();
			}
			return n;
		}
		int usual = GoToTheCore("0"), first = GoToTheCore("0.3");
		Assert.InRange(usual, 1, between.Count - 1);
		Assert.True(first > usual, $"{first} of {between.Count} against {usual}");
	}

	// Railroads join our towns before they are laid where they bring a little
	// more, by the shortest way: from then on the whole army is at any of them
	// the turn it is wanted there.
	[Theory]
	[InlineData(0, false)]
	[InlineData(15, true)]
	public void RailroadsJoinOurTowns(int net, bool joined) {
		TerrainImprovement Improvement(string key) => gameData.terrainImprovements.First(ti => ti.key == key);
		Terraform railroad = gameData.Terraforms.First(t => t.Improvement?.key == Tile.TileOverlays.RAILROAD);
		Tile home = Site(t => t.GetTilesWithinRankDistance(7).Count(IsOpenLand) > 120);
		City first = Found(us, home, 5), second = FoundAt(us, home, 6, 5);
		foreach (Tile t in home.GetTilesWithinRankDistance(9).Where(t => t != Tile.NONE && t.IsLand() && !t.HasCity())) {
			t.overlays.Add(Improvement(Tile.TileOverlays.ROAD));
			t.Resource = Resource.NONE;
		}
		us.knownTechs.UnionWith(gameData.techs.Select(t => t.id));
		List<Tile> beside = home.neighbors.Values.Where(t => t.IsLand() && !t.HasCity()).ToList();
		for (int i = 0; i < railroad.RequiredResources.Count; ++i) {
			beside[i].Resource = railroad.RequiredResources[i];
		}
		gameData.InvalidateCachedTradeNetwork();
		AdvancedTuning.Override("RailNet=" + net);

		bool Joined() {
			HashSet<Tile> reached = [home];
			Queue<Tile> open = new([home]);
			while (open.TryDequeue(out Tile t)) {
				foreach (Tile n in t.neighbors.Values.Where(n => n != Tile.NONE && (n.HasRailroad() || n == second.location) && reached.Add(n))) {
					open.Enqueue(n);
				}
			}
			return reached.Contains(second.location);
		}
		MapUnit worker = gameData.SpawnUnit(us, Unit("Worker"), home);
		for (int laid = 0; laid < 7 && !Joined(); ++gameData.turn) {
			(Tile tile, Terraform job, _) = WorkerPlanner.Choose(worker, us, [], null).Value;
			tile.overlays.Add(job.Improvement);
			laid += job == railroad ? 1 : 0;
		}
		Assert.Equal(joined, Joined());
	}

	// Two of our towns that only a long way round joins by road get a short one,
	// although they trade already: soldiers walk along it.
	[Theory]
	[InlineData(0, false)]
	[InlineData(16, true)]
	public void RoadsJoinOurTowns(int net, bool joined) {
		TerrainImprovement road = gameData.terrainImprovements.First(ti => ti.key == Tile.TileOverlays.ROAD);
		Tile home = Site(t => t.GetTilesWithinRankDistance(7).Count(IsOpenLand) > 120);
		City first = Found(us, home, 5), second = FoundAt(us, home, 6, 5);
		// Roads everywhere but on a wide strip between the two, which neither works.
		List<Tile> strip = home.GetTilesWithinRankDistance(6).Where(t => t != Tile.NONE && t.IsLand() && !t.HasCity()
			&& Math.Abs(t.DistanceTo(home) - t.DistanceTo(second.location)) <= 1).ToList();
		foreach (Tile t in home.GetTilesWithinRankDistance(12).Where(t => t != Tile.NONE && t.IsLand() && !t.HasCity())) {
			t.Resource = Resource.NONE;
			if (!strip.Contains(t)) {
				t.overlays.Add(road);
			}
		}
		gameData.InvalidateCachedTradeNetwork();
		Assert.True(gameData.GetTradeNetwork().ConnectedToCapital(us, us.cities.Find(c => !c.IsCapital())));
		AdvancedTuning.Override("RoadNet=" + net);

		MapUnit worker = gameData.SpawnUnit(us, Unit("Worker"), home);
		int laid = 0;
		for (int i = 0; i < 12; ++i, ++gameData.turn) {
			if (WorkerPlanner.Choose(worker, us, [], null) is not (Tile tile, Terraform job, _)) {
				break;
			}
			laid += job.Improvement == road && strip.Contains(tile) ? 1 : 0;
			tile.overlays.Add(job.Improvement);
		}
		Assert.Equal(joined, laid > 0);
		Assert.Equal(joined, home.DistanceTo(second.location) == RoadSteps(home, second.location));
	}

	private static int RoadSteps(Tile from, Tile to) {
		Dictionary<Tile, int> steps = new() { [from] = 0 };
		Queue<Tile> open = new([from]);
		while (open.TryDequeue(out Tile t)) {
			foreach (Tile n in t.neighbors.Values.Where(n => n != Tile.NONE && (n.HasRoad() || n.HasCity()) && !steps.ContainsKey(n))) {
				steps[n] = steps[t] + 1;
				open.Enqueue(n);
			}
		}
		return steps.GetValueOrDefault(to, 999);
	}

	// One of the two is far stronger, with everyone else in between; the war
	// between them began forty turns ago, and neither can reach the other.
	private void FarOffWar(bool weAreStronger) {
		City ours = Found(us, Site(), 6);
		City theirs = Found(them, Site(t => t.DistanceTo(ours.location) > 30), 6);
		foreach (MapUnit u in us.units.Concat(them.units).ToList()) {
			u.RemoveFromPlay();
		}
		Strengthen(us, weAreStronger ? 20 : 2);
		Strengthen(them, weAreStronger ? 2 : 20);
		foreach (Player p in gameData.players.Where(p => p != us && p != them && !p.IsIndependent)) {
			Tile at = gameData.map.tiles.First(IsOpenLand);
			for (int i = 0; i < 8; ++i) {
				gameData.SpawnUnit(p, Unit("Swordsman"), at);
			}
		}
		gameData.turn = 100;
		DeclareWar(us, them, false, gameData.turn);
		gameData.turn = 140;
		(us.gold, them.gold) = (600, 600);
		them.knownTechs.Clear();
		them.knownTechs.UnionWith(us.knownTechs);
	}

	// A weaker enemy we don't mean to conquer pays for its peace.
	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	public void AWeakerEnemyPaysForPeace(int terms) {
		FarOffWar(weAreStronger: true);
		AdvancedTuning.Override("PeaceTerms=" + terms);
		Conquest.SeekPeace(us, gameData);
		Assert.False(AtWar(us, them));
		Assert.Equal(terms == 1, us.gold > 600);
		Assert.Equal(1200, us.gold + them.gold);
	}

	// And we pay a stronger one what it asks, if we have it.
	[Theory]
	[InlineData(600, true)]
	[InlineData(0, false)]
	public void PeaceIsBoughtFromAStrongerEnemy(int gold, bool expected) {
		FarOffWar(weAreStronger: false);
		us.gold = gold;
		(us.scienceRate, us.taxRate, us.luxuryRate) = (0, 0, 10);
		Conquest.SeekPeace(us, gameData);
		Assert.Equal(expected, !AtWar(us, them));
		Assert.Equal(expected, us.gold < gold);
	}

	// Workers that stand in a neighbour's capital are for sale, and we have work
	// for them.
	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	public void AWorkerIsBoughtFromANeighbour(int buys) {
		(_, City theirs) = FoundLuxuryTraders();
		foreach (MapUnit u in us.units.Concat(them.units).ToList()) {
			u.RemoveFromPlay();
		}
		gameData.SpawnUnit(us, Unit("Spearman"), us.cities[0].location);
		gameData.SpawnUnit(them, Unit("Spearman"), theirs.location);
		MapUnit worker = gameData.SpawnUnit(them, Unit("Worker"), theirs.location);
		us.gold = 400;
		AdvancedTuning.Override("BuyWorkers=" + buys);
		Broker.PlayTurn(us, gameData);
		Assert.Equal(buys == 1 ? 1 : 0, us.units.Count(u => u.unitType.isWorker));
		Assert.Equal(buys == 1, !them.units.Contains(worker));
	}

	// A Standard AI answers our call to arms by Civ3's rules for its AIs among
	// themselves: for its price it joins, for less it doesn't. A human's call
	// is judged by the other rules.
	[Fact]
	public void AStandardAiJoinsOurWarForItsPrice() {
		Tile home = Site(t => t.GetTilesWithinRankDistance(6).Count(IsOpenLand) > 80);
		Tile Near(int distance) => home.GetTilesWithinRankDistance(distance).First(t => t.DistanceTo(home) == distance && IsOpenLand(t) && t.IsAllowCities() && t.continent == home.continent);
		Found(us, home);
		Found(them, Near(4));
		Found(third, Near(6));
		us.knownTechs.UnionWith(gameData.techs.Select(t => t.id));
		us.playerRelationships[them.id].hasEmbassy = them.playerRelationships[us.id].hasEmbassy = true;
		gameData.turn = 40;
		// Not to a war there isn't.
		Assert.Null(Civ3Talks.PriceToJoin(gameData, us, them, third));
		DeclareWar(us, third, false, gameData.turn);
		us.gold = 5000;
		them.gold = 0;
		int price = Assert.NotNull(Civ3Talks.PriceToJoin(gameData, us, them, third));
		TradeOffer Call(int gold) => new() { militaryAllianceAgainst = third.id, gold = gold };
		TradeOffer theirs = new() { militaryAllianceAgainst = third.id };
		Assert.True(Civ3Talks.Answer(gameData, them, us, Call(price), theirs));
		if (price > 0) {
			Assert.False(Civ3Talks.Answer(gameData, them, us, Call(price - 1), theirs));
		}
		// Other deals, and a human's, are for the other rules.
		Assert.Null(Civ3Talks.Answer(gameData, them, us, new TradeOffer { gold = 10 }, new TradeOffer { gold = 5 }));
		us.isHuman = true;
		Assert.Null(Civ3Talks.Answer(gameData, them, us, Call(price), theirs));
	}

	////////////////////////////////////////////////////////////////////////
	// Neighbours that may attack us

	// On Deity, a strong Standard AI with its town six tiles from ours and a
	// weaker one far off. All know each other and all techs.
	private void ADangerousNeighbour() {
		gameData.gameDifficulty = gameData.difficulties.First(d => d.Name == "Deity");
		Tile home = Site(t => t.GetTilesWithinRankDistance(6).Count(IsOpenLand) > 80);
		List<City> towns = [Found(us, home, 4), FoundAt(them, home, 6, 4), Found(third, Site(t => t.DistanceTo(home) > 28), 4)];
		foreach (MapUnit u in gameData.players.Where(p => !p.IsIndependent).SelectMany(p => p.units).ToList()) {
			u.RemoveFromPlay();
		}
		foreach (City town in towns) {
			town.owner.knownTechs.UnionWith(gameData.techs.Select(t => t.id));
			Muster(town, "Spearman", 3);
			foreach (City other in towns.Where(t => t != town)) {
				town.owner.EnsureRelationshipExists(other.owner);
				town.owner.playerRelationships[other.owner.id].hasEmbassy = true;
			}
			town.owner.gold = 500;
		}
		Muster(towns[1], "Swordsman", 20);
		Muster(towns[2], "Swordsman", 3);
		us.gold = 3000;
		gameData.turn = 200;
	}

	private void Muster(City town, string kind, int count) {
		for (int i = 0; i < count; ++i) {
			gameData.SpawnUnit(town.owner, Unit(kind), town.location);
		}
	}

	// An ally is safe from us for twenty turns: of two neighbours, the one we mean
	// to attack next isn't asked to join us against a third, even for nothing.
	[Fact]
	public async Task TheOneWeAttackNextIsNotHired() {
		Tile home = Site(t => t.GetTilesWithinRankDistance(8).Count(IsOpenLand) > 120);
		Player fourth = gameData.players.First(p => !p.isHuman && !p.IsIndependent && p != us && p != them && p != third);
		List<City> towns = [Found(us, home, 6), FoundAt(them, home, 6, 4), FoundAt(third, home, 6, 4), Found(fourth, Site(t => t.DistanceTo(home) > 28), 4)];
		foreach (MapUnit u in gameData.players.Where(p => !p.IsIndependent).SelectMany(p => p.units).ToList()) {
			u.RemoveFromPlay();
		}
		foreach (City town in towns) {
			town.owner.knownTechs.UnionWith(gameData.techs.Select(t => t.id));
			us.tileKnowledge.AddTilesToKnown(town.location);
			Muster(town, "Spearman", 2);
			foreach (City other in towns.Where(t => t != town)) {
				town.owner.EnsureRelationshipExists(other.owner);
				town.owner.playerRelationships[other.owner.id].hasEmbassy = true;
			}
		}
		Muster(towns[0], "Cavalry", 20);
		gameData.turn = 200;
		foreach (City town in towns.Take(3)) {
			DeclareWar(fourth, town.owner, false, gameData.turn);
		}
		// (No war is begun yet.)
		AdvancedTuning.Override("FirstWarTurn=300");
		await Conquest.PlayTurn(us, gameData);
		Assert.True(Conquest.IsNext(us, them) != Conquest.IsNext(us, third));
		(Player next, Player rest) = Conquest.IsNext(us, them) ? (them, third) : (third, them);
		Assert.Equal((true, false), (Conquest.KeepsFree(us, next), Conquest.KeepsFree(us, rest)));
		Broker.PlayTurn(us, gameData);
		Assert.Equal((false, true), (Broker.Allied(gameData, us, next), Broker.Allied(gameData, us, rest)));
	}

	// Nor do we sell it goods by the turn for what it gives at once: whoever owes
	// something isn't rid of it by going to war.
	[Theory]
	[InlineData(5, true)]
	[InlineData(30, false)]
	public void NoDebtIsRunUpWithANeighbour(int distance, bool binds) {
		Tile home = Site(t => t.GetTilesWithinRankDistance(6).Count(IsOpenLand) > 80);
		Found(us, home, 6);
		City theirs = distance < 10 ? FoundAt(them, home, distance, 4) : Found(them, Site(t => t.DistanceTo(home) > distance), 4);
		us.tileKnowledge.AddTilesToKnown(theirs.location);
		gameData.turn = 100;
		TradeOffer goods = new() { resources = { "Wines" } }, gold = new() { gold = 200 }, byTheTurn = new() { goldPerTurn = 5 };
		Assert.Equal(binds, Conquest.BindsUs(us, them, goods, gold));
		Assert.Equal(binds, Conquest.BindsUs(us, them, byTheTurn, gold));
		// What both give by the turn ends for both.
		Assert.False(Conquest.BindsUs(us, them, goods, goods));
		Assert.False(Conquest.BindsUs(us, them, goods, byTheTurn));
		// To a person that would tell too much.
		them.isHuman = true;
		Assert.False(Conquest.BindsUs(us, them, goods, gold));
	}

	// Nobody is paid to join us that has next to no army.
	[Theory]
	[InlineData("Insure=0.5", true)]
	[InlineData("Insure=100", false)]
	public void OnlyANeighbourWithAnArmyIsPaid(string least, bool expected) {
		ADangerousNeighbour();
		DeclareWar(us, third, false, gameData.turn);
		AdvancedTuning.Override(least);
		Broker.PlayTurn(us, gameData);
		Assert.Equal(expected, Broker.Allied(gameData, us, them));
	}

	////////////////////////////////////////////////////////////////////////
	// The United Nations

	// Five civs with a town each, the rival's with the United Nations, on the
	// turn of a vote. The last and biggest of the others stands against it. We
	// and so many of the others like the rival well enough to vote for it, and
	// the rest are at war with it.
	private Player[] VoteNear(int friends) {
		Player[] civs = gameData.players.Where(p => !p.isHuman && !p.IsIndependent).ToArray();
		Player[] others = civs.Where(p => p != us && p != them).Take(3).ToArray();
		foreach (Player p in gameData.players.Where(p => p.isHuman || !p.IsIndependent && p != us && p != them && !others.Contains(p))) {
			p.defeated = true;
		}
		Tile home = Site(t => t.GetTilesWithinRankDistance(8).Count(IsOpenLand) > 120);
		Found(us, home, 3);
		City capital = FoundAt(them, home, 4, 4);
		foreach (Player p in others) {
			FoundAt(p, home, 6, p == others[2] ? 5 : 3);
		}
		capital.AddBuilding(gameData.Buildings.First(b => b.allowDiplomaticVictory));
		foreach (Player a in others.Append(us).Append(them)) {
			foreach (Player b in others.Append(us).Append(them).Where(b => b != a)) {
				a.EnsureRelationshipExists(b);
				a.playerRelationships[b.id].hasEmbassy = false;
			}
		}
		foreach (Player p in others.Take(friends).Append(us)) {
			RegisterMultiTurnDeal(p, them, new MultiTurnDeal(DealType.DiplomaticAgreement, DealSubType.RightOfPassage, DealDetails.Exchange, 0, null, 0, 0, null));
		}
		gameData.turn = 300;
		foreach (Player p in others.Skip(friends)) {
			DeclareWar(them, p, false, gameData.turn);
		}
		us.knownTechs.UnionWith(gameData.techs.Select(t => t.id));
		gameData.victoryConditions.AllowDiplomaticVictory = true;
		gameData.unitedNations = new UnitedNationsState { votingTurn = gameData.turn };
		return others;
	}

	// The Advanced AI doesn't cast the vote that makes a rival win. One that
	// doesn't matter it casts as others do.
	[Theory]
	[InlineData(0, 1, true)]
	[InlineData(1, 1, false)]
	[InlineData(1, 0, true)]
	[InlineData(1, 2, true)]
	public void WeDontCastTheVoteThatElectsARival(int sway, int friends, bool expected) {
		VoteNear(friends);
		AdvancedTuning.Override("SwayVotes=" + sway);
		UnitedNations.ElectionResult vote = UnitedNations.HoldElection(gameData);
		Assert.Contains(them, vote.candidates);
		Assert.DoesNotContain(us, vote.candidates);
		Assert.Equal(5, vote.TotalVotes);
		Assert.Equal(1 + friends + (expected ? 1 : 0), vote.VotesFor(them));
		Assert.Equal(expected ? them : null, vote.ballots[us]);
	}

	// Where others would elect it, we go to war with it and pay them to join
	// us: none votes for its enemy. No more of them than it takes.
	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	public void ARivalAboutToBeElectedIsKeptFromIt(int sway) {
		Player[] others = VoteNear(2);
		us.gold = 9000;
		AdvancedTuning.Override("SwayVotes=" + sway);
		Assert.Equal(them, UnitedNations.HoldElection(gameData).winner);
		Votes.PlayTurn(us, gameData);
		Assert.Equal(sway == 0 ? them : null, UnitedNations.HoldElection(gameData).winner);
		Assert.Equal(sway == 1, AtWar(us, them));
		Assert.Equal(sway, others.Take(2).Count(p => AtWar(p, them)));
	}

	// With too few of them to be had, we keep the peace.
	[Fact]
	public void WeDontGoToWarOverAVoteWeCantStop() {
		Player[] others = VoteNear(3);
		us.gold = 0;
		foreach (Player p in others) {
			DeclareWar(us, p, false, gameData.turn);
		}
		AdvancedTuning.Override("SwayVotes=1");
		Votes.PlayTurn(us, gameData);
		Assert.Equal(them, UnitedNations.HoldElection(gameData).winner);
		Assert.False(AtWar(us, them));
	}

	// On other turns, or where we win ourselves, there is nothing to do.
	[Fact]
	public void NoWarOverAVoteThatIsntDue() {
		VoteNear(2);
		us.gold = 9000;
		AdvancedTuning.Override("SwayVotes=1");
		gameData.unitedNations.votingTurn = gameData.turn + 1;
		Votes.PlayTurn(us, gameData);
		Assert.False(AtWar(us, them));
	}

	////////////////////////////////////////////////////////////////////////
	// A rival's culture

	// A town of ours, where a Temple costs next to nothing and makes a thousand
	// points of culture a turn, and one of each of two others: a rival's, which
	// makes so many a turn, and a third civ's, which makes none.
	private City CultureOf(int ours, int theirs, int theirPace, int thirds, int turn = 250, int ourPace = 0) {
		gameData.turn = turn - 1;
		(gameData.victoryConditions.AllowCulturalVictory, gameData.victoryConditions.CultureAllCitiesWin) = (true, 100000);
		Tile home = Site(t => t.GetTilesWithinRankDistance(8).Count(IsOpenLand) > 120);
		City town = Found(us, home, 3), rivals = FoundAt(them, home, 4, 3), other = FoundAt(third, home, 6, 3);
		us.knownTechs.UnionWith(gameData.techs.Select(t => t.id));
		Building temple = Building("Temple"), theater = Building("Shakespeare's Theater"), chapel = Building("Sistine Chapel");
		(temple.shieldCost, temple.culturePerTurn, theater.culturePerTurn, chapel.culturePerTurn) = (1, 1000, theirPace, ourPace);
		rivals.AddBuilding(theater);
		town.AddBuilding(chapel);
		(town.perPlayerCulture[us], rivals.perPlayerCulture[them], other.perPlayerCulture[third]) = (ours, theirs, thirds);
		gameData.turn = turn;
		Empire.Refresh(us);
		return town;
	}

	// A civ with enough culture, and twice as much as anyone else, has won. The
	// rival has enough in thirty turns; while ours can still be more than half of
	// its by then, and for a while after, culture comes first.
	[Theory]
	[InlineData(40000, 0, 70000, 1000, 0, true)]
	// We'd have half of its, but by a hair.
	[InlineData(37000, 500, 70000, 1000, 0, true)]
	// Ours is enough as it is, or a third civ's: but we may be taking its towns.
	[InlineData(50000, 1000, 70000, 1000, 0, false)]
	[InlineData(40000, 0, 70000, 1000, 130000, false)]
	[InlineData(40000, 0, 70000, 1000, 130000, true, true, 5, true)]
	// It's too late.
	[InlineData(5000, 0, 70000, 1000, 0, false)]
	// It's too early to tell.
	[InlineData(9000, 0, 20000, 100, 0, false)]
	// Nobody can win that way here, or we don't look out for it.
	[InlineData(40000, 0, 70000, 1000, 0, false, false)]
	[InlineData(40000, 0, 70000, 1000, 0, false, true, 0)]
	public void ARivalsCulturalVictoryIsPrevented(int ours, int ourPace, int theirs, int theirPace, int thirds, bool expected, bool allowed = true, int worth = 5, bool war = false) {
		CultureOf(ours, theirs, theirPace, thirds, ourPace: ourPace);
		gameData.victoryConditions.AllowCulturalVictory = allowed;
		if (war) {
			DeclareWar(us, third, false, gameData.turn);
		}
		AdvancedTuning.Override("CultureRace=" + worth);
		Assert.Equal(expected ? them : null, CultureRace.Rival(us, gameData));
	}

	// Culture is worth more early on, when it pushes our borders out, and late in
	// the game only against a rival's.
	[Theory]
	[InlineData(150, 0, 1.2)]
	[InlineData(250, 0, .4)]
	[InlineData(250, 70000, 5)]
	public void CultureCountsForLittleLateInTheGame(int turn, int theirs, double expected) {
		City town = CultureOf(40000, theirs, theirs == 0 ? 0 : 1000, 0, turn);
		Building cathedral = Building("Cathedral");
		float Worth() {
			Empire empire = Empire.Refresh(us);
			return new BuildPlanner.Plan(empire).WorthOf(empire[town], cathedral);
		}
		AdvancedTuning.Override("LandWorth=0,PlanHorizon=30");
		cathedral.maintenanceCost = 0;
		cathedral.culturePerTurn = 100;
		float with = Worth();
		cathedral.culturePerTurn = 50;
		Assert.Equal(expected, (with - Worth()) / 50 / 30, .01);
	}
}
