using System;
using System.Collections.Generic;
using System.Linq;
using C7Engine.AI.UnitAI;
using C7GameData;

namespace C7Engine.AI.Advanced {
	// The last wars, against rivals as big as we are.
	//
	// The army is built for the war at hand, and a war is begun once the army is
	// strong enough: with one strong rival left, neither came first. (In 14 of
	// the 27 games of the ladder's fifth rung that a rival won we were at peace
	// from turn 300 on, most of them under a protection pact with it that we
	// renewed every twenty turns, and in half of those we made up to three times
	// its shields; seen with tools/ai-ladder.)
	//
	// UNVERIFIED: the numbers here are the AI's judgement, tuned in games,
	// not Civ3's rules.
	internal static partial class Conquest {
		public const string ArmsRaceKnob = "ArmsRace";
		public const string LastBlowKnob = "LastBlow";
		public const string FarArmsKnob = "FarArms";
		public const string LateEdgeKnob = "LateEdge";

		// Whether we always have someone to arm against: with nobody we could be
		// strong enough for soon, the one the most is to be had from in the end
		// (see LookAhead). Early on, buildings and settlers bring more.
		private static bool Races(Player us) => AdvancedTuning.GetInt(us, ArmsRaceKnob) is int from and > 0 && Turn >= from;

		// Whether all we know of them is overseas, where our ships get to.
		private static bool IsOverseas(Player us, Player them) => Within(us, them).Count == 0 && Sails(us) && CitiesOverseas(us, them) > 0;

		private static int CitiesOverseas(Player us, Player them) {
			HashSet<int> reached = SeaRoutes.ReachableLandmasses(us);
			return them.cities.Count(c => reached.Contains(c.location.continent) && AIFogOfWar.KnowsTile(us, c.location));
		}

		// What a war with a civ overseas is worth beside one we can march on:
		// little, but more the more it holds and the sooner we are strong enough.
		private const float OverseasWorth = .01f;

		private static float OverseasScore(State s, Player us, Player them, UnitPrototype attacker) =>
			OverseasWorth * CitiesOverseas(us, them) * MathF.Pow(.97f, Math.Min(TurnsToArm(s, us, them, attacker), 100));

		// The cities we lack for a domination victory, as big as ours are on
		// average; infinity if it can't be won that way.
		private static float CitiesToDominate(Player us) {
			State s = states.GetOrCreateValue(us);
			if (s.shareTurn != Turn) {
				s.shareTurn = Turn;
				GameData gameData = EngineStorage.gameData;
				VictoryConditions v = gameData.victoryConditions;
				float all = gameData.map.tiles.Count(t => t.IsCountedForDomination()), people = gameData.players.Sum(p => p.cities.Sum(c => c.residents.Count));
				float land = us.tileKnowledge.CountDominationTiles() / Math.Max(1, all), ours = us.cities.Sum(c => c.residents.Count) / Math.Max(1, people);
				s.citiesToDominate = v is not { AllowDominationVictory: true } || us.cities.Count == 0 || land <= 0 || ours <= 0 ? float.PositiveInfinity
					: us.cities.Count * Math.Max(0, Math.Max(v.DominationTerritoryPercent / 100f / land, v.DominationPopulationPercent / 100f / ours) - 1);
			}
			return s.citiesToDominate;
		}

		// The turns over which we grow bolder.
		private const int BolderFrom = 200, BolderTo = 240;

		// How much of the usual edge will do late in the game, when there is no
		// time left to wait for more. (Of 600 wars we began after turn 230 on the
		// ladder's fifth and sixth rungs, the 52 with less than .9 of the victim's
		// army brought twelve cities each within forty turns, more than those with
		// twice its army, and that whatever the weapons; and in a quarter of the
		// games we lost we made more shields than any rival around turn 350, most
		// of the time at peace and with less of an army than the strongest;
		// measured with tools/ai-ladder.)
		private static float Late(Player us) => 1 - (1 - (float)AdvancedTuning.Get(us, LateEdgeKnob)) * Math.Clamp((Turn - BolderFrom) / (float)(BolderTo - BolderFrom), 0, 1);

		// The least of the usual edge that will do, however few cities we lack.
		private const float LeastEdgeShare = .5f;

		// How much of the usual edge we need to begin a war. With a few more cities
		// the game is won, before the enemy can take any back.
		private static float EdgeShare(Player us) {
			float few = (float)AdvancedTuning.Get(us, LastBlowKnob);
			return few <= 0 ? 1 : Math.Clamp(CitiesToDominate(us) / few, LeastEdgeShare, 1);
		}
	}
}
