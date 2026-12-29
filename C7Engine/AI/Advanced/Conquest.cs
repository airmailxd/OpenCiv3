using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using C7Engine.AI.UnitAI;
using C7Engine.Pathing;
using C7GameData;
using Serilog;
using static C7GameData.PlayerRelationship;

namespace C7Engine.AI.Advanced {
	// The Advanced AI's wars of conquest. It picks the neighbour that gives
	// the most land for the soldiers it would cost, and sends a stack against
	// each of its cities that it has the soldiers for. A stack gathers in our
	// city nearest to its target, marches up together, siege engines and all,
	// bombards the defenders down to their last hit points, and storms the
	// city once it can expect to clear it. Then its soldiers are free for the
	// next city, until nothing of the victim's is left within reach. War is
	// declared with the first blow, when the stacks stand before the walls.
	//
	// While much of the army has nothing to attack, another neighbour is
	// added: a big empire fights several wars at once rather than let its
	// soldiers wait.
	//
	// A neighbour is weakest early: the Standard AIs hold a city with one or
	// two Spearmen for the first 150 turns, and have few attackers of their
	// own (measured with tools/ai-ladder). So the first war comes as soon as a
	// small stack of good attackers is ready.
	//
	// It takes the place of WarCampaign for civs with the switch on, and keeps
	// that class's MemberAI for its units, so that the other unit AIs leave
	// them alone.
	//
	// UNVERIFIED: the numbers here are the AI's judgement, tuned in games,
	// not Civ3's rules.
	internal static partial class Conquest {
		private static readonly ILogger log = Log.ForContext(typeof(Conquest));

		public const string Switch = "conquest";
		public const string FirstWarKnob = "FirstWarTurn";
		public const string StormMarginKnob = "StormMargin";
		public const string ArmyWorthKnob = "ArmyWorth";
		public const string EscortsKnob = "EscortShare";
		public const string SendMarginKnob = "SendMargin";
		public const string TogetherKnob = "HomeTogether";
		public const string FastTurnsKnob = "FastTurns";
		public const string InterceptKnob = "Intercept";
		public const string MarchRiskKnob = "MarchRisk";
		public const string MusterKnob = "MusterTurns";
		public const string ArmySizeKnob = "ArmySize";
		public const string LastStandKnob = "LastStand";
		public const string AmpleKnob = "Ample";
		public const string CitiesAWarKnob = "CitiesAWar";
		public const string PoiseKnob = "Poise";
		public const string IdleJoinKnob = "IdleJoin";
		public const string AllOutKnob = "AllOut";
		public const string HoldKnob = "HoldOdds";
		public const string GiveUpKnob = "GiveUpTurns";
		public const string WeakPreyKnob = "WeakPrey";
		public const string NearPreyKnob = "NearPrey";
		public const string VultureKnob = "Vulture";
		public const string EarlyArmyKnob = "EarlyArmy";
		public const string FrontKnob = "Front";
		public const string WallsKnob = "MindStrangers";
		public const string WalkOnKnob = "WalkOn";
		public const string BoldKnob = "BoldMoves";
		public const string FewCitiesKnob = "FewCities";
		public const string SecondGuardKnob = "SecondGuard";
		public const string ReadyHealthKnob = "ReadyHealth";
		public const string GunShareKnob = "GunShare";
		public const string GunlessKnob = "Gunless";
		public const string GunsAlongKnob = "GunsAlong";
		public const string EscortsAlongKnob = "EscortsAlong";
		public const string IdleWarKnob = "IdleWar";
		public const string ResolveKnob = "Resolve";
		public const string ForceCareKnob = "ForceCare";
		public const string BuyPeaceKnob = "BuyPeace";
		public const string EdgeKnob = "LeastEdge";
		public const string ForceKnob = "LeastForce";

		public static bool On(Player player) => player != null && player.IsAdvancedAi && !player.isHuman && AiExperiments.Has(player, Switch)
			&& !TideAI.IsOn() && !KingsAndNomadsAI.IsActive(EngineStorage.gameData);

		// The turns for which a civ is left alone when a war is given up.
		private const int BarTurns = 30;
		// Or if over so many it costs us more cities than it brings.
		private const int BalanceTurns = 20;
		// The share of its hit points a unit needs to set out.
		private static float ReadyHealth(Player us) => (float)AdvancedTuning.Get(us, ReadyHealthKnob);
		// The chance to win at which an attack is worth making whatever the
		// others do.
		private const float SureOdds = .74f;
		private const int MaxStacks = 16;
		// The most civs we take on at once.
		private const int MaxWars = 4;

		private enum Phase { Muster, March, Siege, Withdraw }

		// Soldiers sent against a city together.
		private sealed class Stack {
			public readonly List<MapUnit> units = new();
			public City target;
			// Whose city it was when they were sent.
			public Player enemy;
			// Where the main body stands, or gathers.
			public Tile at;
			public Phase phase = Phase.Muster;
			public int since;
			// The turn by which all those called should be there.
			public int due;
			// The turns the march should take.
			public float march;
			// When its soldiers or siege engines last struck at the city.
			public int struck;
		}

		// A civ we are at war with to conquer, or mean to be.
		internal sealed class War {
			public Player enemy;
			public int chosen;
			public bool atWar;
			// The turn of the last city taken, or the start of the war.
			public int lastGain;
			// When the war began.
			public int since;
			// The turns we took a city from them or lost one to them, and how
			// many lived there.
			public readonly List<(int turn, int size)> gains = new(), losses = new();
		}

		// A defender as we'd meet it in its city.
		private readonly record struct Defender(float strength, int hp);

		private sealed class State {
			public readonly List<War> wars = new();
			public readonly List<Stack> stacks = new();
			// The soldiers with no target now, wherever they are, and the city
			// they gather in on each landmass.
			public readonly List<MapUnit> pool = new();
			public readonly Dictionary<(int land, bool wheels), City> rally = new();
			// Where on each landmass the next attack could start soonest (see
			// FindFronts).
			public readonly Dictionary<int, City> front = new();
			// The turns in a row that much of the army had nothing to attack.
			public int idle;
			// The last turn we were at war with someone we mean to conquer.
			public int lastAtWar;
			// How much better our weapons are than what guards their towns, as of
			// this turn (see EdgeOver).
			public int qualityTurn = -1;
			public readonly Dictionary<Player, float> quality = new(ReferenceEqualityComparer.Instance);
			// The turns that half of it had nothing to attack, less those since
			// then that it had (see Restless).
			public int idleLately;
			// The landmass most of our people live on, as of this turn, while a
			// rival has cities there; otherwise -1 (see HomeWeight).
			public int homeTurn = -99, homeToClear = -1;
			public readonly Dictionary<Player, int> barredUntil = new();
			// The civ to conquer after those we fight now, if that is soon (see
			// LookAhead).
			public Player next;
			// Whether that is one we can't be strong enough for soon.
			public bool nextIsFar;
			// The one the cities make soldiers against (see Foes).
			public Player arming;
			// The cities we lack for a domination victory, as of this turn (see
			// CitiesToDominate).
			public int shareTurn = -99;
			public float citiesToDominate;
			// The gold for peace, as reckoned this turn (see PeaceFund).
			public int fundTurn = -1;
			public (int asked, int fund) fund;
			// The garrisons we have seen, and when.
			public readonly Dictionary<City, (int turn, List<Defender> defenders)> seen = new();
			// Cities we found no way to, until when to leave them.
			public readonly Dictionary<City, int> noWayUntil = new();
			// Those that spend this night, and spent the last, in a town that may
			// be attacked (see Watch).
			public HashSet<MapUnit> watch = new(), watched = new();
			// When we first saw each army that can still take in soldiers, and
			// those on their way to join one (see RaiseArmies).
			public readonly Dictionary<MapUnit, int> raised = new(ReferenceEqualityComparer.Instance);
			public readonly HashSet<MapUnit> called = new(ReferenceEqualityComparer.Instance);
			// Those who get better weapons in a town with Barracks, the type they
			// had when that was planned, and the gold it takes (see
			// ConquestRearming.cs).
			public readonly Dictionary<MapUnit, (City town, UnitPrototype type, int cost)> rearming = new(ReferenceEqualityComparer.Instance);
			// The tiles no defender could get to in time to cover siege engines,
			// and when.
			public readonly Dictionary<Tile, int> bare = new(ReferenceEqualityComparer.Instance);
			// The tiles near enemy land, and the ways siege engines may take (see
			// ConquestCover.cs), as of this turn.
			public readonly Dictionary<Tile, bool> nearOthers = new(ReferenceEqualityComparer.Instance);
			public readonly Dictionary<(Tile to, UnitPrototype type), SafeWays> safeWays = new();
			public int nearOthersTurn = -99, safeTurn = -99;
			// The towns those are on their way to that were too many for the one
			// they stood in (see ParkGuns).
			public readonly Dictionary<MapUnit, City> parking = new(ReferenceEqualityComparer.Instance);
			// The towns where they wait for a defender to go with.
			public readonly HashSet<Tile> stuck = new(ReferenceEqualityComparer.Instance);
			// The enemies in the open that shut someone's only way, as of this
			// turn.
			public readonly HashSet<Tile> barriers = new(ReferenceEqualityComparer.Instance);
			// Our cities when last looked at.
			public readonly HashSet<City> ours = new();
			// How many cities each civ had not long ago: a peak that wears off
			// by one in seventy a turn.
			public readonly Dictionary<Player, float> peak = new();
			public int peakTurn = -1;
			// How strong each rival's army was in the last turns.
			public readonly List<(int turn, Dictionary<Player, float> strength)> armies = new();
			// The cities of each civ's that we could take on the first day of a
			// war, and as of when (see AtOnce).
			public readonly Dictionary<Player, (int turn, int cities)> firstDays = new();
			// The ways to the enemy (see ConquestWays.cs), as of this turn and
			// from these cities.
			public readonly Dictionary<Gait, Ways> ways = new();
			// The same from one of our cities alone.
			public readonly Dictionary<(Gait, City), Ways> campWays = new();
			public int waysTurn = -99;
			// From where our soldiers come (see Supply).
			public Ways supplied;
			public int suppliedTurn = -99;
			// How far each of our cities is from the front (see WalkToFront).
			public Dictionary<City, float> walks;
			public int walksTurn = -99;
			public List<Player> walksFoes = new();
			// The Great Library, as of this turn (see ConquestLibrary.cs).
			public (Building wonder, City city, int techs) library;
			// What a golden age would bring, as of this turn.
			public float golden;
			public int goldenTurn = -99;
			public int libraryTurn = -99;
			// The cities whose land holds resources we lack (see GoodsWeLack).
			public int goodsTurn = -99;
			public readonly Dictionary<City, int> goods = new();
			public readonly HashSet<City> waysFrom = new();

			// At sea (see ConquestSea.cs): the convoys, the empty ships on
			// their way home, the ships still wanted and the cities that can
			// build them, the one to build a scout, and the turn we last
			// looked for somewhere to sail to.
			public readonly List<Convoy> convoys = new();
			public readonly List<MapUnit> homing = new();
			public int shipsWanted;
			public UnitPrototype ship;
			public int shipTurn = -1;
			public readonly HashSet<City> shipyards = new();
			public City scoutPort;
			public int lookedOverseas = -99;

			public War WarOn(Player enemy) => wars.Find(w => w.enemy == enemy);
		}

		private static readonly ConditionalWeakTable<Player, State> states = new();
		// The units that have attacked this turn: a refused order isn't
		// repeated for ever.
		private static readonly HashSet<MapUnit> tried = new();

		private static int Turn => EngineStorage.gameData.turn;

		// The civ we first went to war to conquer, or mean to.
		public static Player Victim(Player player) => On(player) && states.TryGetValue(player, out State s) ? s.wars.FirstOrDefault()?.enemy : null;
		// The cities its soldiers gather in for the next attack.
		public static List<City> Fronts(Player player) => On(player) && states.TryGetValue(player, out State s) ? s.front.Values.Where(c => c.owner == player).ToList() : [];

		// Its soldiers in the field, or on their way.
		public static int ArmyOf(Player player) => On(player) && states.TryGetValue(player, out State s) ? s.pool.Count + s.stacks.Sum(k => k.units.Count) : 0;

		public static bool IsVictim(Player player, Player other) => other != null && On(player) && states.TryGetValue(player, out State s) && s.WarOn(other) != null;

		// The city most of the soldiers gather in, or null.
		public static City StagingCity(Player player) => On(player) && states.TryGetValue(player, out State s) && s.pool.Count > 0
			? s.rally.GetValueOrDefault((s.pool.GroupBy(u => u.location?.continent ?? -1).MaxBy(g => g.Count()).Key, false)) : null;

		// For the ladder's logs: what the unit was about.
		internal static string ErrandOf(MapUnit unit) {
			if (unit.owner == null || !states.TryGetValue(unit.owner, out State s)) {
				return null;
			}
			Stack k = s.stacks.Find(x => x.units.Contains(unit));
			return k != null ? $"{k.phase} {k.units.Count}" : s.pool.Contains(unit) ? "Pool" : s.convoys.Exists(c => c.units.Contains(unit)) ? "Convoy" : null;
		}

		// And where it was going: to its stack, or to where the idle gather.
		internal static Tile GoalOf(MapUnit unit) {
			if (unit.owner == null || !states.TryGetValue(unit.owner, out State s)) {
				return null;
			}
			Stack k = s.stacks.Find(x => x.units.Contains(unit));
			return k != null ? k.at : s.pool.Contains(unit) && unit.location != null ? s.rally.GetValueOrDefault((unit.location.continent, unit.unitType.isWheeled))?.location : null;
		}

		// Likewise, how many of its attackers, siege engines and defenders are
		// where: with the stacks, in the pool (hurt, at home or on their way),
		// or on no errand of ours.
		internal static Dictionary<string, string> Whereabouts(Player player) {
			Dictionary<string, List<MapUnit>> found = new();
			void Put(string where, MapUnit u) {
				if (!found.TryGetValue(where, out List<MapUnit> list)) {
					found[where] = list = new();
				}
				list.Add(u);
			}
			states.TryGetValue(player, out State s);
			HashSet<int> lands = s == null ? [] : Targets(s, player).Select(c => c.location.continent).ToHashSet();
			// Why it isn't with us.
			string Reason(MapUnit u) => Garrisons.HasPost(u) ? "post" : u.location == null || u.IsLoaded() ? "none" : !lands.Contains(u.location.continent) ? "noTarget"
				: u.location.cityAtTile?.owner == player && Guards(player, u.location, u) < 1 ? "alone" : u.currentAI is null ? "new" : u.currentAI.GetType().Name;
			foreach (MapUnit u in player.units.Where(u => u.IsLandUnit() && (IsFighter(u) || IsGun(u) || IsEscort(u)))) {
				Stack k = s?.stacks.Find(x => x.units.Contains(u));
				Convoy c = s?.convoys.Find(x => x.units.Contains(u));
				Put(k != null ? k.phase.ToString() : c != null ? c.sailing ? "Sea" : "Port" : s == null || !s.pool.Contains(u) ? Reason(u) : Health(u) < ReadyHealth(player) ? "hurt" : u.location?.cityAtTile?.owner == player ? "home" : "coming", u);
			}
			return found.ToDictionary(kv => kv.Key, kv => $"{kv.Value.Count(IsFighter)}/{kv.Value.Count(IsGun)}/{kv.Value.Count(IsEscort)}");
		}

		// And the civs it is out to conquer.
		internal static string Victims(Player player) => states.TryGetValue(player, out State s) ? string.Join(", ", s.wars.Select(w => w.enemy.civilization.name + (w.atWar ? "" : "?"))) : "";

		public static async Task PlayTurn(Player player, GameData gameData) {
			if (!On(player) || player.cities.Count == 0) {
				return;
			}
			AIFogOfWar.Refresh(player);
			State s = states.GetOrCreateValue(player);
			bombardment = (float)AdvancedTuning.Get(player, ShotsKnob);
			tried.Clear();
			s.barriers.Clear();
			(s.watched, s.watch) = (s.watch, new());
			Danger.Refresh(player);
			foreach (List<MapUnit> units in s.stacks.Select(k => k.units).Append(s.pool).Concat(s.convoys.SelectMany(c => new[] { c.units, c.ships }))) {
				units.RemoveAll(u => !PlayerAI.IsStillOurs(u, player) || u.currentAI is not WarCampaign.MemberAI);
			}
			Look(s, player, gameData);
			CountCities(s, player);
			ReviewWars(s, player, gameData);
			if (Sails(player)) {
				Scout(s, player);
			}
			await RaiseArmies(s, player);
			await Intercept(s, player);
			List<City> targets = Targets(s, player);
			if (targets.Count == 0 && s.stacks.Count == 0) {
				s.pool.ForEach(Release);
				s.pool.Clear();
				int fighters = player.units.Count(u => IsFighter(u) && CanJoin(player, u));
				CountIdle(s, fighters, fighters);
				PlanRearming(s, player);
				await WalkToArms(s, player);
			} else {
				Recruit(s, player, targets);
				// Those in the field first: their siege engines soften cities
				// for the strikes.
				List<Stack> gathering = s.stacks.Where(k => k.phase == Phase.Muster).ToList();
				foreach (Stack k in s.stacks.Except(gathering).ToList()) {
					await EngineStorage.YieldIfFrameBudgetSpent();
					// Two before the same city become one.
					if (s.stacks.Contains(k)) {
						await Play(s, k, player);
					}
				}
				PlanRearming(s, player);
				await StrikeOut(s, player);
				await Hunt(s, player);
				foreach (Stack k in gathering.Where(s.stacks.Contains)) {
					await EngineStorage.YieldIfFrameBudgetSpent();
					await Play(s, k, player);
				}
				LeaveGuards(s, player);
				await SendOut(s, player);
				// A leader who arose today doesn't spend the night in the open.
				await RaiseArmies(s, player);
				await Watch(s, player);
				await Wait(s, player);
				await Breach(s, player);
				s.stacks.RemoveAll(k => k.units.Count == 0);
			}
			await PlaySea(s, player, targets);
			await SpareArmies(s, player);
			await CoverGuns(s, player);
			await ParkGuns(s, player);
		}

