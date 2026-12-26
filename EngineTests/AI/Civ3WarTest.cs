using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using C7Engine;
using C7Engine.AI;
using C7Engine.AI.UnitAI;
using C7Engine.Pathing;
using C7GameData;
using C7GameData.Save;
using EngineTests.Utils;
using Xunit;
using static C7GameData.PlayerRelationship;

namespace EngineTests.AI;

// The Standard AI's wars and its dealings with other AIs, by Civ3's own
// rules (see Civ3War, Civ3WarAI and Civ3Talks).
public sealed class Civ3WarTest : IClassFixture<SaveGameFixture>, IDisposable {
	private readonly C7GameData.GameData gameData;
	private readonly Random originalRandom;
	private readonly Player us;
	private readonly Player them;
	private readonly Player third;

	private class LowRandom : Random {
		protected override double Sample() => 0.0;
	}

	public Civ3WarTest(SaveGameFixture fixture) {
		gameData = fixture.saveGame.ToGameData(fixture.behaviors);
		EngineStorage.InitializeGameDataForTests(gameData);
		EngineStorage.animationsEnabled = false;
		originalRandom = gameData.random;
		Player[] civs = gameData.players.Where(p => !p.isBarbarians && !p.isHuman).Take(3).ToArray();
		(us, them, third) = (civs[0], civs[1], civs[2]);
		foreach (Player a in civs) {
			foreach (Player b in civs) {
				if (a != b) {
					a.EnsureRelationshipExists(b);
				}
			}
		}
	}

	public void Dispose() {
		gameData.random = originalRandom;
		while (EngineStorage.TryDequeueNextMessageToUI(out _)) { }
	}

	private static bool IsFree(Tile t) {
		return t != Tile.NONE && t.IsLand() && t.unitsOnTile.Count == 0 && !t.HasCity() && !t.hasBarbarianCamp && !t.IsImpassable();
	}

	private City BuildCity(Player owner, Tile near = null, int distance = 0) {
		Tile tile = gameData.map.tiles.Where(t => IsFree(t) && t.IsAllowCities() && t.neighbors.Values.All(n => IsFree(n))
				&& (near == null || (t.continent == near.continent && t.DistanceTo(near) >= distance)))
			.OrderBy(t => near?.DistanceTo(t) ?? 0).First();
		return CityInteractions.BuildCity(tile, owner, $"{owner.civilization.name} {owner.cities.Count}");
	}

	private MapUnit Spawn(Player owner, string type, Tile tile) {
		return gameData.SpawnUnit(owner, gameData.unitPrototypes.First(p => p.name == type), tile);
	}

	private void LearnEverything(params Player[] players) {
		foreach (Player p in players) {
			foreach (Tech tech in gameData.techs) {
				p.knownTechs.Add(tech.id);
			}
		}
	}

	[Fact]
	public void OnlyTheStandardAiFightsByIt() {
		Assert.True(Civ3War.On(us));
		Assert.False(WarCampaign.Enabled(us));
		us.isHuman = true;
		Assert.False(Civ3War.On(us));
	}

	[Fact]
	public void TheStrongerSideWinsMoreOften() {
		Assert.Equal(0.5, Civ3WarAI.WinChance(0.5, 3, 3), 6);
		Assert.Equal(1.0 / 8, Civ3WarAI.WinChance(0.5, 1, 3), 6);
		Assert.True(Civ3WarAI.WinChance(0.6, 3, 3) > 0.6);
	}

	[Fact]
	public void APlotIsNoWarAndIsSaved() {
		BuildCity(us);
		BuildCity(them);
		Civ3War.Plot(us, them);
		Assert.True(Civ3War.Plots(us, them));
		Assert.False(AtWar(us, them));
		Assert.True(Civ3War.IsEnemy(us, them, plotted: true));
		Assert.False(Civ3War.IsEnemy(us, them, plotted: false));

		List<ID> saved = Civ3War.Save(us);
		Assert.Equal(new[] { them.id }, saved);
		Civ3War.Restore(us, gameData, null);
		Assert.False(Civ3War.Plots(us, them));
		Civ3War.Restore(us, gameData, saved);
		Assert.True(Civ3War.Plots(us, them));
	}

