using System;
using System.Collections.Generic;
using System.Linq;
using C7GameData;

namespace C7Engine.Network;

// This machine's players who have ended their turn in a network game, which
// the host's game may not show yet. Noted however the turn is played: one
// played in turn may become one everyone plays at once before the host has
// the end (see LanHost.MoveAtOnceOnceEveryoneIsHere), and the player's turn
// mustn't begin again then.
public sealed class LocalTurnEnds {
	private readonly HashSet<ID> ended = [];
	private int turn = -1;

	public void Note(int turn, ID playerID) {
		if (turn != this.turn) {
			this.turn = turn;
			ended.Clear();
		}
		ended.Add(playerID);
	}

	public bool HasEnded(int turn, ID playerID) => turn == this.turn && ended.Contains(playerID);

	// For when a player takes the end of their turn back.
	public void Forget(ID playerID) => ended.Remove(playerID);

	// For when the host resumes the game from a save: what was done this turn
	// may be lost, so the players play it again.
	public void Forget() {
		turn = -1;
		ended.Clear();
	}

	// The ends to send again once back with a host whose connection was lost:
	// those its game doesn't show, so which it can't have had. Each says its
	// turn, so one that did arrive after all is ignored.
	public List<MsgEndTurn> Lost(GameData gameData, Func<Player, bool> isLocal) {
		return TurnHandling.PlayersToMove(gameData)
			.Where(p => isLocal(p) && HasEnded(gameData.turn, p.id))
			.Select(p => new MsgEndTurn { turn = gameData.turn, playerID = p.id })
			.ToList();
	}
}
