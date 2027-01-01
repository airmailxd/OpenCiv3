using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using C7GameData;
using C7GameData.Save;

namespace C7Engine.Network;

// The messages a LAN host and its clients exchange. Each frame on the wire is
// a 4-byte little-endian length, a FrameKind byte, and the payload, which is
// JSON (see NetSerialization) except for snapshots.
public enum FrameKind : byte {
	// Client to host.
	Hello = 1,
	ClaimSeat = 2,
	Command = 3,
	// Watch the game without playing: the host sends snapshots and the
	// messages for everyone, and ignores anything the spectator sends.
	Watch = 4,
	// A seated guest's civilization for a game not created yet.
	ChooseCivilization = 5,
	// Gives back a seat taken before the game started.
	LeaveSeat = 6,
	// Asks for the whole game in the next snapshot, from a client that
	// couldn't apply a SnapshotDelta.
	RequestSnapshot = 7,
	// A Command the client has already carried out on its own game (see
	// MovePrediction), which the host answers with a snapshot even if its
	// game is unchanged, to put the client's right.
	PredictedCommand = 8,
	// The answer to a PasswordRequired (see GamePassword).
	Password = 9,

	// Host to client.
	Lobby = 10,
	Rejected = 11,
	Start = 12,
	Snapshot = 13,
	UiMessage = 14,
	TurnClock = 15,
	// A snapshot as a patch to the one sent before it (see EncodedSnapshot).
	SnapshotDelta = 16,
	// The game has a password: the host asks for it before letting the
	// guest in, as after a Hello without a token for seats it holds.
	PasswordRequired = 17,

	// Client to host: how a spectator wants to see the game, from what the
	// host allows (see SpectatorViewInfo).
	ChooseSpectatorView = 18,

	// Client to host: the team for one of a seated guest's players in a game
	// not created yet (see ChooseTeamInfo).
	ChooseTeam = 19,

	// Client to host: the game's owner chooses who plays an absent player
	// of a server game until they're back (see StandInInfo).
	ChooseStandIn = 20,

	// Client to host: a line a seated guest says in the game's chat (see
	// ChatSayInfo and GameChat).
	ChatSay = 21,
	// Host to client: a line of the game's chat to show (see ChatLineInfo).
	ChatLine = 22,
}

public static class LanProtocol {
	// Bump when the frames or the messages in them change incompatibly.
	// 25: what the AIs say to a guest waits for their turn, and the answers
	// say to which AI (see C7Engine.AI.HumanTalks).
	public const int Version = 25;

	public const int DefaultPort = 47_777;
	public const int DiscoveryPort = 47_778;

	// Frames larger than this are treated as a broken connection.
	public const int MaxFrameBytes = 64 * 1024 * 1024;

	// A guest only sends small frames: until the host has let it in, a
	// hello or a password; after that, commands and the like (a path across
	// a whole 100x100 map is 39 KB; see GuestFrameSizeTest). Only the host
	// sends large ones, its snapshots.
	public const int MaxFrameBytesBeforeAdmission = 16 * 1024;
	public const int MaxGuestFrameBytes = 1024 * 1024;

	// Snapshots that decompress to more than this are treated as broken,
	// rather than read until memory runs out. The largest games are a few
	// tens of megabytes.
	public const int MaxSnapshotJsonBytes = 256 * 1024 * 1024;

	// Whether a leader's art file a host names is one of the game's own: a
	// .pcx under art, named plainly, which the client looks for only among
	// its own files.
	public static bool IsSafeArtPath(string path) {
		if (string.IsNullOrEmpty(path) || path.Length > 200 || path.Contains("..")
			|| !path.EndsWith(".pcx", StringComparison.OrdinalIgnoreCase)
			|| !(path.StartsWith("art\\", StringComparison.OrdinalIgnoreCase) || path.StartsWith("art/", StringComparison.OrdinalIgnoreCase))) {
			return false;
		}
		foreach (char c in path) {
			if (!(char.IsAsciiLetterOrDigit(c) || c is '\\' or '/' or '_' or '-' or '.' or ' ')) {
				return false;
			}
		}
		return true;
	}

	public const string DiscoveryRequest = "C7-LAN-DISCOVER";

	// The whole game, compressed, for a client to show.
	public static byte[] EncodeSnapshot(GameData gameData) {
		return EncodeSnapshot(SnapshotForPeers(gameData)).Compressed;
	}

	// The game as it stands, to be encoded by EncodeSnapshot. This must be
	// called on the thread that runs the game, but what it returns shares
	// nothing the game goes on to change, so it can be encoded on another
	// thread while the game carries on.
	public static SaveGame SnapshotOf(GameData gameData) {
		// Most of the map is as it was in the last snapshot, whose tiles
		// nothing changes, so those are shared rather than saved again.
		SaveGame save = SaveGame.FromGameData(gameData, lastSnapshotMap);
		lastSnapshotMap = save.Map;
		SnapshotDetacher.Detach(save);
		return save;
	}

