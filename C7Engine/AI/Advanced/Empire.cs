using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using C7Engine.AI.UnitAI;
using C7GameData;
using C7GameData.AIData;
using C7GameData.Save;

namespace C7Engine.AI.Advanced {
	// What the Advanced AI's planners know of its empire: what each city
	// makes and could make, the land left to settle, and the units there are.
	// Worked out once a turn, and again when a city is founded, won or lost.
	internal sealed class Empire {
		private static readonly ConditionalWeakTable<Player, Empire> cache = new();

		public readonly Player player;
		public readonly GameData gameData;
		public readonly int turn;
		// At war with a civ (barbarians don't count).
		public readonly bool atWar;
		public readonly List<CityFacts> cities = new();
		private readonly Dictionary<City, CityFacts> byCity = new();

		public static Empire Of(Player player) {
			int turn = EngineStorage.gameData?.turn ?? 0;
			if (cache.TryGetValue(player, out Empire e) && e.turn == turn && e.cities.Count == player.cities.Count
					&& player.cities.TrueForAll(e.byCity.ContainsKey)) {
				return e;
			}
			e = new Empire(player, EngineStorage.gameData);
			cache.AddOrUpdate(player, e);
			return e;
		}

		// Whether a person plays too, who will find and use the habits that no
		// computer civ takes advantage of. The rules against those bring nothing
		// among AIs, and may cost a little; with a person they always hold.
		public static bool AmongPeople => EngineStorage.gameData.players.Exists(p => IsPerson(p) && !p.defeated);

		// Whether we take the civ for a person's. (The games of tools/ai-ladder
		// have none. There one of the Standard AIs can be taken for one, or the
		// rules for people would never be tried in a whole game.)
		public static bool IsPerson(Player p) => p.isHuman || p == takenForAPerson;
		public static Player takenForAPerson;

		// Works everything out again (after the units have moved, say).
		public static Empire Refresh(Player player) {
			cache.Remove(player);
			return Of(player);
		}

		private Empire(Player player, GameData gameData) {
			this.player = player;
			this.gameData = gameData;
			turn = gameData.turn;
			atWar = WarPlanner.IsAtWar(player);
			foreach (City c in player.cities) {
				CityFacts facts = new(this, c);
				cities.Add(facts);
				byCity[c] = facts;
			}
			foreach (MapUnit u in player.units) {
				Count(u);
			}
		}

		public CityFacts this[City city] => byCity.TryGetValue(city, out CityFacts f) ? f : new CityFacts(this, city);

		////////////////////////////////////////////////////////////////////
		// Units

		public int workers, settlers, idleSettlers, sailingSettlers, defenders, attackers, siege, transports;

		private void Count(MapUnit u) {
			UnitPrototype type = u.unitType;
			if (type.isSettler) {
				++settlers;
				// One with a site is already left out of the open sites (see
				// SettlerLocationAI.GetScoredSettlerCandidates).
				if (u.currentAI is not SettlerAI s || s.data.goal != SettlerAIData.SettlerGoal.BUILD_CITY || s.data.destination == null || s.data.destination == Tile.NONE) {
					++idleSettlers;
				} else if (s.data.port != null || !cities.Exists(c => c.city.location.continent == s.data.destination.continent)) {
					++sailingSettlers;
				}
			} else if (type.isWorker) {
				++workers;
			} else if (IsSiege(type)) {
				++siege;
			} else if (IsAttacker(type)) {
				++attackers;
			} else if (IsDefender(type)) {
				++defenders;
			} else if (SeaRoutes.IsTransport(type)) {
				++transports;
			}
		}

