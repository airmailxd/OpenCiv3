using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using C7Engine.AI.UnitAI;
using C7GameData;
using C7GameData.AIData;
using static C7GameData.PlayerRelationship;

namespace C7Engine.AI.Advanced {
	// Strikes out of our own cities: soldiers with two moves or more ride to a
	// city of the enemy's and storm it the same turn, with no gathering before
	// and no night in the open. Railroads cost no movement in our land, so late
	// in the game soldiers from the whole country can fall on the same city.
	//
	// (Stacks that gathered first and then marched kept most of the army
	// waiting: with 140 soldiers it made about one attack on a city a turn, and
	// nearly half of the shields' worth of units we lost were caught in the
	// open; measured with tools/ai-ladder.)
	//
	// UNVERIFIED: the numbers here are the AI's judgement, tuned in games,
	// not Civ3's rules.
	internal static partial class Conquest {
		public const string StrikesKnob = "Strikes";
		public const string StrikeOddsKnob = "StrikeOdds";
		public const string HuntKnob = "Hunt";
		public const string AfootKnob = "HuntAfoot";
		public const string BatteryKnob = "Battery";
		public const string BaitKnob = "BaitCare";

		// The movement it takes from the tiles around to one next to the city,
		// or within the range of siege engines, and the next step there.
		private sealed class StrikeWays {
			private readonly Dictionary<Tile, (float cost, Tile next)> found = new(ReferenceEqualityComparer.Instance);

			public StrikeWays(Player us, Tile city, Player enemy, float most, int range = 1) {
				bool guns = range > 1;
				UnitPrototype type = Ways.TypeFor(guns ? Gait.Wheels : Gait.Fast);
				PriorityQueue<Tile, float> open = new();
				foreach (Tile t in guns ? city.GetTilesWithinRankDistance(range).Where(t => t.DistanceTo(city) <= range) : city.neighbors.Values) {
					if (CanStop(us, t) && (guns || type.CanMoveBetween(t, city))) {
						// Not across a river if there is a choice, and rather on
						// ground that is easy to hold.
						float start = .01f * Math.Max(0, 1 - (float)t.overlayTerrainType.defenseBonus.amount);
						start += guns ? Exposure(us, t) : CombatAI.CrossesRiver(t, city) ? .02f : 0;
						found[t] = (start, null);
						open.Enqueue(t, start);
					}
				}
				while (open.TryDequeue(out Tile t, out float at)) {
					if (at > found[t].cost) {
						continue;
					}
					foreach ((TileDirection dir, Tile n) in t.neighbors) {
						if (!CanStop(us, n) || !type.CanMoveBetween(n, t)) {
							continue;
						}
						float then = at + Cost(us, enemy, n, dir.Reversed(), t, type);
						if (then < most && (!found.TryGetValue(n, out var known) || then < known.cost - .0001f)) {
							found[n] = (then, t);
							open.Enqueue(n, then);
						}
					}
				}
			}

			// Siege engines that have fired stay where they are overnight: best
			// in a city of ours, or else by a defender, or in our own land.
			private static float Exposure(Player us, Tile t) => t.HasCity() ? -.01f : t.unitsOnTile.Exists(u => u.owner == us && IsEscort(u)) ? .01f
				: t.OwningPlayer() == us ? .03f : t.OwningPlayer() == null ? .05f : .08f;

			// The cost of the step in war: a right of passage, with the use of
			// their roads, ends as we declare it.
			private static float Cost(Player us, Player enemy, Tile from, TileDirection dir, Tile to, UnitPrototype type) {
				float cost = TilePath.GetMovementCost(us, from, dir, to, type);
				return from.OwningPlayer() == enemy || to.OwningPlayer() == enemy ? Math.Max(cost, type.IgnoresMovementCostOf(to) ? 1 : to.MovementCost()) : cost;
			}

			private static bool CanStop(Player us, Tile t) => t != Tile.NONE && t.IsLand() && (!t.HasCity() || t.cityAtTile.owner == us)
				&& (t.unitsOnTile.Count == 0 || t.unitsOnTile[0].owner == us || !AIFogOfWar.SeesUnitsOn(us, t));

