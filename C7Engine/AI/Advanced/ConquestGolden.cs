using System;
using System.Collections.Generic;
using System.Linq;
using C7GameData;

namespace C7Engine.AI.Advanced {
	// What a fight won can bring besides the city: a golden age, or a great
	// leader. Both hang on who wins it.
	//
	// In a golden age every tile that makes a shield or a commerce makes one
	// more, for twenty turns. A civ has one a game, and it begins with the first
	// fight that a unit of its own kind wins against another civ (or with great
	// wonders for both its strengths; see Player.StartGoldenAge). Left to chance,
	// 28 of 48 of the ladder's games had none by turn 250: nobody had built a
	// Javelin Thrower in time, or the Riders never fought. So once we are at war
	// and out of Despotism, which takes back much of it, a few of that unit are
	// built, however old-fashioned, and go first wherever they'd likely win.
	//
	// One victory in sixteen of an elite brings a great leader, and he forms an
	// army, which wins nearly every fight. Few soldiers are elites (one in eight
	// of a veteran's victories makes one), and as the strongest we had, they
	// went first against garrisons at full strength: a quarter of them fell, and
	// they won one fight in ten. Now they take the fights that are nearly won,
	// and leave the first blows to others.
	//
	// (All measured with tools/ai-ladder.) UNVERIFIED: the numbers here are the
	// AI's judgement, tuned in games, not Civ3's rules.
	internal static partial class Conquest {
		public const string GoldenKnob = "Golden";
		public const string EliteKnob = "EliteCare";

		////////////////////////////////////////////////////////////////////
		// The golden age

		// Whether we are out to start ours.
		internal static bool WantsGolden(Player us) => us is { hadGoldenAge: false, IsIndependent: false } && us.government is { hasTilePenalty: false, transitionType: false }
			&& (EngineStorage.gameData?.rules?.GoldenAgeDuration ?? 0) > 0 && On(us) && AdvancedTuning.Get(us, GoldenKnob) >= .5;

		// Whether a victory of the unit's would start it, one on land.
		private static bool StartsIt(UnitPrototype type) => type.startsGoldenAge && type.IsLandUnit() && type.attack > 0;

		private static bool IsHerald(MapUnit u) => StartsIt(u.unitType) && !u.IsArmy() && WantsGolden(u.owner);

		// Those as good at attack as at defence are made for it. (The others,
		// such as Hoplites, guard our cities anyway, and win when attacked.)
		private static bool Attacks(UnitPrototype type) => type.attack >= type.defense;

		// One that is no soldier otherwise, or too weak for one, as a Chasqui
		// Scout or a Jaguar Warrior.
		private static bool IsWeakHerald(MapUnit u) => Attacks(u.unitType) && !Empire.IsAttacker(u.unitType) && IsHerald(u);

		// The chance to win at which one goes before all others. If it falls,
		// another tries.
		private const float HeraldOdds = .55f;
		// How many there should be at once, and how many more than needed come
		// along on a strike.
		private const int Heralds = 3, HeraldsAlong = 2;
		// How much of a golden age one of them is worth.
		private const float HeraldShare = .3f;

		// What a unit of the type is worth to the city as one of those that may
		// start our golden age, in shields; 0 if we have enough of them.
		internal static float HeraldWorth(Empire empire, CityFacts c, UnitPrototype type, int building) {
			Player us = empire.player;
			if (!StartsIt(type) || !Attacks(type) || !WantsGolden(us) || !(empire.atWar || Victim(us) != null) || !HasFoes(us, c.city.location.continent)
					|| HeraldsOn(us, c.city.location.continent) + building >= Heralds) {
				return 0;
			}
			// From near the front they are there soonest.
			return GoldenWorth(empire) * HeraldShare * (float)Math.Pow(.975, Math.Min(40, c.EnemyDistance) / (float)Math.Max(1, type.movement));
		}

		// How much of one the tech for that unit is worth: there must be a war
		// yet, and one that only defends must wait to be attacked.
		private const float GoldenTechShare = .5f, GoldenGuardShare = .25f;

