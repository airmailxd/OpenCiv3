using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using C7GameData;

namespace C7Engine.AI.Advanced {
	// Soldiers who aren't worth their pay.
	//
	// With no bonuses to help it the Advanced AI paid a third to two fifths of
	// its trade to its units from turn 125 to 225 on Demigod, had a fifth of it
	// for science and fell ten techs behind. Most were guards of towns that
	// nobody came for: two for each town, while a strong human player at the same
	// point of the same games had one for five of them, a Republic, and as many
	// techs as the rivals. (126 games of the project owner's, replayed with
	// tools/ai-ladder --like.)
	internal static partial class Garrisons {
		// Whether, once more units cost gold, nobody stays on just in case raiders
		// come, to wait for something to do or to look around.
		public const string PayrollKnob = "Payroll";

		// Whether that is so now: we have about as many units as the government keeps
		// for nothing. (Of China's fifteen towns fourteen kept a guard for fear of
		// raiders alone when it became a Republic, of the Iroquois' sixteen eleven,
		// and as many Warriors again scouted or waited: a fifth to a half of their
		// trade went on them for forty turns, and there was no money for the army
		// they meant to build. In a Republic a unit costs two gold a turn. What
		// raiders find in a town by then is a citizen or a few coins, and they come
		// to one of all its towns once in twenty turns. Seen with tools/ai-ladder
		// --like.)
		private static bool IsLean(Empire empire) {
			if (AdvancedTuning.Get(empire.player, PayrollKnob) < .5 || empire.player.government is null or { allUnitsFree: true } or { unitCost: <= 0 }) {
				return false;
			}
			(int total, int free, _) = empire.Support;
			return total >= free - Math.Max(2, empire.cities.Count / 5);
		}

		// The scouts kept on it, while there is someone left to meet.
		private const int PaidScouts = 2;

		// Lets go of the scouts beyond those: they cost as much as soldiers do, and
		// by then the land around us is known. Whoever is good for more than that
		// comes home.
		private static async Task LetScoutsGo(Player player) {
			(int total, int allowed, int cost) = player.TotalUnitsAllowedUnitsAndSupportCost();
			if (cost <= 0 || total <= allowed || !IsLean(Empire.Of(player))) {
				return;
			}
			int most = SeaExplorers.StrangersLeft(player) ? PaidScouts : 0;
			foreach (MapUnit unit in player.units.Where(u => u.currentAI is ExplorerAI && u.IsLandUnit() && !u.IsLoaded()).OrderByDescending(LandExplorers.Has).ThenByDescending(u => u.MaxMovementPoints())
					.ThenBy(u => u.id.ToString()).Skip(most).Take(total - allowed).ToList()) {
				if (Empire.IsSoldier(unit.unitType) && (unit.unitType.attack > 1 || unit.unitType.defense > 1)) {
					unit.currentAI = null;
				} else {
					log.Debug("{Player} lets its scout {Unit} go", player, unit);
					await unit.Disband();
				}
			}
		}

		// For the logs: what each town keeps its guards for.
		private static void LogPosts(Player player, Plan plan) {
			if (!log.IsEnabled(Serilog.Events.LogEventLevel.Debug)) {
				return;
			}
			Empire empire = Empire.Of(player);
			bool ships = empire.Rivals.Any(empire.HasTransports);
			string Why(CityFacts c) => c.city.IsCapital() ? "capital" : c.EnemiesNear > 0 ? "enemies near" : c.SoldiersNear > 0 ? "strangers near" : c.city.IsInResistance ? "resists"
				: !MakesOneInTime(c) ? "raiders" : Reach.Of(player).TurnsTo(c.city) < 2 ? "a turn off" : ships && c.city.location.NeighborsOcean() ? "coast"
				: KeepsOrder(c) ? "order" : "nothing";
			(int total, int allowed, int cost) = player.TotalUnitsAllowedUnitsAndSupportCost();
			ILookup<Tile, MapUnit> posts = plan.posts.ToLookup(p => p.Value, p => p.Key);
			log.Debug("{Player} pays {Cost} for {Total} units, {Allowed} are free. Towns by what they need a guard for, and the guards they have: {Towns}. {Lent} lent, {Reserves} in reserve, {Free} with no post", player, cost, total, allowed,
				string.Join("; ", empire.cities.GroupBy(Why).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()}: {string.Join(", ", g.SelectMany(c => posts[c.city.location]).GroupBy(u => u.unitType.name).Select(u => $"{u.Count()} {u.Key}"))}")),
				plan.lent.Count, plan.reserves.Count, string.Join(", ", player.units.Where(u => Empire.IsSoldier(u.unitType) && !Empire.IsSiege(u.unitType) && !plan.posts.ContainsKey(u)).GroupBy(u => $"{u.unitType.name} {u.currentAI?.GetType().Name}").Select(g => $"{g.Count()} {g.Key}")));
		}

		// How many go in one turn.
		private static int MostLetGo(int beyond) => Math.Max(MostATurn, beyond / 8);
	}
}
