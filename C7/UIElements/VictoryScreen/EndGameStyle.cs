using Godot;

// The look the pages at the end of the game share (the replay, the Hall of
// Fame with Modern graphics, and what's around the victory screen): dark
// panels edged in gold, with light text, in the game's own font.
public static class EndGameStyle {
	public static readonly Color Page = Color.Color8(16, 19, 27);
	public static readonly Color PanelFill = Color.Color8(26, 31, 42);
	public static readonly Color Edge = Color.Color8(74, 66, 46);
	public static readonly Color Gold = Color.Color8(222, 188, 112);
	public static readonly Color Text = Color.Color8(236, 230, 214);
	public static readonly Color Quiet = Color.Color8(158, 156, 148);

	public static Font Regular => LineChart.RegularFont;
	public static Font Bold => LineChart.BoldFont;

	public static StyleBoxFlat Box(Color fill, Color edge, int radius = 6, float margin = 0) {
		StyleBoxFlat box = new() { BgColor = fill, BorderColor = edge, AntiAliasing = true };
		box.SetBorderWidthAll(1);
		box.SetCornerRadiusAll(radius);
		if (margin > 0) {
			box.SetContentMarginAll(margin);
		}
		return box;
	}

	public static Panel MakePanel() {
		Panel panel = new() { MouseFilter = Control.MouseFilterEnum.Ignore };
		panel.AddThemeStyleboxOverride("panel", Box(PanelFill, Edge));
		return panel;
	}

	public static Label MakeLabel(string text, int size, Color color, bool bold = false) {
		Label label = new() { Text = text, VerticalAlignment = VerticalAlignment.Center, MouseFilter = Control.MouseFilterEnum.Ignore };
		label.AddThemeFontOverride("font", bold ? Bold : Regular);
		label.AddThemeFontSizeOverride("font_size", size);
		label.AddThemeColorOverride("font_color", color);
		return label;
	}

	// A button's looks. prominent is for the one that goes on to the next
	// page.
	public static void Dress(BaseButton button, bool prominent = false) {
		Color fill = prominent ? Color.Color8(122, 92, 38) : Color.Color8(42, 48, 62);
		Color lit = prominent ? Color.Color8(150, 114, 50) : Color.Color8(60, 68, 86);
		Color edge = prominent ? Gold : Edge;
		button.AddThemeStyleboxOverride("normal", Box(fill, edge, 5, 6));
		button.AddThemeStyleboxOverride("hover", Box(lit, Gold, 5, 6));
		button.AddThemeStyleboxOverride("pressed", Box(fill.Darkened(0.25f), Gold, 5, 6));
		button.AddThemeStyleboxOverride("hover_pressed", Box(lit, Gold, 5, 6));
		button.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());
		button.AddThemeFontOverride("font", prominent ? Bold : Regular);
		button.AddThemeFontSizeOverride("font_size", prominent ? 16 : 14);
		foreach (string color in new[] { "font_color", "font_hover_color", "font_pressed_color", "font_hover_pressed_color", "font_focus_color" }) {
			button.AddThemeColorOverride(color, Text);
		}
		button.FocusMode = Control.FocusModeEnum.None;
	}
}
