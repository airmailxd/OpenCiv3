using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using C7GameData;
using C7GameData.AIData;
using Serilog;
using static C7GameData.PlayerRelationship;

namespace C7Engine.AI.UnitAI {
	// What Civ3's AI has each of its land fighters do on its turn: attackers
	// (Civ3 FUN_00452860), defenders (FUN_00454600), siege engines
	// (FUN_00457310) and armies (FUN_00457990), and in Civ3WarAI_Ships.cs its
	// warships. Each routine is a list of
	// things to do, of which the unit does the first it can. See Civ3War for
	// what the units share, and doc/ai-review-2026-10.md for what is left
	// out. The posts outside cities are in Civ3WarAI_Posts.cs.
	public partial class Civ3WarAI : C7GameData.UnitAI {
		private static readonly ILogger log = Log.ForContext<Civ3WarAI>();

		// A certain win.
		private const int Sure = 0x400;

		// How far, in tiles, a unit looks for something to attack; and how
		// far a raider does.
		private const int AttackRadius = 8;
		private const int RaidRadius = 4;

		// How many turns away a unit goes with another as its escort (the
		// executable's constant at 0x6a1a3c).
		private const int EscortTurns = 4;

		// Switch no-civ3-fresh-paths: a unit keeps to its way for as many
		// turns as it takes, whatever turns up beside it, and takes a city
		// with only workers or siege engines in it for a guarded one.
		public const string FreshPathsOff = "no-civ3-fresh-paths";

		// What a unit has in mind from turn to turn. Kept by unit, as its AI
		// is dropped when it fortifies.
		private sealed class Mind {
			public MapUnit charge;
			// Its way, for the rest of this turn.
			public Queue<Tile> path;
			public int pathTurn;
			public Tile destination;
			// The way to its charge, which it checks at every step.
			public Queue<Tile> wayToCharge;
			public bool raider;
			public bool explores;
		}

		private static readonly ConditionalWeakTable<MapUnit, Mind> minds = new();

		private readonly Player player;
		private readonly MapUnit unit;
		private readonly Mind mind;
		private Reach reach;

		public Civ3WarAI(MapUnit unit, Player player) {
			this.unit = unit;
			this.player = player;
			mind = minds.GetOrCreateValue(unit);
		}

		private enum Kind { Attacker, Defender, Siege, Army, Ship, Leader, Explorer }

		private static Kind KindOf(MapUnit u) {
			return u.IsWaterUnit() ? Kind.Ship
				: u.IsLeader() ? Kind.Leader
				: PlaysExplorer(u) ? Kind.Explorer
				: u.IsArmy() ? Kind.Army
				: PlayerAI.IsArtillery(u) ? Kind.Siege
				: StockWarPlotting.IsOffensive(u) ? Kind.Attacker : Kind.Defender;
		}

		// Whether a fortified unit has nothing to think about: it holds a
		// city that needs it.
		internal static bool StaysPut(MapUnit unit, Player player) {
			return KindOf(unit) is not (Kind.Ship or Kind.Leader or Kind.Army or Kind.Explorer) && unit.location.cityAtTile is City city && city.owner == player && HoldsCity(unit, player, city);
		}

		public C7GameData.UnitAI.MoveResult PlayTurnImpl(Player player, MapUnit unit) {
			if (unit.currentAI is EscortAI or ExplorerAI) {
				// It has found other work, and done its turn of it.
				unit.SkipTurn();
				return C7GameData.UnitAI.Result.InProgress;
			}
			return C7GameData.UnitAI.MoveResult.MoveRequested(Act());
		}

		public string SummarizePlan() {
			return "Civ3WarAI: " + (mind.explores ? $"exploring, to {mind.destination}" : mind.raider ? "raiding" : mind.charge != null ? $"with {mind.charge}" : mind.destination != null ? $"to {mind.destination}" : "at ease");
		}

		public void UpdateOnDeath() { }

		// Does one thing; false once the unit is gone.
		private async Task<bool> Act() {
			AIFogOfWar.Refresh(player);
			reach = new Reach(unit, player);
			try {
				return await ActNow();
			} finally {
				reach.Done();
			}
		}

		private async Task<bool> ActNow() {
			ForgetOldPath();
			float moves = unit.movementPoints.remaining;
			Tile from = unit.location;
			if (mind.charge != null && !IsOurs(mind.charge)) {
				mind.charge = null;
			}
			bool acted;
			if (player.isBarbarians) {
				acted = await PlayBarbarian();
			} else if (mind.explores && await KeepExploring()) {
				acted = true;
			} else if (!IsOurs(unit)) {
				return false;
			} else if (KindOf(unit) == Kind.Ship) {
				acted = PlaysMissileSub(unit) ? await PlayMissileSub() : await PlayShip();
			} else if (KindOf(unit) == Kind.Leader) {
				acted = await PlayLeader();
			} else if (KindOf(unit) == Kind.Explorer) {
				acted = await PlayExplorer();
			} else if (unit.hasAttackedThisTurn && !unit.CanAttackAgainThisTurn()) {
				mind.path = null;
				acted = await FallBack();
			} else {
				// Siege engines go on only with an escort (see PlaySiege).
				acted = (KindOf(unit) != Kind.Siege && await ContinuePath()) || KindOf(unit) switch {
					Kind.Army => await PlayArmy(),
					Kind.Siege => await PlaySiege(),
					Kind.Attacker => await PlayAttacker(),
					_ => await PlayDefender(),
				};
			}
			if (!IsOurs(unit)) {
				return false;
			}
			if (!acted || (unit.location == from && unit.movementPoints.remaining == moves && unit.currentAI == this)) {
				Rest();
			}
			return true;
		}

		// Civ3's units think afresh each turn: each one's turn starts by
		// forgetting its way (0x4699b3), so one marching on a city turns
		// aside for an empty one it comes past.
		private void ForgetOldPath() {
			int turn = EngineStorage.gameData.turn;
			if (mind.pathTurn != turn) {
				mind.wayToCharge = null;
				if (!AiExperiments.Has(player, FreshPathsOff)) {
					mind.path = null;
				}
			}
			mind.pathTurn = turn;
		}

		private bool IsOurs(MapUnit u) => PlayerAI.IsStillOurs(u, player);

		// Fortifies the unit, without the animation if it stands so already.
		private bool Rest() {
			mind.path = null;
			unit.Fortify();
			return true;
		}

		private bool Hurt => unit.CompositeHitPoints() < unit.CompositeMaxHitPoints();
		private int Damage => unit.CompositeMaxHitPoints() - unit.CompositeHitPoints();
		private City OurCityHere => unit.location.cityAtTile is City c && c.owner == player ? c : null;
		private int Aggression => StockWarPlotting.EffectiveAggressionLevel(EngineStorage.gameData, player);

