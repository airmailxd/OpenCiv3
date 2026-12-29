using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using C7Engine;
using C7Engine.AI;
using C7Engine.AI.Advanced;
using C7Engine.AI.UnitAI;
using C7GameData;
using C7GameData.AIData;
using C7GameData.Save;
using EngineTests.Utils;
using Xunit;

namespace EngineTests.AI;

// How far the Advanced AI's settlers go, and what becomes of its idle ships
// (Voyages).
public sealed class VoyagesTest : IClassFixture<SaveGameFixture>, IDisposable {
	private readonly C7GameData.GameData gameData;
	private readonly Player us;
	private readonly Player stranger;

	public VoyagesTest(SaveGameFixture fixture) {
		gameData = fixture.saveGame.ToGameData(fixture.behaviors);
		EngineStorage.InitializeGameDataForTests(gameData);
		EngineStorage.animationsEnabled = false;
		Player[] civs = gameData.players.Where(p => !p.isHuman && !p.IsIndependent).ToArray();
		(us, stranger) = (civs[0], civs[1]);
		us.aiType = AiType.Advanced;
		foreach (string behaviour in AdvancedTuning.BehavioursOn(us)) {
			AiExperiments.Enable(us, behaviour);
		}
		// Ships that can sail anywhere.
		us.knownTechs.Add(Unit("Galleon").requiredTech.id);
		gameData.turn = 100;
	}

	public void Dispose() {
		AdvancedTuning.Override("");
		while (EngineStorage.TryDequeueNextMessageToUI(out _)) { }
	}

	private UnitPrototype Unit(string name) => gameData.unitPrototypes.First(p => p.name == name);

	private static bool IsOpenLand(Tile t) => t != Tile.NONE && t.IsLand() && !t.HasCity() && t.unitsOnTile.Count == 0 && !t.hasBarbarianCamp && !t.IsImpassable();
	private static bool IsPort(Tile t) => IsOpenLand(t) && t.IsAllowCities() && t.NeighborsOcean();

	private City Found(Player owner, Tile site) {
		CityInteractions.BuildCity(site, owner, owner.civilization.name + owner.cities.Count);
		return site.cityAtTile;
	}

	private MapUnit Spawn(string kind, Tile at) => gameData.SpawnUnit(us, Unit(kind), at);

	// Our only town, a port of the continent, and a shore of another land a few
	// turns' sail away. We know the whole map, and nobody else is about.
	private (City port, Tile overseas) Port() {
		Tile[] shores = gameData.map.tiles.Where(IsPort).ToArray();
		int continent = shores.GroupBy(t => t.continent).MaxBy(g => g.Count()).Key;
		Dictionary<Tile, (int steps, Tile shore)> sea = new();
		Queue<Tile> open = new();
		void Reach(Tile water, int steps, Tile shore) {
			if (water != Tile.NONE && water.IsWater() && !water.isFreshWater && sea.TryAdd(water, (steps, shore))) {
				open.Enqueue(water);
			}
		}
		foreach (Tile shore in shores.Where(t => t.continent != continent && t.neighbors.Values.Any(IsOpenLand))) {
			foreach (Tile water in shore.neighbors.Values) {
				Reach(water, 1, shore);
			}
		}
		while (open.TryDequeue(out Tile t)) {
			foreach (Tile water in t.neighbors.Values) {
				Reach(water, sea[t].steps + 1, sea[t].shore);
			}
		}
		(Tile home, Tile overseas, _) = shores.Where(t => t.continent == continent)
			.SelectMany(t => t.neighbors.Values.Where(sea.ContainsKey).Select(w => (home: t, sea[w].shore, sea[w].steps))).Where(p => p.steps >= 6).MinBy(p => p.steps);
		City port = Found(us, home);
		foreach (MapUnit u in gameData.players.SelectMany(p => p.units).ToList()) {
			u.RemoveFromPlay();
		}
		foreach (Tile t in gameData.map.tiles) {
			us.tileKnowledge.AddTilesToKnown(t);
		}
		return (port, overseas);
	}

