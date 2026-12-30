using System;
using System.Collections.Generic;
using System.Linq;
using C7GameData;
using C7GameData.Save;
using Serilog;

namespace C7Engine.AI.Advanced {
	// What the Advanced AI researches: the tech, with everything on the way
	// to it, that brings the most for its beakers. A tech is worth what it
	// lets this empire do now: a better government, buildings its cities
	// would build, better soldiers, land across the sea, a free tech for the
	// first to learn it, and what the rivals would pay for it.
	//
	// UNVERIFIED: the weights are the AI's judgement, not Civ3's rules.
	internal static class ResearchPlanner {
		public const string Switch = "planned-research";

		public static bool On(Player player) => player != null && player.IsAdvancedAi && AiExperiments.Has(player, Switch) && player.cities.Count > 0;

		// The turns a gain is counted over.
		private const float Horizon = 40;

		private static readonly ILogger log = Log.ForContext(typeof(ResearchPlanner));

		// While nothing has been spent on the tech under way, another costs
		// nothing: the first of the game is chosen before we have a city, and
		// what we trade for changes what is best.
		public static void Reconsider(Player player, GameData gameData) {
			if (!On(player) || player.freeTechsRemaining > 0 || player.currentlyResearchedTech == null) {
				return;
			}
			// (What we want no more is left whatever it has cost.)
			if ((player.beakers > 0 || player.turnsResearched > 0) && !Conquest.HoldsOff(player, Tech.FindById(gameData.techs, player.currentlyResearchedTech))) {
				return;
			}
			List<Tech> available = player.GetAvailableTechsToResearch(gameData.techs).ToList();
			Tech best = Choose(player, gameData, available);
			if (best != null && best.id != player.currentlyResearchedTech) {
				player.ResearchQueue.Clear();
				player.AddTechItemToResearchQueue(best);
				player.SetCurrentlyResearchedTech(best.id);
			}
		}

