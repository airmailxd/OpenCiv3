using System;
using System.Collections.Generic;
using System.Text.Json;

namespace C7GameServer;

// What the game and an OpenCiv3 game server say to each other over HTTP. The
// server, which is kept in a repository of its own, builds with this engine
// and takes the protocol from here, so it uses nothing beyond the base
// library. See doc/server-games.md.
//
// Requests and answers are JSON. Signing up (POST AccountsPath) or logging
// in (POST SessionsPath) with Credentials answers with a Session, whose token
// the game then sends with each request as "Authorization: Bearer <token>".
// A request the server refuses is answered with a ServerError saying why,
// for the game to show the player.
//
// A host uploads a game (POST GamesPath) as a form: its title, an optional
// password, the ID of the human player the host plays, and the save as the
// file "save". Each human player in the save is a seat; the host's is theirs.
// Players claim the others (POST SeatPath) with ClaimSeat, from the games
// with seats free (GET OpenGamesPath). Once every seat is claimed the game
// begins. GET MyGamesPath lists the player's games, theirs to play first.
//
// To play or view a game that has begun, a player connects to it (POST
// ConnectPath): the server starts the game's worker if it isn't running, and
// answers with a GameConnection, which says where to join the game through
// the relay and with what token, the seat's for this player alone.
public static class GameServerProtocol {
	// The version of this protocol. The game sends it as ?v= on every
	// request; a server that doesn't speak it says so.
	public const int Version = 1;

	public const string AccountsPath = "/api/v1/accounts";
	public const string SessionsPath = "/api/v1/sessions";
	public const string GamesPath = "/api/v1/games";
	public const string MyGamesPath = "/api/v1/games/mine";
	public const string OpenGamesPath = "/api/v1/games/open";
	public const string HealthPath = "/health";
	// A finished singleplayer game for the singleplayer ladder: POST the
	// save, as the game writes it to disk or gzipped, as
	// application/octet-stream, with ?victory= the victory the player won by
	// (left out if they lost; see SingleplayerLadder.VictoryName). The
	// server answers with a LadderResult, or a ServerError if it won't rank
	// the game; sending a game again is harmless.
	public const string SingleplayerResultsPath = "/api/v1/singleplayer/results";
	public const string VictoryQuery = "victory";

	// Direct messages between accounts (see CHAT.md in Roma, and
	// DirectMessages): POST MessagePath(name) with a MessageText sends one,
	// answered with the DirectMessage as kept; IgnorePath(name) is PUT to
	// ignore an account and DELETE to stop, and GET IgnoresPath lists them.
	// MessagesLivePath is a WebSocket the server pushes them on as JSON text
	// frames: { "t": "dm", "id", "from", "to", "text", "sent" } for each
	// message to or from the account, { "t": "unread", "count" }, and
	// { "t": "error", "text" }; the socket may send { "t": "read", "with" }.
	public const string MessagesPath = "/api/v1/messages";
	public const string MessagesLivePath = "/api/v1/messages/live";
	public const string IgnoresPath = "/api/v1/ignores";

	public static string MessagePath(string username) {
		return $"{MessagesPath}/{Uri.EscapeDataString(username)}";
	}

	public static string IgnorePath(string username) {
		return $"{IgnoresPath}/{Uri.EscapeDataString(username)}";
	}

	public static string ConnectPath(string gameId) {
		return $"{GamesPath}/{Uri.EscapeDataString(gameId)}/connect";
	}

	public static string SeatPath(string gameId, string playerId) {
		return $"{GamesPath}/{Uri.EscapeDataString(gameId)}/seats/{Uri.EscapeDataString(playerId)}";
	}

