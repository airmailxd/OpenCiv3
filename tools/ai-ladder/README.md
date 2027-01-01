# AI ladder

Plays whole games of one Advanced AI civ against a field of Standard AIs, with
no window and no human, and counts its successes. The Advanced AI has to succeed
in 75% of the games on a rung before it moves on to the next:

| Rung | Advanced AI | Standard AIs |
| --- | --- | --- |
| 1 | Monarch | Chieftain |
| 2 | Monarch | Regent |
| 3 | Monarch | Monarch |
| 4 | Monarch | Emperor |
| 5 | Emperor | Demigod |
| 6 | Demigod | Deity |

In a game the Advanced AI gets what the Standard AI gets from the game's level.
Here it gets less, to show what its play alone is worth: its rung's level, and
half of that level's cheaper shields and free units (`AiBonuses.LadderShare` in
`C7Engine/C7GameData/AiBonuses.cs`). `--share standard` gives it everything.

A game is a success if the Advanced AI wins it, or if it conquers its whole home
continent on a Continents map, whoever wins later: at some point no rival has a
city left there, and if one has landed since, at least 90% of the continent's
land is still ours at the end. The summaries show outright wins beside the
successes.

## A rung

From the repository's root, in PowerShell:

```powershell
python tools/ai-ladder/ladder.py snapshot C:/temp/ladder-build
powershell -ExecutionPolicy Bypass -File tools/advanced-ai-training/run-throttled.ps1 -Cores 12 -MemGB 8 `
  -Run "python tools/ai-ladder/ladder.py exam 1 --build C:/temp/ladder-build --out C:/temp/ladder --saves trials"
```

- `snapshot` builds the runner and copies it with the rules, so that later
  builds don't disturb a run.
- `run-throttled.ps1` gives the games only idle time, on 12 cores here.
- `exam` plays seeds 1-20 (`--seeds` for others) and says whether the rung was
  passed. Results go to `<out>/<name>/results.jsonl`; seeds already there
  aren't played again, so a run that was stopped goes on where it was.
- With `--saves trials`, each game is saved as it ended, to
  `trials/<name>/<name>-seed-<n>.json`, which the game loads like any other
  of its saves: you then play the Advanced AI's civ.
- With `--spares 1041-1100`, a map that is too hard for the Advanced AI is
  replaced by the first of these of its kind (Pangaea or Continents): each map
  it fails on is played twice more with other dice (`--dice`), and one that
  fails all three times is too hard. If a replay is a success, the first game
  still counts as a failure. The result without any replacement is printed too.

`ladder.py run NAME --advanced LEVEL --standard LEVEL ...` plays any other
match, and `ladder.py show DIR/NAME ...` prints summaries again. To compare with,
`--seat Standard` has a Standard AI play the Advanced AI's civ on the same maps,
and `--field Advanced` makes all its rivals Advanced AIs.

## The games

Civ3's standard rules on a Standard map (100 x 100, 70% water) with 8 civs,
roaming barbarians and all the usual victories, up to turn 540. Even seeds are
Pangaea, odd ones Continents. The seed also picks the Advanced AI's civ and
start. The same seed and build always play the same game, but a small change to
the AI leads to quite another one, so compare averages over many seeds.

## One game

```powershell
C:/temp/ladder-build/AiLadder.exe --advanced Monarch --standard Monarch --seed 7 --turns 200 --log game.log --log-only Conquest
```

The Advanced AI has rules that hold only in a game with a person: it guards its
workers, guns and coasts better, and its towns' guards keep up with the person's
weapons. None of these games has one, so `--person 1` makes it take its nearest
rival for a person (the rival still plays as before). Try that too after a change
to those rules.

`--scenario EternalWar` (or another `GameScenario`) plays that game type under its
own rules, `--accelerated 0` turns its accelerated production off (the Advanced AI's
planners only play without it), and `--victory Regicide` adds a victory condition.
The Advanced AI is made for the normal game, though: that is what counts.

`--like FILE.SAV` plays a game of Civ3 again from its first turn: OpenCiv3 makes the
same map from the save's seed and settings, tile for tile, with the same civs at the
same starts and on the same level, and the Advanced AI takes the person's seat. With
`--share person` it gets nothing that a person doesn't. The save is only read (with the
rules of the installed Civ3, or `--biq`), and the result says how many tiles differ:
none, unless somebody made the map by hand. `tools/human-games/GotmReader` tells how
the person did, turn by turn; `--every 5 --state FILE` tells it of the AI.

The game's window stands still for as long as one step of the AIs takes. With
`--frames FILE` a game is played as the window does, and the file tells how long
each turn and its longest frame took. Look there after a change to the planners,
on the biggest map and with several Advanced AIs: `--world Huge --field Advanced`.

The options are listed at the top of `Program.cs`. For a closer look at a run,
`timeline.py DIR SEED` prints one game turn by turn, and `economy.py DIR ...`
compares what the civs make. `--habits FILE` tells how the Advanced AI does some
things that people notice when they play against it: what its workers' turns go
into, what the towns with Barracks build, how well the outer towns are built up,
and which towns have guards though nobody could reach them.
