using System.Collections.Generic;
using System.Linq;
using C7Engine;
using C7Engine.AI;
using C7GameData;
using C7GameData.Save;
using EngineTests.Utils;
using Xunit;
using static C7GameData.PlayerRelationship;

namespace EngineTests.GameData;

// Cities as deal items, and how the AI makes peace.
public class CityTradeAndPeaceTest : IClassFixture<SaveGameFixture> {
	private readonly SaveGameFixture fixture;

	public CityTradeAndPeaceTest(SaveGameFixture fixture) {
		this.fixture = fixture;
	}

	private static C7GameData.GameData Load(SaveGame save, SaveGameFixture fixture) {
		C7GameData.GameData gameData = save.ToGameData(fixture.behaviors);
		EngineStorage.InitializeGameDataForTests(gameData);
		EngineStorage.animationsEnabled = false;
		return gameData;
	}

	private static bool IsEmptyLand(Tile t) {
		return t.IsLand() && t.unitsOnTile.Count == 0 && !t.HasCity() && !t.hasBarbarianCamp && !t.IsImpassable();
	}

	private static City BuildCity(C7GameData.GameData gameData, Player owner) {
		Tile tile = gameData.map.tiles.First(t => IsEmptyLand(t) && t.IsAllowCities()
			&& t.neighbors.Values.All(n => n == Tile.NONE || (!n.HasCity() && n.neighbors.Values.All(nn => nn == Tile.NONE || !nn.HasCity()))));
		return CityInteractions.BuildCity(tile, owner, $"{owner.civilization.noun} {owner.cities.Count}");
	}

	// As if everyone had sailed around the world.
	private static void EveryoneKnowsEveryCity(C7GameData.GameData gameData) {
		foreach (Player player in gameData.players) {
			foreach (City city in gameData.cities) {
				player.tileKnowledge.AddTilesToKnown(city.location);
			}
		}
	}

	private static void RemoveAllUnits(C7GameData.GameData gameData, Player player) {
		foreach (MapUnit unit in player.units.ToList()) {
			gameData.RemoveUnit(unit);
		}
	}

	private static void SpawnArmy(C7GameData.GameData gameData, Player player, int count) {
		UnitPrototype warrior = gameData.unitPrototypes.Single(p => p.name == "Warrior");
		Tile tile = player.cities[0].location;
		for (int i = 0; i < count; ++i) {
			gameData.SpawnUnit(player, warrior, tile);
		}
	}

	private static void LetThemTalk(Player a, Player b) {
		a.playerRelationships[b.id].refuseContactUntilTurn = -1;
		b.playerRelationships[a.id].refuseContactUntilTurn = -1;
	}

	[Fact]
	public void HumansCanTradeCities() {
		C7GameData.GameData gameData = Load(SaveGameFixture.TwoHumanSave(), fixture);
		Player[] humans = gameData.players.Where(p => p.isHuman).ToArray();
		Player giver = humans[0], receiver = humans[1];
		giver.EnsureRelationshipExists(receiver);
		City capital = BuildCity(gameData, giver);
		City other = BuildCity(gameData, giver);
		BuildCity(gameData, receiver);
		Assert.True(capital.IsCapital());

		// Not the capital, nor the last city.
		Assert.NotNull(TradeOffer.ProblemWithDeal(gameData, giver, receiver, new TradeOffer { cities = [capital] }, new TradeOffer()));
		Assert.NotNull(TradeOffer.ProblemWithDeal(gameData, giver, receiver, new TradeOffer { cities = [capital, other] }, new TradeOffer()));
		// Nor someone else's.
		Assert.NotNull(TradeOffer.ProblemWithDeal(gameData, receiver, giver, new TradeOffer { cities = [other] }, new TradeOffer()));

		// Nor one the receiver hasn't discovered, which isn't shown either.
		receiver.tileKnowledge.knownTiles.Remove(other.location);
		Assert.Empty(TradeOffer.TradableCities(giver, receiver));
		Assert.Contains("discovered", TradeOffer.ProblemWithDeal(gameData, giver, receiver, new TradeOffer { cities = [other] }, new TradeOffer()));
		Assert.Contains("discovered", TradeOffer.ProblemWithDeal(gameData, receiver, giver, new TradeOffer(), new TradeOffer { cities = [other] }));
		EveryoneKnowsEveryCity(gameData);
		Assert.Equal([other], TradeOffer.TradableCities(giver, receiver));

		giver.gold = 0;
		receiver.gold = 100;
		TradeOffer gives = new() { cities = [other] };
		TradeOffer wants = new() { gold = 100 };
		Assert.Null(TradeOffer.ProblemWithDeal(gameData, giver, receiver, gives, wants));
		Assert.True(receiver.ExecuteDeal(gameData, giver, gives, wants));

		Assert.Same(receiver, other.owner);
		Assert.Contains(other, receiver.cities);
		Assert.DoesNotContain(other, giver.cities);
		Assert.Equal(100, giver.gold);
		// A city traded away doesn't resist.
		Assert.False(other.IsInResistance);
	}

