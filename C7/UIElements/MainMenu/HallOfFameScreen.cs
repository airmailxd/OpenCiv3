using System;
using System.Collections.Generic;
using C7GameData;
using Godot;

// Civ3's Hall of Fame, from the main menu: the games played to the end on
// this computer, best score first. Its wording is Civ3's (labels.txt,
// #HALL_OF_FAME_WIN), but for the Date column, which is ours.
public partial class HallOfFameScreen : Control {
	// Where the Hall of Fame is kept.
	public const string FilePath = "user://" + HallOfFame.FileName;

	public static string GlobalPath => ProjectSettings.GlobalizePath(FilePath);

	public event Action Closed;

	// Shown as the last page of the end of the game (see EndOfGame), rather
	// than from the main menu: a click anywhere on it, Enter or Space goes
	// on, as on the pages before it, and its button says Next.
	public bool EndOfGame { get; init; }

	// The game just finished, whose row is picked out at the end of the
	// game, or null.
	public static HallOfFameEntry JustPlayed { get; set; }

	// With Modern graphics, and always in standalone mode, the list is on a
	// dark page as the replay is, rather than on Civ3's art.
	private readonly bool modern = VictoryScreen.UsesOwnArt;
	private Color Ink => modern ? EndGameStyle.Text : Colors.Black;
	private Control _screen;

	// Clicks and keys this soon after the screen opens are the ones that
	// opened it.
	private const ulong InputGraceMsec = 300;
	private ulong openedAt;
	private bool closed;

	private OptionButton _leaderChoice;
	private VBoxContainer _rows;
	private List<HallOfFameEntry> _entries = [];

	// The columns: their heading, width and alignment.
	private static readonly (string heading, float width, HorizontalAlignment align)[] Columns = [
		("Rank", 50, HorizontalAlignment.Center),
		("Score", 60, HorizontalAlignment.Right),
		("Name", 120, HorizontalAlignment.Left),
		("Civilization", 105, HorizontalAlignment.Left),
		("Difficulty", 80, HorizontalAlignment.Left),
		("Victory Type", 135, HorizontalAlignment.Left),
		("Date", 90, HorizontalAlignment.Left),
	];

	// Where the list is on the background (Civ3's
	// hall_o_fame_background.pcx), inside its scalloped border.
	private static readonly Rect2 ListArea = new(165, 264, 700, 400);

	public HallOfFameScreen() {
		MouseFilter = MouseFilterEnum.Stop;
	}

	public override void _Ready() {
		SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

		ColorRect dimmer = new() {
			Color = modern ? EndGameStyle.Page : new Color(0, 0, 0, 0.75f),
			MouseFilter = MouseFilterEnum.Ignore,
		};
		dimmer.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
		AddChild(dimmer);

		// The screen is laid out as Civ3's 1024x768, and drawn as large as
		// the window has room for.
		Control screen = new() { Size = new Vector2(1024, 768) };
		_screen = screen;
		AddChild(screen);
		Resized += FitScreen;
		FitScreen();
		openedAt = Time.GetTicksMsec();
		if (EndOfGame) {
			screen.GuiInput += @event => {
				if (@event is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true } && TakesInput) {
					screen.AcceptEvent();
					Close();
				}
			};
		}

		ImageTexture art = modern ? null : TextureLoader.TryLoad("screens.hall_of_fame.background");
		if (modern) {
			AddModernPage(screen);
		} else if (art != null) {
			screen.AddChild(new TextureRect { Texture = art });
		} else {
			// Without Civ3's art, a parchment in a frame.
			screen.AddChild(new ColorRect { Color = Color.Color8(196, 180, 140), Size = new Vector2(1024, 768), MouseFilter = MouseFilterEnum.Pass });
			screen.AddChild(new ColorRect { Color = Color.Color8(240, 226, 190), Position = new Vector2(140, 60), Size = new Vector2(744, 630), MouseFilter = MouseFilterEnum.Pass });
		}

