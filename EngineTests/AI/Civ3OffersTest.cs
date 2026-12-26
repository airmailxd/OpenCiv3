using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using C7Engine;
using C7Engine.AI;
using C7GameData;
using C7GameData.Save;
using EngineTests.Utils;
using Xunit;
using static C7GameData.PlayerRelationship;

namespace EngineTests.AI;

// What the Standard AI says to humans of its own accord, by Civ3's own rules
// (see Civ3Offers).
public sealed class Civ3OffersTest : IClassFixture<SaveGameFixture>, IDisposable {
	private readonly C7GameData.GameData gameData;
	private readonly Random originalRandom;
	private readonly Player us;
	private readonly Player them;
	private readonly Player third;

	// Every roll of one in so many comes up.
	private class LowRandom : Random {
		public override int Next(int maxValue) => 0;
	}

	// None does.
	private class HighRandom : Random {
		public override int Next(int maxValue) => maxValue - 1;
	}

	public Civ3OffersTest(SaveGameFixture fixture) {
		gameData = fixture.saveGame.ToGameData(fixture.behaviors);
		EngineStorage.InitializeGameDataForTests(gameData);
		EngineStorage.ResetNetworking();
		EngineStorage.pendingMessages.Clear();
		EngineStorage.messagesToUI.Clear();
		EngineStorage.animationsEnabled = false;
		originalRandom = gameData.random;
		Player[] civs = gameData.players.Where(p => !p.isBarbarians && !p.isHuman).Take(3).ToArray();
		(us, them, third) = (civs[0], civs[1], civs[2]);
		foreach (Player p in gameData.players) {
			p.isHuman = false;
			p.playerRelationships.Clear();
		}
		foreach (Player p in civs) {
			p.knownTechs.Clear();
			p.gold = 0;
			p.government = gameData.governments.First(g => g.name == "Despotism");
			Tile site = gameData.map.tiles.Where(t => t.IsLand() && !t.HasCity() && t.IsAllowCities() && !t.IsImpassable() && t.unitsOnTile.Count == 0
				&& t.neighbors.Values.All(n => n != Tile.NONE && !n.HasCity())).First();
			CityInteractions.BuildCity(site, p, p.civilization.name);
		}
		them.isHuman = true;
		gameData.turn = 100;
		us.EnsureRelationshipExists(them);
		them.EnsureRelationshipExists(us);
		us.playerRelationships[them.id].firstContactTurn = 10;
	}

	public void Dispose() {
		gameData.random = originalRandom;
		EngineStorage.ResetNetworking();
		while (EngineStorage.TryDequeueNextMessageToUI(out _)) { }
	}

	private Tech Named(string name) => gameData.techs.First(t => t.Name == name);

	private static void Learn(Player p, params Tech[] techs) {
		foreach (Tech t in techs) {
			p.knownTechs.Add(t.id);
		}
	}

	private static List<MessageToUI> Shown() {
		List<MessageToUI> shown = new();
		while (EngineStorage.TryDequeueNextMessageToUI(out MessageToUI msg)) {
			shown.Add(msg);
		}
		return shown;
	}

	private void Answer(MessageToEngine answer) {
		answer.playerID = them.id;
		answer.send();
		EngineStorage.ProcessNextMessageToEngine();
	}

	// A human with the tech's price is offered it.
	private Tech SellableTech(int gold = 5000) {
		Tech tech = Named("Bronze Working");
		Learn(us, tech);
		them.gold = gold;
		return tech;
	}

	[Fact]
	public void TheHumanIsAskedMoreThanATechIsWorthToThem() {
		Tech tech = SellableTech();
		gameData.random = new LowRandom();

		Civ3Offers.Deal? deal = Civ3Offers.TechOffer(gameData, us, them);

		Assert.NotNull(deal);
		Assert.Equal(tech, Assert.Single(deal.Value.WeGive.techs));
		int worth = Civ3Techs.TradeValue(gameData, them, tech);
		int asked = Civ3Offers.Asking(gameData, us, them, worth);
		Assert.InRange(deal.Value.WeWant.gold.Value, asked, asked + 10);
	}

	[Fact]
	public void AHumanWhoCannotPayIsOfferedNothing() {
		SellableTech(gold: 1);
		Assert.Null(Civ3Offers.TechOffer(gameData, us, them));
	}

	[Fact]
	public void ATechOfTheirsPaysForOurs() {
		SellableTech(gold: 5000);
		Tech theirs = Named("Alphabet");
		Learn(them, theirs);
		Civ3Offers.Deal? deal = Civ3Offers.TechOffer(gameData, us, them);
		Assert.Equal(theirs, Assert.Single(deal.Value.WeWant.techs));
	}

	// It stands by its offer, though our usual reckoning of a human's deals
	// might turn it down; and an offer changed by the human is judged anew.
	[Fact]
	public async Task AnOfferAcceptedAsItStandsIsKept() {
		Tech tech = SellableTech();
		us.playerRelationships[them.id].firstContactTurn = gameData.turn;

		Task turn = Civ3Offers.PlayTurn(us, gameData);
		MsgShowTradeOffer offer = Assert.Single(Shown().OfType<MsgShowTradeOffer>());
		Assert.Equal(tech, Assert.Single(offer.aiGive.techs));
		int price = offer.aiWant.gold.Value;
		Answer(new MsgProposeDeal(us, offer.aiWant, offer.aiGive));
		Answer(new MsgDiplomacyCompleted());
		await turn;

		Assert.Contains(tech.id, them.knownTechs);
		Assert.Equal(price, us.gold);
	}

