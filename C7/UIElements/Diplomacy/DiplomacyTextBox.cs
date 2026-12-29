using Godot;

// What is in the box under the leader's head on the talk and demand screens
// (diplomacy.offer): the leader's words, and under them, up from the foot of
// the box, the human's answers. Both wrap within the box.
public partial class DiplomacyTextBox : VBoxContainer {
	// The box in the art, Civ3's and the game's own alike, goes from
	// (298, 326) to (734, 566). This is what's inside its padding, under the
	// civ's name, and centered under the leader's head.
	private static readonly Rect2 Area = new(307, 354, 410, 200);

	private const int FontSize = 14;

	private readonly WrappedText message = new(FontSize, HorizontalAlignment.Center, VerticalAlignment.Center);

	public DiplomacyTextBox() {
		Position = Area.Position;
		Size = Area.Size;
		AddThemeConstantOverride("separation", 0);
		message.SizeFlagsVertical = SizeFlags.ExpandFill;
		AddChild(message);
	}

	public void Say(string text) {
		message.Text = text;
	}

	public Button AddAnswer(string text, System.Action pressed) {
		FontFile font = FixedSizeFonts.Get("res://Fonts/NotoSans-Regular.ttf", FontSize);
		Button answer = new() { Text = text, Alignment = HorizontalAlignment.Left };
		answer.AddThemeFontOverride("font", font);
		answer.AddThemeFontSizeOverride("font_size", FontSize);
		// A short answer is only as wide as its words, so that the rest of
		// its line isn't part of the button.
		if (font.GetStringSize(text, HorizontalAlignment.Left, -1, FontSize).X > Area.Size.X) {
			answer.AutowrapMode = TextServer.AutowrapMode.WordSmart;
		} else {
			answer.SizeFlagsHorizontal = SizeFlags.ShrinkBegin;
		}
		answer.Pressed += pressed;
		AddChild(answer);
		return answer;
	}
}