	// A LAN guest is told which of its own cities the others know, so that it
	// can offer them, and no more than that.
	[Fact]
	public void AGuestKnowsWhichOfItsCitiesTheOthersHaveDiscovered() {
		C7GameData.GameData gameData = Load(SaveGameFixture.TwoHumanSave(), fixture);
		Player[] humans = gameData.players.Where(p => p.isHuman).ToArray();
		Player guest = humans[0], other = humans[1];
		BuildCity(gameData, guest);
		City seen = BuildCity(gameData, guest), unseen = BuildCity(gameData, guest);
		other.tileKnowledge.knownTiles.Remove(unseen.location);
		other.tileKnowledge.AddTileToKnown(seen.location);

		SaveGame sent = C7Engine.Network.SnapshotFilter.Filter(C7Engine.Network.LanProtocol.SnapshotOf(gameData),
			C7Engine.Network.SnapshotFilter.ViewOf(gameData, [guest.id]));
		HashSet<int> known = SavePlayer.DecodeTileIndices(sent.Players.Single(p => p.id == other.id).knownTileIndices).ToHashSet();
		Assert.Contains(gameData.map.tiles.IndexOf(seen.location), known);
		Assert.DoesNotContain(gameData.map.tiles.IndexOf(unseen.location), known);
	}

	private static MapUnit Spawn(C7GameData.GameData gameData, Player owner, string prototype, Tile tile) {
		gameData.SpawnUnit(owner, gameData.unitPrototypes.Single(p => p.name == prototype), tile);
		return tile.unitsOnTile.Last();
	}

	// Per the project owner, the units of a city given away in a deal move
	// to their civ's nearest city.
	[Fact]
	public void UnitsInACityTradedAwayGoToTheNearestCity() {
		C7GameData.GameData gameData = Load(SaveGameFixture.TwoHumanSave(), fixture);
		Player[] humans = gameData.players.Where(p => p.isHuman).ToArray();
		Player giver = humans[0], receiver = humans[1];
		giver.EnsureRelationshipExists(receiver);
		BuildCity(gameData, giver);
		City traded = BuildCity(gameData, giver);
		BuildCity(gameData, giver);
		BuildCity(gameData, receiver);
		EveryoneKnowsEveryCity(gameData);

		MapUnit warrior = Spawn(gameData, giver, "Warrior", traded.location);
		MapUnit worker = Spawn(gameData, giver, "Worker", traded.location);
		City nearest = warrior.FindNearestOwnCity(except: traded);
		Assert.NotNull(nearest);
		Assert.NotSame(traded, nearest);

		Assert.True(receiver.ExecuteDeal(gameData, giver, new TradeOffer { cities = [traded] }, new TradeOffer()));
		Assert.Same(receiver, traded.owner);
		Assert.Same(nearest.location, warrior.location);
		Assert.Same(giver, warrior.owner);
		Assert.Contains(worker.location, giver.cities.Select(c => c.location));
		Assert.Same(giver, worker.owner);
		Assert.DoesNotContain(traded.location.unitsOnTile, u => u.owner == giver);
	}

