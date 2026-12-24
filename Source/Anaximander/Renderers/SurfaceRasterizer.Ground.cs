using System;
using System.Threading;
using Anaximander.Eep;
using Anaximander.Tiles3D;
using Anaximander.Tiles3D.Structures;
using DataReader;
using SkiaSharp;

namespace Anaximander {
	/// <summary>
	/// The surfaces of a 3D tile that are painted into its ground picture (ADR 0097), drawn by the 2D tile's own fragments: the same coverage, texture levels, alpha,
	/// layer order, light and blend. What differs is what the picture is for. Its pixels lie at the drape's terrain samples (<c>255 c / (W - 1)</c>, ADR 0058), not at 2D's
	/// pixel centres; a fragment counts between the ground and the height it is painted up to; it is lit in the drape's shadows, asked at the ground it is painted on;
	/// and under the water it goes into the lit bed too.
	/// </summary>
	internal sealed partial class SurfaceRasterizer {
		// Pixels of the drape past its last one, east and north: that one is shown over the region's whole last metre (ADR 0058), so it takes the mean of what lies there.
		private int _beyond;
		// Metres between two drape pixels; 0 for a 2D picture.
		private double _groundStep;

		/// <summary>A rasterizer over a <paramref name="width"/> x <paramref name="height"/> drape, without budgets.</summary>
		internal static SurfaceRasterizer ForGround(int width, int height) {
			if (width != height || width < 2) throw new ArgumentException("A drape is square.");
			double step = 255d / (width - 1);
			int beyond = (int)Math.Ceiling(1 / step - 1e-9) - 1;
			return new SurfaceRasterizer(width + beyond, height + beyond, unlimited: true) { _beyond = beyond, _groundStep = step };
		}

