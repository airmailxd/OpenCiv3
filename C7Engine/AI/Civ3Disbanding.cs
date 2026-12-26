using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using C7Engine.AI.UnitAI;
using C7GameData;
using Serilog;
using static C7GameData.PlayerRelationship;
using Strategy = C7GameData.Save.SaveUnitPrototype.Flag;

namespace C7Engine.AI {
	// Which units Civ3's AI lets go at the start of its turn (0x447c80).
	//
	// A civ that is running out of gold, or every fourth turn one that loses
	// some, disbands the unit of least use to it, if it is at peace and has
	// already stopped its research for it. And at peace a civ with more than
	// an attacker for every four cities, and one, disbands those in its well
	// defended cities that are no match for what the city could build: with
	// less than half the attack, or half of it and slower. The same with
	// warships, of less than a quarter of the attack and defence together.
	//
	// Obsolete soldiers are upgraded elsewhere (PlayerAI.UpgradeUnits).
	public static class Civ3Disbanding {
		private static readonly ILogger log = Log.ForContext(typeof(Civ3Disbanding));

		// Turns it off, for trials against it.
		public const string Off = "no-civ3-disband";

		// A sea with fewer tiles has no use for warships.
		private const int SmallSea = 21;

		public static bool On(Player player) => Civ3Style.On(player) && !AiExperiments.Has(player, Off);

		public static async Task PlayTurn(Player player, GameData gameData) {
			if (player.cities.Count == 0 || IsInAnyWar(player, gameData.players)) {
				return;
			}
			int income = player.CalculateGoldPerTurn();
			if (income < 0 && (player.gold + income < 0 || gameData.turn % 4 == 0) && player.scienceRate == 0 && player.currentlyResearchedTech != null
					&& LeastUseful(player, gameData) is MapUnit least) {
				log.Information("{Player} can't pay for {Unit}", player, least);
				await least.Disband();
			}
			int enough = player.cities.Count / 4 + 1;
			await DisbandObsoleteAttackers(player, gameData, enough);
			await DisbandObsoleteShips(player, gameData, enough);
		}

		private static bool Has(MapUnit u, Strategy s) => u.unitType.flags.Contains(s);

		// Not in an army, nor aboard anything, nor with what the enemy
		// doesn't see.
		private static bool MayGo(MapUnit u) {
			return !u.IsLoaded() && !u.IsInArmy() && u.PassengerCount() == 0 && !u.unitType.isInvisible && !u.unitType.hasHiddenNationality && !u.unitType.detectsInvisible;
		}

		private static async Task DisbandObsoleteAttackers(Player player, GameData gameData, int enough) {
			List<MapUnit> attackers = player.units.Where(u => Has(u, Strategy.AIOffense)).ToList();
			int count = attackers.Count;
			if (count <= enough) {
				return;
			}
			Dictionary<City, UnitPrototype> best = new();
			foreach (MapUnit u in attackers) {
				if (count <= enough) {
					return;
				}
				if (!MayGo(u) || u.location.cityAtTile is not City city || city.owner != player
						|| Civ3WarAI.Defenders(player, city.location) - (StockWarPlotting.IsDefensive(u) ? 1 : 0) < Civ3Production.WantedDefenders(city, player)) {
					continue;
				}
				if (!best.TryGetValue(city, out UnitPrototype better)) {
					best[city] = better = Options(city, gameData, Strategy.AIOffense).Where(p => p.IsLandUnit()).MaxBy(p => p.attack);
				}
				if (better != null && IsNoMatch(u.unitType, better)) {
					log.Information("{Player} disbands {Unit}, as it can build {Better}", player, u, better.name);
					await u.Disband();
					--count;
				}
			}
		}

		internal static bool IsNoMatch(UnitPrototype old, UnitPrototype better) {
			return 2 * old.attack < better.attack || (2 * old.attack == better.attack && old.movement < better.movement);
		}

		private static async Task DisbandObsoleteShips(Player player, GameData gameData, int enough) {
			List<MapUnit> ships = player.units.Where(u => Has(u, Strategy.AINavalPower)).ToList();
			int count = ships.Count;
			if (count <= enough) {
				return;
			}
			UnitPrototype better = player.cities.Where(c => c.location.neighbors.Values.Any(t => t != Tile.NONE && t.IsWater() && gameData.map.ContinentSize(t.continent) >= SmallSea))
				.Select(c => Options(c, gameData, Strategy.AINavalPower).MaxBy(p => p.attack + p.defense)).FirstOrDefault(p => p != null);
			if (better == null) {
				return;
			}
			foreach (MapUnit u in ships) {
				if (count <= enough) {
					return;
				}
				if (MayGo(u) && 4 * (u.unitType.attack + u.unitType.defense) < better.attack + better.defense) {
					log.Information("{Player} disbands {Unit}, as it can build {Better}", player, u, better.name);
					await u.Disband();
					--count;
				}
			}
		}

