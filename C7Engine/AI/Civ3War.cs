using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using C7GameData;
using C7GameData.Save;
using Serilog;
using static C7GameData.PlayerRelationship;

namespace C7Engine.AI {
	// How the Standard AI goes to war, by Civ3's own rules (see Civ3Style).
	//
	// Civ3 has no campaigns. A civ that passes the rolls to plot a war marks
	// its victim (Civ3 FUN_0043b360) and nothing more: each of its units then
	// decides for itself, turn by turn, and the war is declared by the first
	// attack on one of the victim's cities. What the units share is one
	// target city on each landmass (TargetCity). See UnitAI.Civ3WarAI for
	// what each unit does.
	public static class Civ3War {
		private static readonly ILogger log = Log.ForContext(typeof(Civ3War));

		// Turns it off, for trials against it.
		public const string Off = "no-civ3-war";

		public static bool On(Player player) {
			return Civ3Style.On(player) && !AiExperiments.Has(player, Off);
		}

		private sealed class Front {
			public City target;
			public bool known;
		}

		private sealed class State {
			// The civs we plot war on.
			public readonly HashSet<Player> plots = new();
			// By landmass.
			public readonly Dictionary<int, Front> fronts = new();
			public readonly HashSet<int> invaded = new();
			// The civs we fight or plot against, when the fronts were drawn.
			public string enemies = "";
			public int turn = -1;
		}

		private static readonly ConditionalWeakTable<Player, State> states = new();

		public static bool Plots(Player player, Player other) {
			return player != null && other != null && states.TryGetValue(player, out State s) && s.plots.Contains(other) && !AtWar(player, other);
		}

		public static bool PlotsOnAnyone(Player player) {
			return player != null && states.TryGetValue(player, out State s) && s.plots.Any(p => !AtWar(player, p));
		}

		// Whether the other civ is an enemy: one at war with us, or, with
		// plotted, one we plot war on (Civ3 FUN_004691e0).
		internal static bool IsEnemy(Player player, Player other, bool plotted) {
			return other != null && other != player && (AtWar(player, other) || (plotted && Plots(player, other)));
		}

		internal static List<ID> Save(Player player) {
			return PlotsOnAnyone(player) ? states.GetOrCreateValue(player).plots.Where(p => !AtWar(player, p)).Select(p => p.id).ToList() : null;
		}

		internal static void Restore(Player player, GameData gameData, List<ID> saved) {
			states.Remove(player);
			foreach (ID id in saved ?? []) {
				if (gameData.players.Find(p => p.id == id) is Player victim) {
					Plot(player, victim);
				}
			}
		}

		internal static void Plot(Player player, Player victim) {
			states.GetOrCreateValue(player).plots.Add(victim);
		}

		public static void PlayTurn(Player player, GameData gameData) {
			if (!On(player) || player.cities.Count == 0) {
				return;
			}
			AIFogOfWar.Refresh(player);
			State state = states.GetOrCreateValue(player);
			// War and peace both end a plot, as does whatever forbids the war
			// (tribute paid, a pact).
			state.plots.RemoveWhere(p => AtWar(player, p) || p.cities.Count == 0 || !WarCampaign.CanDeclareWarOn(player, p));
			if (WarCampaign.PlotWar(player, gameData, out _) is Player victim) {
				log.Information("{Player} plots war on {Victim}", player, victim);
				if (SharesLandWith(player, victim) || (UnitAI.Civ3TransportAI.On(player) && SeaRoutes.ReachableLandmasses(player).Overlaps(victim.cities.Select(c => c.location.continent)))) {
					state.plots.Add(victim);
				} else {
					// The engine's own: none of our land units can get there,
					// even by ship, and so none would ever declare the war. The ships fight
					// it (see NavalAI).
					Declare(player, victim);
				}
			}
			Refresh(player, state);
		}

		// Whether any of our cities or attackers are on a landmass with a
		// city of theirs.
		private static bool SharesLandWith(Player player, Player victim) {
			HashSet<int> theirs = victim.cities.Select(c => c.location.continent).ToHashSet();
			return OurLand(player).Overlaps(theirs);
		}

		private static HashSet<int> OurLand(Player player) {
			HashSet<int> land = player.cities.Select(c => c.location.continent).ToHashSet();
			foreach (MapUnit u in player.units) {
				if (StockWarPlotting.IsOffensive(u) && u.location != null && u.location.IsLand()) {
					land.Add(u.location.continent);
				}
			}
			return land;
		}

