using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace C7GameServer.Feedback;

// The clients' side of feedback and crash reports (FeedbackProtocol): what
// both the demo (C7) and Astral Dominion's client do, kept here so the two
// work alike. The full game's client keeps an unchanged copy in
// client/Protocol (tools/sync-protocol.mjs), so this file too uses nothing
// beyond the base library.
//
// A folder of the game's own (ReportFolder) holds:
//   settings.json   the install's random id, whether crash reports are on,
//                   whether the notice about them was shown, the server
//   running-<id>.json  one for each run, written as the game starts, removed
//                   as it closes; found at a later start with its process
//                   gone, it means that run crashed. Two copies of the game
//                   running at once each have their own. (running.json is
//                   an older game's, the one marker every copy shared; it's
//                   still read, and reported once.)
//   queue/*.json    reports waiting to be sent, tried again at each start
//
// CrashGuard puts it together: at start, a run that never closed becomes a
// report (a native crash, with the Windows Application Error event when one
// is found, or else an unclean exit), with the end of that run's log; an
// exception nothing caught becomes one as it happens; and Godot's own
// "ERROR: System.XException" lines (exceptions it caught in a callback, the
// game going on) are read from its log as they're written.

// The player's choices, and the install's id.
public sealed record ReportSettings {
	public string InstallId { get; init; }
	// Whether crash reports are sent (the player may turn them off).
	public bool CrashReports { get; init; } = true;
	// Whether the one-time notice about them was shown. Crash reports wait
	// until it has been.
	public bool NoticeShown { get; init; }
	// The server to send to, if the player chose one; null for the client's.
	public string Server { get; init; }
	// The file is there but couldn't be read just now (another program has
	// it), and nothing was read before: these are stand-ins, never saved,
	// with crash reports neither made, sent nor dropped meanwhile, so that a
	// player who turned them off never has them turned back on.
	[System.Text.Json.Serialization.JsonIgnore]
	public bool Unread { get; init; }
}

// A run of the game, as its marker (running-<id>.json) keeps it while it's
// going.
public sealed record RunMarker {
	public int ProcessId { get; init; }
	public DateTimeOffset Started { get; init; }
	// When the OS started the process (UTC), which is before Started, the
	// moment the game got to CrashGuard; null if it couldn't be read, or an
	// older game wrote the marker.
	public DateTimeOffset? ProcessStarted { get; init; }
	public string Version { get; init; }
	public string Application { get; init; }
	// A log the run writes to, and how long it was when the run began.
	public string LogPath { get; init; }
	public long LogStart { get; init; }
	// The file of that log LogStart is of: the newest, should the log have
	// rolled over to log_001.txt and so on (CrashGuard.NewestLog); null if
	// it's LogPath itself, or an older game wrote the marker.
	public string LogFile { get; init; }
	// Whether the run's end was reported already, as an exception nothing
	// caught: then the next start doesn't report it again.
	public bool Reported { get; init; }
}

// A report waiting to be sent: feedback or a crash.
public sealed record QueuedReport {
	public string Id { get; init; }
	public DateTimeOffset Queued { get; init; }
	public int Tries { get; init; }
	public FeedbackReport Feedback { get; init; }
	public CrashReport Crash { get; init; }
}

public sealed class ReportFolder {
	public const int MaxQueued = 20;
	private const string SettingsFile = "settings.json";
	// An older game's marker, which every copy of it running shared.
	private const string MarkerFile = "running.json";
	// running.json and running-<id>.json alike.
	private const string Markers = "running*.json";
	private const string QueueFolder = "queue";

	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
	private readonly object gate = new();

	public string Path { get; }

	public ReportFolder(string path) {
		Path = path;
	}

	private string File(string name) => System.IO.Path.Combine(Path, name);
	private string Queue => System.IO.Path.Combine(Path, QueueFolder);

	// The settings as last read or saved, for when the file can't be read.
	private ReportSettings known;
	// This run's marker's name, once Begin has written it.
	private string own;
	// The markers of runs that never closed, which BeginRun was told not to
	// take (the settings couldn't be read): TakeLeft takes them later.
	private List<string> left = [];

	// The settings, made with a new install id the first time.
	public ReportSettings Settings() {
		lock (gate) {
			ReportSettings settings = Read<ReportSettings>(File(SettingsFile), out bool busy);
			if (busy) {
				// There, but not to be read just now (another program has it):
				// what was last read stands. The defaults are never written
				// over it, nor used, which would turn crash reports back on
				// for a player who turned them off; with nothing read yet,
				// they're off until the file can be read (Unread).
				return known ?? new ReportSettings { InstallId = FeedbackProtocol.NewInstallId(), CrashReports = false, Unread = true };
			}
			settings ??= new ReportSettings();
			if (!FeedbackProtocol.IsId(settings.InstallId)) {
				settings = settings with { InstallId = FeedbackProtocol.NewInstallId() };
				Write(File(SettingsFile), settings);
			}
			return known = settings;
		}
	}

	public void Save(ReportSettings settings) {
		lock (gate) {
			settings = settings with { Unread = false };
			known = settings;
			Write(File(SettingsFile), settings);
		}
	}

	// Marks this run as going, and gives back the newest run that never
	// closed, or null (BeginRun gives back all of them).
	public RunMarker Begin(RunMarker run) => BeginRun(run).LastOrDefault();