		/// <summary>Draws the painted surfaces over the graded ground of <paramref name="bitmap"/>, and over the lit bed of <paramref name="water"/> where it is submerged.</summary>
		/// <param name="environment">The drape's frames, lights and shadows; null (environments disabled) paints the plain colours.</param>
		/// <param name="wet">The region has a submerged receiver (<see cref="Underwater.IsWet"/>).</param>
		internal void PaintGround(GroundPaint paint, Terrain terrain, DirectBitmap bitmap, PixelEnvironment environment, DrapeWater water, bool wet, CancellationToken cancellationToken) {
			cancellationToken.ThrowIfCancellationRequested();
			if (_triangles.Count == 0) return;
			Sort();
			int width = bitmap.Width, height = bitmap.Height;
			var pixels = new PixelAccess(bitmap.Bitmap, write: true);
			// The last column and row are the mean of several; each member waits here: the columns from the last one on (a row each), then the rows up to the first.
			int members = _beyond + 1;
			var lastColumns = new Texel[_height * members];
			var firstRows = new Texel[members * _width];
			var painted = new bool[width * height];
			RenderParallelism.Bands(_triangles[0].Top, Math.Min(_height, LastRow() + 1), cancellationToken, () => new GroundScratch(new RowScratch(_width, true), new double[_width]), (first, end, scratch) => {
				var rows = scratch.Rows;
				var active = rows.Active;
				int nextStart = StartBand(active, first);
				for (int y = first; y < end; ++y) {
					cancellationToken.ThrowIfCancellationRequested();
					if (y > first) Advance(active, ref nextStart, y);
					if (active.Count == 0) {
						if (nextStart == _triangles.Count) break;
						continue;
					}
					double north = (_height - 1 - y) * _groundStep;
					bool any = false;
					for (int x = 0; x < _width; ++x) {
						double east = x * _groundStep, top = paint.TopAt(east, north);
						scratch.Ceiling[x] = top;
						any |= top > double.NegativeInfinity;
						rows.BaseDepth[x] = new Fragment(top > double.NegativeInfinity ? paint.GroundAt(east, north) - GroundPaint.BelowGround : double.PositiveInfinity, int.MaxValue, default);
					}
					if (!any) continue;
					Array.Clear(rows.LayerCounts);
					foreach (var further in rows.Further) further?.Clear();
					DrawRow(active, y, rows.BaseDepth, rows.LayerCounts, rows.Layers, opaque: true, cancellationToken, ceiling: scratch.Ceiling);
					DrawRow(active, y, rows.BaseDepth, rows.LayerCounts, rows.Layers, opaque: false, cancellationToken, rows.Further, scratch.Ceiling);
					int targetY = Math.Max(0, y - _beyond);
					var row = pixels.Row(targetY);
					for (int x = 0; x < _width; ++x) {
						int layers = rows.LayerCounts[x];
						if (layers == 0 && rows.BaseDepth[x].Color.Alpha == 0) continue;
						ReadOnlySpan<Fragment> above = rows.Layers.AsSpan(x * MaxTranslucentLayers, Math.Min(layers, MaxTranslucentLayers));
						if (layers > MaxTranslucentLayers) above = AllLayers(above, rows.Further[x]);
						int targetX = Math.Min(width - 1, x), index = targetY * width + targetX;
						var texel = Paint(rows.BaseDepth[x], above, new Texel(pixels.Read(row[targetX]), water, index), terrain, environment, water, wet, x, y, targetX, targetY);
						if (x >= width - 1) lastColumns[y * members + x - width + 1] = texel;
						else if (y <= _beyond) firstRows[y * _width + x] = texel;
						else { texel.Write(ref row[targetX], pixels, water, index); painted[index] = true; }
					}
				}
			});
			// The corner belongs to both: its members are those of the last columns in the first rows.
			for (int y = 0; y < height; ++y) {
				bool top = y == 0;
				var row = pixels.Row(y);
				for (int x = top ? 0 : width - 1; x < width; ++x) {
					int index = y * width + x;
					bool corner = top && x == width - 1;
					var ground = new Texel(pixels.Read(row[x]), water, index);
					var mean = new TexelMean();
					// What lies under a solid shows nothing, so it does not count as the bare ground.
					void Add(in Texel member, int column, int line) {
						if (member.Set || !paint.IsHidden(column * _groundStep, (_height - 1 - line) * _groundStep)) mean.Add(member, ground);
					}
					if (top) for (int j = 0; j < members; ++j) for (int i = 0; i < (corner ? members : 1); ++i) Add(corner ? lastColumns[j * members + i] : firstRows[j * _width + x], x + i, j);
					else for (int i = 0; i < members; ++i) Add(lastColumns[(y + _beyond) * members + i], x + i, y + _beyond);
					if (!mean.Any) continue;
					mean.Result().Write(ref row[x], pixels, water, index);
					painted[index] = true;
				}
			}
			// Paint that ends at something standing goes on under it a little way (GroundPaint.CarryUnder). The last column and the first row are asked at the middle of the metre they stand for.
			for (int y = 0; y < height; ++y) {
				cancellationToken.ThrowIfCancellationRequested();
				var row = pixels.Row(y);
				double at = (height - 1 - y + (y == 0 ? _beyond / 2d : 0)) * _groundStep;
				for (int x = 0; x < width; ++x) {
					int index = y * width + x;
					if (painted[index] || !paint.IsCarried((x + (x == width - 1 ? _beyond / 2d : 0)) * _groundStep, at, out int east, out int north, out int columns)) continue;
					// A texel is a little less than a column, so the paint's last one may lie one more back.
					for (int back = 1; back <= columns + 1; ++back) {
						int fromX = x + east * back, fromY = y - north * back;
						if (fromX < 0 || fromY < 0 || fromX >= width || fromY >= height) break;
						int from = fromY * width + fromX;
						if (!painted[from]) continue;
						if (water == null || water.Submerged[from] == water.Submerged[index]) new Texel(pixels.Read(pixels.Row(fromY)[fromX]), water, from).Write(ref row[x], pixels, water, index);
						break;
					}
				}
			}
			pixels.Changed();
		}

		private sealed record GroundScratch(RowScratch Rows, double[] Ceiling);

		/// <summary>One texel of the drape as it is painted: the picture, the lit bed under the water and the sun's share of its light (the last two only where it is submerged).</summary>
		private readonly struct Texel {
			internal readonly SKColor Picture, Bed;
			internal readonly double Sun;
			internal readonly bool Set;
			internal Texel(SKColor picture, SKColor bed, double sun) { Picture = picture; Bed = bed; Sun = sun; Set = true; }
			internal Texel(SKColor picture, DrapeWater water, int index) : this(picture, water?.Submerged[index] == true ? water.LitBed[index] : default, water == null ? 0 : water.Sun[index] / 255d) { }
			internal void Write(ref uint pixel, PixelAccess pixels, DrapeWater water, int index) {
				pixel = pixels.Write(Picture);
				if (water?.Submerged[index] != true) return;
				water.LitBed[index] = Bed;
				water.Sun[index] = (byte)Math.Round(Math.Clamp(Sun, 0, 1) * 255, MidpointRounding.AwayFromZero);
			}
		}

