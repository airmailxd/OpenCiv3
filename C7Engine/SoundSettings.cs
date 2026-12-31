using System;
using System.IO;
using IniParser.Exceptions;
using IniParser.Model;
using Serilog;

namespace C7Engine {
	// The player's sound settings: the volumes, and which sounds are on. They
	// are kept in the player's own folder rather than in C7.ini, which is
	// beside the game: each version unpacked into a folder of its own starts
	// with a new C7.ini, and the player had to set their sounds again.
	//
	// Only what the player has set is kept, so whatever they haven't touched
	// follows the game's defaults.
	public static class SoundSettings {
		private const string FileName = "sound.ini";
		private const string Section = "audio";

		// Every volume starts here, until the player moves it.
		public const int DefaultVolume = 30;

		// The default before that, which the game then wrote into C7.ini as if
		// it had been chosen.
		private const int OldDefaultVolume = 100;

		private static string folder;
		private static IniData kept;

		// Where they're kept; tests use a folder of their own.
		public static string Folder {
			get => folder ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OpenCiv");
			set {
				folder = value;
				kept = null;
			}
		}

		private static string FilePath => Path.Combine(Folder, FileName);

		// A volume, from 0 to 100.
		public static int GetVolume(string key) {
			if (Kept(key) is string own) {
				return ParseVolume(own) ?? DefaultVolume;
			}
			// One set in C7.ini, before they were kept here. The game wrote its
			// defaults there too, so those aren't taken for the player's.
			if (ParseVolume(C7Settings.GetSettingsValueOrDefault(Section, key, null)) is int old and not OldDefaultVolume and not DefaultVolume) {
				SetVolume(key, old);
				return old;
			}
			return DefaultVolume;
		}

		public static void SetVolume(string key, int volume) => Keep(key, Math.Clamp(volume, 0, 100).ToString());

		// Whether a kind of sound is on. inSettings is its section in C7.ini,
		// where it was kept before, only ever when the player had set it.
		public static bool IsOn(string key, string inSettings, bool byDefault) {
			string own = Kept(key);
			if (own == null) {
				own = C7Settings.GetSettingsValueOrDefault(inSettings, key, null);
				if (own is "true" or "false") {
					Keep(key, own);
				}
			}
			return own switch {
				"true" => true,
				"false" => false,
				_ => byDefault,
			};
		}

		public static void SetOn(string key, bool on) => Keep(key, on ? "true" : "false");

		private static int? ParseVolume(string text) => int.TryParse(text, out int volume) ? Math.Clamp(volume, 0, 100) : null;

		private static string Kept(string key) {
			kept ??= Read();
			return kept[Section]?[key];
		}

		private static void Keep(string key, string value) {
			// Read again, so another copy of the game that's running keeps what
			// was set in it.
			kept = File.Exists(FilePath) ? Read() : kept ?? new IniData();
			kept[Section][key] = value;
			try {
				Directory.CreateDirectory(Folder);
				Util.GetFileIniDataParser().WriteFile(FilePath, kept);
			} catch (Exception e) when (e is IOException or UnauthorizedAccessException or ParsingException) {
				// It holds until the game is closed.
				Log.ForContext(typeof(SoundSettings)).Warning(e, "Could not save the sound settings to {Path}", FilePath);
			}
		}

		private static IniData Read() {
			try {
				if (File.Exists(FilePath)) {
					return Util.GetFileIniDataParser().ReadFile(FilePath);
				}
			} catch (Exception e) when (e is IOException or UnauthorizedAccessException or ParsingException) {
				Log.ForContext(typeof(SoundSettings)).Warning(e, "Could not read the sound settings in {Path}; using defaults", FilePath);
			}
			return new IniData();
		}
	}
}