	private static SaveMap lastSnapshotMap;

	// The game as it stands, as any guest or spectator may be sent it: as
	// SnapshotOf, less what only the host may know.
	public static SaveGame SnapshotForPeers(GameData gameData) {
		SaveGame save = SnapshotOf(gameData);
		StripHostSecrets(save);
		return save;
	}

	// Takes out of a snapshot what no client may have, whatever it sees of
	// the game: the state of the host's random numbers, from which a client
	// could tell how combat and the like will turn out; and where the host
	// keeps the game's play log (a folder on the host's machine).
	internal static void StripHostSecrets(SaveGame save) {
		save.RngState = null;
		save.PlayLog = null;
		save.AutosaveFolder = null;
	}

	// Encodes a snapshot from SnapshotOf, on any thread. When it's identical
	// to the previous one, the previous one's encoding is returned rather
	// than encoding it all over again. Otherwise the patch from the previous
	// one is made straight away, since that's what most connections need.
	public static EncodedSnapshot EncodeSnapshot(SaveGame snapshot, EncodedSnapshot previous = null) {
		byte[] json = snapshot.ToCompactJSON();
		byte[] hash = SHA256.HashData(json);
		if (previous != null && previous.Hash.AsSpan().SequenceEqual(hash)) {
			return previous;
		}
		EncodedSnapshot encoded = new(json, hash);
		if (previous != null) {
			encoded.PatchFrom(previous);
		}
		return encoded;
	}

	// Reads a Snapshot frame.
	public static SaveGame DecodeSnapshot(byte[] snapshot) {
		return SaveGame.FromJSON(ReadSnapshot(FrameKind.Snapshot, snapshot, null).Json);
	}

	// The game in a Snapshot or SnapshotDelta frame, as JSON. A delta needs
	// the snapshot it patches, which is the last one read from the same
	// connection. Throws InvalidDataException if the frame is broken or
	// patches some other snapshot.
	public static ReceivedSnapshot ReadSnapshot(FrameKind kind, byte[] payload, ReceivedSnapshot previous) {
		if (kind == FrameKind.Snapshot) {
			byte[] whole = SnapshotCompression.Decompress(payload, MaxSnapshotJsonBytes);
			return new ReceivedSnapshot(whole, SHA256.HashData(whole));
		}
		if (kind != FrameKind.SnapshotDelta) {
			throw new ArgumentException($"A {kind} frame isn't a snapshot");
		}
		if (payload.Length < 2 * HashBytes) {
			throw new InvalidDataException("The snapshot delta is too short");
		}
		ReadOnlySpan<byte> baseHash = payload.AsSpan(0, HashBytes);
		ReadOnlySpan<byte> hash = payload.AsSpan(HashBytes, HashBytes);
		if (previous == null || !baseHash.SequenceEqual(previous.Hash)) {
			throw new InvalidDataException("The snapshot delta patches a snapshot we don't have");
		}
		byte[] json = SnapshotCompression.Decompress(payload.AsSpan(2 * HashBytes), MaxSnapshotJsonBytes, previous.Json);
		byte[] actual = SHA256.HashData(json);
		if (!hash.SequenceEqual(actual)) {
			throw new InvalidDataException("The snapshot delta doesn't give the snapshot it should");
		}
		return new ReceivedSnapshot(json, actual);
	}

	internal const int HashBytes = 32;
}

// A snapshot as encoded for sending: the game's JSON, its hash, which is the
// same for two snapshots exactly when they hold the same game, and the ways
// it can be sent. A connection that hasn't been sent a snapshot yet gets the
// whole game compressed, in a Snapshot frame; after that, it gets a
// SnapshotDelta frame with the hash of the snapshot it was sent last, the
// hash of this one, and this one compressed as a patch to that one. The
// connection writes frames in order and TCP delivers them in order, so the
// last snapshot written to a connection is the one its client has.
//
// Both are made the first time a connection asks for them, on that
// connection's thread, and kept for the other connections, which mostly want
// the same: everyone is usually sent the same snapshots.
public sealed class EncodedSnapshot {
	public byte[] Json { get; }
	public byte[] Hash { get; }

	private readonly Lazy<byte[]> compressed;
	private readonly ConcurrentDictionary<string, Lazy<byte[]>> patches = new();

	public EncodedSnapshot(byte[] json, byte[] hash) {
		Json = json;
		Hash = hash;
		compressed = new(() => SnapshotCompression.Compress(Json));
	}

	// The whole game, compressed, for a Snapshot frame.
	public byte[] Compressed => compressed.Value;

