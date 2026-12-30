using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using C7.Textures;
using C7Engine;
using C7GameData;
using Godot;
using Serilog;

public partial class UnitLayer : LooseLayer {
	private static readonly ILogger log = LogManager.ForContext<UnitLayer>();

	private ImageTexture unitMovementIndicators;

	// The unit animations, effect animations, and cursor are all drawn as children attached to the looseView but aren't created and attached in
	// any particular order so we must use the ZIndex property to ensure they're properly layered. Z indices are shared by all the map's views,
	// so the cursor can't go below zero without going under the terrain. Instead it stays at the view's own level and is drawn behind the view
	// (ShowBehindParent), which puts it under the units. The hit point bars, movement LEDs and stack lines go on their own canvas item above the
	// units, as in Civ3, so wide art like ships and armies doesn't cover them.
	public const int effectAnimZIndex = 3;
	public const int indicatorZIndex = 2;
	public const int unitAnimZIndex = 1;
	public const int cursorZIndex = 0;

	// The canvas item the unit indicators are drawn to, a child of the view's own. See indicatorZIndex.
	private Rid indicatorItem;
	private LooseView indicatorView;

	private void BeginIndicators(LooseView looseView) {
		if (indicatorView != looseView) {
			indicatorView = looseView;
			indicatorItem = RenderingServer.CanvasItemCreate();
			RenderingServer.CanvasItemSetParent(indicatorItem, looseView.GetCanvasItem());
			RenderingServer.CanvasItemSetZIndex(indicatorItem, indicatorZIndex);
			Rid item = indicatorItem;
			looseView.TreeExiting += () => RenderingServer.FreeRid(item);
		}
		RenderingServer.CanvasItemClear(indicatorItem);
	}

	private void DrawIndicatorRect(Rect2 rect, Color color) {
		RenderingServer.CanvasItemAddRect(indicatorItem, rect, color);
	}

	// An outline like CanvasItem.DrawRect(filled: false), centered on the rect's edges.
	private void DrawIndicatorOutline(Rect2 rect, Color color, float width) {
		Rect2 outer = rect.Grow(width / 2);
		DrawIndicatorRect(new Rect2(outer.Position, new Vector2(outer.Size.X, width)), color);
		DrawIndicatorRect(new Rect2(outer.Position + new Vector2(0, outer.Size.Y - width), new Vector2(outer.Size.X, width)), color);
		DrawIndicatorRect(new Rect2(outer.Position, new Vector2(width, outer.Size.Y)), color);
		DrawIndicatorRect(new Rect2(outer.Position + new Vector2(outer.Size.X - width, 0), new Vector2(width, outer.Size.Y)), color);
	}

	private void DrawIndicatorLine(Vector2 from, Vector2 to, Color color, float width = -1) {
		RenderingServer.CanvasItemAddLine(indicatorItem, from, to, color, width);
	}

	public UnitLayer() {
		unitMovementIndicators = TextureLoader.Load("ui.unit_control.movement_indicators");
	}

	// The buttons of the worker jobs by texture key, null where a ruleset has
	// no texture for one.
	private readonly Dictionary<string, ImageTexture> jobBadges = new();

	private ImageTexture GetJobBadge(Terraform job) {
		if (job.ButtonTexture == null) {
			return null;
		}
		if (!jobBadges.TryGetValue(job.ButtonTexture, out ImageTexture badge)) {
			try {
				badge = TextureLoader.Load(job.ButtonTexture + ".normal");
			} catch (Exception e) {
				log.Warning(e, "No badge texture for {Job}", job.Name);
				badge = null;
			}
			jobBadges[job.ButtonTexture] = badge;
		}
		return badge;
	}

	// Marks a worker with its job's button when its art has no animation of
	// the job, like for airfields, or no art for it at all. The badge keeps
	// its size on screen like the other indicators; see cameraZoom in
	// drawObject.
	private void drawWorkerJobBadge(AnimationManager manager, AnimationManager.UnitArt art, MapUnit unit, Vector2 unitCenter, float cameraZoom) {
		Terraform job = unit.WorkerJob;
		if (job == null) {
			return;
		}
		if (job.Animation is MapUnit.AnimatedAction action && manager.HasUnitAction(art.artName, action)) {
			return;
		}
		ImageTexture badge = GetJobBadge(job);
		if (badge == null) {
			return;
		}
		const float size = 16;
		Rect2 rect = new Rect2(unitCenter + new Vector2(6, -24) / cameraZoom, new Vector2(size, size) / cameraZoom);
		RenderingServer.CanvasItemAddTextureRect(indicatorItem, rect, badge.GetRid());
	}

	public static Color GetHpColor(float remaining, float total) {
		if (remaining >= 0.67f) {
			return Color.Color8(0, 255, 0);
		} else if (remaining >= 0.34f && total > 2) {
			return Color.Color8(255, 255, 0);
		} else {
			return Color.Color8(255, 0, 0);
		}
	}

