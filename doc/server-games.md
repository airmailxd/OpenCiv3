# Server games

Games that live on a server rather than on one player's machine, so friends
can play them over days or weeks, together when they're all online and in
turn when they aren't. Eventually all online play may go this way; LAN games
and relay games (Host Online) stay as they are.

## What players see

- Each player has an account on the server: a username and a password.
  Anyone can sign up from the game. There's no email, so a forgotten password
  is reset by whoever runs the server.
- **My Games** lists the server games the player is in, in two lists:
  **Your Turn** and **Another Player's Turn**. Each shows the game's title
  (the host chose it), the player's current era as an icon, and whose turn it
  is.
- When it's their turn a player can **Play**: connect and take their turn.
- When it isn't, they can **View**: connect and look at their cities, units,
  production and advisors, but not act.
- **New Server Game** opens a **lobby**, where the players gather live and
  choose their civilizations before the game starts (see "Lobbies" below).
- **Open Games** lists the lobbies open, and the server games with seats
  still free. A player picks a lobby, gives its password if it has one, and
  joins it; or picks a game, and claims a civilization in it, a seat that's
  theirs from then on.
- A game starts once every seat is claimed: at once, for a game started
  from its lobby. It waits for each player as long
  as it takes: there's no turn timer and no notification in this version.

## Lobbies

New Server Game opens the Multiplayer Setup screen as the game's lobby,
live, as a LAN game's is: the host sets the game up, players join it, take
the Open slots, and choose their civilizations, with the
lobby's chat, until the host launches.

- **Joining.** The lobby is listed under Open Games, above the games, with
  its host, the players in it of its seats (the host among them), and the
  time left. Join Lobby (with the password, if the host set one) asks the
  game server, which records the account as one of the lobby's and says
  where it is; the game then joins it through the relay, as a LAN guest
  joins a game hosted online, under the account's name, and takes the
  first Open slot. Each player has one slot.
- **The countdown.** The server closes a lobby 15 minutes after it opened
  unless its game has started. The host and every guest see "Lobby closes
  in 14:59" on the screen's top border, counting down; the last minute is
  red. Everyone is sent seconds left, never a time of day, so no one's
  clock matters: the server tells the host, every few seconds, and the
  host tells its guests in the lobby's state.
- **Closing.** At 0:00 the server closes the lobby: it's gone from Open
  Games, and joining, changing or starting it is refused. The host and the
  guests go back to the main menu, told that the lobby closed because the
  game didn't start within 15 minutes. If the host leaves, or the lobby
  closes otherwise, the guests go back to the main menu too, told why.
- **Launch**, once every Open slot is taken (or closed), tells the server
  the game is starting, which stops the clock, so a world slow to make
  isn't cut off. The host's game makes the world with the civilizations
  the players chose and puts it on the server with each seat given to the
  account that chose it; the server takes only accounts that joined the
  lobby through it. The game is then full and begins, and the host and the
  guests all go into it, each with their own session, as Play does, with
  no trip through the menus. If making the world fails, the players can
  choose again, and the clock goes on.

## Turns: together or in turn

At the start of each turn the server looks at who's connected:

- Everyone connected: the humans move at once (simultaneous turns).
- Anyone missing: the humans move one at a time, in turn order, as in a
  hotseat game. Whoever is next plays when they connect; the others can View.

A turn played in turn becomes simultaneous as soon as every human is
connected: those still to play it begin at once, alongside whoever is moving,
and everyone is sent the game again. A simultaneous turn stays that way. If a
player drops partway through a simultaneous turn, the others can still finish theirs; the dropped player's
turn stays open until they come back, and the next turn is played in turn.
The computer players move on the server once the humans have finished.

With a turn timer, turn 0 isn't timed: the game waits for every human to end
it, and the timer starts with turn 1, as in Civ3's multiplayer games.

Between those, when nobody is connected, the game is at rest: "whose turn it
is" is the first human in turn order who hasn't finished this turn.

## A player who doesn't come back

While the game waits on a human who isn't connected, whoever set the game up
(its owner, if connected) is offered two choices in the waiting banner:

- **Continue with AI**: the computer plays that civilization until its
  player reconnects, then hands it back. A turn the game was waiting on is
  played by the computer at once.
- **Play their turns myself**: the owner plays that civilization's turns at their
  own machine, with the curtain between the two as in a hotseat game, until
  its player reconnects and takes the seat back.

