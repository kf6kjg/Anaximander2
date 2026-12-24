using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Anaximander.Eep;
using Anaximander.Geometry;
using DataReader;
using LibreMetaverse;
using SkiaSharp;

namespace Anaximander {
	/// <summary>Projects region-local triangles from above and composites visible fragments onto opaque terrain.</summary>
	internal sealed partial class SurfaceRasterizer {
		internal const byte InvisibleAlpha = 1;
		internal const int MaxTriangles = 262_144;
		internal const long MaxPixelTests = 268_435_456;
		private const int MaxTranslucentLayers = 16;
		private const double DefaultWaterFogDensity = 16;

		/// <summary>The configured-palette water's transmittance of a surface at the given depth below the water (the viewer's default fog). Used
		/// only with environments disabled, the one path that still paints the palette (ADR 0049).</summary>
		internal static double DefaultTransmission(double depth) => Math.Pow(0.98, Math.Max(depth, 0.1) * DefaultWaterFogDensity);

		/// <summary>The painted water colour with <paramref name="lit"/> showing through it, to the degree the default fog lets a surface at <paramref name="depth"/> show.</summary>
		internal static SKColor Reveal(SKColor painted, SKColor lit, double depth) {
			double transmission = DefaultTransmission(depth);
			return new SKColor(
				(byte)Math.Round(painted.Red + (lit.Red - painted.Red) * transmission),
				(byte)Math.Round(painted.Green + (lit.Green - painted.Green) * transmission),
				(byte)Math.Round(painted.Blue + (lit.Blue - painted.Blue) * transmission),
				lit.Alpha);
		}

		private readonly int _width;
		private readonly int _height;
		// ADR 0091: no triangle, pixel-test or translucent-layer budget; what a list can index is all that is left.
		private readonly bool _unlimited;
		private readonly List<Triangle> _triangles = new();
		private long _pixelTests;
		private bool _sorted;

		/// <summary>Triangles accepted so far; a prim that adds none drew nothing (invisible, culled or off the tile).</summary>
		internal int TriangleCount => _triangles.Count;

		/// <summary>
		/// The most memory the triangle list takes up to its next growth, for <see cref="MemoryGate"/> (ADR 0091): the list as it is beside one of twice
		/// its size while it is copied, with room for the prim that makes it grow.
		/// </summary>
		internal long MemoryBytes => MemoryFor(_triangles.Count);
		private static long MemoryFor(int triangles) =>
			3L * (long)System.Numerics.BitOperations.RoundUpToPowerOf2((ulong)Math.Max(1, triangles)) * System.Runtime.CompilerServices.Unsafe.SizeOf<Triangle>();

		/// <param name="unlimited">Lift the triangle, pixel-test and translucent-layer budgets (ADR 0091).</param>
		internal SurfaceRasterizer(int width, int height, bool unlimited = false) {
			_width = width;
			_height = height;
			_unlimited = unlimited;
		}

		private readonly record struct Point(double X, double Y);

		private readonly struct Edge(Point from, Point to) {
			private readonly double _x = from.Y - to.Y;
			private readonly double _y = to.X - from.X;
			private readonly double _constant = from.X * to.Y - from.Y * to.X;
			private readonly bool _inclusive = to.Y < from.Y || (to.Y == from.Y && to.X > from.X);

			internal double Evaluate(double x, double y) => _x * x + _y * y + _constant;
			internal bool Contains(double value) => value > 0 || (value == 0 && _inclusive);
		}

		private readonly record struct Triangle(
			Edge Edge0, Edge Edge1, Edge Edge2, double InverseArea,
			double Z0, double Z1, double Z2, int Left, int Top, int Right, int Bottom, int Order, SKColor Color,
			TextureCoordinate UV0, TextureCoordinate UV1, TextureCoordinate UV2, FaceTextureSampler Sampler, TextureMip Mip,
			Vec3 Normal, bool Emissive, PbrTriangleFrame PbrFrame = null, SmoothNormals Smooth = default);

