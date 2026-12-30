using System;
using System.Collections.Generic;
using System.Linq;
using C7GameData;
using Serilog;

namespace C7Engine.AI.Advanced {
	// The Advanced AI's rates: as much for luxuries as saves more citizens
	// from entertaining than it costs, then as much science as leaves the
	// treasury what it needs.
	//
	// UNVERIFIED: the weights are the AI's judgement, not Civ3's rules.
	internal static class BudgetPlanner {
		private static readonly ILogger log = Log.ForContext(typeof(BudgetPlanner));

		public const string Switch = "planned-budget";
		public const string SpendKnob = "SpendLeast";
		public const string UpgradeKnob = "UpgradeWorth";
		public const string ExactKnob = "ExactResearch";
		public const string RulePurseKnob = "RulePurse";
		public const string IdleKnob = "IdleGold";

		// The gold kept while we are after a better government.
		private const int RaceReserve = 10;

		public static bool On(Player player) => player != null && player.IsAdvancedAi && AiExperiments.Has(player, Switch) && player.cities.Count > 0;

		// What a citizen's work is worth in gold, for one made an entertainer.
		private const float CitizenGold = 3.2f;

		// The gold the treasury keeps for the unforeseen.
		public static int KeepFor(Player player, GameData gameData) {
			int loss = Math.Max(0, -player.CalculateGoldPerTurn());
			return (gameData.turn < 60 ? 0 : 2 * player.cities.Count) + 5 * loss + Broker.Saving(player) + Conquest.PeaceFund(player, gameData).fund;
		}

		// The same when it goes into better weapons: what was put by for an ally
		// or for peace may go too.
		internal static int KeepForArms(Player player) => player.cities.Count + 5 * Math.Max(0, -player.CalculateGoldPerTurn());

		// What the taxes bring a turn at the highest rate the government allows.
		internal static int MostTaxes(Player player) {
			(int science, int tax) = (player.scienceRate, player.taxRate);
			player.taxRate = Math.Min(player.maxRate, 10 - player.luxuryRate);
			player.scienceRate = 10 - player.luxuryRate - player.taxRate;
			int income = player.CalculateGoldPerTurn();
			(player.scienceRate, player.taxRate) = (science, tax);
			return Math.Max(0, income);
		}