	[Fact]
	public async Task ALesserPriceIsJudgedAnew() {
		Tech tech = SellableTech();
		us.playerRelationships[them.id].firstContactTurn = gameData.turn;

		Task turn = Civ3Offers.PlayTurn(us, gameData);
		MsgShowTradeOffer offer = Assert.Single(Shown().OfType<MsgShowTradeOffer>());
		offer.aiWant.gold = 1;
		Answer(new MsgProposeDeal(us, offer.aiWant, offer.aiGive));
		Answer(new MsgDiplomacyCompleted());
		await turn;

		Assert.DoesNotContain(tech.id, them.knownTechs);
	}

	[Fact]
	public void WhateverItSaysTheHumanThenHasThirtyTwoTurnsOfPeaceAndQuiet() {
		PlayerRelationship view = us.playerRelationships[them.id];
		Assert.True(Civ3Offers.MayTalk(gameData, us, them, view));
		view.lastDealOfferTurn = gameData.turn - 31;
		Assert.False(Civ3Offers.MayTalk(gameData, us, them, view));
		view.lastDealOfferTurn = -1;
		view.lastTributeDemandTurn = gameData.turn - 31;
		Assert.False(Civ3Offers.MayTalk(gameData, us, them, view));
		view.lastTributeDemandTurn = gameData.turn - 32;
		Assert.True(Civ3Offers.MayTalk(gameData, us, them, view));
		// Nor along with a warning to leave our land.
		view.lastWithdrawalDemandTurn = gameData.turn;
		Assert.False(Civ3Offers.MayTalk(gameData, us, them, view));
	}

	[Fact]
	public async Task ItMostlySaysNothing() {
		SellableTech();
		gameData.random = new HighRandom();
		await Civ3Offers.PlayTurn(us, gameData);
		Assert.Empty(Shown());
	}

	[Fact]
	public void ATechIsDemandedBeforeGoldAndNeverMoreThanAHundredGold() {
		them.gold = 100;
		Assert.Equal(20 + 80 / 20, Civ3Offers.Demand(gameData, us, them).gold);
		them.gold = 10;
		Assert.Equal(10, Civ3Offers.Demand(gameData, us, them).gold);
		them.gold = 50000;
		Assert.Equal(100, Civ3Offers.Demand(gameData, us, them).gold);
		them.gold = 0;
		Assert.Null(Civ3Offers.Demand(gameData, us, them));

		Tech tech = Named("Bronze Working");
		Learn(them, tech);
		them.gold = 100;
		TradeOffer tribute = Civ3Offers.Demand(gameData, us, them);
		Assert.Equal(tech, Assert.Single(tribute.techs));
		Assert.Null(tribute.gold);
	}

	// The weakest civ has the highest place: it goes to war over a refusal
	// only if it can make up the difference.
	[Fact]
	public void TheStrongGoToWarOverARefusalAndTheWeakDoNot() {
		us.civilization.aggressionLevel = 2;
		gameData.random = new HighRandom();
		foreach (MapUnit u in us.units.Concat(them.units).ToList()) {
			u.owner.units.Remove(u);
		}
		bool Strong(Player strong) {
			UnitPrototype warrior = gameData.unitPrototypes.First(u => u.name == "Warrior");
			for (int i = 0; i < 10; ++i) {
				strong.units.Add(new MapUnit(gameData.ids.CreateID("Warrior")) {
					owner = strong,
					unitType = warrior,
					experienceLevel = new ExperienceLevel("regular", "Regular", 3, 0, 0),
					location = strong.cities[0].location
				});
			}
			return Civ3Offers.RollsForWar(gameData, us, them);
		}
		Assert.True(Strong(us));
		foreach (MapUnit u in us.units.ToList()) {
			us.units.Remove(u);
		}
		gameData.random = new LowRandom();
		Assert.False(Strong(them));
	}

	[Fact]
	public void PeaceIsOfferedToAHumanAtWarAndNothingElse() {
		SellableTech();
		DeclareWar(us, them, false, gameData.turn);
		Civ3Offers.Deal? peace = Civ3Offers.Peace(gameData, us, them);
		Assert.NotNull(peace);
		Assert.True(peace.Value.WeGive.partOfPeaceTreaty);
		Assert.Null(peace.Value.WeGive.gold);
		Assert.Empty(peace.Value.WeGive.techs);
	}

	// Civ3's AI has a common enemy in mind, and nobody pays.
	[Fact]
	public void AHumanIsAskedToJoinAWarForNothing() {
		foreach (Player p in new[] { us, them }) {
			p.EnsureRelationshipExists(third);
			third.EnsureRelationshipExists(p);
			p.knownTechs.UnionWith(gameData.techs.Select(t => t.id));
			p.playerRelationships[third.id].hasEmbassy = true;
		}
		us.playerRelationships[them.id].hasEmbassy = them.playerRelationships[us.id].hasEmbassy = true;
		DeclareWar(third, us, false, gameData.turn);
		us.playerRelationships[third.id].warUnitsLost = 50;

		Civ3Offers.Deal? deal = Civ3Offers.Alliance(gameData, us, them);

		Assert.NotNull(deal);
		Assert.Equal(third.id, deal.Value.WeWant.militaryAllianceAgainst);
		Assert.Null(deal.Value.WeGive.gold);
		Assert.Null(deal.Value.WeWant.gold);
	}

	[Fact]
	public void TheAdvancedAiKeepsItsOwnWays() {
		Assert.True(Civ3Offers.Between(us, them));
		us.aiType = AiType.Advanced;
		Assert.False(Civ3Offers.Between(us, them));
	}
}
