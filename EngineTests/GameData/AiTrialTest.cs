using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using C7Engine;
using C7Engine.AI;
using C7Engine.Lua;
using C7GameData;
using C7GameData.Save;
using EngineTests.Utils;
using Xunit;
using Xunit.Abstractions;

namespace EngineTests.GameData;

// Measures whether an AI change (an AiExperiments switch) makes the AI
// stronger. In each of several generated games, half the civs play with the
// switches on and half without, alternating which half from game to game so
// that neither gets the better starts, and the two halves are compared after
// a number of turns.
//
// It does nothing unless C7_TRIAL_OUT names a file for the results.
//   C7_TRIAL_EXPERIMENTS  the switches, comma separated ("" compares the AI
//                         with itself, to see how much the numbers vary)
//   C7_TRIAL_GAMES        games to play (default 8)
//   C7_TRIAL_SIZE         map width and height (default 100)
//   C7_TRIAL_CIVS         civs per game (default 8)
//   C7_TRIAL_TURNS        turns per game (default 200)
//   C7_TRIAL_DIFFICULTY   index into the difficulties (default 3, Monarch)
//   C7_TRIAL_LANDFORM     Pangaea, Continents or Archipelago (default Continents)
//   C7_TRIAL_WATER        60, 70 or 80, percent of the map that is water (default 70)
//   C7_TRIAL_WORLD        Tiny, Small, Standard, Large or Huge: the map's size,
//                         distance between civs, optimal city count and tech
//                         rate from the rules (default: C7_TRIAL_SIZE square
//                         with the old fixed values). C7_TRIAL_CIVS still sets
//                         the civ count (Civ3's defaults: 4, 6, 8, 12, 16)
//   C7_TRIAL_SEED         seed of the first game (default 1000)
//   C7_TRIAL_FIRST_GAME   index the first game had in its exam (default 0).
//                         Which half of the civs is on trial alternates by
//                         game index, so to replay game 3 of an exam that
//                         started at seed 7500, set SEED=7503 and FIRST_GAME=3
//   C7_TRIAL_COUNT        trial civs per game (default 0, the whole half):
//                         1 measures a lone trial civ among the others
//   C7_TRIAL_SCENARIO     None, EternalWar, RisingTide or KingsAndNomads
//                         (default None), to play the games as that scenario
//   C7_TRIAL_PAIRED       1 to also play each game with no switches on and
//                         take its trial-vs-others difference off: games are
//                         deterministic, so the halves' unequal starts cancel
//                         out, which removes much of the noise (about half the
//                         standard error) for twice the time
//   C7_TRIAL_FLIPS        1 to list every culture flip, with its chance
//   C7_TRIAL_RULES        mdj to play under MPTournamentMDJ.biq's rules
//                         (see GameSetup.Mdj.cs) rather than Civ3's
//   C7_TRIAL_TIDE         1 to list, under Rising Tide, each civ's state
//                         every few turns: its cities with the waves each
//                         has left, its settlers and other units, and the
//                         deepest land left
//   C7_TRIAL_WARS         1 to list every war between civs: who declared it
//                         on whom and when, whether the target was overseas
//                         (no city on a landmass where the aggressor had
//                         one), the engine class that declared it, the attacks and city captures between the
//                         two while it lasted, and when it ended
//   C7_TRIAL_ADVANCED     1 for the trial civs to play as the Advanced AI
//                         (no difficulty bonuses, no house rules, the fog of
//                         war; see C7Engine.AI.Advanced.AdvancedAI)
//   C7_TRIAL_MODEL        1 for Advanced civs to have Claude review their
//                         policy every 50 turns (needs ANTHROPIC_API_KEY;
//                         each call is billed); C7_TRIAL_MODEL_NAME picks
//                         the model, C7_TRIAL_PLAYBOOK the playbook file.
//                         This is the trial's only switch for the model: a
//                         key alone does nothing. Every review is written
//                         as a "review" line to C7_TRIAL_STATE and under
//                         "reviews" in C7_TRIAL_JSON: civ, turn, the
//                         situation, the briefing sent, the knobs before and
//                         after, the changes, rationale and tokens
//   C7_TRIAL_POLICY_REPLAY a file of "review" lines from an earlier run's
//                         C7_TRIAL_STATE: each Advanced civ then applies the
//                         changes recorded for its (seed, civ, turn) at the
//                         same turns, with no model and no cost
//   C7_ADVANCED_TUNING    the Advanced AI's knobs, "name=value,..." (see
//                         AdvancedTuning); they beat the map's profile
//   C7_ADVANCED_PROFILE   the Advanced AI's map profile (see AdvancedProfiles):
//                         unset, the one that fits each game's map, as in a
//                         real game; "none" for none (the knobs' defaults
//                         under C7_ADVANCED_TUNING, as training wants); a
//                         key of C7/Lua/civ3/advanced-ai-profiles.json for
//                         that profile whatever the map
//   C7_TRIAL_ALL          1 to turn the switches on for every civ: there is
//                         then no half to compare with, so the summary's two
//                         columns are the same average over all civs, to
//                         compare with a run without the switches (the same
//                         seeds, C7_TRIAL_EXPERIMENTS="") for whether the
//                         world as a whole still plays sensibly
//   C7_TRIAL_STATE        a file to append the state of every civ after every turn
//                         to, one JSON object per line (game, seed, run, turn,
//                         civ, ai, trial, defeated, cities, citizens, units,
//                         military, workers, settlers, ships, techs,
//                         government, gold, score, culture, atWarWith). "ai"
//                         is the civ's AI type (Advanced or Standard).
//                         Unset: nothing is collected
//   C7_TRIAL_MAP          a folder for map snapshots, off when unset: one
//                         file per game, game-<n>-seed-<s>.json, holding the
//                         map's size and wrap, each tile's terrain once, the
//                         civs (name, ai, trial), and a frame every
//                         C7_TRIAL_MAP_EVERY turns (default 10, plus turn 0
//                         and the last turn) with tile owners (run-length
//                         encoded: value, count, value, count...), cities,
//                         unit counts per tile and owner, and each civ's
//                         techs known, research, era, government, score,
//                         cities, units and military. Open the files with
//                         tools/trial-map-viewer/index.html
//   C7_TRIAL_JSON         a file for the final results as one JSON document:
//                         the settings, each game's differences and the
//                         summary. Rewritten after every game
// For example:
//   C7_TRIAL_OUT=trial.txt C7_TRIAL_EXPERIMENTS=cheap-maintenance dotnet test EngineTests --filter "FullyQualifiedName~AiTrialTest"
// Some of these tests set the C7_TRIAL_* settings for a short run, and the
// environment is shared by the whole process: run alongside, another test
// (e.g. AdvancedAITest) read C7_TRIAL_STATE and wrote into this test's temp
// folder after it was deleted. So this class runs on its own.
[CollectionDefinition("TrialEnvironment", DisableParallelization = true)]
public class TrialEnvironmentCollection { }

[Collection("TrialEnvironment")]
public class AiTrialTest : IClassFixture<SaveGameFixture> {
	private readonly SaveGameFixture fixture;
	private readonly ITestOutputHelper output;
	// With C7_TRIAL_FLIPS, the culture flips of the game being played.
	private readonly List<string> flipLines = new();
	// With C7_TRIAL_TIDE, the civs' state through a Rising Tide game.
	private readonly List<string> tideLines = new();
	// With C7_TRIAL_WARS, the wars declared in the game being played.
	private readonly List<string> warLines = new();
	// The phase-plan script's phase changes (see PhasePlan).
	private readonly List<string> phaseLines = new();

	// A war declared during a game, for C7_TRIAL_WARS.
	private sealed class WarRecord {
		public Player aggressor, defender;
		public int start, end = -1;
		// Whether the defender had no city on a landmass where the
		// aggressor had one when war was declared.
		public bool overseas;
		public int attacks, captures;
		// Whether it ended in a peace that the two broke again at once.
		public bool renewed;
		// The engine class whose code declared it.
		public string via;

		public bool Between(Player a, Player b) {
			return (a == aggressor && b == defender) || (a == defender && b == aggressor);
		}
	}

	// The engine class that is declaring war, from the call stack: the
	// first frame outside Player and the test.
	private static string DeclaredBy() {
		foreach (StackFrame frame in new StackTrace().GetFrames()) {
			Type type = frame.GetMethod()?.DeclaringType;
			while (type?.DeclaringType != null) {
				type = type.DeclaringType;
			}
			if (type == null || type == typeof(Player) || type == typeof(AiTrialTest) || type.Namespace?.StartsWith("C7") != true) {
				continue;
			}
			return type.Name;
		}
		return "?";
	}

	// For C7_TRIAL_JSON, the government each civ of the game being played
	// ended in (govName; the measures are numbers only).
	private List<Dictionary<string, object>> govNames = new();
	private readonly List<List<Dictionary<string, object>>> gameGovNames = new();

	// For C7_TRIAL_STATE: the game being played, as it is labelled in the log.
	private int stateGame;
	// The Advanced AI's map profile in the game being played, or null.
	private string profilePlayed;
	private int stateSeed;
	private string stateRun = "main";

	// <C7_TRIAL_OUT>.progress.json: where the trial is, rewritten after every turn.
	private string progressPath;
	private int progressGames, progressTurnLimit, progressTurn;
	private bool progressPaired;
	private readonly List<Dictionary<string, object>> progressFinished = new();

