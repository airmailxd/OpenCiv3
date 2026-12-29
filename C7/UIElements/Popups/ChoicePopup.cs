using Godot;
using System;
using System.Collections.Generic;

// A popup with a header, a message and a list of choices. A choice without an
// action is shown greyed out, as an option that isn't available.
public partial class ChoicePopup : Popup {
	public class Choice {
		public string label;
		public Action action;

		public Choice(string label, Action action) {
			this.label = label;
			this.action = action;
		}
	}

	private readonly string header;
	private readonly string message;
	private readonly List<Choice> choices;
	private readonly bool cancellable;

	// A popup that isn't cancellable must be answered, so Escape picks its last
	// available choice, which should be the most neutral one (like abstaining).
	public ChoicePopup(string header, string message, List<Choice> choices, bool cancellable = true) {
		alignment = BoxContainer.AlignmentMode.Center;
		margins = new Margins(top: 100);
		this.header = header;
		this.message = message;
		this.choices = choices;
		this.cancellable = cancellable;
	}

	public override bool OnEscape() {
		if (cancellable) {
			return true;
		}
		Choice last = choices.FindLast(c => c.action != null);
		if (last != null) {
			GetParent().EmitSignal(PopupOverlay.SignalName.HidePopup);
			last.action();
			return false;
		}
		return true;
	}

	public override void _Ready() {
		base._Ready();

		const int width = 560;
		const int rowHeight = 25;
		// The width is needed to lay out what's in the popup, and the height
		// is known once that's done.
		AddTexture(width, 0);
		AddHeader(header, 10);

		// The message and the choices wrap within the popup, which grows to
		// hold them.
		int vOffset = 55;
		if (!string.IsNullOrEmpty(message)) {
			vOffset += TextFit.Height(AddMessage(message, width, vOffset)) + 10;
		}

		foreach (Choice choice in choices) {
			int height;
			if (choice.action == null) {
				Label unavailable = AddMessage(choice.label, width, vOffset, 30);
				unavailable.Modulate = new Color(0.4f, 0.4f, 0.4f);
				height = TextFit.Height(unavailable);
			} else {
				Action action = choice.action;
				height = AddButton(choice.label, vOffset, () => {
					GetParent().EmitSignal(PopupOverlay.SignalName.HidePopup);
					action();
				});
			}
			vOffset += Math.Max(rowHeight, height + 3);
		}

		int popupHeight = vOffset + 45 + (cancellable ? 30 : 0);
		AddTexture(width, popupHeight);
		AddBackground(width, popupHeight);
		// Behind the rest, which was added first to measure it.
		MoveChild(GetChild(GetChildCount() - 1), 0);

		if (cancellable) {
			AddCancelButton(new Vector2(width - 30, popupHeight - 47));
		}
	}
}
