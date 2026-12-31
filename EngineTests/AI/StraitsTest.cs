using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using C7Engine;
using C7Engine.AI;
using C7Engine.AI.Advanced;
using C7Engine.AI.UnitAI;
using C7GameData;
using C7GameData.AIData;
using EngineTests.Utils;
using Xunit;

namespace EngineTests.AI;

// How the Advanced AI leaves an island it has to itself: over straits that a
// Galley crosses in a day (Crossings), and with ships in time for when the
// island is full (Islanders).
public sealed class StraitsTest : IClassFixture<SaveGameFixture>, IDisposable {
	private const int HomeLand = 901, OtherLand = 902;
	private readonly C7GameData.GameData gameData;
	private readonly Player us;

	public StraitsTest(SaveGameFixture fixture) {
		gameData = fixture.saveGame.ToGameData(fixture.behaviors);
		EngineStorage.InitializeGameDataForTests(gameData);
		EngineStorage.animationsEnabled = false;
		us = gameData.players.First(p => !p.isHuman && !p.IsIndependent);
		us.aiType = AiType.Advanced;
		foreach (string behaviour in AdvancedTuning.BehavioursOn(us)) {
			AiExperiments.Enable(us, behaviour);
		}
		gameData.turn = 60;
	}

	public void Dispose() {
		AdvancedTuning.Override("");
		while (EngineStorage.TryDequeueNextMessageToUI(out _)) { }
	}

	private UnitPrototype Unit(string name) => gameData.unitPrototypes.First(p => p.name == name);
	private TerrainType Terrain(string key) => gameData.terrainTypes.First(t => t.Key == key);

	private static void Turn(Tile t, TerrainType terrain, int landmass) {
		t.baseTerrainType = t.overlayTerrainType = terrain;
		t.isFreshWater = false;
		t.continent = landmass;
		t.Resource = Resource.NONE;
	}

	// Two pieces of land in the open sea with so many tiles of it between their
	// coasts, all of them known, and nobody else about. We have a town on one.
	private (City home, Tile shore) Islands(int strait) {
		Tile middle = gameData.map.tiles.First(t => t.XCoordinate > 24 && t.XCoordinate < gameData.map.numTilesWide - 24 && t.YCoordinate > 24 && t.YCoordinate < gameData.map.numTilesTall - 24);
		foreach (Tile t in middle.GetTilesWithinRankDistance(12)) {
			Assert.False(t.HasCity());
			Turn(t, Terrain("sea"), -1);
		}
		List<Tile> line = [middle];
		while (line.Count < strait + 4) {
			line.Add(line[^1].neighbors[TileDirection.EAST]);
		}
		(Tile home, Tile shore) = (line[0], line[^1]);
		foreach ((Tile t, int land) in new[] { (home, HomeLand), (shore, OtherLand) }) {
			Turn(t, Terrain("grassland"), land);
			foreach (Tile n in t.neighbors.Values) {
				Turn(n, Terrain("coast"), -1);
			}
		}
		CityInteractions.BuildCity(home, us, "Home");
		foreach (MapUnit u in gameData.players.SelectMany(p => p.units).ToList()) {
			u.RemoveFromPlay();
		}
		foreach (Tile t in middle.GetTilesWithinRankDistance(12)) {
			us.tileKnowledge.AddTilesToKnown(t);
		}
		us.knownTechs.Clear();
		us.knownTechs.Add(Unit("Galley").requiredTech.id);
		return (home.cityAtTile, shore);
	}

	private MapUnit Spawn(string kind, Tile at) => gameData.SpawnUnit(us, Unit(kind), at);

	// A Galley makes three moves: two tiles that it could sink on are behind it by
	// nightfall, and three aren't.
	[Theory]
	[InlineData(0, 0, true)]
	[InlineData(0, 1, false)]
	[InlineData(1, 1, true)]
	[InlineData(1, 2, true)]
	[InlineData(1, 3, false)]
	public void AGalleyCrossesWhatItCanInADay(int crossings, int strait, bool expected) {
		(City home, Tile shore) = Islands(strait);
		MapUnit galley = Spawn("Galley", home.location);
		Assert.Equal(3, galley.MaxMovementPoints());
		AdvancedTuning.Override("Crossings=" + crossings);
		Assert.Equal(expected, SeaRoutes.ReachableLandmasses(us).Contains(OtherLand));
		Tile coast = shore.neighbors[TileDirection.WEST];
		Assert.Equal(expected, SeaRoutes.CanSailTo(galley, coast));
		Assert.Equal(expected ? strait + 2 : -1, SeaRoutes.SailingDistances(galley).GetValueOrDefault(coast, -1));
		MapUnit settler = Spawn("Settler", home.location);
		Assert.Equal(expected, SeaRoutes.PlanVoyage(settler, shore, int.MaxValue) != null);
	}

