# The owner's own Civ3 play, from their saves

What the owner's real Civ3 Conquests games look like, set beside Civ3's AI in the same games and beside OpenCiv3's Advanced AI in our trials (doc/ai-roadmap.md, Track 2, "Baseline and loss analysis", 2026-11-01).

**These are snapshots of one player's games, not a benchmark.** Most of them are on bigger maps and at higher difficulty than our trials, the saves are wherever they happened to stop, and several are probably the same game at different turns. They show what a good human does differently, not by how much.

## What the saves are

- 40 saves (38 in Saves, 2 in Saves\MP). QueryCiv3 read all of them.
- 7 are turn-0 starts. 3 more have no cities yet (turns 8 and 35).
- 30 are mid or late games, turns 28 to 376:
  - 21 single-player games against the stock Civ3 AI at Emperor, Demigod or Deity (one at Regent): 8 on 100x100 maps with 8 civs (our trial size), 3 on 130x130 with 12 civs, the rest on 160x160 with 16 civs.
  - 1 hotseat/LAN game with 3 humans and 4 AIs ("GG MP SO MP3", Emperor, 100x100).
  - 4 MDJ games with 3 humans each: MGShboMedieval twice (turns 69 and 87), SGMRomeCeltOttos (turn 28), SGMArabsVikingsOttos (turn 62). They carry a 210 KB rule set and everyone starts in the Middle Ages in Monarchy, which matches the MPTournamentMDJ rules (not Medieval Japan).
- The tool reads turn, difficulty, map, civs and, for each civ, cities, citizens, units by kind, government, techs, gold, wars and owned land. The game year didn't come out (the DATE text is empty), so turns only.

## The numbers

How to read the table:
- "Captured?" counts the human's cities whose names are on another civ's city list. That's a guess: it counts flipped cities too, and misses renamed ones.
- "Land/city" is owned land tiles per city.
- "AI" is the average Civ3 AI civ in the same save.
- "Advanced" is our Regent trials on 100x100 Continents maps with 8 civs: about 4 cities at turn 50, 11.5-12 at turn 100, 16.7 at turn 150 and 17.4 at turn 200, with about 45-48 military units at turns 100-150.

