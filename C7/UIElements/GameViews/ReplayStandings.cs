using System.Collections.Generic;
using System.Linq;
using Godot;

// The replay's list of civs at the turn shown, the largest first: its color
// on the map, its cities and its share of the world's land. A civ with
// nothing on the map, yet or any more, is faint.
public partial class ReplayStandings : Control {
	public record Row(string Name, Color Color, int Cities, int Tiles, float Land);

	private const float RowHeight = 24, HeadingHeight = 24;
	private const int FontSize = 13;

	private List<Row> rows = new();

	public ReplayStandings() {
		MouseFilter = MouseFilterEnum.Pass;
	}

	public void SetRows(IEnumerable<Row> unsorted) {
		// Stable, so civs of a size keep their order.
		rows = unsorted.OrderByDescending(r => r.Tiles).ThenByDescending(r => r.Cities).ToList();
		CustomMinimumSize = new Vector2(0, HeadingHeight + rows.Count * RowHeight);
		QueueRedraw();
	}

	public override void _Draw() {
		const float landWidth = 52, citiesWidth = 52, right = 8;
		float land = Size.X - right - landWidth, cities = land - citiesWidth;
		Font font = EndGameStyle.Regular;
		DrawString(EndGameStyle.Bold, new Vector2(4, 16), "Civilization", HorizontalAlignment.Left, cities - 4, FontSize, EndGameStyle.Gold);
		DrawString(EndGameStyle.Bold, new Vector2(cities, 16), "Cities", HorizontalAlignment.Right, citiesWidth, FontSize, EndGameStyle.Gold);
		DrawString(EndGameStyle.Bold, new Vector2(land, 16), "Land", HorizontalAlignment.Right, landWidth, FontSize, EndGameStyle.Gold);
		for (int i = 0; i < rows.Count; ++i) {
			Row row = rows[i];
			float top = HeadingHeight + i * RowHeight, baseline = top + 16;
			bool there = row.Tiles > 0 || row.Cities > 0;
			Color ink = there ? EndGameStyle.Text : EndGameStyle.Quiet with { A = 0.6f };
			// A bar behind the row for the civ's share of the land.
			DrawRect(new Rect2(0, top + 1, (Size.X - right) * row.Land, RowHeight - 2), row.Color with { A = 0.28f });
			DrawRect(new Rect2(4, top + 6, 12, 12), there ? row.Color : row.Color with { A = 0.35f });
			DrawString(font, new Vector2(24, baseline), row.Name, HorizontalAlignment.Left, cities - 28, FontSize, ink);
			DrawString(font, new Vector2(cities, baseline), there ? row.Cities.ToString() : "–", HorizontalAlignment.Right, citiesWidth, FontSize, ink);
			DrawString(font, new Vector2(land, baseline), there ? row.Land.ToString("P0") : "–", HorizontalAlignment.Right, landWidth, FontSize, ink);
		}
	}
}