	// A SnapshotDelta frame's payload, for a client that has the earlier
	// snapshot; or null when sending the whole game is about as small.
	public byte[] PatchFrom(EncodedSnapshot earlier) {
		Lazy<byte[]> patch = patches.GetOrAdd(Convert.ToHexString(earlier.Hash), _ => new(() => MakePatch(earlier)));
		return patch.Value;
	}

	private byte[] MakePatch(EncodedSnapshot earlier) {
		// A small change patches to well under a fiftieth of the JSON, which
		// is a fraction of the whole game compressed, without compressing it
		// to compare. A larger patch is only worth it if it's clearly smaller
		// than the whole game.
		byte[] patch = SnapshotCompression.CompressPatch(Json, earlier.Json, Json.Length / 64)
			?? SnapshotCompression.CompressPatch(Json, earlier.Json, Compressed.Length * 3 / 4);
		if (patch == null) {
			return null;
		}
		byte[] payload = new byte[2 * LanProtocol.HashBytes + patch.Length];
		earlier.Hash.CopyTo(payload, 0);
		Hash.CopyTo(payload, LanProtocol.HashBytes);
		patch.CopyTo(payload, 2 * LanProtocol.HashBytes);
		return payload;
	}
}

// A snapshot as a client read it: the game's JSON and its hash.
public sealed record ReceivedSnapshot(byte[] Json, byte[] Hash);

// reconnectToken is the token the host gave this player when they took
// their seats, to have them back after losing the connection; null to join
// afresh.
public record HelloInfo(int version, string playerName, string reconnectToken = null);

// A guest may take several seats, for players taking turns at their machine,
// so each seat can have its own player's name; null for the guest's name.
public record ClaimSeatInfo(ID playerID, string playerName = null);

// A human player's place in the game, and who has taken it. In a new game
// whose guests choose their civilizations, a guest's civilization is null
// until they choose one, which means a random one. A disconnected seat is
// held for the guest who lost their connection to it, and nobody else can
// take it; an away seat's turns end by themselves, since the host chose to
// go on without its player until they are back. team is the player's team,
// or 0 for none (see GameSetup.Teams.cs).
public record SeatInfo(ID playerID, string civilization, string playerName, bool isHost, string takenBy,
	bool disconnected = false, bool away = false, int team = 0);

// A civilization a guest can choose, with what the lobby shows about it.
public record CivilizationChoice(string name, string leader, string noun, string leaderArtFile, List<string> traits);

// civilizations is what guests can choose from, or null when the game's
// civilizations are already set (a saved game, or one already created).
// creatingGame is true while the host creates the world, when choices are
// closed. yourSeats are the seats this guest has taken, in turn order.
// simultaneousTurns is whether the humans will play their turns at once.
// reconnectToken is this guest's, to say hello with to have its seats back
// if the connection is lost. hideUnseen is whether each guest is sent only
// what its players may know of the game. spectatorViews are the ways the
// host lets spectators see the game, and yourSpectatorView, for a spectator,
// the way it's sent the game now. teams is how many teams players can
// choose among (numbered from 1), or 0 when they can't choose one: a
// free-for-all, or a game already created, whose seats show the teams it has.
// details is how the game is set up, as the Multiplayer Setup screen shows
// it (see LobbyDetails).
public record LobbyInfo(string hostName, List<SeatInfo> seats, List<ID> yourSeats, List<string> spectators = null,
	List<CivilizationChoice> civilizations = null, bool creatingGame = false, bool started = false,
	bool simultaneousTurns = false, string reconnectToken = null, bool hideUnseen = false,
	SpectatorViews spectatorViews = SpectatorViews.None, SpectatorViewInfo yourSpectatorView = null, int teams = 0,
	LobbyDetails details = null);

// How a game is set up, for everyone in its lobby to see: its name, the
// seconds each turn has (null for no limit), whether joining takes a
// password, the turn it's at (0 before it starts), and the settings and
// rules as the Multiplayer Setup screen lists them (see LobbySummary).
// scaledTurnTimer is the rules' scaled timer's formula, such as "16 s + 2 s
// per city + 1 s per unit", when turns are timed by it (see
// ScaledTurnTimer), and turnSeconds is then null; null otherwise.
//
// A server game's lobby (see doc/server-games.md) also has: closesIn, the
// seconds before the game server closes the lobby, as the host last knew
// them when it sent this, for each guest to count down from; closesPaused,
// whether the clock has stopped as the game starts; and serverGameId, the
// game once the host has put it on the server, for everyone to join it.
public record LobbyDetails(string gameName, double? turnSeconds, bool hasPassword, int turn,
	List<LobbySetting> settings = null, List<LobbyRule> rules = null, string scaledTurnTimer = null,
	double? closesIn = null, bool closesPaused = false, string serverGameId = null);

// A setting, such as "World Size:" and "Standard".
public record LobbySetting(string label, string value);