	// Marks this run as going, in a marker of its own (each copy of the game
	// running has one), and gives back the earlier runs that never closed,
	// oldest first: the markers whose process is gone (it crashed, or was
	// killed). Each is taken out of the folder, so that it's given back once,
	// even to two copies starting together. A marker whose process is still
	// there (another copy, playing alongside) is left alone, as is one that
	// can't be read just now. stillRunning says which processes are there;
	// by default, ProcessStillRunning. With claim false, the ended runs'
	// markers are left where they are, for TakeLeft or a later start, and
	// none is given back.
	public List<RunMarker> BeginRun(RunMarker run, Func<RunMarker, bool> stillRunning = null, bool claim = true) {
		stillRunning ??= ProcessStillRunning;
		lock (gate) {
			List<RunMarker> ended = [];
			string[] markers;
			try {
				markers = Directory.Exists(Path) ? Directory.GetFiles(Path, Markers) : [];
			} catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
				markers = [];
			}
			left = [];
			foreach (string path in markers) {
				if (Ended(path, stillRunning) is not RunMarker last) {
					continue;
				}
				if (!claim) {
					left.Add(path);
				} else if (Claim(path)) {
					ended.Add(last);
				}
			}
			// Written after the look, so this run's own is never among them.
			own = "running-" + Guid.NewGuid().ToString("N") + ".json";
			Write(File(own), run);
			return ended.OrderBy(r => r.Started).ToList();
		}
	}

	// Takes the markers BeginRun left (claim false), and gives back their
	// runs, oldest first: each once, as BeginRun would have. One another
	// copy took meanwhile is not given back.
	public List<RunMarker> TakeLeft(Func<RunMarker, bool> stillRunning = null) {
		stillRunning ??= ProcessStillRunning;
		lock (gate) {
			List<RunMarker> ended = [];
			foreach (string path in left) {
				if (Ended(path, stillRunning) is RunMarker last && Claim(path)) {
					ended.Add(last);
				}
			}
			left = [];
			return ended.OrderBy(r => r.Started).ToList();
		}
	}

	// The run a marker is of, if it never closed; null if its process is
	// still there, or the marker is gone or can't be read just now.
	private static RunMarker Ended(string path, Func<RunMarker, bool> stillRunning) {
		RunMarker last = Read<RunMarker>(path, out bool busy);
		if (busy) {
			return null;
		}
		if (last == null) {
			// Gone: taken meanwhile, by another copy starting. Else left
			// half-written: still a run that never closed.
			return System.IO.File.Exists(path) ? new RunMarker() : null;
		}
		return stillRunning(last) ? null : last;
	}

	// Whether the run's process is still there: one with its id, started
	// when it was. Windows gives an ended process's id to the next, so the
	// id alone doesn't say. A marker that names no process (an older game's,
	// or half-written) has none still there.
	public static bool ProcessStillRunning(RunMarker run) {
		if (run.ProcessId <= 0) {
			return false;
		}
		try {
			using System.Diagnostics.Process process = System.Diagnostics.Process.GetProcessById(run.ProcessId);
			if (process.HasExited) {
				return false;
			}
			DateTimeOffset started = new(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
			if (run.ProcessStarted is DateTimeOffset noted) {
				return (started - noted).Duration() < TimeSpan.FromSeconds(1);
			}
			// Its start not noted (an older game's marker): a process started
			// after the run wrote its marker is another, given the same id.
			return run.Started != default && started <= run.Started + TimeSpan.FromSeconds(1);
		} catch (ArgumentException) {
			// No process with that id.
			return false;
		} catch (Exception e) when (e is InvalidOperationException or NotSupportedException or ExternalException or UnauthorizedAccessException) {
			// One this player can't look at isn't a copy of the game they ran.
			return false;
		}
	}

	// Takes a marker out of the folder; false if another copy of the game,
	// starting just now, took it first (a move happens once).
	private static bool Claim(string path) {
		string taken = path + "." + Guid.NewGuid().ToString("N") + ".taken";
		try {
			System.IO.File.Move(path, taken);
		} catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
			return false;
		}
		Delete(taken);
		return true;
	}

	// This run's crash is reported already.
	public void MarkReported() {
		lock (gate) {
			if (own != null && Read<RunMarker>(File(own)) is RunMarker run) {
				Write(File(own), run with { Reported = true });
			}
		}
	}

	// The run closed as it should.
	public void End() {
		lock (gate) {
			if (own != null) {
				// Not deleted: the next start takes it for a crash; nothing worse.
				Delete(File(own));
			}
		}
	}

	// Adds a report to the queue; past MaxQueued, the oldest go. A queue
	// that can't be written (Write makes its folder, and gives up quietly)
	// loses the report, and nothing more.
	public void Add(QueuedReport report) {
		lock (gate) {
			Write(System.IO.Path.Combine(Queue, report.Id + ".json"), report);
			List<QueuedReport> all = Pending();
			foreach (QueuedReport old in all.Take(Math.Max(0, all.Count - MaxQueued))) {
				Remove(old.Id);
			}
		}
	}

	// What's waiting, oldest first. Files that aren't reports are dropped; a
	// file or a folder that can't be read just now is left for the next look.
	public List<QueuedReport> Pending() {
		lock (gate) {
			List<QueuedReport> all = [];
			string[] files;
			try {
				if (!Directory.Exists(Queue)) {
					return all;
				}
				files = Directory.GetFiles(Queue, "*.json");
			} catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
				return all;
			}
			foreach (string path in files) {
				QueuedReport report = Read<QueuedReport>(path, out bool busy);
				if (busy) {
					// Still there for the next look: only what can't ever be
					// read is dropped.
					continue;
				}
				if (report == null || !FeedbackProtocol.IsId(report.Id) || (report.Feedback == null) == (report.Crash == null)) {
					Delete(path);
				} else {
					all.Add(report);
				}
			}
			return all.OrderBy(r => r.Queued).ThenBy(r => r.Id, StringComparer.Ordinal).ToList();
		}
	}

	// Takes every crash report out of the queue: the player turned them off.
	// Feedback, which they sent themselves, stays.
	public void DropCrashReports() {
		foreach (QueuedReport report in Pending()) {
			if (report.Crash != null) {
				Remove(report.Id);
			}
		}
	}

	// Whether the report is still in the queue.
	public bool Holds(string id) {
		if (!FeedbackProtocol.IsId(id)) {
			return false;
		}
		lock (gate) {
			return System.IO.File.Exists(System.IO.Path.Combine(Queue, id + ".json"));
		}
	}

	public void Remove(string id) {
		if (!FeedbackProtocol.IsId(id)) {
			return;
		}
		lock (gate) {
			Delete(System.IO.Path.Combine(Queue, id + ".json"));
		}
	}

	public void Update(QueuedReport report) {
		lock (gate) {
			if (System.IO.File.Exists(System.IO.Path.Combine(Queue, report.Id + ".json"))) {
				Write(System.IO.Path.Combine(Queue, report.Id + ".json"), report);
			}
		}
	}

	private static void Delete(string path) {
		try {
			System.IO.File.Delete(path);
		} catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
			// Tried again next time.
		}
	}

	private static T Read<T>(string path) where T : class => Read<T>(path, out _);

	// What the file holds, or null: it isn't there, isn't what it should be,
	// or (busy) is there but can't be read just now, locked by another
	// program or not allowed. Read without asking first whether it's there,
	// which says no for a file that can't be looked at, too.
	private static T Read<T>(string path, out bool busy) where T : class {
		busy = false;
		try {
			return JsonSerializer.Deserialize<T>(System.IO.File.ReadAllText(path), Json);
		} catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) {
			return null;
		} catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
			busy = true;
			return null;
		} catch (Exception e) when (e is JsonException or NotSupportedException) {
			return null;
		}
	}

	// Written whole or not at all: to a file beside it, then moved over it.
	private void Write<T>(string path, T value) {
		try {
			Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
			string temporary = path + ".tmp";
			System.IO.File.WriteAllText(temporary, JsonSerializer.Serialize(value, Json));
			System.IO.File.Move(temporary, path, overwrite: true);
		} catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
			// A report not kept is a report lost; the game goes on.
		}
	}
}

public enum SendResult {
	// The server took it.
	Sent,
	// The server refused it for good (asked wrongly, too big): not tried again.
	Refused,
	// Not now (too many, the server's fault): tried again later, MaxTries
	// times at most.
	Failed,
	// The server wasn't reached at all (offline, or no answer in time):
	// tried again later, and not counted as a try, so what was written
	// offline waits for as long as it takes.
	Unreachable,
}

