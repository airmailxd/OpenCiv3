using System;
using System.Linq;
using System.Threading.Tasks;
using C7Engine.AI;
using C7GameData;

namespace C7Engine.AI.UnitAI {
	// What Civ3's AI does with its great leaders (Unit_ai_move_leader,
	// 0x4622a0), and how its soldiers fly: airlifts from an airport and
	// drops from the air, in FUN_00452860 (attackers) and FUN_00454600
	// (defenders).
	//
	// A leader hurries what the city it is in builds if that has more than
	// ten turns to go. Otherwise it goes to the nearest city of which that is
	// true, but only in company: alone it waits. With no such city it forms
	// an army, on a large landmass other civs have cities on too, or starts
	// an Age of Science.
	public partial class Civ3WarAI {
		// Turn them off, for trials against them.
		public const string LeadersOff = "no-civ3-leaders";
		public const string AirliftsOff = "no-civ3-airlift";

		private const int LongBuild = 10;
		private const int LargeLand = 75;
		// A smaller landmass counts as twice as far off.
		private const int TinyLand = 21;

		internal static bool LeadersOn(Player player) => Civ3War.On(player) && !AiExperiments.Has(player, LeadersOff);
		internal static bool AirliftsOn(Player player) => Civ3War.On(player) && !AiExperiments.Has(player, AirliftsOff);

		internal static bool PlaysLeader(MapUnit unit) {
			return unit.IsLeader() && unit.IsLandUnit() && !unit.IsLoaded() && LeadersOn(unit.owner);
		}

		// Whether the city builds something the leader could finish that
		// has long to go.
		internal static bool IsWorthALeader(MapUnit leader, City city) {
			return !city.hurriedThisTurn && city.itemBeingProduced is Building b && (leader.IsScientificLeader() || !b.IsGreatWonder())
				&& city.shieldsStored < leader.owner.ShieldCost(b) && city.TurnsUntilProductionFinished() > LongBuild;
		}

		private async Task<bool> PlayLeader() {
			if (OurCityHere is City here && IsWorthALeader(unit, here) && unit.CanHurryProduction() && unit.HurryProductionAsLeader()) {
				return true;
			}
			bool company = false;
			foreach (MapUnit u in Escorts().Where(u => u.location == unit.location)) {
				company = true;
				if (u.movementPoints.canMove && (u.hitPointsRemaining >= u.maxHitPoints || u.HealRateAt(u.location) <= 0)) {
					return await LeadOn();
				}
			}
			return !company && Civ3War.StrangersNear(player, unit.location, 3, atWar: true) ? await FallBack() : Rest();
		}

		private async Task<bool> LeadOn() {
			if (await ContinuePath()) {
				return true;
			}
			if (EscortsNeedRest()) {
				return Rest();
			}
			City city = Nearest(player.cities.Where(c => c.location.continent == unit.location.continent && c != OurCityHere && IsWorthALeader(unit, c)), c => c.location);
			if (city != null && await Go(city.location)) {
				return true;
			}
			if (OurCityHere != null) {
				GameData gameData = EngineStorage.gameData;
				int land = unit.location.continent;
				if (gameData.map.ContinentSize(land) >= LargeLand && unit.CanFormArmy()
						&& gameData.cities.Any(c => c.location.continent == land && c.owner != player && !c.owner.IsIndependent)) {
					return ArmyAI.FormArmy(unit, player) != null;
				}
				if (unit.StartScienceAge()) {
					return true;
				}
			}
			return await FallBack();
		}

		// ---- By air ----

		// An attacker flies to the airport nearest the city it is after, on
		// any landmass.
		private bool AirliftToTheFront() {
			if (!AirliftsOn(player) || OurCityHere == null || !unit.CanAirliftFrom()) {
				return false;
			}
			City best = null;
			int bestDistance = int.MaxValue;
			foreach (City c in player.cities.Where(c => c.Airport() != null)) {
				if (Civ3War.TargetCity(player, c.location.continent) is not City target) {
					continue;
				}
				int distance = c.location.DistanceTo(target.location) * (EngineStorage.gameData.map.ContinentSize(c.location.continent) < TinyLand ? 2 : 1);
				if (distance < bestDistance) {
					(best, bestDistance) = (c, distance);
				}
			}
			return best != null && best != OurCityHere && AirliftTo(best);
		}

