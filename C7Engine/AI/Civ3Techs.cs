using System;
using System.Collections.Generic;
using System.Linq;
using C7GameData;
using C7GameData.Save;

namespace C7Engine.AI {
	// What a tech is worth to the Standard AI, and which it researches, by
	// Civ3's own formula (Leader_ai_eval_technology, 0x44ab10). It replaces
	// the values alexman worked out by experiment (see
	// DevelopmentAI.TechValue), which the other AIs keep.
	//
	// The same worth, on another scale, is what the AIs trade techs by (see
	// Civ3Trades). A tech's "flavors" (0x439c40), which weigh it further,
	// are all blank in the standard rules, where they come to a factor of
	// 1.3 for every tech; the engine doesn't import them.
	public static class Civ3Techs {
		// Turns it off, with Civ3Trades, for trials against it.
		public const string Off = "no-civ3-techs";

		private const double Flavorless = 1.3;
		private const int Least = 10;

		public static bool On(Player player) {
			return Civ3Style.On(player) && !AiExperiments.Has(player, Off);
		}

		// The tech worth most, after a small roll for each (0x44b450).
		public static Tech ChooseResearch(GameData gameData, Player player, List<Tech> available) {
			int beakers = player.BeakersPerTurn();
			Tech best = null;
			int most = -1;
			foreach (Tech tech in available) {
				int value = ResearchValue(gameData, player, tech, beakers, GameData.rng.Next(32) + GameData.rng.Next(32));
				if (value > most) {
					(best, most) = (tech, value);
				}
			}
			return best;
		}

		public static int ResearchValue(GameData gameData, Player player, Tech tech, int beakersPerTurn, int roll = 0) {
			(int v, bool twice, bool twiceMore, bool optional) = Uses(gameData, player, tech, research: true);
			v += 256 / DevelopmentAI.TurnsNeeded(gameData, player, tech, beakersPerTurn) + roll;
			v *= (twice ? 2 : 1) * (twiceMore ? 2 : 1);
			// What the civ likes to build.
			if ((Civ3Production.Kinds(player.civilization.buildOften) & KindsOf(gameData, tech)) != 0) {
				v = v * 3 / 2;
			}
			// What others already research is left to them.
			int others = Known(gameData, player).Count(p => p.currentlyResearchedTech == tech.id);
			v /= Math.Clamp(others, 1, 4);
			return Finish(v, optional);
		}

		// What the tech is worth to the civ in a trade, in gold.
		public static int TradeValue(GameData gameData, Player player, Tech tech) {
			(int v, bool twice, bool twiceMore, bool optional) = Uses(gameData, player, tech, research: false);
			int progress = player.currentlyResearchedTech == tech.id ? player.beakers : 0;
			int left = gameData.TechCostFor(tech, player);
			int cost = left + progress;
			v += cost;
			v *= (twice ? 2 : 1) * (twiceMore ? 2 : 1);
			if (Known(gameData, player).Count(p => p.knownTechs.Contains(tech.id)) < 2) {
				v *= 2;
			}
			if (progress > 0) {
				v = (int)((long)v * left / Math.Max(1, cost));
			}
			return Finish(v * 2 / 3, optional);
		}

		private static int Finish(int v, bool optional) {
			v = (int)(v * Flavorless);
			if (optional) {
				v = v * 2 / 3;
			}
			return Math.Max(Least, v);
		}

		private static IEnumerable<Player> Known(GameData gameData, Player player) {
			return gameData.players.Where(p => p != player && !p.IsIndependent && !p.defeated && player.playerRelationships.ContainsKey(p.id));
		}

