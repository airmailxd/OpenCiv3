using System.Linq;
using System.Threading.Tasks;
using C7Engine;
using C7GameData;
using EngineTests.Utils;
using Xunit;

namespace EngineTests.GameData;

// A worker job stays with its tile. One whose improvement can no longer go
// there when it finishes, as when a city was founded there meanwhile, comes to
// nothing, rather than throwing out of the turn loop and stopping the game.
public class WorkerJobOnChangedTileTest : IClassFixture<SaveGameFixture> {
	private readonly C7GameData.GameData gameData;

	public WorkerJobOnChangedTileTest(SaveGameFixture fixture) {
		gameData = fixture.saveGame.ToGameData(fixture.behaviors);
		EngineStorage.InitializeGameDataForTests(gameData);
	}

	[Fact]
	public void IrrigationFinishedOnACityTileIsDropped() {
		Terraform irrigate = gameData.Terraforms.First(t => t.Improvement?.key == "irrigation");
		Player player = gameData.players.First(p => !p.isBarbarians);
		Tile tile = gameData.map.tiles.First(t => t.IsLand() && t.cityAtTile == null && !t.overlays.HasBeenImproved());
		Assert.True(tile.overlays.CanAdd(tile, irrigate.Improvement));

		tile.cityAtTile = new City(tile, player, "Founded meanwhile", ID.None("city"));
		try {
			tile.FinishWorkerJob(irrigate);
			Assert.Null(tile.overlays.ImprovementAtLayer(irrigate.Improvement.layer));
		} finally {
			tile.cityAtTile = null;
		}
	}

	// A worker that leaves its tile gives up its job there. An AI's took it
	// along, and the turns it had worked on it, and so finished on another tile
	// what it had begun on this one.
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task AWorkerThatLeavesGivesUpItsJob(bool isHuman) {
		EngineStorage.animationsEnabled = false;
		static bool IsEmptyLand(Tile t) => t != Tile.NONE && t.IsLand() && t.unitsOnTile.Count == 0 && !t.HasCity() && !t.hasBarbarianCamp && !t.hasGoodyHut && !t.IsImpassable();
		Player player = gameData.players.First(p => !p.isBarbarians && p.isHuman == isHuman);
		Tile tile = gameData.map.tiles.First(t => IsEmptyLand(t) && t.neighbors.Values.All(IsEmptyLand));
		MapUnit worker = gameData.SpawnUnit(player, gameData.unitPrototypes.First(p => p.isWorker), tile);
		worker.WorkerJob = gameData.Terraforms.First(t => t.Improvement?.key == Tile.TileOverlays.ROAD);
		worker.WorkerProgressTowardsJob = 2;

		Assert.True(await worker.Move(tile.neighbors.Keys.First()));
		Assert.NotEqual(tile, worker.location);
		Assert.Null(worker.WorkerJob);
		Assert.Equal(0, worker.WorkerProgressTowardsJob);
	}
}