		private struct TexelMean {
			private int _count, _red, _green, _blue, _bedRed, _bedGreen, _bedBlue;
			private double _sun;
			internal bool Any;
			internal void Add(in Texel member, in Texel ground) {
				ref readonly var t = ref member.Set ? ref member : ref ground;
				Any |= member.Set;
				++_count;
				_red += t.Picture.Red; _green += t.Picture.Green; _blue += t.Picture.Blue;
				_bedRed += t.Bed.Red; _bedGreen += t.Bed.Green; _bedBlue += t.Bed.Blue;
				_sun += t.Sun;
			}
			internal readonly Texel Result() {
				int n = _count;
				byte Of(int sum) => (byte)((2 * sum + n) / (2 * n));
				return new Texel(new SKColor(Of(_red), Of(_green), Of(_blue)), new SKColor(Of(_bedRed), Of(_bedGreen), Of(_bedBlue)), _sun / n);
			}
		}

		// The layers of one texel from the lowest up over its ground, as CompositeRow puts them over the 2D tile's terrain.
		private Texel Paint(Fragment opaque, ReadOnlySpan<Fragment> above, Texel under, Terrain terrain, PixelEnvironment environment, DrapeWater water, bool wet, int x, int y, int targetX, int targetY) {
			// The texel's terrain sample, exactly as the ground under it was read (GradeTerrain).
			int last = _height - 1 - _beyond;
			double sampleX = last == 255 ? targetX : 255 * ((double)targetX / last), sampleY = last == 255 ? last - targetY : 255 * ((double)(last - targetY) / last);
			double ground = terrain.GetBlendedHeight(sampleX, sampleY);
			if (!double.IsFinite(ground)) ground = 0;
			bool submerged = !(ground > terrain.WaterHeight);
			double depth = wet ? Underwater.DepthBelow(terrain.WaterHeight, ground) : 0;
			var look = environment?.LookAt(targetX, targetY);
			// The paint lies in the ground, so it is in the shadows the ground is in, whatever its own height was.
			double shaded = look == null ? 0 : environment.ShadowAt(targetX, targetY)?.Occlusion(targetX, targetY, ground) ?? 0;
			var result = under;
			var fogged = under.Picture;
			if (opaque.Color.Alpha != 0) result = Over(opaque, result);
			foreach (var fragment in above) result = Over(fragment, result);
			return result;

			Texel Over(Fragment fragment, Texel below) {
				var color = fragment.Color;
				if (look == null) return new Texel(SourceOver(submerged ? Reveal(fogged, color, terrain.WaterHeight - ground) : color, below.Picture), SourceOver(color, below.Bed), below.Sun);
				ref readonly var triangle = ref System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_triangles)[fragment.Index];
				var point = new SurfacePoint(x * _groundStep, (_height - 1 - y) * _groundStep, fragment.Depth, NormalAt(triangle, x, y), triangle.Emissive, triangle.Emissive ? 0 : shaded, depth);
				if (!submerged) return new Texel(SourceOver(Shade(color, triangle, look.Light, point, x, y), below.Picture), below.Bed, below.Sun);
				var lit = ShadeLinear(color, triangle, look.Light, point, x, y);
				var picture = SourceOver(WaterFog.Encode(WaterFog.ShadeLinear(lit, terrain.WaterHeight - ground, look.Frame), color.Alpha), below.Picture);
				if (water == null) return new Texel(picture, below.Bed, below.Sun);
				// The sun's share of what is seen of both: the bed's own share, and that of this layer, by how much light each gives.
				double alpha = color.Alpha / 255d, own = Luminance(lit), rest = Luminance(new Vec3(WaterFog.SrgbToLinear(below.Bed.Red / 255d), WaterFog.SrgbToLinear(below.Bed.Green / 255d), WaterFog.SrgbToLinear(below.Bed.Blue / 255d)));
				double share = Underwater.SunShare(lit, ShadeLinear(color, triangle, look.Light, point with { Shadow = 1 }, x, y)) / 255d;
				double light = alpha * own + (1 - alpha) * rest;
				return new Texel(picture, SourceOver(WaterFog.Encode(lit, color.Alpha), below.Bed), light > 0 ? (alpha * own * share + (1 - alpha) * rest * below.Sun) / light : 0);
			}
		}

		private static double Luminance(Vec3 c) => SkyLight.LuminanceWeights.X * c.X + SkyLight.LuminanceWeights.Y * c.Y + SkyLight.LuminanceWeights.Z * c.Z;
	}
}
