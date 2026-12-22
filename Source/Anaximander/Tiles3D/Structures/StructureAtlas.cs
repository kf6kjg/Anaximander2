using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Anaximander.Eep;

namespace Anaximander.Tiles3D.Structures {
	/// <summary>
	/// One page of a structure content's texture atlas: <see cref="Width"/> x <see cref="Height"/> RGB texels, row 0 at texture coordinate v = 0. A page
	/// of a wet region's content may carry <see cref="Sun"/>, the sun share <c>f</c> of each texel (ADR 0087; <see cref="Eep.Underwater.SunShare"/>),
	/// one byte a texel; a page whose texels are all dry has none.
	/// </summary>
	internal sealed class AtlasPage {
		internal AtlasPage(int width, int height, byte[] rgb, byte[] sun = null) {
			if (width < 1 || height < 1 || rgb == null || rgb.Length != checked(width * height * 3)) throw new ArgumentException("A page is width x height RGB texels.");
			if (sun != null && sun.Length != width * height) throw new ArgumentException("A page's sun share is one byte a texel.");
			Width = width; Height = height; Rgb = rgb; Sun = sun;
		}
		internal int Width { get; }
		internal int Height { get; }
		internal byte[] Rgb { get; }
		/// <summary>The sun share of every texel (0..255, row-major like <see cref="Rgb"/>), or null when no texel is under water.</summary>
		internal byte[] Sun { get; }

		/// <summary>The page's sun share at texture coordinate (u, v), bilinear as <see cref="Sample"/> reads the colour (0 for a page with none).</summary>
		internal byte SampleSun(double u, double v) {
			if (Sun == null) return 0;
			double x = Math.Clamp(u, 0, 1) * Width - 0.5, y = Math.Clamp(v, 0, 1) * Height - 0.5;
			int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
			double fx = x - x0, fy = y - y0;
			int Clamp(int value, int size) => Math.Clamp(value, 0, size - 1);
			int ax = Clamp(x0, Width), bx = Clamp(x0 + 1, Width), ay = Clamp(y0, Height), by = Clamp(y0 + 1, Height);
			double c = (Sun[ay * Width + ax] * (1 - fx) + Sun[ay * Width + bx] * fx) * (1 - fy) + (Sun[by * Width + ax] * (1 - fx) + Sun[by * Width + bx] * fx) * fy;
			return (byte)Math.Clamp(Math.Round(c), 0, 255);
		}

		/// <summary>The page's colour at texture coordinate (u, v), bilinear between texel centres and clamped at the edges, as 0xRRGGBB.</summary>
		internal int Sample(double u, double v) {
			double x = Math.Clamp(u, 0, 1) * Width - 0.5, y = Math.Clamp(v, 0, 1) * Height - 0.5;
			int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
			double fx = x - x0, fy = y - y0;
			int Clamp(int value, int size) => Math.Clamp(value, 0, size - 1);
			int ax = Clamp(x0, Width), bx = Clamp(x0 + 1, Width), ay = Clamp(y0, Height), by = Clamp(y0 + 1, Height);
			int rgb = 0;
			for (int k = 0; k < 3; ++k) {
				double c = (Rgb[3 * (ay * Width + ax) + k] * (1 - fx) + Rgb[3 * (ay * Width + bx) + k] * fx) * (1 - fy)
					+ (Rgb[3 * (by * Width + ax) + k] * (1 - fx) + Rgb[3 * (by * Width + bx) + k] * fx) * fy;
				rgb = rgb << 8 | (int)Math.Clamp(Math.Round(c), 0, 255);
			}
			return rgb;
		}
	}

