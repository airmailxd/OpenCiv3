using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace C7GameServer.Feedback;

// Player feedback and crash reports, as the game's clients send them to the
// game server, which emails each to the team (GameServer:FeedbackEmail) and
// logs it. The server builds with this engine and takes the format from
// here; Astral Dominion's own client (astral-dominion client/) keeps an
// unchanged copy in client/Protocol (tools/sync-protocol.mjs). So this file
// uses nothing beyond the base library.
//
// Both routes take JSON only, need no account (the demo is offline and has
// none), and answer 202 with a ReportReceipt, or the server's usual
// {"error": "<sentence>"}: 400 asked wrongly, 413 too big, 415 not JSON,
// 429 too many (by address and by install id). A crash report sent again
// with the same ReportId is accepted and not mailed twice.
//
// Feedback is sent only when the player presses Send. Crash reports are
// sent by themselves, unless the player turned them off, and are scrubbed
// first (ReportScrubber): no user, computer or account names, SIDs, IP or
// email addresses. The install id is random (a new Guid), never taken from
// the hardware.
public static class FeedbackProtocol {
	public const string FeedbackPath = "/api/v1/feedback";
	public const string CrashReportsPath = "/api/v1/crash-reports";

	// What it's about, the form's Subject (the project owner, 2026-12-14). Demo 0.1.0
	// sent "feedback", "idea" or "bug", with no title; the server takes
	// "feedback" as Other.
	public const string Bug = "bug";
	public const string Gameplay = "gameplay";
	public const string Balance = "balance";
	public const string Ui = "ui";
	public const string Performance = "performance";
	public const string Idea = "idea";
	public const string Other = "other";
	public const string Feedback = "feedback";
	public static readonly IReadOnlyList<string> Categories = [Bug, Gameplay, Balance, Ui, Performance, Idea, Other];

	// A subject as the form shows it.
	public static string CategoryLabel(string category) => category switch {
		Bug => "Bug",
		Gameplay => "Gameplay",
		Balance => "Balance",
		Ui => "UI",
		Performance => "Performance",
		Idea => "Idea",
		_ => "Other",
	};

	// Which game sent it: Astral Dominion's demo, the full game (its client,
	// on the game server), or OpenCiv.
	public const string Demo = "demo";
	public const string Full = "full";
	public const string OpenCiv = "openciv";
	public static readonly IReadOnlyList<string> Games = [Demo, Full, OpenCiv];

	// What kind of crash: the process killed by a native fault (with the
	// Windows Application Error event, when one was found), a .NET exception
	// nothing caught, or a run that ended without closing and left no other
	// trace (killed, power lost, or a crash Windows didn't record).
	public const string NativeCrash = "native";
	public const string ManagedException = "managed";
	public const string UncleanExit = "unclean";
	public static readonly IReadOnlyList<string> Kinds = [NativeCrash, ManagedException, UncleanExit];

	// The most each field may hold, in characters. The server refuses more;
	// the clients cut to fit before sending.
	public const int MaxText = 4000;
	public const int MaxTitle = 120;
	public const int MaxShort = 100;
	public const int MaxMessage = 1000;
	public const int MaxPath = 400;
	public const int MaxStackTrace = 16_000;
	public const int MaxLogTail = 16_000;
	public const int MaxEmail = 254;
	// The most a request's body may be, in bytes.
	public const int MaxBodyBytes = 128 * 1024;

	// The game's name, as it heads every email.
	public static string GameName(string game) => game switch { Demo => "Astral Dominion Demo", OpenCiv => "OpenCiv", _ => "Astral Dominion" };

	// A string cut to at most max characters, or null for null.
	public static string Cut(string text, int max) => text == null || text.Length <= max ? text : text[..max];

	// The last max characters of a log, from a line's start where it can.
	public static string Tail(string text, int max) {
		if (text == null || text.Length <= max) {
			return text;
		}
		string tail = text[^max..];
		int line = tail.IndexOf('\n');
		return line >= 0 && line < 400 ? tail[(line + 1)..] : tail;
	}

	// An install id as it's made: a random Guid's 32 hex digits.
	public static string NewInstallId() => Guid.NewGuid().ToString("N");

	public static bool IsId(string id) => id != null && id.Length is >= 8 and <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
}

// What the player wrote, as POST FeedbackPath takes it. ReplyTo is the
// address they'd like an answer at, if any.
public sealed record FeedbackReport {
	public string Category { get; init; }
	// One line saying what it's about; null from demo 0.1.0.
	public string Title { get; init; }
	public string Text { get; init; }
	public string ReplyTo { get; init; }
	public string Game { get; init; }
	public string Version { get; init; }
	public string Platform { get; init; }
	public string InstallId { get; init; }
	// The same each time this feedback is sent (an id as IsId takes), so
	// that one sent twice can be told; null from older games. A server that
	// doesn't know it passes over it.
	public string ReportId { get; init; }
}

