# AI behaviour review, October 2026

Three groups worked on this review. The local session reviewed the unit AI and fixed it. The PC session ("Civ3 Question Taker") reviewed the empire AI only and made no edits. A fallback review of the empire side was also done locally.

Every change that affects how strong the AI is was run through a paired `AiTrialTest`. Each trial played 8 generated games of 200 turns, on Pangaea and on Continents. Changes that made the AI weaker were dropped. The trial civs were compared against the same civs without the change. Numbers are the difference per civ, ± the standard error. A `*` means the difference is larger than two standard errors.

## Kept

| Change | Where | Trial (score, Continents / Pangaea) |
|---|---|---|
| Workers flee from visible enemies and skip jobs that enemies could reach. Settlers keep out of the land of civs they are at war with, and wait or fall back when fewer than 2 defenders are with them. At war, no city sites next to enemy land. | `AIThreat`, `WorkerAI`, `SettlerAI`, `SettlerLocationAI` | +12 / +126 |
| War campaign fixes: no cooldown after a won campaign; a civ planning a war that gets attacked switches to that war; a war that can't be reached doesn't block planning one that can; a stalled march regroups; the stack stays together after an attack on the way; a threatened captured city keeps 2 defenders. | `WarCampaign` | +115 / -48 |
| Economy fixes: capped cities no longer starve (the food penalty had been set to zero); threatened cities switch to building a defender; unit upgrades come after hurrying; courthouses count lost commerce; aqueducts and hospitals are wanted at the size cap; at peace, walls are built only near rivals. | `CityTileAssignmentAI`, `DevelopmentAI`, `ChooseProducible`, `PlayerAI` | +264 / +178 |
| Peace: an unreachable war is Even and ends in white peace; an even war ends in white peace after 30 turns (`warStartTurn` is saved); the peace price for a winner is now 20 per city, no more than a loser offers (25); no peace while allied against the enemy. | `PeaceAI`, `PlayerRelationship` | roughly 0 (rarely triggered in AI-only games) |
| The trespass war and joining an alliance require a war the AI would win: it can reach the enemy, it has no other war, and it is 1.5× the enemy plus that enemy's mutual protection partners. (Tribute demands did too, until they were replaced by Civ3's own demand gates; see the later section.) | `PeaceAI.WouldWinWarWith`, `TributeDemands`, `TerritoryDemands`, `PactAI` | roughly 0 (aimed at humans) |
| A settler's own walk lowers the value of a site more than 3 tiles away. | `SettlerLocationAI.FindSettlerLocation` | +16 / +56 |
| Workers road the gaps that join cities and luxury or strategic resources to the capital. This uses a quarter of the workers, on our own land only. | `WorkerAI.ComputeConnectionRoads` | +59 / -11 (a version using a third of workers on any land: -225* on Pangaea) |
| No extra workers for a disconnected city on another landmass, or once there are 1.5 workers per city. | `ChooseProducible` | +33 / +6 |
| With humans only: no techs, resources or gold per turn to a civ the AI plans to attack; no techs to a Furious civ; no strategic resources to a stronger civ on the same landmass; a premium on techs that 1 or fewer other civs know; incoming gold per turn is discounted from a risky payer. Between AIs these guards scored -322 on Pangaea, with fewer techs. | `TradeGuards`, `Player.WouldAcceptDealFrom` | not applicable |
| No trading with, or offering a right of passage to, a planned campaign target. An AI offers a human at most one deal every 10 turns, and the turn of the last offer is saved. | `PlayerAI.AttemptTrading`, `RightOfPassageAI` | not run |
| Bug fixes: city tiles count as roads in the trade network; luxuries are priced by what they are worth to the buyer; units fortified outside our land re-plan each turn; defenders go to a city they can reach and drop plans for cities that were lost; campaign members don't count as defenders; settlers re-check their site every turn and retarget within the same plan; a ferry is released when its settler retargets (this fixed a crash); idle workers go to a city; a human's automated worker recovers after an error. | various | not applicable |

## Tried and dropped (the AI got weaker)

- **Exact win odds** (the race-of-rounds probability): Continents -143. `EstimateChanceToWin` is badly calibrated: it reports 30% for a fight that is really about 16%. But the attack thresholds were tuned against it. Changing it would mean retuning the thresholds in a trial.
- **Defend home first** (drop a campaign while enemies are in our land): -136 / -80, with fewer cities captured*.
- **Peacetime barbarian hunting**: -60 / -120, with fewer citizens*.
- **Sending defenders by need** (more for the capital and threatened cities): -116 / +19, with a smaller army*.
- **Re-checking odds right before an attack**: -85 / -205, with fewer cities*.
- **Units on a path don't fight whatever steps onto it**: +25 / -220.
- **Garrison sorties and rethinking spare attackers**: within noise, so not adopted.
- **AI mood governing at the disorder check**: disorder fell 5 turns per civ*, but score was -167 / -100.
- **Disbanding units to stay solvent**: -10 / -37.
- **Per-city "at war" for production**: -38 / -16.
- **Dropping the mass wake at priority re-evaluation**: within noise.
- **`lean-military`** (an existing `AiExperiments` switch): -207 ± 127 on Pangaea, with fewer citizens*. Leave it off.

## Overall

These figures compare the final code against Development, across the same 8 seeds each, as averages per civ. The runs are unpaired, so a gap smaller than about 100 in score is within noise.

- Pangaea: score 1676 → 1702, citizens 131 → 137, research 222 → 236 beakers, disorder 4.9 → 3.5.
- Continents: score 1671 → 1641, citizens 125 → 126, research 199 → 216 beakers, disorder 4.3 → 1.9.
- On both maps, fewer cities change hands (captures 6.4 → 3.4 on Pangaea), while attacks and attacks won hold steady or rise.

## Still open

- (The sea, air, pillaging and nuclear gaps first listed here are closed for the Standard AI; see the later sections.)
- Research has a single goal (Monarchy) and then always picks the cheapest tech.
- The choice between mine and irrigation ignores what the city needs (`terraforms.lua`).
- The `StrategicAI` priority layer has no effect beyond the mass wake.
- Refused offers to humans aren't remembered by kind; there is only the 10-turn limit.

## Sliders, war governments and start units (20 October)

Paired trials as above: 8 games of 200 turns on each map, the switch's civs against the same civs without it.