		public static void SetRates(Player player, GameData gameData) {
			int most = player.maxRate;
			bool planned = CitizenPlanner.On(player);
			int luxury = planned ? CitizenPlanner.BestLuxuryRate(gameData, player, Math.Min(most, player.maxLuxuryRate))
				: LuxuryRate(player, gameData, Math.Min(most, player.maxLuxuryRate));
			player.luxuryRate = luxury;
			player.scienceRate = 0;
			player.taxRate = 10 - luxury;
			// Those whose moods the rate doesn't mend entertain.
			if (planned) {
				CitizenPlanner.PlaceAll(gameData, player);
			} else {
				foreach (City city in player.cities) {
					CityInteractions.ReassignAllCitizens(gameData, city);
				}
			}

			if (PlayerAI.NothingToResearch(player)) {
				player.ApplyGovernmentRateCap();
				return;
			}
			int fixedGold = player.CalculateGoldPerTurn() - PlayerAI.CityTaxesAndWealth(player);
			// Until the first better government gold buys little but science.
			bool race = AdvancedTuning.Get(player, RulePurseKnob) >= .5 && ResearchPlanner.RacesToRule(player);
			int reserve = race ? RaceReserve : Reserve(player, gameData);
			// The treasury over the reserve is spent over ten turns; under it,
			// it is filled in twenty.
			int over = player.gold - reserve;
			int wanted = over >= 0 ? -over / (race ? 1 : 10) : Math.Max(1, -over / 20);
			// An ally, or peace, is worth a turn or two of research.
			int saving = Math.Max(Broker.Saving(player), Conquest.PeaceFund(player, gameData).asked);
			if (saving > player.gold) {
				wanted = Math.Max(wanted, (saving - player.gold + 1) / 2);
			}
			// Better weapons for the army are worth more research (see
			// ConquestRearming.cs).
			if (Conquest.RearmTaxes(player) is int arms and > 0) {
				wanted = Math.Max(wanted, arms);
			}
			int army = Conquest.ArmyTaxes(player);
			if (army > 0) {
				wanted = Math.Max(wanted, army);
			}
			// So are those for guards (see GarrisonsAlarm.cs).
			int guards = Garrisons.ArmsTaxes(player);
			if (guards > 0) {
				wanted = Math.Max(wanted, guards);
			}
			int science = Math.Min(most, 10 - luxury);
			while (true) {
				player.scienceRate = science;
				player.taxRate = 10 - luxury - science;
				if (science == 0 || (player.taxRate <= most && fixedGold + PlayerAI.CityTaxesAndWealth(player) >= wanted)) {
					break;
				}
				if (player.taxRate >= most) {
					break;
				}
				--science;
			}
			if (AdvancedTuning.Get(player, ExactKnob) >= .5) {
				PayExactly(player, gameData, most, () => Conquest.RearmTaxes(player) <= 0 && army <= 0 && guards <= 0
					&& player.gold + fixedGold + PlayerAI.CityTaxesAndWealth(player) >= Math.Max(saving, reserve / 2));
			}
			player.ApplyGovernmentRateCap();
			if (log.IsEnabled(Serilog.Events.LogEventLevel.Debug)) {
				log.Debug("{Player}: {Gold} gold, wants {Wanted} a turn (reserve {Reserve}, saving {Saving}, arms {Arms}, guards {Guards}), {Fixed} beside taxes: science {Science}, luxury {Luxury}, taxes {Tax}: {Income} a turn, {Beakers} beakers",
					player, player.gold, wanted, reserve, saving, Conquest.RearmTaxes(player), guards, fixedGold, player.scienceRate, player.luxuryRate, player.taxRate, player.CalculateGoldPerTurn(), player.BeakersPerTurn());
			}
			// Science may round the last luxury away.
			foreach (City city in player.cities) {
				if (city.RecalculateCitizenMoods(gameData) == City.Mood.Unhappy) {
					CityInteractions.ReassignAllCitizens(gameData, city);
				}
			}
		}

		// Beakers beyond a tech's price are lost. So in the turn that can pay for
		// the rest of it, science gets as much as that takes and no more: the
		// rest of the trade is worth more as gold, and the treasury can lend a
		// little to be done a turn sooner. The rules' shortest time for a tech is
		// as good a reason: what is paid sooner than that brings it no sooner.
		internal static void PayExactly(Player player, GameData gameData, int most, Func<bool> affords) {
			Tech tech = Tech.FindById(gameData.techs, player.currentlyResearchedTech);
			int left = tech == null ? 0 : gameData.TechCostFor(tech, player);
			// (One paid for already is learned before this turn's beakers come.)
			if (left <= 0) {
				return;
			}
			int turns = Math.Max(1, player.rules.MinimumResearchTime - player.turnsResearched);
			// With something to spare: a tile may be lost to an enemy, and the
			// corruption is reckoned again when the turn ends.
			int enough = (left + turns - 1) / turns;
			enough += Math.Max(2, enough / 25);
			(int science, int tax) = (player.scienceRate, player.taxRate);
			for (int rate = Math.Max(0, science + tax - most); rate <= Math.Min(most, science + tax); ++rate) {
				player.scienceRate = rate;
				player.taxRate = science + tax - rate;
				if (player.BeakersPerTurn() >= enough && (rate <= science || affords())) {
					return;
				}
			}
			(player.scienceRate, player.taxRate) = (science, tax);
		}

		////////////////////////////////////////////////////////////////////
		// What the gold is spent on

		// Whether its gold goes where it brings most (see Spend), under a
		// government whose people work for pay.
		public static bool Spends(Player player) => On(player) && BuildPlanner.On(player) && AdvancedTuning.Get(player, SpendKnob) > 0
			&& player.government.hurryingType == Government.HurryProductionType.PaidLabor;

