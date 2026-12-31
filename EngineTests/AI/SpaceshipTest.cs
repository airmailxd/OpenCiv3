using System;
using System.Collections.Generic;
using System.Linq;
using C7Engine;
using C7Engine.AI;
using C7Engine.AI.Advanced;
using C7GameData;
using C7GameData.Save;
using EngineTests.Utils;
using Xunit;

namespace EngineTests.AI;

// The Advanced AI's spaceship (see C7Engine/AI/Advanced/Spaceship.cs).
public sealed class SpaceshipTest : IClassFixture<SaveGameFixture>, IDisposable {
	private readonly C7GameData.GameData gameData;
	private readonly Player us;
	private readonly Player them;
	private readonly List<City> cities = new();
	private readonly Building apollo;
	private readonly List<Building> parts;

	// Three towns of ours joined by roads, with all a spaceship is made of.
	public SpaceshipTest(SaveGameFixture fixture) {
		gameData = fixture.saveGame.ToGameData(fixture.behaviors);
		EngineStorage.InitializeGameDataForTests(gameData);
		EngineStorage.animationsEnabled = false;
		gameData.victoryConditions.AllowSpaceRaceVictory = true;
		Player[] civs = gameData.players.Where(p => !p.isHuman && !p.IsIndependent).ToArray();
		(us, them) = (civs[0], civs[1]);
		us.aiType = AiType.Advanced;
		foreach (string behaviour in AdvancedTuning.BehavioursOn(us)) {
			AiExperiments.Enable(us, behaviour);
		}
		us.EnsureRelationshipExists(them);
		apollo = gameData.Buildings.First(b => b.buildSpaceshipParts);
		parts = SpaceRace.PartTypes(gameData);

		Tile home = gameData.map.tiles.First(t => IsOpenLand(t) && t.IsAllowCities() && t.GetTilesWithinRankDistance(5).Count(IsOpenLand) > 80);
		cities.Add(Found(us, home, 6));
		for (int i = 0; i < 2; ++i) {
			cities.Add(Found(us, home.GetTilesWithinRankDistance(5).First(t => IsOpenLand(t) && t.IsAllowCities() && t.continent == home.continent && cities.TrueForAll(c => c.location.DistanceTo(t) >= 3)), 6));
		}
		TerrainImprovement road = gameData.terrainImprovements.First(ti => ti.key == Tile.TileOverlays.ROAD);
		foreach (Tile t in home.GetTilesWithinRankDistance(5).Where(t => t.IsLand())) {
			t.overlays.Add(road);
		}
		foreach ((Resource goods, Tile t) in parts.SelectMany(p => p.requiredResources).Distinct().Zip(home.neighbors.Values.Where(t => t.IsLand() && !t.HasCity()))) {
			t.Resource = goods;
		}
		gameData.UpdateTileOwners();
		gameData.InvalidateCachedTradeNetwork();
		foreach (Tech t in gameData.techs) {
			us.knownTechs.Add(t.id);
		}
		us.eraCivilopediaName = parts[0].requiredTech.EraCivilopediaName;
		gameData.turn = 330;
		Empire.Refresh(us);
	}

	public void Dispose() {
		AdvancedTuning.Override("");
		while (EngineStorage.TryDequeueNextMessageToUI(out _)) { }
	}

	private static bool IsOpenLand(Tile t) => t != Tile.NONE && t.IsLand() && !t.HasCity() && t.unitsOnTile.Count == 0 && !t.hasBarbarianCamp
		&& !t.IsImpassable() && t.OwningPlayer() == null;

	private City Found(Player owner, Tile site, int size) {
		CityInteractions.BuildCity(site, owner, owner.civilization.name + owner.cities.Count);
		City city = site.cityAtTile;
		while (city.residents.Count < size) {
			city.residents.Add(new CityResident { citizenType = city.residents[0].citizenType, nationality = owner.civilization, city = city });
		}
		CityInteractions.ReassignAllCitizens(gameData, city);
		return city;
	}

	private List<Building> UnderWay() => us.cities.Select(c => c.itemBeingProduced).OfType<Building>().Where(b => b.IsSpaceshipPart || b.buildSpaceshipParts).ToList();

	private void Forget(params string[] techs) {
		foreach (string name in techs) {
			us.knownTechs.Remove(gameData.techs.First(t => t.Name == name).id);
		}
	}

