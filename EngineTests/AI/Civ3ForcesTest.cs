using System;
using System.Collections.Generic;
using System.Linq;
using C7Engine;
using C7Engine.AI;
using C7Engine.AI.UnitAI;
using C7GameData;
using EngineTests.Utils;
using Xunit;
using Strategy = C7GameData.Save.SaveUnitPrototype.Flag;

namespace EngineTests.AI;

// The Standard AI's leaders, aircraft, airlifts and spare units go as Civ3's
// do (see Civ3WarAI_Leaders.cs, Civ3AirAI.cs and Civ3Disbanding.cs).
public sealed class Civ3ForcesTest : IClassFixture<SaveGameFixture>, IDisposable {
	private readonly C7GameData.GameData gameData;
	private readonly Player us;
	private readonly Player them;

	public Civ3ForcesTest(SaveGameFixture fixture) {
		gameData = fixture.saveGame.ToGameData(fixture.behaviors);
		EngineStorage.InitializeGameDataForTests(gameData);
		EngineStorage.animationsEnabled = false;
		EngineStorage.aiFogOfWar = false;
		Player[] civs = gameData.players.Where(p => !p.isBarbarians && !p.isHuman).Take(2).ToArray();
		us = civs[0];
		them = civs[1];
		us.EnsureRelationshipExists(them);
		Prototype("Bomber").flags.Add(Strategy.AIAirBombard);
		Prototype("Fighter").flags.Add(Strategy.AIAirDefense);
		Prototype("Swordsman").flags.Add(Strategy.AIOffense);
		Prototype("Spearman").flags.Add(Strategy.AIDefense);
	}

	public void Dispose() {
		while (EngineStorage.TryDequeueNextMessageToUI(out _)) { }
	}

	private UnitPrototype Prototype(string name) => gameData.unitPrototypes.Single(p => p.name == name);

	private Building Named(string name) => gameData.Buildings.Single(b => b.name == name);

	private MapUnit Spawn(Player owner, string prototype, Tile tile) {
		gameData.SpawnUnit(owner, Prototype(prototype), tile);
		return tile.unitsOnTile.Last(u => u.unitType.name == prototype);
	}

	private bool IsFree(Tile t) => t.IsLand() && !t.IsImpassable() && !t.HasCity() && !t.hasBarbarianCamp && t.unitsOnTile.Count == 0;

	private City Found(Player owner, Tile near = null, int distance = 0) {
		Tile site = gameData.map.tiles.First(t => IsFree(t) && t.neighbors.Values.Count(n => n != Tile.NONE && n.IsLand()) >= 5
			&& (near == null ? gameData.cities.All(c => c.location.DistanceTo(t) > 4) : near.DistanceTo(t) == distance && near.continent == t.continent));
		return CityInteractions.BuildCity(site, owner, owner.GetNextCityName());
	}

	private void Garrison(City city, int defenders) {
		for (int i = 0; i < defenders; ++i) {
			Spawn(city.owner, "Spearman", city.location);
		}
	}

	private static void Play(MapUnit unit) {
		C7GameData.UnitAI ai = PlayerAI.GetAIForUnit(unit, unit.owner);
		Assert.IsType<Civ3WarAI>(ai);
		unit.currentAI = ai;
		ai.PlayTurn(unit.owner, unit).GetAwaiter().GetResult();
	}

	private static void Fly(MapUnit unit) => Civ3AirAI.PlayTurn(unit.owner, unit).GetAwaiter().GetResult();

	// ---- Leaders ----

	[Fact]
	public void ALeaderHurriesOnlyALongBuild() {
		City city = Found(us);
		MapUnit leader = Spawn(us, "Leader", city.location);
		city.itemBeingProduced = Named("Library");
		city.SetStoredShields(us.ShieldCost(Named("Library")) - 1);
		Assert.False(Civ3WarAI.IsWorthALeader(leader, city));
		Play(leader);
		Assert.Contains(leader, us.units);

		leader = Spawn(us, "Leader", city.location);
		city.SetStoredShields(0);
		Assert.True(city.TurnsUntilProductionFinished() > 10);
		Assert.True(Civ3WarAI.IsWorthALeader(leader, city));
		Play(leader);
		Assert.DoesNotContain(leader, us.units);
	}

	[Fact]
	public void ALeaderWaitsForCompany() {
		City city = Found(us);
		City other = Found(us, city.location, 4);
		other.itemBeingProduced = Named("Library");
		MapUnit leader = Spawn(us, "Leader", city.location);
		city.itemBeingProduced = Prototype("Warrior");
		Play(leader);
		Assert.Same(city.location, leader.location);
	}

