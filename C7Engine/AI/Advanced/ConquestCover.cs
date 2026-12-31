using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using C7Engine.AI.UnitAI;
using C7Engine.Pathing;
using C7GameData;
using C7GameData.Save;
using static C7GameData.PlayerRelationship;

namespace C7Engine.AI.Advanced {
	// Siege engines can't defend themselves: whoever walks up to them takes
	// them along and turns them on us. So ours go from town to town, and end no
	// turn in the open where someone could come, unless a defender is by them.
	// (Owner, 2026-12-28: "catapults and other bombardment units are often
	// unescorted and easily captured", which "will be exploited by human
	// players". Late in the game some 40 were taken from us in the open in 150
	// turns; measured with tools/ai-ladder.)
	//
	// A human also declares war for what stands there to be taken, so the
	// soldiers of civs at peace with us count too.
	//
	// UNVERIFIED: the numbers here are the AI's judgement, tuned in games,
	// not Civ3's rules.
	internal static partial class Conquest {
		// The siege engines in the open that one defender will do for.
		private const int GunsACover = 6;
		// How near another civ's land its soldiers may come out of nowhere: as
		// far as Cavalry rides in a day.
		private const int UnseenDistance = 3;
		// The turns for which a town taken from an enemy may be theirs again.
		private const int ShakyTurns = 10;
		// The chance that a town falls overnight at which the land behind it is no
		// longer safe.
		private const float ShakyTown = .1f;
		// The chance that a town falls overnight at which siege engines keep out
		// of it.
		private const float RiskyTown = .35f;

		// The tiles near other civs' land, as of this turn, and whether one of
		// those is at war with us: we don't see who stands there.
		private static Dictionary<Tile, bool> NearOthers(State s, Player us) {
			if (s.nearOthersTurn != Turn) {
				s.nearOthersTurn = Turn;
				s.nearOthers.Clear();
				foreach (Tile t in EngineStorage.gameData.map.tiles) {
					if (t.IsLand() && t.OwningPlayer() is Player lord && lord != us && !lord.IsIndependent) {
						bool foe = AIThreat.IsHostileTerritory(us, t);
						foreach (Tile near in t.GetTilesWithinRankDistance(UnseenDistance)) {
							s.nearOthers[near] = foe || s.nearOthers.GetValueOrDefault(near);
						}
					}
				}
				// Through a town that falls they ride on the same night, by the
				// roads of its land. (Five Cannons were taken a step from the
				// town they were bound for, once the single Musketman of another
				// had fallen.)
				foreach (City c in us.cities) {
					bool taken = c.capturedFrom != null && Turn - c.ownerChangedTurn <= ShakyTurns && EngineStorage.gameData.players.Exists(p => p.civilization == c.capturedFrom && !p.defeated && AtWar(us, p));
					if (taken || Danger.ForGuns(us).Threatens(c.location) && TownFalls(us, c.location) >= ShakyTown) {
						foreach (Tile near in c.location.GetTilesWithinRankDistance(UnseenDistance + (taken ? 1 : 0))) {
							s.nearOthers[near] = true;
						}
					}
				}
			}
			return s.nearOthers;
		}

		private static float TownFalls(Player us, Tile t) => FallsTonight(Danger.ForGuns(us).Attackers(t), Danger.ForGuns(us).Strength(t), t, t.unitsOnTile.Where(u => u.owner == us && !u.IsLoaded() && u.CanDefendOnLand()));

		private static bool HasGuard(Player us, Tile t) => t.unitsOnTile.Exists(u => u.owner == us && !u.IsLoaded() && u.CanDefendOnLand());

		// Whether units that can't defend themselves may spend the night there
		// alone: in a town of ours that someone holds, or where nobody can come.
		private static bool IsSafe(State s, Player us, Tile t) {
			bool foes = Danger.ForGuns(us).Threatens(t), reached = foes || Danger.OfStrangers(us).Threatens(t);
			if (t.cityAtTile?.owner == us) {
				return !reached || HasGuard(us, t) && (!foes || TownFalls(us, t) < RiskyTown);
			}
			Player lord = t.OwningPlayer();
			return !reached && (lord == null || lord == us) && !NearOthers(s, us).ContainsKey(t);
		}

