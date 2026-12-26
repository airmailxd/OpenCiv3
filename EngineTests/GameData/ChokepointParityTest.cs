using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using C7Engine.AI;
using C7GameData;
using EngineTests.Utils;
using QueryCiv3;
using Xunit;

namespace EngineTests.GameData;

// Compares the chokepoints found by Civ3Chokepoints with those Civ3 marked
// itself, which its saves keep.
//
//   C7_CHOKEPOINTS=C:/Dev/civ3_map_corpus/std   Civ3 saves (required)
//   C7_CHOKEPOINTS_LIMIT=<n>      how many of them, spread out (default 40)
public class ChokepointParityTest : IClassFixture<SaveGameFixture> {
	private readonly SaveGameFixture fixture;

	public ChokepointParityTest(SaveGameFixture fixture) => this.fixture = fixture;

	[Fact]
	public void SameChokepointsAsCiv3() {
		string corpus = Environment.GetEnvironmentVariable("C7_CHOKEPOINTS");
		if (string.IsNullOrEmpty(corpus)) {
			return;
		}
		int limit = int.TryParse(Environment.GetEnvironmentVariable("C7_CHOKEPOINTS_LIMIT"), out int l) ? l : 40;
		string[] saves = Directory.GetFiles(corpus, "*.SAV").Order().ToArray();
		byte[] bic = QueryCiv3.Util.ReadFile(PathUtils.defaultBicPath);
		int marks = 0;
		List<string> differing = new();
		for (int i = 0; i < Math.Min(limit, saves.Length); ++i) {
			string path = saves[(int)((long)i * saves.Length / Math.Min(limit, saves.Length))];
			SavData sav = new(QueryCiv3.Util.ReadFile(path), bic);
			GameMap map = ImportCiv3.ImportSav(path, PathUtils.defaultBicPath, _ => PathUtils.defaultPediaIconsPath).ToGameData(fixture.behaviors).map;
			Assert.Equal(sav.Tile.Length, map.tiles.Count);
			for (int t = 0; t < map.tiles.Count; ++t) {
				bool theirs = sav.Tile[t].Chokepoint;
				marks += theirs ? 1 : 0;
				if (Civ3Chokepoints.Is(map, map.tiles[t]) != theirs) {
					differing.Add($"{Path.GetFileName(path)} {map.tiles[t]}: Civ3 {(theirs ? "marks" : "doesn't mark")} it");
				}
			}
		}
		Assert.True(differing.Count == 0, $"{marks} marks; {string.Join("\n", differing.Take(20))}");
		Assert.True(marks > 0, "no save has a chokepoint");
	}
}