| Save | Turn | Level, map | Human cities (captured?) | Citizens | Workers | Military | Govt | Techs (AI) | Land/city (AI) | AI cities, mil |
|---|---|---|---|---|---|---|---|---|---|---|
| fr new | 50 | Deity, 160 | 5 (0) | 8 | 1 | 7 | Despotism | 2 (7.6) | 8.4 (10.9) | 7.7, 23 |
| inca 2 | 52 | Demigod, 160 | 6 (0) | 8 | 6 | 9 | Despotism | 12 (9.9) | 11.7 (10.8) | 7.0, 20 |
| chinaHugeDom | 75 | Emperor, 160 | 10 (0) | 16 | 7 | 19 | Despotism | 14 (10.0) | 12.1 (16.3) | 4.1, 23 |
| maoPeninsula | 82 | Deity, **100/8** | 13 (0) | 31 | 7 | 15 | Despotism | 13 (16.4) | 9.1 (13.8) | 9.7, 35 |
| maya1 | 89 | Demigod, 130 | 11 (4) | 36 | 19 | 19 | Despotism | 9 (16.1) | 9.2 (13.7) | 11.6, 36 |
| maoDeityBehindOnTech | 90 | Deity, 160 | 15 (0) | 42 | 11 | 44 | Despotism | 8 (14.7) | 9.0 (12.6) | 12.8, 60 |
| china OWN | 126 | Emperor, 160 | 37 (14) | 135 | 45 | 65 | Despotism | 23 (18.9) | 10.6 (14.5) | 12.2, 33 |
| cartwonder1 | 139 | Demigod, 160 | 13 (0) | 36 | 9 | 10 | Despotism | 20 (15.3) | 9.2 (12.3) | 8.7, 66 |
| china continents | 152 | Emperor, **100/8** | 25 (8) | 99 | 29 | 34 | Anarchy | 25 (24.1) | 7.5 (13.4) | 9.6, 34 |
| japSnow | 162 | Emperor, 160 | 27 (0) | 63 | 32 | 28 | Despotism | 9 (21.9) | 9.4 (16.8) | 15.2, 68 |
| china cont | 169 | Emperor, **100/8** | 28 (10) | 152 | 25 | 17 | Republic | 28 (27.8) | 8.8 (13.3) | 11.2, 46 |
| iroq v french | 184 | Demigod, **100/8** | 21 (10) | 182 | 27 | 45 | Republic | 37 (37.3) | 10.2 (13.0) | 13.5, 60 |
| FR good island | 193 | Demigod, 160 | 31 (11) | 177 | 15 | 109 | Monarchy | 29 (24.9) | 8.2 (13.9) | 15.2, 118 |
| japan v mongols | 210 | Emperor, **100/8** | 38 (23) | 269 | 28 | 37 | Republic | 40 (39.3) | 11.0 (14.8) | 16.0, 62 |
| iroq demi | 216 | Demigod, **100/8** | 32 (17) | 256 | 43 | 56 | Republic | 43 (45.4) | 12.0 (12.1) | 13.4, 63 |
| fr deity | 216 | Deity, 160 | 20 (0) | 149 | 2 | 22 | Republic | 37 (29.1) | 8.0 (13.5) | 16.3, 151 |
| cartwonder2 | 225 | Demigod, 160 | 34 (0) | 211 | 27 | 37 | Republic | 40 (22.6) | 9.1 (12.6) | 9.6, 102 |
| india toa | 245 | Emperor, 130 | 82 (49) | 677 | 104 | 142 | Republic | 55 (47.5) | 15.6 (17.0) | 16.2, 70 |
| netherlands | 245 | Demigod, 160 | 44 (12) | 434 | 32 | 76 | Republic | 41 (24.3) | 9.4 (12.6) | 10.0, 124 |
| iroq behind | 284 | Demigod, **100/8** | 34 (22) | 315 | 42 | 202 | Republic | 62 (55.7) | 11.0 (12.3) | 11.5, 53 |
| iroqDeityPeninsula | 289 | Deity, **100/8** | 40 (14) | 440 | 41 | 174 | Republic | 54 (57.0) | 10.8 (12.0) | 23.7, 159 |
| cartwonder3 | 314 | Demigod, 160 | 44 (3) | 426 | 5 | 163 | Republic | 59 (34.4) | 9.0 (12.6) | 10.3, 128 |
| eng demigod | 335 | Demigod, 130 | 69 (32) | 645 | 25 | 193 | Republic | 64 (55.0) | 7.8 (11.8) | 9.3, 71 |
| greece square island | 376 | Emperor, **100/8** | 13 (0) | 162 | 9 | 40 | Republic | 53 (29.4) | 7.5 (11.1) | 4.4, 104 |

Multi-human games (each human civ; AI average in brackets):

| Save | Turn | Level | Human civs: cities, workers, military, government | AI cities, mil |
|---|---|---|---|---|
| SGMRomeCeltOttos (MDJ) | 28 | Emperor | Rome 7, 8, 5; Celts 4, 6, 6; Ottomans 4, 6, 4; all Monarchy | 6.2, 12 |
| SGMArabsVikingsOttos (MDJ) | 62 | Regent | Arabia 21, 32, 14; Ottomans 7, 9, 5; Scandinavia 9, 6, 18; all Monarchy | 5.8, 10 |
| MGShboMedieval (MDJ) | 69 | Emperor | Hittites 19, 27, 26; Babylon 14, 15, 32; Ottomans 7, 9, 19; all Monarchy | 9.0, 19 |
| MGShboMedieval (MDJ) | 87 | Emperor | Hittites 30 (9 captured?), 48, 48; Babylon 15, 27, 32; Ottomans 11, 19, 17 | 7.2, 18 |
| GG MP SO MP3 | 102 | Emperor | Greece 13, 12, 26; Persia 5, 3, 12; Ottomans 14, 11, 28; all Despotism | 6.5, 22 |

