using System;
using System.Collections.Generic;
using System.Linq;
using C7GameData;
using Godot;

// The replay's Histograph and its bar of the turns played, in one: a line
// for each civ over the whole game, bright up to the turn shown and faint
// after it. Clicking or dragging on it goes to a turn.
public partial class ReplayTimeline : Control {
	public record Line(Color Color, List<(int turn, int value)> Points);

	// Called with the turn clicked on or dragged to.
	public Action<int> TurnPicked;
	// The date of a turn, for the axis and under the mouse.
	public Func<int, string> DateOf = turn => turn.ToString();

	private List<Line> lines = new();
	private int firstTurn, lastTurn = 1, shownTurn, top = 1, step = 1;
	private float? hoverX;

	private const int FontSize = 12;
	private const float AxisLeft = 52, AxisBottom = 22, Inset = 10;

	public ReplayTimeline() {
		MouseFilter = MouseFilterEnum.Stop;
		MouseDefaultCursorShape = CursorShape.PointingHand;
		ClipContents = true;
		MouseExited += () => {
			hoverX = null;
			QueueRedraw();
		};
	}

	public void SetLines(List<Line> lines, int firstTurn, int lastTurn) {
		this.lines = lines;
		this.firstTurn = firstTurn;
		this.lastTurn = Math.Max(lastTurn, firstTurn + 1);
		int highest = Math.Max(1, lines.SelectMany(l => l.Points).Select(p => p.value).DefaultIfEmpty(1).Max());
		(double niceStep, _, double niceTop) = LineChart.NiceAxis(0, highest, 4);
		step = Math.Max(1, (int)niceStep);
		top = Math.Max(step, (int)Math.Ceiling(niceTop / step) * step);
		QueueRedraw();
	}

	public void ShowTurn(int turn) {
		shownTurn = turn;
		QueueRedraw();
	}

	private Rect2 Plot => new(AxisLeft, Inset, Math.Max(1, Size.X - AxisLeft - Inset), Math.Max(1, Size.Y - Inset - AxisBottom));

	private float X(float turn) => Plot.Position.X + Plot.Size.X * (turn - firstTurn) / (lastTurn - firstTurn);

	private int TurnAt(float x) =>
		Math.Clamp(firstTurn + (int)MathF.Round((x - Plot.Position.X) / Plot.Size.X * (lastTurn - firstTurn)), firstTurn, lastTurn);

	public override void _GuiInput(InputEvent @event) {
		if (@event is InputEventMouseMotion motion) {
			hoverX = motion.Position.X;
			QueueRedraw();
			if ((motion.ButtonMask & MouseButtonMask.Left) != 0) {
				TurnPicked?.Invoke(TurnAt(motion.Position.X));
				AcceptEvent();
			}
		} else if (@event is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true } click) {
			TurnPicked?.Invoke(TurnAt(click.Position.X));
			AcceptEvent();
		}
	}

	public override void _Draw() {
		DrawStyleBox(EndGameStyle.Box(EndGameStyle.PanelFill, EndGameStyle.Edge), new Rect2(Vector2.Zero, Size));
		Rect2 plot = Plot;
		Font font = EndGameStyle.Regular;
		Color grid = new(1, 1, 1, 0.07f);

		for (int value = 0; value <= top; value += step) {
			float y = plot.End.Y - plot.Size.Y * value / top;
			DrawLine(new Vector2(plot.Position.X, y), new Vector2(plot.End.X, y), grid);
			DrawString(font, new Vector2(4, y + 4), value.ToString("N0"), HorizontalAlignment.Right, AxisLeft - 12, FontSize, EndGameStyle.Quiet);
		}

		// The part played so far is a little lighter.
		float now = X(Math.Clamp(shownTurn, firstTurn, lastTurn));
		DrawRect(new Rect2(plot.Position, new Vector2(now - plot.Position.X, plot.Size.Y)), new Color(1, 1, 1, 0.045f));

		// As many dates as there's room for, evenly spaced.
		int dates = Math.Max(2, (int)(plot.Size.X / 150));
		for (int i = 0; i <= dates; ++i) {
			int turn = firstTurn + (int)Math.Round((double)(lastTurn - firstTurn) * i / dates);
			DrawDate(turn, plot, EndGameStyle.Quiet);
		}

		foreach (Line line in lines) {
			Vector2[] all = line.Points.Select(p => new Vector2(X(p.turn), plot.End.Y - plot.Size.Y * p.value / top)).ToArray();
			int played = line.Points.Count(p => p.turn <= shownTurn);
			if (all.Length > 1) {
				DrawPolyline(all, line.Color with { A = 0.22f }, 1.2f, true);
			}
			if (played > 1) {
				DrawPolyline(all[..played], line.Color, 2.2f, true);
			}
			if (played > 0) {
				DrawCircle(all[played - 1], 3.2f, line.Color);
			}
		}

		DrawLine(new Vector2(now, plot.Position.Y - 4), new Vector2(now, plot.End.Y), EndGameStyle.Gold, 2);
		DrawCircle(new Vector2(now, plot.Position.Y - 2), 5, EndGameStyle.Gold);

		if (hoverX is float x && x >= plot.Position.X - 4 && x <= plot.End.X + 4) {
			int turn = TurnAt(x);
			DrawLine(new Vector2(X(turn), plot.Position.Y), new Vector2(X(turn), plot.End.Y), new Color(1, 1, 1, 0.35f));
			string text = $"{DateOf(turn)}, turn {turn}";
			float width = font.GetStringSize(text, HorizontalAlignment.Left, -1, FontSize).X + 12;
			Rect2 box = new(Mathf.Clamp(X(turn) - width / 2, 2, Math.Max(2, Size.X - width - 2)), Size.Y - AxisBottom + 1, width, AxisBottom - 3);
			DrawRect(box, EndGameStyle.Page);
			DrawString(font, box.Position + new Vector2(6, 14), text, HorizontalAlignment.Left, -1, FontSize, EndGameStyle.Text);
		}
	}

	private void DrawDate(int turn, Rect2 plot, Color color) {
		Font font = EndGameStyle.Regular;
		string text = DateOf(turn);
		float width = font.GetStringSize(text, HorizontalAlignment.Left, -1, FontSize).X;
		float left = Mathf.Clamp(X(turn) - width / 2, 2, Math.Max(2, Size.X - width - 6));
		DrawLine(new Vector2(X(turn), plot.End.Y), new Vector2(X(turn), plot.End.Y + 3), color);
		DrawString(font, new Vector2(left, Size.Y - 7), text, HorizontalAlignment.Left, -1, FontSize, color);
	}
}