			// Whether the unit gets there with something left to attack with,
			// and so much more.
			public bool Reaches(MapUnit u, float spare = 0) => found.TryGetValue(u.location, out var way) && way.cost < u.movementPoints.remaining - spare - .001f;

			public float CostFrom(Tile from) => found.TryGetValue(from, out var way) ? way.cost : float.PositiveInfinity;

			public Tile Next(Tile from) => found.TryGetValue(from, out var way) ? way.next : null;

			// Where the way ends.
			public Tile End(Tile from) {
				Tile at = from;
				while (Next(at) is Tile next) {
					at = next;
				}
				return at;
			}
		}

		// A city to strike: the ways there for the soldiers and for siege engines
		// (none if there are no such), whom we'd meet, the odds it takes, what the
		// city is worth and how far the soldiers can go.
		private sealed record Strike(City city, StrikeWays ways, StrikeWays gunWays, List<Defender> garrison, float need, float worth, float reach);

		private static Strike StrikeOn(State s, Player us, City c, List<MapUnit> free, List<MapUnit> guns) {
			float most = free.Max(u => u.movementPoints.remaining);
			return new(c, new StrikeWays(us, c.location, c.owner, most), guns.Count == 0 ? null : new StrikeWays(us, c.location, c.owner, guns.Max(u => u.movementPoints.remaining), guns.Min(u => u.unitType.bombardRange)),
				GarrisonOf(s, us, c), (float)AdvancedTuning.Get(us, StrikeOddsKnob), (3 + c.residents.Count + (c.IsCapital() ? 2 : 0)) * HomeWeight(us, c), most);
		}

		// Those there are soldiers enough for, first those that bring the most for
		// the soldiers they take.
		private static List<Strike> InOrder(List<MapUnit> free, List<MapUnit> guns, IEnumerable<Strike> strikes) => strikes.Select(k => (k, force: ForceToStrike(free, Shelled(k, BatteryFor(guns, k))))).Where(x => x.force != null)
			.OrderByDescending(x => x.k.worth / (100 + x.force.Sum(u => u.unitType.shieldCost))).ThenBy(x => x.k.city.id.ToString()).Select(x => x.k).ToList();

		// The rounds of strikes in a turn: each city taken opens the way to more.
		private const int StrikeRounds = 4;
		// The cities that must be ours to take at once for a strike to begin a
		// war.
		private const int FirstStrikes = 2;

		private static async Task StrikeOut(State s, Player us) {
			if (AdvancedTuning.Get(us, StrikesKnob) < .5) {
				return;
			}
			for (int round = 0; round < StrikeRounds; ++round) {
				List<MapUnit> free = Strikers(s, us), guns = Gunners(s, us);
				if (free.Count < 2 && !(WithArmies(us) && free.Exists(u => u.IsArmy()))) {
					return;
				}
				HashSet<int> lands = free.Select(u => u.location.continent).ToHashSet();
				List<Strike> strikes = InOrder(free, guns, Targets(s, us).Where(c => lands.Contains(c.location.continent)
					&& (AtWar(us, c.owner) || WarCampaign.CanDeclareWarOn(us, c.owner) && !Outmatched(us, c.owner))).Select(c => StrikeOn(s, us, c, free, guns)));
				HashSet<Player> begun = Openings(us, free, guns, strikes);
				int taken = 0;
				foreach (Strike k in strikes) {
					await EngineStorage.YieldIfFrameBudgetSpent();
					if (k.city.location?.cityAtTile != k.city || k.city.owner == us) {
						continue;
					}
					free = Strikers(s, us);
					List<MapUnit> battery = BatteryFor(Gunners(s, us), k);
					if (ForceToStrike(free, Shelled(k, battery)) is not List<MapUnit> force || (!AtWar(us, k.city.owner) && !(begun.Contains(k.city.owner) && Declare(s, us, k.city, force.Count)))) {
						continue;
					}
					if (battery.Count > 0) {
						// Now we see who is there, and what is left of them.
						int fired = await Shell(s, us, k, battery);
						Strike left = k with { garrison = DefendersIn(us, k.city) };
						force = ForceToStrike(free, left);
						log.Debug("{Player} shells {City} with {Fired} of {Guns} siege engines: {Before}, then {After}{Off}", us, k.city.name, fired, battery.Count,
							string.Join(" ", k.garrison.Select(d => $"{d.strength:0.0}x{d.hp}")), string.Join(" ", left.garrison.Select(d => $"{d.strength:0.0}x{d.hp}")), force == null ? ", too many still" : "");
						if (force == null) {
							continue;
						}
					}
					taken += await Storm(s, us, k, force, free) ? 1 : 0;
				}
				if (taken == 0) {
					return;
				}
				AIFogOfWar.Refresh(us);
				Look(s, us, EngineStorage.gameData);
			}
		}

