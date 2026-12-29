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
