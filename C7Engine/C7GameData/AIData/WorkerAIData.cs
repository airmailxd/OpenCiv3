namespace C7GameData.AIData {
	// The Standard AI's workers do one thing at a time (see
	// Civ3WorkerAI.cs): go to a tile, do a job where they are, build a road
	// (and a colony at the end of it) to a tile, wait, or, with no use for
	// them, join the city they're in or be disbanded. None is another
	// worker's plan.
	public enum Civ3WorkerStep { None, GoTo, Job, RoadTo, Wait, GiveUp }

	public class WorkerAIData : UnitAIData {
		// The job to do at the destination, or null for a colony.
		public Terraform workerMove;
		public Tile destination;
		public TilePath pathToDestination;

		// Whether the worker is going to found a colony at the destination
		// (see WorkerHoldingsAI).
		public bool buildColony;

		// The unit this plan was made for.
		public MapUnit worker;

		// Kings & Nomads: whether the plan takes the worker outside our
		// land, so that it goes with an escort, and the escort (see
		// CityStateRoadAI).
		public bool needsEscort;
		public MapUnit escort;

		// Kings & Nomads: whether the job is a road towards a city-state.
		public bool cityStateRoad;

		public Civ3WorkerStep civ3Step;

		public override string ToString() {
			return (buildColony ? "colony" : workerMove?.UIAction ?? civ3Step.ToString()) + " at " + destination;
		}
	}
}
