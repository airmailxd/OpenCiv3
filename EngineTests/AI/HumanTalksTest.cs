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

namespace EngineTests.AI;

// On a network the AIs' offers and demands hold nobody up: a human hears them
// as their turn begins (see HumanTalks). That a game at one computer waits is
// in the tests of each kind of talk.
public sealed class HumanTalksTest : IClassFixture<SaveGameFixture>, IDisposable {
	private readonly C7GameData.GameData gameData;
	private readonly Player ai;
	private readonly Player otherAi;
	private readonly Player human;
	private readonly Player otherHuman;

	public HumanTalksTest(SaveGameFixture fixture) {
		gameData = fixture.saveGame.ToGameData(fixture.behaviors);
		EngineStorage.InitializeGameDataForTests(gameData);
		EngineStorage.ResetNetworking();
		EngineStorage.pendingMessages.Clear();
		EngineStorage.messagesToUI.Clear();
		EngineStorage.animationsEnabled = false;
		EngineStorage.uiFollowsActivePlayer = false;
		Player[] civs = gameData.players.Where(p => !p.IsIndependent).Take(4).ToArray();
		(ai, otherAi, human, otherHuman) = (civs[0], civs[1], civs[2], civs[3]);
		foreach (Player p in gameData.players) {
			p.isHuman = p == human || p == otherHuman;
			p.playerRelationships.Clear();
			p.hasPlayedThisTurn = false;
		}
		foreach (Player p in civs) {
			p.gold = 100;
			Tile site = gameData.map.tiles.First(t => t.IsLand() && !t.HasCity() && t.IsAllowCities() && !t.IsImpassable() && t.unitsOnTile.Count == 0
				&& t.neighbors.Values.All(n => n != Tile.NONE && !n.HasCity()));
			CityInteractions.BuildCity(site, p, p.civilization.name);
			foreach (Player q in civs.Where(q => q != p)) {
				p.EnsureRelationshipExists(q);
			}
		}
		gameData.turn = 100;
		gameData.simultaneousTurns = true;
		Shown();
	}

	public void Dispose() {
		EngineStorage.ResetNetworking();
		EngineStorage.activePlayerID = null;
		Shown();
	}

	private static List<MessageToUI> Shown() {
		List<MessageToUI> shown = new();
		while (EngineStorage.TryDequeueNextMessageToUI(out MessageToUI msg)) {
			shown.Add(msg);
		}
		return shown;
	}

	private static void From(Player player, MessageToEngine msg) {
		msg.playerID = player.id;
		msg.send();
		EngineStorage.ProcessNextMessageToEngine();
	}

	private static TradeOffer Gold(int gold) => new() { gold = gold };

	// The AI gives its gold for less: a deal it would turn down if asked.
	private void OfferGold(Player from, Player to, int gives, int wants) {
		Assert.True(HumanTalks.Offer(gameData, from, to, Gold(gives), Gold(wants)).IsCompletedSuccessfully);
	}

	private void DemandGold(Player from, Player to, int gold) {
		Assert.True(TributeDemands.DemandFrom(from, to, Gold(gold), gameData).IsCompletedSuccessfully);
	}

	[Fact]
	public void AnOfferHoldsNobodyUpAndIsHeardAsTheTurnBegins() {
		OfferGold(ai, human, gives: 50, wants: 10);
		Assert.Empty(Shown());
		Assert.Null(EngineStorage.diplomacyPlayerID);

		// Only the one it's for hears it.
		HumanTalks.OnTurnStarted(otherHuman);
		Assert.Empty(Shown());
		HumanTalks.OnTurnStarted(human);
		MsgShowTradeOffer offer = Assert.IsType<MsgShowTradeOffer>(Assert.Single(Shown()));
		Assert.Same(human, offer.humanPlayer);

		// The AI stands by it. The other human plays on meanwhile.
		From(otherHuman, new MsgDiplomacyCompleted());
		From(human, new MsgProposeDeal(ai, offer.aiWant, offer.aiGive));
		Assert.Equal((60, 140), (ai.gold, human.gold));
		From(human, new MsgDiplomacyCompleted { ai = ai.id });
		// Once.
		From(human, new MsgProposeDeal(ai, offer.aiWant, offer.aiGive));
		Assert.Equal(140, human.gold);
	}

	[Fact]
	public void TalksComeOneAtATime() {
		OfferGold(ai, human, gives: 50, wants: 10);
		OfferGold(otherAi, human, gives: 50, wants: 20);
		HumanTalks.OnTurnStarted(human);
		Assert.Same(ai, Assert.IsType<MsgShowTradeOffer>(Assert.Single(Shown())).aiPlayer);

		// A screen they opened themselves is no answer.
		From(human, new MsgDiplomacyCompleted());
		Assert.Empty(Shown());

		From(human, new MsgDiplomacyCompleted { ai = ai.id });
		Assert.Same(otherAi, Assert.IsType<MsgShowTradeOffer>(Assert.Single(Shown())).aiPlayer);
		From(human, new MsgDiplomacyCompleted { ai = otherAi.id });
		Assert.Empty(Shown());
	}