	// Civ3 FUN_00445d70: strength over distance, so the nearer of two like
	// cities.
	[Fact]
	public void OurUnitsMarchOnTheCityTheyBearOnMost() {
		City home = BuildCity(us);
		City near = BuildCity(them, home.location, 4);
		City far = BuildCity(them, home.location, 9);
		foreach (City c in new[] { near, far }) {
			us.tileKnowledge.AddTilesToKnown(c.location);
		}
		Spawn(us, "Swordsman", home.location);
		Assert.Null(Civ3War.PickTargetCity(us, home.location.continent));
		Civ3War.Plot(us, them);
		Assert.Same(near, Civ3War.PickTargetCity(us, home.location.continent));
	}

	// Civ3's Unit_ai_move_artillery (0x457310).
	[Fact]
	public void ACatapultMarchesOnlyWithAnEscort() {
		City home = BuildCity(us);
		City target = BuildCity(them, home.location, 5);
		us.tileKnowledge.AddTilesToKnown(target.location);
		Spawn(us, "Spearman", home.location);
		Spawn(us, "Spearman", home.location);
		DeclareWar(us, them, false, gameData.turn);
		MapUnit catapult = Spawn(us, "Catapult", home.location);
		Play(catapult);
		Assert.Same(home.location, catapult.location);

		for (int i = 0; i < 3; ++i) {
			Spawn(us, "Spearman", home.location);
		}
		foreach (MapUnit u in home.location.unitsOnTile.Where(u => u != catapult).ToList()) {
			Play(u);
		}
		foreach (MapUnit u in us.units) {
			u.movementPoints.reset(u.MaxMovementPoints());
		}
		catapult.Wake();
		Play(catapult);
		Assert.NotSame(home.location, catapult.location);
	}

	private void NextTurn(params MapUnit[] units) {
		++gameData.turn;
		foreach (MapUnit u in units) {
			u.OnBeginTurn();
			u.movementPoints.reset(u.MaxMovementPoints());
			u.Wake();
		}
	}

	// A swordsman of ours a turn into its march on a guarded city, and an
	// empty city that has come up beside it since.
	private (MapUnit, City) OnTheMarch(string within = null) {
		City home = BuildCity(us);
		City target = BuildCity(them, home.location, 8);
		for (int i = 0; i < 3; ++i) {
			Spawn(us, "Spearman", home.location);
			Spawn(them, "Musketman", target.location);
		}
		DeclareWar(us, them, false, gameData.turn);
		MapUnit unit = Spawn(us, "Swordsman", home.location);
		Play(unit);
		Assert.NotSame(home.location, unit.location);
		Assert.NotSame(home, unit.location.cityAtTile);

		Tile beside = unit.location.neighbors.Values.First(t => IsFree(t) && t.IsAllowCities()
			&& t.DistanceTo(target.location) >= unit.location.DistanceTo(target.location));
		City empty = CityInteractions.BuildCity(beside, them, "Empty");
		if (within != null) {
			Spawn(them, within, beside);
		}
		return (unit, empty);
	}

	// Civ3 0x4699b3: every unit's turn starts by forgetting its way.
	[Fact]
	public void AUnitOnTheMarchTurnsAsideForAnEmptyCity() {
		(MapUnit unit, City empty) = OnTheMarch();
		NextTurn(unit);
		Play(unit);
		Assert.True(empty.owner == us || !gameData.cities.Contains(empty), $"it went on to {unit.location}");
	}

	[Theory]
	[InlineData("Worker")]
	[InlineData("Catapult")]
	public void ACityWithOnlyThoseWhoCantDefendItIsEmpty(string within) {
		(MapUnit unit, City empty) = OnTheMarch(within);
		Assert.False(Civ3WarAI.IsGuarded(empty.location));
		NextTurn(unit);
		Play(unit);
		Assert.True(empty.owner == us || !gameData.cities.Contains(empty), $"it went on to {unit.location}");
		Spawn(us, "Spearman", us.cities[0].location);
		Assert.True(Civ3WarAI.IsGuarded(us.cities[0].location));
	}