We can't tell which civ in the multi-human games is the owner.

## What the human does differently

- **More cities, and they keep adding them.** Early on they're only a little ahead: 5-6 cities at turn 50, about what Advanced has (~4) and fewer than the Deity/Demigod AIs. By turn 80-90 they have 11-15 (Advanced has ~9-11 at that point). After turn 100 they pull away: 25-28 cities at turn 150-170 on the 100x100 maps, against Advanced's ~17 and the Civ3 AIs' ~11. They don't stop when the land runs out, which is exactly where Advanced stalls (turns 100-125).
- **Much of that growth is conquest.** In the later 100x100 games roughly a third to two thirds of their cities have foreign names: 10 of 28, 10 of 21, 17 of 32, 22 of 34, 23 of 38. On bigger maps it's the same: India 49 of 82, England 32 of 69. Advanced rarely conquers. The exceptions are wonder or builder games (the cartwonder series, fr deity, japSnow, greece square island), where they took almost nothing.
- **Denser cities.** They own about 8-10 land tiles per city, against 12-14 for the Civ3 AI in the same games, so they pack their cities closer together. The AI civs on our 100x100 maps own about 13 tiles each.
- **A small army for their size, except when they go to war.** In peaceful stretches they have well under one military unit per city: 17 for 28 cities, 10 for 13, 34 for 25. That's below the Civ3 AIs (34-68) and below Advanced's 45-48. When they decide to conquer, the army is huge and modern: 160-200 units late on, mostly Cavalry/Infantry/Artillery, with bombers and armies.
- **About one worker per city or more.** They usually have 0.9-1.6 workers per city: 45 for 37, 29 for 25, 43 for 32, 48 for 30 in MDJ. Captured workers count here. Civ3's AI aims at about 0.85, the same as Advanced unless `workers-1-2` is on. The exceptions are a few late builder saves (fr deity has 2 workers for 20 cities).
- **Stays in Despotism late too, then goes straight to Republic.** This is the surprise. They are in Despotism at turns 126, 139 and 162 in three games, in anarchy at turn 152, and in Republic at 169 and later. They skip Monarchy, except in one game (FR good island, Monarchy at turn 193). That isn't faster than Advanced (Despotism to ~105-135). The difference is where they land: Republic, not Monarchy. In MDJ everyone starts in Monarchy.
- **They save gold.** They often hold 3,000-4,700 gold in mid game while the AIs sit near zero (cartwonder1 4,445 at turn 139, china OWN 4,669 at turn 126, china continents 3,195 at turn 152). Presumably it's for rushing, upgrades or a revolution.
- **Techs level with the AI, not ahead.** On the 100x100 maps their tech count is within a few of the AI average. On the big Demigod maps they're well ahead late (59 vs 34, 41 vs 24). Two saves are far behind (japSnow 9 techs at turn 162 with only Warriors; maoDeityBehindOnTech). These look like deliberate challenge or experiment games, so don't read them as normal play.

## How it was done

- The tool is `tools/human-games` (a console app on QueryCiv3, not in the solution or any test run).
- Arguments: the path to `conquests.biq`, then a folder of `.SAV` files.
- Units are sorted into kinds by their unit type's name (Settler, Worker, ship) and attack/defence; Civ3's unit strategy flags didn't separate settlers from workers.
- Military counts every land or air unit with attack, defence or bombard, so it includes Warriors kept as police.
- The saves were copied to a scratch folder first; the Steam folder was only read.

## Correction: the gold comes mostly from the Great Library

