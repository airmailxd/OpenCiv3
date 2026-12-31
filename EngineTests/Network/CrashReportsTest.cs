using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using C7GameServer.Feedback;
using EngineTests.Utils;
using Xunit;

namespace EngineTests.Network;

// The clients' side of crash reports and feedback (FeedbackProtocol and
// CrashReports): scrubbing, the run marker, the queue and its retries,
// Windows' crash events and Godot's log. Every name and address is made up.
public class CrashReportsTest {
	private static readonly (string, string)[] Names = [("jdoe", ReportScrubber.User), ("DESKTOP-TEST1", ReportScrubber.Computer)];

	// The Windows event from Roma's crash (the project owner, 2026-12-08), its user
	// name made up.
	private const string RomaEvent = """
		Source: Application Error   Event ID: 1000   Level: Error
		Faulting application name: Roma.exe, version: 0.2.0.0, time stamp: 0x67c4f6be
		Faulting module name: Roma.exe, version: 0.2.0.0
		Exception code: 0xc0000005
		Fault offset: 0x00000000028b5e83
		Faulting application path: C:\Users\jdoe\AppData\Local\AirGames\games\roma\0.2.0\Roma.exe
		Report Id: 1fc00f11-52b6-4a81-8da1-f087eca49736
		""";

	[Fact]
	public void TheRomaEventIsScrubbedOfItsUserAndKeepsEverythingElse() {
		string scrubbed = ReportScrubber.Scrub(RomaEvent, Names);
		Assert.Equal(RomaEvent.Replace(@"C:\Users\jdoe\", @"C:\Users\<user>\"), scrubbed);
		Assert.Contains("version: 0.2.0.0", scrubbed);
		Assert.DoesNotContain("jdoe", scrubbed);
	}

	[Fact]
	public void PathsNamesSidsAddressesAndEmailsAreTakenOut() {
		string log = "22:25:32.528 [ERR] Save: C:/Users/JDoe/AppData/Roaming/Godot/app_userdata/OpenCiv/x.json on DESKTOP-TEST1 as jdoe\n"
			+ "/home/jdoe/.local/share/godot and /Users/jdoe/Library; D:\\Documents and Settings\\jdoe\\x\n"
			+ "user S-1-5-21-1111111111-2222222222-3333333333-1001 at 192.168.1.20, fe80::1c2b:3a4d%12 and 2001:db8:0:0:0:0:0:1, mail jdoe.smith+x@example.org\n"
			+ "Godot v4.4.1.0, version 1.2.3.4, std::vector at 0x7ff6, Node::_propagate_ready";
		string s = ReportScrubber.Scrub(log, Names);
		Assert.Equal("22:25:32.528 [ERR] Save: C:/Users/<user>/AppData/Roaming/Godot/app_userdata/OpenCiv/x.json on <computer> as <user>\n"
			+ "/home/<user>/.local/share/godot and /Users/<user>/Library; D:\\Documents and Settings\\<user>\\x\n"
			+ "user <sid> at <ip>, <ip> and <ip>, mail <email>\n"
			+ "Godot v4.4.1.0, version 1.2.3.4, std::vector at 0x7ff6, Node::_propagate_ready", s);
	}

	[Fact]
	public void AProgramsVersionIsKeptButAnAddressNextToItIsNot() {
		// Windows and .NET write a module as its file and a four-part version,
		// which looks like an IPv4 address.
		string s = ReportScrubber.Scrub("Module AstralDominion.exe 0.3.1.0, coreclr.dll 8.0.1.5 from 10.0.0.7", Names);
		Assert.Equal("Module AstralDominion.exe 0.3.1.0, coreclr.dll 8.0.1.5 from <ip>", s);
		Assert.Equal("Faulting module AstralDominion.exe, 0.3.1.0", ReportScrubber.Scrub("Faulting module AstralDominion.exe, 0.3.1.0", Names));
	}

	[Fact]
	public void AnAddressInsideAnotherOrBesideAFullStopIsTakenOut() {
		// As .NET writes a peer on a socket that takes both kinds of address.
		Assert.Equal("peer [::ffff:<ip>]:5000", ReportScrubber.Scrub("peer [::ffff:192.168.1.20]:5000", Names));
		// A full stop that ends the sentence hides nothing.
		Assert.Equal("Could not reach <ip>.", ReportScrubber.Scrub("Could not reach 203.0.113.7.", Names));
		Assert.Equal("Connecting to <ip>...", ReportScrubber.Scrub("Connecting to 203.0.113.7...", Names));
		// A longer run of dotted numbers isn't an address, and versions stay.
		Assert.Equal("build 1.2.3.4.5", ReportScrubber.Scrub("build 1.2.3.4.5", Names));
		const string versions = "Godot v4.4.1.0, version 1.2.3.4, Windows 10.0.26200.0";
		Assert.Equal(versions, ReportScrubber.Scrub(versions, Names));
	}

	[Fact]
	public void TheExceptionTypeIsScrubbedToo() {
		// Windows' event may give a whole line where the type should be.
		CrashReport r = ReportScrubber.Scrub(new CrashReport { ExceptionType = @"Could not load C:\Users\jdoe\x.dll on DESKTOP-TEST1" }, Names);
		Assert.Equal(@"Could not load C:\Users\<user>\x.dll on <computer>", r.ExceptionType);
		Assert.Equal("System.InvalidOperationException", ReportScrubber.Scrub(new CrashReport { ExceptionType = "System.InvalidOperationException" }, Names).ExceptionType);
	}

	[Fact]
	public void AProfileFolderIsScrubbedEvenWhenItIsntTheUserName() {
		// Windows names the folder at the first sign-in: a renamed account,
		// or a Microsoft account's cut name, keeps a folder that differs.
		string s = ReportScrubber.Scrub(@"at C:\Users\jdoe_000\AppData\Local\AirGames\games\roma\0.2.0\Roma.exe and /home/j.doe/x", []);
		Assert.Equal(@"at C:\Users\<user>\AppData\Local\AirGames\games\roma\0.2.0\Roma.exe and /home/<user>/x", s);
	}

	[Fact]
	public void ExceptionCodesHavePlainMeanings() {
		Assert.Equal("Access violation", CrashCodes.Meaning("0xc0000005"));
		Assert.Equal("Access violation", CrashCodes.Meaning("c0000005"));
		Assert.Equal("Stack overflow", CrashCodes.Meaning("0xC00000FD"));
		// .NET's own two, which are no Windows exceptions.
		Assert.Equal(".NET runtime failure", CrashCodes.Meaning("0x80131506"));
		Assert.Equal(".NET fail-fast", CrashCodes.Meaning("2148734499"));
		Assert.Equal("Unknown exception", CrashCodes.Meaning("0x12345678"));
		Assert.Null(CrashCodes.Meaning(null));
		Assert.Equal("0xc0000005", CrashCodes.Format(CrashCodes.Parse("3221225477").Value));
	}

	[Fact]
	public void AnApplicationErrorEventsStringsAreRead() {
		CrashEvent e = WindowsCrashEvents.FromStrings(["Roma.exe", "0.2.0.0", "67c4f6be", "Roma.exe", "0.2.0.0", "67c4f6be", "c0000005",
			"00000000028b5e83", "0x2b44", "0x1db4a0c2e5f1a00", @"C:\Users\jdoe\AppData\Local\AirGames\games\roma\0.2.0\Roma.exe",
			@"C:\Users\jdoe\AppData\Local\AirGames\games\roma\0.2.0\Roma.exe", "1fc00f11-52b6-4a81-8da1-f087eca49736", "", ""], DateTimeOffset.UnixEpoch);
		Assert.Equal(("Roma.exe", "0.2.0.0", "0xc0000005", "0x00000000028b5e83", 0x2b44, "1fc00f11-52b6-4a81-8da1-f087eca49736"),
			(e.Application, e.ModuleVersion, e.ExceptionCode, e.Offset, e.ProcessId.Value, e.ReportId));
	}

	[Fact]
	public void TheDotNetRuntimesEventGivesTheExceptionAndItsStack() {
		const string text = "Application: AstralDominion.exe\r\nCoreCLR Version: 8.0.3426.52217\r\n.NET Version: 8.0.34\r\n"
			+ "Description: The process was terminated due to an unhandled exception.\r\n"
			+ "Exception Info: System.AccessViolationException: Attempted to read or write protected memory.\r\n"
			+ "Stack:\r\n   at Native.memset(IntPtr, Int32, UIntPtr)\r\n   at MainMenu._Ready()\r\n";
		CrashEvent e = WindowsCrashEvents.FromDotNet(text, DateTimeOffset.UnixEpoch);
		Assert.Equal(("AstralDominion.exe", "System.AccessViolationException", "Attempted to read or write protected memory.", "0xc0000005"),
			(e.Application, e.ExceptionType, e.Message, e.ExceptionCode));
		Assert.Equal("at Native.memset(IntPtr, Int32, UIntPtr)\n   at MainMenu._Ready()", e.StackTrace.TrimStart());
		using Guarded g = new();
		CrashReport r = g.Guard().LastRunReport(new RunMarker { ProcessId = 16 }, e, null);
		Assert.Equal((FeedbackProtocol.NativeCrash, "Access violation", "System.AccessViolationException"), (r.Kind, r.ExceptionMeaning, r.ExceptionType));
		// Any other exception is a managed one.
		CrashReport managed = g.Guard().LastRunReport(new RunMarker(), WindowsCrashEvents.FromDotNet(text.Replace("AccessViolation", "InvalidOperation"), default), null);
		Assert.Equal((FeedbackProtocol.ManagedException, null), (managed.Kind, managed.ExceptionCode));
	}

	[Fact]
	public void TheEventLogHasNoCrashForAProgramThatNeverRan() {
		Assert.Null(WindowsCrashEvents.Find("NoSuchGame-lane-k.exe", 1, DateTimeOffset.UtcNow - TimeSpan.FromHours(1), DateTimeOffset.UtcNow));
	}

	[Fact]
	public void ARunThatNeverClosedIsFoundAtTheNextStart() {
		using TempDirectory dir = new("crash-reports");
		ReportFolder folder = new(dir.Path);
		RunMarker first = new() { ProcessId = 10, Started = DateTimeOffset.UnixEpoch, Version = "0.17.0" };
		Assert.Null(folder.Begin(first));
		folder.End();
		Assert.Null(folder.Begin(first with { ProcessId = 11 }));
		// Never ended: the next start finds it, once.
		RunMarker last = folder.Begin(first with { ProcessId = 12 });
		Assert.Equal(11, last?.ProcessId);
		Assert.Equal(12, new ReportFolder(dir.Path).Begin(first with { ProcessId = 13 })?.ProcessId);
	}

	// Two copies of the game running at once: neither is taken for a crash
	// of the other, and one closing doesn't hide the other's crash.
	[Fact]
	public void TwoCopiesRunningAtOnceEachHaveTheirOwnMarker() {
		using TempDirectory dir = new("crash-reports");
		HashSet<int> running = [];
		bool Still(RunMarker r) => running.Contains(r.ProcessId);
		RunMarker run = new() { Started = DateTimeOffset.UnixEpoch, Version = "0.17.0" };
		ReportFolder a = new(dir.Path), b = new(dir.Path);
		Assert.Empty(a.BeginRun(run with { ProcessId = 100 }, Still));
		running.Add(100);
		Assert.Empty(b.BeginRun(run with { ProcessId = 200 }, Still));
		running.Add(200);
		// The first closes as it should; the second crashes.
		a.End();
		running.Clear();
		RunMarker crashed = Assert.Single(new ReportFolder(dir.Path).BeginRun(run with { ProcessId = 300 }, Still));
		Assert.Equal(200, crashed.ProcessId);
		// Both crashed: both are found, oldest first.
		running.Add(300);
		ReportFolder d = new(dir.Path);
		Assert.Empty(d.BeginRun(run with { ProcessId = 400 }, Still));
		running.Clear();
		List<RunMarker> both = new ReportFolder(dir.Path).BeginRun(run with { ProcessId = 500, Started = DateTimeOffset.UnixEpoch.AddDays(1) }, Still);
		Assert.Equal(new[] { 300, 400 }, both.Select(r => r.ProcessId).Order());
	}

	// An older game kept one marker, running.json, for every copy: left by a
	// run that never closed, it's still reported, once.
	[Fact]
	public void AnOlderGamesMarkerIsReportedOnce() {
		using TempDirectory dir = new("crash-reports");
		File.WriteAllText(dir.File("running.json"), "{\"processId\":4242,\"started\":\"2026-12-01T10:00:00+00:00\",\"version\":\"0.16.0\"}");
		RunMarker run = new() { ProcessId = 1, Started = DateTimeOffset.UnixEpoch };
		// Its process still there (that older game, playing alongside): left.
		Assert.Empty(new ReportFolder(dir.Path).BeginRun(run, r => r.ProcessId == 4242));
		Assert.True(File.Exists(dir.File("running.json")));
		// Gone: reported, and not again.
		RunMarker last = Assert.Single(new ReportFolder(dir.Path).BeginRun(run with { ProcessId = 2 }, r => r.ProcessId == 1));
		Assert.Equal(("0.16.0", 4242), (last.Version, last.ProcessId));
		Assert.False(File.Exists(dir.File("running.json")));
		Assert.Equal(new[] { 1, 2 }, new ReportFolder(dir.Path).BeginRun(run with { ProcessId = 3 }, _ => false).Select(r => r.ProcessId).Order());
		// Left half-written: still a run that never closed.
		File.WriteAllText(dir.File("running.json"), "{\"processId\":");
		Assert.Contains(new ReportFolder(dir.Path).BeginRun(run with { ProcessId = 4 }, _ => false), r => r.ProcessId == 0);
	}

	// A marker another program has open just now isn't taken for one left
	// half-written: it's looked at again next time.
	[Fact]
	public void AMarkerThatCantBeReadJustNowIsLeftForTheNextStart() {
		using TempDirectory dir = new("crash-reports");
		RunMarker run = new() { ProcessId = 1, Started = DateTimeOffset.UnixEpoch };
		new ReportFolder(dir.Path).Begin(run);
		string marker = Assert.Single(Directory.GetFiles(dir.Path, "running-*.json"));
		using (FileStream held = new(marker, FileMode.Open, FileAccess.Read, FileShare.None)) {
			Assert.Empty(new ReportFolder(dir.Path).BeginRun(run with { ProcessId = 2 }, r => r.ProcessId == 2));
		}
		Assert.Equal(1, Assert.Single(new ReportFolder(dir.Path).BeginRun(run with { ProcessId = 3 }, r => r.ProcessId is 2 or 3)).ProcessId);
	}

	// Which runs' processes are still there: the same id and the same start.
	[Fact]
	public void AProcessIsStillRunningOnlyWithItsIdAndStart() {
		DateTimeOffset started = CrashGuard.CurrentProcessStarted().Value;
		RunMarker self = new() { ProcessId = Environment.ProcessId, ProcessStarted = started, Started = DateTimeOffset.UtcNow };
		Assert.True(ReportFolder.ProcessStillRunning(self));
		// The id given to a process started later: another one.
		Assert.False(ReportFolder.ProcessStillRunning(self with { ProcessStarted = started - TimeSpan.FromHours(1) }));
		// An older game's marker, with no start noted: started after the
		// marker was written, it's another.
		Assert.True(ReportFolder.ProcessStillRunning(self with { ProcessStarted = null }));
		Assert.False(ReportFolder.ProcessStillRunning(self with { ProcessStarted = null, Started = started - TimeSpan.FromHours(1) }));
		Assert.False(ReportFolder.ProcessStillRunning(new RunMarker()));
	}

	[Fact]
	public void TheInstallIdIsRandomAndKept() {
		using TempDirectory a = new("crash-reports"), b = new("crash-reports");
		string id = new ReportFolder(a.Path).Settings().InstallId;
		Assert.True(FeedbackProtocol.IsId(id));
		Assert.Equal(id, new ReportFolder(a.Path).Settings().InstallId);
		Assert.NotEqual(id, new ReportFolder(b.Path).Settings().InstallId);
	}

	private const string CaughtByGodot = "Godot Engine v4.4.1.stable.mono.official\n"
		+ "ERROR: System.InvalidOperationException: The planet C:\\Users\\jdoe\\save.json is gone\n"
		+ "   at Astral.PlanetCard.Refresh() in C:\\Users\\jdoe\\src\\PlanetCard.cs:line 88\n"
		+ "   at Godot.Node.InvokeGodotClassMethod(godot_string_name& method)\n"
		+ "   at: void Godot.NativeInterop.ExceptionUtils.LogException(System.Exception)\n"
		+ "ERROR: Condition \"!is_inside_tree()\" is true.\n"
		+ "   at: get_global_transform (scene/2d/node_2d.cpp:400)\n";

	[Fact]
	public void ExceptionsGodotCaughtAreReadFromItsLog() {
		LoggedException e = Assert.Single(GodotLog.Exceptions(CaughtByGodot + CaughtByGodot));
		Assert.Equal("System.InvalidOperationException", e.Type);
		Assert.StartsWith("at Astral.PlanetCard.Refresh()", e.StackTrace);
	}

	private sealed class Guarded : IDisposable {
		public readonly TempDirectory Dir = new("crash-reports");
		public readonly Answers Server = new();
		public string Logs => Path.Combine(Dir.Path, "logs");
		public string Folder => Path.Combine(Dir.Path, "reports");

		// Each guard is another run of the game, in this one process: its
		// process is taken to be gone, unless still says otherwise.
		public CrashGuard Guard(string version = "0.17.0", string ownLog = null, string server = "http://127.0.0.1:9/", Func<RunMarker, bool> still = null) =>
			new(new CrashGuardOptions {
				Game = FeedbackProtocol.Demo,
				Version = version,
				Folder = Folder,
				GodotLogs = Logs,
				OwnLog = ownLog,
				Server = () => new Uri(server),
				Handler = Server,
				Names = Names,
				LogCheck = Timeout.InfiniteTimeSpan,
				StillRunning = still ?? (_ => false),
			});

		public void Dispose() => Dir.Dispose();
	}

	// The server, in the test: answers each request with the next status
	// (202 when none are left), and keeps what was sent.
	private sealed class Answers : HttpMessageHandler {
		public readonly Queue<HttpStatusCode> Next = new();
		public readonly List<(string path, JsonElement body)> Got = [];
		// Done as each request comes, with how many came so far.
		public Action<int> OnRequest;

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) {
			string body = await request.Content.ReadAsStringAsync(cancel);
			int count;
			lock (Got) {
				Got.Add((request.RequestUri.AbsolutePath, JsonDocument.Parse(body).RootElement.Clone()));
				count = Got.Count;
			}
			OnRequest?.Invoke(count);
			HttpStatusCode status;
			lock (Next) {
				status = Next.Count > 0 ? Next.Dequeue() : HttpStatusCode.Accepted;
			}
			if (status == 0) {
				throw new HttpRequestException("unreachable");
			}
			return new HttpResponseMessage(status) { Content = new StringContent("{\"error\":\"no\"}") };
		}
	}

	[Fact]
	public async Task AnUncleanExitIsQueuedScrubbedWithTheLastRunsLogAndSentOnceTheNoticeWasShown() {
		using Guarded g = new();
		await g.Guard().Start();
		// The last run crashed: its marker is left, and Godot copied its log.
		Directory.CreateDirectory(g.Logs);
		File.WriteAllText(Path.Combine(g.Logs, "godot2026-12-08T10.00.00.log"), CaughtByGodot);
		File.WriteAllText(Path.Combine(g.Logs, "godot.log"), "this run\n");
		CrashGuard next = g.Guard();
		await next.Start();
		Assert.NotNull(next.LastRun);
		CrashReport report = Assert.Single(next.Folder.Pending()).Crash;
		Assert.Equal(FeedbackProtocol.UncleanExit, report.Kind);
		Assert.Equal("System.InvalidOperationException", report.ExceptionType);
		Assert.Contains(@"The planet C:\Users\<user>\save.json is gone", report.LogTail);
		Assert.DoesNotContain("this run", report.LogTail);
		Assert.DoesNotContain("jdoe", JsonSerializer.Serialize(report));
		Assert.Equal(next.Folder.Settings().InstallId, report.InstallId);

		// Not before the player has seen the notice.
		Assert.Equal(0, await next.SendPending());
		Assert.Empty(g.Server.Got);
		next.Folder.Save(next.Folder.Settings() with { NoticeShown = true });
		Assert.Equal(1, await next.SendPending());
		Assert.Equal(FeedbackProtocol.CrashReportsPath, Assert.Single(g.Server.Got).path);
		Assert.Empty(next.Folder.Pending());

		// Closed properly: no report next time.
		next.Exit();
		CrashGuard third = g.Guard();
		await third.Start();
		Assert.Null(third.LastRun);
		Assert.Empty(third.Folder.Pending());
	}

	[Fact]
	public void ANativeCrashTakesWhatWindowsRecorded() {
		using Guarded g = new();
		CrashGuard guard = g.Guard();
		CrashEvent found = WindowsCrashEvents.FromStrings(["AstralDominion.exe", "0.3.1.0", "1", "coreclr.dll", "8.0.3424.16909", "2", "c0000005",
			"000000000004a1b2", "0x10", "", @"C:\Users\jdoe\AppData\Local\AirGames\games\astral\AstralDominion.exe", "", "abc-report"], DateTimeOffset.UnixEpoch);
		CrashReport r = guard.LastRunReport(new RunMarker { ProcessId = 16, Version = "0.3.1" }, found, "log");
		Assert.Equal((FeedbackProtocol.NativeCrash, "0xc0000005", "Access violation", "coreclr.dll 8.0.3424.16909", "0x000000000004a1b2"),
			(r.Kind, r.ExceptionCode, r.ExceptionMeaning, r.Module, r.Offset));
		Assert.Contains("abc-report", r.Note);
	}

	[Fact]
	public async Task ReportsTheServerCantTakeNowStayQueuedAndAreTriedAgain() {
		using Guarded g = new();
		CrashGuard guard = g.Guard();
		await guard.Start();
		guard.Folder.Save(guard.Folder.Settings() with { NoticeShown = true });
		g.Server.Next.Enqueue(0);
		(SendResult result, _) = await guard.SendFeedback(FeedbackProtocol.Bug, "  The map flickers.  ", "player@example.org", "  Flicker  ");
		Assert.Equal(SendResult.Unreachable, result);
		QueuedReport waiting = Assert.Single(guard.Folder.Pending());
		Assert.Equal("The map flickers.", waiting.Feedback.Text);
		Assert.Equal("Flicker", waiting.Feedback.Title);
		// The server wasn't reached: that was no try.
		Assert.Equal(0, waiting.Tries);

		// The next start: the server is busy, then takes it.
		g.Server.Next.Enqueue(HttpStatusCode.ServiceUnavailable);
		Assert.Equal(0, await guard.SendPending());
		Assert.Equal(1, Assert.Single(guard.Folder.Pending()).Tries);
		Assert.Equal(1, await guard.SendPending());
		Assert.Empty(guard.Folder.Pending());
		Assert.Equal(3, g.Server.Got.Count(x => x.path == FeedbackProtocol.FeedbackPath));
	}

	[Fact]
	public async Task AReportRefusedOrTriedTooOftenIsDropped() {
		using Guarded g = new();
		CrashGuard guard = g.Guard();
		await guard.Start();
		g.Server.Next.Enqueue(HttpStatusCode.BadRequest);
		Assert.Equal(SendResult.Refused, (await guard.SendFeedback(FeedbackProtocol.Idea, "More moons.", null)).result);
		Assert.Empty(guard.Folder.Pending());
		// The send of what's waiting, begun behind that one, is over before
		// the next is written: it would take the answer meant for it.
		Assert.Equal(0, await guard.SendPending());

		// The server answers, but can't take it: each answer is a try.
		g.Server.Next.Enqueue(HttpStatusCode.ServiceUnavailable);
		Assert.Equal(SendResult.Failed, (await guard.SendFeedback(FeedbackProtocol.Idea, "More moons.", null)).result);
		for (int i = 1; i < ReportSender.MaxTries; i++) {
			g.Server.Next.Enqueue(HttpStatusCode.TooManyRequests);
			Assert.Equal(i, Assert.Single(guard.Folder.Pending()).Tries);
			await guard.SendPending();
		}
		Assert.Empty(guard.Folder.Pending());
	}

	[Fact]
	public async Task AServerThatIsntReachedIsNoTryAndEndsThePass() {
		using Guarded g = new();
		CrashGuard guard = g.Guard();
		await guard.Start();
		// Written offline: two wait.
		g.Server.Next.Enqueue(0);
		Assert.Equal(SendResult.Unreachable, (await guard.SendFeedback(FeedbackProtocol.Idea, "More moons.", null)).result);
		g.Server.Next.Enqueue(0);
		Assert.Equal(SendResult.Unreachable, (await guard.SendFeedback(FeedbackProtocol.Bug, "The map flickers.", null)).result);
		// However often the server isn't there, neither is given up on, and
		// only the first is asked each time.
		for (int i = 0; i <= ReportSender.MaxTries; i++) {
			int asked = g.Server.Got.Count;
			g.Server.Next.Enqueue(0);
			Assert.Equal(0, await guard.SendPending());
			Assert.Equal(asked + 1, g.Server.Got.Count);
		}
		List<QueuedReport> waiting = guard.Folder.Pending();
		Assert.Equal(2, waiting.Count);
		Assert.All(waiting, r => Assert.Equal(0, r.Tries));
		// Back online: both go.
		Assert.Equal(2, await guard.SendPending());
		Assert.Empty(guard.Folder.Pending());
	}

	[Fact]
	public async Task TurningCrashReportsOffDropsTheOnesWaitingAndKeepsFeedback() {
		using Guarded g = new();
		CrashGuard guard = g.Guard();
		await guard.Start();
		guard.Managed(new InvalidOperationException("boom"), terminating: true);
		g.Server.Next.Enqueue(0);
		await guard.SendFeedback(FeedbackProtocol.Bug, "The map flickers.", null);
		Assert.Equal(2, guard.Folder.Pending().Count);
		guard.Folder.DropCrashReports();
		Assert.Equal("The map flickers.", Assert.Single(guard.Folder.Pending()).Feedback?.Text);
		Assert.Empty(g.Server.Got.Where(x => x.path == FeedbackProtocol.CrashReportsPath));
	}

	// A queue that can't be made loses the report, and nothing more: here a
	// file stands where its folder should be.
	[Fact]
	public void AQueueThatCantBeMadeLosesTheReportAndNothingMore() {
		using TempDirectory dir = new("crash-reports");
		File.WriteAllText(dir.File("queue"), "not a folder");
		ReportFolder folder = new(dir.Path);
		QueuedReport report = new() { Id = FeedbackProtocol.NewInstallId(), Queued = DateTimeOffset.UnixEpoch };
		folder.Add(report);
		folder.Update(report);
		folder.Remove(report.Id);
		folder.DropCrashReports();
		Assert.Empty(folder.Pending());
		Assert.True(File.Exists(dir.File("queue")));
	}

	// Settings and a report that another program has open just now aren't
	// taken to be missing: the settings last read stand, with nothing written
	// over them, and the report waits for the next look.
	[Fact]
	public void WhatCantBeReadJustNowIsLeftForTheNextLook() {
		using TempDirectory dir = new("crash-reports");
		ReportFolder folder = new(dir.Path);
		folder.Save(folder.Settings() with { CrashReports = false });
		using (FileStream held = new(dir.File("settings.json"), FileMode.Open, FileAccess.Read, FileShare.None)) {
			Assert.False(folder.Settings().CrashReports);
		}
		Assert.False(new ReportFolder(dir.Path).Settings().CrashReports);

		QueuedReport report = new() {
			Id = FeedbackProtocol.NewInstallId(),
			Queued = DateTimeOffset.UnixEpoch,
			Crash = new CrashReport { Kind = FeedbackProtocol.ManagedException },
		};
		folder.Add(report);
		Assert.Single(folder.Pending());
		// Held so that it can't be read, though it could be deleted.
		using (FileStream held = new(Path.Combine(dir.Path, "queue", report.Id + ".json"), FileMode.Open, FileAccess.Read, FileShare.Delete)) {
			folder.Pending();
		}
		Assert.Equal(report.Id, Assert.Single(folder.Pending()).Id);
	}

	[Fact]
	public void WindowsLogIsSearchedFromJustBeforeTheLastRunsProcessStarted() {
		DateTimeOffset now = ProcessStart + TimeSpan.FromHours(30);
		TimeSpan slack = TimeSpan.FromSeconds(2);
		// The process's own start, when the marker noted it.
		RunMarker last = new() { ProcessId = 1000, Started = ProcessStart + TimeSpan.FromSeconds(4), ProcessStarted = ProcessStart };
		Assert.Equal(ProcessStart - slack, CrashGuard.EventsSince(last, now));
		// Else, or if that start is later than the marker itself, the marker's.
		Assert.Equal(last.Started - slack, CrashGuard.EventsSince(last with { ProcessStarted = null }, now));
		Assert.Equal(last.Started - slack, CrashGuard.EventsSince(last with { ProcessStarted = last.Started + TimeSpan.FromMinutes(1) }, now));
		// A marker that says no time: the last day.
		Assert.Equal(now - TimeSpan.FromDays(1), CrashGuard.EventsSince(new RunMarker(), now));
	}

	[Fact]
	public async Task CrashReportsTurnedOffAreNeitherMadeNorSent() {
		using Guarded g = new();
		CrashGuard guard = g.Guard();
		await guard.Start();
		guard.Managed(new InvalidOperationException("boom"), terminating: true);
		Assert.Single(guard.Folder.Pending());
		guard.Folder.Save(guard.Folder.Settings() with { CrashReports = false, NoticeShown = true });
		guard.Managed(new InvalidOperationException("again"), terminating: true);
		await g.Guard().Start();
		// The one queued before is dropped, not sent.
		Assert.Equal(0, await guard.SendPending());
		Assert.Empty(guard.Folder.Pending());
		Assert.Empty(g.Server.Got);
	}

	[Fact]
	public async Task AnExceptionNothingCaughtIsQueuedWithItsStack() {
		using Guarded g = new();
		CrashGuard guard = g.Guard();
		await guard.Start();
		Exception thrown;
		try {
			throw new InvalidOperationException(@"No file at C:\Users\jdoe\x");
		} catch (Exception e) {
			thrown = e;
		}
		guard.Managed(thrown, terminating: true);
		CrashReport r = Assert.Single(guard.Folder.Pending()).Crash;
		Assert.Equal((FeedbackProtocol.ManagedException, "System.InvalidOperationException", @"No file at C:\Users\<user>\x"), (r.Kind, r.ExceptionType, r.Message));
		Assert.Contains(nameof(AnExceptionNothingCaughtIsQueuedWithItsStack), r.StackTrace);
		// The run ended there, never closing; the next start knows it was
		// reported, and doesn't report it again.
		CrashGuard next = g.Guard();
		await next.Start();
		Assert.NotNull(next.LastRun);
		Assert.Single(next.Folder.Pending());
	}

	[Fact]
	public async Task ExceptionsGodotCatchesAreReportedAsTheyreLoggedEachOnce() {
		using Guarded g = new();
		CrashGuard guard = g.Guard();
		await guard.Start();
		guard.Folder.Save(guard.Folder.Settings() with { NoticeShown = true });
		Directory.CreateDirectory(g.Logs);
		string log = Path.Combine(g.Logs, "godot.log");
		File.WriteAllText(log, CaughtByGodot);
		guard.CheckLog();
		File.AppendAllText(log, CaughtByGodot);
		guard.CheckLog();
		await guard.SendPending();
		(string path, JsonElement body) = Assert.Single(g.Server.Got);
		Assert.Equal(FeedbackProtocol.ManagedException, body.GetProperty("kind").GetString());
		Assert.Contains("Caught by Godot", body.GetProperty("note").GetString());

		// One logged just before closing is queued at the exit.
		File.AppendAllText(log, "ERROR: System.ArgumentException: The fleet has no ships\n   at Astral.Fleet.Send()\n");
		guard.Exit();
		Assert.Equal("System.ArgumentException", Assert.Single(guard.Folder.Pending()).Crash.ExceptionType);
	}

	// ---- Which process crashed: its id and start, for the server to match
	// the launcher's report of the same crash by.

	private static readonly DateTimeOffset ProcessStart = new(2026, 12, 8, 10, 15, 30, 123, TimeSpan.Zero);

	private static CrashEvent FaultEvent(string pid, string started) => WindowsCrashEvents.FromStrings(["AstralDominion.exe", "0.3.1.0", "1",
		"coreclr.dll", "8.0.3424.16909", "2", "c0000005", "000000000004a1b2", pid, started,
		@"C:\Users\jdoe\AppData\Local\AirGames\games\astral\AstralDominion.exe", "", "abc-report"], ProcessStart + TimeSpan.FromMinutes(5));

	private static string FileTime(DateTimeOffset t) => t.UtcDateTime.ToFileTimeUtc().ToString("x");

	[Fact]
	public void AnApplicationErrorEventGivesTheProcessIdAndItsStart() {
		CrashEvent e = FaultEvent("0x3e8", "0x" + FileTime(ProcessStart));
		Assert.Equal((1000, ProcessStart), (e.ProcessId, e.ProcessStarted));
		Assert.Equal(TimeSpan.Zero, e.ProcessStarted.Value.Offset);
		Assert.Equal(ProcessStart, FaultEvent("3e8", FileTime(ProcessStart).ToUpperInvariant()).ProcessStarted);
		// Not a start Windows writes: none.
		foreach (string bad in new[] { "", "0x0", "zz", "0x7fffffffffffffff", "0xffffffffffffffffff" }) {
			Assert.Null(FaultEvent("0x3e8", bad).ProcessStarted);
		}
		Assert.Null(FaultEvent("0x0", "").ProcessId);
	}

	[Fact]
	public void ANativeCrashNamesTheProcessWindowsGaveAndTheScrubberKeepsIt() {
		using Guarded g = new();
		CrashGuard guard = g.Guard();
		RunMarker last = new() { ProcessId = 1000, Started = ProcessStart + TimeSpan.FromSeconds(4), ProcessStarted = ProcessStart - TimeSpan.FromSeconds(1) };
		CrashReport r = guard.LastRunReport(last, FaultEvent("0x3e8", "0x" + FileTime(ProcessStart)), "log");
		// The event's, not the marker's.
		Assert.Equal((1000, ProcessStart), (r.ProcessId, r.ProcessStarted));
		// The event of another process (the marker's wasn't found): that one's.
		CrashReport other = guard.LastRunReport(last, FaultEvent("0x3e9", ""), "log");
		Assert.Equal((1001, (DateTimeOffset?)null), (other.ProcessId, other.ProcessStarted));
		// Its own, with no start given: the marker's start.
		Assert.Equal(last.ProcessStarted, guard.LastRunReport(last, FaultEvent("0x3e8", ""), "log").ProcessStarted);

		// Scrubbed and queued, they stay; on the wire, processId and processStarted.
		CrashReport scrubbed = ReportScrubber.Scrub(r, Names);
		Assert.Equal((r.ProcessId, r.ProcessStarted), (scrubbed.ProcessId, scrubbed.ProcessStarted));
		guard.QueueCrash(r);
		CrashReport queued = Assert.Single(guard.Folder.Pending()).Crash;
		Assert.Equal((1000, ProcessStart), (queued.ProcessId, queued.ProcessStarted));
		Assert.DoesNotContain("jdoe", JsonSerializer.Serialize(queued));
		JsonElement wire = JsonDocument.Parse(JsonSerializer.Serialize(queued, new JsonSerializerOptions(JsonSerializerDefaults.Web))).RootElement;
		Assert.Equal(1000, wire.GetProperty("processId").GetInt32());
		Assert.Equal(ProcessStart, wire.GetProperty("processStarted").GetDateTimeOffset());
		Assert.EndsWith("+00:00", wire.GetProperty("processStarted").GetString());
	}

	[Fact]
	public void AnUncleanExitOrADotNetEventAloneNamesTheProcessItsMarkerNoted() {
		using Guarded g = new();
		CrashGuard guard = g.Guard();
		RunMarker last = new() { ProcessId = 1000, Started = ProcessStart + TimeSpan.FromSeconds(4), ProcessStarted = ProcessStart };
		CrashReport unclean = guard.LastRunReport(last, null, null);
		Assert.Equal((FeedbackProtocol.UncleanExit, 1000, ProcessStart), (unclean.Kind, unclean.ProcessId, unclean.ProcessStarted));
		CrashEvent dotNet = WindowsCrashEvents.FromDotNet("Application: AstralDominion.exe\nException Info: System.InvalidOperationException: x\nStack:\n   at A.B()\n", ProcessStart);
		CrashReport managed = guard.LastRunReport(last, dotNet, null);
		Assert.Equal((FeedbackProtocol.ManagedException, 1000, ProcessStart), (managed.Kind, managed.ProcessId, managed.ProcessStarted));
		// A marker an older game wrote names none.
		CrashReport old = guard.LastRunReport(new RunMarker(), null, null);
		Assert.Equal(((int?)null, (DateTimeOffset?)null), (old.ProcessId, old.ProcessStarted));
	}

	[Fact]
	public async Task AManagedCrashNamesThisProcessAndTheMarkerNotesItsStart() {
		using Guarded g = new();
		CrashGuard guard = g.Guard();
		await guard.Start();
		DateTimeOffset started = CrashGuard.CurrentProcessStarted().Value;
		Assert.Equal(TimeSpan.Zero, started.Offset);
		Assert.True(started <= DateTimeOffset.UtcNow);
		guard.Managed(new InvalidOperationException("boom"), terminating: true);
		CrashReport r = Assert.Single(guard.Folder.Pending()).Crash;
		Assert.Equal((Environment.ProcessId, started), (r.ProcessId, r.ProcessStarted));
		// The next start finds the marker with this process in it.
		CrashGuard next = g.Guard();
		await next.Start();
		Assert.Equal((Environment.ProcessId, started), (next.LastRun.ProcessId, next.LastRun.ProcessStarted));
	}

	[Fact]
	public async Task TwoCopiesThatBothCrashedAreBothReported() {
		using Guarded g = new();
		await g.Guard().Start();
		// The second starts while the first is still there.
		CrashGuard second = g.Guard(still: _ => true);
		await second.Start();
		Assert.Empty(second.LastRuns);
		CrashGuard next = g.Guard();
		await next.Start();
		Assert.Equal(2, next.LastRuns.Count);
		Assert.Equal(2, next.Folder.Pending().Count(r => r.Crash?.Kind == FeedbackProtocol.UncleanExit));
	}

	// Settings that can't be read, with nothing read before: crash reports
	// are neither made, sent nor dropped until they can be, and nothing is
	// written over the player's choice.
	[Fact]
	public async Task SettingsThatCantBeReadNeitherTurnCrashReportsOnNorDropThem() {
		using Guarded g = new();
		CrashGuard before = g.Guard();
		await before.Start();
		before.Folder.Save(before.Folder.Settings() with { NoticeShown = true });
		before.Managed(new InvalidOperationException("boom"), terminating: true);
		string settings = Path.Combine(g.Folder, "settings.json");
		CrashGuard guard = g.Guard();
		using (FileStream held = new(settings, FileMode.Open, FileAccess.Read, FileShare.None)) {
			ReportSettings unread = guard.Settings;
			Assert.Equal((false, true), (unread.CrashReports, unread.Unread));
			guard.Managed(new InvalidOperationException("again"), terminating: false);
			Assert.Equal(0, await guard.SendPending());
			Assert.Empty(g.Server.Got);
			Assert.Equal("boom", Assert.Single(guard.Folder.Pending()).Crash.Message);
		}
		Assert.Equal((true, false), (guard.Settings.CrashReports, guard.Settings.Unread));
		Assert.Equal(1, await guard.SendPending());
	}

	// After the log rolled over to log_001.txt (Serilog does at 50 MB), the
	// end of the file it goes on in is reported, not the full one's.
	[Fact]
	public async Task ALogThatRolledOverIsReadFromItsNewestFile() {
		using Guarded g = new();
		string log = g.Dir.File("log.txt");
		File.WriteAllText(log, "an old run\n");
		await g.Guard(ownLog: log).Start();
		// That run's log rolled over, and then it crashed.
		File.WriteAllText(g.Dir.File("log_001.txt"), "the crashed run\n");
		File.WriteAllText(g.Dir.File("log_backup.txt"), "not the log\n");
		CrashGuard next = g.Guard(ownLog: log);
		await next.Start();
		string tail = Assert.Single(next.Folder.Pending()).Crash.LogTail;
		Assert.Contains("--- log_001.txt ---\nthe crashed run", tail);
		Assert.DoesNotContain("an old run", tail);

		// This run, rolled over again, crashes as it goes.
		File.WriteAllText(g.Dir.File("log_010.txt"), "this run\n");
		File.WriteAllText(g.Dir.File("log_002.txt"), "an earlier one\n");
		Assert.Equal(Path.GetFullPath(g.Dir.File("log_010.txt")), Path.GetFullPath(CrashGuard.NewestLog(log)));
		next.Managed(new InvalidOperationException("boom"), terminating: true);
		Assert.Contains(next.Folder.Pending(), r => r.Crash.Message == "boom" && r.Crash.LogTail.Contains("--- log_010.txt ---\nthis run"));
		// A log that never rolled over is itself.
		Assert.Equal(g.Dir.File("other.txt"), CrashGuard.NewestLog(g.Dir.File("other.txt")));
	}

	// Settings that can't be read at a start: the runs that never closed are
	// left in the folder, neither reported nor dropped. The next start that
	// can read them reports each once, or drops it with crash reports off.
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task RunsThatNeverClosedWaitWhileTheSettingsCantBeRead(bool on) {
		using Guarded g = new();
		CrashGuard first = g.Guard();
		await first.Start();
		first.Folder.Save(first.Settings with { CrashReports = on });
		string dead = Assert.Single(Directory.GetFiles(g.Folder, "running-*.json"));
		CrashGuard busy = g.Guard();
		using (new FileStream(Path.Combine(g.Folder, "settings.json"), FileMode.Open, FileAccess.Read, FileShare.None)) {
			await busy.Start();
		}
		Assert.True(File.Exists(dead));
		Assert.Empty(busy.LastRuns);
		Assert.Empty(busy.Folder.Pending());
		busy.Exit();
		CrashGuard next = g.Guard();
		await next.Start();
		Assert.False(File.Exists(dead));
		Assert.Single(next.LastRuns);
		Assert.Equal(on ? 1 : 0, next.Folder.Pending().Count(r => r.Crash?.Kind == FeedbackProtocol.UncleanExit));
		// Not again.
		next.Exit();
		CrashGuard third = g.Guard();
		await third.Start();
		Assert.Empty(third.LastRuns);
		Assert.Equal(on ? 1 : 0, third.Folder.Pending().Count);
	}

	// The runs left at a start that couldn't read the settings are reported
	// by a send later in that run, once they can be read: each once, and
	// never this run itself.
	[Fact]
	public async Task RunsLeftAtTheStartAreReportedLaterInTheRunOnce() {
		using Guarded g = new();
		await g.Guard().Start();
		CrashGuard busy = g.Guard();
		using (new FileStream(Path.Combine(g.Folder, "settings.json"), FileMode.Open, FileAccess.Read, FileShare.None)) {
			await busy.Start();
			Assert.Equal(0, await busy.SendPending());
			Assert.Empty(busy.Folder.Pending());
		}
		Assert.Equal(2, Directory.GetFiles(g.Folder, "running-*.json").Length);
		busy.Folder.Save(busy.Settings with { NoticeShown = true });
		Assert.Equal(1, await busy.SendPending());
		Assert.Single(busy.LastRuns);
		Assert.Equal(FeedbackProtocol.CrashReportsPath, Assert.Single(g.Server.Got).path);
		// This run's own marker is all that's left.
		Assert.Single(Directory.GetFiles(g.Folder, "running-*.json"));
		Assert.Equal(0, await busy.SendPending());
		Assert.Single(g.Server.Got);
	}

	// Two runs that never closed, found at one start, wrote to the same log:
	// each report has its own run's lines, and only those.
	[Fact]
	public async Task EachOfTwoRunsThatNeverClosedIsReportedWithItsOwnLog() {
		using Guarded g = new();
		string log = g.Dir.File("log.txt");
		File.WriteAllText(log, "before\n");
		await g.Guard(ownLog: log).Start();
		File.AppendAllText(log, "the first run\n");
		// The second starts while the first is still there.
		await g.Guard(ownLog: log, still: _ => true).Start();
		File.AppendAllText(log, "the second run\n");
		CrashGuard next = g.Guard(ownLog: log);
		await next.Start();
		Assert.Equal(2, next.LastRuns.Count);
		List<string> tails = next.Folder.Pending().Select(r => r.Crash.LogTail ?? "").ToList();
		Assert.Equal(2, tails.Count);
		Assert.Single(tails, t => t.Contains("the first run") && !t.Contains("the second run"));
		Assert.Single(tails, t => t.Contains("the second run") && !t.Contains("the first run"));
		Assert.All(tails, t => Assert.DoesNotContain("before", t));
	}

	// The second of two runs that never closed went on in a file the log
	// rolled over to: where the first's lines end isn't known, so its report
	// says its log isn't attached, rather than carry the second's.
	[Fact]
	public async Task AnOlderRunsLogIsntAttachedWhenTheNextRunWroteToAnotherFile() {
		using Guarded g = new();
		string log = g.Dir.File("log.txt");
		File.WriteAllText(log, "before\n");
		await g.Guard(ownLog: log).Start();
		File.AppendAllText(log, "the first run\n");
		File.WriteAllText(g.Dir.File("log_001.txt"), "");
		await g.Guard(ownLog: log, still: _ => true).Start();
		File.AppendAllText(g.Dir.File("log_001.txt"), "the second run\n");
		CrashGuard next = g.Guard(ownLog: log);
		await next.Start();
		List<string> tails = next.Folder.Pending().Select(r => r.Crash.LogTail ?? "").ToList();
		Assert.Equal(2, tails.Count);
		Assert.Contains(CrashGuard.LogNotAttached, tails);
		Assert.Single(tails, t => t.Contains("the second run"));
	}

	// A send under way looks at each report again before it goes: none taken
	// out meanwhile is sent, nor a crash report once the player turned them
	// off. Their feedback goes all the same.
	[Fact]
	public async Task ASendUnderWaySendsNoCrashReportTakenOutOrTurnedOff() {
		using Guarded g = new();
		CrashGuard guard = g.Guard();
		await guard.Start();
		guard.Folder.Save(guard.Settings with { NoticeShown = true });
		QueuedReport Crash(int minute) {
			string id = Guid.NewGuid().ToString("N");
			return new QueuedReport { Id = id, Queued = DateTimeOffset.UnixEpoch.AddMinutes(minute), Crash = new CrashReport { ReportId = id, Kind = FeedbackProtocol.UncleanExit } };
		}
		QueuedReport a = Crash(1), b = Crash(2), c = Crash(3), d = Crash(4);
		QueuedReport feedback = new() {
			Id = Guid.NewGuid().ToString("N"),
			Queued = DateTimeOffset.UnixEpoch.AddMinutes(5),
			Feedback = new FeedbackReport { Category = FeedbackProtocol.Bug, Text = "The map flickers." },
		};
		foreach (QueuedReport r in new[] { a, b, c, d, feedback }) {
			guard.Folder.Add(r);
		}
		// As the first goes, the second is taken out; as the third goes, the
		// player turns crash reports off.
		g.Server.OnRequest = n => {
			if (n == 1) {
				guard.Folder.Remove(b.Id);
			} else if (n == 2) {
				guard.Folder.Save(guard.Folder.Settings() with { CrashReports = false });
			}
		};
		Assert.Equal(3, await guard.SendPending());
		Assert.Equal(new[] { a.Id, c.Id }, g.Server.Got.Where(x => x.path == FeedbackProtocol.CrashReportsPath).Select(x => x.body.GetProperty("reportId").GetString()));
		Assert.Single(g.Server.Got, x => x.path == FeedbackProtocol.FeedbackPath);
	}

	// Feedback goes with its id, and once, though a send of what's waiting
	// begins while it's being sent.
	[Fact]
	public async Task FeedbackIsSentOnceWithItsId() {
		using Guarded g = new();
		// A send of what's waiting begins just as the feedback is queued,
		// before its own send has the lock: it finds the feedback there.
		CrashGuard guard = null;
		Task<int> between = null;
		int asked = 0;
		guard = new CrashGuard(new CrashGuardOptions {
			Game = FeedbackProtocol.Demo,
			Version = "0.17.0",
			Folder = g.Folder,
			Handler = g.Server,
			Names = Names,
			LogCheck = Timeout.InfiniteTimeSpan,
			StillRunning = _ => false,
			Server = () => {
				if (Interlocked.Increment(ref asked) == 1) {
					between = guard.SendPending();
				}
				return new Uri("http://127.0.0.1:9/");
			},
		});
		await guard.Start();
		(SendResult result, _) = await guard.SendFeedback(FeedbackProtocol.Bug, "The map flickers.", null);
		Assert.Equal(SendResult.Sent, result);
		await between;
		await guard.SendPending();
		(string _, JsonElement body) = Assert.Single(g.Server.Got, x => x.path == FeedbackProtocol.FeedbackPath);
		Assert.True(FeedbackProtocol.IsId(body.GetProperty("reportId").GetString()));
		Assert.Empty(guard.Folder.Pending());
	}

	// Plain http only to this computer: anywhere else, nothing is sent, and
	// it waits in the queue.
	[Fact]
	public async Task ReportsGoOverPlainHttpOnlyToThisComputer() {
		Assert.True(ReportSender.Allowed(new Uri("https://reports.example.org/")));
		Assert.True(ReportSender.Allowed(new Uri("http://127.0.0.1:5000/")));
		Assert.True(ReportSender.Allowed(new Uri("http://localhost:5000/")));
		Assert.True(ReportSender.Allowed(new Uri("http://[::1]:5000/")));
		Assert.False(ReportSender.Allowed(new Uri("http://reports.example.org/")));
		Assert.False(ReportSender.Allowed(new Uri("http://192.168.1.20:5000/")));
		Assert.False(ReportSender.Allowed(new Uri("ftp://127.0.0.1/")));
		Assert.False(ReportSender.Allowed(null));
		using Guarded g = new();
		CrashGuard guard = g.Guard(server: "http://reports.example.org/");
		await guard.Start();
		Assert.Equal(SendResult.Failed, (await guard.SendFeedback(FeedbackProtocol.Idea, "More moons.", null)).result);
		Assert.Equal(0, await guard.SendPending());
		Assert.Empty(g.Server.Got);
		Assert.Single(guard.Folder.Pending());
	}

	// An account called User or Admin: those words stay where they stand
	// alone, as a report says them for other reasons; its profile's path is
	// scrubbed all the same.
	[Fact]
	public void NamesThatAreCommonWordsAreLeftWhereTheyStandAlone() {
		(string, string)[] names = [("User", ReportScrubber.User), ("Admin", ReportScrubber.User), ("DESKTOP-TEST1", ReportScrubber.Computer)];
		string s = ReportScrubber.Scrub(@"user S-1-5-21-1-2-3-1001 needs Admin rights for C:\Users\Admin\x and C:\Users\User\y on DESKTOP-TEST1", names);
		Assert.Equal(@"user <sid> needs Admin rights for C:\Users\<user>\x and C:\Users\<user>\y on <computer>", s);
		Assert.True(ReportScrubber.CommonNames.Contains("ADMIN"));
	}
}