		private static IEnumerable<UnitPrototype> Options(City city, GameData gameData, Strategy strategy) {
			return city.ListProductionOptions(gameData).OfType<UnitPrototype>().Where(p => p.flags.Contains(strategy));
		}

		// The unit a civ out of gold lets go (0x447530): of the kind it has
		// most to spare of, one of little experience, far from home and cheap.
		internal static MapUnit LeastUseful(Player player, GameData gameData) {
			int cities = player.cities.Count;
			Dictionary<Strategy, int> have = new();
			foreach (Strategy s in new[] { Strategy.AINavalTransport, Strategy.AITerraform, Strategy.AISettle }) {
				have[s] = player.units.Count(u => Has(u, s));
			}
			Dictionary<City, UnitPrototype> defender = new();
			MapUnit least = null;
			int most = 0;
			foreach (MapUnit u in player.units) {
				if (u.IsLoaded() || u.IsInArmy() || u.PassengerCount() > 0 || u.IsCaptive() || u.unitType.isKing || (u.currentAI is EscortAI && !u.location.HasCity())) {
					continue;
				}
				int land = u.location.continent;
				bool invaded = u.location.IsLand() && Civ3War.Invaded(player, land);
				bool fights = u.unitType.attack > 0 || u.unitType.defense > 0;
				int spare = !Has(u, Strategy.AIOffense) ? 10000 : invaded ? 312 : 625;
				if (Has(u, Strategy.AIDefense)) {
					spare = SpareDefender(u, spare, player, gameData, defender);
					if (invaded) {
						spare /= 2;
					}
				}
				foreach ((Strategy s, int divisor) in new[] { (Strategy.AIArtillery, 2), (Strategy.AIArmy, 128), (Strategy.AICruiseMissile, 2), (Strategy.AIAirBombard, 4), (Strategy.AIAirDefense, 8),
						(Strategy.AINavalPower, 16), (Strategy.AIAirTransport, 2), (Strategy.AINavalCarrier, 32), (Strategy.AITacticalNuke, 64), (Strategy.AIICBM, 64), (Strategy.AINavalMissileTransport, 16) }) {
					if (Has(u, s)) {
						spare /= divisor;
					}
				}
				if (Has(u, Strategy.AINavalTransport)) {
					spare /= have[Strategy.AINavalTransport] > 2 ? 8 : have[Strategy.AINavalTransport] > 1 ? 16 : 32;
				}
				if (Has(u, Strategy.AITerraform)) {
					// By how many sixths of a worker each city has.
					int sixths = 6;
					while (sixths > 0 && have[Strategy.AITerraform] <= sixths * cities / 6 + 1) {
						--sixths;
					}
					spare >>= 6 - sixths;
				}
				if (Has(u, Strategy.AISettle)) {
					int settlers = have[Strategy.AISettle];
					spare /= settlers < 2 ? 64 : settlers < 4 ? 32 : settlers < 8 ? 16 : 8;
				}
				if (u.IsLeader()) {
					spare /= 256;
				}
				if (fights) {
					spare = gameData.experienceLevels.FindIndex(l => l.key == u.experienceLevelKey) switch { 0 => 2 * spare, 2 => spare / 2, 3 => spare / 4, _ => spare };
				}
				spare /= u.unitType.populationCost + 1;
				if (u.hasProducedLeader) {
					spare /= 16;
				}
				int distance = player.cities.Min(c => c.location.DistanceTo(u.location));
				if (fights && (u.location.IsWater() || Civ3War.TargetCity(player, land) != null)) {
					distance /= 4;
				}
				spare += distance + 1 + 500 / Math.Max(1, player.ShieldCost(u.unitType));
				if (u.location.IsLand() && !u.unitType.isSettler && !player.cities.Any(c => c.location.continent == land)) {
					spare *= 2;
				}
				if (spare > most) {
					(least, most) = (u, spare);
				}
			}
			return least;
		}

		private static int SpareDefender(MapUnit u, int spare, Player player, GameData gameData, Dictionary<City, UnitPrototype> defender) {
			if (u.location.cityAtTile is not City city) {
				return spare / 16;
			}
			if (city.IsCapital()) {
				spare /= 2;
			}
			if (!defender.TryGetValue(city, out UnitPrototype best)) {
				defender[city] = best = Options(city, gameData, Strategy.AIDefense).MaxBy(p => p.defense);
			}
			if (u.unitType == best && city.location.unitsOnTile.Count(o => o.unitType == best) <= Civ3Production.WantedDefenders(city, player)) {
				spare /= 8;
			}
			int guards = Civ3WarAI.Defenders(player, city.location);
			if (guards <= 1) {
				return spare / 256;
			}
			if (guards == 2 || Civ3War.StrangersNear(player, city.location, 3, atWar: false)) {
				return spare / 64;
			}
			return guards switch { 3 => spare / 16, 4 => spare / 8, 5 => spare / 4, 6 => spare / 2, _ => spare };
		}
	}
}