	// Civ3 0x4619a0: with nowhere left to settle, or twice the cities it can
	// run well.
	private MapUnit SpareSettler(Tile tile) {
		MapUnit settler = Spawn(us, "Settler", tile);
		while (us.cities.Count < 2 * us.GetAdjustedOptimalCityNumber(gameData)) {
			us.cities.Add(new City(tile, us, "Far", ID.None("")));
		}
		settler.currentAI = new SettlerAI(SettlerAI.MakeAiData(settler, us));
		Assert.Equal(C7GameData.AIData.SettlerAIData.SettlerGoal.JOIN_CITY, ((SettlerAI)settler.currentAI).data.goal);
		return settler;
	}

	[Fact]
	public async Task ASpareSettlerJoinsTheCityItIsIn() {
		City home = BuildCity(us);
		int people = home.residents.Count;
		MapUnit settler = SpareSettler(home.location);
		await settler.currentAI.PlayTurn(us, settler);
		Assert.DoesNotContain(settler, us.units);
		Assert.Equal(people + settler.unitType.populationCost, home.residents.Count);
	}

	[Fact]
	public async Task ASpareSettlerInAFullCityDisbands() {
		City home = BuildCity(us);
		CitizenType idle = gameData.citizenTypes.Find(x => x.IsDefaultCitizen);
		while (home.CanBeJoined()) {
			home.AddCitizen(new CityResident { citizenType = idle, nationality = us.civilization, city = home });
		}
		int people = home.residents.Count;
		MapUnit settler = SpareSettler(home.location);
		await settler.currentAI.PlayTurn(us, settler);
		Assert.DoesNotContain(settler, us.units);
		Assert.Equal(people, home.residents.Count);
	}

	[Fact]
	public async Task ASpareSettlerInTheFieldGoesHomeFirst() {
		City home = BuildCity(us);
		Tile field = gameData.map.tiles.Where(t => IsFree(t) && t.continent == home.location.continent && t.DistanceTo(home.location) == 3).First();
		MapUnit settler = SpareSettler(field);
		us.cities.RemoveAll(c => c != home && c.location == field);
		while (us.cities.Count < 2 * us.GetAdjustedOptimalCityNumber(gameData)) {
			us.cities.Add(new City(home.location, us, "Far", ID.None("")));
		}
		int people = home.residents.Count;
		for (int i = 0; i < 12 && us.units.Contains(settler); ++i) {
			await settler.currentAI.PlayTurn(us, settler);
			NextTurn(settler);
		}
		Assert.DoesNotContain(settler, us.units);
		Assert.True(home.residents.Count > people);
	}

	[Fact]
	public void OpenLandAnywhereIsLandLeft() {
		BuildCity(us);
		Assert.True(SettlerLocationAI.IsLandLeft(us));
	}

	private void Play(MapUnit unit) {
		Civ3WarAI ai = new(unit, unit.owner);
		unit.currentAI = ai;
		((C7GameData.UnitAI)ai).PlayTurn(unit.owner, unit).GetAwaiter().GetResult();
	}

