using System;
using System.Collections.Generic;
using System.Linq;
using C7Engine.AI.UnitAI;
using C7GameData;
using static C7GameData.PlayerRelationship;

namespace C7Engine.AI.Advanced {
	// Whom to fight, by the armies. What a war brings depends on how strong our
	// army is beside theirs and on how many cities they have to take, and
	// hardly on how big or how advanced either country is. (Of 970 wars the
	// Advanced AI began after turn 80 against Emperor's AIs, those begun with an
	// army 1.25 times as strong or more brought four to nine cities each within
	// forty turns up to turn 260, and two to six later; those begun with less
	// than .6 times cost ten. Measured with tools/ai-ladder.)
	internal static partial class Conquest {
		public const string ArmyEdgeKnob = "ArmyEdge";
		public const string BuildUpKnob = "BuildUp";
		public const string RunawayKnob = "Runaway";
		public const string FarArmyKnob = "FarArmy";
		public const string AheadKnob = "ArmAhead";

		private static float ArmyEdge(Player us) => (float)AdvancedTuning.Get(us, ArmyEdgeKnob) * Restless(us);

		public const string RestlessKnob = "Restless";
		// The least of the usual edge that will do, however long the army has
		// stood idle.
		public const string LeastRestlessKnob = "LeastRestless";

		// How much of the usual edge will do for an army with nothing to attack:
		// it costs its upkeep and gets old while it waits for better odds. (From
		// turn 200 on, a third of our attackers stood idle beside a last
		// neighbour a little too strong for us, and by turn 230 it had better
		// weapons; measured with tools/ai-ladder on Demigod.)
		private static float Restless(Player us) {
			float less = (float)AdvancedTuning.Get(us, RestlessKnob);
			return less <= 0 ? 1 : Math.Max((float)AdvancedTuning.Get(us, LeastRestlessKnob), 1 - less * states.GetOrCreateValue(us).idleLately);
		}

		public const string QualityEdgeKnob = "QualityEdge";
		// What our best attacker usually has over their towns' defenders.
		private const float UsualQuality = 1.5f;

		public const string NowKnob = "NowOrNever";

		// The edge a war on them takes. If waiting won't bring the usual one, it is
		// now or never, and an even fight has to do. (On one of the ladder's maps
		// 44 attackers stood by for fifty turns beside a neighbour whose army was
		// three quarters of ours when they had nobody left to fight, and more than
		// twice ours in the end; on another 150 of them, as strong as the strongest
		// rival's, cost 280 gold a turn and stood still for sixty turns. In about a
		// fifth of the turns that such an army stood idle at home we were at least
		// a match for someone there; seen with tools/ai-ladder.)
		private static float EdgeOver(Player us, Player them, bool abroad = false) {
			float edge = abroad ? UsualEdge(us, them) : EdgeAtHome(us, them), now = (float)AdvancedTuning.Get(us, NowKnob);
			if (now <= 0 || now >= edge || !Races(us)) {
				return edge;
			}
			State s = states.GetOrCreateValue(us);
			if (s.lateTurn != Turn) {
				s.lateTurn = Turn;
				s.late.Clear();
			}
			if (!s.late.TryGetValue(them, out bool late)) {
				s.late[them] = late = WaitingIsVain(s, us, them, edge);
			}
			return late ? now : edge;
		}

		public const string OutputKnob = "Output";
		// The era it holds from: the industrial one.
		private const int OutputEra = 2;
		// An army smaller than this beside theirs is beaten before our cities can
		// make up for it.
		private const float LeastArmy = .35f;

		// The edge that will do over a neighbour in a long war, by what our cities
		// make beside what its do: from the industrial era on such a war goes to
		// the one who can make more soldiers in it and who strikes first, much
		// more than to the one with more of them at the start. (Of 107 wars the
		// Advanced AI began after turn 200 with an army .2 to .6 times as strong as
		// a neighbour's of eight towns or more, the 74 in which that, times our
		// shields to theirs, came to .4 or more brought ten towns net within 35
		// turns, and one in five cost more than three; the other 33 cost three net.
		// In most of the games lost on the fifth and sixth rungs of the ladder
		// there was such a neighbour, often for fifty turns or longer, and the
		// Advanced AI waited for a bigger army while its cities made Wealth;
		// measured with tools/ai-ladder.)
		//
		// The Demographics screen tells a person only their own shields and rank.
		// UNVERIFIED: this is the AI's judgement, not what Civ3's AI does. Against
		// a person the usual edge holds: they do more with their soldiers.
		private static float EdgeByOutput(State s, Player us, Player them) {
			float enough = (float)AdvancedTuning.Get(us, OutputKnob);
			return enough <= 0 || Empire.IsPerson(them) || us.EraIndex() < OutputEra ? float.PositiveInfinity : Math.Max(LeastArmy, enough * ForQuality(s, us, them) / OutputBeside(s, us, them));
		}

