using System;
using System.Collections.Generic;
using System.Linq;
using C7GameData;

namespace C7Engine.AI {
	// Where a city's citizens work, as Civ3's governor decides it
	// (City_manage_by_governor 0x437000): the Standard AI's cities, and the
	// human's, whose governor is the same one.
	public static class Civ3Citizens {
		// Turns it off, for trials: the citizens are placed by
		// CityTileAssignmentAI's own weights.
		internal const string Off = "no-civ3-citizens";

		// Up to this many citizens change places at a time.
		private const int MaxSwaps = 100;

		public static bool On(Player player) {
			return player != null && (player.isHuman || Civ3Style.On(player)) && !player.IsIndependent
				&& !AiExperiments.Has(player, Off);
		}

		// The tiles in the order Civ3 looks at them (0x5f66a0), which settles
		// ties: clockwise from the north-east, the nearest eight first.
		private static readonly (int x, int y)[] order = [
			(1, -1), (2, 0), (1, 1), (0, 2), (-1, 1), (-2, 0), (-1, -1), (0, -2),
			(1, -3), (2, -2), (3, -1), (3, 1), (2, 2), (1, 3), (-1, 3), (-2, 2), (-3, 1), (-3, -1), (-2, -2), (-1, -3),
		];

		// Puts the city's idle labourers to work. With everyone, all of its
		// citizens are placed afresh, some as entertainers to keep the city
		// out of disorder; resisters stay idle. Returns whether anyone's work
		// changed.
		public static bool Manage(GameData gameData, City city, bool everyone) {
			return new Governor(gameData, city).Manage(everyone);
		}

		private sealed class Governor {
			private readonly GameData gameData;
			private readonly City city;
			private readonly Player owner;
			private readonly List<CityResident> citizens;
			private readonly List<Tile> tiles;
			private readonly Dictionary<Tile, (int food, int shields, int commerce)> yields = new();
			private readonly CitizenType laborer;
			private readonly List<CitizenType> specialists;
			private readonly bool canGrow;
			private readonly int foodWeight;
			private readonly bool anarchy;
			private readonly bool wantsShields;
			private int surplus;

			public Governor(GameData gameData, City city) {
				this.gameData = gameData;
				this.city = city;
				owner = city.owner;
				citizens = city.WorkingResidents().ToList();
				laborer = gameData.citizenTypes.Find(x => x.IsDefaultCitizen);
				specialists = owner.GetKnownSpecialists(gameData);

				HashSet<Tile> workable = city.GetWorkableTiles().ToHashSet();
				tiles = order.Select(d => city.location.map.tileAt(city.location.XCoordinate + d.x, city.location.YCoordinate + d.y))
					.Where(workable.Remove).ToList();
				// Rules with a wider city radius have more.
				tiles.AddRange(city.GetWorkableTiles().Where(workable.Contains));

				canGrow = city.CanGrowPopulationByOne(gameData);
				foodWeight = canGrow ? (city.governor.emphasizeFood ? 16 : 4) : 0;
				anarchy = owner.government?.corruptionType == Government.CorruptionType.Catastrophic;
				wantsShields = city.itemBeingProduced == null || city.itemBeingProduced is Inflow
					|| city.shieldsStored < owner.ShieldCost(city.itemBeingProduced);
			}

			public bool Manage(bool everyone) {
				List<(Tile, CitizenType)> before = citizens.Select(r => (r.tileWorked, r.citizenType)).ToList();
				if (everyone) {
					foreach (CityResident r in citizens) {
						Leave(r);
						r.citizenType = laborer;
					}
				}
				surplus = city.CurrentFoodYield() - citizens.Count * City.FoodPerCitizen(owner.rules);

				Queue<CityResident> free = new(citizens.Where(IsFree));
				while (free.Count > 0 && Best(0) is Tile tile) {
					Work(free.Dequeue(), tile);
				}
				if (everyone) {
					KeepOrder();
					Swap();
				}
				if (citizens.Any(IsFree) && specialists.Count > 0) {
					CitizenType calling = Calling();
					foreach (CityResident r in citizens.Where(IsFree)) {
						r.citizenType = calling;
					}
				}
				city.RecalculateCitizenMoods(gameData);
				return !before.SequenceEqual(citizens.Select(r => (r.tileWorked, r.citizenType)));
			}

			private static bool IsFree(CityResident r) => r.citizenType.IsDefaultCitizen && r.tileWorked == Tile.NONE;

