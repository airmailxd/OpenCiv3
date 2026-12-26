using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using C7Engine;
using C7GameData;
using EngineTests.Utils;
using Xunit;

namespace EngineTests.GameData;

// Barbarian camps, and what the barbarians do, by Civ3's rules (see
// BarbarianInteractions and Civ3WarAI_Barbarians.cs).
public class BarbarianCampTest : IClassFixture<SaveGameFixture> {
	private readonly C7GameData.GameData gameData;
	private readonly Player barbarians;
	private readonly List<Player> civs;

	public BarbarianCampTest(SaveGameFixture fixture) {
		gameData = fixture.saveGame.ToGameData(fixture.behaviors);
		EngineStorage.InitializeGameDataForTests(gameData);
		gameData.barbarianInfo.barbarianActivity = BarbarianActivity.Raging;
		barbarians = gameData.players.Single(p => p.isBarbarians);
		civs = gameData.players.Where(p => !p.IsIndependent && !p.defeated && p.isIncludedInGame).ToList();
	}

	// Placeholder cities, which count but stand nowhere.
	private void GiveCities(int count) {
		foreach (Player civ in civs) {
			while (civ.cities.Count < count) {
				civ.cities.Add(new City(Tile.NONE, civ, "Test", gameData.ids.CreateID("city")));
			}
		}
	}

	private void Settle() {
		foreach (Player civ in civs) {
			CityInteractions.BuildCity(civ.units.First(u => u.unitType.isSettler).location, civ, civ.GetNextCityName());
		}
		GiveCities(2);
	}

	private Tile AddCamp() {
		Tile site = gameData.map.tiles.First(t => BarbarianInteractions.IsCampSite(gameData, t));
		BarbarianInteractions.AddCamp(gameData, site);
		return site;
	}

	// A new map has no camps: Civ3's have none at the start (not one in
	// hundreds of its maps, see MapGenParityTest).
	[Fact]
	public void TheMapStartsWithoutCamps() {
		Assert.Empty(gameData.map.barbarianCamps);
		Assert.DoesNotContain(gameData.map.tiles, t => t.hasBarbarianCamp);
	}

	[Fact]
	public void ANewCampHasTwoBasicBarbarians() {
		Settle();
		Tile camp = AddCamp();
		Assert.True(camp.hasBarbarianCamp);
		Assert.Contains(camp, gameData.map.barbarianCamps);
		Assert.Equal(BarbarianInteractions.NewCampUnits, camp.unitsOnTile.Count);
		Assert.All(camp.unitsOnTile, u => {
			Assert.True(u.owner.isBarbarians);
			Assert.Equal(gameData.barbarianInfo.basicBarbarian, u.unitType);
			Assert.Equal(gameData.barbarianInfo.maxHitpoints, u.hitPointsRemaining);
		});
	}

	[Fact]
	public void CampsKeepAwayFromCivsSoldiersAndOneAnother() {
		Settle();
		Tile site = gameData.map.tiles.First(t => BarbarianInteractions.IsCampSite(gameData, t)
			&& t.neighbors.Values.Any(n => n.IsLand() && n.unitsOnTile.Count == 0));
		Tile next = site.neighbors.Values.First(n => n.IsLand() && n.unitsOnTile.Count == 0);

		// A worker nearby doesn't keep them away, though it sees the place.
		MapUnit worker = gameData.SpawnUnit(civs[0], gameData.unitPrototypes.First(p => p.name == "Worker"), next);
		Assert.True(BarbarianInteractions.IsCampSite(gameData, site));
		gameData.RemoveUnit(worker);
		MapUnit warrior = gameData.SpawnUnit(civs[0], gameData.unitPrototypes.First(p => p.name == "Warrior"), next);
		Assert.False(BarbarianInteractions.IsCampSite(gameData, site));
		gameData.RemoveUnit(warrior);

		next.owningCity = civs[0].cities[0];
		Assert.False(BarbarianInteractions.IsCampSite(gameData, site));
		next.owningCity = null;

		BarbarianInteractions.AddCamp(gameData, site);
		Assert.All(site.GetTilesWithinTileSquare(2), t => Assert.False(BarbarianInteractions.IsCampSite(gameData, t)));
	}

	[Fact]
	public void NothingHappensUntilThereAreTwoCitiesPerCiv() {
		GiveCities(1);
		Assert.False(BarbarianInteractions.CampsAreActive(gameData));
		for (int turn = 0; turn < 50; ++turn) {
			BarbarianInteractions.DoTurn(gameData);
		}
		Assert.Empty(gameData.map.barbarianCamps);
		GiveCities(2);
		Assert.True(BarbarianInteractions.CampsAreActive(gameData));
	}