		// How many siege engines may stand idle in a town of ours. One near
		// another civ's land can be taken on the first day of a war, with all of
		// them in it. So there it is no more than its soldiers can answer for: one
		// with a single guard, and so many more for each other soldier. (Against
		// rivals of our own kind we lost some eleven a game, nearly all with a town
		// that one to three soldiers held, 18 of them once; measured with
		// tools/ai-ladder.)
		private static int RoomForGuns(State s, Player us, Tile t) {
			if (!Empire.AmongPeople || !NearOthers(s, us).ContainsKey(t) && !Danger.ForGuns(us).Threatens(t)) {
				return int.MaxValue;
			}
			int soldiers = t.unitsOnTile.Count(u => u.owner == us && !u.IsLoaded() && u.CanDefendOnLand() && Health(u) >= ReadyHealth(us));
			return soldiers == 0 ? 0 : 1 + GunsASoldier * (soldiers - 1);
		}

		// What each soldier after the first can answer for.
		private const int GunsASoldier = 2;

		private static int GunsAt(Player us, Tile t) => t.unitsOnTile.Count(u => u.owner == us && IsGun(u) && !u.IsLoaded());

		// Where one in the open goes that has nothing to do: to the town it was
		// sent to, or else the nearest.
		private static City ParkOf(State s, Player us, MapUnit gun) =>
			s.parking.TryGetValue(gun, out City town) && town.owner == us && town.location?.cityAtTile == town ? town : NearestCity(us, gun.location);

		// How far they go for a better place, in movement.
		private const float FurthestPark = 15;

		// Takes those beyond that number to the nearest town that has room.
		private static async Task ParkGuns(State s, Player us) {
			if (!Empire.AmongPeople) {
				return;
			}
			HashSet<MapUnit> busy = s.stacks.SelectMany(k => k.units).Concat(s.convoys.SelectMany(c => c.units)).ToHashSet();
			foreach (MapUnit gun in s.parking.Keys.Where(u => !PlayerAI.IsStillOurs(u, us) || u.location?.cityAtTile?.owner == us || busy.Contains(u)).ToList()) {
				s.parking.Remove(gun);
			}
			Dictionary<Tile, int> coming = s.parking.Values.GroupBy(c => c.location).ToDictionary(g => g.Key, g => g.Count());
			foreach (IGrouping<Tile, MapUnit> on in us.units.Where(u => IsGun(u) && u.location?.cityAtTile?.owner == us && !u.IsLoaded() && u.movementPoints.canMove && !busy.Contains(u) && !IsRearming(s, u))
					.GroupBy(u => u.location).OrderBy(g => g.Key.Id.ToString()).ToList()) {
				int over = GunsAt(us, on.Key) - RoomForGuns(s, us, on.Key), gone = 0;
				if (over <= 0) {
					continue;
				}
				Reach reach = new(us, on.Key, true, FurthestPark);
				List<Tile> towns = us.cities.Select(c => c.location).Where(t => t != on.Key && !float.IsInfinity(reach.CostOf(t))).OrderBy(reach.CostOf).ThenBy(t => t.Id.ToString()).ToList();
				Tile last = null;
				foreach (MapUnit gun in on.OrderByDescending(u => u.unitType.bombard).ThenBy(u => u.id.ToString()).Take(over).ToList()) {
					if (towns.Find(t => RoomForGuns(s, us, t) - GunsAt(us, t) > coming.GetValueOrDefault(t)) is not Tile to) {
						break;
					}
					gun.Wake();
					await GoSafely(s, us, gun, to);
					if (PlayerAI.IsStillOurs(gun, us) && gun.location != to) {
						coming[to] = coming.GetValueOrDefault(to) + 1;
						s.parking[gun] = to.cityAtTile;
					}
					++gone;
					last = to;
				}
				if (gone > 0) {
					log.Debug("{Player} takes {Guns} siege engines out of {City}, too many for its garrison, to {To}", us, gone, on.Key.cityAtTile.name, last.cityAtTile?.name);
				}
			}
		}