		// Index is the fragment's triangle in the sorted triangle list (-1 for the terrain), which E2 reads the face normal and the
		// emissive flag from; Order is the submission order used only to break depth ties.
		private readonly record struct Fragment(double Depth, int Order, SKColor Color, int Index = -1) {
			internal bool IsAbove(Fragment other) => Depth > other.Depth || (Depth == other.Depth && Order > other.Order);
		}

		// World vertices are counterclockwise when viewed from above.
		internal void AddTriangle(Vector3 a, Vector3 b, Vector3 c, SKColor color) =>
            AddTriangle(a, b, c, color, default, default, default, null, false, (a, b, c), default);

        /// <param name="emissive">The face is fullbright or glowing: the environment's light grade does not touch it.</param>
        /// <param name="normals">The vertex normals the triangle is lit with (ADR 0099), in the order of its vertices; the default for a flat one.</param>
        /// <param name="surface">The triangle's vertices in metres, for its light, where those given are stretched to the picture (a sprite's); null: they are the same.</param>
        internal void AddTriangle(Vector3 a, Vector3 b, Vector3 c, TextureCoordinate uvA, TextureCoordinate uvB,
                TextureCoordinate uvC, FaceTextureSampler sampler, bool emissive = false, (Vector3 A, Vector3 B, Vector3 C) normals = default,
                (Vector3 A, Vector3 B, Vector3 C)? surface = null) {
            if (sampler == null || sampler.IsInvisible || !uvA.IsFinite || !uvB.IsFinite || !uvC.IsFinite) return;
            var lit = surface ?? (a, b, c);
            AddTriangle(a, b, c, SKColors.White, uvA, uvB, uvC, sampler, emissive, lit, normals == default ? default : SmoothNormals.Of(normals, FaceNormal(lit.A, lit.B, lit.C)));
        }

        /// <summary>As the other, for a triangle whose normals are packed already.</summary>
        internal void AddTriangle(Vector3 a, Vector3 b, Vector3 c, TextureCoordinate uvA, TextureCoordinate uvB,
                TextureCoordinate uvC, FaceTextureSampler sampler, bool emissive, SmoothNormals smooth) {
            if (sampler == null || sampler.IsInvisible || !uvA.IsFinite || !uvB.IsFinite || !uvC.IsFinite) return;
            AddTriangle(a, b, c, SKColors.White, uvA, uvB, uvC, sampler, emissive, (a, b, c), smooth);
        }

