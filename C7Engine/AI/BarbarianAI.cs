using System.Collections.Generic;
using System.IO;
using System.Linq;
using Serilog;
using C7GameData.AIData;
using C7Engine.AI;
using C7Engine.AI.StrategicAI;
using C7Engine.AI.UnitAI;

namespace C7Engine {
	using C7GameData;
	using System;
	using System.Threading.Tasks;

	// What each barbarian does is Civ3's: see Civ3WarAI_Barbarians.cs.
	public static class BarbarianAI {

		public static async Task PlayTurn(Player player, GameData gameData) {
			if (!player.isBarbarians) {
				throw new Exception("Barbarian AI can only play barbarian players");
			}

			if (gameData.barbarianInfo.barbarianActivity == BarbarianActivity.None)
				return;

			// Units that spawned since the last update don't contribute to the
			// active tiles yet.
			player.tileKnowledge.RecomputeActiveTiles();

			foreach (MapUnit unit in player.units.ToArray()) {
				// Let the window draw between units on a long turn.
				await EngineStorage.YieldIfFrameBudgetSpent();

				// A unit may have died since the list was copied.
				if (!PlayerAI.IsStillOurs(unit, player)) {
					continue;
				}
				unit.Wake();
				C7GameData.UnitAI ai = new Civ3WarAI(unit, player);
				await ai.PlayTurn(player, unit);

				// Moving already updates our knowledge (and the active tiles)
				// for each tile entered, so the active tiles only need to be
				// recomputed if this reveals something new, e.g. for a unit
				// that didn't move.
				int knownBefore = player.tileKnowledge.knownTiles.Count;
				player.tileKnowledge.AddTilesToKnown(unit.location, recomputeActiveTiles: false);
				if (player.tileKnowledge.knownTiles.Count != knownBefore) {
					player.tileKnowledge.RecomputeActiveTiles();
				}
			}
		}
	}
}
