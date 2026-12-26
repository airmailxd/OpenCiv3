using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using C7GameData;
using static C7GameData.PlayerRelationship;

namespace C7Engine.AI.UnitAI {
	// What Civ3 has each barbarian do (0x451b80), whatever the activity
	// level. The last one in a camp stays there. The others go for whoever
	// has no defence nearby, pillage, heal, and march on the nearest unit or
	// city within reach, whatever the odds. With nobody near they wait where
	// they are (see Idle).
	public partial class Civ3WarAI {
		private const int BarbarianSnatchRadius = 2;

		private async Task<bool> PlayBarbarian() {
			if (unit.CombatBaseStrength(CombatRole.Attack) <= 0 || unit.CombatBaseStrength(CombatRole.Defense) <= 0
					|| (unit.hasAttackedThisTurn && !unit.CanAttackAgainThisTurn())) {
				return Rest();
			}
			if (unit.IsWaterUnit()) {
				return await ContinuePath() || await BombardBest() || await GoForAnyone() || Rest();
			}
			if (unit.location.hasBarbarianCamp && unit.location.unitsOnTile.Count(u => u.IsLandUnit()) == 1) {
				return Rest();
			}
			if (await ContinuePath() || await Snatch() || await PillageHere()) {
				return true;
			}
			if (Hurt && unit.HealRateAt(unit.location) > 0) {
				return Rest();
			}
			return await GoForAnyone() || Rest();
		}

		// What is there for the taking: units or cities with no defence a turn
		// away, and colonies two.
		private async Task<bool> Snatch() {
			foreach (Tile t in unit.location.GetTilesWithinTileSquare(BarbarianSnatchRadius)) {
				if (IsMark(t) && Chance(unit, player, t) >= Sure && reach.TurnsTo(t, 1) > 0 && await Go(t)) {
					return true;
				}
			}
			City empty = Nearest(EngineStorage.gameData.cities.Where(c => IsMark(c.location) && c.location.DistanceTo(unit.location) <= 9 && !Defended(c.location)),
				c => c.location, 1);
			if (empty != null && await Go(empty.location)) {
				return true;
			}
			Tile colony = Nearest(unit.location.GetTilesWithinRankDistance(6).Where(t => t.continent == unit.location.continent && t.ColonyOwner() != null && !Defended(t)), t => t, 2);
			return colony != null && await Go(colony);
		}

		private bool IsMark(Tile t) {
			return t != unit.location && t.continent == unit.location.continent && Occupier(t) is Player foe && AtWar(player, foe);
		}

		// Barbarians search for targets on every tile around them up to 6
		// steps away. That is the intended rule, not what the shipped
		// Conquests 1.22 executable does: "Barbarians can only search for
		// targets on adjacent tiles or on tiles that are up to 12 steps
		// directly SE or NW of their position. The intended behavior was for
		// them to search for targets on all surrounding tiles up to 6 steps
		// away." (https://github.com/maxpetul/C3X/blob/master/default.c3x_config.ini,
		// "BARBARIAN DIAGONAL BUG"); "The error is that it's adding the dx
		// distance to both the unit's x & y coordinates, instead of adding dx
		// to x and dy to y." (Flintlock, reading ai_move_barbarian,
		// https://forums.civfanatics.com/threads/c3x-exe-mod-including-bug-fixes-stack-bombard-and-much-more.666881/page-70#post-16434678).
		// Players saw the bug in C3C: barbarians look "for anything on the
		// NW/SE axis" "within 12 tiles" (TimBentley,
		// https://forums.civfanatics.com/threads/barbarian-information.267101/).
		// Before it, in vanilla 1.29f, "barbarian ai would appear to 'see'
		// units up to and including six tiles away" in all directions
		// (BlueSox14,
		// https://forums.civfanatics.com/threads/hunting-down-the-barbarian-nw-se-axis-bug.674365).
		// The project owner chose the intended behaviour over the bug (owner's
		// decision, 2026-10-20), and then asked for the bug's reach as well:
		// barbarians "should always attack a unit on their top-left or
		// bottom-right diagonal" (owner's decision, 2026-10-21). We read that
		// as the union of the two searches: every tile within 6 steps all
		// round, and the stock game's NW/SE diagonal out to 12 steps, with a
		// target on the diagonal always considered and taken before any
		// other. That keeps what players learned to expect of C3C barbarians
		// (TimBentley, above: "then for anything on the NW/SE axis") without
		// leaving them blind to a unit one tile off it.
		internal const int BARBARIAN_TARGET_RANGE = 6;
		internal const int BARBARIAN_DIAGONAL_RANGE = 12;

		// The stock game's diagonal: the tiles up to 12 steps directly SE and
		// NW, nearest first, SE before NW ("goes SE before NW", TimBentley,
		// above). The executable adds the same offset to x and y, which in
		// Civ3's tile coordinates is the SE (both up) and NW (both down)
		// diagonal.
		internal static IEnumerable<Tile> BarbarianDiagonalTiles(Tile here) {
			for (int d = 1; d <= BARBARIAN_DIAGONAL_RANGE; ++d) {
				Tile se = here.map.tileAt(here.XCoordinate + d, here.YCoordinate + d);
				if (se != Tile.NONE) {
					yield return se;
				}
				Tile nw = here.map.tileAt(here.XCoordinate - d, here.YCoordinate - d);
				if (nw != Tile.NONE) {
					yield return nw;
				}
			}
		}

		internal static IEnumerable<Tile> BarbarianSearchTiles(Tile here) {
			return here.GetTilesWithinTileSquare(BARBARIAN_TARGET_RANGE).Where(t => t != here);
		}

		// Marches on the nearest unit or city, a unit counting as twice as far.
		private async Task<bool> GoForAnyone() => Quarry() is Tile quarry && await Go(quarry);

		private Tile Quarry() {
			reach ??= new Reach(unit, player);
			return NearestMark(BarbarianDiagonalTiles(unit.location)) ?? NearestMark(BarbarianSearchTiles(unit.location));
		}

		internal static Tile QuarryOf(MapUnit barbarian) => new Civ3WarAI(barbarian, barbarian.owner).Quarry();

		private Tile NearestMark(IEnumerable<Tile> tiles) {
			Tile best = null;
			double least = double.MaxValue;
			foreach (Tile t in tiles) {
				if (!IsMark(t) || reach.TurnsTo(t, 4 * BARBARIAN_DIAGONAL_RANGE) < 0) {
					continue;
				}
				double cost = reach.Cost(t) * (t.HasCity() ? 1 : 2);
				if (cost < least) {
					best = t;
					least = cost;
				}
			}
			return best;
		}
	}
}
