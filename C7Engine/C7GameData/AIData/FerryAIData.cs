namespace C7GameData.AIData {
	// A transport taking a settler and its escort across the water. Where to
	// board and land is in the settler's SettlerAIData.
	public class FerryAIData : UnitAIData {
		public MapUnit settler;

		// The way to the port, and then to the water by the landing.
		public TilePath path;

		// The turn since which it has been held up at sea, or -1.
		public int heldUpSinceTurn = -1;

		public override string ToString() {
			return "ferrying " + settler;
		}
	}
}