		// What the tech allows, whether that is worth twice (a government)
		// or twice again (parts of a spaceship, here or a tech away), and
		// whether the tech is one an era can do without.
		private static (int v, bool twice, bool twiceMore, bool optional) Uses(GameData gameData, Player player, Tech tech, bool research) {
			int v = 40;
			bool twice = false, twiceMore = false;
			bool optional = !tech.RequiredForEraAdvancement;

			foreach ((SaveTech.Flag flag, int worth, int moreToResearch) in Flags) {
				if (tech.HasFlag(flag)) {
					v += worth + (research ? moreToResearch : 0);
				}
			}
			if (!optional) {
				v += 1;
			}
			v += gameData.Terraforms.Count(t => t.RequiredTech == tech.id);
			v += 16 * gameData.Resources.Count(r => r.Category != ResourceCategory.NONE && r.Prerequisite == tech.id);

			bool spaceRace = SpaceRace.SpaceRaceAllowed(gameData);
			foreach (Tech next in gameData.techs) {
				if (!next.Prerequisites.Contains(tech)) {
					continue;
				}
				v += 1;
				int parts = spaceRace ? gameData.Buildings.Count(b => b.requiredTech == next && b.IsSpaceshipPart) : 0;
				v += parts;
				twiceMore |= parts > 0;
			}

			foreach (UnitPrototype unit in gameData.unitPrototypes) {
				if (unit.requiredTech != tech || unit.unproducible || !unit.IsProducibleBy(player.civilization)) {
					continue;
				}
				bool offense = unit.flags.Contains(SaveUnitPrototype.Flag.AIOffense);
				bool defense = unit.flags.Contains(SaveUnitPrototype.Flag.AIDefense);
				v += 2;
				if (offense || defense) {
					optional = false;
					v += 4;
					if (unit.requiredResources.Count == 0) {
						v += !research ? 4 : player.civilization.traits.Contains(Civilization.Trait.Militaristic) ? 128 : 64;
					}
				}
				if (defense && !Has(player, SaveUnitPrototype.Flag.AIDefense)) {
					v += research ? 64 : 4;
				}
				if (unit.flags.Contains(SaveUnitPrototype.Flag.AINavalTransport) && !Has(player, SaveUnitPrototype.Flag.AINavalTransport)) {
					v += research ? 32 : 4;
				}
			}

			foreach (Government government in gameData.governments) {
				if (!government.transitionType && government.prerequisiteTech == tech.id && gameData.rules.AllowsGovernment(government)) {
					v += 1;
					twice = true;
				}
			}

			foreach (Building building in gameData.Buildings) {
				if (building.requiredTech != tech || (building.IsGreatWonder() && IsBuilt(gameData, building))) {
					continue;
				}
				v += building.IsGreatWonder() ? 6 : 2;
				if (building.allowsWaterTrade || building.allowsAirTrade) {
					v += research ? 16 : 4;
				}
				if (spaceRace && building.IsSpaceshipPart) {
					v += 1;
					twiceMore = true;
				}
			}
			v += 2 * gameData.citizenTypes.Count(c => !c.IsDefaultCitizen && c.PrerequisiteTech == tech.id);
			return (v, twice, twiceMore, optional);
		}

		private static bool IsBuilt(GameData gameData, Building building) {
			return gameData.players.Any(p => p.cities.Any(c => c.constructed_buildings.Any(b => b.building == building)));
		}

		private static bool Has(Player player, SaveUnitPrototype.Flag strategy) {
			return player.units.Any(u => u.unitType.flags.Contains(strategy))
				|| player.cities.Any(c => c.itemBeingProduced is UnitPrototype u && u.flags.Contains(strategy));
		}

		private static readonly (SaveTech.Flag flag, int worth, int moreToResearch)[] Flags = [
			(SaveTech.Flag.EnablesDiplomats, 2, 6),
			(SaveTech.Flag.EnablesIrrigationEverywhere, 4, 0),
			(SaveTech.Flag.EnablesBridges, 2, 0),
			(SaveTech.Flag.DisablesDiseases, 4, 0),
			(SaveTech.Flag.EnablesConscription, 1, 0),
			(SaveTech.Flag.EnablesMobilization, 1, 0),
			(SaveTech.Flag.EnablesRecycling, 1, 0),
			(SaveTech.Flag.EnablesPrecisionBombing, 1, 0),
			(SaveTech.Flag.EnablesMutualProtection, 2, 6),
			(SaveTech.Flag.EnablesRightOfPassage, 2, 6),
			(SaveTech.Flag.EnablesMilitaryAlliances, 2, 6),
			(SaveTech.Flag.EnablesTradeEmbargoes, 2, 6),
			(SaveTech.Flag.DoublesWealthProduction, 2, 0),
			(SaveTech.Flag.EnablesTradeOverSea, 4, 0),
			(SaveTech.Flag.EnablesTradeOverOcean, 8, 0),
			(SaveTech.Flag.EnablesMapTrading, 2, 0),
			(SaveTech.Flag.EnablesCommunicationTrading, 2, 0),
			(SaveTech.Flag.DoublesWorkerRate, 8, 0),
		];

