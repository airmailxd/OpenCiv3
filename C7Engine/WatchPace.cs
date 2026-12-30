using System;

namespace C7Engine;

// How a game the user only watches (observer mode) plays on: it pauses every
// so many turns, which can be changed at any time, or at the start of the
// next turn when asked to.
public class WatchPace {
	public const int MaxTurnsBetweenPauses = 2500;

	private int turnsBetweenPauses = 100;
	private int lastPause;
	private bool pauseAsked;

	// Starts out paused at the turn.
	public WatchPace(int turn) {
		lastPause = turn;
	}

	// Counted from the last pause, so a change while the game plays on
	// counts for the pause it's on its way to.
	public int TurnsBetweenPauses {
		get => turnsBetweenPauses;
		set => turnsBetweenPauses = Math.Clamp(value, 1, MaxTurnsBetweenPauses);
	}

	public int NextPause => lastPause + turnsBetweenPauses;

	public void PauseSoon() {
		pauseAsked = true;
	}

	public void PlayOnFrom(int turn) {
		lastPause = turn;
		pauseAsked = false;
	}

	// Whether to pause at the start of this turn, rather than play on.
	public bool PausesAt(int turn) => pauseAsked || turn >= NextPause;
}