		// ---- Attackers ----

		private async Task<bool> PlayAttacker() {
			int land = unit.location.continent;
			if (OurCityHere is City city && HoldsCity(unit, player, city)) {
				return Rest();
			}
			if (await Escort(u => u.IsLeader()) || (!player.cities.Any(c => c.location.continent == land) && await Escort(u => u.unitType.isSettler))) {
				return true;
			}
			if (HoldsPost(defender: false)) {
				return Rest();
			}
			if (JoinArmyHere() || BoardShipHere()) {
				return true;
			}
			if (OurCityHere != null && Hurt) {
				return Rest();
			}
			if (AirliftToTheFront() || Paradrop() || BoardHelicopterHere()) {
				return true;
			}
			if (await FillEmptyCity(1)) {
				return true;
			}
			City target = Civ3War.TargetCity(player, land);
			(Tile prey, int value) = BestAttack(0x100 + 8 * Aggression);
			if (prey != null && (prey != target?.location || value >= 0x200 + 8 * Aggression) && await Go(prey)) {
				return true;
			}
			if (Hurt && await Heal()) {
				return true;
			}
			if (EscortsNeedRest()) {
				return await PillageHere() || Rest();
			}
			if (await WalkToArmy()) {
				return true;
			}
			if (target != null && reach.TurnsTo(target.location) > 0) {
				if (Defended(target.location) && Civ3Marches.IsAhead(unit, player, target)) {
					return await PillageHere() || Rest();
				}
				if (await Go(target.location)) {
					return true;
				}
			}
			if (await PillageHere() || await WalkToShip(EscortTurns) || (target != null && await BecomeRaider(1))) {
				return true;
			}
			if (await Escort(u => u.unitType.isSettler) || await Explore(target)) {
				return true;
			}
			if (BestOnLandmass(target, siegeOrArmy: false) is Tile far && await Go(far)) {
				return true;
			}
			if (await WalkToShip(int.MaxValue)) {
				return true;
			}
			return Idle() || await FallBack();
		}

		// ---- Defenders ----

		private async Task<bool> PlayDefender() {
			int land = unit.location.continent;
			City city = OurCityHere;
			if (city != null && HoldsCity(unit, player, city)) {
				mind.charge = null;
				return Rest();
			}
			if (mind.charge != null && await FollowCharge()) {
				return true;
			}
			if (await Escort(u => u.IsLeader()) || await Escort(u => u.IsArmy() && u.PassengerCount() > 0 && !Slower(unit, u)) || await Escort(u => u.unitType.isSettler)) {
				return true;
			}
			if (HoldsPost(defender: true)) {
				return Rest();
			}
			if (BoardShipHere()) {
				return true;
			}
			if (city != null && Hurt) {
				return Rest();
			}
			if (AirliftToDefend() || BoardHelicopterHere()) {
				return true;
			}
			if (await FillEmptyCity(3) || await Escort(MarchesOut)) {
				return true;
			}
			(Tile prey, _) = BestAttack(0x200 + 8 * Aggression);
			if (prey != null && await Go(prey)) {
				return true;
			}
			if (Hurt && await Heal()) {
				return true;
			}
			City target = Civ3War.TargetCity(player, land);
			if (target != null && await BecomeRaider(2)) {
				return true;
			}
			if (await PillageHere() || await PillageNear(1)) {
				return true;
			}
			City needy = Nearest(player.cities.Where(c => c.location.continent == land && c != city
				&& Defenders(player, c.location, unit) < Civ3Production.WantedDefenders(c, player)), c => c.location);
			if (needy != null && await Go(needy.location)) {
				return true;
			}
			if (await GoToPost() || (ExplorersOn(player) && await Explore(target))) {
				return true;
			}
			if (await Escort(u => !u.IsArmy() && StockWarPlotting.IsOffensive(u) && !Slower(unit, u))) {
				return true;
			}
			return await PillageNear(int.MaxValue) || await FallBack();
		}

		private static bool Slower(MapUnit a, MapUnit b) => a.unitType.movement < b.unitType.movement;

		// ---- Siege engines ----

		// Civ3's Unit_ai_move_artillery (0x457310). A siege engine never
		// marches alone: only while a unit that escorts it is on its tile,
		// can move and has no wounds to heal. Without one it bombards what it
		// can from where it is, or falls back from an enemy within 3 tiles,
		// or digs in and waits.
		private async Task<bool> PlaySiege() {
			if (OurCityHere is City home && GunsWanted(player, home) >= Guns(player, home.location)) {
				mind.path = null;
				return await BombardBest() || Rest();
			}
			List<MapUnit> with = Escorts().Where(u => u.location == unit.location).ToList();
			if (!with.Any(u => u.movementPoints.canMove && (u.hitPointsRemaining >= u.maxHitPoints || u.HealRateAt(u.location) <= 0))) {
				mind.path = null;
				if (with.Count == 0 && OurCityHere == null && Civ3War.StrangersNear(player, unit.location, 3, atWar: true)) {
					return await FallBack();
				}
				return await BombardBest() || Rest();
			}
			if (await BombardBest() || await ContinuePath()) {
				return true;
			}
			if (EscortsNeedRest()) {
				return Rest();
			}
			if (Civ3War.TargetCity(player, unit.location.continent) is City target && AtWar(player, target.owner)) {
				Tile place = Nearest(target.location.GetTilesWithinRankDistance(Math.Max(1, unit.unitType.bombardRange))
					.Where(t => t.DistanceTo(target.location) <= unit.unitType.bombardRange && t.IsLand() && unit.CanEnterPeacefully(t)), t => t);
				if (place != null && place != unit.location && await Go(place)) {
					return true;
				}
			}
			return await FallBack();
		}

		private static int Guns(Player player, Tile tile) {
			return tile.unitsOnTile.Count(u => u.owner == player && PlayerAI.IsArtillery(u));
		}

		// How many siege engines the city keeps: one, for a metropolis.
		private static int GunsWanted(Player player, City city) {
			return Civ3Production.SizeClass(player, city) >= 2 ? 1 : 0;
		}

		// Whether a siege engine wants an escort: it is out in the field, or
		// one a city can spare, with a city to march on.
		private bool MarchesOut(MapUnit u) {
			if (!PlayerAI.IsArtillery(u)) {
				return false;
			}
			if (u.location.cityAtTile is not City city || city.owner != player) {
				return true;
			}
			return Guns(player, u.location) > GunsWanted(player, city)
				&& Civ3War.TargetCity(player, u.location.continent) is City target && AtWar(player, target.owner);
		}