		// The turns it takes siege engines to get to a place if they spend every
		// night where they are safe.
		private sealed class SafeWays {
			private readonly State s;
			private readonly Player us;
			private readonly UnitPrototype type;
			private readonly Dictionary<Tile, int> turns = new(ReferenceEqualityComparer.Instance);
			// Where the last day looked at may begin, and how many were.
			private List<Tile> ends;
			private int known_;

			public SafeWays(State s, Player us, Tile to, UnitPrototype type) {
				(this.s, this.us, this.type) = (s, us, type);
				turns[to] = 0;
				ends = [to];
			}

			// Looks as many turns far.
			public SafeWays Within(int most) {
				float moves = Math.Max(1, type.movement);
				for (; ends.Count > 0 && known_ < most; ++known_) {
					int turn = known_ + 1;
					// Backwards from where a day ends: the movement used up
					// before its last step, which takes whatever is left.
					Dictionary<Tile, float> used = new(ReferenceEqualityComparer.Instance);
					PriorityQueue<Tile, float> open = new();
					foreach (Tile t in ends) {
						used[t] = -1;
						open.Enqueue(t, -1);
					}
					List<Tile> next = new();
					while (open.TryDequeue(out Tile t, out float at)) {
						if (at > used[t]) {
							continue;
						}
						foreach ((TileDirection dir, Tile n) in t.neighbors) {
							// (No step takes less than nothing.)
							bool seen = used.TryGetValue(n, out float known);
							if (seen && known <= Math.Max(0, at) || !MayPass(us, n) || !type.CanMoveBetween(n, t)) {
								continue;
							}
							float then = at < 0 ? 0 : at + TilePath.GetMovementCost(us, n, dir.Reversed(), t, type);
							if (then > moves - .001f || seen && known <= then) {
								continue;
							}
							used[n] = then;
							open.Enqueue(n, then);
							if (turns.TryAdd(n, turn) && IsSafe(s, us, n)) {
								next.Add(n);
							}
						}
					}
					ends = next;
				}
				return this;
			}

			public static bool MayPass(Player us, Tile t) => t != Tile.NONE && t.IsLand() && (!t.HasCity() || t.cityAtTile.owner == us)
				&& (t.unitsOnTile.Count == 0 || t.unitsOnTile[0].owner == us || !AIFogOfWar.SeesUnitsOn(us, t));

			public int From(Tile t) => turns.GetValueOrDefault(t, int.MaxValue);
			public float TurnsOf(MapUnit u) => turns.TryGetValue(u.location, out int t) ? t : float.PositiveInfinity;
		}

		// The most turns siege engines travel.
		private const int LongestTrip = 40;

		private static SafeWays SafeWaysTo(State s, Player us, Tile to, UnitPrototype type) {
			if (s.safeTurn != Turn) {
				s.safeTurn = Turn;
				s.safeWays.Clear();
			}
			if (!s.safeWays.TryGetValue((to, type), out SafeWays ways)) {
				s.safeWays[(to, type)] = ways = new SafeWays(s, us, to, type);
			}
			return ways;
		}

		// The steps the siege engine takes today: to the place itself, or to
		// where it is safe tonight and soonest there; none if it had better stay,
		// null if there is no such place.
		private static List<Tile> LegOf(State s, Player us, MapUnit gun, Tile to) {
			SafeWays ways = SafeWaysTo(s, us, to, gun.unitType).Within(LongestTrip);
			Dictionary<Tile, (float used, Tile before)> found = ReachToday(us, gun);
			Tile best = null;
			int fewest = int.MaxValue;
			// (It doesn't wander for nothing.)
			foreach ((Tile t, (float used, Tile _)) in found) {
				int turns = ways.From(t);
				if (turns < int.MaxValue && (turns < fewest || turns == fewest && used < found[best].used) && (t == to || IsSafe(s, us, t))) {
					(best, fewest) = (t, turns);
				}
			}
			return best == null ? null : StepsTo(found, best);
		}