        private void AddTriangle(Vector3 a, Vector3 b, Vector3 c, SKColor color,
                TextureCoordinate uvA, TextureCoordinate uvB, TextureCoordinate uvC, FaceTextureSampler sampler, bool emissive, (Vector3 A, Vector3 B, Vector3 C) surface, SmoothNormals smooth) {
			if (color.Alpha <= InvisibleAlpha || !float.IsFinite(a.Z) || !float.IsFinite(b.Z) || !float.IsFinite(c.Z))
				return;

			// Flip Y for north-up image coordinates and reorder the vertices to keep positive edge weights.
			var pa = Project(a);
			var pb = Project(c);
			var pc = Project(b);
			double area = (pb.X - pa.X) * (pc.Y - pa.Y) - (pb.Y - pa.Y) * (pc.X - pa.X);
			if (!double.IsFinite(area) || area <= 0) return;

			double left = Math.Max(0, Math.Ceiling(Math.Min(pa.X, Math.Min(pb.X, pc.X)) - 0.5));
			double top = Math.Max(0, Math.Ceiling(Math.Min(pa.Y, Math.Min(pb.Y, pc.Y)) - 0.5));
			double right = Math.Min(_width - 1, Math.Floor(Math.Max(pa.X, Math.Max(pb.X, pc.X)) - 0.5));
			double bottom = Math.Min(_height - 1, Math.Floor(Math.Max(pa.Y, Math.Max(pb.Y, pc.Y)) - 0.5));
			if (left > right || top > bottom) return;

			_pixelTests += ((long)right - (long)left + 1) * ((long)bottom - (long)top + 1);
			if (_triangles.Count == (_unlimited ? Array.MaxLength : MaxTriangles) || !_unlimited && _pixelTests > MaxPixelTests)
				throw new InvalidOperationException("The region exceeds the triangle rasterization budget.");

            TextureMip mip = null;
            if (sampler != null) {
                double du1 = uvC.U-uvA.U, du2 = uvB.U-uvA.U;
                double dv1 = uvC.V-uvA.V, dv2 = uvB.V-uvA.V;
                double x1 = pb.X-pa.X, x2 = pc.X-pa.X, y1 = pb.Y-pa.Y, y2 = pc.Y-pa.Y;
                mip = sampler.SelectLevel((du1*y2-du2*y1)/area, (du2*x1-du1*x2)/area,
                    (dv1*y2-dv2*y1)/area, (dv2*x1-dv1*x2)/area);
            }

			// A PBR face with data textures gets its per-triangle tangent frame and the textures' coordinates and levels once here.
			var faceNormal = FaceNormal(surface.A, surface.B, surface.C);
			PbrTriangleFrame frame = null;
			if (sampler?.Pbr?.Data is { } data)
				frame = PbrTriangleFrame.Create(data, (surface.A.X, surface.A.Y, surface.A.Z), (surface.B.X, surface.B.Y, surface.B.Z), (surface.C.X, surface.C.Y, surface.C.Z), sampler.NativeOf(uvA), sampler.NativeOf(uvB), sampler.NativeOf(uvC), faceNormal,
					new PbrTriangleFrame.Point(pa.X, pa.Y), new PbrTriangleFrame.Point(pb.X, pb.Y), new PbrTriangleFrame.Point(pc.X, pc.Y), area);

			_sorted = false;
			_triangles.Add(new Triangle(new Edge(pb, pc), new Edge(pc, pa), new Edge(pa, pb), 1 / area,
				a.Z, c.Z, b.Z, (int)left, (int)top, (int)right, (int)bottom, _triangles.Count, color, uvA, uvC, uvB, sampler, mip,
				faceNormal, emissive, frame, smooth));
		}

		// Unit normal of a face wound counterclockwise seen from above, region axes; straight up when the face is degenerate.
		private static Vec3 FaceNormal(Vector3 a, Vector3 b, Vector3 c) {
			double ux = (double)b.X - a.X, uy = (double)b.Y - a.Y, uz = (double)b.Z - a.Z;
			double vx = (double)c.X - a.X, vy = (double)c.Y - a.Y, vz = (double)c.Z - a.Z;
			var normal = new Vec3(uy * vz - uz * vy, uz * vx - ux * vz, ux * vy - uy * vx);
			double length = normal.Length;
			return length > 0 && double.IsFinite(length) ? new Vec3(normal.X / length, normal.Y / length, normal.Z / length) : new Vec3(0, 0, 1);
		}

		/// <summary>Composites the configured WaterOverlay over one fogged, submerged colour at pixel (x, y); alpha is kept.</summary>
		internal delegate SKColor WaterOverlay(int x, int y, SKColor fogged);

