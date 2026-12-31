using System.Linq;
using C7Engine;
using C7GameData;
using C7GameData.Save;
using EngineTests.Utils;
using Xunit;

namespace EngineTests.GameData;

// Selling a city's improvements (see City.SellBuilding).
public class SellBuildingTest : IClassFixture<SaveGameFixture> {
	private readonly C7GameData.GameData gameData;
	private readonly Player player;
	private readonly City city;

	public SellBuildingTest(SaveGameFixture fixture) {
		gameData = fixture.saveGame.ToGameData(fixture.behaviors);
		EngineStorage.InitializeGameDataForTests(gameData);
		player = gameData.players.First(p => !p.isBarbarians && p.units.Any(u => u.unitType.isSettler));
		Tile tile = player.units.First(u => u.unitType.isSettler).location;
		city = CityInteractions.BuildCity(tile, player, player.GetNextCityName());
	}

	private Building Named(string name) {
		return gameData.Buildings.First(b => b.name == name);
	}

	// A quarter of the shields in gold, 1 for every 4 (Civ3Conquests.exe
	// 1.22, FUN_004ba270): 15 for a Temple of 60.
	[Theory]
	[InlineData("Temple", 15)]
	[InlineData("Bank", 40)]
	[InlineData("Barracks", 10)]
	public void SellingRemovesTheBuildingAndPaysAQuarterOfItsShields(string name, int gold) {
		player.civilization.traits.Clear();
		player.isHuman = true;
		Building building = Named(name);
		city.AddBuilding(building);
		int before = player.gold;
		city.SetStoredShields(3);

		int price = CityInteractions.SellBuilding(city, building);

		Assert.Equal(gold, price);
		Assert.Equal(before + gold, player.gold);
		Assert.Equal(3, city.shieldsStored);
		Assert.DoesNotContain(city.constructed_buildings, cb => cb.building == building);
	}

	// With Recycling a quarter of the shields goes into the box too, up to
	// what the city builds costs, and can't go to a wonder later (FUN_004ba2c0
	// and FUN_004ba3a0).
	[Fact]
	public void RecyclingPutsAQuarterOfTheShieldsInTheBox() {
		player.civilization.traits.Clear();
		player.isHuman = true;
		player.knownTechs.Add(gameData.techs.First(t => t.HasFlag(SaveTech.Flag.EnablesRecycling)).id);
		city.itemBeingProduced = Named("Library");
		city.SetStoredShields(3);
		city.AddBuilding(Named("Temple"));
		Assert.Equal("Are you sure you want to sell this improvement for 15 gold and 15 shields?",
			new MsgDisplaySellBuildingPopup(city, Named("Temple")).Question);

		Assert.Equal(15, city.SellBuilding(Named("Temple")));
		Assert.Equal(18, city.shieldsStored);
		Assert.NotNull(city.WhyCannotChangeProduction(gameData.Buildings.First(b => b.IsGreatWonder())));

		city.soldBuildingThisTurn = false;
		city.SetStoredShields(player.ShieldCost(Named("Library")) - 1);
		city.AddBuilding(Named("Temple"));
		city.SellBuilding(Named("Temple"));
		Assert.Equal(player.ShieldCost(Named("Library")), city.shieldsStored);
	}

	[Fact]
	public void ASaleGivesAWonderNoShields() {
		player.knownTechs.Add(gameData.techs.First(t => t.HasFlag(SaveTech.Flag.EnablesRecycling)).id);
		city.itemBeingProduced = gameData.Buildings.First(b => b.IsGreatWonder());
		city.SetStoredShields(3);
		city.AddBuilding(Named("Temple"));
		Assert.Equal(0, city.SaleShields(Named("Temple")));
		Assert.True(city.SellBuilding(Named("Temple")) > 0);
		Assert.Equal(3, city.shieldsStored);
		Assert.False(city.receivedForestShields);
	}

	// A new power plant replaces the old one, which is sold (FUN_004b3f20).
	[Fact]
	public void AReplacedPowerPlantIsSold() {
		player.isHuman = true;
		city.AddBuilding(Named("Coal Plant"));
		int gold = player.gold;
		city.AddBuilding(Named("Solar Plant"));
		Assert.Equal(gold + player.ShieldCost(Named("Coal Plant")) / 4, player.gold);
		Assert.DoesNotContain(city.constructed_buildings, cb => cb.building == Named("Coal Plant"));
		Assert.Contains(city.constructed_buildings, cb => cb.building == Named("Solar Plant"));
	}

	[Fact]
	public void OnlyOneSalePerCityPerTurn() {
		city.AddBuilding(Named("Temple"));
		city.AddBuilding(Named("Barracks"));
		Assert.True(city.SellBuilding(Named("Temple")) >= 0);
		Assert.NotNull(city.WhyCannotSell(Named("Barracks")));
		Assert.Equal(-1, city.SellBuilding(Named("Barracks")));

		city.HandleCityProduction(gameData);
		Assert.Null(city.WhyCannotSell(Named("Barracks")));
	}

	[Fact]
	public void ThePalaceAndWondersCantBeSold() {
		Building palace = gameData.Buildings.First(b => b.isCenterOfEmpire);
		Assert.Contains(city.constructed_buildings, cb => cb.building == palace);
		Assert.NotNull(city.WhyCannotSell(palace));

		Building wonder = gameData.Buildings.First(b => b.IsGreatWonder());
		city.AddBuilding(wonder);
		Assert.NotNull(city.WhyCannotSell(wonder));
	}

	[Fact]
	public void ABuildingAWonderAlsoProvidesCantBeSold() {
		// The Temple of Artemis gives a temple in every city on its
		// continent, so even a temple the city built can't be sold.
		Building artemis = gameData.Buildings.First(b => b.name == "The Temple of Artemis");
		Building temple = Named("Temple");
		city.AddBuilding(temple);
		Assert.Null(city.WhyCannotSell(temple));
		city.AddBuilding(artemis);
		Assert.True(city.IsProvidedByWonders(temple));
		Assert.NotNull(city.WhyCannotSell(temple));
	}

	[Fact]
	public void AqueductsCantBeSold() {
		Building aqueduct = gameData.Buildings.First(b => b.allowsCitySize2);
		city.AddBuilding(aqueduct);
		Assert.NotNull(city.WhyCannotSell(aqueduct));
	}

	[Fact]
	public void TheSaleIsSaved() {
		city.soldBuildingThisTurn = true;
		City loaded = new SaveCity(city).ToCity(gameData.map, gameData.players, gameData.unitPrototypes,
			gameData.civilizations, gameData.Buildings, gameData.citizenTypes, gameData.Inflows);
		Assert.True(loaded.soldBuildingThisTurn);
	}
}
