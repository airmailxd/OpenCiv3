using System.Linq;
using System.Net;
using C7Engine.Network;
using C7GameServer;
using Godot;

// A server game's lobby as a guest sees it (see doc/server-games.md and
// MultiplayerSetupScreen.ServerGame): joined from Open Games, which asked
// the game server and was told where the host hosts it on the relay. The
// guest joins it as any guest joins a game hosted online, under their
// account's name, takes an Open slot and chooses their civilization on the
// same Multiplayer Setup screen, with the lobby's countdown on its border.
// When the host has put the game on the server, everyone goes into it; if
// the lobby closes first (its time ran out, or the host left), the guest
// goes back to the main menu, told why.
public partial class LanLobby {
	// Set by Open Games before opening this scene: the lobby to join, and
	// the account to join it as.
	public sealed record ServerLobbyJoin(LobbyJoin lobby, string username);
	public static ServerLobbyJoin PendingServerLobby;

	private ServerLobbyJoin serverLobby;
	private LobbyCountdown serverCountdown;
	private bool serverLobbyDone;
	private bool seatAsked;
	// Going, at the end of the frame.
	private bool serverLobbyLeaving;

	private bool TakeServerLobby() {
		serverLobby = PendingServerLobby;
		PendingServerLobby = null;
		return serverLobby != null;
	}

	private void JoinServerLobby() {
		TextFit.OneLine(title, serverLobby.lobby.Title, title.Size.X, 30);
		serverCountdown = LobbyCountdown.AddTo(setupFrame);
		ShowSetup(false);
		Connect(new RelayEndpoint(serverLobby.lobby.RelayUrl, serverLobby.lobby.JoinCode), watch: false);
	}

	// The lobby as the host last sent it: into the game once it's on the
	// server, or back to the menu if the host turned us away. True if
	// that's what happened, so there's no lobby to show.
	private bool ShowServerLobby(LanClient client) {
		if (serverLobbyDone || serverLobbyLeaving) {
			return true;
		}
		// Not while the client is being polled, which this is called from.
		if (client.RejectedReason is string reason) {
			serverLobbyLeaving = true;
			Callable.From(() => ServerLobbyEnded(reason)).CallDeferred();
			return true;
		}
		LobbyInfo lobby = client.Lobby;
		if (lobby?.details?.serverGameId is string gameId) {
			serverLobbyLeaving = true;
			Callable.From(() => GoToServerGame(gameId)).CallDeferred();
			return true;
		}
		// Each player has one slot: the first Open one, to start with.
		if (lobby != null && !seatAsked && !client.IsSpectator && client.YourSeats.Count == 0 && !lobby.creatingGame) {
			SeatInfo open = lobby.seats.FirstOrDefault(s => !s.isHost && s.takenBy == null);
			if (open != null) {
				seatAsked = true;
				client.ClaimSeat(open.playerID);
			}
		}
		return false;
	}

	private void PollServerLobby(LanClient client) {
		if (serverLobbyDone) {
			return;
		}
		if (client == null) {
			return;
		}
		client.Poll();
		if (serverLobbyDone || serverLobbyLeaving || LanSession.Client != client) {
			return;
		}
		LobbyInfo lobby = client.Lobby;
		bool starting = lobby?.creatingGame == true || lobby?.details?.closesPaused == true;
		double? left = client.LobbyClosesIn;
		serverCountdown?.Show(left, starting);
		DevChoose(client, lobby);
		if (!client.IsConnected) {
			ServerLobbyEnded(null);
		} else if (left <= 0 && !starting) {
			ServerLobbyEnded(null, timedOut: true);
		}
	}

	// The lobby is over for us: back to the main menu, told why. With no
	// reason (the host went, or the time ran out here), the server is asked
	// why, and may say the game began after all; it's given a moment to
	// close the lobby itself, as its clock and ours may differ a little.
	private async void ServerLobbyEnded(string why, bool timedOut = false) {
		if (serverLobbyDone) {
			return;
		}
		serverLobbyDone = true;
		string id = serverLobby.lobby.LobbyId;
		LanSession.End();
		for (int ask = 0; why == null && ask < 4; ++ask) {
			try {
				LobbyState state = await ServerGames.Client().LobbyAsync(id);
				if (state.GameId != null) {
					if (IsInstanceValid(this) && IsInsideTree()) {
						GoToServerGame(state.GameId);
					}
					return;
				}
			} catch (GameServerException e) {
				why = e.Status is HttpStatusCode.Gone ? e.Message
					: e.Status is HttpStatusCode.NotFound ? "The lobby has closed."
					: "Lost the connection to the lobby.";
				break;
			}
			await System.Threading.Tasks.Task.Delay(1000);
		}
		why ??= timedOut ? GameServerProtocol.LobbyTimedOut() : "The host left the lobby.";
		log.Information("Left server lobby {Id}: {Why}", id, why);
		if (!IsInstanceValid(this) || !IsInsideTree()) {
			return;
		}
		ServerGames.MenuNotice = why;
		ServerGames.OpenOnMenu = false;
		Global.ResetLoadGameFields();
		GetTree().ChangeSceneToFile("res://UIElements/MainMenu/main_menu.tscn");
	}

	// LobbyDev's guest: chooses its civilization, once the lobby's screen
	// shows (a player couldn't before), then a picture.
	private bool devChose;
	private bool devSeen;

	private void DevChoose(LanClient client, LobbyInfo lobby) {
		if (!LobbyDev.IsGuest || devSeen || lobby == null || client.YourSeats.Count == 0 || !setupRoot.IsVisibleInTree()) {
			return;
		}
		SeatInfo mine = lobby.seats.FirstOrDefault(s => s.playerID == client.YourSeats[0]);
		if (!devChose && LobbyDev.Civ != null) {
			devChose = true;
			LobbyDev.Note($"took a slot; choosing {LobbyDev.Civ}");
			client.ChooseCivilization(LobbyDev.Civ);
		} else if (mine?.civilization != null) {
			devSeen = true;
			LobbyDev.Note($"in the lobby as {mine.civilization}; {GameServerProtocol.Countdown(client.LobbyClosesIn ?? 0)} left");
			LobbyDev.Shot("lobby-guest", 1.5);
		}
	}

	// The host has put the game on the server: into it, with our own
	// session, as Play does.
	private void GoToServerGame(string gameId) {
		serverLobbyDone = true;
		serverCountdown?.Show(null);
		LanSession.End();
		log.Information("Lobby {Id}'s game is on the server as {Game}: joining it", serverLobby.lobby.LobbyId, gameId);
		ServerGameJoining.Begin(GetTree(), gameId, serverLobby.lobby.Title, backToMenuOnFailure: true);
	}
}
