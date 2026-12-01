using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using C7Engine;
using C7Engine.Network;
using C7GameData;
using C7GameData.Save;
using C7GameServer;
using Godot;
using static SetupStyle;

// The Multiplayer Setup screen setting up a server game (see
// doc/server-games.md), opened from the Server Games screen's New Server
// Game. It's the game's lobby, live: the host hosts it as a LAN game is, but
// only through the game server's relay, and opens it on the game server,
// which lists it under Open Games. Players join it from there, take the Open
// slots and choose their civilizations (and teams) here, as LAN guests do,
// while the host sets the game up. The server closes the lobby 15 minutes
// after it opened unless the game has started; everyone sees the time left
// (LobbyCountdown), and at 0:00 everyone goes back to the main menu.
//
// Launch, once every Open slot is taken, tells the server the game is
// starting (which stops the clock), makes the world with the civilizations
// the players chose, and puts it on the server with each seat given to the
// account that chose it, so it begins at once. The host and the guests then
// join it on the server, each with their own session, as Play does.
public partial class MultiplayerSetupScreen {
	// Set by the Server Games screen before opening this one.
	public static bool ServerGame;

	private bool serverGame;

	private const string ServerGameHelp = "Players join this lobby from Open Games on the game server, take the Open slots and choose "
		+ "their civilizations. Launch starts the game on the server once every Open slot is taken; it has to start before the "
		+ "lobby closes.";

	// The lobby on the game server: the client with the host's session, the
	// lobby once opened, and how long it had when it opened.
	private GameServerClient lobbyServer;
	private string lobbyId;
	private double lobbyLength = GameServerProtocol.LobbySeconds;
	private LobbyCountdown countdown;
	private Label lobbyNote;
	private LineEdit lobbyPasswordEdit;
	private string shownPassword = "";
	private string lobbyProblem;

	// What the server was last told, and when.
	private double sinceLobbyUpdate;
	private bool lobbyUpdating;
	private string sentJoinCode;
	private int sentPlayers;
	private int sentSeats;
	private string sentTitle;
	private string passwordToSend;

	// The world is being made and put on the server; then the game it
	// became, which everyone is joining, and how long the guests have had
	// to hear of it.
	private bool lobbyStarting;
	private string lobbyGameId;
	private string lobbyGameTitle;
	private double sinceGameOnServer;
	private bool lobbyDone;

	// The account the host is logged in with, which the lobby and the game
	// know them by.
	private string ServerLobbyUsername => lobbyServer?.Session?.Username;

	private void SetUpForServerGame() {
		try {
			lobbyServer = ServerGames.Client();
		} catch (GameServerException e) {
			lobbyProblem = e.Message;
		}
		gameType.Select(Array.FindIndex(GameTypes, t => t.type == MultiplayerGameType.Lan));
		gameType.SetItemText(gameType.Selected, "Server Game");
		gameType.Disabled = true;
		gameType.TooltipText = "A server game: each player plays on their own computer, through the game server.";
		// The name is the game's title on the server.
		gameNameEdit.MaxLength = GameServerProtocol.MaxTitleLength;
		gameNameEdit.Text = MultiplayerSlots.DefaultGameName(HostName);
		gameNameEdit.TooltipText = "The game's title, as the players see it in Open Games and My Games.";
		launchButton.TooltipText = "Make the world and start the game on the game server, once every Open slot is taken.";
		countdown = LobbyCountdown.AddTo(frame);
	}