		private async Task<bool> BombardBest() {
			if (BestBombardment() is Tile mark) {
				log.Information("{Unit} bombards {Tile}", unit, mark);
				await unit.Bombard(mark);
				if (IsOurs(unit)) {
					unit.movementPoints.onUnitMove(1);
				}
				return true;
			}
			return false;
		}

		// The tile in range most worth bombarding (Civ3 FUN_0044e330): for
		// the units there by their cost, and a little for a city's size and
		// a tile's improvements.
		private Tile BestBombardment() {
			if (!unit.CanAttackAgainThisTurn()) {
				return null;
			}
			Tile best = null;
			double bestValue = 0;
			foreach (Tile t in unit.location.GetTilesWithinRankDistance(Math.Max(1, unit.unitType.bombardRange))) {
				double value = t == unit.location ? 0 : BombardValue(t, inSight: true);
				if (value > bestValue) {
					bestValue = value;
					best = t;
				}
			}
			return best;
		}

		// What a tile is worth bombarding, 0 for nothing. Out of sight only
		// what we remember of it counts.
		internal double BombardValue(Tile t, bool inSight) {
			bool seen = AIFogOfWar.SeesUnitsOn(player, t);
			if (!seen && (inSight || !player.tileKnowledge.isTileKnown(t))) {
				return 0;
			}
			List<MapUnit> there = seen ? t.UnitsSeenBy(player).Where(u => u.owner != player && AtWar(player, u.owner)).ToList() : new();
			bool hostileLand = t.OwningPlayer() is Player lord && lord != player && AtWar(player, lord);
			if ((there.Count == 0 && !hostileLand) || (seen && t.unitsOnTile.Any(u => u.owner != player && !AtWar(player, u.owner))) || (inSight && !(unit.IsAirUnit() ? unit.CanAirBombTile(t) : unit.CanBombardTile(t)))) {
				return 0;
			}
			double value = 0;
			foreach (MapUnit u in there) {
				bool lethal = u.IsWaterUnit() ? unit.unitType.isSeaBombardmentLethal : unit.unitType.isLandBombardmentLethal;
				if ((u.IsLandUnit() || (u.IsWaterUnit() && !unit.IsLandUnit())) && (u.CompositeHitPoints() > 1 || lethal)) {
					value += u.unitType.shieldCost * (lethal ? 10 : 1);
				}
			}
			if (t.cityAtTile is City c) {
				value += (c.residents.Count > 1 ? 1 : 0) + (c.constructed_buildings.Count > 0 ? 1 : 0)
					+ (c == Civ3War.TargetCity(player, t.continent) ? 2 : 0);
			} else if (hostileLand && t.IsLand()) {
				value += PillageValue(t) / 64.0;
			}
			return value;
		}

		// ---- Armies ----

		// Turns what armies have of Civ3's beyond the fighting (holding and
		// filling cities, going to sea) off, for trials against it.
		public const string ArmiesOff = "no-civ3-armies";

		private async Task<bool> PlayArmy() {
			// Filling it is the engine's own way (see ArmyAI): in Civ3 the
			// units walk up to an army and load; here only the city that
			// raised it can fill it.
			if (unit.CanTakeMembersHere() && unit.PassengerCount() < unit.Capacity()) {
				ArmyAI.Recruit(unit, player);
				if (unit.PassengerCount() < unit.Capacity() && (unit.PassengerCount() < 2 || ArmyAI.RecruitsOnTheWay(unit, player))) {
					unit.SkipTurn();
					return true;
				}
				reach = new Reach(unit, player);
			}
			if (unit.PassengerCount() == 0) {
				return await FallBack();
			}
			bool civ3 = !AiExperiments.Has(player, ArmiesOff);
			if (civ3 && OurCityHere is City held && Strength(player, held.location) < 3) {
				return Rest();
			}
			if (civ3 && (await FillEmptyCity(1) || (3 * Damage > unit.CompositeMaxHitPoints() && await Heal()))) {
				return true;
			}
			(Tile prey, _) = BestAttack(0x200 + 8 * Aggression);
			if (prey != null && await Go(prey)) {
				return true;
			}
			if (3 * Damage >= unit.CompositeMaxHitPoints() && await Heal()) {
				return true;
			}
			if (Civ3War.TargetCity(player, unit.location.continent) is City target && await Go(target.location)) {
				return true;
			}
			if (Hurt && await Heal()) {
				return true;
			}
			if (BestOnLandmass(null, siegeOrArmy: true) is Tile far && await Go(far)) {
				return true;
			}
			if (civ3 && (BoardShipHere() || await WalkToShip(int.MaxValue))) {
				return true;
			}
			return await FallBack();
		}

		private bool CanJoin(MapUnit army) {
			return army.owner == player && army.IsArmy() && army.CanTakeMembersHere() && army.FreeCapacity() > 0 && unit.unitType.CanJoinArmy();
		}

		private bool JoinArmyHere() {
			MapUnit army = unit.location.unitsOnTile.Find(CanJoin);
			if (army == null) {
				return false;
			}
			unit.Wake();
			unit.BoardTransport(army);
			return unit.IsLoaded();
		}

		private async Task<bool> WalkToArmy() {
			MapUnit army = Nearest(player.units.Where(u => u.location != unit.location && u.location?.continent == unit.location.continent && CanJoin(u)), u => u.location);
			return army != null && await Go(army.location);
		}

		// ---- Going to sea ----

		// Boards a transport in this port that sails against an enemy (see
		// Civ3TransportAI).
		private bool BoardShipHere() {
			if (OurCityHere is not City port || Civ3TransportAI.ShipFor(unit, port) is not MapUnit ship) {
				return false;
			}
			mind.charge = null;
			mind.path = null;
			unit.Wake();
			unit.BoardTransport(ship);
			return unit.IsLoaded();
		}

		// Goes to the nearest port with such a transport.
		private async Task<bool> WalkToShip(int turns) {
			City port = Nearest(player.cities.Where(c => c != OurCityHere && c.location.continent == unit.location.continent
				&& Civ3TransportAI.ShipFor(unit, c) != null), c => c.location, turns);
			return port != null && await Go(port.location);
		}

		// ---- Holding cities ----

		internal static int Defenders(Player player, Tile tile, MapUnit except = null) {
			return tile.unitsOnTile.Count(u => u != except && u.owner == player && !u.IsLoaded() && StockWarPlotting.IsDefensive(u));
		}

		// A city holds on to its first defenders, as many as it wants (see
		// Civ3Production.WantedDefenders), and to its first units of any
		// kind, a defender counting as two attackers.
		private static bool HoldsCity(MapUnit unit, Player player, City city) {
			if (StockWarPlotting.IsDefensive(unit) && !unit.IsArmy()) {
				return Defenders(player, city.location, unit) < Civ3Production.WantedDefenders(city, player);
			}
			if (!StockWarPlotting.IsOffensive(unit)) {
				return false;
			}
			return Strength(player, city.location) <= 2;
		}

