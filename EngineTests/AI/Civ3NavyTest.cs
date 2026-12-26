using System;
using System.Collections.Generic;
using System.Linq;
using C7Engine;
using C7Engine.AI;
using C7Engine.AI.UnitAI;
using C7GameData;
using EngineTests.Utils;
using Xunit;

namespace EngineTests.AI;

// The Standard AI's warships fight as Civ3's do (see Civ3WarAI_Ships.cs).
public sealed class Civ3NavyTest : IClassFixture<SaveGameFixture>, IDisposable {
	private readonly C7GameData.GameData gameData;
	private readonly Player us;
	private readonly Player them;
	private readonly List<(MapUnit attacker, MapUnit defender)> fights = new();

	public Civ3NavyTest(SaveGameFixture fixture) {
		gameData = fixture.saveGame.ToGameData(fixture.behaviors);
		EngineStorage.InitializeGameDataForTests(gameData);
		EngineStorage.animationsEnabled = false;
		EngineStorage.aiFogOfWar = false;
		Player[] civs = gameData.players.Where(p => !p.isBarbarians && !p.isHuman).Take(2).ToArray();
		us = civs[0];
		them = civs[1];
		us.EnsureRelationshipExists(them);
		foreach ((string name, bool power) in new[] { ("Frigate", true), ("Ironclad", true), ("Galley", false) }) {
			Prototype(name).flags.Add(power ? C7GameData.Save.SaveUnitPrototype.Flag.AINavalPower : C7GameData.Save.SaveUnitPrototype.Flag.AINavalTransport);
		}
		AiExperiments.onCombat = (attacker, defender, _) => fights.Add((attacker, defender));
	}

	public void Dispose() {
		AiExperiments.onCombat = null;
		while (EngineStorage.TryDequeueNextMessageToUI(out _)) { }
	}

	private UnitPrototype Prototype(string name) => gameData.unitPrototypes.Single(p => p.name == name);

	private MapUnit Spawn(Player owner, string prototype, Tile tile) {
		gameData.SpawnUnit(owner, Prototype(prototype), tile);
		return tile.unitsOnTile.Last();
	}

	private static bool IsOpenSea(Tile t) {
		return t != Tile.NONE && t.IsWater() && !t.isFreshWater && t.unitsOnTile.Count == 0 && !t.HasCity();
	}

	private (City city, List<Tile> sea) CoastalCity(Player owner) {
		foreach (Tile land in gameData.map.tiles.Where(t => t.IsLand() && !t.HasCity() && t.unitsOnTile.Count == 0 && t.OwningPlayer() == null)) {
			List<Tile> sea = land.neighbors.Values.Where(IsOpenSea).ToList();
			if (sea.Count >= 3 && !land.neighbors.Values.Any(n => n.HasCity()) && sea.Any(s => s.neighbors.Values.Count(IsOpenSea) >= 4)) {
				return (CityInteractions.BuildCity(land, owner, owner.GetNextCityName()), sea);
			}
		}
		throw new Exception("No coastal tile found");
	}

	private static void Play(MapUnit unit) {
		C7GameData.UnitAI ai = PlayerAI.GetAIForUnit(unit, unit.owner);
		Assert.IsType<Civ3WarAI>(ai);
		unit.currentAI = ai;
		ai.PlayTurn(unit.owner, unit).GetAwaiter().GetResult();
	}

	[Fact]
	public void AWarshipAttacksAWeakShipNearby() {
		(_, List<Tile> sea) = CoastalCity(us);
		MapUnit ironclad = Spawn(us, "Ironclad", sea[0]);
		MapUnit galley = Spawn(them, "Galley", sea[0].neighbors.Values.First(IsOpenSea));
		us.DeclareWarOn(them, gameData.turn);
		Play(ironclad);
		Assert.Contains(fights, f => f.attacker == ironclad && f.defender == galley);
	}

	[Fact]
	public void AWarshipGoesWithATransport() {
		(_, List<Tile> sea) = CoastalCity(us);
		MapUnit galley = Spawn(us, "Galley", sea[0]);
		MapUnit frigate = Spawn(us, "Frigate", sea[0].neighbors.Values.First(IsOpenSea));
		Play(frigate);
		Assert.Same(galley.location, frigate.location);
		// One is enough for a Galley.
		MapUnit second = Spawn(us, "Frigate", sea[0].neighbors.Values.First(IsOpenSea));
		Play(second);
		Assert.NotSame(galley.location, second.location);
	}

	[Fact]
	public void AWarshipThatHasFoughtMakesForPort() {
		(City city, List<Tile> sea) = CoastalCity(us);
		MapUnit frigate = Spawn(us, "Frigate", sea[0]);
		frigate.hasAttackedThisTurn = true;
		Play(frigate);
		Assert.Same(city.location, frigate.location);
	}

	// Civ3 0x44d520: only a city with our soldiers within three tiles.
	[Fact]
	public void ShipsJoinTheSiegeOfAPort() {
		(City city, _) = CoastalCity(them);
		Assert.False(Civ3WarAI.UnderSiege(us, city));
		Tile near = city.location.GetTilesWithinRankDistance(3).First(t => t != city.location && t.IsLand() && t.continent == city.location.continent && t.unitsOnTile.Count == 0);
		Spawn(us, "Swordsman", near);
		Assert.True(Civ3WarAI.UnderSiege(us, city));
	}

	[Fact]
	public void TheOldWaysAreBehindASwitch() {
		(_, List<Tile> sea) = CoastalCity(us);
		MapUnit frigate = Spawn(us, "Frigate", sea[0]);
		Assert.True(Civ3War.Plays(frigate));
		AiExperiments.Enable(us, Civ3WarAI.ShipsOff);
		Assert.False(Civ3War.Plays(frigate));
	}
}
