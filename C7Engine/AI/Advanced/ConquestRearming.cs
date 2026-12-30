using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using C7GameData;

namespace C7Engine.AI.Advanced {
	// Better weapons for the whole army at once. A Knight becomes Cavalry for
	// thirty gold and wins about twice as many of its fights, but only in a town
	// with Barracks, and the treasury never held more than a few of them cost.
	// (Of 22 Knights we had on learning Military Tradition, half were Knights
	// still forty turns later, while all of them would have cost less than three
	// turns of research; measured with tools/ai-ladder on Demigod.) So the
	// soldiers with nothing to do go to the nearest such town, and the taxes are
	// raised until they are paid for.
	internal static partial class Conquest {
		public const string RearmKnob = "Rearm";
		public const string PeaceArmsKnob = "ArmsAtPeace";

		// The most turns a soldier walks for it, and how many of the nearest
		// towns are looked at.
		private const int MostRearmWalk = 5, RearmTowns = 3;
		// The turns in which the gold for those who are there is raised, and
		// the most turns of our taxes they may all cost.
		private const int RearmTurns = 2, MostRearmTurns = 8;

		// What an upgrade brings for each gold, in shields.
		private static float BargainOf(Empire empire, UnitPrototype type, UnitPrototype better, int cost) => cost <= 0 ? 99 : BudgetPlanner.BetterBy(empire, type, better) / cost;

		// Which of the army's idle soldiers get better weapons now, and where:
		// the best bargains first, as many as our taxes pay for.
		private static void PlanRearming(State s, Player us) {
			s.rearming.Clear();
			float least = (float)AdvancedTuning.Get(us, RearmKnob);
			if (least <= 0 || !BudgetPlanner.On(us)) {
				return;
			}
			GameData gameData = EngineStorage.gameData;
			Empire empire = Empire.Of(us);
			if (AdvancedTuning.Get(us, PeaceArmsKnob) < .5) {
				// Then only what is worth as much as all else that gold buys.
				least = Math.Max(least, BudgetPlanner.LeastWorth(us, gameData) / BudgetPlanner.ArmyWorth(us));
			}
			List<City> towns = us.cities.Where(c => c.EffectiveBuildings().Any(b => b.building.providesVeteranGroundUnits)).ToList();
			Dictionary<City, HashSet<Resource>> goods = new();
			Dictionary<(City, UnitPrototype), UnitPrototype> upgrades = new();
			UnitPrototype BetterIn(City town, UnitPrototype type) {
				if (!upgrades.TryGetValue((town, type), out UnitPrototype better)) {
					if (!goods.TryGetValue(town, out HashSet<Resource> here)) {
						goods[town] = here = town.GetAvailableResources(gameData).Keys.ToHashSet();
					}
					upgrades[(town, type)] = better = type.actions.Contains(UnitAction.Upgrade) ? type.GetProducibleUpgrade(town, here) : null;
				}
				return better;
			}
			Dictionary<(City, bool), Reach> reaches = new();
			float TurnsTo(City town, MapUnit u) {
				if (u.location == town.location) {
					return 0;
				}
				if (!reaches.TryGetValue((town, u.unitType.isWheeled), out Reach reach)) {
					reaches[(town, u.unitType.isWheeled)] = reach = new(us, town.location, wheels: u.unitType.isWheeled);
				}
				return reach.TurnsOf(u);
			}
			// (With nobody to fight, the army isn't in the pool.)
			List<MapUnit> idle = (s.pool.Count > 0 || s.stacks.Count > 0 ? s.pool : us.units.Where(u => (IsFighter(u) || IsGun(u)) && u.location != null && CanJoin(us, u)))
				.Where(u => PlayerAI.IsStillOurs(u, us) && (IsFighter(u) || IsGun(u)) && !u.IsArmy() && !u.IsInArmy() && !u.IsLoaded() && !KeepsAsHerald(u)).ToList();
			List<(MapUnit unit, City town, float bargain, int cost, float turns)> wants = new();
			foreach (MapUnit u in idle) {
				(MapUnit unit, City town, float bargain, int cost, float turns) best = default;
				foreach (City town in towns.Where(t => t.location.continent == u.location.continent).OrderBy(t => t.location.DistanceTo(u.location)).ThenBy(t => t.id.ToString()).Take(RearmTowns)) {
					if (BetterIn(town, u.unitType) is not UnitPrototype better || !StaysSoldier(u.unitType, better)) {
						continue;
					}
					int cost = u.UpgradeCost(better);
					float bargain = BargainOf(empire, u.unitType, better, cost) * (MayLead(us, u) ? BudgetPlanner.EliteShare : 1);
					if (bargain < least || best.town != null && best.turns == 0) {
						continue;
					}
					float turns = TurnsTo(town, u);
					if (turns <= MostRearmWalk && (best.town == null || turns < best.turns)) {
						best = (u, town, bargain, cost, turns);
					}
				}
				if (best.town != null) {
					wants.Add(best);
				}
			}
			if (wants.Count == 0) {
				return;
			}
			int purse = Math.Max(0, us.gold - BudgetPlanner.KeepForArms(us)) + MostRearmTurns * BudgetPlanner.MostTaxes(us);
			foreach ((MapUnit unit, City town, float bargain, int cost, float turns) in wants.OrderByDescending(w => w.bargain).ThenBy(w => w.turns).ThenBy(w => w.unit.id.ToString())) {
				if (cost > purse) {
					break;
				}
				purse -= cost;
				s.rearming[unit] = (town, unit.unitType, cost);
			}
			log.Debug("{Player} gives {Count} of {Wants} soldiers better weapons, for {Cost} gold with {Gold} at hand: {Units}", us, s.rearming.Count, wants.Count, s.rearming.Values.Sum(r => r.cost), us.gold,
				string.Join(", ", s.rearming.GroupBy(r => (r.Key.unitType.name, r.Value.town.name, there: r.Key.location == r.Value.town.location)).Select(g => $"{g.Count()} {g.Key.Item1} {(g.Key.there ? "in" : "to")} {g.Key.Item2}")));
		}