		// Without environments (a null environment) a submerged fragment keeps the configured-palette fog below, which fogs toward the painted
		// (already overlaid) water. With environments every frame, the default's included (ADR 0049), fogs submerged fragments with its own
		// water settings (E1); the renderer passes no overlay then. Every frame grades each fragment's own colour from its face normal and cast
		// shadow before any water fog, the viewer's order: lit surface, then fog (ADR 0034, 0043). Each pixel asks the environment for its own
		// frame, light and shadow, so seams between parcels are hard (ADR 0036).
		/// <param name="surface">With environments (E7, ADR 0050): records which pixels show the water surface on top and keeps their translucent
		/// fragments above the water out of the picture, for the water surface pass to composite over the shaded surface. Null draws as before.</param>
		internal void Draw(Terrain terrain, DirectBitmap bitmap, CancellationToken cancellationToken, WaterOverlay overlay = null,
				PixelEnvironment environment = null, WaterSurfaceMask surface = null) {
			cancellationToken.ThrowIfCancellationRequested();
			if (_triangles.Count == 0) return;

			Sort();
			var pixels = new PixelAccess(bitmap.Bitmap, write: true);
			double waterHeight = terrain?.WaterHeight ?? double.NegativeInfinity;
			// Only a wet region has a submerged fragment lit by the bent sun (ADR 0087); a dry one is graded as before.
			_wet = environment != null && terrain != null && Underwater.IsWet((x, y) => terrain.GetBlendedHeight(x, y), waterHeight);
			// Bands of rows in parallel (ADR 0085). A row depends only on the triangles that cover it, the read-only terrain and environment and
			// its own pixels: its opaque fragment is the highest by (depth, order) and its translucent layers are sorted by the same order, whatever
			// order the triangles are visited in. Each band starts its own active list and keeps its own scratch rows.
			RenderParallelism.Bands(_triangles[0].Top, Math.Min(_height, LastRow() + 1), cancellationToken, () => new RowScratch(_width, _unlimited), (first, end, scratch) => {
				var active = scratch.Active;
				int nextStart = StartBand(active, first);
				for (int y = first; y < end; ++y) {
					cancellationToken.ThrowIfCancellationRequested();
					if (y > first) Advance(active, ref nextStart, y);
					if (active.Count == 0) {
						if (nextStart == _triangles.Count) break;
						continue;
					}

					SeedTerrainDepth(terrain, y, scratch.BaseDepth);
					Array.Clear(scratch.LayerCounts);
					if (scratch.Further != null) foreach (var further in scratch.Further) further?.Clear();
					DrawRow(active, y, scratch.BaseDepth, scratch.LayerCounts, scratch.Layers, opaque: true, cancellationToken);
					DrawRow(active, y, scratch.BaseDepth, scratch.LayerCounts, scratch.Layers, opaque: false, cancellationToken, scratch.Further);
					CompositeRow(pixels, waterHeight, y, scratch.BaseDepth, scratch.LayerCounts, scratch.Layers, overlay, environment, surface, scratch.Further);
				}
			});
			pixels.Changed();
		}

		// One worker's rows of scratch: the active triangles and the opaque, count and translucent rows of DrawRow.
		// Whether the drawn region is wet (ADR 0087): set by Draw before its parallel bands start, read by them.
		private bool _wet;

		private sealed class RowScratch(int width, bool unlimited) {
			internal readonly List<int> Active = new();
			internal readonly Fragment[] BaseDepth = new Fragment[width];
			internal readonly int[] LayerCounts = new int[width];
			internal readonly Fragment[] Layers = new Fragment[checked(width * MaxTranslucentLayers)];
			/// <summary>Without budgets (ADR 0091): each pixel's translucent fragments past <see cref="MaxTranslucentLayers"/>, in no order; else null.</summary>
			internal readonly List<Fragment>[] Further = unlimited ? new List<Fragment>[width] : null;
		}

		// The last row any triangle covers (triangles are sorted by their first row only).
		private int LastRow() {
			int last = -1;
			foreach (var triangle in _triangles) last = Math.Max(last, triangle.Bottom);
			return last;
		}

		// The active list at row y as Advance leaves it after visiting every row from the first triangle's down to y: the triangles whose rows
		// include y. Returns the index of the first triangle that starts below y.
		private int StartBand(List<int> active, int y) {
			active.Clear();
			int next = 0;
			for (; next < _triangles.Count && _triangles[next].Top <= y; ++next)
				if (_triangles[next].Bottom >= y) active.Add(next);
			return next;
		}

		// Stable for the lifetime of the triangles: sorted once, again only after a triangle was added.
		private void Sort() {
			if (_sorted) return;
			_triangles.Sort((first, second) => first.Top.CompareTo(second.Top));
			_sorted = true;
		}

		// Row bookkeeping shared by every pass: triangles whose last row has passed leave, those whose first row is y join.
		private void Advance(List<int> active, ref int nextStart, int y) {
			for (int i = active.Count - 1; i >= 0; --i) {
				if (_triangles[active[i]].Bottom >= y) continue;
				active[i] = active[^1];
				active.RemoveAt(active.Count - 1);
			}
			while (nextStart < _triangles.Count && _triangles[nextStart].Top == y)
				active.Add(nextStart++);
		}

