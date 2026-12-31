using System;
using System.Collections.Generic;
using System.Linq;
using C7.Textures;
using C7Engine;
using C7GameData;
using Godot;
using Rgb = C7GameData.ReplayMapRenderer.Rgb;

// The replay at the end of the game, Civ3's "SUMMARY REPLAY"
// (Conquests/Text/labels.txt; Civ3 FUN_004f9fb0 opens it after the end of
// game announcement): the game played back turn by turn on a map of the
// world, with each turn's events listed and the Histograph.
//
// What it plays, its words and its controls are Civ3 1.22's (FUN_00599d00,
// FUN_0059ba30): Rewind, Back One Turn, Stop, Play and Forward One Turn; a
// bar of the turns played; "View Histograph by" Power, Score, Culture and
// (with victory points) Victory Points; the list of events; and "Show event
// location", which stops at each event for a second to show it with a line
// to its place. A turn takes half a second at the speed of 1 (the screen's
// idle handler at 0x59aff0 waits 500 ms), and playing stops at the last one.
//
// The layout is our own, with Modern graphics or without: Civ3's is a
// 1024x768 page with a map of 426 by 202. This one fills the window, most of
// it the map (see ReplayMap); the bar and the Histograph are one timeline
// (see ReplayTimeline), beside them the civs' standings. It starts playing
// when it opens, at a speed that suits the length of the game.
public partial class ReplayView : Control {
	private const double TurnSeconds = 0.5, EventSeconds = 1.0;
	private static readonly int[] Speeds = [1, 2, 4, 8, 16];
	// The longest the whole game should take at the speed chosen for it.
	private const double PlaySeconds = 45;

	private ReplayPlayback playback;
	private ReplayPlayback.State state;
	// The last turn whose events have been played; one before the first
	// turn when nothing has.
	private int shownTurn;
	private bool playing;
	private double sinceStep;
	// What remains of the event box's second, during which playing waits.
	private double eventBoxLeft;
	private readonly Queue<ReplayEvent> eventsToShow = new();

	private Action onExit;
	private ulong shownAt;
	private const ulong InputGraceMsec = 300;

	// What is read from the game when the replay opens.
	private readonly Dictionary<string, Color> civColors = new();
	private readonly Dictionary<string, Player> civs = new();
	private readonly Dictionary<string, int> civIndexes = new();
	private readonly Dictionary<HistographReport.Measure, List<ReplayTimeline.Line>> lines = new();
	private int mapWidth = 1, mapHeight = 1, landTiles = 1;
	private float mapAspect = 2;
	private bool[] land = [];
	private readonly Dictionary<int, string> dates = new();

	private bool built;
	private Label title, outcome, date, turnCount;
	private Panel mapPanel, sidePanel;
	private ReplayMap map;
	private ReplayTimeline timeline;
	private ReplayStandings standings;
	private ScrollContainer standingsScroll;
	private Label eventsTitle;
	private RichTextLabel eventList;
	private HBoxContainer controls;
	private ReplayButton play;
	private OptionButton speed, measures;
	private CheckBox showLocation;
	private Button next;
	private PanelContainer eventBox;
	private Label eventBoxText;
	private Line2D eventLine;

	public ReplayView() {
		MouseFilter = MouseFilterEnum.Stop;
	}

	public override void _Ready() {
		SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
		AdvisorUtils.CreateUI(this, CreateUI);
		Resized += LayOut;
		VisibilityChanged += () => {
			if (!IsVisibleInTree()) {
				playing = false;
				Action exit = onExit;
				onExit = null;
				exit?.Invoke();
			}
		};
	}