	// AnimationInstance represents an animation appearing on the screen. It's specific to a unit, action, and direction. AnimationInstances have
	// two sprites: the base sprite and the tint sprite, which is colored with the civ color by its SelfModulate, as UnitTint.gdshader colors
	// it elsewhere. Without a material of their own, all the sprites can be batched. AnimationInstances live as long as the UnitLayer and are
	// kept for the tile they last drew (see GetInstance), so a tile keeps its sprites from one draw to the next; the ones left unused at the
	// end of a draw are hidden and reused. To spare calls into the engine, an instance remembers what it's showing and only updates its
	// sprites when that changes.

	// should hold animation players instead of animations
	public partial class AnimationInstance {

		public AnimatedSprite2D sprite;
		public AnimatedSprite2D spriteTint;

		// The draw this instance was last used in; see GetInstance.
		public int drawnIn = -1;

		// What the tint sprite is colored with when it doesn't draw a unit, UnitTint.gdshader's default tint.
		private static readonly Color untinted = new(0, 0, 0);

		private StringName currentAnimation = null;
		private int currentFrame = -1;
		private int currentCivColor = -2;
		private int currentZIndex = unitAnimZIndex;
		private Vector2 currentPosition;
		private bool visible = true;

		// Instances are reused for units and effects, so whatever is drawn sets its own layer.
		public void SetZIndex(int zIndex) {
			if (zIndex == currentZIndex)
				return;
			currentZIndex = zIndex;
			this.sprite.ZIndex = zIndex;
			this.spriteTint.ZIndex = zIndex;
		}

		public void SetPosition(Vector2 position) {
			if (position == currentPosition)
				return;
			currentPosition = position;
			this.sprite.Position = position;
			this.spriteTint.Position = position;
		}

		public int GetNextFrameByProgress(string animation, float progress) {
			// AnimatedSprite2D has a settable FrameProgress field, which I expected to
			// update the current frame of the animation upon setting, but it did not
			// when I tried it, so instead, calculate what the next frame should be
			// based on the progress.
			int frameCount = this.sprite.SpriteFrames.GetFrameCount(animation);
			int nextFrame = (int)((float)frameCount * progress);
			return nextFrame >= frameCount ? frameCount - 1 : (nextFrame < 0 ? 0 : nextFrame);
		}

		public void SetFrame(int frame) {
			currentFrame = frame;
			this.sprite.Frame = frame;
			this.spriteTint.Frame = frame;
		}

		public void SetAnimation(string name) {
			// Not tracked, so the next SetAnimationFrame updates the sprites.
			currentAnimation = null;
			this.sprite.Animation = name;
			this.spriteTint.Animation = name;
		}

		// Shows a frame of an animation, only updating the sprites if needed.
		public void SetAnimationFrame(StringName animation, int frame) {
			if (!ReferenceEquals(animation, currentAnimation)) {
				currentAnimation = animation;
				this.sprite.Animation = animation;
				this.spriteTint.Animation = animation;
				// Changing the animation resets the frame, so always set it.
				SetFrame(frame);
			} else if (frame != currentFrame) {
				SetFrame(frame);
			}
		}

		// Tints the tint sprite with a civ color.
		public void SetCivColor(int civColorIndex) {
			if (civColorIndex == currentCivColor)
				return;
			currentCivColor = civColorIndex;
			Color civColor = TextureLoader.LoadColor(civColorIndex);
			this.spriteTint.SelfModulate = new Color(civColor.R, civColor.G, civColor.B);
		}

		// Gives the tint sprite the shader's default tint, for what doesn't belong to a civ, like effects.
		public void SetUntinted() {
			if (currentCivColor == -1)
				return;
			currentCivColor = -1;
			this.spriteTint.SelfModulate = untinted;
		}

		public void Show() {
			if (visible)
				return;
			visible = true;
			this.sprite.Show();
			this.spriteTint.Show();
		}

		public void Hide() {
			if (!visible)
				return;
			visible = false;
			this.sprite.Hide();
			this.spriteTint.Hide();
		}

		public Vector2 FrameSize(string animation) {
			return this.sprite.SpriteFrames.GetFrameTexture(animation, 0).GetSize();
		}

		public AnimationInstance(LooseView looseView) {
			AnimationManager manager = looseView.mapView.game.animationController.civ3AnimData;

			this.sprite = new AnimatedSprite2D();
			this.sprite.ZIndex = unitAnimZIndex;
			this.sprite.SpriteFrames = manager.spriteFrames;
			this.sprite.TextureFilter = ModernGraphics.UnitSpriteFilter;

			this.spriteTint = new AnimatedSprite2D();
			this.spriteTint.ZIndex = unitAnimZIndex;
			this.spriteTint.SpriteFrames = manager.tintFrames;
			this.spriteTint.TextureFilter = ModernGraphics.UnitSpriteFilter;

			SetUntinted();

			looseView.AddChild(sprite);
			looseView.AddChild(spriteTint);
		}
	}