	/// <summary>
	/// The texture atlas of a structure content (ADR 0063): planar charts over the content's own triangles, packed into pages, one colour per
	/// texel from the caller. See ADR 0063 for every constant.
	/// <list type="bullet">
	/// <item><b>Charts.</b> Grown in triangle order from a seed over edge-adjacent triangles whose normal is within <see cref="ChartConeDegrees"/>
	/// of the seed's, projected orthogonally onto the seed's plane. A triangle is refused by a chart (it seeds a later one) when it would claim a
	/// texel centre the chart already holds (no fold-over) or make the chart wider or taller than <see cref="MaxChartTexels"/>. A texel centre
	/// on an edge belongs to one triangle by the top-left rule, so neighbours never both claim it.</item>
	/// <item><b>Texels.</b> A texel belongs to the triangle that holds its centre; a triangle that holds none takes the texel under its centroid
	/// when free. The caller colours each owned texel from its point on its triangle and the triangle's normal. Every other texel of a chart's
	/// rectangle (the <see cref="Gutter"/> and gaps) takes the nearest owned texel's colour (breadth first, in a fixed order), and every texel no
	/// chart uses takes the page's mean. A chart's rectangle is its owned texels and <see cref="Gutter"/> texels on every side, rounded up
	/// to whole <see cref="Block"/>s and packed at whole blocks, so a bilinear read at a vertex's texture coordinates (at most one texel past
	/// the chart's last owned centre) takes only its own chart's texels at mip levels 0 to 2.</item>
	/// <item><b>Pages.</b> Charts sorted by height, width, then first triangle, shelf-packed into pages of at most <see cref="MaxPage"/> on a
	/// side: the smallest power-of-two square from <see cref="MinPage"/> holding everything left, else a full page and the rest on the next. The
	/// shelves fill a square from its first row, so a page whose charts end in its upper half is stored as that half (ADR 0094,
	/// <see cref="HeightOf"/>): the same texels and the same texture coordinates on half the memory.</item>
	/// </list>
	/// Deterministic: fixed orders and doubles throughout.
	/// </summary>
	internal static class StructureAtlas {
		internal const double ChartConeDegrees = 30;
		internal const int MaxChartTexels = 512;
		internal const int Gutter = 4;
		/// <summary>Charts are whole blocks of this many texels on a side, at whole blocks of their page, so no texel of mip level 2 mixes two of them.</summary>
		internal const int Block = 4;
		internal const int MinPage = 64, MaxPage = 2048;
		/// <summary>
		/// The unused rows a halved page keeps under its last chart (ADR 0094): a bilinear read inside a chart then stays in the page at mip levels 0 to 6
		/// (level 6 reaches 32 rows), so it reads what it would read in the square.
		/// </summary>
		internal const int HalvingMargin = 32;
		/// <summary>
		/// Bytes per atlas texel for the stop lines: the page's colour (4), its owned and done flags (2), the finished page (3), the dilation's
		/// queue (4) and, for an owned texel, its entry in its chart's texel list (12, at most 18 with the list's growth): 31; 32 is used.
		/// </summary>
		internal const int BytesPerTexel = 32;
		private static readonly double ChartCone = Math.Cos(ChartConeDegrees * Math.PI / 180);

		/// <summary>
		/// An owned texel's colour: the triangle (an index into the input's triangles), its point and its unit normal; returns 0xRRGGBB, and in bits 24 to
		/// 31 the texel's sun share (ADR 0087; 0 when it is not under water, and for every texel of a dry region), which the pages keep apart
		/// from the colour (<see cref="AtlasPage.Sun"/>).
		/// </summary>
		internal delegate int Colour(int triangle, Vec3 point, Vec3 normal);

		private sealed class Chart {
			internal Vec3 E1, E2, N;
			internal int I0 = int.MaxValue, J0 = int.MaxValue, I1 = int.MinValue, J1 = int.MinValue;
			internal readonly List<int> Triangles = new();
			internal readonly List<(int I, int J, int Triangle)> Texels = new();
			internal int Page, X, Y;
			internal int Width => Blocks(I1 - I0 + 1 + 2 * Gutter);
			internal int Height => Blocks(J1 - J0 + 1 + 2 * Gutter);
			private static int Blocks(int texels) => (texels + Block - 1) / Block * Block;
		}