		// (A scout that can fight, as the Inca's, is still a scout, and turns
		// into one that can't.)
		public static bool IsSoldier(UnitPrototype p) => p.IsLandUnit() && !p.isArmy && !p.isWorker && !p.isSettler && !p.isLeader && !p.isKing
			&& !p.isImmobile && (p.attack > 0 || p.defense > 0 || p.bombard > 0) && !p.flags.Contains(SaveUnitPrototype.Flag.AIExplore);
		public static bool IsSiege(UnitPrototype p) => p.IsLandUnit() && p.bombard > 0 && p.attack == 0;
		// (Those as good at both, as Samurai and Legionaries, are attackers: a
		// Pikeman holds a city as well for less.)
		public static bool IsAttacker(UnitPrototype p) => IsSoldier(p) && p.attack > 1 && p.attack >= p.defense;
		public static bool IsDefender(UnitPrototype p) => IsSoldier(p) && !IsAttacker(p) && !IsSiege(p) && p.defense > 0;

		private (int total, int free, int cost)? support;
		public (int total, int free, int cost) Support => support ??= player.TotalUnitsAllowedUnitsAndSupportCost();

		private int? income;
		public int Income => income ??= player.CalculateGoldPerTurn();

		////////////////////////////////////////////////////////////////////
		// Land

		public sealed record Site(Tile tile, float worth);

		private Dictionary<int, List<Site>> sites;

		// The open city sites on a landmass, best first, each far enough from
		// the others for all to be settled.
		public List<Site> SitesOn(int continent) {
			sites ??= FindSites();
			return sites.TryGetValue(continent, out List<Site> found) ? found : [];
		}

		// Those on landmasses where we have no city.
		public IEnumerable<Site> SitesOverseas() {
			sites ??= FindSites();
			return sites.Where(kv => !cities.Exists(c => c.city.location.continent == kv.Key)).SelectMany(kv => kv.Value);
		}

		// The sites settlers found no way to, and until when they are left out:
		// another settler would only turn back too. (Without this, late in the
		// game, dozens of cities made settlers every turn for a site behind a
		// rival's land, and each joined a city again.)
		private static readonly ConditionalWeakTable<Player, Dictionary<Tile, int>> shut = new();
		private const int ShutTurns = 20;

		public static void NoWayTo(Player player, IEnumerable<Tile> sites) {
			Dictionary<Tile, int> until = shut.GetOrCreateValue(player);
			foreach (Tile t in sites) {
				if (t != null && t != Tile.NONE) {
					until[t] = EngineStorage.gameData.turn + ShutTurns;
				}
			}
		}

		// A settler finds nowhere to go from where it is.
		public static void NowhereToSettle(Player player, Tile from) {
			if (player.cities.Count > 0) {
				NoWayTo(player, Of(player).SitesOn(from.continent).Select(s => s.tile).ToList());
			}
		}

		private bool IsShut(Tile t) => shut.TryGetValue(player, out Dictionary<Tile, int> until) && until.TryGetValue(t, out int turns) && turn < turns;

		private Dictionary<int, List<Site>> FindSites() {
			Dictionary<int, List<Site>> result = new();
			HashSet<int> looked = new();
			Dictionary<Tile, int> sea = null;
			int moves = 0;
			foreach (CityFacts home in cities.OrderByDescending(c => c.city.IsCapital())) {
				int continent = home.city.location.continent;
				if (!looked.Add(continent) || result.ContainsKey(continent)) {
					continue;
				}
				foreach (var landmass in SettlerLocationAI.GetScoredSettlerCandidates(home.city.location, player).GroupBy(kv => kv.Key.continent)) {
					if (result.ContainsKey(landmass.Key)) {
						continue;
					}
					List<Site> chosen = new();
					foreach ((Tile t, float _) in landmass.OrderByDescending(kv => kv.Value)) {
						if (!IsShut(t) && chosen.TrueForAll(o => o.tile.DistanceTo(t) > 2) && Voyages.IsNear(player, t, ref sea, ref moves)) {
							chosen.Add(new Site(t, SiteWorth(t)));
						}
					}
					result[landmass.Key] = chosen;
				}
			}
			return result;
		}

		// HEURISTIC: what a city there would be worth beside a good one (1):
		// by the tiles it would have to itself that feed a citizen or make
		// shields.
		private const float GoodSiteTiles = 7;

