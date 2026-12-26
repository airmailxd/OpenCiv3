using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using C7GameData;
using C7GameData.AIData;
using static C7GameData.PlayerRelationship;

namespace C7Engine.AI.UnitAI {
	// What Civ3's AI has its warships do (Unit_ai_move_naval_power_unit,
	// 0x45a2e0): go with a transport or a carrier, attack what they can beat
	// nearby, heal, bombard, close in on a city our army is at, explore, go
	// after enemy ships anywhere on the sea, and otherwise cruise off our
	// coast or lie in port. One ship holds each strait (see Civ3Chokepoints).
	public partial class Civ3WarAI {
		// Turns it off, for trials against it.
		public const string ShipsOff = "no-civ3-navy";

		internal static bool ShipsOn(Player player) => Civ3War.On(player) && !AiExperiments.Has(player, ShipsOff);

		// Whether the ship is one of Civ3's naval power units, and has no
		// soldiers to carry.
		internal static bool PlaysShip(MapUnit unit) {
			return unit.IsWaterUnit() && !unit.IsLoaded() && !unit.IsArmy() && !unit.IsNuclearWeapon() && ShipsOn(unit.owner)
				&& unit.unitType.flags.Contains(C7GameData.Save.SaveUnitPrototype.Flag.AINavalPower) && !SeaRoutes.IsTransport(unit);
		}

		// The sea a ship is on; from a port, the largest by it.
		private static int SeaOf(Tile tile) {
			if (tile.IsWater()) {
				return tile.continent;
			}
			GameMap map = EngineStorage.gameData.map;
			return tile.neighbors.Values.Where(t => t != Tile.NONE && t.IsWater()).Select(t => t.continent)
				.OrderByDescending(map.ContinentSize).FirstOrDefault(-1);
		}

		private static bool IsOn(int sea, Tile t) => t != null && t != Tile.NONE && t.IsWater() && t.continent == sea && !t.HasCity();

		private static bool IsPortOn(int sea, City city) => city.location.neighbors.Values.Any(t => IsOn(sea, t));

		private async Task<bool> PlayShip() {
			int sea = SeaOf(unit.location);
			List<City> sieges = Sieges(sea);
			// It has fought: it stays by the city it is at, or makes for port.
			if (unit.hasAttackedThisTurn && !unit.CanAttackAgainThisTurn()) {
				mind.path = null;
				bool atSiege = sieges.Any(c => (!unit.unitType.isInvisible && c.location.DistanceTo(unit.location) <= 1)
					|| (unit.unitType.bombard > 0 && c.location.DistanceTo(unit.location) <= unit.unitType.bombardRange));
				return atSiege || HoldsStrait(alone: false) ? Rest() : await MakeForPort(sea);
			}
			if (Hurt && unit.HealRateAt(unit.location) > 0) {
				return Rest();
			}
			if (mind.charge != null && await FollowShip()) {
				return true;
			}
			if (mind.charge == null && await ContinuePath()) {
				return true;
			}
			if (await EscortShip()) {
				return true;
			}
			if (ShipToAttack(sea) is Tile prey && await Go(prey)) {
				return true;
			}
			if (Hurt && await MakeForPort(sea)) {
				return true;
			}
			if (unit.unitType.bombard > 0 && await BombardBest()) {
				return true;
			}
			if (HoldsStrait(alone: true)) {
				return Rest();
			}
			if (await GoToStrait(sea) || await JoinSiege(sea, sieges) || await BombardCoast(sea) || await ExploreSea(sea)) {
				return true;
			}
			if (ShipToHunt(sea) is Tile far && await Go(far)) {
				return true;
			}
			return await Cruise(sea) || await MakeForPort(sea);
		}

		// ---- With other ships ----

		private static bool IsCharge(MapUnit u, bool carrier) {
			return u.unitType.flags.Contains(carrier ? C7GameData.Save.SaveUnitPrototype.Flag.AINavalCarrier : C7GameData.Save.SaveUnitPrototype.Flag.AINavalTransport);
		}

