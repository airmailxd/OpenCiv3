using System;
using System.Linq;
using System.Threading;
using C7Engine.Network;
using C7GameServer;
using Godot;
using Serilog;

// Joins a server game for Play or View: asks the game server to connect us
// (which may start a worker and load the game, so it can take a while), joins
// the worker through the relay with our seat's token, and goes into the game
// once the worker sends it, as a LAN guest coming back to its seat does. A
// game just started from its lobby is joined this way too, by the host and
// every guest.
//
// It hangs off the scene tree's root rather than the menu, and polls the
// client each frame until the game comes, since nothing else polls it before
// the game scene is up.
public partial class ServerGameJoining : Node {
	private static readonly ILogger log = Log.ForContext<ServerGameJoining>();

	private string gameId;
	private string gameTitle;
	// Whether the player joins to play or to view; null to go as the server
	// says, as for a game just started from its lobby.
	private bool? play;
	// From a lobby, whose screen is done with: if the game can't be joined,
	// the player goes to the main menu, with Server Games open.
	private bool backToMenuOnFailure;
	private readonly CancellationTokenSource cancel = new();
	private AcceptDialog dialog;
	private LanClient client;

	public static void Begin(SceneTree tree, string gameId, string title, bool? play = null, bool backToMenuOnFailure = false) {
		tree.Root.AddChild(new ServerGameJoining {
			gameId = gameId,
			gameTitle = title ?? "the game",
			play = play,
			backToMenuOnFailure = backToMenuOnFailure,
		});
	}

	public override async void _Ready() {
		dialog = new AcceptDialog {
			Title = play switch { true => "Play", false => "View", null => "Server Game" },
			DialogText = $"Connecting to \"{gameTitle}\"...\nThe server may take a little while to load the game.",
			OkButtonText = "Cancel",
			Exclusive = true,
		};
		dialog.Confirmed += Cancel;
		dialog.Canceled += Cancel;
		AddChild(dialog);
		dialog.PopupCentered();

		log.Information("{Action} server game {Id} ({Title})", play switch { true => "Playing", false => "Viewing", null => "Joining" },
			gameId, gameTitle);
		ServerGameJoin join;
		try {
			join = await ServerGames.Client().JoinGameAsync(gameId, cancel.Token);
		} catch (OperationCanceledException) when (cancel.IsCancellationRequested) {
			return;
		} catch (Exception e) {
			log.Warning(e, "Couldn't join server game {Id}", gameId);
			if (e is GameServerException { SessionEnded: true }) {
				GameServerSettings.ForgetSession();
			}
			Fail(e.Message);
			return;
		}
		if (cancel.IsCancellationRequested) {
			join.Client.Dispose();
			return;
		}
		client = join.Client;
		LanSession.BeginJoining(client);
		ServerGames.JoinedClient = client;
		dialog.DialogText = $"Connected to \"{gameTitle}\". Waiting for the game...";
	}

	public override void _Process(double delta) {
		if (client == null) {
			return;
		}
		client.Poll();
		if (client.RejectedReason != null) {
			string reason = client.RejectedReason;
			client = null;
			LanSession.End();
			Fail(reason);
			return;
		}
		if (client.StartingGame != null) {
			GlobalSingleton global = GetNode<GlobalSingleton>("/root/GlobalSingleton");
			global.ResetLoadGameFields();
			global.SaveGame = client.StartingGame;
			client = null;
			// Back to Server Games when the player leaves the game.
			ServerGames.OpenOnMenu = true;
			if (LobbyDev.Role != null) {
				C7GameData.Save.SavePlayer mine = global.SaveGame.Players.Find(p => LanSession.Client?.PlayerIDs.Contains(p.id) == true);
				LobbyDev.Note($"in server game {gameId} as {mine?.civilization} ({mine?.name})");
				LobbyDev.Shot($"game-{LobbyDev.Role}", 12, quit: true);
			}
			GetTree().ChangeSceneToFile(LanSession.GameScene);
			QueueFree();
		}
	}

	private void Cancel() {
		cancel.Cancel();
		if (client != null) {
			client = null;
			LanSession.End();
		}
		Leave();
	}

	// Goes; to the main menu, with Server Games open, if there's no screen
	// to go back to.
	private void Leave() {
		if (backToMenuOnFailure && IsInsideTree()) {
			ServerGames.OpenOnMenu = true;
			GetTree().ChangeSceneToFile("res://UIElements/MainMenu/main_menu.tscn");
		}
		QueueFree();
	}

	// Says why we couldn't join, then goes.
	private void Fail(string reason) {
		dialog.Confirmed -= Cancel;
		dialog.Canceled -= Cancel;
		dialog.Title = "Couldn't connect";
		dialog.DialogText = $"Couldn't connect to \"{gameTitle}\": {reason}";
		dialog.OkButtonText = "OK";
		dialog.Confirmed += Leave;
		dialog.Canceled += Leave;
		if (!dialog.Visible) {
			dialog.PopupCentered();
		}
	}
}