		public static Tech Choose(Player player, GameData gameData, List<Tech> available) {
			if (available.Count == 0) {
				return null;
			}
			if (available.Exists(t => !Conquest.HoldsOff(player, t))) {
				available = available.Where(t => !Conquest.HoldsOff(player, t)).ToList();
			}
			Values values = new(player, gameData);
			// The free tech for the first to learn Philosophy: the dearest
			// thing we want.
			HashSet<Tech> toRule = WayToRule(player, gameData, values);
			if (player.freeTechsRemaining > 0) {
				if (toRule != null && available.Exists(toRule.Contains)) {
					available = available.Where(toRule.Contains).ToList();
				}
				Tech prize = available.MaxBy(t => values.Of(t) + t.Cost * gameData.map.techRate / 10f);
				log.Debug("{Player} takes {Tech} for nothing", player, prize.Name);
				return prize;
			}
			if (AdvancedTuning.Get(player, GranaryKnob) >= .5 && BuildPlanner.TechForGranaries(player) is Tech stores && PathTo(player, gameData, stores) is HashSet<Tech> toStores
					&& toStores.Sum(values.Cost) <= SmallTech * gameData.map.techRate / 10 && available.Find(toStores.Contains) is Tech first) {
				log.Debug("{Player} researches {Tech} for its granaries", player, first.Name);
				return first;
			}
			if (TechForGuards(player, gameData, values) is Tech spears && PathTo(player, gameData, spears) is HashSet<Tech> toSpears && available.Find(toSpears.Contains) is Tech stand) {
				log.Debug("{Player} researches {Tech} for its guards", player, stand.Name);
				return stand;
			}
			Tech best = null;
			HashSet<Tech> bestPath = null;
			float bestRatio = 0;
			Tech gift = Gift(player, gameData), last = null;
			if (toRule != null && StepToRule(player, gameData, values, available, toRule, gift) is Tech step) {
				log.Debug("{Player} researches {Tech} for a better government", player, step.Name);
				return step;
			}
			if (gift != null && PathTo(player, gameData, gift) is HashSet<Tech> toGift) {
				// The tech to take as the gift: with all it needs learned
				// before the one that brings it, it costs nothing itself.
				float beakers = Math.Max(3, player.BeakersPerTurn());
				foreach (Tech prize in gameData.techs) {
					if (player.knownTechs.Contains(prize.id) || prize.EraCivilopediaName == EraUtils.HIDDEN_CVLPD || toGift.Contains(prize)) {
						continue;
					}
					HashSet<Tech> path = PathTo(player, gameData, prize);
					if (path == null || path.Any(t => t.EraCivilopediaName != gift.EraCivilopediaName)) {
						continue;
					}
					path.UnionWith(toGift);
					path.Remove(prize);
					float cost = path.Sum(values.Cost);
					float turns = TurnsToLearn(cost, beakers), odds = GiftOdds(player, gameData.turn + turns);
					float prizeWorth = values.Of(prize) + .3f * values.Cost(prize);
					float worth = path.Sum(values.Of) - values.GiftWorth(gift) + odds * prizeWorth;
					float ratio = worth / Math.Max(1, cost) * (float)Math.Pow(.97, path.Count - 1);
					// Beakers spent on anything else first make it later, and
					// us less likely to be the first.
					ratio += (odds - GiftOdds(player, gameData.turn + turns + 1)) * prizeWorth / (beakers + .3f * turns);
					// A government is worth going straight for: the small techs
					// others start with can be had by trade later.
					if (odds >= Beeline && gameData.governments.Exists(g => g.prerequisiteTech == prize.id && !g.transitionType && gameData.rules.AllowsGovernment(g))) {
						ratio += 100;
					}
					if (ratio > bestRatio) {
						(best, bestPath, bestRatio, last) = (prize, path, ratio, gift);
					}
				}
			}
			foreach (Tech target in gameData.techs) {
				if (player.knownTechs.Contains(target.id) || target.EraCivilopediaName == EraUtils.HIDDEN_CVLPD) {
					continue;
				}
				HashSet<Tech> path = PathTo(player, gameData, target);
				if (path == null || path.Any(t => Conquest.HoldsOff(player, t))) {
					continue;
				}
				float worth = path.Sum(values.Of), cost = path.Sum(values.Cost);
				// A long way off, much can change.
				float ratio = worth / Math.Max(1, cost) * (float)Math.Pow(.97, path.Count - 1);
				if (ratio > bestRatio) {
					(best, bestPath, bestRatio, last) = (target, path, ratio, null);
				}
			}
			if (best == null) {
				return available[0];
			}
			// Of the steps open now, first those no one we know has: the
			// others may be had by trade in the meantime.
			// And the one that brings a gift only once all else is in place.
			Tech next = available.Where(bestPath.Contains).OrderBy(t => t == last).ThenBy(t => values.Known(t) > 0).ThenByDescending(t => values.Of(t) / values.Cost(t)).FirstOrDefault() ?? available[0];
			log.Debug("{Player} researches {Tech} for {Goal} ({Ratio:0.00}){Gift}", player, next.Name, best.Name, bestRatio, last == null ? "" : ", to be given it");
			return next;
		}

		// The tech whose first learner is given another, if none of the civs we
		// know has it; or null.
		public static Tech Gift(Player player, GameData gameData) {
			return gameData.techs.Find(t => t.BonusTechToFirstCivThatResearches && !player.knownTechs.Contains(t.id)
				&& !gameData.players.Exists(p => !p.IsIndependent && p != player && player.playerRelationships.ContainsKey(p.id) && p.knownTechs.Contains(t.id)));
		}

		// Whether we may still be the first to learn it, and have begun to
		// settle: until then nothing comes before more citizens.
		public static bool InRace(Player player) {
			GameData gameData = EngineStorage.gameData;
			return On(player) && gameData.turn >= RaceFrom && gameData.turn < AdvancedTuning.Get(player, GiftTurnKnob) + 10 && Gift(player, gameData) != null;
		}

		private const int RaceFrom = 40;

		// While Despotism is the best we know, every tile that would make three
		// makes two: nothing brings as much as a better government. (We spent
		// the beakers of 15 to 25 turns on Literature first, for Libraries in
		// towns that make four beakers, and had our revolution around turn 100;
		// strong human players have theirs between turns 50 and 72. Seen with
		// tools/ai-ladder.) The turn from which nothing else is researched
		// first, or 0.
		public const string RuleKnob = "RuleRace";
		// CommerceWorth in the meantime.
		public const string RuleWorthKnob = "RuleWorth";