		// Notes the cities lost to those we fight.
		private static void CountCities(State s, Player us) {
			foreach (City c in s.ours) {
				if (c.owner != us) {
					s.WarOn(c.owner)?.losses.Add((Turn, c.residents.Count));
				}
			}
			s.ours.Clear();
			s.ours.UnionWith(us.cities);
			if (s.peakTurn != Turn) {
				s.peakTurn = Turn;
				foreach (Player p in EngineStorage.gameData.players) {
					s.peak[p] = Math.Max(p.cities.Count, s.peak.GetValueOrDefault(p) * .985f);
				}
			}
		}

		////////////////////////////////////////////////////////////////////
		// What we know of them

		// Remembers the garrisons in sight.
		private static void Look(State s, Player us, GameData gameData) {
			foreach (City gone in s.seen.Keys.Where(c => c.owner == us || c.location?.cityAtTile != c).ToList()) {
				s.seen.Remove(gone);
			}
			foreach (Player p in gameData.players) {
				if (p == us || p.IsIndependent) {
					continue;
				}
				foreach (City c in p.cities) {
					if (AIFogOfWar.KnowsTile(us, c.location) && AIFogOfWar.SeesUnitsOn(us, c.location)) {
						s.seen[c] = (gameData.turn, DefendersIn(us, c));
					}
				}
			}
		}

		private static List<Defender> DefendersIn(Player us, City city) {
			double place = PreyWar.DefenceFactor(city) + Fortified;
			return city.location.unitsOnTile.Where(u => u.owner != us && !u.IsLoaded() && u.CanDefendOnLand() && u.CombatBaseStrength(CombatRole.Defense) > 0)
				.Select(u => new Defender((float)(u.CombatBaseStrength(CombatRole.Defense) * place), Math.Max(1, u.CompositeHitPoints()))).ToList();
		}

		// The fortified bonus (Civilopedia GCON_Terrain_Combat: "Fortified
		// Units +25%"), added to the others.
		private const float Fortified = .25f;
		// How long a garrison we saw is taken to be as it was.
		private const int MemoryTurns = 12;

		// The garrison we'd meet: as we saw it, or a guess by what we have
		// seen of the civ's other cities.
		private static List<Defender> GarrisonOf(State s, Player us, City city) {
			if (s.seen.TryGetValue(city, out var memory) && Turn - memory.turn <= MemoryTurns) {
				return memory.defenders;
			}
			List<(int turn, List<Defender> defenders)> others = s.seen.Where(kv => kv.Key.owner == city.owner && Turn - kv.Value.turn <= 40).Select(kv => kv.Value).ToList();
			double count = others.Count >= 2 ? Math.Max(1, others.Average(o => o.defenders.Count)) : Turn < 150 ? 1.6 : 2.2;
			if (city.IsCapital()) {
				count += 1;
			}
			float strength = Empire.BestDefence(EngineStorage.gameData, city.owner);
			// Few hold their cities with their newest units.
			List<Defender> known = others.SelectMany(o => o.defenders).ToList();
			float place = (float)PreyWar.DefenceFactor(city) + Fortified;
			strength *= place;
			if (known.Count >= 3) {
				strength = (strength + 2 * known.Average(d => d.strength)) / 3;
			}
			return Enumerable.Repeat(new Defender(strength, 3), (int)Math.Ceiling(count - .25)).ToList();
		}

		// The cities of theirs our land units can march on: known, on a
		// landmass where we have a city, and not found out of reach of late.
		private static List<City> Within(Player us, Player them) {
			HashSet<int> ours = us.cities.Select(c => c.location.continent).ToHashSet();
			State s = states.GetOrCreateValue(us);
			return them.cities.Where(c => ours.Contains(c.location.continent) && AIFogOfWar.KnowsTile(us, c.location)
				&& !(s.noWayUntil.TryGetValue(c, out int until) && Turn < until)).ToList();
		}

		// Those to take now: the victims', and those near us of anyone else at
		// war with us.
		private const int NearDistance = 8;

		private static List<City> Targets(State s, Player us) {
			List<City> targets = new();
			foreach (Player p in EngineStorage.gameData.players) {
				if (p == us || p.IsIndependent || p.defeated) {
					continue;
				}
				if (s.WarOn(p) != null) {
					targets.AddRange(Within(us, p).Where(c => Distance(us, c) <= MaxDistance));
				} else if (AtWar(us, p)) {
					targets.AddRange(Within(us, p).Where(c => Distance(us, c) <= NearDistance));
				}
			}
			return targets;
		}

		////////////////////////////////////////////////////////////////////
		// Forces

		private static bool IsFighter(MapUnit u) => u.IsLandUnit() && !u.IsLeader() && !u.IsNuclearWeapon() && u.CanAttack()
			&& (u.IsArmy() ? u.PassengerCount() > 0 : Empire.IsAttacker(u.unitType) || IsWeakHerald(u));
		private static bool IsGun(MapUnit u) => !u.IsArmy() && !u.IsNuclearWeapon() && Empire.IsSiege(u.unitType);
		private static bool IsEscort(MapUnit u) => !u.IsArmy() && !u.IsLeader() && Empire.IsDefender(u.unitType) && u.unitType.defense > 1;

		private static float Health(MapUnit u) => u.CompositeHitPoints() / (float)Math.Max(1, u.CompositeMaxHitPoints());

		// The hits an attacker can expect to deal before it dies: it wins each
		// round with some chance, and dies after losing as many as it has hit
		// points.
		private static float Hits(float attack, int hp, float defence) {
			float round = attack / (attack + Math.Max(.1f, defence));
			return Math.Min(10, hp * round / (1 - round));
		}

		private static float GunHits(UnitPrototype gun, float defence) => gun.bombard / (gun.bombard + Math.Max(.1f, defence)) * Math.Max(1, gun.rateOfFire);

		// The turns of bombardment counted on before the assault. A unit in a
		// city heals two hit points a turn, all of them where there are
		// Barracks (see MapUnit.HealRateAt), so only what is fired on the day
		// of the assault counts, whatever was fired before.
		public const string ShotsKnob = "SiegeDays";
		private static float bombardment = 1.5f;
		private static bool OneDay => bombardment < 1.25f;
		// The same for a siege that has begun, or is about to.
		private static float LongBombardment => OneDay ? bombardment : 2.5f;

		// The garrison a turn later.
		private static List<Defender> Healed(List<Defender> garrison) => !OneDay ? garrison
			: garrison.Select(d => d with { hp = Math.Max(d.hp, Math.Min(3, d.hp + 2)) }).ToList();

		// How many times over the units can expect to clear the garrison: the
		// hits they'd deal over its hit points, after a bombardment that leaves
		// each defender at least one.
		private static float Odds(IEnumerable<MapUnit> units, List<Defender> garrison, float shots = -1) {
			if (garrison.Count == 0) {
				return 10;
			}
			if (shots < 0) {
				shots = bombardment;
			}
			float defence = garrison.Average(d => d.strength), hits = 0, guns = 0;
			foreach (MapUnit u in units) {
				if (IsGun(u)) {
					guns += GunHits(u.unitType, defence);
				} else if (IsFighter(u)) {
					hits += Hits((float)u.CombatBaseStrength(CombatRole.Attack), Math.Max(1, u.CompositeHitPoints()), defence);
				}
			}
			float hp = garrison.Sum(d => d.hp);
			hp -= Math.Min(garrison.Sum(d => d.hp - 1), guns * shots);
			return hits / hp;
		}

		// The best attacker our cities can build now for its shields, and
		// whether we can build siege engines.
		private static (UnitPrototype attacker, UnitPrototype gun) Arms(Player us) {
			Empire empire = Empire.Of(us);
			UnitPrototype attacker = null, gun = null;
			foreach (CityFacts c in empire.cities.OrderByDescending(c => c.shields).Take(4)) {
				foreach (IProducible option in c.city.ListProductionOptions(empire.gameData)) {
					if (option is not UnitPrototype u || u.populationCost > 0) {
						continue;
					}
					if (Empire.IsSiege(u)) {
						if (gun == null || u.bombard > gun.bombard) {
							gun = u;
						}
					} else if (Empire.IsAttacker(u) && (attacker == null || WarPlanner.AttackerWorth(empire, u) > WarPlanner.AttackerWorth(empire, attacker))) {
						attacker = u;
					}
				}
			}
			return (attacker, gun);
		}

		// Our cities to each of theirs we mean to be able to attack at once.
		private const float CitiesATarget = 3.5f;

		// How big an army the war takes, for the cities to build (see
		// BuildPlanner): enough to clear the nearest of the victims' cities,
		// and then of their neighbours', more of them the bigger we are.
		public static WarPlanner.Needs NeedsOf(Empire empire) {
			Player us = empire.player;
			State s = states.GetOrCreateValue(us);
			int cities = empire.cities.Count;
			List<Player> foes = Foes(s, us);
			s.arming = foes.FirstOrDefault();
			WarPlanner.Urgency urgency = empire.atWar ? WarPlanner.Urgency.War : foes.Count > 0 ? WarPlanner.Urgency.Preparing : WarPlanner.Urgency.Peace;
			if (foes.Count == 0) {
				return new WarPlanner.Needs(urgency, empire.atWar ? 4 + cities / 3 : cities / 4, 0, 0, empire.atWar ? 1.4f : .8f);
			}
			(UnitPrototype attacker, UnitPrototype gun) = Arms(us);
			List<City> next = EngineStorage.gameData.players.Where(p => p != us && !p.IsIndependent && !p.defeated).SelectMany(p => Within(us, p))
				.Select(c => (city: c, distance: Distance(us, c))).Where(x => x.distance <= MaxDistance).OrderBy(x => x.distance + (foes.Contains(x.city.owner) ? 0 : MaxDistance))
				.Select(x => x.city).Take(Math.Max(2, (int)Math.Ceiling(cities / CitiesATarget))).ToList();
			// And of those overseas, if we mean to sail.
			int more = Math.Max(2, (int)Math.Ceiling(cities / CitiesATarget)) - next.Count;
			if (more > 0 && Sails(us) && (s.convoys.Count > 0 || s.stacks.Count > 0 || foes.Exists(p => IsOverseas(us, p))) && BestShip(s, us) != null) {
				HashSet<int> reached = SeaRoutes.ReachableLandmasses(us), ours = us.cities.Select(c => c.location.continent).ToHashSet();
				next.AddRange(EngineStorage.gameData.players.Where(p => p != us && !p.IsIndependent && !p.defeated).SelectMany(p => p.cities)
					.Where(c => !ours.Contains(c.location.continent) && reached.Contains(c.location.continent) && AIFogOfWar.KnowsTile(us, c.location))
					.OrderBy(c => s.WarOn(c.owner) != null ? 0 : 1).ThenBy(c => c.residents.Count).Take(more));
			}
			float attackers = 0, hits = 0, defence = 0, train = 0;
			bool trains = attacker != null && gun != null && AdvancedTuning.Get(us, TrainKnob) > 0;
			foreach (City c in next) {
				List<Defender> garrison = GarrisonOf(s, us, c);
				float hp = garrison.Sum(d => d.hp), strength = garrison.Count == 0 ? 0 : garrison.Average(d => d.strength);
				float each = attacker == null ? 1.5f : Hits(attacker.attack, 3 + attacker.hpBonus, strength);
				if (trains && garrison.Count > 0 && BySiege(us, attacker, gun, garrison.Count, hp, strength) is (float guns_, float men) and { guns_: > 0 }) {
					train += guns_;
					attackers += Math.Max(2, men);
					continue;
				}
				attackers += Math.Max(2, 1.2f * hp / Math.Max(.5f, each));
				hits += hp;
				defence += strength / Math.Max(1, next.Count);
			}
			float size = (float)AdvancedTuning.Get(us, ArmySizeKnob), gunShare = (float)AdvancedTuning.Get(us, GunShareKnob);
			int fighters = Math.Max(6, (int)Math.Ceiling(size * attackers));
			// And enough to be clearly stronger than each of them.
			if (attacker != null) {
				bool byArmy = ByArmy(us);
				float edge = byArmy ? (float)AdvancedTuning.Get(us, ArmyEdgeKnob) * 1.15f : (float)AdvancedTuning.Get(us, ForceKnob);
				float missing = foes.Max(p => edge * MightOf(us, p)) - us.CalculateMilitaryStrength();
				int more_ = (int)Math.Ceiling(missing / StrengthOf(attacker));
				fighters = Math.Max(fighters, byArmy ? us.units.Count(IsFighter) + more_ : Math.Min(2 * fighters, us.units.Count(IsFighter) + more_));
			}
			// Two of each defender's three hit points, over two turns.
			int guns = gun == null ? 0 : Math.Clamp((int)Math.Ceiling(gunShare * size * hits * 2 / 3 / 2 / GunHits(gun, defence)), 3, 3 + (int)(gunShare * fighters * 2 / 3));
			guns += (int)Math.Ceiling(train * AdvancedTuning.Get(us, TrainKnob));
			if (gun != null && gun.bombardRange > 1 && AdvancedTuning.Get(us, BatteryKnob) >= .5) {
				// Enough of those that fire over two tiles for a city or two a
				// turn, whatever older ones there are.
				guns = Math.Max(guns, Math.Clamp(cities / 3, LeastBattery, MostBattery)) + us.units.Count(u => IsGun(u) && u.unitType.bombardRange < 2);
			}
			int escorts = empire.turn < 80 ? 1 : 1 + (int)((fighters + guns) * EscortShare(us));
			// (A war that is long in coming leaves time to build Factories first.)
			float patient = s.nextIsFar && !empire.atWar && foes.TrueForAll(p => p == s.next) ? (float)AdvancedTuning.Get(us, FarArmsKnob) : 1;
			return new WarPlanner.Needs(urgency, fighters, guns, escorts, (float)AdvancedTuning.Get(us, ArmyWorthKnob) * Early(us, empire.turn) * patient);
		}

		private const int LeastBattery = 8, MostBattery = 24;

		public const string TrainKnob = "SiegeTrain";
		// The share of a siege engine's shields that a siege wears off: it
		// goes on to the next city, if no one catches it in the open.
		private const float GunWear = .12f;

		// The siege engines that would wear a garrison down in a turn and the
		// attackers it then takes, if that costs fewer shields than attackers
		// alone: none, if not. (Cavalry won 11% of their attacks on Infantry
		// with all its hit points, 30% on hurt ones and 71% on those with one
		// left; measured with tools/ai-ladder.)
		private static (float guns_, float men) BySiege(Player us, UnitPrototype attacker, UnitPrototype gun, int defenders, float hp, float strength) {
			float price = us.ShieldCost(attacker) * (attacker.movement > 1 ? .6f : 1);
			float alone = hp / Math.Max(.1f, Hits(attacker.attack, 3 + attacker.hpBonus, strength)) * price;
			float win = Math.Max(.05f, Empire.ChanceToWin(attacker.attack, 3 + attacker.hpBonus, strength, 1));
			float guns = 1.2f * Math.Max(0, hp - defenders) / Math.Max(.05f, GunHits(gun, strength));
			float together = defenders * (1 - win) / win * price + guns * us.ShieldCost(gun) * GunWear;
			return together < alone ? (guns, 1.3f * defenders / win) : (0, 0);
		}

		// How many times more the army is worth in the turns when the near land
		// is settled and the rivals still hold a city with one or two
		// Spearmen: 1.7 of them at turn 100, 2.6 at 150 and 3.4 at 200, on
		// Emperor (measured with tools/ai-ladder).
		private const int EarlyFrom = 95, EarlyTo = 140, EarlyOver = 170;

		private static float Early(Player us, int turn) {
			float early = turn < EarlyFrom ? 0 : Math.Clamp((EarlyOver - turn) / (float)(EarlyOver - EarlyTo), 0, 1);
			return 1 + early * ((float)AdvancedTuning.Get(us, EarlyArmyKnob) - 1);
		}

		////////////////////////////////////////////////////////////////////
		// Whom to fight

		private static bool MayFight(Player us, Player them) => WarCampaign.CanFight(us, them) && !Pacts.HasDeal(us, them, DealSubType.MutualProtectionPact)
			&& (AtWar(us, them) || !Broker.Allied(EngineStorage.gameData, us, them) && !Broker.Owes(us, them));

		// For the logs.
		private static string WhyNoFight(Player us, Player them) {
			GameData gameData = EngineStorage.gameData;
			return Pacts.HasDeal(us, them, DealSubType.MutualProtectionPact) ? "a protection pact"
				: Broker.Allied(gameData, us, them) ? "our ally"
				: Broker.Owes(us, them) ? "we owe it gold"
				: gameData.AreInLockedPeace(us, them) ? "locked peace" : StockWarPlotting.InPeaceCooldown(gameData, us, them) ? "peace made lately" : "can't fight it";
		}

		// The turns after which a civ we haven't gone to war with yet is
		// chosen again.
		private const int ChoiceTurns = 10;
		// The turns much of the army must have had nothing to attack before we
		// take on another civ.
		private const int IdleTurns = 3;
		// The most idle turns that are held against a demanded edge.
		private const int MostIdle = 60;

