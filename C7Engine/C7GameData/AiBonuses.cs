using System;

namespace C7GameData;

// What an AI player gets from the difficulty level.
//
// The Standard AI gets what Civ3's AI gets on the game's level: cheaper
// shields and growth, extra units at the start, free unit support, a cap on
// anarchy, cheaper hurrying (Civ3Hurry), better prices when it trades techs
// with other AIs, and research at Regent's cost on every level (a human pays
// more from Monarch up). Below Regent its shields and growth cost it more
// than a human's.
//
// The Advanced AI gets the same, to the letter: it differs from the Standard
// AI only in how it plays (owner's ruling, 2027-01-01, in place of the one of
// 2026-12-27 that gave it less). What it did without until then is left for
// AI trials, to show what its play alone is worth (see Share):
//  - one level below the game's (AdvancedLevel), and no penalty on the levels
//    below Regent;
//  - nothing on growth, on hurrying, nor on research: it pays what a human on
//    its level pays;
//  - no better price when it trades techs with AIs;
//  - a share (Share.Production, Share.Support) of its level's cheaper
//    shields and free unit support;
//  - its level's extra units at the start and its cap on anarchy.
public static class AiBonuses {
	// The part of its level's advantages an Advanced AI gets in a trial that
	// gives it less than the Standard AI, in percent.
	public sealed record Share {
		public int Production { get; init; } = 50;
		public int Support { get; init; } = 50;
		public int StartUnits { get; init; } = 100;
		// Whether it researches at a human's price on its level, rather than
		// at Regent's as the Standard AI does.
		public bool HumanResearch { get; init; } = true;
		// Whether it lives by a person's rules where Civ3 has others for its
		// AI (see LivesAsAPerson). Off in a game: only trials that set it
		// beside what a person did on the same map turn it on.
		public bool PersonsRules { get; init; }
	}

	// What the ladder (tools/ai-ladder) was played with.
	public static readonly Share LadderShare = new();

	// The shares in force, for AI trials; null, as in every game, for all
	// that the Standard AI gets.
	public static Share AdvancedShare { get; set; }

	// The shares the player is held to, or null if it gets everything.
	internal static Share HeldTo(Player player) => player is { IsAdvancedAi: true } ? AdvancedShare : null;

	// Whether the level weighs on the player as on a person. On every level
	// Civ3's AI has Regent's content citizens, corruption, martial law and
	// bonus against barbarians, what its huts hold is Monarch's here, and
	// its anarchy is no longer than the level's cap.
	public static bool LivesAsAPerson(Player player) {
		return player.isHuman || HeldTo(player)?.PersonsRules == true;
	}

	// The level whose advantages the Advanced AIs of the game get: the
	// game's. In AI trials, the one set for them, or with less than the
	// Standard AI's share the one below the game's, and then never one on
	// which an AI pays more than a human.
	public static Difficulty AdvancedLevel(GameData gameData) {
		if (AdvancedShare == null && gameData.advancedAiDifficulty == null) {
			return gameData.gameDifficulty;
		}
		Difficulty neutral = gameData.AiRulesDifficulty();
		if (gameData.advancedAiDifficulty is Difficulty set) {
			return set.AiCostFactor > set.HumanCostFactor ? neutral : set;
		}
		int lower = gameData.difficulties.IndexOf(gameData.gameDifficulty) - 1;
		return lower <= gameData.difficulties.IndexOf(neutral) ? neutral : gameData.difficulties[lower];
	}

	// What the player's shields cost, against a human's 1.
	public static float ShieldCostFactor(GameData gameData, Player player) {
		if (player.isHuman) {
			return 1;
		}
		Difficulty level = gameData.AiBonusDifficulty(player);
		float factor = level.AiCostFactor / (float)level.HumanCostFactor;
		return HeldTo(player) is Share share ? 1 - (1 - factor) * share.Production / 100 : factor;
	}

	// The food a city of the player's needs to grow, of what a human's needs.
	public static int FoodToGrow(GameData gameData, Player player, int food) {
		if (gameData == null || player.isHuman || HeldTo(player) != null) {
			return food;
		}
		Difficulty level = gameData.AiBonusDifficulty(player);
		return level is { AiCostFactor: > 0 } ? Math.Max(1, food * level.AiCostFactor / level.HumanCostFactor) : food;
	}

	// The units the player keeps for free on top of its government's.
	public static int FreeUnits(GameData gameData, Player player, int cities) {
		if (player.isHuman) {
			return 0;
		}
		Difficulty level = gameData.AiBonusDifficulty(player);
		int units = level.AdditionalFreeUnitSupport + cities * level.UnitSupportBonusForEachSettlement;
		return HeldTo(player) is Share share ? units * share.Support / 100 : units;
	}

	// How many of a kind of extra unit the player starts with.
	public static int StartUnits(Player player, int units) {
		return HeldTo(player) is Share share ? units * share.StartUnits / 100 : units;
	}

	// The cost factor of the player's research (CF in GameData.TechCostFor;
	// the lower, the dearer).
	//
	// Only the human pays the level's: the AI always researches as if on
	// Regent (CF 10), while on Emperor (CF 8) a human's techs cost 10/8 as
	// much. See
	// https://forums.civfanatics.com/threads/ai-difficulty-level-bonuses.37490/.
	// "For the purposes of the research cost formula, CF has a maximum value
	// of 10" (https://forums.civfanatics.com/threads/research-cost-formula-v1-29f.29485/),
	// so below Regent a human's techs cost no less than on Regent.
	public static int ResearchCostFactor(GameData gameData, Player player) {
		if (player.isHuman) {
			return Math.Min(gameData.gameDifficulty.AiCostFactor, 10);
		}
		if (HeldTo(player)?.HumanResearch == true) {
			return Math.Min(AdvancedLevel(gameData).AiCostFactor, 10);
		}
		return gameData.gameDifficulty.HumanCostFactor;
	}

	// Whether the player hurries at the AI's price (see City.AiHurryPrice)
	// without saying what for, as the Advanced AI, which has reasons of its
	// own, does: the price then goes by what is hurried.
	public static bool HurriesCheaply(Player player) => !player.isHuman && player.IsAdvancedAi && HeldTo(player) == null;

	// How far two AIs bend for each other when they trade techs, in percent
	// (the level's AI-to-AI trade rate): 100, not at all, when one of them is
	// an Advanced AI held to less in a trial.
	public static int TradeRate(GameData gameData, Player a, Player b) {
		if (HeldTo(a) != null || HeldTo(b) != null) {
			return 100;
		}
		return gameData?.gameDifficulty?.AIToAITradeRate ?? 100;
	}
}
