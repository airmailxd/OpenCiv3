using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using C7GameData;
using Serilog;

namespace C7Engine.AI.Advanced {
	// Which government suits the Advanced AI's empire, by trying each on: what
	// its cities would make as they stand, less what its units would cost.
	// A revolution is worth its anarchy when the better government makes it
	// up within PaybackTurns.
	//
	// UNVERIFIED: the weights are the AI's judgement, not Civ3's rules.
	internal static class GovernmentPlanner {
		private static readonly ILogger log = Log.ForContext(typeof(GovernmentPlanner));

		public const string Switch = "planned-government";
		public const string WorthKnob = "GovernmentWorth";
		public const string WearyKnob = "WearyCare";
		public const string PlacedKnob = "GovernmentPlaces";
		public const string AheadKnob = "UnitsAhead";
		public const string LaterKnob = "LaterPay";

		// The anarchy must pay for itself in so many turns.
		private const int PaybackTurns = 45;
		// And no second revolution soon after one.
		private const int RestTurns = 25;

		public static bool On(Player player) => player != null && player.IsAdvancedAi && AiExperiments.Has(player, Switch);

		// The government to have a revolution for now, or null.
		public static Government RevolutionTarget(Player player, GameData gameData) {
			bool resting = player.inAnarchyUntilTurn > 0 && gameData.turn < player.inAnarchyUntilTurn + RestTurns;
			if (resting && !player.government.hasTilePenalty) {
				return null;
			}
			Government best = Best(player, gameData);
			if (resting && tried.GetOrCreateValue(player).turnedDown.Contains(best)) {
				return null;
			}
			if (gameData.turn % 10 == 0 && log.IsEnabled(Serilog.Events.LogEventLevel.Debug)) {
				log.Debug("{Player} is a {Government}: {Worth}", player, player.government.name, string.Join(", ", gameData.governments.Where(g => !g.transitionType && gameData.rules.AllowsGovernment(g))
					.Select(g => $"{g.name} {Worth(player, gameData, g):0} (support {GovernmentAI.UnitSupportCost(player, g)})")));
			}
			if (best == null || best == player.government) {
				return null;
			}
			float now = Worth(player, gameData, player.government), then = Worth(player, gameData, best);
			// Conquests' anarchy is 2 to 6 turns and more for a big empire,
			// capped for an AI by its level.
			int anarchy = player.civilization.traits.Contains(Civilization.Trait.Religious) ? 2 : 4;
			if (gameData.AiBonusDifficulty(player)?.MaxAiGovernmentTransitionTime is int most and > 0) {
				anarchy = Math.Min(anarchy, most);
			}
			if ((then - now) * PaybackTurns <= Math.Max(0, now) * (anarchy + 1)) {
				return null;
			}
			tried.GetOrCreateValue(player).later = IsLater(player);
			return best;
		}

		// The government to take when the anarchy ends. If that is Despotism
		// again (the army grew, and each unit costs two under a Republic), the
		// others we could have had are left alone for a while, but not one we
		// learn of later.
		public static Government AfterAnarchy(Player player, GameData gameData) {
			Tried t = tried.GetOrCreateValue(player);
			t.turnedDown.Clear();
			t.turnedDown.UnionWith(player.GetAvailableGovernments(gameData));
			return Best(player, gameData);
		}

		// There is no way back into Despotism, however many units it keeps for
		// nothing.
		public static Government Best(Player player, GameData gameData) {
			bool later = IsLater(player);
			return player.GetAvailableGovernments(gameData).Where(g => !g.transitionType)
				.OrderBy(g => later && g.hasTilePenalty).ThenByDescending(g => Worth(player, gameData, g)).FirstOrDefault();
		}

		// Whether we have left Despotism behind.
		private static bool IsLater(Player player) => player.government.transitionType ? tried.GetOrCreateValue(player).later : !player.government.hasTilePenalty;

		// What was worked out lately. Trying a government on takes placing all
		// the citizens anew.
		private sealed class Tried {
			public int turn = int.MinValue / 2, cities;
			public Government under;
			public readonly Dictionary<Government, float> worth = new();
			public readonly HashSet<Government> turnedDown = new();
			// Whether the last anarchy came after another government than Despotism.
			public bool later;
		}

