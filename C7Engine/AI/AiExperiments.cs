using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using C7GameData;

namespace C7Engine.AI {
	// Switches for AI changes still on trial. AiTrialTest turns one on for
	// half the civs of a game and compares how they fare against the rest;
	// a change that proves itself becomes how every AI plays, and its switch
	// goes away. In a real game only the Advanced AI turns any on (see
	// Advanced.AdvancedTuning), and they aren't saved.
	public static class AiExperiments {
		private static readonly ConditionalWeakTable<Player, HashSet<string>> enabled = new();

		public static bool Has(Player player, string name) {
			// A human asked about as an Advanced AI plays by its tuning's
			// behaviours (see Advanced.ShadowAdvanced).
			if (Advanced.ShadowAdvanced.Covers(player)) {
				return Advanced.ShadowAdvanced.HasBehaviour(name);
			}
			return player != null && enabled.TryGetValue(player, out HashSet<string> names) && names.Contains(name);
		}

		public static void Enable(Player player, string name) {
			enabled.GetOrCreateValue(player).Add(name);
		}

		// For tests: turns a switch off again.
		internal static void Disable(Player player, string name) {
			if (enabled.TryGetValue(player, out HashSet<string> names)) {
				names.Remove(name);
			}
		}

		// Lets AiTrialTest count battles and war declarations. Null outside
		// a trial.
		internal static Action<MapUnit, MapUnit, CombatResult> onCombat;
		// What each fight began with, told before the first round: the
		// strengths with all bonuses, the hit points (the attacker's before
		// any defensive fire), the chance that such fire hits, and the
		// attacker's chance to win.
		internal readonly record struct FightOdds(double attack, double defence, int attackerHitPoints, int defenderHitPoints, double defensiveFire, double winChance);
		internal static Action<MapUnit, MapUnit, FightOdds> onFight;
		internal static Action<Player, Player> onWarDeclared;
		// And techs sold for gold: the seller, the buyer, the gold paid at
		// once and the gold per turn promised, and the turn.
		internal static Action<Player, Player, int, int> onTechSold;
		internal static void TechSold(Player seller, Player buyer, TradeOffer gives, TradeOffer gets) {
			if (onTechSold != null && gives.techs.Count > 0) {
				onTechSold(seller, buyer, gets.gold ?? 0, gets.goldPerTurn);
			}
		}
		// And the AI's hurried production: the city and the gold it paid.
		internal static Action<City, int> onHurry;
		// What the Standard AI's units do by air: a bombing run, an airlift or
		// a drop.
		internal enum Flight { Bombing, Airlift, Drop }
		internal static Action<Player, Flight> onFlight;
		// And culture flips: the city (already the new owner's), the civ
		// it left, and the chance it flipped with.
		internal static Action<City, Player, CultureFlip.Chance> onCultureFlip;
		// And defenceless units taken by an enemy walking onto them
		// (captured, or destroyed by barbarians): the unit, still its
		// owner's, and the taker.
		internal static Action<MapUnit, Player> onUnitTaken;
		// And towns barbarians got into, with what they did there.
		internal static Action<City, City.BarbarianSack> onSacked;
		// And an AI's turn done: how its units stand until the others have
		// moved.
		internal static Action<Player> onTurnPlayed;
		// And techs bought with gold or gold per turn: the buyer and how
		// many.
		internal static Action<Player, int> onTechsBought;
		// A unit the trial counts as a capture for its taker (ZUR-84).
		internal static bool IsCaptive(MapUnit unit) => unit.unitType.isWorker || unit.unitType.isSettler;
	}
}