	// With no other city to go to, they leave for the nearest free tile,
	// or are lost (UNVERIFIED).
	[Fact]
	public void UnitsOfACivWithNoOtherCityLeaveForAFreeTile() {
		C7GameData.GameData gameData = Load(SaveGameFixture.TwoHumanSave(), fixture);
		Player[] humans = gameData.players.Where(p => p.isHuman).ToArray();
		Player giver = humans[0], receiver = humans[1];
		giver.EnsureRelationshipExists(receiver);
		City traded = BuildCity(gameData, giver);
		BuildCity(gameData, receiver);
		MapUnit warrior = Spawn(gameData, giver, "Warrior", traded.location);
		Assert.Null(warrior.FindNearestOwnCity(except: traded));

		CityInteractions.TransferCity(traded, receiver, viaDeal: true);
		Assert.DoesNotContain(warrior, traded.location.unitsOnTile);
		if (giver.units.Contains(warrior)) {
			Assert.NotSame(receiver, warrior.location.OwningPlayer());
			Assert.False(warrior.location.HasCity());
		}
	}

	private (C7GameData.GameData gameData, Player ai, Player human) AIAndHuman() {
		C7GameData.GameData gameData = Load(fixture.saveGame, fixture);
		Player human = gameData.players.First(p => p.isHuman);
		Player ai = gameData.players.First(p => !p.isHuman && !p.isBarbarians);
		human.EnsureRelationshipExists(ai);
		BuildCity(gameData, ai);
		BuildCity(gameData, ai);
		BuildCity(gameData, ai);
		BuildCity(gameData, human);
		EveryoneKnowsEveryCity(gameData);
		return (gameData, ai, human);
	}

	[Fact]
	public void TheAIWontGiveACityAwayInPeacetime() {
		(C7GameData.GameData gameData, Player ai, Player human) = AIAndHuman();
		City city = ai.cities.First(c => !c.IsCapital());
		human.gold = 100000;

		TradeOffer humanGives = new() { gold = 100000 };
		TradeOffer aiGives = new() { cities = [city] };
		Assert.Null(TradeOffer.ProblemWithDeal(gameData, human, ai, humanGives, aiGives));
		Assert.False(ai.WouldAcceptDealFrom(gameData, human, humanGives, aiGives));
	}

	[Fact]
	public void TheAIGivesNothingForACity() {
		(C7GameData.GameData gameData, Player ai, Player human) = AIAndHuman();
		BuildCity(gameData, human);
		City humanCity = human.cities.First(c => !c.IsCapital());
		TradeOffer cityOffer = new() { cities = [humanCity] };
		Assert.Equal(0, cityOffer.GoldEquivalentFor(gameData, ai));

		// Not even a little gold.
		ai.gold = 100;
		TradeOffer aiGives = new() { gold = 1 };
		Assert.False(ai.WouldAcceptDealFrom(gameData, human, cityOffer, aiGives));
	}

	// The Standard AI weighs peace as Civ3's does (0x442cd0): each side's
	// wish for peace is worth gold, and a city goes only for peace alone.
	[Fact]
	public void TheStandardAiSellsPeaceForTheDifferenceInWishes() {
		(C7GameData.GameData gameData, Player ai, Player human) = AIAndHuman();
		ai.DeclareWarOn(human, gameData.turn);
		LetThemTalk(ai, human);
		RemoveAllUnits(gameData, human);
		SpawnArmy(gameData, ai, 20);
		int price = Civ3Talks.WantsPeace(gameData, human, ai) - Civ3Talks.WantsPeace(gameData, ai, human);
		Assert.True(price > 0, $"price {price}");

		human.gold = 1000;
		TradeOffer Peace(int gold) => new() { partOfPeaceTreaty = true, gold = gold };
		Assert.False(PeaceAI.WouldAcceptPeace(gameData, ai, human, Peace(price - 1), Peace(0), price - 1, 0));
		Assert.True(PeaceAI.WouldAcceptPeace(gameData, ai, human, Peace(price), Peace(0), price, 0));
		// It asks for just that, and proposes nothing they can't pay.
		Assert.Equal(price, PeaceAI.BuildPeaceOffer(gameData, ai, human).Value.weWant.gold);
		human.gold = price - 1;
		Assert.Null(PeaceAI.BuildPeaceOffer(gameData, ai, human));
	}

