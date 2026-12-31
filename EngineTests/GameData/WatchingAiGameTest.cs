using System.Linq;
using System.Threading.Tasks;
using C7Engine;
using C7GameData;
using EngineTests.Utils;
using Xunit;

namespace EngineTests.GameData;

// Watching the AIs play (observer mode): the game can be watched as any
// civilization or with everything shown, without changing whose turn it
// pauses at or giving anyone orders, and paused every so many turns.
public class WatchingAiGameTest : IClassFixture<SaveGameFixture>, System.IDisposable {
	private readonly SaveGameFixture fixture;

	public WatchingAiGameTest(SaveGameFixture fixture) {
		this.fixture = fixture;
		// Engine message queues are static; parallelization is disabled repo-wide (XunitSettings.cs)
		EngineStorage.messagesToUI.Clear();
		EngineStorage.pendingMessages.Clear();
	}

	public void Dispose() {
		if (EngineStorage.gameData != null) {
			EngineStorage.gameData.observerMode = false;
			EngineStorage.gameData.watchedAs = null;
		}
		EngineStorage.messagesToUI.Clear();
		EngineStorage.pendingMessages.Clear();
	}

	private async Task<C7GameData.GameData> WatchedGame() {
		new MsgSetAnimationsEnabled(false).send();
		EngineStorage.ProcessNextMessageToEngine();
		await CreateGame.createGame(SaveGameFixture.LoadSave(new C7Engine.Lua.GameMode.Config("civ3")), (_) => fixture.behaviors);
		C7GameData.GameData gameData = EngineStorage.gameData;
		gameData.observerMode = true;
		foreach (Player p in gameData.players) {
			p.isHuman = false;
		}
		TurnHandling.WatchAs(gameData, null);
		return gameData;
	}

	private static Player AnotherCiv(C7GameData.GameData gameData) =>
		gameData.players.First(p => !p.IsIndependent && !p.defeated && p.id != EngineStorage.activePlayerID);

	[Fact]
	public async Task WatchingAsACivOnlyChangesTheView() {
		C7GameData.GameData gameData = await WatchedGame();
		ID pausesAt = EngineStorage.activePlayerID;
		Assert.NotNull(pausesAt);
		Assert.True(gameData.ShowsEverything);
		Assert.Equal(pausesAt, EngineStorage.uiControllerID);

		Player other = AnotherCiv(gameData);
		TurnHandling.WatchAs(gameData, other.id);
		Assert.False(gameData.ShowsEverything);
		Assert.Same(other, gameData.GetUIControllerPlayer());
		Assert.Equal(pausesAt, EngineStorage.activePlayerID);

		TurnHandling.WatchAs(gameData, null);
		Assert.True(gameData.ShowsEverything);
		Assert.Equal(pausesAt, EngineStorage.uiControllerID);
	}

	[Fact]
	public async Task TheGamePlaysOnWhileWatchedAsAnotherCiv() {
		C7GameData.GameData gameData = await WatchedGame();
		Player other = AnotherCiv(gameData);
		TurnHandling.WatchAs(gameData, other.id);
		int turn = gameData.turn;

		new MsgEndTurn { turn = turn, playerID = EngineStorage.activePlayerID }.send();
		EngineStorage.ProcessNextMessageToEngine();
		MsgStartTurn started = EngineWaits.WaitForStartTurnMessage();

		Assert.Equal(turn + 1, gameData.turn);
		Assert.Equal(EngineStorage.activePlayerID, started.player.id);
		Assert.Equal(other.id, gameData.watchedAs);
		Assert.Equal(other.id, EngineStorage.uiControllerID);
	}

	[Fact]
	public async Task EverythingIsShownOnceTheWatchedCivIsDestroyed() {
		C7GameData.GameData gameData = await WatchedGame();
		ID pausesAt = EngineStorage.activePlayerID;
		Player other = AnotherCiv(gameData);
		TurnHandling.WatchAs(gameData, other.id);
		other.defeated = true;

		Task turn = TurnHandling.AdvanceTurn();
		EngineWaits.WaitForStartTurnMessage();
		await turn;

		Assert.True(gameData.ShowsEverything);
		Assert.Equal(pausesAt, EngineStorage.activePlayerID);
		Assert.Equal(pausesAt, EngineStorage.uiControllerID);
	}

	[Fact]
	public async Task TheWatchedCivStaysWhenTheOneThePausesAreAtIsDestroyed() {
		C7GameData.GameData gameData = await WatchedGame();
		Player pausedAt = gameData.GetPlayer(EngineStorage.activePlayerID);
		Player other = gameData.players.Last(p => !p.IsIndependent && !p.defeated && p != pausedAt);
		TurnHandling.WatchAs(gameData, other.id);
		pausedAt.defeated = true;

		Task turn = TurnHandling.AdvanceTurn();
		EngineWaits.WaitForStartTurnMessage();
		await turn;

		Assert.NotEqual(pausedAt.id, EngineStorage.activePlayerID);
		Assert.Equal(other.id, gameData.watchedAs);
		Assert.Equal(other.id, EngineStorage.uiControllerID);
	}

	[Fact]
	public async Task AWatcherGivesNoOrders() {
		C7GameData.GameData gameData = await WatchedGame();
		MapUnit unit = gameData.GetPlayer(EngineStorage.activePlayerID).units.First();
		EngineStorage.pendingMessages.Clear();

		new MsgSetFortification(unit.id, true).send();
		Assert.Empty(EngineStorage.pendingMessages);

		gameData.observerMode = false;
		new MsgSetFortification(unit.id, true).send();
		Assert.Single(EngineStorage.pendingMessages);
	}

	[Fact]
	public void PausesEverySoManyTurns() {
		WatchPace pace = new(10) { TurnsBetweenPauses = 5 };
		pace.PlayOnFrom(10);
		Assert.False(pace.PausesAt(14));
		Assert.True(pace.PausesAt(15));
		pace.PlayOnFrom(15);
		Assert.False(pace.PausesAt(19));
		Assert.True(pace.PausesAt(20));

		pace.TurnsBetweenPauses = 0;
		Assert.Equal(1, pace.TurnsBetweenPauses);
		pace.TurnsBetweenPauses = 1_000_000;
		Assert.Equal(WatchPace.MaxTurnsBetweenPauses, pace.TurnsBetweenPauses);
	}

	[Fact]
	public void ThePaceCanChangeWhilePlayingOn() {
		WatchPace pace = new(0) { TurnsBetweenPauses = 100 };
		pace.PlayOnFrom(0);
		Assert.False(pace.PausesAt(30));

		pace.TurnsBetweenPauses = 20;
		Assert.True(pace.PausesAt(30));
		pace.TurnsBetweenPauses = 200;
		Assert.False(pace.PausesAt(150));

		pace.PauseSoon();
		Assert.True(pace.PausesAt(151));
		pace.PlayOnFrom(151);
		Assert.False(pace.PausesAt(152));
	}
}