	// Lobbies: a new server game's players gathered live before it starts,
	// choosing their civilizations in the host's lobby, which is hosted
	// through the relay as a LAN game is (see doc/server-games.md). The
	// server keeps each one in memory only, and closes it LobbySeconds
	// after it opened unless the game has started.
	//   POST LobbiesPath with a NewLobby opens one, answered with its
	//     LobbyState (which says the relay to host it through).
	//   PUT LobbyPath(id) with a LobbyUpdate (the host's, as it changes, and
	//     every few seconds) answers the LobbyState, with the seconds left.
	//   GET LobbyPath(id) answers the LobbyState, to its host and members.
	//   DELETE LobbyPath(id): the host closes it.
	//   POST LobbyJoinPath(id) with JoinLobby (the password, if any) makes
	//     the player a member, answered with a LobbyJoin: where to join the
	//     lobby through the relay.
	//   POST LobbyStartPath(id): the host is making the world, which stops
	//     the clock for up to the server's start bound; DELETE it if that
	//     failed, and the clock goes on. The game is then uploaded (POST
	//     GamesPath) with LobbyField and SeatAccountsField, every seat
	//     assigned to the host or a member, and begins at once.
	// Open Games (OpenGameList.Lobbies) lists the lobbies open. A lobby
	// closed is answered 410 Gone with why.
	public const string LobbiesPath = "/api/v1/lobbies";
	public const int LobbySeconds = 15 * 60;

	public static string LobbyPath(string lobbyId) {
		return $"{LobbiesPath}/{Uri.EscapeDataString(lobbyId)}";
	}

	public static string LobbyJoinPath(string lobbyId) => LobbyPath(lobbyId) + "/join";

	public static string LobbyStartPath(string lobbyId) => LobbyPath(lobbyId) + "/start";

	// What a player is told of a lobby that closed because its game didn't
	// start in time.
	public static string LobbyTimedOut(double seconds = LobbySeconds) {
		int whole = (int)Math.Round(seconds);
		string time = whole >= 120 || whole % 60 == 0 ? $"{whole / 60} {(whole / 60 == 1 ? "minute" : "minutes")}" : $"{whole} seconds";
		return $"The lobby closed because the game didn't start within {time}.";
	}

	// A lobby's time left as its countdown shows it, rounded up to the
	// second: "15:00", "14:59" ... "0:00".
	public static string Countdown(double seconds) {
		int whole = double.IsNaN(seconds) || seconds <= 0 ? 0 : (int)Math.Ceiling(seconds - 1e-6);
		return $"{whole / 60}:{whole % 60:00}";
	}

	// The form fields of an uploaded game.
	public const string TitleField = "title";
	public const string PasswordField = "password";
	public const string HostPlayerField = "hostPlayer";
	public const string SaveField = "save";
	// A game set up in a lobby: the lobby's ID, and each human player's
	// account as JSON, { "<player ID>": "<username>" }.
	public const string LobbyField = "lobby";
	public const string SeatAccountsField = "seatAccounts";

	public const int MinUsernameLength = 3;
	public const int MaxUsernameLength = 24;
	public const int MinPasswordLength = 8;
	public const int MaxPasswordLength = 256;
	public const int MaxTitleLength = 60;

	public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

	// The username as the server keeps it (trimmed), or null if it can't be
	// one: letters, digits, '_', '-' and '.', of a sensible length.
	public static string TidyUsername(string username) {
		string tidy = username?.Trim();
		if (tidy == null || tidy.Length < MinUsernameLength || tidy.Length > MaxUsernameLength) {
			return null;
		}
		foreach (char c in tidy) {
			if (!char.IsLetterOrDigit(c) && c != '_' && c != '-' && c != '.') {
				return null;
			}
		}
		return tidy;
	}

	// What's wrong with the password as a new one, or null if nothing.
	public static string PasswordProblem(string password) {
		if (password == null || password.Length < MinPasswordLength) {
			return $"A password needs at least {MinPasswordLength} characters.";
		}
		if (password.Length > MaxPasswordLength) {
			return $"A password can have at most {MaxPasswordLength} characters.";
		}
		return null;
	}

