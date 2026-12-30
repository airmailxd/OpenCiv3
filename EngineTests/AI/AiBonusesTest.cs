using System;
using System.Linq;
using C7Engine;
using C7Engine.AI;
using C7GameData;
using C7GameData.Save;
using EngineTests.Utils;
using Xunit;

namespace EngineTests.AI;

// What the Advanced AI gets from the difficulty level, and what only the
// Standard AI does (see AiBonuses).
public sealed class AiBonusesTest : IClassFixture<SaveGameFixture>, IDisposable {
	private readonly SaveGameFixture fixture;
	private readonly C7GameData.GameData gameData;
	private readonly Player player;
	private readonly Player rival;

	public AiBonusesTest(SaveGameFixture fixture) {
		this.fixture = fixture;
		gameData = fixture.saveGame.ToGameData(fixture.behaviors);
		EngineStorage.InitializeGameDataForTests(gameData);
		EngineStorage.animationsEnabled = false;
		Player[] civs = gameData.players.Where(p => !p.isHuman && !p.IsIndependent).ToArray();
		player = civs[0];
		rival = civs[1];
		player.aiType = AiType.Advanced;
	}

	public void Dispose() {
		AiBonuses.AdvancedShare = AiBonuses.DefaultShare;
		while (EngineStorage.TryDequeueNextMessageToUI(out _)) { }
	}

	private Difficulty Level(string name) => gameData.difficulties.Single(d => d.Name == name);

	[Theory]
	[InlineData("Chieftain", "Regent")]
	[InlineData("Warlord", "Regent")]
	[InlineData("Regent", "Regent")]
	[InlineData("Monarch", "Regent")]
	[InlineData("Emperor", "Monarch")]
	[InlineData("Demigod", "Emperor")]
	[InlineData("Deity", "Demigod")]
	public void TheAdvancedAiPlaysOneLevelLowerAndNeverWithAPenalty(string game, string advanced) {
		gameData.gameDifficulty = Level(game);
		Assert.Equal(advanced, AiBonuses.AdvancedLevel(gameData).Name);
		Assert.Equal(advanced, gameData.AiBonusDifficulty(player).Name);
		Assert.Equal(game, gameData.AiBonusDifficulty(rival).Name);
		Assert.True(AiBonuses.ShieldCostFactor(gameData, player) <= 1);
	}

	[Fact]
	public void ItGetsAPartOfTheCheaperShieldsAndFreeUnits() {
		gameData.gameDifficulty = Level("Deity");
		Difficulty demigod = Level("Demigod");
		float whole = demigod.AiCostFactor / (float)demigod.HumanCostFactor;
		int units = demigod.AdditionalFreeUnitSupport + 5 * demigod.UnitSupportBonusForEachSettlement;
		foreach (int percent in new[] { 0, 50, 100 }) {
			AiBonuses.AdvancedShare = new AiBonuses.Share { Production = percent, Support = percent };
			Assert.Equal(1 - (1 - whole) * percent / 100, AiBonuses.ShieldCostFactor(gameData, player), 4);
			Assert.Equal(units * percent / 100, AiBonuses.FreeUnits(gameData, player, 5));
		}
		Difficulty deity = Level("Deity");
		Assert.Equal(deity.AiCostFactor / (float)deity.HumanCostFactor, AiBonuses.ShieldCostFactor(gameData, rival), 4);
		Assert.Equal(deity.AdditionalFreeUnitSupport + 5 * deity.UnitSupportBonusForEachSettlement, AiBonuses.FreeUnits(gameData, rival, 5));
	}

	[Fact]
	public void ItGrowsAndResearchesAsAHumanOnItsLevel() {
		gameData.gameDifficulty = Level("Deity");
		Assert.Equal(20, AiBonuses.FoodToGrow(gameData, player, 20));
		Assert.True(AiBonuses.FoodToGrow(gameData, rival, 20) < 20);
		// The lower the factor, the dearer the tech: a human on Demigod.
		Assert.Equal(Level("Demigod").AiCostFactor, AiBonuses.ResearchCostFactor(gameData, player));
		Assert.Equal(10, AiBonuses.ResearchCostFactor(gameData, rival));
		// But never cheaper than on Regent.
		gameData.gameDifficulty = Level("Chieftain");
		Assert.Equal(10, AiBonuses.ResearchCostFactor(gameData, player));
	}

	[Fact]
	public void AisBendInTechTradesOnlyForEachOtherIfBothAreStandard() {
		gameData.gameDifficulty = Level("Emperor");
		Assert.Equal(100, AiBonuses.TradeRate(gameData, player, rival));
		Assert.Equal(100, AiBonuses.TradeRate(gameData, rival, player));
		player.aiType = AiType.Standard;
		Assert.Equal(Level("Emperor").AIToAITradeRate, AiBonuses.TradeRate(gameData, player, rival));
	}

	[Fact]
	public void AGameCanSetTheLevelAndASaveKeepsIt() {
		gameData.gameDifficulty = Level("Regent");
		gameData.advancedAiDifficulty = Level("Monarch");
		Assert.Equal("Monarch", AiBonuses.AdvancedLevel(gameData).Name);
		C7GameData.GameData loaded = SaveGame.FromJSON(SaveGame.FromGameData(gameData).ToCompactJSON()).ToGameData(fixture.behaviors);
		Assert.Equal("Monarch", loaded.advancedAiDifficulty.Name);
		Assert.Equal("Monarch", AiBonuses.AdvancedLevel(loaded).Name);
		// A level with penalties gives none.
		gameData.advancedAiDifficulty = Level("Chieftain");
		Assert.Equal("Regent", AiBonuses.AdvancedLevel(gameData).Name);
	}
}
