using System;
using System.Collections.Generic;
using System.Linq;
using C7GameData;
using C7GameData.Save;
using static C7GameData.PlayerRelationship;

namespace C7Engine.AI {
	// Civ3's own rules for when an AI at peace begins to plot a war, and on
	// whom, as Flintlock read them from the C3C 1.22 executable ("All About
	// AI Aggression Levels and War Plotting", 27 Jun 2026,
	// https://forums.civfanatics.com/threads/all-about-ai-aggression-levels-and-war-plotting.703785/;
	// compendium 08, section 3.4.1, and 06, section 6.13), which replace
	// WarCampaign.MaybeStartCampaign's choice to start a war in peacetime:
	// - The per-turn rolls that must all pass before the AI plots a war at
	//   all (RollsToPlot), in place of waiting until it had no wide-open
	//   land left to settle.
	// - Which civ it plots against, by Civ3's target score (Excluded,
	//   TargetScore), in place of the weakest neighbour 1.3 times weaker
	//   than us.
	// Since 21 October there is no check of our strength against the
	// target's before declaring, which the stock code doesn't have, and
	// since the owner's decision, 2026-10-20 ("Defer to Civ3's logic on AI
	// war starting"), none of the engine's own gates either: these rolls
	// and this score alone pick the war (see WarCampaign.PlotWar). A
	// target our land units can reach gets a campaign, declared once its
	// attackers are gathered; one overseas gets the declaration at once.
	//
	// Paired AI trials (8 games of 200 turns, score per civ against the
	// same civs without it): the rolls alone +32 +- 44 on Continents and
	// +76 +- 34 on Pangaea, with 0.7 and 1.0 fewer wars declared; the target
	// score alone +124 +- 67 and +87 +- 109; both together +42 +- 48 and
	// +128 +- 56, with 1.6 fewer cities lost on Pangaea. Adopted.
	public static class StockWarPlotting {
		// Living civs, strongest first. "The power values used here are the
		// same shown on the F8 histograph screen"; UNVERIFIED: the military
		// advisor's strength (Player.CalculateMilitaryStrength) stands in
		// for the histograph's power.
		private static List<Player> ByPower(GameData gameData) {
			return gameData.players.Where(p => !p.IsIndependent && !p.defeated)
				.OrderByDescending(p => p.CalculateMilitaryStrength()).ToList();
		}

		// "PowerRank = 31 if it's the strongest civ in the game, 30 if it's
		// second, and so forth."
		public static int PowerRank(GameData gameData, Player player) {
			int index = ByPower(gameData).IndexOf(player);
			return index < 0 ? 0 : 31 - index;
		}

		private static int DifficultyIndex(GameData gameData) {
			return Math.Max(0, gameData.difficulties.FindIndex(d => d.Name == gameData.gameDifficulty?.Name));
		}

		// "level = civ.AggressionLevel + GameDifficulty // 2 -
		// DifficultyLevelCount // 6" and "return max(-2, min(level, 2))",
		// with "GameDifficulty = 0 for Chieftain". UNVERIFIED: the game's
		// overall AI aggression setting is taken to be Normal, which
		// changes nothing.
		public static int EffectiveAggressionLevel(GameData gameData, Player player) {
			int level = (player.civilization?.aggressionLevel ?? 0) + DifficultyIndex(gameData) / 2
				- Math.Max(1, gameData.difficulties.Count) / 6;
			// An Advanced AI's plan may raise or lower it, within Civ3's
			// range (see PlanEffects).
			level += Advanced.PlanEffects.AggressionShift(player);
			return Math.Clamp(level, -2, 2);
		}

		// The units "with the offensive or defensive AI strategy" are those
		// whose BIQ unit carries that strategy (PRTO "AI Strategy", imported
		// as the AIOffense and AIDefense flags): the Warrior and the Chariot
		// are offensive units there, though no stronger in attack than in
		// defence. Civ3 gives each unit it builds one of its type's
		// strategies; the engine keeps none per unit, so a type with both
		// (the Rifleman, the Legionary) counts as defensive when at least as
		// strong in defence, and as offensive otherwise (UNVERIFIED). Before,
		// the engine guessed by attack against defence, so Warriors counted
		// as defensive: AI civs seemed to have 2.1 defensive and 0.8
		// offensive units per city in AI trials (8 games of 200 turns on
		// Continents), against 1.5 and 1.5 by the BIQ.
		public static bool IsOffensive(UnitPrototype type) {
			if (!type.IsLandUnit() || !type.flags.Contains(SaveUnitPrototype.Flag.AIOffense)) {
				return false;
			}
			return !type.flags.Contains(SaveUnitPrototype.Flag.AIDefense) || type.attack > type.defense;
		}

