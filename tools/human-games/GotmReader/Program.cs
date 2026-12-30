// GotmReader: reads Civ3 Conquests saves (CivFanatics GOTM/COTM submissions) with QueryCiv3 and prints
// one JSON object per line per save. The saves are untrusted data: they are only parsed, never run.
//
// Usage: dotnet run --project tools/human-games/GotmReader -- [--every N] [--civs] <conquests.biq> <save.SAV>...
//   --every N   a point of the series every N turns (25)
//   --civs      and each civ's cities and land at each of them
//
// What it reads:
// - The replay (RPLS): Civ3 records every city founded, captured and destroyed and every tile whose owner
//   changes, by turn. Playing the events forward (as C7Engine/C7GameData/ReplayPlayback.cs does) gives each
//   civ's cities and territory at any turn. A city belongs to whoever owns its tile, so culture flips and
//   cities traded in deals count for the new owner too.
// - The histograph (HIST): score and power (Civ3's military graph) per civ per turn.
// - The final state: government, cities, units by type, victory, and what the human has in all.
// - What the game was set up with (Setup): the map's seed and settings, the civs in their order with their
//   starts, the level and the rules. tools/ai-ladder makes the same game again from them (--like).
// Check: "citiesCheck" compares the cities the replay gives at the save's turn with LEAD.NumberOfCities.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using QueryCiv3;
using QueryCiv3.Sav;

static class Program {
	const int CityPlaced = 0, CityFounded = 1, CityDestroyed = 2, CityDestroyedKeepsTile = 3, CityCaptured = 4, TerritoryChanged = 6;

	static int every = 25;
	static bool eachCiv;