	[Theory]
	[InlineData(BarbarianActivity.None)]
	[InlineData(BarbarianActivity.Sedentary)]
	public void NothingHappensWithoutActiveBarbarians(BarbarianActivity activity) {
		Settle();
		gameData.barbarianInfo.barbarianActivity = activity;
		for (int turn = 0; turn < 50; ++turn) {
			BarbarianInteractions.DoTurn(gameData);
		}
		Assert.Empty(gameData.map.barbarianCamps);
		Assert.Equal(0, BarbarianInteractions.UprisingUnitsPerCamp(activity));
	}

	[Fact]
	public void CampsAppearUpToOnePerCiv() {
		Settle();
		for (int turn = 0; turn < 300; ++turn) {
			BarbarianInteractions.DoTurn(gameData);
		}
		Assert.InRange(gameData.map.barbarianCamps.Count, 1, civs.Count);
	}

	[Theory]
	[InlineData(BarbarianActivity.Roaming, 2)]
	[InlineData(BarbarianActivity.Restless, 4)]
	[InlineData(BarbarianActivity.Raging, 6)]
	public void CampsSendOutBarbariansUpToTheLimit(BarbarianActivity activity, int perCiv) {
		Settle();
		gameData.barbarianInfo.barbarianActivity = activity;
		AddCamp();
		for (int turn = 0; turn < 2000; ++turn) {
			BarbarianInteractions.SpawnBarbarians(gameData);
		}
		Assert.Equal(perCiv * civs.Count, barbarians.units.Count);
		Assert.All(barbarians.units, u => Assert.Equal(gameData.barbarianInfo.basicBarbarian, u.unitType));
	}

	[Fact]
	public void WithMoreThanFourCitiesPerCivTheAdvancedOnesCome() {
		Settle();
		GiveCities(4);
		Assert.False(BarbarianInteractions.AdvancedBarbariansAvailable(gameData));
		GiveCities(5);
		Assert.True(BarbarianInteractions.AdvancedBarbariansAvailable(gameData));
		AddCamp();
		for (int turn = 0; turn < 500; ++turn) {
			BarbarianInteractions.SpawnBarbarians(gameData);
		}
		Assert.Contains(barbarians.units, u => u.unitType == gameData.barbarianInfo.advancedBarbarian);
		Assert.True(barbarians.units.Count(u => u.IsWaterUnit()) <= BarbarianInteractions.MaxShips(gameData));
	}

	private static Task Play(MapUnit unit) {
		unit.Wake();
		C7GameData.UnitAI ai = new C7Engine.AI.UnitAI.Civ3WarAI(unit, unit.owner);
		return ai.PlayTurn(unit.owner, unit);
	}

	// The last barbarian stays in the camp; others march on a civ's unit
	// six tiles away or nearer, and stay put with nobody there.
	[Fact]
	public async Task AllButTheLastMarchOnWhoeverIsNear() {
		Settle();
		static bool Open(Tile t) => t != Tile.NONE && t.IsLand() && !t.IsImpassable() && !t.HasCity() && t.unitsOnTile.Count == 0;
		(Tile camp, Tile far) = (from t in gameData.map.tiles
								 where BarbarianInteractions.IsCampSite(gameData, t)
								 let next = t.neighbors.Values.Where(Open).SelectMany(n => n.neighbors.Values).Where(Open)
									 .SelectMany(n => n.neighbors.Values).FirstOrDefault(n => Open(n) && n.DistanceTo(t) == 3 && n.continent == t.continent)
								 where next != null
								 orderby gameData.map.tiles.Where(n => n.HasCity() || n.unitsOnTile.Count > 0).Select(n => n.DistanceTo(t)).DefaultIfEmpty(99).Min() descending
								 select (t, next)).First();
		BarbarianInteractions.AddCamp(gameData, camp);
		MapUnit one = camp.unitsOnTile[0], other = camp.unitsOnTile[1];
		await Play(one);
		Assert.Equal(camp, one.location);

		gameData.SpawnUnit(civs[0], gameData.unitPrototypes.First(p => p.name == "Spearman"), far);
		await Play(one);
		Assert.NotEqual(camp, one.location);
		Assert.True(one.location.DistanceTo(far) < 3);
		await Play(other);
		Assert.Equal(camp, other.location);
	}
}