		private float SiteWorth(Tile site) {
			float good = 0;
			foreach (Tile t in site.GetTilesWithinRankDistance(2)) {
				if (t == Tile.NONE || t == site || t.HasCity() || (t.OwningPlayer() is Player owner && owner != player) || !AIFogOfWar.KnowsTile(player, t)) {
					continue;
				}
				int food = t.FoodYield(player).yield, shields = t.ProductionYield(player).yield, commerce = t.CommerceYield(player).yield;
				float worth = food >= 3 ? 1.5f : food >= 2 ? 1 : food + shields >= 2 ? .7f : food + commerce >= 2 ? .5f : food + shields > 0 && t.IsLand() ? .25f : 0;
				// Tiles another city of ours can work are shared.
				if (cities.Exists(c => c.city.location.RankDistanceTo(t) <= 2)) {
					worth /= 2;
				}
				good += worth;
			}
			return Math.Clamp(good / GoodSiteTiles, .1f, 1.3f);
		}

		////////////////////////////////////////////////////////////////////
		// Rivals

		// The civs we could fight: alive, known to us, not barbarians.
		public IEnumerable<Player> Rivals => gameData.players.Where(p => p != player && !p.IsIndependent && !p.defeated && p.cities.Count > 0);

		private readonly Dictionary<Player, bool> tied = new();

		// Whether an alliance or a protection pact keeps a civ from attacking us.
		public bool IsTied(Player rival) {
			if (!tied.TryGetValue(rival, out bool yes)) {
				tied[rival] = yes = Broker.Allied(gameData, player, rival) || Pacts.HasDeal(player, rival, DealSubType.MutualProtectionPact);
			}
			return yes;
		}

		private readonly Dictionary<Player, bool> landers = new();

		// Whether a civ has ships that carry soldiers, or could build them.
		public bool HasTransports(Player rival) {
			if (!landers.TryGetValue(rival, out bool yes)) {
				landers[rival] = yes = SeaRoutes.BuildableTransport(rival) != null || rival.units.Exists(SeaRoutes.IsTransport);
			}
			return yes;
		}

		private readonly Dictionary<Player, float> might = new();

		// How strong a civ's army is beside ours.
		public float MightOf(Player rival) {
			if (!might.TryGetValue(rival, out float much)) {
				might[rival] = much = rival.CalculateMilitaryStrength() / Math.Max(1, player.CalculateMilitaryStrength());
			}
			return much;
		}

		private bool? underFire;

		// Whether an army that is a match for ours stands by our towns, or its civ
		// has declared war on us a few turns ago.
		public bool UnderFire => underFire ??= FindFire();

		private const int AnAssault = 3, FirstTurns = 10;
		// How strong an army must be beside ours to be a match for it.
		public const float AMatch = .5f;

		private bool FindFire() {
			List<Player> foes = Rivals.Where(p => PlayerRelationship.AtWar(player, p) && MightOf(p) >= AMatch && WarPlanner.MayFight(player, p)).ToList();
			return foes.Count > 0 && (cities.Sum(c => c.SoldiersNear) >= AnAssault
				|| foes.Exists(p => PlayerRelationship.TryGetRelationship(player, p, out PlayerRelationship war) && war.otherStartedCurrentWar == true
					&& war.warStartTurn >= 0 && turn - war.warStartTurn < FirstTurns));
		}

		private float? enemyDefence;

		// The strength a typical defender we'd attack has in its city: the
		// best its civ can build, dug in (+25%), on flat land (+10%), in the
		// nearer half of the rivals we know.
		public float EnemyDefence => enemyDefence ??= FindEnemyDefence();

		private float? enemyAttack;
		// And the attack of the attackers we'd meet in the open.
		public float EnemyAttack => enemyAttack ??= OfNearerRivals(r => AdvancedTuning.Get(player, TrueArmsKnob) >= .5 ? AttackOf(r) : Best(gameData, r, p => p.attack, false)) ?? 2;

		private float FindEnemyDefence() => OfNearerRivals(r => BestDefence(player, gameData, r)) * 1.35f ?? 1.35f;

