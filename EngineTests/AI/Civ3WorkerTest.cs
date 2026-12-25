using System;
using System.Collections.Generic;
using System.Linq;
using C7Engine;
using C7Engine.AI;
using C7GameData;
using C7GameData.AIData;
using EngineTests.Utils;
using Xunit;

namespace EngineTests.AI;

// The Standard AI's workers by Civ3's own rules (see Civ3WorkerAI.cs). Each
// test starts with a city on bare grassland, all of it the player's.
public sealed class Civ3WorkerTest : IClassFixture<SaveGameFixture>, IDisposable {
	private readonly C7GameData.GameData gameData;
	private readonly Player player;
	private readonly City city;
	private readonly MapUnit worker;

	public Civ3WorkerTest(SaveGameFixture fixture) {
		gameData = fixture.saveGame.ToGameData(fixture.behaviors);
		EngineStorage.InitializeGameDataForTests(gameData);
		EngineStorage.animationsEnabled = false;
		player = gameData.players.First(p => !p.isBarbarians && !p.isHuman && p.units.Any(u => u.unitType.isSettler));
		Tile site = player.units.First(u => u.unitType.isSettler).location;
		foreach (Tile t in site.GetTilesWithinRankDistance(6)) {
			Terrain(t, "grassland");
			t.Resource = Resource.NONE;
			t.isBonusShield = false;
			t.riverNorth = t.riverNortheast = t.riverEast = t.riverSoutheast = t.riverSouth = t.riverSouthwest = t.riverWest = t.riverNorthwest = false;
			t.overlays.Clear();
			foreach (MapUnit u in t.unitsOnTile.ToList()) {
				gameData.RemoveUnit(u);
			}
		}
		gameData.map.recomputeContinents();
		city = CityInteractions.BuildCity(site, player, player.GetNextCityName());
		player.government = gameData.governments.First(g => g.name == "Monarchy");
		// All it takes for these jobs and no more (railroads, radar towers).
		player.knownTechs.Add(gameData.techs.First(t => t.EnablesIrrigationEverywhere).id);
		foreach (Terraform job in gameData.Terraforms.Where(t => t.RequiredTech != null && t.UIAction is C7Action.UnitClearForest
				or C7Action.UnitClearWetlands or C7Action.UnitBuildRoad or C7Action.UnitBuildMine or C7Action.UnitIrrigate)) {
			player.knownTechs.Add(job.RequiredTech);
		}
		worker = gameData.SpawnUnit(player, gameData.unitPrototypes.First(p => p.name == "Worker"), site);
	}

	public void Dispose() {
		while (EngineStorage.TryDequeueNextMessageToUI(out _)) { }
	}

	private void Terrain(Tile t, string over, string under = "grassland") {
		t.baseTerrainType = gameData.terrainTypes.First(x => x.Key == under);
		t.overlayTerrainType = gameData.terrainTypes.First(x => x.Key == over);
	}

	private Tile Neighbour(int dx, int dy) => gameData.map.tileAt(city.location.XCoordinate + dx, city.location.YCoordinate + dy);

	// The jobs the tile needs one after another, finishing each.
	private List<string> JobsOn(Tile tile) {
		List<string> jobs = new();
		for (int i = 0; i < 8 && WorkerAI.Civ3JobOn(worker, tile) is Terraform job; ++i) {
			jobs.Add(job.UIAction);
			job.OnComplete(player, tile);
		}
		return jobs;
	}

	private void Put(MapUnit unit, Tile t) {
		unit.location.unitsOnTile.Remove(unit);
		unit.location = t;
		t.unitsOnTile.Add(unit);
	}

	private Tile Rich(Tile t) {
		t.Resource = gameData.Resources.First(r => r.Category == ResourceCategory.BONUS && r.FoodBonus >= 2);
		return t;
	}

	[Fact]
	public void ForestOnGrasslandIsClearedThenRoadedThenImproved() {
		Tile t = Rich(Neighbour(1, 1));
		Terrain(t, "forest");
		List<string> jobs = JobsOn(t);
		Assert.Equal(C7Action.UnitClearForest, jobs[0]);
		Assert.Equal(C7Action.UnitBuildRoad, jobs[1]);
		Assert.Contains(jobs[2], new[] { C7Action.UnitBuildMine, C7Action.UnitIrrigate });
		Assert.Equal(3, jobs.Count);
	}

	// Tundra makes no more than the forest on it, so that stays.
	[Fact]
	public void ForestOnTundraStays() {
		Tile t = Rich(Neighbour(1, 1));
		Terrain(t, "forest", "tundra");
		Assert.Equal(new[] { C7Action.UnitBuildRoad }, JobsOn(t));
	}