	// The title as the server keeps it, or null if it can't be one.
	public static string TidyTitle(string title) {
		string tidy = title?.Trim();
		if (string.IsNullOrEmpty(tidy) || tidy.Length > MaxTitleLength) {
			return null;
		}
		foreach (char c in tidy) {
			if (char.IsControl(c)) {
				return null;
			}
		}
		return tidy;
	}
}

public sealed record Credentials(string Username, string Password);

public sealed record Session(string Username, string Token);

public sealed record ServerError(string Error);

public sealed record ClaimSeat(string Password);

// A finished singleplayer game as the singleplayer ladder ranks it: its
// score, its place on the ladder, and whether it's the player's best.
public sealed record LadderResult(int Score, int Rank, bool Best);

// A seat in a game: a human player, and the account that plays them, if
// claimed. Rating is that account's rating (MMR) in the game's rules set,
// rounded; null for a seat nobody has claimed, and from servers before it.
public sealed record SeatSummary(string PlayerId, string Civilization, string Leader, string Username, bool Defeated,
	int? Rating = null);

// A game as one of its players sees it in My Games.
//   Era: the player's own era, as its Civilopedia key (like
//     "ERAS_Ancient_Times"), for the game to show its icon.
//   ToMove: the seats whose turn it is; empty while the computer players
//     move, or while the game waits for players.
public sealed record GameSummary(string Id, string Title, string Host, int Turn, string Era,
	string YourPlayerId, string YourCivilization, bool WaitingForPlayers, List<SeatSummary> ToMove,
	List<SeatSummary> Seats, DateTimeOffset Updated);

public sealed record MyGames(List<GameSummary> YourTurn, List<GameSummary> OthersTurn);

// A game with seats free, as Open Games lists it.
public sealed record OpenGame(string Id, string Title, string Host, bool HasPassword, int Turn, List<SeatSummary> Seats);

// Lobbies is null from servers before them.
public sealed record OpenGameList(List<OpenGame> Games, List<OpenLobby> Lobbies = null);

// A lobby as Open Games lists it: its host, the players in it (the host
// among them) of its seats, and the seconds before it closes.
public sealed record OpenLobby(string Id, string Title, string Host, bool HasPassword, int Players, int Seats, double SecondsLeft);

// Opening a lobby: the game's title, its password (null or "" for none),
// and its human seats, the host's among them.
public sealed record NewLobby(string Title, string Password, int Seats);

// The host's lobby as it stands: the relay room's join code once it has
// one, the players in it and its seats, both counting the host's. Title
// and Password are left as they were when null; a Password of "" takes
// the password away.
public sealed record LobbyUpdate(string JoinCode, int Players, int Seats, string Title = null, string Password = null);

// A lobby as its host and members see it. SecondsLeft is how long before
// it closes, which stands still while Starting (the host is making the
// world). Members are the accounts that joined it through the server, not
// the host. GameId is the game, once it's on the server.
public sealed record LobbyState(string Id, string Title, string Host, bool HasPassword, string RelayUrl, string JoinCode,
	int Players, int Seats, double SecondsLeft, bool Starting, List<string> Members, string GameId = null);

public sealed record JoinLobby(string Password);

// How to join a lobby: through the relay at RelayUrl with JoinCode, as a
// LAN guest joins a game hosted online, under the account's username.
public sealed record LobbyJoin(string LobbyId, string Title, string Host, string RelayUrl, string JoinCode, double SecondsLeft);

// How to join a game being played on the server: through the relay at
// RelayUrl with JoinCode, saying hello with SeatToken, which has the game
// give the player their seat (PlayerId) and nothing else. Play is whether
// it's their turn now, so they join to play; otherwise they join to view the
// game as their civilization, and may act once it's their turn, without
// joining again. Simultaneous is whether this turn's humans move at once.
public sealed record GameConnection(string GameId, string Title, string RelayUrl, string JoinCode, string SeatToken,
	string PlayerId, bool Play, bool Simultaneous);
