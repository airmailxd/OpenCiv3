using System;
using System.Collections.Generic;
using System.Linq;
using C7Engine.AI.UnitAI;
using C7GameData;

namespace C7Engine.AI.Advanced {
	// Whether a stack before a city storms it, and what its siege engines do to
	// the garrison first.
	internal static partial class Conquest {
		// Whether the stack before the city attacks with all it has now: if it
		// likely takes the city.
		private static bool StormsNow(Stack k, Player us, List<MapUnit> body, float enough) =>
			Odds(body.Where(u => CanStrike(u, us, k.target.location)), DefendersIn(us, k.target), 0) >= enough;

		public const string OverrunKnob = "Overrun";
		// The least chance to win at which soldiers attack who are far more than
		// it takes together.
		private const float OverrunOdds = .02f;

		// The least chance to win at which each attacks in a storm. The best
		// defender is met first and by all of them, so with many weak soldiers
		// it says little how each would fare against it. (Sixteen Archers stood
		// before a city with two Spearmen and a Musketman for eleven turns, each
		// with one chance in nine, and went home; seen with tools/ai-ladder.)
		private static float LeastInStorm(Stack k, Player us, List<MapUnit> body) =>
			AdvancedTuning.Get(us, OverrunKnob) >= .5 && StormsNow(k, us, body, (float)AdvancedTuning.Get(us, StormMarginKnob)) ? OverrunOdds : (float)AdvancedTuning.Get(us, AllOutKnob);

		// The garrison after so many turns of our siege engines' fire: it takes
		// each down to one hit point, the best off first.
		private static List<Defender> Softened(List<Defender> garrison, IEnumerable<MapUnit> guns, float turns) {
			if (garrison.Count == 0) {
				return garrison;
			}
			float defence = garrison.Average(d => d.strength);
			int hits = (int)Math.Round(guns.Where(IsGun).Sum(g => GunHits(g.unitType, defence)) * turns);
			int[] left = garrison.Select(d => d.hp).ToArray();
			while (hits-- > 0) {
				int most = Array.IndexOf(left, left.Max());
				if (left[most] <= 1) {
					break;
				}
				--left[most];
			}
			return garrison.Select((d, i) => d with { hp = left[i] }).ToList();
		}
	}
}