	[Fact]
	public void TheStandardAiTakesACityForPeaceButNoSwapOfOne() {
		(C7GameData.GameData gameData, Player ai, Player human) = AIAndHuman();
		City city = BuildCity(gameData, human);
		ai.DeclareWarOn(human, gameData.turn);
		LetThemTalk(ai, human);
		RemoveAllUnits(gameData, human);
		SpawnArmy(gameData, ai, 20);
		// A town of one is worth 10, twice over, twice again with room for
		// more cities, and more for what lies about it.
		Assert.True(PeaceAI.Civ3CityWorth(gameData, ai, city) >= 20);
		int before = PeaceAI.Civ3CityWorth(gameData, ai, city);
		city.AddBuilding(gameData.Buildings.First(b => b.IsGreatWonder() && !b.IsObsoleteFor(ai)));
		Assert.True(PeaceAI.Civ3CityWorth(gameData, ai, city) >= before + 400);

		TradeOffer cityOffer = new() { partOfPeaceTreaty = true, cities = [city] };
		int price = Civ3Talks.WantsPeace(gameData, human, ai) - Civ3Talks.WantsPeace(gameData, ai, human);
		int rest = price - PeaceAI.Civ3CityWorth(gameData, ai, city);
		Assert.True(PeaceAI.WouldAcceptPeace(gameData, ai, human, cityOffer, new TradeOffer { partOfPeaceTreaty = true }, rest, 0));
		Assert.False(PeaceAI.WouldAcceptPeace(gameData, ai, human, cityOffer, new TradeOffer { partOfPeaceTreaty = true }, rest - 1, 0));
		Assert.False(PeaceAI.WouldAcceptPeace(gameData, ai, human, cityOffer, new TradeOffer { partOfPeaceTreaty = true, gold = 1 }, price, 1));
	}

	// Below, the older AI's peace, which the Advanced AI still makes.
	[Fact]
	public void ALosingAICedesACityForPeace() {
		(C7GameData.GameData gameData, Player ai, Player human) = AIAndHuman();
		ai.aiType = AiType.Advanced;
		human.DeclareWarOn(ai, gameData.turn);
		LetThemTalk(ai, human);
		RemoveAllUnits(gameData, ai);
		SpawnArmy(gameData, human, 20);
		Assert.Equal(PeaceAI.WarOutlook.LosingBadly, PeaceAI.Assess(ai, human));

		(TradeOffer weGive, TradeOffer weWant)? offer = PeaceAI.BuildPeaceOffer(gameData, ai, human);
		Assert.NotNull(offer);
		(TradeOffer aiGives, TradeOffer aiWants) = offer.Value;
		City ceded = Assert.Single(aiGives.cities);
		Assert.False(ceded.IsCapital());
		Assert.True(aiGives.partOfPeaceTreaty);

		// The human accepts by proposing the same deal back.
		Assert.True(ai.WouldAcceptDealFrom(gameData, human, aiWants, aiGives));
		Assert.True(ai.ExecuteDeal(gameData, human, aiWants, aiGives));

		Assert.False(AtWar(ai, human));
		Assert.Same(human, ceded.owner);
		Assert.False(ceded.IsInResistance);
	}

	[Fact]
	public void ALosingAIWontCedeMoreThanItMust() {
		(C7GameData.GameData gameData, Player ai, Player human) = AIAndHuman();
		human.DeclareWarOn(ai, gameData.turn);
		LetThemTalk(ai, human);
		RemoveAllUnits(gameData, ai);
		SpawnArmy(gameData, human, 20);

		TradeOffer peace = new() { partOfPeaceTreaty = true };
		TradeOffer twoCities = new() { partOfPeaceTreaty = true, cities = ai.cities.Where(c => !c.IsCapital()).Take(2).ToList() };
		Assert.False(ai.WouldAcceptDealFrom(gameData, human, peace, twoCities));
	}

