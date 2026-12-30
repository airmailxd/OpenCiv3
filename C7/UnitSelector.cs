using C7Engine;
using C7GameData;
using Godot;
using Serilog;
using static Game;

/* This class controls the unit selection during the player turn.  It
   handles automatic unit selection in the _Process method, and
   provides methods (SetSelectedUnit, SetNextUnit) for manual
   selection. */
[GlobalClass]
public partial class UnitSelector : Node {
	private ILogger log = LogManager.ForContext<UnitSelector>();

	[Signal] public delegate void NewAutoselectedUnitEventHandler();
	[Signal] public delegate void NoMoreAutoselectableUnitsEventHandler();

	[Export] private Game game;

	//The selected unit.  May be changed by clicking on a unit or the next unit being auto-selected after orders are given for the current one.
	public MapUnit CurrentlySelectedUnit { get; private set; } = MapUnit.NONE;

	// Normally if the currently selected unit (CSU) becomes fortified, we advance to the next autoselected unit. If this flag is set, we won't do
	// that. This is useful so that the unit autoselector can be prevented from interfering with the player selecting fortified units.
	private bool KeepCSUWhenFortified = false;

	private bool NoMoreAutoselectableUnitsEmitted = false;

	// The stack the selected unit was in when it was selected, and its type.
	// The rest of that stack is selected next, so a stack is given its orders
	// back to back.
	private Tile previousStack = null;
	private UnitPrototype previousType = null;

	public override void _Ready() {
		game.PlayerTurnEnd += () => {
			StartOver();
		};
	}

	// Forgets the selection, as when the user goes from playing to watching
	// or back.
	public void StartOver() {
		game.LeaveUnitOrderModes();
		NoMoreAutoselectableUnitsEmitted = false;
		CurrentlySelectedUnit = MapUnit.NONE;
		previousStack = null;
		previousType = null;
	}

	public override void _Process(double delta) {
		if (game.CurrentState != GameState.PlayerTurn) return;
		if (NoMoreAutoselectableUnitsEmitted) return;
		// Selecting a unit wakes it and stops its orders, so someone only
		// watching selects none.
		if (WatchingAiGame) {
			NoMoreAutoselectableUnitsEmitted = true;
			EmitSignal(SignalName.NoMoreAutoselectableUnits);
			return;
		}
		if (EngineStorage.HasPendingAnimations()) return;
		if (game.IsChoosingProduction) return;

		// If no unit is selected, move to the next one
		if (CurrentlySelectedUnit == MapUnit.NONE) {
			SetNextUnit();
			return;
		}

		// If the selected unit is unfortified, prepare to autoselect the next one if it becomes fortified
		if (!CurrentlySelectedUnit.isFortified)
			KeepCSUWhenFortified = false;

		if (ShouldSkipUnit(CurrentlySelectedUnit))
			SetNextUnit();
	}

	// Finds the selected unit again after a LAN client replaced its game data
	// with the host's latest snapshot.
	public void RefreshAfterGameReplaced() {
		if (CurrentlySelectedUnit == MapUnit.NONE) {
			// What changed may have been told before the snapshot came.
			if (NoMoreAutoselectableUnitsEmitted) {
				foreach (MapUnit u in EngineStorage.gameData.GetUIControllerPlayer()?.units ?? []) {
					NoteUnitChanged(u);
				}
			}
			return;
		}
		MapUnit unit = EngineStorage.gameData.GetUnit(CurrentlySelectedUnit.id);
		if (unit != null && !IsOurs(unit)) {
			unit = null;
		}
		CurrentlySelectedUnit = unit ?? MapUnit.NONE;
		if (unit != null) {
			EmitSignal(SignalName.NewAutoselectedUnit, new ParameterWrapper<MapUnit>(unit));
		}
	}

	// Goes back to selecting units if none needed orders but this one now
	// does, such as one that reached the end of its path with moves to spare
	// or a worker taken off its job.
	public void NoteUnitChanged(MapUnit unit) {
		if (NoMoreAutoselectableUnitsEmitted && UnitInteractions.NeedsOrders(unit)) {
			NoMoreAutoselectableUnitsEmitted = false;
		}
	}

	private static bool IsOurs(MapUnit unit) => unit.owner?.id == EngineStorage.uiControllerID;

