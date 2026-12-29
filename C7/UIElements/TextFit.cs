using Godot;

// Keeps text within the space it has.
public static class TextFit {
	// Sets the label's text on one line no wider than `width`: at the given
	// font size if it fits, else in smaller type, and if even the smallest is
	// too wide, cut short with the whole text in the tooltip. The label must
	// be in the tree, to be measured in its theme's font.
	public static void OneLine(Label label, string text, float width, int fontSize, int smallest = 11) {
		LabelSettings settings = label.LabelSettings;
		Font font = settings?.Font ?? label.GetThemeFont("font");
		float WidthAt(int size) => font.GetMultilineStringSize(text, HorizontalAlignment.Left, -1, size).X;
		int fitting = fontSize;
		while (fitting > smallest && WidthAt(fitting) > width) {
			--fitting;
		}
		bool cut = WidthAt(fitting) > width;
		if (settings != null) {
			settings.FontSize = fitting;
		} else {
			label.AddThemeFontSizeOverride("font_size", fitting);
		}
		label.Text = text;
		label.ClipText = cut;
		label.TextOverrunBehavior = cut ? TextServer.OverrunBehavior.TrimEllipsis : TextServer.OverrunBehavior.NoTrimming;
		label.CustomMinimumSize = new Vector2(cut ? width : 0, label.CustomMinimumSize.Y);
		label.TooltipText = cut ? text : "";
		label.MouseFilter = cut ? Control.MouseFilterEnum.Pass : Control.MouseFilterEnum.Ignore;
	}

	// Light text for a button on a dark panel: the game's theme writes in
	// ink, for parchment.
	public static void LightText(Button button) {
		button.AddThemeColorOverride("font_color", Colors.White);
		button.AddThemeColorOverride("font_focus_color", Colors.White);
		button.AddThemeColorOverride("font_hover_color", new Color(1, 0.85f, 0.5f));
	}

	// The height the label's text takes at its width.
	public static int Height(Label label) {
		int lines = Mathf.Max(1, label.GetLineCount());
		return lines * label.GetLineHeight() + (lines - 1) * label.GetThemeConstant("line_spacing");
	}
}

// A label of a set width that cuts short what doesn't fit, and says all of it
// in its tooltip when it does. While it all fits, the mouse passes it by.
public partial class TrimmedLabel : Label {
	public TrimmedLabel() {
		ClipText = true;
		TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
		MouseFilter = MouseFilterEnum.Pass;
	}

	private bool IsCut => GetThemeFont("font").GetMultilineStringSize(Text, HorizontalAlignment.Left, -1, GetThemeFontSize("font_size")).X > Size.X;

	public override bool _HasPoint(Vector2 point) =>
		new Rect2(Vector2.Zero, Size).HasPoint(point) && (TooltipText != "" || (AutowrapMode == TextServer.AutowrapMode.Off && IsCut));

	public override string _GetTooltip(Vector2 atPosition) => TooltipText != "" ? TooltipText : Text;
}