		private static int Strength(Player player, Tile tile) {
			int attackers = 0, armies = 0;
			foreach (MapUnit u in tile.unitsOnTile) {
				if (u.owner != player || u.IsLoaded()) {
					continue;
				}
				if (u.IsArmy()) {
					++armies;
				} else if (StockWarPlotting.IsOffensive(u) && u.currentAI is not EscortAI) {
					++attackers;
				}
			}
			return 2 * Defenders(player, tile) + armies + attackers;
		}

		// Goes to a city of ours that is all but empty, or into an empty one
		// of an enemy or of a civ we plot against (Civ3 FUN_0044f660).
		private async Task<bool> FillEmptyCity(int turns) {
			bool ours(City c) => c.owner == player && c != OurCityHere && Strength(player, c.location) < 2;
			bool theirs(City c) => !c.owner.IsIndependent && Civ3War.IsEnemy(player, c.owner, true) && AIFogOfWar.SeesUnitsOn(player, c.location) && !Defended(c.location);
			City city = Nearest(EngineStorage.gameData.cities.Where(c => c.location.continent == unit.location.continent
				&& c.location.DistanceTo(unit.location) <= turns * 9 && ours(c)), c => c.location, turns);
			city ??= Nearest(EngineStorage.gameData.cities.Where(c => c.location.continent == unit.location.continent
				&& c.location.DistanceTo(unit.location) <= turns * 9 && theirs(c)), c => c.location, turns);
			return city != null && await Go(city.location);
		}

		private bool Defended(Tile tile) {
			return !AIFogOfWar.SeesUnitsOn(player, tile) || (AiExperiments.Has(player, FreshPathsOff)
				? MapUnit.IsMapUnitValid(tile.FindTopDefender(unit)) : IsGuarded(tile));
		}

		// Whether anyone there can defend it by land. Workers, settlers,
		// siege engines, ships and aircraft can't (Civ3's count_units_at,
		// 0x5b4350, filter 6: land units with a defence above 0).
		internal static bool IsGuarded(Tile tile) {
			return tile.unitsOnTile.Any(u => u.IsLandUnit() && u.hitPointsRemaining > 0 && u.CombatBaseStrength(CombatRole.Defense) > 0);
		}

		// ---- Attacking ----

		// Who is on the tile to attack: a civ we are at war with, or in a
		// city one we plot against. Null if no one.
		private Player Occupier(Tile t) {
			if (unit.IsWaterUnit()) {
				return t.HasCity() ? null : Prey(t);
			}
			if (t.cityAtTile is City city) {
				return Civ3War.IsEnemy(player, city.owner, true) ? city.owner : null;
			}
			if (AIFogOfWar.SeesUnitsOn(player, t)) {
				foreach (MapUnit u in t.UnitsSeenBy(player)) {
					if (u.owner != player) {
						return AtWar(player, u.owner) ? u.owner : null;
					}
				}
			}
			return t.hasBarbarianCamp ? EngineStorage.gameData.players.Find(p => p.isBarbarians) : null;
		}

		private bool HasBuilding(Tile t) {
			return t.HasCity() || t.hasBarbarianCamp || t.overlays.GetImprovements().Any(i => i.layer == TerrainImprovement.Layer.Holdings);
		}

		// The unit's chance to win against whoever defends the tile, out of
		// Sure (Civ3's Fighter_eval_tile_vulnerability, 0x4adf40).
		internal static int Chance(MapUnit unit, Player player, Tile t) {
			if (!AIFogOfWar.SeesUnitsOn(player, t)) {
				return Sure / 2;
			}
			MapUnit foe = t.FindTopDefender(unit);
			if (!MapUnit.IsMapUnitValid(foe) || foe.owner == player) {
				return Sure;
			}
			TileDirection? from = CombatAI.AttackDirection(unit, foe);
			double attack = unit.StrengthVersus(foe, CombatRole.Attack, from);
			double defence = foe.StrengthVersus(unit, CombatRole.Defense, from);
			if (attack <= 0) {
				return 0;
			}
			if (defence <= 0) {
				return Sure;
			}
			int ours = Math.Max(1, unit.CompositeHitPoints());
			int theirs = Math.Max(1, foe.CompositeHitPoints());
			// A shot from the defender's guns that is likely to hit.
			MapUnit gun = t.unitsOnTile.Where(u => u != foe && u.owner == foe.owner && u.IsLandUnit() && u.unitType.bombard > 0)
				.OrderByDescending(u => u.unitType.bombard).FirstOrDefault();
			if (gun != null && ours > 1 && gun.unitType.bombard >= unit.CombatBaseStrength(CombatRole.Defense)) {
				--ours;
			}
			return (int)(Sure * WinChance(attack / (attack + defence), ours, theirs));
		}

		// The chance to win a race of rounds, each won with the given odds,
		// to the other's hit points before losing our own.
		internal static double WinChance(double round, int ours, int theirs) {
			double term = Math.Pow(round, theirs), sum = 0;
			for (int lost = 0; lost < ours; ++lost) {
				sum += term;
				term *= (1 - round) * (theirs + lost) / (lost + 1);
			}
			return Math.Clamp(sum, 0, 1);
		}

		// The best attack within reach: the likeliest of the nearest. More
		// than a turn away, only what is in or next to our own land counts.
		private (Tile, int) BestAttack(int threshold) {
			Tile best = null;
			int bestValue = 0, bestTurns = int.MaxValue;
			if (unit.CombatBaseStrength(CombatRole.Attack) <= 0) {
				return (null, 0);
			}
			foreach (Tile t in unit.location.GetTilesWithinRankDistance(AttackRadius)) {
				if (t == unit.location || t.continent != unit.location.continent || !t.IsLand() || Occupier(t) == null) {
					continue;
				}
				int value = Chance(unit, player, t) + (HasBuilding(t) ? 0x40 : 0) + (t.HasCity() ? 0x80 : 0);
				if (value < threshold) {
					continue;
				}
				value = Discount(t, value);
				if (value <= bestValue) {
					continue;
				}
				int turns = reach.TurnsTo(t, Math.Min(bestTurns, 2 * AttackRadius));
				if (turns < 0 || turns > bestTurns || (turns > 1 && !AtOurBorder(t))) {
					continue;
				}
				best = t;
				bestValue = value;
				bestTurns = turns;
			}
			return (best, bestValue);
		}

		// What can't fight back is worth less: half for siege engines and
		// the like, a quarter for workers.
		private int Discount(Tile t, int value) {
			if (t.HasCity() || MapUnit.IsMapUnitValid(t.FindTopDefender(unit)) && t.FindTopDefender(unit).unitType.defense > 0) {
				return value;
			}
			return t.unitsOnTile.Any(u => u.unitType.attack > 0 || u.unitType.bombard > 0) ? value / 2 : value / 4;
		}

