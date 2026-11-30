using C7GameServer;
using Godot;
using static SetupStyle;

// A server game's lobby's countdown (see doc/server-games.md), on the
// Multiplayer Setup screen's top border beside its title, for the host and
// every guest: "Lobby closes in 14:59", from the seconds the game server
// says are left. The last minute stands out, in red, and pulses.
public partial class LobbyCountdown : PanelContainer {
	private Label label;
	private StyleBoxFlat calm;
	private StyleBoxFlat urgent;
	private double pulse;
	private bool lastMinute;

	// Godot makes nodes with no arguments; Build fills it in.
	public LobbyCountdown() { }

	// Puts the countdown on the frame's top border, at its right.
	public static LobbyCountdown AddTo(Control frame) {
		LobbyCountdown countdown = new() { Visible = false, MouseFilter = MouseFilterEnum.Pass };
		countdown.Build();
		countdown.SetAnchorsAndOffsetsPreset(LayoutPreset.TopRight);
		countdown.GrowHorizontal = GrowDirection.Begin;
		countdown.OffsetRight = -BorderSide - 8;
		countdown.OffsetTop = 22;
		frame.AddChild(countdown);
		return countdown;
	}

	private void Build() {
		calm = Box(new Color(0.97f, 0.93f, 0.8f), Brown, 2, 4);
		calm.ContentMarginLeft = 14;
		calm.ContentMarginRight = 14;
		urgent = Box(new Color(0.62f, 0.1f, 0.05f), new Color(0.3f, 0.04f, 0.02f), 2, 4);
		urgent.ContentMarginLeft = 14;
		urgent.ContentMarginRight = 14;
		AddThemeStyleboxOverride("panel", calm);
		label = new Label { HorizontalAlignment = HorizontalAlignment.Center };
		label.AddThemeFontSizeOverride("font_size", 22);
		label.AddThemeColorOverride("font_color", Ink);
		AddChild(label);
		TooltipText = "The game server closes the lobby when this reaches 0:00, unless the game has started, "
			+ "and everyone goes back to the main menu.";
	}

	// Shows the seconds left (null hides it); starting, the clock has stopped
	// as the world is made.
	public void Show(double? secondsLeft, bool starting = false) {
		Visible = secondsLeft != null;
		if (secondsLeft is not double seconds) {
			return;
		}
		string time = GameServerProtocol.Countdown(seconds);
		label.Text = starting ? $"Starting the game ({time} left)" : $"Lobby closes in {time}";
		bool last = !starting && seconds <= 60;
		if (last != lastMinute) {
			lastMinute = last;
			AddThemeStyleboxOverride("panel", last ? urgent : calm);
			label.AddThemeColorOverride("font_color", last ? new Color(1, 0.96f, 0.86f) : Ink);
			label.AddThemeFontSizeOverride("font_size", last ? 26 : 22);
			Modulate = Colors.White;
		}
	}

	public override void _Process(double delta) {
		if (!lastMinute || !Visible) {
			return;
		}
		pulse += delta;
		Modulate = new Color(1, 1, 1, 0.75f + 0.25f * Mathf.Cos((float)pulse * Mathf.Tau));
	}
}
