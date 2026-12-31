using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace C7GameData {
	// Draws the world for the replay at the end of the game (see ReplayView)
	// at any size: the terrain with smooth coasts and shaded hills, and over
	// it each civ's land in its color with a line around it. Plain pixels, so
	// it can be tested, and looked at, without the game's window.
	//
	// The map is a diamond grid: tile (x, y), with x and y both even or both
	// odd, is the diamond around the point (x + 1, y + 1), reaching one unit
	// each way, and a unit across is twice as long on the screen as a unit
	// down. The picture shows the units from Left to Left + tilesWide across
	// and from 1 to tilesTall down, which leaves out the jagged edges.
	public class ReplayMapRenderer {
		public readonly record struct Rgb(byte R, byte G, byte B);

		private readonly int wide, tall;
		private readonly bool wraps;
		private readonly Rgb[] colors;
		private readonly bool[] land;
		private readonly float[] heights;

		// The terrain at the size last drawn, which stays the same from turn
		// to turn: the pixels, and how much of each is land (0 to 255).
		private int terrainWidth, terrainHeight;
		private byte[] terrain;
		private byte[] landShare;

		public ReplayMapRenderer(GameMap map) {
			wide = Math.Max(2, map.numTilesWide);
			tall = Math.Max(2, map.numTilesTall);
			wraps = map.wrapHorizontally;
			colors = new Rgb[wide * tall];
			land = new bool[wide * tall];
			heights = new float[wide * tall];
			Array.Fill(colors, Ocean);
			foreach (Tile tile in map.tiles) {
				if (!OnMap(tile.XCoordinate, tile.YCoordinate)) {
					continue;
				}
				int at = tile.YCoordinate * wide + tile.XCoordinate;
				TerrainType ground = tile.baseTerrainType ?? TerrainType.NONE;
				TerrainType cover = tile.overlayTerrainType ?? ground;
				land[at] = !ground.IsWater;
				colors[at] = ColorOf(ground, cover);
				heights[at] = cover.IsMountains || cover.IsVolcano ? 1f : cover.IsHills ? 0.5f : cover.IsForest || cover.IsJungle ? 0.12f : 0f;
			}
		}

		// The picture's shape: its width for a height of one.
		public float Aspect => 2f * wide / Math.Max(1, tall - 1);

		private float Left => wraps ? 0f : 0.5f;

		private bool OnMap(int x, int y) => x >= 0 && x < wide && y >= 0 && y < tall;

		// Where the middle of a tile is in the picture, from 0 to 1 across and
		// down.
		public (float across, float down) PlaceOf(int x, int y) =>
			((x + 1 - Left) / wide, Math.Clamp((float)y / Math.Max(1, tall - 1), 0f, 1f));

		// The tile at a place in the picture.
		public (int x, int y) TileAt(float across, float down) {
			float u = Left + across * wide, v = 1 + down * (tall - 1);
			int i = (int)MathF.Round((u + v) / 2), j = (int)MathF.Round((u - v) / 2);
			return Onto(i + j - 1, i - j - 1);
		}

		// The tile itself, or for one off the map's edge the nearest like it.
		private (int x, int y) Onto(int x, int y) {
			if (y < 0) {
				y = y % 2 == 0 ? 0 : 1;
			} else if (y >= tall) {
				y = (tall - 1 - y) % 2 == 0 ? tall - 1 : tall - 2;
			}
			if (wraps) {
				x = (x % wide + wide) % wide;
			} else if (x < 0) {
				x = x % 2 == 0 ? 0 : 1;
			} else if (x >= wide) {
				x = (wide - 1 - x) % 2 == 0 ? wide - 1 : wide - 2;
			}
			return (x, y);
		}

		private int IndexOf(int x, int y) {
			(x, y) = Onto(x, y);
			return y * wide + x;
		}

		// Draws the world as RGBA pixels, row by row. owners has the civ of
		// each tile (at y * tilesWide + x) as an index into civColors, or -1.
		public byte[] Draw(int width, int height, int[] owners, IReadOnlyList<Rgb> civColors) {
			DrawTerrain(width, height);
			byte[] pixels = new byte[terrain.Length];
			Buffer.BlockCopy(terrain, 0, pixels, 0, terrain.Length);

			// A tile's thickness between two opposite sides, in pixels, and the
			// width of the line around a civ's land.
			float across = (float)width / wide, down = (float)height / Math.Max(1, tall - 1);
			float thickness = 2 * across * down / MathF.Sqrt(across * across + down * down);
			float line = Math.Clamp(thickness * 0.16f, 1.1f, 3.5f);

			Parallel.For(0, height, py => {
				Span<int> owner = stackalloc int[4];
				Span<float> weight = stackalloc float[4];
				float v = 1 + (py + 0.5f) / down;
				for (int px = 0; px < width; ++px) {
					float u = Left + (px + 0.5f) / across;
					Corners corners = CornersOf(u, v);
					owner[0] = owners[corners.Tile0];
					owner[1] = owners[corners.Tile1];
					owner[2] = owners[corners.Tile2];
					owner[3] = owners[corners.Tile3];
					if (owner[0] < 0 && owner[1] < 0 && owner[2] < 0 && owner[3] < 0) {
						continue;
					}
					corners.WeightsInto(weight);

					// The two strongest claims on the pixel, a claim being all of
					// a civ's tiles around it together. Where they're equal is the
					// border, which so runs smoothly around the tiles' corners.
					int first = -1, second = -1;
					float firstWeight = -1, secondWeight = 0;
					for (int i = 0; i < 4; ++i) {
						bool counted = false;
						for (int j = 0; j < i; ++j) {
							counted |= owner[j] == owner[i];
						}
						if (counted) {
							continue;
						}
						float sum = 0;
						for (int j = i; j < 4; ++j) {
							sum += owner[j] == owner[i] ? weight[j] : 0;
						}
						if (sum > firstWeight) {
							(second, secondWeight) = (first, Math.Max(0, firstWeight));
							(first, firstWeight) = (owner[i], sum);
						} else if (sum > secondWeight) {
							(second, secondWeight) = (owner[i], sum);
						}
					}
					float fromBorder = (firstWeight - secondWeight) * thickness / 3;

					int at = (py * width + px) * 4;
					if (first < 0) {
						// Just outside a civ's land: the soft edge of its line.
						if (second >= 0) {
							Blend(pixels, at, civColors[second], Math.Clamp(0.5f - fromBorder, 0f, 1f));
						}
						continue;
					}
					float share = landShare[py * width + px] / 255f;
					Blend(pixels, at, civColors[first], 0.26f + 0.32f * share);
					float onLine = Math.Clamp(line + 0.5f - fromBorder, 0f, 1f);
					if (onLine > 0) {
						Blend(pixels, at, Strong(civColors[first]), onLine * 0.95f);
					}
					// A dark hair between two civs, whose colors may be alike.
					if (second >= 0) {
						Blend(pixels, at, new Rgb(12, 12, 16), Math.Clamp(1f - fromBorder, 0f, 1f) * 0.8f);
					}
				}
			});
			return pixels;
		}

		// The four tiles whose middles are around a point, and how near it is
		// to each, eased so that nothing drawn from them has a crease.
		private readonly record struct Corners(int Tile0, int Tile1, int Tile2, int Tile3, float S, float T) {
			public void WeightsInto(Span<float> weights) {
				weights[0] = (1 - S) * (1 - T);
				weights[1] = S * (1 - T);
				weights[2] = (1 - S) * T;
				weights[3] = S * T;
			}

			public float Mix(float[] values) =>
				(values[Tile0] * (1 - S) + values[Tile1] * S) * (1 - T) + (values[Tile2] * (1 - S) + values[Tile3] * S) * T;
		}

		private Corners CornersOf(float u, float v) {
			float a = (u + v) / 2, b = (u - v) / 2;
			int i = (int)MathF.Floor(a), j = (int)MathF.Floor(b);
			return new Corners(
				IndexOf(i + j - 1, i - j - 1), IndexOf(i + j, i - j),
				IndexOf(i + j, i - j - 2), IndexOf(i + j + 1, i - j - 1),
				Ease(a - i), Ease(b - j));
		}

		private static float Ease(float t) => t * t * (3 - 2 * t);

		private void DrawTerrain(int width, int height) {
			if (terrain != null && terrainWidth == width && terrainHeight == height) {
				return;
			}
			byte[] pixels = new byte[width * height * 4];
			byte[] shares = new byte[width * height];
			float across = (float)width / wide, down = (float)height / Math.Max(1, tall - 1);
			// How much the share of land changes over a pixel at a coast.
			float softness = Math.Clamp(1f / across, 0.02f, 0.5f);

			Parallel.For(0, height, py => {
				Span<float> weight = stackalloc float[4];
				Span<int> tile = stackalloc int[4];
				float v = 1 + (py + 0.5f) / down;
				for (int px = 0; px < width; ++px) {
					float u = Left + (px + 0.5f) / across;
					// The point is nudged a little, so that coasts wander
					// rather than follow the grid.
					float nu = u + 0.5f * (Noise(u * 1.0f, v * 0.9f, wide) - 0.5f) + 0.22f * (Noise(u * 3f, v * 2.7f, wide * 3) - 0.5f);
					float nv = v + 0.5f * (Noise(u * 1.0f, v * 0.9f + 77, wide) - 0.5f) + 0.22f * (Noise(u * 3f, v * 2.7f + 77, wide * 3) - 0.5f);
					Corners corners = CornersOf(nu, nv);
					corners.WeightsInto(weight);
					(tile[0], tile[1], tile[2], tile[3]) = (corners.Tile0, corners.Tile1, corners.Tile2, corners.Tile3);

					float landR = 0, landG = 0, landB = 0, seaR = 0, seaG = 0, seaB = 0, onLand = 0;
					for (int i = 0; i < 4; ++i) {
						Rgb c = colors[tile[i]];
						float w = weight[i];
						if (land[tile[i]]) {
							onLand += w;
							landR += w * c.R;
							landG += w * c.G;
							landB += w * c.B;
						} else {
							seaR += w * c.R;
							seaG += w * c.G;
							seaB += w * c.B;
						}
					}
					float share = Math.Clamp((onLand - 0.5f) / softness + 0.5f, 0f, 1f);

					// The hills, lit from the upper left.
					float rise = corners.Mix(heights) - CornersOf(nu + 0.3f, nv + 0.3f).Mix(heights);
					float grain = Noise(u * 4f, v * 4f, wide * 4) - 0.5f;
					float light = Math.Clamp(1f - 0.9f * rise + 0.10f * grain, 0.55f, 1.4f);
					// The water, lighter towards a coast, and a dark shoreline.
					float shallows = 1f + 0.35f * Math.Clamp(onLand * 2, 0f, 1f) + 0.03f * grain;
					float shore = 1f - 0.35f * Math.Clamp(1f - (onLand - 0.5f) / (2.2f * softness), 0f, 1f);

					float landScale = onLand > 0 ? light * shore / onLand : 0;
					float seaScale = onLand < 1 ? shallows / (1 - onLand) : 0;
					int at = (py * width + px) * 4;
					pixels[at] = ToByte(landR * landScale * share + seaR * seaScale * (1 - share));
					pixels[at + 1] = ToByte(landG * landScale * share + seaG * seaScale * (1 - share));
					pixels[at + 2] = ToByte(landB * landScale * share + seaB * seaScale * (1 - share));
					pixels[at + 3] = 255;
					shares[py * width + px] = ToByte(share * 255);
				}
			});
			(terrain, landShare, terrainWidth, terrainHeight) = (pixels, shares, width, height);
		}

		// Smooth noise from 0 to 1, the same again every period across, so
		// the world's two ends meet.
		private static float Noise(float x, float y, int period) {
			int ix = (int)MathF.Floor(x), iy = (int)MathF.Floor(y);
			float fx = Ease(x - ix), fy = Ease(y - iy);
			float top = Dot(ix, iy, period) * (1 - fx) + Dot(ix + 1, iy, period) * fx;
			float bottom = Dot(ix, iy + 1, period) * (1 - fx) + Dot(ix + 1, iy + 1, period) * fx;
			return top * (1 - fy) + bottom * fy;
		}

		private static float Dot(int x, int y, int period) {
			x = (x % period + period) % period;
			uint h = unchecked((uint)x * 374761393u + (uint)y * 668265263u);
			h = unchecked((h ^ (h >> 13)) * 1274126177u);
			return ((h ^ (h >> 16)) & 0xffff) / 65535f;
		}

		private static byte ToByte(float value) => (byte)Math.Clamp(value + 0.5f, 0f, 255f);

		private static void Blend(byte[] pixels, int at, Rgb color, float amount) {
			pixels[at] = ToByte(pixels[at] + (color.R - pixels[at]) * amount);
			pixels[at + 1] = ToByte(pixels[at + 1] + (color.G - pixels[at + 1]) * amount);
			pixels[at + 2] = ToByte(pixels[at + 2] + (color.B - pixels[at + 2]) * amount);
		}

		// The civ's color for the line around its land: brighter, so that it
		// stands out from the land inside it.
		private static Rgb Strong(Rgb c) => new(ToByte(c.R + (255 - c.R) * 0.22f), ToByte(c.G + (255 - c.G) * 0.22f), ToByte(c.B + (255 - c.B) * 0.22f));

		private static readonly Rgb Ocean = new(22, 48, 78);

		// Quiet colors, for the civs' own to stand out on.
		private static Rgb ColorOf(TerrainType ground, TerrainType cover) {
			if (ground.IsWater) {
				return ground.IsCoast ? new Rgb(48, 98, 126) : ground.IsSea ? new Rgb(32, 70, 104) : Ocean;
			}
			if (cover.IsMountains || cover.IsVolcano) {
				return new Rgb(128, 122, 116);
			}
			if (cover.IsForest) {
				return ground.IsTundra ? new Rgb(104, 122, 104) : new Rgb(74, 98, 62);
			}
			if (cover.IsJungle) {
				return new Rgb(62, 94, 56);
			}
			if (cover.IsMarsh) {
				return new Rgb(88, 104, 80);
			}
			if (cover.IsHills) {
				return new Rgb(132, 126, 90);
			}
			if (cover.IsFloodPlain) {
				return new Rgb(138, 144, 88);
			}
			return ground.IsDesert ? new Rgb(188, 170, 124)
				: ground.IsPlains ? new Rgb(152, 142, 94)
				: ground.IsTundra ? new Rgb(158, 162, 158)
				: new Rgb(106, 128, 78);
		}
	}
}
