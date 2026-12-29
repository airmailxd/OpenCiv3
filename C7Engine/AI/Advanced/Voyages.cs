using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using C7Engine.AI.UnitAI;
using C7GameData;
using C7GameData.AIData;
using Serilog;

namespace C7Engine.AI.Advanced {
	// How far a settler goes to found a city. A site many turns away is mostly
	// somebody else's by the time it gets there: of the settlers sent by sea
	// after turn 100 only four in ten founded a city, 28 turns later, and the
	// others went from shore to shore for up to a hundred, with an escort and a
	// ship, all three on the payroll (48 games on Demigod, measured with
	// tools/ai-ladder). So none goes further than so many turns, none is built
	// for sites further off than that, and one at sea whose site is gone looks for
	// another close by or goes home.
	internal static class Voyages {
		private static readonly ILogger log = Log.ForContext(typeof(Voyages));

		public const string TripKnob = "TripTurns";
		public const string DetourKnob = "DetourTurns";
		public const string UntilKnob = "SailUntil";
		public const string ShipsKnob = "SpareShips";
		public const string ContestKnob = "Contest";

		public static bool On(Player us) => BuildPlanner.On(us) && AdvancedTuning.GetInt(us, TripKnob) > 0;

		private static int Longest(Player us) => AdvancedTuning.GetInt(us, TripKnob);

		// How many sites a settler looks for a way to.
		private const int MostTried = 6;

		// The best site the settler gets to in time, with the way there, or none.
		public static Tile ChooseSite(MapUnit settler, Player us, SettlerAIData data) {
			Tile from = settler.location;
			List<Tile> tried = new();
			Func<Tile, float> hurry = Contested(us);
			foreach (Tile site in SettlerLocationAI.GetScoredSettlerCandidates(from, us, data.unreachableDestinations)
					.OrderByDescending(s => s.Value * FastExpand.SiteTravelFactor(from, s.Key) * hurry(s.Key)).Select(s => s.Key)) {
				if (tried.Exists(t => t.DistanceTo(site) <= 2)) {
					continue;
				}
				data.destination = site;
				int turns = SettlerAI.ChooseRoute(settler, us, data);
				if (turns <= Longest(us)) {
					return site;
				}
				log.Debug("{Settler} would take {Turns} turns to {Site}", settler, turns, site);
				tried.Add(site);
				if (tried.Count >= MostTried) {
					break;
				}
			}
			// None is built for those for a while.
			Empire.NoWayTo(us, tried);
			data.destination = Tile.NONE;
			data.port = null;
			data.landing = null;
			data.pathToDestination = null;
			return Tile.NONE;
		}

		// How near a rival's city must be for its settlers to be there before long,
		// and by how many tiles nearer it counts in full.
		private const int RivalDistance = 12, Closer = 6;

		// What a site counts beside its worth: more, the nearer it is to a rival's
		// city that we know of. Those further in are still free later on.
		private static Func<Tile, float> Contested(Player us) {
			float more = (float)AdvancedTuning.Get(us, ContestKnob);
			if (more <= 0) {
				return _ => 1;
			}
			List<Tile> theirs = EngineStorage.gameData.players.Where(p => p != us && !p.IsIndependent).SelectMany(p => p.cities)
				.Select(c => c.location).Where(t => AIFogOfWar.KnowsTile(us, t)).ToList();
			return t => {
				int near = theirs.Where(o => o.continent == t.continent).Select(o => o.DistanceTo(t)).DefaultIfEmpty(RivalDistance).Min();
				return 1 + more * Math.Clamp((RivalDistance - near) / (float)Closer, 0, 1);
			};
		}

		// Another site for the settler aboard, the best a few turns' sail from
		// where the ship is. Returns whether there is one.
		public static bool TurnAside(MapUnit ship, Player us, SettlerAIData voyage) {
			voyage.unreachableDestinations.Add(voyage.destination);
			foreach (Tile n in voyage.destination.neighbors.Values) {
				voyage.unreachableDestinations.Add(n);
			}
			Dictionary<Tile, int> steps = SeaRoutes.SailingDistances(ship);
			int moves = Math.Max(1, ship.MaxMovementPoints()), most = AdvancedTuning.GetInt(us, DetourKnob);
			(Tile site, Tile landing, float worth) best = (null, null, 0);
			foreach ((Tile site, float score) in SettlerLocationAI.GetScoredSettlerCandidates(ship.location, us, voyage.unreachableDestinations)) {
				if (TurnsBySea(steps, moves, site, us) is not (int turns, Tile landing) || turns > most) {
					continue;
				}
				float worth = score * MathF.Pow(LaterTurn, turns);
				if (worth > best.worth) {
					best = (site, landing, worth);
				}
			}
			if (best.site == null) {
				return false;
			}
			voyage.destination = best.site;
			voyage.landing = best.landing;
			return true;
		}