		private bool AtOurBorder(Tile t) => t.OwningPlayer() == player || t.neighbors.Values.Any(n => n != Tile.NONE && n.OwningPlayer() == player);

		// The best attack anywhere on the landmass, the nearest among equals;
		// the barbarians only while no city is there to go for.
		private Tile BestOnLandmass(City target, bool siegeOrArmy) {
			Tile best = null;
			int bestValue = 0, bestTurns = int.MaxValue;
			if (unit.CombatBaseStrength(CombatRole.Attack) <= 0) {
				return null;
			}
			foreach (Tile t in Marks()) {
				if (t.continent != unit.location.continent || !t.IsLand() || t == unit.location || Occupier(t) is not Player foe
						|| (foe.IsIndependent && (target != null || siegeOrArmy))) {
					continue;
				}
				int value = Chance(unit, player, t) / 64 + (HasBuilding(t) ? 1 : 0) + (t.HasCity() ? 2 : 0);
				if (!t.HasCity()) {
					value = Discount(t, foe.isBarbarians ? value / 2 : value);
				}
				if (value <= 0 || value < bestValue) {
					continue;
				}
				int turns = reach.TurnsTo(t);
				if (turns < 0 || (value == bestValue && turns >= bestTurns)) {
					continue;
				}
				best = t;
				bestValue = value;
				bestTurns = turns;
			}
			return best;
		}

		// Every tile with someone we might attack.
		private HashSet<Tile> Marks() {
			HashSet<Tile> marks = new();
			GameData gameData = EngineStorage.gameData;
			foreach (Player p in gameData.players) {
				if (!Civ3War.IsEnemy(player, p, true)) {
					continue;
				}
				foreach (City c in p.cities) {
					if (AIFogOfWar.KnowsTile(player, c.location)) {
						marks.Add(c.location);
					}
				}
				if (AtWar(player, p)) {
					foreach (MapUnit u in p.units) {
						if (u.location != null && u.location != Tile.NONE && player.tileKnowledge.isTileKnown(u.location)) {
							marks.Add(u.location);
						}
					}
				}
			}
			return marks;
		}

		private bool EnemyWithin(int radius) {
			return unit.location.GetTilesWithinRankDistance(radius).Any(t => AIFogOfWar.SeesUnitsOn(player, t)
				&& t.UnitsSeenBy(player).Any(u => u.owner != player && u.IsLandUnit() && u.CanAttack() && u.unitType.attack > 0 && AtWar(player, u.owner)));
		}

		// ---- Escorting ----

		// How many escorts a unit is worth (Civ3 FUN_00450d10).
		private static int EscortsWanted(MapUnit u) {
			return Math.Clamp((u.unitType.shieldCost + 25 * u.PassengerCount() + 8 * u.unitType.hpBonus) / 40, 1, 3);
		}

		// How many others go with each unit, on the same landmass.
		private Dictionary<MapUnit, int> EscortsByCharge() {
			Dictionary<MapUnit, int> escorts = new();
			foreach (MapUnit u in player.units) {
				if (u != unit && u.location != null && minds.TryGetValue(u, out Mind m) && m.charge?.location?.continent == u.location.continent) {
					escorts[m.charge] = escorts.GetValueOrDefault(m.charge) + 1;
				}
			}
			return escorts;
		}

		// Goes with the unit of the kind that lacks escorts most.
		private async Task<bool> Escort(Func<MapUnit, bool> kind) {
			if (Hurt || unit.unitType.defense <= 0) {
				return false;
			}
			MapUnit best = null;
			int bestLack = 0, bestTurns = int.MaxValue;
			Dictionary<MapUnit, int> escorts = null;
			foreach (MapUnit u in player.units) {
				if (u == unit || !IsOurs(u) || u.IsLoaded() || u.location.continent != unit.location.continent || !u.location.IsLand() || !kind(u)
						|| u.location.DistanceTo(unit.location) > 9 * EscortTurns || (!u.IsArmy() && u.unitType.defense >= unit.unitType.defense)) {
					continue;
				}
				// Settlers have an escort the engine's way (see SettlerAI).
				if (u.unitType.isSettler && !(u.currentAI is SettlerAI { data.escort: null })) {
					continue;
				}
				int lack = EscortsWanted(u) - (escorts ??= EscortsByCharge()).GetValueOrDefault(u);
				if (lack <= 0 || lack < bestLack) {
					continue;
				}
				int turns = u.location == unit.location ? 0 : reach.TurnsTo(u.location, EscortTurns);
				if (turns < 0 || (lack == bestLack && turns >= bestTurns)) {
					continue;
				}
				best = u;
				bestLack = lack;
				bestTurns = turns;
			}
			if (best == null) {
				return false;
			}
			mind.path = null;
			if (best.unitType.isSettler) {
				((SettlerAI)best.currentAI).data.escort = unit;
				EscortAI escort = new(new EscortAIData { unitToEscort = best });
				unit.currentAI = escort;
				await ((C7GameData.UnitAI)escort).PlayTurn(player, unit);
				return true;
			}
			mind.charge = best;
			return await FollowCharge();
		}

		// Keeps with the unit it escorts (Civ3 FUN_00450980).
		private async Task<bool> FollowCharge() {
			MapUnit charge = mind.charge;
			// A unit safe in one of our cities has no need of it.
			if (!IsOurs(charge) || charge.IsLoaded() || charge.location.continent != unit.location.continent
					|| (charge.location.cityAtTile?.owner == player && charge.isFortified && !MarchesOut(charge) && !PlaysLeader(charge))) {
				mind.charge = null;
				return false;
			}
			if (charge.location == unit.location) {
				if (!await PillageHere(keepCharge: true)) {
					unit.SkipTurn();
				}
				return true;
			}
			// The way it found this turn is as good as any until the other one
			// moves: with railroads a new one at every step took most of the
			// AI's time.
			mind.path = mind.destination == charge.location ? mind.wayToCharge : null;
			if (!await ContinuePath() && (reach.TurnsTo(charge.location, EscortTurns) < 0 || !await Go(charge.location, keepCharge: true))) {
				mind.wayToCharge = null;
				mind.charge = null;
				return false;
			}
			mind.wayToCharge = mind.path;
			mind.path = null;
			return true;
		}

		private IEnumerable<MapUnit> Escorts() {
			return player.units.Where(u => u != unit && u.location != null && u.location.DistanceTo(unit.location) <= 1
				&& minds.TryGetValue(u, out Mind m) && m.charge == unit);
		}

