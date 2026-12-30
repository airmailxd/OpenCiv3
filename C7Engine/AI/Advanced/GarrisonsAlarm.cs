using System;
using System.Collections.Generic;
using System.Linq;
using C7GameData;
using C7GameData.Save;

namespace C7Engine.AI.Advanced {
	// How the guards are paid for and raised when time is short. A Musketman
	// becomes Infantry for ninety gold, a quarter of what hurrying a new one
	// costs. A town of seven or more gives a conscript for one citizen in the
	// turn he is wanted. And while an army that is a match for ours is at our
	// towns all the gold there is goes into guards. (In the games lost on the
	// ladder's upper rungs fourteen old defenders stood in our towns on turn
	// 240, and better arms for all of them would have taken four turns' trade.
	// Then twenty towns fell in ten turns, with six hundred gold and more in the
	// treasury; measured with tools/ai-ladder.)
	internal static partial class Garrisons {
		public const string AlarmKnob = "Alarm";
		public const string LevyKnob = "Levy";

		// Whether everything goes into guards now.
		public static bool Alarmed(Player player) => On(player) && AdvancedTuning.Get(player, AlarmKnob) >= .5 && Empire.Of(player).UnderFire;

		////////////////////////////////////////////////////////////////////
		// Gold

		// The turns over which better arms for the guards are saved up for while
		// there is time.
		private const int ArmsTurns = 4;

		// What better arms for a guard are worth to the city he holds, in shields:
		// as much as another who would do there, where he doesn't.
		public static float RearmingWorth(Player player, MapUnit unit, UnitPrototype better) {
			if (!On(player) || !HasPost(unit) || unit.location.cityAtTile is not City city || city.owner != player) {
				return 0;
			}
			CityFacts c = Empire.Of(player)[city];
			int least = Exposed(c) && (AdvancedTuning.Get(player, KeepUpKnob) > 0 || Alarmed(player)) ? LeastDefence(c.empire) : Math.Min(MatchFor(c), LeastDefence(c.empire));
			return least <= 0 || unit.unitType.defense >= least || better.defense < least
				|| city.location.unitsOnTile.Exists(u => u.owner == player && HasPost(u) && u.unitType.defense >= least) ? 0 : GapWorth(c, 0, 1);
		}

		// Whether that is worth its gold more than what else the gold could do.
		public static bool WorthRearming(Player player, float worth, int cost) => worth > cost * BuildPlanner.CommerceWorth(player);

		// Whether the city makes a guard who can't come too soon.
		public static bool MakesUrgentGuard(City city) => Alarmed(city.owner) && BuildPlanner.MakesGuard(city);

		// The gold wanted for all that.
		public static int ArmsFund(Player player) {
			bool alarm = Alarmed(player);
			if (!On(player) || !alarm && AdvancedTuning.Get(player, KeepUpKnob) <= 0) {
				return 0;
			}
			int fund = 0;
			foreach (MapUnit u in player.units) {
				if (HasPost(u) && u.GetAvailableUpgrade() is UnitPrototype better && u.UpgradeCost(better) is int cost && WorthRearming(player, RearmingWorth(player, u, better), cost)) {
					fund += cost;
				}
			}
			// (GetHurryProductionDetails gives no price for what we can't pay yet.)
			if (alarm && BudgetPlanner.Spends(player)) {
				foreach (City city in player.cities) {
					if (!city.hurriedThisTurn && city.shieldsStored > 0 && !city.isInCivilDisorder && !city.IsInResistance && city.TurnsUntilProductionFinished() > 1 && MakesUrgentGuard(city)) {
						fund += city.HurryGoldCost();
					}
				}
			}
			return fund;
		}

		// The taxes a turn that raise it in time.
		public static int ArmsTaxes(Player player) {
			int fund = ArmsFund(player);
			int turns = fund <= 0 || Alarmed(player) ? 1 : ArmsTurns;
			return fund <= 0 ? 0 : Math.Max(0, (BudgetPlanner.KeepForArms(player) + fund - player.gold + turns - 1) / turns);
		}

		////////////////////////////////////////////////////////////////////
		// The draft

		// How far from the place he is wanted at a guard may be drafted.
		private const int LevyReach = 8;
		// What a conscript, with two hit points, is worth beside the guard a city
		// with Barracks makes.
		private const float ConscriptWorth = .4f;

		// Drafts guards (see City.Draft) for the places short of one, each from
		// the town that misses the citizen least: where one is worth more than the
		// citizen is and the unrest he leaves behind him, and while there is no
		// danger yet only if he comes cheaper than one who is built.
		internal static List<MapUnit> DraftGuards(Player player, GameData gameData) {
			List<MapUnit> drafted = new();
			float weight = (float)AdvancedTuning.Get(player, LevyKnob);
			if (weight <= 0 || !On(player) || player.cities.Count == 0 || (player.government?.draftLimit ?? 0) <= 0 || !player.HasTechEnabling(SaveTech.Flag.EnablesConscription)) {
				return drafted;
			}
			Empire empire = Empire.Refresh(player);
			bool fire = empire.UnderFire;
			foreach (Gap gap in Assign(player).gaps.Where(g => g.least > 1).OrderByDescending(g => g.worth).ToList()) {
				CityFacts best = null;
				float least = gap.worth * ConscriptWorth;
				foreach (CityFacts c in empire.cities) {
					int steps = c.city.location.DistanceTo(gap.tile);
					if (c.city.location.continent != gap.tile.continent || steps > LevyReach || c.city.WhyCannotDraft(gameData) != null
							|| c.city.DraftableUnit(gameData) is not UnitPrototype type || type.defense < gap.least) {
						continue;
					}
					float cost = weight * CostOfDraft(empire, c) + steps;
					if (cost < least && (fire || cost < player.ShieldCost(type) * ConscriptWorth)) {
						(best, least) = (c, cost);
					}
				}
				if (best?.city.Draft(gameData) is not MapUnit unit) {
					continue;
				}
				log.Debug("{Player} drafts {Unit} in {City} for {Place}, worth {Worth:0} against {Cost:0}", player, unit.unitType.name, best.city.name, gap.tile.cityAtTile?.name ?? gap.tile.ToString(), gap.worth * ConscriptWorth, least);
				drafted.Add(unit);
				unit.currentAI = new UnitAI.DefenderAI(UnitAI.DefenderAI.MakeAiDataForDefendInPlace(unit, player));
				unit.Fortify();
				empire = Empire.Refresh(player);
			}
			if (drafted.Count > 0) {
				Assign(player);
			}
			return drafted;
		}

		// What the town loses with him, in shields: his work until another has
		// grown up, and one more citizen unhappy for as long as they resent it.
		private static float CostOfDraft(Empire empire, CityFacts c) =>
			Math.Max(0, Joiners.LossOf(empire, c)) + empire.gameData.rules.TurnPenaltyForEachDraftedCitizen * Math.Max(0, -c.Model.WorthOfFaces(-1, -1));
	}
}