The owner pointed out that with the Great Library the science slider can be set to 0, since the Library hands over techs known to two other civs, so gold piles up. The summary tool now prints each civ's tax/science/luxury rates and its great wonders. Of the saves where the human held more than about 2,000 gold, four of five had the Great Library: cartwonder1 (4,445 gold, science 0), cartwonder2 (5,899), china continents (3,195) and FR good island (2,869); china OWN also ran science at 0 with it. The exception is netherlands (2,965 gold, no Great Library, science 70%). So the banked gold is mostly a side effect of the Great Library strategy, not money saved for a war; don't read "bank gold, then strike" into it. The conquest pattern (a third to two thirds of later cities captured, with armies a tech step ahead) still stands.

## The same games with the Advanced AI in the seat (2026-12-30 and 31)

The first part of this page sets the owner's games beside our trials on other maps. Here the Advanced AI plays the owner's own games: the same world, the same civs at the same starts, the same level.

### How it works

- OpenCiv makes Civ3's own maps, so the seed and the settings in a save give the game's world again. In every game that was played, no tile differed.
- A Civ3 save also holds the history of its game. One late save tells how many cities and how much land the owner had at every turn before it, and which towns they had taken.
- `tools/human-games/seat.py` reads the saves, plays each game again from its first turn, and sets the two side by side at the same turns. The saves are only read.
- The Advanced AI gets none of an AI's bonuses here. It pays full price, has a person's free soldiers, a person's content citizens and a person's luck against barbarians (`tools/ai-ladder --share person`). Its rivals are Standard AIs with everything the level gives them.
- There are 188 saves of 126 single-player games by the usual rules: 68 at Emperor, 32 at Demigod, 14 at Monarch, 10 at Deity and 2 at Regent. Most are on maps of 100x100 to 160x160 with 8 to 16 civs.

### How far to trust it

- The rivals are our Standard AI, not Civ3's own. They grow alike: at Emperor a rival had 9.2 cities at turn 100 in Civ3 and 8.3 here, and 10.7 in both at turn 150. At Demigod it's 12.0 and 11.9, then 12.3 and 13.6.
- Each game is compared only up to the turn of its last save. So there are fewer games at the later turns, and those are the ones somebody wanted to play on with.
- Some were never meant to be won fast: games of wonders, challenges and experiments. Several saves were set aside in the middle of a war.
- There is one game of the AI for each of the owner's. A single game says little; the averages of 30 and more say something.

### Cities

| Level | Turn | Games | Cities: person | AI, 0.20.0's rules | AI, 0.21.0 | Taken: person | AI, 0.20.0's rules | AI, 0.21.0 |
|---|---|---|---|---|---|---|---|---|
| Monarch | 50 | 14 | 3.9 | 4.1 | 4.3 | 0.2 | 0.0 | 0.0 |
| Monarch | 100 | 14 | 11.6 | 13.1 | 17.4 | 1.1 | 0.0 | 0.0 |
| Monarch | 150 | 9 | 18.0 | 27.8 | 33.9 | 2.9 | 2.9 | 4.8 |
| Monarch | 200 | 8 | 31.4 | 47.0 | 57.8 | 11.6 | 18.0 | 21.6 |
| Emperor | 50 | 68 | 4.6 | 4.1 | 4.7 | 0.0 | 0.0 | 0.0 |
| Emperor | 100 | 61 | 13.6 | 13.5 | 16.3 | 0.6 | 0.0 | 0.0 |
| Emperor | 150 | 47 | 20.7 | 23.6 | 28.4 | 5.0 | 2.6 | 3.8 |
| Emperor | 200 | 27 | 28.0 | 37.7 | 49.0 | 12.8 | 14.3 | 20.5 |
| Demigod | 50 | 29 | 5.4 | 4.1 | 4.8 | 0.0 | 0.0 | 0.0 |
| Demigod | 100 | 22 | 16.5 | 13.0 | 15.4 | 1.3 | 0.0 | 0.0 |
| Demigod | 150 | 15 | 27.1 | 17.7 | 22.5 | 9.9 | 1.3 | 3.5 |
| Demigod | 200 | 8 | 36.0 | 22.6 | 28.9 | 18.0 | 10.4 | 11.0 |
| Deity | 50 | 10 | 5.7 | 3.9 | 4.6 | 0.1 | 0.0 | 0.0 |
| Deity | 100 | 6 | 13.3 | 11.2 | 12.8 | 1.3 | 0.0 | 0.0 |
| Deity | 150 | 6 | 23.5 | 15.7 | 17.5 | 8.3 | 1.0 | 1.5 |
| Deity | 200 | 4 | 30.8 | 16.5 | 21.5 | 11.5 | 0.8 | 5.0 |