		public static bool IsDefensive(UnitPrototype type) {
			if (!type.IsLandUnit() || !type.flags.Contains(SaveUnitPrototype.Flag.AIDefense)) {
				return false;
			}
			return !type.flags.Contains(SaveUnitPrototype.Flag.AIOffense) || type.defense >= type.attack;
		}

		public static bool IsOffensive(MapUnit u) => !u.IsArmy() && IsOffensive(u.unitType);

		public static bool IsDefensive(MapUnit u) => !u.IsArmy() && IsDefensive(u.unitType);

		// The treasury, in gold per city, below which the plotting roll
		// counts it too low.
		internal const int LowTreasuryPerCity = 16;

		// Whether the treasury is over so much gold a city. With Wall Streets
		// (small wonders whose treasury earns interest) Civ3 adds 1000 gold
		// over their number: what the interest is earned on (Civ3
		// FUN_00448650 and FUN_00447290).
		internal static bool HasGoldOver(Player player, int perCity) {
			int gold = perCity * player.cities.Count;
			int banks = player.cities.Sum(c => c.constructed_buildings.Count(b => b.building.treasuryEarnsInterest));
			return player.gold > gold + (banks > 0 ? 1000 / banks : 0);
		}

		private static bool OneIn(int n) => n <= 1 || GameData.rng.Next(n) == 0;

		// Whether the AI begins to plot a war this turn: "Each AI player has
		// a chance at the start of each turn to begin plotting war", and
		// every roll must pass.
		public static bool RollsToPlot(GameData gameData, Player player) {
			bool atWar = gameData.players.Any(p => p != player && !p.IsIndependent && !p.defeated && AtWar(player, p));
			// "Have a capital city"
			return player.cities.Find(c => c.IsCapital()) is City capital && Rolls(gameData, player, capital, atWar).All(OneIn);
		}

		// The chance that it does, were it at war or at peace.
		internal static double ChanceToPlot(GameData gameData, Player player, bool atWar) {
			return player.cities.Find(c => c.IsCapital()) is City capital ? Rolls(gameData, player, capital, atWar).Aggregate(1.0, (chance, n) => chance / Math.Max(1, n)) : 0;
		}

		// The rolls in their order: each passes one time in so many.
		private static IEnumerable<int> Rolls(GameData gameData, Player player, City capital, bool atWar) {
			int cities = player.cities.Count;
			// "Roll one in (32 - PowerRank)"
			yield return 32 - PowerRank(gameData, player);
			// "If the game is set to the lowest difficulty, roll one in 32"
			if (DifficultyIndex(gameData) == 0) {
				yield return 32;
			}
			// "Roll one in (12 + -2 * EffectiveAggressionLevel)"
			yield return 12 - 2 * EffectiveAggressionLevel(gameData, player);
			// "If already at war, roll one in 16"
			if (atWar) {
				yield return 16;
			}
			// "If in anarchy, roll one in 8"
			if (player.government?.transitionType == true) {
				yield return 8;
			}
			// "If have fewer than 2 * OCN cities and there are any open city
			// spots on the capital's continent, roll one in 2". UNVERIFIED:
			// the open spots are those the capital's settlers could reach.
			if (cities < 2 * player.GetAdjustedOptimalCityNumber(gameData) && ChooseProducible.NumberOfReachableOpenCitySpots(capital) > 0) {
				yield return 2;
			}
			// "If in a government that experiences war weariness, roll one in 2"
			if (player.government != null && player.government.warWeariness > 0) {
				yield return 2;
			}
			// "If do not have at least one defensive unit per city and one
			// offensive unit per two cities, roll one in 2", and likewise for
			// two defensive units per city and one offensive per two cities,
			// and for two defensive units and one offensive unit per city.
			int defensive = player.units.Count(IsDefensive);
			int offensive = player.units.Count(IsOffensive);
			if (!(defensive >= cities && 2 * offensive >= cities)) {
				yield return 2;
			}
			if (!(defensive >= 2 * cities && 2 * offensive >= cities)) {
				yield return 2;
			}
			if (!(defensive >= 2 * cities && offensive >= cities)) {
				yield return 2;
			}
			// "If treasury is too low, roll one in 2 (too low here means < 16
			// per city", and more with a Wall Street; see HasGoldOver).
			if (!HasGoldOver(player, LowTreasuryPerCity)) {
				yield return 2;
			}
		}