		// Goes with the transport, or else the carrier, that lacks escorts
		// most (Civ3 0x450d10): first one that has something aboard, is
		// under way and is no faster than us, and failing that any.
		private async Task<bool> EscortShip() {
			UnitPrototype type = unit.unitType;
			if (Hurt || type.defense <= 0 || type.isInvisible || type.hasHiddenNationality) {
				return false;
			}
			foreach ((bool slow, bool underWay, bool loaded) in new[] { (true, true, true), (true, true, false), (true, false, false), (false, false, false) }) {
				foreach (bool carrier in new[] { false, true }) {
					MapUnit best = null;
					int bestLack = 0, bestTurns = int.MaxValue;
					foreach (MapUnit u in player.units) {
						if (u == unit || !IsOurs(u) || !u.IsWaterUnit() || !IsCharge(u, carrier) || IsCharge(unit, carrier) || u.unitType.isInvisible
								|| (slow && u.MaxMovementPoints() > unit.MaxMovementPoints())
								|| (underWay && u.location.HasCity() && u.isFortified) || (loaded && u.PassengerCount() == 0)) {
							continue;
						}
						int lack = EscortsWanted(u) - player.units.Count(e => e != unit && minds.TryGetValue(e, out Mind m) && m.charge == u);
						if (lack <= 0 || lack < bestLack) {
							continue;
						}
						int turns = u.location == unit.location ? 0 : reach.TurnsTo(u.location, EscortTurns);
						if (turns < 0 || (lack == bestLack && turns >= bestTurns)) {
							continue;
						}
						(best, bestLack, bestTurns) = (u, lack, turns);
					}
					if (best != null) {
						mind.path = null;
						mind.charge = best;
						return await FollowShip();
					}
				}
			}
			return false;
		}

		private async Task<bool> FollowShip() {
			MapUnit charge = mind.charge;
			if (IsOurs(charge) && !Hurt) {
				if (charge.location == unit.location) {
					unit.SkipTurn();
					return true;
				}
				if (reach.TurnsTo(charge.location, EscortTurns) >= 0 && await Go(charge.location, keepCharge: true)) {
					// It decides anew each turn: the other one moves.
					mind.path = null;
					return true;
				}
			}
			mind.charge = null;
			return false;
		}

		// ---- Fighting at sea ----

		// Whose ships are on the tile for us to attack, or null. One with
		// hidden nationality takes on anyone but our friends.
		private Player Prey(Tile t) {
			if (!AIFogOfWar.SeesUnitsOn(player, t) || t.FindTopDefender(unit) is not MapUnit foe || !MapUnit.IsMapUnitValid(foe)
					|| foe.owner == player || !foe.IsWaterUnit() || !unit.MayAttack(foe)) {
				return null;
			}
			if (unit.MakesHiddenAttackOn(foe) && EngineStorage.gameData.AreInLockedPeace(player, foe.owner)) {
				return null;
			}
			return foe.owner;
		}

		// The likeliest win of the nearest within reach; more than a turn
		// away only in or by our own waters.
		private Tile ShipToAttack(int sea) {
			if (unit.CombatBaseStrength(CombatRole.Attack) <= 0) {
				return null;
			}
			Tile best = null;
			int bestValue = 0, bestTurns = int.MaxValue;
			foreach (Tile t in unit.location.GetTilesWithinRankDistance(AttackRadius)) {
				if (t == unit.location || t.unitsOnTile.Count == 0 || !IsOn(sea, t) || Prey(t) == null) {
					continue;
				}
				int value = Chance(unit, player, t);
				if (value < 0x100 + 8 * Aggression) {
					continue;
				}
				value = Discount(t, value);
				if (value <= bestValue) {
					continue;
				}
				int turns = reach.TurnsTo(t, Math.Min(bestTurns, 2 * AttackRadius));
				if (turns < 0 || turns > bestTurns || (turns > 1 && !AtOurBorder(t))) {
					continue;
				}
				(best, bestValue, bestTurns) = (t, value, turns);
			}
			return best;
		}

		// The nearest ship anywhere on the sea it might beat, the barbarians'
		// within four turns only.
		private Tile ShipToHunt(int sea) {
			if (unit.CombatBaseStrength(CombatRole.Attack) <= 0) {
				return null;
			}
			List<Tile> marks = new();
			foreach (Player p in EngineStorage.gameData.players) {
				if (p == player || p.defeated || (!AtWar(player, p) && !unit.unitType.hasHiddenNationality)) {
					continue;
				}
				foreach (MapUnit u in p.units) {
					if (u.IsWaterUnit() && IsOn(sea, u.location) && player.tileKnowledge.isTileKnown(u.location) && Prey(u.location) == p) {
						int value = Discount(u.location, Chance(unit, player, u.location) / 64 / (p.isBarbarians ? 2 : 1));
						if (value > 0 && (!p.isBarbarians || reach.TurnsTo(u.location, 4) >= 0)) {
							marks.Add(u.location);
						}
					}
				}
			}
			return Nearest(marks.Distinct(), t => t);
		}

		// The enemy cities by the sea with our army before them, within
		// three tiles (Civ3 0x44d520).
		private List<City> Sieges(int sea) {
			List<City> sieges = new();
			foreach (int land in EngineStorage.gameData.cities.Where(c => c.owner != player && !c.owner.IsIndependent && AtWar(player, c.owner))
					.Select(c => c.location.continent).Distinct().ToList()) {
				if (Civ3War.TargetCity(player, land) is City target && AtWar(player, target.owner) && UnderSiege(player, target)) {
					sieges.Add(target);
				}
			}
			return sieges;
		}

