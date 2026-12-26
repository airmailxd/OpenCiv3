using System;
using System.Linq;
using System.Threading.Tasks;
using C7Engine.AI;
using C7Engine.AI.UnitAI;
using C7GameData;
using static C7GameData.PlayerRelationship;

namespace C7Engine {
	// What the AIs do with nuclear weapons.
	//
	// The Standard AI's by Civ3's rules (Civ3TargetValue, and 0x462940 for
	// ICBMs, 0x4626b0 for the others): it fires at the best city in range
	// whenever it may, but only at a civ that has used nuclear weapons itself
	// or that it couldn't hate more. So it never strikes first. A missile with
	// nothing to fire at goes aboard a missile submarine in its port (see
	// Civ3WarAI_Missiles.cs).
	//
	// The others' is deliberately simple: while at war, fire at the
	// enemy city where a detonation does the most damage, as long as that is
	// worth a nuke and doesn't hit the AI's own cities and units or civs it
	// isn't at war with. Otherwise the nuke waits where it is.
	public static class NuclearAI {
		// The least damage (population plus enemy units) worth a nuke.
		public const int MinTargetValue = 8;

		// Turns Civ3's rules off, for trials against them.
		public const string Off = "no-civ3-nukes";

		internal static bool PlaysAsCiv3(Player player) => Civ3War.On(player) && !AiExperiments.Has(player, Off);

		public static Tile ChooseTarget(Player player, MapUnit nuke) {
			GameData gameData = EngineStorage.gameData;
			AIFogOfWar.Refresh(player);
			if (PlaysAsCiv3(player)) {
				return gameData.cities.Where(c => c.owner != player && nuke.CanNukeTile(c.location))
					.Select(c => (city: c, value: Civ3TargetValue(player, c))).Where(t => t.value > 0)
					.OrderByDescending(t => t.value).FirstOrDefault().city?.location;
			}
			Tile best = null;
			int bestValue = MinTargetValue - 1;
			foreach (Player enemy in gameData.players) {
				if (enemy == player || enemy.defeated || enemy.IsIndependent || !AtWar(player, enemy)) {
					continue;
				}
				foreach (City city in enemy.cities) {
					// With the AI fog of war, only the cities we know of.
					if (!nuke.CanNukeTile(city.location) || !AIFogOfWar.KnowsTile(player, city.location)) {
						continue;
					}
					int value = TargetValue(player, city.location);
					if (value > bestValue) {
						bestValue = value;
						best = city.location;
					}
				}
			}
			return best;
		}

		// What the city is worth a nuke to the player, 0 for not at all (Civ3
		// 0x44e8e0). Its owner must be at war with us, or about to be, and
		// have used nuclear weapons on us or on anyone, or be hated as much as
		// can be. Nobody else may be in the blast, nor we.
		internal static int Civ3TargetValue(Player player, City city) {
			GameData gameData = EngineStorage.gameData;
			Player owner = city.owner;
			if (owner.IsIndependent || !Civ3War.IsEnemy(player, owner, true) || !AIFogOfWar.KnowsTile(player, city.location) || !Deserves(gameData, player, owner)) {
				return 0;
			}
			int value = 2 * city.residents.Count(r => r.nationality == owner.civilization) + 1
				+ 2 * city.GetCulturePerTurn() + city.CurrentProductionYield().useful + Commerce(city);
			City capital = player.cities.Find(c => c.IsCapital());
			foreach (Tile t in MapUnit.NuclearBlastArea(city.location)) {
				bool seen = AIFogOfWar.SeesUnitsOn(player, t);
				if (t != city.location && (IsBystander(player, t.OwningPlayer()) || (seen && t.unitsOnTile.Any(u => IsBystander(player, u.owner))))) {
					return 0;
				}
				if (seen) {
					value += t.unitsOnTile.Count(u => u.owner != player);
				}
				if (t.HasRoad() && t.Resource is Resource resource && resource != Resource.NONE && player.KnowsAboutResource(resource)) {
					value += resource.Category switch {
						ResourceCategory.STRATEGIC => Civ3Trades.StrategicValue(gameData, player, resource) / 40,
						ResourceCategory.LUXURY => Civ3Trades.LuxuryValue(player, capital?.GetAvailableResources(gameData) ?? new()) / 80,
						_ => 0,
					};
				}
			}
			if (MapUnit.HasMissileDefense(owner)) {
				value /= 2;
			}
			return value / (city.residents.Count(r => r.nationality == player.civilization) + 1);
		}

		private static int Commerce(City city) {
			CommerceBreakdown commerce = city.CurrentCommerceYield();
			return commerce.taxes + commerce.beakers + commerce.happiness;
		}

		private static bool IsBystander(Player player, Player other) {
			return other != null && !Civ3War.IsEnemy(player, other, true);
		}

		private static bool Deserves(GameData gameData, Player player, Player other) {
			if (!TryGetRelationship(player, other, out PlayerRelationship view)) {
				return false;
			}
			// Civ3 bounds its attitudes by half the map's width and height.
			int worst = (gameData.map.numTilesWide + gameData.map.numTilesTall) / 2;
			return view.nuclearAttacksSuffered > 0 || view.nuclearAtrocityCount > 0 || Attitudes.Points(gameData, player, other) >= worst;
		}

		// The damage a nuke over the tile would do to the player's enemies, or
		// -1 if it would also hit the player or anyone it isn't at war with,
		// whether their cities, their units or just their territory.
		internal static int TargetValue(Player player, Tile target) {
			int value = 0;
			foreach (Tile t in MapUnit.NuclearBlastArea(target)) {
				Player territoryOwner = t.OwningPlayer();
				if (territoryOwner != null && !IsEnemy(player, territoryOwner)) {
					return -1;
				}
				if (t.HasCity()) {
					if (!IsEnemy(player, t.cityAtTile.owner)) {
						return -1;
					}
					value += t.cityAtTile.residents.Count / 2;
				}
				// With the AI fog of war, the units we can see now.
				if (!AIFogOfWar.SeesUnitsOn(player, t)) {
					continue;
				}
				foreach (MapUnit unit in t.unitsOnTile) {
					if (!IsEnemy(player, unit.owner)) {
						return -1;
					}
					++value;
				}
			}
			return value;
		}

		private static bool IsEnemy(Player player, Player other) {
			return other != null && other != player && AtWar(player, other);
		}

		// Fires the nuke if there's a target worth it. Returns whether it did.
		public static async Task<bool> TryStrike(Player player, MapUnit nuke) {
			Tile target = ChooseTarget(player, nuke);
			if (target == null) {
				if (PlaysAsCiv3(player)) {
					Civ3WarAI.BoardMissileSub(nuke);
				}
				return false;
			}
			await nuke.NuclearStrike(target);
			return true;
		}
	}
}