		/// <summary>
		/// The textured mesh of <paramref name="positions"/> and <paramref name="indices"/> at <paramref name="texel"/> metres, each owned texel
		/// coloured by <paramref name="colour"/>. Throws <see cref="StructureLimitException"/> when the pages would hold more than
		/// <paramref name="maxTexels"/> texels (the caller builds it again with larger texels).
		/// </summary>
		/// <param name="holding">Called with the texels the atlas is known to need, as its charts grow and before a page is made; it may throw. Null for none.</param>
		internal static StructureMesh Bake(double[] positions, int[] indices, double texel, long maxTexels, Colour colour, CancellationToken cancellationToken,
				Action<long> holding = null) {
			if (!(texel > 0)) throw new ArgumentOutOfRangeException(nameof(texel));
			(positions, indices) = Split(positions, indices, (MaxChartTexels - 1) * texel, cancellationToken);
			int triangles = indices.Length / 3;
			var normals = new Vec3[triangles];
			for (int t = 0; t < triangles; ++t) normals[t] = Normal(positions, indices, t);
			var charts = BuildCharts(positions, indices, normals, texel, cancellationToken, holding);
			var pages = Pack(charts, maxTexels);
			holding?.Invoke(pages.Sum(page => (long)page.Width * page.Height));
			cancellationToken.ThrowIfCancellationRequested();

			// Colour the owned texels, then the gutters and gaps, page by page.
			var pageColours = new List<int[]>();
			var pageOwned = new List<bool[]>();
			var foot = new int[pages.Count];
			foreach (var chart in charts) foot[chart.Page] = Math.Max(foot[chart.Page], chart.Y + chart.Height);
			for (int p = 0; p < pages.Count; ++p) pages[p] = (pages[p].Width, HeightOf(pages[p].Width, foot[p]));
			foreach (var (w, h) in pages) { pageColours.Add(new int[w * h]); pageOwned.Add(new bool[w * h]); }
			foreach (var chart in charts) {
				int width = pages[chart.Page].Width;
				var colours = pageColours[chart.Page];
				var owned = pageOwned[chart.Page];
				foreach (var (i, j, t) in chart.Texels) {
					cancellationToken.ThrowIfCancellationRequested();
					var point = Unproject(chart, positions, indices, normals[t], t, (i + 0.5) * texel, (j + 0.5) * texel);
					int x = chart.X + Gutter + i - chart.I0, y = chart.Y + Gutter + j - chart.J0;
					colours[y * width + x] = colour(t, point, normals[t]);
					owned[y * width + x] = true;
				}
			}
			var images = new List<AtlasPage>();
			for (int p = 0; p < pages.Count; ++p) images.Add(Fill(pages[p].Width, pages[p].Height, pageColours[p], pageOwned[p], charts, p, cancellationToken));

			// Split vertices per chart, texture coordinates in page texels, triangles grouped by page in chart order.
			var vertexOf = new Dictionary<long, int>(Decimator.MixedKey.Instance);
			var outPositions = new List<double>();
			var uvs = new List<double>();
			var pageTriangles = new List<int>[pages.Count];
			for (int p = 0; p < pages.Count; ++p) pageTriangles[p] = new List<int>();
			for (int c = 0; c < charts.Count; ++c) {
				var chart = charts[c];
				var (pw, ph) = pages[chart.Page]; // pw is the square's side too
				foreach (int t in chart.Triangles) {
					for (int k = 0; k < 3; ++k) {
						int vertex = indices[3 * t + k];
						long key = (long)c << 32 | (uint)vertex;
						if (!vertexOf.TryGetValue(key, out int index)) {
							index = outPositions.Count / 3;
							vertexOf.Add(key, index);
							var p = new Vec3(positions[3 * vertex], positions[3 * vertex + 1], positions[3 * vertex + 2]);
							outPositions.Add(p.X); outPositions.Add(p.Y); outPositions.Add(p.Z);
							uvs.Add((chart.X + Gutter + p.Dot(chart.E1) / texel - chart.I0) / pw);
							double v = (chart.Y + Gutter + p.Dot(chart.E2) / texel - chart.J0) / pw;
							// In a halved page the stored coordinate is the square's own (a normalized 16-bit value), scaled by a power of two: the same point of the same texel.
							uvs.Add(ph == pw ? v : Math.Round(Math.Clamp(v, 0, 1) * ushort.MaxValue) * (pw / ph) / ushort.MaxValue);
						}
						pageTriangles[chart.Page].Add(index);
					}
				}
			}
			var allIndices = new List<int>(indices.Length);
			var counts = new int[pages.Count];
			for (int p = 0; p < pages.Count; ++p) { allIndices.AddRange(pageTriangles[p]); counts[p] = pageTriangles[p].Count / 3; }
			return new StructureMesh(outPositions.ToArray(), allIndices.ToArray(), uvs.ToArray(), counts, images);
		}