### At the turns of the saves

**Demigod.** Turns 75 to 109: 11 saves, turns 145 to 189: 9 saves.

| | Turns 75-109: person | AI, 0.20.0's rules | AI, 0.21.0 | Turns 145-189: person | AI, 0.20.0's rules | AI, 0.21.0 |
|---|---|---|---|---|---|---|
| Cities | 15 | 12 | 14 | 34 | 24 | 30 |
| Citizens a city | 2.7 | 2.3 | 2.3 | 6.7 | 5.8 | 5.4 |
| Techs | 15 | 13 | 13 | 30 | 25 | 27 |
| Gold | 471 | 92 | 88 | 414 | 184 | 204 |
| Shields a turn | 48 | 27 | 38 | 197 | 173 | 190 |
| Shields wasted, % | 27 | 10 | 14 | 34 | 18 | 21 |
| Trade a turn | 65 | 56 | 65 | 400 | 296 | 335 |
| Science, % | 48 | 82 | 67 | 37 | 33 | 33 |
| Luxuries, % | 21 | 9 | 18 | 32 | 17 | 18 |
| Taxes, % | 31 | 9 | 15 | 31 | 50 | 49 |
| Worked tiles with a mine, % | 46 | 10 | 34 | 46 | 38 | 51 |
| Worked tiles with irrigation, % | 17 | 26 | 27 | 32 | 35 | 24 |
| Worked tiles with a road, % | 73 | 73 | 66 | 84 | 80 | 79 |
| Specialists, % of the citizens | 3 | 6 | 6 | 4 | 11 | 10 |
| Workers a city | 1.2 | 0.9 | 0.9 | 1.5 | 1.2 | 1.2 |
| Soldiers a city | 2.0 | 1.7 | 1.5 | 1.4 | 3.7 | 3.3 |
| Cities with a Temple, % | 7 | 4 | 5 | 11 | 40 | 47 |
| Cities with a Library, % | 3 | 0 | 0 | 57 | 50 | 56 |
| Cities with a Marketplace, % | 0 | 0 | 0 | 34 | 13 | 15 |
| Cities with Barracks, % | 21 | 0 | 2 | 31 | 52 | 50 |
| Cities with a Granary, % | 7 | 1 | 1 | 4 | 8 | 14 |
| Cities with an Aqueduct, % | 0 | 0 | 0 | 26 | 14 | 7 |
| Cities with a Courthouse, % | 0 | 0 | 0 | 20 | 1 | 2 |
| Cities with a Harbor, % | 0 | 0 | 1 | 27 | 14 | 13 |
| Cities with a University, % | 0 | 0 | 0 | 10 | 0 | 0 |
| Cities with Walls, % | 0 | 0 | 0 | 1 | 10 | 15 |

**Emperor.** Turns 75 to 109: 10 saves, turns 145 to 189: 28 saves.

