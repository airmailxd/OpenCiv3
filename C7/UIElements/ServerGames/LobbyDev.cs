using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Godot;
using Serilog;

// A developer option for trying a server game's lobby end to end with two
// games on one machine, each started by --server=<url> --server-games with
// its own session (see ServerHandoff), after "--":
//   --lobby-dev=host       opens New Server Game at once, with one Open slot;
//                          with --lobby-dev-launch, launches once every
//                          Open slot is taken and its player has chosen
//   --lobby-dev=guest      joins the first lobby listed under Open Games,
//                          and chooses --lobby-dev-civ=<name>
//   --lobby-dev-shots=<dir> pictures there: open-games.png, lobby-host.png,
//                          lobby-guest.png, game-<role>.png and
//                          menu-<role>.png (the notice after a lobby closed)
//   --lobby-dev-quit       quits after the game's or the menu's picture
// What happens is written to the log as "LobbyDev: ...".
public static class LobbyDev {
	private static readonly ILogger log = Log.ForContext(typeof(LobbyDev));

	public static readonly string Role;
	public static readonly string Civ;
	public static readonly bool Launch;
	public static readonly string Shots;
	public static readonly bool QuitAfter;
	private static readonly HashSet<string> taken = [];
	private static bool started;

	static LobbyDev() {
		foreach (string arg in OS.GetCmdlineUserArgs()) {
			if (arg.StartsWith("--lobby-dev=")) {
				Role = arg["--lobby-dev=".Length..];
			} else if (arg.StartsWith("--lobby-dev-civ=")) {
				Civ = arg["--lobby-dev-civ=".Length..];
			} else if (arg == "--lobby-dev-launch") {
				Launch = true;
			} else if (arg.StartsWith("--lobby-dev-shots=")) {
				Shots = arg["--lobby-dev-shots=".Length..];
			} else if (arg == "--lobby-dev-quit") {
				QuitAfter = true;
			}
		}
	}

	public static bool IsHost => Role == "host";
	public static bool IsGuest => Role == "guest";

	// True the first time the Server Games screen asks.
	public static bool TakeStart() {
		if (Role == null || started) {
			return false;
		}
		started = true;
		return true;
	}

	public static void Note(string text) {
		if (Role != null) {
			log.Information("LobbyDev ({Role}): {Text}", Role, text);
		}
	}

	// Saves a picture of the window as <name>.png in the pictures' folder,
	// once, after the delay; then quits, if asked to and quit is true.
	public static void Shot(string name, double delay = 1.5, bool quit = false) {
		if (Role == null || !taken.Add(name) || Engine.GetMainLoop() is not SceneTree tree) {
			return;
		}
		_ = TakeShot(tree, name, delay, quit && QuitAfter);
	}

	private static async Task TakeShot(SceneTree tree, string name, double delay, bool quit) {
		await tree.ToSignal(tree.CreateTimer(delay), SceneTreeTimer.SignalName.Timeout);
		if (Shots != null) {
			await tree.ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
			try {
				Directory.CreateDirectory(Shots);
				string path = Path.Combine(Shots, name + ".png");
				Error saved = tree.Root.GetTexture().GetImage().SavePng(path);
				Note($"picture {path}: {saved}");
			} catch (Exception e) {
				Note($"no picture {name}: {e.Message}");
			}
		}
		if (quit) {
			Note("quitting");
			tree.Quit();
		}
	}
}