		internal static void Declare(Player player, Player victim) {
			if (AtWar(player, victim)) {
				return;
			}
			log.Information("{Player} declares war on {Victim}", player, victim);
			player.DeclareWarOn(victim, EngineStorage.gameData.turn);
			C7Engine.MsgWarDeclaration.Announce(player, victim);
		}

		// Civ3 works a landmass's state out anew when a war or plot starts or
		// ends, and besides about one turn in six (Civ3 FUN_0044a3b0).
		private const int FrontReviewOdds = 6;

		private static State Refresh(Player player, State state) {
			GameData gameData = EngineStorage.gameData;
			string enemies = string.Join(",", gameData.players.Where(p => !p.IsIndependent && !p.defeated && IsEnemy(player, p, true)).Select(p => p.id));
			if (state.enemies != enemies) {
				state.enemies = enemies;
				state.fronts.Clear();
			}
			if (state.turn == gameData.turn) {
				return state;
			}
			state.turn = gameData.turn;
			foreach (int land in state.fronts.Keys.ToList()) {
				if (GameData.rng.Next(FrontReviewOdds) == 0) {
					state.fronts.Remove(land);
				}
			}
			state.invaded.Clear();
			foreach (Player other in gameData.players) {
				if (other == player || other.IsIndependent || !AtWar(player, other)) {
					continue;
				}
				foreach (MapUnit u in other.units) {
					if (u.location != null && u.location != Tile.NONE && u.IsLandUnit() && u.unitType.attack + u.unitType.defense > 0
							&& u.location.OwningPlayer() == player && AIFogOfWar.SeesUnitsOn(player, u.location)) {
						state.invaded.Add(u.location.continent);
					}
				}
			}
			return state;
		}

		// Whether an enemy's armed units are in our land on the landmass.
		internal static bool Invaded(Player player, int continent) {
			return Refresh(player, states.GetOrCreateValue(player)).invaded.Contains(continent);
		}

		// The city all our attackers on the landmass march on, or null.
		internal static City TargetCity(Player player, int continent) {
			State state = Refresh(player, states.GetOrCreateValue(player));
			if (state.enemies == "") {
				return null;
			}
			if (state.fronts.TryGetValue(continent, out Front front) && front.target is City old
					&& (!IsEnemy(player, old.owner, true) || old.location?.cityAtTile != old)) {
				state.fronts.Remove(continent);
				front = null;
			}
			if (front == null) {
				state.fronts[continent] = front = new Front {
					target = OurLand(player).Contains(continent) ? PickTargetCity(player, continent) : LeastDefendedCity(player, continent)
				};
				if (front.target != null) {
					log.Information("{Player} goes for {City}", player, front.target.name);
				}
			}
			return front.target;
		}

		// The enemy or plotted city on the landmass that our units bear on
		// most for its defence (Civ3 FUN_00445d70): the sum over our land
		// units there of attack times hit points over distance, doubled next
		// to the city; an eighth more for each strategic resource by the city
		// and a quarter more for each great wonder in it; over its defence.
		internal static City PickTargetCity(Player player, int continent) {
			List<MapUnit> ours = player.units.Where(u => u.IsLandUnit() && !u.IsLoaded() && u.location != null
				&& u.location.continent == continent && u.unitType.attack > 0).ToList();
			City best = null;
			double bestScore = 0;
			foreach (City city in EngineStorage.gameData.cities) {
				Tile tile = city.location;
				if (tile.continent != continent || city.owner.IsIndependent || !IsEnemy(player, city.owner, true) || !AIFogOfWar.KnowsTile(player, tile)) {
					continue;
				}
				double strength = 0;
				foreach (MapUnit u in ours) {
					int distance = u.location.DistanceTo(tile);
					if (distance > 0) {
						strength += 100.0 * u.unitType.attack * u.CompositeHitPoints() / distance * (distance == 1 ? 2 : 1);
					}
				}
				foreach (Tile t in tile.GetTilesWithinRankDistance(2)) {
					if (t.Resource?.Category == ResourceCategory.STRATEGIC) {
						strength = strength * 9 / 8;
					}
				}
				foreach (CityBuilding b in city.constructed_buildings) {
					if (b.building.IsGreatWonder() && !b.building.IsObsoleteFor(player)) {
						strength = strength * 5 / 4;
					}
				}
				double score = strength / (CityDefence(player, city, ours) + 3);
				if (score > bestScore) {
					bestScore = score;
					best = city;
				}
			}
			return best;
		}

