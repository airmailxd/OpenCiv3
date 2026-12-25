using System;
using System.Collections.Generic;
using System.Linq;
using C7Engine;
using C7Engine.AI;
using C7GameData;
using EngineTests.Utils;
using Xunit;

namespace EngineTests.AI;

public sealed class AiEconomyTest : IClassFixture<SaveGameFixture>, IDisposable {
	private readonly C7GameData.GameData gameData;
	private readonly Player player;
	private readonly City city;

	public AiEconomyTest(SaveGameFixture fixture) {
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

	private void LearnTechFor(string government) {
		player.knownTechs.Add(Government(government).prerequisiteTech);
	}

	// A Republic at war whose people are weary of it (level 3 against the
	// enemy) leaves for a government without war weariness, as players saw
	// the Civ3 AI do after a long war (compendium 08 section 3.6).
	private Player WearyRepublicAtWar() {
		// How the other AIs do it; for the Standard one see Civ3TradesTest.
		AiExperiments.Enable(player, Civ3Techs.Off);
		LearnTechFor("Monarchy");
		LearnTechFor("Republic");
		player.government = Government("Republic");
		Player enemy = gameData.players.First(p => p != player && !p.isBarbarians);
		player.DeclareWarOn(enemy, gameData.turn);
		player.playerRelationships[enemy.id].warWearinessPoints = 91;
		Assert.Equal(3, Player.WarWearinessLevel(91));
		return enemy;
	}

	[Fact]
	public void AWearyAiChangesGovernmentMidWar() {
		WearyRepublicAtWar();
		Assert.True(GovernmentAI.WarPressure(player, gameData) >= GovernmentAI.SignificantWarWearinessLevel);
		GovernmentAI.PlayTurn(player, gameData);
		Assert.True(player.government.transitionType);

		gameData.turn = player.inAnarchyUntilTurn;
		GovernmentAI.PlayTurn(player, gameData);
		Assert.Equal(0, player.government.warWeariness);
	}

	[Fact]
	public void AnAiWithoutWarWearinessKeepsItsGovernmentMidWar() {
		Player enemy = WearyRepublicAtWar();
		player.playerRelationships[enemy.id].warWearinessPoints = 20;
		Assert.Equal(0, GovernmentAI.WarPressure(player, gameData));
		GovernmentAI.PlayTurn(player, gameData);
		Assert.Equal("Republic", player.government.name);
	}

	[Fact]
	public void ALongWarPressesTheAi() {
		Player enemy = WearyRepublicAtWar();
		player.playerRelationships[enemy.id].warWearinessPoints = 0;
		player.playerRelationships[enemy.id].warStartTurn = gameData.turn;
		gameData.turn += GovernmentAI.LongWarTurns;
		Assert.Equal(1, GovernmentAI.WarPressure(player, gameData));
	}

	// The project owner's decision, 2026-10-20: in Despotism the AI almost
	// never runs a gold surplus, but spends it on research.
	[Theory]
	[InlineData(0)]
	[InlineData(5)]
	[InlineData(100)]
	public void ADespotAiSpendsItsSurplusOnResearch(int gold) {
		player.gold = gold;
		PlayerAI.AdjustSliders(player);
		int gpt = player.CalculateGoldPerTurn();
		Assert.True(player.scienceRate == player.maxScienceRate || gpt <= 0 || gold < 10,
			$"science {player.scienceRate}, gold per turn {gpt}");
		Assert.True(gold + gpt >= 0);
	}

	// "lux-slider-high": without it a tenth of the cities may stay unhappy
	// (left to entertainers); with it, none.
	[Fact]
	public void LuxSliderHighLeavesNoCityUnhappy() {
		Assert.False(PlayerAI.TooManyUnhappy(player, 1, 10));
		Assert.True(PlayerAI.TooManyUnhappy(player, 2, 10));
		Assert.False(PlayerAI.TooManyUnhappy(player, 0, 10));
		AiExperiments.Enable(player, PlayerAI.LuxSliderHigh);
		Assert.True(PlayerAI.TooManyUnhappy(player, 1, 10));
		Assert.False(PlayerAI.TooManyUnhappy(player, 0, 10));
	}

	private Tech TechNamed(string name) => gameData.techs.First(t => t.Name == name);

	// The techs on the way to the best government within reach count for
	// more while in Despotism; others, and a civ without the switch, don't.
	[Fact]
	public void EarlyGovernmentRaisesTheTechsOnTheWayToTheBestGovernment() {
		int beakers = player.BeakersPerTurn();
		Tech[] all = gameData.techs.ToArray();
		double[] off = all.Select(t => DevelopmentAI.TechValue(gameData, player, t, beakers)).ToArray();
		Assert.Empty(GovernmentAI.EarlyGovernmentPath(player, gameData));

		AiExperiments.Enable(player, GovernmentAI.EarlyGovernment);
		HashSet<Tech> path = GovernmentAI.EarlyGovernmentPath(player, gameData);
		Assert.NotEmpty(path);
		Assert.True(path.Count <= GovernmentAI.EarlyGovernmentMaxTechs);
		for (int i = 0; i < all.Length; ++i) {
			double on = DevelopmentAI.TechValue(gameData, player, all[i], beakers);
			Assert.Equal(off[i] + (path.Contains(all[i]) ? GovernmentAI.EarlyGovernmentBonus : 0), on, 6);
		}
	}

	// republic-route: while in Despotism and before anyone has Philosophy,
	// the techs to Philosophy count for more; with a free tech due, Republic.
	[Fact]
	public void RepublicRouteRaisesPhilosophyTechsThenRepublic() {
		Assert.Empty(GovernmentAI.RepublicRoutePath(player, gameData));
		AiExperiments.Enable(player, GovernmentAI.RepublicRoute);
		HashSet<Tech> path = GovernmentAI.RepublicRoutePath(player, gameData);
		Assert.Contains(TechNamed("Philosophy"), path);
		Assert.Contains(TechNamed("Writing"), path);
		Tech republic = gameData.techs.First(t => t.id == gameData.governments.First(g => g.name == "Republic").prerequisiteTech);
		Assert.DoesNotContain(republic, path);
		Assert.Contains(TechNamed("Code of Laws"), path);
		foreach (Tech prereq in republic.Prerequisites) {
			if (!player.HasTech(prereq.id)) {
				Assert.Contains(prereq, path);
			}
		}

		player.freeTechsRemaining = 1;
		path = GovernmentAI.RepublicRoutePath(player, gameData);
		Assert.Equal([republic], path);
	}

	[Fact]
	public void RepublicRouteGoesStraightToRepublicOnceAnotherCivHasPhilosophy() {
		AiExperiments.Enable(player, GovernmentAI.RepublicRoute);
		Player rival = gameData.players.First(p => p != player && !p.IsIndependent);
		rival.knownTechs.Add(TechNamed("Philosophy").id);
		HashSet<Tech> path = GovernmentAI.RepublicRoutePath(player, gameData);
		Tech republic = gameData.techs.First(t => t.id == gameData.governments.First(g => g.name == "Republic").prerequisiteTech);
		Assert.Contains(republic, path);
		Assert.Contains(TechNamed("Code of Laws"), path);
	}

	[Fact]
	public void EarlyGovernmentEndsOnceAGovernmentIsKnown() {
		AiExperiments.Enable(player, GovernmentAI.EarlyGovernment);
		LearnTechFor("Monarchy");
		Assert.Empty(GovernmentAI.EarlyGovernmentPath(player, gameData));
	}

	// At war and losing, the Advanced AI stays in Despotism with the switch
	// on; at peace it revolts as soon as it knows the government. (The
	// Standard AI revolts at once, as Civ3's does: see Civ3StyleTest.)
	[Fact]
	public void EarlyGovernmentWaitsOutALosingWar() {
		player.aiType = AiType.Advanced;
		AiExperiments.Enable(player, GovernmentAI.EarlyGovernment);
		LearnTechFor("Monarchy");
		Player enemy = gameData.players.First(p => p != player && !p.isBarbarians && !p.IsIndependent);
		player.DeclareWarOn(enemy, gameData.turn);
		Tile spot = enemy.cities.Count > 0 ? enemy.cities[0].location : player.cities[0].location;
		UnitPrototype strong = gameData.unitPrototypes.OrderByDescending(u => u.attack).First(u => u.IsLandUnit());
		for (int i = 0; i < 30; ++i) {
			gameData.SpawnUnit(enemy, strong, spot);
		}
		Assert.True(PeaceAI.Assess(player, enemy) <= PeaceAI.WarOutlook.Losing);
		GovernmentAI.PlayTurn(player, gameData);
		Assert.Equal("Despotism", player.government.name);

		PlayerRelationship.SignPeaceAfterWar(player, enemy, gameData);
		GovernmentAI.PlayTurn(player, gameData);
		Assert.True(player.government.transitionType);
	}

	// Before GovernmentAI, the AI stayed in Despotism all game.
	[Fact]
	public void AiRevoltsOutOfDespotismOnceMonarchyIsKnown() {
		// How the other AIs do it; for the Standard one see Civ3TradesTest.
		AiExperiments.Enable(player, Civ3Techs.Off);
		LearnTechFor("Monarchy");
		GovernmentAI.PlayTurn(player, gameData);
		Assert.True(player.government.transitionType);
		Assert.True(player.inAnarchyUntilTurn > gameData.turn);

		gameData.turn = player.inAnarchyUntilTurn;
		GovernmentAI.PlayTurn(player, gameData);
		Assert.Equal("Monarchy", player.government.name);
	}

	[Fact]
	public void AiStaysInAnarchyUntilItEnds() {
		// How the other AIs do it; for the Standard one see Civ3TradesTest.
		AiExperiments.Enable(player, Civ3Techs.Off);
		LearnTechFor("Monarchy");
		GovernmentAI.PlayTurn(player, gameData);
		Assert.True(player.government.transitionType);

		gameData.turn = player.inAnarchyUntilTurn - 1;
		GovernmentAI.PlayTurn(player, gameData);
		Assert.True(player.government.transitionType);
	}

	[Fact]
	public void AiDoesNotRevoltWithNothingBetterAvailable() {
		GovernmentAI.PlayTurn(player, gameData);
		Assert.Equal("Despotism", player.government.name);
	}

	// script.txt, #REVOLUTIONNOTAVAILABLE: "We cannot have a revolution
	// until we discover different forms of government."
	[Fact]
	public void ARevolutionNeedsAnotherGovernmentToChangeTo() {
		Assert.False(player.CanStartRevolution(gameData));
		LearnTechFor("Monarchy");
		Assert.True(player.CanStartRevolution(gameData));
	}

	// Having switched to the best government, the AI stays with it.
	[Fact]
	public void AiDoesNotRevoltBackAndForth() {
		LearnTechFor("Monarchy");
		LearnTechFor("Republic");
		Government best = GovernmentAI.BestGovernment(player, gameData);
		player.government = best;
		foreach (Government other in player.GetAvailableGovernments(gameData).Where(g => g != best)) {
			Assert.True(GovernmentAI.Score(player, other) < GovernmentAI.Score(player, best) + GovernmentAI.RevolutionMargin);
		}
		GovernmentAI.PlayTurn(player, gameData);
		Assert.Equal(best, player.government);
	}

	// Wealth used to win in every city whenever the science slider was at
	// zero and the treasury under 100, and a city never left it.
	[Fact]
	public void AiDoesNotPickWealthWithAHealthyTreasury() {
		player.aiType = AiType.Advanced;
		foreach (Tech tech in gameData.techs) {
			player.knownTechs.Add(tech.id);
		}
		player.gold = 50;
		player.scienceRate = 0;
		player.taxRate = 10;
		Assert.True(player.CalculateGoldPerTurn() >= 0);
		for (int i = 0; i < 20; ++i) {
			Assert.IsNotType<Inflow>(ChooseProducible.Choose(city, player));
		}
	}

	[Fact]
	public void AiNeverPicksWealthEvenWhenAboutToGoBankrupt() {
		// The owner's choice for the Advanced AI.
		player.aiType = AiType.Advanced;
		// With the house rule that spares the AI building upkeep turned off,
		// so that it can run short.
		player.rules.AiBuildingMaintenancePercent = 100;
		foreach (Tech tech in gameData.techs) {
			player.knownTechs.Add(tech.id);
		}
		foreach (Building b in gameData.Buildings.Where(b => b.maintenanceCost > 0 && !b.isSmallWonder && !b.IsGreatWonder()).Take(10)) {
			city.AddBuilding(b);
		}
		player.gold = 0;
		Assert.True(player.CalculateGoldPerTurn() < 0);
		Assert.DoesNotContain(ChooseProducible.Choose(city, player), gameData.Inflows);
	}

	// The owner's choice for the Advanced AI: it never builds Explorers,
	// even knowing how. The Standard AI may, as Civ3's does.
	[Fact]
	public void AiNeverBuildsExplorers() {
		// A civ whose unique unit doesn't replace the Explorer.
		UnitPrototype explorer = gameData.unitPrototypes.First(p => p.name == "Explorer");
		Player ai = gameData.players.First(p => !p.isBarbarians && !p.isHuman && explorer.IsProducibleBy(p.civilization)
			&& p.units.Any(u => u.unitType.isSettler));
		City home = ai == player ? city
			: CityInteractions.BuildCity(ai.units.First(u => u.unitType.isSettler).location, ai, ai.GetNextCityName());
		ai.aiType = AiType.Advanced;
		foreach (Tech tech in gameData.techs) {
			ai.knownTechs.Add(tech.id);
		}
		Assert.Contains(explorer, home.ListProductionOptions(gameData));
		for (int i = 0; i < 20; ++i) {
			Assert.NotEqual<IProducible>(explorer, ChooseProducible.Choose(home, ai));
		}
	}
}