	// Everybody else's ships keep out of such water, as they always have.
	[Fact]
	public void TheStandardAiKeepsToTheCoast() {
		(City home, Tile shore) = Islands(2);
		AdvancedTuning.Override("Crossings=1");
		us.aiType = AiType.Standard;
		MapUnit galley = Spawn("Galley", home.location);
		Assert.DoesNotContain(OtherLand, SeaRoutes.ReachableLandmasses(us));
		Assert.False(SeaRoutes.CanSailTo(galley, shore.neighbors[TileDirection.WEST]));
	}

	// With a settler aboard it goes over by day, and spends no night where it
	// could sink: it waits by the coast for the morning if it has to.
	[Theory]
	[InlineData(1)]
	[InlineData(2)]
	public async Task ASettlerIsTakenOverAStraitByDay(int strait) {
		(City home, Tile shore) = Islands(strait);
		AdvancedTuning.Override("Crossings=1");
		(MapUnit ship, MapUnit settler, MapUnit escort) = (Spawn("Galley", home.location), Spawn("Settler", home.location), Spawn("Warrior", home.location));
		SettlerAIData voyage = new() { goal = SettlerAIData.SettlerGoal.BUILD_CITY, destination = shore, landing = shore, port = home, ferry = ship, escort = escort };
		settler.currentAI = new SettlerAI(voyage);
		ship.currentAI = new FerryAI(new FerryAIData { settler = settler });
		for (int turn = 0; turn < 8 && settler.location != shore; ++turn) {
			await ship.currentAI.PlayTurn(us, ship);
			Assert.False(ship.IsInUnsafeWater(), $"night on {ship.location}");
			ship.movementPoints.reset(ship.MaxMovementPoints());
		}
		Assert.Equal(shore, settler.location);
	}

	// With an island to ourselves that is about to be full we learn to build ships
	// before anything else, the better government included.
	[Theory]
	[InlineData(0, 0, false)]
	[InlineData(5, 0, true)]
	// There is land enough for a while.
	[InlineData(5, 30, false)]
	public void ShipsComeInTimeForAFullIsland(int turnsASite, int sites, bool expected) {
		(City home, _) = Islands(2);
		if (sites > 0) {
			// The land is a continent instead.
			foreach (Tile t in home.location.GetTilesWithinRankDistance(12)) {
				if (!t.HasCity() && t.DistanceTo(home.location) < 12) {
					Turn(t, Terrain("grassland"), HomeLand);
				}
			}
		}
		AdvancedTuning.Override("IslandSite=" + turnsASite);
		// It is the next step.
		Tech ships = Unit("Galley").requiredTech;
		us.knownTechs.Clear();
		us.knownTechs.UnionWith(ResearchPlanner.PathTo(us, gameData, ships).Where(t => t != ships).Select(t => t.id));
		Assert.True(ResearchPlanner.RacesToRule(us));
		Tech First() => ResearchPlanner.Choose(us, gameData, us.GetAvailableTechsToResearch(gameData.techs).ToList());
		// Somebody lives far away. As long as scouts have land to see here, others may
		// live on that too.
		Player other = gameData.players.First(p => p != us && !p.isHuman && !p.IsIndependent);
		us.playerRelationships.Remove(other.id);
		other.defeated = false;
		CityInteractions.BuildCity(gameData.map.tiles.First(t => t.IsLand() && !t.HasCity() && t.IsAllowCities() && t.continent != HomeLand && t.DistanceTo(home.location) > 30), other, "Far");
		Tile unseen = home.location.neighbors[TileDirection.WEST];
		us.tileKnowledge.knownTiles.Remove(unseen);
		Assert.False(Islanders.Alone(us));
		Assert.NotEqual(ships, First());
		us.tileKnowledge.knownTiles.Add(unseen);
		Assert.True(Islanders.Alone(us));
		Assert.Equal(expected, First() == ships);
		if (expected) {
			// With a town of theirs on it this is a land to be fought over, and ships
			// can wait.
			other.cities[^1].location.continent = HomeLand;
			us.tileKnowledge.AddTilesToKnown(other.cities[^1].location);
			Assert.False(Islanders.Alone(us));
			Assert.NotEqual(ships, First());
		}
	}
}