		// What the tech that lets us make the unit is worth for our golden age,
		// in shields. (The Hwach'a's victories are those of its bombardment.)
		internal static float GoldenTechWorth(Empire empire, UnitPrototype type) => !type.startsGoldenAge || !type.IsLandUnit() || !WantsGolden(empire.player) ? 0
			: GoldenWorth(empire) * (type.attack >= type.defense ? GoldenTechShare : GoldenGuardShare);

		// What a golden age would bring now, in shields.
		private static float GoldenWorth(Empire empire) {
			State s = states.GetOrCreateValue(empire.player);
			if (s.goldenTurn == empire.turn) {
				return s.golden;
			}
			s.goldenTurn = empire.turn;
			float commerce = BuildPlanner.CommerceWorth(empire.player), worth = 0;
			foreach (CityFacts c in empire.cities) {
				foreach (CityResident r in c.city.residents) {
					if (r.tileWorked != null && r.tileWorked != Tile.NONE) {
						worth += c.kept * ((r.tileWorked.ProductionYield(c.city).yield > 0 ? 1 : 0) + (r.tileWorked.CommerceYield(c.city).yield > 0 ? commerce : 0));
					}
				}
			}
			return s.golden = worth * empire.gameData.rules.GoldenAgeDuration;
		}

		// How many of them we have on a landmass.
		private static int HeraldsOn(Player us, int? land) => us.units.Count(u => StartsIt(u.unitType) && u.location?.continent == land);

		// Whether it should keep its type until then. (Counted as for building
		// them: with three of them overseas each new one at home was upgraded at
		// once and the next one begun, thirty in twenty turns.)
		internal static bool KeepsAsHerald(MapUnit u) => IsHerald(u) && HeraldsOn(u.owner, u.location?.continent) <= Heralds;

		// Whether better weapons make a better soldier of it, and not a scout: a
		// Chasqui Scout becomes an Explorer, who can't fight.
		internal static bool StaysSoldier(UnitPrototype old, UnitPrototype better) => old.attack == 0 || better.attack > 0;

		// They go along with whatever stack they can still reach in time.
		private static void SendHeralds(State s, Player us, Stack k, List<MapUnit> pool, Dictionary<MapUnit, float> away) {
			foreach (MapUnit u in pool.Where(u => IsHerald(u) && Attacks(u.unitType) && away.GetValueOrDefault(u, 99) <= Math.Max(1, k.due - Turn)).ToList()) {
				k.units.Add(u);
				pool.Remove(u);
				s.pool.Remove(u);
				log.Debug("{Player} sends a {Unit} along against {City}, to start our golden age", us, u.unitType.name, k.target.name);
			}
		}

		////////////////////////////////////////////////////////////////////
		// Great leaders

		private static bool MindsElites(Player us) => AdvancedTuning.Get(us, EliteKnob) >= .5 && WithArmies(us);

		// Whether a victory of the unit's may bring a leader we have use for.
		internal static bool MayLead(Player us, MapUnit u) => !u.IsArmy() && !u.hasProducedLeader && u.IsElite() && MindsElites(us) && us.CanSupportAnotherArmy() && !us.units.Exists(o => o.IsLeader() && !o.isScientificLeader);

		// The chance to win from which an elite goes first, and how much better
		// than the others' its chance must be otherwise.
		private const float EliteOdds = .8f, EliteBias = .25f;

		// Whether it attacks at that chance to win, if the others would at `least`.
		private static bool LikelyEnough(MapUnit u, float chance, float least) => chance >= least || chance >= HeraldOdds && IsHerald(u);

		// Who goes first, of those that may attack: whoever has the best chance,
		// but for the above.
		private static float Precedence(Player us, MapUnit u, float chance) => chance >= HeraldOdds && IsHerald(u) ? 2 + chance : !MayLead(us, u) ? chance : chance >= EliteOdds ? 1 + chance : chance - EliteBias;

		// Which of those waiting to strike the city is next.
		internal static MapUnit NextUp(Player us, List<MapUnit> waiting, Tile city) => !MindsElites(us) && !WantsGolden(us) ? waiting[0]
			: waiting.MaxBy(u => u.IsArmy() && !Dares(us, u, city, Chance(u, city)) ? -1 : Precedence(us, u, Chance(u, city)));
	}
}