		private static float EdgeAtHome(Player us, Player them) => Math.Min(UsualEdge(us, them), EdgeByOutput(states.GetOrCreateValue(us), us, them));

		// What our cities make beside what theirs do and those of its protectors,
		// in shields.
		private static float OutputBeside(State s, Player us, Player them) => Math.Max(1, Empire.Of(us).cities.Sum(c => c.shields))
			/ Math.Max(1, OutputOf(s, them) + Protectors(us, them).Sum(p => p.share * OutputOf(s, p.player)));

		// (The most of the last turns: in anarchy a civ makes next to nothing, but
		// not for long.)
		private static float OutputOf(State s, Player them) {
			List<float> lately = s.armies.Where(a => a.made.ContainsKey(them)).Select(a => a.made[them]).ToList();
			return lately.Count > 0 ? lately.Max() : ShieldsOf(them);
		}

		private static float ShieldsOf(Player p) => p.cities.Sum(c => c.CurrentProductionYield().useful);

		public const string GuardFirstKnob = "GuardFirst";

		// Whether our towns near theirs get guards as if we were at war already:
		// we mean to attack them, and their army is the stronger one. It would find
		// a Warrior in most of the towns when it strikes back.
		public static bool BracesFor(Player us, Player them) => AdvancedTuning.Get(us, GuardFirstKnob) >= .5 && IsVictim(us, them) && Force(us, them) < 1;

		// Whether we won't have the edge over them in good time: they arm as fast
		// as we could, we can't pay for the soldiers it takes, or half of the army
		// has waited for it long enough already.
		private static bool WaitingIsVain(State s, Player us, Player them, float edge) {
			UnitPrototype attacker = Arms(us).attacker;
			double most = AdvancedTuning.Get(us, BuildUpKnob);
			return s.idleLately > most || TurnsToArm(s, us, them, attacker) > most
				|| attacker != null && (edge * MightOf(us, them) - us.CalculateMilitaryStrength()) / StrengthOf(attacker) > BuildPlanner.MoreSoldiers(us);
		}

		private static float UsualEdge(Player us, Player them) => ArmyEdge(us) * ForQuality(states.GetOrCreateValue(us), us, them);

		// How much of the usual edge we need over this one: less, the better our
		// weapons are against what guards its towns. (Wars begun with attackers
		// twice as strong as the defenders brought half as many towns again as
		// those with little more than their strength, however big the armies were;
		// measured with tools/ai-ladder.)
		private static float ForQuality(State s, Player us, Player them) {
			float care = (float)AdvancedTuning.Get(us, QualityEdgeKnob);
			if (care <= 0) {
				return 1;
			}
			if (s.qualityTurn != Turn) {
				s.qualityTurn = Turn;
				s.quality.Clear();
			}
			if (!s.quality.TryGetValue(them, out float quality)) {
				s.quality[them] = quality = QualityAgainst(s, us, InReach(s, us, them).OrderBy(x => x.distance).Select(x => x.city), Arms(us).attacker);
			}
			return Math.Clamp(MathF.Pow(UsualQuality / quality, care), .6f, 1.4f);
		}

		// How many times as strong our attackers are as those who guard the
		// nearest of the cities.
		private static float QualityAgainst(State s, Player us, IEnumerable<City> near, UnitPrototype attacker) {
			List<float> strengths = near.Take(6).Select(c => GarrisonOf(s, us, c)).Where(g => g.Count > 0).Select(g => g.Average(d => d.strength)).ToList();
			return strengths.Count == 0 || attacker == null ? UsualQuality : Math.Clamp(attacker.attack * UsualBonus / Math.Max(.5f, strengths.Average()), .3f, 3);
		}