	[Fact]
	public void ADominatingAIDemandsACityForPeace() {
		(C7GameData.GameData gameData, Player ai, Player human) = AIAndHuman();
		ai.aiType = AiType.Advanced;
		BuildCity(gameData, human);
		EveryoneKnowsEveryCity(gameData);
		ai.DeclareWarOn(human, gameData.turn);
		LetThemTalk(ai, human);
		RemoveAllUnits(gameData, human);
		SpawnArmy(gameData, ai, 20);
		Assert.Equal(PeaceAI.WarOutlook.Dominating, PeaceAI.Assess(ai, human));

		// Peace for nothing won't do.
		TradeOffer peace = new() { partOfPeaceTreaty = true };
		Assert.False(ai.WouldAcceptDealFrom(gameData, human, peace, new TradeOffer { partOfPeaceTreaty = true }));

		(TradeOffer weGive, TradeOffer weWant)? offer = PeaceAI.BuildPeaceOffer(gameData, ai, human);
		Assert.NotNull(offer);
		City demanded = Assert.Single(offer.Value.weWant.cities);
		Assert.Same(human, demanded.owner);
		Assert.True(ai.WouldAcceptDealFrom(gameData, human, offer.Value.weWant, offer.Value.weGive));
	}

	[Fact]
	public void AnEvenWarGetsNoPeaceProposal() {
		(C7GameData.GameData gameData, Player ai, Player human) = AIAndHuman();
		human.DeclareWarOn(ai, gameData.turn);
		RemoveAllUnits(gameData, ai);
		RemoveAllUnits(gameData, human);
		Assert.Equal(PeaceAI.WarOutlook.Even, PeaceAI.Assess(ai, human));
		Assert.Null(PeaceAI.BuildPeaceOffer(gameData, ai, human));
	}

	// An even war that has gone on long enough ends in peace on equal
	// terms (see PeaceAI.StalemateTurns).
	[Fact]
	public void AStalemateEndsInWhitePeace() {
		(C7GameData.GameData gameData, Player ai, Player human) = AIAndHuman();
		ai.aiType = AiType.Advanced;
		human.DeclareWarOn(ai, gameData.turn);
		RemoveAllUnits(gameData, ai);
		RemoveAllUnits(gameData, human);
		gameData.turn += PeaceAI.StalemateTurns;

		(TradeOffer weGive, TradeOffer weWant)? offer = PeaceAI.BuildPeaceOffer(gameData, ai, human);
		Assert.NotNull(offer);
		Assert.Empty(offer.Value.weGive.techs);
		Assert.Empty(offer.Value.weGive.cities);
		Assert.Empty(offer.Value.weWant.cities);
		Assert.True(PeaceAI.WouldAcceptPeace(gameData, ai, human, offer.Value.weWant, offer.Value.weGive, 0, 0));
	}

	// A war across the sea, which neither side's land units can fight, is
	// even whatever the armies, and ends in white peace.
	[Fact]
	public void AWarNeitherSideCanReachIsEven() {
		(C7GameData.GameData gameData, Player ai, Player human) = AIAndHuman();
		ai.aiType = AiType.Advanced;
		human.DeclareWarOn(ai, gameData.turn);
		SpawnArmy(gameData, ai, 10);
		foreach (City c in human.cities) {
			c.location.continent = -99;
		}

		Assert.False(PeaceAI.CanFightEachOther(ai, human));
		Assert.Equal(PeaceAI.WarOutlook.Even, PeaceAI.Assess(ai, human));
		Assert.NotNull(PeaceAI.BuildPeaceOffer(gameData, ai, human));
	}

	// What a losing AI offers is enough for one that's winning, or the two
	// would fight for ever.
	[Fact]
	public void ALosersOfferMeetsTheWinnersPrice() {
		Assert.True(PeaceAI.PeaceTributePerCity <= PeaceAI.ConcessionPerCityWhenLosing);
	}

	// Not while allied against them: peace would break the alliance.
	[Fact]
	public void NoPeaceWhileAlliedAgainstThem() {
		(C7GameData.GameData gameData, Player ai, Player human) = AIAndHuman();
		human.DeclareWarOn(ai, gameData.turn);
		RemoveAllUnits(gameData, ai);
		RemoveAllUnits(gameData, human);
		Player ally = gameData.players.First(p => p != ai && p != human && !p.isBarbarians);
		ai.EnsureRelationshipExists(ally);
		ally.EnsureRelationshipExists(human);
		Pacts.SignMilitaryAlliance(gameData, ai, ally, human);

		Assert.True(PeaceAI.AlliedAgainst(ai, human));
		Assert.False(PeaceAI.WouldAcceptPeace(gameData, ai, human, new TradeOffer { partOfPeaceTreaty = true }, new TradeOffer { partOfPeaceTreaty = true }, 0, 0));
	}