		private static bool HumanRankedFirst(List<Player> byPower, Player target) {
			return target.isHuman && byPower.Count > 0 && byPower[0] == target;
		}

		private static int CommonEnemies(GameData gameData, Player a, Player b) {
			return gameData.players.Count(p => p != a && p != b && !p.IsIndependent && !p.defeated
				&& AtWar(a, p) && AtWar(b, p));
		}

		internal static int MilitaryAlliances(Player a, Player b) {
			return TryGetRelationship(a, b, out PlayerRelationship ab)
				? ab.multiTurnDeals.Count(d => d.dealSubType == DealSubType.MilitaryAlliance) : 0;
		}

		// Whether the target is left out this turn. "Other players with whom
		// the AI has a mutual protection pact are excluded", and "Lastly the
		// AI randomly excludes some players": it rolls "not one in X", with
		// "X = 1 to start", "X += 2 if the AI has a peace treaty with the
		// target", "X += 2 for each common enemy the AI and the target have"
		// and "X += 2 for each military alliance the AI and the target
		// have"; Flintlock's post #8: "This check is reversed from all the
		// others", so the target stays in only on the one in X. "The AI will
		// skip this check if the target is a human player who is ranked
		// first in power." And "Each player has a cooldown timer that may
		// exclude them. I believe this blocks war plotting within 8 turns of
		// signing peace": the timer is in the code he read; its length
		// (PeaceCooldownTurns) is UNVERIFIED, his belief only.
		public static bool Excluded(GameData gameData, Player ai, Player target) {
			if (Pacts.HasDeal(ai, target, DealSubType.MutualProtectionPact)) {
				return true;
			}
			if (InPeaceCooldown(gameData, ai, target)) {
				return true;
			}
			// An Advanced AI's plan may name the rival to fight, or one to
			// leave alone (see PlanEffects).
			switch (Advanced.PlanEffects.Stance(ai, target)) {
				case RivalStance.Friend:
					return true;
				case RivalStance.Target:
					return false;
			}
			return !OneIn(OddsAgainst(gameData, ai, target));
		}

		// The target stays in one time in so many.
		internal static int OddsAgainst(GameData gameData, Player ai, Player target) {
			if (HumanRankedFirst(ByPower(gameData), target)) {
				return 1;
			}
			return 1 + (HasPeaceTreaty(gameData, ai, target) ? 2 : 0) + 2 * CommonEnemies(gameData, ai, target) + 2 * MilitaryAlliances(ai, target);
		}

		public const int PeaceCooldownTurns = 8;

		// Whether ai and target made peace too recently for ai to plot a new
		// war on target (see Excluded), or target paid it tribute too
		// recently (see TributeDemands.PaidForPeace).
		public static bool InPeaceCooldown(GameData gameData, Player ai, Player target) {
			// Civ3's AI promises nothing for tribute but a better attitude.
			if (!Civ3War.On(ai) && TributeDemands.PaidForPeace(gameData, ai, target)) {
				return true;
			}
			return TryGetRelationship(ai, target, out PlayerRelationship r) && r.peaceSignedTurn >= 0
				&& gameData.turn - r.peaceSignedTurn < PeaceCooldownTurns;
		}

		// Whether a peace treaty that ended a war between the two still runs.
		// The peace the engine gives two civs that meet, a deal from turn 0,
		// isn't one: of 92 pairs of AI civs in contact in Civ3 saves up to
		// turn 230, none had a treaty, and 69 were at peace.
		private static bool HasPeaceTreaty(GameData gameData, Player a, Player b) {
			return TryGetRelationship(a, b, out PlayerRelationship ab) && ab.multiTurnDeals.Any(d => d.dealSubType == DealSubType.Peace
				&& d.turnStartDeal > 0 && gameData.turn < d.turnStartDeal + gameData.rules.DefaultDealDuration);
		}

		internal static bool HasPeaceOrPact(GameData gameData, Player a, Player b) {
			return HasPeaceTreaty(gameData, a, b) || Pacts.HasDeal(a, b, DealSubType.MutualProtectionPact);
		}