		public const string ProtectorsKnob = "MindProtectors";
		// The share of a protector's army that counts when it has no city on
		// our land.
		private const float FarProtector = .25f;

		// The civs that would declare war on us the moment we attacked this one,
		// under a mutual protection pact with it (see Pacts.HonourPacts), and how
		// much of each counts. (In one game a war on a neighbour brought in a
		// second one the same turn, and cost us eighteen cities in ten.)
		private static IEnumerable<(Player player, float share)> Protectors(Player us, Player them) {
			if (AtWar(us, them) || AdvancedTuning.Get(us, ProtectorsKnob) < .5) {
				yield break;
			}
			GameData gameData = EngineStorage.gameData;
			foreach (Player p in gameData.players) {
				if (p != us && p != them && !p.IsIndependent && !p.defeated && p.cities.Count > 0 && Pacts.HasDeal(them, p, DealSubType.MutualProtectionPact)
						&& PlayerRelationship.TryGetRelationship(p, us, out _) && !AtWar(us, p) && !gameData.AreInLockedPeace(p, us)) {
					yield return (p, Within(us, p).Count > 0 ? ShareHere(us, p) : FarProtector);
				}
			}
		}

		// How much of a civ's army we would meet on the landmasses where we have
		// cities: it stands where its own cities are, and some of the rest comes
		// over the sea. (Of 74 civs with land on our home continent and most of
		// them some elsewhere, those with a quarter to half of their cities
		// there had half of their army there, those with a tenth a twentieth;
		// measured with tools/ai-ladder.)
		private static float ShareHere(Player us, Player them) {
			float far = (float)AdvancedTuning.Get(us, FarArmyKnob);
			if (far >= 1 || them.cities.Count == 0) {
				return 1;
			}
			HashSet<int> ours = us.cities.Select(c => c.location.continent).ToHashSet();
			float here = them.cities.Count(c => ours.Contains(c.location.continent)) / (float)them.cities.Count;
			return here + (1 - here) * far;
		}

		// How strong an army we would meet in a war with them, on our own
		// landmasses or on theirs.
		private static float MightOf(Player us, Player them, bool abroad = false) => (abroad ? 1 : ShareHere(us, them)) * them.CalculateMilitaryStrength()
			+ Protectors(us, them).Sum(p => p.share * p.player.CalculateMilitaryStrength());

		private static float CitizensOf(Player us, Player them) => them.cities.Sum(c => c.residents.Count) + Protectors(us, them).Sum(p => p.share * p.player.cities.Sum(c => c.residents.Count));

		// The share of our cities' shields that go into soldiers when an army is
		// built up in earnest.
		private const float BuildUpShare = .6f;
		// The turns over which it is watched how fast a rival's army grows.
		private const int WatchTurns = 15;

		// The histograph shows everyone how strong each army is.
		private static void WatchArmies(State s, Player us) {
			if (s.armies.Count > 0 && s.armies[^1].turn == Turn) {
				return;
			}
			List<Player> rivals = EngineStorage.gameData.players.Where(p => p != us && !p.IsIndependent && !p.defeated).ToList();
			s.armies.Add((Turn, rivals.ToDictionary(p => p, p => p.CalculateMilitaryStrength()),
				AdvancedTuning.Get(us, OutputKnob) > 0 ? rivals.ToDictionary(p => p, ShieldsOf) : new()));
			s.armies.RemoveAll(a => Turn - a.turn > WatchTurns || a.turn > Turn);
		}

		// How much stronger a rival's army is likely to get each turn. (Armies
		// grow in bursts: of what one gained a turn over the last ten to thirty,
		// about two fifths went on over the next twenty; measured with
		// tools/ai-ladder.)
		private static float Arming(State s, Player us, Player them) {
			(int turn, Dictionary<Player, float> strength, _) = s.armies.Find(a => a.strength.ContainsKey(them));
			return strength == null || turn == Turn ? 0 : (them.CalculateMilitaryStrength() - strength[them]) / (Turn - turn);
		}