		// Finishes what the cities build and upgrades units, first what brings
		// the most shields' worth for its gold: three gold a shield for an
		// upgrade, four for a new unit or building. What brings less than
		// SpendLeast for each gold is left, unless science has all it can take
		// and the gold would only pile up.
		public static void Spend(Player player, GameData gameData) {
			Conquest.HurryArmy(player);
			float least = LeastWorth(player, gameData);
			List<(float value, int cost, bool planned, Action act)> options = new();
			foreach (City city in player.cities) {
				// From an empty box it costs double. (UNVERIFIED: whether Civ3 lets
				// a part of the spaceship be bought. Its players write of building
				// up shields for them beforehand, so we don't buy any.)
				if (city.hurriedThisTurn || city.itemBeingProduced == null || city.shieldsStored == 0 || city.TurnsUntilProductionFinished() <= 1
						|| city.itemBeingProduced.populationCost >= city.residents.Count || city.itemBeingProduced is Building { IsSpaceshipPart: true }) {
					continue;
				}
				int missing = player.ShieldCost(city.itemBeingProduced) - city.shieldsStored;
				City.HurryProductionDetails details = city.GetHurryProductionDetails();
				if (missing > 0 && details.errorMessage == null && details.goldCost > 0) {
					options.Add((BuildPlanner.ScoreOf(city) * missing / details.goldCost, details.goldCost, Garrisons.MakesUrgentGuard(city), () => city.HurryProduction()));
				}
			}
			float army = ArmyWorth(player);
			bool byStrength = AdvancedTuning.Get(player, UpgradeKnob) >= .5;
			Empire empire = Empire.Of(player);
			foreach (MapUnit unit in player.units) {
				if (unit.GetAvailableUpgrade() is not UnitPrototype better || Conquest.KeepsAsHerald(unit) || !Conquest.StaysSoldier(unit.unitType, better)) {
					continue;
				}
				int cost = unit.UpgradeCost(better);
				float shields = byStrength ? BetterBy(empire, unit.unitType, better) : better.shieldCost - unit.unitType.shieldCost;
				float worth = !Empire.IsSoldier(better) ? .3f
					: Empire.IsAttacker(better) || Empire.IsSiege(better) || unit.currentAI is WarCampaign.MemberAI ? army
					: Garrisons.HasPost(unit) && Garrisons.IsExposed(player, unit.location.cityAtTile) ? army / 2 : .3f;
				// (An elite would be a veteran again.)
				if (Conquest.MayLead(player, unit)) {
					worth *= EliteShare;
				}
				float guards = Garrisons.RearmingWorth(player, unit, better), brought = Math.Max(worth * shields, guards);
				options.Add((cost <= 0 ? 99 : brought / cost, cost, Conquest.IsRearming(player, unit) || Garrisons.WorthRearming(player, guards, cost), () => unit.UpgradeTo(better)));
			}
			int keep = KeepFor(player, gameData), keepForArms = KeepForArms(player);
			// What the guards still want once those that can be paid for have been.
			int? guardsWant = null;
			// (The gold for those still on their way to a town with Barracks isn't
			// spent on anything else. And what the army's plan has raised the gold
			// for is paid for: it lay idle for up to thirty turns in most games
			// while the soldiers waited, as at peace they weren't worth SpendLeast;
			// seen with tools/ai-ladder.)
			foreach ((float value, int cost, bool planned, Action act) in options.OrderByDescending(o => o.planned).ThenByDescending(o => o.value)) {
				if (value < least && !planned) {
					break;
				}
				if (player.gold - cost >= (planned ? keepForArms : keep + Conquest.RearmFund(player) + Conquest.ArmyFund(player) + (guardsWant ??= Garrisons.ArmsFund(player)))) {
					act();
				}
			}
		}

		// The least a gold must bring now, in shields' worth, to be spent.
		internal static float LeastWorth(Player player, GameData gameData) {
			float least = (float)AdvancedTuning.Get(player, SpendKnob);
			return player.gold > 2 * Reserve(player, gameData) && player.scienceRate >= Math.Min(player.maxRate, 10 - player.luxuryRate)
				? Math.Min(least, (float)AdvancedTuning.Get(player, IdleKnob)) : least;
		}

