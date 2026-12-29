using System;
using System.Collections.Generic;
using System.Linq;
using C7GameData;
using Serilog;

namespace C7Engine.AI.Advanced {
	// Where the Forbidden Palace goes: the city where it saves all of ours the
	// most, reckoned with the turns it takes to build there.
	//
	// (Only one city may be building it. Left to each city by itself, the first
	// to find nothing better took it, often one with two to five shields a turn,
	// and no other could while that one was at it. We were allowed one from about
	// turn 80 and had it around turn 160, when a fifth of our shields and trade
	// had long been lost to corruption. Measured with tools/ai-ladder on
	// Demigod.)
	//
	// UNVERIFIED: the weights are the AI's judgement, not Civ3's rules.
	internal static class SecondCentre {
		private static readonly ILogger log = Log.ForContext(typeof(SecondCentre));

		// How many times its worth over the planners' horizon the palace counts:
		// it lasts for the rest of the game, and the cities grow. 0: each city
		// decides by itself, as before.
		public const string Knob = "PalaceWorth";

		// The turns' delay that one gives up for another city, and what a turn's
		// delay costs (as for every other build).
		private const float Delay = .985f;
		// How much better another city must be for the one at work on it to stop.
		private const float Better = 1.2f;

		public static bool On(Player player) => AdvancedTuning.Get(player, Knob) > 0;

		// What a palace in the city would save all our cities a turn, in shields:
		// each one's corruption reckoned again with a second centre there and the
		// better part of eight more cities to bear (see
		// Player.GetAdjustedOptimalCityNumber).
		public static float Gain(Empire empire, CityFacts at, float commerceWorth) {
			GameData gameData = empire.gameData;
			int optimal = empire.player.GetAdjustedOptimalCityNumber(gameData, 1), usual = gameData.map.optimalNumberOfCities;
			float gain = 0;
			foreach (CityFacts c in empire.cities) {
				int have = c.Count(b => b.reducesCorruption);
				float then = (c.city.CalculateDistanceCorruption(gameData, have, at.city) + c.city.CalculateRankCorruption(optimal, usual, have)) * gameData.rules.CorruptionRate;
				then = Math.Clamp(then, 0, Math.Max(0, 9 - have - (c == at ? 7 : 0)) / 10f);
				gain += Math.Max(0, c.city.corruption - then) * (c.shields + c.waste + (c.commerce + c.corrupted) * commerceWorth);
			}
			return gain;
		}

		// The turns until the palace would stand in the city.
		public static int Turns(CityFacts c, Building palace) =>
			Math.Max(1, (int)Math.Ceiling((c.empire.player.ShieldCost(palace) - c.city.shieldsStored) / (float)Math.Max(1, c.shields)));

		// The city to build it, and what it would save us a turn there; null if
		// none would do.
		public static (CityFacts city, float gain)? Best(Empire empire, Building palace, float commerceWorth) {
			List<City> centres = empire.player.citiesWithCorruptionWonders;
			(CityFacts city, float gain)? best = null;
			float most = 0;
			foreach (CityFacts c in empire.cities.Where(c => !c.city.IsCapital() && !centres.Contains(c.city) && !c.city.IsInResistance).OrderBy(c => c.city.id.ToString())) {
				float gain = Gain(empire, c, commerceWorth), score = gain * (float)Math.Pow(Delay, Turns(c, palace)) * (c.city.itemBeingProduced == palace ? Better : 1);
				if (score > most) {
					(best, most) = ((c, gain), score);
				}
			}
			if (best is (CityFacts where, float saved)) {
				log.Debug("{Player} wants the Forbidden Palace in {City}, {Turns} turns there, to save {Saved:0.0} shields a turn in {Count} cities", empire.player, where.city.name, Turns(where, palace), saved, empire.cities.Count);
			}
			return best;
		}
	}
}
