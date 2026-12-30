using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using C7Engine.AI.UnitAI;
using C7GameData;

namespace C7Engine.AI.Advanced {
	// Where the army's idle soldiers spend the night: in the towns an enemy may
	// attack before our next turn, as far as they get there today. By rail that
	// is anywhere, and the next day they are free again. (Of the towns we lost
	// to Emperor's AIs after turn 250, seven in ten had enemy soldiers in sight
	// within three tiles the turn before, and about half had a single guard;
	// measured with tools/ai-ladder.)
	//
	// UNVERIFIED: the numbers here are the AI's judgement, tuned in games,
	// not Civ3's rules.
	internal static partial class Conquest {
		public const string WatchKnob = "NightWatch";

		// The least a night's watch must be worth, in shields, and how far off
		// an enemy city may be for a town to need one.
		private const float LeastWatch = .3f;
		private const int WatchDistance = 6;

		private static async Task Watch(State s, Player us) {
			float care = (float)AdvancedTuning.Get(us, WatchKnob);
			List<MapUnit> idle = care <= 0 ? [] : s.pool.Where(u => PlayerAI.IsStillOurs(u, us) && !IsGun(u) && !u.IsArmy() && !u.IsLoaded() && u.movementPoints.canMove
				&& u.CanDefendOnLand() && u.unitType.defense > 1 && Health(u) >= ReadyHealth(us)).ToList();
			if (idle.Count == 0) {
				return;
			}
			AIFogOfWar.Refresh(us);
			Empire empire = Empire.Refresh(us);
			float most = idle.Max(u => u.movementPoints.remaining), attack = empire.EnemyAttack;
			List<Town> towns = empire.cities.Where(c => c.SoldiersNear > 0 || c.EnemyDistance <= WatchDistance)
				.Select(c => new Town { facts = c, reach = new Reach(us, c.city.location, most: most) }).ToList();
			List<MapUnit> byId = idle.OrderBy(u => u.id.ToString()).ToList();
			foreach (Town t in towns) {
				t.guards = t.facts.city.location.unitsOnTile.Where(u => u.owner == us && !u.IsLoaded() && u.CanDefendOnLand()).Sum(u => Holds(u, t.facts.city, attack));
				t.volunteers = byId.Where(u => t.reach.CostOf(u) <= u.movementPoints.remaining).Select(u => (u, holds: Holds(u, t.facts.city, attack)))
					.OrderByDescending(x => x.holds).ThenBy(x => t.reach.CostOf(x.u)).ToList();
			}
			HashSet<MapUnit> gone = new();
			int sent = 0;
			while (idle.Count > 0) {
				Town best = null;
				MapUnit who = null;
				float bestWorth = LeastWatch;
				foreach (Town t in towns) {
					while (t.next < t.volunteers.Count && gone.Contains(t.volunteers[t.next].unit)) {
						++t.next;
					}
					(MapUnit unit, float holds) = t.next < t.volunteers.Count ? t.volunteers[t.next] : default;
					float worth = unit == null ? 0 : care * Garrisons.NightWorth(t.facts, t.guards, holds);
					if (worth > bestWorth) {
						(best, who, bestWorth) = (t, unit, worth);
					}
				}
				if (best == null) {
					break;
				}
				idle.Remove(who);
				gone.Add(who);
				if (who.location != best.facts.city.location) {
					await Go(us, who, best.facts.city.location, company: true);
				}
				if (PlayerAI.IsStillOurs(who, us) && who.location == best.facts.city.location) {
					best.guards += Holds(who, best.facts.city, attack);
					s.watch.Add(who);
					++sent;
				}
			}
			if (towns.Count > 0) {
				log.Debug("{Player} watches over {Towns} towns with {Sent} soldiers, {Idle} left", us, towns.Count, sent, idle.Count);
			}
		}

		private sealed class Town {
			public CityFacts facts;
			public Reach reach;
			// Its defenders, each counted by how well it would hold.
			public float guards;
			// The idle soldiers who get there today, the best and nearest first,
			// and the first who isn't sent anywhere yet. (By rail that may be all
			// of them for every town.)
			public List<(MapUnit unit, float holds)> volunteers;
			public int next;
		}

		// The chance that the unit beats off an attack on the city, beside that of
		// the best defender we have.
		private static float Holds(MapUnit u, City city, float attack) {
			float place = (float)PreyWar.DefenceFactor(city) + Fortified;
			float best = 1 - Empire.ChanceToWin(attack, 4, Empire.Of(u.owner).OurBestDefence * place, 4);
			return Math.Min(1, (1 - Empire.ChanceToWin(attack, 4, (float)u.CombatBaseStrength(CombatRole.Defense) * place, Math.Max(1, u.CompositeHitPoints()))) / Math.Max(.05f, best));
		}
	}
}