		// Where to land on a landmass with no city or attacker of ours: the
		// enemy or plotted city that, as far as we can see, is defended least
		// (Civ3 FUN_0044a6f0).
		internal static City LeastDefendedCity(Player player, int continent) {
			City best = null;
			double least = double.MaxValue;
			foreach (City city in EngineStorage.gameData.cities) {
				Tile tile = city.location;
				if (tile.continent != continent || city.owner.IsIndependent || !IsEnemy(player, city.owner, true) || !AIFogOfWar.KnowsTile(player, tile)) {
					continue;
				}
				double defence = 0;
				if (AIFogOfWar.SeesUnitsOn(player, tile)) {
					foreach (MapUnit u in tile.UnitsSeenBy(player)) {
						if (u.IsLandUnit() && !u.IsLoaded() && u.maxHitPoints > 0) {
							defence += (double)u.unitType.defense * u.hitPointsRemaining;
						}
					}
					defence *= 1 + tile.overlayTerrainType.defenseBonus.amount + city.GetDefenseBonuses().Sum(b => b.amount);
				}
				if (defence < least) {
					least = defence;
					best = city;
				}
			}
			return best;
		}

		// What the units we can see in the city are worth in its defence.
		private static double CityDefence(Player player, City city, List<MapUnit> attackers) {
			Tile tile = city.location;
			if (attackers.Count == 0 || !AIFogOfWar.SeesUnitsOn(player, tile)) {
				return 0;
			}
			double sum = 0;
			foreach (MapUnit u in tile.UnitsSeenBy(player)) {
				if (u.CanDefendOnLand() && !u.IsLoaded() && u.maxHitPoints > 0) {
					sum += 100.0 * u.StrengthVersus(attackers[0], CombatRole.Defense, null) * u.hitPointsRemaining / u.maxHitPoints;
				}
			}
			return sum > 0 ? Math.Max(1, sum) : 0;
		}

		// Whether the unit is one Civ3WarAI plays: a warship, a leader, an explorer, or a land unit
		// with one of Civ3's fighting strategies. Kings, settlers, workers and
		// scouts have their own ways.
		internal static bool Plays(MapUnit unit) {
			if (UnitAI.Civ3WarAI.PlaysShip(unit) || UnitAI.Civ3WarAI.PlaysMissileSub(unit) || UnitAI.Civ3WarAI.PlaysLeader(unit) || UnitAI.Civ3WarAI.PlaysExplorer(unit)) {
				return true;
			}
			if (!unit.IsLandUnit() || unit.unitType.isKing || unit.IsLeader() || unit.unitType.isSettler || unit.unitType.isWorker
					|| unit.IsNuclearWeapon() || unit.IsLoaded() || !On(unit.owner)) {
				return false;
			}
			return unit.IsArmy() || StockWarPlotting.IsOffensive(unit) || StockWarPlotting.IsDefensive(unit) || PlayerAI.IsArtillery(unit);
		}

		// Whether another civ's soldiers, or the barbarians', stand on the
		// landmass within that many tiles (Civ3 FUN_0044b760): with atWar
		// only those of our enemies, and otherwise anyone's, but not a lone
		// guard in its camp.
		internal static bool StrangersNear(Player player, Tile tile, int radius, bool atWar) {
			foreach (Tile t in tile.GetTilesWithinRankDistance(radius)) {
				if (t == tile || t.continent != tile.continent || t.unitsOnTile.Count == 0 || !AIFogOfWar.SeesUnitsOn(player, t)) {
					continue;
				}
				List<MapUnit> strangers = t.UnitsSeenBy(player).Where(u => u.owner != player && u.IsLandUnit() && u.unitType.attack + u.unitType.defense > 0
					&& (atWar ? AIThreat.IsHostile(player, u.owner) : true)).ToList();
				if (strangers.Count > 1 || (strangers.Count == 1 && (atWar || !t.hasBarbarianCamp))) {
					return true;
				}
			}
			return false;
		}

		// Civ3 plays the units in the order they were built. Here those that
		// go with others play after them, so as not to fall a turn behind.
		internal static int Order(MapUnit unit) {
			if (UnitAI.Civ3TransportAI.TakesSettlers(unit.owner) && SeaRoutes.IsTransport(unit)) {
				// Once everyone has had the chance to board.
				return 2;
			}
			return StockWarPlotting.IsDefensive(unit) ? 1 : 0;
		}
	}
}