		// The tiles the unit can get to today without a fight, with the movement
		// each takes and the tile before it.
		private static Dictionary<Tile, (float used, Tile before)> ReachToday(Player us, MapUnit unit) {
			float moves = unit.movementPoints.remaining;
			Dictionary<Tile, (float used, Tile before)> found = new(ReferenceEqualityComparer.Instance) { [unit.location] = (0, null) };
			PriorityQueue<Tile, float> open = new();
			open.Enqueue(unit.location, 0);
			while (open.TryDequeue(out Tile t, out float at)) {
				if (at > found[t].used || at > moves - .001f) {
					continue;
				}
				foreach ((TileDirection dir, Tile n) in t.neighbors) {
					// (No step takes less than nothing. By rail a whole country is
					// within reach.)
					bool seen = found.TryGetValue(n, out var known);
					if (seen && known.used <= at || !SafeWays.MayPass(us, n) || !unit.unitType.CanMoveBetween(t, n)) {
						continue;
					}
					float then = at + TilePath.GetMovementCost(us, t, dir, n, unit.unitType);
					if (!seen || then < known.used) {
						found[n] = (then, t);
						open.Enqueue(n, then);
					}
				}
			}
			return found;
		}

		private static List<Tile> StepsTo(Dictionary<Tile, (float used, Tile before)> found, Tile to) {
			List<Tile> steps = new();
			for (Tile t = to; found[t].before != null; t = found[t].before) {
				steps.Add(t);
			}
			steps.Reverse();
			return steps;
		}

		// Walks the steps, as far as it gets. Returns whether it got to the end.
		private static async Task<bool> Walk(Player us, MapUnit unit, List<Tile> steps) {
			foreach (Tile next in steps) {
				Tile before = unit.location;
				if (!unit.movementPoints.canMove || HasEnemy(us, next) || !unit.CanEnter(next) || !await unit.Move(before.DirectionTo(next)) || unit.location == before) {
					return false;
				}
			}
			return true;
		}

		// Goes there by the shortest way, if it gets there today.
		private static async Task<bool> GoToday(Player us, MapUnit unit, Tile to) {
			Dictionary<Tile, (float used, Tile before)> found = ReachToday(us, unit);
			if (!found.ContainsKey(to)) {
				return false;
			}
			unit.Wake();
			return await Walk(us, unit, StepsTo(found, to)) && PlayerAI.IsStillOurs(unit, us) && unit.location == to;
		}

		// Takes the siege engine on towards the place, from one safe night to
		// the next. Returns what kept it where it is.
		private static async Task<string> GoSafely(State s, Player us, MapUnit gun, Tile to) {
			// (Again if someone we hadn't seen turns up on the way.)
			for (int tries = 0; tries < 3 && PlayerAI.IsStillOurs(gun, us) && gun.movementPoints.canMove && gun.location != to; ++tries) {
				List<Tile> steps = LegOf(s, us, gun, to);
				if (steps == null) {
					// Out in the open with nowhere safe to get to today: together
					// with those who stand by it (see Accompany), or else nearer
					// to a town, at least, for someone to come and cover it.
					if (HasGuard(us, gun.location) || NearestCity(us, gun.location) is not City home || home.location == gun.location || WayFor(us, gun, home.location) is not TilePath path) {
						return "no cover";
					}
					steps = path.path.ToList();
				}
				if (steps.Count == 0) {
					return "no cover";
				}
				await Walk(us, gun, steps);
			}
			return "held";
		}

		// Whether the soldier is one of those that keep siege engines in the open
		// from being taken: the best stay until the engines leave, the more of
		// them the more there are who could come and the more there is to take.
		// (A single one with a hit point left once stood by fourteen.)
		private static bool StaysWithGuns(State s, Player us, MapUnit u) {
			Tile t = u.location;
			if (IsGun(u) || t.cityAtTile != null || !u.CanDefendOnLand() || t.unitsOnTile.Count(g => g.owner == us && IsPrize(g)) is not (> 0 and int guns) || IsSafe(s, us, t)) {
				return false;
			}
			int attackers = Danger.ForGuns(us).Attackers(t), needed = Math.Min(attackers <= 1 ? 1 : attackers <= 4 ? 2 : 3, 1 + guns / 3);
			(float, string) Rank(MapUnit o) => (o.unitType.defense * Health(o), o.id.ToString());
			return t.unitsOnTile.Count(o => o != u && o.owner == us && !o.IsLoaded() && o.CanDefendOnLand() && Rank(o).CompareTo(Rank(u)) > 0) < needed;
		}

