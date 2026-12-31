using System.Collections.Generic;
using C7Engine.Network;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace EngineTests.Network;

// The host's log, which goes with a crash report, names no player.
public class PlayerNamesInLogTest {
	private sealed class Lines : ILogEventSink {
		public readonly List<string> All = [];
		public void Emit(LogEvent logEvent) => All.Add(logEvent.RenderMessage());
	}

	[Fact]
	public void GuestsAreNumberedAndKeepTheirNumber() {
		Lines lines = new();
		using Logger logger = new LoggerConfiguration().Enrich.With(new PlayerNamesInLog()).WriteTo.Sink(lines).CreateLogger();
		ILogger host = logger.ForContext<LanHost>();

		host.Information("{Name} is watching", "Air");
		host.Information("{Name} took the seat of {Player} for {SeatName}", "Grunk", "Player-2", "Air");
		host.Warning("Bad {Kind} frame from {From}: {Error}", "Hello", "Grunk", "too long");

		Assert.Equal(["\"guest-1\" is watching", "\"guest-2\" took the seat of \"Player-2\" for \"guest-1\"",
			"Bad \"Hello\" frame from \"guest-2\": \"too long\""], lines.All);
	}

	// Elsewhere a Name is a save's, a unit's or the like.
	[Fact]
	public void OtherNamesAreLeft() {
		Lines lines = new();
		using Logger logger = new LoggerConfiguration().Enrich.With(new PlayerNamesInLog()).WriteTo.Sink(lines).CreateLogger();

		logger.ForContext<LanClient>().Information("The game is {Name}", "Rome");
		logger.Information("The game is {Name}", "Rome");

		Assert.All(lines.All, line => Assert.Equal("The game is \"Rome\"", line));
	}
}