	// The dearest parts are begun first, each where it is done soonest, and are
	// left there.
	[Theory]
	[InlineData(1, true, 3)]
	[InlineData(0, true, 0)]
	[InlineData(1, false, 0)]
	public void EachCityBuildsAPartOfTheShip(int on, bool canWin, int expected) {
		AdvancedTuning.Override("Spaceship=" + on);
		gameData.victoryConditions.AllowSpaceRaceVictory = canWin;
		gameData.GreatWondersBuilt.Add(apollo.name);
		cities[1].SetStoredShields(150);
		BuildPlanner.PlayTurn(us);
		List<Building> begun = UnderWay();
		Assert.Equal(expected, begun.Distinct().Count());
		if (expected == 0) {
			return;
		}
		Assert.Equal(parts.Select(p => p.shieldCost).OrderByDescending(c => c).Take(3).Sum(), begun.Sum(p => p.shieldCost));
		Assert.Equal(parts.Max(p => p.shieldCost), Assert.IsType<Building>(cities[1].itemBeingProduced).shieldCost);
		Assert.Equal(150, cities[1].shieldsStored);
		List<IProducible> before = cities.Select(c => c.itemBeingProduced).ToList();
		cities[2].SetStoredShields(200);
		BuildPlanner.PlayTurn(us);
		Assert.Equal(before, cities.Select(c => c.itemBeingProduced));
	}

	// What our ship has already isn't built again.
	[Fact]
	public void OnlyWhatTheShipLacksIsBuilt() {
		gameData.GreatWondersBuilt.Add(apollo.name);
		Building last = parts.MinBy(p => p.shieldCost);
		foreach (Building part in parts) {
			while (us.spaceshipParts.Count <= part.spaceshipPart) {
				us.spaceshipParts.Add(0);
			}
			us.spaceshipParts[part.spaceshipPart] = part == last ? 0 : 1;
		}
		BuildPlanner.PlayTurn(us);
		Assert.Equal([last], UnderWay());
	}

	// The Apollo Program lets every civ build its ship: we don't build it long
	// before we need it, nor if we lack what the parts are made of.
	[Theory]
	[InlineData(false, false, true)]
	[InlineData(true, false, false)]
	[InlineData(false, true, false)]
	public void TheRaceIsOpenedOnlyWhenWeAreReady(bool muchToLearn, bool noMetal, bool opened) {
		if (muchToLearn) {
			Forget("Superconductor", "Satellites", "The Laser", "Robotics", "Synthetic Fibers", "Miniaturization", "Nuclear Power");
		}
		if (noMetal) {
			gameData.map.tiles.First(t => t.Resource == parts.First(p => p.requiredResources.Count == 1).requiredResources.First()).Resource = Resource.NONE;
			gameData.InvalidateCachedTradeNetwork();
		}
		BuildPlanner.PlayTurn(us);
		Assert.Equal(opened ? [apollo] : [], UnderWay());
	}

	// Its techs come before the others of their era, though not before we are in
	// it.
	[Fact]
	public void ItsTechsAreLearnedFirst() {
		Forget("Rocketry", "Space Flight", "Superconductor", "Satellites", "Ecology", "Recycling", "Synthetic Fibers", "Stealth", "Smart Weapons", "Integrated Defense", "Genetics");
		HashSet<Tech> steps = Spaceship.Steps(us, gameData);
		Assert.Equal(["Ecology", "Rocketry", "Satellites", "Space Flight", "Superconductor", "Synthetic Fibers"], steps.Select(t => t.Name).OrderBy(n => n));
		List<Tech> open = us.GetAvailableTechsToResearch(gameData.techs).ToList();
		Assert.Contains(open, t => !steps.Contains(t));
		Assert.Contains(ResearchPlanner.Choose(us, gameData, open), steps);
		us.eraCivilopediaName = gameData.techs.First(t => t.Name == "Steam Power").EraCivilopediaName;
		Assert.Null(Spaceship.Steps(us, gameData));
		AdvancedTuning.Override("Spaceship=0");
		us.eraCivilopediaName = parts[0].requiredTech.EraCivilopediaName;
		Assert.Null(Spaceship.Steps(us, gameData));
	}