	// The instances drawing each tile's unit and effect, kept from one draw to the next so that a tile whose unit hasn't changed doesn't need
	// its sprites updated, even when the tiles drawn before it have changed. Instances no tile uses wait in freeInsts.
	private readonly Dictionary<Tile, AnimationInstance> unitInsts = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<Tile, AnimationInstance> effectInsts = new(ReferenceEqualityComparer.Instance);
	private readonly Stack<AnimationInstance> freeInsts = new();
	// Instances for a tile drawn twice in one draw, as a map that wraps can be when zoomed far out.
	private readonly List<AnimationInstance> extraInsts = new();
	private readonly List<Tile> unusedTiles = new();
	private int drawNumber = 0;

	// Returns the instance to draw a tile's unit or effect with in this draw: the one it had last time if it had one.
	private AnimationInstance GetInstance(LooseView looseView, Dictionary<Tile, AnimationInstance> insts, Tile tile) {
		if (!insts.TryGetValue(tile, out AnimationInstance inst)) {
			inst = TakeFreeInstance(looseView);
			insts[tile] = inst;
		} else if (inst.drawnIn == drawNumber) {
			inst = TakeFreeInstance(looseView);
			extraInsts.Add(inst);
		}
		inst.drawnIn = drawNumber;
		return inst;
	}

	private AnimationInstance TakeFreeInstance(LooseView looseView) {
		return freeInsts.Count > 0 ? freeInsts.Pop() : new AnimationInstance(looseView);
	}

	// Hides the instances that weren't used in this draw and frees them for other tiles.
	private void FreeUnusedInstances(Dictionary<Tile, AnimationInstance> insts) {
		unusedTiles.Clear();
		foreach ((Tile tile, AnimationInstance inst) in insts) {
			if (inst.drawnIn != drawNumber) {
				unusedTiles.Add(tile);
			}
		}
		foreach (Tile tile in unusedTiles) {
			insts.Remove(tile, out AnimationInstance inst);
			inst.Hide();
			freeInsts.Push(inst);
		}
		unusedTiles.Clear();
	}

	// A drawn unit whose art is playing a looping animation, like a worker at work, which UpdateLoopingAnimations keeps going between draws.
	private readonly record struct LoopingUnit(AnimationInstance inst, MapUnit unit, AnimationManager.UnitArt art, Vector2 tileCenter);

	private readonly List<LoopingUnit> loopingUnits = new();

	// Moves the looping animations of the units drawn last on to their current frames, so that the units don't need to be drawn again just
	// for that. Returns false if one of them has stopped looping, so the units need drawing again.
	public bool UpdateLoopingAnimations(LooseView looseView) {
		if (loopingUnits.Count == 0) {
			return true;
		}
		AnimationController animationController = looseView.mapView.game.animationController;
		AnimationTracker animTracker = animationController.animTracker;
		AnimationManager manager = animationController.civ3AnimData;
		foreach (LoopingUnit looping in loopingUnits) {
			MapUnit.Appearance appearance = animTracker.getUnitAppearance(looping.unit);
			if (appearance.ending != AnimationEnding.Repeat) {
				return false;
			}
			AnimationManager.AnimationInfo animation = manager.GetUnitAnimation(looping.art, appearance.action, appearance.direction);
			looping.inst.SetPosition(GetFramePosition(appearance, animation, looping.tileCenter));
			looping.inst.SetAnimationFrame(animation.animationName, animation.FrameAtProgress(appearance.progress));
		}
		return true;
	}

	private AnimationInstance drawUnitAnimFrame(LooseView looseView, Tile tile, MapUnit unit, AnimationManager.AnimationInfo animation,
			MapUnit.Appearance appearance, Vector2 tileCenter) {
		AnimationInstance inst = GetInstance(looseView, unitInsts, tile);
		inst.SetZIndex(unitAnimZIndex);
		inst.SetPosition(GetFramePosition(appearance, animation, tileCenter));
		// A hidden nationality unit, like a privateer, shows no civ's color
		// to anyone but its owner.
		if (unit.ShowsOwnerTo(looseView.mapView.game.controller)) {
			inst.SetCivColor(unit.owner.GetPlayerColor());
		} else {
			inst.SetUntinted();
		}
		inst.SetAnimationFrame(animation.animationName, animation.FrameAtProgress(appearance.progress));
		inst.Show();
		return inst;
	}

	// Returns the art to draw a tile's displayed unit with, worked out again only when it may have changed: when the unit's owner enters a new
	// era (the unit, its type and owner are part of the displayed unit's stamp), or every time for units whose art can change otherwise.
	private AnimationManager.UnitArt GetDisplayedUnitArt(AnimationManager manager, DisplayedUnit displayed) {
		MapUnit unit = displayed.unit;
		string era = unit.owner?.eraCivilopediaName;
		if (displayed.art == null || displayed.artMayChange || era != displayed.artEra) {
			displayed.art = manager.GetUnitArt(AnimationManager.ArtNameFor(unit));
			displayed.artEra = era;
			displayed.artMayChange = AnimationManager.ArtMayChange(unit);
		}
		return displayed.art;
	}