	// Civ3 0x4619a0: alone while nobody is about, and otherwise not.
	[Fact]
	public void ASettlerWithStrangersNearWaitsForItsEscort() {
		City home = BuildCity(us);
		MapUnit settler = Spawn(us, "Settler", home.location);
		Tile site = gameData.map.tiles.Where(t => IsFree(t) && t.IsAllowCities() && t.continent == home.location.continent && t.DistanceTo(home.location) >= 4)
			.OrderBy(t => t.DistanceTo(home.location)).First();
		Tile near = home.location.GetTilesWithinRankDistance(3).First(t => t != home.location && IsFree(t) && t.continent == home.location.continent);
		Spawn(them, "Warrior", near);
		us.tileKnowledge.AddTilesToKnown(home.location);
		AIFogOfWar.Refresh(us);
		Assert.True(Civ3War.StrangersNear(us, home.location, 4, atWar: false));
		Assert.False(Civ3War.StrangersNear(us, home.location, 4, atWar: true));

		SettlerAI plan = new(new C7GameData.AIData.SettlerAIData {
			goal = C7GameData.AIData.SettlerAIData.SettlerGoal.BUILD_CITY,
			destination = site,
			pathToDestination = PathingAlgorithmChooser.GetAlgorithm(settler).PathFrom(home.location, site, settler)
		});
		settler.currentAI = plan;
		((C7GameData.UnitAI)plan).PlayTurn(us, settler).GetAwaiter().GetResult();
		Assert.Same(home.location, settler.location);

		MapUnit escort = Spawn(us, "Spearman", home.location);
		escort.currentAI = new EscortAI(new C7GameData.AIData.EscortAIData { unitToEscort = settler });
		plan.data.escort = escort;
		settler.movementPoints.reset(settler.MaxMovementPoints());
		((C7GameData.UnitAI)plan).PlayTurn(us, settler).GetAwaiter().GetResult();
		Assert.NotSame(home.location, settler.location);
	}

	// The treaty is the one that ends a war; the peace of two civs that have
	// just met isn't one.
	[Fact]
	public void OnlyAPeaceThatEndedAWarIsATreaty() {
		Assert.False(StockWarPlotting.HasPeaceOrPact(gameData, us, them));
		gameData.turn = 10;
		DeclareWar(us, them, false, gameData.turn);
		SignPeaceAfterWar(us, them, gameData);
		Assert.True(StockWarPlotting.HasPeaceOrPact(gameData, us, them));
		gameData.turn += gameData.rules.DefaultDealDuration;
		Assert.False(StockWarPlotting.HasPeaceOrPact(gameData, us, them));
	}

	// The side that wants peace more pays for it, up to all its gold.
	[Fact]
	public void AisMakePeaceAndTheOneThatWantsItMorePays() {
		BuildCity(us);
		BuildCity(them);
		DeclareWar(us, them, false, gameData.turn);
		us.gold = them.gold = 1000;
		us.playerRelationships[them.id].refuseContactUntilTurn = them.playerRelationships[us.id].refuseContactUntilTurn = -1;
		int gap = Civ3Talks.WantsPeace(gameData, us, them) - Civ3Talks.WantsPeace(gameData, them, us);
		gameData.random = new LowRandom();
		Civ3Talks.PlayTurn(us, gameData);
		Assert.False(AtWar(us, them));
		Assert.Equal(1000 - gap, us.gold);
		Assert.Equal(1000 + gap, them.gold);
	}

	[Fact]
	public void NoPeaceIsMadeWhileOneOfThemRefusesToTalk() {
		BuildCity(us);
		BuildCity(them);
		DeclareWar(us, them, false, gameData.turn + 10);
		them.playerRelationships[us.id].refuseContactUntilTurn = gameData.turn + 10;
		gameData.random = new LowRandom();
		Civ3Talks.PlayTurn(us, gameData);
		Assert.True(AtWar(us, them));
	}

	[Fact]
	public void AlliesMakeWarsLast() {
		BuildCity(us);
		BuildCity(them);
		BuildCity(third);
		DeclareWar(us, them, false, gameData.turn);
		int alone = Civ3Talks.PeaceOdds(gameData, us, them);
		RegisterMultiTurnDeal(us, third, new MultiTurnDeal(DealType.Alliance, DealSubType.MilitaryAlliance, DealDetails.Exchange, 0, null, 20,
			gameData.turn, them.id));
		Assert.Equal(alone + 4, Civ3Talks.PeaceOdds(gameData, us, them));
	}

	// Civ3 FUN_0050b6f0: one of the two knowing the tech will do, and not
	// while they have a treaty with the enemy.
	[Fact]
	public void ACivMayBeAskedIntoOurWarUnlessItHasATreatyWithTheEnemy() {
		BuildCity(us);
		BuildCity(them);
		BuildCity(third);
		LearnEverything(us);
		us.playerRelationships[them.id].hasEmbassy = true;
		Assert.False(Civ3Talks.CanAsk(gameData, us, them, third));
		gameData.turn = 40;
		DeclareWar(us, third, false, gameData.turn);
		Assert.True(Civ3Talks.CanAsk(gameData, us, them, third));

		gameData.turn = 50;
		DeclareWar(them, third, false, gameData.turn);
		SignPeaceAfterWar(them, third, gameData);
		gameData.turn += StockWarPlotting.PeaceCooldownTurns;
		Assert.False(Civ3Talks.CanAsk(gameData, us, them, third));
	}