		private static void ReviewWars(State s, Player us, GameData gameData) {
			Player before = null;
			foreach (War w in s.wars.ToList()) {
				bool atWar = AtWar(us, w.enemy);
				if (atWar && !w.atWar) {
					w.atWar = true;
					w.lastGain = w.since = Turn;
				}
				bool peaceMade = w.atWar && !atWar;
				bool stuck = atWar && (Resolute(us) ? IsHopeless(us, w)
					: Turn - w.lastGain > AdvancedTuning.Get(us, GiveUpKnob) || w.losses.Count(x => Turn - x.turn < BalanceTurns) >= w.gains.Count(x => Turn - x.turn < BalanceTurns) + 3);
				if (peaceMade || stuck) {
					s.barredUntil[w.enemy] = Turn + (Resolute(us) ? ShortBar : peaceMade ? 20 : BarTurns);
				}
				bool marching = s.stacks.Exists(k => k.enemy == w.enemy && k.phase is Phase.March or Phase.Siege) || s.convoys.Exists(c => c.enemy == w.enemy);
				bool over = w.enemy.defeated || peaceMade || stuck || !MayFight(us, w.enemy) || (!marching && Within(us, w.enemy).Count == 0);
				if (over) {
					log.Information("{Player} is done with {Victim}: {Why}", us, w.enemy, w.enemy.defeated ? "defeated" : peaceMade ? "peace"
						: stuck ? $"stuck, last gain {Turn - w.lastGain} turns ago, won {w.gains.Count(x => Turn - x.turn < BalanceTurns)} and lost {w.losses.Count(x => Turn - x.turn < BalanceTurns)} lately"
						: !MayFight(us, w.enemy) ? "a pact" : "out of reach");
				} else if (atWar || marching || Turn - w.chosen < ChoiceTurns) {
					continue;
				} else {
					before = w.enemy;
				}
				s.wars.Remove(w);
				foreach (Stack k in s.stacks.Where(k => k.enemy == w.enemy).ToList()) {
					Dissolve(s, k);
				}
			}
			(UnitPrototype attacker, UnitPrototype gun) = Arms(us);
			WatchArmies(s, us);
			LookAhead(s, us, gameData, attacker, gun);
			bool enough = s.wars.Count(w => KeepsBusy(us, w)) >= Math.Max(1, (int)(us.cities.Count / AdvancedTuning.Get(us, CitiesAWarKnob))) && AdvancedTuning.Get(us, IdleWarKnob) < .5;
			if (Turn < (int)AdvancedTuning.Get(us, FirstWarKnob) || s.wars.Count >= MaxWars || enough || (s.wars.Count > 0 && s.idle < IdleTurns)) {
				return;
			}
			Player best = null;
			float bestScore = 0;
			foreach (Player p in gameData.players) {
				if (p == us || p.IsIndependent || p.defeated || p.cities.Count == 0 || s.WarOn(p) != null || !MayFight(us, p)
						|| (s.barredUntil.TryGetValue(p, out int until) && Turn < until) || OutOfReach(s, us, p, attacker) && AtOnce(s, us, p) == 0) {
					if (p != us && !p.IsIndependent && !p.defeated && s.WarOn(p) == null) {
						log.Debug("{Player} passes over {Other}: {Why}", us, p, !MayFight(us, p) ? WhyNoFight(us, p) : OutOfReach(s, us, p, attacker) ? $"too strong ({Edge(us, p):0.00}, army {Force(us, p):0.00}, {TurnsToArm(s, us, p, attacker):0} turns to arm)"
							: $"left alone until {s.barredUntil.GetValueOrDefault(p)}");
					}
					continue;
				}
				float score = VictimScore(s, us, p, attacker, gun) * (p == before ? 1.3f : 1) * (AtWar(us, p) ? 1.6f : 1);
				if (AtOnce(s, us, p) is int day and > 0) {
					log.Debug("{Player} could take {Count} cities of {Other} on the first day", us, day, p);
					score *= 1 + .15f * day;
				}
				log.Debug("{Player} rates {Other} {Score:0.000}, {Count} cities in reach, {Near:0.0} turns from us and {Full:0.0} for our soldiers, army {Force:0.00}, {Turns:0} turns to arm", us, p, score, Within(us, p).Count,
					Within(us, p).Select(c => Distance(us, c)).DefaultIfEmpty(99).Min(), Within(us, p).Select(c => FullDistance(us, c)).DefaultIfEmpty(99).Average(), Force(us, p), TurnsToArm(s, us, p, attacker));
				if (score > bestScore) {
					(best, bestScore) = (p, score);
				}
			}
			if (best == null) {
				return;
			}
			if (best != before) {
				log.Information("{Player} means to conquer {Victim} ({Score:0.00}){Too}", us, best, bestScore, s.wars.Count > 0 ? ", too" : "");
			}
			s.wars.Add(new War { enemy = best, chosen = Turn, atWar = AtWar(us, best), lastGain = Turn, since = Turn });
			s.idle = 0;
		}

		// Whether the war keeps us from another: not with little left to take in it.
		internal static bool KeepsBusy(Player us, War w) => !w.atWar || Within(us, w.enemy).Count > AdvancedTuning.GetInt(us, FewCitiesKnob);

		// Whether a war goes on while it can be won, and the next one is made
		// ready before it ends (see IsHopeless and LookAhead).
		private static bool Resolute(Player us) => AdvancedTuning.Get(us, ResolveKnob) >= .5;

		// The turns for which a civ is left alone then.
		private const int ShortBar = 12;
		// The turns a war is given before the cities lost in it are weighed:
		// the enemy's soldiers come all at once in the first.
		private const int FirstTurns = 10;

		// How much bigger and stronger we are than another civ, as anyone can
		// tell from the map and the histograph: by citizens and soldiers.
		private static float UpperHand(Player us, Player them) {
			float citizens = us.cities.Sum(c => c.residents.Count) / Math.Max(1, CitizensOf(us, them));
			return (float)Math.Sqrt(citizens * Math.Max(1, us.CalculateMilitaryStrength()) / Math.Max(1, MightOf(us, them)));
		}

		// How much better placed than another civ we are for a war that lasts:
		// more people to make soldiers, and more techs to make them better.
		private static float Edge(Player us, Player them) {
			float citizens = us.cities.Sum(c => c.residents.Count) / Math.Max(1, CitizensOf(us, them));
			return citizens * (float)Math.Pow(1.05, us.knownTechs.Count - them.knownTechs.Count);
		}

		// Whether it is no civ to pick a war with. (Of 227 wars we began against
		// Emperor's AIs before turn 300, the 60 with an edge under 1.2 lost us more
		// cities than they brought, and the others brought four or five each,
		// whatever else spoke for or against them; measured with tools/ai-ladder.)
		private static bool TooStrong(Player us, Player them, bool abroad = false) => ByArmy(us) ? Force(us, them, abroad) < EdgeOver(us, them) : Edge(us, them) < AdvancedTuning.Get(us, EdgeKnob);

		// Whether we would rather have it on our side for now.
		public static bool IsTooStrong(Player us, Player them) => On(us) && TooStrong(us, them);

		// Our army beside theirs, as the military adviser reckons it.
		private static float Force(Player us, Player them, bool abroad = false) => Math.Max(1, us.CalculateMilitaryStrength()) / Math.Max(1, MightOf(us, them, abroad));

		// Whether our army is too weak beside theirs to begin a war, or go on
		// with one. (With less than 1.3 times a victim's army we lost as many
		// cities to it as we took over the next twenty turns, with less than .7
		// times five more; measured with tools/ai-ladder.)
		private static bool Outmatched(Player us, Player them) => Force(us, them) < (ByArmy(us) ? .95f * EdgeOver(us, them) : AdvancedTuning.Get(us, ForceKnob));

		// Whether to give a war up: it brings nothing for long, or costs a civ
		// no stronger than the enemy more of its people than it brings. One
		// that is stronger can afford to trade city for city, and the enemy
		// can't.
		internal static bool IsHopeless(Player us, War w) {
			float upperHand = UpperHand(us, w.enemy);
			if (Turn - w.lastGain > AdvancedTuning.Get(us, GiveUpKnob) * Math.Clamp(upperHand, 1, 3)) {
				return true;
			}
			// (Three more for each city: its land.)
			int Lately(List<(int turn, int size)> cities) => cities.Where(x => Turn - x.turn < BalanceTurns).Sum(x => x.size + 3);
			return upperHand < 1.1f && Turn - w.since >= FirstTurns && Lately(w.losses) >= Lately(w.gains) + 20;
		}

		// Whom to turn on once little is left to take in the wars we fight. We
		// sign nothing that would keep us from it: an army with nobody to
		// attack for the twenty turns of an alliance is twenty turns lost.
		private static void LookAhead(State s, Player us, GameData gameData, UnitPrototype attacker, UnitPrototype gun) {
			Player before = s.next, later = null;
			s.next = null;
			s.nextIsFar = false;
			if (s.wars.Exists(w => w.atWar)) {
				s.lastAtWar = Turn;
			}
			if (!Resolute(us) || s.wars.Sum(w => Within(us, w.enemy).Count(c => Distance(us, c) <= MaxDistance)) > Math.Max(4, us.cities.Count / 5)) {
				return;
			}
			bool races = Races(us), bored = IsBored(s, us);
			float best = 0, bestLater = 0;
			foreach (Player p in gameData.players) {
				bool near = p != us && Within(us, p).Count > 0;
				if (p == us || p.IsIndependent || p.defeated || s.WarOn(p) != null || !near && !(races && IsOverseas(us, p))) {
					continue;
				}
				bool soon = near && !OutOfReach(s, us, p, attacker);
				if (!soon && !races && !(bored && TurnsToArm(s, us, p, attacker) <= LongBuildUp)) {
					continue;
				}
				// One whose land we can't get to, because of whom else stands
				// in the way, only if there is no other.
				float score = (near ? VictimScore(s, us, p, attacker, gun) : OverseasScore(s, us, p, attacker)) + .0001f * UpperHand(us, p);
				// We need the soldiers against one that attacks us anyway.
				if (races && AtWar(us, p)) {
					score *= 1.6f;
				}
				if (soon && score > best) {
					(s.next, best) = (p, score);
				} else if (!soon && (p == before ? 1.3f : 1) * score > bestLater) {
					(later, bestLater) = (p, (p == before ? 1.3f : 1) * score);
				}
			}
			// Else the one we have to become a match for in the end.
			s.nextIsFar = s.next == null && later != null;
			s.next ??= later;
			if (s.next != null && s.next != before) {
				log.Information("{Player} arms against {Other} next, army {Force:0.00}, {Turns:0} turns to arm, {Missing:0} cities short of domination", us, s.next, Force(us, s.next), TurnsToArm(s, us, s.next, attacker), CitiesToDominate(us));
			}
		}

		// Whether we mean to turn on them soon.
		public static bool IsNext(Player us, Player them) => them != null && On(us) && states.TryGetValue(us, out State s) && s.next == them;

		// What a civ's nearer cities are worth over the shields they would
		// cost us, or 0 if we have nothing to take them with.
		private static float VictimScore(State s, Player us, Player them, UnitPrototype attacker, UnitPrototype gun) {
			if (attacker == null) {
				return 0;
			}
			if (ByArmy(us)) {
				return CitiesToWin(s, us, them, attacker);
			}
			List<(City city, float distance)> near = Within(us, them).Select(c => (c, Distance(us, c))).OrderBy(x => x.Item2).Take(6).ToList();
			if (near.Count == 0 || near[0].distance > MaxDistance) {
				log.Debug("{Player} finds {Other} too far: {Cities}", us, them, string.Join("; ", near.Select(x => $"{x.city.name} {x.distance:0} turns")));
				return 0;
			}
			float worth = 0, cost = 0;
			foreach ((City city, float distance) in near) {
				List<Defender> garrison = GarrisonOf(s, us, city);
				float defence = garrison.Count == 0 ? 1 : garrison.Average(d => d.strength);
				float each = Hits(attacker.attack, 3 + attacker.hpBonus, defence);
				if (each < (gun != null ? .9f : 1.4f)) {
					continue;
				}
				float near_ = 1 / (1 + distance / 8f);
				worth += (2 + city.residents.Count) * near_;
				// Attackers lost clearing it, and the time they take.
				cost += (12 + garrison.Sum(d => d.hp) / each * us.ShieldCost(attacker) * (gun != null ? .7f : 1)) * near_;
			}
			if (cost <= 0) {
				log.Debug("{Player} has no {Attacker} (guns {Gun}) for any city of {Other}: {Cities}", us, attacker.name, gun?.name, them, string.Join("; ", near.Select(x => $"{x.city.name} size {x.city.residents.Count} {x.distance:0} turns, garrison {string.Join(" ", GarrisonOf(s, us, x.city).Select(d => $"{d.strength:0.0}x{d.hp}"))}")));
				return 0;
			}
			float ours = Math.Max(1, us.CalculateMilitaryStrength()), theirs = Math.Max(1, MightOf(us, them));
			// One that is losing its cities to others is easy prey, and what we
			// don't take of it makes them bigger.
			float falling = Math.Max(0, 1 - them.cities.Count / Math.Max(1, s.peak.GetValueOrDefault(them)));
			return worth / cost * (float)Math.Pow(Math.Clamp(ours / theirs, .3f, 1.5f), AdvancedTuning.Get(us, WeakPreyKnob))
				* (1 + falling * (float)AdvancedTuning.Get(us, VultureKnob)) * Nearness(us, near) * near.Average(x => HomeWeight(us, x.city));
		}

		// The turns' march from which a city is out of reach.
		private const int MaxDistance = 16;

		////////////////////////////////////////////////////////////////////
		// Stacks

		private static void Release(MapUnit u) {
			if (u.currentAI is WarCampaign.MemberAI) {
				u.currentAI = null;
			}
			u.Wake();
		}

		private static bool IsGuardOf(Player us, MapUnit u, Tile tile) => u.owner == us && u.currentAI is not WarCampaign.MemberAI && u.CanDefendOnLand()
			&& u.unitType.defense > 0 && !u.IsLoaded() && u.location == tile;

		private static int Guards(Player us, Tile tile, MapUnit except = null) => tile.unitsOnTile.Count(u => u != except && IsGuardOf(us, u, tile));

		// Where the soldiers with no target gather on the landmass: near the
		// enemy's cities and where many are already, and not somewhere else
		// every few turns.
		private static City Rally(State s, Player us, int land, bool wheels, List<City> targets) {
			City now = s.rally.TryGetValue((land, wheels), out City city) && city.owner == us && city.location?.cityAtTile == city ? city : null;
			Dictionary<City, float> score = new();
			foreach (City t in targets.Where(t => t.location.continent == land)) {
				(float turns, City from) = WaysOf(us, wheels ? Gait.Wheels : Gait.Foot).To(t);
				if (from != null && from.owner == us) {
					score[from] = score.GetValueOrDefault(from) + 1 / (2 + turns);
				}
			}
			if (now != null) {
				score[now] = score.GetValueOrDefault(now) * 1.5f + .1f;
			}
			foreach (City c in score.Keys.ToList()) {
				score[c] += Math.Min(.2f, c.location.unitsOnTile.Count(u => u.currentAI is WarCampaign.MemberAI) * .02f);
				// Where units heal at once and can be upgraded.
				if (c.constructed_buildings.Exists(b => b.building.providesVeteranGroundUnits)) {
					score[c] *= 1.25f;
				}
			}
			return score.Count > 0 ? score.OrderByDescending(x => x.Value).ThenBy(x => x.Key.id.ToString()).First().Key : us.cities.Find(c => c.location.continent == land);
		}

		// Takes the soldiers that can be spared into the pool: attackers and
		// siege engines, and defenders to cover them.
		private static void Recruit(State s, Player us, List<City> targets) {
			HashSet<int> lands = targets.Select(c => c.location.continent).ToHashSet();
			foreach (MapUnit u in s.pool.Where(u => !lands.Contains(u.location.continent)).ToList()) {
				s.pool.Remove(u);
				Release(u);
			}
			HashSet<MapUnit> out_ = s.stacks.SelectMany(k => k.units).Concat(s.pool).Concat(s.convoys.SelectMany(c => c.units)).ToHashSet();
			foreach (int land in lands) {
				foreach (MapUnit u in us.units.Where(u => (IsFighter(u) || IsGun(u)) && u.location != null && u.location.continent == land && !out_.Contains(u) && !s.called.Contains(u)).ToList()) {
					if (CanJoin(us, u)) {
						Join(s, u);
					}
				}
				List<MapUnit> pool = s.pool.Where(u => u.location.continent == land).ToList();
				int wanted = Math.Max(2 + (int)(pool.Count(u => IsFighter(u) || IsGun(u)) * EscortShare(us)) - pool.Count(IsEscort), EscortsMissing(us).missing);
				if (wanted <= 0) {
					continue;
				}
				Tile near = Rally(s, us, land, false, targets)?.location;
				foreach (MapUnit u in us.units.Where(u => IsEscort(u) && u.location != null && u.location.continent == land && !out_.Contains(u) && u.unitType.defense >= LeastEscort(us))
						.OrderByDescending(u => u.unitType.defense).ThenBy(u => near == null ? 0 : u.location.DistanceTo(near)).ToList()) {
					if (CanJoin(us, u)) {
						Join(s, u);
						if (--wanted <= 0) {
							break;
						}
					}
				}
			}
		}

		public const string EscortsFirstKnob = "EscortsFirst";

		// The defenders the army still lacks to cover it in the field, and the
		// least defence they should have. They come before a second guard for
		// a city no enemy is near (see Garrisons).
		public static (int missing, int least) EscortsMissing(Player us) {
			if (!On(us) || !states.TryGetValue(us, out State s) || s.wars.Count == 0 || AdvancedTuning.Get(us, EscortsFirstKnob) < .5) {
				return (0, 0);
			}
			List<MapUnit> army = s.stacks.SelectMany(k => k.units).Concat(s.pool).Where(u => PlayerAI.IsStillOurs(u, us)).ToList();
			int soldiers = army.Count(u => IsFighter(u) || IsGun(u));
			return soldiers < 3 ? (0, 0) : (Math.Max(0, 2 + (int)(1.5f * EscortShare(us) * soldiers) - army.Count(IsEscort)), LeastEscort(us));
		}