		private float? OfNearerRivals(Func<Player, int> what) {
			List<(int distance, int value)> found = new();
			City capital = player.cities.Find(c => c.IsCapital()) ?? player.cities.FirstOrDefault();
			foreach (Player rival in Rivals) {
				if (!player.playerRelationships.ContainsKey(rival.id) || capital == null) {
					continue;
				}
				found.Add((rival.cities.Min(c => c.location.DistanceTo(capital.location)), what(rival)));
			}
			if (found.Count == 0) {
				return null;
			}
			found.Sort();
			return (float)found.Take((found.Count + 1) / 2).Average(f => f.value);
		}

		// Whether units that need a resource count among the best a rival has.
		public const string TrueArmsKnob = "TrueArms";

		// The best defence of a unit the civ can build.
		public static int BestDefence(Player us, GameData gameData, Player rival) => Best(gameData, rival, p => p.defense, AdvancedTuning.Get(us, TrueArmsKnob) >= .5);

		private readonly Dictionary<Player, int> attacks = new();

		// Likewise the best attack.
		public int AttackOf(Player rival) {
			if (!attacks.TryGetValue(rival, out int best)) {
				attacks[rival] = best = Best(gameData, rival, p => p.attack, true);
			}
			return best;
		}

		// The best of the units it knows how to build and has the resources for.
		// (Until TrueArms none that needs a resource counted, so that a civ with
		// Tanks passed for one with Guerillas.)
		private static int Best(GameData gameData, Player rival, Func<UnitPrototype, int> strength, bool withResources) {
			int best = 1;
			Dictionary<Resource, int> has = null;
			foreach (UnitPrototype p in gameData.unitPrototypes) {
				if (strength(p) <= best || !IsSoldier(p) || p.unproducible || !p.IsProducibleBy(rival.civilization)
						|| p.requiredTech != null && !rival.knownTechs.Contains(p.requiredTech.id)) {
					continue;
				}
				if (p.requiredResources.Count > 0) {
					has ??= withResources ? (rival.cities.Find(c => c.IsCapital()) ?? rival.cities.FirstOrDefault())?.GetAvailableResources(gameData) ?? [] : [];
					if (!p.requiredResources.All(has.ContainsKey)) {
						continue;
					}
				}
				best = strength(p);
			}
			return best;
		}

		// The best defence of a unit our bigger cities can build now.
		public int OurBestDefence => (bestGuard ??= FindBestGuard()).defence;

		// And what it costs, in shields.
		public int GuardCost => (bestGuard ??= FindBestGuard()).cost;

		private (int defence, int cost)? bestGuard;

		private (int, int) FindBestGuard() {
			UnitPrototype best = cities.OrderByDescending(c => c.shields).ThenBy(c => c.city.id.ToString()).Take(3).SelectMany(c => c.city.ListProductionOptions(gameData))
				.OfType<UnitPrototype>().Where(u => IsDefender(u) && u.populationCost == 0).OrderByDescending(u => u.defense).ThenBy(u => u.shieldCost).ThenBy(u => u.name).FirstOrDefault();
			return best == null ? (1, 10) : (best.defense, player.ShieldCost(best));
		}

		// The chance that a unit of this strength and so many hit points
		// kills one of that strength before dying: each round takes a point
		// off the loser.
		public static float ChanceToWin(float attack, int hp, float defence, int enemyHp) {
			if (attack <= 0) {
				return 0;
			}
			if (defence <= 0) {
				return 1;
			}
			double p = attack / (attack + defence);
			// chance[j]: of winning with i of ours and j of theirs left.
			double[] chance = new double[enemyHp + 1];
			chance[0] = 1;
			for (int i = 1; i <= hp; ++i) {
				for (int j = 1; j <= enemyHp; ++j) {
					chance[j] = p * chance[j - 1] + (1 - p) * chance[j];
				}
			}
			return (float)chance[enemyHp];
		}
	}