		// Whether we are after the first better government.
		public static bool RacesToRule(Player player) {
			int from = AdvancedTuning.GetInt(player, RuleKnob);
			GameData gameData = EngineStorage.gameData;
			return from > 0 && gameData.turn >= from && On(player) && player.government.hasTilePenalty && !player.government.transitionType
				&& !player.GetAvailableGovernments(gameData).Exists(g => !g.transitionType && !g.hasTilePenalty);
		}

		// The techs still to learn for the government that brings the most for
		// its beakers, or null if we aren't after one.
		public static HashSet<Tech> WayToRule(Player player, GameData gameData, Values values) {
			if (!RacesToRule(player)) {
				return null;
			}
			HashSet<Tech> best = null;
			float bestRatio = 0;
			foreach (Government g in gameData.governments) {
				if (g.transitionType || g.hasTilePenalty || g.prerequisiteTech == null || !gameData.rules.AllowsGovernment(g)) {
					continue;
				}
				HashSet<Tech> path = PathTo(player, gameData, Tech.FindById(gameData.techs, g.prerequisiteTech));
				if (path == null || path.Count == 0 || path.Any(t => Conquest.HoldsOff(player, t))) {
					continue;
				}
				float ratio = values.Gain(g) / Math.Max(1, path.Sum(values.Cost) - Prize(player, gameData, values, path, Gift(player, gameData)).saved);
				if (ratio > bestRatio) {
					(best, bestRatio) = (path, ratio);
				}
			}
			return best;
		}

		// Whether the free tech is to be the dearest one on the way, with all
		// that one needs learned before the tech that brings it.
		public const string PrizeKnob = "RulePrize";
		public const string SpreadKnob = "GiftSpread";

		// What to learn before the tech that brings a free one goes last of it,
		// and the beakers likely to be saved: for The Republic that is Code of
		// Laws before Philosophy. (Taking Philosophy as soon as we could we were
		// given Code of Laws around turn 50, a third of The Republic's price, and
		// had our revolution 25 to 30 turns later; seen with tools/ai-ladder.)
		private static (HashSet<Tech> before, float saved) Prize(Player player, GameData gameData, Values values, HashSet<Tech> way, Tech gift) {
			(HashSet<Tech> before, float saved) best = (null, 0);
			if (AdvancedTuning.Get(player, PrizeKnob) < .5 || gift == null || PathTo(player, gameData, gift) is not HashSet<Tech> toGift || toGift.Any(t => Conquest.HoldsOff(player, t))) {
				return best;
			}
			float beakers = Math.Max(3, player.BeakersPerTurn());
			foreach (Tech prize in way) {
				if (toGift.Contains(prize) || PathTo(player, gameData, prize) is not HashSet<Tech> before) {
					continue;
				}
				before.UnionWith(toGift);
				before.Remove(prize);
				float odds = GiftOdds(player, gameData.turn + TurnsToLearn(before.Sum(values.Cost), beakers));
				float saved = odds * values.Cost(prize) - before.Where(t => !way.Contains(t)).Sum(values.Cost);
				if (saved > best.saved) {
					best = (before, saved);
				}
			}
			return best;
		}

		// The next step on the way: first what no one we know has, as the rest
		// may be had by trade; and before it the tech that brings a free one, if
		// that is dearer and we are likely enough to be the first.
		private static Tech StepToRule(Player player, GameData gameData, Values values, List<Tech> available, HashSet<Tech> way, Tech gift) {
			HashSet<Tech> steps = way;
			if (Prize(player, gameData, values, way, gift).before is HashSet<Tech> before) {
				return available.Where(before.Contains).OrderBy(t => t == gift).ThenBy(t => values.Known(t) > 0).ThenByDescending(t => values.Of(t) / values.Cost(t)).FirstOrDefault();
			}
			if (gift != null && !way.Contains(gift) && PathTo(player, gameData, gift) is HashSet<Tech> toGift && !toGift.Any(t => Conquest.HoldsOff(player, t))) {
				float detour = toGift.Where(t => !way.Contains(t)).Sum(values.Cost);
				float turns = TurnsToLearn(toGift.Sum(values.Cost), Math.Max(3, player.BeakersPerTurn()));
				int prize = way.Where(t => !toGift.Contains(t) && t.Prerequisites.TrueForAll(q => player.knownTechs.Contains(q.id) || toGift.Contains(q))).Select(values.Cost).DefaultIfEmpty(0).Max();
				if (GiftOdds(player, gameData.turn + turns) * prize > detour) {
					steps = toGift;
				}
			}
			return available.Where(steps.Contains).OrderBy(t => values.Known(t) > 0).ThenByDescending(t => values.Of(t) / values.Cost(t)).FirstOrDefault();
		}

