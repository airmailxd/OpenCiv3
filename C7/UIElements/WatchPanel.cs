using System.Collections.Generic;
using System.Linq;
using C7Engine;
using C7GameData;
using Godot;

// The controls of someone watching the AIs play (observer mode), in the top
// right corner under the toolbar: whose eyes to see the game through, how
// many turns to play between pauses, and pausing or playing on. All of it
// works while the game plays on, and over the advisors, which then show the
// civilization chosen. Where the window has no room beside them, only the
// choice of civilization shows, at the foot of their page.
public partial class WatchPanel : PanelContainer {
	// How often what it shows is read again, in seconds.
	private const double RefreshInterval = 0.1;

	private static readonly Color PanelColor = new(0.80f, 0.76f, 0.58f);
	private static readonly Color BorderColor = new(0.30f, 0.26f, 0.16f);
	private static readonly Color TextColor = new(0.10f, 0.08f, 0.04f);

	// The panel on the screen, for others in the same corner to make room;
	// null when no game is being watched.
	public static WatchPanel Current { get; private set; }

	// The page of the advisors and reports, in the middle of the window, and
	// how far from its right edge the choice at its foot ends, between the
	// button that closes the page and the one to the next page.
	private static readonly Vector2 PageSize = new(1024, 768);
	private const float FootRight = 72;
	private const float FootBottom = 6;

	// Under the toolbar.
	private const float Top = 48;

	private readonly Game game;
	private Label watchingLabel;
	private Control pace;
	private Control play;
	private bool atFoot;
	private Vector2 fullSize;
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
		watchingLabel = MakeLabel("Watching:");
		watching.AddChild(watchingLabel);
		viewChoice = new OptionButton {
			FocusMode = FocusModeEnum.None,
			SizeFlagsHorizontal = SizeFlags.ExpandFill,
			TooltipText = "See everything, or only what one civilization sees. The advisors show that civilization too.",
		};
		viewChoice.AddThemeFontSizeOverride("font_size", 14);
		viewChoice.ItemSelected += index => game.WatchAs(index <= 0 || index > civs.Count ? null : civs[(int)index - 1]);
		watching.AddChild(viewChoice);

		pace = Row(layout);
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

		play = Row(layout);
		playButton = new Button { FocusMode = FocusModeEnum.None, CustomMinimumSize = new Vector2(80, 0) };
		playButton.AddThemeFontSizeOverride("font_size", 14);
		playButton.AddThemeStyleboxOverride("normal", ButtonBox(new Color(0.98f, 0.94f, 0.82f)));
		playButton.AddThemeStyleboxOverride("hover", ButtonBox(new Color(1.00f, 0.85f, 0.60f)));
		playButton.AddThemeStyleboxOverride("pressed", ButtonBox(new Color(0.88f, 0.72f, 0.46f)));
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

	private static StyleBoxFlat ButtonBox(Color color) {
		StyleBoxFlat box = new() { BgColor = color, BorderColor = BorderColor };
		box.SetBorderWidthAll(1);
		box.SetCornerRadiusAll(3);
		return box;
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
		Place();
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
	}

	private void Place() {
		if (!atFoot) {
			fullSize = GetCombinedMinimumSize();
		}
		Vector2 window = GetViewportRect().Size;
		Rect2 page = new((window - PageSize) / 2, PageSize);
		Rect2 corner = new(window.X - fullSize.X, Top, fullSize);
		atFoot = game.ShowsAdvisorOrReport && corner.Intersects(page);
		watchingLabel.Visible = pace.Visible = play.Visible = !atFoot;
		// It grows left and down from the top right corner of its place.
		Vector2 at = atFoot
			? new Vector2(page.End.X - FootRight - window.X, page.End.Y - FootBottom - GetCombinedMinimumSize().Y)
			: new Vector2(0, Top);
		OffsetLeft = OffsetRight = at.X;
		OffsetTop = OffsetBottom = at.Y;
	}
}