		// Where siege engines have no safe way on, they go together with
		// defenders from the same place, as far as the slowest gets: out of a
		// town with good ones, in the open with whoever is by them.
		private static async Task Accompany(State s, Player us, Tile from, Tile to) {
			bool open = from.cityAtTile == null;
			List<MapUnit> escorts = s.pool.Where(u => PlayerAI.IsStillOurs(u, us) && u.location == from && (open ? !IsGun(u) && u.CanDefendOnLand() : IsEscort(u) && u.unitType.defense >= LeastEscort(us) && Health(u) >= ReadyHealth(us)) && u.movementPoints.canMove && !s.watch.Contains(u))
				.OrderByDescending(u => u.unitType.defense * Health(u)).ThenBy(u => u.id.ToString()).ToList();
			List<MapUnit> guns = s.pool.Where(u => PlayerAI.IsStillOurs(u, us) && u.location == from && IsGun(u) && u.movementPoints.canMove).OrderByDescending(u => u.unitType.bombard).ThenBy(u => u.id.ToString()).Take(GunsACover * escorts.Count).ToList();
			if (guns.Count == 0) {
				if (!open && s.pool.Count(u => u.location == from && IsGun(u)) > 1) {
					s.stuck.Add(from);
				}
				return;
			}
			if (WayFor(us, guns[0], to) is not TilePath path) {
				return;
			}
			List<MapUnit> group = escorts.Take(open ? MostCovers : 1 + (guns.Count - 1) / GunsACover).Concat(guns).ToList();
			while (path.PathLength() > 0 && group.TrueForAll(u => u.movementPoints.canMove)) {
				Tile next = path.PeekNext();
				if (HasEnemy(us, next) || !group.TrueForAll(u => u.CanEnter(next))) {
					break;
				}
				path.Next();
				foreach (MapUnit u in group) {
					await u.Move(u.location.DirectionTo(next));
				}
				group.RemoveAll(u => !PlayerAI.IsStillOurs(u, us));
				if (group.Count == 0 || group.Exists(u => u.location != next)) {
					break;
				}
			}
			if (group.Count > 0 && group[0].location != from) {
				log.Debug("{Player} takes {Guns} siege engines from {From} towards {To} with {Escorts} defenders", us, guns.Count, from.cityAtTile?.name ?? from.ToString(), to.cityAtTile?.name, group.Count - guns.Count);
			}
		}

		// Whether siege engines can stay there tonight, so many more than there
		// are: a defender goes there first if one is near.
		private static async Task<bool> SafeForGuns(State s, Player us, MapUnit gun, Tile t) {
			if (IsSafe(s, us, t)) {
				return true;
			}
			int more = gun.location == t ? 0 : 1;
			return IsCovered(us, t, more) || await SendCover(s, us, t) && IsCovered(us, t, more);
		}

		private static bool IsCovered(Player us, Tile t, int more) {
			int guns = t.unitsOnTile.Count(u => u.owner == us && IsGun(u)) + more;
			return guns <= GunsACover * t.unitsOnTile.Count(u => u.owner == us && IsEscort(u) && u.unitType.defense >= LeastEscort(us));
		}

		////////////////////////////////////////////////////////////////////
		// Those in the open tonight

		// The chance that someone who could come does, to a civ at war with us
		// and to one at peace, and the same where nobody is in sight but others'
		// land is near.
		private const float ComesInWar = .7f, ComesInPeace = .15f, UnseenInWar = .35f, UnseenInPeace = .07f;
		// The most soldiers sent to stand by one tile's siege engines.
		private const int MostCovers = 3;

		// How many could come to the tile tonight, how strong they are, and how
		// likely it is that they do; without so many of those at war with us.
		private static (int count, float strength, float comes) Comers(State s, Player us, Tile t, Danger war, Danger any, int gone = 0) {
			if (war.Attackers(t) > gone) {
				return (war.Attackers(t) - gone, war.Strength(t), ComesInWar);
			}
			bool near = NearOthers(s, us).TryGetValue(t, out bool foe);
			return near && foe ? (1, Empire.Of(us).EnemyAttack, UnseenInWar) : any.Threatens(t) ? (any.Attackers(t), any.Strength(t), ComesInPeace) : near ? (1, Empire.Of(us).EnemyAttack, UnseenInPeace) : (0, 0, 0);
		}