// A rule, such as "Allow Domination Victory", and whether it's on.
public record LobbyRule(string name, bool on, string tooltip = null);

// How a spectator sees the game: as all the civilizations at once, which is
// everything any of them knows, so what none of them has seen stays hidden;
// as one of them, which is what that civilization knows, as its player would;
// or the whole game.
public enum SpectatorViewMode {
	AllCivs,
	OneCiv,
	Omniscient,
}

// The ways the host lets spectators see the game.
[Flags]
public enum SpectatorViews {
	None = 0,
	AllCivs = 1,
	OneCiv = 2,
	Omniscient = 4,
	// The spectator's choice of the views that keep to what the
	// civilizations know.
	AsCivs = AllCivs | OneCiv,
	Any = AllCivs | OneCiv | Omniscient,
}

// A spectator's view of the game; playerID is the civilization's player
// for OneCiv.
public record SpectatorViewInfo(SpectatorViewMode mode, ID playerID = null) {
	public static SpectatorViews Flag(SpectatorViewMode mode) => mode switch {
		SpectatorViewMode.AllCivs => SpectatorViews.AllCivs,
		SpectatorViewMode.OneCiv => SpectatorViews.OneCiv,
		_ => SpectatorViews.Omniscient,
	};
}

// The civilization's name, or null for a random one, for one of the guest's
// seats; null for their first.
public record ChooseCivilizationInfo(string civilization, ID playerID = null);

// The team, from 1 to LobbyInfo.teams, for one of the guest's seats; null
// for their first.
public record ChooseTeamInfo(int team, ID playerID = null);

// The owner's choice of who plays an absent player until they're back (see
// LanHost.ChooseStandIn).
public record StandInInfo(ID playerID, StandIn standIn);

// The players this guest plays, in turn order; empty for a spectator. The
// token is as in LobbyInfo.
public record StartInfo(List<ID> yourPlayerIDs, string reconnectToken = null);

// A host's answer to a discovery broadcast. hasPassword is whether joining
// takes the game's password, and version the host's LanProtocol.Version (0
// from a host too old to say), which a guest must match to join.
//
// The rest is for the game list's columns (owner's request, 2026-10-28: a
// server browser like Steam's): the name the host gave the game (null for
// none), its seats with the host's own, taken and in all, the map's size
// as "100x100", the turn, the game's type as "Eternal War", and whether
// anyone may watch. Each is optional, so that an older host's reply, which
// lacks them, still reads, with blanks (seatsTotal 0 for not known).
public record DiscoveryReply(string hostName, int port, int openSeats, bool started, bool hasPassword = false, int version = 0,
	string gameName = null, int seatsTotal = 0, int seatsTaken = 0, string mapSize = null, int turn = 0, string gameType = null,
	bool spectatorsAllowed = true);

// The host asks for the game's password: the salt to make its verifier
// with and the nonce to sign (see GamePassword). wrong is true when the last
// answer was wrong, and attemptsLeft how many more the host takes.
public record PasswordChallengeInfo(string salt, string nonce, bool wrong = false, int attemptsLeft = GamePassword.MaxWrongAttempts);

// A spectator as the host knows it: its ID, which is its own, and its name.
public record SpectatorInfo(int id, string name);

// A guest's answer to a PasswordChallengeInfo.
public record PasswordInfo(string proof);


// Whose turn it is and how long they have had it, for the scoreboard, and
// which players are at their machines. secondsAllowed is null when turns have
// no time limit. playersToMove are the humans yet to finish their turn, in
// turn order: with simultaneous turns, everyone the clock is running for, and
// otherwise at most the active player. awayPlayers are those the host went on
// without, whose turns end by themselves until they are back. In a server
// game, ownerPlayerID is the player of whoever set it up, who may choose who
// plays an absent player until they're back: computerPlayers are those the
// computer plays, and hotseatPlayers those the owner plays at their own
// machine (see LanHost.ChooseStandIn).
public record TurnClockInfo(ID activePlayerID, int turn, double secondsElapsed, double? secondsAllowed, List<ID> connectedPlayers,
	List<ID> playersToMove = null, List<ID> awayPlayers = null, ID ownerPlayerID = null, List<ID> computerPlayers = null,
	List<ID> hotseatPlayers = null);

// Who hears a line of the game's chat: every human player in the game, or
// the players on the speaker's team (see GameChat).
public enum ChatChannel {
	All,
	Team,
}

// A line a guest says, as one of their seats (null for their first).
public record ChatSayInfo(ChatChannel channel, string text, ID playerID = null);

// A line of the game's chat, as the host passes it on: who said it (their
// name in the game, and their player), on which channel, and for Team, the
// team. from is null for a notice from the host to the one who spoke, like
// "You aren't on a team.", which has no channel to speak of.
public record ChatLineInfo(ChatChannel channel, string from, string text, ID playerID = null, int team = 0);