	// The last techs for it are bought all at once, for gold by the turn, as
	// soon as they cost less than we take in while a debt runs.
	[Theory]
	[InlineData(.9, 14, 2)]
	// (Two fifths of our income may go to debts at any time.)
	[InlineData(0, 14, 1)]
	[InlineData(.9, 25, 0)]
	public void ItsLastTechsAreBoughtOnCredit(double share, int turns, int bought) {
		Found(them, cities[0].location.GetTilesWithinRankDistance(12).Last(t => IsOpenLand(t) && t.IsAllowCities() && t.continent == cities[0].location.continent), 6);
		foreach (Tech t in gameData.techs) {
			them.knownTechs.Add(t.id);
		}
		them.EnsureRelationshipExists(us);
		Forget("Robotics", "Satellites");
		us.gold = 0;
		List<Tech> missing = gameData.techs.Where(t => !us.knownTechs.Contains(t.id) && t.EraCivilopediaName != EraUtils.HIDDEN_CVLPD).ToList();
		Assert.Equal(2, missing.Count);
		int income = BudgetPlanner.MostTaxes(us);
		Assert.True(income > 5, $"{income}");
		gameData.map.techRate = 1;
		while (missing.Sum(t => gameData.TechCostFor(t, us)) < turns * income) {
			++gameData.map.techRate;
		}
		Assert.All(missing, t => Assert.True(gameData.TechCostFor(t, us) > 0));
		AdvancedTuning.Override("LastCredit=" + share.ToString(System.Globalization.CultureInfo.InvariantCulture));
		Broker.PlayTurn(us, gameData);
		Assert.Equal(bought, missing.Count(t => us.knownTechs.Contains(t.id)));
		Assert.Equal(bought > 0, Broker.Owes(us, them));
		Assert.True(BudgetPlanner.MostTaxes(us) >= 0);
	}

	// The ship is lost with the capital: from the first part on three proper
	// guards hold it, wherever the nearest enemy is.
	[Theory]
	[InlineData(false, false, 1)]
	[InlineData(true, false, 3)]
	[InlineData(false, true, 3)]
	public void TheCapitalIsHeldForTheShip(bool built, bool underWay, int expected) {
		// (Not a town without a guard, though nobody here could come for one.)
		AdvancedTuning.Override(Garrisons.BareKnob + "=0");
		gameData.GreatWondersBuilt.Add(apollo.name);
		Building part = parts.MinBy(p => p.shieldCost);
		if (built) {
			while (us.spaceshipParts.Count <= part.spaceshipPart) {
				us.spaceshipParts.Add(0);
			}
			us.spaceshipParts[part.spaceshipPart] = 1;
		}
		if (underWay) {
			cities[1].SetItemBeingProduced(part);
		}
		foreach (MapUnit u in us.units.ToList()) {
			u.RemoveFromPlay();
		}
		City capital = us.cities.Single(c => c.IsCapital());
		Empire empire = Empire.Refresh(us);
		List<Garrisons.Gap> gaps = Garrisons.Assign(us).gaps;
		Assert.Equal(expected, gaps.Count(g => g.tile == capital.location));
		Assert.All(us.cities.Where(c => c != capital), c => Assert.Single(gaps, g => g.tile == c.location));
		if (expected > 1) {
			Assert.All(gaps.Where(g => g.tile == capital.location), g => Assert.True(g.least >= empire.OurBestDefence / 1.6 && g.worth > 50));
		}
	}

	// Its parts aren't bought: Civ3's players build up shields for them.
	[Theory]
	[InlineData(1, false)]
	[InlineData(0, true)]
	public void ThePartsAreNotBought(int ship, bool bought) {
		us.government = gameData.governments.First(g => g.hurryingType == Government.HurryProductionType.PaidLabor && !g.transitionType);
		us.gold = 20000;
		gameData.GreatWondersBuilt.Add(apollo.name);
		AdvancedTuning.Override($"Spaceship={ship},SpendLeast=0.1,IdleGold=0");
		BuildPlanner.PlayTurn(us);
		foreach (City city in cities) {
			city.SetStoredShields(5);
		}
		BudgetPlanner.Spend(us, gameData);
		Assert.Equal(bought, cities.Exists(c => c.shieldsStored > 5));
	}

	// Nobody learns from us how to build a part, whatever they offer; what else
	// we know they may have.
	[Theory]
	[InlineData("Space Flight", 1, false)]
	[InlineData("Space Flight", 0, true)]
	[InlineData("Rocketry", 1, true)]
	public void WeKeepItsTechsToOurselves(string name, int on, bool sold) {
		AdvancedTuning.Override("Spaceship=" + on);
		Tech tech = gameData.techs.First(t => t.Name == name);
		foreach (Tech t in gameData.techs.Where(t => t != tech && !t.Prerequisites.Contains(tech))) {
			them.knownTechs.Add(t.id);
		}
		foreach (Tech t in gameData.techs.Where(t => t.Prerequisites.Contains(tech))) {
			them.knownTechs.Remove(t.id);
		}
		them.knownTechs.Remove(tech.id);
		them.eraCivilopediaName = us.eraCivilopediaName;
		them.gold = 1000000;
		TradeOffer theirs = new() { gold = 500000 }, ours = new() { techs = { tech } };
		Assert.Null(TradeOffer.ProblemWithDeal(gameData, them, us, theirs, ours));
		Assert.Equal(sold, us.WouldAcceptDealFrom(gameData, them, theirs, ours));
	}
}