		// The civs at peace with us that we can take enough cities from at once
		// to begin a war with.
		private static HashSet<Player> Openings(Player us, List<MapUnit> free, List<MapUnit> guns, List<Strike> strikes) {
			HashSet<Player> begun = new();
			foreach (IGrouping<Player, Strike> of in strikes.Where(k => !AtWar(us, k.city.owner)).GroupBy(k => k.city.owner)) {
				if (Together(free, guns, of) >= Math.Min(FirstStrikes, of.Key.cities.Count)) {
					begun.Add(of.Key);
				}
			}
			return begun;
		}

		// How many of the strikes there are soldiers for on the same day.
		private static int Together(List<MapUnit> free, List<MapUnit> guns, IEnumerable<Strike> strikes) {
			List<MapUnit> left = free.ToList(), silent = guns.ToList();
			int cities = 0;
			foreach (Strike k in strikes) {
				List<MapUnit> battery = BatteryFor(silent, k);
				if (ForceToStrike(left, Shelled(k, battery)) is List<MapUnit> force) {
					++cities;
					left.RemoveAll(force.Contains);
					silent.RemoveAll(battery.Contains);
				}
			}
			return cities;
		}

		// The fast soldiers with nothing better to do: those with no target yet,
		// and those still gathering for one.
		// (With nobody to fight, the army isn't in the pool.)
		private static List<MapUnit> Strikers(State s, Player us, bool afoot = false) => (s.pool.Count == 0 && s.stacks.Count == 0 ? us.units.Where(u => u.location?.cityAtTile?.owner == us && !Garrisons.HasPost(u))
				: s.pool.Concat(s.stacks.Where(k => k.phase == Phase.Muster).SelectMany(k => k.units)))
			.Where(u => PlayerAI.IsStillOurs(u, us) && IsFighter(u) && !u.IsLoaded() && (afoot || u.MaxMovementPoints() > 1) && u.movementPoints.canMove && u.CanAttackAgainThisTurn() && !tried.Contains(u)
				&& Health(u) >= ReadyHealth(us) && !IsFilling(s, u) && !IsRearming(s, u)).ToList();

		// The siege engines that fire over two tiles and haven't fired yet, with
		// nothing better to do: they too come by rail and fire the same day, from
		// our own land if the city is near enough. (Two enemy cities a turn were,
		// around turn 300; seen with tools/ai-ladder.)
		private static List<MapUnit> Gunners(State s, Player us) => AdvancedTuning.Get(us, BatteryKnob) < .5 ? []
			: (s.pool.Count == 0 && s.stacks.Count == 0 ? us.units.Where(u => u.location?.cityAtTile?.owner == us) : s.pool.Concat(s.stacks.Where(k => k.phase == Phase.Muster).SelectMany(k => k.units)))
				.Where(u => PlayerAI.IsStillOurs(u, us) && IsGun(u) && u.unitType.bombardRange > 1 && !u.IsLoaded() && u.movementPoints.canMove && u.CanAttackAgainThisTurn()).ToList();

		// Those that get there, as many as it likely takes to bring each defender
		// down to its last hit point.
		private static List<MapUnit> BatteryFor(List<MapUnit> guns, Strike k) {
			List<MapUnit> battery = new();
			if (k.gunWays == null || k.garrison.Count == 0) {
				return battery;
			}
			int walls = WallsBefore(k.city);
			if (walls < 0) {
				return battery;
			}
			float defence = k.garrison.Average(d => d.strength), hits = 0, needed = BatteryMargin * k.garrison.Sum(d => d.hp - 1);
			foreach (MapUnit g in guns.Where(g => k.gunWays.Reaches(g)).OrderByDescending(g => g.unitType.bombard * g.unitType.rateOfFire).ThenBy(g => g.id.ToString())) {
				if (hits >= needed) {
					break;
				}
				battery.Add(g);
				if (walls-- <= 0) {
					hits += GunHits(g.unitType, defence);
				}
			}
			return battery;
		}