	private void CreateUI() {
		ColorRect page = new() { Color = EndGameStyle.Page, MouseFilter = MouseFilterEnum.Ignore };
		page.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
		AddChild(page);

		title = EndGameStyle.MakeLabel("SUMMARY REPLAY", 22, EndGameStyle.Gold, bold: true);
		AddChild(title);
		outcome = EndGameStyle.MakeLabel("", 14, EndGameStyle.Quiet);
		AddChild(outcome);
		date = EndGameStyle.MakeLabel("", 22, EndGameStyle.Text, bold: true);
		date.HorizontalAlignment = HorizontalAlignment.Right;
		AddChild(date);
		turnCount = EndGameStyle.MakeLabel("", 14, EndGameStyle.Quiet);
		turnCount.HorizontalAlignment = HorizontalAlignment.Right;
		AddChild(turnCount);

		mapPanel = EndGameStyle.MakePanel();
		mapPanel.AddThemeStyleboxOverride("panel", EndGameStyle.Box(Color.Color8(18, 38, 62), EndGameStyle.Edge));
		AddChild(mapPanel);
		map = new ReplayMap { Describe = DescribeTile };
		AddChild(map);

		timeline = new ReplayTimeline { TurnPicked = PickTurn, DateOf = DateOf };
		AddChild(timeline);

		sidePanel = EndGameStyle.MakePanel();
		AddChild(sidePanel);
		standingsScroll = new ScrollContainer { HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
		standings = new ReplayStandings { SizeFlagsHorizontal = SizeFlags.ExpandFill };
		standingsScroll.AddChild(standings);
		AddChild(standingsScroll);
		eventsTitle = EndGameStyle.MakeLabel("Events", 13, EndGameStyle.Gold, bold: true);
		AddChild(eventsTitle);
		eventList = new RichTextLabel { ScrollFollowing = true, SelectionEnabled = false, FocusMode = FocusModeEnum.None };
		eventList.AddThemeFontOverride("normal_font", EndGameStyle.Regular);
		eventList.AddThemeFontSizeOverride("normal_font_size", 13);
		eventList.AddThemeColorOverride("default_color", EndGameStyle.Text);
		eventList.AddThemeConstantOverride("line_separation", 3);
		eventList.AddThemeStyleboxOverride("normal", new StyleBoxEmpty());
		AddChild(eventList);

		CreateControls();

		eventLine = new Line2D { Width = 2, DefaultColor = EndGameStyle.Gold, Visible = false };
		AddChild(eventLine);
		eventBox = new PanelContainer { Visible = false, MouseFilter = MouseFilterEnum.Ignore };
		eventBox.AddThemeStyleboxOverride("panel", EndGameStyle.Box(EndGameStyle.Page with { A = 0.94f }, EndGameStyle.Gold, 6, 10));
		eventBoxText = EndGameStyle.MakeLabel("", 15, EndGameStyle.Text);
		eventBoxText.AutowrapMode = TextServer.AutowrapMode.WordSmart;
		eventBoxText.CustomMinimumSize = new Vector2(EventBoxWidth - 22, 0);
		eventBox.AddChild(eventBoxText);
		AddChild(eventBox);

		built = true;
		LayOut();
	}

	private void CreateControls() {
		controls = new HBoxContainer();
		controls.AddThemeConstantOverride("separation", 6);
		AddChild(controls);

		void AddButton(ReplayButton button, Action pressed) {
			button.Pressed += pressed;
			controls.AddChild(button);
		}
		// labels.txt's names for them.
		AddButton(new ReplayButton(ReplayButton.Sign.Rewind, "Rewind"), Rewind);
		AddButton(new ReplayButton(ReplayButton.Sign.Back, "Back One Turn"), BackOneTurn);
		play = new ReplayButton(ReplayButton.Sign.Play, "Play");
		AddButton(play, PlayOrStop);
		AddButton(new ReplayButton(ReplayButton.Sign.Forward, "Forward One Turn"), ForwardOneTurn);

		speed = new OptionButton { TooltipText = "How fast the game is played back" };
		foreach (int times in Speeds) {
			speed.AddItem($"{times}×", times);
		}
		EndGameStyle.Dress(speed);
		controls.AddChild(speed);

		controls.AddChild(new Control { CustomMinimumSize = new Vector2(8, 0) });
		controls.AddChild(EndGameStyle.MakeLabel("View Histograph by", 14, EndGameStyle.Quiet));
		measures = new OptionButton();
		measures.ItemSelected += _ => ShowLines();
		EndGameStyle.Dress(measures);
		controls.AddChild(measures);

		controls.AddChild(new Control { CustomMinimumSize = new Vector2(8, 0) });
		showLocation = new CheckBox { Text = "Show event location", FocusMode = FocusModeEnum.None };
		showLocation.AddThemeFontOverride("font", EndGameStyle.Regular);
		showLocation.AddThemeFontSizeOverride("font_size", 14);
		foreach (string color in new[] { "font_color", "font_hover_color", "font_pressed_color", "font_hover_pressed_color" }) {
			showLocation.AddThemeColorOverride(color, EndGameStyle.Text);
		}
		showLocation.Toggled += on => {
			if (!on) {
				eventsToShow.Clear();
				HideEventBox();
			}
		};
		controls.AddChild(showLocation);

		controls.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill });
		// labels.txt's "Next".
		next = new Button { Text = "Next", CustomMinimumSize = new Vector2(110, 0) };
		EndGameStyle.Dress(next, prominent: true);
		next.Pressed += Leave;
		controls.AddChild(next);
	}

	// Gives the map all the window has room for: the full width beside the
	// standings, or if the window is too low for that, all the height the
	// rest can spare. What's left over goes to the timeline.
	private void LayOut() {
		if (!built || Size.X < 1 || Size.Y < 1) {
			return;
		}
		const float margin = 14, header = 56, controlsHeight = 36, leastTimeline = 130, mostTimeline = 260;
		float side = Mathf.Clamp(Size.X * 0.21f, 250, 400);
		float left = Size.X - side - 3 * margin;
		float room = Size.Y - header - controlsHeight - 3 * margin;
		float mapHeightAtMost = Math.Max(1, room - leastTimeline);
		float width = Math.Min(left, mapHeightAtMost * mapAspect);
		float height = width / mapAspect;
		float timelineHeight = Mathf.Clamp(room - height, leastTimeline, mostTimeline);
		float panelHeight = Math.Max(1, room - timelineHeight);

		void Place(Control control, float x, float y, float w, float h) {
			control.Position = new Vector2(x, y);
			control.Size = new Vector2(w, h);
		}
		Place(title, margin, 6, left / 2, 26);
		Place(outcome, margin, 31, left / 2, 20);
		Place(date, margin + left / 2, 6, left / 2, 26);
		Place(turnCount, margin + left / 2, 31, left / 2, 20);
		Place(mapPanel, margin, header, left, panelHeight);
		Place(map, Mathf.Round(margin + (left - width) / 2), Mathf.Round(header + (panelHeight - height) / 2), Mathf.Round(width), Mathf.Round(height));
		Place(timeline, margin, header + panelHeight + margin, left, timelineHeight);
		Place(controls, margin, Size.Y - margin - controlsHeight, Size.X - 2 * margin, controlsHeight);

		float sideX = 2 * margin + left, sideHeight = panelHeight + margin + timelineHeight;
		Place(sidePanel, sideX, header, side, sideHeight);
		float standingsHeight = Math.Min(standings.CustomMinimumSize.Y + 4, sideHeight * 0.5f);
		Place(standingsScroll, sideX + 8, header + 8, side - 16, standingsHeight);
		Place(eventsTitle, sideX + 12, header + 8 + standingsHeight + 4, side - 24, 22);
		float eventsTop = 8 + standingsHeight + 28;
		Place(eventList, sideX + 12, header + eventsTop, side - 20, Math.Max(1, sideHeight - eventsTop - 8));
		HideEventBox();
	}

	private void Leave() => Hide();

	// Every key is the replay's while it's up, so none reach the game
	// underneath. Space plays and stops rather than going on, as this page
	// has something to play.
	public override void _Input(InputEvent @event) {
		if (!IsVisibleInTree() || @event is not InputEventKey { Pressed: true } key) {
			return;
		}
		GetViewport().SetInputAsHandled();
		if (Time.GetTicksMsec() - shownAt < InputGraceMsec) {
			return;
		}
		switch (key.Keycode) {
			case Key.Enter or Key.KpEnter or Key.Escape when !key.Echo:
				Leave();
				break;
			case Key.Space when !key.Echo:
				PlayOrStop();
				break;
			case Key.Left:
				BackOneTurn();
				break;
			case Key.Right:
				ForwardOneTurn();
				break;
			case Key.Home:
				Rewind();
				break;
			case Key.End:
				if (playback != null) {
					PickTurn(playback.lastTurn);
				}
				break;
		}
	}

	// Opens the replay of the game; onExit runs once it is closed.
	public void ShowView(Action onExit) {
		this.onExit = onExit;
		shownAt = Time.GetTicksMsec();
		Show();
		if (!built) {
			return;
		}
		EngineStorage.ReadGameData(ReadGame);
		LayOut();
		ShowLines();
		int turns = playback.lastTurn - playback.firstTurn + 1;
		int suits = Array.FindIndex(Speeds, s => turns * TurnSeconds / s <= PlaySeconds);
		speed.Select(suits < 0 ? Speeds.Length - 1 : suits);
		GoTo(playback.firstTurn - 1);
		PlayOrStop();
	}

	private void ReadGame(GameData gameData) {
		playback = new ReplayPlayback(gameData.gameHistory, gameData.turn);
		civColors.Clear();
		civs.Clear();
		civIndexes.Clear();
		List<Rgb> colors = new();
		foreach (Player p in gameData.players) {
			string key = GameHistory.KeyOf(p);
			Color color = TextureLoader.LoadColor(p.GetPlayerColor());
			civs[key] = p;
			civColors[key] = color;
			civIndexes[key] = colors.Count;
			colors.Add(new Rgb((byte)color.R8, (byte)color.G8, (byte)color.B8));
		}
		outcome.Text = gameData.winner == null ? "" : $"Won by the {AdvisorUtils.CivName(gameData.winner)}";

		mapWidth = gameData.map.numTilesWide;
		mapHeight = gameData.map.numTilesTall;
		land = new bool[mapWidth * mapHeight];
		landTiles = 0;
		foreach (Tile t in gameData.map.tiles) {
			if (t.baseTerrainType?.IsWater == false && InMap(t.XCoordinate, t.YCoordinate)) {
				land[t.YCoordinate * mapWidth + t.XCoordinate] = true;
				++landTiles;
			}
		}
		landTiles = Math.Max(1, landTiles);
		ReplayMapRenderer renderer = new(gameData.map);
		mapAspect = renderer.Aspect;
		map.SetWorld(renderer, mapWidth, colors);

		dates.Clear();
		// The turn of each date, to place the Histograph's points, which are
		// kept by date.
		Dictionary<int, int> turnOfDate = new();
		TimeOptions time = gameData.timeOptions;
		for (int turn = playback.firstTurn; turn <= playback.lastTurn; ++turn) {
			dates[turn] = time.GetDisplayTime(turn);
			turnOfDate.TryAdd(time.GetRawNumber(turn), turn);
		}

		lines.Clear();
		measures.Clear();
		void AddMeasure(string label, HistographReport.Measure measure) {
			measures.AddItem(label, (int)measure);
			lines[measure] = HistographReport.AllSeries(gameData, measure, int.MaxValue)
				.Select(s => new ReplayTimeline.Line(
					civColors.GetValueOrDefault(GameHistory.KeyOf(s.player), Colors.White),
					s.points.Where(p => turnOfDate.ContainsKey(p.date)).Select(p => (turnOfDate[p.date], p.value)).ToList()))
				.ToList();
		}
		AddMeasure("Power", HistographReport.Measure.Power);
		AddMeasure("Score", HistographReport.Measure.Score);
		AddMeasure("Culture", HistographReport.Measure.Culture);
		if (gameData.victoryConditions?.VictoryLocations == true) {
			AddMeasure("Victory Points", HistographReport.Measure.VictoryPoints);
		}
		measures.Select(0);
		standings.SetRows(StandingsOf(new ReplayPlayback.State()));
	}

	private bool InMap(int x, int y) => x >= 0 && x < mapWidth && y >= 0 && y < mapHeight;

	private string DateOf(int turn) => dates.TryGetValue(turn, out string d) ? d : turn.ToString();

	private void ShowLines() {
		if (playback != null && lines.TryGetValue((HistographReport.Measure)measures.GetSelectedId(), out List<ReplayTimeline.Line> shown)) {
			timeline.SetLines(shown, playback.firstTurn, playback.lastTurn);
		}
	}

	private void Rewind() {
		if (playback != null) {
			SetPlaying(false);
			GoTo(playback.firstTurn - 1);
		}
	}

	private void SetPlaying(bool on) {
		playing = on;
		sinceStep = 0;
		play.Show(on ? ReplayButton.Sign.Stop : ReplayButton.Sign.Play, on ? "Stop" : "Play");
	}

	private void PlayOrStop() {
		if (playback == null) {
			return;
		}
		if (!playing && shownTurn >= playback.lastTurn) {
			GoTo(playback.firstTurn - 1);
		}
		SetPlaying(!playing);
	}

	private void BackOneTurn() {
		if (playback != null) {
			SetPlaying(false);
			GoTo(Math.Max(playback.firstTurn - 1, shownTurn - 1));
		}
	}

	private void ForwardOneTurn() {
		if (playback != null) {
			SetPlaying(false);
			PlayOn(1);
		}
	}

	// A turn picked on the timeline. Playing goes on from there.
	private void PickTurn(int turn) {
		if (playback != null && turn != shownTurn) {
			GoTo(turn);
		}
	}

	// Plays the events of the next turns.
	private void PlayOn(int turns) {
		int turn = Math.Min(shownTurn + turns, playback.lastTurn);
		if (turn > shownTurn) {
			shownTurn = turn;
			foreach (ReplayEvent e in playback.Advance(state, turn)) {
				if (!ReplayPlayback.IsListed(e.Type)) {
					continue;
				}
				AddEventLine(e);
				map.AddRing(e.X, e.Y, RingColor(e));
				if (showLocation.ButtonPressed) {
					eventsToShow.Enqueue(e);
				}
			}
			Redraw();
		}
		if (shownTurn >= playback.lastTurn) {
			SetPlaying(false);
		}
	}

	private Color RingColor(ReplayEvent e) => e.Type switch {
		ReplayEventType.CityDestroyed or ReplayEventType.CityDestroyedOwnerKeepsTile or ReplayEventType.KingKilled => Color.Color8(255, 90, 70),
		ReplayEventType.CityFounded or ReplayEventType.CityCaptured => (e.Civ == null ? Colors.White : civColors.GetValueOrDefault(e.Civ, Colors.White)).Lightened(0.35f),
		_ => Color.Color8(255, 214, 110),
	};

	// Shows the world after the given turn, without playing it.
	private void GoTo(int turn) {
		eventsToShow.Clear();
		HideEventBox();
		map.ClearRings();
		shownTurn = turn;
		state = playback.StateAt(turn);
		eventList.Clear();
		foreach (ReplayEvent e in state.listed) {
			AddEventLine(e);
		}
		Redraw();
	}

	public override void _Process(double delta) {
		if (!IsVisibleInTree() || playback == null || state == null) {
			return;
		}
		if (eventBoxLeft > 0) {
			eventBoxLeft -= delta;
			if (eventBoxLeft <= 0) {
				HideEventBox();
			}
			return;
		}
		if (eventsToShow.Count > 0) {
			ShowEventBox(eventsToShow.Dequeue());
			return;
		}
		if (!playing) {
			return;
		}
		sinceStep += delta;
		double turnSeconds = TurnSeconds / Math.Max(1, speed.GetSelectedId());
		if (sinceStep >= turnSeconds) {
			int turns = (int)(sinceStep / turnSeconds);
			sinceStep -= turns * turnSeconds;
			// One at a time with the events shown, so none is passed over; and
			// no great leap after a moment the game was held up.
			PlayOn(showLocation.ButtonPressed ? 1 : Math.Min(turns, 4));
		}
	}

	private void Redraw() {
		int turn = Math.Max(shownTurn, playback.firstTurn);
		date.Text = $"Current Date: {DateOf(turn)}";
		turnCount.Text = $"Turn {turn} of {playback.lastTurn}";
		timeline.ShowTurn(shownTurn);
		standings.SetRows(StandingsOf(state));

		int[] owners = new int[mapWidth * mapHeight];
		Array.Fill(owners, -1);
		foreach (((int x, int y), string owner) in state.owners) {
			if (InMap(x, y) && civIndexes.TryGetValue(owner, out int index)) {
				owners[y * mapWidth + x] = index;
			}
		}
		List<ReplayMap.City> cities = state.cities.Select(c => new ReplayMap.City(c.Key.x, c.Key.y, c.Value,
			state.owners.TryGetValue(c.Key, out string owner) ? civColors.GetValueOrDefault(owner, Colors.White) : Colors.White)).ToList();
		map.ShowTurn(owners, cities);
	}

	private IEnumerable<ReplayStandings.Row> StandingsOf(ReplayPlayback.State at) {
		Dictionary<string, (int tiles, int land)> held = new();
		foreach (((int x, int y), string owner) in at.owners) {
			(int tiles, int onLand) = held.GetValueOrDefault(owner);
			held[owner] = (tiles + 1, onLand + (InMap(x, y) && land[y * mapWidth + x] ? 1 : 0));
		}
		Dictionary<string, int> cities = new();
		foreach ((int x, int y) in at.cities.Keys) {
			if (at.owners.TryGetValue((x, y), out string owner)) {
				cities[owner] = cities.GetValueOrDefault(owner) + 1;
			}
		}
		return civs.Where(c => !c.Value.IsIndependent).Select(c => {
			(int tiles, int onLand) = held.GetValueOrDefault(c.Key);
			return new ReplayStandings.Row(AdvisorUtils.CivTitle(c.Value), civColors[c.Key], cities.GetValueOrDefault(c.Key), tiles,
				(float)onLand / landTiles);
		});
	}

	// A line of the list, with a patch of the civ's color before it. The
	// newest is at the bottom, kept in view.
	private void AddEventLine(ReplayEvent e) {
		if (e.Civ != null && civColors.TryGetValue(e.Civ, out Color color)) {
			eventList.PushBgcolor(color);
			eventList.AddText("\u00a0\u00a0");
			eventList.Pop();
			eventList.AddText(" ");
		}
		eventList.AddText(Describe(e) + "\n");
	}

	// The city or the owner of a tile, for the map's tooltip.
	private string DescribeTile(int x, int y) {
		if (state == null) {
			return null;
		}
		string owner = state.owners.TryGetValue((x, y), out string key) && civs.TryGetValue(key, out Player civ) ? AdvisorUtils.CivTitle(civ) : null;
		if (!state.cities.TryGetValue((x, y), out string city)) {
			return owner;
		}
		return owner == null ? city : $"{city} ({owner})";
	}

	private string CivNoun(string key) => key != null && civs.TryGetValue(key, out Player p) ? AdvisorUtils.CivName(p) : "";
	private string CivName(string key) => key != null && civs.TryGetValue(key, out Player p) ? p.civilization?.name ?? AdvisorUtils.CivName(p) : "";

	// The event's line of the list, in the wording of Civ3's labels.txt
	// that Civ3 FUN_0059be00 picks for it.
	private string Describe(ReplayEvent e) {
		string date = DateOf(e.Turn);
		string text = e.Text ?? "";
		return e.Type switch {
			ReplayEventType.CityFounded => $"{text} founded in {date}",
			ReplayEventType.CityDestroyed or ReplayEventType.CityDestroyedOwnerKeepsTile => $"{text} destroyed in {date}",
			ReplayEventType.CityCaptured => $"{text} captured in {date}",
			ReplayEventType.WonderBuilt => $"{text} created in {date}",
			ReplayEventType.KingKilled => $"{text} of the {CivNoun(e.Civ)} killed in {date}",
			ReplayEventType.PrincessCaptured => $"{CivNoun(e.Civ)} capture a princess in {date}",
			ReplayEventType.PrincessPickedUp => $"{CivNoun(e.Civ)} pick up a princess in {date}",
			ReplayEventType.PrincessRescued => $"Princess of {CivName(e.Civ)} rescued in {date}",
			ReplayEventType.VictoryLocationSecured => $"Victory point location secured by {CivName(e.Civ)} in {date}",
			ReplayEventType.VictoryLocationLost => $"Victory point location lost by {CivName(e.Civ)} in {date}",
			ReplayEventType.GreatLeader => $"A great event for {CivName(e.Civ)} has produced the Great Leader, {text}, in {date}",
			ReplayEventType.GoldenAge => $"{CivName(e.Civ)} enters a Golden Age in {date}",
			_ => text,
		};
	}

	private const float EventBoxWidth = 320;

	// The event's box (script.txt's REPLAY_WIN, "$String0."), in the upper
	// corner of the map on the side away from the event, with a line from it
	// to the event's place.
	private void ShowEventBox(ReplayEvent e) {
		eventBoxText.Text = Describe(e) + ".";
		Vector2 at = map.Position + map.PointOf(e.X, e.Y);
		bool onLeft = at.X > map.Position.X + map.Size.X / 2;
		eventBox.Size = new Vector2(EventBoxWidth, 0);
		eventBox.Position = new Vector2(onLeft ? mapPanel.Position.X + 12 : mapPanel.Position.X + mapPanel.Size.X - EventBoxWidth - 12, mapPanel.Position.Y + 12);
		eventLine.Points = [eventBox.Position + new Vector2(onLeft ? EventBoxWidth : 0, 20), at];
		eventBox.Visible = true;
		eventLine.Visible = true;
		eventBoxLeft = EventSeconds;
	}

	private void HideEventBox() {
		eventBoxLeft = 0;
		if (eventBox != null) {
			eventBox.Visible = false;
			eventLine.Visible = false;
		}
	}
}