	// GAME SETTINGS' foot: the lobby's password and how it stands.
	private Control MakeServerLobbySection() {
		VBoxContainer section = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
		section.AddThemeConstantOverride("separation", 2);
		Label heading = MakeHeading(this, "LOBBY", 13);
		heading.CustomMinimumSize = new Vector2(0, 26);
		heading.VerticalAlignment = VerticalAlignment.Bottom;
		section.AddChild(heading);
		section.AddChild(MakeSettingLabel("Password:"));
		lobbyPasswordEdit = MakeDarkField();
		lobbyPasswordEdit.Secret = true;
		lobbyPasswordEdit.MaxLength = GameServerProtocol.MaxPasswordLength;
		lobbyPasswordEdit.PlaceholderText = "none";
		lobbyPasswordEdit.TooltipText = "Players need this to join the lobby from Open Games. Press Enter to set it; clear it and press Enter "
			+ "for no password.";
		lobbyPasswordEdit.TextSubmitted += _ => SetLobbyPassword();
		lobbyPasswordEdit.FocusExited += SetLobbyPassword;
		section.AddChild(lobbyPasswordEdit);
		lobbyNote = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = SizeFlags.ExpandFill };
		lobbyNote.AddThemeFontSizeOverride("font_size", 12);
		section.AddChild(lobbyNote);
		ShowLobbyNote();
		return section;
	}

	private void SetLobbyPassword() {
		if (lobbyPasswordEdit == null || lobbyPasswordEdit.Text == shownPassword) {
			return;
		}
		shownPassword = lobbyPasswordEdit.Text;
		passwordToSend = shownPassword;
		ShowLobbyNote();
	}

	private void ShowLobbyNote() {
		if (lobbyNote == null || !IsInstanceValid(lobbyNote)) {
			return;
		}
		lobbyNote.Text = lobbyProblem ?? (lobbyId == null ? "Opening the lobby on the game server..."
			: sentJoinCode == null ? "Opening the lobby on the relay..."
			: (shownPassword == "" ? "Anyone can join" : "Players need the password to join") + " from Open Games on the game server.");
	}

	// The status line over the messages while the lobby can't be joined, or
	// once the game is on the server.
	private string ServerLobbyStatus() {
		if (lobbyProblem != null) {
			return lobbyProblem;
		}
		if (lobbyGameId != null) {
			return "The game is on the server. Joining it...";
		}
		if (lobbyStarting && !creatingGame) {
			return "Putting the game on the server...";
		}
		return null;
	}

	// A lobby is for two players or more, so it starts with an Open slot,
	// whatever the slots were last time.
	private void KeepAnOpenSlot() {
		if (slots.Count > 0 && !slots.Any(s => s.kind == SlotKind.Open)) {
			slots[0] = slots[0] with { kind = SlotKind.Open };
		}
	}

	// Opens the lobby on the game server, then hosts it through the relay
	// the server says.
	private async void OpenServerLobby() {
		if (lobbyServer?.Session == null) {
			lobbyProblem ??= "Log in on the Server Games screen first.";
			ShowLobbyNote();
			ShowHostStatus();
			return;
		}
		string title = GameServerProtocol.TidyTitle(gameNameEdit.Text) ?? MultiplayerSlots.DefaultGameName(HostName);
		LobbyState lobby;
		try {
			lobby = await lobbyServer.OpenLobbyAsync(title, null, LobbySeats());
		} catch (GameServerException e) {
			log.Warning("Couldn't open the lobby on the game server: {Message}", e.Message);
			if (e.SessionEnded) {
				GameServerSettings.ForgetSession();
			}
			lobbyProblem = e.SessionEnded ? "Your session on the game server has ended. Go back, and log in again from Server Games."
				: $"Couldn't open the lobby on the game server: {e.Message}";
			if (IsInstanceValid(this) && IsInsideTree()) {
				AddMessage(lobbyProblem, ProblemColor);
				ShowLobbyNote();
				ShowHostStatus();
			}
			return;
		}
		if (!IsInstanceValid(this) || !IsInsideTree() || !Hosting || lobbyDone) {
			// Gone back meanwhile.
			_ = CloseLobbyQuietly(lobbyServer, lobby.Id);
			return;
		}
		lobbyId = lobby.Id;
		lobbyLength = lobby.SecondsLeft;
		sentTitle = lobby.Title;
		sentSeats = lobby.Seats;
		sentPlayers = lobby.Players;
		log.Information("Opened lobby {Id} ({Title}) on the game server, hosting it through {Relay}", lobby.Id, lobby.Title, lobby.RelayUrl);
		Host.SetLobbyClock(lobby.SecondsLeft);
		try {
			Host.HostOnline(lobby.RelayUrl);
		} catch (Exception e) when (e is ArgumentException or InvalidOperationException or UriFormatException) {
			lobbyProblem = $"Couldn't reach the game server's relay: {e.Message}";
			AddMessage(lobbyProblem, ProblemColor);
		}
		AddMessage($"The lobby is open on the game server. It closes in {GameServerProtocol.Countdown(lobby.SecondsLeft)} unless the game "
			+ "has started.");
		ShowLobbyNote();
		ShowHostStatus();
	}

	// The lobby's human seats and the players in it, the host's own among
	// them.
	private int LobbySeats() => 1 + (Hosting ? Host.Seats.Count : slots.Take(rows.Count).Count(s => s.kind == SlotKind.Open));
	private int LobbyPlayers() => 1 + (Hosting ? Host.Seats.Count(s => s.takenBy != null) : 0);

	// Each frame while hosting: the countdown, the relay's code, and the
	// lobby as it stands told to the server every few seconds, which
	// answers with the time left.
	private void PollServerLobby(double delta) {
		if (lobbyDone) {
			return;
		}
		if (lobbyGameId != null) {
			// The guests are told the game; once they've gone to it, or had
			// long enough to hear, the host goes too.
			sinceGameOnServer += delta;
			if (sinceGameOnServer > 5 || (sinceGameOnServer > 0.5 && Host.Seats.All(s => s.takenBy == null || s.disconnected))) {
				GoToServerGame();
			}
			return;
		}
		double? left = Host.LobbyClosesIn;
		countdown?.Show(left, lobbyStarting);
		if (lobbyId == null) {
			return;
		}
		DevLaunch();
		// Not while Launch asks the server, which says if it's too late.
		if (!launching && !lobbyStarting && left <= 0) {
			LobbyClosed(null);
			return;
		}
		string code = Host.Online?.Code;
		string title = GameServerProtocol.TidyTitle(gameNameEdit.Text);
		sinceLobbyUpdate += delta;
		bool changed = code != sentJoinCode || LobbyPlayers() != sentPlayers || LobbySeats() != sentSeats
			|| (title != null && title != sentTitle) || passwordToSend != null;
		if (!lobbyUpdating && (sinceLobbyUpdate >= 5 || (changed && sinceLobbyUpdate >= 0.5))) {
			SendLobbyUpdate(code, title);
		}
	}

	private async void SendLobbyUpdate(string code, string title) {
		lobbyUpdating = true;
		sinceLobbyUpdate = 0;
		string password = passwordToSend;
		passwordToSend = null;
		LobbyUpdate update = new(code, LobbyPlayers(), LobbySeats(), title == sentTitle ? null : title, password);
		bool hadCode = sentJoinCode != null;
		LobbyState lobby;
		try {
			lobby = await lobbyServer.UpdateLobbyAsync(lobbyId, update);
		} catch (GameServerException e) {
			lobbyUpdating = false;
			if (!IsInstanceValid(this) || lobbyDone) {
				return;
			}
			if (e.Status is HttpStatusCode.Gone or HttpStatusCode.NotFound) {
				LobbyClosed(e.Status == HttpStatusCode.NotFound ? "The game server no longer has the lobby." : e.Message);
				return;
			}
			// Tried again at the next update; the password too.
			passwordToSend ??= password;
			log.Warning("Couldn't tell the game server how the lobby stands: {Message}", e.Message);
			return;
		}
		lobbyUpdating = false;
		if (!IsInstanceValid(this) || lobbyDone || !Hosting) {
			return;
		}
		sentJoinCode = lobby.JoinCode;
		sentPlayers = update.Players;
		sentSeats = update.Seats;
		sentTitle = lobby.Title;
		if (!lobbyStarting && !lobby.Starting) {
			Host.SetLobbyClock(lobby.SecondsLeft);
		}
		if (!hadCode && lobby.JoinCode != null) {
			AddMessage("Players can join the lobby now, from Open Games on the game server.");
		}
		ShowLobbyNote();
	}

	// The lobby has closed: its time ran out (why is null), or the server
	// closed it. The host goes back to the main menu, and so do the guests,
	// who lose the host.
	private async void LobbyClosed(string why) {
		if (lobbyDone) {
			return;
		}
		lobbyDone = true;
		countdown?.Show(0);
		string id = lobbyId;
		if (why == null) {
			// The time is up here: the server closes the lobby itself, and
			// says why, given a moment, as its clock and ours may differ a
			// little; failing that, it's closed from here.
			StopHosting();
			for (int ask = 0; why == null && ask < 4; ++ask) {
				try {
					await lobbyServer.LobbyAsync(id);
					await Task.Delay(1000);
				} catch (GameServerException e) {
					if (e.Status == HttpStatusCode.Gone) {
						why = e.Message;
					}
					break;
				}
			}
			if (why == null) {
				why = GameServerProtocol.LobbyTimedOut(lobbyLength);
				_ = CloseLobbyQuietly(lobbyServer, id);
			}
		}
		log.Information("Lobby {Id} closed: {Why}", id, why);
		if (!IsInstanceValid(this) || !IsInsideTree()) {
			return;
		}
		lobbyId = null;
		StopHosting();
		LanSession.HostNextGame = false;
		LanSession.PendingGame = null;
		ServerGames.MenuNotice = why;
		ServerGames.OpenOnMenu = false;
		GetTree().ChangeSceneToFile("res://UIElements/MainMenu/main_menu.tscn");
	}

	// Leaving the screen closes the lobby, unless its game is on the server.
	private void CloseServerLobby() {
		if (lobbyId != null && lobbyGameId == null && !lobbyDone) {
			_ = CloseLobbyQuietly(lobbyServer, lobbyId);
		}
		lobbyDone = true;
	}

	private static async Task CloseLobbyQuietly(GameServerClient server, string id) {
		try {
			await server.CloseLobbyAsync(id);
		} catch (GameServerException) {
			// Closed already, or the server is away: it closes on its own.
		}
	}

	// ---- Launch ----

	// Once every Open slot is taken: tells the server the game is starting,
	// which stops the clock, makes the world with the civilizations the
	// players chose, and puts it on the server.
	private async void LaunchServerLobby(GameSetup setup, MultiplayerPlan plan) {
		string problem = lobbyProblem
			?? (lobbyId == null ? "The lobby isn't open on the game server yet." : null)
			?? (Host.Seats.Count != plan.guestSeats || !Host.AllSeatsTaken
				? "Every Open slot needs a player before the game can start: wait for them to join, or set the slot to Closed or Computer."
				: null);
		List<string> names = Host.Seats.Select(s => s.takenBy).ToList();
		if (problem == null
			&& names.Append(HostName).GroupBy(n => n, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } twice) {
			problem = $"{twice.Key} has more than one slot. In a server game each player has one: set the others to Closed or Computer.";
		}
		if (problem != null) {
			AddMessage(problem, ProblemColor);
			ShowHostStatus();
			SetLaunching(false);
			return;
		}
		// Only those who joined through the server can have a seat on it.
		LobbyState lobby;
		try {
			lobby = await lobbyServer.LobbyAsync(lobbyId);
			List<string> strangers = names.Where(n => !lobby.Members.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
			if (strangers.Count > 0) {
				throw new GameServerException($"{string.Join(", ", strangers)} didn't join the lobby from Open Games on the game server, "
					+ "so can't have a seat in the game there. Remove them, and have them join from Open Games.");
			}
			lobby = await lobbyServer.StartLobbyAsync(lobbyId);
		} catch (GameServerException e) {
			if (!IsInstanceValid(this) || !IsInsideTree() || lobbyDone) {
				return;
			}
			if (e.Status == HttpStatusCode.Gone) {
				LobbyClosed(e.Message);
				return;
			}
			AddMessage(e.Message, ProblemColor);
			SetLaunching(false);
			return;
		}
		if (!IsInstanceValid(this) || !IsInsideTree() || lobbyDone || !Hosting) {
			return;
		}
		// Someone may have left or joined, or a slot changed, meanwhile.
		if (Host.Seats.Count != plan.guestSeats || !Host.AllSeatsTaken || !Host.Seats.Select(s => s.takenBy).SequenceEqual(names)) {
			ServerLaunchFailed(new InvalidOperationException("the players or slots changed. Check them, then launch again."));
			return;
		}
		lobbyStarting = true;
		Host.SetLobbyClock(lobby.SecondsLeft, paused: true);

		string title = GameServerProtocol.TidyTitle(gameNameEdit.Text) ?? lobby.Title;
		creatingGame = true;
		setup.hotseatPlayers = Host.BeginCreatingGame();
		// The game server hosts the game by its save's timer (see
		// LanHost.Dedicated).
		int? timerSeconds = TurnTimeLimit is TimeSpan limit ? (int)limit.TotalSeconds : null;
		bool timerScaled = TurnTimerScaled;
		string hostPlayerId = Host.HostPlayerID.ToString();
		Dictionary<string, string> seatAccounts = new() { [hostPlayerId] = HostName };
		foreach (SeatInfo seat in Host.Seats) {
			seatAccounts[seat.playerID.ToString()] = seat.takenBy;
		}
		AddMessage("Creating the world...");
		ShowHostStatus();
		SaveGame rules = save;
		GameSummary game;
		try {
			byte[] bytes = await Task.Run(() => {
				setup.Populate(rules);
				rules.PlayByEmail = false;
				rules.TurnTimerSeconds = timerSeconds;
				rules.ScaledTurnTimer = timerScaled;
				List<string> humans = rules.Players.Where(p => p.human).Select(p => p.id.ToString()).ToList();
				if (seatAccounts.Keys.FirstOrDefault(id => !humans.Contains(id)) is string missing) {
					throw new InvalidOperationException($"The world has no human player for the seat {missing}");
				}
				return rules.ToCompactJSON();
			});
			if (!IsInstanceValid(this) || !IsInsideTree() || lobbyDone) {
				return;
			}
			creatingGame = false;
			AddMessage("Putting the game on the server...");
			ShowHostStatus();
			game = await lobbyServer.CreateLobbyGameAsync(lobbyId, title, hostPlayerId, seatAccounts, bytes);
		} catch (Exception e) {
			log.Warning(e, "Couldn't start the lobby's game on the server");
			if (!IsInstanceValid(this) || !IsInsideTree() || lobbyDone) {
				return;
			}
			creatingGame = false;
			// The answer may have been lost after the game was made.
			string made = e is GameServerException ? await GameMadeFromLobby() : null;
			if (!IsInstanceValid(this) || !IsInsideTree() || lobbyDone) {
				return;
			}
			if (made != null) {
				GameOnServer(made, title);
			} else if (e is GameServerException { Status: HttpStatusCode.Gone }) {
				LobbyClosed(e.Message);
			} else {
				ServerLaunchFailed(e);
			}
			return;
		}
		if (!IsInstanceValid(this) || !IsInsideTree() || lobbyDone) {
			return;
		}
		GameOnServer(game.Id, game.Title);
	}

	// The game the server made from the lobby, or null.
	private async Task<string> GameMadeFromLobby() {
		try {
			return (await lobbyServer.LobbyAsync(lobbyId)).GameId;
		} catch (GameServerException) {
			return null;
		}
	}

	private void GameOnServer(string gameId, string title) {
		log.Information("The lobby's game is on the server as {Id} ({Title})", gameId, title);
		lobbyGameId = gameId;
		lobbyGameTitle = title;
		countdown?.Show(null);
		// The guests are told, and join it; the host goes once they have.
		Host.ServerGameId = gameId;
		AddMessage("The game is on the server. Everyone joins it now.");
		ShowHostStatus();
	}

	// Making the world or putting it on the server failed: the players
	// choose again, the clock goes on, and the rules are loaded fresh for
	// another try.
	private async void ServerLaunchFailed(Exception e) {
		Host.CancelCreatingGame();
		lobbyStarting = false;
		AddMessage($"Couldn't start the game: {e.Message}", ProblemColor);
		SetLaunching(false);
		LoadRules(loadedRulesetDir != null ? scenario : GameScenario.None);
		ShowHostStatus();
		try {
			LobbyState lobby = await lobbyServer.ResumeLobbyAsync(lobbyId);
			if (IsInstanceValid(this) && Hosting && !lobbyDone) {
				Host.SetLobbyClock(lobby.SecondsLeft);
			}
		} catch (GameServerException resumeFailed) {
			if (IsInstanceValid(this) && IsInsideTree() && !lobbyDone && resumeFailed.Status == HttpStatusCode.Gone) {
				LobbyClosed(resumeFailed.Message);
			}
		}
	}

	// LobbyDev's host: a picture once every Open slot's player has chosen,
	// then Launch, if asked.
	private bool devLaunched;
	private double devReadyFor;

	private void DevLaunch() {
		if (!LobbyDev.IsHost || devLaunched || lobbyStarting) {
			return;
		}
		bool ready = Host.Seats.Count > 0 && Host.AllSeatsTaken && Host.Seats.All(s => s.civilization != null);
		devReadyFor = ready ? devReadyFor + GetProcessDeltaTime() : 0;
		if (devReadyFor < 3) {
			return;
		}
		devLaunched = true;
		LobbyDev.Note($"every slot taken: {string.Join(", ", Host.Seats.Select(s => $"{s.takenBy} as {s.civilization}"))}; "
			+ $"{GameServerProtocol.Countdown(Host.LobbyClosesIn ?? 0)} left");
		LobbyDev.Shot("lobby-host", 0.5);
		if (LobbyDev.Launch) {
			GetTree().CreateTimer(2).Timeout += () => {
				if (IsInstanceValid(this) && IsInsideTree() && !lobbyDone) {
					LobbyDev.Note("launching");
					Launch();
				}
			};
		}
	}

	// Into the game on the server, as Play does: the lobby is done with.
	private void GoToServerGame() {
		lobbyDone = true;
		lobbyId = null;
		StopHosting();
		LanSession.HostNextGame = false;
		LanSession.PendingGame = null;
		ServerGameJoining.Begin(GetTree(), lobbyGameId, lobbyGameTitle, backToMenuOnFailure: true);
	}
}