// A crash, as POST CrashReportsPath takes it. ExceptionCode is hex
// ("0xc0000005"); Offset too. StackTrace is a managed exception's; LogTail
// the end of the game's log from the run that crashed. At is when it
// crashed (or, for an unclean exit, when that run started).
//
// ProcessId and ProcessStarted name the process that crashed: its id, and
// when Windows (or the OS) started it, in UTC ("2026-12-08T10:15:30.1234567+00:00").
// For a native crash they're the ones Windows' Application Error event
// gives; for a managed exception, the game's own process's; for an unclean
// exit, the last run's as it noted them at its start. The server matches a
// launcher's report of the same crash (LauncherCrashReport's ProcessId and
// Started) by them. Either may be missing (null): older games send neither.
public sealed record CrashReport {
	public string ReportId { get; init; }
	public string Game { get; init; }
	public string Version { get; init; }
	public string Platform { get; init; }
	public string Kind { get; init; }
	// The executable, like "AstralDominion.exe".
	public string Application { get; init; }
	public string ExceptionCode { get; init; }
	public string ExceptionMeaning { get; init; }
	public string Module { get; init; }
	public string Offset { get; init; }
	public string ExceptionType { get; init; }
	public string Message { get; init; }
	public string StackTrace { get; init; }
	public string LogTail { get; init; }
	// Anything else worth knowing, like "Caught by Godot; the game went on."
	public string Note { get; init; }
	public DateTimeOffset? At { get; init; }
	public string InstallId { get; init; }
	public int? ProcessId { get; init; }
	public DateTimeOffset? ProcessStarted { get; init; }
}

// The server's answer: the report's id, as the team sees it in the email.
public sealed record ReportReceipt(string Id);

// What Windows' exception codes mean, in plain words.
public static class CrashCodes {
	private static readonly Dictionary<uint, string> Meanings = new() {
		[0xC0000005] = "Access violation",
		[0xC00000FD] = "Stack overflow",
		[0xC0000409] = "Stack buffer overrun or fail-fast",
		[0xC0000374] = "Heap corruption",
		[0xC0000017] = "Out of memory",
		[0xC000001D] = "Illegal instruction",
		[0xC0000094] = "Integer divide by zero",
		[0xC0000096] = "Privileged instruction",
		[0xC0000135] = "A DLL wasn't found",
		[0xC0000142] = "A DLL failed to initialise",
		[0xC0000420] = "Assertion failure",
		[0xC000041D] = "Unhandled exception in a callback",
		[0xC06D007E] = "A delay-loaded module wasn't found",
		[0xE0434352] = ".NET exception",
		// .NET's own two fatal exits: the runtime failed, and the game ended
		// itself (Environment.FailFast).
		[0x80131506] = ".NET runtime failure",
		[0x80131623] = ".NET fail-fast",
		[0xE06D7363] = "C++ exception",
		[0x80000003] = "Breakpoint",
		[0x40000015] = "Abort (fatal application exit)",
	};

	// The code as a number: "0xc0000005", "c0000005" or "3221225477".
	public static uint? Parse(string code) {
		string c = code?.Trim();
		if (string.IsNullOrEmpty(c)) {
			return null;
		}
		if (c.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) {
			c = c[2..];
			return uint.TryParse(c, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint hex) ? hex : null;
		}
		if (uint.TryParse(c, NumberStyles.None, CultureInfo.InvariantCulture, out uint dec)) {
			return dec;
		}
		return uint.TryParse(c, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint bare) ? bare : null;
	}

	// The code as Windows shows it: "0xc0000005".
	public static string Format(uint code) => "0x" + code.ToString("x8", CultureInfo.InvariantCulture);

	// "Access violation" for 0xc0000005; "Unknown exception" for a code not
	// listed; null for no code.
	public static string Meaning(string code) => Parse(code) is uint c ? Meanings.GetValueOrDefault(c, "Unknown exception") : null;
}

// Takes what would say who or where the player is out of a crash report's
// text: the Windows user name in paths (C:\Users\<user>\...; /home/<user>/
// and /Users/<user>/ likewise), the user, computer and domain names given,
// SIDs, IP addresses (v4 and v6) and email addresses. Versions ("version:
// 0.2.0.0", "v1.2.3.4", "AstralDominion.exe 0.3.1.0") are kept.
public static class ReportScrubber {
	public const string User = "<user>";
	public const string Computer = "<computer>";
	public const string Sid = "<sid>";
	public const string Ip = "<ip>";
	public const string Email = "<email>";