		private const float BatteryMargin = 1.2f;

		// How many siege engines it takes to break the walls of a town before the
		// others hit its garrison; -1 if they can't be broken (see
		// MapUnit.BombardCityInOrder).
		private static int WallsBefore(City city) => city.residents.Count > EngineStorage.gameData.rules.MaximumLevel1CitySize || !city.EffectiveBuildings().Any(b => b.building.providesWalls) ? 0
			: city.EffectiveBuildings().Any(b => b.building.providesWalls && city.IsProvidedByWonders(b.building)) ? -1 : 2;

		// The strike as it stands after the battery has fired.
		private static Strike Shelled(Strike k, List<MapUnit> battery) => battery.Count == 0 ? k : k with { garrison = Softened(k.garrison, battery.Skip(WallsBefore(k.city)), 1) };

		// The battery goes there and fires, as long as there is someone with more
		// than one hit point left to hit. Returns how many fired.
		private static async Task<int> Shell(State s, Player us, Strike k, List<MapUnit> battery) {
			int fired = 0;
			Tile city = k.city.location;
			foreach (MapUnit g in battery) {
				if (!MapUnit.IsMapUnitValid(city.FindTopDefenderForBombard(g))) {
					break;
				}
				if (!await SafeForGuns(s, us, g, k.gunWays.End(g.location)) || !await Ride(us, g, k.gunWays) || !g.CanBombardTile(city)) {
					continue;
				}
				if (s.stacks.Find(o => o.units.Contains(g)) is Stack before) {
					before.units.Remove(g);
					s.pool.Add(g);
				}
				++fired;
				await g.Bombard(city);
			}
			AIFogOfWar.Refresh(us);
			return fired;
		}

		// How many times over the units can expect to clear the garrison if each
		// attacks once: whatever is left over when it beats a defender is lost.
		private static float OddsToday(IEnumerable<MapUnit> units, List<Defender> garrison) {
			if (garrison.Count == 0) {
				return 10;
			}
			float defence = garrison.Average(d => d.strength), hits = 0;
			int each = Math.Max(1, (int)Math.Round(garrison.Average(d => d.hp)));
			foreach (MapUnit u in units) {
				if (u.IsArmy() && WithArmies(u.owner)) {
					hits += HitsToday(u.owner, u, defence, each);
					continue;
				}
				float attack = (float)u.CombatBaseStrength(CombatRole.Attack);
				for (int hit = 1; hit <= each; ++hit) {
					hits += Empire.ChanceToWin(attack, Math.Max(1, u.CompositeHitPoints()), defence, hit);
				}
			}
			return hits / Math.Max(1, garrison.Sum(d => d.hp));
		}

		// The strongest that get there, up to as many as should do; or null.
		private static List<MapUnit> ForceToStrike(List<MapUnit> free, Strike k) {
			List<MapUnit> force = new();
			foreach (MapUnit u in free.Where(u => k.ways.Reaches(u)).OrderByDescending(u => (float)u.CombatBaseStrength(CombatRole.Attack) * u.CompositeHitPoints()).ThenBy(u => u.id.ToString())) {
				force.Add(u);
				if ((force.Count > 1 || u.IsArmy() && WithArmies(u.owner)) && OddsToday(force, k.garrison) >= k.need) {
					return force;
				}
			}
			return null;
		}