		// The chance that all who could defend the tile fall before the enemies
		// that can get there are used up, if half of them come.
		private static float FallsTonight(int attackers, float strength, Tile t, IEnumerable<MapUnit> defenders) {
			float place = Fortified + (t.cityAtTile is City city ? (float)PreyWar.DefenceFactor(city) : 1 + (float)t.overlayTerrainType.defenseBonus.amount);
			return FallTonight(attackers, strength, defenders.Select(d => ((float)d.CombatBaseStrength(CombatRole.Defense) * place, Math.Max(1, d.CompositeHitPoints()))));
		}

		private static float FallTonight(int attackers, float strength, IEnumerable<(float defence, int hp)> defenders) {
			float come = (1 + attackers) / 2f, needed = 0;
			foreach ((float defence, int hp) in defenders) {
				float holds = 1 - Empire.ChanceToWin(strength, 3, defence, hp);
				needed += 1 + holds / Math.Max(.1f, 1 - holds);
			}
			return needed == 0 ? 1 : Math.Min(1, .5f * come / needed);
		}

		// Those of ours that would be taken along. (A scout can't defend itself
		// either, but he goes alone. Called back to the capital every morning, he
		// spent the first five turns of every game there, while others opened the
		// huts around; seen with tools/ai-ladder.)
		private static bool IsPrize(MapUnit u) => u.IsLandUnit() && !u.IsLoaded() && !u.IsArmy() && !u.CanDefendOnLand() && !u.unitType.isWorker && !u.unitType.isSettler
			&& !u.unitType.flags.Contains(SaveUnitPrototype.Flag.AIExplore);

		// Brings the siege engines (and leaders) that stand in the open in, or
		// else sends soldiers to stand by them tonight, if that is worth the
		// risk to them; also to those in a town that may fall.
		private static async Task CoverGuns(State s, Player us) {
			foreach (MapUnit u in us.units.Where(u => IsPrize(u) && u.location?.cityAtTile == null && u.movementPoints.canMove).ToList()) {
				// (Those with a stack in the field stay with it.)
				if (s.stacks.Exists(k => k.phase != Phase.Muster && k.at == u.location && k.units.Contains(u)) || ParkOf(s, us, u) is not City home) {
					continue;
				}
				if (!IsSafe(s, us, u.location) || u.currentAI is not WarCampaign.MemberAI) {
					Tile from = u.location;
					u.Wake();
					await GoSafely(s, us, u, home.location);
					if (PlayerAI.IsStillOurs(u, us) && u.location == from && s.pool.Contains(u)) {
						await Accompany(s, us, from, home.location);
					}
				}
			}
			Danger war = Danger.Renew(us), any = Danger.OfStrangers(us);
			await LeaveTowns(s, us, war);
			foreach (IGrouping<Tile, MapUnit> on in us.units.Where(u => IsPrize(u) && u.location != null && u.location != Tile.NONE && (u.location.cityAtTile == null || u.location.cityAtTile.owner == us && war.Threatens(u.location))).GroupBy(u => u.location)
					.OrderByDescending(g => g.Sum(u => u.unitType.shieldCost)).ThenBy(g => g.Key.Id.ToString()).ToList()) {
				await EngineStorage.YieldIfFrameBudgetSpent();
				// (Lost to us, and won by them.)
				await StandBy(s, us, on.Key, $"{on.Count()} siege engines", 2 * on.Sum(u => Math.Max(20, us.ShieldCost(u.unitType))), war, any, u => MayCover(s, us, u));
			}
		}

		// What a worker that is taken is worth, in shields, with the citizen it
		// came from.
		private const int WorkerCost = 25;