		/// <summary>
		/// Splits every triangle with an edge longer than <paramref name="longest"/> metres at that edge's midpoint (longest edge first, ties to
		/// the lower vertex pair), in each triangle that shares the edge, so no crack opens and every triangle fits a chart. The surface is
		/// unchanged: the new vertices lie on the old edges.
		/// </summary>
		internal static (double[] Positions, int[] Indices) Split(double[] positions, int[] indices, double longest, CancellationToken cancellationToken) {
			double limit = longest * longest;
			double Length2(List<double> p, int a, int b) {
				double dx = p[3 * a] - p[3 * b], dy = p[3 * a + 1] - p[3 * b + 1], dz = p[3 * a + 2] - p[3 * b + 2];
				return dx * dx + dy * dy + dz * dz;
			}
			bool any = false;
			for (int t = 0; t < indices.Length / 3 && !any; ++t)
				for (int k = 0; k < 3 && !any; ++k) {
					int a = 3 * indices[3 * t + k], b = 3 * indices[3 * t + (k + 1) % 3];
					double dx = positions[a] - positions[b], dy = positions[a + 1] - positions[b + 1], dz = positions[a + 2] - positions[b + 2];
					any = dx * dx + dy * dy + dz * dz > limit;
				}
			if (!any) return (positions, indices);
			var p = new List<double>(positions);
			var tri = new List<int>(indices);
			long EdgeKey(int a, int b) => (long)Math.Min(a, b) << 32 | (uint)Math.Max(a, b);
			var edges = new Dictionary<long, List<int>>(Decimator.MixedKey.Instance);
			void Link(int t) {
				for (int k = 0; k < 3; ++k) {
					long key = EdgeKey(tri[3 * t + k], tri[3 * t + (k + 1) % 3]);
					if (!edges.TryGetValue(key, out var list)) edges.Add(key, list = new List<int>(2));
					list.Add(t);
				}
			}
			void Unlink(int t) {
				for (int k = 0; k < 3; ++k) edges[EdgeKey(tri[3 * t + k], tri[3 * t + (k + 1) % 3])].Remove(t);
			}
			for (int t = 0; t < tri.Count / 3; ++t) Link(t);
			// Triangles are visited in order; a split triangle is visited again (its first half keeps its index, its second is appended).
			for (int t = 0; t < tri.Count / 3; ++t) {
				while (true) {
					cancellationToken.ThrowIfCancellationRequested();
					int best = -1;
					double bestLength = limit;
					for (int k = 0; k < 3; ++k) {
						double length = Length2(p, tri[3 * t + k], tri[3 * t + (k + 1) % 3]);
						if (length > bestLength) { bestLength = length; best = k; }
					}
					if (best < 0) break;
					int a = tri[3 * t + best], b = tri[3 * t + (best + 1) % 3];
					int m = p.Count / 3;
					p.Add((p[3 * a] + p[3 * b]) / 2); p.Add((p[3 * a + 1] + p[3 * b + 1]) / 2); p.Add((p[3 * a + 2] + p[3 * b + 2]) / 2);
					var sharing = edges[EdgeKey(a, b)].ToArray();
					Array.Sort(sharing);
					foreach (int s in sharing) {
						Unlink(s);
						// The triangle (u, v, w) with edge (u, v) becomes (u, m, w) and (m, v, w), keeping its winding.
						int k0 = 0;
						while (!(tri[3 * s + k0] == a && tri[3 * s + (k0 + 1) % 3] == b || tri[3 * s + k0] == b && tri[3 * s + (k0 + 1) % 3] == a)) ++k0;
						int u = tri[3 * s + k0], v = tri[3 * s + (k0 + 1) % 3], w = tri[3 * s + (k0 + 2) % 3];
						tri[3 * s] = u; tri[3 * s + 1] = m; tri[3 * s + 2] = w;
						int added = tri.Count / 3;
						tri.Add(m); tri.Add(v); tri.Add(w);
						Link(s);
						Link(added);
					}
				}
			}
			return (p.ToArray(), tri.ToArray());
		}

