using C7GameData;
using C7GameData.Save;
using Xunit;

namespace EngineTests.GameData;

public class BankruptcyTest {
	private readonly C7GameData.GameData gameData = new() { gameDifficulty = new Difficulty() };
	private readonly Player player;
	private readonly City city;

	public BankruptcyTest() {
		C7Engine.EngineStorage.InitializeGameDataForTests(gameData);
		player = new() {
			civilization = new Civilization(),
			government = new Government(),
			// Civ3's own upkeep, without the house rule that spares AI players it.
			rules = new Rules { AiBuildingMaintenancePercent = 100 },
			taxRate = 0,
			scienceRate = 10,
			luxuryRate = 0,
		};
		city = new City(Tile.NONE, player, "Broke", ID.None("city"));
		player.cities.Add(city);
		gameData.players.Add(player);
	}

	private CityBuilding AddBuilding(string name, int maintenance, SaveBuilding.Flag? flag = null, City where = null) {
		where ??= city;
		SaveBuilding sb = new() { name = name, maintenanceCost = maintenance };
		if (flag is SaveBuilding.Flag f) {
			sb.flags.Add(f);
		}
		// One type of building for all the cities, as in a game.
		Building building = gameData.Buildings.Find(b => b.name == name);
		if (building == null) {
			building = new Building(sb, gameData);
			gameData.Buildings.Add(building);
		}
		where.AddBuilding(building);
		return where.constructed_buildings[^1];
	}

	[Fact]
	public void TheTreasuryPaysForADeficit() {
		AddBuilding("Temple", 2);
		player.gold = 10;

		player.DoPerTurnFinanceUpdates(gameData);

		Assert.Equal(8, player.gold);
		Assert.Single(city.constructed_buildings);
	}

	// Civ3's "Our treasury is running dangerously low!": losing gold, and the
	// next turn leaves under 10 (Civ3Conquests.exe 1.22, FUN_0056c5a0).
	[Theory]
	[InlineData(2, 12, false)]
	[InlineData(2, 11, true)]
	[InlineData(2, 0, true)]
	[InlineData(0, 0, false)]
	public void TheTreasuryRunsLowWhenADeficitLeavesUnderTenGold(int upkeep, int gold, bool low) {
		AddBuilding("Temple", upkeep);
		player.gold = gold;
		Assert.Equal(-upkeep, player.CalculateGoldPerTurn());
		Assert.Equal(low, player.IsTreasuryRunningLow());
	}

	// When building upkeep can't be paid, the treasury is emptied and one
	// building goes, whatever is still owed: the first with upkeep from a
	// random place in the list (Civ3Conquests.exe 1.22, FUN_0056c5a0,
	// FUN_0056c370 and FUN_004c8b40).
	[Theory]
	[InlineData(0, "Temple")]
	[InlineData(1, "Bank")]
	[InlineData(2, "University")]
	public void GoingBrokeLosesOneRandomImprovementAndLeavesTheSliders(int start, string lost) {
		AddBuilding("Temple", 1);
		AddBuilding("Bank", 2);
		AddBuilding("University", 3);
		player.gold = 1;

		// Buildings are paid first, and the list is gone through from start.
		RunTurnWithRolls(1, start);

		Assert.Equal(2, city.constructed_buildings.Count);
		Assert.DoesNotContain(city.constructed_buildings, b => b.building.name == lost);
		Assert.Equal(0, player.gold);
		Assert.Equal(10, player.scienceRate);
		Assert.Equal(0, player.taxRate);
	}

	[Fact]
	public void BuildingsThatLetACityGrowAreNeverLost() {
		AddBuilding("Aqueduct", 1, SaveBuilding.Flag.AllowsCitySize2);
		AddBuilding("Hospital", 2, SaveBuilding.Flag.AllowsCitySize3);
		AddBuilding("Monument", 0);
		player.gold = 0;
		RunTurnWithRolls(1);
		Assert.Equal(3, city.constructed_buildings.Count);
		Assert.Equal(0, player.gold);
	}