		// The army's defenders at home that no stack has called, but for a few
		// for the next one.
		public static List<MapUnit> IdleEscorts(Player us) {
			if (!On(us) || !states.TryGetValue(us, out State s)) {
				return [];
			}
			List<MapUnit> idle = new();
			foreach (IGrouping<int, MapUnit> land in s.pool.Where(u => PlayerAI.IsStillOurs(u, us) && u.location != null && u.currentAI is WarCampaign.MemberAI).GroupBy(u => u.location.continent)) {
				int keep = 1 + (int)(land.Count(IsFighter) * EscortShare(us));
				idle.AddRange(land.Where(u => IsEscort(u) && u.location.cityAtTile?.owner == us).OrderByDescending(u => u.unitType.defense * Health(u)).ThenBy(u => u.id.ToString()).Skip(keep));
			}
			return idle;
		}

		// The least defence that is any use to the army, by the best we have: a
		// Pikeman still is where there are Musketmen, a Spearman isn't.
		private static int LeastEscort(Player us) => Math.Max(2, (int)Math.Ceiling(.6 * us.units.Where(IsEscort).Select(u => u.unitType.defense).DefaultIfEmpty(2).Max()));

		private static void Join(State s, MapUnit u) {
			s.pool.Add(u);
			u.currentAI = new WarCampaign.MemberAI();
			u.Wake();
		}

		private static bool CanJoin(Player us, MapUnit u) {
			if (u.currentAI is EscortAI or FerryAI || LandExplorers.Has(u) || u.IsLoaded() || u.IsLockedInArmy() || Garrisons.HasPost(u)) {
				return false;
			}
			if (u.IsArmy() && (u.PassengerCount() < Math.Min(2, u.Capacity()) || Health(u) < ReadyHealth(us) || IsFilling(states.GetOrCreateValue(us), u))) {
				return false;
			}
			// The last guard of a city stays.
			return u.location.cityAtTile?.owner != us || Guards(us, u.location, u) >= 1;
		}

		private static bool IsTarget(State s, Player us, Stack k) => k.target?.location?.cityAtTile == k.target && k.target.owner == k.enemy
			&& (s.WarOn(k.enemy) != null || AtWar(us, k.enemy));

		// For the logs: its soldiers by kind, with their hit points.
		private static string Roster(IEnumerable<MapUnit> units) => string.Join(", ", units.GroupBy(u => u.unitType.name).OrderByDescending(g => g.Count()).Select(g => $"{g.Count()} {g.Key} {string.Concat(g.Select(u => u.CompositeHitPoints()))}"));

		private static async Task Play(State s, Stack k, Player us) {
			if (log.IsEnabled(Serilog.Events.LogEventLevel.Debug)) {
				log.Debug("{Player} stack {Phase} {City} since {Since}, {Distance} off, at {Tile}: {Units}; away {Away}; garrison {Garrison}", us, k.phase, k.target?.name, k.since, k.target == null ? 0 : k.at.DistanceTo(k.target.location), k.at,
					Roster(Body(k, us)), k.units.Count - Body(k, us).Count, k.target == null ? "" : string.Join(" ", GarrisonOf(s, us, k.target).Select(d => $"{d.strength:0.0}x{d.hp}")));
			}
			if (k.phase == Phase.Withdraw) {
				await Withdraw(s, k, us);
				DigIn(k.units, us);
				return;
			}
			if (!IsTarget(s, us, k)) {
				Dissolve(s, k);
				return;
			}
			switch (k.phase) {
				case Phase.Muster:
					await Muster(s, k, us);
					break;
				case Phase.March:
					await March(s, k, us);
					break;
				default:
					await Siege(s, k, us);
					break;
			}
			DigIn(k.units, us);
		}

		private static void DigIn(List<MapUnit> units, Player us) {
			units.RemoveAll(u => !PlayerAI.IsStillOurs(u, us));
			foreach (MapUnit u in units) {
				if (!u.isFortified && !u.IsLoaded()) {
					u.Fortify();
				}
			}
		}

		private static void Enter(Stack k, Phase phase) {
			k.phase = phase;
			k.since = Turn;
		}

		// Its soldiers are free for another target, unless they are overseas
		// with no city of ours to go to: then they stay together. On foreign
		// land they go home together first: one by one they'd be picked off.
		private static void Dissolve(State s, Stack k) {
			if (k.phase == Phase.Withdraw || Retarget(s, k)) {
				return;
			}
			if (k.phase is Phase.March or Phase.Siege && k.at.cityAtTile == null && k.units.Find(u => u.owner != null)?.owner is Player us && AdvancedTuning.Get(us, TogetherKnob) >= .5
					&& k.at.OwningPlayer() is Player other && other != us && Body(k, us).Count > 1) {
				k.target = null;
				Enter(k, Phase.Withdraw);
				return;
			}
			Disband(s, k);
		}

		private static void Disband(State s, Stack k) {
			s.pool.AddRange(k.units);
			k.units.Clear();
			s.stacks.Remove(k);
		}

		// Those the stack leaves behind.
		private static void LeaveBehind(State s, Stack k, IEnumerable<MapUnit> units) {
			foreach (MapUnit u in units.ToList()) {
				k.units.Remove(u);
				s.pool.Add(u);
			}
		}

		////////////////////////////////////////////////////////////////////
		// Who goes where

		// The turns a soldier on foot needs to one of our cities from the
		// tiles around it, along the roads there are.
		private sealed class Reach {
			private readonly Dictionary<Tile, float> turns = new(ReferenceEqualityComparer.Instance);
			// The tiles of the enemy's land on the way.
			private readonly Dictionary<Tile, int> exposed = new(ReferenceEqualityComparer.Instance);

			public Reach(Player us, Tile to, bool wheels = false, float most = MaxMusterTurns) {
				UnitPrototype type = Ways.TypeFor(wheels ? Gait.Wheels : Gait.Foot);
				bool strangers = AdvancedTuning.Get(us, WallsKnob) >= .5;
				PriorityQueue<Tile, float> open = new();
				turns[to] = 0;
				exposed[to] = 0;
				open.Enqueue(to, 0);
				while (open.TryDequeue(out Tile t, out float at)) {
					if (at > turns[t]) {
						continue;
					}
					foreach ((TileDirection dir, Tile n) in t.neighbors) {
						if (n == Tile.NONE || !n.IsLand() || (n.HasCity() && n.cityAtTile.owner != us) || !type.CanMoveBetween(n, t)) {
							continue;
						}
						float then = at + Math.Min(1, TilePath.GetMovementCost(us, n, dir.Reversed(), t, type));
						if (strangers && n.unitsOnTile.Count > 0 && n.unitsOnTile[0].owner != us && AIFogOfWar.SeesUnitsOn(us, n)) {
							// Strangers stand in the way; enemies can be fought.
							if (n.unitsOnTile[0].owner.IsAtPeaceWith(us)) {
								continue;
							}
							then += FightTurns;
						}
						if (then <= most && then < turns.GetValueOrDefault(n, float.MaxValue)) {
							turns[n] = then;
							exposed[n] = exposed[t] + (n.cityAtTile?.owner != us && AIThreat.IsHostileTerritory(us, n) ? 1 : 0);
							open.Enqueue(n, then);
						}
					}
				}
			}

			// Whether the way goes through the enemy's land.
			public bool IsExposed(Tile from) => exposed.GetValueOrDefault(from, 99) > MostExposed;

			// The movement it takes.
			public float CostOf(MapUnit u) => CostOf(u.location);
			public float CostOf(Tile from) => turns.TryGetValue(from, out float t) ? t : float.PositiveInfinity;

			public float TurnsOf(MapUnit u) => turns.TryGetValue(u.location, out float t) ? (float)Math.Ceiling(t / Math.Max(1, u.MaxMovementPoints())) : float.PositiveInfinity;
		}

		// The turns from which soldiers are called to a gathering: the nearest
		// if they are enough.
		private static readonly int[] musterTurns = [1, 3, 6];
		private const int MaxMusterTurns = 11;
		// The cities of theirs looked at each turn, the nearest first.
		private const int MaxTargets = 30;

		private sealed record Move(City target, City from, List<MapUnit> force, float odds, int defenders, int turns, float march, float score);

		public const string MarchTurnsKnob = "MarchTurns";
		// How much further than the nearest city a stack may go where that one
		// is far away too.
		private const float NextNearest = 2;

		// The cities near enough to send a stack to: the turns' march the knob
		// gives, or on a landmass where none is that near, the nearest. (Of the
		// stacks sent up to 4 tiles against Demigods 7 in 10 took their city
		// and lost a soldier or two on the way; of those sent 14 or more, 2 to
		// 4 in 10, and they lost 6 to 8; measured with tools/ai-ladder.)
		internal static List<City> NearEnough(Player us, List<City> targets) {
			float most = (float)AdvancedTuning.Get(us, MarchTurnsKnob);
			return targets.GroupBy(c => c.location.continent).SelectMany(land => {
				float far = Math.Max(most, land.Min(c => Distance(us, c)) + NextNearest);
				return land.Where(c => Distance(us, c) <= far);
			}).ToList();
		}

		// Sends a stack against each city there are soldiers for, first where
		// they gain the most for the time it takes them.
		private static async Task SendOut(State s, Player us) {
			List<City> open = NearEnough(us, Targets(s, us)).Where(c => !s.stacks.Exists(k => k.target == c) && (AtWar(us, c.owner) || WarCampaign.CanDeclareWarOn(us, c.owner) && !Outmatched(us, c.owner)))
				.OrderBy(c => Distance(us, c)).Take(MaxTargets).ToList();
			// The strongest first.
			List<MapUnit> pool = s.pool.Where(u => PlayerAI.IsStillOurs(u, us) && (IsGun(u) || Health(u) >= ReadyHealth(us)) && !IsRearming(s, u))
				.OrderByDescending(u => (IsGun(u) ? u.unitType.bombard : IsEscort(u) ? u.unitType.defense : u.CombatBaseStrength(CombatRole.Attack)) * Health(u)).ThenBy(u => u.id.ToString()).ToList();
			Dictionary<Tile, int> together = pool.GroupBy(u => u.location).ToDictionary(g => g.Key, g => g.Count());
			Dictionary<City, Dictionary<MapUnit, float>> away = new();
			Dictionary<MapUnit, float> Away(City from) {
				if (!away.TryGetValue(from, out Dictionary<MapUnit, float> turns)) {
					Reach walk = new(us, from.location), roll = new(us, from.location, wheels: true);
					bool grouped = GroupsUp(us), careful = MindsGuns(us);
					away[from] = turns = pool.ToDictionary(u => u, u => careful && IsGun(u) ? SafeWaysTo(s, us, from.location, u.unitType).Within(MaxMusterTurns).TurnsOf(u)
						: grouped && u.location != from.location && together[u.location] < Company && walk.IsExposed(u.location)
						? float.PositiveInfinity : (u.unitType.isWheeled ? roll : walk).TurnsOf(u));
				}
				return turns;
			}
			await Reinforce(s, us, pool);
			while (s.stacks.Count < MaxStacks && pool.Count > 0) {
				Move best = null;
				List<City> camps = CampsOf(us, pool);
				foreach (City city in open) {
					foreach (Gait gait in new[] { Gait.Wheels, Gait.Foot, Gait.Fast }) {
						foreach ((float march, City from) in StartsFor(s, us, gait, city, camps)) {
							if (from == null || from.owner != us || march > MaxDistance) {
								continue;
							}
							Move move = BestMove(s, us, city, from, gait, march, pool, Away(from));
							if (move != null && (best == null || move.score > best.score)) {
								best = move;
							}
						}
					}
				}
				if (best == null) {
					break;
				}
				Stack k = new() { target = best.target, enemy = best.target.owner, at = best.from.location, since = Turn, due = Turn + best.turns, march = best.march };
				k.units.AddRange(best.force);
				HashSet<MapUnit> gone = best.force.ToHashSet();
				pool.RemoveAll(gone.Contains);
				s.pool.RemoveAll(gone.Contains);
				open.Remove(best.target);
				s.stacks.Add(k);
				log.Information("{Player} calls {Count} units to {Home} within {Turns} turns, against {City} of {Enemy}, odds {Odds:0.0} against {Defenders} defenders", us, k.units.Count, best.from.name, best.turns, best.target.name,
					k.enemy, best.odds, best.defenders);
				await Play(s, k, us);
			}
			if (AdvancedTuning.Get(us, IdleJoinKnob) >= .5) {
				foreach (Stack k in s.stacks.Where(k => k.phase == Phase.Muster && k.at.cityAtTile?.owner == us).OrderBy(k => k.due).ToList()) {
					JoinIdle(s, us, k, pool, Away(k.at.cityAtTile));
				}
			}
			if (WantsGolden(us) && pool.Exists(IsHerald)) {
				foreach (Stack k in s.stacks.Where(k => k.phase == Phase.Muster && k.at.cityAtTile?.owner == us).OrderBy(k => k.due).ToList()) {
					SendHeralds(s, us, k, pool, Away(k.at.cityAtTile));
				}
			}
			FindFronts(s, us, open, pool);
			if (log.IsEnabled(Serilog.Events.LogEventLevel.Debug) && pool.Count(IsFighter) >= 4) {
				log.Debug("{Player} has {Count} fighters with nothing to do: {Why}", us, pool.Count(IsFighter), WhyIdle(s, us, open, pool, Away));
			}
		}

		// How much more another place must promise for the soldiers to change
		// over to it.
		private const float SwitchFront = 1.3f;
		// The turns' walk from which soldiers are reckoned with, and the turns
		// at which it is looked whether those there are enough.
		private const int FurthestWalk = 30;
		private static readonly int[] walkTurns = [0, 1, 2, 3, 4, 5, 6, 8, 10, 12, 15, 18, 22, 26, FurthestWalk];

		// Where the soldiers that no stack has called gather on each landmass:
		// in the city from which they'd be enough to attack soonest, for what
		// there is to gain. (Two thirds of the attackers without a target were
		// enough for one, but spread over the country, and stayed so for ten
		// turns and more; measured with tools/ai-ladder.)
		private static void FindFronts(State s, Player us, List<City> open, List<MapUnit> pool) {
			if (AdvancedTuning.Get(us, FrontKnob) < .5) {
				s.front.Clear();
				return;
			}
			Dictionary<int, City> before = new(s.front);
			s.front.Clear();
			foreach (IGrouping<int, MapUnit> land in pool.GroupBy(u => u.location.continent)) {
				List<MapUnit> idle = land.ToList();
				List<City> camps = CampsOf(us, idle);
				Dictionary<City, float> scores = new();
				Dictionary<City, Dictionary<MapUnit, float>> walks = new();
				foreach ((City city, float march, City from) in open.Where(c => c.location.continent == land.Key).SelectMany(c => StartsFor(s, us, Gait.Foot, c, camps).Select(x => (c, x.march, x.from)))) {
					if (from == null || from.owner != us || march > MaxDistance) {
						continue;
					}
					if (!walks.TryGetValue(from, out Dictionary<MapUnit, float> turns)) {
						Reach walk = new(us, from.location, most: FurthestWalk);
						walks[from] = turns = idle.ToDictionary(u => u, walk.TurnsOf);
					}
					List<Defender> garrison = GarrisonOf(s, us, city);
					bool atWar = AtWar(us, city.owner);
					float need = MarginToGo(us, atWar) * (1 + (float)AdvancedTuning.Get(us, MarchRiskKnob) * march);
					List<MapUnit> force = null;
					int when = walkTurns.FirstOrDefault(w => (force = ForceFor(us, idle.Where(u => turns[u] <= w).ToList(), garrison, need, atWar ? 3 : 5, Gait.Foot, march)) != null, -1);
					float wait = when;
					if (when < 0) {
						// Until more have been made.
						float odds = Odds(idle.Where(u => turns[u] <= FurthestWalk), garrison);
						wait = FurthestWalk + 8 * Math.Clamp(need / Math.Max(.1f, odds) - 1, 0, 3);
					}
					float score = (3 + city.residents.Count + (city.IsCapital() ? 2 : 0)) / (wait + march + 5) * Thrift(us, force ?? idle);
					if (score > scores.GetValueOrDefault(from)) {
						scores[from] = score;
					}
				}
				if (scores.Count == 0) {
					continue;
				}
				City now = before.GetValueOrDefault(land.Key);
				(City best, float most) = scores.OrderByDescending(x => x.Value).ThenBy(x => x.Key.id.ToString()).Select(x => (x.Key, x.Value)).First();
				s.front[land.Key] = now != null && now.owner == us && scores.GetValueOrDefault(now) * SwitchFront >= most ? now : best;
				if (log.IsEnabled(Serilog.Events.LogEventLevel.Debug)) {
					City front = s.front[land.Key];
					log.Debug("{Player} gathers {Count} idle units at {Front} (before: {Before}), {Turns} turns away; best {Scores}", us, idle.Count, front.name, now?.name, walks.TryGetValue(front, out var there)
						? string.Join(", ", there.Values.GroupBy(x => x).OrderBy(g => g.Key).Select(g => $"{g.Count()} x {g.Key}")) : "?", string.Join(", ", scores.OrderByDescending(x => x.Value).Take(4).Select(x => $"{x.Key.name} {x.Value:0.00}")));
				}
			}
		}

