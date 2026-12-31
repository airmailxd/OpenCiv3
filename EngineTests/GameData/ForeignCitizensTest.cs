using System.Linq;
using System.Threading.Tasks;
using C7Engine;
using C7Engine.AI;
using C7GameData;
using C7GameData.Save;
using EngineTests.Utils;
using Xunit;

namespace EngineTests.GameData;

// Whom a unit that costs population takes in a town with citizens of another
// civ, and what it is then (see City.TakeCitizensForUnit).
public class ForeignCitizensTest : IClassFixture<SaveGameFixture> {
	private readonly C7GameData.GameData gameData;
	private readonly Player us, them;
	private readonly City city;

	public ForeignCitizensTest(SaveGameFixture fixture) {
		gameData = fixture.saveGame.ToGameData(fixture.behaviors);
		EngineStorage.InitializeGameDataForTests(gameData);
		us = gameData.players.First(p => !p.IsIndependent && p.units.Any(u => u.unitType.isSettler));
		them = gameData.players.First(p => !p.IsIndependent && p != us);
		city = CityInteractions.BuildCity(us.units.First(u => u.unitType.isSettler).location, us, us.GetNextCityName());
	}

	private void PeopleIt(int own, int foreign) {
		city.RemoveAllCitizens();
		for (int i = 0; i < own + foreign; ++i) {
			CityResident r = new() {
				city = city,
				nationality = (i < own ? us : them).civilization,
				citizenType = gameData.citizenTypes.Find(x => x.IsDefaultCitizen),
			};
			city.AddCitizen(r);
			CityTileAssignmentAI.AssignNewCitizenToTile(gameData, r);
		}
	}

	private int Own => city.residents.Count(r => r.nationality == us.civilization);
	private int Foreign => city.residents.Count(r => r.nationality == them.civilization);

	[Theory]
	[InlineData("Worker", 1, 3, false, 0, 3)]
	[InlineData("Worker", 0, 3, true, 0, 2)]
	[InlineData("Settler", 2, 2, false, 0, 2)]
	[InlineData("Settler", 1, 3, true, 0, 2)]
	[InlineData("Settler", 0, 4, true, 0, 2)]
	[InlineData("Warrior", 1, 3, false, 1, 3)]
	public void AUnitIsMadeFromOurOwnPeopleFirst(string kind, int own, int foreign, bool isForeign, int ownLeft, int foreignLeft) {
		PeopleIt(own, foreign);
		city.itemBeingProduced = gameData.unitPrototypes.First(u => u.name == kind);
		city.SetStoredShields(us.ShieldCost(city.itemBeingProduced));
		int before = us.units.Count;

		city.HandleCityProduction(gameData);

		Assert.Equal(before + 1, us.units.Count);
		MapUnit unit = us.units[^1];
		Assert.Equal(kind, unit.unitType.name);
		Assert.Equal(isForeign, unit.IsCaptive());
		Assert.Same((isForeign ? them : us).civilization, unit.nationality);
		Assert.Equal((ownLeft, foreignLeft), (Own, Foreign));
	}

	[Theory]
	[InlineData(1, 1)]
	[InlineData(0, 0)]
	public void AForeignWorkerCostsNoSupport(int own, int expected) {
		us.government = gameData.governments.First(g => g.name == "Republic");
		PeopleIt(own, 2);
		city.itemBeingProduced = gameData.unitPrototypes.First(u => u.isWorker);
		city.SetStoredShields(us.ShieldCost(city.itemBeingProduced));
		(int units, int free, _) = us.TotalUnitsAllowedUnitsAndSupportCost();

		city.HandleCityProduction(gameData);

		(int unitsNow, int freeNow, _) = us.TotalUnitsAllowedUnitsAndSupportCost();
		Assert.Equal(expected, unitsNow - freeNow - (units - free));
	}

	// Theirs found a town of theirs, though it's ours.
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task ATownIsOfItsFoundersNationality(bool foreign) {
		Tile site = gameData.map.tiles.First(t => t.IsLand() && t.IsAllowCities() && t.cityAtTile == null && t.owningCity == null && t.unitsOnTile.Count == 0
			&& gameData.cities.All(c => c.location.DistanceTo(t) > 4));
		MapUnit settler = city.AddUnit(gameData.unitPrototypes.First(u => u.isSettler), gameData);
		city.location.unitsOnTile.Remove(settler);
		settler.location = site;
		site.unitsOnTile.Add(settler);
		settler.nationality = (foreign ? them : us).civilization;

		City town = await settler.BuildCity("New town");

		Assert.Same(us, town.owner);
		Assert.Same(settler.nationality, Assert.Single(town.residents).nationality);
	}

	[Fact]
	public void OnlyOurOwnPeopleCanBeDrafted() {
		us.government = gameData.governments.First(g => g.name == "Monarchy");
		us.knownTechs.Add(gameData.techs.First(t => t.HasFlag(SaveTech.Flag.EnablesConscription)).id);
		us.knownTechs.Add(gameData.unitPrototypes.First(u => u.name == "Spearman").requiredTech.id);
		PeopleIt(1, 8);

		Assert.NotNull(city.Draft(gameData));
		Assert.Equal((0, 8), (Own, Foreign));
		Assert.NotNull(city.WhyCannotDraft(gameData));
		Assert.Null(city.Draft(gameData));
		Assert.Equal((0, 8), (Own, Foreign));
	}
}
