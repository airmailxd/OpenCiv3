using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using C7Engine;
using C7GameData;
using C7GameData.Save;
using QueryCiv3;

namespace AiLadder;

// A game somebody played in Civ3, read from any save of it, to be played again
// from the first turn (--like). Civ3MapGenerator makes Civ3's own maps, so the
// save's seed and settings give the same map tile for tile, and the same civs
// begin at the same starts, on the same level and with the same rules. The save
// is only read.
public sealed class Civ3Game {
	private readonly SavData sav;
	// The civs with their starts: the person's first, the others in the order
	// they play in.
	private readonly List<(string name, int x, int y)> civs = new();

	public int Seed => sav.Wrld.WorldSeed;
	public string Level => sav.Bic.Diff[sav.Game.DifficultyID].Name;
	public string Landform => ((WorldCharacteristics.Landform)sav.Wrld.ActualLandform).ToString();
	// The turn it was saved on.
	public int Turn => sav.Game.TurnNumber;
	// The tiles whose land, water, relief or rivers aren't the save's: none, if
	// this is the map it was played on.
	public int TilesThatDiffer { get; private set; }

	public Civ3Game(string save, string biq) {
		if (!File.Exists(biq)) {
			throw new FileNotFoundException("Civ3's rules are needed to read a save of its (--biq conquests.biq)", biq);
		}
		sav = new SavData(QueryCiv3.Util.ReadFile(save), QueryCiv3.Util.ReadFile(biq));
		int half = sav.Wrld.Width / 2;
		for (int i = 1; i <= sav.Wrld.NumberOfCivs && i < sav.Lead.Length; ++i) {
			int race = sav.Lead[i].RaceID, start = sav.Wrld.StartLocation(i);
			if (race < 0 || race >= sav.Bic.Race.Length || start < 0) {
				throw new InvalidDataException($"The save has no civ or no start for its player {i}");
			}
			(string, int, int) civ = (sav.Bic.Race[race].Name, 2 * (start % half) + (start / half & 1), start / half);
			civs.Insert(sav.Game.HumanPlayers[i] ? 0 : civs.Count, civ);
		}
		if (Enumerable.Range(1, civs.Count).Count(i => sav.Game.HumanPlayers[i]) != 1) {
			throw new InvalidDataException("The save isn't of a game one person played");
		}
	}

	// Sets the rules' save up as that game, for a person's civ and its rivals.
	public void SetUp(SaveGame save, Difficulty level) {
		WorldCharacteristics world = World(save);
		// (Not left to GameSetup, which goes on to another seed where a map has
		// no room for all the civs as far apart as they should be.)
		save.Map = new SaveMap(MapGenerator.GenerateMap(world, out _));
		save.Seed = Seed;
		TilesThatDiffer = CountDifferent(save.Map);

		var g = sav.Game;
		VictoryConditions victories = VictoryConditions.NewGameDefaults();
		victories.AllowDominationVictory = g.DominationVictory;
		victories.AllowSpaceRaceVictory = g.SpaceRaceVictory;
		victories.AllowDiplomaticVictory = g.DiplomaticVictory;
		victories.AllowConquestVictory = g.ConquestVictory;
		victories.AllowCulturalVictory = g.CulturalVictory;
		victories.UseTurnLimit = true;
		GameSetup.replayStarts = civs.Select(c => (c.x, c.y)).ToList();
		new GameSetup {
			playerCivilization = save.Civilizations.Find(c => c.name == civs[0].name) ?? throw new InvalidDataException($"The rules have no {civs[0].name}"),
			difficulty = level,
			worldCharacteristics = world,
			opponents = civs.Skip(1).Select(c => new SelectedOpponent { Name = c.name, isRandom = false, drawRandomAnyway = true }).ToList(),
			victoryConditions = victories,
			acceleratedProduction = g.AcceleratedProduction,
			allowCultureFlips = g.AllowCulturalConversions,
			scientificLeaders = g.AllowScientificLeaders,
		}.Populate(save);
	}

	private WorldCharacteristics World(SaveGame rules) {
		var w = sav.Wrld;
		WorldSize size = rules.WorldSizes.Find(s => s.width == w.Width && s.height == w.Height)?.Clone()
			?? throw new InvalidDataException($"The rules have no world of {w.Width} x {w.Height}");
		size.numberOfCivs = w.NumberOfCivs;
		size.distanceBetweenCivs = w.CivDistance;
		return new(rules) {
			landform = (WorldCharacteristics.Landform)w.ActualLandform,
			oceanCoverage = w.ActualOceanCoverage switch {
				0 => WorldCharacteristics.OceanCoverage.Percent_80,
				1 => WorldCharacteristics.OceanCoverage.Percent_70,
				_ => WorldCharacteristics.OceanCoverage.Percent_60,
			},
			climate = (WorldCharacteristics.Climate)w.ActualClimate,
			temperature = (WorldCharacteristics.Temperature)w.ActualTemperature,
			age = (WorldCharacteristics.Age)w.ActualAge,
			barbarianActivity = (BarbarianActivity)w.ActualBarbarians,
			worldSize = size,
			mapSeed = w.WorldSeed,
			coastalStartsNeeded = Enumerable.Range(1, w.NumberOfCivs).Count(i => sav.Bic.Race[sav.Lead[i].RaceID].Seafaring),
		};
	}

	// What of a map stays as it is however long a game lasts: forests are
	// felled, huts opened, and resources come and go.
	private int CountDifferent(SaveMap map) {
		int half = sav.Wrld.Width / 2;
		Dictionary<(int, int), SaveTile> ours = map.tiles.ToDictionary(t => (t.X, t.Y));
		int different = 0;
		for (int i = 0; i < sav.Tile.Length; ++i) {
			SaveTile tile = ours[(2 * (i % half) + (i / half & 1), i / half)];
			int terrain = sav.Tile[i].OverlayTerrain;
			string kept = terrain switch {
				Civ3MapGenerator.Coast => "coast",
				Civ3MapGenerator.Coast + 1 => "sea",
				Civ3MapGenerator.Coast + 2 => "ocean",
				Civ3MapGenerator.Hills => "hills",
				Civ3MapGenerator.Mountains => "mountains",
				Civ3MapGenerator.Volcano => "volcano",
				_ => null,
			};
			string our = tile.overlayTerrain is "coast" or "sea" or "ocean" or "hills" or "mountains" or "volcano" ? tile.overlayTerrain : null;
			if (kept != our || sav.Tile[i].RiverInfo != 0 != tile.features.Exists(f => f.StartsWith("river"))) {
				++different;
			}
		}
		return different;
	}
}
