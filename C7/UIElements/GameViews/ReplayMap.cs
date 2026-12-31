using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using C7GameData;
using Godot;
using Serilog;
using Rgb = C7GameData.ReplayMapRenderer.Rgb;

// The replay's map: the world as ReplayMapRenderer draws it, at the screen's
// own resolution, with the cities on it and a ring spreading from each event
// as it's played. The world is drawn off the main thread, so playing fast
// stays smooth: a turn that comes while one is being drawn waits for it, and
// only the newest is drawn next.
public partial class ReplayMap : Control {
	private static readonly ILogger log = LogManager.ForContext<ReplayMap>();

	public record City(int X, int Y, string Name, Color Color);

	private record Ring(int X, int Y, Color Color) {
		public double Age;
	}

	// More pixels than this across add nothing to be seen.
	private const int MaxWidth = 2560;
	private const double RingSeconds = 0.9;

	// What's under the mouse, for the tooltip, by tile.
	public Func<int, int, string> Describe;

	private ReplayMapRenderer renderer;
	private IReadOnlyList<Rgb> civColors = [];
	private int[] owners;
	private List<City> cities = new();
	private readonly List<Ring> rings = new();
	private float tileWidth = 1;

	private TextureRect picture;
	private Control marks;
	private ImageTexture texture;
	private Task<(int width, int height, byte[] pixels)> drawing;
	private bool stale;

	public ReplayMap() {
		MouseFilter = MouseFilterEnum.Pass;
		ClipContents = true;
	}

	public override void _Ready() {
		picture = new TextureRect {
			ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
			StretchMode = TextureRect.StretchModeEnum.Scale,
			TextureFilter = TextureFilterEnum.Linear,
			MouseFilter = MouseFilterEnum.Ignore,
		};
		picture.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
		AddChild(picture);
		marks = new Control { MouseFilter = MouseFilterEnum.Ignore };
		marks.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
		marks.Draw += DrawMarks;
		AddChild(marks);
		Resized += () => {
			stale = true;
			marks.QueueRedraw();
		};
	}

	public void SetWorld(ReplayMapRenderer renderer, int tilesWide, IReadOnlyList<Rgb> civColors) {
		this.renderer = renderer;
		this.civColors = civColors;
		tilesAcross = Math.Max(1, tilesWide);
		owners = null;
		cities = new();
		rings.Clear();
		// The last game's world isn't shown while this one is drawn.
		texture = null;
		if (picture != null) {
			picture.Texture = null;
		}
	}

	private int tilesAcross = 1;

	// The world at a turn; owners isn't changed afterwards.
	public void ShowTurn(int[] owners, List<City> cities) {
		this.owners = owners;
		this.cities = cities;
		stale = true;
		marks?.QueueRedraw();
	}

	public void AddRing(int x, int y, Color color) => rings.Add(new Ring(x, y, color));

	public void ClearRings() {
		rings.Clear();
		marks?.QueueRedraw();
	}

	// Where a tile's middle is on this control.
	public Vector2 PointOf(int x, int y) {
		if (renderer == null) {
			return Size / 2;
		}
		(float across, float down) = renderer.PlaceOf(x, y);
		return new Vector2(across, down) * Size;
	}

	public override void _Process(double delta) {
		if (!IsVisibleInTree()) {
			return;
		}
		if (rings.Count > 0) {
			foreach (Ring ring in rings) {
				ring.Age += delta;
			}
			rings.RemoveAll(r => r.Age >= RingSeconds);
			marks.QueueRedraw();
		}
		if (drawing is { IsCompleted: true }) {
			TakeDrawing();
		}
		if (stale && drawing == null && renderer != null && owners != null && Size.X >= 1 && Size.Y >= 1) {
			stale = false;
			float scale = Math.Max(1f, GetWindow()?.ContentScaleFactor ?? 1f);
			int width = Math.Clamp((int)(Size.X * scale), 1, MaxWidth);
			int height = Math.Max(1, (int)(width * Size.Y / Size.X));
			(ReplayMapRenderer r, int[] o, IReadOnlyList<Rgb> c) = (renderer, owners, civColors);
			drawnBy = r;
			drawing = Task.Run(() => (width, height, r.Draw(width, height, o, c)));
		}
	}

	private ReplayMapRenderer drawnBy;

	private void TakeDrawing() {
		Task<(int width, int height, byte[] pixels)> done = drawing;
		drawing = null;
		if (done.IsFaulted) {
			log.Error(done.Exception, "Couldn't draw the replay's map");
			return;
		}
		if (drawnBy != renderer) {
			return;
		}
		(int width, int height, byte[] pixels) = done.Result;
		Image image = Image.CreateFromData(width, height, false, Image.Format.Rgba8, pixels);
		if (texture != null && texture.GetWidth() == width && texture.GetHeight() == height) {
			texture.Update(image);
		} else {
			texture = ImageTexture.CreateFromImage(image);
			picture.Texture = texture;
		}
	}

	private void DrawMarks() {
		tileWidth = 2 * Size.X / tilesAcross;
		float radius = Mathf.Clamp(tileWidth * 0.13f, 2f, 5.5f);
		foreach (City city in cities) {
			Vector2 at = PointOf(city.X, city.Y);
			marks.DrawCircle(at, radius + 1.4f, new Color(0.05f, 0.05f, 0.07f, 0.9f), true, -1, true);
			marks.DrawCircle(at, radius, Colors.White, true, -1, true);
			if (radius > 3) {
				marks.DrawCircle(at, radius - 1.6f, city.Color, true, -1, true);
			}
		}
		foreach (Ring ring in rings) {
			float share = (float)(ring.Age / RingSeconds);
			float size = radius + Mathf.Max(14, tileWidth * 1.2f) * Mathf.Sqrt(share);
			marks.DrawArc(PointOf(ring.X, ring.Y), size, 0, Mathf.Tau, 40, ring.Color with { A = 1 - share }, 2.5f, true);
		}
	}

	public override string _GetTooltip(Vector2 atPosition) {
		if (renderer == null || Describe == null || Size.X < 1 || Size.Y < 1) {
			return "";
		}
		(int x, int y) = renderer.TileAt(atPosition.X / Size.X, atPosition.Y / Size.Y);
		return Describe(x, y) ?? "";
	}
}