	// Civ3 FUN_0043a540: a civ at peace with the enemy gains less by a war.
	[Fact]
	public void AWarIsWorthLessToACivNotYetInIt() {
		City home = BuildCity(us);
		BuildCity(them, home.location, 4);
		BuildCity(third, home.location, 8);
		int before = Civ3Talks.WarValue(gameData, us, them, third);
		DeclareWar(us, third, false, gameData.turn);
		Assert.True(Civ3Talks.WarValue(gameData, us, them, third) > before);
	}

	// Civ3 FUN_00447290.
	[Fact]
	public void AnEmbassyIsBoughtOnceTheTreasuryIsOverSixteenGoldACity() {
		BuildCity(us);
		BuildCity(them);
		LearnEverything(us, them);
		us.gold = 16;
		EspionageAI.PlayTurn(us, gameData);
		Assert.False(us.playerRelationships[them.id].hasEmbassy);
		us.gold = 1000;
		EspionageAI.PlayTurn(us, gameData);
		Assert.True(us.playerRelationships[them.id].hasEmbassy);
		Assert.False(us.playerRelationships[them.id].hasSpy);
	}

	// A port of ours and an enemy city on another landmass, both on one sea,
	// with a Transport of ours in port.
	private (City, City, MapUnit) AcrossTheSea() {
		LearnEverything(us, them);
		List<Tile> shores = gameData.map.tiles.Where(t => IsFree(t) && t.IsAllowCities() && t.NeighborsWater()).ToList();
		foreach (IGrouping<int, Tile> land in shores.GroupBy(t => t.continent).OrderByDescending(g => g.Count())) {
			City port = CityInteractions.BuildCity(land.First(), us, "Port");
			MapUnit ship = Spawn(us, "Transport", port.location);
			Dictionary<Tile, int> sail = SeaRoutes.SailingDistances(ship);
			Tile there = shores.Where(t => t.continent != land.Key && gameData.map.ContinentSize(t.continent) > 1
				&& t.neighbors.Values.Any(n => IsFree(n) && n.neighbors.Values.Any(sail.ContainsKey)) && !t.HasCity())
				.MinBy(t => t.DistanceTo(port.location));
			if (there != null) {
				City city = CityInteractions.BuildCity(there, them, "Overseas");
				foreach (Tile t in gameData.map.tiles) {
					us.tileKnowledge.AddTilesToKnown(t);
				}
				return (port, city, ship);
			}
		}
		throw new InvalidOperationException("no two landmasses share a sea");
	}

	private async Task PlayUnits(int turns, params MapUnit[] units) {
		for (int i = 0; i < turns; ++i) {
			foreach (MapUnit u in units) {
				if (!us.units.Contains(u) || Civ3TransportAI.IsAtSea(u)) {
					continue;
				}
				u.OnBeginTurn();
				for (int step = 0; step < 20 && us.units.Contains(u) && u.movementPoints.canMove && !u.IsLoaded(); ++step) {
					u.currentAI ??= PlayerAI.GetAIForUnit(u, us);
					await u.currentAI.PlayTurn(us, u);
				}
			}
			++gameData.turn;
		}
	}

	[Fact]
	public async Task SoldiersCrossTheSeaToTheEnemy() {
		(City port, City city, MapUnit ship) = AcrossTheSea();
		us.DeclareWarOn(them, gameData.turn);
		for (int i = 0; i < 2; ++i) {
			Spawn(us, "Infantry", port.location);
		}
		MapUnit first = Spawn(us, "Cavalry", port.location), second = Spawn(us, "Cavalry", port.location), third = Spawn(us, "Cavalry", port.location);
		MapUnit[] all = { first, second, third, ship };
		Assert.Equal(city, Civ3TransportAI.FindLanding(ship)?.target);

		await PlayUnits(1, first, second, third);
		Assert.Contains(all, u => u.IsLoaded());

		await PlayUnits(40, ship);
		foreach (MapUnit u in all) {
			Assert.False(u != ship && u.IsLoaded());
		}
		Assert.Contains(all, u => u != ship && u.location.continent == city.location.continent);
	}