		Label title = MakeLabel("HALL OF FAME", 28, 1024, HorizontalAlignment.Center);
		title.Position = new Vector2(0, modern ? 48 : 8);
		if (modern) {
			title.AddThemeColorOverride("font_color", EndGameStyle.Gold);
		}
		screen.AddChild(title);

		HBoxContainer filter = new() { Position = new Vector2(175, 130) };
		filter.AddThemeConstantOverride("separation", 8);
		filter.AddChild(MakeLabel("List high scores for:", 15));
		_leaderChoice = new OptionButton { CustomMinimumSize = new Vector2(220, 0) };
		_leaderChoice.ItemSelected += _ => Fill();
		filter.AddChild(_leaderChoice);
		if (modern) {
			EndGameStyle.Dress(_leaderChoice);
		}
		screen.AddChild(filter);

		// The headings, in the band across the background.
		HBoxContainer headings = MakeRow(Columns, c => c.heading, 14);
		headings.Position = new Vector2(ListArea.Position.X, 218);
		if (modern) {
			foreach (Node heading in headings.GetChildren()) {
				(heading as Label)?.AddThemeColorOverride("font_color", EndGameStyle.Gold);
			}
		}
		screen.AddChild(headings);

		ScrollContainer scroll = new() {
			Position = ListArea.Position,
			Size = ListArea.Size,
			HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
			// A click on the list goes on too, at the end of the game.
			MouseFilter = EndOfGame ? MouseFilterEnum.Pass : MouseFilterEnum.Stop,
		};
		_rows = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
		_rows.AddThemeConstantOverride("separation", 4);
		scroll.AddChild(_rows);
		screen.AddChild(scroll);

		Button exit = new() {
			Text = EndOfGame ? "Next  ▸" : "Exit",
			Position = new Vector2(472, 700),
			CustomMinimumSize = new Vector2(80, 30),
			FocusMode = EndOfGame ? FocusModeEnum.None : FocusModeEnum.All,
		};
		if (modern) {
			exit.Text = EndOfGame ? "Next" : "Exit";
			exit.Position = new Vector2(457, 696);
			exit.CustomMinimumSize = new Vector2(110, 36);
			EndGameStyle.Dress(exit, prominent: true);
		}
		exit.Pressed += Close;
		screen.AddChild(exit);