	[Fact]
	public void BothHumansHearTheirsAtOnce() {
		OfferGold(ai, human, gives: 50, wants: 10);
		OfferGold(ai, otherHuman, gives: 50, wants: 20);
		HumanTalks.OnTurnStarted(human);
		HumanTalks.OnTurnStarted(otherHuman);
		Assert.Equal([human, otherHuman], Shown().OfType<MsgShowTradeOffer>().Select(m => m.humanPlayer));
	}

	[Fact]
	public void WhatNoLongerStandsIsntSaid() {
		OfferGold(ai, human, gives: 50, wants: 10);
		DemandGold(otherAi, human, 80);
		ai.gold = 0;
		human.gold = 70;
		HumanTalks.OnTurnStarted(human);
		Assert.Empty(Shown());
		Assert.False(PlayerRelationship.AtWar(otherAi, human));
	}

	[Fact]
	public void TributeIsPaidWhenTheHumanSaysSo() {
		DemandGold(ai, human, 80);
		Assert.Equal(100, human.gold);
		HumanTalks.OnTurnStarted(human);
		Assert.IsType<MsgShowTributeDemand>(Assert.Single(Shown()));
		From(human, new MsgRespondToTributeDemand(true) { ai = ai.id });
		From(human, new MsgDiplomacyCompleted { ai = ai.id });
		Assert.Equal((180, 20), (ai.gold, human.gold));
		Assert.Equal(gameData.turn, ai.playerRelationships[human.id].lastTributePaidTurn);
	}

	[Fact]
	public void TributeRefusedIsntPaid() {
		DemandGold(ai, human, 80);
		HumanTalks.OnTurnStarted(human);
		// An answer to someone else is none to this one.
		From(human, new MsgRespondToTributeDemand(true) { ai = otherAi.id });
		From(human, new MsgRespondToTributeDemand(false) { ai = ai.id });
		From(human, new MsgDiplomacyCompleted { ai = ai.id });
		Assert.Equal(100, human.gold);
		PlayerRelationship view = ai.playerRelationships[human.id];
		Assert.True(view.tributeBluffsCalled == 1 || PlayerRelationship.AtWar(ai, human));
	}

	// Nor is anything paid by one whose turn ran out before they answered.
	[Fact]
	public void TheEndOfTheTurnDropsWhatWasntAnswered() {
		DemandGold(ai, human, 80);
		OfferGold(otherAi, human, gives: 50, wants: 10);
		HumanTalks.OnTurnStarted(human);
		Shown();
		HumanTalks.Drop(human.id);
		From(human, new MsgRespondToTributeDemand(true) { ai = ai.id });
		From(human, new MsgDiplomacyCompleted { ai = ai.id });
		Assert.Empty(Shown().OfType<MsgShowTradeOffer>());
		Assert.Equal(100, human.gold);
		Assert.False(PlayerRelationship.AtWar(ai, human));
	}

	[Fact]
	public void TroopsInTheirLandAreToldToLeaveAsTheTurnBegins() {
		Tile land = ai.cities[0].location.neighbors.Values.First(t => t.IsLand() && !t.IsImpassable() && t.OwningPlayer() == ai);
		UnitPrototype warrior = gameData.unitPrototypes.Single(p => p.name == "Warrior");
		gameData.SpawnUnit(human, warrior, land);
		gameData.SpawnUnit(human, warrior, land);
		ai.tileKnowledge.AddTilesToKnown(land);
		ai.playerRelationships[human.id].lastWithdrawalDemandTurn = gameData.turn - 1;

		Assert.True(TerritoryDemands.MakeDemands(ai, gameData).IsCompletedSuccessfully);
		Assert.Empty(Shown().OfType<MsgShowTerritoryDemand>());
		Assert.Equal(2, land.unitsOnTile.Count);

		++gameData.turn;
		HumanTalks.OnTurnStarted(human);
		MsgShowTerritoryDemand demand = Assert.Single(Shown().OfType<MsgShowTerritoryDemand>());
		Assert.True(demand.ultimatum);
		Assert.Equal(2, demand.unitCount);
		From(human, new MsgRespondToTerritoryDemand(true) { ai = ai.id });
		From(human, new MsgDiplomacyCompleted { ai = ai.id });
		Assert.Empty(land.unitsOnTile);
		Assert.False(PlayerRelationship.AtWar(ai, human));
	}

	[Fact]
	public void RefusingToLeaveIsWar() {
		Tile land = ai.cities[0].location.neighbors.Values.First(t => t.IsLand() && !t.IsImpassable() && t.OwningPlayer() == ai);
		UnitPrototype warrior = gameData.unitPrototypes.Single(p => p.name == "Warrior");
		gameData.SpawnUnit(human, warrior, land);
		gameData.SpawnUnit(human, warrior, land);
		ai.tileKnowledge.AddTilesToKnown(land);
		TerritoryDemands.MakeDemands(ai, gameData);
		HumanTalks.OnTurnStarted(human);
		From(human, new MsgRespondToTerritoryDemand(false) { ai = ai.id });
		From(human, new MsgDiplomacyCompleted { ai = ai.id });
		Assert.True(PlayerRelationship.AtWar(ai, human));
	}
}