	private bool ShouldSkipUnit(MapUnit unit) {
		// Captured, or traded away, while it was selected.
		if (!IsOurs(unit)) {
			return true;
		}

		bool outOfMovesOrDead = !unit.movementPoints.canMove || unit.hitPointsRemaining <= 0;
		bool notAttentionWorthy = !game.animationController.animTracker
			.getUnitAppearance(unit)
			.DeservesPlayerAttention();

		bool shouldSkipForMovement = outOfMovesOrDead && notAttentionWorthy;
		bool shouldSkipFortified = unit.isFortified && !KeepCSUWhenFortified;
		bool shouldSkipAutomated = unit.isAutomated || unit.IsAutoBombarding();

		return shouldSkipForMovement || shouldSkipFortified || shouldSkipAutomated;
	}

	public void SetNextUnit() {
		SetSelectedUnit(UnitInteractions.getNextSelectedUnit(previousStack, previousType));
	}

	/**
	 * Currently (11/14/2021), all unit selection goes through here.
	 * Both code paths are in Game.cs for now, so it's local, but we may
	 * want to change it event driven.
	 *
	 * Returns whether the selected unit has remaining moves.
	 **/
	public bool SetSelectedUnit(MapUnit unit) {
		if (WatchingAiGame) {
			return false;
		}
		// Selecting a unit wakes it and stops its orders. Do that here so the
		// UI responds at once, and in the engine, which on a LAN may be on
		// the host's machine.
		if (unit != MapUnit.NONE && unit.owner?.id == EngineStorage.uiControllerID) {
			new MsgSelectUnit(unit.id).send();
		}

		if ((unit.path?.PathLength() ?? -1) > 0) {
			log.Debug("cancelling path for " + unit);
			unit.path = TilePath.NONE;
		}

		// Ask for confirmation to cancel an active worker's job by clicking on the unit.
		if (unit.WorkerJob != null) {
			var turnsToFinish = unit.TurnsToCompleteTerraform(unit.WorkerJob);
			new MsgDisplayStopWorkerActionPopup(unit, unit.WorkerJob, turnsToFinish).send();
			return unit.WorkerJob == null && unit.movementPoints.remaining >= 1.0f;
		}

		// Allow cancellation automation via clicking on the unit.
		if (unit.isAutomated) {
			unit.isAutomated = false;
			unit.currentAI = null;
		}

		// Once every unit has had its orders, a unit out of moves isn't
		// selected: nothing would move the selection on from it, and the turn
		// can't be ended with Enter or Space while a unit is selected.
		if (unit != MapUnit.NONE && !unit.movementPoints.canMove && NoMoreAutoselectableUnitsEmitted) {
			game.ensureLocationIsInView(unit.location);
			return false;
		}

		// A destination or target being picked was for the unit selected
		// before; the click would send this one instead.
		if (unit.id != CurrentlySelectedUnit.id) {
			game.LeaveUnitOrderModes();
		}

		this.CurrentlySelectedUnit = unit;
		this.KeepCSUWhenFortified = unit.isFortified; // If fortified, make sure the autoselector doesn't immediately skip past the unit

		if (unit != MapUnit.NONE) {
			previousStack = unit.location;
			previousType = unit.unitType;
			game.ensureLocationIsInView(unit.location);
		}

		if (unit != MapUnit.NONE && !unit.movementPoints.canMove) {
			return false;
		}

		// Also emit the signal for a new unit being selected, so other areas such as Game Status and Unit Buttons can update
		if (CurrentlySelectedUnit != MapUnit.NONE) {
			unit.Wake();
			NoMoreAutoselectableUnitsEmitted = false;
			ParameterWrapper<MapUnit> wrappedUnit = new(CurrentlySelectedUnit);
			PreLoadUnitAnimationThumbnail(wrappedUnit.Value);
			EmitSignal(SignalName.NewAutoselectedUnit, wrappedUnit);
			game.ShowTutorialForSelectedUnit();
			return true;
		}

		if (!NoMoreAutoselectableUnitsEmitted) {
			NoMoreAutoselectableUnitsEmitted = true;
			EmitSignal(SignalName.NoMoreAutoselectableUnits);
		}

		return false;
	}

	private void PreLoadUnitAnimationThumbnail(MapUnit unit) {
		game.animationController.civ3AnimData.GetAnimationFrameAndTintTextures(unit);
	}
}