		/// <summary>
		/// E4's caster height field, captured from the rasterizer's own visibility rules (ADR 0035): for every pixel centre, the height in
		/// metres of the top of the highest <i>visibly opaque</i> surface, row 0 north like the tile. That is the terrain, or an
		/// opaque (alpha 255) fragment of a drawn triangle that is above the terrain there, found by the very same depth test, the
		/// same alpha test per texel and the same invisiprim/transparent-texture omissions as the picture. Translucent fragments (alpha
		/// 2 to 254) and fully transparent texels do not block and do not enter the field. Values are clamped up to <paramref name="floor"/>
		/// (the water surface: bed relief under water does not shade the water), and a non-finite terrain sample is the floor. No
		/// bitmap is touched. Terrain-only rows cost one terrain sample per pixel; the whole pass is the picture's opaque pass again.
		/// </summary>
		internal void BuildHeightField(Terrain terrain, float[] field, double floor, CancellationToken cancellationToken) {
			if (field.LongLength != (long)_width * _height) throw new ArgumentException("The field must hold width * height values.", nameof(field));
			Sort();
			// Bands of rows in parallel (ADR 0085), as Draw: each row's field values are its own.
			RenderParallelism.Bands(0, _height, cancellationToken, () => new RowScratch(_width, false), (first, end, scratch) => {
				var active = scratch.Active;
				var baseDepth = scratch.BaseDepth;
				int nextStart = StartBand(active, first);
				for (int y = first; y < end; ++y) {
					cancellationToken.ThrowIfCancellationRequested();
					if (y > first) Advance(active, ref nextStart, y);
					SeedTerrainDepth(terrain, y, baseDepth);
					if (active.Count > 0) DrawRow(active, y, baseDepth, Span<int>.Empty, Span<Fragment>.Empty, opaque: true, cancellationToken);
					int row = y * _width;
					for (int x = 0; x < _width; ++x) {
						double depth = baseDepth[x].Depth;
						field[row + x] = (float)(double.IsFinite(depth) ? Math.Max(depth, floor) : floor);
					}
				}
			});
		}

		private Point Project(Vector3 point) => _groundStep > 0 ? new(point.X / _groundStep + 0.5, _height - 0.5 - point.Y / _groundStep)
			: new(point.X * (_width / 256d), _height - point.Y * (_height / 256d));

		private void SeedTerrainDepth(Terrain terrain, int y, Span<Fragment> depth) {
			// Without terrain (a live sprite, ADR 0056) nothing lies below the geometry.
			if (terrain == null) { depth.Fill(new Fragment(double.NegativeInfinity, int.MaxValue, default)); return; }
			for (int x = 0; x < _width; ++x)
				depth[x] = new Fragment(TerrainDepthAt(terrain, x, y, _width, _height), int.MaxValue, default);
		}

		/// <summary>The terrain height the depth test uses at pixel (x, y) of a width x height tile (row 0 north): the blended height at
		/// the pixel centre, or +infinity when it is not finite. The caster field and the E4 receivers use this same sample.</summary>
		internal static double TerrainDepthAt(Terrain terrain, int x, int y, int width, int height) {
			double worldY = Math.Min(255, (height - y - 0.5) * (256d / height));
			double worldX = Math.Min(255, (x + 0.5) * (256d / width));
			double ground = terrain.GetBlendedHeight(worldX, worldY);
			return double.IsFinite(ground) ? ground : double.PositiveInfinity;
		}