		// The same for the workers that spend the night in the open near the
		// front, once all have moved, with defenders who have nothing else to do.
		// (Of some 30 workers taken from us in 80 turns two thirds had no one by
		// them, measured with tools/ai-ladder.)
		public static async Task CoverWorkers(Player us) {
			if (!On(us) || !IsInAnyWar(us, EngineStorage.gameData.players)) {
				return;
			}
			State s = states.GetOrCreateValue(us);
			Danger war = Danger.Renew(us), any = Danger.OfStrangers(us);
			foreach (IGrouping<Tile, MapUnit> on in us.units.Where(u => u.unitType.isWorker && u.location != null && u.location != Tile.NONE && u.location.cityAtTile == null && !u.IsLoaded()).GroupBy(u => u.location)
					.Where(g => war.Threatens(g.Key) || NearOthers(s, us).GetValueOrDefault(g.Key)).OrderByDescending(g => g.Count()).ThenBy(g => g.Key.Id.ToString()).ToList()) {
				await EngineStorage.YieldIfFrameBudgetSpent();
				await StandBy(s, us, on.Key, $"{on.Count()} workers", 2 * WorkerCost * on.Count(), war, any,
					u => IsEscort(u) && Health(u) >= ReadyHealth(us) && MayCover(s, us, u) && !(u.location.cityAtTile == null && u.location.unitsOnTile.Exists(w => w.owner == us && w.unitType.isWorker)));
			}
		}

		// Sends soldiers to stand by those on the tile tonight, as long as that
		// saves more than it puts at risk.
		private static async Task StandBy(State s, Player us, Tile t, string whom, float prize, Danger war, Danger any, Func<MapUnit, bool> may) {
			(int count, float strength, float comes) = Comers(s, us, t, war, any);
			if (count == 0) {
				return;
			}
			Reach reach = null;
			HashSet<MapUnit> away = new();
			for (int sent = 0; sent < MostCovers;) {
				List<MapUnit> there = t.unitsOnTile.Where(u => u.owner == us && !u.IsLoaded() && u.CanDefendOnLand()).ToList();
				float before = FallsTonight(count, strength, t, there), bestGain = 0;
				if (before < .1f) {
					return;
				}
				reach ??= new Reach(us, t, most: 3);
				MapUnit best = null;
				foreach (MapUnit u in us.units) {
					if (!u.movementPoints.canMove || u.location == t || u.location == null || away.Contains(u) || reach.CostOf(u) > u.movementPoints.remaining || !may(u)) {
						continue;
					}
					float after = FallsTonight(count, strength, t, there.Append(u));
					float gain = comes * (prize * (before - after) - us.ShieldCost(u.unitType) * after);
					if (gain > bestGain) {
						(best, bestGain) = (u, gain);
					}
				}
				if (best == null) {
					if (there.Count == 0) {
						log.Debug("{Player} leaves {Whom} bare at {Tile}: no one near", us, whom, t);
					}
					return;
				}
				string from = best.location.cityAtTile?.name ?? best.location.ToString();
				if (await GoToday(us, best, t)) {
					++sent;
					best.Fortify();
					log.Debug("{Player} sends {Unit} from {From} to {Whom} at {Tile}, {Danger} who may come", us, best.unitType.name, from, whom, t, count);
				} else {
					away.Add(best);
				}
			}
		}

		// The chance that a worker is taken where it is if so many could come.
		private const float FirstComes = .4f, EachMoreComes = .1f, SurelyTaken = .95f;

		private static float TakenTonight(Player us, Danger danger, Tile t) {
			if (!danger.Threatens(t)) {
				return 0;
			}
			List<MapUnit> guards = t.unitsOnTile.Where(u => u.owner == us && !u.IsLoaded() && u.CanDefendOnLand()).ToList();
			float comes = Math.Min(SurelyTaken, FirstComes + EachMoreComes * danger.Attackers(t));
			return comes * (guards.Count == 0 ? 1 : FallsTonight(danger.Attackers(t), danger.Strength(t), t, guards));
		}

		// Where a worker or a settler whom someone could catch goes for the night,
		// of the places it can get to today, the nearest or the one nearest to
		// where it is bound; null if none is clearly better.
		internal static TilePath ShelterFor(Player us, MapUnit worker, Tile bound = null) {
			Danger danger = Danger.ForWorkers(us);
			float here = TakenTonight(us, danger, worker.location);
			if (here < .15f) {
				return null;
			}
			Dictionary<Tile, (float used, Tile before)> found = ReachToday(us, worker);
			(Tile best, float least, float used) = (null, here - .1f, 0);
			foreach ((Tile t, (float cost, Tile _)) in found) {
				if (t == worker.location || t.OwningPlayer() is Player lord && lord != us && !t.HasCity()) {
					continue;
				}
				float risk = TakenTonight(us, danger, t), way = cost + (bound == null ? 0 : t.DistanceTo(bound));
				if (risk < least - .02f || risk < least + .02f && best != null && way < used) {
					(best, least, used) = (t, risk, way);
				}
			}
			return best == null ? null : new TilePath(best, new Queue<Tile>(StepsTo(found, best)));
		}