		internal static Vec3 Normal(double[] positions, int[] indices, int t) {
			int a = 3 * indices[3 * t], b = 3 * indices[3 * t + 1], c = 3 * indices[3 * t + 2];
			double e1x = positions[b] - positions[a], e1y = positions[b + 1] - positions[a + 1], e1z = positions[b + 2] - positions[a + 2];
			double e2x = positions[c] - positions[a], e2y = positions[c + 1] - positions[a + 1], e2z = positions[c + 2] - positions[a + 2];
			double nx = e1y * e2z - e1z * e2y, ny = e1z * e2x - e1x * e2z, nz = e1x * e2y - e1y * e2x;
			double length = Math.Sqrt(nx * nx + ny * ny + nz * nz);
			return length > 1e-15 && double.IsFinite(length) ? new Vec3(nx / length, ny / length, nz / length) : new Vec3(0, 0, 1);
		}

		private static Vec3 Vertex(double[] positions, int[] indices, int t, int k) {
			int o = 3 * indices[3 * t + k];
			return new Vec3(positions[o], positions[o + 1], positions[o + 2]);
		}

		/// <summary>The point of triangle t's plane that projects onto chart coordinates (a, b) metres.</summary>
		private static Vec3 Unproject(Chart chart, double[] positions, int[] indices, Vec3 normal, int t, double a, double b) {
			var q = chart.E1 * a + chart.E2 * b;
			var p0 = Vertex(positions, indices, t, 0);
			double lambda = (p0 - q).Dot(normal) / chart.N.Dot(normal);
			return q + chart.N * (double.IsFinite(lambda) ? lambda : 0);
		}

