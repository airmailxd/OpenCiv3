using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using C7GameData;
using Serilog;
using Strategy = C7GameData.Save.SaveUnitPrototype.Flag;

namespace C7Engine.AI {
	// What the Standard AI's cities do each turn about what they are
	// building, as Civ3's do (0x435960): a city short of defenders with an
	// enemy near drafts and switches to a soldier, a unit is changed for the
	// one it upgrades to, and what matters is hurried when it is still some
	// turns off. Improvements are hurried much more than units, and an
	// AI pays less than a human for either (see City.AiHurryPrice).
	//
	// Not here: nothing is hurried in a city with an empty production box
	// unless it is in danger, as in Civ3; and the special case for games of
	// Capture the Flag, which this game hasn't got.
	public static class Civ3Hurry {
		public const string Off = "no-civ3-hurry";
		private static readonly ILogger log = Log.ForContext(typeof(Civ3Hurry));

		public static bool On(Player player) => Civ3Style.On(player) && !AiExperiments.Has(player, Off);

		// Why a city hurries, by Civ3's own numbers, on which the AI's price
		// depends.
		public enum Reason {
			Ordinary = 0,
			Defender = 1,
			Growth = 3,
			Culture = 4,
			Trade = 5,
			Contentment = 6,
			Transport = 7,
			Barracks = 8,
		}

		public static void PlayTurn(Player player, GameData gameData) {
			AIFogOfWar.Refresh(player);
			bool atWarOrPlotting = gameData.players.Any(p => p != player && !p.IsIndependent && !p.defeated
				&& (PlayerRelationship.AtWar(player, p) || WarCampaign.IsPlannedTarget(player, p)));
			foreach (City city in player.cities.ToList()) {
				PlayCity(player, gameData, city, atWarOrPlotting);
			}
		}

		private static void PlayCity(Player player, GameData gameData, City city, bool atWarOrPlotting) {
			int wanted = Civ3Production.WantedDefenders(city, player);
			if (InDanger(player, city)) {
				Defend(player, gameData, city, wanted);
			}
			SwitchToUpgrade(gameData, city);

			// Civ3's limits on giving up citizens: not again until the last
			// time is nearly forgotten. A city with entertainers waits longer.
			if (city.hurriedThisTurn || city.itemBeingProduced == null || city.shieldsStored <= 0 || TooAngry(player, city, 4, 1)) {
				return;
			}
			int turns = city.TurnsUntilProductionFinished();
			Reason? reason = city.itemBeingProduced switch {
				UnitPrototype unit => ForUnit(player, gameData, city, unit, turns, wanted),
				Building building => ForBuilding(player, gameData, city, building, turns, atWarOrPlotting),
				_ => null,
			};
			if (reason is Reason why) {
				Hurry(city, why);
			}
		}

		// Whether a soldier of a civ we are at war with, barbarians not
		// counted, is within three tiles, or four of a city with no defender.
		private static bool InDanger(Player player, City city) {
			int distance = Defenders(city) > 0 ? 3 : 4;
			foreach (Tile t in city.location.GetTilesWithinTileSquare(distance)) {
				if (t.unitsOnTile.Count == 0 || t.continent != city.location.continent) {
					continue;
				}
				if (t.unitsOnTile.Any(u => u.owner != player && !u.owner.isBarbarians && u.unitType.attack + u.unitType.defense > 0
						&& PlayerRelationship.AtWar(player, u.owner)) && AIFogOfWar.SeesUnitsOn(player, t)) {
					return true;
				}
			}
			return false;
		}

		private static int Defenders(City city) =>
			city.location.unitsOnTile.Count(u => u.owner == city.owner && StockWarPlotting.IsDefensive(u));

