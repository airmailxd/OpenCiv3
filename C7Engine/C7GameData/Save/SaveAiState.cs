using System.Collections.Generic;

namespace C7GameData.Save {

	// What an AI player remembers from turn to turn that changes how it
	// plays (see C7Engine.AI.AiSaveState), so that a game reloaded plays on
	// as it would have. Units, cities and players are kept by id. Null in
	// saves made before it was saved, and for human players; loading then
	// starts the AI afresh, with no campaign and nothing asked of anyone.
	public class SaveAiState {
		// The campaign the AI is running (see C7Engine.AI.WarCampaign), or
		// null.
		public SaveWarCampaign warCampaign;
		// The turn before which the AI starts no new campaign in a war it is
		// in, after giving one up; null for none.
		public int? nextCampaignTurn;
		// The civs the AI plots war on (see C7Engine.AI.Civ3War); null for
		// none, as in older saves.
		public List<ID> plotsWarOn;
		// The turn the AI last asked each civ (by id) for an alliance or
		// embargo (see DealProposalAI), and for a right of passage (see
		// RightOfPassageAI).
		public Dictionary<string, int> dealRequestTurns;
		public Dictionary<string, int> passageRequestTurns;
		// The turn the AI last disbanded an obsolete unit (see
		// ObsoleteUnits); null if it hasn't.
		public int? lastDisbandedTurn;
		// The gold per shield the AI reckons wins a unit on the market (see
		// MarketAI); null if it has no reckoning yet.
		public double? marketPricePerShield;
		// An Advanced AI's strategy (see StrategicPlan); null for none.
		public StrategicPlan strategicPlan;
		// An Advanced AI's reviewed policy (see AdvancedPolicy); null for
		// none.
		public AdvancedPolicy advancedPolicy;
		// An Advanced AI's place in the phase-plan script (see
		// GamePhaseState); null for none, as in older saves.
		public GamePhaseState gamePhase;
		// What an Advanced AI's war planner remembers; null for none, as in
		// older saves.
		public SaveConquest conquest;
	}

	// See C7Engine.AI.Advanced.Conquest. Units, cities and civs are kept by id.
	public class SaveConquest {
		public List<SaveConquestWar> wars = new();
		// The soldiers sent against a city together, and those going by ship.
		public List<SaveConquestStack> stacks = new();
		public List<SaveConvoy> convoys = new();
		// The soldiers with no target, the empty ships on their way home, and
		// those who guard a town for the night.
		public List<ID> pool = new(), homing = new(), watch = new();
		// The civ to conquer after those it fights.
		public ID next;
		public int idle, idleLately, lookedOverseas;
		// Until when civs are left alone, and cities no way leads to; since when
		// armies have waited for more soldiers, and ships in port.
		public Dictionary<string, int> barredUntil = new(), noWayUntil = new(), raised = new(), inPortSince = new();
		// The tiles strangers have barred for too long.
		public List<SaveClosedTile> closed = new();
		// The garrisons it has seen, how strong the armies were, the cities its
		// soldiers gather in and those that build its ships.
		public List<SaveGarrison> seen = new();
		public List<SaveArmies> armies = new();
		public List<SaveRally> rally = new();
		public List<ID> shipyards = new();
	}

	public class SaveClosedTile {
		public TileLocation at;
		public int until;
	}

	public class SaveConquestWar {
		public ID enemy;
		public int chosen;
		public bool atWar;
		public int lastGain;
		public int since;
		// The turn and the size of each city taken, and of each one lost.
		public List<int[]> gains = new(), losses = new();
	}

	public class SaveConquestStack {
		public ID target, enemy;
		public TileLocation? at;
		public string phase;
		public int since, due, struck;
		public float march;
		// The tile it can't go on to because of strangers there, and since when.
		public TileLocation? heldBy;
		public int heldSince;
		public List<ID> units = new();
	}

	public class SaveConvoy {
		public List<ID> ships = new(), units = new();
		public ID target, enemy, port;
		public TileLocation? water, landing;
		public bool sailing, returning;
		public int since;
	}

	public class SaveGarrison {
		public ID city;
		public int turn;
		public List<float> strengths = new();
		public List<int> hitPoints = new();
	}

	public class SaveArmies {
		public int turn;
		public Dictionary<string, float> strength = new();
	}

	public class SaveRally {
		public int land;
		public bool wheels;
		public ID city;
	}

	// See C7Engine.AI.WarCampaign.Campaign.
	public class SaveWarCampaign {
		public ID enemy;
		public ID target;
		public string phase;
		public int phaseStartTurn;
		public TileLocation? stackTile;
		public List<ID> units = new();
		public int failures;
		public double knownDefenderHitPoints = -1;
		public double knownHitsEach;
		public int shortTurns;
		public TileLocation? retreatTo;
		public bool cooldown = true;
		// Whether it is the phase-plan script's campaign (see
		// C7Engine.AI.Advanced.PhasePlan).
		public bool script;
	}
}