		// The target score: "Higher values mean more attractive targets"
		// (Civ3 FUN_0043b090).
		public static int TargetScore(GameData gameData, Player ai, Player target) {
			List<Player> byPower = ByPower(gameData);
			int powerRank = byPower.IndexOf(target) < 0 ? 0 : 31 - byPower.IndexOf(target);
			// "To start, X = 2 * (PlayerCount - 32 + PowerRank)."
			// Barbarians count as a player: Civ3's saves have them among the
			// players in the game.
			int x = 2 * (byPower.Count + 1 - 32 + powerRank);
			// "If the AI has a capital, X = X + 64 // NearestCityDistance"
			City capital = ai.cities.Find(c => c.IsCapital());
			if (capital != null && target.cities.Count > 0) {
				// Only their cities on the capital's landmass.
				int distance = target.cities.Where(c => c.location.continent == capital.location.continent)
					.Select(c => capital.location.DistanceTo(c.location)).DefaultIfEmpty(int.MaxValue).Min();
				x += 64 / Math.Max(1, distance);
			}
			// "DiploEffect = 8 if furious toward the target, 4 if annoyed, 2
			// if cautious, 1 if polite, and 0 if gracious."
			x += Attitudes.Level(gameData, ai, target) switch {
				AttitudeLevel.Furious => 8,
				AttitudeLevel.Annoyed => 4,
				AttitudeLevel.Cautious => 2,
				AttitudeLevel.Polite => 1,
				_ => 0,
			};
			// "X = X + 4 if LandUnitsPerCity is 0, + 2 if it's 1, + 1 if
			// it's 2, and + 0 if it's 3 or more."
			int perCity = target.units.Count(u => IsOffensive(u) || IsDefensive(u)) / Math.Max(1, target.cities.Count);
			x += perCity switch { 0 => 4, 1 => 2, 2 => 1, _ => 0 };
			// "If target is in anarchy, X = X + 1"
			if (target.government?.transitionType == true) {
				x += 1;
			}
			// "If the target is a human player ranked top in power and twice
			// as powerful as the second-ranked player, X = 2 * X"
			if (HumanRankedFirst(byPower, target) && byPower.Count > 1
					&& target.CalculateMilitaryStrength() >= 2 * byPower[1].CalculateMilitaryStrength()) {
				x *= 2;
			}
			// "If the AI has a resource trade with the target, X = 3 * X // 4"
			if (TryGetRelationship(ai, target, out PlayerRelationship ours)
					&& ours.multiTurnDeals.Any(d => d.dealSubType is DealSubType.ResourcePerTurn or DealSubType.LuxuryPerTurn)) {
				x = 3 * x / 4;
			}
			// "For each common enemy that the AI and the target share, X = 2
			// * X // 3"
			for (int i = CommonEnemies(gameData, ai, target); i > 0; --i) {
				x = 2 * x / 3;
			}
			// "If the AI and the target do not share a continent, X = X //
			// 2"; "Two players are considered to share a continent if they
			// both have at least one city on it."
			HashSet<int> ourLand = ai.cities.Select(c => c.location.continent).ToHashSet();
			if (!target.cities.Any(c => ourLand.Contains(c.location.continent))) {
				x /= 2;
			}
			// "If the target has a peace treaty or mutual protection pact
			// with any player, X = X // 2."
			if (gameData.players.Any(p => p != target && !p.IsIndependent && !p.defeated && HasPeaceOrPact(gameData, target, p))) {
				x /= 2;
			}
			// "If the AI has a peace treaty or mutual protection pact with
			// the target, X = X // 2."
			if (HasPeaceOrPact(gameData, ai, target)) {
				x /= 2;
			}
			// "X = X // (AllianceCount + 1)": the alliances the two have.
			x /= MilitaryAlliances(ai, target) + 1;
			// And over what the wars with them have cost us more than them,
			// by our cities ("DamageBalance"). UNVERIFIED: the losses of a
			// war under way stand in for Civ3's memory of them.
			x /= Math.Max(0, PeaceAI.WarLosses(ai, target) - PeaceAI.WarLosses(target, ai)) / Math.Max(1, ai.cities.Count) + 1;
			// The rival an Advanced AI's plan names is the one it picks
			// (see PlanEffects).
			if (Advanced.PlanEffects.Stance(ai, target) == RivalStance.Target) {
				x += PlanTargetBonus;
			}
			return x;
		}

		// More than any stock score can reach (they run to about 100).
		internal const int PlanTargetBonus = 1000;
	}
}
