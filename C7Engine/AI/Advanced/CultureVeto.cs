using System;
using System.Collections.Generic;
using System.Linq;
using C7GameData;
using Serilog;

namespace C7Engine.AI.Advanced {
	// Keeps a rival from winning by culture. A civ that has the culture a whole
	// empire needs wins only if it is twice that of every other (see
	// CulturalVictory), so that half of its culture in our hands bars the way.
	// Our cities build what makes it in time: Libraries, Temples, Universities,
	// Cathedrals. (With the spaceship in play nearly half of the games lost on
	// the fifth rung of the ladder ended so, on turn 294 to 414, and in half of
	// those we had more than a third of the winner's culture; measured with
	// tools/ai-ladder.)
	//
	// What is counted is what the Victory Status screen tells of the civ with the
	// most culture, on this turn and the last.
	//
	// UNVERIFIED: this is the AI's judgement, not what Civ3's AI does. The other
	// way to win by culture, by that of a single city, can't be barred so.
	internal static class CultureVeto {
		// What a point of culture a turn is worth then, in shields a turn.
		public const string Knob = "CultureVeto";

		// How many turns before a rival would win we begin; how long it must be
		// kept from it after that, for us to win ourselves; and the turns until
		// what a city begins now makes any culture.
		private const int Ahead = 130, Hold = 40, Delay = 10;
		private const float Margin = 1.08f;
		// The share of our shields that may go into it.
		public const float MostShields = .35f;

		private static readonly ILogger log = Log.ForContext(typeof(CultureVeto));

		public static float Worth(Player us) => (float)AdvancedTuning.Get(us, Knob);

		// The points of culture a turn that our cities should add. None if we need
		// no more, or more than they could build in time.
		public static float Missing(Empire empire) {
			Player us = empire.player;
			GameData gameData = empire.gameData;
			int enough = gameData.victories.OfType<CulturalVictory>().Select(v => v.AllCitiesWin).FirstOrDefault();
			if (Worth(us) <= 0 || enough <= 0) {
				return 0;
			}
			Player rival = empire.Rivals.Where(p => !gameData.AreTeammates(us, p)).MaxBy(CultureReport.TotalCulture);
			float gain = rival?.cities.Sum(c => c.GetCulturePerTurn()) ?? 0;
			if (gain <= 0) {
				return 0;
			}
			float theirs = CultureReport.TotalCulture(rival), left = Math.Max(0, (enough - theirs) / gain);
			if (left > Ahead) {
				return 0;
			}
			float ours = CultureReport.TotalCulture(us), ourGain = us.cities.Sum(c => c.GetCulturePerTurn()), missing = 0;
			foreach (float turns in new[] { left, left + Hold }) {
				missing = Math.Max(missing, (Margin * (theirs + gain * turns) / 2 - ours - ourGain * turns) / Math.Max(1, turns - Delay));
			}
			bool possible = missing <= 0 || CanAdd(empire, missing, Math.Max(left, Hold));
			log.Debug("{Player} makes {OurGain} culture a turn and has {Ours}; {Rival} makes {Gain}, has {Theirs} and would win in {Turns} turns: {Missing} a turn missing{Hopeless}",
				us, ourGain, ours, rival, gain, theirs, (int)left, (int)missing, possible ? "" : ", more than we can build");
			return possible ? missing : 0;
		}

		// Whether our cities can add so many points a turn within the time, the
		// cheapest first, and have shields enough left for all else.
		private static bool CanAdd(Empire empire, float points, float turns) {
			List<(int points, int cost)> open = new();
			foreach (CityFacts c in empire.cities) {
				HashSet<Resource> resources = null;
				foreach (Building b in empire.gameData.Buildings) {
					if (b.culturePerTurn <= 0 || b.IsGreatWonder() || b.isSmallWonder || b.isCenterOfEmpire) {
						continue;
					}
					int cost = empire.player.ShieldCost(b);
					if (cost <= c.shields * turns / 2 && b.CanProduce(c.city, resources ??= c.city.GetAccessibleResources(empire.gameData))) {
						open.Add((b.culturePerTurn, cost));
					}
				}
			}
			float left = MostShields * turns * empire.cities.Sum(c => c.shields);
			foreach ((int more, int cost) in open.OrderBy(o => o.cost / (float)o.points)) {
				if (points <= 0 || left < 0) {
					break;
				}
				points -= more;
				left -= cost;
			}
			return points <= 0 && left >= 0;
		}
	}
}