	// Food beyond what a citizen eats is dug for shields.
	[Fact]
	public void ATileWithFoodToSpareIsMined() {
		Assert.Equal(new[] { C7Action.UnitBuildRoad, C7Action.UnitBuildMine }, JobsOn(Rich(Neighbour(0, 2))));
	}

	// Bare grassland feeds just its citizen: odd rows are irrigated and even
	// rows, between them, mined.
	[Fact]
	public void BareGrasslandIsIrrigatedInAlternateRows() {
		foreach ((int dx, int dy) in new[] { (1, 1), (0, 2) }) {
			Tile t = Neighbour(dx, dy);
			foreach (Tile other in city.location.GetTilesWithinRankDistance(2).Where(o => o != t && o != city.location)) {
				Terrain(other, "desert", "desert");
			}
			foreach (Tile n in t.GetTilesWithinRankDistance(1)) {
				Terrain(n, "grassland");
			}
			string improvement = t.YCoordinate % 2 != 0 ? C7Action.UnitIrrigate : C7Action.UnitBuildMine;
			Assert.Equal(new[] { C7Action.UnitBuildRoad, improvement }, JobsOn(t));
		}
	}

	[Fact]
	public void PollutionComesBeforeTheBestTile() {
		Tile dirty = Neighbour(1, 1);
		Assert.True(Tile.TryAddPollution(dirty));
		Assert.Equal(dirty, WorkerAI.Civ3TileForAWorker(city));
	}

	[Fact]
	public void AResourceTheCityLacksIsRoadedBeforeTilesAreImproved() {
		Resource luxury = gameData.Resources.First(r => r.Category == ResourceCategory.LUXURY && player.KnowsAboutResource(r));
		Tile t = Neighbour(0, 2);
		t.Resource = luxury;
		gameData.InvalidateCachedTradeNetwork();
		WorkerAIData plan = WorkerAI.MakeAiData(worker, player);
		Assert.Equal(Civ3WorkerStep.RoadTo, plan.civ3Step);
		Assert.Equal(t, plan.destination);

		// One worker is enough for it.
		worker.currentAI = new WorkerAI(plan);
		MapUnit other = gameData.SpawnUnit(player, worker.unitType, city.location);
		Assert.NotEqual(Civ3WorkerStep.RoadTo, WorkerAI.MakeAiData(other, player).civ3Step);
	}

	[Fact]
	public void AWorkerRunsFromAnEnemyThreeTilesOff() {
		Tile start = Neighbour(3, 3), near = Neighbour(5, 5);
		Player enemy = gameData.players.First(p => p.isBarbarians);
		UnitPrototype warrior = gameData.unitPrototypes.First(p => p.name == "Warrior");
		Put(worker, start);
		int from = start.DistanceTo(city.location);
		gameData.SpawnUnit(enemy, warrior, near);
		player.tileKnowledge.AddTilesToKnown(start);
		worker.movementPoints.reset(worker.MaxMovementPoints());
		worker.currentAI = new WorkerAI(WorkerAI.MakeAiData(worker, player));
		worker.currentAI.PlayTurn(player, worker).GetAwaiter().GetResult();
		Assert.True(worker.location.DistanceTo(city.location) < from, $"still {worker.location.DistanceTo(city.location)} away");
		Assert.Null(worker.WorkerJob);
	}

	[Fact]
	public void AWorkerWithNothingToDoJoinsItsCity() {
		int citizens = city.residents.Count;
		worker.movementPoints.reset(worker.MaxMovementPoints());
		worker.currentAI = new WorkerAI(new WorkerAIData { worker = worker, destination = worker.location, civ3Step = Civ3WorkerStep.GiveUp });
		worker.currentAI.PlayTurn(player, worker).GetAwaiter().GetResult();
		Assert.Equal(citizens + 1, city.residents.Count);
		Assert.DoesNotContain(worker, player.units);
	}

	[Fact]
	public void TheAdvancedAiAndTheSwitchKeepTheirOwnWorkers() {
		Assert.NotEqual(Civ3WorkerStep.None, WorkerAI.MakeAiData(worker, player).civ3Step);
		AiExperiments.Enable(player, WorkerAI.Civ3WorkersOff);
		Assert.Equal(Civ3WorkerStep.None, WorkerAI.MakeAiData(worker, player)?.civ3Step ?? Civ3WorkerStep.None);
		AiExperiments.Disable(player, WorkerAI.Civ3WorkersOff);
		player.aiType = AiType.Advanced;
		Assert.Equal(Civ3WorkerStep.None, WorkerAI.MakeAiData(worker, player)?.civ3Step ?? Civ3WorkerStep.None);
	}
}