	private void WriteProgress(bool complete) {
		if (string.IsNullOrEmpty(progressPath)) {
			return;
		}
		var doc = new Dictionary<string, object> {
			["games"] = progressGames,
			["turnLimit"] = progressTurnLimit,
			["paired"] = progressPaired,
			["updated"] = DateTimeOffset.Now.ToString("yyyy-MM-dd'T'HH:mm:sszzz"),
			["playing"] = complete ? null : new Dictionary<string, object> { ["game"] = stateGame, ["seed"] = stateSeed, ["run"] = stateRun, ["turn"] = progressTurn },
			["finished"] = progressFinished,
			["complete"] = complete,
		};
		string tmp = progressPath + ".tmp";
		// A viewer reading the file can block the move on Windows; skip this
		// turn rather than stop the trial.
		try {
			File.WriteAllText(tmp, JsonSerializer.Serialize(doc));
			File.Move(tmp, progressPath, true);
		} catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) {
		}
	}

	private void FinishRun(string result) {
		progressFinished.Add(new Dictionary<string, object> {
			["game"] = stateGame,
			["seed"] = stateSeed,
			["run"] = stateRun,
			["endTurn"] = progressTurn,
			["result"] = result,
		});
		WriteProgress(false);
	}

	public AiTrialTest(SaveGameFixture fixture, ITestOutputHelper output) {
		this.fixture = fixture;
		this.output = output;
		// Engine message queues are static; parallelization is disabled repo-wide (XunitSettings.cs)
		EngineStorage.messagesToUI.Clear();
		EngineStorage.pendingMessages.Clear();
	}

	private static int Setting(string name, int fallback) {
		return int.TryParse(Environment.GetEnvironmentVariable(name), out int n) ? n : fallback;
	}

	// Writes each log message, on a line of its own, to a file.
	private sealed class FileSink(string path) : Serilog.Core.ILogEventSink {
		private readonly StreamWriter writer = new(path) { AutoFlush = true };
		public void Emit(Serilog.Events.LogEvent e) {
			lock (writer) {
				writer.WriteLine(e.RenderMessage());
			}
		}
	}

	// What is measured of each civ at the end of a game.
	private sealed class Measures {
		public static readonly string[] Names = [
			"score", "cities", "citizens", "land", "techs", "wonders", "military", "captured", "lost", "alive",
			// Economy: the treasury, buildings (not wonders), building
			// upkeep per turn and units.
			"gold", "buildings", "upkeep", "units",
			// Great wonder builds: begun, lost to a rival who finished the
			// wonder first, the shields in the box when they were lost, and
			// the city-turns spent building great wonders (lost ones too).
			"wStarted", "wLost", "wLostSh", "wCityTurns",
			// How fast the empire develops, which shows well before the
			// end: the turns by which it had 5 and 10 cities (the game's
			// length if it never did), its techs, cities and citizens
			// halfway through, and the turns the civ spent in anarchy and in
			// a government with Despotism's tile penalty, and its cities
			// spent in disorder. At the end: gold and beakers per turn, and
			// the percentage of its worked tiles that are unimproved.
			"city5turn", "city10turn", "midtechs", "midcities", "midcitizens", "anarchy", "despotism", "disorder",
			"gpt", "beakers", "unimproved",
			// How the civ makes war: wars it declared, turns it spent at war
			// with another civ, attacks it made (and won), units it killed
			// and lost in battle, and the turn it first took a city (the
			// game's length if it never did).
			"wars", "warTurns", "attacks", "attackWins", "kills", "unitsLost", "firstCap",
			// Great leaders and armies: elite land units at the end (only
			// they produce leaders), leaders that appeared, armies the
			// civ had (formed by a leader or built), whether an army of its
			// won a battle, armies it lost, and
			// cities it captured with an army on the city's tile.
			"elites", "leaders", "armies", "armywon", "armylost", "armycaps",
			// Hurried production: items the AI hurried, and the gold it
			// paid for them.
			"rushes", "rushGold",
			// Rights of passage the civ signed when it asked for one (see
			// RightOfPassageAI), as either side.
			"rops",
			// Warships (see NavalAI) at the end, and ships the civ sank in
			// battle.
			"warships", "shipKills",
			// By air: bombing runs, airlifts and drops. And at the end fortresses
			// in the civ's land and chokepoints it has a unit on, and
			// the tiles it knows.
			"bombings", "airlifts", "drops", "forts", "guardedPasses", "knownTiles",
			// Its airports at the end, and its helicopters and paratroopers.
			"airports", "airborne",
			// Cities the civ gained and lost by culture flips (also
			// counted in captured and lost), and its cities at the end
			// with another city within 2 tiles.
			"flipsIn", "flipsOut", "closeCities",
			// Turns the civ spent mobilized for war (see Mobilization).
			"mobilized",
			// The Mercenary Market (Eternal War): units the civ bought, and
			// the gold it paid for them.
			"mktBought", "mktGold",
			// Kings & Nomads: cities the civ took from the independents
			// (city-states, and fallen civs' cities), and the turn it fell
			// (the game's length if it didn't).
			"freeCaps", "fellTurn",
			// The turn the game was on at the end, which is short of the
			// turns asked for when someone won.
			"endTurn",
			// Rising Tide (see RisingTide): the civ's cities the tide
			// destroyed and its units it drowned, and the turn the civ was
			// destroyed (the game's length if it never was); its score as
			// the game ended (a fallen civ's as it fell, see
			// RisingTide.ScoreBonus) and whether it won.
			"tideCities", "drowned", "deathTurn", "rtScore", "won",
			// Kings & Nomads' trade with the city-states (see
			// CityStateTrade): the city-states the civ's roads reach at the
			// end and halfway through, and the gold the trade brought in
			// over the game.
			"csConn", "midCsConn", "csGold",
			// Workers: those the civ lost (captured or destroyed by an
			// enemy walking onto them, or killed in battle), those of them
			// taken outside its borders, the worker-turns its workers ended
			// outside its borders, those of them with no defender of ours on
			// the tile, and the attacks city-state garrisons made on its
			// units.
			"wkLost", "wkLostOut", "wkOut", "wkOutAlone", "csAttacks",
			// Kings & Nomads: the attacks the civ made with its King on or
			// next to the attacker's tile (so at +100%, see
			// MapUnit.KingsPresenceBonus).
			"kingAtk",
			// Kings & Nomads: the world's city-states' citizens and
			// specialists on average at the end, and the citizens of those
			// the civ trades with.
			"csSize", "csSpec", "partSize",
			// Kings & Nomads: the turns the civ took its first and second
			// city-states (the game's length if it never did).
			"cs1Turn", "cs2Turn",
			// Cities the civ took from other civs (not city-states or
			// barbarians), and of those, cities it had held before.
			"civCaps", "retaken",
			// Wars the civ started that saw it attack, and that won it a
			// city.
			"warsFought", "warsWon",
			// The civ's cities with barracks at the end.
			"barracks",
			// The share of the civ's land fighters at the end that are
			// veterans or better, in percent.
			"vetPct",
			// Bombard units (catapults and the like) the civ holds at the end.
			"bombarders",
			// Attacks the civ made across a river.
			"riverAtk",
			// The civs the civ has met at the end, and the average turn it
			// met the other civs (the game's length for one it never met).
			"met", "metTurn",
			// Barbarian units the civ killed.
			"barbKills",
			// Land units with Civ3's defensive and offensive AI strategies
			// (see StockWarPlotting.IsDefensive), for the unit mix Civ3's AI
			// keeps: "D : O : other ~= 53% : 43% : 4%" in peacetime
			// (Ozymandias; doc/civ3-compendium/08, section 3.2).
			"defUnits", "offUnits",
			// The civ's place by score among all civs at the end (1 is
			// first), and 1 if it came first.
			"rank", "first",
			// Advanced civs: the plans the rules made, and the size of the
			// policy review's briefing at the end, in tokens (about 4
			// characters each).
			"plans", "briefTokens",
			// The turn the civ learned Steam Power and Philosophy (the
			// game's length if it never did).
			"steamTurn", "philTurn",
			// Techs the civ bought with gold or gold per turn.
			"techsBought",
			// Cities of size 7 and more, and 12 and more, at the end.
			"size7", "size12",
			// Enemy cities the civ destroyed by taking them (a size 1 city
			// with no culture is razed on capture), and civs it finished
			// off (the civ that took the last city, or the one at war with
			// the fallen civ that took a city that turn).
			"razed", "eliminated",
			// Workers and settlers the civ took from rivals (ZUR-84).
			"workersCaptured",
			// Benchmarks (see tools/advanced-ai-training/benchmarks.py):
			// the turn the civ first left its starting government (the
			// game's length if it never did), its cities at turns 50 and 100
			// and techs at turn 100 (at the last turn if the game was
			// shorter), its workers per city at turn 100 x10, the gold it
			// received for techs it sold (at once, and the per-turn payments
			// while they ran), and its kills per unit lost x10.
			"govTurn", "cities50", "cities100", "techs100", "workersPerCity100", "techGold", "killRatio",
			// The turn the phase-plan script's first war began (the game's
			// length if it never did).
			"firstWar",
			// 1 if the civ ends in Republic (the republic-route's goal).
			"endRepublic",
			// Benchmarks against strong humans (doc/human-benchmarks.md):
			// its cities at turns 150 and 200 (at the last turn if the game
			// was shorter), and the turn it had 20 cities (the game's length
			// if it never did).
			"cities150", "cities200", "city20turn",
		];

		public readonly double[] values = new double[Names.Length];
	}

	// Follows each city's great wonder builds turn by turn: when one starts,
	// and whether it ends completed, lost to a rival or dropped.
	private sealed class WonderTracker {
		private sealed class Build {
			public Building wonder;
			public Player owner;
			public int startTurn;
			public int shields;
		}

		private readonly Dictionary<ID, Build> builds = new();
		public readonly Dictionary<Player, int> started = new();
		public readonly Dictionary<Player, int> lost = new();
		public readonly Dictionary<Player, int> lostShields = new();
		public readonly Dictionary<Player, int> cityTurns = new();
		// Per civ, the name of each completed wonder and the turns it took.
		public readonly Dictionary<Player, List<(string name, int turns)>> completed = new();

		private static void Add(Dictionary<Player, int> d, Player p, int n) {
			d[p] = d.GetValueOrDefault(p) + n;
		}

		public void Update(C7GameData.GameData gameData) {
			int turn = gameData.turn;
			foreach (City city in gameData.cities) {
				Building current = city.itemBeingProduced is Building b && b.IsGreatWonder() ? b : null;
				builds.TryGetValue(city.id, out Build build);
				if (build != null && (build.owner != city.owner || current != build.wonder)) {
					if (build.owner == city.owner && city.constructed_buildings.Exists(cb => cb.building == build.wonder)) {
						if (!completed.TryGetValue(build.owner, out List<(string name, int turns)> list)) {
							completed[build.owner] = list = new();
						}
						list.Add((build.wonder.name, turn - build.startTurn));
					} else if (gameData.GreatWondersBuilt.Contains(build.wonder.name)) {
						Add(lost, build.owner, 1);
						Add(lostShields, build.owner, build.shields);
					}
					builds.Remove(city.id);
					build = null;
				}
				if (current != null) {
					if (build == null) {
						build = new Build { wonder = current, owner = city.owner, startTurn = turn };
						builds[city.id] = build;
						Add(started, city.owner, 1);
					}
					build.shields = city.shieldsStored;
					Add(cityTurns, city.owner, 1);
				}
			}
		}
	}

	// Per civ, how its development went over a game (see Measures).
	private sealed class Development {
		public int steamTurn, philTurn, city5Turn, city10Turn, midTechs, midCities, midCitizens, anarchy, despotism, disorder, mobilized, deathTurn;
		public int midCityStates, cityStateGold, workerTurnsOut, workerTurnsOutAlone;
		public int govTurn, cities50, cities100, techs100, workersPerCity100, techGold;
		public int cities150, cities200, city20Turn;
		public string startGovernment;
	}

	private static SaveGame NewSave(int size, int civs, int seed, int difficulty, WorldCharacteristics.Landform landform) {
		GameScenario scenario = Enum.TryParse(Environment.GetEnvironmentVariable("C7_TRIAL_SCENARIO"), out GameScenario sc) ? sc : GameScenario.None;
		// C7_TRIAL_RULES=mdj plays under MPTournamentMDJ.biq's rules (see
		// GameSetup.Mdj.cs).
		SaveGame save = Environment.GetEnvironmentVariable("C7_TRIAL_RULES") == "mdj"
			? GameSetup.LoadMdjRules(PathUtils.GameModesDir, new GameMode.Config("civ3"))
			: SaveGameFixture.LoadGameMode(new GameMode.Config("civ3")).GetSave();
		// C7_TRIAL_WATER: 60, 70 or 80 (percent of the map that is water).
		WorldCharacteristics.OceanCoverage water = Setting("C7_TRIAL_WATER", 70) switch {
			60 => WorldCharacteristics.OceanCoverage.Percent_60,
			80 => WorldCharacteristics.OceanCoverage.Percent_80,
			_ => WorldCharacteristics.OceanCoverage.Percent_70,
		};
		// C7_TRIAL_WORLD names one of the rules' world sizes (Tiny, Small,
		// Standard, Large, Huge): its width, height, distance between civs,
		// optimal city count and tech rate come from the BIQ, as in a real game.
		// The civ count stays C7_TRIAL_CIVS, so a test can vary it.
		string worldName = Environment.GetEnvironmentVariable("C7_TRIAL_WORLD");
		WorldSize named = string.IsNullOrEmpty(worldName) ? null
			: save.WorldSizes.FirstOrDefault(w => string.Equals(w.name, worldName, StringComparison.OrdinalIgnoreCase))
				?? throw new ArgumentException($"C7_TRIAL_WORLD: no world size called {worldName}");
		WorldCharacteristics wc = new(save) {
			landform = landform,
			oceanCoverage = water,
			age = WorldCharacteristics.Age.Billion_4,
			climate = WorldCharacteristics.Climate.Normal,
			temperature = WorldCharacteristics.Temperature.Temperate,
			barbarianActivity = BarbarianActivity.Roaming,
			worldSize = named != null ? new WorldSize() {
				name = named.name,
				width = named.width,
				height = named.height,
				numberOfCivs = civs,
				distanceBetweenCivs = named.distanceBetweenCivs,
				techRate = named.techRate,
				optimalNumberOfCities = named.optimalNumberOfCities,
			} : new WorldSize() {
				width = size,
				height = size,
				numberOfCivs = civs,
				distanceBetweenCivs = Math.Max(6, size / 8),
				techRate = 240,
				optimalNumberOfCities = 20,
			},
			mapSeed = seed,
		};
		// C7_TRIAL_CIVNAMES: the civs, in start order, as "Celts,Portugal,..."
		// (the first is the one the game is set up for): to replay a real
		// game's civs on its map.
		string[] civNames = (Environment.GetEnvironmentVariable("C7_TRIAL_CIVNAMES") ?? "")
			.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		// C7_TRIAL_STARTS: "x,y;x,y;...", the start of each of those civs.
		string starts = Environment.GetEnvironmentVariable("C7_TRIAL_STARTS");
		GameSetup.replayStarts = string.IsNullOrEmpty(starts) ? null
			: starts.Split(';').Select(s => s.Split(',')).Select(a => (int.Parse(a[0]), int.Parse(a[1]))).ToList();
		new GameSetup {
			playerCivilization = civNames.Length > 0
				? save.Civilizations.First(c => c.name == civNames[0])
				: save.Civilizations.First(c => !c.IsIndependent),
			difficulty = save.Difficulties[Math.Clamp(difficulty, 0, save.Difficulties.Count - 1)],
			worldCharacteristics = wc,
			opponents = civNames.Length > 1
				? civNames.Skip(1).Select(n => new SelectedOpponent { Name = n, drawRandomAnyway = true }).ToList()
				: Enumerable.Repeat(new SelectedOpponent { isRandom = true }, civs - 1).ToList(),
			victoryConditions = new VictoryConditions(),
			scenario = scenario,
		}.Populate(save);
		return save;
	}

	// For C7_TRIAL_TIDE: each civ's cities (size/waves left), settlers,
	// workers and other land units, and what it builds.
	private void TraceTide(C7GameData.GameData gameData, List<Player> civs) {
		tideLines.Add($"tide turn {gameData.turn}: wave {gameData.risingTide.waves}, next in {RisingTide.TurnsUntilNextWave(gameData)}, deepest {TideAI.DeepestLand()}");
		foreach (Player p in civs.Where(p => !p.defeated)) {
			string cities = string.Join(" ", p.cities.OrderByDescending(c => TideAI.WavesUntilDrowned(c.location))
				.Select(c => $"{c.residents.Count}/{TideAI.WavesUntilDrowned(c.location)}:{(c.itemBeingProduced as UnitPrototype)?.name ?? (c.itemBeingProduced is Building b ? "B-" + b.name : "?")}"));
			int settlers = p.units.Count(u => u.unitType.isSettler);
			int workers = p.units.Count(u => u.unitType.isWorker && !u.unitType.isSettler);
			int others = p.units.Count(u => u.IsLandUnit() && !u.unitType.isSettler && !u.unitType.isWorker);
			int war = civs.Count(o => o != p && !o.defeated && p.playerRelationships.TryGetValue(o.id, out PlayerRelationship r) && r.AtWar());
			tideLines.Add($"  {p.civilization.name}: cities [{cities}] settlers={settlers} workers={workers} units={others} wars={war} gold={p.gold}");
		}
	}

	// Runs a short game (4 civs, 30 turns, cheap-maintenance on) with the
	// state log and JSON on, with every other C7_TRIAL_ setting cleared so
	// that one left in the environment (say C7_TRIAL_PAIRED) can't change
	// what is expected, and hands the log and JSON to check.
	private async Task RunShortTrial(Action<string[], JsonDocument> check) {
		string dir = Path.Combine(Path.GetTempPath(), "c7trial" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		string[] names = Environment.GetEnvironmentVariables().Keys.Cast<string>()
			.Where(n => n.StartsWith("C7_TRIAL_") || n == "C7_ADVANCED_TUNING").Union(["C7_TRIAL_OUT", "C7_TRIAL_STATE", "C7_TRIAL_JSON", "C7_TRIAL_GAMES", "C7_TRIAL_SIZE", "C7_TRIAL_CIVS", "C7_TRIAL_TURNS", "C7_TRIAL_EXPERIMENTS"]).ToArray();
		string[] saved = names.Select(Environment.GetEnvironmentVariable).ToArray();
		try {
			string state = Path.Combine(dir, "state.jsonl"), json = Path.Combine(dir, "trial.json");
			Dictionary<string, string> set = new() {
				["C7_TRIAL_OUT"] = Path.Combine(dir, "out.txt"),
				["C7_TRIAL_STATE"] = state,
				["C7_TRIAL_JSON"] = json,
				["C7_TRIAL_GAMES"] = "1",
				["C7_TRIAL_SIZE"] = "40",
				["C7_TRIAL_CIVS"] = "4",
				["C7_TRIAL_TURNS"] = "30",
				["C7_TRIAL_EXPERIMENTS"] = "cheap-maintenance",
			};
			foreach (string n in names) {
				Environment.SetEnvironmentVariable(n, set.GetValueOrDefault(n));
			}
			await CompareAiWithAndWithoutExperiments();
			using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(json));
			check(File.ReadAllLines(state), doc);
		} finally {
			for (int i = 0; i < names.Length; ++i) {
				Environment.SetEnvironmentVariable(names[i], saved[i]);
			}
			Directory.Delete(dir, true);
		}
	}

	// A short run with C7_TRIAL_STATE and C7_TRIAL_JSON set: both files come
	// out and parse.
	[Fact]
	public async Task StateLogAndJsonAreWritten() {
		await RunShortTrial((rows, doc) => {
			Assert.Equal(30 * 4, rows.Length);
			foreach (string row in rows) {
				using JsonDocument r = JsonDocument.Parse(row);
				Assert.True(r.RootElement.TryGetProperty("atWarWith", out _));
			}
			Assert.Equal(1, doc.RootElement.GetProperty("gamesPlayed").GetInt32());
			Assert.Equal(Measures.Names.Length, doc.RootElement.GetProperty("summary").GetArrayLength());
		});
	}

	// The benchmark measures, on a game too short to reach turn 100: they
	// hold the figures as of the last turn, and each civ has a government name.
	[Fact]
	public async Task BenchmarkMeasuresAreRecorded() {
		await RunShortTrial((_, doc) => {
			Dictionary<string, JsonElement> summary = doc.RootElement.GetProperty("summary").EnumerateArray()
				.ToDictionary(e => e.GetProperty("measure").GetString());
			double Mean(string name) => (summary[name].GetProperty("trialMean").GetDouble() + summary[name].GetProperty("othersMean").GetDouble()) / 2;
			Assert.InRange(Mean("govTurn"), 1, 30);
			Assert.InRange(Mean("cities50"), 1, 30);
			Assert.Equal(Mean("cities50"), Mean("cities100"));
			Assert.Equal(Mean("cities100"), Mean("cities150"));
			Assert.Equal(Mean("cities150"), Mean("cities200"));
			Assert.Equal(30, Mean("city20turn"));
			Assert.True(Mean("techs100") > 0);
			Assert.InRange(Mean("workersPerCity100"), 0, 100);
			Assert.True(Mean("techGold") >= 0);
			Assert.True(Mean("killRatio") >= 0);
			JsonElement game = doc.RootElement.GetProperty("games")[0];
			JsonElement govs = game.GetProperty("govName");
			Assert.Equal(4, govs.GetArrayLength());
			foreach (JsonElement g in govs.EnumerateArray()) {
				Assert.False(string.IsNullOrEmpty(g.GetProperty("govName").GetString()));
			}
		});
	}

	// The changes recorded in "review" lines of an earlier run's state log,
	// for C7_TRIAL_POLICY_REPLAY, found by (seed, civ, turn).
	public static Func<Player, int, Dictionary<string, double>> LoadReplay(string path, Func<int> seed) {
		Dictionary<(int, string, int), Dictionary<string, double>> recorded = new();
		foreach (string line in File.ReadLines(path)) {
			if (!line.Contains("\"review\"")) {
				continue;
			}
			using JsonDocument doc = JsonDocument.Parse(line);
			JsonElement r = doc.RootElement;
			if (!r.TryGetProperty("type", out JsonElement type) || type.GetString() != "review"
					|| (r.TryGetProperty("run", out JsonElement run) && run.GetString() != "main")) {
				continue;
			}
			recorded[(r.GetProperty("seed").GetInt32(), r.GetProperty("civ").GetString(), r.GetProperty("turn").GetInt32())] =
				r.GetProperty("changes").EnumerateObject().ToDictionary(c => c.Name, c => c.Value.GetDouble());
		}
		return (player, turn) => recorded.GetValueOrDefault((seed(), player.civilization.name, turn));
	}

	// A short run with C7_TRIAL_MAP set: the game's file parses, has a
	// terrain entry for every tile, and its last frame lists the game's cities.
	[Fact]
	public async Task MapSnapshotsAreWritten() {
		string dir = Path.Combine(Path.GetTempPath(), "c7trial" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		// Settings not listed here are cleared, as in RunShortTrial.
		string[] names = Environment.GetEnvironmentVariables().Keys.Cast<string>()
			.Where(n => n.StartsWith("C7_TRIAL_") || n == "C7_ADVANCED_TUNING").Union(["C7_TRIAL_OUT", "C7_TRIAL_MAP", "C7_TRIAL_MAP_EVERY", "C7_TRIAL_GAMES", "C7_TRIAL_SIZE", "C7_TRIAL_CIVS", "C7_TRIAL_TURNS", "C7_TRIAL_EXPERIMENTS", "C7_TRIAL_ADVANCED", "C7_TRIAL_SEED", "C7_TRIAL_STATE"]).ToArray();
		string[] saved = names.Select(Environment.GetEnvironmentVariable).ToArray();
		try {
			string state = Path.Combine(dir, "state.jsonl");
			Dictionary<string, string> set = new() {
				["C7_TRIAL_OUT"] = Path.Combine(dir, "out.txt"),
				["C7_TRIAL_MAP"] = Path.Combine(dir, "maps"),
				["C7_TRIAL_MAP_EVERY"] = "10",
				["C7_TRIAL_GAMES"] = "1",
				["C7_TRIAL_SIZE"] = "40",
				["C7_TRIAL_CIVS"] = "4",
				["C7_TRIAL_TURNS"] = "25",
				["C7_TRIAL_EXPERIMENTS"] = "",
				["C7_TRIAL_ADVANCED"] = "1",
				["C7_TRIAL_SEED"] = "7",
				["C7_TRIAL_STATE"] = state,
			};
			foreach (string n in names) {
				Environment.SetEnvironmentVariable(n, set.GetValueOrDefault(n));
			}
			await CompareAiWithAndWithoutExperiments();

			string file = Path.Combine(dir, "maps", "game-0-seed-7.json");
			using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(file));
			JsonElement root = doc.RootElement;
			// Civ3 maps stagger their rows, so only half of width x height positions are tiles.
			int tiles = root.GetProperty("width").GetInt32() * root.GetProperty("height").GetInt32() / 2;
			Assert.Equal(40 * 40 / 2, tiles);
			Assert.Equal(tiles, root.GetProperty("terrain").GetArrayLength());
			Assert.Equal(4, root.GetProperty("civs").GetArrayLength());
			// Frames at turns 0, 10, 20 and the last, 25.
			JsonElement frames = root.GetProperty("frames");
			Assert.Equal([0, 10, 20, 25], frames.EnumerateArray().Select(f => f.GetProperty("turn").GetInt32()).ToArray());
			JsonElement last = frames[frames.GetArrayLength() - 1];
			JsonElement owners = last.GetProperty("owners");
			int covered = 0;
			for (int i = 1; i < owners.GetArrayLength(); i += 2) {
				covered += owners[i].GetInt32();
			}
			Assert.Equal(tiles, covered);
			// The same cities as the game, which the state log counts per civ.
			string[] lastRows = File.ReadAllLines(state).TakeLast(4).ToArray();
			int stateCities = lastRows.Sum(r => JsonDocument.Parse(r).RootElement.GetProperty("cities").GetInt32());
			int civCities = last.GetProperty("civs").EnumerateArray().Sum(c => c.GetProperty("cities").GetInt32());
			Assert.Equal(stateCities, civCities);
			Assert.True(civCities >= 4);
			Assert.Equal(civCities, last.GetProperty("cities").EnumerateArray().Count(c => c[2].GetInt32() >= 0));
			Assert.Contains(lastRows, r => JsonDocument.Parse(r).RootElement.GetProperty("ai").GetString() == "Advanced");
		} finally {
			for (int i = 0; i < names.Length; ++i) {
				Environment.SetEnvironmentVariable(names[i], saved[i]);
			}
			Directory.Delete(dir, true);
		}
	}

	// A short run: the progress file is written, parses and ends complete.
	[Fact]
	public async Task ProgressFileIsWritten() {
		string dir = Path.Combine(Path.GetTempPath(), "c7trial" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		// C7_TRIAL_JSON and C7_TRIAL_STATE are cleared, as the exam's file
		// belongs to the exam: with them left in the environment this 2-game
		// run overwrote the exam's results (ZUR-234). The ambient JSON is a
		// file this test checks it leaves alone.
		string jsonFile = Path.Combine(dir, "exam.json");
		string ambientJson = Environment.GetEnvironmentVariable("C7_TRIAL_JSON");
		Environment.SetEnvironmentVariable("C7_TRIAL_JSON", jsonFile);
		// Every other trial setting is cleared too, as in MapSnapshotsAreWritten:
		// a C7_TRIAL_PAIRED=1 left on by an exam made this a 4-game run.
		string outFile = Path.Combine(dir, "out.txt");
		Dictionary<string, string> set = new() {
			["C7_TRIAL_OUT"] = outFile,
			["C7_TRIAL_GAMES"] = "2",
			["C7_TRIAL_SIZE"] = "40",
			["C7_TRIAL_CIVS"] = "4",
			["C7_TRIAL_TURNS"] = "5",
			["C7_TRIAL_EXPERIMENTS"] = "cheap-maintenance",
		};
		string[] names = Environment.GetEnvironmentVariables().Keys.Cast<string>()
			.Where(n => n.StartsWith("C7_TRIAL_") || n == "C7_ADVANCED_TUNING")
			.Union(set.Keys).Union(["C7_TRIAL_JSON", "C7_TRIAL_STATE", "C7_TRIAL_MAP"]).ToArray();
		string[] saved = names.Select(Environment.GetEnvironmentVariable).ToArray();
		try {
			foreach (string n in names) {
				Environment.SetEnvironmentVariable(n, set.GetValueOrDefault(n));
			}
			await CompareAiWithAndWithoutExperiments();

			using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(outFile + ".progress.json"));
			JsonElement root = doc.RootElement;
			Assert.Equal(2, root.GetProperty("games").GetInt32());
			Assert.Equal(5, root.GetProperty("turnLimit").GetInt32());
			Assert.True(root.GetProperty("complete").GetBoolean());
			Assert.Equal(JsonValueKind.Null, root.GetProperty("playing").ValueKind);
			Assert.Equal(2, root.GetProperty("finished").GetArrayLength());
			Assert.False(File.Exists(outFile + ".progress.json.tmp"));
			Assert.False(File.Exists(jsonFile));
		} finally {
			for (int i = 0; i < names.Length; ++i) {
				Environment.SetEnvironmentVariable(names[i], saved[i]);
			}
			Environment.SetEnvironmentVariable("C7_TRIAL_JSON", ambientJson);
			Directory.Delete(dir, true);
		}
	}

	[Fact]
	public async Task CompareAiWithAndWithoutExperiments() {
		string outPath = Environment.GetEnvironmentVariable("C7_TRIAL_OUT");
		if (string.IsNullOrEmpty(outPath)) {
			return;
		}
		// The engine's log, to a file, to see what the AIs do.
		string logPath = Environment.GetEnvironmentVariable("C7_TRIAL_LOG");
		if (!string.IsNullOrEmpty(logPath)) {
			Serilog.Log.Logger = new Serilog.LoggerConfiguration().MinimumLevel.Information()
				.WriteTo.Sink(new FileSink(logPath)).CreateLogger();
		}
		// C7_ADVANCED_TUNING: the Advanced AI's knobs, for training.
		C7Engine.AI.Advanced.AdvancedTuning.Override(Environment.GetEnvironmentVariable("C7_ADVANCED_TUNING"));
		// C7_TRIAL_MODEL=1: Advanced civs also have Claude review their
		// policy every 50 turns, with ANTHROPIC_API_KEY (billed per call),
		// waiting for each answer; otherwise rules only.
		bool useModel = Setting("C7_TRIAL_MODEL", 0) != 0;
		C7Engine.AI.Advanced.ModelPlanner.enabled = useModel;
		C7Engine.AI.Advanced.ModelPlanner.apiKey = useModel ? Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") : null;
		C7Engine.AI.Advanced.ModelPlanner.waitForAnswers = true;
		C7Engine.AI.Advanced.ModelPlanner.model = Environment.GetEnvironmentVariable("C7_TRIAL_MODEL_NAME") ?? C7Engine.AI.Advanced.ModelPlanner.DefaultModel;
		C7Engine.AI.Advanced.PolicyPlaybook.path = useModel ? Environment.GetEnvironmentVariable("C7_TRIAL_PLAYBOOK") : null;
		long modelCalls = 0, modelIn = 0, modelOut = 0;
		C7Engine.AI.Advanced.ModelPlanner.onUsage = (i, o) => {
			System.Threading.Interlocked.Increment(ref modelCalls);
			System.Threading.Interlocked.Add(ref modelIn, i);
			System.Threading.Interlocked.Add(ref modelOut, o);
		};
		List<object> reviewDocs = new();
		string reviewStatePath = Environment.GetEnvironmentVariable("C7_TRIAL_STATE");
		C7Engine.AI.Advanced.PolicyReview.onReview = e => {
			Dictionary<string, object> row = new() {
				["type"] = "review",
				["game"] = stateGame,
				["seed"] = stateSeed,
				["run"] = stateRun,
				["turn"] = e.turn,
				["civ"] = e.civ,
				["situation"] = e.situation,
				["briefing"] = e.briefing,
				["knobsBefore"] = e.knobsBefore,
				["knobsAfter"] = e.knobsAfter,
				["changes"] = e.changes,
				["rationale"] = e.rationale,
				["notes"] = e.notes,
				["lesson"] = e.lesson,
				["inputTokens"] = e.inputTokens,
				["outputTokens"] = e.outputTokens,
				["replayed"] = e.replayed,
			};
			reviewDocs.Add(row);
			if (!string.IsNullOrEmpty(reviewStatePath)) {
				File.AppendAllLines(reviewStatePath, [JsonSerializer.Serialize(row)]);
			}
		};
		string replayPath = Environment.GetEnvironmentVariable("C7_TRIAL_POLICY_REPLAY");
		C7Engine.AI.Advanced.PolicyReview.replay = string.IsNullOrEmpty(replayPath) ? null : LoadReplay(replayPath, () => stateSeed);
		string[] experiments = (Environment.GetEnvironmentVariable("C7_TRIAL_EXPERIMENTS") ?? "")
			.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		int games = Setting("C7_TRIAL_GAMES", 8);
		int size = Setting("C7_TRIAL_SIZE", 100);
		int civs = Setting("C7_TRIAL_CIVS", 8);
		int turns = Setting("C7_TRIAL_TURNS", 200);
		int difficulty = Setting("C7_TRIAL_DIFFICULTY", 3);
		int firstSeed = Setting("C7_TRIAL_SEED", 1000);
		int firstGame = Setting("C7_TRIAL_FIRST_GAME", 0);
		WorldCharacteristics.Landform landform = Enum.TryParse(Environment.GetEnvironmentVariable("C7_TRIAL_LANDFORM"), out WorldCharacteristics.Landform l)
			? l : WorldCharacteristics.Landform.Continents;
		bool paired = Setting("C7_TRIAL_PAIRED", 0) != 0;
		bool all = Setting("C7_TRIAL_ALL", 0) != 0;
		if (all) {
			paired = false;
		}

		List<string> lines = [$"scenario={Environment.GetEnvironmentVariable("C7_TRIAL_SCENARIO") ?? "None"} experiments={string.Join(",", experiments)} games={games} size={size} civs={civs} turns={turns} difficulty={difficulty} landform={landform}{(paired ? " paired" : "")}{(all ? " all" : "")}{(Setting("C7_TRIAL_ADVANCED", 0) != 0 ? " advanced" : "")}"];
		// Per game, the average of each measure over the trial civs minus
		// the average over the others.
		List<double[]> differences = new();
		double[] trialSums = new double[Measures.Names.Length];
		double[] otherSums = new double[Measures.Names.Length];
		double[] allTechs = new double[games];
		// Over all games: the turns each completed great wonder took, and
		// how often each wonder was built, by the trial civs and the others.
		List<int> trialWonderTurns = new(), otherWonderTurns = new();
		Dictionary<string, (int trial, int others)> wondersByName = new();
		Stopwatch total = Stopwatch.StartNew();
		string jsonPath = Environment.GetEnvironmentVariable("C7_TRIAL_JSON");
		List<int> gameSeeds = new();
		progressPath = string.IsNullOrEmpty(outPath) ? null : outPath + ".progress.json";
		progressGames = games;
		progressTurnLimit = turns;
		progressPaired = paired;
		progressFinished.Clear();
		void WriteJson() {
			if (string.IsNullOrEmpty(jsonPath)) {
				return;
			}
			int n = differences.Count;
			var summary = new List<object>();
			for (int m = 0; m < Measures.Names.Length && n > 0; ++m) {
				double mean = differences.Average(d => d[m]);
				double sd = n > 1 ? Math.Sqrt(differences.Sum(d => (d[m] - mean) * (d[m] - mean)) / (n - 1)) : 0;
				double se = sd / Math.Sqrt(n);
				summary.Add(new Dictionary<string, object> {
					["measure"] = Measures.Names[m],
					["trialMean"] = trialSums[m] / n,
					["othersMean"] = otherSums[m] / n,
					["difference"] = mean,
					["standardError"] = se,
					["significant"] = se > 0 && Math.Abs(mean) > 2 * se,
				});
			}
			var doc = new Dictionary<string, object> {
				["settings"] = new Dictionary<string, object> {
					["games"] = games,
					["size"] = size,
					["civs"] = civs,
					["turns"] = turns,
					["difficulty"] = difficulty,
					["landform"] = landform.ToString(),
					["water"] = Setting("C7_TRIAL_WATER", 70),
					["world"] = Environment.GetEnvironmentVariable("C7_TRIAL_WORLD") ?? "",
					["trialCount"] = Setting("C7_TRIAL_COUNT", 0),
					["firstSeed"] = firstSeed,
					["seeds"] = Enumerable.Range(0, games).Select(g => firstSeed + g).ToList(),
					["scenario"] = Environment.GetEnvironmentVariable("C7_TRIAL_SCENARIO") ?? "None",
					["experiments"] = experiments,
					["advanced"] = experiments.Length > 0,
					["paired"] = paired,
					["all"] = all,
				},
				["gamesPlayed"] = n,
				["games"] = differences.Select((d, g) => new Dictionary<string, object> {
					["game"] = g,
					["seed"] = gameSeeds[g],
					["govName"] = gameGovNames[g],
					["differences"] = Measures.Names.Select((name, m) => (name, v: d[m])).ToDictionary(x => x.name, x => x.v),
				}).ToList(),
				["summary"] = summary,
				["reviews"] = reviewDocs,
			};
			// The Advanced AI's map profile, when it played by one.
			if (profilePlayed != null) {
				((Dictionary<string, object>)doc["settings"])["profile"] = profilePlayed;
			}
			File.WriteAllText(jsonPath, JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true }));
		}

		for (int game = 0; game < games; ++game) {
			int seed = firstSeed + game;
			stateGame = game;
			stateSeed = seed;
			stateRun = "main";
			progressTurn = 0;
			(List<Measures> trial, List<Measures> others, double averageTechs, WonderTracker wonders, HashSet<Player> trialCivs) =
				await PlayGame(NewSave(size, civs, seed, difficulty, landform), experiments, turns, trialHalf: all ? -1 : (firstGame + game) % 2,
					advanced: Setting("C7_TRIAL_ADVANCED", 0) != 0);
			int firstIndex = Array.IndexOf(Measures.Names, "first");
			FinishRun(trial.Any(x => x.values[firstIndex] == 1) ? "won" : "lost");
			foreach ((Player p, List<(string name, int turns)> list) in wonders.completed) {
				bool isTrial = trialCivs.Contains(p);
				foreach ((string name, int t) in list) {
					(isTrial ? trialWonderTurns : otherWonderTurns).Add(t);
					(int tr, int ot) = wondersByName.GetValueOrDefault(name);
					wondersByName[name] = isTrial ? (tr + 1, ot) : (tr, ot + 1);
				}
			}
			double[] difference = new double[Measures.Names.Length];
			for (int m = 0; m < Measures.Names.Length; ++m) {
				double t = trial.Average(x => x.values[m]);
				double o = others.Average(x => x.values[m]);
				difference[m] = t - o;
				trialSums[m] += t;
				otherSums[m] += o;
			}
			if (paired) {
				// The same game with every civ playing as it does now: how the
				// trial half fares anyway.
				stateRun = "paired-baseline";
				progressTurn = 0;
				(List<Measures> baseTrial, List<Measures> baseOthers, _, _, _) =
					await PlayGame(NewSave(size, civs, seed, difficulty, landform), [], turns, trialHalf: (firstGame + game) % 2);
				FinishRun("done");
				for (int m = 0; m < Measures.Names.Length; ++m) {
					double t = baseTrial.Average(x => x.values[m]);
					double o = baseOthers.Average(x => x.values[m]);
					difference[m] -= t - o;
					// The summary then compares the trial civs with
					// themselves without the switches.
					otherSums[m] += t - others.Average(x => x.values[m]);
				}
			}
			lines.AddRange(flipLines);
			flipLines.Clear();
			lines.AddRange(tideLines);
			tideLines.Clear();
			lines.AddRange(warLines);
			warLines.Clear();
			lines.AddRange(phaseLines);
			phaseLines.Clear();
			differences.Add(difference);
			gameSeeds.Add(seed);
			gameGovNames.Add(govNames);
			allTechs[game] = averageTechs;
			string line = $"game {game} seed {seed}: " + string.Join(" ", Measures.Names.Select((n, m) => $"{n}={difference[m]:+0.0;-0.0}"));
			lines.Add(line);
			output.WriteLine(line);
			File.WriteAllLines(outPath, lines);
			WriteJson();
		}

		WriteProgress(true);
		lines.Add("");
		lines.Add(paired
			? "measure: trial civs vs the same civs without the switches (average per civ), difference net of the others' +- standard error over games"
			: "measure: trial civs vs the others (average per civ), difference +- standard error over games");
		for (int m = 0; m < Measures.Names.Length; ++m) {
			double mean = differences.Average(d => d[m]);
			double sd = games > 1 ? Math.Sqrt(differences.Sum(d => (d[m] - mean) * (d[m] - mean)) / (games - 1)) : 0;
			double se = sd / Math.Sqrt(games);
			lines.Add($"{Measures.Names[m],-9} {trialSums[m] / games,8:0.0} vs {otherSums[m] / games,8:0.0}   {mean:+0.00;-0.00} +- {se:0.00}{(se > 0 && Math.Abs(mean) > 2 * se ? "  *" : "")}");
		}
		lines.Add($"techs known per civ at the end, all civs: {allTechs.Average():0.0}");
		static string TurnsSummary(List<int> t) => t.Count == 0 ? "none" : $"{t.Count} wonders, {t.Average():0.0} turns on average (median {t.OrderBy(x => x).ElementAt(t.Count / 2)})";
		lines.Add($"great wonders completed by the trial civs: {TurnsSummary(trialWonderTurns)}");
		lines.Add($"great wonders completed by the others:     {TurnsSummary(otherWonderTurns)}");
		lines.Add("great wonders built (trial/others): " + string.Join(", ", wondersByName.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key} {kv.Value.trial}/{kv.Value.others}")));
		if (useModel) {
			lines.Add($"model {C7Engine.AI.Advanced.ModelPlanner.model}: {modelCalls} calls, {modelIn} input and {modelOut} output tokens");
		}
		lines.Add($"total ms={total.ElapsedMilliseconds}");
		File.WriteAllLines(outPath, lines);
		WriteJson();
		foreach (string line in lines) {
			output.WriteLine(line);
		}
	}

	private async Task<(List<Measures> trial, List<Measures> others, double averageTechs, WonderTracker wonders, HashSet<Player> trialCivs)> PlayGame(SaveGame save, string[] experiments, int turns, int trialHalf, bool advanced = false) {
		new MsgSetAnimationsEnabled(false).send();
		EngineStorage.ProcessNextMessageToEngine();
		await CreateGame.createGame(save, (_) => fixture.behaviors);
		C7GameData.GameData gameData = EngineStorage.gameData;
		string forcedProfile = Environment.GetEnvironmentVariable("C7_ADVANCED_PROFILE");
		if (forcedProfile == "none") {
			C7Engine.AI.Advanced.AdvancedTuning.UseProfile(null, null);
		} else if (!string.IsNullOrEmpty(forcedProfile)) {
			C7Engine.AI.Advanced.AdvancedTuning.UseProfile(forcedProfile,
				fixture.behaviors.advancedProfiles.profiles.TryGetValue(forcedProfile, out Dictionary<string, double> knobs) ? knobs
					: throw new ArgumentException($"C7_ADVANCED_PROFILE: no profile {forcedProfile} in {C7Engine.AI.Advanced.AdvancedProfiles.FileName}"));
		}
		profilePlayed = C7Engine.AI.Advanced.AdvancedTuning.ProfileKey;

		gameData.observerMode = true;
		List<Player> civs = gameData.players.Where(p => !p.IsIndependent).ToList();
		HashSet<Player> trialCivs = new();
		// A trial half of -1 is every civ (C7_TRIAL_ALL). C7_TRIAL_COUNT keeps
		// only the first that many civs of the half on trial, so that, say, a
		// lone Advanced civ can be measured against Standard rivals only.
		int trialCount = Setting("C7_TRIAL_COUNT", 0);
		int onTrial = 0;
		for (int i = 0; i < civs.Count; ++i) {
			civs[i].isHuman = false;
			bool inHalf = trialHalf < 0 || i % 2 == trialHalf;
			if (inHalf && trialCount > 0 && onTrial >= trialCount) {
				inHalf = false;
			}
			if (inHalf) {
				++onTrial;
			}
			if (inHalf) {
				trialCivs.Add(civs[i]);
				// C7_TRIAL_ADVANCED: the trial civs play as the Advanced AI.
				if (advanced) {
					civs[i].aiType = AiType.Advanced;
				}
			}
			if (inHalf || Setting("C7_TRIAL_ALL", 0) != 0) {
				foreach (string experiment in experiments) {
					AiExperiments.Enable(civs[i], experiment);
				}
			}
		}

		Dictionary<Player, int> captured = civs.ToDictionary(p => p, _ => 0);
		Dictionary<Player, int> plans = civs.ToDictionary(p => p, _ => 0);
		C7Engine.AI.Advanced.RuleWeights.ResetUse();
		C7Engine.AI.Advanced.AdvancedAI.onPlan = p => { if (plans.ContainsKey(p)) { plans[p]++; } };
		C7Engine.AI.Advanced.PhasePlan.onPhase = (p, from, to) => phaseLines.Add($"phase turn {gameData.turn}: {p.civilization.name} {from?.ToString() ?? "start"} -> {to}");
		Dictionary<Player, int> lost = civs.ToDictionary(p => p, _ => 0);
		Dictionary<ID, Player> cityOwners = new();
		Dictionary<Player, Development> development = civs.ToDictionary(p => p, p => new Development { steamTurn = turns, philTurn = turns, city5Turn = turns, city10Turn = turns, city20Turn = turns, deathTurn = turns, govTurn = turns, startGovernment = p.government?.name });
		// Null under rules without these techs (the turns stay at the game's length).
		ID steamPower = gameData.techs.FirstOrDefault(t => t.Name == "Steam Power")?.id;
		ID philosophy = gameData.techs.FirstOrDefault(t => t.Name == "Philosophy")?.id;
		// Techs sold for gold: who sold, who bought, the gold per turn
		// promised and the turn.
		List<(Player seller, Player buyer, int perTurn, int turn)> sales = new();
		C7Engine.AI.AiExperiments.onTechSold = (seller, buyer, lump, perTurn) => {
			if (development.TryGetValue(seller, out Development sd)) {
				sd.techGold += lump;
				if (perTurn > 0) {
					sales.Add((seller, buyer, perTurn, gameData.turn));
				}
			}
		};
		void RecordDevelopment(int turn) {
			foreach ((Player seller, Player buyer, int perTurn, int saleTurn) in sales) {
				if (seller.playerRelationships.TryGetValue(buyer.id, out PlayerRelationship r)
						&& r.multiTurnDeals.Any(m => m != null && m.dealSubType == DealSubType.GoldPerTurn
							&& m.dealDetails == DealDetails.Inbound && m.turnStartDeal == saleTurn && m.goldPerTurn == perTurn)) {
					development[seller].techGold += perTurn;
				}
			}
			foreach (Player p in civs) {
				Development d = development[p];
				if (!p.defeated && d.govTurn == turns && p.government?.name != d.startGovernment) {
					d.govTurn = turn;
				}
				if (turn <= 200) {
					d.cities200 = p.cities.Count;
					if (turn <= 150) {
						d.cities150 = p.cities.Count;
					}
				}
				if (turn <= 100) {
					d.cities100 = p.cities.Count;
					d.techs100 = p.knownTechs.Count;
					int workers = p.units.Count(u => u.unitType.isWorker && !u.unitType.isSettler);
					d.workersPerCity100 = p.cities.Count == 0 ? 0 : 10 * workers / p.cities.Count;
					if (turn <= 50) {
						d.cities50 = p.cities.Count;
					}
				}
				if (d.steamTurn == turns && steamPower != null && p.knownTechs.Contains(steamPower)) {
					d.steamTurn = turn;
				}
				if (d.philTurn == turns && philosophy != null && p.knownTechs.Contains(philosophy)) {
					d.philTurn = turn;
				}
				if (p.cities.Count >= 5 && d.city5Turn == turns) {
					d.city5Turn = turn;
				}
				if (p.cities.Count >= 10 && d.city10Turn == turns) {
					d.city10Turn = turn;
				}
				if (p.cities.Count >= 20 && d.city20Turn == turns) {
					d.city20Turn = turn;
				}
				if (turn == turns / 2) {
					d.midCityStates = p.defeated ? 0 : gameData.GetTradeNetwork().ConnectedCityStates(p).Count;
					d.midTechs = p.knownTechs.Count;
					d.midCities = p.cities.Count;
					d.midCitizens = p.cities.Sum(c => c.residents.Count);
				}
				if (p.defeated) {
					d.deathTurn = Math.Min(d.deathTurn, turn);
					continue;
				}
				if (p.government.transitionType) {
					++d.anarchy;
				} else if (p.government.hasTilePenalty) {
					++d.despotism;
				}
				d.disorder += p.cities.Count(c => c.isInCivilDisorder);
				if (p.mobilized) {
					++d.mobilized;
				}
				d.cityStateGold += CityStateTrade.Income(gameData, p);
				foreach (MapUnit u in p.units) {
					if (u.unitType.isWorker && u.IsLandUnit() && !u.IsLoaded() && u.location.OwningPlayer() != p && u.location.cityAtTile?.owner != p) {
						++d.workerTurnsOut;
						if (!u.location.unitsOnTile.Any(o => o.owner == p && o.CanDefendOnLand() && !o.unitType.isWorker && !o.unitType.isSettler)) {
							++d.workerTurnsOutAlone;
						}
					}
				}
			}
		}
		string statePath = Environment.GetEnvironmentVariable("C7_TRIAL_STATE");
		void LogState(int turn) {
			if (string.IsNullOrEmpty(statePath)) {
				return;
			}
			List<string> rows = new();
			foreach (Player p in civs) {
				// The same rows as a human's play log (see C7Engine.PlayLog).
				rows.Add(JsonSerializer.Serialize(C7Engine.PlayLog.PlayerStateRow.Build(gameData, p, civs,
					stateGame, stateSeed, stateRun, turn, trialCivs.Contains(p))));
			}
			File.AppendAllLines(statePath, rows);
		}
		string mapDir = Environment.GetEnvironmentVariable("C7_TRIAL_MAP");
		int mapEvery = Math.Max(1, Setting("C7_TRIAL_MAP_EVERY", 10));
		List<object> mapFrames = new();
		int lastMapTurn = -1;
		void MapFrame(int turn) {
			if (string.IsNullOrEmpty(mapDir) || stateRun != "main" || turn == lastMapTurn) {
				return;
			}
			lastMapTurn = turn;
			int OwnerIndex(Player o) => o == null ? 0 : civs.IndexOf(o) + 1;
			List<int> owners = new();
			int run = 0, current = 0;
			foreach (Tile t in gameData.map.tiles) {
				int o = OwnerIndex(t.OwningPlayer());
				if (run > 0 && o != current) {
					owners.Add(current);
					owners.Add(run);
					run = 0;
				}
				current = o;
				++run;
			}
			if (run > 0) {
				owners.Add(current);
				owners.Add(run);
			}
			List<object> cityRows = new();
			foreach (Player p in gameData.players) {
				foreach (City c in p.cities) {
					cityRows.Add(new object[] { c.location.XCoordinate, c.location.YCoordinate, OwnerIndex(p) - 1, c.name, c.residents.Count, c.IsCapital() });
				}
			}
			List<object> unitRows = new();
			for (int i = 0; i < civs.Count; ++i) {
				foreach (var g in civs[i].units.GroupBy(u => u.location)) {
					int mil = 0, work = 0, settle = 0, ships = 0;
					foreach (MapUnit u in g) {
						if (u.unitType.IsSeaUnit()) {
							++ships;
						} else if (u.unitType.isSettler) {
							++settle;
						} else if (u.unitType.isWorker) {
							++work;
						} else if (u.unitType.attack > 0) {
							++mil;
						}
					}
					if (mil + work + settle + ships > 0) {
						unitRows.Add(new[] { g.Key.XCoordinate, g.Key.YCoordinate, i, mil, work, settle, ships });
					}
				}
			}
			mapFrames.Add(new Dictionary<string, object> {
				["turn"] = turn,
				["owners"] = owners,
				["cities"] = cityRows,
				["units"] = unitRows,
				["civs"] = civs.Select(p => new Dictionary<string, object> {
					["techs"] = p.knownTechs.Select(t => gameData.techs.FirstOrDefault(x => x.id == t)?.Name).ToList(),
					["researching"] = p.currentlyResearchedTech == null ? null : gameData.techs.FirstOrDefault(t => t.id == p.currentlyResearchedTech)?.Name,
					["era"] = p.EraIndex(),
					["government"] = p.government?.name,
					["score"] = p.defeated ? 0 : ScoreVictory.ComputeTurnScore(p, gameData),
					["cities"] = p.cities.Count,
					["units"] = p.units.Count,
					["military"] = p.units.Count(u => u.unitType.attack > 0 && !u.unitType.isWorker && !u.unitType.isSettler),
					["defeated"] = p.defeated,
				}).ToList(),
			});
		}
		void WriteMap() {
			if (string.IsNullOrEmpty(mapDir) || stateRun != "main") {
				return;
			}
			Directory.CreateDirectory(mapDir);
			GameMap map = gameData.map;
			List<string> terrainKeys = gameData.terrainTypes.Select(t => t.Key).ToList();
			File.WriteAllText(Path.Combine(mapDir, $"game-{stateGame}-seed-{stateSeed}.json"), JsonSerializer.Serialize(new Dictionary<string, object> {
				["game"] = stateGame,
				["seed"] = stateSeed,
				["run"] = stateRun,
				["width"] = map.numTilesWide,
				["height"] = map.numTilesTall,
				["wrapX"] = map.wrapHorizontally,
				["wrapY"] = map.wrapVertically,
				["terrainKeys"] = terrainKeys,
				["terrain"] = map.tiles.Select(t => terrainKeys.IndexOf((t.overlayTerrainType != TerrainType.NONE ? t.overlayTerrainType : t.baseTerrainType).Key)).ToList(),
				["civs"] = civs.Select(p => new Dictionary<string, object> {
					["name"] = p.civilization.name,
					["ai"] = p.aiType.ToString(),
					["trial"] = trialCivs.Contains(p),
				}).ToList(),
				["frames"] = mapFrames,
			}));
		}
		Dictionary<Player, int> firstCapture = civs.ToDictionary(p => p, _ => turns);
		Dictionary<Player, List<int>> cityStateCaptures = civs.ToDictionary(p => p, _ => new List<int>());
		Dictionary<Player, int> civCaptures = civs.ToDictionary(p => p, _ => 0);
		Dictionary<Player, int> retaken = civs.ToDictionary(p => p, _ => 0);
		// Each city's owners so far.
		Dictionary<ID, HashSet<Player>> heldBy = new();
		Dictionary<Player, int> wars = civs.ToDictionary(p => p, _ => 0);
		Dictionary<Player, int> warTurns = civs.ToDictionary(p => p, _ => 0);
		Dictionary<Player, int> attacks = civs.ToDictionary(p => p, _ => 0);
		Dictionary<Player, int> attackWins = civs.ToDictionary(p => p, _ => 0);
		Dictionary<Player, int> kills = civs.ToDictionary(p => p, _ => 0);
		Dictionary<Player, int> unitsLost = civs.ToDictionary(p => p, _ => 0);
		Dictionary<Player, int> shipKills = civs.ToDictionary(p => p, _ => 0);
		Dictionary<Player, int> workersLost = civs.ToDictionary(p => p, _ => 0);
		Dictionary<Player, int> workersCaptured = civs.ToDictionary(p => p, _ => 0);
		Dictionary<Player, int> workersLostOutside = civs.ToDictionary(p => p, _ => 0);
		Dictionary<Player, int> cityStateAttacks = civs.ToDictionary(p => p, _ => 0);
		Dictionary<Player, int> kingAttacks = civs.ToDictionary(p => p, _ => 0);
		void Add(Dictionary<Player, int> counts, Player p) {
			if (p != null && counts.ContainsKey(p)) {
				++counts[p];
			}
		}
		bool listWars = Setting("C7_TRIAL_WARS", 0) != 0;
		List<WarRecord> warRecords = new();
		WarRecord OpenWar(Player a, Player b) => warRecords.LastOrDefault(w => w.end < 0 && w.Between(a, b));
		static bool AtWarWith(Player a, Player b) => a.playerRelationships.TryGetValue(b.id, out PlayerRelationship r) && r.AtWar();
		AiExperiments.onWarDeclared = (aggressor, defender) => {
			Add(wars, aggressor);
			if (civs.Contains(aggressor) && civs.Contains(defender)) {
				// Peace made and war declared again within one round of
				// turns, before the check at the end of the round saw the
				// peace.
				if (OpenWar(aggressor, defender) is WarRecord old) {
					old.end = gameData.turn;
					old.renewed = true;
				}
				HashSet<int> land = aggressor.cities.Select(c => c.location.continent).ToHashSet();
				warRecords.Add(new WarRecord {
					aggressor = aggressor,
					defender = defender,
					start = gameData.turn,
					overseas = !defender.cities.Any(c => land.Contains(c.location.continent)),
					via = DeclaredBy() + (TotalWar.On(aggressor) && TotalWar.Victim(aggressor) == defender ? "(total-war)" : ""),
				});
			}
		};
		Dictionary<Player, int> rushes = civs.ToDictionary(p => p, _ => 0);
		Dictionary<Player, int> rushGold = civs.ToDictionary(p => p, _ => 0);
		Dictionary<(Player, AiExperiments.Flight), int> flights = new();
		AiExperiments.onFlight = (p, kind) => flights[(p, kind)] = flights.GetValueOrDefault((p, kind)) + 1;
		AiExperiments.onHurry = (city, gold) => {
			if (rushes.ContainsKey(city.owner)) {
				++rushes[city.owner];
				rushGold[city.owner] += gold;
			}
		};
		Dictionary<Player, int> techsBought = civs.ToDictionary(p => p, _ => 0);
		AiExperiments.onTechsBought = (buyer, n) => {
			if (techsBought.ContainsKey(buyer)) {
				techsBought[buyer] += n;
			}
		};
		Dictionary<Player, int> marketBought = civs.ToDictionary(p => p, _ => 0);
		Dictionary<Player, int> marketGold = civs.ToDictionary(p => p, _ => 0);
		Staging.onBuy = (buyer, _, gold) => {
			if (marketBought.ContainsKey(buyer)) {
				++marketBought[buyer];
				marketGold[buyer] += gold;
			}
		};
		Dictionary<Player, int> tideCities = civs.ToDictionary(p => p, _ => 0);
		Dictionary<Player, int> drowned = civs.ToDictionary(p => p, _ => 0);
		RisingTide.onCityDrowned = city => Add(tideCities, city.owner);
		RisingTide.onUnitDrowned = unit => Add(drowned, unit.owner);
		Dictionary<Player, int> rops = civs.ToDictionary(p => p, _ => 0);
		RightOfPassageAI.onSigned = (asker, partner) => {
			Add(rops, asker);
			Add(rops, partner);
		};
		AiExperiments.onUnitTaken = (unit, taker) => {
			if (AiExperiments.IsCaptive(unit)) {
				Add(workersCaptured, taker);
			}
			if (unit.unitType.isWorker) {
				Add(workersLost, unit.owner);
				if (unit.location.OwningPlayer() != unit.owner) {
					Add(workersLostOutside, unit.owner);
				}
			}
		};
		Dictionary<Player, int> riverAttacks = civs.ToDictionary(p => p, _ => 0);
		Dictionary<Player, int> barbKills = civs.ToDictionary(p => p, _ => 0);
		AiExperiments.onCombat = (attacker, defender, result) => {
			Add(attacks, attacker.owner);
			if (Tile.IsTileValid(attacker.location) && Tile.IsTileValid(defender.location)
					&& C7Engine.AI.UnitAI.CombatAI.CrossesRiver(attacker.location, defender.location)) {
				Add(riverAttacks, attacker.owner);
			}
			if (Tile.IsTileValid(attacker.location) && attacker.owner.units.Any(u => u.unitType.isKing && Tile.IsTileValid(u.location)
					&& u.location.DistanceTo(attacker.location) <= 1)) {
				Add(kingAttacks, attacker.owner);
			}
			if (attacker.owner.isCityStates && attacker.location.cityAtTile != null) {
				Add(cityStateAttacks, defender.owner);
			}
			if (result == CombatResult.DefenderKilled && defender.owner.isBarbarians) {
				Add(barbKills, attacker.owner);
			}
			if (result == CombatResult.DefenderKilled && defender.unitType.isWorker) {
				Add(workersLost, defender.owner);
			}
			if (OpenWar(attacker.owner, defender.owner) is WarRecord war) {
				++war.attacks;
			}
			if (result == CombatResult.DefenderKilled || result == CombatResult.DefenderRetreated) {
				Add(attackWins, attacker.owner);
			}
			if (result == CombatResult.DefenderKilled) {
				Add(kills, attacker.owner);
				Add(unitsLost, defender.owner);
				if (defender.IsWaterUnit()) {
					Add(shipKills, attacker.owner);
				}
			} else if (result == CombatResult.AttackerKilled) {
				Add(kills, defender.owner);
				Add(unitsLost, attacker.owner);
				if (attacker.IsWaterUnit()) {
					Add(shipKills, defender.owner);
				}
			}
		};
		Dictionary<Player, int> flipsIn = civs.ToDictionary(p => p, _ => 0);
		Dictionary<Player, int> flipsOut = civs.ToDictionary(p => p, _ => 0);
		bool listFlips = Setting("C7_TRIAL_FLIPS", 0) != 0;
		bool listTide = Setting("C7_TRIAL_TIDE", 0) != 0;
		AiExperiments.onCultureFlip = (city, from, c) => {
			Add(flipsIn, city.owner);
			Add(flipsOut, from);
			if (listFlips) {
				flipLines.Add($"flip turn {gameData.turn}: {city.name} size {city.residents.Count} {from.civilization.name} -> {city.owner.civilization.name}"
					+ $" F={c.foreigners} T={c.tiles} Cc={c.memoryFactor} H={c.moodFactor} culture={c.otherCulture}/{c.ownerCulture}={c.cultureRatio:0.00} owner cities={from.cities.Count} G={c.garrison} d={c.distanceRatio:0.00} p={c.probability:0.0000}");
			}
		};
		Dictionary<Player, HashSet<ID>> leaders = civs.ToDictionary(p => p, _ => new HashSet<ID>());
		Dictionary<Player, HashSet<ID>> armies = civs.ToDictionary(p => p, _ => new HashSet<ID>());
		Dictionary<Player, int> armyCaptures = civs.ToDictionary(p => p, _ => 0);
		Dictionary<Player, int> freeCaptures = civs.ToDictionary(p => p, _ => 0);
		Dictionary<Player, int> fellTurn = civs.ToDictionary(p => p, _ => turns);
		Dictionary<Player, int> razed = civs.ToDictionary(p => p, _ => 0);
		Dictionary<Player, int> eliminated = civs.ToDictionary(p => p, _ => 0);
		// Last turn's tallies and wars, to tell what this turn's captures,
		// razings and downfalls were.
		Dictionary<Player, int> lastEngineCaptures = civs.ToDictionary(p => p, _ => 0);
		Dictionary<Player, int> lastCaptured = civs.ToDictionary(p => p, _ => 0);
		Dictionary<Player, int> lastFlipsIn = civs.ToDictionary(p => p, _ => 0);
		Dictionary<Player, HashSet<Player>> lastWars = civs.ToDictionary(p => p, _ => new HashSet<Player>());
		void CountRazingsAndDownfalls(int turn) {
			Dictionary<Player, int> tookThisTurn = new();
			foreach (Player p in civs) {
				// The engine counts every city taken, destroyed or not; the
				// tally above counts those that changed hands (flips too).
				int engineTook = p.citiesCaptured - lastEngineCaptures[p];
				int handedOver = (captured[p] - lastCaptured[p]) - (flipsIn[p] - lastFlipsIn[p]);
				razed[p] += Math.Max(0, engineTook - handedOver);
				tookThisTurn[p] = engineTook;
				lastEngineCaptures[p] = p.citiesCaptured;
				lastCaptured[p] = captured[p];
				lastFlipsIn[p] = flipsIn[p];
			}
			foreach (Player fallen in civs.Where(c => c.defeated && fellTurn[c] == turns)) {
				Player killer = civs.FirstOrDefault(c => c != fallen && tookThisTurn[c] > 0 && lastWars[c].Contains(fallen));
				if (killer != null) {
					++eliminated[killer];
				}
			}
			foreach (Player p in civs) {
				lastWars[p] = civs.Where(o => o != p && !o.defeated && AtWarWith(p, o)).ToHashSet();
			}
		}
		void CountCaptures() {
			foreach (Player p in civs) {
				foreach (MapUnit u in p.units) {
					if (u.IsLeader()) {
						leaders[p].Add(u.id);
					} else if (u.IsArmy()) {
						armies[p].Add(u.id);
					}
				}
			}
			foreach (City city in gameData.cities) {
				if (cityOwners.TryGetValue(city.id, out Player before) && before != city.owner) {
					if (OpenWar(before, city.owner) is WarRecord war) {
						++war.captures;
					}
					if (captured.ContainsKey(city.owner)) {
						++captured[city.owner];
						firstCapture[city.owner] = Math.Min(firstCapture[city.owner], gameData.turn);
						if (!before.IsIndependent) {
							++civCaptures[city.owner];
							if (heldBy.TryGetValue(city.id, out HashSet<Player> held) && held.Contains(city.owner)) {
								++retaken[city.owner];
							}
						}
						if (before.IsIndependent) {
							++freeCaptures[city.owner];
							if (before.isCityStates) {
								cityStateCaptures[city.owner].Add(gameData.turn);
							}
						}
						if (city.location.unitsOnTile.Any(u => u.IsArmy() && u.owner == city.owner)) {
							++armyCaptures[city.owner];
						}
					}
					if (lost.ContainsKey(before)) {
						++lost[before];
					}
				}
				cityOwners[city.id] = city.owner;
				if (!heldBy.TryGetValue(city.id, out HashSet<Player> owners)) {
					heldBy[city.id] = owners = new();
				}
				owners.Add(city.owner);
			}
		}

		WonderTracker wonders = new();

		// A game can end during the AIs' turns, by a victory or by the
		// destruction of the civ being observed, and then no turn starts
		// again.
		void WaitForTurnOrGameOver() {
			while (EngineWaits.WaitForMessageToUI<MessageToUI>() is not MsgStartTurn && !gameData.gameOver) {
			}
		}

		try {
			TurnHandling.OnBeginTurn();
			TurnHandling.InitTurnData();
			Task firstTurn = TurnHandling.AdvanceTurn();
			EngineWaits.WaitForStartTurnMessage(_ => { });
			await firstTurn;
			MapFrame(0);
			for (int turn = 0; turn < turns && !gameData.gameOver; ++turn) {
				new MsgEndTurn { turn = gameData.turn }.send();
				WaitForTurnOrGameOver();
				CountCaptures();
				CountRazingsAndDownfalls(turn + 1);
				wonders.Update(gameData);
				RecordDevelopment(turn + 1);
				LogState(turn + 1);
				if ((turn + 1) % mapEvery == 0 || turn + 1 == turns || gameData.gameOver) {
					MapFrame(turn + 1);
				}
				progressTurn = turn + 1;
				WriteProgress(false);
				if (listTide && RisingTide.IsOn(gameData)) {
					TraceTide(gameData, civs);
				}
				foreach (Player p in civs) {
					if (p.defeated && fellTurn[p] == turns) {
						fellTurn[p] = turn + 1;
					}
				}
				foreach (Player p in civs) {
					if (!p.defeated && civs.Any(o => o != p && !o.defeated && p.playerRelationships.TryGetValue(o.id, out PlayerRelationship r) && r.AtWar())) {
						++warTurns[p];
					}
				}
				foreach (WarRecord w in warRecords) {
					if (w.end < 0 && (w.aggressor.defeated || w.defender.defeated || !AtWarWith(w.aggressor, w.defender))) {
						w.end = gameData.turn;
					}
				}
			}
			foreach (WarRecord w in listWars ? warRecords : []) {
				warLines.Add($"war turn {w.start}: {w.aggressor.civilization.name} -> {w.defender.civilization.name}"
					+ $"{(w.overseas ? " overseas" : "")} via={w.via} attacks={w.attacks} captures={w.captures} "
					+ (w.end < 0 ? "ongoing" : $"ended turn {w.end}{(w.renewed ? " (peace, then war again within the round)" : w.defender.defeated ? " (defender destroyed)" : w.aggressor.defeated ? " (aggressor destroyed)" : "")}"));
			}
		} finally {
			WriteMap();
			gameData.observerMode = false;
			AiExperiments.onWarDeclared = null;
			C7Engine.AI.AiExperiments.onTechSold = null;
			AiExperiments.onCombat = null;
			AiExperiments.onHurry = null;
			AiExperiments.onFlight = null;
			AiExperiments.onTechsBought = null;
			AiExperiments.onCultureFlip = null;
			AiExperiments.onUnitTaken = null;
			RightOfPassageAI.onSigned = null;
			Staging.onBuy = null;
			RisingTide.onCityDrowned = null;
			RisingTide.onUnitDrowned = null;
		}

		Dictionary<Player, int> land = civs.ToDictionary(p => p, _ => 0);
		foreach (Tile t in gameData.map.tiles) {
			if (t.OwningPlayer() is Player owner && land.ContainsKey(owner)) {
				++land[owner];
			}
		}

		double FinalScore(Player p) => p.defeated ? 0 : ScoreVictory.ComputeTurnScore(p, gameData);

		Measures Measure(Player p) {
			Measures m = new();
			int i = 0;
			m.values[i++] = p.defeated ? 0 : ScoreVictory.ComputeTurnScore(p, gameData);
			m.values[i++] = p.cities.Count;
			m.values[i++] = p.cities.Sum(c => c.residents.Count);
			m.values[i++] = land[p];
			m.values[i++] = p.knownTechs.Count;
			m.values[i++] = p.cities.Sum(c => c.constructed_buildings.Count(b => b.building.IsGreatWonder()));
			m.values[i++] = p.units.Where(u => u.IsLandUnit() && u.unitType.attack > 0).Sum(u => u.unitType.attack + u.unitType.defense);
			m.values[i++] = captured[p];
			m.values[i++] = lost[p];
			m.values[i++] = p.defeated ? 0 : 1;
			m.values[i++] = p.gold;
			m.values[i++] = p.cities.Sum(c => c.constructed_buildings.Count(b => !b.building.IsGreatWonder() && !b.building.isSmallWonder));
			m.values[i++] = p.MaintenanceCosts();
			m.values[i++] = p.units.Count;
			m.values[i++] = wonders.started.GetValueOrDefault(p);
			m.values[i++] = wonders.lost.GetValueOrDefault(p);
			m.values[i++] = wonders.lostShields.GetValueOrDefault(p);
			m.values[i++] = wonders.cityTurns.GetValueOrDefault(p);
			Development d = development[p];
			m.values[i++] = d.city5Turn;
			m.values[i++] = d.city10Turn;
			m.values[i++] = d.midTechs;
			m.values[i++] = d.midCities;
			m.values[i++] = d.midCitizens;
			m.values[i++] = d.anarchy;
			m.values[i++] = d.despotism;
			m.values[i++] = d.disorder;
			m.values[i++] = p.defeated ? 0 : p.CalculateGoldPerTurn();
			m.values[i++] = p.defeated ? 0 : p.BeakersPerTurn();
			int worked = 0, unimproved = 0;
			foreach (City c in p.cities) {
				foreach (CityResident r in c.residents) {
					if (r.tileWorked != null && r.tileWorked != Tile.NONE) {
						++worked;
						if (!r.tileWorked.overlays.HasBeenImproved()) {
							++unimproved;
						}
					}
				}
			}
			m.values[i++] = worked == 0 ? 0 : 100.0 * unimproved / worked;
			m.values[i++] = wars[p];
			m.values[i++] = warTurns[p];
			m.values[i++] = attacks[p];
			m.values[i++] = attackWins[p];
			m.values[i++] = kills[p];
			m.values[i++] = unitsLost[p];
			m.values[i++] = firstCapture[p];
			m.values[i++] = p.units.Count(u => u.IsLandUnit() && !u.IsArmy() && u.IsElite());
			m.values[i++] = leaders[p].Count;
			m.values[i++] = armies[p].Count;
			m.values[i++] = p.hasVictoriousArmy ? 1 : 0;
			m.values[i++] = armies[p].Count(id => !p.units.Any(u => u.id == id));
			m.values[i++] = armyCaptures[p];
			m.values[i++] = rushes[p];
			m.values[i++] = rushGold[p];
			m.values[i++] = rops[p];
			m.values[i++] = p.units.Count(u => C7Engine.AI.UnitAI.NavalAI.IsWarship(u) || u.unitType.flags.Contains(C7GameData.Save.SaveUnitPrototype.Flag.AINavalPower));
			m.values[i++] = shipKills[p];
			foreach (AiExperiments.Flight kind in new[] { AiExperiments.Flight.Bombing, AiExperiments.Flight.Airlift, AiExperiments.Flight.Drop }) {
				m.values[i++] = flights.GetValueOrDefault((p, kind));
			}
			m.values[i++] = gameData.map.tiles.Count(t => t.OwningPlayer() == p && t.HasFortress());
			m.values[i++] = gameData.map.tiles.Count(t => !t.HasCity() && t.unitsOnTile.Any(u => u.owner == p) && Civ3Chokepoints.Is(gameData.map, t));
			m.values[i++] = p.tileKnowledge.knownTiles.Count;
			m.values[i++] = p.cities.Count(c => c.Airport() != null);
			m.values[i++] = p.units.Count(u => u.unitType.flags.Contains(C7GameData.Save.SaveUnitPrototype.Flag.AIAirTransport) || u.unitType.actions.Contains(UnitAction.Airdrop));
			m.values[i++] = flipsIn[p];
			m.values[i++] = flipsOut[p];
			m.values[i++] = p.cities.Count(c => gameData.cities.Any(o => o != c && o.location.DistanceTo(c.location) <= 2));
			m.values[i++] = d.mobilized;
			m.values[i++] = marketBought[p];
			m.values[i++] = marketGold[p];
			m.values[i++] = freeCaptures[p];
			m.values[i++] = p.defeated ? fellTurn[p] : gameData.turn;
			m.values[i++] = gameData.turn;
			m.values[i++] = tideCities[p];
			m.values[i++] = drowned[p];
			m.values[i++] = d.deathTurn;
			m.values[i++] = HallOfFame.ScoreOf(gameData, p);
			m.values[i++] = gameData.winner == p ? 1 : 0;
			m.values[i++] = p.defeated ? 0 : gameData.GetTradeNetwork().ConnectedCityStates(p).Count;
			m.values[i++] = d.midCityStates;
			m.values[i++] = d.cityStateGold;
			m.values[i++] = workersLost[p];
			m.values[i++] = workersLostOutside[p];
			m.values[i++] = d.workerTurnsOut;
			m.values[i++] = d.workerTurnsOutAlone;
			m.values[i++] = cityStateAttacks[p];
			m.values[i++] = kingAttacks[p];
			List<City> cityStates = gameData.cities.Where(c => CityStateTrade.IsCityState(c)).ToList();
			m.values[i++] = cityStates.Count == 0 ? 0 : cityStates.Average(c => c.residents.Count);
			m.values[i++] = cityStates.Count == 0 ? 0 : cityStates.Average(CityStates.Specialists);
			HashSet<City> partners = p.defeated ? [] : gameData.GetTradeNetwork().ConnectedCityStates(p);
			m.values[i++] = partners.Count == 0 ? 0 : partners.Average(c => c.residents.Count);
			m.values[i++] = cityStateCaptures[p].Count > 0 ? cityStateCaptures[p][0] : turns;
			m.values[i++] = cityStateCaptures[p].Count > 1 ? cityStateCaptures[p][1] : turns;
			m.values[i++] = civCaptures[p];
			m.values[i++] = retaken[p];
			m.values[i++] = warRecords.Count(w => w.aggressor == p && w.attacks > 0);
			m.values[i++] = warRecords.Count(w => w.aggressor == p && w.captures > 0);
			m.values[i++] = p.cities.Count(c => c.constructed_buildings.Any(b => b.building.providesVeteranGroundUnits));
			List<MapUnit> landFighters = p.units.Where(u => u.IsLandUnit() && u.unitType.attack + u.unitType.defense > 0 && !u.unitType.isKing && !u.unitType.isWorker).ToList();
			m.values[i++] = landFighters.Count == 0 ? 0 : 100.0 * landFighters.Count(u => u.experienceLevel.baseHitPoints > gameData.defaultExperienceLevel.baseHitPoints) / landFighters.Count;
			m.values[i++] = p.units.Count(u => u.IsLandUnit() && u.unitType.bombard > 0 && u.unitType.attack == 0);
			m.values[i++] = riverAttacks[p];
			List<int> contactTurns = civs.Where(o => o != p).Select(o => p.playerRelationships.TryGetValue(o.id, out PlayerRelationship r)
				&& r.firstContactTurn >= 0 ? r.firstContactTurn : turns).ToList();
			m.values[i++] = contactTurns.Count(t => t < turns);
			m.values[i++] = contactTurns.Count == 0 ? 0 : contactTurns.Average();
			m.values[i++] = barbKills[p];
			m.values[i++] = p.units.Count(u => u.IsLandUnit() && StockWarPlotting.IsDefensive(u));
			m.values[i++] = p.units.Count(u => u.IsLandUnit() && StockWarPlotting.IsOffensive(u));
			int rank = 1 + civs.Count(o => o != p && FinalScore(o) > FinalScore(p));
			m.values[i++] = rank;
			m.values[i++] = rank == 1 ? 1 : 0;
			m.values[i++] = plans[p];
			m.values[i++] = p.IsAdvancedAi && !p.defeated
				? C7Engine.AI.Advanced.PolicyReview.Briefing(p, gameData, C7Engine.AI.Advanced.PolicyReview.Snapshot(p, gameData)).Length / 4.0 : 0;
			m.values[i++] = development[p].steamTurn;
			m.values[i++] = development[p].philTurn;
			m.values[i++] = techsBought[p];
			m.values[i++] = p.cities.Count(c => c.residents.Count >= 7);
			m.values[i++] = p.cities.Count(c => c.residents.Count >= 12);
			m.values[i++] = razed[p];
			m.values[i++] = eliminated[p];
			m.values[i++] = workersCaptured[p];
			m.values[i++] = d.govTurn;
			m.values[i++] = d.cities50;
			m.values[i++] = d.cities100;
			m.values[i++] = d.techs100;
			m.values[i++] = d.workersPerCity100;
			m.values[i++] = d.techGold;
			m.values[i++] = 10.0 * kills[p] / Math.Max(1, unitsLost[p]);
			m.values[i++] = p.gamePhase is { firstWarTurn: >= 0 } phaseState ? phaseState.firstWarTurn : turns;
			m.values[i++] = p.government?.name == "Republic" ? 1 : 0;
			m.values[i++] = d.cities150;
			m.values[i++] = d.cities200;
			m.values[i++] = d.city20Turn;
			return m;
		}

		if (stateRun == "main") {
			govNames = civs.Select(p => new Dictionary<string, object> {
				["civ"] = p.civilization.name,
				["trial"] = trialCivs.Contains(p),
				["govName"] = p.government?.name,
				["ruleUse"] = C7Engine.AI.Advanced.RuleWeights.UseOf(p).ToDictionary(kv => kv.Key, kv => kv.Value),
			}).ToList();
		}
		List<Measures> trial = civs.Where(trialCivs.Contains).Select(Measure).ToList();
		List<Measures> others = trialHalf < 0 ? trial : civs.Where(p => !trialCivs.Contains(p)).Select(Measure).ToList();
		return (trial, others, civs.Average(p => p.knownTechs.Count), wonders, trialCivs);
	}
}