		// Those sent ride up and attack one by one. Returns whether the city was
		// taken.
		private static async Task<bool> Storm(State s, Player us, Strike k, List<MapUnit> force, List<MapUnit> free) {
			Tile city = k.city.location;
			Player enemy = k.city.owner;
			int size = k.city.residents.Count, attacks = 0, detours = 0;
			StrikeWays ways = k.ways;
			List<MapUnit> sent = new(), waiting = force.ToList(), more = free.Where(u => !force.Contains(u) && ways.Reaches(u)).ToList();
			// (Those of our own kind come along, though stronger ones would do.)
			waiting.AddRange(more.Where(IsHerald).Take(HeraldsAlong));
			more.RemoveAll(waiting.Contains);
			HashSet<MapUnit> heldBack = new();
			log.Debug("{Player} strikes {City} with {Count} of {Free}: {Units}, garrison {Garrison}", us, k.city.name, force.Count, free.Count, Roster(force), string.Join(" ", k.garrison.Select(d => $"{d.strength:0.0}x{d.hp}")));
			while (waiting.Count > 0 && k.city.owner != us && (attacks == 0 || HasEnemy(us, city))) {
				MapUnit u = NextUp(us, waiting, city);
				waiting.Remove(u);
				if (u.IsArmy() && WithArmies(us) && sent.Count > 0 && !Dares(us, u, city, Chance(u, city))) {
					// It waits until the others have hurt them.
					if (waiting.Count > 0 && heldBack.Add(u)) {
						waiting.Add(u);
					}
					continue;
				}
				if (!await Ride(us, u, ways)) {
					// Someone we hadn't seen stands in the way: round them.
					if (detours++ < MostDetours) {
						AIFogOfWar.Refresh(us);
						ways = new StrikeWays(us, city, enemy, k.reach);
						waiting = waiting.Prepend(u).Where(o => PlayerAI.IsStillOurs(o, us) && ways.Reaches(o)).ToList();
						more = more.Where(o => ways.Reaches(o)).ToList();
					}
					continue;
				}
				if (!sent.Contains(u)) {
					sent.Add(u);
				}
				if (sent.Count == 1) {
					AIFogOfWar.Refresh(us);
				}
				// Now we see who is there, and may need more, or none at all.
				List<Defender> garrison = DefendersIn(us, k.city);
				while (more.Count > 0 && OddsToday(waiting.Append(u), garrison) < k.need) {
					waiting.Add(more[0]);
					more.RemoveAt(0);
				}
				if (!HasEnemy(us, city)) {
					break;
				}
				float chance = Chance(u, city);
				if (OddsToday(waiting.Append(u), garrison) < CallOff * k.need && chance < SureOdds) {
					log.Debug("{Player} calls off the strike on {City} after {Attacks} attacks: {Garrison}", us, k.city.name, attacks, string.Join(" ", garrison.Select(d => $"{d.strength:0.0}x{d.hp}")));
					break;
				}
				// (An army lost is all its members lost.)
				if (CanStrike(u, us, city) && !(u.IsArmy() && !Dares(us, u, city, chance))) {
					++attacks;
					await Attack(us, u, city);
					// One that can strike again does so, if it is worth it.
					if (CanStrike(u, us, city) && HasEnemy(us, city) && (u.IsArmy() ? Dares(us, u, city, Chance(u, city)) : Chance(u, city) >= SureOdds)) {
						waiting.Insert(0, u);
					}
				}
			}
			if (k.city.owner == enemy && city.cityAtTile == k.city && !HasEnemy(us, city)) {
				// The first with a move left goes in; if none has, another comes.
				MapUnit first = sent.Where(u => PlayerAI.IsStillOurs(u, us) && u.movementPoints.canMove && IsNext(u.location, city)).OrderBy(u => u.unitType.attack).ThenBy(Health).FirstOrDefault();
				foreach (MapUnit u in waiting.Concat(more)) {
					if (first != null) {
						break;
					}
					if (await Ride(us, u, ways) && u.movementPoints.canMove) {
						first = u;
						sent.Add(u);
					}
				}
				if (first != null) {
					await first.Move(first.location.DirectionTo(city));
				}
			}
			bool taken = k.city.owner == us || city.cityAtTile != k.city;
			foreach (MapUnit u in sent.Where(u => PlayerAI.IsStillOurs(u, us)).ToList()) {
				// They have no other errand now.
				if (s.stacks.Find(o => o.units.Contains(u)) is Stack before) {
					before.units.Remove(u);
					s.pool.Add(u);
				}
				if (u.location != city && u.movementPoints.canMove) {
					if (city.cityAtTile?.owner == us && IsNext(u.location, city)) {
						await u.Move(u.location.DirectionTo(city));
					} else if (NearestCity(us, u.location) is City home) {
						await Go(us, u, home.location);
					}
				}
			}
			log.Information("{Player} strikes {City} (size {Size}) with {Count} soldiers and {Attacks} attacks: {Result}", us, k.city.name, size, sent.Count, attacks, taken ? "taken" : HasEnemy(us, city) ? "held" : "no one left to go in");
			if (taken && s.WarOn(enemy) is War w) {
				w.lastGain = Turn;
				w.gains.Add((Turn, size));
			}
			return taken;
		}