		// The turns until our army could have the edge over theirs that a war
		// takes, if our cities made soldiers and theirs went on as they do; 0 if it
		// has it already.
		private static float TurnsToArm(State s, Player us, Player them, UnitPrototype attacker) {
			float edge = EdgeAtHome(us, them), missing = edge * MightOf(us, them) - us.CalculateMilitaryStrength();
			if (missing <= 0) {
				return 0;
			}
			if (attacker == null) {
				return float.PositiveInfinity;
			}
			float shields = Empire.Of(us).cities.Sum(c => c.shields) * BuildUpShare;
			float gain = shields * StrengthOf(attacker) / Math.Max(1, us.ShieldCost(attacker)) - edge * Math.Max(0, Arming(s, us, them)) * ShareHere(us, them);
			return gain <= 0 ? float.PositiveInfinity : missing / gain;
		}

		// As Player.CalculateMilitaryStrength counts it.
		private static float StrengthOf(UnitPrototype u) => (3 + u.hpBonus) * (3 * u.attack + 2 * u.defense) + u.bombard;

		// The turns we would arm for against them. (What we have begun we don't
		// drop as soon as it takes a little longer.)
		private static double Patience(State s, Player us, Player them) => AdvancedTuning.Get(us, BuildUpKnob) * (ArmsAhead(us) && s.arming == them ? 2 : 1);

		// Whether it is no civ to pick a war with, even once we have armed for it.
		private static bool OutOfReach(State s, Player us, Player them, UnitPrototype attacker) => TurnsToArm(s, us, them, attacker) > Patience(s, us, them) && TooStrong(us, them);

		// The turn from which a debt to a neighbour may still be owed when a war
		// with it comes.
		private const int DebtsTellFrom = 75;

		// Whether we may want to attack it within the twenty turns a deal lasts.
		// (One too strong for us now may not be by then: a debt of a few gold a
		// turn to the only neighbour in reach kept us from arming against it for
		// twenty turns, again and again.)
		public static bool MayTurnOn(Player us, Player them) => On(us)
			&& (IsVictim(us, them) || IsNext(us, them)
				|| (!TooStrong(us, them) || Turn >= DebtsTellFrom && !TooStrongForLong(us, them)) && InReach(states.GetOrCreateValue(us), us, them).Any());

		public const string LendersKnob = "Lenders";

		// Whether it is so strong that we couldn't be ready for it before a debt
		// made now is paid. (On some of the ladder's lost maps all who knew a tech
		// we needed badly, such as Education on turn 250, were such neighbours; seen
		// with tools/ai-ladder.)
		private static bool TooStrongForLong(Player us, Player them) => AdvancedTuning.Get(us, LendersKnob) >= .5 && TooStrong(us, them)
			&& TurnsToArm(states.GetOrCreateValue(us), us, them, Arms(us).attacker) > TradeOffer.DealDuration(EngineStorage.gameData);

		public const string HandsFreeKnob = "HandsFree";

		// Whether we sign nothing that would keep us from attacking them: with
		// those we fight or mean to, and, once little is left to take in our wars,
		// with all we could take on next. An ally is safe from us for twenty
		// turns, and so is one we owe goods. (On one of the ladder's maps the last
		// rival at home was hired five times in a row against a civ overseas,
		// while up to two hundred of our soldiers had nobody to attack.)
		public static bool KeepsFree(Player us, Player them) => IsVictim(us, them) || IsNext(us, them)
			|| them != null && On(us) && states.TryGetValue(us, out State s) && s.prey.Contains(them) && AdvancedTuning.Get(us, HandsFreeKnob) >= .5;

		// Whether a deal would leave us owing goods or gold by the turn to a civ
		// we may attack before it is paid: we don't get out of a debt by going to
		// war (see Broker.Owes).
		public static bool BindsUs(Player us, Player them, TradeOffer weGive, TradeOffer weGet) => weGive.GivesOverTime() && !weGet.GivesOverTime()
			&& !weGive.partOfPeaceTreaty && !weGet.partOfPeaceTreaty && (KeepsFree(us, them) || !Empire.IsPerson(them) && MayTurnOn(us, them));

		private static bool ArmsAhead(Player us) => AdvancedTuning.Get(us, AheadKnob) >= .5;

		public const string ArmsRaceKnob = "ArmsRace";

		// Whether we always have someone to arm against: with nobody we could be
		// strong enough for soon, the one the most is to be had from in the end
		// (see LookAhead), and beside the war at hand the one after it. Early on,
		// buildings and settlers bring more. (Without it our army grew by a fifth
		// in the fifty turns after turn 200 when no neighbour was weak enough,
		// though our cities made as much as any rival's, and three in four of
		// those games were lost. With it from turn 180 on we had an army a sixth
		// bigger on turn 300, five more towns and a thirtieth more of the land;
		// measured with tools/ai-ladder.)
		private static bool Races(Player us) => AdvancedTuning.GetInt(us, ArmsRaceKnob) is int from and > 0 && Turn >= from;

