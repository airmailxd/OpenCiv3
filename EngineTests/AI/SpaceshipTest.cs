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

	// From the industrial era on beakers and gold count for more than usual,
	// unless we are taking someone's cities or know all the ship needs.
	[Theory]
	[InlineData(1, false, false, 1)]
	[InlineData(0, false, false, .5)]
	[InlineData(1, true, false, .5)]
	[InlineData(1, false, true, .5)]
	public void TradeCountsForMoreWhileTheShipWaitsForIt(double knob, bool conquering, bool allKnown, double expected) {
		if (!allKnown) {
			Forget("Robotics", "Satellites");
		}
		AdvancedTuning.Override($"ShipTrade={knob},CommerceWorth=0.5");
		if (conquering) {
			PlayerRelationship.DeclareWar(us, them, false, gameData.turn);
			Conquest.Restore(us, gameData, new SaveConquest { wars = [new SaveConquestWar { enemy = them.id, chosen = 325, since = 325, lastGain = 325, atWar = true }] });
		}
		Assert.Equal(expected, BuildPlanner.CommerceWorth(us), .001);
	}

	// And techs it can do without stand back.
	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	public void WhatTheShipCanDoWithoutWaits(int ahead) {
		us.eraCivilopediaName = gameData.techs.First(t => t.Name == "Steam Power").EraCivilopediaName;
		List<Tech> later = gameData.techs.Where(t => Player.EraIndex(t.EraCivilopediaName) > us.EraIndex()).ToList();
		us.knownTechs.ExceptWith(later.Select(t => t.id));
		Forget("Sanitation", "Electronics", "Refining", "Communism");
		AdvancedTuning.Override("ShipAhead=" + ahead);
		HashSet<Tech> first = Spaceship.First(us, gameData);
		if (ahead == 1) {
			Assert.Null(first);
			return;
		}
		Assert.Contains(gameData.techs.First(t => t.Name == "Refining"), first);
		Assert.DoesNotContain(gameData.techs.First(t => t.Name == "Sanitation"), first);
		Assert.Contains(ResearchPlanner.Choose(us, gameData, us.GetAvailableTechsToResearch(gameData.techs).ToList()), first);
	}

	// While the tech for a part is being learned, a city makes the shields for it,
	// on a wonder it won't have finished by then.
	[Theory]
	[InlineData(1, true, true)]
	[InlineData(0, true, false)]
	[InlineData(1, false, false)]
	public void ShieldsAreMadeForAPartBeforehand(int stock, bool soon, bool made) {
		Tech tech = gameData.techs.First(t => t.Name == "Satellites");
		Building thrusters = parts.First(p => p.requiredTech == tech);
		Forget(soon ? ["Satellites"] : ["Satellites", "Space Flight", "Rocketry"]);
		gameData.GreatWondersBuilt.Add(apollo.name);
		foreach (Building part in parts) {
			while (us.spaceshipParts.Count <= part.spaceshipPart) {
				us.spaceshipParts.Add(0);
			}
			us.spaceshipParts[part.spaceshipPart] = part == thrusters ? 0 : 1;
		}
		(us.scienceRate, us.taxRate, us.luxuryRate) = (6, 4, 0);
		us.SetCurrentlyResearchedTech(gameData.techs.First(t => t.Name == (soon ? "Satellites" : "Rocketry")).id);
		us.beakers = gameData.TechCostFor(tech, us) - 12 * us.BeakersPerTurn();
		AdvancedTuning.Override("ShipStock=" + stock);
		BuildPlanner.PlayTurn(us);
		City maker = cities.Find(c => c.itemBeingProduced is Building b && b.IsGreatWonder());
		Assert.Equal(made, maker != null);
		if (made) {
			maker.SetStoredShields(90);
			us.knownTechs.Add(tech.id);
			BuildPlanner.PlayTurn(us);
			Assert.Equal(thrusters, maker.itemBeingProduced);
			Assert.Equal(90, maker.shieldsStored);
		}
	}

	// All but the cheapest part is done.
	private Building OnePartIsLeft() {
		gameData.GreatWondersBuilt.Add(apollo.name);
		Building last = parts.MinBy(p => p.shieldCost);
		foreach (Building part in parts) {
			while (us.spaceshipParts.Count <= part.spaceshipPart) {
				us.spaceshipParts.Add(0);
			}
			us.spaceshipParts[part.spaceshipPart] = part == last ? 0 : 1;
		}
		return last;
	}

	// The turns to the launch: those to learn what is missing, and those to build
	// the last part.
	[Fact]
	public void WeKnowWhenOurShipShouldBeReady() {
		AdvancedTuning.Override("LastStretch=80");
		Building last = OnePartIsLeft();
		cities[1].SetItemBeingProduced(last);
		cities[1].SetStoredShields(last.shieldCost - 3 * cities[1].CurrentProductionYield().useful);
		Assert.Equal(3, Spaceship.Launch(Empire.Refresh(us)));
		// Not for a ship we lack something for, nor while it is far off.
		cities[1].SetItemBeingProduced(gameData.Buildings.First(b => b.name == "Library"));
		Forget(last.requiredTech.Name);
		us.beakers = 0;
		++gameData.turn;
		Assert.Equal(int.MaxValue, Spaceship.Launch(Empire.Refresh(us)));
		us.knownTechs.Add(last.requiredTech.id);
		foreach (Tile t in gameData.map.tiles.Where(t => last.requiredResources.Contains(t.Resource))) {
			t.Resource = Resource.NONE;
		}
		gameData.InvalidateCachedTradeNetwork();
		++gameData.turn;
		Assert.Equal(last.requiredResources.Count > 0, Spaceship.Launch(Empire.Refresh(us)) == int.MaxValue);
	}

	// The game is over when the ship is ready: what is done only then isn't built
	// any more, and what is done before counts for the turns that are left.
	[Theory]
	[InlineData(0)]
	[InlineData(40)]
	public void WhatPaysOnlyAfterTheLaunchIsNotBuilt(int stretch) {
		Building last = OnePartIsLeft();
		AdvancedTuning.Override("LastStretch=" + stretch);
		cities[1].SetItemBeingProduced(last);
		int made = cities[1].CurrentProductionYield().useful;
		cities[1].SetStoredShields(last.shieldCost - 5 * made);
		Building library = gameData.Buildings.First(b => b.name == "Library");
		float Score(int shields) {
			cities[2].SetStoredShields(shields);
			Empire empire = Empire.Refresh(us);
			return new BuildPlanner.Plan(empire).Rate(empire[cities[2]], [library]).Single().score;
		}
		float late = Score(0), soon = Score(library.shieldCost);
		Assert.True(soon > 0);
		if (stretch == 0) {
			Assert.True(late > 0);
		} else {
			Assert.Equal(0, late);
			AdvancedTuning.Override("LastStretch=0");
			// Four turns of thirty-five are left when it is done.
			Assert.Equal(Score(library.shieldCost) * 4 / 35, soon, .02 * soon);
		}
	}

	// Until then a strong neighbour mustn't get our cities, least of all the
	// capital: the ship is lost with it.
	[Theory]
	[InlineData(0, 30, 1, 1)]
	[InlineData(40, 30, 3, 4)]
	// One who is much weaker than we are is no danger.
	[InlineData(40, 0, 1, 1)]
	public void GuardsHoldTheCitiesUntilTheShipIsReady(int stretch, int tanks, int inATown, int inTheCapital) {
		OnePartIsLeft();
		Tile home = cities[0].location;
		City theirs = Found(them, home.GetTilesWithinRankDistance(12).First(t => t.DistanceTo(home) is >= 12 and <= 14 && IsOpenLand(t) && t.IsAllowCities() && t.continent == home.continent), 6);
		UnitPrototype tank = gameData.unitPrototypes.First(p => p.name == "Tank");
		them.knownTechs.Add(tank.requiredTech.id);
		foreach ((Resource goods, Tile t) in tank.requiredResources.Zip(theirs.location.neighbors.Values.Where(t => t.IsLand() && !t.HasCity()))) {
			t.Resource = goods;
			them.knownTechs.Add(goods.Prerequisite);
			t.overlays.Add(gameData.terrainImprovements.First(ti => ti.key == Tile.TileOverlays.ROAD));
		}
		foreach (MapUnit u in us.units.Concat(them.units).ToList()) {
			u.RemoveFromPlay();
		}
		for (int i = 0; i < tanks; ++i) {
			gameData.SpawnUnit(them, tank, theirs.location);
		}
		gameData.SpawnUnit(us, tank, home);
		gameData.UpdateTileOwners();
		gameData.InvalidateCachedTradeNetwork();
		us.tileKnowledge.AddTilesToKnown(theirs.location);
		cities[1].SetStoredShields(parts.Min(p => p.shieldCost) - 1);
		AdvancedTuning.Override("LastStretch=" + stretch);
		Empire empire = Empire.Refresh(us);
		List<Garrisons.Gap> gaps = Garrisons.Assign(us).gaps;
		City capital = us.cities.Single(c => c.IsCapital());
		Assert.Equal(inATown, gaps.Count(g => g.tile == us.cities.Last(c => c != capital).location));
		Assert.Equal(inTheCapital, gaps.Count(g => g.tile == capital.location));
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
