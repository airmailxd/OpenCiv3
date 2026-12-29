using System;
using System.IO;
using System.Linq;
using C7Engine.PlayLog;
using C7GameData;
using Serilog;

namespace C7Engine;

// The autosaves of games on one computer (the Auto-Save preference). Each
// game has a folder of its own in the Auto folder of the saves, named after
// the civilization and the date, so one game's autosaves never replace
// another's. The game remembers the folder's name (GameData.autosaveFolder),
// so loading any of its saves goes on using it.
public static class AutosaveFolders {
	// The autosaves kept for each game, and the games whose autosaves are
	// kept, the latest first. Older ones are deleted.
	public const int AutosavesKept = 100;
	public const int GamesKept = 10;

	// Games with fewer autosaves than this are counted apart from the rest,
	// so starting over a few times, for a better map, doesn't cost a player
	// the autosaves of the games they've played on.
	public const int ShortGame = 10;

	private const string Prefix = "Autosave Turn ";
	private const string Pattern = Prefix + "*.json";

	private static readonly ILogger log = Log.ForContext(typeof(AutosaveFolders));

	public static string FileName(int turn) => $"{Prefix}{turn}.json";

	// The game's folder, named and made on its first autosave.
	public static string FolderFor(GameData gameData, string autoDirectory, DateTime now) {
		string folder;
		if (string.IsNullOrWhiteSpace(gameData.autosaveFolder)) {
			folder = PlayLogFolders.UniqueFolder(autoDirectory, PlayLogFolders.DefaultName(gameData, now));
			gameData.autosaveFolder = Path.GetFileName(folder);
		} else {
			// The name may come from someone else's save, so it's made fit
			// again: it can't lead out of the Auto folder.
			folder = Path.Combine(autoDirectory, PlayLogFolders.Sanitize(gameData.autosaveFolder));
		}
		Directory.CreateDirectory(folder);
		return folder;
	}

	// Leaves room in the game's folder for the autosave about to be written.
	public static void DeleteOldAutosaves(string folder) {
		foreach (FileInfo file in new DirectoryInfo(folder).GetFiles(Pattern)
				.OrderByDescending(file => file.LastWriteTimeUtc).Skip(AutosavesKept - 1)) {
			file.Delete();
		}
	}

	// Deletes the autosaves of the games last autosaved longest ago, leaving
	// the game being played and the latest others. Only autosaves go: a
	// folder the player has put anything else in stays, with that in it.
	public static void DeleteOldGames(string autoDirectory, string playing) {
		var old = new DirectoryInfo(autoDirectory).GetDirectories()
			.Where(folder => !string.Equals(folder.Name, Path.GetFileName(playing), StringComparison.OrdinalIgnoreCase))
			.Select(folder => (folder, saves: folder.GetFiles(Pattern)))
			.Where(game => game.saves.Length > 0)
			.GroupBy(game => game.saves.Length < ShortGame)
			.SelectMany(games => games.OrderByDescending(game => game.saves.Max(file => file.LastWriteTimeUtc)).Skip(GamesKept - 1))
			.ToList();
		foreach ((DirectoryInfo folder, FileInfo[] saves) in old) {
			try {
				foreach (FileInfo file in saves) {
					file.Delete();
				}
				if (!folder.EnumerateFileSystemInfos().Any()) {
					folder.Delete();
				}
			} catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
				// One that can't be deleted mustn't stop the game's autosave.
				log.Warning(e, "Couldn't delete the old autosaves in {Folder}", folder.FullName);
			}
		}
	}
}
