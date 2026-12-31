using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using C7GameData;
using Serilog;
using static C7GameData.PlayerRelationship;

namespace C7Engine.AI.Advanced {
	// A rival's cultural victory: with enough culture, and twice as much as any
	// other civ has, it has won the game (see CulturalVictory). Once one is on
	// its way there, culture counts for a lot to us as long as ours can still be
	// more than half of its by then. (From 108 positions on turn 200, twice each,
	// 18 games of 216 were lost to a rival's culture instead of 33, and 162 were
	// won instead of 154. It came on in 66 of them, and our army was an eighth
	// smaller there on turn 300: tools/ai-ladder.)
	//
	// UNVERIFIED: this is the AI's judgement, not what Civ3's AI does.
	internal static class CultureRace {
		private static readonly ILogger log = Log.ForContext(typeof(CultureRace));

		public const string Knob = "CultureRace";

		// How many turns before it would win we begin, and how long we must be
		// able to hold it up for, to have something of it.
		private const int Ahead = 100, Hold = 20;
		// The share of its culture we want by then: half of it by a hair was too
		// little when the day came (49,999 of 100,070).
		private const float Enough = .55f;
		// By how much a civ's culture a turn grows from one turn to the next, and
		// our cities' shields. In whole games it was .006 for the rivals who were on
		// their way to such a victory, and .01 or more for one in four.
		private const float Growth = .005f, RivalsGrowth = .01f, ShieldGrowth = .01f;

		private sealed class Seen {
			public int turn = -1;
			public Player rival;
		}

		private static readonly ConditionalWeakTable<Player, Seen> seen = new();

		// What a civ has, and makes a turn.
		private readonly record struct Culture(Player player, float total, float pace) {
			public float In(int turns, float growth = Growth) => total + pace * turns * (1 + growth * turns / 2);
		}

		// The rival whose cultural victory we mean to prevent, or null.
		public static Player Rival(Player us, GameData gameData) {
			if (us == null || AdvancedTuning.Get(us, Knob) <= 0 || gameData?.victoryConditions is not { AllowCulturalVictory: true, CultureAllCitiesWin: > 0 }) {
				return null;
			}
			Seen s = seen.GetOrCreateValue(us);
			if (s.turn != gameData.turn) {
				Player before = s.rival;
				(s.turn, s.rival) = (gameData.turn, Find(us, gameData));
				if (s.rival != before) {
					log.Information("{Player} {Does} culture against {Rival}", us, s.rival == null ? "is done with" : "builds", s.rival ?? before);
				}
			}
			return s.rival;
		}

		private static Player Find(Player us, GameData gameData) {
			List<Culture> all = gameData.players.Where(p => !p.IsIndependent && !p.defeated && p.cities.Count > 0)
				.Select(p => new Culture(p, CultureReport.TotalCulture(p), CultureReport.CulturePerTurn(p))).ToList();
			if (all.FindIndex(c => c.player == us) is not (>= 0 and int at)) {
				return null;
			}
			Culture ours = all[at];
			// A third civ with more than half of its culture holds it up as well, but
			// not for long if we take its towns. (We conquered Carthage, and that left
			// Arabia with twice as much as anybody: seen with tools/ai-ladder.)
			List<Culture> others = all.Where(c => c.player != us && !AtWar(us, c.player) && !Conquest.KeepsFree(us, c.player)).ToList();
			int line = gameData.victoryConditions.CultureAllCitiesWin;
			(Culture leader, int turns) = (default, int.MaxValue);
			foreach (Culture c in all.Where(c => c.player != us && us.playerRelationships.ContainsKey(c.player.id))) {
				for (int t = 0; t <= Ahead && t < turns; ++t) {
					float its = c.In(t, RivalsGrowth);
					if (its >= line && ours.In(t) <= Enough * its && others.TrueForAll(o => o.player == c.player || its >= CulturalVictory.RivalMultiple * o.In(t))) {
						(leader, turns) = (c, t);
					}
				}
			}
			if (leader.player == null) {
				return null;
			}
			bool Prevents(int t) => ours.In(t) + MoreBy(us, gameData, t) > leader.In(t, RivalsGrowth) / CulturalVictory.RivalMultiple;
			return Prevents(turns) && Prevents(turns + Hold) ? leader.player : null;
		}

		// The culture our cities would have made by then with the buildings they
		// lack, if they built nothing else from now on, the cheapest first.
		private static float MoreBy(Player us, GameData gameData, int turns) {
			List<Building> kinds = gameData.Buildings.Where(b => b.culturePerTurn > 0 && !b.IsGreatWonder() && !b.isSmallWonder && !b.isCenterOfEmpire
				&& (b.requiredTech == null || us.HasTech(b.requiredTech.id))).OrderBy(us.ShieldCost).ToList();
			float more = 0;
			foreach (CityFacts c in Empire.Of(us).cities.Where(c => c.shields > 0)) {
				float each = c.shields * (1 + ShieldGrowth * turns / 2);
				float done = -c.city.shieldsStored / each;
				foreach (Building b in kinds.Where(b => !c.Has(x => x == b))) {
					done += us.ShieldCost(b) / each;
					if (done >= turns) {
						break;
					}
					more += b.culturePerTurn * (turns - Math.Max(0, done));
				}
			}
			return more;
		}
	}
}