		private void DrawRow(List<int> active, int y, Span<Fragment> baseDepth, Span<int> layerCounts,
				Span<Fragment> layers, bool opaque, CancellationToken cancellationToken, List<Fragment>[] further = null, ReadOnlySpan<double> ceiling = default) {
			foreach (int index in active) {
				cancellationToken.ThrowIfCancellationRequested();
				var triangle = _triangles[index];
				if (triangle.Sampler == null && (triangle.Color.Alpha == 255) != opaque) continue;
				for (int x = triangle.Left; x <= triangle.Right; ++x) {
					double edge0 = triangle.Edge0.Evaluate(x + 0.5, y + 0.5);
					double edge1 = triangle.Edge1.Evaluate(x + 0.5, y + 0.5);
					double edge2 = triangle.Edge2.Evaluate(x + 0.5, y + 0.5);
					if (!triangle.Edge0.Contains(edge0) || !triangle.Edge1.Contains(edge1) || !triangle.Edge2.Contains(edge2))
						continue;

					double depth = triangle.Z2 + triangle.InverseArea
						* (edge0 * (triangle.Z0 - triangle.Z2) + edge1 * (triangle.Z1 - triangle.Z2));
					if (!double.IsFinite(depth) || !ceiling.IsEmpty && depth > ceiling[x]) continue;
                    var color = triangle.Color;
                    if (triangle.Sampler != null) {
                        double u = triangle.UV2.U + triangle.InverseArea
                            * (edge0*(triangle.UV0.U-triangle.UV2.U) + edge1*(triangle.UV1.U-triangle.UV2.U));
                        double v = triangle.UV2.V + triangle.InverseArea
                            * (edge0*(triangle.UV0.V-triangle.UV2.V) + edge1*(triangle.UV1.V-triangle.UV2.V));
                        color = triangle.Sampler.Sample(triangle.Mip, u, v);
                        if (color.Alpha <= InvisibleAlpha || (color.Alpha == 255) != opaque) continue;
                    }
					var fragment = new Fragment(depth, triangle.Order, color, index);
					if (!fragment.IsAbove(baseDepth[x])) continue;
					if (opaque) baseDepth[x] = fragment;
					else AddLayer(fragment, x, layerCounts, layers, further);
				}
			}
		}

		private static void AddLayer(Fragment fragment, int x, Span<int> counts, Span<Fragment> layers, List<Fragment>[] further) {
			int count = counts[x];
			if (further != null && count >= MaxTranslucentLayers) {
				counts[x] = count + 1;
				(further[x] ??= new List<Fragment>()).Add(fragment);
				return;
			}
			if (count > MaxTranslucentLayers) return;
			counts[x] = count + 1;
			if (count == MaxTranslucentLayers) return;

			int offset = x * MaxTranslucentLayers;
			int index = offset + count;
			while (index > offset && layers[index - 1].IsAbove(fragment)) {
				layers[index] = layers[index - 1];
				--index;
			}
			layers[index] = fragment;
		}

		// Every translucent fragment of a pixel that has more than its row holds, bottom up: the order AddLayer keeps.
		private static Fragment[] AllLayers(ReadOnlySpan<Fragment> kept, List<Fragment> further) {
			Fragment[] all = [.. kept, .. further];
			Array.Sort(all, (a, b) => a.IsAbove(b) ? 1 : b.IsAbove(a) ? -1 : 0);
			return all;
		}

		private void CompositeRow(PixelAccess pixels, double waterHeight, int y, ReadOnlySpan<Fragment> baseDepth,
				ReadOnlySpan<int> counts, ReadOnlySpan<Fragment> layers, WaterOverlay overlay, PixelEnvironment environment, WaterSurfaceMask surface,
				List<Fragment>[] further = null) {
			var row = pixels.Row(y);
			for (int x = 0; x < _width; ++x) {
				var opaque = baseDepth[x];
				int count = counts[x];
				// Over the layer budget the composite is uncertain, so keep the original terrain/water pixel.
				if (count > MaxTranslucentLayers && further == null || (count == 0 && opaque.Color.Alpha == 0)) continue;

				// E7: an opaque fragment on top decides whether the water surface shows here; with the terrain on top the terrain pass decided.
				int pixel = y * _width + x;
				if (surface != null && opaque.Color.Alpha != 0) surface.Water[pixel] = opaque.Depth < waterHeight;

				if (count == 0 && opaque.Depth >= waterHeight) {
					row[x] = pixels.Write(Grade(opaque, environment?.LightAt(x, y), environment?.ShadowAt(x, y), waterHeight, x, y));
					continue;
				}

				var background = pixels.Read(row[x]);
				var color = opaque.Color.Alpha == 0 ? background : ApplyWaterFog(opaque, background, waterHeight, environment?.WaterAt(x, y), overlay, environment?.LightAt(x, y), environment?.ShadowAt(x, y), x, y);
				var own = layers.Slice(x * MaxTranslucentLayers, Math.Min(count, MaxTranslucentLayers));
				if (count > MaxTranslucentLayers) own = AllLayers(own, further[x]);
				bool split = surface != null && surface.Water[pixel];
				List<SKColor> above = null;
				for (int i = 0; i < count; ++i) {
					var layer = ApplyWaterFog(own[i], background, waterHeight, environment?.WaterAt(x, y), overlay, environment?.LightAt(x, y), environment?.ShadowAt(x, y), x, y);
					// Above a water surface, a translucent fragment above the water waits for the shaded surface (layers run bottom up).
					if (split && own[i].Depth >= waterHeight) (above ??= new List<SKColor>()).Add(layer);
					else color = SourceOver(layer, color);
				}
				// The one map rows share: written under its lock (rarely: a translucent fragment above a water surface); read only after Draw.
				if (above != null) lock (surface.Above) surface.Above[pixel] = above.ToArray();
				row[x] = pixels.Write(color);
			}
		}

