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
		// The human's governors and the Advanced AI keep their own ways, and
		// so do the modes with an AI of their own.
		public static bool On(Player player) {
			return player != null && !player.isHuman && !player.IsAdvancedAi && !player.IsIndependent
				&& !TideAI.IsOn() && !KingsAndNomadsAI.PlaysFor(player) && !HordeWar.On(player);
		}
	}
}
