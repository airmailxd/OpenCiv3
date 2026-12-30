using System.Collections.Generic;
using System.Linq;
using C7Engine;
using C7GameData;
using Godot;

// The controls of someone watching the AIs play (observer mode), in the top
// right corner under the toolbar: whose eyes to see the game through, how
// many turns to play between pauses, and pausing or playing on. All of it
// works while the game plays on, and over the advisors, which then show the
// civilization chosen.
public partial class WatchPanel : PanelContainer {
	// How often what it shows is read again, in seconds.
	private const double RefreshInterval = 0.1;

	private static readonly Color PanelColor = new(0.80f, 0.76f, 0.58f);
	private static readonly Color BorderColor = new(0.30f, 0.26f, 0.16f);
	private static readonly Color TextColor = new(0.10f, 0.08f, 0.04f);

	// The panel on the screen, for others in the same corner to make room;
	// null when no game is being watched.
	public static WatchPanel Current { get; private set; }

	private readonly Game game;
	private OptionButton viewChoice;
	private SpinBox turns;
	private Button playButton;
	private Label status;
	private double sinceRefresh = RefreshInterval;

	// The choices after the first, which is to see everything, and what they
	// were made for, to make them again only when that changes.
	private readonly List<ID> civs = [];
	private string shownCivs;

	public WatchPanel() { }

	public WatchPanel(Game game) {
		this.game = game;
	}

	public override void _EnterTree() {
		Current = this;
	}

	public override void _ExitTree() {
		if (Current == this) {
			Current = null;
		}
	}

	public override void _Ready() {
		MouseFilter = MouseFilterEnum.Stop;
		StyleBoxFlat box = new() { BgColor = PanelColor, BorderColor = BorderColor };
		box.SetBorderWidthAll(2);
		box.SetContentMarginAll(6);
		AddThemeStyleboxOverride("panel", box);

		VBoxContainer layout = new();
		layout.AddThemeConstantOverride("separation", 4);
		AddChild(layout);

		HBoxContainer watching = Row(layout);
		watching.AddChild(MakeLabel("Watching:"));
		viewChoice = new OptionButton {
			FocusMode = FocusModeEnum.None,
			SizeFlagsHorizontal = SizeFlags.ExpandFill,
			TooltipText = "See everything, or only what one civilization sees. The advisors show that civilization too.",
		};
		viewChoice.AddThemeFontSizeOverride("font_size", 14);
		viewChoice.ItemSelected += index => game.WatchAs(index <= 0 || index > civs.Count ? null : civs[(int)index - 1]);
		watching.AddChild(viewChoice);

		HBoxContainer pace = Row(layout);
		pace.AddChild(MakeLabel("Pause every"));
		turns = new SpinBox {
			MinValue = 1,
			MaxValue = WatchPace.MaxTurnsBetweenPauses,
			Step = 1,
			Value = game.WatchPace.TurnsBetweenPauses,
			TooltipText = "Counted from the last pause. A change counts at once, even while the game plays on.",
		};
		turns.ValueChanged += value => game.WatchPace.TurnsBetweenPauses = (int)value;
		// Leaves the keys to the game again once the number is in.
		turns.GetLineEdit().TextSubmitted += _ => turns.GetLineEdit().ReleaseFocus();
		pace.AddChild(turns);
		pace.AddChild(MakeLabel("turns"));

		HBoxContainer play = Row(layout);
		playButton = new Button { FocusMode = FocusModeEnum.None, CustomMinimumSize = new Vector2(80, 0) };
		playButton.AddThemeFontSizeOverride("font_size", 14);
		playButton.Pressed += () => {
			// A number typed but not entered yet counts too.
			turns.Apply();
			turns.GetLineEdit().ReleaseFocus();
			game.PlayOrPauseWatching();
			sinceRefresh = RefreshInterval;
		};
		play.AddChild(playButton);
		status = MakeLabel("");
		play.AddChild(status);
	}

	private static HBoxContainer Row(VBoxContainer layout) {
		HBoxContainer row = new();
		row.AddThemeConstantOverride("separation", 6);
		layout.AddChild(row);
		return row;
	}

	private static Label MakeLabel(string text) {
		Label label = new() { Text = text, VerticalAlignment = VerticalAlignment.Center };
		label.AddThemeFontSizeOverride("font_size", 14);
		label.AddThemeColorOverride("font_color", TextColor);
		return label;
	}

	public override void _Process(double delta) {
		Visible = game.ShowsWatchPanel;
		sinceRefresh += delta;
		if (sinceRefresh < RefreshInterval) {
			return;
		}
		sinceRefresh = 0;
		EngineStorage.ReadGameData(Refresh);
	}

	private void Refresh(GameData gameData) {
		if (gameData == null) {
			return;
		}
		List<Player> playing = gameData.players.Where(p => !p.IsIndependent && !p.defeated).ToList();
		string now = string.Join(",", playing.Select(p => p.id.ToString()));
		if (now != shownCivs) {
			shownCivs = now;
			civs.Clear();
			viewChoice.Clear();
			viewChoice.AddItem("Everything (god view)");
			foreach (Player civ in playing) {
				civs.Add(civ.id);
				viewChoice.AddItem(AdvisorUtils.CivTitle(civ));
			}
			viewChoice.Selected = -1;
		}
		// Not found, for everything, is the first choice.
		int selected = civs.FindIndex(id => id == gameData.watchedAs) + 1;
		if (viewChoice.Selected != selected) {
			viewChoice.Select(selected);
		}

		bool paused = game.CurrentState == Game.GameState.PlayerTurn;
		playButton.Text = paused ? "Play" : "Pause";
		status.Text = paused ? $"Paused on turn {gameData.turn}"
			: game.WatchPace.PausesAt(gameData.turn + 1) ? $"Turn {gameData.turn}, pausing next turn"
			: $"Turn {gameData.turn}, to turn {game.WatchPace.NextPause}";
		// Stays in the corner: it grows left and down from there.
		OffsetLeft = OffsetRight;
		OffsetBottom = OffsetTop;
	}
}
