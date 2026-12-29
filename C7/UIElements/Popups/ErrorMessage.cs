using Godot;

public partial class ErrorMessage : Popup {
	private string message = "";

	public ErrorMessage(string message) {
		this.message = message;
		alignment = BoxContainer.AlignmentMode.Center;
		margins = new Margins(top: 100);
	}

	public override void _Ready() {
		base._Ready();

		AddTexture(615, 325);
		AddBackground(615, 325);

		AddHeader("Load Error", 10);

		// The message may be an exception's, of any length: it wraps, and
		// scrolls if there's too much of it.
		WrappedText errorDescription = new(14, HorizontalAlignment.Left, VerticalAlignment.Top) {
			Position = new Vector2(25, 60),
			Size = new Vector2(565, 220),
			Text = "Not a valid save file\n" + message,
		};
		AddChild(errorDescription);

		AddButton("Return to Menu", 290, quit);
	}

	// The game couldn't be loaded, so there's nothing to go back to.
	public override bool OnEscape() {
		return false;
	}

	private void quit() {
		GetTree().ChangeSceneToFile("res://UIElements/MainMenu/main_menu.tscn");
	}
}