| | Turns 75-109: person | AI, 0.20.0's rules | AI, 0.21.0 | Turns 145-189: person | AI, 0.20.0's rules | AI, 0.21.0 |
|---|---|---|---|---|---|---|
| Cities | 14 | 13 | 15 | 24 | 28 | 35 |
| Citizens a city | 2.7 | 2.3 | 2.3 | 6.0 | 4.6 | 4.6 |
| Techs | 18 | 16 | 16 | 28 | 27 | 28 |
| Gold | 350 | 120 | 146 | 675 | 173 | 217 |
| Shields a turn | 45 | 23 | 35 | 156 | 123 | 160 |
| Shields wasted, % | 25 | 33 | 27 | 34 | 26 | 26 |
| Trade a turn | 59 | 48 | 67 | 281 | 233 | 273 |
| Science, % | 73 | 74 | 67 | 54 | 33 | 40 |
| Luxuries, % | 21 | 16 | 14 | 24 | 18 | 15 |
| Taxes, % | 6 | 10 | 19 | 23 | 49 | 45 |
| Worked tiles with a mine, % | 46 | 12 | 28 | 50 | 24 | 38 |
| Worked tiles with irrigation, % | 20 | 26 | 32 | 24 | 42 | 36 |
| Worked tiles with a road, % | 74 | 68 | 61 | 80 | 73 | 74 |
| Specialists, % of the citizens | 1 | 4 | 5 | 4 | 16 | 15 |
| Workers a city | 0.9 | 0.8 | 0.9 | 1.0 | 1.0 | 1.0 |
| Soldiers a city | 1.7 | 1.7 | 1.5 | 1.5 | 2.7 | 2.4 |
| Cities with a Temple, % | 1 | 1 | 2 | 7 | 22 | 26 |
| Cities with a Library, % | 9 | 0 | 0 | 56 | 36 | 38 |
| Cities with a Marketplace, % | 0 | 0 | 0 | 34 | 2 | 4 |
| Cities with Barracks, % | 17 | 1 | 2 | 26 | 25 | 28 |
| Cities with a Granary, % | 10 | 1 | 3 | 8 | 2 | 4 |
| Cities with an Aqueduct, % | 0 | 0 | 0 | 19 | 3 | 3 |
| Cities with a Courthouse, % | 0 | 0 | 0 | 23 | 0 | 2 |
| Cities with a Harbor, % | 0 | 0 | 0 | 18 | 3 | 4 |
| Cities with a University, % | 0 | 0 | 0 | 11 | 3 | 3 |
| Cities with Walls, % | 0 | 0 | 1 | 2 | 4 | 5 |

### Played to the end

The owner's 39 most successful campaigns are those in which they had a third of the world's cities at the last save, or had taken 20. The AI played each of them to the end by a person's rules, three times with other dice:

| Level | Campaigns | Games | Won with 0.20.0's rules | Won with 0.21.0 |
|---|---|---|---|---|
| Regent | 2 | 6 | 6 | 6 |
| Monarch | 4 | 12 | 11 | 12 |
| Emperor | 22 | 66 | 56 | 56 |
| Demigod | 7 | 21 | 4 | 7 |
| Deity | 4 | 12 | 0 | 1 |
| All | 39 | 117 | 77 | 82 |

- **It wins seven games in ten.** With 0.21.0 it won 22 of the campaigns with all three dice and 11 with some of them. It never won six: three on Deity, two on Demigod and one at Emperor.
- **How:** 67 by Domination, 13 with the spaceship and 2 by culture, on average on turn 294. It lost 19 to a rival's spaceship, 6 to a rival's culture, 4 each to a UN vote and a rival's Domination, and 2 on points. In 12 of the 35 lost games it had conquered its whole home continent.
- **Against 0.20.0's rules** five more wins may be chance (12 games were won only with the new rules, 7 only with the old). The land isn't: 29.2% on turn 200 instead of 23.5% (5.7 ± 0.9 more), and 48.0% on turn 300 instead of 44.1% (3.9 ± 1.5 more; a game already won counts as 70%).
- **At the owner's last save,** on average on turn 242, it has more cities than they had in 24 of the 39 campaigns and fewer in 14. With 0.20.0's rules it was 16 and 23. On Demigod it has half of theirs: 29 to 60.

