using Godot;
using Serilog;
using C7Engine;

/**
 * Handles managing the advisor screens.
 * Showing them, hiding them... maybe some other things eventually.
 * This is part of the effort to de-centralize from Game.cs and be more event driven.
 */
public partial class GameViews : CenterContainer {
	private ILogger log = LogManager.ForContext<GameViews>();

	[Export] public WondersView wondersView;
	[Export] public VictoryStatusView victoryStatusView;
	[Export] public PalaceView palaceView;
	[Export] public SpaceRaceView spaceRaceView;
	[Export] public DemographicsView demographicsView;

	// Reached from the Victory Status screen rather than by a key of its own.
	private HistographView histographView;
	// Shown at the end of the game (see ReplayView).
	private ReplayView replayView;
	// Reached from the Histograph's "Show" list.
	public StatisticsView statisticsView { get; private set; }
	// The game view name that shows the statistics screen (the info box's
	// G button; no key of its own).
	public const string ShowStatisticsView = "show_statistics_view";

	public override void _Ready() {
		histographView = new HistographView { Name = "HistographView", Visible = false };
		AddChild(histographView);
		replayView = new ReplayView { Name = "ReplayView", Visible = false };
		// It fills the window, over the toolbar and all else of the game's, so
		// it has a layer of its own; it and this show and hide together. This
		// is hidden before what comes after the replay is run (see
		// ReplayView's own handler, added later).
		replayView.VisibilityChanged += () => {
			if (!replayView.Visible) {
				Hide();
			}
		};
		VisibilityChanged += () => {
			if (!Visible) {
				replayView.Hide();
			}
		};
		CanvasLayer replayLayer = new() { Name = "ReplayLayer", Layer = EndOfGame.ScreenLayer };
		replayLayer.AddChild(replayView);
		AddChild(replayLayer);
		statisticsView = new StatisticsView { Name = "StatisticsView", Visible = false };
		AddChild(statisticsView);
		Hide();
	}

	// Switches between the Victory Status screen and the Histograph.
	public void ShowHistograph() {
		HideGameViews();
		histographView.ShowView();
		Show();
	}

	// The statistics screen (see StatisticsView).
	public void ShowStatistics() {
		HideGameViews();
		statisticsView.ShowView();
		Show();
	}

	// Shows the game's replay; onExit runs once it is closed.
	public void ShowReplay(System.Action onExit) {
		HideGameViews();
		Show();
		replayView.ShowView(onExit);
	}

	public void ShowVictoryStatus() {
		HideGameViews();
		victoryStatusView.ShowView();
		Show();
	}

	private void OnShowSpecificAdvisor(string advisor) {
		HideGameViews();
		Hide();
	}

	private void OnShowGameView(string gameView) {
		log.Information("Showing {GameView}", gameView);
		HideGameViews();
		latest = gameView;

		// As with the advisors, a view that fails to fill itself in is still
		// shown, and the failure logged to the game's log rather than only to
		// Godot's own (owner's report, 2026-10-12).
		try {
			ShowGameViewScreen(gameView);
		} catch (System.Exception e) {
			log.Error(e, "Couldn't fill in {GameView}", gameView);
		}

		Show();
	}

	// Fills in the view on show again, as for another civilization being
	// watched.
	public void Refresh() {
		if (Visible && latest != null) {
			OnShowGameView(latest);
		}
	}

	private string latest;

	private void ShowGameViewScreen(string gameView) {
		switch (gameView) {
			case C7Action.ShowWondersView:
				wondersView.ShowView();
				break;
			case C7Action.ShowVictoryStatusView:
				victoryStatusView.ShowView();
				break;
			case C7Action.ShowPalaceView:
				palaceView.ShowView();
				break;
			case C7Action.ShowSpaceRaceView:
				spaceRaceView.ShowView();
				break;
			case C7Action.ShowDemographicsView:
				demographicsView.ShowView();
				break;
			case ShowStatisticsView:
				statisticsView.ShowView();
				break;
			default:
				log.Warning("Unknown game view: " + gameView);
				break;
		}
	}

	private void HideGameViews() {
		latest = null;
		wondersView.Hide();
		victoryStatusView.Hide();
		palaceView.Hide();
		spaceRaceView.Hide();
		demographicsView.Hide();
		histographView?.Hide();
		replayView?.Hide();
		statisticsView?.Hide();
	}
}