	// One city of the empire.
	internal sealed class CityFacts {
		public readonly Empire empire;
		public readonly City city;
		public readonly int size;
		// Shields after and lost to waste, and commerce likewise.
		public readonly int shields, waste, commerce, corrupted;
		// The share of one more shield or commerce the city would keep.
		public readonly float kept;
		public readonly int food;
		public readonly bool canGrow;
		// The size the city stops at for want of an aqueduct or hospital.
		public readonly int cap;

		public CityFacts(Empire empire, City city) {
			this.empire = empire;
			this.city = city;
			size = city.residents.Count;
			CorruptableValue made = city.CurrentProductionYield();
			(shields, waste) = (made.useful, made.corrupt);
			CommerceBreakdown c = city.CurrentCommerceYieldRaw(respectCivilDisorder: false);
			(commerce, corrupted) = (city.TotalCommerce() - c.corrupted, c.corrupted);
			kept = 1 - city.corruption;
			food = city.FoodGrowthPerTurn();
			canGrow = city.CanGrowPopulationByOne(empire.gameData);
			Rules rules = empire.gameData.rules;
			cap = SizeCap(city, rules);
		}

		// The size a city stops at for want of an aqueduct or hospital.
		public static int SizeCap(City city, Rules rules) {
			List<CityBuilding> buildings = city.EffectiveBuildings();
			return !city.location.BordersRiver() && !city.location.NeighborsFreshWater() && !buildings.Exists(cb => cb.building.allowsCitySize2) ? rules.GrowthLimitWithoutAqueduct
				: !buildings.Exists(cb => cb.building.allowsCitySize3) ? rules.GrowthLimitWithoutHospital : 40;
		}

		public bool Has(Func<Building, bool> what) => city.EffectiveBuildings().Exists(cb => what(cb.building));
		public int Count(Func<Building, bool> what) => city.EffectiveBuildings().Count(cb => what(cb.building));

		private CityModel model;
		// The city as the citizens' planner sees it.
		public CityModel Model => model ??= new CityModel(empire.gameData, city);

		private bool? interior;
		// Far from any rival's land and cities (see LeanGarrison).
		public bool Interior => interior ??= LeanGarrison.IsInterior(empire.player, city);

		private bool? enemyNear;
		public bool EnemyNear => enemyNear ??= LeanGarrison.EnemyNear(empire.player, city);

		private int? enemiesNear;
		// The enemy soldiers in sight within three tiles.
		public int EnemiesNear => enemiesNear ??= CountEnemiesNear();

		private int CountEnemiesNear() {
			banditsNear = gathered = landing = 0;
			int found = 0;
			bool port = city.location.NeighborsOcean();
			foreach (Tile t in city.location.GetTilesWithinRankDistance(LeanGarrison.EnemyNearRadius)) {
				if (t != Tile.NONE && t.unitsOnTile.Count > 0 && AIFogOfWar.SeesUnitsOn(empire.player, t)) {
					foreach (MapUnit u in t.unitsOnTile) {
						if (port && Empire.IsPerson(u.owner) && SeaRoutes.IsTransport(u) && u.IsSeenBy(empire.player)) {
							int aboard = (u.unitType.capacity + 1) / 2;
							if (AIThreat.IsHostile(empire.player, u.owner)) {
								landing += aboard;
							} else if (MayGather(u.owner)) {
								// (One ship that passes by in peace is no fleet.)
								gathered += Math.Min(2, aboard);
							}
						}
						if (!u.IsLandUnit() || u.IsLoaded()) {
							continue;
						}
						if (AIThreat.IsHostile(empire.player, u.owner)) {
							if (u.CanAttack() && u.IsSeenBy(empire.player)) {
								++found;
								banditsNear += u.owner.isBarbarians ? 1 : 0;
							}
						} else if (MayGather(u.owner) && (Empire.IsAttacker(u.unitType) || Empire.IsSiege(u.unitType)) && u.IsSeenBy(empire.player)) {
							++gathered;
						}
					}
				}
			}
			return found;
		}