		// Drafts up to the garrison the city wants, then builds the best
		// defender, or with enough of them an attacker, and hurries it.
		private static void Defend(Player player, GameData gameData, City city, int wanted) {
			while (Defenders(city) < wanted && city.WhyCannotDraft(gameData) == null) {
				MapUnit drafted = city.Draft(gameData);
				if (drafted == null) {
					break;
				}
				log.Information("{Player} drafts {Unit} in {City}", player, drafted, city);
				if (!StockWarPlotting.IsDefensive(drafted)) {
					break;
				}
			}
			if (city.hurriedThisTurn) {
				return;
			}
			List<UnitPrototype> units = city.ListProductionOptions(gameData).OfType<UnitPrototype>().Where(u => u.IsLandUnit() && !u.isArmy).ToList();
			UnitPrototype best = BestDefender(player, units, orAttacker: true);
			if (best == null) {
				return;
			}
			int soldiers = city.location.unitsOnTile.Count(u => u.owner == player && u.unitType.defense > 0);
			int garrison = best.flags.Contains(Strategy.AIDefense) ? Defenders(city) : soldiers;
			UnitPrototype choice = best;
			if (garrison >= wanted) {
				int continent = city.location.continent;
				int attackers = player.units.Count(u => u.location?.continent == continent && StockWarPlotting.IsOffensive(u));
				if (attackers < 2 * player.cities.Count(c => c.location.continent == continent) + 1) {
					choice = units.Where(u => u.flags.Contains(Strategy.AIOffense)).OrderByDescending(u => u.attack)
						.ThenBy(player.ShieldCost).FirstOrDefault();
				} else if (garrison >= wanted + 1) {
					choice = null;
				}
			}
			// Not when the box holds twice what it costs, in a city with a
			// soldier: too many shields would be lost.
			if (choice != null && choice != city.itemBeingProduced && (city.shieldsStored < 2 * player.ShieldCost(choice) || soldiers == 0)) {
				log.Information("{Player} switches {City} to {Unit}, in danger", player, city, choice);
				city.ChangeProduction(choice);
			}
			if (garrison >= wanted && (city.shieldsStored <= 0 || TooAngry(player, city, 8, 2))) {
				return;
			}
			if (city.itemBeingProduced != null && city.TurnsUntilProductionFinished() > 1) {
				Hurry(city, Reason.Defender);
			}
		}

		private static UnitPrototype BestDefender(Player player, IEnumerable<UnitPrototype> units, bool orAttacker) =>
			units.Where(u => u.flags.Contains(Strategy.AIDefense) || (orAttacker && u.flags.Contains(Strategy.AIOffense)))
				.OrderByDescending(u => u.defense).ThenBy(player.ShieldCost).ThenByDescending(u => u.flags.Contains(Strategy.AIDefense)).FirstOrDefault();

		// A unit that has become obsolete while it was built. A unique unit
		// is finished if it can still start the civ's Golden Age.
		private static void SwitchToUpgrade(GameData gameData, City city) {
			if (city.hurriedThisTurn || city.itemBeingProduced is not UnitPrototype unit || (unit.startsGoldenAge && !city.owner.hadGoldenAge)) {
				return;
			}
			UnitPrototype upgrade = unit.GetProducibleUpgrade(city, city.GetAccessibleResources(gameData));
			if (upgrade != null && upgrade != unit) {
				city.ChangeProduction(upgrade);
			}
		}

		// Under governments that hurry with citizens, whether the city is
		// still too angry about the last time.
		private static bool TooAngry(Player player, City city, int times, int timesWithEntertainers) {
			return player.government.hurryingType == Government.HurryProductionType.ForcedLabor
				&& city.turnsOfUnhappinessDueToPopRushing >= player.rules.TurnPenaltyForEachHurrySacrifice
					* (city.residents.Any(r => r.citizenType.Luxuries > 0) ? timesWithEntertainers : times);
		}

		// Units are hurried only for a garrison, and to have ships at sea.
		private static Reason? ForUnit(Player player, GameData gameData, City city, UnitPrototype unit, int turns, int wanted) {
			if (unit.flags.Contains(Strategy.AIOffense) || unit.flags.Contains(Strategy.AIDefense)) {
				UnitPrototype best = BestDefender(player, city.ListProductionOptions(gameData).OfType<UnitPrototype>(), orAttacker: false);
				int defenders = Defenders(city);
				return (best == null || best == unit) && defenders < wanted && turns > (defenders > 0 ? 4 : 1) ? Reason.Defender : null;
			}
			int sea = MainSea(gameData.map);
			if (!city.location.neighbors.Values.Any(t => t != Tile.NONE && t.IsWater() && t.continent == sea)) {
				return null;
			}
			if (unit.flags.Contains(Strategy.AINavalTransport)) {
				bool any = player.units.Any(u => u.unitType.flags.Contains(Strategy.AINavalTransport)
					&& (u.location.continent == sea || u.location.neighbors.Values.Any(t => t.IsWater() && t.continent == sea)));
				return turns > 2 && !any ? Reason.Transport : null;
			}
			if (unit.flags.Contains(Strategy.AINavalPower)) {
				return turns > 1 && Unescorted(player, sea) > 0 ? Reason.Ordinary : null;
			}
			return null;
		}

