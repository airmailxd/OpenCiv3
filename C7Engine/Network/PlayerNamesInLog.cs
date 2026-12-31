using System.Collections.Generic;
using Serilog.Core;
using Serilog.Events;

namespace C7Engine.Network;

// Keeps the players' names out of the log: the end of it is sent with a crash
// report, which names nobody. A host logs what its guests do by name; each
// name is written as guest-1, guest-2 and so on, the same one all through a
// run, so what one guest did can still be followed.
public sealed class PlayerNamesInLog : ILogEventEnricher {
	// The properties LanHost logs a guest's name (or, before they gave one,
	// their address) as.
	private static readonly string[] Names = ["Name", "SeatName", "From", "Owner"];
	private static readonly string Host = typeof(LanHost).FullName;

	private readonly Dictionary<string, string> aliases = [];

	public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory) {
		if (!logEvent.Properties.TryGetValue(Constants.SourceContextPropertyName, out LogEventPropertyValue context)
			|| context is not ScalarValue { Value: string source } || source != Host) {
			return;
		}
		foreach (string property in Names) {
			if (logEvent.Properties.TryGetValue(property, out LogEventPropertyValue value) && value is ScalarValue { Value: string name }) {
				logEvent.AddOrUpdateProperty(new LogEventProperty(property, new ScalarValue(Alias(name))));
			}
		}
	}

	private string Alias(string name) {
		lock (aliases) {
			if (!aliases.TryGetValue(name, out string alias)) {
				alias = $"guest-{aliases.Count + 1}";
				aliases[name] = alias;
			}
			return alias;
		}
	}
}
