using Godot;

// Text kept within a fixed area: it wraps to the area's width, is set in
// smaller type if it has too many lines for the area's height, and scrolls if
// even the smallest is too tall. The type is the game's own font at fixed
// sizes, so the lines break in the same places on every OS.
public partial class WrappedText : ScrollContainer {
	private const string FontPath = "res://Fonts/NotoSans-Regular.ttf";
	private const int SmallestFont = 11;

	private readonly Label label = new();
	private readonly int fontSize;

	public WrappedText(int fontSize, HorizontalAlignment horizontal, VerticalAlignment vertical) {
		this.fontSize = fontSize;
		HorizontalScrollMode = ScrollMode.Disabled;
		label.AutowrapMode = TextServer.AutowrapMode.WordSmart;
		label.HorizontalAlignment = horizontal;
		label.VerticalAlignment = vertical;
		label.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		label.SizeFlagsVertical = SizeFlags.ExpandFill;
		label.AddThemeConstantOverride("line_spacing", 0);
		AddChild(label);
		Resized += Fit;
	}

	public string Text {
		get => label.Text;
		set {
			label.Text = value;
			ScrollVertical = 0;
			Fit();
		}
	}

	private void Fit() {
		if (Size.X <= 0) {
			return;
		}
		int size = fontSize;
		FontFile font = FixedSizeFonts.Get(FontPath, size);
		while (size > SmallestFont && font.GetMultilineStringSize(label.Text, HorizontalAlignment.Left, Size.X, size).Y > Size.Y) {
			--size;
			font = FixedSizeFonts.Get(FontPath, size);
		}
		label.AddThemeFontOverride("font", font);
		label.AddThemeFontSizeOverride("font_size", size);
	}
}