		internal static bool UnderSiege(Player player, City city) {
			return city.location.GetTilesWithinRankDistance(3).Any(t => t != city.location && t.continent == city.location.continent
				&& t.unitsOnTile.Any(u => u.owner == player && u.IsLandUnit() && u.unitType.attack + u.unitType.defense > 0));
		}

		private int Ships(Tile t, Func<MapUnit, bool> kind) {
			return t.unitsOnTile.Count(u => u != unit && u.owner == player && u.IsWaterUnit() && kind(u));
		}

		// Blockades the port of a city under siege, a ship to a tile, or
		// lies where it can bombard one, two to a tile.
		private async Task<bool> JoinSiege(int sea, List<City> sieges) {
			if (sieges.Count == 0) {
				return false;
			}
			if (!unit.unitType.isInvisible) {
				List<Tile> berths = new();
				foreach (City city in sieges.Where(c => c.Harbor() != null)) {
					List<Tile> waters = city.location.neighbors.Values.Where(t => IsOn(sea, t)).ToList();
					// Someone else's ship there keeps the way open.
					if (waters.Any(t => t.unitsOnTile.Any(u => u.owner != player && !AtWar(u.owner, city.owner)))) {
						continue;
					}
					berths.AddRange(waters.Where(t => Ships(t, PlaysShip) == 0));
				}
				if (berths.Contains(unit.location)) {
					return Rest();
				}
				if (Nearest(berths, t => t) is Tile berth && await Go(berth)) {
					return true;
				}
			}
			if (unit.unitType.bombard > 0) {
				List<Tile> spots = sieges.SelectMany(c => c.location.GetTilesWithinRankDistance(Math.Max(1, unit.unitType.bombardRange)))
					.Where(t => IsOn(sea, t) && Ships(t, u => u.unitType.bombard > 0) < 2).Distinct().ToList();
				if (spots.Contains(unit.location)) {
					return Rest();
				}
				if (Nearest(spots, t => t) is Tile spot && await Go(spot)) {
					return true;
				}
			}
			return false;
		}

		// Goes to the nearest coast with something in range to bombard.
		private async Task<bool> BombardCoast(int sea) {
			if (unit.unitType.bombard <= 0 || !unit.CanAttackAgainThisTurn()) {
				return false;
			}
			int range = Math.Max(1, unit.unitType.bombardRange);
			HashSet<Tile> coast = new();
			foreach (City c in EngineStorage.gameData.cities) {
				if (c.owner == player || c.owner.IsIndependent || !AtWar(player, c.owner) || !AIFogOfWar.KnowsTile(player, c.location)) {
					continue;
				}
				foreach (Tile mark in c.location.GetTilesWithinRankDistance(3)) {
					List<Tile> from = mark.GetTilesWithinRankDistance(range).Where(t => IsOn(sea, t) && t.IsCoast() && !coast.Contains(t)).ToList();
					if (from.Count > 0 && BombardValue(mark, inSight: false) > 0) {
						coast.UnionWith(from);
					}
				}
			}
			return Nearest(coast, t => t) is Tile spot && await Go(spot);
		}

		// ---- Going elsewhere ----

		// Explores the sea, two ships at a time, or one at war.
		private async Task<bool> ExploreSea(int sea) {
			int most = IsInAnyWar(player, EngineStorage.gameData.players) ? 1 : 2;
			if (FellowExplorers() >= most) {
				return false;
			}
			if (ExplorersOn(player)) {
				return await StartExploring();
			}
			if (ExplorerAI.MaybeMakeAiData(unit, player) is not ExplorerAIData data) {
				return false;
			}
			mind.charge = null;
			ExplorerAI explorer = new(data);
			unit.currentAI = explorer;
			await ((C7GameData.UnitAI)explorer).PlayTurn(player, unit);
			return true;
		}

		// Every other turn an idle ship sails on a tile, never straight
		// back nor far from our cities.
		private async Task<bool> Cruise(int sea) {
			if ((((unit.id.ToString()[^1] & 1) + EngineStorage.gameData.turn) & 1) != 0) {
				return OurCityHere != null && Rest();
			}
			List<Tile> steps = unit.location.neighbors.Values.Where(t => IsOn(sea, t) && t != unit.previousLocation && unit.CanEnterPeacefully(t)
				&& reach.TurnsTo(t, 1) >= 0 && player.cities.Any(c => c.location.DistanceTo(t) < 10)).ToList();
			if (steps.Count == 0 || !await Go(steps[GameData.rng.Next(steps.Count)])) {
				return false;
			}
			if (IsOurs(unit)) {
				unit.SkipTurn();
			}
			return true;
		}

		private async Task<bool> MakeForPort(int sea) {
			mind.charge = null;
			if (OurCityHere != null) {
				return Rest();
			}
			City port = Nearest(player.cities.Where(c => IsPortOn(sea, c)), c => c.location);
			return (port != null && await Go(port.location)) || Rest();
		}
	}
}