		// A defender flies to the airport other civs are after: of several
		// the least defended, and then the nearest.
		private bool AirliftToDefend() {
			if (!AirliftsOn(player) || OurCityHere == null || !unit.CanAirliftFrom()) {
				return false;
			}
			City best = null;
			int fewest = int.MaxValue, bestDistance = int.MaxValue;
			foreach (Player other in EngineStorage.gameData.players) {
				if (other == player || other.defeated || other.IsIndependent || !Civ3War.On(other)
						|| Civ3War.TargetCity(other, unit.location.continent) is not City city || city.owner != player || city.Airport() == null) {
					continue;
				}
				if (city == OurCityHere) {
					return false;
				}
				int guards = Defenders(player, city.location), distance = city.location.DistanceTo(unit.location);
				if (guards < fewest || (guards == fewest && distance < bestDistance)) {
					(best, fewest, bestDistance) = (city, guards, distance);
				}
			}
			return best != null && AirliftTo(best);
		}

		private bool AirliftTo(City city) {
			if (!unit.CanAirliftTo(city.location)) {
				return false;
			}
			mind.charge = null;
			mind.path = null;
			unit.Wake();
			unit.Airlift(city.location);
			AiExperiments.onFlight?.Invoke(player, AiExperiments.Flight.Airlift);
			return true;
		}

		// Where a drop from the air does most good (Civ3's
		// Unit_ai_eval_airdrop_target, 0x44d840): near the city we are after
		// on that landmass, with free tiles about, or on improvements worth
		// tearing up. Or null.
		internal Tile BestDrop(Func<Tile, bool> mayFlyTo) {
			Tile best = null;
			int bestValue = 0;
			foreach (Tile t in unit.location.GetTilesWithinRankDistance(unit.OperationalRange())) {
				if (t.unitsOnTile.Any(u => u.owner != player) || (t.HasCity() && t.cityAtTile.owner != player) || !unit.CanAirdropTo(t) || !mayFlyTo(t)) {
					continue;
				}
				int value = PillageValue(t);
				if (Civ3War.TargetCity(player, t.continent) is City target) {
					value += 0x400 / Math.Max(1, t.DistanceTo(target.location))
						+ t.neighbors.Values.Count(n => n != Tile.NONE && n.unitsOnTile.Count == 0);
				}
				if (value > bestValue) {
					(best, bestValue) = (t, value);
				}
			}
			return best;
		}

		// A soldier in a city boards the fullest helicopter there with room
		// for it (0x44f200).
		private bool BoardHelicopterHere() {
			if (OurCityHere == null || Hurt || !Civ3AirAI.On(player)) {
				return false;
			}
			MapUnit helicopter = unit.location.unitsOnTile.Where(u => u.owner == player && Civ3AirAI.IsHelicopter(u)
				&& u.hitPointsRemaining >= u.maxHitPoints && u.CanLoad(unit)).MaxBy(u => u.PassengerCount());
			if (helicopter == null) {
				return false;
			}
			mind.charge = null;
			mind.path = null;
			unit.Wake();
			unit.BoardTransport(helicopter);
			return unit.IsLoaded();
		}

		private bool Paradrop() {
			if (!AirliftsOn(player) || !AirdropAI.CanAirdrop(unit.unitType) || !unit.CanAirdropFrom()) {
				return false;
			}
			Tile best = BestDrop(_ => true);
			if (best == null) {
				return false;
			}
			mind.charge = null;
			mind.path = null;
			unit.Wake();
			unit.Airdrop(best);
			AiExperiments.onFlight?.Invoke(player, AiExperiments.Flight.Drop);
			AirdropAI.onAirdrop?.Invoke(unit, best);
			return true;
		}
	}
}