	private Vector2 GetFramePosition(MapUnit.Appearance appearance, AnimationManager.AnimationInfo animation, Vector2 tileCenter) {
		// 1. Place unit in the center of the tile.
		//	  This places the *center* of the sprite frame at the center point of the tile.
		//
		// 2. Apply animation offset.
		//    This applies the offset of the animation when a unit moves from one tile to another, it "follows" the movement
		//    it's pretty much a noop for the default or other animations that stay in the same tile.
		//
		// 3. Apply the offsets from the flic file to place them correctly in a 240x240 rect
		//    (which starts at the center of the tile extending to the right and bottom).
		//    The offsets we read from the flic file represent the offsets from the top left corner of the frame,
		//    so this is why here we need to add half the width and height since the transforms
		//    in our frames are applied at the center of the image
		//
		// 4. Offset the frame by half the width and height of the original size of the animation (which is usually 240x240 in pixels)
		//    to place it correctly on the tile.
		//
		// 5. Finally add (or subtract if negative in .ini) any custom offset from the ini file

		Vector2 animOffset = MapView.cellSize * new Vector2(appearance.offsetX, appearance.offsetY);
		Vector2I flicOffset = animation.flicOffset;
		Vector2 flicOffsetWithAlignedFrame = new ((animation.frameSize.X / 2) + flicOffset.X,
												  (animation.frameSize.Y / 2) + flicOffset.Y);
		Vector2I flicOriginalSize = animation.flicOriginalSize;

		return tileCenter + animOffset + flicOffsetWithAlignedFrame - (flicOriginalSize / 2);
	}

	public void drawEffectAnimFrame(LooseView looseView, Tile tile, C7Animation anim, float progress, Vector2 tileCenter) {
		AnimationInstance inst = GetInstance(looseView, effectInsts, tile);
		inst.SetZIndex(effectAnimZIndex);
		// Effects don't belong to a civ, so don't keep the tint of whatever unit the instance drew before.
		inst.SetUntinted();
		inst.SetPosition(tileCenter);

		AnimationManager.AnimationInfo animation = looseView.mapView.game.animationController.civ3AnimData.GetEffectAnimation(anim);

		inst.SetAnimationFrame(animation.animationName, animation.FrameAtProgress(progress));
		inst.Show();
	}

	private AnimatedSprite2D cursorSprite = null;

	// Where the middle of the screen is in this draw, and how far from it the cursor is, so that on a map that wraps the cursor goes to the
	// copy of the selected unit nearest the middle of the screen.
	private Vector2 drawCenter;
	private float cursorDistance;

	public void drawCursor(LooseView looseView, Vector2 position) {
		float distance = position.DistanceSquaredTo(drawCenter);
		if (distance >= cursorDistance) {
			return;
		}
		cursorDistance = distance;

		// Initialize cursor if necessary
		if (cursorSprite == null) {
			cursorSprite = new AnimatedSprite2D();
			cursorSprite.SpriteFrames = TextureLoader.LoadAnimation("animations.cursor", "cursor");
			cursorSprite.Animation = "cursor";
			// Under the unit and the hit point bar drawn over it; see cursorZIndex.
			cursorSprite.ZIndex = cursorZIndex;
			cursorSprite.ShowBehindParent = true;
			looseView.AddChild(cursorSprite);
			cursorSprite.Play("cursor");
		}

		cursorSprite.Position = position;
		cursorSprite.Show();
	}

	public override void onBeginDraw(LooseView looseView, GameData gameData) {
		// The instances that don't get used in this draw are hidden in onEndDraw.
		++drawNumber;
		loopingUnits.Clear();

		// Hide cursor if it's been initialized
		cursorSprite?.Hide();
		drawCenter = looseView.mapView.CameraCenterInMap();
		cursorDistance = float.PositiveInfinity;
		BeginIndicators(looseView);

		// The displayed units are worked out again every turn, and for every game.
		bool newTurnOrGame = gameData != displayedUnitsGame || gameData.turn != displayedUnitsTurn;
		if (newTurnOrGame || displayedUnits.Count > MaxDisplayedUnitsCached) {
			displayedUnits.Clear();
			displayedUnitsGame = gameData;
			displayedUnitsTurn = gameData.turn;
		}
	}

	// Animations that pause or repeat, like a death or a worker at work, are kept until they're replaced, so drop the ones of units that are
	// gone every turn and every few seconds. Dropping one completes it, which the engine may be waiting for, so the MapView does this every
	// frame, however rarely the units are drawn.
	public void PruneAnimations(AnimationTracker animTracker, GameData gameData) {
		long now = animTracker.getCurrentTimeMS();
		if (gameData != prunedGame || gameData.turn != prunedTurn || now - lastAnimationPruneMS >= AnimationPruneIntervalMS) {
			prunedGame = gameData;
			prunedTurn = gameData.turn;
			lastAnimationPruneMS = now;
			animTracker.forgetRemovedUnits(gameData);
		}
	}

