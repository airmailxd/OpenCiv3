using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using C7Engine;
using C7Engine.AI;
using C7Engine.AI.Advanced;
using C7Engine.Lua;
using C7GameData;
using C7GameData.Save;
using EngineTests.Utils;

namespace AiLadder;

// Plays one headless game: one Advanced AI civ against Standard AIs, until
// somebody wins (the turn limit, Civ3's 540 turns, gives it to the best
// score). Nothing is shown and no window opens.
//
//   AiLadder --advanced Monarch --standard Chieftain --seed 1 --out results.jsonl
//
//   --advanced LEVEL   the level the Advanced AI plays at (see AiBonuses)
//   --standard LEVEL   the game's level, which the Standard AIs play at
//   --seed N           the map's seed; it also picks the Advanced civ, its
//                      place among the starts and (unless --map) the landform
//   --dice N           the same map and civs with other dice from the first
//                      turn on, for each N above 0
//   --map NAME         Pangaea, Continents or Archipelago (default: Pangaea
//                      on even seeds, Continents on odd ones)
//   --water N          60, 70 (default) or 80 percent water
//   --world NAME       the rules' world size (default Standard)
//   --civs N           civs in the game (default: the world size's)
//   --scenario NAME    another game type (GameScenario: EternalWar, Qc, ...),
//                      under its own rules
//   --accelerated 0|1  accelerated production off or on, whatever the type's
//                      rules say
//   --victory A,B      more victory conditions: Regicide, MassRegicide,
//                      CityElimination, VictoryLocations, AllowWonderVictory
//   --turns N          stop after so many turns (default: the turn limit)
//   --out FILE         append the result, one JSON object, to this file
//   --state FILE       append every civ's state every --every turns (10)
//   --cities FILE      append each of the Advanced civ's cities, as often
//   --events FILE      append the Advanced civ's wars, captures and so on,
//                      and the units taken from it without a fight
//   --settlers FILE    append what each of its settlers is about, every turn
//   --soldiers FILE    append where each of its soldiers is, how hurt and on
//                      what errand, every turn
//   --workers FILE     append how many of its workers were at work, on their
//                      way or idle, every turn
//   --habits FILE      append how it does what the project owner found wanting
//                      in games against it: irrigation that brings nothing,
//                      towns with Barracks at work on siege engines, ships on
//                      lakes, how well the corrupt towns are built up, sites
//                      beside fresh water, and guards where no one can come (see
//                      LogHabits)
//   --fights FILE      append every fight the Advanced civ has with another
//   --threats FILE     append the soldiers it sees near its cities of civs at
//                      peace with it, and who plots a war on it, every turn
//   --check FILE       append every citizen and tile that don't agree on who
//                      works where
//   --save FILE        write the game as it ended, to a .json that the game
//                      loads like any other of its saves
//   --save-at T:FILE   also write it as it stands at turn T (several with
//                      a | between them)
//   --load FILE        go on from a game written so, instead of a new one
//                      (the seed, map and levels are the saved game's; give
//                      --seed too, for the results)
//   --tuning SPEC      the Advanced AI's knobs, "name=value,..."
//   --own SPEC         the same for the Advanced civ alone, where the others are
//                      Advanced AIs too (see --field)
//   --person N         the Advanced AI takes the Nth nearest rival for a person's:
//                      the rules it has against people hold (see
//                      Empire.AmongPeople)
//   --share SPEC       its share of its level's bonuses, "production=50,
//                      support=50,start=100,research=human" (or regent);
//                      "rules=human": content citizens, corruption, huts and so
//                      on as for a person, and "person": all of that and no
//                      bonus at all
//   --like FILE        play a game of Civ3 again from its first turn, from any
//                      save of it: the same map, civs, starts and level, with
//                      the Advanced AI in the person's seat (see Civ3Game)
//   --biq FILE         Civ3's rules, to read the save with (default: the
//                      installed game's conquests.biq)
//   --gift T:LIST      what things are worth: at turn T it gets a list such as
//                      "Swordsman*10,Library*4,gold*600,tech*1,contacts"
//                      (see Give)
//   --wonder NAME@A-B  and a wonder: its capital has it from turn B, and makes
//                      nothing from turn A until then
//   --golden T         its golden age starts at turn T
//   --compare T:FILE   how each city's citizens would work at turn T by the
//                      older rules and by CitizenPlanner
//   --field NAME       Standard (default) or Advanced: who the rivals are
//   --seat NAME        Advanced (default) or Standard: who plays the civ the
//                      results are about (Standard: to compare with)
//   --frames FILE      play as the game's window does, with 8 ms of the AIs' work
//                      a frame, and append for every turn how many frames it
//                      took and how long the longest were
//   --log FILE         the engine's log
//   --log-only A,B     only what these classes log
public static class Program {
	private static readonly Dictionary<string, string> options = new();

	private static string Option(string name, string fallback = null) => options.GetValueOrDefault(name, fallback);
	private static int Number(string name, int fallback) => int.TryParse(Option(name), out int n) ? n : fallback;