		// What a civ that builds such things often likes the tech for: its
		// flags, resources, units, governments, improvements and specialists
		// (0x445510, and 0x4453e0 and 0x4450d0 for what it allows).
		internal static ProductionKind KindsOf(GameData gameData, Tech tech) {
			const ProductionKind Military = ProductionKind.OffensiveGroundUnits | ProductionKind.DefensiveGroundUnits;
			ProductionKind kinds = ProductionKind.None;
			void Add(SaveTech.Flag flag, ProductionKind kind) {
				if (tech.HasFlag(flag)) {
					kinds |= kind;
				}
			}
			Add(SaveTech.Flag.EnablesDiplomats, Military);
			Add(SaveTech.Flag.EnablesIrrigationEverywhere, ProductionKind.Growth);
			Add(SaveTech.Flag.EnablesBridges, ProductionKind.DefensiveGroundUnits);
			Add(SaveTech.Flag.DisablesDiseases, ProductionKind.Growth);
			Add(SaveTech.Flag.EnablesConscription, ProductionKind.DefensiveGroundUnits);
			Add(SaveTech.Flag.EnablesMobilization, ProductionKind.OffensiveGroundUnits | ProductionKind.Production);
			Add(SaveTech.Flag.EnablesRecycling, ProductionKind.Production);
			Add(SaveTech.Flag.EnablesPrecisionBombing, ProductionKind.AirUnits);
			Add(SaveTech.Flag.EnablesMutualProtection, ProductionKind.DefensiveGroundUnits);
			Add(SaveTech.Flag.EnablesRightOfPassage, ProductionKind.OffensiveGroundUnits | ProductionKind.Exploration);
			Add(SaveTech.Flag.EnablesMilitaryAlliances, ProductionKind.OffensiveGroundUnits);
			Add(SaveTech.Flag.EnablesTradeEmbargoes, ProductionKind.Trade);
			Add(SaveTech.Flag.DoublesWealthProduction, ProductionKind.Wealth);
			Add(SaveTech.Flag.EnablesTradeOverSea, ProductionKind.Trade);
			Add(SaveTech.Flag.EnablesMapTrading, ProductionKind.Exploration);
			Add(SaveTech.Flag.EnablesCommunicationTrading, ProductionKind.Trade);
			Add(SaveTech.Flag.DoublesWorkerRate, ProductionKind.Workers | ProductionKind.Growth | ProductionKind.Production
				| ProductionKind.Science | ProductionKind.Wealth | ProductionKind.Trade);
			foreach (Resource r in gameData.Resources.Where(r => r.Prerequisite == tech.id)) {
				kinds |= r.Category switch {
					ResourceCategory.STRATEGIC => ProductionKind.Trade | ProductionKind.Production,
					ResourceCategory.LUXURY => ProductionKind.Trade | ProductionKind.Happiness,
					_ => ProductionKind.None,
				};
			}
			foreach (UnitPrototype unit in gameData.unitPrototypes.Where(u => u.requiredTech == tech)) {
				kinds |= GovernorProduction.KindsOf(unit, often: true);
			}
			foreach (Government g in gameData.governments.Where(g => g.prerequisiteTech == tech.id)) {
				if (!g.hasTilePenalty) {
					kinds |= ProductionKind.Growth | ProductionKind.Production | ProductionKind.Happiness | ProductionKind.Science | ProductionKind.Wealth;
				}
				if (g.hasTradeBonus) {
					kinds |= ProductionKind.Happiness | ProductionKind.Science | ProductionKind.Wealth;
				}
			}
			foreach (Building b in gameData.Buildings.Where(b => b.requiredTech == tech)) {
				kinds |= GovernorProduction.KindsOf(b, often: true);
			}
			foreach (CitizenType c in gameData.citizenTypes.Where(c => !c.IsDefaultCitizen && c.PrerequisiteTech == tech.id)) {
				kinds |= (c.Luxuries > 0 ? ProductionKind.Happiness : 0) | (c.Research > 0 ? ProductionKind.Science : 0)
					| (c.Taxes > 0 ? ProductionKind.Wealth : 0);
			}
			return kinds;
		}
	}
}