		// For the logs: why the soldiers left at home aren't sent out.
		private static string WhyIdle(State s, Player us, List<City> open, List<MapUnit> pool, Func<City, Dictionary<MapUnit, float>> away) {
			if (open.Count == 0) {
				return s.wars.Count == 0 ? "no victim" : "no target left: " + string.Join("; ", s.wars.Select(w => $"{w.enemy.civilization.name} " + (Targets(s, us).Count(c => c.owner == w.enemy) is 0 ? "has none in reach"
					: AtWar(us, w.enemy) ? "all taken care of" : !WarCampaign.CanDeclareWarOn(us, w.enemy) ? "can't be attacked yet" : Outmatched(us, w.enemy) ? $"is too strong yet ({Force(us, w.enemy):0.00})" : "all taken care of")));
			}
			List<string> why = new();
			bool any = false;
			foreach (City city in open.Take(8)) {
				(float march, City from) = WaysOf(us, Gait.Foot).To(city);
				if (from == null || from.owner != us || march > MaxDistance) {
					continue;
				}
				any = true;
				List<Defender> garrison = GarrisonOf(s, us, city);
				float need = MarginToGo(us, AtWar(us, city.owner)) * (1 + (float)AdvancedTuning.Get(us, MarchRiskKnob) * march);
				Dictionary<MapUnit, float> turns = away(from);
				int when = Enumerable.Range(0, MaxMusterTurns + 1).FirstOrDefault(w => ForceFor(us, pool.Where(u => turns.GetValueOrDefault(u, 99) <= w).ToList(), garrison, need, AtWar(us, city.owner) ? 3 : 5, Gait.Foot, march) != null, -1);
				why.Add($"{city.name} of {city.owner.civilization.name} {(when >= 0 ? $"in {when} turns" : $"odds {Odds(pool.Where(u => turns.GetValueOrDefault(u, 99) <= MaxMusterTurns), garrison):0.0}")} march {march:0.0} garrison {garrison.Count}");
			}
			return any ? string.Join("; ", why) : "no way";
		}

		// The most attackers for each defender that idle soldiers bring a stack
		// up to: four in five of the stacks with two to three took their city,
		// nine in ten of those with more (measured with tools/ai-ladder), and
		// those left over go on from there.
		public const string MostAlongKnob = "MostAlong";

		// Soldiers nothing else is planned for go along with a stack that is
		// still gathering, if they can be there in time.
		private static void JoinIdle(State s, Player us, Stack k, List<MapUnit> pool, Dictionary<MapUnit, float> away) {
			int defenders = Math.Max(1, GarrisonOf(s, us, k.target).Count), room = AdvancedTuning.GetInt(us, MostAlongKnob) * defenders + 1 - k.units.Count(IsFighter);
			bool fast = k.units.TrueForAll(u => u.MaxMovementPoints() > 1);
			bool InTime(MapUnit u) => away.GetValueOrDefault(u, 99) <= Math.Max(1, k.due - Turn);
			List<MapUnit> more = pool.Where(u => IsFighter(u) && (!fast || u.MaxMovementPoints() > 1) && InTime(u)).Take(Math.Max(0, room)).ToList();
			if (!fast) {
				int escorts = (int)Math.Round(more.Count * EscortShare(us));
				if (k.units.Exists(IsGun)) {
					List<MapUnit> guns = pool.Where(u => IsGun(u) && InTime(u)).ToList();
					more.AddRange(guns.Take(Math.Max(0, (OneDay ? GunsToSoften(GarrisonOf(s, us, k.target), k.units.Concat(guns)) : (int)Math.Ceiling(AdvancedTuning.Get(us, GunsAlongKnob) * defenders)) - k.units.Count(IsGun))));
				}
				// The defenders are the guards of the city, once it is ours.
				int along = (int)Math.Round(k.units.Concat(more).Count(u => !IsEscort(u)) * AdvancedTuning.Get(us, EscortsAlongKnob)) - k.units.Count(IsEscort);
				more.AddRange(pool.Where(u => IsEscort(u) && InTime(u)).Take(Math.Max(escorts, along)));
			}
			if (more.Count == 0) {
				return;
			}
			k.units.AddRange(more);
			pool.RemoveAll(more.Contains);
			s.pool.RemoveAll(more.Contains);
			log.Information("{Player} adds {Count} idle units to those called to {Home} against {City}", us, more.Count, k.at.cityAtTile.name, k.target.name);
		}

		// The siege engines it takes to bring the whole garrison down to its
		// last hit points in a turn.
		private static int GunsToSoften(List<Defender> garrison, IEnumerable<MapUnit> units) {
			List<MapUnit> guns = units.Where(IsGun).ToList();
			if (garrison.Count == 0 || guns.Count == 0) {
				return 0;
			}
			float defence = garrison.Average(d => d.strength);
			return (int)Math.Ceiling(1.2f * garrison.Sum(d => d.hp - 1) / Math.Max(.1f, guns.Average(g => GunHits(g.unitType, defence))));
		}

		// The force to send against the city: the first to be there that is
		// enough, or null.
		private static Move BestMove(State s, Player us, City city, City from, Gait gait, float march, List<MapUnit> pool, Dictionary<MapUnit, float> away) {
			List<Defender> garrison = GarrisonOf(s, us, city);
			bool atWar = AtWar(us, city.owner);
			float need = MarginToGo(us, atWar) * (1 + (float)AdvancedTuning.Get(us, MarchRiskKnob) * march);
			int before = -1;
			int most = (int)AdvancedTuning.Get(us, MusterKnob);
			float care = (float)AdvancedTuning.Get(us, LossCareKnob);
			Move best = null;
			foreach (int window in musterTurns.Where(w => w < most).Append(most)) {
				List<MapUnit> ready = pool.Where(u => away[u] <= window).ToList();
				if (ready.Count == before) {
					continue;
				}
				before = ready.Count;
				List<MapUnit> force = ForceFor(us, ready, garrison, need, atWar ? 3 : 5, gait, march);
				if (force == null) {
					continue;
				}
				int muster = (int)force.Max(u => away[u]);
				float turns = muster + march + (gait == Gait.Wheels ? 2 : .5f);
				if (care > 0) {
					// Whether it pays to wait for more of them.
					float gain = WorthOf(us, city) * CitizenShields * HomeWeight(us, city) + garrison.Sum(d => d.strength) * KillShields - care * LossesOf(us, force, garrison);
					if (gain > 0 && (best == null || gain / (turns + 3) > best.score)) {
						best = new Move(city, from, force, Odds(force, garrison), garrison.Count, muster, march, gain / (turns + 3));
					}
					continue;
				}
				float worth = WorthOf(us, city) * HomeWeight(us, city) * Gaits[gait] * (gait == Gait.Wheels ? 1 : (float)AdvancedTuning.Get(us, GunlessKnob)) * Thrift(us, force);
				return new Move(city, from, force, Odds(force, garrison), garrison.Count, muster, march, worth / (turns + 3));
			}
			return best;
		}

		// What taking a city is worth, in citizens: its own, its land and what
		// else comes with it.
		private static float WorthOf(Player us, City city) => 3 + city.residents.Count + (city.IsCapital() ? 2 : 0) + PrizesOf(us, city);

		// The shields' worth of soldiers sent against a city, about.
		private const float UsualForce = 400;

		// How much less a city is worth going for, the more soldiers it ties
		// up: what they could take elsewhere meanwhile. (With only the days
		// counted, 33 soldiers were called to gather against a capital with six
		// defenders, 24 of them from 14 to 20 turns' march away, past nearer
		// cities that ten of them would have done for.)
		private static float Thrift(Player us, List<MapUnit> force) {
			float care = (float)AdvancedTuning.Get(us, ForceCareKnob);
			return care <= 0 ? 1 : (float)Math.Pow(UsualForce / Math.Max(30f, force.Sum(u => u.unitType.shieldCost)), care);
		}

		// How much the soldiers likely to fall count when a city to attack is
		// chosen, beside what it is worth: so many shields for each citizen and
		// three more, about what a city taken has cost us (measured with
		// tools/ai-ladder), and half of what its defenders cost.
		public const string LossCareKnob = "LossCare";
		private const float CitizenShields = 40, KillShields = 3.5f;

		// The shields' worth of our soldiers that are likely to fall clearing
		// the garrison, once it has been bombarded.
		private static float LossesOf(Player us, List<MapUnit> force, List<Defender> garrison) {
			List<MapUnit> fighters = force.Where(IsFighter).ToList();
			if (fighters.Count == 0) {
				return 0;
			}
			float attack = fighters.Average(u => (float)u.CombatBaseStrength(CombatRole.Attack)), lost = 0;
			int hp = Math.Max(1, (int)Math.Round(fighters.Average(u => u.CompositeHitPoints())));
			foreach (Defender d in Softened(garrison, force, bombardment)) {
				float win = Math.Max(.05f, Empire.ChanceToWin(attack, hp, d.strength, d.hp));
				// Those who fall leave it hurt for the next.
				lost += Math.Min((1 - win) / win, d.hp / Math.Max(.05f, Hits(attack, hp, d.strength)));
			}
			// One with two moves gets away from half the fights it loses.
			return Math.Min(lost, fighters.Count) * (float)fighters.Average(u => us.ShieldCost(u.unitType) * (u.MaxMovementPoints() > 1 ? .5f : 1));
		}

		// The better part of a siege is done by the siege engines: without
		// them more soldiers die.
		private static readonly Dictionary<Gait, float> Gaits = new() { [Gait.Wheels] = 1, [Gait.Foot] = .75f, [Gait.Fast] = .9f };

		// How many turns off those sent to help a siege may be.
		private const int HelpTurns = 5;

		// More soldiers for the stacks before a city that aren't enough to
		// storm it.
		private static async Task Reinforce(State s, Player us, List<MapUnit> pool) {
			foreach (Stack k in s.stacks.Where(k => k.phase == Phase.Siege && AtWar(us, k.enemy)).ToList()) {
				(float march, City from) = WaysOf(us, Gait.Foot).To(k.target);
				if (s.stacks.Exists(o => o != k && o.target == k.target) || from == null || from.owner != us) {
					continue;
				}
				List<Defender> garrison = GarrisonOf(s, us, k.target);
				float have = Odds(k.units, garrison);
				if (have >= Margin(us)) {
					continue;
				}
				Reach reach = new(us, from.location);
				List<MapUnit> ready = pool.Where(u => u.location.continent == k.at.continent && reach.TurnsOf(u) + march / Math.Max(1, u.MaxMovementPoints()) <= HelpTurns).ToList();
				List<MapUnit> force = ForceFor(us, ready, garrison, Margin(us) * 1.2f - have, 2, Gait.Fast, march / 2) ?? ForceFor(us, ready, garrison, Margin(us) * 1.2f - have, 2, Gait.Foot, march);
				if (force == null) {
					continue;
				}
				Stack help = new() { target = k.target, enemy = k.enemy, at = from.location, since = Turn, due = Turn + (int)force.Max(reach.TurnsOf), march = march };
				help.units.AddRange(force);
				pool.RemoveAll(force.Contains);
				s.pool.RemoveAll(force.Contains);
				s.stacks.Add(help);
				log.Information("{Player} sends {Count} more units against {City}, odds {Odds:0.0} now", us, force.Count, k.target.name, have);
				await Play(s, help, us);
			}
		}

		// Enough of the units (the strongest first) to clear the garrison so
		// many times over, and somewhat more, or null: fast ones alone, or
		// soldiers on foot with defenders to cover them, or with siege engines
		// too.
		private static List<MapUnit> ForceFor(Player us, List<MapUnit> ready, List<Defender> garrison, float need, int least, Gait gait, float march) {
			least = Math.Max(least, garrison.Count + 1);
			List<MapUnit> fighters = ready.Where(u => IsFighter(u)).ToList();
			if (fighters.Count < least) {
				return null;
			}
			if (gait == Gait.Fast) {
				// Only where they are there soon: they can't hold their ground.
				return march > AdvancedTuning.Get(us, FastTurnsKnob) ? null : Enough(us, fighters.Where(u => u.MaxMovementPoints() > 1), [], garrison, need * 1.2f, least);
			}
			float defence = garrison.Count == 0 ? 1 : garrison.Average(d => d.strength);
			float soften = garrison.Sum(d => d.hp - 1), hits = 0;
			List<MapUnit> guns = new();
			foreach (MapUnit gun in ready.Where(u => gait == Gait.Wheels && IsGun(u))) {
				if (hits >= soften * 1.2f && guns.Count >= 3) {
					break;
				}
				guns.Add(gun);
				hits += GunHits(gun.unitType, defence) * bombardment;
			}
			if (gait == Gait.Wheels && guns.Count == 0) {
				return null;
			}
			// The fast ones have better to do, if the others will do.
			List<MapUnit> force = Enough(us, fighters.Where(u => u.MaxMovementPoints() <= 1), guns, garrison, need, least) ?? Enough(us, fighters, guns, garrison, need, least);
			if (force == null) {
				return null;
			}
			List<MapUnit> escorts = ready.Where(IsEscort).Take(1 + (int)Math.Round(force.Count * EscortShare(us))).ToList();
			// (Siege engines don't go without.)
			if (guns.Count > GunsACover * escorts.Count && MindsGuns(us)) {
				return null;
			}
			force.AddRange(escorts);
			return force;
		}

		// How far beyond what it needs a force is made up, if it can be.
		private static float Ample(Player us) => (float)AdvancedTuning.Get(us, AmpleKnob);

		private static List<MapUnit> Enough(Player us, IEnumerable<MapUnit> fighters, List<MapUnit> guns, List<Defender> garrison, float need, int least) {
			List<MapUnit> force = guns.ToList();
			float defence = garrison.Count == 0 ? 1 : garrison.Average(d => d.strength);
			// What is left of the garrison after the bombardment (see Odds).
			float hp = garrison.Sum(d => d.hp) - Math.Min(garrison.Sum(d => d.hp - 1), guns.Sum(g => GunHits(g.unitType, defence)) * bombardment);
			float hits = 0;
			int count = 0;
			foreach (MapUnit u in fighters) {
				force.Add(u);
				hits += Hits((float)u.CombatBaseStrength(CombatRole.Attack), Math.Max(1, u.CompositeHitPoints()), defence);
				if (++count >= least && hits >= hp * need * Ample(us)) {
					return force;
				}
			}
			return count >= least && hits >= hp * need ? force : null;
		}

		private static float Margin(Player us) => (float)AdvancedTuning.Get(us, StormMarginKnob);

		// And before a stack sets out: some fall on the way, and the garrison
		// grows meanwhile. The first blow should carry past the first city.
		private static float MarginToGo(Player us, bool atWar) => Math.Max((float)AdvancedTuning.Get(us, SendMarginKnob), atWar ? 0 : (float)AdvancedTuning.Get(us, FirstBlowKnob) * Margin(us));

		// Defenders for each attacker and siege engine in the field: each
		// takes the blows meant for them.
		private static float EscortShare(Player us) => (float)AdvancedTuning.Get(us, EscortsKnob);

		// The turns past the one all should be there by that a stack waits for
		// them.
		private const int MostTurnsLate = 3;

		// Gathers in our city, and sets out once all are there, or enough.
		private static async Task Muster(State s, Stack k, Player us) {
			if (k.at.cityAtTile?.owner != us) {
				Dissolve(s, k);
				return;
			}
			Dictionary<Tile, int> together = k.units.GroupBy(u => u.location).ToDictionary(g => g.Key, g => g.Count());
			stays = log.IsEnabled(Serilog.Events.LogEventLevel.Debug) ? new() : null;
			// Siege engines first: the defenders by them wait for them.
			foreach (MapUnit u in k.units.OrderByDescending(IsGun).ToList()) {
				if (u.location != k.at) {
					await Go(us, u, k.at, together[u.location] >= Company);
				}
			}
			if (stays?.Count > 0) {
				log.Debug("{Player} calls soldiers to {Home}, against {City}: {Stays}; still at {Places}", us, k.at.cityAtTile.name, k.target.name, string.Join(", ", stays.Select(x => $"{x.Value} {x.Key}")),
					string.Join(", ", k.units.Where(u => PlayerAI.IsStillOurs(u, us) && u.location != k.at).GroupBy(u => u.location).OrderByDescending(g => g.Count()).Take(4).Select(g => $"{g.Count()} [{g.Key.XCoordinate}, {g.Key.YCoordinate}] with {g.First().movementPoints.remaining:0.0} moves left")));
			}
			stays = null;
			LeaveGuards(us, k.units, k.at.cityAtTile);
			List<MapUnit> here = Body(k, us);
			if (MindsGuns(us) && here.Exists(IsGun) && !here.Exists(IsEscort)) {
				here.RemoveAll(IsGun);
			}
			List<Defender> garrison = GarrisonOf(s, us, k.target);
			bool atWar = AtWar(us, k.enemy);
			// Those sent to help others needn't be enough by themselves.
			Stack others = s.stacks.Find(o => o != k && o.target == k.target && o.phase == Phase.Siege);
			float need = MarginToGo(us, atWar) - (others == null ? 0 : Odds(others.units, garrison)), odds = Odds(here, garrison);
			bool all = Body(k, us).Count == k.units.Count(u => PlayerAI.IsStillOurs(u, us));
			if (odds < need || here.Count(IsFighter) == 0 || !(all || Turn >= k.due || need > 0 && odds >= need * Ample(us))) {
				if (all || Turn >= k.due + MostTurnsLate) {
					log.Debug("{Player} calls off the attack on {City}: {Count} units at {Home}, odds {Odds:0.0}", us, k.target.name, here.Count, k.at.cityAtTile.name, odds);
					Dissolve(s, k);
				}
				return;
			}
			LeaveBehind(s, k, k.units.Where(u => !here.Contains(u)));
			log.Information("{Player} marches on {City} from {Home} with {Count} units, odds {Odds:0.0} against {Defenders} defenders", us, k.target.name, k.at.cityAtTile.name, here.Count, odds, garrison.Count);
			Enter(k, Phase.March);
			await March(s, k, us);
		}