		// How likely we must be to be the first to go straight for it.
		private const float Beeline = .5f;

		// HEURISTIC: how likely we are to be the first if we learn it on the
		// turn. The Standard AIs come to Philosophy between turns 60 and 85
		// (measured with tools/ai-ladder at Monarch).
		private static float GiftOdds(Player player, float turn) => 1 / (1 + (float)Math.Exp((turn - AdvancedTuning.Get(player, GiftTurnKnob)) / AdvancedTuning.Get(player, SpreadKnob)));

		public const string GiftTurnKnob = "GiftTurn";
		public const string ResaleKnob = "ResaleWorth";

		// Whether the tech for granaries comes before all else while our towns
		// would build one before their next settler: with two food a turn each
		// makes twice the settlers with it. (Going straight for Philosophy, we
		// learned Pottery on some maps no earlier than turn 50 to 70, though it
		// takes only a few turns; seen with tools/ai-ladder.)
		public const string GranaryKnob = "GranaryTech";
		// The most it may cost, in Civ3's units: Pottery costs 2.
		private const int SmallTech = 6;

		// The turn from which the tech for the first real guard comes before the
		// way to a better government, once a rival lives near enough to attack;
		// 0: never. (In one game in fourteen we had nothing but Warriors after
		// turn 50, and lost the first towns to whoever came: only half of those
		// games ended well, against three quarters of the others; seen with
		// tools/ai-ladder.)
		public const string GuardTechKnob = "GuardTech";
		// How near.
		private const int RivalsNear = 12;

		// The cheapest tech that lets us build a soldier who can hold a town, if
		// all we have are too weak for that and a rival is near; else null.
		internal static Tech TechForGuards(Player player, GameData gameData, Values values) {
			int from = AdvancedTuning.GetInt(player, GuardTechKnob);
			if (from <= 0 || gameData.turn < from || !values.HasOnlyWarriors || !Empire.Of(player).cities.Exists(c => c.RivalDistance <= RivalsNear)) {
				return null;
			}
			return gameData.unitPrototypes.Where(u => Empire.IsSoldier(u) && u.defense > 1 && !u.unproducible && u.IsProducibleBy(player.civilization) && u.requiredTech != null
					&& !player.knownTechs.Contains(u.requiredTech.id) && u.requiredResources.Count == 0)
				.Select(u => (u.requiredTech, path: PathTo(player, gameData, u.requiredTech))).Where(x => x.path != null && !x.path.Any(t => Conquest.HoldsOff(player, t)))
				.Select(x => (x.requiredTech, cost: x.path.Sum(values.Cost))).Where(x => x.cost <= SmallTech * gameData.map.techRate / 10)
				.OrderBy(x => x.cost).ThenBy(x => x.requiredTech.id.ToString()).Select(x => x.requiredTech).FirstOrDefault();
		}

		// The turns the beakers take us, as our science grows: by .3 a turn in
		// the first hundred (measured likewise).
		private static float TurnsToLearn(float cost, float beakers) => (float)(Math.Sqrt(beakers * beakers + .6 * cost) - beakers) / .3f;

		// The techs still to learn for the target, itself included, or null if
		// it is out of reach. A later era also needs all the techs its
		// forerunners require.
		public static HashSet<Tech> PathTo(Player player, GameData gameData, Tech target) {
			HashSet<Tech> path = new();
			Add(player, target, path);
			int era = Player.EraIndex(target.EraCivilopediaName);
			if (era < 0) {
				return null;
			}
			if (era > player.EraIndex() + 1) {
				return null;
			}
			if (era > player.EraIndex()) {
				foreach (Tech t in gameData.techs) {
					if (t.RequiredForEraAdvancement && t.EraCivilopediaName == player.eraCivilopediaName) {
						Add(player, t, path);
					}
				}
			}
			return path;
		}