	// (a) What each side has lost in the current war is recorded, and
	// cleared when the war ends or a new one starts.
	[Fact]
	public void WarLossesAreRecordedForTheCurrentWarOnly() {
		(C7GameData.GameData gameData, Player ai, Player human) = AIAndHuman();
		PlayerRelationship.RecordWarLoss(ai, human, units: 3);
		Assert.Equal(0, PeaceAI.WarLosses(ai, human));

		human.DeclareWarOn(ai, gameData.turn);
		PlayerRelationship.RecordWarLoss(ai, human, units: 3, cities: 1);
		Assert.Equal(3 + PeaceAI.CityLossWeight, PeaceAI.WarLosses(ai, human));
		Assert.Equal(0, PeaceAI.WarLosses(human, ai));

		PlayerRelationship.SignPeaceAfterWar(ai, human, gameData);
		Assert.Equal(0, PeaceAI.WarLosses(ai, human));
		PlayerRelationship.RecordWarLoss(ai, human, units: 2);
		gameData.turn += 20;
		human.DeclareWarOn(ai, gameData.turn);
		Assert.Equal(0, PeaceAI.WarLosses(ai, human));
	}

	// (a) An AI with the bigger army that keeps losing battles is losing
	// the war, and asks for peace.
	[Fact]
	public void AnAiLosingItsBattlesIsLosingWhateverItsArmy() {
		(C7GameData.GameData gameData, Player ai, Player human) = AIAndHuman();
		human.DeclareWarOn(ai, gameData.turn);
		LetThemTalk(ai, human);
		RemoveAllUnits(gameData, human);
		SpawnArmy(gameData, ai, 20);
		Assert.Equal(PeaceAI.WarOutlook.Dominating, PeaceAI.Assess(ai, human));

		PlayerRelationship.RecordWarLoss(ai, human, units: 15);

		Assert.True(PeaceAI.PeaceOutlook(gameData, ai, human) <= PeaceAI.WarOutlook.Losing);
		Assert.NotNull(PeaceAI.BuildPeaceOffer(gameData, ai, human));
		TradeOffer peace = new() { partOfPeaceTreaty = true };
		Assert.True(ai.WouldAcceptDealFrom(gameData, human, peace, new TradeOffer { partOfPeaceTreaty = true }));
	}

	// (a) A fight that's even in losses is tipped only by a far bigger
	// army, and only to winning.
	[Fact]
	public void EvenLossesAreTippedOnlyByAFarBiggerArmy() {
		(C7GameData.GameData gameData, Player ai, Player human) = AIAndHuman();
		human.DeclareWarOn(ai, gameData.turn);
		RemoveAllUnits(gameData, ai);
		RemoveAllUnits(gameData, human);
		PlayerRelationship.RecordWarLoss(ai, human, units: 5);
		PlayerRelationship.RecordWarLoss(human, ai, units: 5);
		Assert.Equal(PeaceAI.WarOutlook.Even, PeaceAI.PeaceOutlook(gameData, ai, human));

		SpawnArmy(gameData, ai, 20);
		Assert.Equal(PeaceAI.WarOutlook.Winning, PeaceAI.PeaceOutlook(gameData, ai, human));
	}

	// (b) A long war wears down a winner: a step every LongWarTurns, until
	// it takes plain peace.
	[Fact]
	public void ALongWarEndsInPlainPeaceEvenForAWinner() {
		(C7GameData.GameData gameData, Player ai, Player human) = AIAndHuman();
		ai.aiType = AiType.Advanced;
		ai.DeclareWarOn(human, gameData.turn);
		LetThemTalk(ai, human);
		RemoveAllUnits(gameData, human);
		SpawnArmy(gameData, ai, 20);
		TradeOffer Peace() => new() { partOfPeaceTreaty = true };
		Assert.Equal(PeaceAI.WarOutlook.Dominating, PeaceAI.PeaceOutlook(gameData, ai, human));
		Assert.False(ai.WouldAcceptDealFrom(gameData, human, Peace(), Peace()));

		gameData.turn += PeaceAI.LongWarTurns;
		LetThemTalk(ai, human);
		Assert.Equal(PeaceAI.WarOutlook.Winning, PeaceAI.PeaceOutlook(gameData, ai, human));

		gameData.turn += PeaceAI.LongWarTurns;
		Assert.Equal(PeaceAI.WarOutlook.Even, PeaceAI.PeaceOutlook(gameData, ai, human));
		Assert.True(ai.WouldAcceptDealFrom(gameData, human, Peace(), Peace()));
		// And proposes it.
		(TradeOffer weGive, TradeOffer weWant)? offer = PeaceAI.BuildPeaceOffer(gameData, ai, human);
		Assert.NotNull(offer);
		Assert.Empty(offer.Value.weWant.cities);
		Assert.Null(offer.Value.weWant.gold);
	}

