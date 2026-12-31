using Godot;

// The one-time notice about crash reports, over the main menu. None is sent
// until it's answered: closed any other way, it's shown again the next time.
public partial class CrashReportNotice : AcceptDialog {
	private const string TurnOff = "turn-off";

	public static void ShowIfNeeded(Node parent) {
		if (GameReports.NeedsNotice) {
			CrashReportNotice notice = new();
			parent.AddChild(notice);
			notice.PopupCentered();
		}
	}

	public CrashReportNotice() {
		Title = "Crash Reports";
		// "Or runs into an error": those the game goes on after are sent too.
		DialogText = "If OpenCiv crashes or runs into an error, it sends a report to help fix it:\n"
			+ "what went wrong, your system's version and the end of the game's log.\n"
			+ "Your name, computer name and addresses are taken out first.\n\n"
			+ "You can change this at any time in a game's Preferences.";
		Exclusive = true;
		AddButton("Turn Off", true, TurnOff);
		Confirmed += () => {
			GameReports.NoticeShown();
			QueueFree();
		};
		CustomAction += _ => {
			GameReports.SetCrashReports(false);
			QueueFree();
		};
		Canceled += QueueFree;
	}
}