	private bool IsNear(Tile site) {
		Dictionary<Tile, int> sea = null;
		int moves = 0;
		return Voyages.IsNear(us, site, ref sea, ref moves);
	}

	// Settlers are built only for sites one of our towns can get them to in time.
	[Fact]
	public void SettlersAreBuiltForSitesNearByOnly() {
		(City port, Tile overseas) = Port();
		Tile inland = gameData.map.tiles.First(t => t.continent == port.location.continent && IsOpenLand(t) && t.IsAllowCities() && !t.NeighborsWater()
			&& t.neighbors.Values.All(IsOpenLand) && t.DistanceTo(port.location) is > 8 and < 12);
		City town = Found(us, inland);
		Assert.True(IsNear(overseas));
		// Its first ship would take the port too long.
		Assert.False(Voyages.Reaches(us, port, [overseas]));
		Spawn("Galleon", port.location);
		Assert.True(Voyages.Reaches(us, port, [overseas]));
		Assert.False(Voyages.Reaches(us, town, [overseas]));

		AdvancedTuning.Override("TripTurns=2");
		Assert.False(IsNear(overseas));
		Assert.False(Voyages.Reaches(us, port, [overseas]));
		Assert.True(IsNear(gameData.map.tiles.First(t => t.continent == inland.continent && t.IsLand() && t.DistanceTo(inland) == 1)));

		AdvancedTuning.Override("SailUntil=90");
		Assert.False(IsNear(overseas));

		AdvancedTuning.Override("TripTurns=0");
		Assert.True(IsNear(overseas));
		Assert.True(Voyages.Reaches(us, town, [overseas]));
	}

	// A harbor counts for more where it joins us to a civ overseas that has iron
	// to spare, once that one has a harbor too.
	[Fact]
	public void AHarborReachesTheIronOverseas() {
		(City port, Tile overseas) = Port();
		City theirs = Found(stranger, overseas);
		// It lost all it had when the map was cleared.
		stranger.defeated = false;
		us.EnsureRelationshipExists(stranger);
		stranger.EnsureRelationshipExists(us);
		Resource iron = gameData.Resources.First(r => r.Key == "Iron");
		foreach (Tile t in gameData.map.tiles) {
			t.Resource = Resource.NONE;
			stranger.tileKnowledge.AddTilesToKnown(t);
		}
		theirs.location.Resource = iron;
		Tile second = theirs.location.neighbors.Values.First(IsOpenLand);
		second.Resource = iron;
		second.overlays.Add(gameData.terrainImprovements.First(i => i.key == Tile.TileOverlays.ROAD));
		foreach (Player p in new[] { us, stranger }) {
			p.knownTechs.UnionWith(gameData.techs.Where(t => t.id == iron.Prerequisite || t.HasFlag(SaveTech.Flag.EnablesTradeOverSea) || t.HasFlag(SaveTech.Flag.EnablesTradeOverOcean)).Select(t => t.id));
		}
		gameData.UpdateTileOwners();
		gameData.InvalidateCachedTradeNetwork();
		Building harbor = gameData.Buildings.First(b => b.allowsWaterTrade);
		float More() {
			float Worth(int routes) {
				AdvancedTuning.Override("TradeRoutes=" + routes);
				Empire empire = Empire.Refresh(us);
				return new BuildPlanner.Plan(empire).WorthOf(empire[port], harbor);
			}
			return Worth(1) - Worth(0);
		}
		Assert.Equal([iron], Broker.WouldSend(gameData, us, stranger));
		Assert.Equal(0, More());

		theirs.AddBuilding(harbor);
		gameData.InvalidateCachedTradeNetwork();
		Assert.Contains(port.location.neighbors.Values, gameData.GetTradeNetwork().WaterTo(us, stranger).Contains);
		Assert.True(More() > 50, $"{More()} more");
		Assert.False(gameData.GetTradeNetwork().CapitalsConnected(us, stranger));

		port.AddBuilding(harbor);
		gameData.InvalidateCachedTradeNetwork();
		Assert.True(gameData.GetTradeNetwork().CapitalsConnected(us, stranger));
	}