| Change | Where | Trial (score, Continents / Pangaea) | Result |
|---|---|---|---|
| `despotism-no-surplus`: in Despotism the AI takes back the last science step it gave up when the treasury can pay the small deficit, so it runs at about nothing a turn (the owner's decision). Before, it had a surplus on about 3% of its Despotism turns, nearly all from that overshoot. | `PlayerAI.SpendDespotismSurplus` | +167 ± 57* / +3 ± 79 (Continents: more cities*, citizens*, techs*, beakers*) | Kept |
| `war-government`: at war, the AI may change government when its war weariness level against an enemy is 2 or more under a government with war weariness, or when a war has lasted 30 turns. War weariness then counts for more in the choice, which favours Monarchy, Communism and Fascism. This follows chiefpaco (CFC 21298). | `GovernmentAI.WarPressure` | -29 ± 25 / +6 ± 47 (about 1 more turn of anarchy per civ) | Kept (the owner asked for it, and it is not clearly weaker) |
| `no-ai-luxury`: no luxury slider; only entertainers. This follows Ision (CFC 92917). | `PlayerAI.AdjustSliders` | -39 ± 62 / -36 ± 87 (disorder +3.2 / +1.7 city-turns, fewer citizens) | Dropped; the switch stays |
| The difficulty's AI start units come on the first turn the AI has a city, not only on turn 1. The flag is saved. | `Player.MaybeSpawnBonusUnits` | not run (a rules fix) | Kept |

## Stock war plotting, AI trade gate and the AI's extra optimal cities (20 October)

Paired trials as above, at Monarch: 8 games of 200 turns on each map. These follow code-level readings of the C3C 1.22 executable (compendium 08, sections 1.2 and 3.4.1).

| Change | Where | Trial (score, Continents / Pangaea) | Result |
|---|---|---|---|
| `war-plot-roll`: before it plots a war at peace, the AI must pass every one of Civ3's per-turn rolls (power rank, aggression, at war, anarchy, open land, war weariness, garrison, treasury). These replace waiting until no wide-open land is left (Flintlock, CFC 703785). | `StockWarPlotting.RollsToPlot` | +32 ± 44 / +76 ± 34* (wars declared -0.7 / -1.0*, cities lost -1.2* on Pangaea) | Kept |
| `war-target-score`: the AI picks its target by Civ3's score (power rank, distance, attitude, land units per city, pacts, trades, common enemies). Mutual protection partners are never targets, and others drop out at random. This replaces "the weakest neighbour, if we are 1.3 times as strong". The 1.3 check at the declaration stays. | `StockWarPlotting.Excluded`, `TargetScore` | +124 ± 67 / +87 ± 109 | Kept |
| Both together | | +42 ± 48 / +128 ± 56* (cities lost -1.6* on Pangaea) | Kept |
| `ai-trade-gate`: an AI talks trade with another AI only on a one in four roll each turn (C3X: "the base game's 1-in-4 gate before ai_negotiate_with_other_ai"). | `PlayerAI.RollsToNegotiate` | +25 ± 110 / -13 ± 169 | Kept (Civ3's rule; no measurable change) |
| `ai-ocn-bonus`: on Monarch and harder game difficulties, the AI's base optimal city number gets b/8, b/4 or b/2 more cities (C3X `ocn_formula.txt`, `n_ai`). | `Player.AiOptimalCityBonus` | +128 ± 89 / +34 ± 58 | Removed: against 24k cities from Civ3 saves, exact corruption matches fell from 77.9% to 69.3% with it |
| All four together | | +93 ± 51 / -93 ± 151 (military -134*, wars -1.2*) | within noise |
| The three without the trade gate | | -67 ± 95 / +34 ± 69 | within noise |

The combined runs move both ways by about one standard error, so they show no interaction beyond noise. All four switches became the default and are gone.

## Tribute gates and AI-AI tech prices (20 October)

These follow the compendium's second reading round (06, sections 6.8 and 6.9).

| Change | Where | Trial (score, Continents / Pangaea) | Result |
|---|---|---|---|
| Tribute demands use the stock gates that C3X re-creates (`injected_code.c`, `try_ai_demand_from_other_ai`). The AI asks only of a civ whose power place is at least half its own. It then makes a one-in-(own place) roll, an attitude roll (always passed at Cautious or worse), and an aggression roll. These replace a 5% chance a turn and the "stronger by the military advisor" check. No war follows a refused demand while the two have a mutual protection pact. The stock war-damage gate is left out because the engine does not track war damage. The owner's 40-turn cooldown stays in place of the stock 32 turns. | `TributeDemands.WouldDemandFrom`, `RollsToDemand`, `DemandFrom` | not run (AIs demand only from humans) | Kept |
| `ai-tech-buyer-price`: between AIs, a tech is priced at the buyer's research cost. Only civs the buyer knows count, and the buyer's own progress comes off. An AI with nothing more to give may buy for 100/rate of the value, never less than half (Soren Johnson, Apolyton 42905 and 48219). | `AiTechPricing`, `TradeOffer.GoldEquivalentFor`, `PlayerAI.TechDeal` | +82 ± 76 / -76 ± 88 (techs +1.8* / +3.3*, mid-game techs +1.4* / +1.3*, rights of passage +1.3* / +2.4*) | Kept (Civ3's rule, not clearly weaker); the switch is gone |

## Why AIs stopped declaring war after the stock war plotting (21 October)

With every civ playing by the stock plotting rules (8 games of 200 turns at Monarch, no switches), AIs declared about 0.2 wars each. Counting each gate in `StockWarPlotting.RollsToPlot` over those games (about 9,500 turns with 3 or more cities and no war within reach):

- The power-rank roll (1 in 32 - PowerRank, 1 in 4.5 on average) failed 66% of turns, and the aggression roll (1 in 12 at aggression 0) failed 92% of the rest. These are Civ3's own rules and directions (PowerRank 31 is the strongest, as in C3X's `power_rank` field).
- About one turn in seven of what was left passed the rest. The open-land roll applied 52% of the time and war weariness 23%. The garrison rolls (two defensive units per city) applied 77 to 93% of the time, and the treasury roll (under 16 gold per city) 92%. AI civs kept about 1.5 defensive and 1.5 offensive units per city and 5 gold per city.
- So about 35 plots came out of 64 civs and 200 turns, roughly what justanick's worked example in CFC 703785 gives (1/48 a turn for the strongest civ, 1/96 for the second). About half of them found a target: 2 in 3 civs at peace drop out at random, and some had no city within reach.
- At the declaration, WarCampaign's own check (1.3 times the target's strength) then turned down 10 of 18 campaigns on Continents and 22 of 29 on Pangaea. The stock code has no such check, and its target score favours the stronger civs.

| Change | Where | Trial (score, Continents / Pangaea) | Result |
|---|---|---|---|
| The garrison rolls and the target's land units per city count units by their BIQ AI strategy (AIOffense, AIDefense) in place of attack against defence. The Warrior and Chariot are offensive units in conquests.biq. A type with both strategies counts as defensive when at least as strong in defence. | `StockWarPlotting.IsOffensive`, `IsDefensive` | not run (a rules fix); all civs: wars 0.2 / 0.2 | Kept |
| `stock-declare`: a plotted war is declared once the attackers are gathered, without the 1.3 strength check (Flintlock: "War is declared only when the attack actually happens"). | `WarCampaign.Gather` | +11 ± 7 / -2 ± 38 (wars +0.1 / +0.2) | Kept; the switch is gone |
| `stock-treasury`: hurrying keeps 16 gold a city. | `DevelopmentAI.HurryProduction` | +38 ± 26 / +22 ± 29 | Dropped: treasuries rose only from 5.0 to 5.4 gold a city. The low treasury comes from the sliders, not from hurrying |
| `stock-garrison`: production favours defensive units up to 2 per city and offensive units up to 1 per city, by BIQ strategy (justanick, CFC 703785 #13; Ision, CFC 92917). | `ChooseProducible.StockGarrisonBonus` | -67 ± 54 / +64 ± 72 (units +9 / +15*) | Switch kept for the owner to decide; not the default |

AI trials with every civ AI and the same switches for all (8 games of 200 turns), per civ:

| Run | Wars declared | Captured | Attacks | Score |
|---|---|---|---|---|
| Before the stock plotting (1d69de73, Continents, as reported) | 1.0 | 2.1 | 27 | |
| Development before this change, 02912a11 (Continents / Pangaea) | 0.2 / 0.2 | 0.4 / 0.5 | 9.2 / 15.3 | 1624 / 1570 |
| Now: BIQ strategies and no strength check | 0.2 / 0.4 | 0.7 / 1.2 | 11.9 / 16.8 | 1611 / 1552 |
| Now, plus `stock-garrison` | 0.7 / 0.6 | 1.5 / 1.2 | 21.4 / 21.2 | 1533 / 1505 |

The faithful rules give rare wars in the engine for two reasons. First, the AI does not keep Civ3's garrison of two defensive units and one offensive unit per city, which justanick says makes the stock AI "eager to start wars". Second, it runs a treasury of about 5 gold a city against the 16 the roll asks for. Other things not from the stock code also hold wars back: no plotting below 3 cities (about 20% of turns), the 20-turn cooldown after a campaign, and targets limited to cities on our landmass within 14 tiles. Overseas targets count in Civ3, at half score.

## Civ3's AI gold reserve (20 October)

This follows Flintlock's code readings in the C3X thread (compendium 08, the upgrade and rush-buying bullets). There were two trials, each 8 games of 200 turns at Monarch on each map: a paired one as above, and an all-civs one (`C7_TRIAL_ALL=1`, every civ with the switch). The all-civs run was compared with a run at the same commit without the switch, on the same seeds. These runs include this branch's rules changes (bankruptcy, capture gold, zone of control, advanced barbarians and the rest), in both arms.

| Change | Where | Trial (score, Continents / Pangaea) | Result |
|---|---|---|---|
| `stock-gold-reserve`: the AI keeps 16 gold per city, plus the treasury that earns full interest (1000 gold with Wall Street), before it upgrades a unit or hurries one. It makes no upgrades at all while below that reserve. This replaces a flat 100 for upgrades and 10 + 2 a city for hurrying. Civ3's AI hurries only improvements, but this AI hurries only units, so the reserve applies to unit hurrying. | `DevelopmentAI.StockGoldReserve`, `PlayerAI.UpgradeUnits`, `DevelopmentAI.HurryProduction` | Paired: +9 ± 48 / +14 ± 25 (hurries -1.0* on Continents; citizens +5.7*, disorder +0.4*, wars +0.16* on Pangaea). All civs against the baseline, per civ: Continents score 1632 / 1623, cities 16.8 / 16.8, techs 33.0 / 33.0, units 75.6 / 75.8, war turns 1.7 / 1.3, gold 98 / 63. Pangaea score 1586 / 1576, cities 15.2 / 15.3, techs 39.5 / 39.0, units 69.5 / 71.0, war turns 3.4 / 5.2, gold 113 / 88. | Kept (Civ3's rule, not weaker); the switch is gone |

The first all-civs Pangaea run hung on turn 198 of its last game. An explorer kept stepping back and forth along a railroad, and those moves cost nothing. `UnitAI.PlayTurn` now ends a unit's turn after 300 free steps in a row. The baseline gave the same numbers with and without this fix.

## Civ3's war starting without the engine's own gates (20 October)

The owner's decision, 2026-10-20: "Defer to Civ3's logic on AI war starting. Strip away the restrictions we made as the default option." Civ3's plotting rolls and target score (`StockWarPlotting`) now decide alone. These engine gates are gone:

| Removed | Where |
|---|---|
| No war plotting below 3 cities | `WarCampaign.MaybeStartCampaign` |
| No plotting for 20 turns after a campaign ends. The cooldown now only holds off the next campaign in a war already under way, so its attackers fight on their own for a while | `WarCampaign.MaybeStartCampaign` |
| No plotting while at war with a civ within reach by land. Civ3's own one in 16 roll for being at war stays | `WarCampaign.MaybeStartCampaign` |
| Targets only among civs with a known city on our landmass within 14 tiles. Every civ we may declare on is now scored, and one with no city on a landmass we share gets half score, as in Civ3. A campaign city on our landmass may be at any distance | `WarCampaign.PlotWar`, `PickTarget` |
| A civ planning a war dropped the plan when a third civ attacked it | `WarCampaign.PlayCampaign` |
| `stock-garrison` is now the default (the AI builds toward 2 defensive and 1 offensive unit per city, justanick and Ision); the switch is gone | `ChooseProducible.StockGarrisonBonus` |

The engine has no seaborne campaigns. A target with no city our land units can march on (an overseas civ, or one whose cities we don't know) therefore gets the declaration at once, rather than when an attack is ready. The war is then fought by whatever the unit AI can do. `AiTrialTest` can now list each war (`C7_TRIAL_WARS=1`).

AI trials with every civ AI and no switches (8 games of 200 turns at Monarch, seeds 1000 to 1007), per civ. Before is Development at fc577537:

| Run | Wars declared | War turns | Captured | Lost | Attacks | Units | Cities | Score | Techs |
|---|---|---|---|---|---|---|---|---|---|
| Continents, before | 0.17 | 6.1 | 0.5 | 0.5 | 12.2 | 78.3 | 16.8 | 1626 | 32.8 |
| Continents, after | 0.44 | 18.1 | 0.7 | 0.7 | 16.7 | 91.3 | 16.5 | 1564 | 31.6 |
| Pangaea, before | 0.42 | 18.9 | 0.9 | 0.9 | 17.9 | 78.1 | 15.3 | 1564 | 38.7 |
| Pangaea, after | 0.97 | 43.7 | 1.5 | 1.5 | 26.1 | 93.6 | 15.3 | 1516 | 34.8 |

What the war lists show (after, all 16 games):

- Wars: 28 on Continents (11 before) and 62 on Pangaea (27 before). All but 3 came from war plotting; those 3 were allies joining by a pact. No run hung.
- Overseas wars: 3, all on Continents. None saw a single attack, and each ended in peace within 8 to 9 turns: `PeaceAI` takes a white peace with a civ it cannot fight. So an overseas war is in practice a short declaration with no fighting.
- Wars with no attacks on the same landmass: 2 of 28 on Continents and 6 of 62 on Pangaea (one of them a pact ally's). Before, there were 1 of 11 and 4 of 27. They end by the 30-turn stalemate peace, or were still under way at turn 200, so no civ stayed at war forever without fighting.
- Peace broken again at once: in 4 wars on Continents and 13 on Pangaea (2 and 3 before), the two signed peace and one declared war again within the same round of turns. Every case came from war plotting: once at peace, the at-war roll no longer applies, and peace only halves the target score and adds 2 to the exclusion roll. Flintlock believed there is a cooldown "within 8 turns of signing peace", but he left it unverified (compendium 08, section 3.4.1), so it is not applied. This is the main behaviour for the owner to look at.
- Scores are 62 and 48 lower per civ, and techs 1.2 and 3.9 lower, with about 13 and 15 more units per civ. That matches the all-civs `stock-garrison` run above (scores 77 and 47 lower).

## Improvement hurrying and mobilization (21 October)

The owner's decisions, 2026-10-21: the AI hurries improvements as Civ3's does, keeping its gold reserve (1000 / interest buildings + 16 a city; Flintlock, compendium 08), and it uses the new Conquests mobilization mode in a major war. Each switch had a paired trial and an all-civs trial (8 games at Monarch on each map). The all-civs runs are compared with a run without the switch on the same seeds. Both arms include this branch's rules changes.

| Change | Where | Trial (score, Continents / Pangaea) | Result |
|---|---|---|---|
| `stock-improvement-hurry`: under governments that hurry with gold, the AI also buys the improvement a city is building, after every unit reason, while the treasury stays at or above the stock reserve. Wonders are never bought. | `DevelopmentAI.HurryProduction`, `IsHurriableImprovement` | 200 turns. Paired: +3 ± 12 / -5 ± 10 (rushes +0.3 / +0.4; 6 and 4 of the 8 games came out the same). All civs against the baseline, per civ: Continents score 1556 / 1549, buildings 65.0 / 63.4, gold 103 / 105. Pangaea score 1516 / 1508, buildings 60.5 / 61.9, gold 95 / 108. | Kept (Civ3's rule, not weaker); the switch is gone |
| `ai-mobilize` (HEURISTIC): the AI mobilizes when at war with a civ on a shared landmass whose units' strength is at least 3/4 of its own, and returns to Normalcy once it may and is at war with no one. | `Mobilization.PlayAi` | 200 turns: no civ knew Nationalism, so it changed nothing. 350 turns, paired: +30 ± 52 / -73 ± 142. On Continents: turns mobilized +11.0\*, attacks +10\*, wars +0.4\*, cities +0.5\*. On Pangaea: turns mobilized +34.7\*, units +23, buildings -27, beakers -81, wars +0.6\*. All civs against the baseline, per civ: Continents score 2215 / 2210, cities 17.3 / 17.3, techs 58.3 / 58.8, buildings 178 / 177, units 170 / 171, mobilized 9.8 turns. Pangaea score 2113 / 2109, cities 15.4 / 15.4, techs 61.2 / 61.4, buildings 147 / 156, units 203 / 174, beakers 373 / 422, mobilized 26.3 turns. | Kept (within the noise; the world plays on); the switch is gone. On Pangaea a mobilized AI builds fewer buildings and does less research while it stays mobilized, which the owner may want to look at |

`AiTrialTest` now reports the turns each civ spent mobilized (`mobilized`).

## Great leaders (21 October)

The owner asked for better choices on using great leaders, labelled as heuristics and kept unless clearly weaker. These follow C3C's rules: a military leader forms an army or hurries an improvement or small wonder, never a great wonder.

| Change | Where |
|---|---|
| A military leader forms an army only when the civ is at war or has a war campaign planned, and at least 2 good attackers are within 6 tiles. A good attacker is an offensive unit with at least 3/4 of the attack of the civ's best one. Before, it also formed one at peace when the civ had no army. | `ArmyAI.ShouldFormArmyForWar` |
| Otherwise it rushes the improvement or small wonder with the most shields left, in any of the civ's cities, and goes there if need be. A build counts if the city is building it, or if the city would want it once the penalty for its build time is put back (the leader saves that time). Defensive buildings in a threatened city count half again, and production buildings a quarter again. The value drops by 3 shields for each tile the leader has to walk. A build is skipped if it is nearly done (less than half its cost, or 3 turns of the city's shields, left), and so is any non-defensive build in a threatened city. With nothing that qualifies, the older choice applies. | `PlayerAI.BestBuildForMilitaryLeader`, `UseMilitaryLeaderByChoice` |
| A scientific leader standing in a safe city of its civ is used there if it would save at least half as many shields as at the empire's best target. A probe of the trial games showed why: as cities switched production, the best target moved every turn, and one scientific leader visited 12 cities in 12 turns without being used. | `PlayerAI.UseScientificLeader` |

The trials were 8 games of 200 turns at Monarch on each map: a paired one, and an all-civs one compared with a run at the same commit without the switch.

| Trial | Continents | Pangaea |
|---|---|---|
| Paired (score) | +3 ± 4 | +58 ± 53 |
| All civs, score with / without | 1562 / 1562 | 1523 / 1506 |
| All civs, techs with / without | 30.3 / 30.3 | 35.9 / 35.2 |

Kept, and the switch is gone. Military leaders almost never appear in these AI-only games (about 0.1 per civ, with very few elite units), so the trials mostly measure the scientific leader change. With only the military changes, the first round played exactly the same games as the baseline.

## Other rulings of 21 October

These are rules changes, not trial changes:

- **Goody-hut techs** are now a weighted roll by `DevelopmentAI.TechValue`, the same way research picks. This replaces the inverse-cost weighting (`GoodyHuts.PickTech`).
- **Barbarians** search both ways: the 6 steps all round as before, and the stock game's NW/SE diagonal out to 12 steps. A reachable target on the diagonal comes first (`CombatAI.BarbarianDiagonalTiles`).
- **Air superiority** used to be cleared at the end of the round, so a fighter set by a civ late in the turn order lost the next round's interturn. It now lasts until its owner's next turn begins (`TurnHandling.BeginPlayersTurn`, `MapUnit.airSuperiorityTurn`, which is saved).
- **AI-vs-AI war weariness** already gave each side its own points; a test now covers it.
- **Railroads:** the engine has no separate "railroad to" command. Every railroad tile, whether a human or an automated worker builds it, goes through the same Iron, Coal and terrain check; a test now covers it.
- **Bombardment:** in a town of size 6 or less, walls from the Great Wall make it immune to land bombardment (the C3C bug, kept on purpose), and great wonders can never be bombarded away.

## Civ3's own formulas (2026-12-25)

Three switches made the Standard AI choose by formulas read from the Conquests 1.22 executable (`C7Engine/AI/Civ3Style.cs`). Adopted the same day, though they play weaker: the owner wants the Standard AI "as close to Civ3 as possible". The switches are gone.

- `civ3-sites`: where cities go (`Civ3Sites`; 0x444250, 0x4619a0). Cities stand about 5 tiles apart.
- `civ3-production`: what cities build (`Civ3Production`; 0x42e430).
- `civ3-government`: which government, and when (`GovernmentAI.Civ3Score`; 0x4464c0, 0x446760). It revolts as soon as another scores best, then rests 16 turns (8 if Religious).

**Closer to Civ3.** Every civ on the switches, Monarch, standard Continents, 170 turns, 4 games of 8 civs, against computer civs in COTM final saves at turns 150-180 with 4 cities or more (8 civs on Regent or Monarch, 5 on Emperor). Those civs shared the game with a strong human, so compare the per-city figures rather than the totals. The cities at turn 100 are from `human-benchmarks.md`.

| | before | with all three | Civ3, Regent/Monarch | Civ3, Emperor |
|---|---|---|---|---|
| cities at turn 100 | 10.6 | 8.9 | 7.4 / 7.9 | 8.3 |
| citizens per city | 5.4 | 5.3 | 4.9 | 5.1 |
| buildings per city | 1.8 | 1.6 | 1.2 | 1.6 |
| units per city | 5.6 | 6.1 | 4.8 | 5.4 |
| great wonders | 1.3 | 1.3 | 1.4 | 2.0 |
| techs | 23.8 | 20.8 | 24.1 | 29.2 |
| ending in Republic | 3% | 62% | 7 of 8 | 5 of 5 |

**Weaker.** Paired games (half the civs on the switches, 12 games of 170 turns, seeds 2000-2302), difference per civ:

| | Continents: score | cities | Pangaea: score | cities |
|---|---|---|---|---|
| `civ3-sites` | -189 +- 123 | -4.7 +- 1.3 | -248 +- 79 | -6.0 +- 0.7 |
| `civ3-production` | -224 +- 153 | -3.4 +- 2.0 | -376 +- 122 | -4.3 +- 1.2 |
| `civ3-government` | -34 +- 140 | -0.2 +- 1.9 | -97 +- 55 | -1.2 +- 0.6 |
| all three | -257 +- 117 | -5.7 +- 1.6 | -521 +- 72 | -8.5 +- 1.0 |

**Tried and dropped.** Civ3's disbanding of units (0x447c80) didn't lower the units per city (6.2) and civs left Despotism 7 turns later. Valuing a tech less when several known civs research it (0x44b250) applied to 3 of 497 valuations.

**Still unlike Civ3.** Civs leave Despotism at about turn 130, which looks late (the one save from before turn 130 has its civ in Republic), and research is slower. The way units move and fight wasn't looked at.

**Bug found.** `GameMap.ContinentSize` was 0 in any loaded game, as sizes aren't saved. They are now worked out when first asked for.

### War, and dealings between AIs (2026-12-25)

The Standard AI now goes to war, fights and settles with other AIs by Civ3's own rules, read from the same executable. Trials can turn it off with the switch `no-civ3-war`.

- **Starting a war** (`Civ3War`; 0x448650, 0x43b360). A civ that passes Civ3's rolls marks a victim and nothing more. The first attack on one of the victim's cities declares the war. There is no gathering of a force and no check of strength.
- **Fighting it** (`Civ3WarAI`, `Civ3War.PickTargetCity`; 0x445d70, 0x44a3b0). Each unit decides for itself. What they share is one target city on each landmass.
- **Among AIs** (`Civ3Talks`; 0x4401d0). On a one in four chance a turn, each pair talks: peace, with gold from the side that wants it more, or rights of passage, pacts, embargoes and military alliances. Alliances started 6 of the 25 wars in the trial below.
- **Embassies** (`EspionageAI`; 0x447290). Bought from another AI as soon as the treasury is over 16 gold a city. Spies and missions are only for humans.
- **Borders.** The AIs no longer send each other's units home; Civ3 does that only when a human is asked to leave.

**Rules corrected on the way.**

- Plotting took any peace for a peace treaty, which left out two victims in three. Only a peace that ended a war is a treaty, for 20 turns: none of the 92 pairs of AI civs in the saves below has one.
- Barbarians count as a player in the plotting score.
- An alliance or embargo needs its tech on one side only (0x50b6f0, 0x50b810).

**Against real Civ3.** The saves are 29 COTM final saves up to turn 230 (72 AI civs, 92 pairs in contact). They have 23 wars between AIs, 11 of them with a human as an ally of one side. Ours are 8 standard games at turn 170 (64 civs).

| | Civ3 saves | ours |
|---|---|---|
| wars under way per civ, no human ally | 0.17 | 0.14 |
| units per city | 4.8 to 5.4 | 4.5 |

The saves are from up to turn 230 and their civs shared the game with a strong human, so this is a rough comparison.

**Against what it replaces.** 12 games of 4 civs, 150 turns, stock rules: 39 wars and 56 cities taken before any of Civ3's formulas, 10 and 8 now. Civ3's AI fights fewer wars than ours did and wins less by them.

**Short games kept the old AI** (until the last section below). All of Civ3's formulas, sites, production and government included, are off in games limited to fewer than 200 turns, as the League's mods are, where the owner wants the AI to fight. With the first three on there, the AIs took 46 cities over 12 games of each of four mods, against 94 without.

**Left out.**

- Airlifts, paratroops, and airfields, outposts and radar towers. (Invasions by sea came later the same day, see below.)
- UNVERIFIED stand-ins: lost units and cities for Civ3's "war damage", and the time a civ refuses contact for its war cooldown.

### Research, trades, sliders, revolutions and escorts (2026-12-25)

More of the Standard AI by Civ3's own formulas. Trials can turn them off with the switches `no-civ3-techs` and `no-civ3-trades`; the escorts go with `no-civ3-war`.

- **Research** (`Civ3Techs`; 0x44ab10, 0x445510). What to research, and what a tech is worth in a deal, come from Civ3's value of a tech, with its "build often" categories.
- **Sliders** (`PlayerAI.SetRatesAsCiv3`). By Civ3's rule, but under Despotism the older one stayed (it no longer does, see the last section).
- **Revolutions** (`GovernmentAI`; 0x446800, 0x56dfc9). A roll each turn, likelier at peace and for religious civs, and a chance at once on learning a government's tech.
- **Trades between AIs** (`Civ3Trades`). Techs, resources, contacts and maps, every turn, with every AI known and not at war. The rarity of a resource isn't counted in its price.
- **Mobilizing** (0x446980). Only once 32 more units and cities have been lost than won. This replaces "mobilize during a major war" for the Standard AI.
- **Siege engines** (0x457310). They march only with an escort on their tile that can move and is healthy. Defenders now fetch those a city can spare. Alone, they fall back from an enemy within 3 tiles, or bombard and dig in.
- **Settlers** (0x4619a0). With another civ's soldiers or roaming barbarians within 4 tiles, a settler waits for an escort. (A limit of 10 turns on that wait was dropped later, see the last section.)

**Rule corrected.** Trading maps or contacts needs the tech on one side only (0x50b8c0, 0x50b910).

**Trial.** 8 standard games of 170 turns, every civ an AI, same seeds before and after:

| | before | after | Civ3, Monarch / Emperor |
|---|---|---|---|
| cities at turn 100 | 8.7 | 8.1 | 7.9 / 8.3 |
| techs | 24.7 | 24.0 | 24 / 29 |
| buildings per city | 1.8 | 1.4 | 1.2 / 1.6 |
| units per city | 4.5 | 4.9 | 4.8 / 5.4 |
| great wonders | 1.4 | 1.3 | 1.4 / 2.0 |
| turns under Despotism | 128 | 121 | under about 100 |
| turns of disorder | 10.9 | 7.9 | - |
| cities taken per civ | 0.61 | 0.72 | - |

### Invasions by sea (2026-12-25)

The Standard AI's soldiers now cross the sea by Civ3's rules (`Civ3TransportAI`; 0x45c380, 0x44ee40). Before, its transports carried only settlers. Trials can turn it off with the switch `no-civ3-landings`.

- **Boarding.** While the civ fights or plots, attackers a port can spare board a transport there, and defenders while fewer of them than attackers are aboard. Attackers with nothing better to do walk to such a port.
- **Sailing.** The ship leaves once all aboard can move, however few they are. Civ3 has no least force, so most landings are of one to three units.
- **Landing** (0x44a6f0). On the free tile nearest the target city. On a landmass where the civ has no city or attacker, the target is the enemy city that looks least defended. Marines can land in a fight; no test covers that yet.
- **Building transports** (0x42e430). As many as the civ has cities while none is in port, then one, and with a Harbor one more for every four cities.
- **Plotting.** A war on a civ overseas now starts with the first attack, as on land, if a transport can get there. Otherwise it is still declared at once.

Not Civ3's: settlers still sail as in `FerryAI`, idle transports still explore, and nobody boards a ship with nowhere to land. Armies and siege engines don't sail.
Settlers sailed as in `FerryAI` and idle transports explored until 26 December (see the last section). Not Civ3's: nobody boards a ship with nowhere to land. Armies and siege engines don't sail.
**Trial.** 4 Archipelago games of 200 turns, every civ an AI, same seeds, per civ: attacks 14.9 without and 20.8 with, units lost 10.9 and 16.9, cities taken 0.45 and 0.55, score 1265 and 1237. Four games are too few to tell the last two apart. 34 landings in these and 4 Continents games.

### The older rulings give way (2026-12-25)

The owner decided that the Standard AI is expected to match Civ3, and that every older ruling gives way to that. Nuance goes into the Advanced AI, which keeps the rulings below, as do Kings & Nomads and Rising Tide.

| Older ruling | Standard AI now | Civ3 |
|---|---|---|
| Games under 200 turns keep the old AI | Civ3's formulas in every game | - |
| No Wealth | Wealth is worth 1, or 32 while losing gold with research already held back and under a quarter of the cities on it | 0x42e430 |
| No Explorers | Built as Civ3's need for explorers asks | 0x42e430 |
| Civs lean to their favourite government | Favourite 9/8, shunned 7/8, the best score wins | 0x4464c0 |
| A government's own buildings count for it | Not counted | 0x4464c0 |
| No gold surplus under Despotism | Civ3's sliders there too | 0x446ac0 |
| Tribute buys 20 turns of peace | It buys nothing | - |
| No gold per turn into a deficit | Stricter: at most income less one gold a city, less one | 0x442cd0 |
| A city is the price of peace when losing badly | Each side's wish for peace is priced in gold; a city can pay for peace, but nothing else can be on the other side | 0x442cd0, 0x43a940, 0x43ac30 |
| Settlers wait 10 turns at most, and keep clear of enemies | They wait while strangers are near and no escort is with them, and otherwise go straight there | 0x4619a0 |
| No sites next to the land of a civ at war with us | Allowed | 0x444250 |

These rulings already matched Civ3 and stay: a free tile between cities, filling every gap, and never building a Palace.

**Sliders, corrected.** The first port missed two of Civ3's rules. With no upkeep and no gold per turn to pay, all taxes go to science. The luxury rate is only for war weariness, 4 at most and one step a turn; other unhappiness is left to entertainers.

UNVERIFIED: how often Civ3 looks again at a city building Wealth. Ours does each turn.

**Trial.** The same 8 games of 170 turns as above:

| | before | after | Civ3, Monarch / Emperor |
|---|---|---|---|
| cities at turn 100 | 8.05 | 8.26 | 7.9 / 8.3 |
| techs | 24.0 | 25.4 | 24 / 29 |
| citizens per city | 5.4 | 5.0 | 4.9 / 5.1 |
| buildings per city | 1.4 | 1.1 | 1.2 / 1.6 |
| units per city | 4.9 | 4.5 | 4.8 / 5.4 |
| turns under Despotism | 121 | 116 | under about 100 |
| turns of disorder | 7.9 | 1.8 | - |
| wars per civ | 0.69 | 0.56 | - |
| cities taken per civ | 0.72 | 0.86 | - |

Buildings and units per city are now a little under Civ3's.

### Workers (2026-12-25)

The Standard AI's workers now go by Civ3's own routine (0x45ea70) and the city's choices behind it (0x437630, 0x437d60, 0x4382a0), read from the executable; see `C7Engine/AI/UnitAI/Civ3WorkerAI.cs`. `no-civ3-workers` turns it off for trials. The Advanced AI, Kings & Nomads, Rising Tide and a human's automated workers keep the old one. What changes in play:

- Each worker looks after one city, and helps another only if that has fewer than three.
- A luxury or strategic resource the city lacks is roaded first, before any tile is improved.
- Forest, jungle and marsh go wherever the land under them can make more, so forests on grassland and plains are cut down. Then the tile gets its road, then irrigation or a mine.
- Of irrigation and a mine, the one that adds more is built. If they add the same, food to spare is mined, too little is irrigated, and bare grassland alternates by rows.
- Workers run from any enemy soldier within three tiles.
- Colonies are founded on any resource worth a road, however few workers there are. Outposts are never built, radar towers are.
- A worker with nothing left to do joins its city, or is disbanded if the city can't take it.

A mistake in the production port came to light with it: Civ3 wants a worker more when the best tile left to improve is being worked. That is in now.

Not Civ3's: distances are as the crow flies where Civ3 compares paths; roads aren't built through another civ's land; a worker forgets its city when a game is loaded. Fortresses are left out, as the map flag they depend on (bit 23) isn't understood.

**Trial**, 16 games of 170 turns each way, 8 on Continents and 8 on a Pangaea:

| | old workers | Civ3's | Civ3, Monarch / Emperor |
|---|---|---|---|
| cities at turn 100 | 8.15 | 7.72 | 7.9 / 8.3 |
| techs | 25.4 | 25.0 | 24 / 29 |
| citizens per city | 5.0 | 4.7 | 4.9 / 5.1 |
| buildings per city | 1.09 | 0.97 | 1.2 / 1.6 |
| workers per city, turn 100 | 0.61 | 0.57 | - |
| workers per city, turn 170 | - | 0.92 | 0.8 / 0.96 |
| science a turn | 69 | 59 | - |
| wars per civ | 0.56 | 0.64 | - |

So it plays a little weaker, mostly from clearing land early on. (This section first said that workers per city were short of Civ3's. They aren't: it compared ours at turn 100 with Civ3's at turn 170.)

### Talking to humans (2026-12-25)

What the Standard AI demands of a human and offers them now follows Civ3's own routine (the last part of 0x448650, and 0x43b5a0, 0x43d4b0, 0x43ee40, 0x442940), read from the executable; see `C7Engine/AI/Civ3Offers.cs`. `no-civ3-offers` turns it off for trials. The Advanced AI, Kings & Nomads and Rising Tide keep the old ways.

| | before | now, as in Civ3 |
|---|---|---|
| How often | demands: 40 turns apart, and 15 between any two AIs; offers: 10; peace and rights of passage: their own | one turn in 8, then 32 turns of silence after anything it says |
| Demands | a fifth of the treasury or the cheapest tech, not before turn 25 | an introduction, a strategic resource, a luxury, a tech, a map or gold (100 at most), whichever comes first to 20 gold's worth |
| A refusal | war from Regent up if it would win; below that it mostly backs down | a roll on both sides' power, its aggression, attitude, government and losses |
| Offers | techs, resources for gold per turn, pacts, paid alliances | luxury for luxury, a tech, a swap of maps, an introduction, or else a pact, an alliance or an embargo; nobody is paid to join a war |
| Price | what the AI would accept | its worth to the human, plus up to 2 points a difficulty level by chance, plus aggression and attitude; no offer if the human can't pay it |
| Right of passage alone | asked for | never asked for |
| On first meeting | nothing | a trade at once, if there is one |
| Peace | with techs, gold or a city, when the war goes badly | the human pays if they want it more; otherwise peace for nothing |

The AI stands by an offer accepted as it stands, whatever its reckoning of deals a human proposes. A deal the human changes is judged as before.

Not Civ3's: online games keep the 32 turns, which Civ3 skips there. Captured workers aren't asked for in a peace. Civ3 also leaves out techs unlike the civ's flavours.

**Checks.** Games of AIs alone are the same to the last unit with and without it (2 of 170 turns), as it only speaks to humans. In 4 games of 170 turns with one civ standing in for a human who starts no trades, the 7 AIs together would have made 12 demands (2 of them war on a refusal) and 11 offers, 6 on first meeting: about 3 demands a game. The stand-in was mostly broke, which keeps the offers few. Nobody has played against it yet.

### Hurrying production (2026-12-25)

Comparing at the same turns, buildings per civ were short of Civ3's only later on: 22 against 29 at turn 235. The production formulas agree with Civ3's, but its AI hurries improvements a good deal, and ours spent its gold on soldiers. Each city of the Standard AI now does each turn what Civ3's does (0x435960), read from the executable; see `C7Engine/AI/Civ3Hurry.cs`. `no-civ3-hurry` turns it off for trials. The Advanced AI, Kings & Nomads and Rising Tide keep the old way.

- With an enemy's soldier within three tiles (four if the city has no defender), it drafts up to its garrison, switches to its best defender, or to an attacker once it has enough, and hurries it, even from an empty box.
- A unit being built becomes the one it upgrades to as soon as that can be built.
- Otherwise only with shields in the box, and only when it is still some turns off: a defender for a city short of them; a first transport on the main sea, and warships for transports there; barracks at war; the city's first culture; what it needs to grow; a harbor or airport for a city without a road to the capital; more culture where there is little; contentment for unhappy citizens; and, over six turns off and with gold over the reserve (16 a city, and what earns interest), any other useful improvement. Never wonders, workers, settlers or other soldiers.
- Under governments that hurry with citizens it does the same, and then not again until most of the anger has passed.
- It pays less than a human, by the reason and the difficulty: at Monarch half for most improvements, a third for a defender.

**Trial**, 8 games of 200 turns each way, 4 on Continents and 4 on a Pangaea:

| per civ | before | now | Civ3, Monarch |
|---|---|---|---|
| buildings at turn 200 | 15.7 | 16.8 | 16.3 |
| cities at turn 170 | 11.9 | 11.1 | 8.1 |
| citizens per city at turn 170 | 4.7 | 4.0 | 4.9 |
| techs at turn 170 | 25.1 | 22.0 | 24.1 |
| hurried over the game | 12 | 32 | - |
| turns under Despotism | 118 | 137 | - |
| wars per civ | 1.25 | 0.86 | - |

So it plays weaker: under Despotism it hurries spearmen and temples with citizens, about one for each city, mostly from size 2, and grows later for it.

Not Civ3's: a type with both strategies, as the Rifleman, still counts as one or the other for every unit, where Civ3 gives each unit it builds one of them.

### Ships, leaders, aircraft and spare units (2026-12-25)

The rest of what Civ3's AI does with its units, read from the executable. Each part has its own switch for trials. The Advanced AI, Kings & Nomads and Rising Tide keep the old ways.

| Part | What the Standard AI does now | Civ3 | Code, switch |
|---|---|---|---|
| Warships built | Only in a port with a Harbor, more than one defender and foreign cities on its sea; before, our own rule vetoed nearly all of them | 0x42e430 | `Civ3Production.cs` |
| Warships | Go with a transport or carrier; attack what they should beat nearby; heal; bombard; blockade a port our army is at; explore; hunt enemy ships anywhere on the sea; otherwise cruise off our coast | 0x45a2e0 | `Civ3WarAI_Ships.cs`, `no-civ3-navy` |
| Great leaders | Hurry an improvement with more than ten turns to go, here or in the nearest city, but travel only in company; else form an army on a large landmass shared with others, or start an Age of Science | 0x4622a0 | `Civ3WarAI_Leaders.cs`, `no-civ3-leaders` |
| Airlifts and drops | Attackers fly to the airport nearest their target; defenders to the airport another civ is after; paratroopers land near the target | 0x452860, 0x454600, 0x44d840 | same file, `no-civ3-airlift` |
| Armies | Hold a city with few defenders, fill an empty one, heal at a third of damage before they attack, and go by sea | 0x457990 | `Civ3WarAI.cs`, `no-civ3-armies` |
| Bombers | Gather within reach of a city our army is at, and bomb what is worth most for the fighters and missiles guarding it | 0x458a50 | `Civ3AirAI.cs`, `no-civ3-air` |
| Fighters | One in each city keeps watch; the others go where foreign bombers can reach, or bomb | 0x459bb0 | same |
| Disbanding | At peace: the least useful unit when it can't pay, with research already stopped; attackers and warships far behind what the city could build, beyond one for four cities and one | 0x447c80, 0x447530 | `Civ3Disbanding.cs`, `no-civ3-disband` |
| Exploring | The best tile within three that can be reached this turn (huts first, then unknown neighbours, near ones, coasts and hills), else the nearest that shows something new; until hurt, an enemy is adjacent or nothing is left. Two units on a landmass or sea, one at war. An Explorer with nothing left to find is disbanded | 0x466820, 0x457850 | `Civ3WarAI_Explore.cs`, `no-civ3-explorers` |
| Chokepoints | Isthmuses and straits: worth 4 more as city sites, held by one defender or warship each, and fortified | 0x5e2420 | `Civ3Chokepoints.cs`, `no-civ3-chokepoints` |
| Guard posts | One soldier at a colony on a road and at a radar tower, two at an airfield | 0x452860, 0x454600 | `Civ3WarAI_Posts.cs`, `no-civ3-posts` |
| Helicopters | Take on soldiers in a city and drop them near a target, else move to a safe city in range of one | 0x45bf00, 0x44f200 | `Civ3AirAI.cs`, `no-civ3-air` |
| Golden age units | A unit that would start a golden age isn't upgraded before it has | 0x4692f0 | `PlayerAI.cs`, `no-civ3-golden-units` |

Upgrading was already Civ3's: defenders first, then attackers, then ships, with gold over 16 a city and what earns interest.

Already Civ3's: its AI builds no airfields or outposts either, and only the city that raised an army fills it because the rules say so.

`ChokepointParityTest` compares the chokepoints with the marks in Civ3's own saves: no difference on 2,176 standard maps. They are rare: 27 of 40 sampled maps had none, and the average is about one.

**Trial.** Every civ an AI at Monarch, the same seeds with all of it on and all of it off, per civ:

| | games each way | cities taken, on / off | warships | techs | buildings | score |
|---|---|---|---|---|---|---|
| Continents, turn 160 | 8 | 0.11 / 0.29 | 0 / 0.11 | 20.2 / 19.8 | 8.5 / 8.1 | 949 / 898 |
| Pangaea, turn 160 | 4 | 0.25 / 0.25 | 0 / 0.03 | 23.5 / 23.4 | 8.4 / 9.6 | 952 / 977 |
| Archipelago, turn 160 | 4 | 0.12 / 0 | 0 / 0.17 | 18.2 / 18.1 | 9.6 / 9.3 | 853 / 877 |
| Continents, turn 360 | 2 | 7.1 / 5.0 | 2.0 / 0.7 | 42.5 / 40.5 | 34 / 31 | 1457 / 1459 |
| Archipelago, turn 360 | 2 | 3.4 / 1.9 | 5.7 / 2.2 | 38.7 / 38.4 | 52 / 34 | 1638 / 1666 |

The games are too few for the smaller differences to mean anything. Warships at turn 360 are 0.15 to 0.4 a city; Civ3's saves have 0.12 to 0.41 warships and Galleys a city.

Four games of 540 turns, with all of it on, ran to the end without an error. The best civ reached all 83 techs, so the late units could be built, but the trial doesn't count flights, airlifts or drops: only the tests in `Civ3ForcesTest` show those at work. Surviving civs had 22.7 techs at turn 170 (Civ3 24.1) and averaged 63 at turn 540, with 11 of 32 left.

**Trial of exploring, chokepoints, posts, helicopters and golden age units** (the same seeds with these on and off, per civ):

| | games each way | cities taken, on / off | techs | score |
|---|---|---|---|---|
| Continents and Pangaea, turn 200, all but the new exploring | 16 | 0.67 / 0.61 | 26.0 / 26.3 | 1082 / 1137 |
| Continents, turn 360 | 2 | 6.1 / 7.1 | 39.7 / 42.5 | 1596 / 1457 |
| Pangaea, turn 360 | 2 | 8.0 / 7.8 | 42.4 / 43.3 | 1368 / 1194 |
| Continents, turn 540 | 2 | 13.5 / 15.6 | 44.5 / 47.7 | 1596 / 1539 |
| Archipelago, turn 540 | 2 | 7.4 / 10.0 | 50.0 / 50.9 | 1755 / 1828 |

With only the exploring switched, civs know 8% more tiles at turn 60 (507 / 467, 16 games each way) and about as many at turn 200. The long games are too few to read much into.

In the four games to turn 540 with it all on, civs flew on average 24 to 151 bombing runs a game, but no airlift, drop or fortress was seen; those only show in `Civ3ForcesTest`. Civs could build helicopters and airports and chose bombers and armour instead. Civ3's own saves (COTM, 154 AI civs) look much the same: none of the 40 with the most techs has a helicopter or paratrooper, and 7 of the 154 have an airport, 15 in all. We build fewer airports than that: about one in all four games.

Taking a city under stock rules is tested over up to four games of 200 turns (`TheStandardAiGoesToWarAndTakesACity`): Civ3's way of war doesn't take one in every game.

## The last four gaps: citizens, nukes, settlers at sea and barbarians (26 December)

All from the code of C3C 1.22, for the Standard AI unless it says otherwise.

- **Citizens** (`Civ3Citizens`; 0x437000, 0x42d1e0). A tile is worth 16 a shield, 4 a food in a city that can grow, and 1 a commerce; a city short of food values food first; one that grows wants 2 food a turn over. The governor's emphasis multiplies these by 4. It is the human's city governor too, so it also places the citizens of human cities. Off: `no-civ3-citizens`.
- **Nukes** (`NuclearAI.Civ3TargetValue`; 0x44e8e0, 0x462940, 0x462a20). Civ3's AI doesn't strike first: it nukes only a civ it is at war with, or plots against, that has used nuclear weapons on it or on anyone, or that it hates as much as it can hate anyone. It spares a city with a bystander in the blast. Tactical nukes without a target board a nuclear submarine, which lies within range of the best target. Off: `no-civ3-nukes`.
- **Settlers at sea** (`SettlerAI.PlanAsCiv3`, `Civ3TransportAI`; 0x4619a0, 0x44ee40, 0x45c380). A settler goes to the best site within a few turns, or else to a transport, or else to the nearest site on its landmass. Settlers fill at most half a ship, which sails only with a soldier aboard as well, for the best site by its sea within a turn, or else eight, or else anywhere, and lands them right on it. One empty transport waits in port on each landmass; others explore and fight while the civ has no warship. Off: `no-civ3-settlers-at-sea`.
- **Barbarians** (`BarbarianInteractions`, `Civ3WarAI_Barbarians`; 0x56c5a0, 0x56ba60, 0x56bda0, 0x56a220), for every game. See compendium 07, section 11. No switch.

The code has idle units stroll only if `NoAIPatrol` is 0, and it is 1 unless the player's `conquests.ini` says otherwise (0x578be5), so ours no longer stroll.

**Trial** (Monarch, all civs, the same four seeds for each row, 170 turns, per civ; "before" is `7f0ebd9d6`):

| | cities | citizens | techs | buildings | tiles known |
|---|---|---|---|---|---|
| Continents, all of it | 11.3 | 47.5 | 19.4 | 12.3 | 792 |
| without the citizens | 11.1 | 41.6 | 19.7 | 9.9 | 767 |
| without the settlers at sea | 11.1 | 43.6 | 20.0 | 9.2 | 1012 |
| before | 11.0 | 42.3 | 20.0 | 7.8 | 1029 |
| Archipelago, all of it | 11.0 | 36.7 | 17.4 | 12.3 | 734 |
| without the citizens | 10.9 | 33.6 | 17.6 | 9.3 | 730 |
| without the settlers at sea | 11.4 | 40.0 | 18.9 | 11.8 | 1023 |
| before | 11.5 | 37.1 | 18.9 | 10.5 | 960 |

Citizens the Civ3 way are worth 9 to 14% more people. With transports waiting in port the civs know about a quarter less of the map, and on Archipelago are a tech or so behind; Civ3's do wait there, so it stays. Four seeds are too few for the smaller differences.

Real Civ3 civs at Monarch and Emperor had 24 and 29 techs at turn 170, so ours are still slow. No game reached nuclear weapons; only the tests in `NuclearWeaponsTest` show those rules at work.

Not settled: Civ3 wants at least four transports from a city under a condition we couldn't read (0x42e430, a call through the city's function table), so it isn't copied. (A settler with nowhere to go: see the next section.) No one boards a ship with nowhere to land them, where Civ3's would board and get off again.

## Units that walked past empty cities, and settlers with nowhere to go (26 December)

**Units passed empty cities** because they kept to a way of several turns until its end, and looked at nothing on it. Civ3's units also take the next step of their way before they think, but every unit's turn starts by forgetting its way (0x4699b3 in 0x469760), so it lasts a turn at most. Ours now do the same (`Civ3WarAI.ForgetOldPath`): attackers, defenders, siege engines, armies, ships, explorers and barbarians. A city with only workers, settlers, siege engines, ships or aircraft in it also passed for a guarded one; Civ3 counts land units with a defence above 0 (0x5b4350, `Civ3WarAI.IsGuarded`). Off, both: `no-civ3-fresh-paths`.

Civ3's units still pass an empty city in some cases: when it is more than a turn away (three turns for defenders), when a nearly empty city of their own is as near (0x44f660 puts it first), when they hold a post or a city, or are hurt and in a city, or go with a leader or settler.

**A settler with nowhere to go** (0x4619a0, 0x468120), which is one of a civ with twice the cities it can run well, or with no open site left on the whole map, joins the city it is in, or disbands if that city is at its size cap or starving. Outside a city it goes to the nearest of ours with a guard, or else the nearest, and disbands if it can get to none. With open land left that it can't get to, it goes home and waits. It looks again each turn. Off: `no-civ3-settler-end`.

**Trial** (Monarch, all civs, seeds 21 to 24, 170 turns, per civ):

| | cities | citizens | techs | buildings | captured | turns at war |
|---|---|---|---|---|---|---|
| Continents, both | 11.4 | 42.3 | 19.7 | 8.6 | 0.15 | 24.6 |
| only the fresh ways | 11.1 | 42.4 | 20.1 | 11.6 | 0.25 | 21.2 |
| only the settlers | 10.8 | 39.0 | 19.9 | 8.6 | 0.25 | 25.8 |
| before | 10.9 | 40.2 | 20.0 | 7.5 | 0.30 | 25.9 |
| Pangaea, both | 11.4 | 50.5 | 23.9 | 10.7 | 0.20 | 13.1 |
| only the fresh ways | 11.4 | 52.2 | 24.3 | 13.2 | 0.17 | 8.9 |
| only the settlers | 10.6 | 43.9 | 22.7 | 8.3 | 0.33 | 24.2 |
| before | 10.6 | 43.0 | 22.8 | 6.7 | 0.23 | 26.3 |

Four seeds are too few for the differences in captures and wars. AI civs seldom leave a city empty, so in eight more games (seeds 11 to 14) the old way passed one within a turn's reach only 3 times and the new way never; a human who leaves cities empty would meet it more often (not measured).

Not settled: Civ3's settlers choose their site afresh each turn too; ours keep to theirs until it is spoiled.