		// How far from our cities enemies in the open are hunted, and the most
		// attacks on one tile a turn.
		private const int HuntDistance = 4, MostHunters = 8;

		// Strikes the enemies in the open that fast soldiers can get to from our
		// towns and be back the same day. (In the open our attacks destroyed four
		// to seven shields for each we lost; measured with tools/ai-ladder.) An
		// enemy left alone there may strike our soldiers and towns the turn after.
		private static async Task Hunt(State s, Player us) {
			float least = (float)AdvancedTuning.Get(us, HuntKnob);
			if (least <= 0) {
				return;
			}
			List<(Tile tile, int distance)> tiles = new();
			foreach (Player them in EngineStorage.gameData.players) {
				if (them == us || !AIThreat.IsHostile(us, them)) {
					continue;
				}
				foreach (Tile at in them.units.Where(u => u.IsLandUnit() && !u.IsLoaded() && u.location != null && u.location != Tile.NONE && !u.location.HasCity()).Select(u => u.location).Distinct()) {
					if (NearestCity(us, at) is City near && near.location.DistanceTo(at) is int d and <= HuntDistance && AIFogOfWar.SeesUnitsOn(us, at)) {
						tiles.Add((at, d));
					}
				}
			}
			int attacks = 0, kills = 0;
			// Soldiers on foot can't come back the same day: they need better
			// odds. (Left alone, the enemy picks off those on their way to the
			// others one by one: seven Swordsmen in three turns of one war; seen
			// with tools/ai-ladder.)
			float afoot = (float)AdvancedTuning.Get(us, AfootKnob);
			foreach ((Tile tile, int _) in tiles.OrderBy(t => t.distance).ThenBy(t => t.tile.Id.ToString())) {
				List<MapUnit> free = Strikers(s, us, afoot > 0);
				if (free.Count == 0) {
					break;
				}
				await EngineStorage.YieldIfFrameBudgetSpent();
				StrikeWays ways = new(us, tile, tile.unitsOnTile.Count > 0 ? tile.unitsOnTile[0].owner : null, free.Max(u => u.movementPoints.remaining));
				List<MapUnit> able = free.Where(u => ways.Reaches(u)).ToList();
				for (int i = 0; i < MostHunters && HasEnemy(us, tile); ++i) {
					// One that can ride home after it, if there is a choice.
					MapUnit best = able.Where(u => PlayerAI.IsStillOurs(u, us) && !tried.Contains(u)).Select(u => (u, chance: Chance(u, tile))).Where(x => LikelyEnough(x.u, x.chance, x.u.IsArmy() ? ArmyOdds(us) : x.u.MaxMovementPoints() > 1 ? least : Math.Max(least, afoot))
							&& PaysToHunt(s, us, x.u, tile, x.chance, ways.End(x.u.location), ways.CostFrom(x.u.location)))
						.OrderByDescending(x => Precedence(us, x.u, x.chance) + (ways.Reaches(x.u, 1) ? .05f : 0)).ThenBy(x => x.u.id.ToString()).FirstOrDefault().u;
					if (best == null) {
						break;
					}
					able.Remove(best);
					if (!await Ride(us, best, ways) || !CanStrike(best, us, tile)) {
						continue;
					}
					int before = tile.unitsOnTile.Count;
					++attacks;
					await Attack(us, best, tile);
					kills += tile.unitsOnTile.Count < before || tile.unitsOnTile.Count > 0 && tile.unitsOnTile[0].owner == us ? 1 : 0;
					if (PlayerAI.IsStillOurs(best, us) && best.movementPoints.canMove && best.location.cityAtTile == null && NearestCity(us, best.location) is City home) {
						await Go(us, best, home.location);
					}
				}
			}
			if (attacks > 0) {
				log.Debug("{Player} hunts on {Tiles} tiles: {Attacks} attacks, {Kills} won", us, tiles.Count, attacks, kills);
			}
		}