	public static async Task<int> Main(string[] args) {
		for (int i = 0; i < args.Length; i += 2) {
			if (!args[i].StartsWith("--") || i + 1 >= args.Length) {
				Console.Error.WriteLine($"Expected --name value, got {args[i]}");
				return 2;
			}
			options[args[i][2..]] = args[i + 1];
		}
		if (Option("log") is string logPath) {
			Serilog.Log.Logger = new Serilog.LoggerConfiguration().MinimumLevel.Debug()
				.WriteTo.Sink(new FileSink(logPath, Option("log-only")?.Split(','))).CreateLogger();
		}
		Stopwatch clock = Stopwatch.StartNew();
		Game game = new();
		Dictionary<string, object> result;
		int code = 0;
		try {
			result = await game.Play();
		} catch (Exception e) {
			// A game that broke is reported as such, never as won or lost.
			result = game.Describe();
			result["error"] = e.ToString();
			code = 1;
		}
		result["seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 1);
		result["memoryMB"] = Process.GetCurrentProcess().PeakWorkingSet64 / (1 << 20);
		string line = JsonSerializer.Serialize(result);
		if (Option("out") is string outPath) {
			File.AppendAllText(outPath, line + "\n");
		}
		Console.WriteLine(line);
		return code;
	}

	private sealed class FileSink(string path, string[] only) : Serilog.Core.ILogEventSink {
		private readonly StreamWriter writer = new(path) { AutoFlush = true };
		public void Emit(Serilog.Events.LogEvent e) {
			string source = e.Properties.TryGetValue("SourceContext", out var context) ? context.ToString().Trim('"').Split('.')[^1] : "";
			if (only != null && !only.Contains(source)) {
				return;
			}
			lock (writer) {
				writer.WriteLine($"{EngineStorage.gameData?.turn} {source}: {e.RenderMessage()}{(e.Exception == null ? "" : "\n" + e.Exception)}");
			}
		}
	}

	private sealed class Game {
		private int seed;
		private string landform;
		private Civ3Game like;
		private GameScenario scenario;
		private GameData gameData;
		private List<Player> civs = new();
		private Player advanced;
		private string victoryType;
		private readonly Dictionary<Player, int> captured = new(), lost = new(), kills = new(), unitsLost = new(), wars = new();
		private readonly Dictionary<ID, Player> cityOwners = new();
		private readonly Dictionary<string, object> milestones = new();
		private int firstCapture = -1;
		// The landmass the Advanced civ began on (its owner wants that one
		// dominated, 2026-12-28), and the turn the last rival city there fell.
		private int home = -1, homeCleared = -1, homeFirst = -1;

		public async Task<Dictionary<string, object>> Play() {
			if (Option("like") is string played) {
				like = new Civ3Game(played, Option("biq") ?? Path.Combine(QueryCiv3.Civ3Location.GetCiv3Path(), "Conquests", "conquests.biq"));
				options["seed"] = like.Seed.ToString();
				options.TryAdd("standard", like.Level);
				options.TryAdd("advanced", like.Level);
				options["map"] = like.Landform;
			}
			seed = Number("seed", 1);
			landform = Option("map") ?? (seed % 2 == 0 ? "Pangaea" : "Continents");
			scenario = Enum.Parse<GameScenario>(Option("scenario", "None"));
			GameMode.Config rules = new("civ3");
			GameMode mode = GameMode.Load(LuaDirectory(), GameSetup.RulesetDirFor(scenario) is string folder ? new("civ3", [], folder) : rules);
			AdvancedTuning.Override(Option("tuning"));
			AiBonuses.AdvancedShare = ParseShare(Option("share"));

			bool loaded = Option("load") != null;
			SaveGame save = loaded ? SaveGame.Load(Option("load"), icon => icon) : NewGame(GameSetup.LoadRulesFor(scenario, LuaDirectory(), rules) ?? mode.GetSave());
			new MsgSetAnimationsEnabled(false).send();
			EngineStorage.ProcessNextMessageToEngine();
			await CreateGame.createGame(save, _ => mode.behaviors);
			gameData = EngineStorage.gameData;
			gameData.observerMode = true;
			if (Option("frames") != null) {
				EngineStorage.frameBudget = TimeSpan.FromMilliseconds(8);
			}
			if (Number("dice", 0) is > 0 and int dice) {
				gameData.random = new GameRandom(seed + 1000003 * dice);
			}
			civs = gameData.players.Where(p => !p.IsIndependent).ToList();
			advanced = loaded && civs.Count(p => p.aiType == AiType.Advanced) == 1 ? civs.Find(p => p.aiType == AiType.Advanced) : civs[like != null ? 0 : seed / 2 % civs.Count];
			foreach (Player p in civs) {
				p.isHuman = false;
				// (The Advanced civ is saved as a person's, see WriteSave, and a
				// person has no war plans.)
				if (loaded && save.Players.Find(x => x.id == p.id) is SavePlayer saved) {
					AiSaveState.Restore(p, gameData, saved.ai);
				}
				if (!loaded) {
					p.aiType = Option(p == advanced ? "seat" : "field", p == advanced ? "Advanced" : "Standard") == "Advanced" ? AiType.Advanced : AiType.Standard;
				}
				captured[p] = lost[p] = kills[p] = unitsLost[p] = wars[p] = 0;
			}
			home = loaded ? advanced.cities.GroupBy(c => c.location.continent).MaxBy(g => g.Count())?.Key ?? -1 : advanced.units.Find(u => u.location != null && u.location.IsLand())?.location.continent ?? -1;
			if (!loaded) {
				gameData.advancedAiDifficulty = Level(gameData.difficulties, Option("advanced", "Monarch"));
			}
			if (Option("own") is string own) {
				advanced.advancedPolicy ??= new AdvancedPolicy();
				foreach (string[] knob in own.Split(',').Select(k => k.Split('='))) {
					advanced.advancedPolicy.knobs[knob[0].Trim()] = AdvancedTuning.Clamp(knob[0].Trim(), double.Parse(knob[1], System.Globalization.CultureInfo.InvariantCulture));
				}
			}
			if (Number("person", 0) is > 0 and int nth && Seat(advanced) is Tile seat) {
				Empire.takenForAPerson = civs.Where(p => p != advanced && !p.defeated && Seat(p) != null).OrderBy(p => Seat(p).continent == seat.continent ? 0 : 1)
					.ThenBy(p => Seat(p).DistanceTo(seat)).ElementAtOrDefault(nth - 1);
			}
			Watch();

			if (!loaded) {
				TurnHandling.OnBeginTurn();
				TurnHandling.InitTurnData();
				Task firstTurn = TurnHandling.AdvanceTurn();
				WaitForTurnOrGameOver();
				await firstTurn;
			}
			int turns = Number("turns", int.MaxValue);
			int every = Number("every", 10);
			for (int turn = loaded ? gameData.turn + 1 : 1; turn <= turns && !gameData.gameOver; ++turn) {
				new MsgEndTurn { turn = gameData.turn }.send();
				WaitForTurnOrGameOver();
				CountCaptures();
				LookAbout();
				CountMade();
				CheckCities();
				TryOutWonder(turn);
				Give(turn);
				if (Option("golden") == turn.ToString()) {
					advanced.StartGoldenAge(gameData, "To see what it would be worth.");
				}
				LogSettlers();
				LogSoldiers();
				LogWorkers();
				LogHabits(turn % every == 0 || gameData.gameOver);
				LogThreats();
				LogFrames();
				CheckWork(turn);
				if (turn % every == 0 || gameData.gameOver) {
					LogState();
					LogCities();
				}
				if (turn % 50 == 0) {
					milestones[turn.ToString()] = Milestone();
				}
				foreach (string saveAt in Option("save-at", "").Split('|')) {
					if (saveAt.Split(':', 2) is [string at, string file] && at == turn.ToString()) {
						WriteSave(file);
					}
				}
				if (Option("compare")?.Split(':', 2) is [string when, string table] && when == turn.ToString()) {
					ComparePlacements(table);
				}
			}
			if (Option("save") is string savePath) {
				WriteSave(savePath);
			}
			return Describe();
		}

		// Every city a civ lists must stand on its tile. One that didn't once
		// stopped games of Kings & Nomads, up to a hundred turns later.
		private void CheckCities() {
			foreach (Player p in gameData.players) {
				foreach (City c in p.cities) {
					if (c.location.cityAtTile != c || c.owner != p || !gameData.cities.Contains(c)) {
						throw new InvalidOperationException($"{p} lists {c} at {c.location}, which is {(c.location.cityAtTile == null ? "gone" : $"{c.location.cityAtTile} of {c.location.cityAtTile.owner}")}");
					}
				}
			}
		}

		// Where a civ lives, or stands on the first turn.
		private static Tile Seat(Player p) => (p.cities.Find(c => c.IsCapital()) ?? p.cities.FirstOrDefault())?.location ?? p.units.Find(u => u.location != null && u.location != Tile.NONE)?.location;

		// What a wonder would be worth: "NAME@FROM-TO" stands it in our capital
		// at turn TO, for all the shields the capital makes from turn FROM on.
		private void TryOutWonder(int turn) {
			if (Option("wonder")?.Split('@', 2) is not [string name, string when] || when.Split('-', 2) is not [string from, string to]
					|| (advanced.cities.Find(c => c.IsCapital()) ?? advanced.cities.FirstOrDefault()) is not City at) {
				return;
			}
			if (turn >= int.Parse(from) && turn < int.Parse(to)) {
				at.SetStoredShields(0);
			} else if (turn == int.Parse(to)) {
				at.AddBuilding(gameData.Buildings.Find(b => b.name == name) ?? throw new ArgumentException($"No wonder {name}"));
			}
		}

		// What things are worth to the Advanced civ: "T:Swordsman*10,Library*4,
		// gold*600,tech*1,shields*300" gives it those at turn T. Soldiers come in
		// the two towns nearest to a rival's, settlers and workers in the four
		// biggest, buildings in the biggest without them, a tech is the cheapest it
		// may learn next. "map" shows it the landmasses it lives on, "contacts"
		// introduces it to everyone there, and "world" to everyone. A resource
		// such as "Iron" turns up at its capital, joined to it by a road.
		private void Give(int turn) {
			if (Option("gift")?.Split(':', 2) is not [string when, string what] || when != turn.ToString()) {
				return;
			}
			List<City> rivals = civs.Where(p => p != advanced && !p.defeated).SelectMany(p => p.cities).ToList();
			HashSet<int> lands = advanced.cities.Select(c => c.location.continent).ToHashSet();
			int ToRival(City c) => rivals.Where(o => o.location.continent == c.location.continent).Select(o => o.location.DistanceTo(c.location)).DefaultIfEmpty(999).Min();
			foreach (string part in what.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
				string[] item = part.Split('*', 2);
				int count = item.Length > 1 ? int.Parse(item[1]) : 1;
				List<City> biggest = advanced.cities.OrderByDescending(c => c.residents.Count).ThenBy(c => c.id.ToString()).ToList();
				if (count <= 0 || biggest.Count == 0) {
					continue;
				}
				if (item[0] == "gold") {
					advanced.gold += count;
				} else if (item[0] == "map") {
					foreach (Tile t in gameData.map.tiles.Where(t => lands.Contains(t.continent))) {
						advanced.tileKnowledge.AddTileToKnown(t);
					}
				} else if (item[0] is "contacts" or "world") {
					foreach (Player p in rivals.Where(c => item[0] == "world" || lands.Contains(c.location.continent)).Select(c => c.owner).Distinct()) {
						advanced.EnsureRelationshipExists(p);
						p.EnsureRelationshipExists(advanced);
					}
				} else if (item[0] == "tech") {
					for (int i = 0; i < count; ++i) {
						Tech next = gameData.techs.Where(t => !advanced.knownTechs.Contains(t.id) && t.Prerequisites.All(p => advanced.knownTechs.Contains(p.id)))
							.OrderBy(t => t.Cost).ThenBy(t => t.id.ToString()).FirstOrDefault();
						if (next != null) {
							advanced.AcquireTech(gameData, next);
						}
					}
				} else if (item[0] == "shields") {
					foreach (City c in biggest) {
						c.SetStoredShields(c.shieldsStored + count / biggest.Count);
					}
				} else if (gameData.Resources.Find(r => r.Key == item[0]) is Resource resource) {
					Tile capital = (advanced.cities.Find(c => c.IsCapital()) ?? biggest[0]).location;
					foreach (Tile t in capital.GetTilesWithinRankDistance(1).Where(t => t != Tile.NONE && t.IsLand() && t.Resource == Resource.NONE && t.OwningPlayer() == advanced).Take(count)) {
						t.Resource = resource;
						t.overlays.Add(gameData.terrainImprovements.First(i => i.key == Tile.TileOverlays.ROAD));
					}
					gameData.InvalidateCachedTradeNetwork();
				} else if (gameData.unitPrototypes.Find(u => u.name == item[0]) is UnitPrototype unit) {
					List<City> towns = unit.attack + unit.defense + unit.bombard > 0 ? advanced.cities.OrderBy(ToRival).ThenBy(c => c.id.ToString()).Take(2).ToList() : biggest.Take(4).ToList();
					for (int i = 0; i < count; ++i) {
						towns[i % towns.Count].AddUnit(unit, gameData);
					}
				} else {
					Building building = gameData.Buildings.Find(b => b.name == item[0]) ?? throw new ArgumentException($"No unit or building {item[0]}");
					foreach (City c in biggest.Where(c => !c.constructed_buildings.Exists(b => b.building == building)).Take(count)) {
						c.AddBuilding(building);
					}
				}
			}
		}

		private static string LuaDirectory() {
			if (Option("lua") is string given) {
				return given;
			}
			for (DirectoryInfo dir = new(AppContext.BaseDirectory); dir != null; dir = dir.Parent) {
				foreach (string candidate in new[] { "Lua", Path.Combine("C7", "Lua") }) {
					string lua = Path.Combine(dir.FullName, candidate);
					if (Directory.Exists(Path.Combine(lua, "civ3"))) {
						return lua + Path.DirectorySeparatorChar;
					}
				}
			}
			throw new DirectoryNotFoundException("No C7/Lua folder above " + AppContext.BaseDirectory);
		}

		private static Difficulty Level(List<Difficulty> levels, string name) {
			return levels.Find(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase))
				?? throw new ArgumentException($"No level {name}: {string.Join(", ", levels.Select(d => d.Name))}");
		}

		private static AiBonuses.Share ParseShare(string spec) {
			// "standard": all that the Standard AI gets, as in a game.
			if (spec == "standard") {
				return null;
			}
			AiBonuses.Share share = AiBonuses.LadderShare;
			foreach (string part in (spec ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
				string[] kv = part.Split('=', 2);
				share = kv[0] switch {
					"production" => share with { Production = int.Parse(kv[1]) },
					"support" => share with { Support = int.Parse(kv[1]) },
					"start" => share with { StartUnits = int.Parse(kv[1]) },
					"research" => share with { HumanResearch = kv[1] == "human" },
					"rules" => share with { PersonsRules = kv[1] == "human" },
					"person" => new AiBonuses.Share { Production = 0, Support = 0, StartUnits = 0, HumanResearch = true, PersonsRules = true },
					_ => throw new ArgumentException($"Unknown share {part}"),
				};
			}
			return share;
		}

		private SaveGame NewGame(SaveGame save) {
			if (like != null) {
				like.SetUp(save, Level(save.Difficulties, Option("standard")));
				return save;
			}
			// (A type with world sizes of its own is played on its middle one.)
			WorldSize size = save.WorldSizes.Find(w => string.Equals(w.name, Option("world", "Standard"), StringComparison.OrdinalIgnoreCase)) ?? save.WorldSizes[save.WorldSizes.Count / 2];
			int count = Number("civs", scenario == GameScenario.KingsAndNomads ? GameSetup.KingsAndNomadsCivs(size.numberOfCivs) : size.numberOfCivs);
			WorldCharacteristics world = new(save) {
				landform = Enum.Parse<WorldCharacteristics.Landform>(landform),
				oceanCoverage = Number("water", 70) switch {
					60 => WorldCharacteristics.OceanCoverage.Percent_60,
					80 => WorldCharacteristics.OceanCoverage.Percent_80,
					_ => WorldCharacteristics.OceanCoverage.Percent_70,
				},
				age = WorldCharacteristics.Age.Billion_4,
				climate = WorldCharacteristics.Climate.Normal,
				temperature = WorldCharacteristics.Temperature.Temperate,
				barbarianActivity = BarbarianActivity.Roaming,
				worldSize = new WorldSize {
					name = size.name,
					width = size.width,
					height = size.height,
					numberOfCivs = count,
					distanceBetweenCivs = size.distanceBetweenCivs,
					techRate = size.techRate,
					optimalNumberOfCities = size.optimalNumberOfCities,
				},
				mapSeed = seed,
			};
			// A new game's usual victories, and Civ3's turn limit, so that
			// every game has a winner.
			VictoryConditions victories = GameSetup.BundledRulesFor(scenario) != null ? save.VictoryConditions : VictoryConditions.NewGameDefaults();
			victories.UseTurnLimit = true;
			foreach (string name in Option("victory", "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
				(typeof(VictoryConditions).GetProperty(name) ?? throw new ArgumentException($"No victory condition {name}")).SetValue(victories, true);
			}
			List<Civilization> playable = save.Civilizations.Where(c => !c.IsIndependent).ToList();
			new GameSetup {
				playerCivilization = playable[new Random(seed).Next(playable.Count)],
				difficulty = Level(save.Difficulties, Option("standard", "Monarch")),
				worldCharacteristics = world,
				opponents = Enumerable.Repeat(new SelectedOpponent { isRandom = true }, count - 1).ToList(),
				victoryConditions = victories,
				acceleratedProduction = Option("accelerated") is string fast ? fast == "1" : null,
				scenario = scenario,
			}.Populate(save);
			return save;
		}

		// Processes the engine's messages until the next turn begins or the
		// game is over. The engine can stop for good when a victory comes in
		// the middle of a turn, so the end of the game is looked for too.
		private void WaitForTurnOrGameOver() {
			while (true) {
				MessageToUI message = Option("frames") != null ? NextByFrames()
					: EngineWaits.WaitForMessageToUI<MessageToUI>(timeout: TimeSpan.FromMinutes(20), idleTimeout: TimeSpan.FromMinutes(2));
				if (message is MsgVictory victory) {
					victoryType = victory.victory.Header();
				}
				if (EngineStorage.gameData.gameOver) {
					// The news of the victory may still be on its way.
					while (victoryType == null && EngineStorage.TryDequeueNextMessageToUI(out MessageToUI last)) {
						victoryType = (last as MsgVictory)?.victory.Header();
					}
					return;
				}
				if (message is MsgStartTurn) {
					return;
				}
			}
		}

		// How long the frames since the last turn took, in milliseconds: the
		// window stands still for as long as the longest.
		private readonly List<double> frames = new();

		private MessageToUI NextByFrames() {
			EngineFailures failures = EngineFailures.Watch();
			while (true) {
				if (EngineStorage.TryDequeueNextMessageToUI(out MessageToUI message)) {
					return message;
				}
				long began = Stopwatch.GetTimestamp();
				EngineStorage.ProcessNextMessageToEngine();
				frames.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
				failures.ThrowIfAny("playing by frames");
			}
		}

		private void LogFrames() {
			if (Option("frames") is string path && frames.Count > 0) {
				File.AppendAllText(path, JsonSerializer.Serialize(new Dictionary<string, object> {
					["seed"] = seed,
					["turn"] = gameData.turn,
					["frames"] = frames.Count,
					["ms"] = Round(frames.Sum()),
					["longest"] = Round(frames.Max()),
					["over50"] = frames.Count(f => f > 50),
					["over200"] = frames.Count(f => f > 200),
					["over1000"] = frames.Count(f => f > 1000),
				}) + "\n");
				frames.Clear();
			}
		}

		// Tells what happens to the Advanced civ, for --events.
		private void Event(string kind, string text, object near = null) {
			if (Option("events") is string path) {
				Dictionary<string, object> row = new() { ["seed"] = seed, ["turn"] = gameData.turn, ["kind"] = kind, ["text"] = text };
				if (near != null) {
					row["near"] = near;
				}
				File.AppendAllText(path, JsonSerializer.Serialize(row) + "\n");
			}
		}

		// The soldiers of each civ that we saw within three tiles of each of
		// the Advanced civ's cities, over the last turns: what warning there
		// was of an attack.
		private const int TurnsOfWarning = 6;
		private readonly Dictionary<ID, List<Dictionary<Player, int>>> soldiersSeen = new();

		private void LookAbout() {
			if (Option("events") == null) {
				return;
			}
			foreach (City city in advanced.cities) {
				Dictionary<Player, int> seen = new();
				foreach (Tile t in city.location.GetTilesWithinRankDistance(3)) {
					if (t == Tile.NONE || t.unitsOnTile.Count == 0 || t.unitsOnTile[0].owner == advanced || !AIFogOfWar.SeesUnitsOn(advanced, t)) {
						continue;
					}
					foreach (MapUnit u in t.unitsOnTile.Where(u => u.IsLandUnit() && u.unitType.attack > 1 && !u.IsLoaded())) {
						seen[u.owner] = seen.GetValueOrDefault(u.owner) + 1;
					}
				}
				if (!soldiersSeen.TryGetValue(city.id, out List<Dictionary<Player, int>> turns)) {
					soldiersSeen[city.id] = turns = new();
				}
				turns.Add(seen);
				if (turns.Count > TurnsOfWarning) {
					turns.RemoveAt(0);
				}
			}
		}

		// Who brought the aggressor into the war, if anyone did.
		private string Cause(Player aggressor, Player defender) {
			foreach (Player p in civs.Where(p => p != aggressor && p != defender && !p.defeated)) {
				if (PlayerRelationship.TryGetRelationship(aggressor, p, out PlayerRelationship r) && r.multiTurnDeals.Any(d =>
						d.dealSubType == DealSubType.MilitaryAlliance && d.againstPlayer == defender.id && d.turnStartDeal == gameData.turn)) {
					return $", hired by {p.civilization.name}";
				}
			}
			foreach (Player p in civs.Where(p => p != aggressor && p != defender && !p.defeated)) {
				if (Pacts.HasDeal(aggressor, p, DealSubType.MutualProtectionPact) && PlayerRelationship.AtWar(defender, p)) {
					return $", by its pact with {p.civilization.name}";
				}
			}
			return "";
		}

		private void Watch() {
			AiExperiments.onWarDeclared = (aggressor, defender) => {
				if (wars.ContainsKey(aggressor)) {
					++wars[aggressor];
				}
				if (aggressor == advanced || defender == advanced) {
					Event("war", $"{aggressor.civilization.name} declares war on {defender.civilization.name}{Cause(aggressor, defender)}");
				}
			};
			AiExperiments.onCultureFlip = (city, from, chance) => {
				if (from == advanced || chance.to == advanced) {
					Event("flip", $"{city.name} (size {city.residents.Count}) from {from.civilization.name} to {chance.to.civilization.name}, {chance.probability:0.0%} a turn: base {chance.baseScore}, culture {chance.ownerCulture} v {chance.otherCulture}, garrison {chance.garrison}, range {chance.range}");
				}
			};
			AiExperiments.onUnitTaken = (unit, by) => {
				if (unit.owner == advanced && Option("events") is string path) {
					File.AppendAllText(path, JsonSerializer.Serialize(new Dictionary<string, object> {
						["seed"] = seed,
						["turn"] = gameData.turn,
						["kind"] = "taken",
						["text"] = $"{unit.unitType.name} by {by.civilization?.name}",
						["unit"] = unit.unitType.name,
						["ai"] = unit.currentAI?.GetType().Name,
						["errand"] = C7Engine.AI.Advanced.Conquest.ErrandOf(unit),
						["city"] = unit.location?.cityAtTile?.name,
						["land"] = unit.location?.OwningPlayer() is Player lord ? lord == advanced ? "ours" : "theirs" : "none",
						["with"] = unit.location?.unitsOnTile.Count(u => u.owner == advanced) ?? 0,
						["at"] = unit.location == null ? null : $"{unit.location.XCoordinate},{unit.location.YCoordinate}",
						["toOurs"] = unit.location == null || advanced.cities.Count == 0 ? -1 : advanced.cities.Min(c => c.location.DistanceTo(unit.location)),
						// How it stood when we ended our turn.
						["was"] = stood.GetValueOrDefault(unit.id),
					}) + "\n");
				}
			};
			AiExperiments.onSacked = (city, sack) => {
				if (city.owner == advanced) {
					string night = lastNight.GetValueOrDefault(city) ?? "new";
					++Nights(night)[1];
					Event("raid", $"{city.name} (size {city.residents.Count}), {night}: {sack.outcome} {sack.amount}");
				}
			};
			AiExperiments.onTurnPlayed = player => {
				if (player == advanced && (Option("events") ?? Option("state")) != null) {
					NoteExposed();
				}
			};
			AiExperiments.onFight = (_, _, odds) => lastFight = odds;
			AiExperiments.onCombat = (attacker, defender, result) => {
				Player winner = result == CombatResult.DefenderKilled ? attacker.owner : result == CombatResult.AttackerKilled ? defender.owner : null;
				Player loser = result == CombatResult.DefenderKilled ? defender.owner : result == CombatResult.AttackerKilled ? attacker.owner : null;
				if (winner != null && kills.ContainsKey(winner)) {
					++kills[winner];
				}
				if (loser != null && unitsLost.ContainsKey(loser)) {
					++unitsLost[loser];
				}
				LogFight(attacker, defender, result);
			};
		}

		// How the units that can't defend themselves stood at the end of our
		// last turn, and how many of each kind, and cities, anyone could have
		// walked up to and taken: soldiers of civs at war with us, or of any.
		private readonly Dictionary<ID, string> stood = new();
		private readonly Dictionary<ID, Tile> stoodAt = new();
		private Dictionary<string, int> bare = new();

		// The nights our towns stood there with and without a guard, by how many
		// turns off the first foreign soldier could be, and in how many of them
		// barbarians got in.
		private readonly SortedDictionary<string, int[]> nights = new(StringComparer.Ordinal);
		private readonly Dictionary<City, string> lastNight = new();
		private int[] Nights(string kind) => nights.TryGetValue(kind, out int[] n) ? n : nights[kind] = new int[2];

		private void NoteExposed() {
			foreach (City c in advanced.cities) {
				string kind = $"{(c.location.unitsOnTile.Exists(u => u.CanDefendOnLand()) ? "held" : "bare")}, {Math.Min(9, Garrisons.TurnsOff(advanced, c))} off";
				++Nights(lastNight[c] = kind)[0];
			}
			stood.Clear();
			bare = new();
			Conquest.Danger war = Conquest.Danger.ForWorkers(advanced), any = Conquest.Danger.OfStrangers(advanced);
			foreach (IGrouping<Tile, MapUnit> on in advanced.units.Where(u => u.location != null && u.location != Tile.NONE && u.IsLandUnit() && !u.IsLoaded()).GroupBy(u => u.location)) {
				List<MapUnit> helpless = on.Where(u => !u.CanDefendOnLand() && !u.IsArmy()).ToList(), guards = on.Where(u => u.CanDefendOnLand()).ToList();
				string from = war.Threatens(on.Key) ? "war" : any.Threatens(on.Key) ? "peace" : "none";
				foreach (MapUnit u in helpless) {
					stood[u.id] = $"{guards.Count} guards {guards.Sum(g => g.CompositeHitPoints())} hp, {from} {war.Attackers(on.Key)}, {(stoodAt.GetValueOrDefault(u.id) == on.Key ? "stayed" : "moved")} {u.movementPoints.remaining:0.0} left, {(on.Key.cityAtTile != null ? "city" : "open")}, {Conquest.ErrandOf(u) ?? u.currentAI?.GetType().Name ?? "none"}";
					if (guards.Count == 0 && from != "none") {
						string kind = (u.unitType.isWorker ? "workers" : u.unitType.isSettler ? "settlers" : u.unitType.bombard > 0 ? "guns" : "others") + (from == "war" ? "" : "InPeace");
						bare[kind] = bare.GetValueOrDefault(kind) + 1;
					}
				}
			}
			foreach (City c in advanced.cities.Where(c => !c.location.unitsOnTile.Exists(u => u.owner == advanced && u.CanDefendOnLand()))) {
				string kind = "cities" + (war.Threatens(c.location) ? "" : any.Threatens(c.location) ? "InPeace" : "Safe");
				bare[kind] = bare.GetValueOrDefault(kind) + 1;
			}
			stoodAt.Clear();
			foreach (MapUnit u in advanced.units) {
				stoodAt[u.id] = u.location;
			}
		}

		private AiExperiments.FightOdds lastFight;

		private void LogFight(MapUnit attacker, MapUnit defender, CombatResult result) {
			if (Option("fights") is not string path || (attacker.owner != advanced && defender.owner != advanced)) {
				return;
			}
			City city = defender.location?.cityAtTile;
			(MapUnit our, MapUnit their) = attacker.owner == advanced ? (attacker, defender) : (defender, attacker);
			int Near(Player p, Tile at) => at == null || p.cities.Count == 0 ? -1 : p.cities.Min(c => c.location.DistanceTo(at));
			Tile goal = C7Engine.AI.Advanced.Conquest.GoalOf(our);
			File.AppendAllText(path, JsonSerializer.Serialize(new Dictionary<string, object> {
				["seed"] = seed,
				["turn"] = gameData.turn,
				["ours"] = attacker.owner == advanced,
				["enemy"] = (attacker.owner == advanced ? defender : attacker).owner.civilization?.name,
				["unit"] = our.id.ToString(),
				["attacker"] = attacker.unitType.name,
				["defender"] = defender.unitType.name,
				["city"] = city?.name,
				["result"] = result.ToString(),
				// Our unit's errand, and how many of ours were with it.
				["ai"] = (attacker.owner == advanced ? attacker : defender).currentAI?.GetType().Name,
				["errand"] = C7Engine.AI.Advanced.Conquest.ErrandOf(attacker.owner == advanced ? attacker : defender),
				["with"] = (attacker.owner == advanced ? attacker : defender).location?.unitsOnTile.Count(u => u.owner == advanced) ?? 0,
				["land"] = defender.location?.OwningPlayer() is Player lord ? lord == advanced ? "ours" : "theirs" : "none",
				// Where it is, how far from our nearest city and the enemy's,
				// and from where it is going.
				["at"] = our.location == null ? null : $"{our.location.XCoordinate},{our.location.YCoordinate}",
				["toOurs"] = Near(advanced, our.location),
				["toTheirs"] = Near(their.owner, our.location),
				["toGoal"] = goal == null || our.location == null ? -1 : goal.DistanceTo(our.location),
				["left"] = city?.location.unitsOnTile.Count(u => u.owner == defender.owner && u != defender && u.CanDefendOnLand() && u.unitType.defense > 0) ?? 0,
				// The strengths with all bonuses, the hit points before and
				// after, the chance that defensive fire hits, and of a win.
				["a"] = Round(lastFight.attack),
				["d"] = Round(lastFight.defence),
				["ahp"] = lastFight.attackerHitPoints,
				["dhp"] = lastFight.defenderHitPoints,
				["ahpEnd"] = Math.Max(0, attacker.CompositeHitPoints()),
				["dhpEnd"] = Math.Max(0, defender.CompositeHitPoints()),
				["fire"] = Math.Round(lastFight.defensiveFire, 2),
				["chance"] = Math.Round(lastFight.winChance, 3),
				["river"] = defender.location != null && attacker.location != null && defender.location.HasRiverCrossing(defender.location.DirectionTo(attacker.location)),
			}) + "\n");
		}

		// The rivals' cities on the home landmass, and how much of its land is
		// ours.
		private int RivalsAtHome() => civs.Where(p => p != advanced && !p.defeated).Sum(p => p.cities.Count(c => c.location.continent == home));
		private double HomeLand() {
			int all = 0, ours = 0;
			foreach (Tile t in gameData.map.tiles) {
				if (t.continent == home && t.IsLand()) {
					++all;
					ours += t.OwningPlayer() == advanced ? 1 : 0;
				}
			}
			return all == 0 ? 0 : Round(100.0 * ours / all);
		}

		private void CountCaptures() {
			// (Not before everyone has settled.)
			homeCleared = gameData.turn < 30 || advanced.cities.Count == 0 || RivalsAtHome() > 0 ? -1 : homeCleared < 0 ? gameData.turn : homeCleared;
			homeFirst = homeFirst < 0 ? homeCleared : homeFirst;
			foreach (City city in gameData.cities) {
				if (cityOwners.TryGetValue(city.id, out Player before) && before != city.owner) {
					if (captured.ContainsKey(city.owner)) {
						++captured[city.owner];
					}
					if (lost.ContainsKey(before)) {
						++lost[before];
					}
					if (city.owner == advanced) {
						firstCapture = firstCapture < 0 ? gameData.turn : firstCapture;
						Event("gain", $"{city.name} (size {city.residents.Count}) from {before.civilization.name}");
					} else if (before == advanced) {
						Event("loss", $"{city.name} (size {city.residents.Count}) to {city.owner.civilization.name}",
							soldiersSeen.TryGetValue(city.id, out var turns) ? turns.Select(t => t.GetValueOrDefault(city.owner)).ToList() : null);
					}
				}
				cityOwners[city.id] = city.owner;
			}
		}

		// What the Advanced civ has made so far, and the units it no longer
		// has: used up, joined to a city, disbanded or lost.
		private readonly SortedDictionary<string, int> made = new(), gone = new();
		private readonly Dictionary<ID, string> had = new();
		private readonly HashSet<(ID, string)> built = new();

		private void CountMade() {
			if (Option("state") == null) {
				return;
			}
			HashSet<ID> now = advanced.units.Select(u => u.id).ToHashSet();
			foreach ((ID id, string type) in had.Where(kv => !now.Contains(kv.Key)).ToList()) {
				gone[type] = gone.GetValueOrDefault(type) + 1;
				had.Remove(id);
			}
			foreach (MapUnit u in advanced.units) {
				if (had.TryAdd(u.id, u.unitType.name)) {
					made[u.unitType.name] = made.GetValueOrDefault(u.unitType.name) + 1;
				}
			}
			foreach (City c in advanced.cities) {
				foreach (CityBuilding b in c.constructed_buildings) {
					if (built.Add((c.id, b.building.name))) {
						made[b.building.name] = made.GetValueOrDefault(b.building.name) + 1;
					}
				}
			}
		}

		private (float land, float population) Domination(Player p) {
			VictoryStatus status = new DominationVictory(66, 66).Evaluate(p, gameData);
			return (status.TerritoryPercent, status.PopulationPercent);
		}

		// The roads between its towns: how many hang together by them, the tiles
		// that have one, and the turns someone with one move needs to the three
		// nearest towns, with how many tiles off they are (a third of a turn for
		// each step by road and one for any other).
		private (int linked, int roads, double turns, double tiles) Links(Player p) {
			static bool HasRoad(Tile t) => t.HasRoad() || t.HasRailroad() || t.HasCity();
			Dictionary<Tile, double> From(Tile start, bool onlyRoads, double most) {
				Dictionary<Tile, double> best = new() { [start] = 0 };
				PriorityQueue<Tile, double> open = new();
				open.Enqueue(start, 0);
				while (open.TryDequeue(out Tile t, out double at)) {
					if (at > best[t] + 1e-6) {
						continue;
					}
					foreach (Tile n in t.neighbors.Values.Where(n => n != Tile.NONE && n.IsLand())) {
						bool road = HasRoad(t) && HasRoad(n);
						double then = at + (road ? 1.0 / 3 : 1);
						if (onlyRoads && !road || then > most || best.TryGetValue(n, out double b) && b <= then + 1e-6) {
							continue;
						}
						best[n] = then;
						open.Enqueue(n, then);
					}
				}
				return best;
			}
			int linked = p.cities.Take(12).Select(c => {
				Dictionary<Tile, double> net = From(c.location, true, double.MaxValue);
				return p.cities.Count(o => net.ContainsKey(o.location));
			}).DefaultIfEmpty(0).Max();
			List<(double turns, int tiles)> pairs = p.cities.SelectMany(c => {
				Dictionary<Tile, double> reach = From(c.location, false, 14);
				return p.cities.Where(o => o != c && reach.ContainsKey(o.location)).OrderBy(o => o.location.DistanceTo(c.location)).Take(3).Select(o => (reach[o.location], o.location.DistanceTo(c.location)));
			}).ToList();
			return (linked, gameData.map.tiles.Count(t => t.OwningPlayer() == p && HasRoad(t)), Round((float)pairs.Select(x => x.turns).DefaultIfEmpty(0).Average()), Round((float)pairs.Select(x => (double)x.tiles).DefaultIfEmpty(0).Average()));
		}

		// A tile by its terrain (* with the bonus shield), its resource and what has
		// been built on it: m for a mine, i for irrigation, r for a road alone.
		private static string KindOf(Tile t) => t.overlayTerrainType.Key + (t.isBonusShield ? "*" : "") + (t.Resource != null && t.Resource != Resource.NONE ? "+" + t.Resource.Name : "") + ":"
			+ (t.overlays.ImprovementAtLayer(TerrainImprovement.Layer.ResourceDevelopment)?.key == Tile.TileOverlays.MINE ? "m" : t.HasIrrigation() ? "i" : t.HasRoad() ? "r" : "-");

		private void LogState() {
			if (Option("state") is not string path) {
				return;
			}
			List<string> rows = new();
			Dictionary<Player, int> landTiles = gameData.map.tiles.Where(t => t.IsLand() && t.OwningPlayer() != null).GroupBy(t => t.OwningPlayer()).ToDictionary(g => g.Key, g => g.Count());
			foreach (Player p in civs) {
				Dictionary<string, object> row = C7Engine.PlayLog.PlayerStateRow.Build(gameData, p, civs, seed, seed, "ladder", gameData.turn, p == advanced);
				(float land, float population) = Domination(p);
				row["landPct"] = Math.Round(land, 1);
				row["popPct"] = Math.Round(population, 1);
				// (Counted as tools/human-games/GotmReader counts them in a save.)
				row["land"] = landTiles.GetValueOrDefault(p);
				row["soldiers"] = p.units.Count(u => !u.unitType.IsSeaUnit() && !u.unitType.isWorker && !u.unitType.isSettler && u.unitType.attack + u.unitType.defense + u.unitType.bombard > 0);
				row["captured"] = captured[p];
				row["lost"] = lost[p];
				row["kills"] = kills[p];
				row["unitsLost"] = unitsLost[p];
				row["wars"] = wars[p];
				row["shields"] = p.cities.Sum(c => c.CurrentProductionYield().useful);
				row["beakers"] = p.defeated ? 0 : p.BeakersPerTurn();
				row["gpt"] = p.defeated ? 0 : p.CalculateGoldPerTurn();
				row["unhappy"] = p.cities.Count(c => c.isInCivilDisorder);
				// The turns left of its golden age, or -1 if it is still to come;
				// its elites among the attackers, and the great leaders so far.
				row["golden"] = p.hadGoldenAge ? p.goldenAgeTurnsRemaining : -1;
				row["elites"] = p.units.Count(u => u.IsElite() && Empire.IsAttacker(u.unitType));
				row["leaders"] = gameData.gameHistory?.Events.Count(e => e.Type == ReplayEventType.GreatLeader && e.Civ == p.id.ToString()) ?? 0;
				row["luxuries"] = p.defeated ? 0 : TradeReport.CapitalResources(gameData, p).Keys.Count(r => r.Category == ResourceCategory.LUXURY);
				row["ownLuxuries"] = p.defeated ? 0 : TradeReport.LocalResources(gameData, p).Count(r => r.Value > 0 && r.Key.Category == ResourceCategory.LUXURY);
				row["strategic"] = p.defeated || p.cities.Count == 0 ? null : Strategic(p);
				row["rates"] = $"{p.scienceRate}/{p.luxuryRate}/{p.taxRate}";
				row["upkeep"] = p.MaintenanceCosts();
				row["support"] = p.defeated ? 0 : p.TotalUnitsAllowedUnitsAndSupportCost().Item3;
				// How strong its army is, by which the AI picks its wars;
				// "military" is only how many soldiers it has.
				row["strength"] = (int)p.CalculateMilitaryStrength();
				row["types"] = p.units.GroupBy(u => u.unitType.name).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => g.Count());
				// The units that hold its cities, a city.
				row["guards"] = p.cities.SelectMany(c => c.location.unitsOnTile).Where(u => u.owner == p && u.CanDefendOnLand() && u.unitType.defense > 0)
					.GroupBy(u => u.unitType.name).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => Round(g.Count() / (double)Math.Max(1, p.cities.Count)));
				row["met"] = civs.Count(q => q != p && !q.defeated && p.playerRelationships.ContainsKey(q.id));
				// The parts of its spaceship.
				row["ship"] = SpaceRace.Progress(gameData, p).built;
				row["known"] = string.Join(", ", gameData.techs.Where(t => p.knownTechs.Contains(t.id)).Select(t => t.Name));
				row["buildings"] = p.cities.SelectMany(c => c.constructed_buildings).GroupBy(b => b.building.name).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => g.Count());
				row["waste"] = p.cities.Sum(c => c.CurrentProductionYield().corrupt);
				row["corrupted"] = p.cities.Sum(c => c.CurrentCommerceYield().corrupted);
				row["specialists"] = p.cities.Sum(c => c.residents.Count(r => !r.citizenType.IsDefaultCitizen));
				row["specialistsBy"] = p.cities.SelectMany(c => c.residents).Where(r => !r.citizenType.IsDefaultCitizen).GroupBy(r => r.citizenType.SingularName).ToDictionary(g => g.Key, g => g.Count());
				// What the tiles its citizens work give: food, shields and
				// commerce, before corruption.
				List<(City c, Tile t)> worked = p.cities.SelectMany(c => c.residents.Where(r => r.tileWorked != null && r.tileWorked != Tile.NONE).Select(r => (c, r.tileWorked))).ToList();
				row["worked"] = worked.Count;
				row["workedFood"] = worked.Sum(w => w.t.FoodYield(w.c).yield);
				row["workedShields"] = worked.Sum(w => w.t.ProductionYield(w.c).yield);
				row["workedCommerce"] = worked.Sum(w => w.t.CommerceYield(w.c).yield);
				row["workedImproved"] = worked.Count(w => w.t.overlays.HasBeenImproved());
				row["workedMines"] = worked.Count(w => w.t.overlays.ImprovementAtLayer(TerrainImprovement.Layer.ResourceDevelopment)?.key == Tile.TileOverlays.MINE);
				row["workedIrrigated"] = worked.Count(w => w.t.HasIrrigation());
				row["workedRoads"] = worked.Count(w => w.t.HasRoad());
				row["workedWater"] = worked.Count(w => w.t.IsWater());
				row["workedTiles"] = worked.GroupBy(w => KindOf(w.t)).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => g.Count());
				row["idleTiles"] = gameData.map.tiles.Where(t => t.IsLand() && t.OwningPlayer() == p && !t.HasCity() && t.personWorkingTile == null && KindOf(t)[^1] != '-').GroupBy(KindOf).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => g.Count());
				(row["linked"], row["roads"], row["nearTurns"], row["nearTiles"]) = Links(p);
				row["commerce"] = p.cities.Sum(c => c.TotalCommerce());
				if (p == advanced) {
					row["builds"] = p.cities.GroupBy(c => c.itemBeingProduced?.ToString() ?? "nothing").OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => g.Count());
					row["research"] = gameData.techs.FirstOrDefault(t => t.id == p.currentlyResearchedTech)?.Name;
					row["sites"] = p.cities.Select(c => c.location.continent).Distinct().Sum(l => Empire.Of(p).SitesOn(l).Count(x => x.worth >= .3f));
					row["army"] = Conquest.Whereabouts(p);
					if (!p.defeated && p.cities.Count > 0) {
						// The attackers, siege engines and escorts wanted, and the first two there are.
						Empire empire = Empire.Of(p);
						WarPlanner.Needs needs = WarPlanner.NeedsOf(empire);
						row["want"] = $"{needs.attackers}/{needs.siege}/{needs.escorts} have {empire.attackers}/{empire.siege}";
					}
					row["made"] = made;
					row["gone"] = gone;
					row["bare"] = bare;
					row["victims"] = Conquest.Victims(p);
					row["mobilized"] = p.mobilized;
					row["homeRivals"] = RivalsAtHome();
					row["homeLand"] = HomeLand();
					// The land no one has, and how much of it lies within two
					// and three tiles of our cities, for their borders to
					// grow over; and our cities by the level of their borders.
					(row["gap2"], row["gap3"], row["free"]) = Unclaimed(p);
					row["levels"] = string.Join("/", Enumerable.Range(1, 4).Select(l => p.cities.Count(c => c.GetBorderExpansionLevel() == l)));
					Dictionary<Resource, int> has = TradeReport.CapitalResources(gameData, p);
					// What we get and pay a turn in deals, and for each rival we
					// could trade with its gold, what it could pay a turn, the
					// luxuries it lacks and we can spare, and the other way round.
					var deals = p.playerRelationships.Values.SelectMany(r => r.multiTurnDeals).ToList();
					row["dealsIn"] = deals.Where(d => d.dealSubType == DealSubType.GoldPerTurn && d.dealDetails == DealDetails.Inbound).Sum(d => d.goldPerTurn);
					row["dealsOut"] = deals.Where(d => d.dealSubType == DealSubType.GoldPerTurn && d.dealDetails == DealDetails.Outbound).Sum(d => d.goldPerTurn);
					row["sent"] = deals.Count(d => d.resourcePerTurn != null && d.dealDetails == DealDetails.Outbound);
					row["market"] = civs.Where(o => o != p && !o.defeated && o.cities.Count > 0 && PlayerRelationship.TryGetRelationship(p, o, out _) && !PlayerRelationship.AtWar(p, o)).Select(o => {
						Dictionary<Resource, int> theirs = TradeReport.CapitalResources(gameData, o);
						return new Dictionary<string, object> {
							["civ"] = o.civilization.name,
							["cities"] = o.cities.Count,
							["gold"] = o.gold,
							["pays"] = TradeOffer.MostAiGoldPerTurn(o),
							["lacks"] = TradeOffer.TradableResources(gameData, p, o).Where(r => r.Category == ResourceCategory.LUXURY && !theirs.ContainsKey(r)).Select(r => r.Name).ToList(),
							["spares"] = TradeOffer.TradableResources(gameData, o, p).Where(r => !has.ContainsKey(r)).Select(r => r.Name).ToList(),
						};
					}).ToList();
					City capital = p.cities.Find(c => c.IsCapital());
					row["allies"] = string.Join(", ", civs.Where(o => o != p && !o.defeated && Pacts.HasDeal(p, o, DealSubType.MilitaryAlliance)).Select(o => o.civilization.name));
					row["resources"] = capital == null ? "" : string.Join(", ", capital.GetAccessibleResources(gameData).Where(r => r.Category == ResourceCategory.STRATEGIC).Select(r => r.Name));
					// The nearest rival city on our landmass, and its civ's size.
					row["near"] = string.Join(", ", civs.Where(o => o != p && !o.defeated).Select(o => (o, d: o.cities.Where(c => p.cities.Exists(m => m.location.continent == c.location.continent))
						.Select(c => p.cities.Min(m => m.location.DistanceTo(c.location))).DefaultIfEmpty(-1).Min())).Where(x => x.d >= 0).OrderBy(x => x.d).Select(x => $"{x.o.civilization.name} {x.d}/{x.o.cities.Count}"));
				}
				rows.Add(JsonSerializer.Serialize(row));
			}
			File.AppendAllLines(path, rows);
		}

		// Of each strategic resource it knows: how many its capital can use, how many
		// lie on its land, and how far from its cities the nearest free one and the
		// nearest on others' land are (-: none on its landmasses).
		private string Strategic(Player p) {
			Dictionary<Resource, int> have = TradeReport.CapitalResources(gameData, p);
			HashSet<int> lands = p.cities.Select(c => c.location.continent).ToHashSet();
			List<string> all = new();
			foreach (IGrouping<Resource, Tile> g in gameData.map.tiles.Where(t => t.Resource?.Category == ResourceCategory.STRATEGIC && p.KnowsAboutResource(t.Resource)).GroupBy(t => t.Resource).OrderBy(g => g.Key.Name)) {
				string Nearest(Func<Player, bool> whose) => g.Where(t => lands.Contains(t.continent) && whose(t.OwningPlayer()))
					.Select(t => (int?)p.cities.Where(c => c.location.continent == t.continent).Min(c => c.location.DistanceTo(t))).Min()?.ToString() ?? "-";
				all.Add($"{g.Key.Name} {have.GetValueOrDefault(g.Key)}/{g.Count(t => t.OwningPlayer() == p)}/{Nearest(o => o == null)}/{Nearest(o => o != null && o != p)}");
			}
			return string.Join(", ", all);
		}

		private (double near, double nearer, double all) Unclaimed(Player p) {
			List<Tile> free = gameData.map.tiles.Where(t => t.IsCountedForDomination() && t.OwningPlayer() == null).ToList();
			double total = Math.Max(1, gameData.map.tiles.Count(t => t.IsCountedForDomination()));
			HashSet<Tile> Around(int rank) => p.cities.SelectMany(c => c.location.GetTilesWithinRankDistance(rank)).ToHashSet();
			HashSet<Tile> two = Around(2), three = Around(3);
			return (Round(100 * free.Count(two.Contains) / total), Round(100 * free.Count(three.Contains) / total), Round(100 * free.Count / total));
		}

		// Each of the Advanced civ's cities, for --cities.
		private readonly Dictionary<City, string> ratings = new();

		private void LogCities() {
			if (Option("cities") is not string path) {
				return;
			}
			BuildPlanner.onPlanned ??= (city, text) => ratings[city] = text;
			List<string> rows = new();
			foreach (City c in advanced.cities) {
				CorruptableValue shields = c.CurrentProductionYield();
				CommerceBreakdown commerce = c.CurrentCommerceYield();
				List<Tile> worked = c.residents.Where(r => r.tileWorked != Tile.NONE && r.tileWorked != null).Select(r => r.tileWorked).ToList();
				List<Tile> around = c.location.GetTilesWithinRankDistance(2).Where(t => t != c.location && t != Tile.NONE).ToList();
				CityFacts facts = Empire.Of(advanced)[c];
				rows.Add(JsonSerializer.Serialize(new Dictionary<string, object> {
					["seed"] = seed,
					["turn"] = gameData.turn,
					["city"] = c.name,
					["at"] = $"{c.location.XCoordinate},{c.location.YCoordinate}",
					["toCapital"] = advanced.cities.Find(o => o.IsCapital())?.location.DistanceTo(c.location) ?? -1,
					["size"] = c.residents.Count,
					["food"] = c.FoodGrowthPerTurn(),
					["canGrow"] = c.CanGrowPopulationByOne(gameData),
					["shields"] = shields.useful,
					["waste"] = shields.corrupt,
					["commerce"] = commerce.taxes + commerce.beakers + commerce.happiness + commerce.wealth,
					["corrupted"] = commerce.corrupted,
					["unhappy"] = c.residents.Count(r => r.mood == CityResident.Mood.Unhappy),
					["specialists"] = c.residents.Count(r => !r.citizenType.IsDefaultCitizen),
					["worked"] = string.Join(" ", worked.Select(t => $"{t.FoodYield(c).yield}{t.ProductionYield(c).yield}{t.CommerceYield(c).yield}{(t.HasIrrigation() ? "i" : t.overlays.ImprovementAtLayer(TerrainImprovement.Layer.ResourceDevelopment)?.key == Tile.TileOverlays.MINE ? "m" : "-")}{(t.HasRoad() ? "r" : "-")}")),
					["land"] = around.Count(t => t.IsLand()),
					["water"] = around.Count(t => t.IsWater()),
					["ownImproved"] = around.Count(t => t.overlays.HasBeenImproved()),
					["roads"] = around.Count(t => t.HasRoad()),
					["buildings"] = string.Join(", ", c.constructed_buildings.Select(b => b.building.name)),
					["building"] = c.itemBeingProduced?.ToString(),
					["stored"] = c.shieldsStored,
					["guards"] = c.location.unitsOnTile.Count(u => u.CanDefendOnLand()),
					["held"] = string.Join(", ", c.location.unitsOnTile.Where(u => u.CanDefendOnLand() && u.unitType.defense > 0).GroupBy(u => u.unitType.name).Select(g => $"{g.Count()} {g.Key}")),
					// How near the nearest city of a civ at war with us is, and
					// of any other, and how strong the strongest civ with one
					// within ten tiles is beside us.
					["enemyCity"] = facts.EnemyDistance == int.MaxValue ? -1 : facts.EnemyDistance,
					["rivalCity"] = facts.RivalDistance == int.MaxValue ? -1 : facts.RivalDistance,
					["strength"] = Round(civs.Where(p => p != advanced && !p.defeated && p.cities.Exists(o => o.location.continent == c.location.continent && o.location.DistanceTo(c.location) <= 10))
						.Select(p => p.CalculateMilitaryStrength() / Math.Max(1, advanced.CalculateMilitaryStrength())).DefaultIfEmpty(0).Max()),
					["soldiersNear"] = facts.SoldiersNear,
					["flip"] = CultureFlip.BestChance(gameData, c)?.probability ?? 0,
					// What pleases and angers its people: content, unhappy and happy
					// faces but for those from trade, and those from war weariness.
					["faces"] = string.Join('/', Faces(c)),
					["rated"] = ratings.GetValueOrDefault(c),
				}));
			}
			File.AppendAllLines(path, rows);
		}

		private int[] Faces(City c) {
			(int content, int unhappy, int happy) = c.FacesBesidesCommerce(gameData);
			return [content, unhappy, happy, advanced.WarWearinessUnhappiness(c)];
		}

		// What each of the Advanced civ's settlers is about, every turn, for
		// --settlers.
		private void LogSettlers() {
			if (Option("settlers") is not string path) {
				return;
			}
			List<string> rows = new();
			foreach (MapUnit u in advanced.units.Where(u => u.unitType.name == "Settler" && u.location != null)) {
				SettlerAI ai = u.currentAI as SettlerAI;
				Tile to = ai?.data.destination;
				bool found = to != null && to != Tile.NONE;
				rows.Add(JsonSerializer.Serialize(new Dictionary<string, object> {
					["seed"] = seed,
					["turn"] = gameData.turn,
					["id"] = u.id.ToString(),
					["at"] = $"{u.location.XCoordinate},{u.location.YCoordinate}",
					["inCity"] = u.location.cityAtTile?.owner == advanced ? u.location.cityAtTile.name : null,
					["ai"] = u.currentAI?.GetType().Name,
					["goal"] = ai?.data.goal.ToString(),
					["to"] = found ? $"{to.XCoordinate},{to.YCoordinate}" : null,
					["distance"] = found ? to.DistanceTo(u.location) : -1,
					["port"] = ai?.data.port != null,
					["escort"] = ai?.data.escort is not MapUnit e ? "none" : e.location == u.location ? "here" : "coming",
					["since"] = ai?.data.waitingSinceTurn ?? -1,
					["sites"] = Empire.Of(advanced).SitesOn(u.location.continent).Count(x => x.worth >= .3f),
					// Each open site, what it is worth and how far off it is.
					["open"] = string.Join(" ", Empire.Of(advanced).SitesOn(u.location.continent).Where(x => x.worth >= .3f).Select(x => $"{x.tile.XCoordinate},{x.tile.YCoordinate}:{x.worth:0.00}:{x.tile.DistanceTo(u.location)}")),
				}));
			}
			File.AppendAllLines(path, rows);
		}

		// Where the Advanced civ's soldiers are, for --soldiers: one line a turn
		// with [id, type, x, y, hit points, most, errand (or the AI that moves
		// it), tiles to its goal, in one of our cities, on a post, moves left]
		// for each that can attack, fire or cover others.
		private void LogSoldiers() {
			if (Option("soldiers") is not string path) {
				return;
			}
			List<object[]> units = new();
			foreach (MapUnit u in advanced.units.Where(u => u.location != null && u.location != Tile.NONE && (Empire.IsSoldier(u.unitType) || u.IsArmy()))) {
				Tile goal = C7Engine.AI.Advanced.Conquest.GoalOf(u);
				units.Add([u.id.ToString(), u.unitType.name, u.location.XCoordinate, u.location.YCoordinate, u.CompositeHitPoints(), u.CompositeMaxHitPoints(),
					C7Engine.AI.Advanced.Conquest.ErrandOf(u) ?? (Garrisons.HasPost(u) ? null : u.currentAI?.GetType().Name), goal == null ? -1 : goal.DistanceTo(u.location), u.location.cityAtTile?.owner == advanced ? 1 : 0, Garrisons.HasPost(u) ? 1 : 0, Round(u.movementPoints.remaining)]);
			}
			File.AppendAllLines(path, [JsonSerializer.Serialize(new Dictionary<string, object> { ["seed"] = seed, ["turn"] = gameData.turn, ["units"] = units })]);
		}

		// How the Advanced civ's workers spent the turn, for --workers: how many
		// were at a job (or finished one), went somewhere, or did nothing, of its
		// own people and of others'.
		private readonly Dictionary<MapUnit, (Tile at, bool job)> workersBefore = new();

		private void LogWorkers() {
			if (Option("workers") is not string path) {
				return;
			}
			int[] own = new int[4], others = new int[4];
			foreach (MapUnit u in advanced.units.Where(u => u.unitType.isWorker && u.location != null)) {
				bool job = u.WorkerJob != null;
				int kind = !workersBefore.TryGetValue(u, out (Tile at, bool job) before) ? 3
					: job || before.job && before.at == u.location ? 0 : before.at != u.location ? 1 : 2;
				++(u.nationality == advanced.civilization ? own : others)[kind];
			}
			workersBefore.Clear();
			foreach (MapUnit u in advanced.units.Where(u => u.unitType.isWorker && u.location != null)) {
				workersBefore[u] = (u.location, u.WorkerJob != null);
			}
			File.AppendAllText(path, JsonSerializer.Serialize(new Dictionary<string, object> {
				["seed"] = seed,
				["turn"] = gameData.turn,
				["own"] = own,
				["others"] = others,
				// Each of them: where it is, what it does and the turns left of it, what
				// it has set out to do, and what is on its tile.
				["each"] = advanced.units.Where(u => u.unitType.isWorker && u.location != null && u.location != Tile.NONE).Select(u => new[] {
					u.id.ToString(), $"{u.location.XCoordinate},{u.location.YCoordinate}", u.WorkerJob == null ? "-" : $"{u.WorkerJob.Name} {u.TurnsToCompleteTerraform(u.WorkerJob)}", (u.currentAI as WorkerAI)?.SummarizePlan() ?? u.currentAI?.GetType().Name ?? "-",
					$"{(u.location.HasCity() ? "c" : "")}{(u.location.HasRoad() ? "r" : "")}{(u.location.HasIrrigation() ? "i" : "")}{(u.location.overlays.ImprovementAtLayer(TerrainImprovement.Layer.ResourceDevelopment)?.key == Tile.TileOverlays.MINE ? "m" : "")}{(u.location.personWorkingTile != null ? "w" : "")}",
				}).ToList(),
			}) + "\n");
		}

		// What the project owner asked about after games against it (2026-12-30),
		// for --habits: a line every --every turns. The sums are over all turns so
		// far.
		private readonly SortedDictionary<string, double> habits = new();
		private readonly HashSet<ID> sited = new();
		private readonly Dictionary<ID, Tile> workersAt = new();
		private readonly HashSet<Tile> trodden = new();
		private readonly HashSet<ID> working = new();
		private const float CoreKeeps = .7f;
		private static readonly float[] KeptBands = [.35f, .6f, .8f, 2];

		private void LogHabits(bool now) {
			if (Option("habits") is not string path) {
				return;
			}
			void Sum(string key, double value) => habits[key] = Math.Round(habits.GetValueOrDefault(key) + value, 1);
			TerrainImprovement irrigation = gameData.terrainImprovements.Find(i => i.key == Tile.TileOverlays.IRRIGATION);
			bool third = advanced.government?.hasTilePenalty == true;
			int Fed(int food) => third && food > 2 ? food - 1 : food;
			// Whether the tile gives no food more for being irrigated, as things are.
			bool Idle(Tile t) {
				int with = t.FoodYield(advanced).baseYield + (t.HasIrrigation() ? 0 : irrigation.GetYieldBonus(t.overlayTerrainType, Tile.YieldType.Food));
				return Fed(with) <= Fed(with - irrigation.GetYieldBonus(t.overlayTerrainType, Tile.YieldType.Food));
			}
			// The turns workers spent on irrigation, and of those the ones that brought
			// nothing yet; and the turns they walked, ended where another had been
			// and still no road is, or did nothing at all.
			trodden.RemoveWhere(t => t.HasRoad() || t.HasCity());
			Dictionary<ID, Tile> stood = new(workersAt);
			workersAt.Clear();
			foreach (MapUnit u in advanced.units.Where(u => u.unitType.isWorker && u.location != null && u.location != Tile.NONE)) {
				workersAt[u.id] = u.location;
				bool walked = stood.TryGetValue(u.id, out Tile before) && before != u.location;
				if (walked && u.location.IsLand() && !u.location.HasRoad() && !u.location.HasCity() && !trodden.Add(u.location)) {
					Sum("walkTwice", 1);
				}
				// (Tiles our citizens work that it left without a road, or as they were.)
				if (walked && before.personWorkingTile?.city?.owner == advanced && before.IsLand() && !before.unitsOnTile.Exists(o => o.owner == advanced && o.WorkerJob != null)) {
					Sum("leftRoadless", before.HasRoad() ? 0 : 1);
					Sum("leftAsItWas", before.HasIrrigation() || before.overlays.ImprovementAtLayer(TerrainImprovement.Layer.ResourceDevelopment) != null || Idle(before) && !before.overlayTerrainType.IsHilly ? 0 : 1);
				}
				// (Who has just finished a job has worked too.)
				bool worked = working.Contains(u.id);
				if (u.WorkerJob == null) {
					working.Remove(u.id);
					Sum(walked ? "walk" : worked ? "work" : u.IsLoaded() ? "sail" : "idle", 1);
					continue;
				}
				working.Add(u.id);
				Sum("work", 1);
				if (u.WorkerJob.Improvement == irrigation) {
					Sum("workIrrigating", 1);
					Sum("workIrrigatingIdle", Idle(u.location) ? 1 : 0);
				}
			}
			// The shields that went into each kind of thing, in towns with Barracks and
			// without, and into ships where there is only a lake.
			Empire empire = Empire.Of(advanced);
			foreach (CityFacts c in empire.cities) {
				string kind = c.city.itemBeingProduced switch {
					UnitPrototype { isWorker: true } => "worker",
					UnitPrototype { isSettler: true } => "settler",
					UnitPrototype u when u.IsSeaUnit() => c.city.location.NeighborsOcean() ? "ship" : "lakeship",
					UnitPrototype u when Empire.IsSiege(u) => "gun",
					UnitPrototype u when Empire.IsAttacker(u) => "attacker",
					UnitPrototype => "guard",
					Building => "building",
					_ => "wealth",
				};
				Sum($"{kind}{(c.Has(b => b.providesVeteranGroundUnits) ? "Barracks" : "")}", c.shields);
				// And in the productive core and outside of it.
				Sum($"{kind}{(c.kept >= CoreKeeps ? "Core" : "Outer")}", c.shields);
				// Where our own settlers put a town: beside fresh water, or a step from a
				// place that has some.
				if (sited.Add(c.city.id) && c.city.capturedFrom == null && c.city.owner == advanced) {
					static bool Fresh(Tile t) => t.BordersRiver() || t.NeighborsFreshWater();
					bool Open(Tile t) => t != Tile.NONE && t.IsLand() && t.IsAllowCities() && Fresh(t) && (t.OwningPlayer() == null || t.OwningPlayer() == advanced)
						&& gameData.cities.TrueForAll(o => o == c.city || o.location.DistanceTo(t) > 2);
					Tile at = c.city.location;
					string water = Fresh(at) ? "Fresh" : at.neighbors.Values.Any(Open) ? "StepFromFresh" : "Dry";
					Sum("sited" + water, 1);
					if (at.baseTerrainType.Key == "desert") {
						Sum("sitedDesert" + water, 1);
					}
				}
			}
			if (!now) {
				return;
			}
			Dictionary<string, object> row = new() { ["seed"] = seed, ["turn"] = gameData.turn, ["government"] = advanced.government?.name, ["towns"] = empire.cities.Count };
			foreach ((string key, double value) in habits) {
				row[key] = value;
			}
			List<Tile> land = gameData.map.tiles.Where(t => t.OwningPlayer() == advanced && t.IsLand()).ToList();
			row["irrigated"] = land.Count(t => t.HasIrrigation());
			row["irrigatedIdle"] = land.Count(t => t.HasIrrigation() && Idle(t));
			row["mines"] = land.Count(t => t.overlays.ImprovementAtLayer(TerrainImprovement.Layer.ResourceDevelopment)?.key == Tile.TileOverlays.MINE);
			// How the towns are built up, by the share of what they make that they keep.
			row["bands"] = KeptBands.Select((most, i) => {
				List<CityFacts> towns = empire.cities.Where(c => c.kept < most && (i == 0 || c.kept >= KeptBands[i - 1])).ToList();
				List<Tile> worked = towns.SelectMany(c => c.city.residents.Where(r => r.tileWorked != null && r.tileWorked != Tile.NONE && r.tileWorked.IsLand()).Select(r => r.tileWorked)).ToList();
				return new Dictionary<string, object> {
					["towns"] = towns.Count,
					["citizens"] = towns.Sum(c => c.size),
					["cap"] = towns.Sum(c => Math.Min(c.cap, 20)),
					["full"] = towns.Count(c => c.size >= c.cap),
					["worked"] = worked.Count,
					["mined"] = worked.Count(t => t.overlays.ImprovementAtLayer(TerrainImprovement.Layer.ResourceDevelopment)?.key == Tile.TileOverlays.MINE),
					["irrigated"] = worked.Count(t => t.HasIrrigation()),
					["roads"] = worked.Count(t => t.HasRoad()),
					["food"] = towns.Sum(c => c.food),
					["shields"] = towns.Sum(c => c.shields),
					["commerce"] = towns.Sum(c => c.commerce),
					["specialists"] = towns.Sum(c => c.city.residents.Count(r => !r.citizenType.IsDefaultCitizen)),
					["buildings"] = towns.Sum(c => c.city.constructed_buildings.Count),
				};
			}).ToList();
			// The guards by the turns a soldier would need to the town: one, two, three
			// and more, on the coast and inland.
			Garrisons.Reach reach = Garrisons.Reach.Of(advanced);
			row["reach"] = empire.cities.GroupBy(c => $"{Math.Min(3, reach.TurnsTo(c.city))}{(c.city.location.NeighborsOcean() ? "coast" : "")}").OrderBy(g => g.Key)
				.ToDictionary(g => g.Key, g => new[] { g.Count(), g.Sum(c => c.Guards), g.Count(c => c.Guards == 0) });
			// Of the towns deep in its land: how many have a guard all the same, and who
			// stands there.
			List<City> deep = empire.cities.Where(c => Garrisons.IsDeep(empire, c.city.location)).Select(c => c.city).ToList();
			List<MapUnit> there = deep.SelectMany(c => c.location.unitsOnTile.Where(u => u.owner == advanced)).ToList();
			row["deep"] = new Dictionary<string, int> {
				["towns"] = deep.Count,
				["bare"] = deep.Count(c => empire[c].Guards == 0),
				["resist"] = deep.Count(c => c.IsInResistance),
				["posted"] = deep.Count(c => c.location.unitsOnTile.Exists(u => u.owner == advanced && Garrisons.HasPost(u))),
				["attackers"] = there.Count(u => Empire.IsAttacker(u.unitType)),
				["defenders"] = there.Count(u => !Empire.IsAttacker(u.unitType) && Empire.IsDefender(u.unitType)),
			};
			row["speed"] = empire.cities.Select(c => reach.Speed(c.city.location.continent)).DefaultIfEmpty(0).Max();
			row["barracks"] = empire.cities.Count(c => c.Has(b => b.providesVeteranGroundUnits));
			row["lakeships"] = advanced.units.Count(u => u.IsWaterUnit() && u.location != null && (u.location.IsWater() ? u.location.isFreshWater : !u.location.NeighborsOcean()));
			row["support"] = advanced.TotalUnitsAllowedUnitsAndSupportCost().Item3;
			row["units"] = advanced.units.Count;
			row["workers"] = empire.workers;
			File.AppendAllText(path, JsonSerializer.Serialize(row) + "\n");
		}

		// The attackers of civs at peace with the Advanced civ that it sees near
		// its cities, for --threats: a line a turn for each civ with any, or
		// that plots a war on it.
		private void LogThreats() {
			if (Option("threats") is not string path) {
				return;
			}
			List<string> rows = new();
			foreach (Player p in civs.Where(p => p != advanced && !p.defeated && !PlayerRelationship.AtWar(p, advanced))) {
				int[] near = new int[5];
				int inside = 0, all = 0, inTowns = 0;
				Dictionary<City, int> at = new();
				foreach (MapUnit u in p.units.Where(u => u.location != null && u.location != Tile.NONE && u.location.IsLand() && StockWarPlotting.IsOffensive(u))) {
					++all;
					City town = advanced.cities.Where(c => c.location.continent == u.location.continent).OrderBy(c => c.location.DistanceTo(u.location)).FirstOrDefault();
					if (town == null || town.location.DistanceTo(u.location) > 4 || !AIFogOfWar.SeesUnitsOn(advanced, u.location) || !u.IsSeenBy(advanced)) {
						continue;
					}
					if (u.location.HasCity()) {
						++inTowns;
						continue;
					}
					++near[town.location.DistanceTo(u.location)];
					inside += u.location.OwningPlayer() == advanced ? 1 : 0;
					at[town] = at.GetValueOrDefault(town) + 1;
				}
				bool plots = Civ3War.Plots(p, advanced);
				if (near.Sum() + inTowns > 0 || plots) {
					rows.Add(JsonSerializer.Serialize(new Dictionary<string, object> {
						["seed"] = seed,
						["turn"] = gameData.turn,
						["civ"] = p.civilization.name,
						["plots"] = plots,
						["attackers"] = all,
						["near"] = string.Join('/', near.Skip(1)),
						["inTowns"] = inTowns,
						["inside"] = inside,
						["might"] = Round(p.CalculateMilitaryStrength() / (double)Math.Max(1, advanced.CalculateMilitaryStrength())),
						["at"] = string.Join(", ", at.OrderByDescending(x => x.Value).Select(x => $"{x.Key.name} {x.Value} v {x.Key.location.unitsOnTile.Count(u => u.CanDefendOnLand() && u.unitType.defense > 0)}"))
					}));
				}
			}
			File.AppendAllLines(path, rows);
		}

		// The same citizens placed by the older rules and by CitizenPlanner, at
		// the same rates.
		private void ComparePlacements(string path) {
			List<string> rows = new();
			foreach (City c in advanced.cities.OrderBy(c => c.corruption)) {
				Dictionary<string, object> row = new() {
					["seed"] = seed,
					["city"] = c.name,
					["size"] = c.residents.Count,
					["corruption"] = Math.Round(c.corruption, 2),
					["building"] = c.itemBeingProduced?.ToString(),
					["rates"] = $"{advanced.scienceRate}/{advanced.luxuryRate}/{advanced.taxRate}"
				};
				foreach (bool planned in new[] { false, true }) {
					if (planned) {
						AiExperiments.Enable(advanced, CitizenPlanner.Switch);
					} else {
						AiExperiments.Disable(advanced, CitizenPlanner.Switch);
					}
					CityInteractions.ReassignAllCitizens(gameData, c);
					CorruptableValue shields = c.CurrentProductionYield();
					CommerceBreakdown commerce = c.CurrentCommerceYieldRaw();
					(int slack, float worth) = new CityModel(gameData, c).AsPlaced();
					c.RecalculateCitizenMoods(gameData);
					int content = c.residents.Count(r => r.citizenType.IsDefaultCitizen && r.mood == CityResident.Mood.Happy) - c.residents.Count(r => r.citizenType.IsDefaultCitizen && r.mood == CityResident.Mood.Unhappy);
					row[planned ? "new" : "old"] = new Dictionary<string, object> {
						["slack"] = content,
						["modelSlack"] = slack,
						["worth"] = Math.Round(worth, 1),
						["canGrow"] = c.CanGrowPopulationByOne(gameData),
						["food"] = c.FoodGrowthPerTurn(),
						["shields"] = shields.useful,
						["waste"] = shields.corrupt,
						["trade"] = commerce.taxes + commerce.beakers + commerce.happiness,
						["specialists"] = c.residents.Count(r => !r.citizenType.IsDefaultCitizen),
						["riot"] = c.RecalculateCitizenMoods(gameData) == City.Mood.Unhappy,
						["worked"] = string.Join(" ", c.residents.Where(r => r.tileWorked != Tile.NONE && r.tileWorked != null).Select(r => r.tileWorked)
							.Select(t => $"{t.FoodYield(c).yield}{t.ProductionYield(c).yield}{t.CommerceYield(c).yield}")),
					};
				}
				rows.Add(JsonSerializer.Serialize(row));
			}
			File.AppendAllLines(path, rows);
		}

		// Finds tiles and citizens that don't agree on who works where, for
		// --check: a city's governor may wait forever on one of those.
		private readonly HashSet<Tile> disputed = new();

		private void CheckWork(int turn) {
			if (Option("check") is not string path) {
				return;
			}
			foreach (Tile t in gameData.map.tiles) {
				if (t.personWorkingTile is not CityResident r) {
					disputed.Remove(t);
				} else if ((r.tileWorked != t || !r.city.residents.Contains(r)) && disputed.Add(t)) {
					File.AppendAllText(path, $"{turn}: {t.XCoordinate},{t.YCoordinate} is worked by {r.nationality?.name} {r.citizenType.SingularName} of {r.city.name} ({r.city.owner}, size {r.city.residents.Count}, {r.city.resisters} resisting, citizen {r.city.residents.IndexOf(r)}), who works {(r.tileWorked == Tile.NONE ? "none" : $"{r.tileWorked?.XCoordinate},{r.tileWorked?.YCoordinate}")}\n");
				}
			}
		}

		private static double Round(double value) => Math.Round(value, 1);

		// The Advanced civ beside its rivals.
		private Dictionary<string, object> Milestone() {
			List<Player> rivals = civs.Where(p => p != advanced && !p.defeated).ToList();
			(float land, float population) = Domination(advanced);
			return new Dictionary<string, object> {
				["cities"] = advanced.cities.Count,
				["citizens"] = advanced.cities.Sum(c => c.residents.Count),
				["techs"] = advanced.knownTechs.Count,
				["shields"] = advanced.cities.Sum(c => c.CurrentProductionYield().useful),
				["captured"] = captured[advanced],
				["lost"] = lost[advanced],
				["landPct"] = Round(land),
				["popPct"] = Round(population),
				["homeLand"] = HomeLand(),
				["homeRivalCities"] = RivalsAtHome(),
				["rank"] = 1 + rivals.Count(p => Score(p) > Score(advanced)),
				["rivals"] = rivals.Count,
				["rivalCities"] = rivals.Count == 0 ? 0 : Round(rivals.Average(p => p.cities.Count)),
				["rivalCitiesMax"] = rivals.Count == 0 ? 0 : rivals.Max(p => p.cities.Count),
				["rivalTechs"] = rivals.Count == 0 ? 0 : Round(rivals.Average(p => p.knownTechs.Count)),
				["rivalTechsMax"] = rivals.Count == 0 ? 0 : rivals.Max(p => p.knownTechs.Count),
				["rivalShields"] = rivals.Count == 0 ? 0 : Round(rivals.Average(p => p.cities.Sum(c => c.CurrentProductionYield().useful))),
			};
		}

		private float Score(Player p) => p.defeated ? 0 : ScoreVictory.ComputeTurnScore(p, gameData);

		public Dictionary<string, object> Describe() {
			Dictionary<string, object> result = new() {
				["seed"] = seed,
				["dice"] = Number("dice", 0),
				["person"] = Empire.takenForAPerson?.civilization.name,
				["map"] = landform,
				["advancedLevel"] = Option("advanced", "Monarch"),
				["standardLevel"] = Option("standard", "Monarch"),
				["tuning"] = Option("tuning", ""),
				["share"] = AiBonuses.AdvancedShare?.ToString() ?? "standard",
			};
			if (like != null) {
				result["like"] = Path.GetFileName(Option("like"));
				result["likeTurn"] = like.Turn;
				result["tilesThatDiffer"] = like.TilesThatDiffer;
			}
			if (gameData == null || advanced == null) {
				return result;
			}
			result["civ"] = advanced.civilization.name;
			result["civs"] = civs.Count;
			result["turn"] = gameData.turn;
			result["over"] = gameData.gameOver;
			result["won"] = gameData.winner == advanced;
			result["winner"] = gameData.winner?.civilization?.name;
			result["victory"] = victoryType;
			result["defeated"] = advanced.defeated;
			result["government"] = advanced.government?.name;
			result["firstCapture"] = firstCapture;
			// Since when, to the end, no rival had a city on the home landmass,
			// and when that was so first.
			result["homeCleared"] = homeCleared;
			result["homeFirst"] = homeFirst;
			result["homeTiles"] = gameData.map.ContinentSize(home);
			result["warsStarted"] = wars[advanced];
			result["kills"] = kills[advanced];
			// Nights and raids.
			result["nights"] = nights;
			result["unitsLost"] = unitsLost[advanced];
			result["end"] = Milestone();
			result["milestones"] = milestones;
			return result;
		}

		// The game as it stands. A save needs a player to load it for, so the
		// Advanced civ is marked as the human's: open it to look around the
		// position from its seat.
		private void WriteSave(string path) {
			Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
			advanced.isHuman = true;
			try {
				File.WriteAllBytes(path, SaveGame.FromGameData(gameData).ToCompactJSON());
			} finally {
				advanced.isHuman = false;
			}
		}
	}
}