		private static void Add(Player player, Tech tech, HashSet<Tech> path) {
			if (player.knownTechs.Contains(tech.id) || !path.Add(tech)) {
				return;
			}
			foreach (Tech t in tech.Prerequisites) {
				Add(player, t, path);
			}
		}

		// What techs are worth to the player this turn, in gold.
		internal sealed class Values {
			private readonly Player player;
			private readonly GameData gameData;
			private readonly Empire empire;
			private readonly List<Player> known;
			private readonly Dictionary<Tech, float> worth = new();
			private readonly Dictionary<Tech, int> cost = new();
			private readonly float growth;
			private float? governmentNow;
			private readonly float attackNow;
			private readonly int defenceNow;

			public Values(Player player, GameData gameData) {
				this.player = player;
				this.gameData = gameData;
				empire = Empire.Of(player);
				known = gameData.players.Where(p => p != player && !p.IsIndependent && !p.defeated && player.playerRelationships.ContainsKey(p.id)).ToList();
				// What helps an empire that is still growing helps more later.
				growth = gameData.turn < 60 ? 2.2f : gameData.turn < 100 ? 1.8f : gameData.turn < 150 ? 1.4f : 1.1f;
				foreach (UnitPrototype u in gameData.unitPrototypes) {
					if (!Empire.IsSoldier(u) || u.unproducible || !u.IsProducibleBy(player.civilization) || !player.HasRequiredTechnology(u) || !CanSupply(u)) {
						continue;
					}
					if (u.attack > 1 && u.attack >= u.defense) {
						attackNow = Math.Max(attackNow, WarPlanner.AttackerWorth(empire, u));
					}
					defenceNow = Math.Max(defenceNow, u.defense);
				}
			}

			public int Cost(Tech t) => cost.TryGetValue(t, out int c) ? c : cost[t] = Math.Max(1, gameData.TechCostFor(t, player));

			// Whether none of the soldiers we could build can hold a town.
			public bool HasOnlyWarriors => defenceNow <= 1;

			// What the government would make a turn beyond the best we know; at
			// least a tenth of that, as it is chosen for a bigger empire.
			public float Gain(Government g) {
				governmentNow ??= BestGovernmentNow();
				return Math.Max(GovernmentPlanner.Worth(player, gameData, g) - governmentNow.Value, Math.Max(1, .1f * governmentNow.Value));
			}

			// What a tech is worth to buy: with it a share of the better
			// government it leads to, while we are after one.
			public float ToBuy(Tech t) => IsOnTheWay(t) ? Math.Max(Of(t), wayWorth * Cost(t)) : Of(t);

			// Whether it leads to the better government we are after.
			public bool IsOnTheWay(Tech t) {
				if (!wayKnown) {
					(way, wayKnown) = (WayToRule(player, gameData, this), true);
					wayWorth = way == null ? 0 : way.Max(Of) / Math.Max(1, way.Sum(Cost));
				}
				return way?.Contains(t) == true;
			}

			private bool wayKnown;
			private HashSet<Tech> way;
			private float wayWorth;

			// How many civs we know have it.
			public int Known(Tech t) => known.Count(p => p.knownTechs.Contains(t.id));

			public float Of(Tech t) => worth.TryGetValue(t, out float w) ? w : worth[t] = Find(t);

			// Whether we have the resources a unit needs, or can't know yet.
			private bool CanSupply(UnitPrototype u) {
				foreach (Resource r in u.requiredResources) {
					if (!player.KnowsAboutResource(r)) {
						continue;
					}
					if (!empire.gameData.GetTradeNetwork().GetResourcesAvailableToCity(player, player.cities.Find(c => c.IsCapital()) ?? player.cities[0]).ContainsKey(r)) {
						return false;
					}
				}
				return true;
			}

			// Whether ships of the kind can cross water ours can't yet.
			private bool OpensSea(UnitPrototype ship) => gameData.terrainTypes.Exists(w => (w.IsSea && !ship.sinksInSea || w.IsOcean && !ship.sinksInOcean) && !player.CanSailSafelyOn(w));