		// Siege engines get out of a town that may well fall tonight, if there is
		// a safer one they can get to.
		private static async Task LeaveTowns(State s, Player us, Danger danger) {
			foreach (IGrouping<Tile, MapUnit> on in us.units.Where(u => IsPrize(u) && u.location?.cityAtTile?.owner == us && u.movementPoints.canMove && danger.Threatens(u.location) && !s.stacks.Exists(k => k.phase != Phase.Muster && k.units.Contains(u)))
					.GroupBy(u => u.location).ToList()) {
				float falls = TownFalls(us, on.Key);
				if (falls < RiskyTown) {
					continue;
				}
				int gone = 0;
				Tile last = null;
				foreach (MapUnit u in on.ToList()) {
					Dictionary<Tile, (float used, Tile before)> found = ReachToday(us, u);
					Tile best = found.Where(x => x.Key != on.Key && x.Key.cityAtTile?.owner == us && HasGuard(us, x.Key)).Select(x => (tile: x.Key, falls: danger.Threatens(x.Key) ? TownFalls(us, x.Key) : 0, x.Value.used))
						.Where(x => x.falls < falls - .2f).OrderBy(x => x.falls).ThenBy(x => x.used).ThenBy(x => x.tile.Id.ToString()).FirstOrDefault().tile;
					if (best == null) {
						continue;
					}
					u.Wake();
					await Walk(us, u, StepsTo(found, best));
					++gone;
					last = u.location;
				}
				if (gone > 0) {
					log.Debug("{Player} takes {Guns} siege engines out of {City}, which may well fall ({Falls:0.00}), to {To}", us, gone, on.Key.cityAtTile.name, falls, last.cityAtTile?.name ?? last.ToString());
				}
			}
		}

		// Whether the soldier can leave where it is to stand by siege engines for
		// a night: one of the army's with nothing to do, or a guard whose city
		// has another, or no need of any.
		private static bool MayCover(State s, Player us, MapUnit u) {
			if (!u.IsLandUnit() || u.IsLoaded() || u.IsArmy() || u.IsLeader() || !u.CanDefendOnLand() || u.unitType.defense < 2 || u.unitType.isWorker || u.unitType.isSettler || s.watch.Contains(u) || s.called.Contains(u)
					|| u.currentAI is EscortAI { data.unitToEscort: not null } or FerryAI || !PlayerAI.IsStillOurs(u, us) || s.convoys.Exists(c => c.units.Contains(u))
					|| s.stacks.Exists(k => k.phase != Phase.Muster && k.units.Contains(u))) {
				return false;
			}
			if (u.location.cityAtTile?.owner != us) {
				return !u.location.unitsOnTile.Exists(g => g.owner == us && IsPrize(g));
			}
			int others = u.location.unitsOnTile.Count(o => o != u && o.owner == us && !o.IsLoaded() && o.CanDefendOnLand());
			return others >= 2 || others == 1 && !Danger.ForGuns(us).Threatens(u.location);
		}

		// Sends the best defender the army has to spare that gets there today.
		private static async Task<bool> SendCover(State s, Player us, Tile t) {
			if (s.bare.TryGetValue(t, out int turn) && turn == Turn) {
				return false;
			}
			Reach reach = new(us, t, most: 1);
			foreach (MapUnit escort in s.pool.Where(u => PlayerAI.IsStillOurs(u, us) && IsEscort(u) && u.unitType.defense >= LeastEscort(us) && u.movementPoints.canMove && u.location != t
					&& reach.CostOf(u) <= u.movementPoints.remaining && MayCover(s, us, u))
				.OrderByDescending(u => u.unitType.defense * Health(u)).ThenBy(u => u.id.ToString()).ToList()) {
				if (await GoToday(us, escort, t)) {
					return true;
				}
			}
			s.bare[t] = Turn;
			return false;
		}
	}
}
