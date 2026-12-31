using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using C7GameServer;
using C7GameServer.Feedback;
using Godot;

// Crash reports for this game (the engine's CrashReports):
// started first thing by LogManager, before the log, so the last run's log
// is read before this run adds to it, and set watching after it.
//
// Reported: a run that ended without closing (at the next start, with
// Windows' record of the crash and the end of its log), an exception nothing
// caught, one Godot caught, and an error in the engine that the game went on
// after. Nothing is sent until the notice about it was answered
// (CrashReportNotice), nor once it's turned off in the Preferences.
//
// Its files are in user://reports. Reports go to the game server
// (GameServerSettings.DefaultUrl), or the one in settings.json's "server",
// or --report-server=<url> for this run. A development build (run from the
// editor) sends nothing unless one of those two is set.
public static class GameReports {
	public const string ServerArgument = "--report-server=";
	// Another folder for the reports, as for a test run.
	public const string FolderArgument = "--reports-dir=";

	private static CrashGuard guard;
	private static bool development;
	private static bool watching;

	public static CrashGuard Guard => guard;

	// Begins this run: a last run that crashed is reported, and what's
	// waiting sent. Safe to call more than once. Watch, after the log is set
	// up, then hooks the exceptions nothing catches.
	public static void Start(string ownLog) {
		if (guard != null) {
			return;
		}
		try {
			development = !OS.HasFeature("template");
			guard = new CrashGuard(new CrashGuardOptions {
				Game = FeedbackProtocol.OpenCiv,
				Version = OpenCivVersion.Current + (development ? OpenCivVersion.DevelopmentSuffix : ""),
				Folder = Argument(FolderArgument) ?? ProjectSettings.GlobalizePath("user://reports"),
				GodotLogs = ProjectSettings.GlobalizePath("user://logs"),
				OwnLog = ownLog == null ? null : Path.GetFullPath(ownLog),
				Server = Server,
			});
			_ = guard.StartAndSend();
		} catch (Exception e) {
			GD.PushWarning($"Crash reports are off for this run: {e.Message}");
			guard = null;
		}
	}

	// Hooks the exceptions nothing catches, and reads Godot's log for the
	// ones it caught. Called once the log's own handler is hooked (see
	// LogManager): handlers run in the order they were added, so the log has
	// the exception written and flushed by the time its end is read for the
	// report.
	public static void Watch() {
		if (guard == null || watching) {
			return;
		}
		watching = true;
		try {
			guard.Watch();
			C7Engine.EngineStorage.UnhandledEngineException += EngineError;
		} catch (Exception e) {
			GD.PushWarning($"Crash reports can't watch this run: {e.Message}");
		}
	}

	// The most errors in the engine reported in one run, each once: one that
	// comes back every turn says nothing new.
	private const int MostEngineErrors = 5;
	private static readonly System.Collections.Generic.HashSet<string> engineErrors = [];

	// An error in the engine (a message or a turn that failed), which logs it
	// and goes on: to the player the game may look stuck.
	private static void EngineError(Exception e, string source) {
		string which = $"{e.GetType().FullName}|{e.StackTrace?.Split('\n')[0].Trim()}";
		lock (engineErrors) {
			if (engineErrors.Count >= MostEngineErrors || !engineErrors.Add(which)) {
				return;
			}
		}
		// Off the engine's thread: a report reads the log and writes a file.
		_ = Task.Run(() => guard?.Managed(e, false, $"An error in the engine, in {source}; the game went on."));
	}

	// The run is closing as it should.
	public static void Exit() => guard?.Exit();

	// Where reports go, or null not to send them now.
	public static Uri Server() {
		string given = Argument(ServerArgument);
		string url = !string.IsNullOrWhiteSpace(given) ? given : guard?.Settings.Server;
		if (string.IsNullOrWhiteSpace(url)) {
			url = development ? null : GameServerSettings.DefaultUrl;
		}
		// Over https, or plain http to this computer only.
		return url != null && Uri.TryCreate(GameServerSettings.Tidy(url) + "/", UriKind.Absolute, out Uri server)
			&& ReportSender.Allowed(server) ? server : null;
	}

	private static string Argument(string prefix) =>
		Array.Find(OS.GetCmdlineUserArgs(), a => a.StartsWith(prefix))?[prefix.Length..] is { Length: > 0 } value ? value : null;

	public static bool CrashReportsOn => guard?.Settings.CrashReports ?? false;

	public static void SetCrashReports(bool on) {
		if (guard != null) {
			guard.Folder.Save(guard.Settings with { CrashReports = on, NoticeShown = true });
			if (!on) {
				// What was waiting goes now, not at some later send: turned on
				// again in this run, nothing from before is sent after all.
				guard.Folder.DropCrashReports();
			}
		}
	}

	// Whether the one-time notice about crash reports is still to be shown.
	public static bool NeedsNotice => guard != null && !guard.Settings.NoticeShown;

	public static void NoticeShown() {
		if (guard != null) {
			guard.Folder.Save(guard.Settings with { NoticeShown = true });
			_ = guard.SendPending();
		}
	}

	// The --crash-test=<kind> developer option, in a development build only:
	// crashes on purpose, to check what's reported. native: a fault in native
	// code (an access violation); managed: an exception nothing catches, on a
	// thread of its own; caught: one Godot catches in a callback, the game
	// going on.
	public static void CrashTestIfAsked(Node node) {
		if (!development || Argument("--crash-test=") is not string kind) {
			return;
		}
		GD.Print($"Crash test: {kind}");
		switch (kind) {
			case "native":
				memset(new IntPtr(0x10), 0, new UIntPtr(64));
				break;
			case "managed":
				new Thread(() => throw new InvalidOperationException("Crash test: an exception nothing catches")).Start();
				break;
			case "caught":
				Callable.From(() => throw new InvalidOperationException("Crash test: an exception Godot catches")).CallDeferred();
				break;
		}
	}

	[DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl)]
	private static extern IntPtr memset(IntPtr destination, int value, UIntPtr count);
}
