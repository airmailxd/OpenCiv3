using System;
using System.Collections.Generic;
using System.Linq;
using C7Engine;
using C7Engine.AI;
using C7GameData;
using C7GameData.Save;
using EngineTests.Utils;
using Xunit;
using static C7GameData.PlayerRelationship;

namespace EngineTests.AI;

// What the Standard AI thinks techs are worth, and how it trades with the
// others, sets its rates and thinks of revolutions, by Civ3's own rules (see
// Civ3Techs, Civ3Trades, GovernmentAI and PlayerAI.AdjustSliders).
public sealed class Civ3TradesTest : IClassFixture<SaveGameFixture>, IDisposable {
	private readonly C7GameData.GameData gameData;
	private readonly Random originalRandom;
	private readonly Player us;
	private readonly Player them;
	private readonly Player third;

	private class LowRandom : Random {
		protected override double Sample() => 0.0;
		public override int Next(int maxValue) => 0;
	}

	private class HighRandom : Random {
		public override int Next(int maxValue) => maxValue - 1;
	}

	public Civ3TradesTest(SaveGameFixture fixture) {
		gameData = fixture.saveGame.ToGameData(fixture.behaviors);
		EngineStorage.InitializeGameDataForTests(gameData);
		EngineStorage.animationsEnabled = false;
		originalRandom = gameData.random;
		Player[] civs = gameData.players.Where(p => !p.isBarbarians && !p.isHuman).Take(3).ToArray();
		(us, them, third) = (civs[0], civs[1], civs[2]);
		foreach (Player p in civs) {
			p.playerRelationships.Clear();
			p.knownTechs.Clear();
			p.gold = 0;
			p.government = gameData.governments.First(g => g.name == "Despotism");
			Tile site = gameData.map.tiles.Where(t => t.IsLand() && !t.HasCity() && t.IsAllowCities() && !t.IsImpassable() && t.unitsOnTile.Count == 0
				&& t.neighbors.Values.All(n => n != Tile.NONE && !n.HasCity())).First();
			CityInteractions.BuildCity(site, p, p.civilization.name);
		}
		us.EnsureRelationshipExists(them);
	}

	public void Dispose() {
		gameData.random = originalRandom;
		while (EngineStorage.TryDequeueNextMessageToUI(out _)) { }
	}

	private Tech Named(string name) => gameData.techs.First(t => t.Name == name);

	private static bool Knows(Player p, Tech t) => p.knownTechs.Contains(t.id);

	private static void Learn(Player p, params Tech[] techs) {
		foreach (Tech t in techs) {
			p.knownTechs.Add(t.id);
		}
	}

	[Fact]
	public void AisSwapTechsUntilNeitherHasMoreToTeach() {
		Tech[] ours = [Named("Bronze Working"), Named("Masonry")];
		Tech[] theirs = [Named("Alphabet"), Named("Pottery")];
		Learn(us, ours);
		Learn(them, theirs);
		us.gold = them.gold = 1000;

		Civ3Trades.PlayTurn(us, gameData);

		Assert.All(ours, t => Assert.True(Knows(them, t)));
		Assert.All(theirs, t => Assert.True(Knows(us, t)));
	}

	[Fact]
	public void ATechIsSoldForItsWorthAndNotForLittle() {
		Tech tech = Named("Bronze Working");
		Learn(us, tech);
		int value = Civ3Techs.TradeValue(gameData, them, tech);

		them.gold = value / 3;
		Civ3Trades.Trade(gameData, us, them);
		Assert.False(Knows(them, tech));

		them.gold = value + 100;
		Civ3Trades.Trade(gameData, us, them);
		Assert.True(Knows(them, tech));
		Assert.Equal(100, them.gold);
		Assert.Equal(value, us.gold);
	}

	[Fact]
	public void AtWarOrWithAHumanNothingIsTraded() {
		Learn(us, Named("Bronze Working"));
		Learn(them, Named("Alphabet"));
		DeclareWar(us, them, false, gameData.turn + 10);
		Civ3Trades.PlayTurn(us, gameData);
		Assert.False(Knows(us, Named("Alphabet")));

		them.isHuman = true;
		Assert.False(Civ3Trades.Between(us, them));
	}