			private (int food, int shields, int commerce) Yields(Tile tile) {
				if (!yields.TryGetValue(tile, out var y)) {
					y = (tile.FoodYield(city).yield, tile.ProductionYield(city).yield, tile.CommerceYield(city).yield);
					yields[tile] = y;
				}
				return y;
			}

			private void Work(CityResident r, Tile tile) {
				r.tileWorked = tile;
				tile.personWorkingTile = r;
				surplus += Yields(tile).food;
			}

			private void Leave(CityResident r) {
				if (r.tileWorked == Tile.NONE) {
					return;
				}
				surplus -= Yields(r.tileWorked).food;
				if (r.tileWorked.personWorkingTile == r) {
					r.tileWorked.personWorkingTile = null;
				}
				r.tileWorked = Tile.NONE;
			}

			// What the tile is worth to the city (0x42d1e0), if it had so much
			// less food than it has. A growing city wants 2 food a turn over.
			private int Score(Tile tile, int without) {
				(int food, int shields, int commerce) = Yields(tile);
				int spare = surplus - without - (canGrow ? 2 : 0);
				bool hungry = spare < 0;
				int score = 0;
				if (!anarchy) {
					if (wantsShields) {
						score += shields * (hungry ? 4 : city.governor.emphasizeProduction ? 64 : 16);
					}
					score += commerce * (!hungry && city.governor.emphasizeCommerce ? 4 : 1);
				}
				if (!hungry) {
					return score + foodWeight * food;
				}
				int over = Math.Max(0, spare + food);
				return score + foodWeight * over + 16 * (food - over);
			}

			// The best tile nobody works, if any is worth working.
			private Tile Best(int without) {
				Tile best = null;
				int most = 0;
				foreach (Tile tile in tiles) {
					if (tile.personWorkingTile == null && Score(tile, without) is int score && score > most) {
						best = tile;
						most = score;
					}
				}
				return best;
			}

			// The citizen who would be missed least (0x436f10). (One listed on a
			// tile without working it can't be taken off it either, and KeepOrder
			// would never end.)
			private CityResident Least() {
				CityResident least = null;
				int fewest = 9999;
				foreach (Tile tile in tiles) {
					if (tile.personWorkingTile is CityResident r && r.city == city && r.tileWorked == tile && r.citizenType.IsDefaultCitizen
							&& Score(tile, Yields(tile).food) is int score && score < fewest) {
						least = r;
						fewest = score;
					}
				}
				return least;
			}

			private CitizenType Entertainer() => specialists.MaxBy(x => x.Luxuries);

			private void KeepOrder() {
				if (specialists.Count == 0) {
					return;
				}
				while (city.RecalculateCitizenMoods(gameData) == City.Mood.Unhappy) {
					CityResident r = citizens.Find(IsFree) ?? Least();
					if (r == null) {
						return;
					}
					Leave(r);
					r.citizenType = Entertainer();
				}
			}

			// The first citizens were placed before the city knew what the
			// others would bring in: those on the poorest tiles move to better
			// ones.
			private void Swap() {
				for (int i = 0; i < MaxSwaps; ++i) {
					CityResident r = Least();
					Tile to = Best(0);
					if (r == null || to == null) {
						return;
					}
					int food = Yields(r.tileWorked).food;
					if (Score(to, food) <= Score(r.tileWorked, food)) {
						return;
					}
					Leave(r);
					Work(r, to);
				}
			}

			// What those with no tile worth working do: scientists or tax
			// collectors, whichever the civ is shorter of.
			private CitizenType Calling() {
				bool science = false;
				Tech tech = Tech.FindById(gameData.techs, owner.currentlyResearchedTech);
				if (tech != null && (owner.scienceRate > 0 || !owner.isHuman)) {
					int beakers = owner.BeakersPerTurn();
					science = owner.taxRate > owner.scienceRate
						&& (beakers <= 0 || gameData.TechCostFor(tech, owner) > beakers * owner.rules.MaximumResearchTime);
					science |= owner.isHuman && owner.taxRate == 0;
				}
				int Worth(CitizenType t) => science ? 4 * t.Research + 2 * t.Taxes + t.Luxuries : 4 * t.Taxes + 2 * t.Research + t.Luxuries;
				CitizenType best = specialists.MaxBy(Worth);
				return Worth(best) > 0 ? best : Entertainer();
			}
		}
	}
}