		private static readonly ConditionalWeakTable<Player, Tried> tried = new();
		private const int TryAgainTurns = 5;

		// What the empire would make a turn under the government, in gold:
		// shields and food counted as such.
		public static float Worth(Player player, GameData gameData, Government government) {
			if (government.transitionType || player.cities.Count == 0) {
				return 0;
			}
			if (AdvancedTuning.Get(player, PlacedKnob) < .5) {
				return Worth(player, gameData, government, false);
			}
			Tried t = tried.GetOrCreateValue(player);
			if (gameData.turn < t.turn || gameData.turn - t.turn >= TryAgainTurns || t.under != player.government || Math.Abs(player.cities.Count - t.cities) > player.cities.Count / 10) {
				(t.turn, t.cities, t.under) = (gameData.turn, player.cities.Count, player.government);
				t.worth.Clear();
			}
			if (!t.worth.TryGetValue(government, out float worth)) {
				t.worth[government] = worth = Worth(player, gameData, government, true);
			}
			return worth;
		}

		private static float Worth(Player player, GameData gameData, Government government, bool placed) {
			Government current = player.government;
			// Early on the army grows fast, but so do the cities and what each unit
			// brings in; later on its whole pay counts.
			float ahead = IsLater(player) ? (float)AdvancedTuning.Get(player, LaterKnob) - 1 : (float)AdvancedTuning.Get(player, AheadKnob);
			float worth = 0;
			int lostFaces = 0;
			try {
				player.government = government;
				player.DoCorruptionCalculations(gameData);
				foreach (City city in player.cities) {
					if (placed) {
						// Where corruption takes nearly all, whoever can be fed is
						// a specialist, and goes back to the fields under a
						// government that lets more of it through.
						(int made, int trade, int food, float specialists) = new CityModel(gameData, city).Makes(player.luxuryRate, player.scienceRate);
						worth += made * 1.3f + trade + food * .8f + specialists + (government.hasTilePenalty ? 0 : city.residents.Count * RicherTiles);
						continue;
					}
					CorruptableValue shields = new(city.location.ProductionYield(city).yield
						+ city.WorkingResidents().Sum(r => r.tileWorked.ProductionYield(city).yield), city.corruption, city.corruptionCapTenths);
					CorruptableValue commerce = new(city.TotalCommerce(), city.corruption, city.corruptionCapTenths);
					worth += shields.useful * 1.3f + commerce.useful + city.CurrentFoodYield() * .8f;
					if (!government.hasTilePenalty) {
						worth += city.residents.Count * RicherTiles;
					}
					// Soldiers that keep order under one government and not
					// under another.
					int police = city.location.unitsOnTile.Count(u => u.owner == player && u.IsLandUnit() && u.unitType.attack > 0);
					int needed = Math.Max(0, city.residents.Count - 2 - city.GetLuxuries(gameData).Count);
					lostFaces += Math.Max(0, needed - Math.Min(police, government.militaryPoliceLimit));
				}
				worth -= UpkeepWeight * GovernmentAI.UnitSupportCost(player, government, ahead);
			} finally {
				player.government = current;
				player.DoCorruptionCalculations(gameData);
			}
			worth -= lostFaces * .8f;
			// Weariness: a tenth of everything for a low one, in a war.
			bool warlike = PlayerRelationship.IsInAnyWar(player, gameData.players) || WarPlanner.IsPlanningWar(player);
			worth *= 1 - government.warWeariness * (warlike ? .1f : .03f) * (float)AdvancedTuning.Get(player, WearyKnob);
			// Gold can finish what is urgent.
			if (government.hurryingType != Government.HurryProductionType.PaidLabor) {
				worth *= .97f;
			}
			return worth;
		}

		// HEURISTIC: what a citizen's tile gains, in gold, once workers may
		// irrigate grassland and mine hills for all they give, which Despotism
		// takes away again.
		private const float RicherTiles = .6f;

		// Units beyond the free ones are paid for in gold, and an army that
		// grows under another government costs more later. UnitsAhead says by
		// how much it grows: from turn 80 to 120 ours went from 20 units to 60
		// on average, while the cities doubled, and on half the maps we went from
		// Despotism to a Republic and on to a Monarchy, with an anarchy each
		// time (seen with tools/ai-ladder).
		private const float UpkeepWeight = 1.2f;
	}
}