### What it shows

- **At Monarch and Emperor the AI is ahead of the owner from turn 75 on.** At Emperor it has 16.3 cities on turn 100 where they had 13.6, and 49.0 on turn 200 where they had 28.0.
- **On Demigod and Deity it keeps up until about turn 75 (10 cities each).** Then the owner's early wars tell: on turn 150 they have 27.1 cities to its 22.5 on Demigod, and 23.5 to 17.5 on Deity. With the rules of 0.20.0 it was behind from the start.
- **At the owner's last save** it has more cities in 74 of the 105 games saved on turn 100 or later (on average on turn 200) and fewer in 29. With the rules of 0.20.0 it was 52 and 49. By level it is now 12 and 1 at Monarch, 50 and 11 at Emperor, 7 and 14 on Demigod, 3 and 3 on Deity.

What the two do differently, from the units, buildings and wars at the same turns:

- **The owner attacks about 40 turns sooner**, on Demigod and Deity mostly with Archers, against towns that have few guards yet. A town costs them about one attacker. It costs the AI four attackers and two defenders: it waits until its whole army is clearly stronger, and then meets better guards behind walls. An AI made to go as early gained nothing from it, in three forms.
- **They know more techs early on:** 13 against 8 on Demigod and Deity between turns 61 and 80, and still two more between turns 75 and 109. They had met more civs and had gold to trade with.
- **Later that evens out.** Between turns 145 and 189 both have 28 techs at Emperor, about 160 shields and 280 trade a turn. On Demigod the owner is still ahead by a tenth in techs and a fifth in trade.
- **They pay for fewer soldiers.** In Republic, on turns 166 to 200, the AI has 20 to 24 defenders where the owner has 2 to 5, and pays about 100 gold a turn for its units where they pay 7 to 22. A growing part of their towns stands empty, from 20% before turn 100 to 77% after turn 200.
- **They build for money and growth, the AI for borders and war.** Between turns 145 and 189 a third of their towns have a Marketplace and about a fifth each an Aqueduct, a Courthouse and a Harbor. The AI has those in 2 to 15% of its towns, but more Temples (26% and 47% at Emperor and Demigod, they 7% and 11%) and Barracks.
- **Their towns are bigger:** 6.0 citizens at Emperor to the AI's 4.6, and 6.7 to 5.4 on Demigod. 4% of their citizens are specialists, and 10 to 15% of the AI's.

### What it changed in the AI

Playing these games showed faults that a thousand games of the ladder had hidden behind the AI's bonuses:

- A worker that thought again halfway through a job left the work it had done behind: 4 to 12% of all the workers' turns.
- The scout was called back to the capital every morning. On turn 60 the AI had met 1.7 civs where the owner had met 3.8, and so had fewer to trade techs with.
- The first tech was chosen before the rule that heads for a better government came into play.
- A town whose settler waited for one more citizen put its shields into something cheap, which then came out of the settler's.
- A civ alone on its island, or with a strait between it and free land, sat there without ships.

The rules that came out of it were tried twice: by a person's rules on the owner's own maps (120 to 340 games a series), and with the bonuses the Advanced AI has in a normal game on maps of the ladder (480 games to turn 200). Each game drew its own mix of the rules, and a rule's gain is what the games with it had more than those without. The plus-minus is one standard error, so anything below twice that may be chance.

