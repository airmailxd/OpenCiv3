using System;
using System.Collections.Generic;
using System.Linq;
using C7Engine;
using C7Engine.AI;
using C7GameData;
using EngineTests.Utils;
using Xunit;

namespace EngineTests.AI;

// The Standard AI's choices by Civ3's own formulas (see Civ3Style).
public sealed class Civ3StyleTest : IClassFixture<SaveGameFixture>, IDisposable {
	private readonly C7GameData.GameData gameData;
	private readonly Player player;
	private readonly City city;

	public Civ3StyleTest(SaveGameFixture fixture) {
		gameData = fixture.saveGame.ToGameData(fixture.behaviors);
		EngineStorage.InitializeGameDataForTests(gameData);
		EngineStorage.animationsEnabled = false;
		player = gameData.players.First(p => !p.isBarbarians && !p.isHuman && p.units.Any(u => u.unitType.isSettler));
		city = CityInteractions.BuildCity(player.units.First(u => u.unitType.isSettler).location, player, player.GetNextCityName());
		player.government = Government("Despotism");
	}

	public void Dispose() {
		while (EngineStorage.TryDequeueNextMessageToUI(out _)) { }
	}

	private Government Government(string name) => gameData.governments.First(g => g.name == name);

	private void LearnEverything() {
		foreach (Tech tech in gameData.techs) {
			player.knownTechs.Add(tech.id);
		}
	}

	[Fact]
	public void OnlyTheStandardAiPlaysByIt() {
		Assert.True(Civ3Style.On(player));
		player.isHuman = true;
		Assert.False(Civ3Style.On(player));
	}

	// Sizes aren't saved with the map, only which landmass each tile is on.
	[Fact]
	public void ALoadedMapKnowsItsLandmassSizes() {
		int continent = city.location.continent;
		Assert.Equal(gameData.map.tiles.Count(t => t.continent == continent), gameData.map.ContinentSize(continent));
	}

	[Fact]
	public void AnEmptyCityBuildsASoldierFirst() {
		LearnEverything();
		foreach (MapUnit u in city.location.unitsOnTile.ToList()) {
			player.units.Remove(u);
		}
		city.location.unitsOnTile.Clear();
		for (int i = 0; i < 20; ++i) {
			UnitPrototype unit = Assert.IsType<UnitPrototype>(ChooseProducible.Choose(city, player));
			Assert.True(unit.attack + unit.defense > 0, unit.name);
		}
	}

	[Fact]
	public void WealthIsWeighedLastButWeighed() {
		LearnEverything();
		List<IProducible> options = city.ListProductionOptions(gameData).ToList();
		Inflow wealth = options.OfType<Inflow>().First();
		Civ3Production.Context context = new(ChooseProducible.CalculateStats(city, player, options), city, player, options);
		float value = Civ3Production.Score(context, wealth);
		// One, the luck of two dice and at most half as much again for a
		// flavour.
		Assert.InRange(value, 0, 30);
	}

	// With nothing to pay, all of it goes to research (0x446ac0).
	[Fact]
	public void WithNoCostsAllTaxesGoToResearch() {
		foreach (MapUnit u in player.units.ToList()) {
			gameData.RemoveUnit(u);
		}
		player.gold = 100;
		PlayerAI.AdjustSliders(player);
		Assert.Equal(player.maxScienceRate, player.scienceRate);
	}

	[Fact]
	public void LuxuryIsForWarWearinessOnly() {
		Player enemy = gameData.players.First(p => p != player && !p.IsIndependent);
		player.EnsureRelationshipExists(enemy);
		player.DeclareWarOn(enemy, gameData.turn);
		player.playerRelationships[enemy.id].warWearinessPoints = 130;
		Assert.Equal(0, PlayerAI.LuxuryForWarWeariness(player));
		player.government = Government("Republic");
		Assert.InRange(PlayerAI.LuxuryForWarWeariness(player), 2, 3);
		player.playerRelationships[enemy.id].warWearinessPoints = 10;
		Assert.Equal(0, PlayerAI.LuxuryForWarWeariness(player));
	}

	[Fact]
	public void AGreatWonderWantsAnotherDefender() {
		int before = Civ3Production.WantedDefenders(city, player);
		city.AddBuilding(gameData.Buildings.First(b => b.IsGreatWonder() && !b.IsObsoleteFor(player)));
		Assert.Equal(before + 1, Civ3Production.WantedDefenders(city, player));
	}

	// Of two sites alike in land, the one 5 tiles from the nearest city
	// scores highest: 8 points a step.
	[Fact]
	public void SitesFiveTilesFromACityScoreHighest() {
		Civ3Sites.Context context = new(player);
		Dictionary<int, double> average = gameData.map.tiles
			.Where(t => t.IsLand() && t.continent == city.location.continent && Civ3Sites.IsOpenSite(t, context)
				&& context.cities.All(c => c == city || c.location.RankDistanceTo(t) > 14))
			.GroupBy(t => t.RankDistanceTo(city.location)).Where(g => g.Key is 5 or 9 or 10)
			.ToDictionary(g => g.Key, g => g.Average(t => Civ3Sites.Score(t, context)));
		Assert.True(average[5] > average[9]);
		Assert.True(average[5] > average[10]);
	}

	[Fact]
	public void TheAiLeavesDespotismAtOnceAndThenRests() {
		player.inAnarchyUntilTurn = 0;
		player.knownTechs.Add(Government("Republic").prerequisiteTech);
		Government republic = GovernmentAI.RevolutionTarget(player, gameData);
		Assert.Equal("Republic", republic?.name);

		// Not again until 16 turns after the last anarchy, 8 for a
		// religious civ.
		gameData.turn = 100;
		player.inAnarchyUntilTurn = 95;
		Assert.Null(GovernmentAI.RevolutionTarget(player, gameData));
		gameData.turn = 95 + 16;
		Assert.NotNull(GovernmentAI.RevolutionTarget(player, gameData));
	}
}
