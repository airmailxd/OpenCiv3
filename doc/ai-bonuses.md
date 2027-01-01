# What the AIs get that a human doesn't

A review of every advantage the Standard AI has over a human player, and what the Advanced AI gets of it. The rules are in `C7Engine/C7GameData/AiBonuses.cs`; the levels' numbers are in `C7/Lua/civ3/ruleset.json` (`difficulties`), as in Civ3.

## By difficulty level

| Level | Shields and food to grow | Free units, and per city | Extra start units (defenders / attackers / settlers / workers) | Longest anarchy | Techs between AIs |
|---|---|---|---|---|---|
| Chieftain | **200%** | – | – | no cap | 110 |
| Warlord | **120%** | – | – | no cap | 120 |
| Regent | 100% | – | – | no cap | 130 |
| Monarch | 90% | 4 + 1 | 2 / 1 / 0 / 0 | 4 turns | 140 |
| Emperor | 80% | 8 + 2 | 4 / 2 / 0 / 1 | 3 | 150 |
| Demigod | 70% | 12 + 3 | 6 / 3 / 1 / 2 | 2 | 160 |
| Deity | 60% | 16 + 4 | 8 / 4 / 1 / 2 | 2 | 170 |
| Creator (Sid) | 40% | 24 + 8 | 12 / 6 / 2 / 4 | 1 | 200 |

- **Shields and food:** everything the AI builds costs this share of a human's price, and its cities need this share of a human's food to grow. On Chieftain and Warlord it is a handicap.
- **Free units:** kept without upkeep, on top of the government's.
- **Techs between AIs:** when two AIs trade techs, the seller settles for less than the tech's worth; the higher the number, the less.

## On every level

These don't show in the level's numbers.

| Advantage | What it does |
|---|---|
| Research at Regent's price | From Monarch up a human pays more for each tech: 10/9 on Monarch, 10/8 on Emperor, 10/7 on Demigod, 10/6 on Deity. The AI never does. |
| Regent's content citizens | Two citizens in each city are born content. A human has one from Emperor up. |
| Regent's corruption | 90% of the map's optimal city number. A human has 85% on Monarch, down to 60% on Deity. |
| Cheap hurrying | It pays 2 to 5 parts of the price in (level + 3), Chieftain being level 0: on Monarch a third of it for a defender, half for most buildings. |
| 200% against barbarians | A human has 100% on Monarch and nothing on Deity. |
| Goody huts at Monarch's odds | A guess of this project; Civ3's odds for AIs aren't documented. |
| The whole map in view | It plans with every tile and unit in sight, explored or not. |
| Easy terms among AIs | AIs hire each other for wars and swap resources on terms of their own, and don't hold broken deals against each other. A human pays a markup (up to 12% on Monarch, 16% on Emperor, 20% on Deity) and is judged by reputation. |

**No discount on building maintenance.** The house rules that could give one (`AiHouseRules`: maintenance, corruption, content citizens, veterans) are all neutral in the standard rules. What makes a Temple or a Colosseum cheap for the Standard AI is the lower shield price, the hurry discount and the free units, which leave it more gold.

## What the Advanced AI gets

**In a game: everything the Standard AI gets, at the game's own level** (owner, 2027-01-01), the handicap of Chieftain and Warlord included. The two differ only in how they play. One thing isn't an advantage it was given but how it plays: it plans with what it has explored and can see, and the Standard AI with the whole map.

**In trials it gets less**, to show what its play alone is worth. It plays one level below the game's, never with a handicap:

| | Standard AI | Advanced AI in trials |
|---|---|---|
| Level | the game's | one lower, at least Regent |
| Food to grow | the level's share | a human's |
| Shields | the level's share | half of its level's discount (95% on Monarch, 90% on Emperor, 85% on Demigod) |
| Free units | the level's | half of its level's |
| Start units, longest anarchy | the level's | its level's |
| Research | Regent's price | a human's price on its level |
| Techs between AIs | at the level's rate | at full worth |
| Hurrying | discounted | a human's price |
| The map | all of it | what it has explored and can see |
| Content citizens, corruption, barbarians, huts | Regent's, Regent's, 200%, Monarch's odds | the same |
| Alliances and resource swaps with Standard AIs | easy terms among AIs | the same: they answer it as they answer each other |

The shares are in `AiBonuses.Share`, null in a game. The trials start from `AiBonuses.LadderShare` and can change it (`tools/ai-ladder`, `--share production=100,support=100,start=100,research=human`, or `--share standard` for what a game gives). All the results below are with the trials' shares.

To set it beside a person's own games it can also do without all of it: `--share person` gives it no bonus of any kind, and a person's content citizens, corruption, martial law, barbarian fights, huts and anarchy (`AiBonuses.LivesAsAPerson`). One thing is left: the Standard AIs still deal with it as with each other, without the markup a person pays.

## What each share is worth

Two experiments on Monarch against Emperor, 576 games each on 48 maps, to turn 250. Each game switched the shares and more than 40 other settings at random. The chance of success is estimated from the position at turn 250; ± is one standard error.

| Share | Changed | Chance of success, in points |
|---|---|---|
| Free units | 50% to none | −6.9 ± 2.7 |
| Free units | 50% to 100% | +5.2 ± 2.7 |
| Start units | 100% to none | −5.2 ± 2.8 |
| Shields | 50% to none | −1.9 ± 2.7 |
| Shields | 50% to 100% | −2.8 ± 2.7 |

Free units count, probably because upkeep eats much of what a small empire earns. The shield discount makes no difference that can be measured at this level, so it could go to nothing. (Measured before the later war rules.)

One level higher, on Emperor against Demigod, both count. The same kind of experiment gave +13.1 ± 3.3 points for shields from 50% to 100% and +9.1 ± 3.2 for free units from 50% to 100%. In whole games, 48 maps each:

| Shields | Free units | Successes | Games won | Average win |
|---|---|---|---|---|
| 50% | 50% | 35 (73%) | 29 | turn 318 |
| 50% | 100% | 36 (75%) | 34 | turn 294 |
| 100% | 100% | 41 (85%) | 36 | turn 285 |

A success is a game won or, on a Continents map, the whole home continent conquered. (Measured before the later rules for settlers, trade and scouting.)

On Demigod against Deity, the highest step of the ladder, whole games on 48 maps each, with later versions:

| Shields | Free units | Successes | Games won | Average win |
|---|---|---|---|---|
| 50% | 50% | 33 (69%) | 21 | turn 288 |
| 50% | 50% | 34 (71%), a later version | 23 | turn 279 |
| 100% | 100% | 42 (88%) | 33 | turn 267 |

Even at 100% it has only the shields and free units of a Standard AI one level below, and no help with growth or research.

## Half is enough

The final version (30 December 2026) with half of both, on maps it had never played:

| Advanced against Standard | Maps | Successes | Games won |
|---|---|---|---|
| Monarch against Chieftain, Regent, Monarch | 20 each | all | all |
| Monarch against Emperor | 20 | 18 (90%) | 17 |
| Emperor against Demigod | 60 | 47 (78%) | 43 |
| Demigod against Deity | 60 | 44 (73%) | 39 |

The ladder asks for 75%, and lets a map that is lost three times out of three be replaced as too hard. With that rule the last three rows are 19 of 20, 50 of 60 and 52 of 60. So half of the level's bonus passes every step, the last one only thanks to that rule. With the earlier versions above, the full bonus brought 6 to 9 more successes in 48 games on the last two.