		_entries = HallOfFame.Load(GlobalPath);
		_leaderChoice.AddItem(HallOfFame.Everyone);
		foreach (string leader in HallOfFame.Leaders(_entries)) {
			_leaderChoice.AddItem(leader);
		}
		Fill();
	}

	private void FitScreen() {
		Vector2 full = new(1024, 768);
		float scale = Math.Max(0.1f, Math.Min(Size.X / full.X, Size.Y / full.Y));
		_screen.Scale = new Vector2(scale, scale);
		_screen.Position = ((Size - full * scale) / 2).Round();
	}

	// The panel the list is on, with a band for the headings.
	private static void AddModernPage(Control screen) {
		Panel panel = EndGameStyle.MakePanel();
		panel.Position = new Vector2(140, 110);
		panel.Size = new Vector2(744, 568);
		screen.AddChild(panel);
		screen.AddChild(new ColorRect {
			Color = EndGameStyle.Page,
			Position = new Vector2(141, 208),
			Size = new Vector2(742, 42),
			MouseFilter = MouseFilterEnum.Ignore,
		});
	}

	public override void _UnhandledInput(InputEvent @event) {
		if (@event is InputEventKey { Pressed: true } key
				&& (key.Keycode == Key.Escape || (EndOfGame && key.Keycode is Key.Enter or Key.KpEnter or Key.Space))) {
			GetViewport().SetInputAsHandled();
			if (key.Keycode == Key.Escape || TakesInput) {
				Close();
			}
		}
	}

	private bool TakesInput => !closed && Time.GetTicksMsec() - openedAt >= InputGraceMsec;

	private void Close() {
		if (closed) {
			return;
		}
		closed = true;
		if (EndOfGame) {
			// What comes next (the game over question, or the main menu)
			// comes once this frame is done with, so the key that closed
			// this doesn't also answer it.
			Action whenClosed = Closed;
			Callable.From(() => whenClosed?.Invoke()).CallDeferred();
		} else {
			Closed?.Invoke();
		}
		QueueFree();
	}

	private void Fill() {
		foreach (Node child in _rows.GetChildren()) {
			_rows.RemoveChild(child);
			child.QueueFree();
		}
		string leader = _leaderChoice.Selected <= 0 ? HallOfFame.Everyone : _leaderChoice.GetItemText(_leaderChoice.Selected);
		List<(int rank, HallOfFameEntry entry)> ranked = HallOfFame.Ranked(_entries, leader);
		if (ranked.Count == 0) {
			_rows.AddChild(MakeLabel("None", 14, ListArea.Size.X, HorizontalAlignment.Center));
			return;
		}
		foreach ((int rank, HallOfFameEntry entry) in ranked) {
			string[] cells = [
				rank.ToString(), entry.Score.ToString(), entry.Leader, entry.Civilization,
				entry.Difficulty, entry.Outcome, entry.RecordedAt.ToLocalTime().ToString("yyyy-MM-dd"),
			];
			int column = 0;
			HBoxContainer row = MakeRow(Columns, _ => cells[column++], 13);
			row.TooltipText = string.IsNullOrEmpty(entry.GameDate)
				? $"Turn {entry.Turn}"
				: $"Turn {entry.Turn}, {entry.GameDate}" + (entry.Winner.Length > 0 && !entry.Won ? $". Won by the {entry.Winner}." : "");
			row.MouseFilter = MouseFilterEnum.Pass;
			if (EndOfGame && JustPlayed != null && HallOfFame.IsSameGame(entry, JustPlayed)) {
				PickOut(row);
			}
			_rows.AddChild(row);
		}
	}

	// Marks the row of the game just finished, and brings it into view.
	private void PickOut(HBoxContainer row) {
		row.Draw += () => row.DrawRect(new Rect2(-4, -1, row.Size.X + 4, row.Size.Y + 2),
			modern ? EndGameStyle.Gold with { A = 0.28f } : new Color(0.75f, 0.5f, 0.1f, 0.35f));
		// Once the rows have their places, a frame from now.
		GetTree().Connect(SceneTree.SignalName.ProcessFrame, Callable.From(() => {
			if (IsInstanceValid(row) && row.IsInsideTree() && row.GetParent()?.GetParent() is ScrollContainer scroll) {
				scroll.EnsureControlVisible(row);
			}
		}), (uint)ConnectFlags.OneShot);
	}

	private HBoxContainer MakeRow((string heading, float width, HorizontalAlignment align)[] columns,
			Func<(string heading, float width, HorizontalAlignment align), string> text, int fontSize) {
		HBoxContainer row = new();
		row.AddThemeConstantOverride("separation", 10);
		foreach (var column in columns) {
			Label label = MakeLabel(text(column), fontSize, column.width, column.align);
			label.MouseFilter = MouseFilterEnum.Pass;
			row.AddChild(label);
		}
		return row;
	}

	private Label MakeLabel(string text, int fontSize, float width = 0, HorizontalAlignment align = HorizontalAlignment.Left) {
		Label label = new() {
			Text = text,
			HorizontalAlignment = align,
			ClipText = width > 0,
			TextOverrunBehavior = width > 0 ? TextServer.OverrunBehavior.TrimEllipsis : TextServer.OverrunBehavior.NoTrimming,
			CustomMinimumSize = new Vector2(width, 0),
		};
		label.AddThemeFontSizeOverride("font_size", fontSize);
		label.AddThemeColorOverride("font_color", Ink);
		return label;
	}
}