	[Fact]
	public void LeadersHaveASwitch() {
		City city = Found(us);
		MapUnit leader = Spawn(us, "Leader", city.location);
		Assert.True(Civ3War.Plays(leader));
		AiExperiments.Enable(us, Civ3WarAI.LeadersOff);
		Assert.False(Civ3War.Plays(leader));
	}

	// ---- Aircraft ----

	[Fact]
	public void ACityWithFewDefendersIsNoAirBase() {
		City city = Found(us);
		Garrison(city, 1);
		Assert.False(Civ3AirAI.IsSafe(city, us));
		Garrison(city, 6);
		Assert.True(Civ3AirAI.IsSafe(city, us));
	}

	[Fact]
	public void ABomberBombsWhatIsWorthMost() {
		City home = Found(us);
		Garrison(home, 7);
		City theirs = Found(them, home.location, 4);
		us.tileKnowledge.AddTilesToKnown(theirs.location);
		MapUnit bomber = Spawn(us, "Bomber", home.location);
		Assert.Null(Civ3AirAI.BestTarget(us, bomber));

		us.DeclareWarOn(them, gameData.turn);
		Tile field = theirs.location.neighbors.Values.First(t => t != Tile.NONE && IsFree(t));
		Spawn(them, "Tank", field);
		Assert.Same(field, Civ3AirAI.BestTarget(us, bomber));
		Fly(bomber);
		Assert.Same(home.location, bomber.location);
		Assert.False(bomber.CanAttackAgainThisTurn() && bomber.movementPoints.canMove);
	}

	[Fact]
	public void TheFirstFighterOfACityKeepsWatch() {
		City home = Found(us);
		Garrison(home, 7);
		MapUnit fighter = Spawn(us, "Fighter", home.location);
		Fly(fighter);
		Assert.True(fighter.isOnAirSuperiority);
	}

	// ---- Helicopters and drops ----

	private City FrontWithAnEnemyCity(int distance, out City theirs) {
		City home = Found(us);
		Garrison(home, 7);
		theirs = Found(them, home.location, distance);
		us.tileKnowledge.AddTilesToKnown(theirs.location);
		us.DeclareWarOn(them, gameData.turn);
		return home;
	}

	[Fact]
	public void ASoldierBoardsAHelicopterThatDropsIt() {
		Prototype("Helicopter").flags.Add(Strategy.AIAirTransport);
		Prototype("Marine").flags.Add(Strategy.AIOffense);
		City home = FrontWithAnEnemyCity(4, out City theirs);
		MapUnit helicopter = Spawn(us, "Helicopter", home.location);
		MapUnit marine = Spawn(us, "Marine", home.location);
		Play(marine);
		Assert.True(marine.IsLoadedIn(helicopter));

		Fly(helicopter);
		Assert.False(marine.IsLoaded());
		Assert.Equal(1, marine.location.DistanceTo(theirs.location));
		Assert.Same(home.location, helicopter.location);
	}

	[Fact]
	public void AHelicopterWithNowhereToDropLetsEveryoneOff() {
		Prototype("Helicopter").flags.Add(Strategy.AIAirTransport);
		City home = Found(us);
		MapUnit helicopter = Spawn(us, "Helicopter", home.location);
		MapUnit marine = Spawn(us, "Marine", home.location);
		marine.LoadOntoTransportHere();
		Assert.True(marine.IsLoaded());
		Fly(helicopter);
		Assert.False(marine.IsLoaded());
		Assert.Same(home.location, marine.location);
	}

	[Fact]
	public void AParatrooperDropsNextToTheTarget() {
		Prototype("Paratrooper").flags.Add(Strategy.AIOffense);
		City home = FrontWithAnEnemyCity(4, out City theirs);
		home.AddBuilding(gameData.Buildings.First(b => b.providesVeteranAirUnits));
		MapUnit paratrooper = Spawn(us, "Paratrooper", home.location);
		Assert.True(paratrooper.CanAirdropFrom());
		Play(paratrooper);
		Assert.Equal(1, paratrooper.location.DistanceTo(theirs.location));
	}

	// ---- Chokepoints and other posts ----