| Rule | Setting | By a person's rules | With the AI's bonuses |
|---|---|---|---|
| Workers come from the towns that lose the least by it, mostly outer ones | `WorkerMakers` | | 3.9 ± 1.4% of the land |
| A worker finishes the job it has begun | `FinishJobs` | | 3.6 ± 1.4% of the land |
| A shield counts double when the workers choose what to do first | `ShieldsSoon` 2 | | 3.4 ± 1.2% of the land |
| In Despotism tiles are planned for what they yield then | `RuleAhead` 15 | | 2.3 ± 1.4% of the land |
| Something cheap comes before a settler only if there is time for both | `FillExactly` | | 1.9 ± 1.2% of the land |
| Until there are railroads, towns deep in our land have no guard | `BareTowns` 2 | | 1.2 ± 1.2% of the land |
| "Deep" is five turns from a neighbour's fastest soldiers, not ten | `GuardReach` 5 | 1.0 ± 0.6 towns on turn 160 | 3.5 ± 1.8 towns |
| The tiles around the productive core come first | `CoreFirst` .3 | 1.0 ± 1.2 towns | 7.1 ± 2.0% of the land on Huge maps, nothing on Standard ones |
| Food counts for more while there is land to settle | `SettlingFood` 2.5 | 0.8 ± 1.0 towns | 3.4 ± 1.8 towns |
| Two soldiers look for the others before the first settler | `EarlyScouts` 2 | 1.1 ± 0.4 towns on turn 120, and a fifth more research | -0.5 ± 1.1 towns |
| Five soldiers explore early on, not three | `OpeningScouts` 5 | 0.6 ± 0.4 towns on turn 120 | 4.4 ± 1.9 towns |
| No settler waits for an escort that is on its way, unless a person is near | `EscortWait` 0 | 0.9 ± 0.4 towns on turn 120 | 4.8 ± 1.8 towns |
| Nor for one that isn't | `LoneWait` 0 | 0.6 ± 0.3 towns on turn 120 | -0.2 ± 1.1 towns |
| Ships cross water they are over by nightfall; a civ alone on its island has some early | `Crossings`, `IslandSite` | 17.7 towns instead of 12.3 where we start on an island | 0.1 ± 1.8 and 1.0 ± 1.9 towns |
| Each stack goes for a town no other is after | always on | 2.3 ± 1.2 towns | |
| Stacks reckon with guards still to come and wait for strangers in their way | `Arrivals` | 2.2 ± 1.2 towns | 0.3 ± 1.1 towns |
| The nearest towns are taken first | `NearFirst` 4 | 1.9 ± 1.3 towns | 0.9 ± 1.8 towns |
| Roads join all our towns | `RoadNet` 16 | 1.5 ± 0.9 towns | 0.3 ± 1.8 towns |
| Fewer siege engines go with the army | `GunShare` .2 | 3.2 ± 1.2 towns | -0.4 ± 1.1 towns, and 22 ± 10 shields a turn more |

Six more had helped by a person's rules and did harm with the bonuses, so they are out again; the roadmap lists them.

Whole games then showed what turn 200 couldn't: the version with these rules led until then and won no more games. Played on from 53 positions of turn 200, two causes came out:

- **Guards count for the strength the AI goes to war with.** Without guards in its inner towns it thought itself weaker than it was, waited longer and took fewer towns. So once there are railroads, every town has a guard again.
- **One foreign unit could stop a whole army.** A single Horseman of a civ at peace with us stood on the only land bridge to the enemy, and ninety soldiers waited before it for 24 turns. Now a stack waits three days, then goes around, or fights its way through if it is strong enough.

With both, the AI has 3.9 ± 1.4 towns more on turn 300 from the same positions, and has won 23 of the 53 games by then instead of 18.

### Still open

- An early war on Demigod and Deity: the owner has 1.3 towns taken by turn 100 there, the AI none.
- The pay for its units in Republic. Letting the idle ones go helped by a person's rules and did harm with the AI's bonuses. A small country that arms only for what it can pay wins no more games either (see the roadmap).
- The attackers a town costs.
- Bigger towns: whether Marketplaces, Aqueducts and Harbors sooner, and fewer specialists, would pay for the AI as they do for the owner.