	[Fact]
	public void NobodyBoardsWithoutAnEnemyOverseas() {
		(City port, _, MapUnit ship) = AcrossTheSea();
		Assert.Null(Civ3TransportAI.FindLanding(ship));
		Assert.Null(Civ3TransportAI.ShipFor(Spawn(us, "Cavalry", port.location), port));
	}

	[Fact]
	public void DefendersBoardOnlyBesideMoreAttackers() {
		(City port, _, MapUnit ship) = AcrossTheSea();
		us.DeclareWarOn(them, gameData.turn);
		MapUnit guard = Spawn(us, "Infantry", port.location);
		Assert.Null(Civ3TransportAI.ShipFor(guard, port));
		Spawn(us, "Cavalry", port.location).BoardTransport(ship);
		Assert.Equal(ship, Civ3TransportAI.ShipFor(guard, port));
		guard.BoardTransport(ship);
		Assert.Null(Civ3TransportAI.ShipFor(Spawn(us, "Infantry", port.location), port));
	}

	// A settler boards a transport, any soldier the port can spare joins it,
	// and they land where the city is to be.
	[Fact]
	public async Task SettlersSailWithAGuardToTheirSite() {
		(City port, _, MapUnit ship) = AcrossTheSea();
		MapUnit settler = Spawn(us, "Settler", port.location), guard = Spawn(us, "Infantry", port.location);
		Assert.Null(Civ3TransportAI.ShipFor(guard, port));
		Assert.Equal(ship, Civ3TransportAI.ShipFor(settler, port));
		settler.BoardTransport(ship);
		Assert.Equal(ship, Civ3TransportAI.ShipFor(guard, port));
		guard.BoardTransport(ship);

		Civ3TransportAI.Site site = Civ3TransportAI.FindSite(ship, ship.Passengers());
		Assert.NotNull(site);
		Assert.Contains(site.water, site.tile.neighbors.Values);
		await PlayUnits(site.turns + 3, ship);
		Assert.Equal(site.tile, settler.location);
		Assert.Equal(site.tile, guard.location);
		Assert.False(settler.IsLoaded());
	}

	[Fact]
	public async Task SettlersDoNotSailAlone() {
		(City port, _, MapUnit ship) = AcrossTheSea();
		MapUnit settler = Spawn(us, "Settler", port.location);
		settler.BoardTransport(ship);
		await PlayUnits(3, ship);
		Assert.False(settler.IsLoaded());
		Assert.Equal(port.location, settler.location);
		Assert.Equal(port.location, ship.location);
	}

	[Fact]
	public void SettlersFillHalfTheShip() {
		(City port, _, MapUnit ship) = AcrossTheSea();
		for (int i = 0; i < ship.Capacity() / 2; ++i) {
			MapUnit settler = Spawn(us, "Settler", port.location);
			Assert.Equal(ship, Civ3TransportAI.ShipFor(settler, port));
			settler.BoardTransport(ship);
		}
		Assert.Null(Civ3TransportAI.ShipFor(Spawn(us, "Settler", port.location), port));
	}

	[Fact]
	public async Task TroopsComeHomeWhenThereIsNoOneToFight() {
		(City port, _, MapUnit ship) = AcrossTheSea();
		us.DeclareWarOn(them, gameData.turn);
		MapUnit rider = Spawn(us, "Cavalry", port.location);
		rider.BoardTransport(ship);
		foreach (City c in them.cities.ToList()) {
			gameData.cities.Remove(c);
			them.cities.Remove(c);
		}
		await PlayUnits(2, ship);
		Assert.False(rider.IsLoaded());
		Assert.Equal(port.location, rider.location);
	}
}