			private float Find(Tech t) {
				float total = 5;
				bool wider = false;

				foreach (Government g in gameData.governments) {
					if (g.transitionType || g.prerequisiteTech != t.id || !gameData.rules.AllowsGovernment(g)) {
						continue;
					}
					governmentNow ??= BestGovernmentNow();
					float gain = GovernmentPlanner.Worth(player, gameData, g) - governmentNow.Value;
					if (gain > 0) {
						// By the time we have it, a young empire is several
						// times the size.
						total += gain * Horizon * (1 + 6 * (float)Math.Exp(-gameData.turn / 35f)) * (float)AdvancedTuning.Get(player, GovernmentPlanner.WorthKnob);
					}
				}

				foreach (Building b in gameData.Buildings) {
					if (b.requiredTech != t || (b.requiredGovernment != null && b.requiredGovernment != player.government)) {
						continue;
					}
					if (b.IsGreatWonder() || b.isSmallWonder) {
						total += b.isForbiddenPalace ? 100 : 15;
						continue;
					}
					total += BuildPlanner.WorthToEmpire(empire, b) * growth;
				}

				foreach (UnitPrototype u in gameData.unitPrototypes) {
					if (u.requiredTech != t || u.unproducible || !u.IsProducibleBy(player.civilization)) {
						continue;
					}
					if (Empire.IsSoldier(u) && CanSupply(u)) {
						total += Conquest.GoldenTechWorth(empire, u);
						if (u.attack > 1 && u.attack >= u.defense) {
							float better = WarPlanner.AttackerWorth(empire, u) / Math.Max(.0001f, attackNow) - 1;
							total += Math.Clamp(better, 0, 2) * WarPlanner.ArmyWorth(empire);
						}
						if (u.defense > defenceNow) {
							total += Math.Min(1.5f, (u.defense - defenceNow) / (float)Math.Max(1, defenceNow)) * (30 + 12 * empire.cities.Count);
						}
						if (Empire.IsSiege(u)) {
							total += WarPlanner.ArmyWorth(empire) * .12f;
						}
					}
					if (AI.SeaRoutes.IsTransport(u) && AI.SeaRoutes.BuildableTransport(player) == null) {
						total += SeaWorth();
					}
					if (u.IsSeaUnit() && OpensSea(u) && Conquest.WantsWiderSeas(player)) {
						wider = true;
					}
				}
				if (wider) {
					total += WarPlanner.ArmyWorth(empire);
				}

				// The first to learn it learns another too.
				if (t == Gift(player, gameData)) {
					total += GiftWorth(t);
				}

				if (t.HasFlag(SaveTech.Flag.DoublesWorkerRate)) {
					total += empire.workers * 25;
				}
				if (t.HasFlag(SaveTech.Flag.EnablesIrrigationEverywhere)) {
					total += empire.cities.Count * 15;
				}
				if (t.EnablesBridges) {
					total += empire.cities.Count * 5;
				}
				foreach (Terraform job in gameData.Terraforms) {
					if (job.RequiredTech == t.id && job.Improvement?.key == Tile.TileOverlays.RAILROAD) {
						total += empire.cities.Sum(c => c.size) * .5f * Horizon;
					}
				}

				// The rivals pay for what only we know: often each with a tech of
				// its own.
				int have = Known(t), lack = known.Count - have;
				if (lack > 0 && !t.CannotBeTraded) {
					total += Cost(t) * (have == 0 ? .14f * (float)AdvancedTuning.Get(player, ResaleKnob) : .05f) * Math.Min(4, lack);
				}
				return total;
			}

			// What the gift is worth if the tech that brings it is learned next:
			// the dearest of those then open.
			public float GiftWorth(Tech gift) => .5f * gameData.techs.Where(x => x != gift && !player.knownTechs.Contains(x.id)
				&& x.EraCivilopediaName != EraUtils.HIDDEN_CVLPD && Player.EraIndex(x.EraCivilopediaName) <= player.EraIndex()
				&& x.Prerequisites.TrueForAll(q => q == gift || player.knownTechs.Contains(q.id))).Select(Cost).DefaultIfEmpty(0).Max();

			private float BestGovernmentNow() {
				Government best = GovernmentPlanner.Best(player, gameData);
				return best == null ? 0 : GovernmentPlanner.Worth(player, gameData, best);
			}

			// Ships: the more land there is that only they reach, and the
			// less there is at home.
			private float SeaWorth() {
				int home = empire.cities.GroupBy(c => c.city.location.continent).Sum(g => empire.SitesOn(g.Key).Count);
				return home > empire.cities.Count / 2 ? 60 : 350;
			}
		}
	}
}