		private static List<Chart> BuildCharts(double[] positions, int[] indices, Vec3[] normals, double texel, CancellationToken cancellationToken,
				Action<long> holding = null) {
			int triangles = normals.Length;
			long owned = 0; // Every owned texel has one of its own in a page, so the pages hold at least these.
			// Edge adjacency: each undirected edge's triangles, in triangle order.
			var edges = new Dictionary<long, List<int>>(Decimator.MixedKey.Instance);
			long EdgeKey(int a, int b) => (long)Math.Min(a, b) << 32 | (uint)Math.Max(a, b);
			for (int t = 0; t < triangles; ++t)
				for (int k = 0; k < 3; ++k) {
					long key = EdgeKey(indices[3 * t + k], indices[3 * t + (k + 1) % 3]);
					if (!edges.TryGetValue(key, out var list)) edges.Add(key, list = new List<int>(2));
					list.Add(t);
				}
			var assigned = new bool[triangles];
			var charts = new List<Chart>();
			var claimed = new HashSet<long>(Decimator.MixedKey.Instance);
			var centres = new List<(int I, int J)>();
			var queue = new Queue<int>();
			var queued = new HashSet<int>();
			for (int seed = 0; seed < triangles; ++seed) {
				if (assigned[seed]) continue;
				cancellationToken.ThrowIfCancellationRequested();
				var n = normals[seed];
				// A plane basis from the axis least aligned with the normal: e1 = normalize(axis x n), e2 = n x e1.
				var axis = Math.Abs(n.X) <= Math.Abs(n.Y) && Math.Abs(n.X) <= Math.Abs(n.Z) ? new Vec3(1, 0, 0) : Math.Abs(n.Y) <= Math.Abs(n.Z) ? new Vec3(0, 1, 0) : new Vec3(0, 0, 1);
				var e1 = Cross(axis, n);
				e1 *= 1 / e1.Length;
				var e2 = Cross(n, e1);
				var chart = new Chart { E1 = e1, E2 = e2, N = n };
				claimed.Clear(); queued.Clear(); queue.Clear();
				queue.Enqueue(seed); queued.Add(seed);
				while (queue.Count > 0) {
					int t = queue.Dequeue();
					if (assigned[t]) continue;
					if (t != seed && normals[t].Dot(n) < ChartCone) continue;
					Centres(chart, positions, indices, t, texel, centres);
					bool fits = true;
					int i0 = chart.I0, j0 = chart.J0, i1 = chart.I1, j1 = chart.J1;
					foreach (var (i, j) in centres) {
						if (claimed.Contains(Key(i, j))) { fits = false; break; }
						i0 = Math.Min(i0, i); i1 = Math.Max(i1, i); j0 = Math.Min(j0, j); j1 = Math.Max(j1, j);
					}
					// The triangle's projected extent counts too, so its texture coordinates stay inside the chart's rectangle.
					var (ti0, tj0, ti1, tj1) = Extent(chart, positions, indices, t, texel);
					i0 = Math.Min(i0, ti0); j0 = Math.Min(j0, tj0); i1 = Math.Max(i1, ti1); j1 = Math.Max(j1, tj1);
					if (fits && t != seed && (i1 - i0 + 1 > MaxChartTexels || j1 - j0 + 1 > MaxChartTexels)) fits = false;
					if (!fits) { queued.Remove(t); continue; }
					assigned[t] = true;
					chart.Triangles.Add(t);
					chart.I0 = i0; chart.J0 = j0; chart.I1 = i1; chart.J1 = j1;
					foreach (var (i, j) in centres) { claimed.Add(Key(i, j)); chart.Texels.Add((i, j, t)); }
					for (int k = 0; k < 3; ++k) {
						foreach (int other in edges[EdgeKey(indices[3 * t + k], indices[3 * t + (k + 1) % 3])])
							if (!assigned[other] && queued.Add(other)) queue.Enqueue(other);
					}
				}
				// A triangle that holds no texel centre takes the texel under its centroid, when it is free.
				var holds = new HashSet<int>();
				foreach (var texelOwned in chart.Texels) holds.Add(texelOwned.Triangle);
				foreach (int t in chart.Triangles) {
					if (holds.Contains(t)) continue;
					var c = (Vertex(positions, indices, t, 0) + Vertex(positions, indices, t, 1) + Vertex(positions, indices, t, 2)) * (1d / 3);
					int i = (int)Math.Floor(c.Dot(chart.E1) / texel), j = (int)Math.Floor(c.Dot(chart.E2) / texel);
					if (!claimed.Add(Key(i, j))) continue;
					chart.Texels.Add((i, j, t));
					chart.I0 = Math.Min(chart.I0, i); chart.I1 = Math.Max(chart.I1, i); chart.J0 = Math.Min(chart.J0, j); chart.J1 = Math.Max(chart.J1, j);
				}
				charts.Add(chart);
				owned += chart.Texels.Count;
				holding?.Invoke(owned);
			}
			return charts;
		}