		// Those of them without a target walk there by themselves (see Wait for
		// the others), and stay until they are paid for. (The unit AIs sent them
		// back each turn to where they came from, for up to thirty turns, while
		// the gold for them lay idle; seen with tools/ai-ladder.)
		private static async Task WalkToArms(State s, Player us) {
			stays = log.IsEnabled(Serilog.Events.LogEventLevel.Debug) ? new() : null;
			foreach ((MapUnit u, (City town, UnitPrototype _, int _)) in s.rearming.ToList()) {
				if (PlayerAI.IsStillOurs(u, us) && !s.pool.Contains(u)) {
					u.currentAI = new WarCampaign.MemberAI();
					s.walkers.Add(u);
					await Go(us, u, town.location);
				}
			}
			if (stays?.Count > 0) {
				log.Debug("{Player} sends soldiers to better weapons: {Stays}", us, string.Join(", ", stays.Select(x => $"{x.Value} {x.Key}")));
			}
			stays = null;
		}

		// They are free again for whatever this turn brings.
		private static void LetWalkersGo(State s, Player us) {
			foreach (MapUnit u in s.walkers) {
				if (PlayerAI.IsStillOurs(u, us) && !s.pool.Contains(u) && !s.stacks.Exists(k => k.units.Contains(u)) && !s.convoys.Exists(c => c.units.Contains(u))) {
					Release(u);
				}
			}
			s.walkers.Clear();
		}

		// Whether it waits for better weapons, and shouldn't be sent out before.
		private static bool IsRearming(State s, MapUnit u) => s.rearming.TryGetValue(u, out (City town, UnitPrototype type, int cost) r) && u.unitType == r.type;

		internal static bool IsRearming(Player us, MapUnit u) => On(us) && states.TryGetValue(us, out State s) && IsRearming(s, u);

		// The gold still wanted for them.
		internal static int RearmFund(Player us) => !On(us) || !states.TryGetValue(us, out State s) ? 0 : s.rearming.Where(r => PlayerAI.IsStillOurs(r.Key, us) && IsRearming(s, r.Key)).Sum(r => r.Value.cost);

		// The taxes a turn that raise it in time.
		internal static int RearmTaxes(Player us) {
			int missing = RearmFund(us);
			return missing <= 0 ? 0 : Math.Max(0, (BudgetPlanner.KeepForArms(us) + missing - us.gold + RearmTurns - 1) / RearmTurns);
		}
	}
}
