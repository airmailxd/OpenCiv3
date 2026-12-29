using System.Collections.Generic;
using System.Linq;
using C7GameData;

namespace C7Engine.AI.Advanced {
	// Resources as a prize of war: a city whose land holds iron, horses or the
	// like that we have none of.
	//
	// (On 32 of 48 maps we lacked iron, horses or saltpeter at some point between
	// turns 140 and 220 though we knew what to make of it, on 14 of them for forty
	// turns or more. On one we had 53 Knights by then and couldn't make one
	// Cavalry. Measured with tools/ai-ladder on Demigod.)
	//
	// UNVERIFIED: the weights are the AI's judgement, not Civ3's rules.
	internal static partial class Conquest {
		public const string GoodsKnob = "GoodsWorth";

		// How many of the resources we know a use for and lack lie in the land
		// of each city, as of this turn.
		private static Dictionary<City, int> GoodsWeLack(Player us) {
			State s = states.GetOrCreateValue(us);
			if (s.goodsTurn == Turn) {
				return s.goods;
			}
			s.goodsTurn = Turn;
			s.goods.Clear();
			GameData gameData = EngineStorage.gameData;
			Dictionary<Resource, int> have = TradeReport.CapitalResources(gameData, us);
			HashSet<Resource> lacking = gameData.Resources.Where(r => r.Category == ResourceCategory.STRATEGIC && us.KnowsAboutResource(r) && !have.ContainsKey(r) && Civ3Trades.StrategicValue(gameData, us, r) > 0).ToHashSet();
			if (lacking.Count == 0) {
				return s.goods;
			}
			foreach (IGrouping<City, Tile> land in gameData.map.tiles.Where(t => t.Resource != null && lacking.Contains(t.Resource) && t.owningCity != null && t.owningCity.owner != us && AIFogOfWar.KnowsTile(us, t)).GroupBy(t => t.owningCity)) {
				s.goods[land.Key] = land.Select(t => t.Resource).Distinct().Count();
			}
			return s.goods;
		}

		// What else taking the city would bring, in citizens' worth: the Great
		// Library, or resources we lack.
		private static float PrizesOf(Player us, City city) {
			float each = (float)AdvancedTuning.Get(us, GoodsKnob);
			return LibraryWorth(us, city) + (each > 0 ? each * GoodsWeLack(us).GetValueOrDefault(city) : 0);
		}
	}
}