	[Fact]
	public void ThePalaceIsNeverLost() {
		AddBuilding("Palace", 5, SaveBuilding.Flag.IsCenterOfEmpire);

		player.DoPerTurnFinanceUpdates(gameData);

		Assert.Single(city.constructed_buildings);
		Assert.Equal(0, player.gold);
	}

	private MapUnit AddUnit(bool requiresSupport = true, Civilization nationality = null) {
		MapUnit unit = new(ID.FromString($"unit-{player.units.Count + 1}")) {
			owner = player,
			unitType = new UnitPrototype { requiresSupport = requiresSupport },
			location = Tile.NONE,
			hitPointsRemaining = 1,
			nationality = nationality,
		};
		player.units.Add(unit);
		return unit;
	}

	// Returns the given numbers from Next(int) in order, then 0.
	private class ScriptedRandom(params int[] values) : System.Random {
		private readonly System.Collections.Generic.Queue<int> queue = new(values);
		public override int Next(int maxValue) => queue.Count > 0 ? queue.Dequeue() : 0;
	}

	// Units of another nationality and types without "Requires Support" are
	// free, and a player with no cities pays no upkeep (C3X's re-creation of
	// the stock count, patch_Leader_count_maintenance_free_units, and
	// "Players with no cities don't pay unit maintenance, per the original
	// game rules").
	[Fact]
	public void ForeignUnitsAndTypesWithoutSupportAreFreeAndNoCitiesPaysNothing() {
		player.government = new Government { unitCost = 1 };
		AddUnit();
		AddUnit(nationality: new Civilization("Rome"));
		AddUnit(requiresSupport: false);
		Assert.Equal(1, player.TotalUnitsAllowedUnitsAndSupportCostRaw().Item3);

		player.cities.Clear();
		Assert.Equal(0, player.TotalUnitsAllowedUnitsAndSupportCostRaw().Item3);
	}

	// Units are paid first one time in four, buildings otherwise
	// (FUN_0056c5a0). What's paid second takes the shortfall, and what
	// can't be paid empties the treasury.
	[Theory]
	[InlineData(0, 2, false, true)]
	[InlineData(1, 2, true, false)]
	[InlineData(2, 2, true, false)]
	[InlineData(3, 2, true, false)]
	[InlineData(1, 1, true, true)]
	public void GoingBrokeGivesUpAUnitOrAnImprovementAtRandom(int roll, int gold, bool unitGoes, bool buildingGoes) {
		player.government = new Government { unitCost = 1 };
		CityBuilding bank = AddBuilding("Bank", 2);
		MapUnit unit = AddUnit();
		// A free settler, so the civ isn't destroyed when the unit goes (its
		// city has no citizens here).
		AddUnit(nationality: new Civilization("Rome")).unitType.actions.Add(UnitAction.BuildCity);
		player.gold = gold;
		System.Random original = C7GameData.GameData.rng;
		try {
			C7GameData.GameData.rng = new ScriptedRandom(roll);
			player.DoPerTurnFinanceUpdates(gameData);
		} finally {
			C7GameData.GameData.rng = original;
		}

		Assert.Equal(!unitGoes, player.units.Contains(unit));
		Assert.Equal(!buildingGoes, city.constructed_buildings.Contains(bank));
		Assert.Equal(0, player.gold);
	}

	private void RunTurnWithRolls(params int[] rolls) {
		System.Random original = C7GameData.GameData.rng;
		try {
			C7GameData.GameData.rng = new ScriptedRandom(rolls);
			player.DoPerTurnFinanceUpdates(gameData);
		} finally {
			C7GameData.GameData.rng = original;
		}
	}

	// "The game will only disband at most one unit per turn due to failure
	// to pay maintenance." (Flintlock, C3X thread post-16606869,
	// https://forums.civfanatics.com/threads/c3x-exe-mod-including-bug-fixes-stack-bombard-and-much-more.666881/)
	[Fact]
	public void AtMostOneUnitIsDisbandedPerTurn() {
		player.government = new Government { unitCost = 1 };
		AddUnit();
		AddUnit();
		AddUnit();
		AddUnit(nationality: new Civilization("Rome")).unitType.actions.Add(UnitAction.BuildCity);
		player.gold = 0;

		RunTurnWithRolls(0);
		Assert.Equal(3, player.units.Count);
		Assert.Equal(0, player.gold);

		RunTurnWithRolls(0);
		Assert.Equal(2, player.units.Count);
	}