		// A person gathers an army by the town it is for before declaring war, and
		// so many attackers and guns at peace with us are taken for one: two while
		// a town is held by a Warrior or so, three later. (The AIs don't: theirs
		// come one by one, and those that stand by our towns in peace tell us
		// nothing; measured with tools/ai-ladder.)
		private int AnArmy => empire.turn < 80 ? 2 : 3;
		private int gathered;
		private bool MayGather(Player other) => Empire.IsPerson(other) && other != empire.player && !empire.IsTied(other) && !empire.gameData.AreInLockedPeace(other, empire.player);

		// The soldiers a person at war with us may have aboard ships off the
		// town's coast. (What they carry can't be seen: half of what they could.)
		private int landing;

		private int banditsNear;
		// Of those, the barbarians, who take gold but no cities, and the
		// others.
		public int BanditsNear => EnemiesNear > 0 ? banditsNear : 0;
		public int SoldiersNear => EnemiesNear - BanditsNear + landing + (gathered >= AnArmy ? gathered : 0);

		// How far from their ports a person's ships are likely to land an army.
		private const int LandingDistance = 20;
		private float? shoreDanger;
		// The danger that a person lands an army by the town (see
		// Garrisons.Danger): less while there is peace. The AIs seldom land one,
		// and a guard for every port isn't worth its cost against them.
		public float ShoreDanger => shoreDanger ??= FindShoreDanger();

		private float FindShoreDanger() {
			float most = 0;
			foreach (Player p in empire.Rivals.Where(p => Empire.IsPerson(p) && city.location.NeighborsOcean() && empire.HasTransports(p))) {
				float danger = PlayerRelationship.AtWar(empire.player, p) ? .3f : MayGather(p) ? .1f : 0;
				if (danger > most && p.cities.Exists(c => c.location.NeighborsOcean() && c.location.DistanceTo(city.location) <= LandingDistance && AIFogOfWar.KnowsTile(empire.player, c.location))) {
					most = danger;
				}
			}
			return most;
		}

		private (int enemy, int rival, int person, int stranger, float might)? distances;
		// How far the nearest city is of a civ at war with us (or with a stronger
		// army than ours that we mean to attack: see Conquest.BracesFor), of any
		// other civ, and of a person at peace with us who could attack, on this
		// landmass and known to us.
		public int EnemyDistance => (distances ??= FindDistances()).enemy;
		public int RivalDistance => (distances ??= FindDistances()).rival;
		public int PersonDistance => (distances ??= FindDistances()).person;
		// How far the nearest city is of a civ at peace with us that no
		// alliance or pact keeps from attacking.
		public int StrangerDistance => (distances ??= FindDistances()).stranger;
		// How strong the strongest army is, beside ours, of the civs with a
		// city within ten tiles that could attack.
		public float MightNear => (distances ??= FindDistances()).might;

		private const int MightDistance = 10;

		private (int, int, int, int, float) FindDistances() {
			int enemy = int.MaxValue, rival = int.MaxValue, person = int.MaxValue, stranger = int.MaxValue;
			float might = 0;
			foreach (Player p in empire.Rivals) {
				bool atWar = PlayerRelationship.AtWar(empire.player, p) || Conquest.BracesFor(empire.player, p);
				foreach (City theirs in p.cities) {
					if (theirs.location.continent != city.location.continent || !AIFogOfWar.KnowsTile(empire.player, theirs.location)) {
						continue;
					}
					int d = theirs.location.DistanceTo(city.location);
					rival = Math.Min(rival, d);
					if (atWar) {
						enemy = Math.Min(enemy, d);
					} else if (MayGather(p)) {
						person = Math.Min(person, d);
					}
					if (atWar || !empire.IsTied(p)) {
						stranger = atWar ? stranger : Math.Min(stranger, d);
						might = d <= MightDistance ? Math.Max(might, empire.MightOf(p)) : might;
					}
				}
			}
			return (enemy, rival, person, stranger, might);
		}