		private bool EscortsNeedRest() {
			int hurt = 0, fit = 0;
			foreach (MapUnit u in Escorts()) {
				if (u.location == unit.location) {
					if (u.hitPointsRemaining < u.maxHitPoints && u.HealRateAt(u.location) > 0) {
						++hurt;
					} else {
						++fit;
					}
				}
			}
			return hurt > 0 && hurt >= fit;
		}

		// ---- Pillaging and raiding ----

		// What the tile's improvements are worth destroying (Civ3's
		// Unit_ai_eval_pillage_target, 0x44e110).
		private int PillageValue(Tile t) {
			Player lord = t.OwningPlayer();
			if (lord == null || lord == player || lord.IsIndependent || !AtWar(player, lord) || t.HasCity()) {
				return 0;
			}
			int value = 0;
			foreach (TerrainImprovement i in t.overlays.GetImprovements()) {
				value += i.key switch {
					Tile.TileOverlays.RAILROAD => 0x40,
					Tile.TileOverlays.ROAD => 0x20,
					Tile.TileOverlays.IRRIGATION => 0x20,
					Tile.TileOverlays.MINE => 0x100,
					_ => i.layer == TerrainImprovement.Layer.Holdings ? 0x80 : 0,
				};
			}
			if (value > 0 && t.IsRoaded()) {
				value *= t.Resource?.Category switch {
					ResourceCategory.STRATEGIC => 16,
					ResourceCategory.LUXURY => 8,
					_ => 1,
				};
			}
			return value;
		}

		private Task<bool> PillageHere(bool keepCharge = false) {
			if (PillageValue(unit.location) <= 0 || !unit.CanPillage() || !unit.Pillage()) {
				return Task.FromResult(false);
			}
			if (!keepCharge) {
				mind.charge = null;
			}
			return Task.FromResult(true);
		}

		// Goes to the tile most worth pillaging next to it, or the nearest
		// on the landmass.
		private async Task<bool> PillageNear(int radius) {
			if (!unit.unitType.actions.Contains(UnitAction.Pillage)) {
				return false;
			}
			if (radius == 1) {
				Tile best = null;
				int bestValue = 0;
				foreach (Tile t in unit.location.neighbors.Values) {
					if (t == Tile.NONE || PillageValue(t) <= 0 || !unit.CanEnterPeacefully(t)) {
						continue;
					}
					int value = PillageValue(t) + GameData.rng.Next(0x80);
					if (value > bestValue) {
						bestValue = value;
						best = t;
					}
				}
				return best != null && await Go(best);
			}
			Tile near = Nearest(HostileLand().Where(t => PillageValue(t) > 0 && unit.CanEnterPeacefully(t)), t => t);
			return near != null && await Go(near);
		}

		private IEnumerable<Tile> HostileLand() {
			return EngineStorage.gameData.cities.Where(c => !c.owner.IsIndependent && c.owner != player && AtWar(player, c.owner)
				&& c.location.continent == unit.location.continent && AIFogOfWar.KnowsTile(player, c.location))
				.SelectMany(c => c.location.GetTilesWithinRankDistance(3)).Where(t => t.IsLand() && t.continent == unit.location.continent).Distinct();
		}

		private async Task<bool> BecomeRaider(int most) {
			if (!mind.raider) {
				int raiders = player.units.Count(u => u.location?.continent == unit.location.continent && minds.TryGetValue(u, out Mind m) && m.raider);
				if (raiders >= most) {
					return false;
				}
			}
			mind.raider = await Raid();
			return mind.raider;
		}

		// A raider goes for what the enemy trades with (Civ3 FUN_004688a0):
		// an empty city or a sure win on the way, then the nearest strategic
		// resource joined to its road, or a luxury a quarter as near.
		private async Task<bool> Raid() {
			if (await FillEmptyCity(1)) {
				return true;
			}
			foreach (Tile t in unit.location.GetTilesWithinRankDistance(RaidRadius)) {
				if (t != unit.location && t.IsLand() && t.continent == unit.location.continent && Occupier(t) != null
						&& Chance(unit, player, t) >= Sure && reach.TurnsTo(t, 1) >= 0 && await Go(t)) {
					return true;
				}
			}
			if (unit.CompositeHitPoints() < 2) {
				return false;
			}
			if (PillageValue(unit.location) > 0 && unit.location.Resource?.Category is ResourceCategory.STRATEGIC or ResourceCategory.LUXURY && await PillageHere()) {
				return true;
			}
			Tile best = null;
			int bestTurns = int.MaxValue;
			foreach (Tile t in HostileLand()) {
				bool strategic = t.Resource?.Category == ResourceCategory.STRATEGIC;
				if ((!strategic && t.Resource?.Category != ResourceCategory.LUXURY) || !t.IsRoaded() || PillageValue(t) <= 0 || !unit.CanEnterPeacefully(t)) {
					continue;
				}
				int turns = reach.TurnsTo(t);
				if (turns >= 0 && turns * (strategic ? 1 : 4) < bestTurns) {
					bestTurns = turns * (strategic ? 1 : 4);
					best = t;
				}
			}
			return best != null && await Go(best);
		}

		// ---- Going elsewhere ----

		// Explores, while the landmass is at peace and few others do.
		private async Task<bool> Explore(City target) {
			if (target != null || Civ3War.Invaded(player, unit.location.continent)) {
				return false;
			}
			int most = IsInAnyWar(player, EngineStorage.gameData.players) || Civ3War.PlotsOnAnyone(player) ? 1 : 2;
			if (FellowExplorers() >= most) {
				return false;
			}
			if (ExplorersOn(player)) {
				return await StartExploring();
			}
			if (ExplorerAI.MaybeMakeAiData(unit, player) is not ExplorerAIData data) {
				return false;
			}
			mind.charge = null;
			ExplorerAI explorer = new(data);
			unit.currentAI = explorer;
			await ((C7GameData.UnitAI)explorer).PlayTurn(player, unit);
			return true;
		}

		// An idle attacker stays where it is on our land; elsewhere it falls
		// back. (Civ3's would stroll about, every other turn, but for the
		// setting NoAIPatrol, which is on unless conquests.ini turns it off:
		// 0x578be5.)
		private bool Idle() {
			return unit.location.neighbors.Values.Any(t => t != Tile.NONE && t.continent == unit.location.continent && t.IsLand()
				&& (t.OwningPlayer() == player || t.hasGoodyHut) && t != unit.previousLocation && unit.CanEnterPeacefully(t) && reach.TurnsTo(t, 1) >= 0) && Rest();
		}