		// What an enemy left alone near our towns costs us, in shields: he
		// pillages, takes workers or strikes first.
		private const float LeftAlone = 20;

		// Whether what a lone soldier may destroy there in the open is worth what
		// he may lose: in the fight, and by tomorrow, if he can't be back in a
		// town by then and others can come for him. (A person lures Cavalry out
		// with a Warrior, to strike it there.) He strikes from the tile `from`,
		// so many moves from where he is.
		private static bool PaysToHunt(State s, Player us, MapUnit u, Tile tile, float chance, Tile from, float way) {
			double care = Math.Max(AdvancedTuning.Get(us, BaitKnob), Empire.AmongPeople ? 1 : 0);
			MapUnit victim = care <= 0 ? null : tile.FindTopDefender(u);
			if (!MapUnit.IsMapUnitValid(victim)) {
				return true;
			}
			List<MapUnit> there = tile.unitsOnTile.Where(o => o.owner != us && !o.IsLoaded()).ToList();
			bool last = there.Count(o => o.CanDefendOnLand() && o.CombatBaseStrength(CombatRole.Defense) > 0) <= 1;
			// (Whoever is with the last one falls to us as well.)
			float prize = chance * ((last ? there.Sum(o => o.unitType.shieldCost) : victim.unitType.shieldCost) + (victim.CanAttack() ? LeftAlone : 0));
			double stake = care * (u.unitType.shieldCost + (u.IsArmy() ? u.location.unitsOnTile.Where(o => o.IsLoadedIn(u)).Sum(o => o.unitType.shieldCost) : 0));
			if (prize >= stake) {
				return true;
			}
			// The winner goes on to where the last of them stood.
			Tile to = last ? tile : from;
			float left = u.movementPoints.remaining - way - (last ? Math.Max(1, TilePath.GetMovementCost(us, from, from.DirectionTo(tile), tile, u.unitType)) : 1);
			float caught = to.cityAtTile?.owner == us || left > .001f && left > way ? 0 : CaughtAt(s, us, u, to, victim, last ? there.Count(o => o.CanAttack()) : victim.CanAttack() ? 1 : 0);
			return prize >= stake * (1 - chance + chance * caught);
		}

		// The chance that a soldier who has beaten that enemy, and so many who
		// could have struck, doesn't live through the night on the tile.
		private static float CaughtAt(State s, Player us, MapUnit u, Tile t, MapUnit beaten, int gone) {
			(int count, float strength, float comes) = Comers(s, us, t, Danger.ForGuns(us), Danger.OfStrangers(us), gone);
			if (count == 0) {
				return 0;
			}
			// A round won costs the enemy a hit point, one lost costs us one.
			TileDirection? side = CombatAI.AttackDirection(u, beaten);
			float hurt = beaten.CompositeHitPoints() * (float)beaten.StrengthVersus(u, CombatRole.Defense, side) / Math.Max(.1f, (float)u.StrengthVersus(beaten, CombatRole.Attack, side));
			float defence = (float)u.CombatBaseStrength(CombatRole.Defense) * (1 + (float)t.overlayTerrainType.defenseBonus.amount);
			// (A person who has put him there to be struck won't fail to come.)
			return (Empire.IsPerson(beaten.owner) ? 1 : comes) * FallTonight(count, strength, [(defence, Math.Max(1, (int)Math.Round(u.CompositeHitPoints() - hurt)))]);
		}

		// The share of the odds it set out with at which a strike is called off.
		private const float CallOff = .65f;
		// The times it looks for another way there.
		private const int MostDetours = 3;

		// Takes the unit next to the city. Returns whether it is there.
		private static async Task<bool> Ride(Player us, MapUnit u, StrikeWays ways) {
			u.Wake();
			while (PlayerAI.IsStillOurs(u, us) && ways.Next(u.location) is Tile next) {
				Tile before = u.location;
				if (!u.movementPoints.canMove || HasEnemy(us, next) || !u.CanEnter(next) || !await u.Move(before.DirectionTo(next)) || u.location == before) {
					return false;
				}
			}
			return PlayerAI.IsStillOurs(u, us);
		}
	}
}