		// The soldiers with no target: the hurt rest where they are, those in
		// the open come in, and the others go where they'll be wanted. On the
		// way they strike what they can beat.
		private static async Task Wait(State s, Player us) {
			List<City> targets = Targets(s, us);
			foreach (int land in s.pool.Where(u => PlayerAI.IsStillOurs(u, us)).Select(u => u.location.continent).Distinct().ToList()) {
				foreach (bool wheels in new[] { false, true }) {
					if ((s.front.GetValueOrDefault(land) ?? Rally(s, us, land, wheels, targets)) is City city) {
						s.rally[(land, wheels)] = city;
					} else {
						s.rally.Remove((land, wheels));
					}
				}
			}
			Dictionary<(int land, bool wheels), City> halts = GroupsUp(us) ? Halts(s, us) : new();
			stays = log.IsEnabled(Serilog.Events.LogEventLevel.Debug) ? new() : null;
			int free = 0;
			bool walkOn = AdvancedTuning.Get(us, WalkOnKnob) >= .5;
			Danger danger = Danger.Of(us);
			Dictionary<Tile, int> together = s.pool.Where(u => u.location != null).GroupBy(u => u.location).ToDictionary(g => g.Key, g => g.Count());
			bool careful = MindsGuns(us);
			s.stuck.Clear();
			foreach (MapUnit u in careful ? s.pool.OrderByDescending(IsGun).ToList() : s.pool.ToList()) {
				if (!PlayerAI.IsStillOurs(u, us) || s.watch.Contains(u)) {
					continue;
				}
				await EngineStorage.YieldIfFrameBudgetSpent();
				bool home = u.location.cityAtTile?.owner == us, hurt = !IsGun(u) && Health(u) < ReadyHealth(us);
				if (home && !hurt && IsFighter(u)) {
					++free;
				}
				Tile rally = s.rally.GetValueOrDefault((u.location.continent, u.unitType.isWheeled))?.location;
				// On its way there it goes on, and doesn't turn back to the city
				// it has just left.
				Tile to = home ? hurt ? null : rally : hurt || rally == null || !walkOn || danger.Catches(u, u.location) ? NearestCity(us, u.location)?.location : rally;
				if (home && !hurt && halts.TryGetValue((u.location.continent, u.unitType.isWheeled), out City halt) && together.GetValueOrDefault(u.location) < Company) {
					to = halt.location;
				}
				if (s.stuck.Count > 0 && !hurt && IsEscort(u) && u.unitType.defense >= LeastEscort(us) && s.stuck.Where(t => t.continent == u.location.continent).OrderBy(t => t.DistanceTo(u.location)).FirstOrDefault() is Tile stuck) {
					to = stuck;
					s.stuck.Remove(stuck);
				}
				if (IsRearming(s, u)) {
					to = s.rearming[u].town.location;
				} else if (careful && IsGun(u) && to == rally && to != null && to != u.location && GunsAt(us, to) >= RoomForGuns(s, us, to)) {
					// It follows once there are soldiers enough for it (see ParkGuns).
					to = home ? null : ParkOf(s, us, u)?.location;
				}
				if (to != null && to != u.location) {
					Tile from = u.location;
					await Go(us, u, to, together.GetValueOrDefault(u.location) >= Company);
					if (careful && IsGun(u) && PlayerAI.IsStillOurs(u, us) && u.location == from) {
						await Accompany(s, us, from, to);
					}
				}
			}
			if (stays != null) {
				log.Debug("{Player} has {Pool} soldiers waiting, {There} of them at {Rally}, {Hurt} hurt; of the others {Stays}", us, s.pool.Count, s.pool.Count(u => u.location?.cityAtTile is City c && s.rally.ContainsValue(c)),
					string.Join(" and ", s.rally.Values.Distinct().Select(c => c.name)), s.pool.Count(u => PlayerAI.IsStillOurs(u, us) && !IsGun(u) && Health(u) < ReadyHealth(us)), string.Join(", ", stays.Select(x => $"{x.Value} {x.Key}")));
				stays = null;
			}
			foreach (Tile t in s.pool.Where(u => PlayerAI.IsStillOurs(u, us)).Select(u => u.location).Distinct().ToList()) {
				await Sortie(us, s.pool, t, SureOdds);
			}
			DigIn(s.pool, us);
			// Whether we could take on more (see ReviewWars).
			int fighters = s.pool.Count(IsFighter) + s.stacks.Sum(k => k.units.Count(IsFighter));
			s.idle = free >= Math.Max(6, fighters * .3f) ? s.idle + 1 : 0;
			CountIdle(s, free, fighters);
		}

		// Another turn on which so many of our fighters had nothing to attack.
		private static void CountIdle(State s, int free, int fighters) {
			s.idleLately = Math.Clamp(s.idleLately + (free >= Math.Max(6, fighters * .5f) ? 1 : -1), 0, MostIdle);
		}

		public const string GroupsKnob = "GroupUp";
		// The tiles of the enemy's land a soldier crosses alone.
		private const int MostExposed = 2;

		private const float AcrossTheLand = 60;

		private static bool GroupsUp(Player us) => AdvancedTuning.Get(us, GroupsKnob) >= .5;

		// Where the soldiers for a rally in the enemy's land wait until they
		// are enough to go on: our city nearest to it that is reached from the
		// biggest of the landmass through our own land. (Between turns 150 and
		// 300 some 17 soldiers a game were lost walking there alone, measured
		// with tools/ai-ladder.)
		private static Dictionary<(int land, bool wheels), City> Halts(State s, Player us) {
			Dictionary<(int land, bool wheels), City> halts = new();
			foreach (((int land, bool wheels) key, City rally) in s.rally) {
				City home = us.cities.Where(c => c.location.continent == key.land).OrderByDescending(c => c.IsCapital()).ThenByDescending(c => c.residents.Count).ThenBy(c => c.id.ToString()).FirstOrDefault();
				if (home == null || rally == home) {
					continue;
				}
				Reach fromHome = new(us, home.location, most: AcrossTheLand);
				if (!fromHome.IsExposed(rally.location)) {
					continue;
				}
				Reach near = new(us, rally.location, most: AcrossTheLand);
				City halt = us.cities.Where(c => c.location.continent == key.land && !fromHome.IsExposed(c.location)).OrderBy(c => near.CostOf(c.location)).ThenBy(c => c.id.ToString()).FirstOrDefault();
				if (halt != null) {
					halts[key] = halt;
				}
			}
			return halts;
		}

		private static bool Declare(State s, Player us, City first, int count) {
			Player enemy = first.owner;
			if (!WarCampaign.CanDeclareWarOn(us, enemy)) {
				return false;
			}
			log.Information("{Player} declares war on {Victim}, to take {City} first with {Count} units", us, enemy, first.name, count);
			us.DeclareWarOn(enemy, Turn);
			MsgWarDeclaration.Announce(us, enemy);
			// Its soldiers may come tonight.
			Danger.Renew(us);
			s.safeTurn = -99;
			if (s.WarOn(enemy) is War w) {
				w.atWar = true;
				w.lastGain = Turn;
			}
			return true;
		}

		// Next to a city of a civ we are still at peace with: whether to
		// strike now. In Civ3 a civ doesn't fight, or send away, another AI's
		// soldiers in its land while at peace (see TerritoryDemands), and the
		// Standard AI too begins its wars with an attack on a city. So the
		// stack waits until its siege engines can fire and the other stacks on
		// their way are in place, and war comes with the first shot.
		private static bool Strikes(State s, Stack k, Player us, List<MapUnit> body) {
			int waited = Turn - k.since, poise = AdvancedTuning.GetInt(us, PoiseKnob);
			if (waited == 0 && (poise > 0 || body.Exists(IsGun))) {
				return false;
			}
			List<Defender> garrison = DefendersIn(us, k.target);
			float odds = Odds(body, garrison);
			if (odds < (Stranded(us, k) ? .9f : Margin(us))) {
				// It has been reinforced: home again, or to another city.
				if (waited >= 2) {
					log.Information("{Player} leaves {City} alone, odds {Odds:0.0}", us, k.target.name, odds);
					Dissolve(s, k);
				}
				return false;
			}
			bool othersComing = s.stacks.Exists(o => o != k && o.enemy == k.enemy && (o.phase == Phase.March && Turn - o.since < MaxMarchTurns || o.phase == Phase.Muster && o.due <= Turn + 1));
			if (othersComing && waited < poise) {
				return false;
			}
			return Declare(s, us, k.target, body.Count);
		}

		// Every city our soldiers stand in keeps a guard: a defender to spare,
		// or the most hurt of the rest.
		private static void LeaveGuards(State s, Player us) {
			foreach (Tile t in s.pool.Where(u => PlayerAI.IsStillOurs(u, us) && u.location.cityAtTile?.owner == us).Select(u => u.location).Distinct().ToList()) {
				// Those that only spent the night there are off again, but for the
				// last defender.
				if (Guards(us, t) == 0 || s.pool.Exists(u => PlayerAI.IsStillOurs(u, us) && u.location == t && !s.watched.Contains(u))) {
					LeaveGuards(us, s.pool, t.cityAtTile);
				}
			}
		}

		private static void LeaveGuards(Player us, List<MapUnit> units, City city) {
			int wanted = 1 + (city.capturedFrom != null && city.residents.Count >= AdvancedTuning.Get(us, SecondGuardKnob) ? 1 : 0);
			for (int have = Guards(us, city.location); have < wanted; ++have) {
				bool spareEscort = units.Count(u => u.location == city.location && IsEscort(u)) > 1;
				MapUnit guard = units.Where(u => u.location == city.location && !u.IsArmy() && !IsGun(u) && u.CanDefendOnLand() && u.unitType.defense > 0 && (spareEscort || !IsEscort(u)))
					.OrderByDescending(IsEscort).ThenBy(Health).ThenBy(u => u.unitType.attack).ThenBy(u => u.id.ToString()).FirstOrDefault();
				if (guard == null) {
					return;
				}
				units.Remove(guard);
				guard.currentAI = new DefenderAI(DefenderAI.MakeAiDataForDefendInPlace(guard, us));
				guard.Fortify();
			}
		}

		// Those away from the main body catch up if they are next to it, and
		// otherwise go to the depot.
		private static async Task CatchUp(State s, Stack k, Player us) {
			foreach (MapUnit u in k.units.ToList()) {
				if (u.location == k.at || !PlayerAI.IsStillOurs(u, us)) {
					continue;
				}
				if (u.location.DistanceTo(k.at) <= Math.Max(1, u.MaxMovementPoints())) {
					await Go(us, u, k.at);
				} else {
					LeaveBehind(s, k, [u]);
				}
			}
		}

		// The turns a march may take beyond half as long again as it should.
		private const int MaxMarchTurns = 5;
		// How long a city we found no way to is left alone.
		private const int NoWayTurns = 12;

		private static async Task March(State s, Stack k, Player us) {
			await CatchUp(s, k, us);
			if (k.at.cityAtTile?.owner == us && AdvancedTuning.Get(us, RollKnob) >= .5) {
				LeaveGuards(us, k.units, k.at.cityAtTile);
			}
			List<MapUnit> body = Body(k, us);
			if (body.Count(IsFighter) == 0) {
				log.Debug("{Player} has no fighters left with the stack on its way to {City}", us, k.target.name);
				Dissolve(s, k);
				return;
			}
			if (IsNext(k.at, k.target.location)) {
				Enter(k, Phase.Siege);
				await Siege(s, k, us);
				return;
			}
			Look(s, us, EngineStorage.gameData);
			bool seen = AIFogOfWar.SeesUnitsOn(us, k.target.location);
			if (Turn - k.since > MaxMarchTurns + 1.5f * k.march || (seen && Odds(k.units.Concat(Helpers(s, k)), GarrisonOf(s, us, k.target), LongBombardment) < .8f)) {
				log.Information("{Player} turns back from {City}", us, k.target.name);
				if (!GoOn(s, us, k)) {
					Dissolve(s, k);
				}
				return;
			}
			if (await Sortie(us, k.units, k.at, FieldOdds(us))) {
				await Cover(k, us);
				body = Body(k, us);
				if (body.Count(IsFighter) == 0) {
					return;
				}
			}
			MapUnit lead = Lead(body);
			TilePath path = WayTo(us, k, lead);
			if (path == null) {
				log.Debug("{Player} finds no way to {City} from {Tile}", us, k.target.name, k.at);
				s.noWayUntil[k.target] = Turn + NoWayTurns;
				Dissolve(s, k);
				return;
			}
			await Advance(k, us, path);
			if (IsNext(k.at, k.target.location)) {
				Enter(k, Phase.Siege);
				await Siege(s, k, us);
			}
		}

		// The one the others keep to the way of: a siege engine can't go
		// everywhere they can.
		private static MapUnit Lead(List<MapUnit> body) => body.OrderByDescending(u => u.unitType.isWheeled).ThenBy(u => u.MaxMovementPoints()).ThenBy(u => u.movementPoints.remaining).FirstOrDefault();

		// The main body goes as far along the path as it can this turn, all
		// of it together, fighting its way through what it can beat.
		private static async Task Advance(Stack k, Player us, TilePath path) {
			List<MapUnit> body = Body(k, us);
			while (path.PathLength() > 0 && body.Count > 0 && body.TrueForAll(u => u.movementPoints.canMove)) {
				Tile next = path.PeekNext();
				// A soldier of those we are to attack bars the way. Whoever is
				// going home doesn't begin a war over it.
				if (k.enemy != null && !AtWar(us, k.enemy) && next.unitsOnTile.Exists(u => u.owner == k.enemy)
					&& (k.phase == Phase.Withdraw || k.target?.owner != k.enemy || !Declare(states.GetOrCreateValue(us), us, k.target, body.Count))) {
					return;
				}
				if (HasEnemy(us, next)) {
					if (!await AttackOnce(us, body, next, Odds(body, DefendersOn(us, next)) >= 1.3f ? .35f : SureOdds) || HasEnemy(us, next)) {
						return;
					}
					body = Body(k, us);
					continue;
				}
				path.Next();
				foreach (MapUnit u in body) {
					if (PlayerAI.IsStillOurs(u, us) && u.location == k.at) {
						await u.Move(u.location.DirectionTo(next));
					}
				}
				if (!body.Exists(u => PlayerAI.IsStillOurs(u, us) && u.location == next)) {
					return;
				}
				k.at = next;
				body = Body(k, us);
			}
		}

		// Goes to our nearest city together, and is free there.
		private static async Task Withdraw(State s, Stack k, Player us) {
			await CatchUp(s, k, us);
			List<MapUnit> body = Body(k, us);
			if (GoOn(s, us, k)) {
				return;
			}
			MapUnit lead = Lead(body);
			City home = lead == null ? null : WaysOf(us, lead.unitType.isWheeled ? Gait.Wheels : Gait.Foot).To(k.at).from ?? NearestCity(us, k.at);
			TilePath path = lead == null || home == null || k.at == home.location ? null : WayThrough(us, k.at, new Dictionary<Tile, float> { [home.location] = 0 }, lead);
			if (path == null || Turn - k.since > MaxDistance) {
				Disband(s, k);
				return;
			}
			await Sortie(us, k.units, k.at, SureOdds);
			await Cover(k, us);
			await Advance(k, us, path);
			if (k.at.cityAtTile?.owner == us) {
				Disband(s, k);
			}
		}

		// The soldiers of the other stacks sent against the same city.
		private static IEnumerable<MapUnit> Helpers(State s, Stack k) => s.stacks.Where(o => o != k && o.target == k.target).SelectMany(o => o.units);

		private static List<MapUnit> Body(Stack k, Player us) => k.units.Where(u => PlayerAI.IsStillOurs(u, us) && u.location == k.at).ToList();

		private static bool IsNext(Tile a, Tile b) => a != b && a.neighbors.ContainsValue(b);

		private static bool HasEnemy(Player us, Tile tile) => tile.unitsOnTile.Exists(u => u.owner != us && !u.owner.IsAtPeaceWith(us) && !u.IsLoaded() && u.CanDefendOnLand()
			&& u.CombatBaseStrength(CombatRole.Defense) > 0);

		private static List<Defender> DefendersOn(Player us, Tile tile) {
			float place = 1 + (float)tile.overlayTerrainType.defenseBonus.amount + Fortified;
			return tile.unitsOnTile.Where(u => u.owner != us && !u.owner.IsAtPeaceWith(us) && !u.IsLoaded() && u.CanDefendOnLand())
				.Select(u => new Defender((float)u.CombatBaseStrength(CombatRole.Defense) * place, Math.Max(1, u.CompositeHitPoints()))).ToList();
		}

		// The chance that the unit beats whoever would meet it on the tile.
		private static float Chance(MapUnit u, Tile tile) {
			MapUnit defender = tile.FindTopDefender(u);
			if (!MapUnit.IsMapUnitValid(defender)) {
				return 1;
			}
			TileDirection? from = CombatAI.AttackDirection(u, defender);
			return Empire.ChanceToWin((float)u.StrengthVersus(defender, CombatRole.Attack, from), Math.Max(1, u.CompositeHitPoints()),
				(float)defender.StrengthVersus(u, CombatRole.Defense, from), Math.Max(1, defender.CompositeHitPoints()));
		}

		private static bool CanStrike(MapUnit u, Player us, Tile tile) => PlayerAI.IsStillOurs(u, us) && (IsFighter(u) || IsHerald(u)) && u.movementPoints.canMove && u.CanAttackAgainThisTurn()
			&& !tried.Contains(u) && IsNext(u.location, tile);

