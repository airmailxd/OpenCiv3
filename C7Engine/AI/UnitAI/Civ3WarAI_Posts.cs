using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using C7Engine.AI;
using C7GameData;

namespace C7Engine.AI.UnitAI {
	// The places outside cities that Civ3's AI keeps soldiers at, in
	// FUN_00452860 (attackers), FUN_00454600 (defenders) and 0x45a2e0
	// (warships): a colony joined to its cities, an airfield, a radar tower
	// and the chokepoints of the map (see Civ3Chokepoints).
	public partial class Civ3WarAI {
		// Turns them off, for trials against them.
		public const string PostsOff = "no-civ3-posts";

		// How many soldiers stay at an airfield.
		private const int AirfieldGuards = 2;

		private static bool PostsOn(Player player) => Civ3War.On(player) && !AiExperiments.Has(player, PostsOff);

		// How many soldiers our holding on the tile keeps.
		private static int GuardsWanted(Player player, Tile t) {
			return t.AirfieldOwner() == player ? AirfieldGuards : t.RadarTowerOwner() == player || (t.ColonyOwner() == player && t.HasRoad()) ? 1 : 0;
		}

		// Whether the unit is needed where it is. Attackers don't hold
		// chokepoints.
		private bool HoldsPost(bool defender) {
			Tile here = unit.location;
			if (here.HasCity() || !PostsOn(player)) {
				return false;
			}
			int others = here.unitsOnTile.Count(u => u != unit && u.owner == player && !u.IsLoaded()
				&& (StockWarPlotting.IsDefensive(u) || (!defender && StockWarPlotting.IsOffensive(u))));
			int wanted = GuardsWanted(player, here);
			if (defender && wanted == 0 && Civ3Chokepoints.On(player) && Civ3Chokepoints.IsOursToHold(player, here)
					&& Civ3Chokepoints.Is(EngineStorage.gameData.map, here)) {
				wanted = 1;
			}
			return others < wanted;
		}

		// A defender with no city to go to goes to the nearest colony, then
		// airfield, then radar tower, then chokepoint that lacks one.
		private async Task<bool> GoToPost() {
			if (!PostsOn(player)) {
				return false;
			}
			int land = unit.location.continent;
			List<Tile> ours = EngineStorage.gameData.map.tiles.Where(t => t.holdingOwner == player && t.continent == land && t.IsLand()
				&& Defenders(player, t, unit) < GuardsWanted(player, t)).ToList();
			foreach (List<Tile> posts in new[] { ours.Where(t => t.HasColony()).ToList(), ours.Where(t => t.HasAirfield()).ToList(), ours.Where(t => t.HasRadarTower()).ToList() }) {
				if (posts.Count > 0 && Nearest(posts, t => t) is Tile post && await Go(post)) {
					return true;
				}
			}
			return Civ3Chokepoints.On(player)
				&& Nearest(Civ3Chokepoints.Of(EngineStorage.gameData.map, land).Where(t => !t.HasCity() && player.tileKnowledge.isTileKnown(t)
					&& Civ3Chokepoints.IsOursToHold(player, t) && Defenders(player, t, unit) == 0), t => t) is Tile pass && await Go(pass);
		}

		// ---- At sea ----

		private bool HoldsStrait(bool alone) {
			return Civ3Chokepoints.On(player) && Civ3Chokepoints.IsOursToHold(player, unit.location)
				&& Civ3Chokepoints.Is(EngineStorage.gameData.map, unit.location) && (!alone || Ships(unit.location, _ => true) == 0);
		}

		private async Task<bool> GoToStrait(int sea) {
			return Civ3Chokepoints.On(player)
				&& Nearest(Civ3Chokepoints.Of(EngineStorage.gameData.map, sea).Where(t => player.tileKnowledge.isTileKnown(t)
					&& Civ3Chokepoints.IsOursToHold(player, t) && Ships(t, _ => true) == 0), t => t) is Tile strait && await Go(strait);
		}
	}
}
