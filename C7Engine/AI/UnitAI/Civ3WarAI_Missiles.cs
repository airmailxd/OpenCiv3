using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using C7GameData;
using C7GameData.Save;

namespace C7Engine.AI.UnitAI {
	// What Civ3's AI does with its missile submarines
	// (Unit_ai_move_naval_missile_transport, 0x462a20). Empty, one waits for
	// tactical nukes in a port with no other. With a missile aboard it lies
	// within range of the city most worth it (see NuclearAI), and waits
	// while there is none.
	public partial class Civ3WarAI {
		internal static bool PlaysMissileSub(MapUnit unit) {
			return unit.IsWaterUnit() && !unit.IsLoaded() && NuclearAI.PlaysAsCiv3(unit.owner)
				&& unit.unitType.flags.Contains(SaveUnitPrototype.Flag.AINavalMissileTransport)
				// One that is also a warship is that until it has a missile.
				&& (!PlaysShip(unit) || Missiles(unit).Any());
		}

		private static IEnumerable<MapUnit> Missiles(MapUnit sub) => sub.Passengers().Where(u => u.IsNuclearWeapon());

		private static bool IsMissileSub(MapUnit unit) => unit.unitType.flags.Contains(SaveUnitPrototype.Flag.AINavalMissileTransport);

		// Takes the missile aboard a submarine on its tile.
		internal static void BoardMissileSub(MapUnit nuke) {
			if (nuke.IsLoaded() || nuke.unitType.isICBM || !nuke.IsLoadable()) {
				return;
			}
			MapUnit sub = nuke.location.unitsOnTile.Find(u => u.owner == nuke.owner && IsMissileSub(u) && u.CanLoad(nuke));
			if (sub != null) {
				nuke.Wake();
				nuke.BoardTransport(sub);
			}
		}

		private async Task<bool> PlayMissileSub() {
			int sea = SeaOf(unit.location);
			if (await ContinuePath()) {
				return true;
			}
			if (Hurt && await MakeForPort(sea)) {
				return true;
			}
			if (Missiles(unit).Any()) {
				return StationFor(sea) is Tile station && (station == unit.location ? Rest() : await Go(station)) || Rest();
			}
			List<City> ports = player.cities.Where(c => c.Harbor() != null && IsPortOn(sea, c) && Ships(c.location, IsMissileSub) == 0).ToList();
			City port = Nearest(ports, c => c.location);
			return port != null && port.location != unit.location && await Go(port.location) || Rest();
		}

		// The nearest water within its missiles' range of the best target.
		private Tile StationFor(int sea) {
			int range = Missiles(unit).Min(u => u.unitType.bombardRange);
			IEnumerable<City> targets = EngineStorage.gameData.cities.Where(c => c.owner != player)
				.Select(c => (city: c, value: NuclearAI.Civ3TargetValue(player, c))).Where(t => t.value > 0)
				.OrderByDescending(t => t.value).Select(t => t.city);
			foreach (City city in targets) {
				if (city.location.DistanceTo(unit.location) <= range) {
					return unit.location;
				}
				IEnumerable<Tile> stations = city.location.GetTilesWithinTileSquare(range).Where(t => IsOn(sea, t) && Ships(t, _ => true) == 0);
				if (Nearest(stations, t => t) is Tile station) {
					return station;
				}
			}
			return null;
		}
	}
}