	// Two islands of 81 tiles whose tips are joined by one tile, in an ocean.
	private Tile TwoIslandsAndAPass(int secondRadius = 8) {
		TerrainType grass = gameData.terrainTypes.First(t => t.IsGrassland), sea = gameData.map.tiles.First(t => t.IsWater()).baseTerrainType;
		foreach (MapUnit u in gameData.players.SelectMany(p => p.units).ToList()) {
			gameData.RemoveUnit(u);
		}
		int second = 32 + secondRadius + 10;
		foreach (Tile t in gameData.map.tiles) {
			bool land = Math.Abs(t.XCoordinate - 30) + Math.Abs(t.YCoordinate - 30) <= 8
				|| Math.Abs(t.XCoordinate - second) + Math.Abs(t.YCoordinate - 30) <= secondRadius || (t.XCoordinate, t.YCoordinate) == (40, 30);
			t.baseTerrainType = t.overlayTerrainType = land ? grass : sea;
			t.hasBarbarianCamp = t.hasGoodyHut = false;
		}
		gameData.map.recomputeContinents();
		return gameData.map.tileAt(40, 30);
	}

	[Fact]
	public void AnIsthmusIsAChokepoint() {
		Tile pass = TwoIslandsAndAPass();
		// And the two tips it joins.
		Assert.Equal(new[] { 38, 40, 42 }, Civ3Chokepoints.Of(gameData.map, pass.continent).Select(t => t.XCoordinate).Order());
		Assert.True(Civ3Chokepoints.Is(gameData.map, pass));
	}

	// Civ3 asks for some 25 tiles on either side: this one has 9.
	[Fact]
	public void TheWayToASmallHeadlandIsNoChokepoint() {
		Tile pass = TwoIslandsAndAPass(secondRadius: 2);
		Assert.Empty(Civ3Chokepoints.Of(gameData.map, pass.continent));
	}

	private Tile Pass() => TwoIslandsAndAPass();

	[Fact]
	public void OneDefenderHoldsAChokepoint() {
		Tile pass = Pass();
		MapUnit first = Spawn(us, "Spearman", pass);
		Play(first);
		Assert.Same(pass, first.location);
		Assert.True(first.isFortified);

		// Not if Civ3's way is off.
		AiExperiments.Enable(us, Civ3Chokepoints.Off);
		Assert.Empty(us.cities);
		first.Wake();
		first.movementPoints.reset(1);
		Assert.False(Civ3Chokepoints.On(us));
	}

	[Fact]
	public void ADefenderWithNothingToDoGoesToAChokepoint() {
		Tile pass = Pass();
		Tile next = gameData.map.tileAt(34, 30);
		foreach (Tile t in gameData.map.tiles.Where(t => t.continent == pass.continent)) {
			us.tileKnowledge.AddTilesToKnown(t);
		}
		MapUnit spearman = Spawn(us, "Spearman", next);
		Play(spearman);
		Assert.Equal(1, spearman.location.DistanceTo(next));
		for (int i = 0; i < 6 && !Civ3Chokepoints.Is(gameData.map, spearman.location); ++i) {
			spearman.Wake();
			spearman.movementPoints.reset(1);
			Play(spearman);
		}
		Assert.True(Civ3Chokepoints.Is(gameData.map, spearman.location));
	}

	[Fact]
	public void AWorkerFortifiesAChokepointADefenderHolds() {
		Tile pass = Pass();
		CityInteractions.BuildCity(gameData.map.tileAt(36, 30), us, "Gate");
		foreach (City c in us.cities) {
			foreach (Tile t in gameData.map.tiles.Where(t => t.DistanceTo(c.location) <= 3)) {
				t.owningCity = c;
			}
		}
		MapUnit worker = Spawn(us, "Worker", pass);
		foreach (Tech tech in gameData.techs) {
			us.knownTechs.Add(tech.id);
		}
		Assert.Null(WorkerAI.Civ3FortOn(worker));
		Spawn(us, "Spearman", pass);
		Assert.NotNull(WorkerAI.Civ3FortOn(worker));
	}

	// ---- Explorers ----

	[Fact]
	public void AnExplorerIsDisbandedOnceAllIsKnown() {
		Prototype("Explorer").flags.Add(Strategy.AIExplore);
		City city = Found(us);
		MapUnit explorer = Spawn(us, "Explorer", city.location);
		Assert.True(Civ3War.Plays(explorer));
		int known = us.tileKnowledge.knownTiles.Count;
		Play(explorer);
		Assert.Contains(explorer, us.units);
		Assert.True(Civ3WarAI.IsExploring(explorer));
		Assert.NotSame(city.location, explorer.location);
		Assert.True(us.tileKnowledge.knownTiles.Count > known);

		MapUnit second = Spawn(us, "Explorer", city.location);
		foreach (Tile t in gameData.map.tiles.Where(t => t.continent == city.location.continent)) {
			us.tileKnowledge.AddTilesToKnown(t);
			t.hasGoodyHut = false;
		}
		Play(second);
		Assert.True(Civ3WarAI.NothingLeftToFind(us, city.location.continent));
		Assert.DoesNotContain(second, us.units);
	}