// Sends reports to the game server.
public sealed class ReportSender {
	// A report tried this often is given up on.
	public const int MaxTries = 5;

	// Text outside ASCII as it is, not escaped, so a report fits the server's limit.
	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
	private readonly HttpClient http;

	public Uri Server { get; }

	// Whether reports may go to the server: over https, or over plain http
	// only to this computer (a server run beside the game, as in a test).
	// Anywhere else, plain http would show them to everything on the way.
	public static bool Allowed(Uri server) =>
		server is { IsAbsoluteUri: true } && (server.Scheme == Uri.UriSchemeHttps || (server.Scheme == Uri.UriSchemeHttp && server.IsLoopback));

	public ReportSender(Uri server, HttpMessageHandler handler = null) {
		Server = server;
		http = handler == null ? new HttpClient() : new HttpClient(handler);
		http.Timeout = TimeSpan.FromSeconds(15);
	}

	public async Task<SendResult> Send(QueuedReport report, CancellationToken cancel = default) => (await SendWithError(report, cancel)).result;

	// Sent, refused, failed or not reached, with the server's sentence when
	// it gave one.
	public async Task<(SendResult result, string error)> SendWithError(QueuedReport report, CancellationToken cancel = default) {
		string path = report.Feedback != null ? FeedbackProtocol.FeedbackPath : FeedbackProtocol.CrashReportsPath;
		// Feedback goes with its id in the queue, as a crash report goes with
		// its own: the same feedback sent twice says so.
		object body = report.Feedback is FeedbackReport feedback ? feedback with { ReportId = feedback.ReportId ?? report.Id } : report.Crash;
		try {
			using StringContent content = new(JsonSerializer.Serialize(body, body.GetType(), Json), Encoding.UTF8, "application/json");
			using HttpResponseMessage answer = await http.PostAsync(new Uri(Server, path), content, cancel);
			if (answer.IsSuccessStatusCode) {
				return (SendResult.Sent, null);
			}
			string error = null;
			try {
				using JsonDocument d = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(cancel));
				if (d.RootElement.ValueKind == JsonValueKind.Object && d.RootElement.TryGetProperty("error", out JsonElement e) && e.ValueKind == JsonValueKind.String) {
					error = e.GetString();
				}
			} catch (JsonException) {
				// No sentence.
			}
			int status = (int)answer.StatusCode;
			return (status is 400 or 413 or 415 or 422 ? SendResult.Refused : SendResult.Failed, error);
		} catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException) {
			// No connection, or no answer in time.
			return (SendResult.Unreachable, null);
		} catch (InvalidOperationException) {
			return (SendResult.Failed, null);
		}
	}

	// Sends what's waiting, oldest first, and takes from the queue what was
	// sent, refused, or tried MaxTries times. Crash reports go only if
	// allowed; when they aren't (turned off), they're dropped. Stops at the
	// first that fails, to try again at the next start; a server that wasn't
	// reached is no try at all. Says how many went.
	// Reports skip says yes to are left as they are (being sent otherwise).
	// The list is taken at the start, so before each report goes, it's
	// looked for again (one taken out meanwhile isn't sent), and before each
	// crash report the settings are read again (the player may have turned
	// crash reports off since; their feedback goes all the same).
	public async Task<int> SendPending(ReportFolder folder, bool crashReportsAllowed, bool crashReportsOff, CancellationToken cancel = default,
			Func<QueuedReport, bool> skip = null) {
		int sent = 0;
		foreach (QueuedReport report in folder.Pending()) {
			if (skip != null && skip(report)) {
				continue;
			}
			if (report.Crash != null && crashReportsOff) {
				folder.Remove(report.Id);
				continue;
			}
			if (report.Crash != null && !crashReportsAllowed) {
				continue;
			}
			if (report.Crash != null && folder.Settings() is { CrashReports: false } or { Unread: true }) {
				continue;
			}
			if (!folder.Holds(report.Id)) {
				continue;
			}
			SendResult result = await Send(report, cancel);
			if (result == SendResult.Unreachable) {
				break;
			}
			if (result == SendResult.Failed) {
				if (report.Tries + 1 >= MaxTries) {
					folder.Remove(report.Id);
				} else {
					folder.Update(report with { Tries = report.Tries + 1 });
				}
				break;
			}
			folder.Remove(report.Id);
			if (result == SendResult.Sent) {
				sent++;
			}
		}
		return sent;
	}
}

// What Windows recorded of a crash: an Application Error event (ID 1000,
// a process killed by a fault), or the .NET Runtime's (ID 1026, a process
// it ended for an exception, with its stack), or both put together.
public sealed record CrashEvent {
	// WindowsCrashEvents.ApplicationErrorSource or DotNetSource.
	public string Source { get; init; }
	public string Application { get; init; }
	public string ApplicationVersion { get; init; }
	public string Module { get; init; }
	public string ModuleVersion { get; init; }
	// "0xc0000005"
	public string ExceptionCode { get; init; }
	// "0x00000000028b5e83"
	public string Offset { get; init; }
	public int? ProcessId { get; init; }
	// When the process started (UTC), as the Application Error event gives it.
	public DateTimeOffset? ProcessStarted { get; init; }
	public string ApplicationPath { get; init; }
	public string ReportId { get; init; }
	// The .NET Runtime's: the exception, its message and stack.
	public string ExceptionType { get; init; }
	public string Message { get; init; }
	public string StackTrace { get; init; }
	public DateTimeOffset Time { get; init; }
}

// Finds what Windows wrote in the Application log when the game crashed,
// read through Win32's event log API (advapi32's ReadEventLog, which
// System.Diagnostics.EventLog wraps; that package isn't part of the base
// library). Any user may read the Application log.
public static class WindowsCrashEvents {
	public const int ApplicationErrorId = 1000;
	public const string ApplicationErrorSource = "Application Error";
	public const int DotNetId = 1026;
	public const string DotNetSource = ".NET Runtime";

