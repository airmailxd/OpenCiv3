using System.Linq;
using C7Engine;
using C7GameData;
using EngineTests.Utils;
using Xunit;

namespace EngineTests.GameData;

// The barbarian uprisings when the second civ reaches an era.
public class BarbarianUprisingTest : IClassFixture<SaveGameFixture> {
	private readonly C7GameData.GameData gameData;
	private readonly Player barbarians;
	private readonly Player[] civs;

	public BarbarianUprisingTest(SaveGameFixture fixture) {
		gameData = fixture.saveGame.ToGameData(fixture.behaviors);
		EngineStorage.InitializeGameDataForTests(gameData);
		gameData.turn = 100;
		gameData.barbarianInfo.barbarianActivity = BarbarianActivity.Restless;
		barbarians = gameData.players.Single(p => p.isBarbarians);
		civs = gameData.players.Where(p => !p.IsIndependent && !p.defeated && p.isIncludedInGame).ToArray();
		CityInteractions.BuildCity(civs[0].units.First(u => u.unitType.isSettler).location, civs[0], "Test");
	}

	private int Enter(Player civ, string era) {
		civ.eraCivilopediaName = era;
		return BarbarianInteractions.OnNewEra(gameData, civ);
	}

	[Fact]
	public void TheSecondCivToReachAnEraSetsOffAnUprising() {
		Assert.Equal(0, Enter(civs[0], EraUtils.MIDDLE_AGES_CVLPD));
		Assert.Equal(16, BarbarianInteractions.UprisingUnitsPerCamp(BarbarianActivity.Restless));
		Assert.True(Enter(civs[1], EraUtils.MIDDLE_AGES_CVLPD) >= 16);
		// Camps appear for it.
		Assert.NotEmpty(gameData.map.barbarianCamps);
		Assert.All(gameData.map.barbarianCamps, camp =>
			Assert.Equal(16, camp.unitsOnTile.Count(u => u.unitType == gameData.barbarianInfo.advancedBarbarian)));

		// The third doesn't set off another, but the next era does.
		int before = barbarians.units.Count;
		if (civs.Length > 2) {
			Assert.Equal(0, Enter(civs[2], EraUtils.MIDDLE_AGES_CVLPD));
		}
		Assert.Equal(0, Enter(civs[0], EraUtils.INDUSTRIAL_AGE_CVLPD));
		Assert.Equal(before, barbarians.units.Count);
		Assert.True(Enter(civs[1], EraUtils.INDUSTRIAL_AGE_CVLPD) > 0);
	}

	[Theory]
	[InlineData(BarbarianActivity.None)]
	[InlineData(BarbarianActivity.Sedentary)]
	public void NoUprisingWithoutActiveBarbarians(BarbarianActivity activity) {
		gameData.barbarianInfo.barbarianActivity = activity;
		Enter(civs[0], EraUtils.MIDDLE_AGES_CVLPD);
		Assert.Equal(0, Enter(civs[1], EraUtils.MIDDLE_AGES_CVLPD));
		Assert.Empty(barbarians.units);
	}
}
