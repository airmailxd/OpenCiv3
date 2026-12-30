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
// The Advanced AI is meant to win by playing well (owner's request,
// 2026-12-27), so it gets less:
//  - it plays one level below the game's (AdvancedLevel), and on the levels
//    below Regent it has no penalty;
//  - nothing on growth, and nothing on research: it pays what a human on its
//    level pays;
//  - no better price when it trades techs with AIs;
//  - a share (Share.Production, Share.Support) of its level's cheaper
//    shields and free unit support;
//  - its level's extra units at the start and its cap on anarchy.
public static class AiBonuses {
	// The part of its level's advantages an Advanced AI gets, in percent.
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

	public static readonly Share DefaultShare = new();

	// The shares in force. AI trials change them to measure what each is
	// worth; a game never does.
	public static Share AdvancedShare { get; set; } = DefaultShare;

	// Whether the level weighs on the player as on a person. On every level
	// Civ3's AI has Regent's content citizens, corruption, martial law and
	// bonus against barbarians, what its huts hold is Monarch's here, and
	// its anarchy is no longer than the level's cap.
	public static bool LivesAsAPerson(Player player) {
		return player.isHuman || (player.IsAdvancedAi && AdvancedShare.PersonsRules);
	}

	// The level whose advantages the Advanced AIs of the game get: the one
	// the game sets for them (AI trials do), or the one below the game's,
	// and never one on which an AI pays more than a human.
	public static Difficulty AdvancedLevel(GameData gameData) {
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
		return player.IsAdvancedAi ? 1 - (1 - factor) * AdvancedShare.Production / 100 : factor;
	}

	// The food a city of the player's needs to grow, of what a human's needs.
	public static int FoodToGrow(GameData gameData, Player player, int food) {
		if (gameData == null || player.isHuman || player.IsAdvancedAi) {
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
		return player.IsAdvancedAi ? units * AdvancedShare.Support / 100 : units;
	}

	// How many of a kind of extra unit the player starts with.
	public static int StartUnits(Player player, int units) {
		return player.IsAdvancedAi ? units * AdvancedShare.StartUnits / 100 : units;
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
		if (player.IsAdvancedAi && AdvancedShare.HumanResearch) {
			return Math.Min(AdvancedLevel(gameData).AiCostFactor, 10);
		}
		return gameData.gameDifficulty.HumanCostFactor;
	}

	// How far two AIs bend for each other when they trade techs, in percent
	// (the level's AI-to-AI trade rate): 100, not at all, when one of them is
	// an Advanced AI.
	public static int TradeRate(GameData gameData, Player a, Player b) {
		if (a is { IsAdvancedAi: true } || b is { IsAdvancedAi: true }) {
			return 100;
		}
		return gameData?.gameDifficulty?.AIToAITradeRate ?? 100;
	}
}