		// The transports and carriers out on the sea with no warship beside
		// them (0x44bf00).
		internal static int Unescorted(Player player, int sea) => player.units.Count(u => u.location.continent == sea
			&& (u.unitType.flags.Contains(Strategy.AINavalTransport) || u.unitType.flags.Contains(Strategy.AINavalCarrier))
			&& !u.location.unitsOnTile.Any(w => w != u && w.owner == player && w.unitType.flags.Contains(Strategy.AINavalPower)));

		// The first of these the improvement answers. The last, for any
		// useful improvement, only with more gold than the reserve before
		// it's paid for.
		private static Reason? ForBuilding(Player player, GameData gameData, City city, Building building, int turns, bool atWarOrPlotting) {
			if (building.providesVeteranGroundUnits && atWarOrPlotting && turns > 2) {
				return Reason.Barracks;
			}
			int culture = building.culturePerTurn, had = city.GetCulturePerTurnRaw();
			if (culture > 0 && had == 0 && turns > 2) {
				return Reason.Culture;
			}
			int growth = city.FoodGrowthPerTurn();
			if (turns > 3 && ((building.allowsCitySize2 && ChooseProducible.NeedsRoomToGrow(city, player.rules.GrowthLimitWithoutAqueduct, growth))
					|| (building.allowsCitySize3 && ChooseProducible.NeedsRoomToGrow(city, player.rules.GrowthLimitWithoutHospital, growth)))) {
				return Reason.Growth;
			}
			if ((building.allowsWaterTrade || building.allowsAirTrade) && turns > 3
					&& (city.IsCapital() || !gameData.GetTradeNetwork().ConnectedToCapital(player, city))) {
				return Reason.Trade;
			}
			if (culture > 0 && had <= 2 * culture && turns > 4) {
				return Reason.Culture;
			}
			if (building.contentFacesInCity > 0 && turns > 4
					&& city.residents.Any(r => r.citizenType.IsDefaultCitizen && r.mood == CityResident.Mood.Unhappy)) {
				return Reason.Contentment;
			}
			bool useful = building.providesVeteranGroundUnits || building.increasesResearch || building.increasesTax || building.reducesCorruption
				|| building.increasesLuxuryTrade || building.HasFlag(C7GameData.Save.SaveBuilding.Flag.IncreasesFoodInWater)
				|| building.HasFlag(C7GameData.Save.SaveBuilding.Flag.IncreasesShieldsInWater)
				|| building.HasFlag(C7GameData.Save.SaveBuilding.Flag.IncreasesTradeInWater)
				|| culture > 0 || building.productionBonusPercent > 0 || building.contentFacesInCity > 0;
			if (useful && turns > 6 && (player.government.hurryingType != Government.HurryProductionType.PaidLabor
					|| player.gold > DevelopmentAI.StockGoldReserve(player))) {
				return Reason.Ordinary;
			}
			return null;
		}

		// What an item is hurried for when the one who hurries it doesn't say
		// (the Advanced AI): what it is mostly good for.
		public static Reason ReasonFor(IProducible item) => item switch {
			UnitPrototype unit when unit.flags.Contains(Strategy.AIDefense) => Reason.Defender,
			UnitPrototype unit when unit.flags.Contains(Strategy.AINavalTransport) => Reason.Transport,
			Building { allowsCitySize2: true } or Building { allowsCitySize3: true } => Reason.Growth,
			Building { allowsWaterTrade: true } or Building { allowsAirTrade: true } => Reason.Trade,
			Building { culturePerTurn: > 0 } => Reason.Culture,
			_ => Reason.Ordinary,
		};

		private static void Hurry(City city, Reason reason) {
			City.HurryProductionDetails details = city.GetHurryProductionDetails(reason);
			if (details.errorMessage != null) {
				return;
			}
			log.Debug("{City} hurries {Item} for {Gold} gold or {Citizens} citizens ({Reason})", city, city.itemBeingProduced, details.goldCost,
				details.popCost, reason);
			city.HurryProduction(reason);
			AiExperiments.onHurry?.Invoke(city, Math.Max(0, details.goldCost));
		}

		// The map's largest sea, which Civ3 calls the civs' main one
		// (0x5e8515). A map's terrain doesn't change, so it is worked out once.
		private static readonly ConditionalWeakTable<GameMap, object> mainSeas = new();
		internal static int MainSea(GameMap map) {
			return (int)mainSeas.GetValue(map, m => m.tiles.Where(t => t.IsWater()).Select(t => t.continent).Distinct()
				.OrderByDescending(m.ContinentSize).FirstOrDefault(-1));
		}
	}
}