	private static readonly Regex ProfilePath = new(@"(?<head>\b[A-Za-z]:[\\/]+(?:Documents and Settings|Users)[\\/]+|(?<![\w.])/(?:home|Users)/)(?<name>[^\\/\r\n""'<>|:*?]+)",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
	private static readonly Regex SidPattern = new(@"\bS-1-\d{1,2}(?:-\d{1,10}){1,14}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
	private static readonly Regex EmailPattern = new(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)+", RegexOptions.CultureInvariant);
	// Not after "version", "v", a word or a program's name ("AstralDominion.exe
	// 0.3.1.0", as .NET and Windows write a module), so versions stay; nor
	// part of a longer run of dotted numbers ("1.2.3.4.5"). A full stop that
	// only ends a sentence ("Could not reach 203.0.113.7.") doesn't hide one.
	private static readonly Regex Ipv4 = new(@"(?<!version[:=]?\s{0,3})(?<!\.(?:exe|dll),?\s{1,3})(?<!\w)(?<!\d\.)(?:\d{1,3}\.){3}\d{1,3}(?!\w)(?!\.\d)",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
	// Eight groups, or fewer with "::"; never a time ("22:25:32"), which has
	// neither.
	private static readonly Regex Ipv6 = new(
		@"(?<![\w:])(?:(?:[0-9a-f]{1,4}:){7}[0-9a-f]{1,4}|(?:[0-9a-f]{1,4}:){1,7}:(?:[0-9a-f]{1,4}(?::[0-9a-f]{1,4}){0,6})?|::(?:[0-9a-f]{1,4}(?::[0-9a-f]{1,4}){0,6}))(?:%\w+)?(?![\w:])",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

	// The names of this machine and its user, to take out of reports made here.
	public static IReadOnlyList<(string name, string with)> LocalNames() {
		List<(string, string)> names = [];
		void Add(Func<string> name, string with) {
			try {
				names.Add((name(), with));
			} catch (Exception) {
				// Not known here.
			}
		}
		Add(() => Environment.UserName, User);
		Add(() => System.IO.Path.GetFileName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\', '/')), User);
		Add(() => Environment.MachineName, Computer);
		// The whole host name: MachineName is its first 15 characters on Windows.
		Add(() => System.Net.Dns.GetHostName(), Computer);
		Add(() => Environment.UserDomainName, Computer);
		return names;
	}

	// Names that are words too, which a report says for other reasons ("user
	// S-1-5-...", "Admin rights", "home folder"): an account or a computer
	// called so isn't taken out where it stands alone, as every such word
	// would go. In a profile's path it still is (above).
	public static readonly IReadOnlySet<string> CommonNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
		"user", "users", "admin", "administrator", "guest", "owner", "default", "public", "home", "root", "pc", "test", "player",
		"desktop", "laptop", "computer", "localhost",
	};

	// The text scrubbed of the names given (each replaced as a whole word,
	// any case, unless it's one of CommonNames) and of everything above.
	public static string Scrub(string text, IEnumerable<(string name, string with)> names = null) {
		if (string.IsNullOrEmpty(text)) {
			return text;
		}
		string s = ProfilePath.Replace(text, m => m.Groups["head"].Value + User);
		s = SidPattern.Replace(s, Sid);
		s = EmailPattern.Replace(s, Email);
		// v4 first: an IPv4 address written inside an IPv6 one
		// ("::ffff:192.168.1.20") would otherwise lose only its first part to
		// the v6 pattern, and the rest would no longer read as an address.
		s = Ipv4.Replace(s, Ip);
		s = Ipv6.Replace(s, Ip);
		foreach ((string name, string with) in (names ?? []).Where(n => n.name?.Trim().Length >= 2 && !CommonNames.Contains(n.name.Trim()))
				.OrderByDescending(n => n.name.Length)) {
			s = Regex.Replace(s, $@"(?<![A-Za-z0-9]){Regex.Escape(name.Trim())}(?![A-Za-z0-9])", with,
				RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
		}
		return s;
	}

	// The report with every free-text field scrubbed. The process id and
	// start time are numbers and a time, kept as they are: they say which
	// process crashed, not who or where.
	public static CrashReport Scrub(CrashReport report, IEnumerable<(string name, string with)> names = null) {
		List<(string, string)> list = names?.ToList();
		return report with {
			Application = Scrub(report.Application, list),
			Module = Scrub(report.Module, list),
			// A type's name, but Windows' event may give a whole line there.
			ExceptionType = Scrub(report.ExceptionType, list),
			Message = Scrub(report.Message, list),
			StackTrace = Scrub(report.StackTrace, list),
			LogTail = Scrub(report.LogTail, list),
			Note = Scrub(report.Note, list),
			Platform = Scrub(report.Platform, list),
		};
	}
}