	private GameData prunedGame = null;
	private int prunedTurn = -1;
	private long lastAnimationPruneMS = 0;
	private const long AnimationPruneIntervalMS = 2000;

	// Only the tiles with units or animations are drawn, in the order the MapView would give them, so that a big map with a few units on it
	// isn't looked over tile by tile; see TilesToDraw.
	private readonly List<MapView.VisibleTile> tilesToDraw = new();
	private readonly HashSet<Tile> tilesSeen = new(ReferenceEqualityComparer.Instance);
	private readonly List<(int x, int y)> animatedTiles = new();

	public override List<MapView.VisibleTile> TilesToDraw(LooseView looseView, GameData gameData) {
		tilesToDraw.Clear();
		tilesSeen.Clear();
		MapView mapView = looseView.mapView;
		MapView.VisibleRegion region = looseView.drawRegion;
		foreach (MapUnit unit in gameData.mapUnits) {
			AddTileToDraw(looseView, mapView, region, unit.location);
		}
		// Units being animated are on their tiles too, but in case one isn't listed (say it has just died), and for effects.
		animatedTiles.Clear();
		looseView.mapView.game.animationController.animTracker.CollectAnimatedTiles(animatedTiles);
		foreach ((int x, int y) in animatedTiles) {
			AddTileToDraw(looseView, mapView, region, gameData.map.tileAt(x, y));
		}
		tilesSeen.Clear();
		tilesToDraw.Sort(static (a, b) => a.y != b.y ? a.y.CompareTo(b.y) : a.x.CompareTo(b.x));
		return tilesToDraw;
	}

	// Adds each of the tile's wrapped positions in the region.
	private void AddTileToDraw(LooseView looseView, MapView mapView, MapView.VisibleRegion region, Tile tile) {
		if (tile == null || tile == Tile.NONE || !tilesSeen.Add(tile)) {
			return;
		}
		bool known = looseView.IsTileKnown(tile);
		int periodX = mapView.wrapHorizontally ? mapView.mapWidth : 0;
		int periodY = mapView.wrapVertically ? mapView.mapHeight : 0;
		for (int y = FirstCopy(tile.YCoordinate, region.upperLeftY, periodY); y < region.lowerRightY; y += periodY) {
			if (y >= region.upperLeftY) {
				for (int x = FirstCopy(tile.XCoordinate, region.upperLeftX, periodX); x < region.lowerRightX; x += periodX) {
					if (x >= region.upperLeftX) {
						tilesToDraw.Add(new MapView.VisibleTile {
							tile = tile,
							tileCenter = MapView.cellSize * new Vector2(x + 1, y + 1),
							x = x,
							y = y,
							known = known,
						});
					}
					if (periodX <= 0) {
						break;
					}
				}
			}
			if (periodY <= 0) {
				break;
			}
		}
	}

	// The first of the coordinate's copies, a multiple of period apart, at or after low; the coordinate itself if there's no period.
	private static int FirstCopy(int coordinate, int low, int period) {
		if (period <= 0) {
			return coordinate;
		}
		int offset = (coordinate - low) % period;
		return low + (offset < 0 ? offset + period : offset);
	}

	public override void onEndDraw(LooseView looseView, GameData gameData) {
		FreeUnusedInstances(unitInsts);
		FreeUnusedInstances(effectInsts);
		for (int n = extraInsts.Count - 1; n >= 0; n--) {
			AnimationInstance inst = extraInsts[n];
			if (inst.drawnIn != drawNumber) {
				extraInsts.RemoveAt(n);
				inst.Hide();
				freeInsts.Push(inst);
			}
		}
	}

	// The unit shown on a tile, and its hit points, which only need working out
	// again when something on the tile changes. See displayedUnitStamp for what
	// the choice depends on.
	private sealed class DisplayedUnit {
		public long stamp;
		public MapUnit unit;
		public int hitPoints, maxHitPoints;

		// The art the unit is drawn with, filled in when it's first drawn, and what it was worked out for. See GetDisplayedUnitArt.
		public AnimationManager.UnitArt art;
		public string artEra;
		public bool artMayChange;
	}

	private readonly Dictionary<Tile, DisplayedUnit> displayedUnits = new(ReferenceEqualityComparer.Instance);
	private GameData displayedUnitsGame = null;
	private int displayedUnitsTurn = -1;
	private const int MaxDisplayedUnitsCached = 8192;