// A button of the replay's, with its sign drawn on it.
public partial class ReplayButton : Button {
	public enum Sign { Rewind, Back, Play, Stop, Forward }

	private Sign sign;

	public ReplayButton() { }

	public ReplayButton(Sign sign, string name) {
		CustomMinimumSize = new Vector2(44, 36);
		EndGameStyle.Dress(this);
		Show(sign, name);
	}

	public void Show(Sign sign, string name) {
		this.sign = sign;
		TooltipText = name;
		QueueRedraw();
	}

	public override void _Draw() {
		Vector2 c = Size / 2;
		Color ink = EndGameStyle.Text;
		void Triangle(float x, float width) => DrawColoredPolygon([c + new Vector2(x, -7), c + new Vector2(x + width, 0), c + new Vector2(x, 7)], ink);
		void Bar(float x) => DrawRect(new Rect2(c + new Vector2(x, -7), new Vector2(3, 14)), ink);
		switch (sign) {
			case Sign.Rewind:
				Bar(-10);
				Triangle(1, -8);
				Triangle(9, -8);
				break;
			case Sign.Back:
				Triangle(3, -10);
				Bar(5);
				break;
			case Sign.Play:
				Triangle(-5, 12);
				break;
			case Sign.Stop:
				DrawRect(new Rect2(c - new Vector2(6, 6), new Vector2(12, 12)), ink);
				break;
			case Sign.Forward:
				Bar(-8);
				Triangle(-3, 10);
				break;
		}
	}
}
