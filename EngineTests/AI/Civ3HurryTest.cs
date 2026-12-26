using System;
using System.Linq;
using C7Engine;
using C7Engine.AI;
using C7GameData;
using EngineTests.Utils;
using Xunit;
using Strategy = C7GameData.Save.SaveUnitPrototype.Flag;

namespace EngineTests.AI;

// What the Standard AI's cities hurry, by Civ3's own rules (see Civ3Hurry).
public sealed class Civ3HurryTest : IClassFixture<SaveGameFixture>, IDisposable {
	private readonly C7GameData.GameData gameData;
	private readonly Player player;
	private readonly City city;

	public Civ3HurryTest(SaveGameFixture fixture) {
		gameData = fixture.saveGame.ToGameData(fixture.behaviors);
		EngineStorage.InitializeGameDataForTests(gameData);
		EngineStorage.animationsEnabled = false;
		player = gameData.players.First(p => !p.isBarbarians && !p.isHuman && p.units.Any(u => u.unitType.isSettler));
		city = CityInteractions.BuildCity(player.units.First(u => u.unitType.isSettler).location, player, player.GetNextCityName());
		player.government = gameData.governments.First(g => g.name == "Republic");
		player.gold = 5000;
		foreach (Tech tech in gameData.techs) {
			player.knownTechs.Add(tech.id);
		}
		// The Palace gives the capital culture, so take it away.
		city.constructed_buildings.Clear();
		Difficulty("Monarch");
	}

	public void Dispose() {
		while (EngineStorage.TryDequeueNextMessageToUI(out _)) { }
	}

	private void Difficulty(string name) => gameData.gameDifficulty = gameData.difficulties.First(d => d.Name == name);
	private Building Named(string name) => gameData.Buildings.First(b => b.name == name);
	private UnitPrototype Unit(string name) => gameData.unitPrototypes.First(u => u.name == name);

	private void SetShields(int shields) => typeof(City).GetProperty(nameof(City.shieldsStored))!.SetValue(city, shields);

	private bool Hurries(IProducible item, int stored = 1) {
		city.SetItemBeingProduced(item);
		SetShields(stored);
		city.hurriedThisTurn = false;
		Civ3Hurry.PlayTurn(player, gameData);
		return city.hurriedThisTurn;
	}

	[Fact]
	public void OnlyTheStandardAi() {
		Assert.True(Civ3Hurry.On(player));
		player.aiType = AiType.Advanced;
		Assert.False(Civ3Hurry.On(player));
	}

	[Fact]
	public void TheFirstCultureIsHurried() {
		Assert.Equal(0, city.GetCulturePerTurnRaw());
		Assert.True(Hurries(Named("Temple")));
	}

	[Fact]
	public void NothingIsHurriedFromAnEmptyBox() {
		Assert.False(Hurries(Named("Temple"), stored: 0));
	}

	[Fact]
	public void WondersAndWorkersAreNot() {
		Assert.False(Hurries(Named("The Pyramids")));
		Assert.False(Hurries(Unit("Worker")));
	}

	// An ordinary improvement only with gold over the reserve.
	[Fact]
	public void TheReserveIsKept() {
		int reserve = DevelopmentAI.StockGoldReserve(player);
		player.gold = reserve;
		Assert.False(Hurries(Named("Marketplace")));
		player.gold = reserve + 5000;
		Assert.True(Hurries(Named("Marketplace")));
	}

	// Civ3's table: 5 parts of 6 at Monarch for culture, 2 for a defender,
	// 3 for the rest, and a human pays it all.
	[Fact]
	public void AnAiPaysLess() {
		city.SetItemBeingProduced(Named("Temple"));
		SetShields(1);
		int full = city.GetHurryProductionDetails().goldCost;
		Assert.Equal(full * 5 / 6, city.GetHurryProductionDetails(Civ3Hurry.Reason.Culture).goldCost);
		Assert.Equal(full * 2 / 6, city.GetHurryProductionDetails(Civ3Hurry.Reason.Defender).goldCost);
		Assert.Equal(full * 3 / 6, city.GetHurryProductionDetails(Civ3Hurry.Reason.Ordinary).goldCost);
		// The item itself costs an AI more there.
		Difficulty("Chieftain");
		full = city.GetHurryProductionDetails().goldCost;
		Assert.Equal(full, city.GetHurryProductionDetails(Civ3Hurry.Reason.Culture).goldCost);
		int gold = player.gold;
		city.HurryProduction(Civ3Hurry.Reason.Defender);
		Assert.Equal(gold - full * 2 / 3, player.gold);
	}

	[Fact]
	public void AUnitBecomesTheOneItUpgradesTo() {
		UnitPrototype spearman = Unit("Spearman");
		UnitPrototype upgrade = spearman.GetProducibleUpgrade(city, city.GetAccessibleResources(gameData));
		Assert.NotNull(upgrade);
		Hurries(spearman);
		Assert.Equal(upgrade, city.itemBeingProduced);
	}

	[Fact]
	public void ACityInDangerSwitchesToASoldier() {
		foreach (MapUnit u in city.location.unitsOnTile.Where(u => u.unitType.defense > 0).ToList()) {
			city.location.unitsOnTile.Remove(u);
			player.units.Remove(u);
		}
		Player enemy = gameData.players.First(p => p != player && !p.IsIndependent);
		Tile near = city.location.neighbors.Values.First(t => t != Tile.NONE && t.IsLand() && t.continent == city.location.continent && t.unitsOnTile.Count == 0);
		gameData.SpawnUnit(enemy, Unit("Swordsman"), near);
		Assert.False(Hurries(Named("Granary")) && city.itemBeingProduced is UnitPrototype);
		player.DeclareWarOn(enemy, gameData.turn);
		Hurries(Named("Granary"));
		Assert.True(city.itemBeingProduced is UnitPrototype { defense: > 0 }, $"building {city.itemBeingProduced.name}");
	}
}