	// Returns a value that changes whenever anything that selectUnitToDisplay
	// and the hit point bar depend on changes for a tile's units: which units
	// are there and in what order, their types, hit points, fortification and
	// loading, experience and owners, the selected unit and whether each unit
	// is at peace with it, and the tile's city. Defense bonuses from terrain
	// and buildings only change between turns, when the cache is cleared
	// anyway. Returns null if a unit is playing an animation the player
	// should see, since the choice then depends on the animation's progress.
	// Other animations, like a worker at work, don't change the choice.
	private long? displayedUnitStamp(AnimationTracker animTracker, Tile tile, List<MapUnit> units, MapUnit currentlySelectedUnit) {
		Player opponent = currentlySelectedUnit?.owner;
		Player lastOwner = null;
		bool lastOwnerAtPeace = false;

		long stamp = Mix(Mix(17, units.Count), RuntimeHelpers.GetHashCode(currentlySelectedUnit));
		stamp = Mix(stamp, RuntimeHelpers.GetHashCode(tile.cityAtTile));
		foreach (MapUnit u in units) {
			if (animTracker.hasAnimationDeservingAttention(u))
				return null;

			if (u.owner != lastOwner || lastOwner == null) {
				lastOwner = u.owner;
				lastOwnerAtPeace = opponent?.IsAtPeaceWith(u.owner) ?? true;
			}

			stamp = Mix(stamp, u.id?.GetHashCode() ?? 0);
			stamp = Mix(stamp, RuntimeHelpers.GetHashCode(u.unitType));
			stamp = Mix(stamp, RuntimeHelpers.GetHashCode(u.owner));
			stamp = Mix(stamp, RuntimeHelpers.GetHashCode(u.experienceLevel));
			stamp = Mix(stamp, ((long)u.hitPointsRemaining << 32) | (uint)u.maxHitPoints);
			stamp = Mix(stamp, (u.isFortified ? 1 : 0) | (lastOwnerAtPeace ? 2 : 0) | (opponent == null ? 4 : 0));
			stamp = Mix(stamp, u.loadedOnUnitId?.GetHashCode() ?? 0);
		}
		return stamp;
	}

	private static long Mix(long hash, long value) {
		unchecked {
			hash ^= value * -7046029254386353131L; // 0x9E3779B97F4A7C15
			hash = (hash ^ (hash >> 29)) * -4658895280553007687L; // 0xBF58476D1CE4E5B9
			return hash ^ (hash >> 32);
		}
	}

	// Returns the unit to draw on a tile with units, and its hit points.
	private DisplayedUnit getDisplayedUnit(LooseView looseView, Tile tile, List<MapUnit> units) {
		Game game = looseView.mapView.game;
		MapUnit currentlySelectedUnit = game.CurrentlySelectedUnit;
		long? stamp = displayedUnitStamp(game.animationController.animTracker, tile, units, currentlySelectedUnit);

		if (stamp is long s && displayedUnits.TryGetValue(tile, out DisplayedUnit cached) && cached.stamp == s) {
			return cached;
		}

		MapUnit unit = computeUnitToDisplay(looseView, tile, units);
		DisplayedUnit displayed = new DisplayedUnit {
			unit = unit,
			// An army shows the combined hit points of its members.
			hitPoints = unit.CompositeHitPoints(),
			maxHitPoints = unit.CompositeMaxHitPoints(),
		};
		if (stamp is long newStamp) {
			displayed.stamp = newStamp;
			displayedUnits[tile] = displayed;
		}
		return displayed;
	}

	// The unit drawn on the tile, or null if none is.
	public MapUnit DrawnUnitOn(LooseView looseView, GameData gameData, Tile tile) {
		List<MapUnit> units = ShownUnits(gameData, looseView.mapView.game.controller, tile);
		return units.Count == 0 ? null : getDisplayedUnit(looseView, tile, units).unit;
	}

	// Returns which unit should be drawn from among a list of units. The list is assumed to be non-empty.
	public MapUnit selectUnitToDisplay(LooseView looseView, Tile tile, List<MapUnit> units) {
		if (units == tile.unitsOnTile) {
			return getDisplayedUnit(looseView, tile, tile.unitsOnTile).unit;
		}
		return computeUnitToDisplay(looseView, tile, units);
	}

	private MapUnit computeUnitToDisplay(LooseView looseView, Tile tile, List<MapUnit> units) {
		// From the list, pick out which units are (1) the strongest defender vs the currently selected unit, (2) the currently selected unit
		// itself if it's in the list, and (3) any unit that is playing an animation that the player would want to see.
		// If every regular defender is in some transport, the best defender _is_ a transport

		MapUnit bestDefender = null;
		foreach (var u in units) {
			if (u.loadedOnUnitId == null) {
				bestDefender = u;
				break;
			}
		}
		bestDefender ??= units[0];
		MapUnit selected = null, transporter = null, doingInterestingAnimation = null;
		var currentlySelectedUnit = looseView.mapView.game.CurrentlySelectedUnit;
		AnimationTracker animTracker = looseView.mapView.game.animationController.animTracker;

		foreach (var u in units) {
			if (u.loadedOnUnitId != null && u != currentlySelectedUnit) continue;

			if (u == currentlySelectedUnit) {
				selected = u;
				break;
			}

			if (animTracker.hasCurrentAction(u) && animTracker.getUnitAppearance(u).DeservesPlayerAttention()) {
				doingInterestingAnimation = u;
				break;
			}

			if (u.HasPriorityAsDefender(bestDefender, currentlySelectedUnit))
				bestDefender = u;
		}

		// On water, show the transport of the best defender (hopefully stable)
		if (tile.IsWater()) {
			foreach (var u in units) {
				if (u.CanTransport() && bestDefender.IsLoadedIn(u))
					transporter = u;
			}
		}

		// Prefer showing the selected unit, then animation, then transport, otherwise show the top defender
		return selected ?? doingInterestingAnimation ?? transporter ?? bestDefender;
	}