	// A hut it can reach is worth more than any unknown land.
	[Fact]
	public void AnExplorerOpensAHutFirst() {
		Prototype("Explorer").flags.Add(Strategy.AIExplore);
		City city = Found(us);
		MapUnit explorer = Spawn(us, "Explorer", city.location);
		Tile hut = city.location.neighbors.Values.First(t => t != Tile.NONE && t.IsLand() && t.unitsOnTile.Count == 0);
		hut.hasGoodyHut = true;
		Play(explorer);
		Assert.False(hut.hasGoodyHut);
	}

	// One goes on exploring from turn to turn, but not beside an enemy.
	[Fact]
	public void AnExplorerStopsBesideAnEnemy() {
		Prototype("Explorer").flags.Add(Strategy.AIExplore);
		City city = Found(us);
		MapUnit explorer = Spawn(us, "Explorer", city.location);
		Tile beside = city.location.neighbors.Values.First(t => t != Tile.NONE && t.IsLand() && t.unitsOnTile.Count == 0);
		Spawn(them, "Warrior", beside);
		us.DeclareWarOn(them, gameData.turn);
		Play(explorer);
		Assert.False(Civ3WarAI.IsExploring(explorer));
		Assert.Same(city.location, explorer.location);
	}

	// ---- Upgrades ----

	[Fact]
	public void AGoldenAgeUnitIsKeptUntilTheGoldenAge() {
		City city = Found(us);
		MapUnit unit = Spawn(us, "Swordsman", city.location);
		Assert.False(PlayerAI.KeepsForGoldenAge(unit));
		Prototype("Swordsman").startsGoldenAge = true;
		Assert.True(PlayerAI.KeepsForGoldenAge(unit));
		us.hadGoldenAge = true;
		Assert.False(PlayerAI.KeepsForGoldenAge(unit));
	}

	// ---- Airlifts ----

	[Fact]
	public void AnAttackerFliesToTheAirportAtTheFront() {
		Building airport = gameData.Buildings.First(b => b.providesVeteranAirUnits);
		City rear = Found(us);
		City front = Found(us, rear.location, 8);
		City theirs = Found(them, front.location, 3);
		rear.AddBuilding(airport);
		front.AddBuilding(airport);
		Garrison(rear, 5);
		us.tileKnowledge.AddTilesToKnown(theirs.location);
		us.DeclareWarOn(them, gameData.turn);
		MapUnit swordsman = Spawn(us, "Swordsman", rear.location);
		Assert.True(swordsman.CanAirliftTo(front.location));
		Assert.Same(theirs, Civ3War.TargetCity(us, rear.location.continent));
		Play(swordsman);
		Assert.Same(front.location, swordsman.location);
	}

	// ---- Disbanding ----

	[Theory]
	[InlineData("Warrior", "Swordsman", true)] // 1 against 3
	[InlineData("Archer", "Knight", true)] // 2 against 4, and slower
	[InlineData("Swordsman", "Knight", false)] // 3 against 4
	public void ASoldierOfLessThanHalfTheAttackIsNoMatch(string old, string better, bool noMatch) {
		Assert.Equal(noMatch, Civ3Disbanding.IsNoMatch(Prototype(old), Prototype(better)));
	}

	[Fact]
	public void TheLastDefenderIsNotTheLeastUseful() {
		City city = Found(us);
		Garrison(city, 1);
		foreach (MapUnit u in us.units.Where(u => u.location != city.location).ToList()) {
			gameData.RemoveUnit(u);
		}
		for (int i = 0; i < 3; ++i) {
			Spawn(us, "Swordsman", city.location);
		}
		Assert.Equal("Swordsman", Civ3Disbanding.LeastUseful(us, gameData).unitType.name);
	}

	[Fact]
	public void NothingIsDisbandedAtWarOrWithinTheLimit() {
		City city = Found(us);
		Garrison(city, 7);
		Spawn(us, "Swordsman", city.location);
		int before = us.units.Count;
		Civ3Disbanding.PlayTurn(us, gameData).GetAwaiter().GetResult();
		Assert.Equal(before, us.units.Count);
		us.DeclareWarOn(them, gameData.turn);
		us.gold = 0;
		us.scienceRate = 0;
		Civ3Disbanding.PlayTurn(us, gameData).GetAwaiter().GetResult();
		Assert.Equal(before, us.units.Count);
	}
}
