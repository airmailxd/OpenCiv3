using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using C7Engine.AI;
using C7GameData;
using static C7GameData.PlayerRelationship;
using Strategy = C7GameData.Save.SaveUnitPrototype.Flag;

namespace C7Engine.AI.UnitAI {
	// How Civ3's units explore (0x466820). A unit that has begun goes on, turn
	// after turn, until it is hurt, an enemy stands next to it or there is
	// nothing left to find. It goes to the best of the tiles within three that
	// it can reach this turn, and if none of them has anything to show, to the
	// nearest tile of its landmass or sea from which it would see something
	// new.
	public partial class Civ3WarAI {
		public const string ExplorersOff = "no-civ3-explorers";

		// How far around itself it looks first.
		private const int LookAround = 3;

		// The landmasses and seas a civ has nothing left to find on, with how
		// many tiles it knew when it gave up. Civ3 keeps a flag for each.
		private sealed class Explored {
			public readonly Dictionary<int, int> places = new();
		}

		private static readonly ConditionalWeakTable<Player, Explored> explored = new();

		private static bool ExplorersOn(Player player) => Civ3War.On(player) && !AiExperiments.Has(player, ExplorersOff);

		internal static bool PlaysExplorer(MapUnit unit) {
			return unit.IsLandUnit() && unit.unitType.flags.Contains(Strategy.AIExplore) && unit.unitType.attack + unit.unitType.defense == 0
				&& !unit.IsLoaded() && ExplorersOn(unit.owner);
		}

		// Whether the unit is out exploring.
		internal static bool IsExploring(MapUnit unit) {
			return unit.currentAI is ExplorerAI || (minds.TryGetValue(unit, out Mind mind) && mind.explores);
		}

		private static int PlaceOf(MapUnit unit) => unit.IsWaterUnit() ? SeaOf(unit.location) : unit.location.continent;

		internal static bool NothingLeftToFind(Player player, int place) {
			return explored.TryGetValue(player, out Explored found) && found.places.TryGetValue(place, out int known)
				&& known == player.tileKnowledge.knownTiles.Count;
		}

		// How many others explore where the unit is.
		private int FellowExplorers() {
			int place = PlaceOf(unit);
			return player.units.Count(u => u != unit && u.location != null && !u.IsLoaded() && u.IsWaterUnit() == unit.IsWaterUnit() && IsExploring(u) && PlaceOf(u) == place);
		}

		private async Task<bool> StartExploring() {
			if (NothingLeftToFind(player, PlaceOf(unit))) {
				return false;
			}
			mind.charge = null;
			mind.path = null;
			mind.explores = true;
			return await KeepExploring();
		}

		// One step of it; false, and no longer exploring, if it can't go on.
		private async Task<bool> KeepExploring() {
			if (MayExplore()) {
				if (await ContinuePath()) {
					return true;
				}
				// A soldier fights what it can on the way.
				if (KindOf(unit) == Kind.Attacker && (await FillEmptyCity(1)
						|| (BestAttack(0x100 + 8 * Aggression).Item1 is Tile prey && await Go(prey)))) {
					return true;
				}
				Tile next = BestAround() ?? reach.First(ShowsMore);
				if (next == null) {
					explored.GetOrCreateValue(player).places[PlaceOf(unit)] = player.tileKnowledge.knownTiles.Count;
				} else if (await Go(next)) {
					return true;
				}
			}
			mind.explores = false;
			mind.path = null;
			return false;
		}

		private bool MayExplore() {
			if (Hurt) {
				return false;
			}
			if (KindOf(unit) is Kind.Attacker or Kind.Defender) {
				if (Civ3War.TargetCity(player, unit.location.continent) != null || Civ3War.Invaded(player, unit.location.continent)
						|| (OurCityHere is City city && HoldsCity(unit, player, city))) {
					return false;
				}
			}
			bool hidden = unit.unitType.hasHiddenNationality;
			return !unit.location.neighbors.Values.Any(t => t != Tile.NONE && t.continent == unit.location.continent
				&& AIFogOfWar.SeesUnitsOn(player, t) && t.UnitsSeenBy(player).Any(u => u.owner != player && !u.owner.isBarbarians && (hidden || AtWar(player, u.owner))));
		}

		// Known, empty, and nobody else's.
		private bool MayLookFrom(Tile t) {
			if (t == Tile.NONE || t == unit.location || t.unitsOnTile.Count > 0 || !player.tileKnowledge.isTileKnown(t)) {
				return false;
			}
			if (unit.IsWaterUnit() ? !IsOn(PlaceOf(unit), t) || unit.IsUnsafeWater(t) : !t.IsLand() || t.continent != unit.location.continent) {
				return false;
			}
			Player lord = t.OwningPlayer();
			return (lord == null || lord == player) && (t.cityAtTile == null || t.cityAtTile.owner == player);
		}

		private Tile BestAround() {
			Tile best = null;
			int most = 0;
			HashSet<Tile> nearer = new();
			for (int ring = 1; ring <= LookAround; ++ring) {
				foreach (Tile t in unit.location.GetTilesWithinTileSquare(ring)) {
					if (!nearer.Add(t) || !MayLookFrom(t)) {
						continue;
					}
					int worth = WorthLooking(t);
					if (worth <= 0) {
						continue;
					}
					worth += GameData.rng.Next(4) + (ring == 1 ? 0x10 : ring == 2 ? 8 : 0);
					if (t.overlayTerrainType.IsHills) {
						worth += 1;
					} else if (t.overlayTerrainType.IsMountains) {
						worth += 2;
					}
					if (t.IsLand() && t.NeighborsWater()) {
						worth += 4;
					}
					if (worth > most && reach.TurnsTo(t, 1) == 1) {
						best = t;
						most = worth;
					}
				}
			}
			return best;
		}

		// A hut to open, huts beside it, and the unknown tiles beside it.
		private int WorthLooking(Tile t) {
			bool opensHuts = unit.IsLandUnit();
			int worth = opensHuts && t.hasGoodyHut ? 0x100 : 0;
			foreach (Tile n in t.neighbors.Values) {
				if (n == Tile.NONE) {
					continue;
				}
				if (opensHuts && n.hasGoodyHut) {
					worth += 0x20;
				}
				if (!player.tileKnowledge.isTileKnown(n)) {
					++worth;
				}
			}
			return worth;
		}

		private bool ShowsMore(Tile t) {
			return MayLookFrom(t)
				&& t.neighbors.Values.Any(n => n != Tile.NONE && (!player.tileKnowledge.isTileKnown(n) || n.neighbors.Values.Any(o => o != Tile.NONE && !player.tileKnowledge.isTileKnown(o))))
				&& player.tileKnowledge.GetTilesVisibleToUnit(t).Any(s => !player.tileKnowledge.isTileKnown(s));
		}

		// An explorer explores while there is something left to see on its
		// landmass, and then goes home and is disbanded (0x457850).
		private async Task<bool> PlayExplorer() {
			if (await StartExploring()) {
				return true;
			}
			if (OurCityHere != null && NothingLeftToFind(player, unit.location.continent)) {
				log.Information("{Unit} has nothing left to explore and is disbanded", unit);
				await unit.Disband();
				return true;
			}
			return (Hurt && await Heal()) || await FallBack();
		}
	}
}
