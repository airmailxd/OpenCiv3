using System.Linq;
using C7GameData;

namespace C7Engine.AI.Advanced {
	// The Great Library as a prize of war.
	//
	// Each turn it teaches its owner every tech that two civs it knows have,
	// until the owner learns Education (see Player.DoGreatLibraryUpdates). To a
	// civ that is behind, no other city is worth as much: ours once took it
	// around turn 220 and went from 22 techs to 48. But in 24 of the 28 games
	// in which we took it we knew Education by then, and it was dead (seen with
	// tools/ai-ladder, against Demigods). No soldier before the Industrial Age
	// needs Education or what follows from it, so it can wait.
	//
	// UNVERIFIED: the weights are the AI's judgement, not Civ3's rules.
	internal static partial class Conquest {
		public const string LibraryKnob = "LibraryWorth";
		public const string LibraryHoldKnob = "LibraryHold";

		// With fewer techs than this to be had from it, we go on as usual.
		private const int FewTechs = 2;

		// The wonder, the city it stands in (everyone is told of a wonder and
		// its city), or none if it is no use to us any more, and how many techs
		// it would teach us at once; as of this turn.
		private static (Building wonder, City city, int techs) Library(Player us) {
			State s = states.GetOrCreateValue(us);
			if (s.libraryTurn != Turn) {
				s.libraryTurn = Turn;
				GameData gameData = EngineStorage.gameData;
				Building wonder = gameData.Buildings.Find(b => b.gainAnyTechKnownByTwoCivs);
				City city = wonder == null || wonder.IsObsoleteFor(us) ? null
					: gameData.players.SelectMany(p => p.cities).FirstOrDefault(c => c.constructed_buildings.Exists(b => b.building == wonder));
				s.library = (wonder, city, city == null ? 0 : us.TechsTwoCivsKnow(gameData).Count);
			}
			return s.library;
		}

		// What taking the city would bring besides itself, in citizens' worth.
		private static float LibraryWorth(Player us, City city) {
			float each = (float)AdvancedTuning.Get(us, LibraryKnob);
			return each > 0 && Library(us) is (_, City at, int techs) && at == city ? each * techs : 0;
		}

		// Whether we would rather not learn the tech yet: it would end the use
		// of the library, which is ours or may still be.
		public static bool HoldsOff(Player us, Tech tech) {
			if (tech == null || !On(us) || Turn >= AdvancedTuning.GetInt(us, LibraryHoldKnob)) {
				return false;
			}
			(Building wonder, City city, int techs) = Library(us);
			return city != null && wonder.renderedObsoleteBy == tech
				&& (city.owner == us || techs >= FewTechs && us.cities.Exists(c => c.location.continent == city.location.continent));
		}
	}
}