		private (int distance, float might, int attack, bool person)? menace;
		// The civs with a city so near on this landmass that their soldiers could
		// be here a few turns after they declare war, if their army is no smaller
		// than half of ours: how far the nearest of their cities is, how strong the
		// strongest army is beside ours, the attack of the best soldiers they can
		// build, and whether a person is among them, who needs no such army to
		// find out which cities are held badly. (An alliance keeps none of them
		// away for longer than its twenty turns.)
		public (int distance, float might, int attack, bool person) Menace => menace ??= FindMenace();

		private const int MenaceReach = 16;

		private (int, float, int, bool) FindMenace() {
			(int distance, float might, int attack, bool person) = (int.MaxValue, 0, 0, false);
			foreach (Player p in empire.Rivals) {
				float theirs = empire.MightOf(p);
				if (theirs < Empire.AMatch && !Empire.IsPerson(p) || empire.gameData.AreInLockedPeace(p, empire.player)) {
					continue;
				}
				int nearest = p.cities.Where(c => c.location.continent == city.location.continent && AIFogOfWar.KnowsTile(empire.player, c.location))
					.Select(c => c.location.DistanceTo(city.location)).DefaultIfEmpty(int.MaxValue).Min();
				if (nearest <= MenaceReach) {
					(distance, might, attack, person) = (Math.Min(distance, nearest), Math.Max(might, theirs), Math.Max(attack, empire.AttackOf(p)), person || Empire.IsPerson(p));
				}
			}
			return (distance, might, attack, person);
		}

		private int? guards;
		// Our units there that can hold it.
		public int Guards => guards ??= city.location.unitsOnTile.Count(u => u.owner == empire.player && u.CanDefendOnLand() && u.unitType.defense > 0);

		private int? realGuards;
		// Those that could hold it against an army.
		public int RealGuards => realGuards ??= city.location.unitsOnTile.Count(u => u.owner == empire.player && u.CanDefendOnLand() && u.unitType.defense > 1
			&& u.currentAI is not WarCampaign.MemberAI);

		private (int slack, int entertainers)? order;
		// How many more citizens could be unhappy before the city riots, with
		// nothing spent on luxuries, and its entertainers.
		public (int slack, int entertainers) Order => order ??= FindOrder();

		private (int, int) FindOrder() {
			city.RecalculateCitizenMoods(empire.gameData);
			int happy = 0, unhappy = 0, entertainers = 0;
			foreach (CityResident r in city.residents) {
				if (r.citizenType.IsDefaultCitizen) {
					happy += r.mood == CityResident.Mood.Happy ? 1 : 0;
					unhappy += r.mood == CityResident.Mood.Unhappy ? 1 : 0;
				} else if (r.citizenType.Luxuries > 0) {
					++entertainers;
				}
			}
			int spent = Math.Max(0, city.CurrentCommerceYieldRaw(respectCivilDisorder: false).happiness - entertainers);
			return (happy - unhappy - spent, entertainers);
		}

		// The soldiers there that can keep order.
		public int Police => city.location.unitsOnTile.Count(u => u.owner == empire.player && u.IsLandUnit() && u.unitType.attack > 0);

		private int? foodPotential;
		// The food to spare if the citizens worked the tiles with the most.
		public int FoodPotential => foodPotential ??= FindFoodPotential();

		private int FindFoodPotential() {
			List<int> foods = city.GetWorkableTiles().Where(t => t.cityAtTile == null && (t.personWorkingTile == null || t.personWorkingTile.city == city))
				.Select(t => t.FoodYield(city).yield).OrderByDescending(f => f).ToList();
			int centre = city.location.FoodYield(city).yield;
			return centre + foods.Take(size).Sum() - size * City.FoodPerCitizen(empire.gameData.rules);
		}

		private int? freeTiles;
		// Tiles a further citizen could work and feed itself, or nearly.
		public int FreeTiles => freeTiles ??= city.GetWorkableTiles().Count(t => t.cityAtTile == null && t.personWorkingTile == null
			&& t.FoodYield(city).yield + t.ProductionYield(city).yield >= 2);
	}
}