	static int Main(string[] args) {
		while (args.Length > 0 && args[0].StartsWith("--")) {
			if (args[0] == "--civs") {
				eachCiv = true;
				args = args[1..];
			} else if (args[0] == "--every" && args.Length > 1 && int.TryParse(args[1], out every) && every > 0) {
				args = args[2..];
			} else {
				break;
			}
		}
		if (args.Length < 2 || args[0].StartsWith("--")) {
			Console.Error.WriteLine("usage: GotmReader [--every N] [--civs] <conquests.biq> <save.SAV>...");
			return 2;
		}
		byte[] biq = Util.ReadFile(args[0]);
		foreach (string path in args.Skip(1)) {
			Dictionary<string, object> row;
			try {
				row = Read(path, biq);
			} catch (Exception e) {
				row = new() { ["file"] = Path.GetFileName(path), ["dir"] = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(path))), ["error"] = e.GetType().Name + ": " + e.Message };
			}
			Console.WriteLine(JsonSerializer.Serialize(row));
		}
		return 0;
	}

	record Ev(int Turn, int Type, int Civ, int X, int Y, int Prev, string Text);

	static Dictionary<string, object> Read(string path, byte[] biq) {
		SavData sav = new(Util.ReadFile(path), biq);
		GAME g = sav.Game;
		var row = new Dictionary<string, object> {
			["file"] = Path.GetFileName(path),
			["dir"] = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(path))),
			["turn"] = g.TurnNumber,
			["year"] = g.GameYear,
			["difficulty"] = Safe(() => sav.Bic.Diff[g.DifficultyID].Name),
			["mapWidth"] = sav.Wrld.Width,
			["mapHeight"] = sav.Wrld.Height,
			["percentWater"] = sav.Wrld.PercentWater,
			["victoryType"] = g.VictoryType,
			["winner"] = g.Winner,
		};

		// Civs: LEAD indexes. 0 is the barbarians.
		int leads = sav.Lead.Length;
		var civs = new List<Dictionary<string, object>>();
		int human = -1;
		for (int i = 1; i < leads; i++) {
			LEAD l = sav.Lead[i];
			if (l.RaceID < 0 || sav.Bic.Race == null || l.RaceID >= sav.Bic.Race.Length) continue;
			bool isHuman = g.HumanPlayers[i];
			if (isHuman && human < 0) human = i;
			civs.Add(new() {
				["lead"] = i, ["civ"] = sav.Bic.Race[l.RaceID].Name, ["human"] = isHuman,
				["alive"] = g.RemainingPlayers[i], ["cities"] = l.NumberOfCities,
				["government"] = Safe(() => sav.Bic.Govt[l.Government].Name),
				["military"] = l.NumberOfMilitaryUnits, ["units"] = l.NumberOfUnits,
				["techs"] = Techs(sav, i), ["citizens"] = (sav.City ?? Array.Empty<CITY>()).Where(c => c.Owner == i).Sum(c => c.Popd.CitizenCount),
				["kinds"] = Kinds(sav, i), ["gold"] = l.Gold, ["economy"] = Economy(sav, i),
			});
		}
		row["civs"] = civs;
		row["human"] = human;
		row["setup"] = Setup(sav);
		if (human < 0) return row;
		row["humanCiv"] = sav.Bic.Race[sav.Lead[human].RaceID].Name;
		row["humanGovernment"] = Safe(() => sav.Bic.Govt[sav.Lead[human].Government].Name);

		// Units of the human at the save, by type
		var units = new SortedDictionary<string, int>();
		foreach (UNIT u in sav.Unit ?? Array.Empty<UNIT>()) {
			if (u.OwnerID != human) continue;
			string name = Safe(() => sav.Bic.Prto[u.UnitType].Name) ?? ("type" + u.UnitType);
			units[name] = units.GetValueOrDefault(name) + 1;
		}
		row["humanUnits"] = units;
		row["have"] = Have(sav, human);

		// Replay events
		var evs = new List<Ev>();
		if (sav.Rplt != null) {
			for (int i = 0; i < sav.Rplt.Length; i++) {
				for (int j = 0; j < sav.RpltRple[i].Length; j++) {
					RPLE e = sav.RpltRple[i][j];
					evs.Add(new Ev(sav.Rplt[i].TurnNumber, e.EventType, e.CivID, e.XLocation, e.YLocation, e.PreviousOwner, sav.RpltRpleDescription[i][j]));
				}
			}
		}
		row["replayEvents"] = evs.Count;
		if (evs.Count == 0) return row;

		int last = Math.Max(g.TurnNumber, evs.Max(e => e.Turn));
		var checkpoints = new List<int>();
		for (int t = 1; t <= last; t++) checkpoints.Add(t);  // every turn; the series keeps every 25th and the last
		int[] thresholds = { 5, 10, 20, 30 };
		var reachTurn = new Dictionary<string, int>();

		var owner = new Dictionary<(int, int), int>();
		var cities = new HashSet<(int, int)>();
		int founded = 0, captured = 0, otherGained = 0, lost = 0;
		int firstCapture = -1, firstLoss = -1, firstFlipIn = -1;
		var capturesByTurn = new List<object>();
		var foundTurns = new List<int>();
		var series = new List<Dictionary<string, object>>();
		var ordered = evs.OrderBy(e => e.Turn).ToList();
		int k = 0;
		foreach (int cp in checkpoints) {
			for (; k < ordered.Count && ordered[k].Turn <= cp; k++) {
				Ev e = ordered[k];
				var at = (e.X, e.Y);
				switch (e.Type) {
					case CityPlaced:
					case CityFounded:
						cities.Add(at);
						if (e.Type == CityFounded && e.Civ == human) {
							founded++;
							foundTurns.Add(e.Turn);
						}
						break;
					case CityDestroyed:
					case CityDestroyedKeepsTile:
						if (cities.Remove(at) && owner.GetValueOrDefault(at, 0) == human) lost++;
						break;
					case CityCaptured:
						if (e.Civ == human) {
							captured++;
							if (firstCapture < 0) firstCapture = e.Turn;
							// The tile's owner may already have changed this turn; the territory event keeps who had it.
							Ev change = ordered.FirstOrDefault(x => x.Turn == e.Turn && x.Type == TerritoryChanged && x.X == e.X && x.Y == e.Y && x.Civ == human);
							int from = change != null ? change.Prev : owner.GetValueOrDefault(at, 0);
							capturesByTurn.Add(new object[] { e.Turn, CivName(sav, from), e.Text });
						}
						break;
					case TerritoryChanged: {
						int was = owner.GetValueOrDefault(at, 0);
						int now = e.Civ;
						if (cities.Contains(at) && was != now) {
							if (was == human && now != human) {
								lost++;
								if (firstLoss < 0) firstLoss = e.Turn;
							}
							// A city tile turning to the human with no capture this turn: flip, trade or gift.
							if (now == human && was != 0 && !ordered.Any(x => x.Turn == e.Turn && x.Type == CityCaptured && x.X == e.X && x.Y == e.Y)) {
								otherGained++;
								if (firstFlipIn < 0) firstFlipIn = e.Turn;
							}
						}
						if (now == 0) owner.Remove(at); else owner[at] = now;
						break;
					}
				}
			}
			var perCiv = new Dictionary<int, int>();
			foreach (var c in cities) {
				int o = owner.GetValueOrDefault(c, 0);
				perCiv[o] = perCiv.GetValueOrDefault(o) + 1;
			}
			var tiles = owner.Values.GroupBy(v => v).ToDictionary(x => x.Key, x => x.Count());
			var land = owner.Where(o => IsLand(sav, o.Key.Item1, o.Key.Item2)).GroupBy(o => o.Value).ToDictionary(x => x.Key, x => x.Count());
			var aiCities = civs.Where(c => !(bool)c["human"]).Select(c => perCiv.GetValueOrDefault((int)c["lead"])).Where(n => n > 0).ToList();
			foreach (int n in thresholds) {
				if (perCiv.GetValueOrDefault(human) >= n && !reachTurn.ContainsKey($"city{n}turn")) reachTurn[$"city{n}turn"] = cp;
			}
			if (cp % every != 0 && cp != last) continue;
			var point = new Dictionary<string, object> {
				["turn"] = cp,
				["cities"] = perCiv.GetValueOrDefault(human),
				["tiles"] = tiles.GetValueOrDefault(human),
				["land"] = land.GetValueOrDefault(human),
				["founded"] = founded,
				["captured"] = captured,
				["otherGained"] = otherGained,
				["lost"] = lost,
				["aiCitiesMean"] = aiCities.Count > 0 ? Math.Round(aiCities.Average(), 1) : 0,
				["aiCitiesMax"] = aiCities.Count > 0 ? aiCities.Max() : 0,
				["aiAlive"] = aiCities.Count,
			};
			AddHist(sav, human, cp, point);
			if (eachCiv) {
				point["each"] = civs.ToDictionary(c => ((int)c["lead"]).ToString(), c => new[] { perCiv.GetValueOrDefault((int)c["lead"]), land.GetValueOrDefault((int)c["lead"]) });
			}
			series.Add(point);
		}
		row["series"] = series;
		row["reach"] = reachTurn;
		row["firstCaptureTurn"] = firstCapture;
		row["foundTurns"] = foundTurns;
		row["lastFoundTurn"] = foundTurns.Count > 0 ? foundTurns[^1] : -1;
		row["firstLossTurn"] = firstLoss;
		row["firstFlipOrTradeInTurn"] = firstFlipIn;
		row["captures"] = capturesByTurn.Take(60).ToList();
		int replayCities = (int)series[^1]["cities"];
		row["citiesCheck"] = new { replay = replayCities, lead = sav.Lead[human].NumberOfCities };
		return row;
	}

	// Whether the tile is land (Civ3's terrain numbers: 11 to 13 are water).
	static bool IsLand(SavData sav, int x, int y) {
		int i = y * (sav.Wrld.Width / 2) + x / 2;
		return i >= 0 && i < sav.Tile.Length && sav.Tile[i].BaseTerrain < 11;
	}

	// What the game was set up with.
	static Dictionary<string, object> Setup(SavData sav) {
		GAME g = sav.Game;
		WRLD w = sav.Wrld;
		var players = new List<Dictionary<string, object>>();
		for (int i = 1; i <= w.NumberOfCivs && i < sav.Lead.Length; i++) {
			int race = sav.Lead[i].RaceID, start = w.StartLocation(i), half = w.Width / 2;
			if (race < 0 || race >= sav.Bic.Race.Length) continue;
			players.Add(new() {
				["lead"] = i, ["civ"] = sav.Bic.Race[race].Name, ["human"] = (bool)g.HumanPlayers[i],
				["start"] = start < 0 ? null : new[] { 2 * (start % half) + (start / half & 1), start / half },
			});
		}
		return new() {
			["seed"] = w.WorldSeed, ["width"] = w.Width, ["height"] = w.Height, ["wrapX"] = w.XWrapping, ["wrapY"] = w.YWrapping,
			["landform"] = w.ActualLandform, ["ocean"] = w.ActualOceanCoverage, ["climate"] = w.ActualClimate, ["temperature"] = w.ActualTemperature,
			["age"] = w.ActualAge, ["barbarians"] = w.ActualBarbarians, ["civs"] = w.NumberOfCivs, ["civDistance"] = w.CivDistance,
			["level"] = Safe(() => sav.Bic.Diff[g.DifficultyID].Name), ["players"] = players,
			["land"] = sav.Tile.Count(t => t.BaseTerrain < 11),
			// The rules it brings along, if not the usual ones.
			["rulesBytes"] = Safe(() => sav.Sav.ReadInt32(38)), ["scenario"] = Safe(() => sav.Bic.Game[0].ScenarioSearchFolders.Trim()),
			["accelerated"] = g.AcceleratedProduction, ["regicide"] = g.Regicide || g.MassRegicide, ["cityElimination"] = g.CityElimination,
			["victoryLocations"] = g.VictoryLocations, ["flips"] = g.AllowCulturalConversions, ["scientificLeaders"] = g.AllowScientificLeaders,
			["respawn"] = g.RespawnAiPlayers, ["linkedStarts"] = g.CulturallyLinkedStart, ["preservedSeed"] = g.PreserveRandomSeed,
			["victories"] = new[] { (g.DominationVictory, "Domination"), (g.SpaceRaceVictory, "SpaceRace"), (g.DiplomaticVictory, "Diplomatic"), (g.ConquestVictory, "Conquest"), (g.CulturalVictory, "Cultural"), (g.WonderVictory, "Wonder") }
				.Where(v => v.Item1).Select(v => v.Item2).ToList(),
			["turnLimit"] = g.TurnLimit,
		};
	}

	static int Techs(SavData sav, int lead) => Enumerable.Range(0, sav.KnownTechFlags.Length).Count(k => sav.KnownTechFlags[k][lead]);

	// The civ's units by what they are for.
	static Dictionary<string, int> Kinds(SavData sav, int lead) {
		var kinds = new Dictionary<string, int> { ["settlers"] = 0, ["workers"] = 0, ["soldiers"] = 0, ["ships"] = 0, ["others"] = 0 };
		foreach (UNIT u in (sav.Unit ?? Array.Empty<UNIT>()).Where(u => u.OwnerID == lead && u.UnitType >= 0 && u.UnitType < sav.Bic.Prto.Length)) {
			var p = sav.Bic.Prto[u.UnitType];
			// (By name: Civ3's strategy flags don't tell settlers from workers.)
			++kinds[p.Type == QueryCiv3.Biq.PRTO.TYPE_SEA ? "ships" : p.Name.Contains("Settler") ? "settlers" : p.Name.Contains("Worker") || p.Name.Contains("Slave") ? "workers"
				: p.Attack > 0 || p.Defense > 0 || p.BombardStrength > 0 ? "soldiers" : "others"];
		}
		return kinds;
	}

	// What its cities make a turn, what stands in them and what its citizens work,
	// under the names tools/ai-ladder has for them.
	static Dictionary<string, object> Economy(SavData sav, int lead) {
		var buildings = new SortedDictionary<string, int>();
		HashSet<int> ids = new();
		int shields = 0, waste = 0, commerce = 0, corrupted = 0, science = 0, luxury = 0, taxes = 0, upkeep = 0, surplus = 0, riots = 0;
		int entertainers = 0, scientists = 0, taxmen = 0;
		for (int i = 0; i < (sav.City?.Length ?? 0); i++) {
			CITY c = sav.City[i];
			if (c.Owner != lead) continue;
			ids.Add(c.ID);
			// (Civ3 has both before waste and corruption: the luxury tax is the rate's
			// share of the trade less the corrupted.)
			shields += c.ShieldsPerTurn - c.CorruptShieldsPerTurn; waste += c.CorruptShieldsPerTurn; commerce += c.CommercePerTurn; corrupted += c.CorruptGoldPerTurn;
			science += c.ScienceGoldPerTurn; luxury += c.LuxuryGoldPerTurn; taxes += c.TreasuryGoldPerTurn; upkeep += c.MaintenanceGPT; surplus += c.ExcessFoodPerTurn;
			riots += c.CivilDisorder ? 1 : 0;
			entertainers += c.EntertainerCount; scientists += c.ScientistCount; taxmen += c.TaxCollectorCount;
			for (int b = 0; b < sav.CityBuilding[i].Length && b < sav.Bic.Bldg.Length; b++) {
				if (sav.CityBuilding[i][b].BuiltByPlayer == -1 || !c.Bitm.IsBuildingUsable(b)) continue;
				string name = sav.Bic.Bldg[b].Name;
				buildings[name] = buildings.GetValueOrDefault(name) + 1;
			}
		}
		int worked = 0, mines = 0, irrigated = 0, roads = 0, rails = 0, water = 0;
		foreach (TILE t in sav.Tile) {
			if (t.CityID >= 0 || t.CityIDOfCitizen < 0 || !ids.Contains(t.CityIDOfCitizen)) continue;
			worked++;
			mines += t.Mine ? 1 : 0; irrigated += t.Irrigation ? 1 : 0; roads += t.Road || t.Railroad ? 1 : 0; rails += t.Railroad ? 1 : 0; water += t.BaseTerrain >= 11 ? 1 : 0;
		}
		return new() {
			["shields"] = shields, ["waste"] = waste, ["commerce"] = commerce, ["corrupted"] = corrupted, ["science"] = science, ["luxury"] = luxury, ["taxes"] = taxes,
			["upkeep"] = upkeep, ["surplus"] = surplus, ["riots"] = riots, ["entertainers"] = entertainers, ["scientists"] = scientists, ["taxmen"] = taxmen,
			["worked"] = worked, ["workedMines"] = mines, ["workedIrrigated"] = irrigated, ["workedRoads"] = roads, ["workedRails"] = rails, ["workedWater"] = water, ["buildings"] = buildings,
		};
	}

	// What the civ has when the game was saved.
	static Dictionary<string, object> Have(SavData sav, int lead) {
		LEAD l = sav.Lead[lead];
		var cities = (sav.City ?? Array.Empty<CITY>()).Where(c => c.Owner == lead).ToList();
		Dictionary<string, int> kinds = Kinds(sav, lead);
		HashSet<int> ids = cities.Select(c => c.ID).ToHashSet();
		var wonders = new List<string>();
		for (int w = 0; w < (sav.GreatWonderCityIDs?.Length ?? 0); w++) {
			if (sav.GreatWondersBuilt != null && w < sav.GreatWondersBuilt.Length && sav.GreatWondersBuilt[w] && ids.Contains(sav.GreatWonderCityIDs[w]) && w < sav.Bic.Bldg.Length) wonders.Add(sav.Bic.Bldg[w].Name);
		}
		return new() {
			["cities"] = cities.Count, ["citizens"] = cities.Sum(c => c.Popd.CitizenCount), ["settlers"] = kinds["settlers"], ["workers"] = kinds["workers"], ["soldiers"] = kinds["soldiers"],
			["ships"] = kinds["ships"], ["others"] = kinds["others"], ["techs"] = Techs(sav, lead), ["gold"] = l.Gold,
			["land"] = sav.Tile.Count(t => t.Owner == lead && t.BaseTerrain < 11), ["anarchy"] = l.AnarchyTurnsLeft, ["era"] = l.Era, ["wonders"] = wonders,
			["rates"] = new[] { l.TaxRate, l.ScienceRate, l.LuxuryRate },
		};
	}

	// Score and power of the human and the strongest AI at the turn, from the histograph
	static void AddHist(SavData sav, int human, int turn, Dictionary<string, object> point) {
		if (sav.HistTurn == null) return;
		for (int i = 0; i < sav.HistTurn.Length; i++) {
			if (sav.HistTurn[i].TurnNumber != turn) continue;
			int[] civ = sav.TurnCiv[i];
			int hi = Array.IndexOf(civ, human);
			if (hi < 0) return;
			point["power"] = sav.TurnPower[i][hi];
			point["score"] = sav.TurnScore[i][hi];
			int aiPower = 0;
			for (int j = 0; j < civ.Length; j++) if (j != hi && civ[j] != 0) aiPower = Math.Max(aiPower, sav.TurnPower[i][j]);
			point["aiPowerMax"] = aiPower;
			return;
		}
	}

	static string CivName(SavData sav, int lead) {
		if (lead <= 0 || lead >= sav.Lead.Length) return lead == 0 ? "none" : "?";
		return Safe(() => sav.Bic.Race[sav.Lead[lead].RaceID].Name);
	}

	static T Safe<T>(Func<T> f) {
		try { return f(); } catch { return default; }
	}
}
