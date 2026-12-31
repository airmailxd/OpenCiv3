using System;
using System.Collections.Generic;
using System.Linq;
using C7GameData;
using Xunit;
using Rgb = C7GameData.ReplayMapRenderer.Rgb;

namespace EngineTests.GameData;

// The replay's picture of the world (see ReplayMapRenderer).
public class ReplayMapRendererTest {
	private const int Wide = 20, Tall = 16, Width = 400, Height = 150;
	private static readonly Rgb[] Civs = [new(230, 20, 20), new(20, 20, 230)];

	// Land from column 6 to 13, water around it.
	private static GameMap World(bool wraps = true) {
		GameMap map = new() { numTilesWide = Wide, numTilesTall = Tall, wrapHorizontally = wraps };
		TerrainType water = new() { Key = "ocean" }, grass = new() { Key = "grassland" };
		for (int y = 0; y < Tall; ++y) {
			for (int x = y % 2; x < Wide; x += 2) {
				TerrainType terrain = x is >= 6 and <= 13 ? grass : water;
				map.tiles.Add(new Tile(ID.None("tile")) { XCoordinate = x, YCoordinate = y, baseTerrainType = terrain, overlayTerrainType = terrain });
			}
		}
		return map;
	}

	private static int[] NoOwners() => Enumerable.Repeat(-1, Wide * Tall).ToArray();

	private static Rgb At(ReplayMapRenderer map, byte[] pixels, int x, int y) {
		(float across, float down) = map.PlaceOf(x, y);
		int at = (Math.Min((int)(down * Height), Height - 1) * Width + (int)(across * Width) % Width) * 4;
		return new Rgb(pixels[at], pixels[at + 1], pixels[at + 2]);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void TheTileAtATilesPlaceIsTheTile(bool wraps) {
		GameMap world = World(wraps);
		ReplayMapRenderer map = new(world);
		foreach (Tile tile in world.tiles) {
			(float across, float down) = map.PlaceOf(tile.XCoordinate, tile.YCoordinate);
			Assert.Equal((tile.XCoordinate, tile.YCoordinate), map.TileAt(across, down));
		}
	}

	[Fact]
	public void LandIsDrawnAsLandAndWaterAsWater() {
		ReplayMapRenderer map = new(World());
		byte[] pixels = map.Draw(Width, Height, NoOwners(), Civs);
		Assert.Equal(Width * Height * 4, pixels.Length);
		Rgb land = At(map, pixels, 10, 8), water = At(map, pixels, 2, 8);
		Assert.True(land.G > land.B, $"{land}");
		Assert.True(water.B > water.R, $"{water}");
	}

	[Fact]
	public void ACivsTilesAreInItsColorAndNothingElseChanges() {
		ReplayMapRenderer map = new(World());
		byte[] before = map.Draw(Width, Height, NoOwners(), Civs);
		int[] owners = NoOwners();
		owners[8 * Wide + 8] = 0;
		owners[8 * Wide + 12] = 1;
		byte[] after = map.Draw(Width, Height, owners, Civs);

		Rgb first = At(map, after, 8, 8), second = At(map, after, 12, 8);
		Assert.True(first.R > first.G + 40 && first.R > first.B + 40, $"{first}");
		Assert.True(second.B > second.R + 40 && second.B > second.G + 20, $"{second}");
		Assert.Equal(At(map, before, 2, 2), At(map, after, 2, 2));
		Assert.Equal(At(map, before, 10, 12), At(map, after, 10, 12));
	}

	[Fact]
	public void LandAcrossTheWorldsSeamIsDrawnAtBothEnds() {
		ReplayMapRenderer map = new(World());
		byte[] before = map.Draw(Width, Height, NoOwners(), Civs);
		int[] owners = NoOwners();
		owners[7 * Wide + 19] = 0;
		byte[] after = map.Draw(Width, Height, owners, Civs);
		int row = (int)(map.PlaceOf(19, 7).down * Height) * Width * 4;
		Assert.NotEqual(before[row], after[row]);
		Assert.NotEqual(before[row + (Width - 1) * 4], after[row + (Width - 1) * 4]);
	}

	[Fact]
	public void PlayingOnTurnByTurnIsTheSameAsGoingStraightToATurn() {
		GameHistory history = new();
		history.Record(1, ReplayEventType.TerritoryChanged, "a", 2, 2);
		history.Record(1, ReplayEventType.CityFounded, "a", 2, 2, "Rome");
		history.Record(3, ReplayEventType.CityFounded, "b", 6, 6, "Paris");
		history.Record(4, ReplayEventType.TerritoryChanged, "b", 2, 2, previous: "a");
		history.Record(4, ReplayEventType.CityCaptured, "b", 2, 2, "Rome");
		ReplayPlayback playback = new(history, 5);

		ReplayPlayback.State state = new();
		List<int> played = [];
		for (int turn = playback.firstTurn; turn <= playback.lastTurn; ++turn) {
			played.Add(playback.Advance(state, turn).Count);
			ReplayPlayback.State straight = playback.StateAt(turn);
			Assert.Equal(straight.owners, state.owners);
			Assert.Equal(straight.cities, state.cities);
			Assert.Equal(straight.listed, state.listed);
		}
		Assert.Equal([2, 0, 1, 2, 0], played);
	}
}