		// Attacks the tile with the unit that has the best chance (see
		// Precedence), if it is at least that good. Returns whether it attacked.
		private static async Task<bool> AttackOnce(Player us, List<MapUnit> units, Tile tile, float least) {
			MapUnit best = null;
			float most = float.MinValue;
			foreach (MapUnit u in units) {
				if (!CanStrike(u, us, tile)) {
					continue;
				}
				float chance = Chance(u, tile);
				// An army lost is all its members lost.
				if (u.IsArmy() && !Dares(us, u, tile, chance)) {
					continue;
				}
				if (LikelyEnough(u, chance, least) && Precedence(us, u, chance) is float first && first > most) {
					(best, most) = (u, first);
				}
			}
			if (best == null) {
				return false;
			}
			await Attack(us, best, tile);
			return true;
		}

		private const int MaxSiegeTurns = 10;
		// The turns a stack stands before a city without a blow or a shot.
		private const int MostStill = 3;

		public const string GunsFirstKnob = "GunsFirst";
		private const float CertainOdds = .92f;

		private static async Task Siege(State s, Stack k, Player us) {
			Tile city = k.target.location;
			await CatchUp(s, k, us);
			if (!IsNext(k.at, city)) {
				Enter(k, Phase.March);
				return;
			}
			// Another stack before the same city becomes one with it.
			foreach (Stack o in s.stacks.Where(o => o != k && o.target == k.target && o.phase == Phase.Siege).ToList()) {
				k.units.AddRange(o.units);
				o.units.Clear();
				s.stacks.Remove(o);
			}
			List<MapUnit> body = k.units.Where(u => PlayerAI.IsStillOurs(u, us) && (u.location == k.at || IsNext(u.location, city))).ToList();
			if (!AtWar(us, k.target.owner) && !Strikes(s, k, us, body)) {
				return;
			}
			int fired = 0, silent = 0;
			foreach (MapUnit gun in body.Where(IsGun).ToList()) {
				if (gun.movementPoints.canMove && gun.CanAttackAgainThisTurn() && gun.CanBombardTile(city) && MapUnit.IsMapUnitValid(city.FindTopDefenderForBombard(gun))) {
					++fired;
					await gun.Bombard(city);
				} else {
					++silent;
				}
			}
			AIFogOfWar.Refresh(us);
			Look(s, us, EngineStorage.gameData);
			// Those with two moves could strike on the day they come, but the
			// siege engines fire only the day after.
			bool waits = silent >= 2 && fired == 0 && AdvancedTuning.Get(us, GunsFirstKnob) >= .5;
			bool allOut = !waits && StormsNow(k, us, body, 1.15f);
			float least = allOut ? LeastInStorm(k, us, body) : waits ? CertainOdds : SureOdds;
			while (HasEnemy(us, city) && await AttackOnce(us, body, city, least)) {
				// Reckoned again as it goes.
				allOut = !waits && StormsNow(k, us, body, .9f);
				least = allOut ? Math.Min(least, (float)AdvancedTuning.Get(us, AllOutKnob)) : waits ? CertainOdds : SureOdds;
				k.struck = Turn;
			}
			if (fired > 0) {
				k.struck = Turn;
			}
			if (k.target.owner != us && !HasEnemy(us, city)) {
				MapUnit first = body.Where(u => PlayerAI.IsStillOurs(u, us) && u.movementPoints.canMove && u.CanAttack() && !IsGun(u)).OrderBy(u => u.unitType.attack).ThenBy(Health).FirstOrDefault();
				if (first != null) {
					await first.Move(first.location.DirectionTo(city));
				}
			}
			if (k.target.owner == us || city.cityAtTile != k.target) {
				await Occupy(s, k, us, city);
				return;
			}
			if (await Sortie(us, k.units, k.at, FieldOdds(us))) {
				await Cover(k, us);
			}
			// Those we have, rested, and those on their way against those we see.
			List<MapUnit> left = body.Where(u => PlayerAI.IsStillOurs(u, us)).ToList(), coming = Helpers(s, k).ToList();
			float odds = Odds(left.Concat(coming), Healed(DefendersIn(us, k.target)), LongBombardment);
			bool hopeless = odds < AdvancedTuning.Get(us, HoldKnob);
			// (Nor does it get better for soldiers who do nothing and whom no one
			// comes to help.)
			hopeless |= AdvancedTuning.Get(us, OverrunKnob) >= .5 && coming.Count == 0 && Turn - Math.Max(k.since, k.struck) >= MostStill;
			if (Turn - k.since > MaxSiegeTurns + (coming.Count > 0 ? HelpTurns : 0) || (hopeless && Turn - k.since >= 1)) {
				log.Information("{Player} gives up on {City} for now, odds {Odds:0.0}", us, k.target.name, odds);
				if (!GoOn(s, us, k)) {
					// On the way home most would be picked off: those with some
					// chance here use it.
					float last = (float)AdvancedTuning.Get(us, LastStandKnob);
					while (last > 0 && k.target.owner != us && HasEnemy(us, city) && await AttackOnce(us, body, city, last)) {
					}
					if (k.target.owner == us || city.cityAtTile != k.target) {
						await Occupy(s, k, us, city);
						return;
					}
					Dissolve(s, k);
				}
			}
		}

		// The city is ours (or gone): the stack goes in, but for those with
		// siege engines that can't move any more, and is free for the next.
		private static async Task Occupy(State s, Stack k, Player us, Tile city) {
			if (s.WarOn(k.enemy) is War w) {
				w.lastGain = Turn;
				w.gains.Add((Turn, k.target.residents.Count));
			}
			bool ours = city.cityAtTile?.owner == us;
			log.Information("{Player} takes {City}{Gone}", us, k.target.name, ours ? "" : ", which is no more");
			if (ours) {
				bool gunsStay = k.units.Exists(u => IsGun(u) && u.location == k.at && !u.movementPoints.canMove);
				// Without a proper defender by them, the best of the others stays.
				MapUnit stays = !gunsStay || !MindsGuns(us) || k.units.Exists(u => IsEscort(u) && u.location == k.at) ? null
					: k.units.Where(u => PlayerAI.IsStillOurs(u, us) && u.location == k.at && u.CanDefendOnLand()).OrderByDescending(u => u.unitType.defense * Health(u)).ThenBy(u => u.id.ToString()).FirstOrDefault();
				foreach (MapUnit u in k.units.ToList()) {
					if (PlayerAI.IsStillOurs(u, us) && u.location != city && IsNext(u.location, city) && u.movementPoints.canMove && !(gunsStay && IsEscort(u)) && u != stays) {
						await u.Move(u.location.DirectionTo(city));
					}
				}
			}
			DigIn(k.units, us);
			if (ours ? RollsOn(s, us, k, city) : GoOn(s, us, k)) {
				return;
			}
			Dissolve(s, k);
		}

		public const string RollKnob = "RollOn";

		// Those fit to fight go straight on from a city taken to the next, with
		// the idle there, and the hurt hold it. (On the first day of a war we
		// took a city or two, and after that one in four to seven days: every
		// stack parted once it had its city, and its soldiers attacked another
		// nineteen days later; measured with tools/ai-ladder.)
		private static bool RollsOn(State s, Player us, Stack k, Tile city) {
			if (AdvancedTuning.Get(us, RollKnob) < .5) {
				return false;
			}
			bool Fit(MapUnit u) => PlayerAI.IsStillOurs(u, us) && Health(u) >= ReadyHealth(us) && (u.location == city || u.location == k.at) && !IsRearming(s, u);
			List<MapUnit> fit = k.units.Where(Fit).ToList();
			// (Horsemen don't wait for soldiers on foot.)
			bool fast = fit.Count > 0 && fit.TrueForAll(u => u.MaxMovementPoints() > 1);
			List<MapUnit> idle = s.pool.Where(u => Fit(u) && (IsFighter(u) || IsEscort(u)) && (!fast || u.MaxMovementPoints() > 1)).ToList();
			fit.AddRange(idle);
			if (fit.Count(IsFighter) < 2) {
				return false;
			}
			Tile camp = k.at;
			// Most of them stand in one place; the others catch up.
			k.at = fit.Count(u => u.location == city) * 2 >= fit.Count ? city : camp;
			if (!GoOn(s, us, k, fit)) {
				k.at = camp;
				return false;
			}
			LeaveBehind(s, k, k.units.Where(u => !fit.Contains(u)));
			s.pool.RemoveAll(idle.Contains);
			k.units.AddRange(idle);
			return true;
		}

		// How far a stack in the open goes on to its next target, in tiles
		// and in turns.
		private const int NextDistance = 8, NextTurns = 6;

		// The stack goes straight on to another city near by, if it can expect
		// to take it. Returns whether it does.
		private static bool GoOn(State s, Player us, Stack k, List<MapUnit> rolling = null) {
			List<MapUnit> body = rolling ?? Body(k, us);
			MapUnit lead = Lead(body);
			if (lead == null || body.Count(IsFighter) == 0) {
				return false;
			}
			City before = k.target, best = null;
			float march = 0, margin = rolling == null ? Margin(us) : MarginToGo(us, true);
			// (Whoever has only begun to gather against a city may help later.)
			foreach (City c in Targets(s, us).Where(c => c != before && c.location.continent == k.at.continent && c.location.DistanceTo(k.at) <= NextDistance && AtWar(us, c.owner)
						&& !s.stacks.Exists(o => o != k && o.target == c && (rolling == null || o.phase != Phase.Muster)) && Odds(body, GarrisonOf(s, us, c)) >= margin)
					.OrderByDescending(c => (3 + c.residents.Count) / (3f + c.location.DistanceTo(k.at)))) {
				k.target = c;
				TilePath path = WayTo(us, k, lead);
				if (path != null && path.PathLength() <= NextTurns * lead.MaxMovementPoints()) {
					(best, march) = (c, path.PathLength() / (float)Math.Max(1, lead.MaxMovementPoints()));
					break;
				}
			}
			k.target = best ?? before;
			if (best == null) {
				return false;
			}
			k.enemy = best.owner;
			k.march = march;
			Enter(k, Phase.March);
			log.Information("{Player} goes on to {City} with {Count} units", us, best.name, body.Count);
			return true;
		}

		// The chance at which the stack strikes an enemy next to it in the
		// open, rather than wait to be struck.
		public const string FieldKnob = "FieldOdds";
		public const string FirstBlowKnob = "FirstBlow";

		private static float FieldOdds(Player us) => (float)AdvancedTuning.Get(us, FieldKnob);

		// Strikes the enemies next to the tile when it is likely to win.
		private static async Task<bool> Sortie(Player us, List<MapUnit> units, Tile from, float least) {
			bool any = false;
			foreach (Tile t in from.neighbors.Values) {
				while (t != Tile.NONE && !t.HasCity() && HasEnemy(us, t) && AIFogOfWar.SeesUnitsOn(us, t) && await AttackOnce(us, units, t, least)) {
					any = true;
				}
			}
			return any;
		}

		// A unit that beat an enemy stands where it stood: those that can come
		// back do, and a defender goes to stand by the others.
		private static async Task Cover(Stack k, Player us) {
			foreach (MapUnit u in k.units.Where(u => PlayerAI.IsStillOurs(u, us) && u.location != k.at && IsNext(u.location, k.at)).ToList()) {
				if (u.movementPoints.canMove) {
					await u.Move(u.location.DirectionTo(k.at));
				}
				if (!PlayerAI.IsStillOurs(u, us) || u.location == k.at || u.location.cityAtTile != null || u.location.unitsOnTile.Exists(o => o.owner == us && IsEscort(o))) {
					continue;
				}
				List<MapUnit> escorts = Body(k, us).Where(e => IsEscort(e) && e.movementPoints.canMove).OrderByDescending(e => e.unitType.defense * Health(e)).ToList();
				if (escorts.Count >= 2) {
					await escorts[1].Move(k.at.DirectionTo(u.location));
				}
			}
		}

		// The most attacks on one tile in our land a turn.
		private const int MostStrikes = 6;

		// Strikes the enemies in our land with the idle soldiers that can get
		// to them this turn: in the open they are easier to beat than behind
		// walls, and few come with defenders.
		private static async Task Intercept(State s, Player us) {
			if (AdvancedTuning.Get(us, InterceptKnob) < .5) {
				return;
			}
			List<Tile> tiles = new();
			foreach (Player them in EngineStorage.gameData.players) {
				if (them == us || !AIThreat.IsHostile(us, them)) {
					continue;
				}
				foreach (MapUnit u in them.units) {
					Tile at = u.location;
					if (at != null && at != Tile.NONE && u.IsLandUnit() && !u.IsLoaded() && !at.HasCity() && at.OwningPlayer() == us && AIFogOfWar.SeesUnitsOn(us, at) && !tiles.Contains(at)) {
						tiles.Add(at);
					}
				}
			}
			foreach (Tile tile in tiles.OrderBy(t => NearestCity(us, t) is City c ? c.location.DistanceTo(t) : 99).ThenBy(t => t.Id.ToString())) {
				List<MapUnit> free = us.units.Where(u => IsFighter(u) && u.location != null && u.location.continent == tile.continent && (s.pool.Contains(u) || u.currentAI is not WarCampaign.MemberAI)
					&& !Garrisons.HasPost(u) && u.currentAI is not EscortAI && !u.IsLoaded() && !u.IsLockedInArmy() && Health(u) >= ReadyHealth(us) && u.movementPoints.canMove).ToList();
				if (free.Count == 0) {
					return;
				}
				Reach reach = new(us, tile);
				for (int i = 0; i < MostStrikes && HasEnemy(us, tile); ++i) {
					MapUnit best = free.Where(u => PlayerAI.IsStillOurs(u, us) && !tried.Contains(u) && u.movementPoints.canMove && reach.CostOf(u) <= u.movementPoints.remaining && (!u.IsArmy() || Chance(u, tile) > .85f))
						.OrderByDescending(u => Chance(u, tile)).ThenBy(u => u.id.ToString()).FirstOrDefault();
					if (best == null || Chance(best, tile) < SureOdds) {
						break;
					}
					free.Remove(best);
					await Go(us, best, tile);
				}
			}
		}

		// Storms the enemies that shut someone's way: the Standard AI posts a
		// guard in every narrow pass it holds, and one Pikeman there keeps out
		// a whole army that comes one by one. Those next to it bombard it
		// first, and attack once they are enough together.
		private static async Task Breach(State s, Player us) {
			foreach (Tile tile in s.barriers.OrderBy(t => t.Id.ToString()).ToList()) {
				if (!HasEnemy(us, tile)) {
					continue;
				}
				List<MapUnit> near = us.units.Where(u => u.currentAI is WarCampaign.MemberAI && !u.IsLoaded() && u.location != null && IsNext(u.location, tile)).ToList();
				foreach (MapUnit gun in near.Where(IsGun).ToList()) {
					if (gun.movementPoints.canMove && gun.CanAttackAgainThisTurn() && gun.CanBombardTile(tile) && MapUnit.IsMapUnitValid(tile.FindTopDefenderForBombard(gun))) {
						await gun.Bombard(tile);
					}
				}
				while (HasEnemy(us, tile) && await AttackOnce(us, near, tile, Odds(near.Where(u => CanStrike(u, us, tile)), DefendersOn(us, tile), 0) >= 1.15f ? .25f : SureOdds)) {
				}
				log.Information("{Player} finds {Tile} shut: {Count} units before it, {State}", us, tile, near.Count, HasEnemy(us, tile) ? "still held" : "open now");
				DigIn(near, us);
			}
		}

		// The way for a single unit, keeping off the enemy's land and out of
		// its soldiers' reach where it can. If there is none but through an
		// enemy, that enemy is noted, to be stormed together (see Breach).
		private static TilePath WayFor(Player us, MapUnit u, Tile destination) {
			Danger danger = Danger.Of(us);
			AStarAlgorithm algorithm = new(u);
			if (danger.Any) {
				algorithm.StepPenalty = danger.Penalty;
			}
			TilePath path = algorithm.PathFrom(u.location, destination, u);
			if (path != null && path.PathLength() > 0 || u.location.continent != destination.continent) {
				return path;
			}
			path = WayThrough(us, u.location, new Dictionary<Tile, float> { [destination] = 0 }, u, out List<Tile> steps);
			if (path != null && steps.Find(t => HasEnemy(us, t)) is Tile barrier) {
				states.GetOrCreateValue(us).barriers.Add(barrier);
			}
			return path;
		}

		// How many must go the same way for the enemy to think twice.
		private const int Company = 3;
		// The chance to be killed overnight that a soldier on its way takes.
		public const string NightRiskKnob = "NightRisk";

		// Where a soldier that goes that way ends its turn.
		private static Tile StopOf(Player us, MapUnit u, TilePath path) {
			MovementPoints left = u.movementPoints;
			Tile at = u.location;
			foreach (Tile t in path.path) {
				if (!left.canMove) {
					break;
				}
				left.onUnitMove(TilePath.GetMovementCost(us, at, at.DirectionTo(t), t, u.unitType));
				at = t;
			}
			return at;
		}

		// Goes as far as it can this turn towards the tile, attacking only what
		// it is likely to beat on the way. It stays in a city rather than be
		// caught alone in the open; in company it may go on.
		internal static async Task Go(Player us, MapUnit u, Tile destination, bool company = false) {
			if (!u.movementPoints.canMove || u.location == destination) {
				return;
			}
			Tile from = u.location;
			string why = await GoOnce(us, u, destination, company);
			if (stays != null) {
				string key = !PlayerAI.IsStillOurs(u, us) ? "died" : u.location != from ? "moved" : why;
				stays[key] = stays.GetValueOrDefault(key) + 1;
			}
		}