	// A process start Windows could have written: 2000 to 2200, as FILETIMEs.
	private static readonly long EarliestStart = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc).ToFileTimeUtc();
	private static readonly long LatestStart = new DateTime(2200, 1, 1, 0, 0, 0, DateTimeKind.Utc).ToFileTimeUtc();

	// The event's strings, as Windows gives them: the application, its
	// version and time stamp, the module, its version and time stamp, the
	// exception code, the offset, the process id (hex), its start (hex, a
	// FILETIME: 100 ns since 1601, UTC), the application's path, the
	// module's path, and the report id.
	public static CrashEvent FromStrings(IReadOnlyList<string> s, DateTimeOffset time) {
		string At(int i) => i < s.Count ? s[i]?.Trim() : null;
		static string Hex(string v) => string.IsNullOrEmpty(v) ? null : v.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? v.ToLowerInvariant() : "0x" + v.ToLowerInvariant();
		int? pid = null;
		if (Hex(At(8)) is string p && int.TryParse(p[2..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int id) && id > 0) {
			pid = id;
		}
		DateTimeOffset? started = null;
		if (Hex(At(9)) is string f && long.TryParse(f[2..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out long fileTime)
				&& fileTime >= EarliestStart && fileTime <= LatestStart) {
			started = new DateTimeOffset(DateTime.FromFileTimeUtc(fileTime), TimeSpan.Zero);
		}
		return new CrashEvent {
			Source = ApplicationErrorSource,
			Application = At(0),
			ApplicationVersion = At(1),
			Module = At(3),
			ModuleVersion = At(4),
			ExceptionCode = Hex(At(6)),
			Offset = Hex(At(7)),
			ProcessId = pid,
			ProcessStarted = started,
			ApplicationPath = At(10),
			ReportId = At(12),
			Time = time,
		};
	}

	// The .NET Runtime's event, one string: "Application: X.exe", the
	// versions, "Exception Info: System.XException: message", "Stack:" and
	// the frames.
	public static CrashEvent FromDotNet(string text, DateTimeOffset time) {
		string[] lines = (text ?? "").Replace("\r\n", "\n").Split('\n');
		string Line(string prefix) => lines.FirstOrDefault(l => l.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..].Trim();
		string info = Line("Exception Info:");
		string type = null, message = null;
		if (info != null) {
			int colon = info.IndexOf(": ", StringComparison.Ordinal);
			type = colon < 0 ? info : info[..colon];
			message = colon < 0 ? null : info[(colon + 2)..];
		}
		int stack = Array.FindIndex(lines, l => l.Trim() == "Stack:");
		return new CrashEvent {
			Source = DotNetSource,
			Application = Line("Application:"),
			ExceptionType = type,
			Message = message,
			// An access violation .NET ended the process for is a fault in
			// native code all the same.
			ExceptionCode = type == "System.AccessViolationException" ? CrashCodes.Format(0xC0000005) : null,
			StackTrace = stack < 0 ? null : string.Join("\n", lines.Skip(stack + 1).Select(l => l.TrimEnd()).Where(l => l.Length > 0)),
			Time = time,
		};
	}

	// What Windows recorded for application (like "AstralDominion.exe")
	// between from and to: its Application Error event (the one with the
	// process id, if given and found, else the latest) with the .NET
	// Runtime's stack, if it wrote one too. Null if there's neither, or this
	// isn't Windows.
	public static CrashEvent Find(string application, int? processId, DateTimeOffset from, DateTimeOffset to, int mostRecords = 20_000) {
		if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(application)) {
			return null;
		}
		List<CrashEvent> found = [];
		try {
			foreach ((DateTimeOffset time, string source, string[] strings) in Read(from, mostRecords)) {
				if (time > to + TimeSpan.FromMinutes(2)) {
					continue;
				}
				CrashEvent e = source == DotNetSource ? FromDotNet(strings.FirstOrDefault(), time) : FromStrings(strings, time);
				if (string.Equals(e.Application, application, StringComparison.OrdinalIgnoreCase)) {
					found.Add(e);
				}
			}
		} catch (Exception e) when (e is not OutOfMemoryException) {
			// The log can't be read here, or a record isn't as expected: no
			// event, and the run is still reported, as an unclean exit.
			return null;
		}
		List<CrashEvent> faults = found.Where(e => e.Source == ApplicationErrorSource).ToList();
		CrashEvent fault = faults.FirstOrDefault(e => processId != null && e.ProcessId == processId) ?? faults.OrderByDescending(e => e.Time).FirstOrDefault();
		CrashEvent dotNet = found.Where(e => e.Source == DotNetSource && (fault == null || (e.Time - fault.Time).Duration() < TimeSpan.FromMinutes(1)))
			.OrderByDescending(e => e.Time).FirstOrDefault();
		if (fault == null) {
			return dotNet;
		}
		return dotNet == null ? fault : fault with { ExceptionType = dotNet.ExceptionType, Message = dotNet.Message, StackTrace = dotNet.StackTrace };
	}

	private const uint SequentialRead = 0x1;
	private const uint BackwardsRead = 0x8;
	private const int InsufficientBuffer = 122;

	[DllImport("advapi32.dll", EntryPoint = "OpenEventLogW", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern IntPtr OpenEventLog(string server, string source);

	[DllImport("advapi32.dll", EntryPoint = "ReadEventLogW", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool ReadEventLog(IntPtr log, uint flags, uint offset, byte[] buffer, uint toRead, out uint read, out uint needed);

	[DllImport("advapi32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool CloseEventLog(IntPtr log);

	// The Application Error and .NET Runtime crash events since from, newest
	// first.
	private static IEnumerable<(DateTimeOffset, string, string[])> Read(DateTimeOffset from, int mostRecords) {
		IntPtr log = OpenEventLog(null, "Application");
		if (log == IntPtr.Zero) {
			yield break;
		}
		try {
			byte[] buffer = new byte[64 * 1024];
			int records = 0;
			while (records < mostRecords) {
				if (!ReadEventLog(log, SequentialRead | BackwardsRead, 0, buffer, (uint)buffer.Length, out uint read, out uint needed)) {
					if (Marshal.GetLastWin32Error() == InsufficientBuffer && needed > buffer.Length && needed < 16 * 1024 * 1024) {
						buffer = new byte[needed];
						continue;
					}
					yield break;
				}
				for (int at = 0; at + 56 <= read;) {
					int length = (int)BitConverter.ToUInt32(buffer, at);
					if (length < 56 || at + length > read) {
						yield break;
					}
					records++;
					DateTimeOffset time = DateTimeOffset.FromUnixTimeSeconds(BitConverter.ToUInt32(buffer, at + 12));
					if (time < from) {
						yield break;
					}
					int id = (int)(BitConverter.ToUInt32(buffer, at + 20) & 0xFFFF);
					string source = id is ApplicationErrorId or DotNetId ? Utf16(buffer, at + 56, at + length, out _) : null;
					if ((id == ApplicationErrorId && source == ApplicationErrorSource) || (id == DotNetId && source == DotNetSource)) {
						int count = BitConverter.ToUInt16(buffer, at + 26);
						int next = at + (int)BitConverter.ToUInt32(buffer, at + 36);
						string[] strings = new string[count];
						for (int i = 0; i < count && next < at + length; i++) {
							strings[i] = Utf16(buffer, next, at + length, out next);
						}
						yield return (time, source, strings);
					}
					at += length;
				}
			}
		} finally {
			CloseEventLog(log);
		}
	}

	// The null-ended UTF-16 string at start, and where the next begins.
	private static string Utf16(byte[] buffer, int start, int end, out int next) {
		int i = start;
		while (i + 1 < end && (buffer[i] != 0 || buffer[i + 1] != 0)) {
			i += 2;
		}
		next = i + 2;
		return Encoding.Unicode.GetString(buffer, start, Math.Max(0, i - start));
	}
}

// An exception Godot caught in a callback and printed to its log.
public sealed record LoggedException(string Type, string Message, string StackTrace) {
	// The type and the first frame: the same exception thrown again has it.
	public string Signature => Type + "|" + (StackTrace?.Split('\n').FirstOrDefault()?.Trim() ?? "");
}

// Godot's log (user://logs/godot.log): Godot copies the last run's to
// godot<date>.log as the next starts, keeping a few.
public static class GodotLog {
	private static readonly Regex ExceptionLine = new(@"^(?:USER )?ERROR: (?<type>(?:[A-Za-z_][\w`]*\.)+[A-Za-z_]\w*(?:Exception|Error))(?:: (?<message>.*))?$",
		RegexOptions.CultureInvariant);

	public static string Current(string logsFolder) => Path.Combine(logsFolder, "godot.log");

	// The last run's log: the newest copy beside godot.log, or null.
	public static string PreviousRun(string logsFolder) {
		try {
			return Directory.Exists(logsFolder)
				? new DirectoryInfo(logsFolder).GetFiles("godot*.log").Where(f => !f.Name.Equals("godot.log", StringComparison.OrdinalIgnoreCase))
					.OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name, StringComparer.Ordinal).FirstOrDefault()?.FullName
				: null;
		} catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
			return null;
		}
	}

	// The last max characters of a file still being written, between start
	// and end (its length, if end isn't given).
	public static string Tail(string path, int max, long start = 0, long end = -1) {
		try {
			if (path == null || !File.Exists(path)) {
				return null;
			}
			using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			long until = end < 0 ? stream.Length : Math.Min(end, stream.Length);
			long from = Math.Max(start, until - max * 2L);
			if (from >= until) {
				return "";
			}
			stream.Position = from;
			byte[] bytes = new byte[until - from];
			stream.ReadExactly(bytes);
			return FeedbackProtocol.Tail(Encoding.UTF8.GetString(bytes), max);
		} catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
			return null;
		}
	}

	// The exceptions printed in the text, each once, at most most.
	public static List<LoggedException> Exceptions(string text, int most = 3) {
		List<LoggedException> found = [];
		if (string.IsNullOrEmpty(text)) {
			return found;
		}
		string[] lines = text.Replace("\r\n", "\n").Split('\n');
		HashSet<string> seen = [];
		for (int i = 0; i < lines.Length && found.Count < most; i++) {
			Match m = ExceptionLine.Match(lines[i]);
			if (!m.Success) {
				continue;
			}
			StringBuilder stack = new();
			int j = i + 1;
			for (; j < lines.Length && lines[j].StartsWith("   at ", StringComparison.Ordinal); j++) {
				stack.Append(lines[j].Trim()).Append('\n');
			}
			if (stack.Length == 0) {
				// "ERROR: Something.Error" with no stack is Godot's own, not an exception.
				continue;
			}
			LoggedException e = new(m.Groups["type"].Value, m.Groups["message"].Value, stack.ToString().TrimEnd());
			if (seen.Add(e.Signature)) {
				found.Add(e);
			}
			i = j - 1;
		}
		return found;
	}
}

// What a client tells CrashGuard about itself.
public sealed record CrashGuardOptions {
	// One of FeedbackProtocol.Games.
	public string Game { get; init; }
	public string Version { get; init; }
	// The folder ReportFolder keeps its files in.
	public string Folder { get; init; }
	// Godot's logs folder (user://logs), whose godot.log the run writes.
	public string GodotLogs { get; init; }
	// Another log the run writes to, if any (the demo's own log.txt).
	public string OwnLog { get; init; }
	// Where reports are sent, or null not to send any (a development build
	// with no server set).
	public Func<Uri> Server { get; init; }
	// How often Godot's log is read for exceptions it caught.
	public TimeSpan LogCheck { get; init; } = TimeSpan.FromSeconds(5);
	// The most reports one run makes of exceptions Godot caught.
	public int MostCaught { get; init; } = 3;
	// Names to take out of reports (ReportScrubber.LocalNames by default).
	public IReadOnlyList<(string name, string with)> Names { get; init; }
	public Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;
	public HttpMessageHandler Handler { get; init; }
	// Whether a run's process is still there (ReportFolder.ProcessStillRunning
	// by default): one that is, is another copy of the game, not a crash.
	public Func<RunMarker, bool> StillRunning { get; init; }
}

// Watches a run of the game for crashes, and sends what's queued.
public sealed class CrashGuard : IDisposable {
	private readonly CrashGuardOptions options;
	private readonly object gate = new();
	private readonly HashSet<string> caughtSeen = [];
	private Timer timer;
	private long logRead;
	private int caught;
	private readonly SemaphoreSlim sending = new(1, 1);
	// The ids of feedback SendFeedback is sending itself.
	private readonly HashSet<string> sendingHere = [];

	public ReportFolder Folder { get; }
	public string Application { get; }
	public string Platform { get; }
	// This process's id, and when the OS started it (UTC; null if it can't
	// be read).
	public int ProcessId { get; } = Environment.ProcessId;
	public DateTimeOffset? ProcessStarted { get; } = CurrentProcessStarted();
	// Set when Start left the runs that never closed in the folder (the
	// settings couldn't be read): when it was, and where this run's log began.
	private (DateTimeOffset now, string ownFile, long ownStart)? leftAtStart;

	// The last run, if it never closed; null after a clean one.
	public RunMarker LastRun { get; private set; }
	// Every earlier run that never closed, oldest first (another copy of the
	// game may have crashed too); empty after clean ones.
	public IReadOnlyList<RunMarker> LastRuns { get; private set; } = [];

	public CrashGuard(CrashGuardOptions options) {
		this.options = options;
		Folder = new ReportFolder(options.Folder);
		Application = Path.GetFileName(Environment.ProcessPath ?? "") is { Length: > 0 } exe ? exe : "unknown";
		Platform = CurrentPlatform();
	}

	private IReadOnlyList<(string, string)> Names => options.Names ?? ReportScrubber.LocalNames();

	public ReportSettings Settings => Folder.Settings();

	// When the OS started this process, in UTC, or null.
	public static DateTimeOffset? CurrentProcessStarted() {
		try {
			using System.Diagnostics.Process self = System.Diagnostics.Process.GetCurrentProcess();
			return new DateTimeOffset(self.StartTime.ToUniversalTime(), TimeSpan.Zero);
		} catch (Exception e) when (e is InvalidOperationException or NotSupportedException or ExternalException or UnauthorizedAccessException) {
			return null;
		}
	}

	// "Windows 10.0.26200, X64"
	public static string CurrentPlatform() {
		string os = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : OperatingSystem.IsLinux() ? "Linux" : "Other";
		return $"{os} {Environment.OSVersion.Version}, {RuntimeInformation.OSArchitecture}";
	}

	// At the start of a run: marks it as going; a last run that never closed
	// becomes a report in the queue (looked for in Windows' event log on
	// another thread, which the task given back finishes with).
	public Task Start() {
		DateTimeOffset now = options.Now();
		// The file this run's log goes on in: the newest, should it have
		// rolled over.
		string ownFile = options.OwnLog == null ? null : NewestLog(options.OwnLog);
		long ownStart = 0;
		try {
			ownStart = ownFile != null && File.Exists(ownFile) ? new FileInfo(ownFile).Length : 0;
		} catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
			// From the start, then.
		}
		// The settings first: while they can't be read, the runs that never
		// closed are left in the folder (this run's marker is still written),
		// neither reported nor dropped, for a send later in this run, once they
		// can be read, or for the next start.
		ReportSettings settings = Folder.Settings();
		List<RunMarker> ended = Folder.BeginRun(new RunMarker {
			ProcessId = ProcessId,
			Started = now,
			ProcessStarted = ProcessStarted,
			Version = options.Version,
			Application = Application,
			LogPath = options.OwnLog,
			LogStart = ownStart,
			LogFile = SameFile(ownFile, options.OwnLog) ? null : ownFile,
		}, options.StillRunning, claim: !settings.Unread);
		logRead = 0;
		if (settings.Unread) {
			lock (gate) {
				leftAtStart = (now, ownFile, ownStart);
			}
		}
		return ReportEnded(ended, settings, now, ownFile, ownStart);
	}

	// The runs that never closed, taken from the folder: each not reported
	// yet becomes a report in the queue, if crash reports are on.
	private Task ReportEnded(List<RunMarker> ended, ReportSettings settings, DateTimeOffset now, string ownFile, long ownStart) {
		LastRuns = ended;
		LastRun = ended.LastOrDefault();
		List<RunMarker> crashed = ended.Where(r => !r.Reported).ToList();
		if (crashed.Count == 0 || !settings.CrashReports) {
			return Task.CompletedTask;
		}
		// Read now, before this run's own lines follow the last run's. Godot's
		// copy of the last run's log goes with the newest; an older run's own
		// log ends where the next run's begins.
		List<(RunMarker run, string log)> logs = crashed.ConvertAll(r => {
			int at = ended.FindIndex(e => ReferenceEquals(e, r));
			return (r, at == ended.Count - 1 ? LastRunLog(r, true, ownFile, ownStart) : EarlierRunLog(r, ended[at + 1]));
		});
		return Task.Run(() => {
			foreach ((RunMarker run, string log) in logs) {
				try {
					QueueCrash(LastRunReport(run, FindEvent(run, now), log));
				} catch (Exception e) when (e is not OutOfMemoryException) {
					// Reporting never stops the game.
				}
			}
		});
	}

	private static bool SameFile(string a, string b) {
		try {
			return a != null && b != null && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
		} catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) {
			return false;
		}
	}

	// The file a log goes on in now: a rolling file log (Serilog's, as the
	// demo's log.txt is) writes log.txt until it's full, then log_001.txt,
	// log_002.txt and so on, and goes on at each start in the one with the
	// highest number, the full ones left as they were. The path itself if
	// there are none of those.
	public static string NewestLog(string path) {
		try {
			string folder = Path.GetDirectoryName(Path.GetFullPath(path));
			string stem = Path.GetFileNameWithoutExtension(path), extension = Path.GetExtension(path);
			if (string.IsNullOrEmpty(stem) || !Directory.Exists(folder)) {
				return path;
			}
			Regex rolled = new("^" + Regex.Escape(stem) + @"_(?<n>[0-9]{3,9})" + Regex.Escape(extension) + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
			string newest = path;
			int highest = 0;
			foreach (string file in Directory.GetFiles(folder, stem + "_*" + extension)) {
				Match m = rolled.Match(Path.GetFileName(file));
				if (m.Success && int.Parse(m.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture) is int n && n > highest) {
					(newest, highest) = (file, n);
				}
			}
			return newest;
		} catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
			return path;
		}
	}

	// Start, then send what's waiting.
	public async Task StartAndSend() {
		await Start();
		await SendPending();
	}

	// Windows' record of the last run's crash, if it made one.
	public CrashEvent FindEvent(RunMarker last, DateTimeOffset now) =>
		WindowsCrashEvents.Find(last.Application ?? Application, last.ProcessId == 0 ? null : last.ProcessId, EventsSince(last, now), now);

	// From when Windows' log is searched for the last run's crash: just
	// before that run's process started (as its marker noted, else when the
	// game got to CrashGuard). Nothing Windows recorded earlier is that
	// run's: an older crash's event would otherwise be taken for a run that
	// left none of its own (killed, or the power lost). A marker left
	// half-written says no time: the last day.
	public static DateTimeOffset EventsSince(RunMarker last, DateTimeOffset now) {
		if (last.Started == default) {
			return now - TimeSpan.FromDays(1);
		}
		DateTimeOffset began = last.ProcessStarted is DateTimeOffset process && process < last.Started ? process : last.Started;
		return began - TimeSpan.FromSeconds(2);
	}

	// The report for a run that never closed: a native crash if Windows
	// recorded one for it, else an unclean exit.
	public CrashReport LastRunReport(RunMarker last, CrashEvent found, string logTail) {
		List<LoggedException> printed = GodotLog.Exceptions(logTail, 1);
		(int? pid, DateTimeOffset? started) = CrashedProcess(last, found);
		CrashReport report = new() {
			ReportId = Guid.NewGuid().ToString("N"),
			Game = options.Game,
			Version = last.Version ?? options.Version,
			Platform = Platform,
			Application = last.Application ?? Application,
			LogTail = logTail,
			At = found?.Time ?? (last.Started == default ? null : last.Started),
			ProcessId = pid,
			ProcessStarted = started,
		};
		if (found != null) {
			bool fault = found.ExceptionCode != null;
			string said = found.Source == WindowsCrashEvents.DotNetSource
				? $"Windows: .NET Runtime event {WindowsCrashEvents.DotNetId}, the process ended for an exception nothing caught"
				: $"Windows: Application Error event {WindowsCrashEvents.ApplicationErrorId}"
					+ (found.StackTrace != null ? $", with .NET Runtime event {WindowsCrashEvents.DotNetId}" : "");
			return report with {
				Kind = fault ? FeedbackProtocol.NativeCrash : FeedbackProtocol.ManagedException,
				ExceptionCode = found.ExceptionCode,
				ExceptionMeaning = CrashCodes.Meaning(found.ExceptionCode),
				Module = string.IsNullOrEmpty(found.Module) ? null : found.Module + (string.IsNullOrEmpty(found.ModuleVersion) ? "" : " " + found.ModuleVersion),
				Offset = found.Offset,
				ExceptionType = found.ExceptionType,
				Message = found.Message,
				StackTrace = found.StackTrace,
				Note = said
					+ (string.IsNullOrEmpty(found.ReportId) ? "" : $", Windows report {found.ReportId}")
					+ (string.IsNullOrEmpty(found.ApplicationPath) ? "" : $", {found.ApplicationPath}") + ".",
			};
		}
		return report with {
			Kind = FeedbackProtocol.UncleanExit,
			ExceptionType = printed.FirstOrDefault()?.Type,
			Message = printed.FirstOrDefault()?.Message,
			Note = "The last run didn't close, and Windows recorded no crash for it: it was killed, the computer stopped, "
				+ "or it crashed where nothing could see.",
		};
	}

	// Which process crashed: the one Windows' Application Error event names
	// (its id and start), else the last run's, as its marker noted them. A
	// .NET Runtime event alone names none.
	private static (int? pid, DateTimeOffset? started) CrashedProcess(RunMarker last, CrashEvent found) {
		int? marked = last.ProcessId > 0 ? last.ProcessId : null;
		if (found?.ProcessId is int pid) {
			return (pid, found.ProcessStarted ?? (pid == marked ? last.ProcessStarted : null));
		}
		return (marked, marked == null ? null : last.ProcessStarted);
	}

	// The end of the last run's logs: Godot's (with its crash handler's
	// backtrace, when it wrote one; godot is false for a run older than the
	// last) and the run's own, up to where this run's begins (ownStart in
	// ownFile).
	private string LastRunLog(RunMarker last, bool godot, string ownFile, long ownStart) {
		StringBuilder text = new();
		int half = FeedbackProtocol.MaxLogTail / 2;
		if (godot && options.GodotLogs != null && GodotLog.Tail(GodotLog.PreviousRun(options.GodotLogs), half) is { Length: > 0 } godotTail) {
			text.Append("--- godot.log ---\n").Append(godotTail.TrimEnd()).Append('\n');
		}
		if (last.LogPath != null) {
			// Rolled over to another file since the run began: all of that
			// one is from then on.
			string file = NewestLog(last.LogPath);
			long start = SameFile(file, last.LogFile ?? last.LogPath) ? last.LogStart : 0;
			if (GodotLog.Tail(file, half, start, SameFile(file, ownFile) ? ownStart : -1) is { Length: > 0 } own) {
				text.Append("--- ").Append(Path.GetFileName(file)).Append(" ---\n").Append(own.TrimEnd()).Append('\n');
			}
		}
		return text.Length == 0 ? null : FeedbackProtocol.Tail(text.ToString(), FeedbackProtocol.MaxLogTail);
	}

	// Said in place of the log of a run older than the last that never closed,
	// when where its lines end isn't known.
	public const string LogNotAttached = "(This run's log isn't attached: a later run wrote to it, and where this run's lines end isn't known.)";

	// The end of the own log of a run older than the last that never closed:
	// from its own file, up to where the next run began in that same file.
	// Godot's copy of a log, and a file the log rolled over to since, are the
	// later runs'; if the next run wrote to another file (or one that began
	// over), this run's log isn't attached, rather than another run's.
	private static string EarlierRunLog(RunMarker run, RunMarker next) {
		if (run.LogPath == null) {
			return null;
		}
		string file = run.LogFile ?? run.LogPath;
		if (next.LogPath == null || !SameFile(file, next.LogFile ?? next.LogPath) || next.LogStart < run.LogStart) {
			return LogNotAttached;
		}
		return GodotLog.Tail(file, FeedbackProtocol.MaxLogTail / 2, run.LogStart, next.LogStart) is { Length: > 0 } own
			? FeedbackProtocol.Tail("--- " + Path.GetFileName(file) + " ---\n" + own.TrimEnd() + "\n", FeedbackProtocol.MaxLogTail)
			: null;
	}

	// The end of this run's logs, as they are now.
	private string LiveLog() {
		StringBuilder text = new();
		int half = FeedbackProtocol.MaxLogTail / 2;
		if (options.GodotLogs != null && GodotLog.Tail(GodotLog.Current(options.GodotLogs), half) is { Length: > 0 } godot) {
			text.Append("--- godot.log ---\n").Append(godot.TrimEnd()).Append('\n');
		}
		string file = options.OwnLog == null ? null : NewestLog(options.OwnLog);
		if (file != null && GodotLog.Tail(file, half) is { Length: > 0 } own) {
			text.Append("--- ").Append(Path.GetFileName(file)).Append(" ---\n").Append(own.TrimEnd()).Append('\n');
		}
		return text.Length == 0 ? null : FeedbackProtocol.Tail(text.ToString(), FeedbackProtocol.MaxLogTail);
	}

	// Hooks the exceptions nothing catches, and starts reading Godot's log
	// for the ones it caught.
	public void Watch() {
		AppDomain.CurrentDomain.UnhandledException += (_, e) => Managed(e.ExceptionObject as Exception, e.IsTerminating);
		if (options.GodotLogs != null) {
			timer = new Timer(_ => {
				try {
					CheckLog();
				} catch (Exception e) when (e is not OutOfMemoryException) {
					// On a timer's thread an exception would end the game:
					// reporting never stops it.
				}
			}, null, options.LogCheck, options.LogCheck);
		}
	}

	// An exception nothing caught: queued at once (the process may be
	// ending), and sent now if the game goes on.
	public void Managed(Exception e, bool terminating, string note = null) {
		try {
			if (e == null || !Folder.Settings().CrashReports) {
				return;
			}
			QueueCrash(new CrashReport {
				ReportId = Guid.NewGuid().ToString("N"),
				Game = options.Game,
				Version = options.Version,
				Platform = Platform,
				Application = Application,
				Kind = FeedbackProtocol.ManagedException,
				ExceptionType = e.GetType().FullName,
				Message = e.Message,
				StackTrace = e.ToString(),
				LogTail = LiveLog(),
				Note = note ?? (terminating ? "Nothing caught it; the game closed." : "Nothing caught it; the game went on."),
				At = options.Now(),
				ProcessId = ProcessId,
				ProcessStarted = ProcessStarted,
			});
			if (terminating) {
				Folder.MarkReported();
			} else {
				_ = SendPending();
			}
		} catch (Exception) {
			// Reporting never stops the game; nor, as the game ends for the
			// exception, the handlers after this one (the log's last lines).
		}
	}

	// Reads what Godot's log gained since last time; each new exception it
	// caught becomes a report, up to MostCaught a run, sent at once unless
	// send is false.
	public void CheckLog(bool send = true) {
		string path = options.GodotLogs == null ? null : GodotLog.Current(options.GodotLogs);
		List<LoggedException> found;
		lock (gate) {
			if (path == null || caught >= options.MostCaught || !Folder.Settings().CrashReports) {
				return;
			}
			try {
				if (!File.Exists(path)) {
					return;
				}
				using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
				if (stream.Length < logRead) {
					logRead = 0;
				}
				if (stream.Length == logRead) {
					return;
				}
				stream.Position = logRead;
				using StreamReader reader = new(stream, Encoding.UTF8);
				string text = reader.ReadToEnd();
				// Only whole lines; the rest next time.
				int end = text.LastIndexOf('\n');
				if (end < 0) {
					return;
				}
				text = text[..(end + 1)];
				logRead += Encoding.UTF8.GetByteCount(text);
				found = GodotLog.Exceptions(text, options.MostCaught).Where(x => caughtSeen.Add(x.Signature)).Take(options.MostCaught - caught).ToList();
				caught += found.Count;
			} catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
				return;
			}
		}
		foreach (LoggedException x in found) {
			QueueCrash(new CrashReport {
				ReportId = Guid.NewGuid().ToString("N"),
				Game = options.Game,
				Version = options.Version,
				Platform = Platform,
				Application = Application,
				Kind = FeedbackProtocol.ManagedException,
				ExceptionType = x.Type,
				Message = x.Message,
				StackTrace = x.StackTrace,
				LogTail = LiveLog(),
				Note = "Caught by Godot in a callback; the game went on.",
				At = options.Now(),
				ProcessId = ProcessId,
				ProcessStarted = ProcessStarted,
			});
		}
		if (send && found.Count > 0) {
			_ = SendPending();
		}
	}

	// The run is closing as it should.
	public void Exit() {
		timer?.Dispose();
		timer = null;
		// What Godot caught since the last look is queued, for the next start.
		// Not sent now: the process is about to end.
		try {
			CheckLog(send: false);
		} catch (Exception) {
			// Closing: a log that can't be read is no reason to stop.
		}
		Folder.End();
	}

	public void Dispose() => timer?.Dispose();

	// Scrubs a crash report, cuts it to the protocol's sizes, and queues it.
	public void QueueCrash(CrashReport report) {
		CrashReport r = ReportScrubber.Scrub(report, Names) with { InstallId = Folder.Settings().InstallId };
		r = Fit(r);
		Folder.Add(new QueuedReport { Id = r.ReportId, Queued = options.Now(), Crash = r });
	}

	// The player pressed Send: queued, and sent at once. Sent, refused (with
	// the server's sentence), or failed or not reached (it waits in the queue
	// for the next start).
	public async Task<(SendResult result, string error)> SendFeedback(string category, string text, string replyTo, string title = null) {
		FeedbackReport feedback = new() {
			Category = category,
			Title = string.IsNullOrWhiteSpace(title) ? null : FeedbackProtocol.Cut(title.Trim(), FeedbackProtocol.MaxTitle),
			Text = FeedbackProtocol.Cut(text?.Trim(), FeedbackProtocol.MaxText),
			ReplyTo = string.IsNullOrWhiteSpace(replyTo) ? null : FeedbackProtocol.Cut(replyTo.Trim(), FeedbackProtocol.MaxEmail),
			Game = options.Game,
			Version = FeedbackProtocol.Cut(options.Version, FeedbackProtocol.MaxShort),
			Platform = FeedbackProtocol.Cut(Platform, FeedbackProtocol.MaxShort),
			InstallId = Folder.Settings().InstallId,
		};
		string id = Guid.NewGuid().ToString("N");
		QueuedReport queued = new() { Id = id, Queued = options.Now(), Feedback = feedback with { ReportId = id } };
		// Sent here, so a send of what's waiting, begun before this has the
		// lock, leaves it: it would send it a second time.
		lock (sendingHere) {
			sendingHere.Add(id);
		}
		SendResult result;
		string error;
		try {
			Folder.Add(queued);
			Uri server = AllowedServer();
			if (server == null) {
				return (SendResult.Failed, null);
			}
			// One send at a time.
			await sending.WaitAsync();
			try {
				(result, error) = await Task.Run(() => new ReportSender(server, options.Handler).SendWithError(queued));
				if (result is SendResult.Sent or SendResult.Refused) {
					Folder.Remove(queued.Id);
				} else if (result == SendResult.Failed) {
					// That was its first try.
					Folder.Update(queued with { Tries = 1 });
				}
			} catch (Exception e) when (e is not OutOfMemoryException) {
				// It waits in the queue; whoever asked is still answered.
				return (SendResult.Failed, null);
			} finally {
				sending.Release();
			}
		} finally {
			lock (sendingHere) {
				sendingHere.Remove(id);
			}
		}
		if (result is SendResult.Sent or SendResult.Refused) {
			_ = SendPending();
		}
		return (result, error);
	}

	// The server to send to, if reports may go there (ReportSender.Allowed),
	// else null: not sent, and kept in the queue.
	private Uri AllowedServer() => options.Server?.Invoke() is Uri server && ReportSender.Allowed(server) ? server : null;

	// Sends what's waiting, in the background; one send at a time, the next
	// waiting for the one before. Settings that can't be read just now
	// neither send crash reports nor drop them.
	public async Task<int> SendPending() {
		await sending.WaitAsync();
		try {
			ReportSettings settings = Folder.Settings();
			if (!settings.Unread && TakeLeftAtStart() is { } left) {
				// The runs Start left, the settings unread then, are dealt with
				// now they can be read.
				await ReportEnded(Folder.TakeLeft(options.StillRunning), settings, left.now, left.ownFile, left.ownStart);
			}
			Uri server = AllowedServer();
			if (server == null) {
				return 0;
			}
			ReportSender sender = new(server, options.Handler);
			return await Task.Run(() => sender.SendPending(Folder, settings.CrashReports && settings.NoticeShown && !settings.Unread,
				!settings.CrashReports && !settings.Unread, skip: r => {
					lock (sendingHere) {
						return sendingHere.Contains(r.Id);
					}
				}));
		} catch (Exception e) when (e is not OutOfMemoryException) {
			return 0;
		} finally {
			sending.Release();
		}
	}

	// What Start noted when it left the runs that never closed, once: null
	// if it didn't, or that was dealt with already.
	private (DateTimeOffset now, string ownFile, long ownStart)? TakeLeftAtStart() {
		lock (gate) {
			(DateTimeOffset, string, long)? noted = leftAtStart;
			leftAtStart = null;
			return noted;
		}
	}

	// Every field cut to what the server takes.
	public static CrashReport Fit(CrashReport r) => r with {
		Version = FeedbackProtocol.Cut(r.Version, FeedbackProtocol.MaxShort),
		Platform = FeedbackProtocol.Cut(r.Platform, FeedbackProtocol.MaxShort),
		Application = FeedbackProtocol.Cut(r.Application, FeedbackProtocol.MaxShort),
		ExceptionCode = FeedbackProtocol.Cut(r.ExceptionCode, FeedbackProtocol.MaxShort),
		ExceptionMeaning = FeedbackProtocol.Cut(r.ExceptionMeaning, FeedbackProtocol.MaxShort),
		Module = FeedbackProtocol.Cut(r.Module, FeedbackProtocol.MaxPath),
		Offset = FeedbackProtocol.Cut(r.Offset, FeedbackProtocol.MaxShort),
		ExceptionType = FeedbackProtocol.Cut(r.ExceptionType, FeedbackProtocol.MaxPath),
		Message = FeedbackProtocol.Cut(r.Message, FeedbackProtocol.MaxMessage),
		StackTrace = FeedbackProtocol.Cut(r.StackTrace, FeedbackProtocol.MaxStackTrace),
		LogTail = FeedbackProtocol.Tail(r.LogTail, FeedbackProtocol.MaxLogTail),
		Note = FeedbackProtocol.Cut(r.Note, FeedbackProtocol.MaxMessage),
	};
}