		// What a shield spent on the army is worth now.
		internal static float ArmyWorth(Player player) => BuildPlanner.War(player) is { urgency: not WarPlanner.Urgency.Peace } war ? war.worth : 1;

		// What better weapons are worth to an elite, who may yet bring us a great
		// leader, beside what they are to others.
		internal const float EliteShare = .6f;

		// What an upgrade brings, in shields: those it would take of the old
		// unit to fight as well as the new one. (A Cavalry costs ten shields
		// more than a Knight and wins far more of its fights.)
		internal static float BetterBy(Empire empire, UnitPrototype old, UnitPrototype better) {
			float more = better.shieldCost - old.shieldCost;
			if (Empire.IsAttacker(old) && Empire.IsAttacker(better)) {
				float then = WarPlanner.AttackerWorth(empire, better) * better.shieldCost, now = WarPlanner.AttackerWorth(empire, old) * old.shieldCost;
				more = old.shieldCost * (then / Math.Max(.01f, now) - 1);
			} else if (Empire.IsSiege(old) && Empire.IsSiege(better)) {
				more = old.shieldCost * (better.bombard * better.rateOfFire / (float)Math.Max(1, old.bombard * old.rateOfFire) - 1);
			}
			return Math.Clamp(more, better.shieldCost - old.shieldCost, 2 * better.shieldCost);
		}

		internal static int Reserve(Player player, GameData gameData) {
			if (gameData.turn < 60) {
				return 5;
			}
			int reserve = 20 + 3 * player.cities.Count + Conquest.PeaceFund(player, gameData).fund;
			// Gold finishes what a war is short of.
			if (WarPlanner.IsPlanningWar(player) && player.government.hurryingType == Government.HurryProductionType.PaidLabor) {
				reserve *= 2;
			}
			return reserve;
		}

		// The luxury rate that costs the least: each tenth takes a tenth of
		// the commerce, and gives each city a face for each commerce.
		private static int LuxuryRate(Player player, GameData gameData, int most) {
			player.luxuryRate = 0;
			List<(int slack, int entertainers, int commerce, float perCommerce)> cities = new();
			int total = 0;
			foreach (City city in player.cities) {
				(int slack, int entertainers) = Slack(city, gameData);
				int commerce = city.TotalCommerce() - city.CurrentCommerceYieldRaw(respectCivilDisorder: false).corrupted;
				float boost = 1 + city.EffectiveBuildings().Count(b => b.building.increasesLuxury) / 2f;
				total += commerce;
				// With everyone at work: each entertainer is one more to
				// please, and pleases one less.
				cities.Add((slack - 2 * entertainers, entertainers, commerce, boost));
			}
			int best = 0;
			float least = float.MaxValue;
			for (int rate = 0; rate <= most; ++rate) {
				float cost = total * rate / 10f;
				foreach ((int slack, int _, int commerce, float boost) in cities) {
					int faces = (int)((commerce * rate + 5) / 10 * boost);
					int unhappy = -(slack + faces);
					if (unhappy > 0) {
						cost += (unhappy + 1) / 2 * CitizenGold;
					}
				}
				if (cost < least - .01f) {
					(best, least) = (rate, cost);
				}
			}
			return best;
		}

		// How many more citizens could turn unhappy before the city riots
		// (negative: it does), and its entertainers.
		private static (int slack, int entertainers) Slack(City city, GameData gameData) {
			city.RecalculateCitizenMoods(gameData);
			int happy = 0, unhappy = 0, entertainers = 0;
			foreach (CityResident r in city.residents) {
				if (r.citizenType.IsDefaultCitizen) {
					happy += r.mood == CityResident.Mood.Happy ? 1 : 0;
					unhappy += r.mood == CityResident.Mood.Unhappy ? 1 : 0;
				} else if (r.citizenType.Luxuries > 0) {
					++entertainers;
				}
			}
			return (happy - unhappy, entertainers);
		}
	}
}
