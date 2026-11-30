using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using C7Engine;
using C7Engine.Network;
using C7GameData;
using C7GameData.Save;
using C7GameServer;
using EngineTests.Utils;
using Xunit;

namespace EngineTests.Network;

// A server game's lobby as the host's game hosts it (see
// doc/server-games.md): the lobby's clock, which the host takes from the
// game server and the guests count down from, and the game the lobby
// became, for everyone to join on the server.
public class ServerLobbyTest : IDisposable {
	public ServerLobbyTest() {
		EngineStorage.ResetNetworking();
	}

	public void Dispose() {
		EngineStorage.ResetNetworking();
	}

	private static void PumpUntil(LanHost host, LanClient client, Func<bool> condition) {
		Stopwatch pumping = Stopwatch.StartNew();
		while (!condition()) {
			if (pumping.Elapsed > TimeSpan.FromSeconds(30)) {
				throw new TimeoutException("The lobby never got there");
			}
			host.Poll();
			client.Poll();
			Thread.Sleep(5);
		}
	}

	private static LanHost NewLobby(SaveGame save) {
		return new LanHost("Host", save.Civilizations.First(c => !c.isBarbarian).name, guestSeats: 1, save.Civilizations,
			port: 0, answerDiscovery: false, listenOn: IPAddress.Loopback);
	}

	[Fact]
	public void GuestsCountDownFromTheClockTheHostSends() {
		SaveGame save = SaveGameFixture.TwoHumanSave();
		using LanHost host = NewLobby(save);
		Assert.Null(host.LobbyClosesIn);
		using LanClient ann = LanClient.Connect("127.0.0.1", host.Port, "Ann");
		PumpUntil(host, ann, () => ann.Lobby != null);
		// An ordinary lobby has no clock.
		Assert.Null(ann.LobbyClosesIn);

		host.SetLobbyClock(900);
		PumpUntil(host, ann, () => ann.LobbyClosesIn != null);
		double first = ann.LobbyClosesIn.Value;
		Assert.InRange(first, 895, 900);
		Thread.Sleep(300);
		Assert.True(ann.LobbyClosesIn < first);
		Assert.True(host.LobbyClosesIn < 900);

		// Stopped as the game starts: it stands still for both.
		host.SetLobbyClock(42.5, paused: true);
		PumpUntil(host, ann, () => ann.Lobby.details.closesPaused);
		Thread.Sleep(100);
		Assert.Equal(42.5, ann.LobbyClosesIn);
		Assert.Equal(42.5, host.LobbyClosesIn);
		Assert.Equal("0:43", GameServerProtocol.Countdown(ann.LobbyClosesIn.Value));
	}

	[Fact]
	public void TheGuestsAreToldTheGameOnTheServer() {
		SaveGame save = SaveGameFixture.TwoHumanSave();
		using LanHost host = NewLobby(save);
		using LanClient ann = LanClient.Connect("127.0.0.1", host.Port, "Ann");
		PumpUntil(host, ann, () => ann.Lobby != null);
		Assert.Null(ann.Lobby.details.serverGameId);
		host.ServerGameId = "GAME123456";
		PumpUntil(host, ann, () => ann.Lobby.details.serverGameId != null);
		Assert.Equal("GAME123456", ann.Lobby.details.serverGameId);
	}

	[Fact]
	public void ALobbyForTheRelayListensOnlyOnThisMachine() {
		SaveGame save = SaveGameFixture.TwoHumanSave();
		using LanHost host = NewLobby(save);
		Assert.True(host.GuestsChooseCivilizations);
		Assert.Throws<System.Net.Sockets.SocketException>(() => {
			using System.Net.Sockets.TcpClient outside = new();
			IPAddress other = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
				.SelectMany(n => n.GetIPProperties().UnicastAddresses)
				.Select(a => a.Address)
				.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
				?? throw new System.Net.Sockets.SocketException();
			outside.Connect(other, host.Port);
		});
	}

	[Theory]
	[InlineData(900, "15:00")]
	[InlineData(899.4, "15:00")]
	[InlineData(899, "14:59")]
	[InlineData(60, "1:00")]
	[InlineData(59.2, "1:00")]
	[InlineData(9, "0:09")]
	[InlineData(0.1, "0:01")]
	[InlineData(0, "0:00")]
	[InlineData(-3, "0:00")]
	public void TheCountdownReadsAsMinutesAndSeconds(double seconds, string shown) {
		Assert.Equal(shown, GameServerProtocol.Countdown(seconds));
	}

	[Fact]
	public void TheTimeoutSaysHowLongTheLobbyHad() {
		Assert.Equal("The lobby closed because the game didn't start within 15 minutes.", GameServerProtocol.LobbyTimedOut());
		Assert.Equal("The lobby closed because the game didn't start within 1 minute.", GameServerProtocol.LobbyTimedOut(60));
		Assert.Equal("The lobby closed because the game didn't start within 90 seconds.", GameServerProtocol.LobbyTimedOut(90));
	}
}