		// E2 for one fragment: its own colour, lit at its own position by its own face normal; emissive faces pass unchanged.
		// E4: the fragment is shadowed by what the caster field says shades its pixel at its own height (a submerged fragment stands on
		// the water surface, which is what the field is clamped to), so a lower roof beside a tower is in the tower's shadow.
		private SKColor Grade(Fragment fragment, LightGrade light, ISunShadow shadow, double waterHeight, int x, int y) {
			if (light == null || fragment.Index < 0) return fragment.Color;
			ref readonly var triangle = ref CollectionsMarshal.AsSpan(_triangles)[fragment.Index];
			double shaded = shadow == null || triangle.Emissive ? 0 : shadow.Occlusion(x, y, Math.Max(fragment.Depth, waterHeight));
			var point = new SurfacePoint((x + 0.5) * (256d / _width), (_height - y - 0.5) * (256d / _height), fragment.Depth,
				NormalAt(triangle, x, y), triangle.Emissive, shaded);
			return Shade(fragment.Color, triangle, light, point, x, y);
		}

		// The normal a triangle is lit with at a pixel's centre: between its vertices' normals (stored as A, C, B like the rest), turned toward its own where they disagree, as the
		// 3D bake lights a texel (ADR 0099); a flat triangle's own.
		private static Vec3 NormalAt(in Triangle triangle, int x, int y) {
			if (triangle.Smooth.IsFlat || triangle.Emissive) return triangle.Normal;
			double a = triangle.Edge0.Evaluate(x + 0.5, y + 0.5) * triangle.InverseArea, c = triangle.Edge1.Evaluate(x + 0.5, y + 0.5) * triangle.InverseArea;
			return triangle.Smooth.TryAt(a, 1 - a - c, c, out var smooth) ? SmoothNormals.Shading(smooth, triangle.Normal) : triangle.Normal;
		}

		// The lit colour of a fragment at a surface point. A PBR fragment (ADR 0083) takes the PBR model; its face's factors are the side table its sampler carries.
		private static SKColor Shade(SKColor color, in Triangle triangle, LightGrade light, in SurfacePoint point, int x, int y) {
			if (triangle.Sampler?.Pbr is { } pbr)
				return triangle.PbrFrame != null ? light.ShadePbr(color, pbr, FragmentData(triangle, pbr, x, y, point.Normal), point) : light.ShadePbr(color, pbr, point);
			return light.Shade(color, point);
		}

		// As Shade, in linear light and not clamped, for the water fog.
		private static Vec3 ShadeLinear(SKColor color, in Triangle triangle, LightGrade light, in SurfacePoint point, int x, int y) => triangle.Sampler?.Pbr is { } pbr
			? (triangle.PbrFrame != null ? light.ShadePbrLinear(color, pbr, FragmentData(triangle, pbr, x, y, point.Normal), point) : light.ShadePbrLinear(color, pbr, point))
			: light.ShadeLinear(color, point);