	public override void drawObject(LooseView looseView, GameData gameData, Tile tile, Vector2 tileCenter) {
		if (!UnitsVisible(gameData, looseView.mapView.game.controller, tile)) {
			return;
		}

		if (looseView.IsTileCoveredByTileInfo(tile)) {
			return;
		}

		// First draw animated effects. These will always appear over top of units regardless of draw order due to z-index.
		AnimationTracker animTracker = looseView.mapView.game.animationController.animTracker;
		if (animTracker.hasTileEffects) {
			C7Animation tileEffect = animTracker.getTileEffect(tile);
			if (tileEffect != null) {
				(_, float progress, _) = animTracker.getCurrentActionAndProgress(tile);
				drawEffectAnimFrame(looseView, tile, tileEffect, progress, tileCenter);
			}
		}

		// Invisible units the player doesn't detect aren't drawn.
		List<MapUnit> units = ShownUnits(gameData, looseView.mapView.game.controller, tile);
		if (units.Count == 0) {
			return;
		}

		var white = Color.Color8(255, 255, 255);

		DisplayedUnit displayed = getDisplayedUnit(looseView, tile, units);
		MapUnit unit = displayed.unit;
		MapUnit.Appearance appearance = animTracker.getUnitAppearance(unit);
		Vector2 animOffset = new Vector2(appearance.offsetX, appearance.offsetY) * MapView.cellSize;

		// If the unit we're about to draw is currently selected, draw the cursor first underneath it
		if ((unit != MapUnit.NONE) && (unit == looseView.mapView.game.CurrentlySelectedUnit)) {
			drawCursor(looseView, tileCenter + animOffset);
		}

		AnimationManager manager = looseView.mapView.game.animationController.civ3AnimData;
		AnimationManager.UnitArt art = GetDisplayedUnitArt(manager, displayed);
		AnimationInstance unitInst = drawUnitAnimFrame(looseView, tile, unit, manager.GetUnitAnimation(art, appearance.action, appearance.direction),
			appearance, tileCenter);
		if (appearance.ending == AnimationEnding.Repeat) {
			loopingUnits.Add(new LoopingUnit(unitInst, unit, art, tileCenter));
		}

		// The indicators go on their own canvas item, above the units; see indicatorZIndex.

		// Option A: Support all kind of zoom levels. The downside is at large zoom distances, the HP indicators dominate the screen
		// float cameraZoom = Math.Min(looseView.mapView.cameraZoom, 1.0f);

		// Option B: 2 Zoom levels regular, and double size.
		// At larger distances it stays relatively small, but at this point I don't think we need to see the HP
		float cameraZoom = IndicatorZoom(looseView.mapView.cameraZoom);

		float offsetXFromCenter = 26;
		Vector2 hpStartingLocation = tileCenter - new Vector2(offsetXFromCenter, 0) + animOffset;

		// An army shows the combined hit points of its members.
		int maxHp = displayed.maxHitPoints;
		int hp = displayed.hitPoints;
		// Past MaxSegmentedHp, like an army of veterans, the segments would
		// shrink to slivers, so the bar is drawn as one continuous fill as
		// tall as the tallest segmented bar instead.
		bool segmented = maxHp <= MaxSegmentedHp;
		float hpIndHeight = GetHpFractionHeight(maxHp) / cameraZoom;
		float hpIndWidth = 2 / cameraZoom;
		float hpBarTotal = segmented
			? (hpIndHeight * maxHp + (maxHp - 1)/cameraZoom)
			: (GetHpFractionHeight(MaxSegmentedHp) * MaxSegmentedHp + (MaxSegmentedHp - 1)) / cameraZoom;
		Vector2 movementLedCropping = new Vector2(6, 6);
		Vector2 movementLedSize = movementLedCropping / cameraZoom;
		float fortifiedLineExpand = 0.5f / cameraZoom;
		float lineWidth = 1 / cameraZoom;

		int offsetYFromCenter = 8;
		Rect2 hpIndBackgroundRect = new Rect2(hpStartingLocation - new Vector2(0, offsetXFromCenter), Vector2.One);
		if (unit.IsCombatUnit()) {
			hpIndBackgroundRect = new Rect2((hpStartingLocation - new Vector2(0, hpBarTotal) - new Vector2(0, offsetYFromCenter)), new Vector2(hpIndWidth, hpBarTotal));
			float hpFraction = (float)hp / maxHp;
			DrawIndicatorRect(hpIndBackgroundRect, Color.Color8(0, 0, 0));
			Color hpColor = GetHpColor(hpFraction, maxHp);
			if (!segmented) {
				float fill = hpBarTotal * Math.Clamp(hpFraction, 0f, 1f);
				DrawIndicatorRect(new Rect2(hpIndBackgroundRect.Position + new Vector2(0, hpBarTotal - fill), new Vector2(hpIndWidth, fill)), hpColor);
			}
			for (int i = 0; segmented && i < hp; i++) {
				Rect2 hpContentsRect = new Rect2(hpIndBackgroundRect.Position + new Vector2(0, hpBarTotal) - new Vector2(0, hpIndHeight + (hpIndHeight+lineWidth)*i), new Vector2(hpIndWidth, hpIndHeight));
				DrawIndicatorRect(hpContentsRect, hpColor);
			}
			if (unit.isFortified) {
				Rect2 fortifiedRect = hpIndBackgroundRect.Grow(fortifiedLineExpand);
				DrawIndicatorOutline(fortifiedRect, white, lineWidth);
			}
		}

		// TODO: Maybe add this is as a player configuration for a "harder" mode,
		// where players can't see how many enemy units there are even in tiles that don't have a city.
		// RightClickMenu functionality would need to be made configurable if this gets implemented in the future.
		if (unit.location.HasCity() && unit.owner != looseView.mapView.game.controller)
			return;

		drawWorkerJobBadge(manager, art, unit, tileCenter + animOffset, cameraZoom);

		// Draw movement indicator for our units
		if (looseView.mapView.game.controller == unit.owner) {
			int moveIndIndex = (!unit.movementPoints.canMove) ? 4 : ((unit.movementPoints.remaining >= unit.MaxMovementPoints()) ? 0 : 2);
			Vector2 moveIndUpperLeft = new Vector2((1 + 7 * moveIndIndex), 1);
			Rect2 moveIndRect = new Rect2(moveIndUpperLeft, movementLedCropping);
			Rect2 screenRect = new Rect2(hpIndBackgroundRect.Position - (new Vector2(2, 6) / cameraZoom), movementLedSize);
			RenderingServer.CanvasItemAddTextureRectRegion(indicatorItem, screenRect, unitMovementIndicators.GetRid(), moveIndRect);
		}

		float lineMarginFromBar = 3 / cameraZoom;

		// Draw lines to show that there are more units on this tile
		if (units.Count > 1) {
			int lineCount = units.Count;
			// TODO: Make configurable to taste, with cap of 8?
			if (lineCount > 8)
				lineCount = 8;
			for (int n = 0; n < lineCount; n++) {
				Vector2 lineStart = hpStartingLocation - new Vector2(lineWidth, offsetYFromCenter - lineMarginFromBar - lineMarginFromBar*n);
				DrawIndicatorLine(lineStart, lineStart + new Vector2(4, 0) / cameraZoom, white, lineWidth);
				DrawIndicatorLine(lineStart + new Vector2(0, 1) / cameraZoom, lineStart + new Vector2(4, 1) / cameraZoom, Color.Color8(75, 75, 75));
			}
		}
	}