	// "The game tries to pick the least valuable unit to disband", skipping
	// King units (Flintlock, post-16356899 and post-16871456).
	[Fact]
	public void TheLeastValuableNonKingUnitIsDisbanded() {
		player.government = new Government { unitCost = 1 };
		MapUnit king = AddUnit();
		king.unitType.shieldCost = 0;
		king.unitType.isKing = true;
		MapUnit dear = AddUnit();
		dear.unitType.shieldCost = 60;
		MapUnit cheap = AddUnit();
		cheap.unitType.shieldCost = 20;
		MapUnit alsoCheap = AddUnit();
		alsoCheap.unitType.shieldCost = 20;
		AddUnit(nationality: new Civilization("Rome")).unitType.actions.Add(UnitAction.BuildCity);
		player.gold = 0;

		RunTurnWithRolls(0);

		Assert.DoesNotContain(cheap, player.units);
		Assert.Contains(alsoCheap, player.units);
		Assert.Contains(dear, player.units);
		Assert.Contains(king, player.units);
	}

	// The treasury is emptied first, then gets what the building sells for
	// (FUN_004c8b40 pays FUN_004ba270's price), whoever is broke.
	[Fact]
	public void ABuildingOfARandomCityIsSold() {
		City other = new(Tile.NONE, player, "Poorer", ID.None("city"));
		player.cities.Add(other);
		CityBuilding bank = AddBuilding("Bank", 2);
		CityBuilding otherBank = AddBuilding("Bank", 2, where: other);
		bank.building.shieldCost = 160;
		player.rules.ShieldCostPerGold = 4;
		player.isHuman = true;
		int price = other.SalePrice(bank.building);
		Assert.Equal(40, price);
		player.gold = 3;

		// Buildings are paid first, then the second city is picked.
		RunTurnWithRolls(1, 1);

		Assert.Contains(bank, city.constructed_buildings);
		Assert.DoesNotContain(otherBank, other.constructed_buildings);
		Assert.Equal(price, player.gold);
	}

	// Wall Street's interest is capped "at 50 gold per turn" (Civilopedia
	// BLDG_Wall_Street), and the game "separately computes the interest
	// then applies the limit" (Flintlock, C3X thread post-16881426), so two
	// interest buildings share the one cap.
	[Fact]
	public void InterestIsCappedInTotal() {
		AddBuilding("Wall Street", 0, SaveBuilding.Flag.TreasuryEarnsInterest);
		player.gold = 600;
		Assert.Equal(30, player.AggregateFlows().interest);
		Assert.Equal(1000, player.GoldForFullInterest());

		AddBuilding("Wall Street 2", 0, SaveBuilding.Flag.TreasuryEarnsInterest);
		Assert.Equal(50, player.AggregateFlows().interest);
		Assert.Equal(500, player.GoldForFullInterest());
	}

	// Anarchy: "No maintenance costs or unit upkeep needed"
	// (https://civfanatics.com/civ3/civilopedia/governments/), so a broke
	// civ in anarchy keeps its buildings.
	[Fact]
	public void AnarchyChargesNoMaintenance() {
		player.government = new Government { transitionType = true, requiresMaintenance = false };
		CityBuilding temple = AddBuilding("Temple", 1);
		CityBuilding bank = AddBuilding("Bank", 2);
		player.gold = 0;

		for (int turn = 0; turn < 3; ++turn) {
			player.DoPerTurnFinanceUpdates(gameData);
		}

		Assert.Equal(0, city.MaintenanceCosts());
		Assert.Contains(temple, city.constructed_buildings);
		Assert.Contains(bank, city.constructed_buildings);
		Assert.Equal(0, player.gold);
	}

	// Saves from before the flag was imported: the transition government is
	// the one without maintenance.
	[Fact]
	public void OldSavesTreatTheTransitionGovernmentAsMaintenanceFree() {
		Assert.False(new Government { transitionType = true }.RequiresMaintenance());
		Assert.True(new Government().RequiresMaintenance());
	}
}
