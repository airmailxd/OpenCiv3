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

// How the Advanced AI looks for the civs it hasn't met: with scouts on its own
// landmass (LandExplorers) and with boats over the seas (SeaExplorers).
public sealed class ExplorersTest : IClassFixture<SaveGameFixture>, IDisposable {
	private readonly C7GameData.GameData gameData;
	private readonly Player us;
	private readonly Player stranger;

	public ExplorersTest(SaveGameFixture fixture) {
		gameData = fixture.saveGame.ToGameData(fixture.behaviors);
		EngineStorage.InitializeGameDataForTests(gameData);
		EngineStorage.animationsEnabled = false;
		Player[] civs = gameData.players.Where(p => !p.isHuman && !p.IsIndependent).ToArray();
		(us, stranger) = (civs[0], civs[1]);
		us.aiType = AiType.Advanced;
		foreach (string behaviour in AdvancedTuning.BehavioursOn(us)) {
			AiExperiments.Enable(us, behaviour);
		}
		gameData.turn = 50;
	}

	// (A civ with neither a town nor a unit is out of the game.)
	private void ClearTheLand() {
		foreach (MapUnit u in gameData.players.SelectMany(p => p.units).ToList()) {
			u.RemoveFromPlay();
		}
	}

	public void Dispose() {
		AdvancedTuning.Override("");
		while (EngineStorage.TryDequeueNextMessageToUI(out _)) { }
	}

	private UnitPrototype Unit(string name) => gameData.unitPrototypes.First(p => p.name == name);

	private static bool IsOpenLand(Tile t) => t != Tile.NONE && t.IsLand() && !t.HasCity() && t.unitsOnTile.Count == 0 && !t.hasBarbarianCamp && !t.IsImpassable();
	private static bool IsPort(Tile t) => IsOpenLand(t) && t.IsAllowCities() && t.NeighborsOcean();

	private City Found(Player owner, Tile site) {
		CityInteractions.BuildCity(site, owner, owner.civilization.name + owner.cities.Count);
		return site.cityAtTile;
	}

	private MapUnit Spawn(string kind, Tile at) => gameData.SpawnUnit(us, Unit(kind), at);

	private bool Met => us.playerRelationships.ContainsKey(stranger.id);

	private void NextTurn() {
		++gameData.turn;
		foreach (MapUnit u in us.units) {
			u.movementPoints.reset(u.MaxMovementPoints());
		}
	}

	// The land of the map's one continent, the most of it first, that can be
	// walked to from the first of its tiles.
	private Tile[] Continent() => gameData.map.tiles.Where(IsOpenLand).GroupBy(t => t.continent).OrderByDescending(g => g.Count()).First().ToArray();

	// A scout from our town and a town of a civ we haven't met far off on the
	// same land.
	private (City ours, MapUnit scout) FarFromAStranger(string kind) {
		Tile[] land = Continent();
		City ours = Found(us, land.First(t => t.IsAllowCities() && t.neighbors.Values.All(IsOpenLand)));
		Found(stranger, land.Where(t => t.IsAllowCities() && t.neighbors.Values.All(IsOpenLand)).MaxBy(t => t.DistanceTo(ours.location) <= 20 ? t.DistanceTo(ours.location) : 0));
		ClearTheLand();
		MapUnit scout = Spawn(kind, ours.location);
		scout.currentAI = new ExplorerAI(new ExplorerAIData { explorer = scout, destination = scout.location });
		return (ours, scout);
	}

	// A scout walks on over our landmass, however far, until it has met everyone
	// there. Then it is free for other work.
	[Fact]
	public async Task AScoutWalksOnUntilEverybodyIsMet() {
		(City ours, MapUnit scout) = FarFromAStranger("Scout");
		int turns = 0;
		for (; turns < 120 && !Met; ++turns) {
			await LandExplorers.PlayTurn(us);
			Assert.True(Met || LandExplorers.Has(scout));
			NextTurn();
		}
		Assert.True(Met, $"not met after {turns} turns, {scout.location.DistanceTo(ours.location)} tiles from home");
		await LandExplorers.PlayTurn(us);
		Assert.False(LandExplorers.Has(scout));
	}

	// With nobody left to meet none goes.
	[Fact]
	public async Task NoScoutWalksOnWithEverybodyMet() {
		(_, MapUnit scout) = FarFromAStranger("Scout");
		us.EnsureRelationshipExists(stranger);
		await LandExplorers.PlayTurn(us);
		Assert.False(LandExplorers.Has(scout));
		Assert.IsType<ExplorerAI>(scout.currentAI);
	}

	// Our port on the continent and a town of a civ we haven't met on an island.
	private City OverseasFromAStranger() {
		Tile home = Continent().First(IsPort);
		City port = Found(us, home);
		Found(stranger, gameData.map.tiles.Where(t => IsPort(t) && t.continent != home.continent && t.DistanceTo(home) >= 8).MinBy(t => t.DistanceTo(home)));
		ClearTheLand();
		// We have been everywhere on our own land.
		foreach (Tile t in gameData.map.tiles.Where(t => t.continent == home.continent)) {
			us.tileKnowledge.AddTilesToKnown(t);
		}
		return port;
	}

	// While there are civs we haven't met a port builds boats to look for them.
	[Fact]
	public async Task APortBuildsBoatsWhileThereAreStrangers() {
		City port = OverseasFromAStranger();
		UnitPrototype curragh = Unit("Curragh");
		await SeaExplorers.PlayTurn(us);
		Assert.Equal(0, SeaExplorers.WorthOf(us, port, curragh));
		us.knownTechs.Add(curragh.requiredTech.id);
		await SeaExplorers.PlayTurn(us);
		Assert.True(SeaExplorers.WorthOf(us, port, curragh) > 0);
		Assert.True(SeaExplorers.Missing(us) > 0);
		us.EnsureRelationshipExists(stranger);
		await SeaExplorers.PlayTurn(us);
		Assert.Equal(0, SeaExplorers.WorthOf(us, port, curragh));
		Assert.Equal(0, SeaExplorers.Missing(us));
	}

	// They sail out over the open sea, where they may sink, and find them.
	[Theory]
	[InlineData("Curragh")]
	[InlineData("Galley")]
	public async Task ABoatFindsTheStrangersOverseas(string kind) {
		City port = OverseasFromAStranger();
		MapUnit boat = Spawn(kind, port.location);
		int turns = 0;
		for (; turns < 80 && !Met; ++turns) {
			await SeaExplorers.PlayTurn(us);
			Assert.True(Met || SeaExplorers.Has(boat), $"gave up on turn {turns}");
			NextTurn();
		}
		Assert.True(Met, $"not met after {turns} turns");
		await SeaExplorers.PlayTurn(us);
		Assert.False(SeaExplorers.Has(boat));
	}

	// A Standard AI does neither.
	[Fact]
	public async Task AStandardAiSendsNone() {
		City port = OverseasFromAStranger();
		MapUnit boat = Spawn("Galley", port.location);
		us.aiType = AiType.Standard;
		await SeaExplorers.PlayTurn(us);
		await LandExplorers.PlayTurn(us);
		Assert.False(SeaExplorers.Has(boat));
		Assert.Equal(port.location, boat.location);
	}
}