The game stays online either way. The owner can change the choice, or go back
to waiting for the player, by right-clicking them on the scoreboard, or with
**Wait for Them Instead** on the curtain before a turn they'd play.

The game server's host enforces it (`LanHost.ChooseStandIn`, frame
`ChooseStandIn`): only the owner's choice counts, and only for a human who
isn't connected. Everyone is told (the turn clock's `computerPlayers` and
`hotseatPlayers`, and the scoreboard's c and h). The choice is kept in the
save (`SavePlayer.standIn`), so a worker hosting the game again keeps to it;
the save still has the player as human, so they keep their seat. A player
the computer plays isn't waited for when deciding whether turns are played
at once; one the owner plays counts as here while the owner is.

## Getting back into a game

A game whose connection is lost reconnects by itself. The server closes a game
about a minute after its last player has gone, and opens it again under a new
join code and with new seat tokens. So when the relay says the host is away
or no longer knows the code (a computer that slept overnight), the game asks the server where the
game is now, as Play does, and goes on there (`LanClient.FindGameAgain`). If
the server refuses, as when the session has ended or the game needs a newer
version, the player is told why and sent to Server Games.

## In the game

The game server itself is kept in a separate, private repository, which
builds with this one's engine. What's here is the game's side:

- **The protocol**: `C7Engine/Network/GameServerProtocol.cs`, the HTTP API
  the game and the server speak, which the server takes from here.
- **The version**: `C7Engine/VERSION` (`OpenCivVersion`), which the game sends
  with each request; the server requires the version its own engine has and
  refuses an older game, so the two are released together.
- **The client**: `C7Engine/Network/GameServerClient.cs`, for signing up and
  logging in, My Games, Open Games, lobbies (opening, updating, joining,
  starting and closing one, and uploading its game), uploading a game,
  claiming a seat, and joining a game (`JoinGameAsync`), which connects
  through the relay with a token for the player's own seat.
- **Lobbies**: the host's lobby is a `LanHost` made with
  `GuestsChooseCivilizations`, listening only on the loopback and hosted
  online through the relay the server names (`LanHost.HostOnline`). Its
  clock (`LanHost.SetLobbyClock`, `LobbyClosesIn`) goes to the guests in
  `LobbyDetails.closesIn` and `closesPaused`, from which each counts down
  (`LanClient.LobbyClosesIn`); the game it became, in
  `LobbyDetails.serverGameId` (`LanHost.ServerGameId`). LanProtocol
  version 22. The screens: `MultiplayerSetupScreen.ServerGame.cs` (the
  host), `LanLobby.ServerLobby.cs` (a guest), `LobbyCountdown.cs` (the
  countdown), and Open Games in `ServerGamesScreen.cs`.
- **The server's host**: the server plays each game with this engine, as a
  dedicated `LanHost` (`LanHost.Dedicated`): one with no player of its own,
  that lets in only the seats' tokens. It refuses a player's commands when
  it isn't their turn (`LanHost.MayActNow`), so a player who joins to View
  plays on when their turn comes. As each turn begins
  (`EngineStorage.newTurnBeginning`) it has the humans move at once if
  they're all connected, and in turn otherwise
  (`LanHost.ChooseTurnsFromWhoIsConnected`); a turn played in turn becomes
  simultaneous once they all are (`LanHost.MoveAtOnceOnceEveryoneIsHere`).
- **The screens**: `C7/UIElements/ServerGames/` (Server Games on the main
  menu: log in, My Games, Open Games, and joining a game) and
  `MultiplayerSetupScreen.ServerGame.cs` (a new server game's lobby).
- **Saving**: the server saves a server game as it's played, so in one the
  game's Save Game says so rather than saving what the player's machine has,
  which is only what their civilization can see.

## Started by another program

A program the player has logged in to already (a hub with games in it) can
start this one straight into server games, with no second login, by these
arguments after `--`: `--server=<url>`, the game server for this run, in
place of the one in the settings, which isn't changed; `--server-game=<id>`,
to join that game at once (Play or View, as the server says) with no menu,
and quit when the player leaves it, or once they've seen why it couldn't be
joined, or give up joining, as the program waits for the game to end; and
`--server-games`, to open Server Games at once, closing to the main menu.
The session comes in the environment, as `C7_SERVER_USER` and
`C7_SERVER_TOKEN`, and is used for that run only: it isn't saved in C7.ini
nor written to the log, and neither is a login made in that run. Without
`--server=` the other two are ignored. See
`C7/UIElements/ServerGames/ServerHandoff.cs`.
