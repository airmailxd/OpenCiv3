using System;
using System.Collections.Generic;
using System.Linq;
using C7Engine.Pathing;
using C7GameData;
using Serilog;

namespace C7Engine.AI.Advanced {
	// Where the first settler founds the capital: where it stands, as Civ3's AI
	// does, or a step or two away if a town there could make settlers a good
	// deal faster. All the towns of the first hundred turns come from this one.
	// (Seen with tools/ai-ladder: on the maps with a poor start we had two or
	// three cities at turn 40, the best rival six.)
	//
	// UNVERIFIED: the numbers here are the AI's judgement, tuned in games,
	// not Civ3's rules.
	internal static class FirstCity {
		// The most turns it may walk.
		public const string Knob = "FirstWalk";

		// What a turn without a city costs, how much better the other place must
		// be, and the turns looked ahead.
		private const float Delay = .97f, Better = 1.08f;
		private const int Turns = 60;

		private static readonly ILogger log = Log.ForContext(typeof(FirstCity));

		// Where a settler of a civ with no city yet goes: its own tile, if there
		// is nothing better near by.
		public static Tile Site(Player player, Tile start) {
			int most = player.IsAdvancedAi && !TideAI.IsOn() ? AdvancedTuning.GetInt(player, Knob) : 0;
			if (most <= 0) {
				return start;
			}
			float here = Worth(player, start), highest = here * Better;
			Tile best = start;
			foreach ((Tile t, float turns) in Near(player, start, most).OrderBy(w => w.Value).ThenBy(w => w.Key.XCoordinate).ThenBy(w => w.Key.YCoordinate)) {
				if (t == start || !t.IsAllowCities() || !SettlerLocationAI.IsStillValidSite(t, player)) {
					continue;
				}
				float worth = Worth(player, t) * MathF.Pow(Delay, MathF.Ceiling(turns));
				if (worth > highest) {
					(best, highest) = (t, worth);
				}
			}
			log.Debug("{Player} could found its first city at {Start} ({Here:0}) and does at {Best} ({Worth:0})", player, start, here, best, best == start ? here : highest);
			return best;
		}

		// The tiles a settler can walk to within so many turns, and the turns.
		internal static Dictionary<Tile, float> Near(Player player, Tile start, float most) {
			Dictionary<Tile, float> turns = new(ReferenceEqualityComparer.Instance) { [start] = 0 };
			UnitPrototype settler = EngineStorage.gameData.unitPrototypes.Find(u => u.isSettler);
			if (settler == null) {
				return turns;
			}
			float moves = Math.Max(1, settler.movement);
			PriorityQueue<Tile, float> open = new();
			open.Enqueue(start, 0);
			while (open.TryDequeue(out Tile t, out float at)) {
				if (at > turns[t]) {
					continue;
				}
				foreach ((TileDirection dir, Tile n) in t.neighbors) {
					if (n == Tile.NONE || !n.IsLand() || !AIFogOfWar.KnowsTile(player, n) || n.HasCity() || !settler.CanMoveBetween(t, n) || AIThreat.IsHostileTerritory(player, n)) {
						continue;
					}
					float then = at + UnitWalker.EdgeCost(player, t, dir, n, moves, settler);
					if (then <= most && (!turns.TryGetValue(n, out float known) || then < known)) {
						turns[n] = then;
						open.Enqueue(n, then);
					}
				}
			}
			return turns;
		}

		private readonly record struct Field(float food, float shields, float commerce, bool flat);

		// The settlers a town there would make in the coming turns, a settler
		// counting for thirty shields and forty food, the sooner the more.
		internal static float Worth(Player player, Tile site) {
			List<Field> near = Fields(player, site, 1), all = Fields(player, site, 2);
			int box = 20, citizens = 2, price = 30;
			UnitPrototype settler = EngineStorage.gameData.unitPrototypes.Find(u => u.isSettler);
			if (settler != null) {
				(citizens, price) = (Math.Max(1, settler.populationCost), Math.Max(1, player.ShieldCost(settler)));
			}
			// The centre feeds one and makes a shield, with a bonus more. (A forest
			// there is felled.)
			float centre = Math.Max(1, site.baseTerrainType.baseShieldProduction + (site.Resource != Resource.NONE && player.KnowsAboutResource(site.Resource) ? site.Resource.ShieldsBonus : 0));
			float total = 0, now = 1, food = 0, shields = 0;
			int size = 1;
			for (int turn = 0; turn < Turns; ++turn) {
				now *= Delay;
				// The borders grow after ten turns of the Palace's culture. A
				// worker improves a tile every eight turns or so.
				Field made = Work(turn < 10 ? near : all, size, citizens * box, price, centre, Math.Max(0, turn - 4) / 8);
				food = Math.Max(0, food + made.food);
				shields += made.shields;
				total += made.commerce * .3f * now;
				if (food >= box) {
					food = size < 6 ? 0 : box;
					size = Math.Min(6, size + 1);
				}
				if (size > citizens && shields >= price) {
					size -= citizens;
					shields -= price;
					total += 100 * now;
				} else if (shields > 2 * price) {
					// Beyond that something else is built.
					total += (shields - 2 * price) * now;
					shields = 2 * price;
				}
			}
			// With fresh water it grows beyond six, and by the sea it can trade
			// and send ships; hills are easy to hold.
			return total * (1 + (site.BordersRiver() || site.NeighborsFreshWater() ? .1f : 0) + (site.NeighborsOcean() ? .05f : 0) + (site.baseTerrainType.Key == "hills" ? .05f : 0));
		}

		private static List<Field> Fields(Player player, Tile site, int ranks) => site.GetTilesWithinRankDistance(ranks)
			.Where(t => t != Tile.NONE && t != site && !(t.OwningPlayer() is Player owner && owner != player))
			// What we can't see yet may be anything.
			.Select(t => !AIFogOfWar.KnowsTile(player, t) ? new Field(1.3f, .5f, .3f, false)
				: new Field(t.FoodYield(player).yield, t.ProductionYield(player).yield, t.CommerceYield(player).yield, t.IsLand() && t.overlayTerrainType == t.baseTerrainType)).ToList();

		// What the town has over for growth, and makes, with its citizens where
		// they bring the food and shields for a settler soonest.
		private static Field Work(List<Field> fields, int size, float foodWanted, float shieldsWanted, float centre, int improved) {
			List<Field> fed = fields.OrderByDescending(f => f.food).ThenByDescending(f => f.shields + f.commerce / 2).ToList();
			Field best = default;
			float highest = float.MinValue;
			for (int k = 0; k <= size; ++k) {
				List<Field> at = fed.Take(k).ToList();
				at.AddRange(fed.Skip(k).OrderByDescending(f => f.shields).ThenByDescending(f => f.food).Take(size - k));
				// A mine on open land, or water where that is what it needs.
				int better = Math.Min(improved, at.Count(f => f.flat));
				float food = 2 + at.Sum(f => f.food) - 2 * size, shields = centre + at.Sum(f => f.shields) + better;
				float score = Math.Min(food / foodWanted, shields / shieldsWanted) + .1f * (food / foodWanted + shields / shieldsWanted);
				if (score > highest) {
					(best, highest) = (new Field(food, shields, 2 + at.Sum(f => f.commerce), false), score);
				}
			}
			return best;
		}
	}
}
