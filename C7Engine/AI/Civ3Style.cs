using C7GameData;

namespace C7Engine.AI {
	// The Standard AI's choices made with Civ3's own formulas, read from the
	// Conquests 1.22 executable (Civ3Conquests.exe, Steam). Where a comment
	// says "Civ3 FUN_xxxxxxxx" or names an address, that is the function
	// there. Civ3Sites decides where cities go, Civ3Production what they
	// build, GovernmentAI.Civ3Score the government.
	//
	// The owner's decision, 2026-12-25: "make the 'Standard' AI as close to
	// Civ3 as possible", though it plays weaker so (doc/ai-review-2026-10.md).
	public static class Civ3Style {
		// HEURISTIC, ours: a game that ends sooner than this is one of the
		// short scored ones, such as the League's mods, where the owner wants
		// the AI to fight (2026-11-22; see OpportunityWar). Civ3's own limit
		// is 540 turns. Played by Civ3's formulas, the AIs took half as many
		// cities there (46 against 94, over 12 games of each of four mods).
		private const int ShortGame = 200;

		// The human's governors and the Advanced AI keep their own ways, and
		// so do short games and the modes with an AI of their own.
		public static bool On(Player player) {
			return player != null && !player.isHuman && !player.IsAdvancedAi && !player.IsIndependent
				&& !TideAI.IsOn() && !KingsAndNomadsAI.PlaysFor(player) && !HordeWar.On(player)
				&& !(EngineStorage.gameData is GameData gameData && OpportunityWar.TurnLimit(gameData) is int limit && limit < ShortGame);
		}
	}
}