		// How much less a site is worth for each turn on the way there.
		private const float LaterTurn = .93f;
		// How far from its site a settler steps ashore.
		private const int MostInland = 2;

		// How soon a settler at sea is at the site, and where it goes ashore.
		private static (int turns, Tile landing)? TurnsBySea(Dictionary<Tile, int> steps, int moves, Tile site, Player us) {
			(int, Tile)? best = null;
			int least = int.MaxValue;
			foreach (Tile land in site.GetTilesWithinRankDistance(MostInland)) {
				if (land == Tile.NONE || !land.IsLand() || land.continent != site.continent || !SeaRoutes.CanLandOn(land, us)) {
					continue;
				}
				foreach (Tile water in land.neighbors.Values) {
					if (water != Tile.NONE && water.IsWater() && steps.TryGetValue(water, out int sail)) {
						int turns = (sail + moves - 1) / moves + 1 + land.DistanceTo(site);
						if (turns < least) {
							(best, least) = ((turns, land), turns);
						}
					}
				}
			}
			return best;
		}

		////////////////////////////////////////////////////////////////////
		// Which sites settlers are built for

		// The fewest turns a settler loses in port, and how much longer the way is
		// than the crow flies.
		private const int PortTurns = 3;
		private const float Winding = 1.2f;

		// Whether a site is near enough to one of our cities, or for a ship of ours
		// from one of them, to build a settler for. (The caller keeps how far
		// ships sail from one site to the next.)
		public static bool IsNear(Player us, Tile site, ref Dictionary<Tile, int> sea, ref int moves) {
			if (!On(us)) {
				return true;
			}
			int longest = Longest(us);
			if (us.cities.Exists(c => c.location.continent == site.continent && c.location.DistanceTo(site) * Winding <= longest)) {
				return true;
			}
			if (EngineStorage.gameData.turn > AdvancedTuning.GetInt(us, UntilKnob)) {
				return false;
			}
			sea ??= SeaRoutes.SailingDistances(us, out moves);
			return moves > 0 && TurnsBySea(sea, moves, site, us) is (int turns, Tile _) && turns + PortTurns <= longest;
		}

		// Whether a settler from the city would get to one of the sites in time.
		public static bool Reaches(Player us, City city, List<Tile> sites) {
			if (!On(us)) {
				return true;
			}
			int longest = Longest(us);
			if (sites.Exists(t => t.continent == city.location.continent && t.DistanceTo(city.location) * Winding <= longest)) {
				return true;
			}
			if (!city.location.NeighborsWater() || EngineStorage.gameData.turn > AdvancedTuning.GetInt(us, UntilKnob)) {
				return false;
			}
			int wait = (int)Math.Min(longest, SeaRoutes.TurnsUntilTransportAt(us, city));
			Dictionary<Tile, int> sea = SeaRoutes.SailingDistances(us, out int moves, city);
			return moves > 0 && sites.Exists(t => TurnsBySea(sea, moves, t, us) is (int turns, Tile _) && turns + wait <= longest);
		}

		////////////////////////////////////////////////////////////////////
		// Ships

		// Lets ships go that nobody has use for, all but a few, while we pay for
		// units: a ship kept for thirty turns costs as much as a new one.
		public static async Task LetShipsGo(Player us) {
			int keep = AdvancedTuning.GetInt(us, ShipsKnob);
			if (keep < 0 || Conquest.ShipsWanted(us) > 0) {
				return;
			}
			(int total, int allowed, int cost) = us.TotalUnitsAllowedUnitsAndSupportCost();
			if (cost <= 0 || total <= allowed) {
				return;
			}
			List<MapUnit> idle = us.units.Where(u => u.location.cityAtTile?.owner == us && SeaExplorers.IsFree(us, u) && !SeaExplorers.Has(u)).ToList();
			foreach (MapUnit ship in idle.OrderBy(u => u.unitType.capacity * u.MaxMovementPoints()).ThenBy(u => u.id.ToString()).Take(Math.Min(total - allowed, idle.Count - keep))) {
				log.Debug("{Player} lets {Ship} go, one of {Idle} with nothing to do", us, ship, idle.Count);
				await ship.Disband();
			}
		}
	}
}