		// Whom the army is built up against: a victim or, with none, the one we
		// mean to turn on once a treaty with it runs out or our last war with it
		// is long enough ago. The army would shrink beside its army until then,
		// and it would be too strong for us every time.
		private static List<Player> Foes(State s, Player us) {
			List<Player> foes = s.wars.Select(w => w.enemy).ToList();
			if (s.next != null && Races(us) && Within(us, s.next).Count > 0) {
				foes.Add(s.next);
			} else if (foes.Count == 0 && ArmsAhead(us) && s.next != null && Turn >= (int)AdvancedTuning.Get(us, FirstWarKnob) && InReach(s, us, s.next).Any()) {
				foes.Add(s.next);
			}
			return foes;
		}

		// The cities a war with them would bring us within forty turns, fitted
		// to the wars measured; and more for one with the biggest of our rivals:
		// what it loses to us it can't win the game with (measured likewise: a
		// tenth of the land more for the biggest rival costs us about half as
		// much as a tenth less for us).
		private static float CitiesToWin(State s, Player us, Player them, UnitPrototype attacker) {
			List<(City city, float distance)> near = InReach(s, us, them).OrderBy(x => x.distance).ToList();
			if (near.Count == 0 || attacker == null) {
				return 0;
			}
			float edge = EdgeOver(us, them), turns = TooStrong(us, them) ? TurnsToArm(s, us, them, attacker) : 0;
			float force = Math.Max(Force(us, them), turns > 0 ? edge : 0);
			float quality = QualityAgainst(s, us, near.Select(x => x.city), attacker);
			float cities = 5.5f * MathF.Log(Math.Clamp(force, .2f, 5)) + 5 * MathF.Log(near.Count + 1) + 2 * MathF.Log(quality) - 11;
			cities = Math.Clamp(cities, .25f, near.Count) + near.Sum(x => PrizesOf(us, x.city)) / CitizensACity;
			float biggest = EngineStorage.gameData.players.Where(p => p != us && !p.IsIndependent && !p.defeated).Max(SizeOf), size = SizeOf(them) / Math.Max(1, biggest);
			return cities * (1 + (float)AdvancedTuning.Get(us, RunawayKnob) * size * size) * Nearness(us, near) * near.Average(x => HomeWeight(us, x.city)) * MathF.Pow(.97f, Math.Min(turns, 100));
		}

		// What the usual city is worth, in citizens (see WorthOf).
		private const float CitizensACity = 9;

		public const string HomeKnob = "HomeFirst";
		// What a city on another landmass counts for beside one at home, while
		// rivals still have cities there.
		private const float AwayWeight = .4f;

		// The home continent comes first: what we take overseas while a rival
		// sits behind us divides the army.
		private static float HomeWeight(Player us, City city) {
			State s = states.GetOrCreateValue(us);
			if (s.homeTurn != Turn) {
				s.homeTurn = Turn;
				int home = us.cities.Count == 0 ? -1 : us.cities.GroupBy(c => c.location.continent).OrderByDescending(g => g.Sum(c => c.residents.Count + 3)).ThenBy(g => g.Key).First().Key;
				s.homeToClear = AdvancedTuning.Get(us, HomeKnob) >= .5 && EngineStorage.gameData.players.Exists(p => p != us && !p.IsIndependent && !p.defeated && p.cities.Exists(c => c.location.continent == home)) ? home : -1;
			}
			return s.homeToClear < 0 || city.location.continent == s.homeToClear ? 1 : AwayWeight;
		}

		// How much of what a war could bring is left with the way there, by the
		// nearest city.
		private static float Nearness(Player us, List<(City city, float distance)> near) => 1 / (1 + near[0].distance / (float)AdvancedTuning.Get(us, NearPreyKnob));

		// What a defender's place adds to its strength, about: dug in, in a
		// city or behind walls.
		private const float UsualBonus = 1.6f;

		private static float SizeOf(Player p) => p.cities.Sum(c => c.residents.Count + 3);
	}
}
