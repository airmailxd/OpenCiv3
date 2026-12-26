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
