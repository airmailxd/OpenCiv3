using System;
using System.IO;
using System.Linq;
using C7Engine;
using C7Engine.Network;
using C7GameData.Save;
using EngineTests.Utils;
using Xunit;

namespace EngineTests.GameData;

// Each game's own folder of autosaves (AutosaveFolders).
public class AutosaveFoldersTest : IClassFixture<SaveGameFixture> {
	private static readonly DateTime day = new(2026, 12, 29);
	private readonly SaveGameFixture fixture;

	public AutosaveFoldersTest(SaveGameFixture fixture) {
		this.fixture = fixture;
	}

	private C7GameData.GameData NewGame() {
		C7GameData.GameData game = fixture.saveGame.ToGameData(fixture.behaviors);
		game.autosaveFolder = null;
		return game;
	}

	// A game's folder with so many autosaves, the last so many hours after day.
	private static string AddGame(string auto, string name, int saves, int hours) {
		string folder = Path.Combine(auto, name);
		Directory.CreateDirectory(folder);
		for (int i = 0; i < saves; ++i) {
			string file = Path.Combine(folder, AutosaveFolders.FileName(i));
			File.WriteAllText(file, "");
			File.SetLastWriteTimeUtc(file, day.AddHours(hours).AddSeconds(i));
		}
		return folder;
	}

	[Fact]
	public void EachGameHasAFolderThatItsSavesRemember() {
		using TempDirectory output = new();
		string auto = output.File("Auto");
		C7GameData.GameData first = NewGame(), second = NewGame();

		string folder = AutosaveFolders.FolderFor(first, auto, day);
		Assert.EndsWith("2026-12-29", folder);
		Assert.True(Directory.Exists(folder));
		Assert.Equal(folder + " (2)", AutosaveFolders.FolderFor(second, auto, day));

		// The same game on a later day, and once saved and loaded.
		Assert.Equal(folder, AutosaveFolders.FolderFor(first, auto, day.AddDays(3)));
		SaveGame save = SaveGame.FromJSON(SaveGame.FromGameData(first).ToCompactJSON());
		Assert.Equal(folder, AutosaveFolders.FolderFor(save.ToGameData(fixture.behaviors), auto, day.AddDays(3)));

		LanProtocol.StripHostSecrets(save);
		Assert.Null(save.AutosaveFolder);
	}

	[Theory]
	[InlineData("../../elsewhere")]
	[InlineData("..")]
	[InlineData("C:\\elsewhere")]
	[InlineData("/elsewhere")]
	public void ASavesFolderNameStaysInTheAutoFolder(string name) {
		using TempDirectory output = new();
		string auto = output.File("Auto");
		C7GameData.GameData game = NewGame();
		game.autosaveFolder = name;
		Assert.Equal(Path.GetFullPath(auto), Path.GetDirectoryName(Path.GetFullPath(AutosaveFolders.FolderFor(game, auto, day))));
	}

	[Fact]
	public void TheLatestAutosavesAreKept() {
		using TempDirectory output = new();
		string folder = AddGame(output.File("Auto"), "Rome", AutosaveFolders.AutosavesKept + 5, 0);
		AutosaveFolders.DeleteOldAutosaves(folder);
		Assert.Equal(AutosaveFolders.AutosavesKept - 1, Directory.GetFiles(folder).Length);
		Assert.False(File.Exists(Path.Combine(folder, AutosaveFolders.FileName(5))));
		Assert.True(File.Exists(Path.Combine(folder, AutosaveFolders.FileName(6))));
	}

	[Fact]
	public void TheLatestGamesAreKeptAndStartingOverCostsNoLongGame() {
		using TempDirectory output = new();
		string auto = output.File("Auto");
		for (int i = 0; i < 12; ++i) {
			AddGame(auto, $"Long {i}", AutosaveFolders.ShortGame, i);
			AddGame(auto, $"Short {i}", 1, 100 + i);
		}
		// The oldest is the one being played, and the next holds a save of
		// the player's own.
		string own = Path.Combine(auto, "Long 1", "Mine.json");
		File.WriteAllText(own, "");
		string loose = Path.Combine(auto, AutosaveFolders.FileName(7));
		File.WriteAllText(loose, "");

		AutosaveFolders.DeleteOldGames(auto, Path.Combine(auto, "Long 0"));

		string[] left = Directory.GetDirectories(auto).Select(Path.GetFileName).ToArray();
		Assert.Equal(["Long 0", "Long 1", "Long 10", "Long 11", .. Enumerable.Range(3, 7).Select(i => $"Long {i}")],
			left.Where(name => name.StartsWith("Long")).Order(StringComparer.Ordinal));
		Assert.Equal(AutosaveFolders.GamesKept - 1, left.Count(name => name.StartsWith("Short")));
		Assert.DoesNotContain("Short 2", left);
		Assert.Equal([own], Directory.GetFiles(Path.Combine(auto, "Long 1")));
		Assert.True(File.Exists(loose));
	}
}