		// The data textures' terms at the pixel centre, from the triangle's own interpolation weights; a normal map tilts the normal the triangle is lit with there.
		private static PbrFragmentData FragmentData(in Triangle triangle, PbrFaceShading pbr, int x, int y, Vec3 normal) {
			var data = triangle.PbrFrame.Evaluate(pbr, triangle.Edge0.Evaluate(x + 0.5, y + 0.5) * triangle.InverseArea, triangle.Edge1.Evaluate(x + 0.5, y + 0.5) * triangle.InverseArea);
			return triangle.Smooth.IsFlat ? data : data with { Normal = SmoothNormals.Carry(data.Normal, triangle.Normal, normal) };
		}

		// E2 then E1 for a submerged fragment in linear light, with no clamp in between (ADR 0049 amendment, L4).
		private SKColor GradeAndFog(Fragment fragment, LightGrade light, ISunShadow shadow, double waterHeight, EnvironmentFrame frame, int x, int y) {
			if (light == null || fragment.Index < 0) return WaterFog.Shade(fragment.Color, waterHeight - fragment.Depth, frame);
			ref readonly var triangle = ref CollectionsMarshal.AsSpan(_triangles)[fragment.Index];
			// A fragment under the water of a wet region (ADR 0087) takes the substituted light as a structure texel does: the bent sun, its legs and the
			// waves' softening, the depth below the water's top; its shadow is asked where its ray enters the water. A dry region has no such fragment.
			double depth = _wet ? Underwater.DepthBelow(waterHeight, fragment.Depth) : 0;
			double shaded = shadow == null || triangle.Emissive ? 0
				: depth > 0 && shadow is IWaterEntryShadow entry ? entry.BedOcclusion(x, y, depth)
				: shadow.Occlusion(x, y, Math.Max(fragment.Depth, waterHeight));
			var point = new SurfacePoint((x + 0.5) * (256d / _width), (_height - y - 0.5) * (256d / _height), fragment.Depth,
				NormalAt(triangle, x, y), triangle.Emissive, shaded, depth);
			var lit = ShadeLinear(fragment.Color, triangle, light, point, x, y);
			return WaterFog.Encode(WaterFog.ShadeLinear(lit, waterHeight - fragment.Depth, frame), fragment.Color.Alpha);
		}

		private SKColor ApplyWaterFog(Fragment fragment, SKColor water, double waterHeight, EnvironmentFrame frame,
				WaterOverlay overlay, LightGrade light, ISunShadow shadow, int x, int y) {
			if (fragment.Depth >= waterHeight) return Grade(fragment, light, shadow, waterHeight, x, y);
			if (frame != null) {
				// With environments every frame fogs its own water and the renderer passes no overlay (ADR 0049); the delegate stays for
				// direct callers.
				var fogged = GradeAndFog(fragment, light, shadow, waterHeight, frame, x, y);
				return overlay == null ? fogged : overlay(x, y, fogged);
			}
			var color = Grade(fragment, light, shadow, waterHeight, x, y);

			// Top-down water path length and viewer default fog density, using the painted water as the fog color.
			return Reveal(water, color, waterHeight - fragment.Depth);
		}

		private static SKColor SourceOver(SKColor source, SKColor destination) {
			int a = source.Alpha;
			int inverse = 255 - a;
			// Over a transparent destination (a live sprite's background, ADR 0056) blend by coverage; an opaque one keeps the tile's formula.
			if (destination.Alpha != 255) {
				int weight = a * 255 + destination.Alpha * inverse;
				if (weight == 0) return default;
				byte Blend(byte src, byte dst) => (byte)((src * a * 255 + dst * destination.Alpha * inverse + weight / 2) / weight);
				return new SKColor(Blend(source.Red, destination.Red), Blend(source.Green, destination.Green),
					Blend(source.Blue, destination.Blue), (byte)((weight + 127) / 255));
			}
			return new SKColor(
				(byte)((source.Red * a + destination.Red * inverse + 127) / 255),
				(byte)((source.Green * a + destination.Green * inverse + 127) / 255),
				(byte)((source.Blue * a + destination.Blue * inverse + 127) / 255));
		}
	}
}
