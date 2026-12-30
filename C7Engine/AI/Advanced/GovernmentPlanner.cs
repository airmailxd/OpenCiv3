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
		// The same from the industrial era on.
		public const string LateAheadKnob = "LateUnits";
		public const string CalmKnob = "CalmRule";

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
			// In anarchy nobody makes, buys or drafts a guard. (Of 67 revolutions
			// after turn 230 half came right after five towns or more had been
			// lost, as a war makes a Republic look worse; measured with
			// tools/ai-ladder.)
			if (!player.government.hasTilePenalty && AdvancedTuning.Get(player, CalmKnob) >= .5 && Empire.Of(player).UnderFire) {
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
			return (then - now) * PaybackTurns > Math.Max(0, now) * (anarchy + 1) ? best : null;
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

		public static Government Best(Player player, GameData gameData) {
			return player.GetAvailableGovernments(gameData).Where(g => !g.transitionType)
				.OrderByDescending(g => Worth(player, gameData, g)).FirstOrDefault();
		}

		// What was worked out lately. Trying a government on takes placing all
		// the citizens anew.
		private sealed class Tried {
			public int turn = int.MinValue / 2, cities;
			public Government under;
			public readonly Dictionary<Government, float> worth = new();
			public readonly HashSet<Government> turnedDown = new();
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
			float worth = 0, gold = Math.Max(1, Spaceship.TradeWorth(player) / BuildPlanner.UsualCommerceWorth(player));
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
						worth += made * 1.3f + gold * (trade + specialists) + food * .8f + (government.hasTilePenalty ? 0 : city.residents.Count * RicherTiles);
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
				worth -= gold * UpkeepWeight * GovernmentAI.UnitSupportCost(player, government, (float)AdvancedTuning.Get(player, player.EraIndex() >= 2 ? LateAheadKnob : AheadKnob));
			} finally {
				player.government = current;
				player.DoCorruptionCalculations(gameData);
			}
			worth -= lostFaces * .8f;
			// Weariness: a tenth of everything for a low one, in a war.
			bool warlike = WarPlanner.IsPlanningWar(player);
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

		// Units beyond the free ones are paid for in gold, and UnitsAhead says how
		// many there are taken to be beside those we have: a fifth, as a
		// Republic's trade brings more than even a big army costs in it. (With
		// all of them counted once Despotism was behind us, more than half of the
		// games went on to a Monarchy, which had a quarter less trade and did no
		// better; measured with tools/ai-ladder.)
		private const float UpkeepWeight = 1.2f;
	}
}