	// Without an embassy, and with only one side knowing Printing Press.
	[Fact]
	public void TheyIntroduceEachOther() {
		them.EnsureRelationshipExists(third);
		Assert.False(us.playerRelationships.ContainsKey(third.id));
		us.gold = 1000;
		Civ3Trades.Trade(gameData, us, them);
		Assert.False(us.playerRelationships.ContainsKey(third.id));

		Learn(them, gameData.techs.First(t => t.HasFlag(SaveTech.Flag.EnablesCommunicationTrading)));
		int value = Civ3Trades.ContactValue(gameData, us, third);
		Assert.True(value > 0);
		Civ3Trades.Trade(gameData, us, them);
		Assert.True(us.playerRelationships.ContainsKey(third.id));
		Assert.True(us.gold < 1000);
	}

	[Fact]
	public void ATechFewKnowIsWorthTwiceAsMuch() {
		Tech tech = Named("Masonry");
		them.EnsureRelationshipExists(third);
		us.EnsureRelationshipExists(third);
		Learn(us, tech);
		int one = Civ3Techs.TradeValue(gameData, them, tech);
		Learn(third, tech);
		int two = Civ3Techs.TradeValue(gameData, them, tech);
		Assert.True(one > two * 3 / 2, $"{one} {two}");
	}

	[Fact]
	public void TheyResearchWhatIsWorthMostAndLeaveWhatOthersDo() {
		gameData.random = new LowRandom();
		List<Tech> available = us.GetAvailableTechsToResearch(gameData.techs).ToList();
		int beakers = us.BeakersPerTurn();
		int most = available.Max(t => Civ3Techs.ResearchValue(gameData, us, t, beakers));
		Tech chosen = DevelopmentAI.ChooseResearch(us, gameData.techs, available);
		Assert.Equal(most, Civ3Techs.ResearchValue(gameData, us, chosen, beakers));

		us.EnsureRelationshipExists(third);
		them.SetCurrentlyResearchedTech(null);
		third.SetCurrentlyResearchedTech(null);
		int alone = Civ3Techs.ResearchValue(gameData, us, chosen, beakers);
		them.SetCurrentlyResearchedTech(chosen.id);
		third.SetCurrentlyResearchedTech(chosen.id);
		Assert.True(Civ3Techs.ResearchValue(gameData, us, chosen, beakers) <= alone / 2 + 1);
	}

	[Fact]
	public void AGovernmentsTechStartsARevolutionAtOnce() {
		Tech monarchy = gameData.techs.First(t => t.id == gameData.governments.First(g => g.name == "Monarchy").prerequisiteTech);
		us.AcquireTech(gameData, monarchy);
		Assert.True(us.government.transitionType);
	}

	[Fact]
	public void OtherwiseTheyThinkOfItNowAndThen() {
		Learn(us, gameData.techs.First(t => t.id == gameData.governments.First(g => g.name == "Monarchy").prerequisiteTech));
		bool religious = us.civilization.traits.Contains(Civilization.Trait.Religious);
		Assert.Equal(religious ? 16 : 32, GovernmentAI.Civ3RevolutionOdds(us, gameData));
		gameData.random = new HighRandom();
		GovernmentAI.PlayTurn(us, gameData);
		Assert.False(us.government.transitionType);
		gameData.random = new LowRandom();
		GovernmentAI.PlayTurn(us, gameData);
		Assert.True(us.government.transitionType);
	}

	[Fact]
	public void TheySaveThenSpendItOnResearch() {
		us.government = gameData.governments.First(g => g.name == "Monarchy");
		us.SetCurrentlyResearchedTech(Named("Masonry").id);
		foreach (MapUnit unit in us.units.ToList()) {
			unit.unitType = gameData.unitPrototypes.First(u => u.name == "Worker");
		}
		us.scienceRate = 0;
		us.gold = 0;
		PlayerAI.AdjustSliders(us);
		Assert.Equal(10, us.scienceRate + us.taxRate + us.luxuryRate);
		int saving = us.scienceRate;
		Assert.InRange(saving, 0, 4);

		us.gold = 10000;
		int gold = us.CalculateGoldPerTurn();
		PlayerAI.AdjustSliders(us);
		Assert.True(gold <= 0 || us.scienceRate == Math.Max(saving, 4) || us.scienceRate == saving + 1, $"{gold} {saving} {us.scienceRate}");
	}
}
