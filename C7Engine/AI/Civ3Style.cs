using C7GameData;

namespace C7Engine.AI {
	// The Standard AI's choices made with Civ3's own formulas, read from the
	// Conquests 1.22 executable (Civ3Conquests.exe, Steam). Where a comment
	// says "Civ3 FUN_xxxxxxxx" or names an address, that is the function
	// there. Civ3Sites decides where cities go, Civ3Production what they
	// build, GovernmentAI.Civ3Score the government, WorkerAI.Civ3Plan what
	// workers do.
	//
	// The owner's decisions, 2026-12-25: "make the 'Standard' AI as close to
	// Civ3 as possible", though it plays weaker so (doc/ai-review-2026-10.md),
	// and of the owner's own earlier rulings on the AI: "everything should
	// give way". Those rulings still hold for the Advanced AI and the modes
	// below.
	public static class Civ3Style {
		// The human's governors and the Advanced AI keep their own ways, and
		// so do the modes with an AI of their own.
		public static bool On(Player player) {
			return player != null && !player.isHuman && !player.IsAdvancedAi && !player.IsIndependent
				&& !TideAI.IsOn() && !KingsAndNomadsAI.PlaysFor(player) && !HordeWar.On(player);
		}
	}
}