	// A settler that gets nowhere in time becomes citizens of a town again.
	[Theory]
	[InlineData("", SettlerAIData.SettlerGoal.BUILD_CITY)]
	[InlineData("TripTurns=1", SettlerAIData.SettlerGoal.JOIN_CITY)]
	[InlineData("TripTurns=0", SettlerAIData.SettlerGoal.BUILD_CITY)]
	public void ASettlerWithNothingNearJoinsATown(string tuning, SettlerAIData.SettlerGoal goal) {
		(City port, _) = Port();
		MapUnit settler = Spawn("Settler", port.location);
		AdvancedTuning.Override(tuning);
		Assert.Equal(goal, SettlerAI.MakeAiData(settler, us).goal);
	}

	// A ship with a settler for a site overseas, and a town of others that has
	// just been founded there.
	private async Task<(MapUnit ship, SettlerAIData voyage, Tile gone)> AtSeaAsTheSiteIsTaken() {
		(City port, Tile overseas) = Port();
		(MapUnit ship, MapUnit settler, MapUnit escort) = (Spawn("Galleon", port.location), Spawn("Settler", port.location), Spawn("Spearman", port.location));
		SettlerAIData voyage = new() { goal = SettlerAIData.SettlerGoal.BUILD_CITY, destination = overseas, landing = overseas, port = port, ferry = ship, escort = escort };
		settler.currentAI = new SettlerAI(voyage);
		ship.currentAI = new FerryAI(new FerryAIData { settler = settler });
		for (int turn = 0; turn < 4 && !ship.location.IsWater(); ++turn) {
			await ship.currentAI.PlayTurn(us, ship);
			ship.movementPoints.reset(ship.MaxMovementPoints());
		}
		Assert.True(settler.IsLoaded(), "aboard");
		Assert.True(ship.location.IsWater(), "at sea");
		Found(stranger, overseas);
		return (ship, voyage, overseas);
	}

	// It makes for another site close by.
	[Fact]
	public async Task AShipTurnsAsideWhenItsSiteIsTaken() {
		(MapUnit ship, SettlerAIData voyage, Tile gone) = await AtSeaAsTheSiteIsTaken();
		await ship.currentAI.PlayTurn(us, ship);
		Assert.NotEqual(gone, voyage.destination);
		Assert.True(SettlerLocationAI.IsStillValidSite(voyage.destination, us));
		Assert.Equal(voyage.destination.continent, voyage.landing.continent);
		Assert.Equal(ship, voyage.ferry);
	}

	// With none close by it goes home, where the settler gets off.
	[Fact]
	public async Task AShipGoesHomeWhenThereIsNoOtherSiteNear() {
		(MapUnit ship, SettlerAIData voyage, _) = await AtSeaAsTheSiteIsTaken();
		AdvancedTuning.Override("DetourTurns=0");
		for (int turn = 0; turn < 8 && ship.PassengerCount() > 0; ++turn) {
			await ship.currentAI.PlayTurn(us, ship);
			ship.movementPoints.reset(ship.MaxMovementPoints());
		}
		Assert.Null(voyage.ferry);
		Assert.Equal(0, ship.PassengerCount());
		Assert.Equal(us, ship.location.cityAtTile?.owner);
	}

	// Under a government that pays for its units ships with nothing to do are let
	// go, all but one.
	[Theory]
	[InlineData("Republic", "", 1)]
	[InlineData("Republic", "SpareShips=-1", 3)]
	[InlineData("Despotism", "", 3)]
	public async Task IdleShipsAreLetGoWhileUnitsArePaidFor(string government, string tuning, int left) {
		(City port, _) = Port();
		us.government = gameData.governments.First(g => g.name == government);
		int allowed = us.TotalUnitsAllowedUnitsAndSupportCost().Item2;
		for (int i = 0; i < 3; ++i) {
			Spawn("Galleon", port.location);
		}
		for (int i = 0; government == "Republic" && i < allowed; ++i) {
			Spawn("Spearman", port.location);
		}
		AdvancedTuning.Override(tuning);
		await Voyages.LetShipsGo(us);
		Assert.Equal(left, us.units.Count(u => u.unitType.name == "Galleon"));
	}
}