		private static long Key(int i, int j) => (long)i << 32 | (uint)j;
		private static Vec3 Cross(Vec3 a, Vec3 b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

		/// <summary>The texels the projected triangle touches (its bounding box in texel indices).</summary>
		private static (int I0, int J0, int I1, int J1) Extent(Chart chart, double[] positions, int[] indices, int t, double texel) {
			double minU = double.PositiveInfinity, minV = minU, maxU = double.NegativeInfinity, maxV = maxU;
			for (int k = 0; k < 3; ++k) {
				var p = Vertex(positions, indices, t, k);
				double u = p.Dot(chart.E1) / texel, v = p.Dot(chart.E2) / texel;
				minU = Math.Min(minU, u); maxU = Math.Max(maxU, u); minV = Math.Min(minV, v); maxV = Math.Max(maxV, v);
			}
			return ((int)Math.Floor(minU), (int)Math.Floor(minV), (int)Math.Floor(maxU), (int)Math.Floor(maxV));
		}

		/// <summary>The texel centres the projected triangle holds, by the top-left rule.</summary>
		private static void Centres(Chart chart, double[] positions, int[] indices, int t, double texel, List<(int, int)> centres) {
			centres.Clear();
			Span<double> u = stackalloc double[3], v = stackalloc double[3];
			for (int k = 0; k < 3; ++k) {
				var p = Vertex(positions, indices, t, k);
				u[k] = p.Dot(chart.E1) / texel; v[k] = p.Dot(chart.E2) / texel;
			}
			double area = (u[1] - u[0]) * (v[2] - v[0]) - (u[2] - u[0]) * (v[1] - v[0]);
			if (!(Math.Abs(area) > 1e-12)) return;
			// Counter-clockwise in the chart's plane.
			if (area < 0) { (u[1], u[2]) = (u[2], u[1]); (v[1], v[2]) = (v[2], v[1]); }
			int i0 = (int)Math.Ceiling(Math.Min(u[0], Math.Min(u[1], u[2])) - 0.5), i1 = (int)Math.Floor(Math.Max(u[0], Math.Max(u[1], u[2])) - 0.5);
			int j0 = (int)Math.Ceiling(Math.Min(v[0], Math.Min(v[1], v[2])) - 0.5), j1 = (int)Math.Floor(Math.Max(v[0], Math.Max(v[1], v[2])) - 0.5);
			for (int j = j0; j <= j1; ++j)
				for (int i = i0; i <= i1; ++i) {
					double x = i + 0.5, y = j + 0.5;
					bool inside = true;
					for (int k = 0; k < 3 && inside; ++k) {
						double ax = u[k], ay = v[k], bx = u[(k + 1) % 3], by = v[(k + 1) % 3];
						double e = (bx - ax) * (y - ay) - (by - ay) * (x - ax);
						// Top-left rule for a counter-clockwise triangle with y up: a point on an edge belongs to it only on a left edge (going
						// down) or a top edge (horizontal, going left).
						bool topLeft = by < ay || by == ay && bx < ax;
						inside = e > 0 || e == 0 && topLeft;
					}
					if (inside) centres.Add((i, j));
				}
		}

		/// <summary>
		/// The height of a page of <paramref name="side"/> texels whose charts end at row <paramref name="foot"/> (ADR 0094): the side, halved while the charts
		/// and <see cref="HalvingMargin"/> rows under them fit in half of it. A power of two, so the texture coordinates scale exactly and every mip level
		/// down to the shorter side's last holds the square's texels.
		/// </summary>
		internal static int HeightOf(int side, int foot) {
			int height = side;
			while (foot + HalvingMargin <= height / 2) height /= 2;
			return height;
		}

		/// <summary>The pages as squares, against <paramref name="maxTexels"/> as squares too, so what a bake holds does not depend on <see cref="HeightOf"/>.</summary>
		private static List<(int Width, int Height)> Pack(List<Chart> charts, long maxTexels) {
			var order = new List<int>(charts.Count);
			for (int c = 0; c < charts.Count; ++c) order.Add(c);
			order.Sort((a, b) => {
				int d = charts[b].Height.CompareTo(charts[a].Height);
				if (d == 0) d = charts[b].Width.CompareTo(charts[a].Width);
				return d != 0 ? d : charts[a].Triangles[0].CompareTo(charts[b].Triangles[0]);
			});
			var pages = new List<(int, int)>();
			long texels = 0;
			int next = 0;
			while (next < order.Count) {
				int side = MinPage;
				while (side < MaxPage && Place(charts, order, next, side, pages.Count, dryRun: true) < order.Count) side *= 2;
				texels += (long)side * side;
				if (texels > maxTexels) throw new StructureLimitException($"more than {maxTexels} atlas texels");
				int placed = Place(charts, order, next, side, pages.Count, dryRun: false);
				if (placed == next) throw new InvalidOperationException("A chart is larger than a page.");
				next = placed;
				pages.Add((side, side));
			}
			return pages;
		}

		/// <summary>Shelf-packs charts from <paramref name="start"/> in order into a page of <paramref name="side"/>; returns the first one that did not fit.</summary>
		private static int Place(List<Chart> charts, List<int> order, int start, int side, int page, bool dryRun) {
			int x = 0, y = 0, shelf = 0;
			for (int k = start; k < order.Count; ++k) {
				var chart = charts[order[k]];
				if (chart.Width > side) return k;
				if (x + chart.Width > side) { y += shelf; x = 0; shelf = 0; }
				if (y + chart.Height > side) return k;
				if (!dryRun) { chart.Page = page; chart.X = x; chart.Y = y; }
				x += chart.Width;
				shelf = Math.Max(shelf, chart.Height);
			}
			return order.Count;
		}

		private static AtlasPage Fill(int width, int height, int[] colours, bool[] owned, List<Chart> charts, int page, CancellationToken cancellationToken) {
			var done = (bool[])owned.Clone();
			var queue = new Queue<int>();
			long r = 0, g = 0, b = 0, n = 0;
			foreach (var chart in charts) {
				if (chart.Page != page) continue;
				cancellationToken.ThrowIfCancellationRequested();
				// Breadth first from the chart's owned texels (row-major), within its rectangle.
				int x0 = chart.X, y0 = chart.Y, x1 = chart.X + chart.Width, y1 = chart.Y + chart.Height;
				queue.Clear();
				for (int y = y0; y < y1; ++y)
					for (int x = x0; x < x1; ++x)
						if (owned[y * width + x]) {
							queue.Enqueue(y * width + x);
							int c = colours[y * width + x];
							r += c >> 16 & 255; g += c >> 8 & 255; b += c & 255; ++n;
						}
				while (queue.Count > 0) {
					int at = queue.Dequeue(), ax = at % width, ay = at / width;
					for (int k = 0; k < 4; ++k) {
						int nx = ax + (k == 0 ? 1 : k == 1 ? -1 : 0), ny = ay + (k == 2 ? 1 : k == 3 ? -1 : 0);
						if (nx < x0 || ny < y0 || nx >= x1 || ny >= y1) continue;
						int to = ny * width + nx;
						if (done[to]) continue;
						done[to] = true;
						colours[to] = colours[at];
						queue.Enqueue(to);
					}
				}
			}
			int mean = n == 0 ? 0x808080 : (int)((r + n / 2) / n) << 16 | (int)((g + n / 2) / n) << 8 | (int)((b + n / 2) / n);
			var rgb = new byte[width * height * 3];
			byte[] sun = null;
			for (int i = 0; i < width * height; ++i) {
				int c = done[i] ? colours[i] : mean;
				rgb[3 * i] = (byte)(c >> 16); rgb[3 * i + 1] = (byte)(c >> 8); rgb[3 * i + 2] = (byte)c;
				// The sun share rides in the colour's top byte; a texel no chart uses has none.
				byte share = done[i] ? (byte)((uint)colours[i] >> 24) : (byte)0;
				if (share != 0) (sun ??= new byte[width * height])[i] = share;
			}
			return new AtlasPage(width, height, rgb, sun);
		}
	}
}