		// Goes where it can heal, or stays if it heals here (Civ3
		// FUN_00467bf0).
		private async Task<bool> Heal() {
			mind.charge = null;
			if (OurCityHere != null) {
				return Rest();
			}
			bool enemyNear = EnemyWithin(1);
			if (Damage >= 2 || enemyNear) {
				City near = Nearest(player.cities.Where(c => c.location.continent == unit.location.continent
					&& c.location.DistanceTo(unit.location) <= 9 * Math.Max(1, Damage)), c => c.location, Math.Max(1, Damage));
				if (near != null && await Go(near.location)) {
					return true;
				}
			}
			if (unit.HealRateAt(unit.location) > 0) {
				return Rest();
			}
			Tile place = Nearest(unit.location.GetTilesWithinRankDistance(4).Where(t => t != unit.location && t.IsLand()
				&& t.continent == unit.location.continent && unit.CanEnterPeacefully(t) && unit.HealRateAt(t) > 0), t => t);
			if (place != null && await Go(place)) {
				return true;
			}
			City city = Nearest(player.cities.Where(c => c.location.continent == unit.location.continent), c => c.location);
			return city != null && await Go(city.location);
		}

		// Back to a city of ours, a defended one first (Civ3 FUN_00468120).
		private async Task<bool> FallBack() {
			mind.charge = null;
			if (OurCityHere != null) {
				return Rest();
			}
			bool guards = StockWarPlotting.IsDefensive(unit);
			List<City> here = player.cities.Where(c => c.location.continent == unit.location.continent).ToList();
			City city = Nearest(here.Where(c => guards || Defenders(player, c.location) > 0), c => c.location, 1)
				?? Nearest(here, c => c.location);
			return city != null && await Go(city.location) || Rest();
		}

		private T Nearest<T>(IEnumerable<T> places, Func<T, Tile> at, int turns = int.MaxValue) where T : class {
			T best = null;
			int bestTurns = turns == int.MaxValue ? turns : turns + 1;
			foreach (T place in places.OrderBy(p => at(p).DistanceTo(unit.location))) {
				int t = at(place) == unit.location ? 0 : reach.TurnsTo(at(place), bestTurns == int.MaxValue ? bestTurns : bestTurns - 1);
				if (t >= 0 && t < bestTurns) {
					best = place;
					bestTurns = t;
				}
				if (bestTurns == 0) {
					break;
				}
			}
			return best;
		}

		// ---- Moving ----

		// Takes the next step of the way it chose this turn: Civ3's units keep
		// to it until they get there or the turn ends (see ForgetOldPath).
		private async Task<bool> ContinuePath() {
			if (mind.path == null || mind.path.Count == 0) {
				mind.path = null;
				return false;
			}
			Tile next = mind.path.Peek();
			bool last = next == mind.destination;
			bool foe = Occupier(next) != null;
			if (!unit.location.neighbors.ContainsValue(next) || (foe ? !last : !unit.CanEnterPeacefully(next))) {
				mind.path = null;
				return false;
			}
			return await Step(next, foe);
		}

		private async Task<bool> Go(Tile destination, bool keepCharge = false) {
			List<Tile> path = reach.PathTo(destination);
			if (path == null || path.Count == 0) {
				return false;
			}
			if (!keepCharge) {
				mind.charge = null;
			}
			mind.destination = destination;
			mind.path = new Queue<Tile>(path);
			Tile next = mind.path.Peek();
			return await Step(next, Occupier(next) != null);
		}

		private async Task<bool> Step(Tile next, bool foe) {
			// It waits for those that go with it, but not to attack.
			if (!foe && !unit.location.HasCity() && Escorts().Any(u => u.location != unit.location)) {
				unit.SkipTurn();
				return true;
			}
			if (next.cityAtTile is City city && Civ3War.Plots(player, city.owner)) {
				Civ3War.Declare(player, city.owner);
			}
			if (!unit.CanEnter(next)) {
				mind.path = null;
				return false;
			}
			unit.Wake();
			Tile from = unit.location;
			await unit.Move(from.DirectionTo(next));
			if (!IsOurs(unit)) {
				return true;
			}
			if (unit.location == next) {
				if (mind.path?.Count > 0) {
					mind.path.Dequeue();
				}
			} else {
				mind.path = null;
			}
			return true;
		}

		// The turns it takes the unit to get to tiles, worked out only as far
		// as asked. Tiles it would have to fight for are ends of the way.
		private sealed class Reach {
			private readonly MapUnit unit;
			private readonly Player player;
			private readonly Tile start;
			private readonly double spent;
			private readonly double perTurn;
			private readonly bool sails;
			private Board board;

			public Reach(MapUnit unit, Player player) {
				this.unit = unit;
				this.player = player;
				start = unit.location;
				sails = unit.IsWaterUnit();
				perTurn = Math.Max(1, unit.MaxMovementPoints());
				spent = perTurn - Math.Clamp(unit.movementPoints.remaining, 0, perTurn);
			}

			// The search as far as it has got.
			private Board Begun() {
				if (board == null) {
					board = Board.For(start.map);
					board.Find(board.NumberOf(start), spent, null);
					board.open.Enqueue(start, spent);
				}
				return board;
			}

			// Leaves the board to the next unit.
			public void Done() {
				board?.GiveBack();
				board = null;
			}

			private int Turns(double cost) => Math.Max(1, (int)Math.Ceiling(cost / perTurn - 1e-4));

			// The moves it takes to get to a tile TurnsTo has found a way to.
			public double Cost(Tile tile) => Begun().cost[board.NumberOf(tile)];

			// -1 if it can't get there, or not in that many turns.
			public int TurnsTo(Tile tile, int most = int.MaxValue) {
				if (tile == unit.location) {
					return 0;
				}
				if (tile == null || tile == Tile.NONE || (!sails && tile.continent != unit.location.continent)) {
					return -1;
				}
				Board b = Begun();
				int at = b.NumberOf(tile);
				while (!b.IsSettled(at) && b.open.TryPeek(out _, out double nearest) && (most == int.MaxValue || Turns(nearest) <= most)) {
					Expand(b);
				}
				return b.IsSettled(at) && Turns(b.cost[at]) <= most ? Turns(b.cost[at]) : -1;
			}

			// The nearest tile it can get to that will do.
			public Tile First(Func<Tile, bool> will) {
				Board b = Begun();
				for (int i = 0; ; ++i) {
					while (i >= b.order.Count) {
						if (b.open.Count == 0) {
							return null;
						}
						Expand(b);
					}
					if (will(b.order[i])) {
						return b.order[i];
					}
				}
			}

			public List<Tile> PathTo(Tile tile) {
				if (TurnsTo(tile) < 0) {
					return null;
				}
				List<Tile> path = new();
				for (Tile t = tile; t != unit.location; t = board.from[board.NumberOf(t)]) {
					path.Add(t);
				}
				path.Reverse();
				return path;
			}