		// For the logs: what kept soldiers where they were.
		private static Dictionary<string, int> stays;

		private static async Task<string> GoOnce(Player us, MapUnit u, Tile destination, bool company) {
			if (MindsGuns(us)) {
				if (IsGun(u)) {
					return await GoSafely(states.GetOrCreateValue(us), us, u, destination);
				}
				if (StaysWithGuns(states.GetOrCreateValue(us), us, u)) {
					return "stays with siege engines";
				}
			}
			Danger danger = Danger.Of(us);
			TilePath path = WayFor(us, u, destination);
			bool bold = AdvancedTuning.Get(us, BoldKnob) >= .5;
			// (Near the front an enemy can reach nearly every tile. While
			// soldiers left a city only for a tile where nobody could, some 65
			// called to one march never got out of a town; seen with
			// tools/ai-ladder.)
			if (bold && !company && path != null && u.location.cityAtTile?.owner == us && StopOf(us, u, path) is Tile stop && stop.cityAtTile?.owner != us && danger.Catches(u, stop, (float)AdvancedTuning.Get(us, NightRiskKnob))) {
				return "danger";
			}
			while (path != null && path.PathLength() > 0 && u.movementPoints.canMove && PlayerAI.IsStillOurs(u, us)) {
				Tile next = path.PeekNext();
				if (HasEnemy(us, next)) {
					if (!await AttackOnce(us, [u], next, SureOdds) || HasEnemy(us, next)) {
						return "enemy in the way";
					}
					continue;
				}
				if (!u.CanEnter(next)) {
					return "can't enter";
				}
				if (!bold && u.location.cityAtTile?.owner == us && next.cityAtTile?.owner != us && danger.Catches(u, next)) {
					return company ? "danger, in company" : "danger";
				}
				path.Next();
				Tile before = u.location;
				if (!await u.Move(u.location.DirectionTo(next)) || u.location == before) {
					return "couldn't move";
				}
			}
			return path == null ? "no path" : "held";
		}

		// Where the enemies in sight could strike next turn.
		internal sealed class Danger {
			private static readonly ConditionalWeakTable<Player, Danger> cache = new();

			private readonly Player us;
			private readonly int turn;
			// Whether our soldiers in the open don't count as being in their way:
			// they may be gone by tonight.
			private readonly bool ride;
			// The strongest attack that can reach each tile, and how many can.
			private readonly Dictionary<Tile, float> attack = new(ReferenceEqualityComparer.Instance);
			private readonly Dictionary<Tile, int> attackers = new(ReferenceEqualityComparer.Instance);

			public static Danger Of(Player us) => cache.TryGetValue(us, out Danger d) && d.turn == Turn ? d : Refresh(us);

			public static Danger Refresh(Player us) {
				Danger d = new(us, false);
				cache.AddOrUpdate(us, d);
				return d;
			}

			private static readonly ConditionalWeakTable<Player, Danger> workers = new(), guns = new(), strangers = new();

			// As the workers find it, once the army has moved: roads and
			// cities we can't look into always count.
			public static Danger ForWorkers(Player us) => Careful(workers, us);

			// The same for siege engines, before the army has moved, and as things
			// stand after it has.
			public static Danger ForGuns(Player us) => Careful(guns, us, ride: true);
			public static Danger Renew(Player us) {
				guns.Remove(us);
				return ForGuns(us);
			}

			// Where the soldiers of civs at peace with us could strike, were they
			// to declare war: a human does, when there is something to be had.
			public static Danger OfStrangers(Player us) => Careful(strangers, us, atPeace: true);

			private static Danger Careful(ConditionalWeakTable<Player, Danger> of, Player us, bool atPeace = false, bool ride = false) {
				if (!of.TryGetValue(us, out Danger d) || d.turn != Turn) {
					of.AddOrUpdate(us, d = new(us, true, atPeace, ride));
				}
				return d;
			}

			public bool Threatens(Tile t) => attack.ContainsKey(t);

			public int Attackers(Tile t) => attackers.GetValueOrDefault(t);
			public float Strength(Tile t) => attack.GetValueOrDefault(t);

			// The moves of the fastest attacker the civ knows how to build.
			private static int MovesOf(Player other) => Math.Max(1, EngineStorage.gameData.unitPrototypes.Where(p => p.attack > 0 && Empire.IsSoldier(p) && !p.unproducible && p.IsProducibleBy(other.civilization)
				&& (p.requiredTech == null || other.knownTechs.Contains(p.requiredTech.id))).Max(p => (int?)p.movement) ?? 1);

			private Danger(Player us, bool roads, bool atPeace = false, bool ride = false) {
				this.us = us;
				this.ride = ride;
				turn = Turn;
				foreach (Player other in EngineStorage.gameData.players) {
					if (other == us || AIThreat.IsHostile(us, other) == atPeace || atPeace && (other.IsIndependent || other.defeated)) {
						continue;
					}
					// Out of a city we can't look into, someone may come: on
					// horseback, to be on the safe side.
					if (roads && !other.IsIndependent) {
						float hidden = Empire.Of(us).EnemyAttack;
						int moves = ride ? MovesOf(other) : 1;
						foreach (City c in other.cities) {
							if (AIFogOfWar.KnowsTile(us, c.location) && !AIFogOfWar.SeesUnitsOn(us, c.location)) {
								Spread(other, c.location, moves, hidden, null);
							}
						}
					}
					foreach (MapUnit u in other.units) {
						Tile at = u.location;
						if (at == null || at == Tile.NONE || !u.IsLandUnit() || !u.CanAttack() || u.IsLoaded() || !AIFogOfWar.SeesUnitsOn(us, at) || !u.IsSeenBy(us)) {
							continue;
						}
						float strength = (float)u.CombatBaseStrength(CombatRole.Attack);
						if (roads) {
							Spread(other, at, Math.Max(1, u.MaxMovementPoints()), strength, u.unitType);
							continue;
						}
						foreach (Tile t in at.GetTilesWithinRankDistance(Math.Max(1, u.MaxMovementPoints()))) {
							if (t != Tile.NONE && t.IsLand() && strength > attack.GetValueOrDefault(t)) {
								attack[t] = strength;
							}
						}
					}
				}
			}

			// Marks every tile an enemy could attack next turn, by the roads it
			// may use too: three tiles a move in its own land.
			private void Spread(Player other, Tile from, float moves, float strength, UnitPrototype type) {
				Dictionary<Tile, float> left = new(ReferenceEqualityComparer.Instance) { [from] = moves };
				HashSet<Tile> struck = new(ReferenceEqualityComparer.Instance);
				Queue<Tile> open = new();
				open.Enqueue(from);
				while (open.TryDequeue(out Tile t)) {
					float have = left[t];
					foreach ((TileDirection dir, Tile n) in t.neighbors) {
						if (n == Tile.NONE || !n.IsLand() || (type != null && !type.CanMoveBetween(t, n))) {
							continue;
						}
						if (strength > attack.GetValueOrDefault(n)) {
							attack[n] = strength;
						}
						if (struck.Add(n)) {
							attackers[n] = attackers.GetValueOrDefault(n) + 1;
						}
						// It must fight whoever of ours is there first.
						if (n.cityAtTile?.owner == us || !ride && n.unitsOnTile.Exists(o => o.owner == us && o.CanDefendOnLand())) {
							continue;
						}
						float then = have - TilePath.GetMovementCost(other, t, dir, n, type);
						if (then > .001f && then > left.GetValueOrDefault(n) + .001f) {
							left[n] = then;
							open.Enqueue(n);
						}
					}
				}
			}

			public bool Any => attack.Count > 0 || EngineStorage.gameData.players.Exists(p => p != us && !p.IsIndependent && !p.defeated && AtWar(us, p));

			public float Penalty(Tile t) => t.cityAtTile?.owner == us ? 0
				: (attack.ContainsKey(t) ? 3 : 0) + (AIThreat.IsHostileTerritory(us, t) ? 2 : 0);

			// Whether an enemy would likely beat the unit there.
			public bool Catches(MapUnit u, Tile t, float risk = .4f) {
				if (!attack.TryGetValue(t, out float strength)) {
					return false;
				}
				float defence = (float)u.CombatBaseStrength(CombatRole.Defense) * (1 + (float)t.overlayTerrainType.defenseBonus.amount);
				return Empire.ChanceToWin(strength, 3, defence, Math.Max(1, u.CompositeHitPoints())) > risk;
			}
		}

		////////////////////////////////////////////////////////////////////
		// Peace

		// Never with a civ we are conquering, unless it is getting the better
		// of us.
		public static bool RefusesPeace(Player us, Player them) => IsVictim(us, them)
			&& !(Resolute(us) && (UpperHand(us, them) < LostCause || (ByArmy(us) ? Force(us, them) < LostCause : Edge(us, them) < LostCause * AdvancedTuning.Get(us, EdgeKnob) || Outmatched(us, them))));

		// How much smaller and weaker we must be to be glad of peace.
		private const float LostCause = .7f;

		// What peace with a civ as big and strong as we are is worth to us, in
		// gold: one that declares war on us of its own accord takes seven
		// cities on average, one hired against us half a city (measured with
		// tools/ai-ladder).
		private const int PeaceWorth = 400;

		// Makes peace with everyone else we are at war with, on equal terms if
		// they'll have it, or for a little gold. With BuyPeace we ask as soon as
		// they will talk, as a human would, and pay what they ask: in gold, techs
		// or gold per turn.
		public static void SeekPeace(Player us, GameData gameData) {
			if (!On(us)) {
				return;
			}
			if (Resolute(us) && us.cities.Count > 0) {
				// One who has just attacked us may be the one to conquer.
				State now = states.GetOrCreateValue(us);
				CountCities(now, us);
				ReviewWars(now, us, gameData);
			}
			bool buys = AdvancedTuning.Get(us, BuyPeaceKnob) >= .5;
			foreach (Player them in gameData.players.ToList()) {
				if (them == us || them.isHuman || them.IsIndependent || them.defeated || !AtWar(us, them) || gameData.AreInLockedWar(us, them) || RefusesPeace(us, them)
						|| !them.WillAcceptCommunicationFrom(us, gameData.turn)) {
					continue;
				}
				if (buys) {
					BuyPeace(us, them, gameData);
					continue;
				}
				if (states.TryGetValue(us, out State s) && s.stacks.Exists(k => k.enemy == them && k.phase is Phase.March or Phase.Siege)
						|| PeaceAI.AlliedAgainst(us, them) || !us.WillAcceptCommunicationFrom(them, gameData.turn)) {
					continue;
				}
				TradeOffer weWant = new() { partOfPeaceTreaty = true };
				foreach (int gold in new[] { 0, us.gold / 10, us.gold / 4, us.gold / 2 }.Distinct()) {
					TradeOffer weGive = new() { partOfPeaceTreaty = true };
					if (gold > 0) {
						weGive.gold = gold;
					}
					if (TradeOffer.ProblemWithDeal(gameData, us, them, weGive, weWant) == null && them.WouldAcceptDealFrom(gameData, us, weGive, weWant)) {
						log.Information("{Player} makes peace with {Other} for {Gold} gold", us, them, gold);
						us.ExecuteDeal(gameData, them, weWant, weGive);
						break;
					}
				}
			}
		}

		// What a Standard AI asks for peace, in gold (see
		// PeaceAI.Civ3AcceptsPeace); of others we only know the answer.
		private static int PriceOfPeace(Player us, Player them, GameData gameData) {
			return Civ3War.On(them) ? Math.Max(0, Civ3Talks.WantsPeace(gameData, us, them) - Civ3Talks.WantsPeace(gameData, them, us)) : 0;
		}

		// The gold kept for peace while a neighbour is stronger than we are, and
		// the most saved up.
		private const int StandingFund = 150, MostFund = 600;
		// The turn from which it is kept: hardly anyone goes to war before, and
		// the gold for it would come out of the race for Philosophy.
		public const string FundTurnKnob = "FundTurn";

		// The gold to have at hand for peace: what those who fight us, and whom
		// we don't mean to conquer, ask for it now, and what a stronger neighbour
		// would when it comes to that. (For want of 120 gold the ladder's AI once
		// lost its last nine cities.)
		public static (int asked, int fund) PeaceFund(Player us, GameData gameData) {
			if (!On(us) || AdvancedTuning.Get(us, BuyPeaceKnob) < .5 || us.cities.Count == 0) {
				return (0, 0);
			}
			State s = states.GetOrCreateValue(us);
			if (s.fundTurn != gameData.turn) {
				int asked = 0;
				bool menaced = false;
				foreach (Player them in gameData.players) {
					if (them == us || them.IsIndependent || them.defeated || them.isHuman || !TryGetRelationship(us, them, out _)) {
						continue;
					}
					if (!AtWar(us, them)) {
						menaced |= gameData.turn >= AdvancedTuning.Get(us, FundTurnKnob) && UpperHand(us, them) < 1 && Within(us, them).Count > 0;
					} else if (!RefusesPeace(us, them) && !gameData.AreInLockedWar(us, them)) {
						asked += PriceOfPeace(us, them, gameData);
					}
				}
				(s.fundTurn, s.fund) = (gameData.turn, (Math.Min(MostFund, asked), Math.Min(MostFund, Math.Max(asked, menaced ? StandingFund : 0))));
			}
			return s.fund;
		}

		public const string TermsKnob = "PeaceTerms";

		// What a town is worth to us in a treaty, in gold: less, the further off it
		// lies.
		internal static float WorthInGold(Player us, City city) {
			float away = us.cities.Where(c => c.location.continent == city.location.continent).Select(c => (float)c.location.DistanceTo(city.location)).DefaultIfEmpty(-1).Min();
			return WorthOf(us, city) * CitizenShields * GoldAShield * (away < 0 ? AwayWeight : 1 / (1 + Math.Max(0, away - HomeDistance) / NearDistance));
		}

		// HEURISTIC: what a shield is worth in gold, and how far off a town may
		// lie as if it were ours all along.
		private const float GoldAShield = 2, HomeDistance = 4;

		// Has them pay for a peace that is worth more to them than to us, as a
		// human would: with towns, techs or gold. (17 of 30 treaties we signed
		// cost us nothing, some with civs a hundredth of our strength, and we
		// asked for nothing; measured with tools/ai-ladder.)
		private static bool ChargesForPeace(Player us, Player them, GameData gameData, float upperHand) {
			if (AdvancedTuning.Get(us, TermsKnob) < .5 || !Civ3War.On(them)) {
				return false;
			}
			int worth = Civ3Talks.WantsPeace(gameData, them, us) - Civ3Talks.WantsPeace(gameData, us, them);
			if (worth <= 0) {
				return false;
			}
			foreach (TradeOffer weWant in Broker.WaysToCharge(gameData, us, them, worth)) {
				weWant.partOfPeaceTreaty = true;
				TradeOffer weGive = new() { partOfPeaceTreaty = true };
				int turns = PeaceAI.WarTurns(gameData, us, them);
				if (TradeOffer.ProblemWithDeal(gameData, us, them, weGive, weWant) == null && them.WouldAcceptDealFrom(gameData, us, weGive, weWant)
						&& us.ExecuteDeal(gameData, them, weWant, weGive)) {
					log.Information("{Player} sells peace to {Other} for {Gold} gold, {Techs} and {Cities}, worth {Worth} to it, {Turns} turns into the war, {Hand:0.00}", us, them,
						weWant.gold ?? 0, string.Join(", ", weWant.techs.Select(t => t.Name)), string.Join(", ", weWant.cities.Select(c => $"{c.name} ({c.residents.Count})")), worth, turns, upperHand);
					return true;
				}
			}
			log.Debug("{Player} gets nothing from {Other} for peace, worth {Worth} to it", us, them, worth);
			return false;
		}

		// Makes peace for the least they'd take, if that is no more than it is
		// worth to us.
		private static void BuyPeace(Player us, Player them, GameData gameData) {
			float upperHand = UpperHand(us, them);
			// An ally who still fights them isn't left alone with them unless
			// they get the better of us.
			if (upperHand >= 1 && PeaceAI.AlliedAgainst(us, them)) {
				return;
			}
			int price = PriceOfPeace(us, them, gameData), most = (int)(PeaceWorth / Math.Clamp(upperHand, .4f, 3));
			if (price == 0 && ChargesForPeace(us, them, gameData, upperHand)) {
				return;
			}
			if (price > most) {
				log.Debug("{Player} finds peace with {Other} too dear: {Price} gold, {Hand:0.00}", us, them, price, upperHand);
				return;
			}
			bool made = Broker.WithoutScience(us, () => {
				foreach (TradeOffer weGive in Broker.WaysToPay(gameData, us, them, price)) {
					if (weGive.cities.Count > 0 && upperHand >= 1) {
						continue;
					}
					weGive.partOfPeaceTreaty = true;
					TradeOffer weWant = new() { partOfPeaceTreaty = true };
					int turns = PeaceAI.WarTurns(gameData, us, them);
					if (TradeOffer.ProblemWithDeal(gameData, us, them, weGive, weWant) == null && them.WouldAcceptDealFrom(gameData, us, weGive, weWant)
							&& us.ExecuteDeal(gameData, them, weWant, weGive)) {
						log.Information("{Player} buys peace with {Other} for {Gold} gold, {PerTurn} a turn, {Techs} techs and {Cities} cities, {Turns} turns into the war, {Hand:0.00}", us, them,
							weGive.gold ?? 0, weGive.goldPerTurn, weGive.techs.Count, weGive.cities.Count, turns, upperHand);
						return true;
					}
				}
				return false;
			});
			if (!made) {
				log.Debug("{Player} can't pay {Other} the {Price} gold it asks for peace, with {Gold}", us, them, price, us.gold);
			}
		}
	}
}
