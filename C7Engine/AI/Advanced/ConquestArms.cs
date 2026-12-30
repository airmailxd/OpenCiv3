using System;
using System.Collections.Generic;
using System.Linq;
using C7Engine.AI.UnitAI;
using C7GameData;

namespace C7Engine.AI.Advanced {
	// The country on a war footing.
	//
	// UNVERIFIED: the numbers here are the AI's judgement, tuned in games,
	// not Civ3's rules.
	internal static partial class Conquest {
		public const string MobilizesKnob = "Mobilizes";
		public const string FootingKnob = "Footing";

		// The share of the shields that must go into units a war footing makes
		// cheaper before we take it up.
		private const float ShareToMobilize = .6f;

		// Whether to have the country on a war footing (see Mobilization), or
		// null to leave it to the other AIs' rule: in a war on our own continents
		// for which most cities make soldiers anyway. Nothing else can be begun
		// meanwhile, not even Wealth, and only peace or an enemy's end lets us
		// go back. So it must be a war at home that takes soldiers for many turns
		// yet: in ten of the ladder's 24 games on Continents we stayed on a war
		// footing for the war overseas with all the soldiers we wanted, and a
		// tenth to a third of our shields went into Battleships.
		internal static bool? Mobilizes(Player us) {
			if (!On(us) || AdvancedTuning.Get(us, MobilizesKnob) < .5) {
				return null;
			}
			if (AdvancedTuning.Get(us, MobilizesKnob) > 1.5 || !states.TryGetValue(us, out State s) || !s.wars.Exists(w => w.atWar && Within(us, w.enemy).Count > 0)) {
				return false;
			}
			float turns = (float)AdvancedTuning.Get(us, FootingKnob);
			if (turns > 0 && us.cities.Count > 0 && HomeLand(us) is int home && !s.wars.Exists(w => w.atWar && Within(us, w.enemy).Exists(c => c.location.continent == home))) {
				return false;
			}
			float all = 0, arms = 0;
			foreach (CityFacts c in Empire.Of(us).cities) {
				all += c.shields;
				arms += c.city.itemBeingProduced is UnitPrototype { attack: > 0 } ? c.shields : 0;
			}
			return arms >= ShareToMobilize * all && ShieldsWanted(us) >= turns * all;
		}

		// The shields in the soldiers the war still takes.
		private static float ShieldsWanted(Player us) {
			if (BuildPlanner.War(us) is not WarPlanner.Needs war) {
				return 0;
			}
			Empire empire = Empire.Of(us);
			(UnitPrototype attacker, UnitPrototype gun) = Arms(us);
			return (attacker == null ? 0 : Math.Max(0, war.attackers - empire.attackers) * us.ShieldCost(attacker))
				+ (gun == null ? 0 : Math.Max(0, war.siege - empire.siege) * us.ShieldCost(gun));
		}
	}
}