	// (c) Asked what it wants for peace, a winning AI names the least gold
	// that will do, and the deal goes through.
	[Fact]
	public void AWinningAiNamesItsPriceForPeace() {
		(C7GameData.GameData gameData, Player ai, Player human) = AIAndHuman();
		ai.DeclareWarOn(human, gameData.turn);
		LetThemTalk(ai, human);
		RemoveAllUnits(gameData, human);
		SpawnArmy(gameData, ai, 20);
		human.gold = 1000;

		(TradeOffer humanGives, TradeOffer humanWants)? terms = PeaceAI.PeaceTermsFor(gameData, ai, human);
		Assert.NotNull(terms);
		int gold = terms.Value.humanGives.gold ?? 0;
		Assert.InRange(gold, 1, 1000);
		Assert.True(ai.WouldAcceptDealFrom(gameData, human, terms.Value.humanGives, terms.Value.humanWants));
		// One less won't do.
		TradeOffer less = new() { partOfPeaceTreaty = true, gold = gold - 1 };
		Assert.False(ai.WouldAcceptDealFrom(gameData, human, less, terms.Value.humanWants));
		Assert.True(ai.ExecuteDeal(gameData, human, terms.Value.humanGives, terms.Value.humanWants));
		Assert.False(AtWar(ai, human));
	}

	// (c) With nothing the AI would take, there are no terms; the human
	// asks with MsgAskForPeaceTerms and hears back with MsgPeaceTerms.
	[Fact]
	public void AnAiWithNoTermsSaysSo() {
		(C7GameData.GameData gameData, Player ai, Player human) = AIAndHuman();
		ai.DeclareWarOn(human, gameData.turn);
		LetThemTalk(ai, human);
		RemoveAllUnits(gameData, human);
		SpawnArmy(gameData, ai, 20);
		human.gold = 0;
		human.knownTechs.Clear();
		Assert.Null(PeaceAI.PeaceTermsFor(gameData, ai, human));

		EngineStorage.messagesToUI.Clear();
		EngineStorage.activePlayerID = human.id;
		new MsgAskForPeaceTerms(ai) { playerID = human.id }.send();
		EngineStorage.ProcessNextMessageToEngine();
		MsgPeaceTerms answer = null;
		while (EngineStorage.TryDequeueNextMessageToUI(out MessageToUI msg)) {
			answer ??= msg as MsgPeaceTerms;
		}
		Assert.NotNull(answer);
		Assert.Same(human, answer.recipient);
		Assert.Same(ai, answer.opponent);
		Assert.Null(answer.humanGives);
	}

	// (d) The war happiness an AI got when the human declared war doesn't
	// hold back its war weariness when it weighs up peace.
	[Fact]
	public void WarHappinessDoesNotHoldBackPeace() {
		(C7GameData.GameData gameData, Player ai, Player human) = AIAndHuman();
		human.DeclareWarOn(ai, gameData.turn);
		RemoveAllUnits(gameData, human);
		SpawnArmy(gameData, ai, 20);
		Assert.Equal(Player.WarWearinessWhenWarIsDeclaredOnUs, ai.playerRelationships[human.id].warHappinessAtStart);
		// 70 points of weariness since the war began, less the 30 of war
		// happiness: level 1 as it stands, level 2 for peace.
		ai.AddWarWeariness(human, 70);

		Assert.Equal(PeaceAI.WarOutlook.Dominating, PeaceAI.Assess(ai, human));
		Assert.Equal(PeaceAI.WarOutlook.Winning, PeaceAI.PeaceOutlook(gameData, ai, human));
	}
}