	// The zoom the indicators are sized for at a camera zoom.
	public static float IndicatorZoom(float cameraZoom) {
		return Math.Clamp(cameraZoom, 0.5f, 1.0f);
	}

	// The most hit points the bar is drawn with one segment each.
	private const int MaxSegmentedHp = 12;

	// Draw smaller pixels for the hp fractions as the max hp grows
	private int GetHpFractionHeight(int h) {
		if (h <= 6)
			return 4;
		if (h <= 12)
			return 2;
		return 1;
	}

	// The units on the tile the player sees: all of them in observer mode
	// or debug mode (which sees everything, Civ3 FUN_004eba60), otherwise
	// all but invisible units it doesn't detect, and the cargo of other
	// players' transports, which only shows as the transport itself.
	public static List<MapUnit> ShownUnits(GameData gameData, Player player, Tile t) {
		if (SeesAllUnits(gameData))
			return t.unitsOnTile;
		return t.UnitsSeenBy(player).FindAll(u => u.owner == player || !u.IsLoaded());
	}

	private static bool SeesAllUnits(GameData gameData) {
		return gameData.ShowsEverything || C7Engine.DebugMode.IsOn(gameData);
	}

	private bool UnitsVisible(GameData gameData, Player player, Tile t) {
		if (SeesAllUnits(gameData)) {
			return true;
		}

		// Only draw units on active tiles - otherwise if the tile is only known
		// but not actively seen, we can't see units.
		return player.tileKnowledge.isActiveTile(t);
	}
}