			// Water it won't sink in (unless it is in such water already), and
			// our own ports.
			private bool Sails(Tile t) {
				return t.HasCity() ? t.cityAtTile.owner == player : t.IsWater() && (!unit.IsUnsafeWater(t) || unit.IsInUnsafeWater());
			}

			// Whether the unit can go on from the tile, or only fight for it.
			private Entry EntryTo(Board b, Tile tile, int at) {
				if (b.EntryTo(at) is Entry known and not Entry.Unknown) {
					return known;
				}
				Entry entry = !(sails ? Sails(tile) : tile.IsLand()) ? Entry.Closed
					: unit.CanEnterPeacefully(tile, out MapUnit.Intent intent) ? Entry.Open
					: intent == MapUnit.Intent.Fight || (tile.cityAtTile is City c && Civ3War.Plots(player, c.owner)) ? Entry.End
					: Entry.Closed;
				b.SetEntry(at, entry);
				return entry;
			}

			private void Expand(Board b) {
				Tile tile = b.open.Dequeue();
				int at = b.NumberOf(tile);
				if (!b.Settle(at)) {
					return;
				}
				b.order.Add(tile);
				if (tile != unit.location && EntryTo(b, tile, at) != Entry.Open) {
					return;
				}
				double cost = b.cost[at];
				double turnEnds = (Math.Floor(cost / perTurn + 1e-4) + 1) * perTurn;
				foreach ((TileDirection dir, Tile next) in tile.neighbors) {
					if (next == null || next == Tile.NONE) {
						continue;
					}
					// No step costs less than nothing: with railroads most of
					// a landmass is as near as the tile itself.
					int to = b.NumberOf(next);
					bool found = b.IsFound(to);
					if (b.IsSettled(to) || (found && b.cost[to] <= cost) || EntryTo(b, next, to) == Entry.Closed || !unit.unitType.CanMoveBetween(tile, next)) {
						continue;
					}
					double reached = Math.Min(turnEnds, cost + TilePath.GetMovementCost(player, tile, dir, next, unit.unitType));
					if (found && b.cost[to] <= reached) {
						continue;
					}
					b.Find(to, reached, tile);
					b.open.Enqueue(next, reached);
				}
			}
		}

		private enum Entry : byte { Unknown, Open, End, Closed }

		// What a search writes down, by the tiles' numbers. The units' ways are
		// most of the work of a turn late in the game, so the boards are used
		// again instead of making new ones: what an earlier search left on a
		// tile doesn't count.
		private sealed class Board {
			private static readonly ConcurrentBag<Board> spare = new();

			public readonly double[] cost;
			public readonly Tile[] from;
			public readonly List<Tile> order = new();
			public readonly PriorityQueue<Tile, double> open = new();

			private readonly GameMap map;
			private readonly int[] foundBy, settledBy, enteredBy;
			private readonly Entry[] entries;
			private int search;

			private Board(GameMap map) {
				this.map = map;
				int tiles = map.tiles.Count;
				cost = new double[tiles];
				from = new Tile[tiles];
				foundBy = new int[tiles];
				settledBy = new int[tiles];
				enteredBy = new int[tiles];
				entries = new Entry[tiles];
			}

			public static Board For(GameMap map) {
				// Those of another game are of no more use.
				Board board = null;
				while (board?.map != map && spare.TryTake(out board)) { }
				if (board?.map != map) {
					board = new Board(map);
				}
				++board.search;
				board.order.Clear();
				board.open.Clear();
				return board;
			}

			public void GiveBack() => spare.Add(this);

			public int NumberOf(Tile tile) => map.tileCoordsToIndex(tile.XCoordinate, tile.YCoordinate);

			public bool IsFound(int tile) => foundBy[tile] == search;

			public bool IsSettled(int tile) => settledBy[tile] == search;

			public Entry EntryTo(int tile) => enteredBy[tile] == search ? entries[tile] : Entry.Unknown;

			public void SetEntry(int tile, Entry entry) {
				enteredBy[tile] = search;
				entries[tile] = entry;
			}

			public void Find(int tile, double reached, Tile by) {
				foundBy[tile] = search;
				cost[tile] = reached;
				from[tile] = by;
			}

			// False if it was settled before.
			public bool Settle(int tile) {
				if (settledBy[tile] == search) {
					return false;
				}
				settledBy[tile] = search;
				return true;
			}
		}
	}

	// How far our attackers are from the city they march on, by one search
	// out from the city for all of them, a turn's worth of moves at a time.
	internal static class Civ3Marches {
		private sealed class Map {
			public City target;
			public int turn = -1;
			public readonly Dictionary<Tile, double> cost = new();
		}

		private static readonly ConditionalWeakTable<Player, Map> maps = new();

		// Whether every other attacker free to come has further to go than
		// this one: it waits for them, so that they get there together. A
		// lone attacker doesn't wait.
		internal static bool IsAhead(MapUnit unit, Player player, City target) {
			int ours = Turns(unit, player, target);
			bool others = false;
			foreach (MapUnit u in player.units) {
				if (u == unit || !StockWarPlotting.IsOffensive(u) || u.IsLoaded() || u.location?.continent != unit.location.continent
						|| u.hitPointsRemaining < u.maxHitPoints || u.currentAI is not (null or Civ3WarAI)) {
					continue;
				}
				int theirs = Turns(u, player, target);
				if (theirs < 0) {
					continue;
				}
				if (theirs <= ours) {
					return false;
				}
				others = true;
			}
			return others;
		}

		private static int Turns(MapUnit unit, Player player, City target) {
			Map map = maps.GetOrCreateValue(player);
			int turn = EngineStorage.gameData.turn;
			if (map.target != target || map.turn != turn) {
				map.target = target;
				map.turn = turn;
				Search(map, player);
			}
			return map.cost.TryGetValue(unit.location, out double cost) ? (int)Math.Ceiling(cost / Math.Max(1, unit.MaxMovementPoints()) - 1e-4) : -1;
		}

		private static void Search(Map map, Player player) {
			map.cost.Clear();
			PriorityQueue<Tile, double> open = new();
			HashSet<Tile> settled = new();
			map.cost[map.target.location] = 0;
			open.Enqueue(map.target.location, 0);
			while (open.TryDequeue(out Tile tile, out double cost)) {
				if (!settled.Add(tile)) {
					continue;
				}
				foreach ((TileDirection dir, Tile next) in tile.neighbors) {
					if (next == null || next == Tile.NONE || !next.IsLand() || next.IsImpassable() || settled.Contains(next)) {
						continue;
					}
					double total = cost + TilePath.GetMovementCost(player, next, dir.Reversed(), tile);
					if (!map.cost.TryGetValue(next, out double old) || total < old) {
						map.cost[next] = total;
						open.Enqueue(next, total);
					}
				}
			}
		}
	}
}
