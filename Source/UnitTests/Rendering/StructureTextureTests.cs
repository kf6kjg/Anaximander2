using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using Anaximander.Tiles3D;
using Anaximander.Tiles3D.Structures;
using Chattel.Stratus;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using Anaximander.Geometry;
using UnitTests.Eep;
using UnitTests.Geometry;

namespace UnitTests.Rendering {
	/// <summary>
	/// ADR 0063: the structure atlas and its glTF form, the colour transfer at a leaf and a parent, the lighting of texels by
	/// the one renderer's E2 grade, the 3D shadow traces (structures and terrain onto walls, ground and each other; projectors), point lights in
	/// 3D, determinism, and the void edges a region's own prims are kept whole over.
	/// </summary>
	[TestFixture, Category("Rendering")]
	public class StructureTextureTests {
		private static readonly Guid RegionId = Guid.Parse("5d0c7b3e-8f61-4a2d-9b0e-3c4d5e6f7a8b");

		private static Func<double, double, double> TerrainAt(Terrain terrain) => (x, y) => terrain.GetBlendedHeight(x, y);

		/// <summary>A test bake: its mesh, its geometry and its source index (the projectors' casters).</summary>
		internal sealed record Baked(StructureMesh Mesh, StructureBake.RegionGeometry Geometry, SourceIndex Casters, Neighbourhood Hood = null) {
			public void Deconstruct(out StructureMesh mesh, out StructureBake.RegionGeometry geometry) { mesh = Mesh; geometry = Geometry; }
			/// <summary>The bake's tracer, as production builds it: its grid, its casters, the terrain and its neighbours'.</summary>
			internal ShadowTracer Tracer(Terrain terrain) => new(Geometry.Grid, TerrainAt(terrain), Geometry.Voxel, Casters, Hood);
		}

		/// <summary>The region bake of <paramref name="prims"/> (sources emitted once, a copy kept for the texture), and its geometry.</summary>
		internal static async Task<Baked> BakeAsync(Terrain terrain, IEnumerable<Prim> prims,
				StructureLighting lighting = null, int neighbours = StructureBake.AllNeighbours, Guid? own = null, SculptRenderTests.Assets assets = null,
				(double East, double North) world = default, Neighbourhood hood = null, int level = 0) {
			await using var cache = new TextureCache((assets ?? new SculptRenderTests.Assets()).Read);
			var renderer = new OBBRenderer(Fixtures.Config("."), cache);
			var inputs = hood == null ? prims : StructureBake.Inputs(prims, StructureBake.MaxPrimHeight(terrain),
				neighbours != StructureBake.AllNeighbours ? own : null, hood);
			var sources = await StructureBake.EmitAsync(renderer, terrain, inputs, StructureBake.RegionVoxel, StructureLimits.Production, CancellationToken.None, own,
				ownWhole: neighbours != StructureBake.AllNeighbours, hood);
			var copy = new List<SourceTriangle>(sources.Triangles);
			var geometry = StructureBake.Geometry(sources.Triangles, TerrainAt(terrain), terrain.WaterHeight, level, neighbours, StructureLimits.Production, CancellationToken.None,
				world: world, hood: hood);
			if (geometry == null) return new Baked(null, null, null, hood);
			var index = new SourceIndex(copy, sources.Prims, geometry.Voxel, CancellationToken.None);
			var tracer = new ShadowTracer(geometry.Grid, TerrainAt(terrain), geometry.Voxel, index, hood);
			return new Baked(StructureBake.Texture(geometry, index, lighting?.Bind(tracer), StructureLimits.Production, CancellationToken.None), geometry, index, hood);
		}

		private static async Task<List<SourceTriangle>> SourcesAsync(Terrain terrain, IEnumerable<Prim> prims, SculptRenderTests.Assets assets) {
			await using var cache = new TextureCache(assets.Read);
			var sources = await StructureBake.EmitAsync(new OBBRenderer(Fixtures.Config("."), cache), terrain, prims, CancellationToken.None);
			return sources.Triangles;
		}

		/// <summary>The colour of a mesh at the surface point closest to <paramref name="p"/>.</summary>
		internal sealed class Probe {
			private readonly StructureMesh _mesh;
			private readonly TriangleBvh _bvh;
			private readonly int[] _pages;
			internal Probe(StructureMesh mesh) {
				_mesh = mesh;
				var vertices = new double[mesh.TriangleCount * 9];
				for (int t = 0; t < mesh.TriangleCount; ++t)
					for (int k = 0; k < 3; ++k)
						for (int c = 0; c < 3; ++c) vertices[9 * t + 3 * k + c] = mesh.Positions[3 * mesh.Indices[3 * t + k] + c];
				_bvh = new TriangleBvh(vertices, CancellationToken.None);
				_pages = mesh.Textured ? mesh.TrianglePages() : new int[mesh.TriangleCount];
			}
			/// <summary>The colour of the highest surface under (x, y, top), or null where there is none.</summary>
			internal SKColor? Under(double x, double y, double top) {
				var hits = new List<(double T, int Index, double W0, double W1, double W2)>();
				_bvh.Hits(new Vec3(x, y, top), new Vec3(0, 0, -1), 0, 1000, hits);
				return hits.Count == 0 ? null : At(x, y, top - hits.Min(h => h.T));
			}
			internal SKColor At(double x, double y, double z) {
				int t = _bvh.Closest(new Vec3(x, y, z), out double w0, out double w1, out double w2);
				int rgb = _mesh.ColourAt(t, _pages[t], w0, w1, w2);
				return new SKColor((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
			}
		}

		private static int Difference(SKColor a, SKColor b) => Math.Max(Math.Abs(a.Red - b.Red), Math.Max(Math.Abs(a.Green - b.Green), Math.Abs(a.Blue - b.Blue)));

		// The atlas -------------------------------------------------------------------------------------------------------------------------

		[Test]
		public void AQuadsAtlasHoldsItsOwnedTexelsGuttersAndThePageMean() {
			// A 10 m square at 0.25 m texels: one 40 x 40 chart with 4-texel gutters (48 x 48) on a 64 x 64 page.
			double[] positions = [0, 0, 5, 10, 0, 5, 10, 10, 5, 0, 10, 5];
			int[] indices = [0, 1, 2, 0, 2, 3];
			int owned = 0;
			var mesh = StructureAtlas.Bake(positions, indices, 0.25, 1 << 20, (_, p, n) => {
				Assert.That(n.Z, Is.EqualTo(1).Within(1e-12));
				Assert.That(p.Z, Is.EqualTo(5).Within(1e-9), "each texel's point lies on its triangle");
				++owned;
				return p.X < 5 ? 0xFF0000 : 0x0000FF;
			}, CancellationToken.None);
			Assert.That(owned, Is.EqualTo(1600), "every texel centre of the square is owned once");
			Assert.That(mesh.Pages, Has.Count.EqualTo(1));
			Assert.That((mesh.Pages[0].Width, mesh.Pages[0].Height), Is.EqualTo((64, 64)));
			Assert.That(mesh.Uvs, Has.All.InRange(0.0, 1.0));
			var page = mesh.Pages[0];
			int At(int x, int y) => page.Rgb[3 * (y * 64 + x)] << 16 | page.Rgb[3 * (y * 64 + x) + 1] << 8 | page.Rgb[3 * (y * 64 + x) + 2];
			// The chart's own texels are red then blue; its gutters repeat the nearest owned texel; the rest of the page is the mean.
			var colours = Enumerable.Range(0, 48).SelectMany(y => Enumerable.Range(0, 48).Select(x => At(x, y))).Distinct().ToList();
			Assert.That(colours, Is.EquivalentTo(new[] { 0xFF0000, 0x0000FF }), "gutters copy owned texels: no bleed of another colour");
			Assert.That(At(63, 63), Is.EqualTo(0x800080), "an unused texel is the page's mean of its owned texels");
			// The same input gives the same bytes.
			var again = StructureAtlas.Bake(positions, indices, 0.25, 1 << 20, (_, p, _) => p.X < 5 ? 0xFF0000 : 0x0000FF, CancellationToken.None);
			Assert.That(Glb.WriteStructure(again), Is.EqualTo(Glb.WriteStructure(mesh)));
			Assert.Throws<StructureLimitException>(() => StructureAtlas.Bake(positions, indices, 0.25, 1000, (_, _, _) => 0, CancellationToken.None), "the texel line");
		}

		[Test]
		public void MipLevelsUpToTwoNeverReadAcrossCharts([Values(2.25, 1.75, 0.5, 3.0)] double side) {
			// Charts of odd and even widths, one red (facing up), one blue (facing east), one green (facing north). A viewer's mips
			// are 2 x 2 means; a bilinear read at any vertex's texture coordinates, at levels 0 to 2, takes only its own chart's colour.
			double[] positions = [
				0, 0, 5, side, 0, 5, side, side, 5, 0, side, 5,
				20, 0, 0, 20, side, 0, 20, side, side, 20, 0, side,
				40, 0, 0, 40, 0, side, 40 + side, 0, side, 40 + side, 0, 0,
			];
			int[] indices = [0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7, 8, 9, 10, 8, 10, 11];
			var mesh = StructureAtlas.Bake(positions, indices, 0.25, 1 << 20, (_, _, n) => n.Z > 0.5 ? 0xFF0000 : n.X > 0.5 ? 0x0000FF : 0x00FF00, CancellationToken.None);
			Assert.That(mesh.Pages, Has.Count.EqualTo(1));
			var page = mesh.Pages[0];
			var level = new double[page.Width * page.Height * 3];
			for (int i = 0; i < level.Length; ++i) level[i] = page.Rgb[i];
			int width = page.Width, height = page.Height;
			for (int l = 0; l <= 2; ++l) {
				for (int v = 0; v < mesh.VertexCount; ++v) {
					var p = new Vec3(mesh.Positions[3 * v], mesh.Positions[3 * v + 1], mesh.Positions[3 * v + 2]);
					double expected = p.X < 10 && p.Z == 5 ? 0 : p.X >= 20 && p.X < 30 ? 2 : 1; // the channel that is 255
					double x = mesh.Uvs[2 * v] * width - 0.5, y = mesh.Uvs[2 * v + 1] * height - 0.5;
					int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
					foreach (var (tx, ty) in new[] { (x0, y0), (x0 + 1, y0), (x0, y0 + 1), (x0 + 1, y0 + 1) }) {
						int cx = Math.Clamp(tx, 0, width - 1), cy = Math.Clamp(ty, 0, height - 1);
						for (int k = 0; k < 3; ++k)
							Assert.That(level[3 * (cy * width + cx) + k], Is.EqualTo(k == expected ? 255 : 0), $"level {l}, vertex {v} ({p.X}, {p.Y}, {p.Z}), texel ({cx}, {cy})");
					}
				}
				var next = new double[width / 2 * (height / 2) * 3];
				for (int y = 0; y < height / 2; ++y)
					for (int x = 0; x < width / 2; ++x)
						for (int k = 0; k < 3; ++k)
							next[3 * (y * (width / 2) + x) + k] = (level[3 * (2 * y * width + 2 * x) + k] + level[3 * (2 * y * width + 2 * x + 1) + k]
								+ level[3 * ((2 * y + 1) * width + 2 * x) + k] + level[3 * ((2 * y + 1) * width + 2 * x + 1) + k]) / 4;
				level = next; width /= 2; height /= 2;
			}
		}

		[Test]
		public void ATriangleLargerThanAChartIsSplitWithoutCracks() {
			// Two 400 m triangles sharing an edge: split at edge midpoints in both, so the surface keeps its area and stays closed along the seam.
			double[] positions = [0, 0, 0, 400, 0, 0, 400, 400, 0, 0, 400, 0];
			int[] indices = [0, 1, 2, 0, 2, 3];
			var (p, t) = StructureAtlas.Split(positions, indices, 127.75, CancellationToken.None);
			double area = 0, longest = 0;
			for (int i = 0; i < t.Length; i += 3) {
				var a = new Vec3(p[3 * t[i]], p[3 * t[i] + 1], p[3 * t[i] + 2]);
				var b = new Vec3(p[3 * t[i + 1]], p[3 * t[i + 1] + 1], p[3 * t[i + 1] + 2]);
				var c = new Vec3(p[3 * t[i + 2]], p[3 * t[i + 2] + 1], p[3 * t[i + 2] + 2]);
				var n = new Vec3((b - a).Y * (c - a).Z - (b - a).Z * (c - a).Y, (b - a).Z * (c - a).X - (b - a).X * (c - a).Z, (b - a).X * (c - a).Y - (b - a).Y * (c - a).X);
				Assert.That(n.Z, Is.GreaterThan(0), "the winding is kept");
				area += n.Length / 2;
				longest = Math.Max(longest, Math.Max((b - a).Length, Math.Max((c - b).Length, (a - c).Length)));
			}
			Assert.That(area, Is.EqualTo(160_000).Within(1e-6));
			Assert.That(longest, Is.LessThanOrEqualTo(127.75));
			// Only the outline is open: the open edges add up to the square's perimeter, so no crack opened inside.
			StructureBakeTests.OpenEdges(t);
			var directed = new HashSet<(int, int)>();
			for (int i = 0; i < t.Length; i += 3) for (int k = 0; k < 3; ++k) directed.Add((t[i + k], t[i + (k + 1) % 3]));
			double open = directed.Where(e => !directed.Contains((e.Item2, e.Item1)))
				.Sum(e => Math.Sqrt(Math.Pow(p[3 * e.Item1] - p[3 * e.Item2], 2) + Math.Pow(p[3 * e.Item1 + 1] - p[3 * e.Item2 + 1], 2)));
			Assert.That(open, Is.EqualTo(1600).Within(1e-6));
			var mesh = StructureAtlas.Bake(positions, indices, 0.25, 1L << 26, (_, _, _) => 0x336699, CancellationToken.None);
			Assert.That(mesh.Pages.All(page => page.Width <= StructureAtlas.MaxPage), Is.True);
		}

		[Test]
		public void ATexturedContentRoundTripsThroughItsFileAsRgbPngPages() {
			double[] positions = [0, 0, 5, 10, 0, 5, 10, 10, 5, 0, 10, 5];
			var mesh = StructureAtlas.Bake(positions, [0, 1, 2, 0, 2, 3], 0.25, 1 << 20, (_, p, _) => (int)(p.X * 20) << 16 | (int)(p.Y * 20) << 8 | 77,
				CancellationToken.None);
			byte[] glb = Glb.WriteStructure(mesh);
			var back = Glb.ReadStructure(glb);
			Assert.That(back.Textured, Is.True);
			Assert.That(back.Positions, Is.EqualTo(mesh.Positions).Within(1e-4));
			Assert.That(back.Indices, Is.EqualTo(mesh.Indices));
			Assert.That(back.Uvs, Is.EqualTo(mesh.Uvs).Within(1.0 / 65535));
			Assert.That(back.Pages.Select(p => p.Rgb), Is.EqualTo(mesh.Pages.Select(p => p.Rgb)), "PNG is lossless");
			Assert.That(Glb.WriteStructure(back), Is.EqualTo(glb), "read and written again, the same bytes");
			string json = System.Text.Encoding.UTF8.GetString(glb);
			Assert.That(json, Does.Contain("\"TEXCOORD_0\"").And.Contain("\"KHR_materials_unlit\"").And.Not.Contain("COLOR_0"));
			// The page is 8-bit RGB: IHDR's bit depth 8 and colour type 2.
			int ihdr = IndexOf(glb, "IHDR"u8.ToArray());
			Assert.That((glb[ihdr + 12], glb[ihdr + 13]), Is.EqualTo(((byte)8, (byte)2)));
		}

		private static int IndexOf(byte[] haystack, byte[] needle) {
			for (int i = 0; i + needle.Length <= haystack.Length; ++i)
				if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle)) return i;
			return -1;
		}

		// The colour transfer ---------------------------------------------------------------------------------------------------------------

		[Test]
		public async Task ATexturesBandsSurviveAtTheLeafAndTheParent() {
			var assets = new SculptRenderTests.Assets();
			var texture = assets.Add("textures/asymmetric-repeat.jp2");
			var terrain = Fixtures.Terrain((_, _) => 20);
			var box = StructureBakeTests.Box(new Vector3(100, 100, 24), new Vector3(8, 8, 8));
			Fixtures.Set(box, "Texture", StructureBakeTests.Solid(new Color4(1f, 1f, 1f, 1f), texture.Id).GetBytes());
			var (leaf, _) = await BakeAsync(terrain, [box], assets: assets);
			var parent = StructureBake.BakeParent([new StructureBake.ParentPart(leaf, 0, 0)], 2, CancellationToken.None);
			var sources = await SourcesAsync(terrain, [box], assets);
			var vertices = new double[sources.Count * 9];
			for (int i = 0; i < sources.Count; ++i) {
				var s = sources[i];
				new[] { s.Ax, s.Ay, s.Az, s.Bx, s.By, s.Bz, s.Cx, s.Cy, s.Cz }.CopyTo(vertices, 9 * i);
			}
			var sourceBvh = new TriangleBvh(vertices, CancellationToken.None);
			SKColor Source(double x, double y, double z) {
				int t = sourceBvh.Closest(new Vec3(x, y, z), out double w0, out double w1, out double w2);
				SurfaceLattice.Colour(sources[t], SurfaceLattice.Level(sources[t], 0.25), w0, w1, w2, out int rgb);
				return new SKColor((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
			}
			// The north face (y = 104) and the roof (z = 28), sampled every 0.1 m away from the edges. The texture's bands are half a metre wide
			// (one texture pixel), so a texel's bilinear footprint mixes two at a band's edge: a point misses when a channel of its colour lies
			// more than 16 levels outside the range of the source's colours within one texel of it along the face (a colour the source does not
			// show there: a lost, shifted or bled band). Point-for-point differences are printed for the record.
			var points = new List<(double X, double Y, double Z)>();
			for (double a = 96.55; a < 103.5; a += 0.1)
				for (double b = 0.55; b < 7.5; b += 0.1) { points.Add((a, 104, 20 + b)); points.Add((a, 96 + b, 28)); }
			double MissRate(StructureMesh mesh, double texel, bool strict) {
				var probe = new Probe(mesh);
				return points.Count(p => {
					var at = probe.At(p.X, p.Y, p.Z);
					if (strict) return Difference(at, Source(p.X, p.Y, p.Z)) > 48;
					int[] lo = [255, 255, 255], hi = [0, 0, 0];
					foreach (double da in new[] { -1, -0.5, 0, 0.5, 1 })
						foreach (double db in new[] { -1, -0.5, 0, 0.5, 1 }) {
							var c = p.Z == 28 ? Source(p.X + da * texel, p.Y + db * texel, p.Z) : Source(p.X + da * texel, p.Y, p.Z + db * texel);
							byte[] ch = [c.Red, c.Green, c.Blue];
							for (int k = 0; k < 3; ++k) { lo[k] = Math.Min(lo[k], ch[k]); hi[k] = Math.Max(hi[k], ch[k]); }
						}
					byte[] own = [at.Red, at.Green, at.Blue];
					return Enumerable.Range(0, 3).Any(k => own[k] < lo[k] - 16 || own[k] > hi[k] + 16);
				}) / (double)points.Count;
			}
			double leafMiss = MissRate(leaf, 0.25, false), parentMiss = MissRate(parent, 0.5, false);
			TestContext.Out.WriteLine($"bands: miss rate leaf {leafMiss:P2}, parent {parentMiss:P2}; point for point (48 levels) leaf {MissRate(leaf, 0, true):P1}, "
				+ $"parent {MissRate(parent, 0, true):P1}; leaf {leaf.Pages.Count} page(s) of {leaf.Pages[0].Width} px, parent {parent.Pages[0].Width} px");
			Assert.That(leafMiss, Is.LessThan(0.01), "the leaf shows only the source's colours within its quarter-metre texel");
			Assert.That(parentMiss, Is.LessThan(0.02), "the parent within its half-metre texel");
			// Every band colour the source shows on these faces is somewhere on the leaf (within 8 levels).
			var probeLeaf = new Probe(leaf);
			var sourceColours = points.Select(p => Source(p.X, p.Y, p.Z)).Distinct().ToList();
			var leafColours = points.Select(p => probeLeaf.At(p.X, p.Y, p.Z)).Distinct().ToList();
			Assert.That(sourceColours.All(s => leafColours.Any(c => Difference(c, s) <= 8)), Is.True, "no band is lost");
		}

		// Lighting --------------------------------------------------------------------------------------------------------------------------

		[Test]
		public async Task AnUpwardTexelHasTheToneOfThe2DTileAtThatPoint() {
			var frame = EnvironmentShadowTests.SunAt(55, 30);
			var terrain = Fixtures.Terrain((_, _) => 20);
			var box = StructureBakeTests.Box(new Vector3(128, 128, 24), new Vector3(10, 10, 8), new Color4(0.8f, 0.35f, 0.2f, 1f));
			using var tile = await EnvironmentShadowTests.RenderAsync(frame, terrain, [box]);
			var lighting = new StructureLighting(EnvironmentField.Uniform(frame), SceneLights.None);
			var (mesh, _) = await BakeAsync(terrain, [box], lighting);
			var haze = new Haze(frame);
			var probe = new Probe(mesh);
			foreach (var (x, y) in new[] { (128, 128), (125, 131), (131, 125) }) {
				var texel = probe.At(x + 0.5, y + 0.5, 28);
				var tile2D = tile.Bitmap.GetPixel(x, 255 - y);
				TestContext.Out.WriteLine($"roof at {x},{y}: texel {texel} hazed {haze.Apply(texel)}, 2D {tile2D}");
				Assert.That(Difference(haze.Apply(texel), tile2D), Is.LessThanOrEqualTo(2), "E2 by the same grade; the viewer hazes the content itself");
			}
			// Unlit (environments disabled): the albedo itself.
			var (albedo, _) = await BakeAsync(terrain, [box]);
			Assert.That(new Probe(albedo).At(128.5, 128.5, 28), Is.EqualTo(new SKColor(204, 89, 51)).Or.EqualTo(new SKColor(204, 89, 51)));
		}

		/// <summary>
		/// ADR 0083: a texel whose hit is a PBR face is lit by the PBR model viewed head-on (the transfer carries the material sample), so a
		/// flat roof reads as its 2D pixel does (the 2D tile sees it straight down, which is head-on for a roof; within 4/255, because the 3D texel is graded to bytes and then displayed, where 2D keeps linear light to its display step); the legacy grade would not
		/// (a metal is dark in diffuse and bright in specular). A legacy roof is unchanged. The mirror is allowed 7: it reflects the sky along the texel's own normal, and the bake's surface normals lean a degree or two off the roof's.
		/// </summary>
		[Test]
		public async Task APbrRoofTexelIsLitAsThe2DTileLightsIt() {
			var terrain = Fixtures.Terrain((_, _) => 20);
			var assets = new SculptRenderTests.Assets();
			var materials = new (string Name, string Json)[] {
				("F2 rough gold", PbrScene.Json([0.9f, 0.6f, 0.2f, 1f], 1, 0.5f)),
				("F3 mirror", PbrScene.Json([0.95f, 0.95f, 0.95f, 1f], 1, 0)),
				("F4 blue metal", PbrScene.Json([0.2f, 0.6f, 0.9f, 1f], 0.8f, 0.3f)),
				("F1 rough dielectric", PbrScene.Json([0.3f, 0.6f, 0.25f, 1f], 0, 1)),
				("F7 emissive", PbrScene.Json([0.05f, 0.05f, 0.05f, 1f], 0, 0.9f, emissive: [1, 0.5f, 0])),
			};
			foreach (var frame in new[] { EnvironmentShadowTests.SunAt(55, 30), EnvironmentFrame.Default, TestFrames.Fixed(s => s with { SunRotation = TestFrames.Body(20, 200) }) }) {
				foreach (var (name, json) in materials) {
					var box = PbrScene.Panel(128, 128, PbrScene.Material(assets, json), z: 24, scale: new Vector3(10, 10, 8));
					using var tile = await PbrScene.RenderAsync(assets, frame, [box], terrain: terrain);
					var (mesh, geometry) = await BakeAsync(terrain, [box], new StructureLighting(EnvironmentField.Uniform(frame), SceneLights.None), assets: assets);
					Assert.That(geometry.PbrFaces, Is.Not.Empty, "the kept samples' side table holds the face");
					Assert.That(geometry.Samples.Any(s => s.Pbr > 0), Is.True);
					var haze = new Haze(frame);
					var probe = new Probe(mesh);
					foreach (var (x, y) in new[] { (128, 128), (126, 130), (130, 126), (131, 125) }) {
						var texel = probe.At(x + 0.5, y + 0.5, 28);
						var tile2D = PbrScene.At(tile, x, y);
						TestContext.Out.WriteLine($"{name} at {x},{y}: texel {haze.Apply(texel)}, 2D {tile2D}");
						Assert.That(Difference(haze.Apply(texel), tile2D), Is.LessThanOrEqualTo(name.StartsWith("F3") ? 7 : 4), $"{name} at {x},{y}: texel {haze.Apply(texel)}, 2D {tile2D}");
					}
					if (name.StartsWith("F2") && frame == EnvironmentFrame.Default) {
						// The legacy grade lights the same face differently (diffuse of a metal is nothing; the sun's glint is not there): it is not the PBR model.
						var twin = StructureBakeTests.Box(new Vector3(128, 128, 24), new Vector3(10, 10, 8), new Color4(0.9f, 0.6f, 0.2f, 1f));
						var (legacy, legacyGeometry) = await BakeAsync(terrain, [twin], new StructureLighting(EnvironmentField.Uniform(frame), SceneLights.None));
						Assert.That(legacyGeometry.PbrFaces, Is.Empty);
						Assert.That(Difference(new Probe(legacy).At(128.5, 128.5, 28), probe.At(128.5, 128.5, 28)), Is.GreaterThan(20), "PBR metal against its legacy twin");
					}
				}
			}
		}

		/// <summary>A mesh asset of an upright prism with <paramref name="sides"/> sides round the unit cube's axis, closed at both ends, with no normals, each side's own (hard) or the round shape's (smooth).</summary>
		internal static Guid Drum(SculptRenderTests.Assets assets, int sides, bool? smooth, double turn = 0) {
			var points = new List<(int, int, int)>(); var normals = new List<(int, int, int)>(); var indices = new List<int>();
			static int Code(double c) => (int)Math.Round((c + 1) / 2 * 65535);
			void Add(double angle, double radius, double z, double nx, double ny, double nz) {
				points.Add((Code(radius * Math.Cos(angle)), Code(radius * Math.Sin(angle)), Code(z)));
				normals.Add((Code(nx), Code(ny), Code(nz)));
			}
			for (int i = 0; i < sides; ++i) {
				double a = turn + 2 * Math.PI * i / sides, b = turn + 2 * Math.PI * (i + 1) / sides, middle = (a + b) / 2;
				double na = smooth == true ? a : middle, nb = smooth == true ? b : middle;
				int at = points.Count;
				foreach (var (angle, normal, z) in new[] { (a, na, -1d), (b, nb, -1d), (b, nb, 1d), (a, na, 1d) }) Add(angle, 1, z, Math.Cos(normal), Math.Sin(normal), 0);
				indices.AddRange([at, at + 1, at + 2, at, at + 2, at + 3]);
				foreach (int end in new[] { -1, 1 }) {
					at = points.Count;
					Add(0, 0, end, 0, 0, end); Add(end > 0 ? a : b, 1, end, 0, 0, end); Add(end > 0 ? b : a, 1, end, 0, 0, end);
					indices.AddRange([at, at + 1, at + 2]);
				}
			}
			return assets.Add(MeshTestAssets.Asset([MeshTestAssets.Face(points, indices, normals: smooth == null ? null : normals)]), 49).Id;
		}

		[Test]
		public async Task ARoundMeshIsLitByItsOwnNormalsAsOneCurveNotAsItsFacets() {
			// A drum of 12 sides, stretched to an oval (so its normals turn by the inverse of its scale) and turned: seen as the smooth oval all round.
			var frame = EnvironmentShadowTests.SunAt(30, 200);
			var terrain = Fixtures.Terrain((_, _) => 20);
			var assets = new SculptRenderTests.Assets();
			var scale = new Vector3(20, 14, 12);
			const float turned = 0.6f;
			var lighting = new StructureLighting(EnvironmentField.Uniform(frame), SceneLights.None);
			async Task<Probe> Of(bool smooth) => new((await BakeAsync(terrain, [MeshRenderTests.MeshPrim(Drum(assets, 12, smooth), 0, new Vector3(128, 128, 25), scale,
				Quaternion.CreateFromAxisAngle(Vector3.UnitZ, turned), StructureBakeTests.Solid(new Color4(0.6f, 0.6f, 0.6f, 1f)))], lighting, assets: assets)).Mesh);
			var round = await Of(true); var faceted = await Of(false);
			var grade = new LightGrade(frame, SceneLights.None); var display = new DisplayStep(frame);
			int worst = 0, worstFaceted = 0, lit = 0;
			var sun = grade.Sky.Direction;
			for (int i = 0; i < 180; ++i) {
				double angle = 2 * Math.PI * i / 180, x = scale.X / 2 * Math.Cos(angle), y = scale.Y / 2 * Math.Sin(angle), nx = Math.Cos(angle) / scale.X, ny = Math.Sin(angle) / scale.Y;
				double cos = Math.Cos(turned), sin = Math.Sin(turned), length = Math.Sqrt(nx * nx + ny * ny);
				(x, y) = (x * cos - y * sin, x * sin + y * cos);
				var normal = new Vec3((nx * cos - ny * sin) / length, (nx * sin + ny * cos) / length, 0);
				if (!(normal.Dot(sun) > 0.25)) continue; // the side in the light
				++lit;
				var shown = grade.Shade(new SKColor(153, 153, 153), new SurfacePoint(128 + x, 128 + y, 25, normal, false));
				int expected = display.Apply(shown.Red << 16 | shown.Green << 8 | shown.Blue);
				var colour = new SKColor((byte)(expected >> 16), (byte)(expected >> 8), (byte)expected);
				worst = Math.Max(worst, Difference(round.At(128 + x, 128 + y, 25), colour));
				worstFaceted = Math.Max(worstFaceted, Difference(faceted.At(128 + x, 128 + y, 25), colour));
			}
			TestContext.Out.WriteLine($"{lit} points in the light: off the smooth oval by at most {worst}, with the sides' own normals by {worstFaceted}");
			Assert.That(lit, Is.GreaterThan(40));
			Assert.That(worst, Is.LessThanOrEqualTo(6), "lit as the smooth oval");
			Assert.That(worstFaceted, Is.GreaterThan(2 * worst), "and not as its sides are");
		}

		[Test]
		public async Task AMeshWithTheNormalsOfItsOwnFlatFacesIsBakedToTheSameBytesAsWithout() {
			var frame = EnvironmentShadowTests.SunAt(30, 200);
			var terrain = Fixtures.Terrain((_, _) => 20);
			var assets = new SculptRenderTests.Assets();
			async Task<byte[]> Of(bool? smooth) => Glb.WriteStructure((await BakeAsync(terrain, [MeshRenderTests.MeshPrim(Drum(assets, 4, smooth, Math.PI / 4), 0, new Vector3(128, 128, 25), new Vector3(20, 14, 12),
				Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.3f))], new StructureLighting(EnvironmentField.Uniform(frame), SceneLights.None), assets: assets)).Mesh);
			Assert.That(await Of(false), Is.EqualTo(await Of(null)));
		}

		[Test]
		public void ASmoothNormalTurnsIntoTheBakedFacesOwnAsTheyDisagree() {
			var up = new Vec3(0, 0, 1);
			Vec3 Tilted(double degrees) => new(Math.Sin(degrees * Math.PI / 180), 0, Math.Cos(degrees * Math.PI / 180));
			Assert.That(SmoothNormals.Shading(Tilted(89), up).Dot(Tilted(89)), Is.EqualTo(1).Within(1e-12), "the asset's own up to a right angle");
			Assert.That(SmoothNormals.Shading(Tilted(120), up).Dot(up), Is.EqualTo(1).Within(1e-9), "at 120 degrees, the face's");
			Assert.That(SmoothNormals.Shading(Tilted(180), up), Is.EqualTo(up), "and never away from it");
			for (int i = 0; i < 180; ++i)
				Assert.That(SmoothNormals.Shading(Tilted(i), up).Dot(SmoothNormals.Shading(Tilted(i + 1), up)), Is.GreaterThan(Math.Cos(10 * Math.PI / 180)), "without a step");
			Assert.That(System.Runtime.CompilerServices.Unsafe.SizeOf<SourceTriangle>(), Is.LessThanOrEqualTo(StructureLimits.BytesPerSourceTriangle), "a source is counted at its size");
		}

		[Test]
		public void AKeptSampleIsNoLargerThanItWasBeforeThePbrSideTable() {
			// The side table's index lives in the padding the record already had (float x 3, int, bool = 20 bytes with its alignment).
			Assert.That(System.Runtime.CompilerServices.Unsafe.SizeOf<StructureBake.Sample>(), Is.LessThanOrEqualTo(20));
			Assert.That(System.Runtime.CompilerServices.Unsafe.SizeOf<SourceTriangle>(), Is.LessThanOrEqualTo(StructureLimits.BytesPerSourceTriangle));
		}

		[Test]
		public async Task FullbrightFacesAreBakedUnshaded() {
			var frame = TestFrames.Moonlit(0.15);
			var terrain = Fixtures.Terrain((_, _) => 20);
			var bright = EnvironmentLightTests.Box(100, 100, 24, new Color4(0.2f, 0.8f, 0.2f, 1f), size: 8, fullbright: true);
			Fixtures.Set(bright, "Scale", new Vector3(8, 8, 8));
			var dull = EnvironmentLightTests.Box(140, 100, 24, new Color4(0.2f, 0.8f, 0.2f, 1f), size: 8);
			Fixtures.Set(dull, "Scale", new Vector3(8, 8, 8));
			var (mesh, _) = await BakeAsync(terrain, [bright, dull], new StructureLighting(EnvironmentField.Uniform(frame), SceneLights.None));
			var probe = new Probe(mesh);
			Assert.That(Difference(probe.At(100, 104, 24), new SKColor(51, 204, 51)), Is.LessThanOrEqualTo(1), "fullbright keeps its albedo at night");
			Assert.That(probe.At(140, 104, 24).Green, Is.LessThan(120), "an ordinary face is dark at night");
		}

		[Test]
		public void AParcelFrameBeyondTheShadowDirectionsIsLitWithoutCastShadows() {
			// Six parcel skies with six suns: the field keeps four shadow directions, and frames 4 to 6 cast none (as in 2D), found on the dev grid.
			var claims = Enumerable.Range(0, 6).Select(i => new ParcelClaim(new Guid($"00000000-0000-0000-0000-{i + 1:D12}"),
				UnitTests.Eep.ParcelFieldTests.Bitmap((x, _) => x / 10 == i), () => TestFrames.Fixed(sky => sky with { SunRotation = TestFrames.Body(20, i * 50) }))).ToArray();
			var field = EnvironmentField.Build(EnvironmentFrame.Default, claims, _ => { });
			Assume.That(field.ShadowGroupOf(field.FrameOfCell(55, 25)), Is.EqualTo(-1));
			var terrain = Fixtures.Terrain((_, _) => 20);
			var shade = new StructureLighting(field, SceneLights.None).Bind(new ShadowTracer(null, TerrainAt(terrain), 0.25));
			var p = new Vec3(220, 100, 30);
			var up = new Vec3(0, 0, 1);
			var expected = new LightGrade(field.Frames[field.FrameOfCell(55, 25)], SceneLights.None).Shade(new SKColor(0xB0, 0xB0, 0xB0),
				new SurfacePoint(p.X, p.Y, p.Z, up, false));
			Assert.That(shade(0xB0B0B0, false, p, up), Is.EqualTo(expected.Red << 16 | expected.Green << 8 | expected.Blue));
		}

		[Test]
		public void APointLightFallsOffIn3DAsTheGradeSaysAndLightsOnlyFacesTowardIt() {
			var frame = TestFrames.Moonlit(0.15);
			var lights = SceneLights.Create([new SceneLight(100, 100, 25, new Vec3(1, 0.9, 0.8), 20, 0.5)]);
			var terrain = Fixtures.Terrain((_, _) => 20);
			var shade = new StructureLighting(EnvironmentField.Uniform(frame), lights).Bind(new ShadowTracer(null, TerrainAt(terrain), 0.25));
			var grade = new LightGrade(frame, lights);
			var dark = new LightGrade(frame, SceneLights.None);
			const int grey = 0xB0B0B0;
			var albedo = new SKColor(0xB0, 0xB0, 0xB0);
			var toward = new Vec3(-1, 0, 0);
			int previous = int.MaxValue;
			foreach (double x in new[] { 102.0, 106, 110, 115, 119 }) {
				var p = new Vec3(x, 100, 25);
				int lit = shade(grey, false, p, toward);
				var expected = grade.Shade(albedo, new SurfacePoint(p.X, p.Y, p.Z, toward, false));
				Assert.That(lit, Is.EqualTo(expected.Red << 16 | expected.Green << 8 | expected.Blue), "the 2D code's light, at the texel's 3D point and normal");
				Assert.That(lit >> 16 & 255, Is.LessThan(previous), $"falls off with distance ({x} m)");
				previous = lit >> 16 & 255;
			}
			// A face turned away from the light gets none of it; beyond its radius there is none either.
			var away = dark.Shade(albedo, new SurfacePoint(106, 100, 25, new Vec3(1, 0, 0), false));
			Assert.That(shade(grey, false, new Vec3(106, 100, 25), new Vec3(1, 0, 0)), Is.EqualTo(away.Red << 16 | away.Green << 8 | away.Blue));
			var far = dark.Shade(albedo, new SurfacePoint(130, 100, 25, toward, false));
			Assert.That(shade(grey, false, new Vec3(130, 100, 25), toward), Is.EqualTo(far.Red << 16 | far.Green << 8 | far.Blue));
		}

		// Shadow traces ---------------------------------------------------------------------------------------------------------------------

		private static Vec3 ToLight(double elevation, double azimuthFromEast) {
			double e = elevation * Math.PI / 180, a = azimuthFromEast * Math.PI / 180;
			return new Vec3(Math.Cos(e) * Math.Cos(a), Math.Cos(e) * Math.Sin(a), Math.Sin(e));
		}

		[Test]
		public async Task AnOverhangShadesTheWallUnderIt() {
			var terrain = Fixtures.Terrain((_, _) => 20);
			// A 2 m thick wall from x 99 to 101 and an eave 1 m thick over x 101..105 at its top (29..30 m).
			var wall = StructureBakeTests.Box(new Vector3(100, 100, 25), new Vector3(2, 20, 10));
			var eave = StructureBakeTests.Box(new Vector3(103, 100, 29.5f), new Vector3(4, 20, 1));
			var (_, geometry) = await BakeAsync(terrain, [wall, eave]);
			var tracer = new ShadowTracer(geometry.Grid, TerrainAt(terrain), geometry.Voxel).ForStructures();
			var sun = ToLight(60, 0);
			var east = new Vec3(1, 0, 0);
			Assert.That(tracer.SunVisibility(new Vec3(101, 100, 27), east, sun), Is.Zero, "under the eave");
			Assert.That(tracer.SunVisibility(new Vec3(101, 100, 21), east, sun), Is.EqualTo(1), "low enough for the sun to pass the eave's edge");
			Assert.That(tracer.SunVisibility(new Vec3(103, 100, 30), new Vec3(0, 0, 1), sun), Is.EqualTo(1), "the eave's own top is not shadowed by itself");
			Assert.That(tracer.SunVisibility(new Vec3(99, 100, 25), new Vec3(-1, 0, 0), sun), Is.EqualTo(1), "a face turned from the sun is not traced");
		}

		[TestCase(40)]
		[TestCase(110)]
		public async Task TheHighestRoofOfARegionIsWholeSoTheBuildingUnderItIsSolid(double middle) {
			// Rounding puts some points of a level top a hair over the region's highest corner; dropped, they let the outside in and the box was hollow.
			var terrain = Fixtures.Terrain((_, _) => 20);
			foreach (var size in new[] { new Vector3(40, 18, 10), new Vector3(40.3f, 18.1f, 10.1f), new Vector3(7.7f, 31.3f, 5.3f) }) {
				var (_, geometry) = await BakeAsync(terrain, [StructureBakeTests.Box(new Vector3(128, 128, (float)middle), size)]);
				var (x, y, z) = geometry.Grid.VoxelOf(128, 128, middle);
				Assert.That(geometry.Grid.IsSolid(x, y, z), Is.True, $"closed: {size}");
				double top = (float)middle + size.Z / 2;
				int open = 0;
				for (double u = 128 - size.X / 2 + 0.3; u < 128 + size.X / 2 - 0.3; u += 0.25)
					for (double w = 128 - size.Y / 2 + 0.3; w < 128 + size.Y / 2 - 0.3; w += 0.25) {
						var (i, j, k) = geometry.Grid.VoxelOf(u, w, top - 0.02);
						if (!geometry.Grid.IsSolid(i, j, k)) ++open;
					}
				Assert.That(open, Is.Zero, $"no hole in the roof: {size}");
			}
		}

		[Test]
		public async Task AStructureShadesTheGroundOfTheDrape() {
			var terrain = Fixtures.Terrain((_, _) => 20);
			var tower = StructureBakeTests.Box(new Vector3(100, 100, 25), new Vector3(4, 4, 10));
			var (_, geometry) = await BakeAsync(terrain, [tower]);
			var sun = ToLight(45, 0);
			ISunShadow drape = new ShadowTracer(geometry.Grid, TerrainAt(terrain), geometry.Voxel).Sun(sun, 256, 256);
			Assert.That(drape.TracesFromBed, Is.True);
			double At(int x, int y) => drape.Occlusion(x, 255 - y, 20);
			Assert.That(At(95, 100), Is.EqualTo(1), "west of the tower, the sun in the east");
			Assert.That(At(91, 100), Is.EqualTo(1), "within its shadow's length (10 m at 45 degrees)");
			Assert.That(At(85, 100), Is.Zero, "past it");
			Assert.That(At(105, 100), Is.Zero, "on the sunny side");
			Assert.That(At(95, 106), Is.Zero, "beside it");
			// Without structures the drape is shadowed by the terrain alone.
			Assert.That(new ShadowTracer(null, TerrainAt(terrain), 0.25).Sun(sun, 256, 256).Occlusion(95, 155, 20), Is.Zero);
		}

		[Test]
		public async Task TheGroundShadesAStructure() {
			// A terrain ridge 15 m high over x 120..124 with a box west of it; the sun low in the east.
			var ridge = Fixtures.Terrain((x, _) => x is >= 120 and <= 124 ? 35 : 20);
			var flat = Fixtures.Terrain((_, _) => 20);
			var box = StructureBakeTests.Box(new Vector3(110, 100, 25), new Vector3(4, 4, 10));
			var sun = ToLight(20, 0);
			var face = new Vec3(112, 100, 22);
			var (_, behind) = await BakeAsync(ridge, [box]);
			Assert.That(new ShadowTracer(behind.Grid, TerrainAt(ridge), 0.25).ForStructures().SunVisibility(face, new Vec3(1, 0, 0), sun), Is.Zero);
			var (_, open) = await BakeAsync(flat, [box]);
			Assert.That(new ShadowTracer(open.Grid, TerrainAt(flat), 0.25).ForStructures().SunVisibility(face, new Vec3(1, 0, 0), sun), Is.EqualTo(1));
		}

		[Test]
		public async Task AProjectorsShadowFallsOnAWall() {
			var terrain = Fixtures.Terrain((_, _) => 20);
			var wall = StructureBakeTests.Box(new Vector3(111, 100, 25), new Vector3(2, 20, 10));
			var blocker = StructureBakeTests.Box(new Vector3(100, 100, 25), new Vector3(1, 1, 1));
			var baked = await BakeAsync(terrain, [wall, blocker]);
			var projector = Projector.Create(new Vec3(90, 100, 25), new Vec3(0, -1, 0), new Vec3(0, 0, 1), new Vec3(1, 0, 0), new Vec3(0.5, 0.5, 0.5),
				new LightImageParams(Guid.Empty, 1.0f, 0, 0), 40);
			var tracer = baked.Tracer(terrain).ForStructures();
			var west = new Vec3(-1, 0, 0);
			Assert.That(tracer.ProjectorVisibility(projector, new Vec3(110, 100, 25), west), Is.Zero, "behind the blocker");
			Assert.That(tracer.ProjectorVisibility(projector, new Vec3(110, 104, 25), west), Is.EqualTo(1), "beside its shadow");
			Assert.That(tracer.ProjectorShadowOf(projector).Visibility(new Vec3(110, 100, 25), west), Is.Zero, "through the renderer's interface");
		}

		[Test]
		public async Task ALitBakeIsDeterministic() {
			var frame = EnvironmentShadowTests.SunAt(40, 120);
			var terrain = Fixtures.Terrain((x, y) => 20 + 0.02 * x);
			var prims = new[] {
				StructureBakeTests.Box(new Vector3(100, 100, 25), new Vector3(2, 20, 10)),
				StructureBakeTests.Box(new Vector3(103, 100, 29.5f), new Vector3(4, 20, 1), new Color4(0.2f, 0.4f, 0.9f, 1f)),
			};
			var lights = SceneLights.Create([new SceneLight(106, 100, 24, new Vec3(1, 0.8, 0.5), 12, 0.6)]);
			var (one, _) = await BakeAsync(terrain, prims, new StructureLighting(EnvironmentField.Uniform(frame), lights));
			var (two, _) = await BakeAsync(terrain, prims, new StructureLighting(EnvironmentField.Uniform(frame), lights));
			Assert.That(Glb.WriteStructure(two), Is.EqualTo(Glb.WriteStructure(one)));
			var parentOne = StructureBake.BakeParent([new StructureBake.ParentPart(one, 0, 0)], 2, CancellationToken.None);
			var parentTwo = StructureBake.BakeParent([new StructureBake.ParentPart(two, 0, 0)], 2, CancellationToken.None);
			Assert.That(Glb.WriteStructure(parentTwo), Is.EqualTo(Glb.WriteStructure(parentOne)));
		}

		// The production bake: drape and structures together ------------------------------------------------------------------------------

		[Test]
		public async Task TheDrapeTakesTheStructuresShadowsAndBothAreReusedTogether() {
			var terrain = Fixtures.Terrain((_, _) => 20);
			var prims = new[] { Own(StructureBakeTests.Box(new Vector3(100, 100, 25), new Vector3(4, 4, 10)), RegionId) };
			var field = EnvironmentField.Uniform(EnvironmentShadowTests.SunAt(45, 0));
			var folder = Directory.CreateTempSubdirectory("anax-3d-");
			var processed = Directory.CreateTempSubdirectory("anax-processed-");
			try {
				using var store = ProcessedRegionStore.TryOpen(processed.FullName, _ => { });
				await using var cache = new TextureCache((_, _) => Task.FromResult<StratusAsset>(null));
				var renderer = new OBBRenderer(Fixtures.Config("."), cache) { DrawWaterSurface = false };
				var baker = new RegionStructureBaker(renderer, store, TimeSpan.FromMinutes(5), drapeSize: 64);
				var output = new RegionTilesetOutput(folder.FullName, 1, 64);
				var bake = await baker.BakeRegionAsync(RegionId, 0, 0, terrain, prims, StructureBake.AllNeighbours, new Vector2(0, 0), field, [],
					output.IsPublishedStructure, output.IsPublishedTerrain, CancellationToken.None);
				Assert.That(bake.Drape, Is.Not.Null);
				Assert.That(bake.Structure.Mesh, Is.Not.Null);
				// Pixel c of a 64-pixel drape is at 255c/63 m: the tower's shadow (the sun in the east at 45 degrees) falls west of it.
				SKColor At(DirectBitmap drape, double x, double y) => drape.Bitmap.GetPixel((int)Math.Round(x * 63 / 255), 63 - (int)Math.Round(y * 63 / 255));
				using (var plain = new DirectBitmap(64, 64)) {
					await renderer.RenderDrapeAsync(terrain, new Vector2(0, 0), plain, CancellationToken.None, field, []);
					Assert.That(At(bake.Drape, 93, 100).Red, Is.LessThan(At(plain, 93, 100).Red - 10), "shadowed by the tower (ADR 0063)");
					Assert.That(At(bake.Drape, 60, 100), Is.EqualTo(At(plain, 60, 100)), "the ground away from it is as before");
				}
				using (bake.Drape) output.StageRegion(0, 0, bake.Terrain, bake.Drape.Bitmap, bake.Structure, CancellationToken.None);
				output.Commit(new HashSet<(int, int)> { (0, 0) }, true, true, null, CancellationToken.None);
				var first = output.Current[new NodeKey(1, 0, 0)];
				var again = await baker.BakeRegionAsync(RegionId, 0, 0, terrain, prims, StructureBake.AllNeighbours, new Vector2(0, 0), field, [],
					output.IsPublishedStructure, output.IsPublishedTerrain, CancellationToken.None);
				Assert.That(again.Drape, Is.Null, "reused: no drape drawn");
				Assert.That((again.Structure.Reused, again.Structure.ReusedName, again.Structure.ReusedTerrain), Is.EqualTo((true, first.Structure, first.Name)));
				Assert.That(baker.Baked, Is.EqualTo(1));
				output.BeginUpdate();
				output.StageRegion(0, 0, again.Terrain, null, again.Structure, CancellationToken.None);
				output.Commit(new HashSet<(int, int)> { (0, 0) }, true, true, null, CancellationToken.None);
				Assert.That(output.Current[new NodeKey(1, 0, 0)], Is.EqualTo(first), "the same contents and heights");
				// Another sun is another drape and other light: baked again.
				var night = await baker.BakeRegionAsync(RegionId, 0, 0, terrain, prims, StructureBake.AllNeighbours, new Vector2(0, 0),
					EnvironmentField.Uniform(TestFrames.Moonlit(0.15)), [], output.IsPublishedStructure, output.IsPublishedTerrain, CancellationToken.None);
				using (night.Drape) Assert.That(night.Structure.Reused, Is.False);
			}
			finally { folder.Delete(true); processed.Delete(true); }
		}

		// Void edges ------------------------------------------------------------------------------------------------------------------------

		internal static Prim Own(Prim prim, Guid region) { Fixtures.Set(prim, "RegionId", (Guid?)region); return prim; }

		[Test]
		public async Task AnObjectOverAVoidEdgeIsWholeAndOverANeighbourIsClippedToMeetItsHalf() {
			var terrain = Fixtures.Terrain((_, _) => 20);
			var other = Guid.NewGuid();
			// A box from 250 to 262 m east, the region's own.
			Prim Straddling(Vector3 at) => Own(StructureBakeTests.Box(at, new Vector3(12, 6, 8)), RegionId);
			var (whole, _) = await BakeAsync(terrain, [Straddling(new Vector3(256, 100, 24))], neighbours: 0, own: RegionId);
			var xs = Enumerable.Range(0, whole.VertexCount).Select(v => whole.Positions[3 * v]).ToList();
			Assert.That(xs.Max(), Is.EqualTo(262).Within(0.4), "kept whole over the void");
			Assert.That(StructureBakeTests.OpenEdges(whole.Indices) > 0, Is.True);
			int east = StructureBake.NeighbourBit(1, 0);
			var (clipped, _) = await BakeAsync(terrain, [Straddling(new Vector3(256, 100, 24))], neighbours: east, own: RegionId);
			Assert.That(Enumerable.Range(0, clipped.VertexCount).Max(v => clipped.Positions[3 * v]), Is.LessThanOrEqualTo(256 + 1e-9), "clipped at the neighbour");
			// The neighbour bakes the other half from the same prim (offset into its frame, another region's): it starts at its west edge and its
			// edge vertices are the same.
			var (half, _) = await BakeAsync(terrain, [Straddling(new Vector3(0, 100, 24))], neighbours: StructureBake.NeighbourBit(-1, 0), own: other);
			Assert.That(Enumerable.Range(0, half.VertexCount).Min(v => half.Positions[3 * v]), Is.GreaterThanOrEqualTo(-1e-9));
			// Both halves end on the edge plane and cover the same cross-section (east-west the box's 12 m, as one). Vertex for vertex the two
			// rims differ, as they do between ADR 0060's own halves (support and decimation are not symmetric across the cut).
			(double MinY, double MaxY, double MinZ, double MaxZ, double MinX, double MaxX) Bounds(StructureMesh mesh) {
				var v = Enumerable.Range(0, mesh.VertexCount).Select(i => (X: mesh.Positions[3 * i], Y: mesh.Positions[3 * i + 1], Z: mesh.Positions[3 * i + 2])).ToList();
				return (v.Min(p => p.Y), v.Max(p => p.Y), v.Min(p => p.Z), v.Max(p => p.Z), v.Min(p => p.X), v.Max(p => p.X));
			}
			var (a, b) = (Bounds(clipped), Bounds(half));
			Assert.That(a.MaxX, Is.EqualTo(256));
			Assert.That(b.MinX, Is.EqualTo(0));
			Assert.That((b.MinY, b.MaxY, b.MinZ, b.MaxZ), Is.EqualTo((a.MinY, a.MaxY, a.MinZ, a.MaxZ)).Within(0.26));
			Assert.That(a.MaxX - a.MinX + b.MaxX - b.MinX, Is.EqualTo(whole.Positions.Where((_, i) => i % 3 == 0).Max() - whole.Positions.Where((_, i) => i % 3 == 0).Min()).Within(0.26));
			// Over the void the neighbour does not draw another region's prim: only its owner does.
			var (none, _) = await BakeAsync(terrain, [Straddling(new Vector3(0, 100, 24))], neighbours: 0, own: other);
			Assert.That(Enumerable.Range(0, none.VertexCount).Min(v => none.Positions[3 * v]), Is.GreaterThanOrEqualTo(-1e-9));
			// A corner: void east and north-east, a neighbour north: the box at the north-east corner keeps its east part only.
			int north = StructureBake.NeighbourBit(0, 1);
			var (corner, _) = await BakeAsync(terrain, [Straddling(new Vector3(256, 256, 24))], neighbours: north, own: RegionId);
			var points = Enumerable.Range(0, corner.VertexCount).Select(v => (X: corner.Positions[3 * v], Y: corner.Positions[3 * v + 1])).ToList();
			Assert.That(points.Max(p => p.X), Is.GreaterThan(259));
			Assert.That(points.Where(p => p.X < 256 - 1e-9).Max(p => p.Y), Is.LessThanOrEqualTo(256 + 1e-9), "clipped where the north neighbour is");
		}

		[Test]
		public async Task ANeighbourThatAppearsChangesTheKeyAndTheBakeClips() {
			var terrain = Fixtures.Terrain((_, _) => 20);
			var prims = new[] { Own(StructureBakeTests.Box(new Vector3(256, 100, 24), new Vector3(12, 6, 8)), RegionId) };
			int east = StructureBake.NeighbourBit(1, 0);
			Assert.That(RegionStructureBaker.StructuresKey(RegionId, 0, 0, terrain, prims, 0),
				Is.Not.EqualTo(RegionStructureBaker.StructuresKey(RegionId, 0, 0, terrain, prims, east)));
			var directory = Directory.CreateTempSubdirectory("anax-processed-");
			try {
				using var store = ProcessedRegionStore.TryOpen(directory.FullName, _ => { });
				await using var cache = new TextureCache((_, _) => Task.FromResult<StratusAsset>(null));
				var baker = new RegionStructureBaker(new OBBRenderer(Fixtures.Config("."), cache), store, TimeSpan.FromMinutes(5));
				var first = await baker.BakeAsync(RegionId, 0, 0, terrain, prims, _ => true, CancellationToken.None, neighbours: 0);
				Assert.That(first.Mesh, Is.Not.Null);
				first.Record(null, "1-0-0-structure-0123456789abcdef.glb", CancellationToken.None);
				var again = await baker.BakeAsync(RegionId, 0, 0, terrain, prims, _ => true, CancellationToken.None, neighbours: 0);
				Assert.That(again.Reused, Is.True, "nothing changed");
				var appeared = await baker.BakeAsync(RegionId, 0, 0, terrain, prims, _ => true, CancellationToken.None, neighbours: east);
				Assert.That(appeared.Reused, Is.False, "a neighbour appeared east");
				Assert.That(Enumerable.Range(0, appeared.Mesh.VertexCount).Max(v => appeared.Mesh.Positions[3 * v]), Is.LessThanOrEqualTo(256 + 1e-9));
				Assert.That(baker.Baked, Is.EqualTo(2));
			}
			finally { directory.Delete(true); }
		}

		[Test]
		public void ABoxIsFittedToItsContentsAndHoldsItsDescendants() {
			// A terrain-only node's box is its square; a region whose structure reaches 30 m west and 3 m north over the void has a
			// box that holds it, and so has its parent; nothing is grown by a constant.
			var nodes = new Dictionary<NodeKey, TileEntry> {
				[new NodeKey(1, 0, 0)] = new TileEntry("1-0-0-0123456789abcdef.glb", 20, 30, Reach: new Extent(-30, 0, 256, 259)),
				[new NodeKey(1, 1, 0)] = new TileEntry("1-1-0-0123456789abcdef.glb", 20, 30),
				[new NodeKey(2, 0, 0)] = new TileEntry("2-0-0-0123456789abcdef.glb", 20, 30),
			};
			using var document = System.Text.Json.JsonDocument.Parse(Tileset.Write(nodes, 2));
			var top = document.RootElement.GetProperty("root").GetProperty("children")[0];
			double[] Box(System.Text.Json.JsonElement node) => node.GetProperty("boundingVolume").GetProperty("box").EnumerateArray().Select(v => v.GetDouble()).ToArray();
			var west = Box(top.GetProperty("children")[0]);
			var east = Box(top.GetProperty("children")[1]);
			var parent = Box(top);
			Assert.That((west[0] - west[3], west[0] + west[3], west[1] - west[7], west[1] + west[7]), Is.EqualTo((-30d, 256d, 0d, 259d)));
			Assert.That((east[0] - east[3], east[0] + east[3], east[1] - east[7], east[1] + east[7]), Is.EqualTo((0d, 256d, 0d, 256d)), "its square, no overhang");
			Assert.That((parent[0] - parent[3], parent[0] + parent[3], parent[1] - parent[7], parent[1] + parent[7]), Is.EqualTo((-30d, 512d, 0d, 512d)));
			// Read back, the extent is the box's.
			var read = Tileset.Read(Tileset.Write(nodes, 2));
			Assert.That(read[new NodeKey(1, 0, 0)].Reach, Is.EqualTo(new Extent(-30, 0, 256, 259)));
			Assert.That(read[new NodeKey(1, 1, 0)].Reach, Is.Null);
		}
	
		// Fixes after review -------------------------------------------------------------------------------------------------------------------

		private static Vec3 Unit(double x, double y, double z) { double l = Math.Sqrt(x * x + y * y + z * z); return new Vec3(x / l, y / l, z / l); }

		[Test]
		public async Task ATraceFromBrickBoundariesWithTinyComponentsEnds() {
			// A 256-pixel drape starts every ray on whole metres, so on voxel and brick boundaries; a sun straight up with components of
			// +-1e-8 and -0 once re-floored a brick back and forth for ever. Every trace ends, and gives the right answer.
			var terrain = Fixtures.Terrain((_, _) => 20);
			var baked = await BakeAsync(terrain, [StructureBakeTests.Box(new Vector3(100, 100, 25), new Vector3(4, 4, 10))]);
			var tracer = baked.Tracer(terrain);
			foreach (var sun in new[] { Unit(-1e-8, -0.0, 1), Unit(1e-8, -1e-8, 1), Unit(-0.0, 1e-8, 1), Unit(-1e-8, -1e-8, 1), new Vec3(-0.0, -0.0, 1) }) {
				var drape = tracer.Sun(sun, 256, 256);
				double[] occlusion = new double[256 * 256];
				var trace = Task.Run(() => { for (int y = 0; y < 256; ++y) for (int x = 0; x < 256; ++x) occlusion[y * 256 + x] = drape.Occlusion(x, y, 20); });
				Assert.That(trace.Wait(TimeSpan.FromSeconds(120)), Is.True, $"every trace toward {sun} ends");
				Assert.That(occlusion[(255 - 100) * 256 + 100], Is.EqualTo(1), "under the tower");
				Assert.That(occlusion[(255 - 100) * 256 + 60], Is.Zero, "in the open");
				Assert.That(occlusion.Count(o => o == 1), Is.EqualTo(25).Within(16), "the tower's 4 x 4 m footprint and its edges");
				// From the structure's own faces too (the leading skip), on whole metres.
				var structures = tracer.ForStructures();
				for (int z = 21; z <= 30; ++z) {
					Assert.That(structures.SunVisibility(new Vec3(102, 100, z), new Vec3(1, 0, 0), Unit(1e-8, -0.0, 1)), Is.EqualTo(1));
					Assert.That(structures.SunVisibility(new Vec3(100, 100, 30), new Vec3(0, 0, 1), sun), Is.EqualTo(1), "the roof sees the sun");
				}
			}
		}

		[Test]
		public async Task AProjectorStraightAboveAWholeMetreReceiverIsTraced() {
			// A segment with no horizontal component, from a whole-metre receiver.
			var terrain = Fixtures.Terrain((_, _) => 20);
			var down = Projector.Create(new Vec3(100, 100, 40), new Vec3(1, 0, 0), new Vec3(0, 1, 0), new Vec3(0, 0, -1), new Vec3(0.5, 0.5, 0.5),
				new LightImageParams(Guid.Empty, 1.0f, 0, 0), 40);
			var up = new Vec3(0, 0, 1);
			var open = await BakeAsync(terrain, [StructureBakeTests.Box(new Vector3(150, 150, 25), new Vector3(2, 2, 2))]);
			var blocked = await BakeAsync(terrain, [StructureBakeTests.Box(new Vector3(100, 100, 30), new Vector3(2, 2, 1))]);
			Assert.That(open.Tracer(terrain).Projector(down).Visibility(new Vec3(100, 100, 20), up), Is.EqualTo(1), "nothing between");
			Assert.That(blocked.Tracer(terrain).Projector(down).Visibility(new Vec3(100, 100, 20), up), Is.Zero, "the slab between");
			Assert.That(blocked.Tracer(terrain).Projector(down).Visibility(new Vec3(104, 100, 20), up), Is.EqualTo(1), "beside the slab");
		}

		[Test]
		public async Task TheDeadlineStopsALongTrace() {
			// The drape's passes check the deadline at every pixel column, so a long trace cannot outlive it.
			var terrain = Fixtures.Terrain((x, y) => 20 + 10 * Math.Sin(x / 9.0) * Math.Cos(y / 7.0));
			var baked = await BakeAsync(terrain, [StructureBakeTests.Box(new Vector3(100, 100, 30), new Vector3(40, 40, 20))]);
			await using var cache = new TextureCache((_, _) => Task.FromResult<StratusAsset>(null));
			var renderer = new OBBRenderer(Fixtures.Config("."), cache) { DrawWaterSurface = false };
			var field = EnvironmentField.Uniform(EnvironmentShadowTests.SunAt(3, 10));
			using var drape = new DirectBitmap(1024, 1024);
			using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
			var clock = System.Diagnostics.Stopwatch.StartNew();
			Assert.That(async () => await renderer.RenderDrapeAsync(terrain, new Vector2(0, 0), drape, deadline.Token, field, [], baked.Tracer(terrain)),
				Throws.InstanceOf<OperationCanceledException>());
			Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)));
		}

		[Test]
		public async Task TheDrapesProjectorShadowsStartOnTheMeshOnSlopedGround() {
			// A 64-pixel drape's pixel c is draped at 255c/63 m, not at its pixel centre; traced from there, sloped ground is never
			// shadowed by itself, a structure away from the light changes nothing, and a wall in the light shades the drape.
			var terrain = Fixtures.Terrain((x, y) => 20 + 0.6 * x + 0.1 * y);
			var field = EnvironmentField.Uniform(TestFrames.PitchBlack());
			// Near the west edge, where a pixel's centre is farthest from its draped sample. The ground under the projector is at 34 m; the
			// projector stands 22 m above it, within its 30 m reach (radius 20).
			var light = new PrimLight(Guid.NewGuid(), new Vector3(20, 20, 56), default, null,
				UnitTests.Geometry.ExtraParamsLightImageTests.ProjectorBlob(Guid.Parse("00000000-0000-4000-8000-00000000dead"), 1.5f, 100, 0, radius: 20),
				Quaternion.Identity, new Vector3(0.5f, 0.5f, 0.1f));
			await using var cache = ProjectorRenderTests.Cache();
			var renderer = new OBBRenderer(EnvironmentScene.Config(), cache) { DrawWaterSurface = false };
			async Task<SKColor[]> Drape(IDrapeShadows traced) {
				using var bitmap = new DirectBitmap(64, 64);
				await renderer.RenderDrapeAsync(terrain, new Vector2(0, 0), bitmap, CancellationToken.None, field, [light], traced);
				return Enumerable.Range(0, 64 * 64).Select(i => bitmap.Bitmap.GetPixel(i % 64, i / 64)).ToArray();
			}
			var none = await Drape(new ShadowTracer(null, (_, _) => -1000, 0.25));
			var ground = await Drape(new ShadowTracer(null, TerrainAt(terrain), 0.25));
			Assert.That(none.Count(c => c.Red > 8), Is.GreaterThan(15), "the projector lights the drape");
			Assert.That(ground, Is.EqualTo(none), "the ground does not shadow itself");
			// The terrain is tested from the receiver itself, so a coarse bake's voxel neither lifts it nor shadows it.
			Assert.That(await Drape(new ShadowTracer(null, TerrainAt(terrain), 8)), Is.EqualTo(none), "nor at a coarse bake's voxel");
			var away = await BakeAsync(terrain, [StructureBakeTests.Box(new Vector3(200, 220, 165), new Vector3(4, 4, 6))]);
			Assert.That(await Drape(away.Tracer(terrain)), Is.EqualTo(none), "a structure out of the light changes nothing");
			var wall = await BakeAsync(terrain, [StructureBakeTests.Box(new Vector3(20, 20, 48), new Vector3(6, 6, 1))]);
			var shaded = await Drape(wall.Tracer(terrain));
			int darker = Enumerable.Range(0, none.Length).Count(i => shaded[i].Red + 6 < none[i].Red);
			Assert.That(darker, Is.GreaterThan(4), "a slab between the projector and the ground shades it");
			Assert.That(Enumerable.Range(0, none.Length).All(i => shaded[i].Red <= none[i].Red), Is.True);
		}

		[Test]
		public void TheProjectorsCastersFollowTheShadowMapsRules() {
			// ADR 0047: a caster must face the projector, lie past its shadow near plane and not be its own prim's.
			var flat = new Func<double, double, double>((_, _) => 20);
			var owner = Guid.NewGuid();
			var projector = Projector.Create(new Vec3(100, 100, 40), new Vec3(1, 0, 0), new Vec3(0, 1, 0), new Vec3(0, 0, -1), new Vec3(0.5, 0.5, 0.5),
				new LightImageParams(Guid.Empty, 1.0f, 0, 0), 40, owner);
			const int grey = 0x808080;
			// A horizontal square at height z, facing up (toward the projector) or down.
			List<SourceTriangle> Square(double z, bool upward) {
				var a = (98.0, 98.0); var b = (102.0, 98.0); var c = (102.0, 102.0); var d = (98.0, 102.0);
				SourceTriangle T((double, double) p, (double, double) q, (double, double) r) => upward
					? new SourceTriangle(p.Item1, p.Item2, z, q.Item1, q.Item2, z, r.Item1, r.Item2, z, grey, grey, grey)
					: new SourceTriangle(p.Item1, p.Item2, z, r.Item1, r.Item2, z, q.Item1, q.Item2, z, grey, grey, grey);
				return [T(a, b, c), T(a, c, d)];
			}
			double Visibility(List<SourceTriangle> casters, Guid prim) {
				var index = new SourceIndex(casters, [(0, prim)], 0.25, CancellationToken.None);
				return new ShadowTracer(null, flat, 0.25, index).ProjectorVisibility(projector, new Vec3(100, 100, 20), new Vec3(0, 0, 1));
			}
			var other = Guid.NewGuid();
			Assert.That(Visibility(Square(30, upward: true), other), Is.Zero, "facing the projector: casts");
			Assert.That(Visibility(Square(30, upward: false), other), Is.EqualTo(1), "facing away: culled, as the viewer's shadow pass culls back faces");
			Assert.That(Visibility(Square(30, upward: true), owner), Is.EqualTo(1), "the projector's own prim");
			// The origin is 0.21 m above the prim's centre and the near plane 0.46 m below the origin: 0.26 m below the centre does not cast.
			Assert.That(projector.Origin.Z - projector.Near, Is.EqualTo(39.75).Within(0.01));
			Assert.That(Visibility(Square(39.8, upward: true), other), Is.EqualTo(1), "before the shadow near plane");
			Assert.That(Visibility(Square(39.7, upward: true), other), Is.Zero, "past it");
		}

		[Test]
		public void TheVoidHasNoGroundAndARayIsTestedAcrossTheWholeSquare() {
			// No terrain outside the region square (owner, 2026-12-14: the void has no sea floor), and a ray that starts over
			// the void is still tested where it crosses the square.
			var tracer = new ShadowTracer(null, (_, _) => 20, 0.25);
			var east = Unit(Math.Cos(5 * Math.PI / 180), 0, Math.Sin(5 * Math.PI / 180));
			var west = Unit(-east.X, 0, east.Z);
			Assert.That(tracer.SunBlocked(new Vec3(-20, 100, 15), east), Is.True, "over the void, below the ground ahead");
			Assert.That(tracer.SunBlocked(new Vec3(-20, 100, 15), west), Is.False, "away from the square: no sea floor");
			Assert.That(tracer.SunBlocked(new Vec3(276, 100, 5), west), Is.True);
			Assert.That(tracer.SunBlocked(new Vec3(100, 100, 21), east), Is.False);
		}

		/// <summary>The rim of a mesh on the plane x = <paramref name="x"/>: its edges lying on it, as (y, z) pairs in a fixed order.</summary>
		private static List<((double, double), (double, double))> Rim(StructureMesh mesh, double x) {
			var edges = new SortedSet<((double, double), (double, double))>();
			for (int t = 0; t < mesh.TriangleCount; ++t)
				for (int k = 0; k < 3; ++k) {
					int a = mesh.Indices[3 * t + k], b = mesh.Indices[3 * t + (k + 1) % 3];
					if (mesh.Positions[3 * a] != x || mesh.Positions[3 * b] != x) continue;
					var p = (mesh.Positions[3 * a + 1], mesh.Positions[3 * a + 2]);
					var q = (mesh.Positions[3 * b + 1], mesh.Positions[3 * b + 2]);
					edges.Add(p.CompareTo(q) < 0 ? (p, q) : (q, p));
				}
			return edges.ToList();
		}

		/// <summary>The (y, z) of every vertex on the plane x = <paramref name="x"/> that a triangle uses, sorted.</summary>
		internal static List<(double, double)> RimVertices(StructureMesh mesh, double x) {
			var set = new SortedSet<(double, double)>();
			foreach (int v in mesh.Indices)
				if (mesh.Positions[3 * v] == x) set.Add((mesh.Positions[3 * v + 1], mesh.Positions[3 * v + 2]));
			return set.ToList();
		}

		[Test]
		public async Task TwoNeighboursMeetOnTheSameRimAndSoDoTheirParents() {
			// Regions at grid x 1 and 2 bake the same prims (each in its own frame, the other region's in the other) and cut them at
			// their shared edge: the rims are the same edges, bit for bit. The last box runs 11 m into the west region and 6 m into the east one,
			// so the west region's grid holds all of it (its inside is enclosed) and the east one's 8 m margin cuts it open (its inside is
			// exterior): the solid near the edge must not depend on that.
			var west = Guid.NewGuid();
			var terrainWest = Fixtures.Terrain((x, y) => 20 + 0.01 * x);
			var terrainEast = Fixtures.Terrain((x, y) => 23 - 0.02 * y);
			Prim[] Prims(float offset) => [
				Own(StructureBakeTests.Box(new Vector3(256 + offset, 100, 26), new Vector3(6, 4, 10)), west),
				Own(StructureBakeTests.Box(new Vector3(255 + offset, 103, 24), new Vector3(3, 3, 3)), west),
				Own(StructureBakeTests.Box(new Vector3(257.5f + offset, 96, 31), new Vector3(2, 6, 2)), RegionId),
				Own(StructureBakeTests.Box(new Vector3(253.5f + offset, 140, 27), new Vector3(17, 6, 8)), west),
			];
			var a = await BakeAsync(terrainWest, Prims(0), own: west, world: (256, 0));
			var b = await BakeAsync(terrainEast, Prims(-256), own: RegionId, world: (512, 0));
			var rimA = Rim(a.Mesh, 256);
			var rimB = Rim(b.Mesh, 0);
			Assert.That(rimA, Has.Count.GreaterThan(10));
			Assert.That(rimB, Is.EqualTo(rimA));
			Assert.That(RimVertices(b.Mesh, 0), Is.EqualTo(RimVertices(a.Mesh, 256)), "and so are the vertices on it");
			// Parents at zoom 2: (2,0,0) holds the west region in its east half, (2,2,0) the east one in its west half.
			var parentWest = StructureBake.BakeParent([new StructureBake.ParentPart(a.Mesh, 256, 0)], 2, CancellationToken.None);
			var parentEast = StructureBake.BakeParent([new StructureBake.ParentPart(b.Mesh, 0, 0)], 2, CancellationToken.None);
			// The parents keep their rims on the shared plane, bit for bit (owner).
			Assert.That(OpenRim(parentWest, 512), Is.Not.Empty);
			Assert.That(OpenRim(parentEast, 0), Is.EqualTo(OpenRim(parentWest, 512)));
			Assert.That(RimVertices(parentEast, 0), Is.EqualTo(RimVertices(parentWest, 512)));
		}

		/// <summary>The open rim of a mesh on the plane x = <paramref name="x"/>: its edges used once (welded by position) lying on it, as (y, z)
		/// pairs in a fixed order.</summary>
		internal static List<((double, double), (double, double))> OpenRim(StructureMesh mesh, double x) =>
			[.. UnpairedEdges(mesh).Where(e => e.A.X == x && e.B.X == x)
				.Select(e => { var p = (e.A.Y, e.A.Z); var q = (e.B.Y, e.B.Z); return p.CompareTo(q) < 0 ? (p, q) : (q, p); })
				.Order()];

		/// <summary>The neighbourhood of a region at grid (x, 0) with one neighbour at dx = <paramref name="dx"/>.</summary>
		internal static Neighbourhood Hood(Guid own, Terrain terrain, Guid other, Terrain neighbour, int dx) =>
			new Neighbourhood(own, terrain.GetBlendedHeight, terrain.WaterHeight, terrain.TerrainHeightMin)
				.Add(dx, 0, other, neighbour.GetBlendedHeight, neighbour.WaterHeight, neighbour.TerrainHeightMin);

		[Test]
		public async Task NeighboursOwnTheFacesInTheirSharedPlaneAlikeAndTheirOpenRimsAreBitIdentical() {
			// Owner decision: a face lying exactly in the shared plane stays with the region that owns the object that made it,
			// whichever side its solid is on; both neighbours decide every face alike from each prim's owner, and the altitude rule over each
			// square is that square's region's, so a straddling object above its owner's line is left out by both (the lab case).
			var west = Guid.NewGuid();
			var terrainWest = Fixtures.Terrain((x, y) => 20 + 0.01 * x);
			Fixtures.Set(terrainWest, "TerrainHeightMin", -230d);
			var terrainEast = Fixtures.Terrain((x, y) => 23 - 0.02 * y);
			Prim[] Prims(float offset) => [
				// Straddling, each region's own.
				Own(StructureBakeTests.Box(new Vector3(256 + offset, 40, 26), new Vector3(6, 4, 10)), west),
				Own(StructureBakeTests.Box(new Vector3(257.5f + offset, 60, 28), new Vector3(9, 6, 2)), RegionId),
				// A face exactly in the plane on the east side: the east region's box, and the west region's.
				Own(StructureBakeTests.Box(new Vector3(258 + offset, 100, 26), new Vector3(4, 4, 6)), RegionId),
				Own(StructureBakeTests.Box(new Vector3(258 + offset, 140, 26), new Vector3(4, 4, 6)), west),
				// Straddling, above the west region's altitude line (26 m) and below the east region's (256 m): the west region's.
				Own(StructureBakeTests.Box(new Vector3(255 + offset, 200, 30), new Vector3(6, 4, 4)), west),
			];
			// Regions at grid x 3 and 4: their zoom-2 parents (2,2,0) and (2,4,0) and zoom-3 parents (3,0,0) and (3,4,0) meet on the same plane.
			var a = await BakeAsync(terrainWest, Prims(0), own: west, world: (768, 0), hood: Hood(west, terrainWest, RegionId, terrainEast, 1));
			var b = await BakeAsync(terrainEast, Prims(-256), own: RegionId, world: (1024, 0), hood: Hood(RegionId, terrainEast, west, terrainWest, -1));
			var rimA = OpenRim(a.Mesh, 256);
			Assert.That(rimA, Has.Count.GreaterThan(10));
			Assert.That(OpenRim(b.Mesh, 0), Is.EqualTo(rimA));
			// The parents keep the rim on their border, bit for bit, at every level (owner: no skirts).
			var west2 = StructureBake.BakeParent([new StructureBake.ParentPart(a.Mesh, 256, 0)], 2, CancellationToken.None);
			var east2 = StructureBake.BakeParent([new StructureBake.ParentPart(b.Mesh, 0, 0)], 2, CancellationToken.None);
			Assert.That(OpenRim(west2, 512), Has.Count.GreaterThan(4));
			Assert.That(OpenRim(east2, 0), Is.EqualTo(OpenRim(west2, 512)), "zoom 2");
			var west3 = StructureBake.BakeParent([new StructureBake.ParentPart(west2, 512, 0)], 3, CancellationToken.None);
			var east3 = StructureBake.BakeParent([new StructureBake.ParentPart(east2, 0, 0)], 3, CancellationToken.None);
			Assert.That(OpenRim(west3, 1024), Has.Count.GreaterThan(2));
			Assert.That(OpenRim(east3, 0), Is.EqualTo(OpenRim(west3, 1024)), "zoom 3");
			// Whether a mesh has a triangle lying in the plane x = plane within 2 m of y.
			bool InPlane(StructureMesh mesh, double plane, double y) => Enumerable.Range(0, mesh.TriangleCount).Any(t =>
				Enumerable.Range(0, 3).All(k => mesh.Positions[3 * mesh.Indices[3 * t + k]] == plane)
				&& Math.Abs(Enumerable.Range(0, 3).Average(k => mesh.Positions[3 * mesh.Indices[3 * t + k] + 1]) - y) < 2);
			Assert.That((InPlane(a.Mesh, 256, 140), InPlane(b.Mesh, 0, 140)), Is.EqualTo((true, false)), "the west region's face in the plane is the west region's");
			Assert.That((InPlane(a.Mesh, 256, 100), InPlane(b.Mesh, 0, 100)), Is.EqualTo((false, true)), "the east region's face in the plane is the east region's");
			Assert.That(Enumerable.Range(0, a.Mesh.VertexCount).Max(v => a.Mesh.Positions[3 * v + 2]), Is.LessThan(31.5), "above its owner's line: left out");
			Assert.That(Enumerable.Range(0, b.Mesh.VertexCount).Max(v => b.Mesh.Positions[3 * v + 2]), Is.LessThan(31.5), "by both");
		}

		[TestCase(0.1, 30.0)]
		[TestCase(0.1, 30.3)]
		[TestCase(0.4, 30.1)]
		[TestCase(0.8, 30.6)]
		[TestCase(1.6, 31.2)]
		public async Task AThinSlabAcrossARegionEdgeMeetsItselfUpToTheGrandparents(double thickness, double height) {
			// Grandparent seam: a slab thinner than a parent's cell, across the shared edge of two regions at grid x 7 and 8, whose
			// parents at zooms 2, 3 and 4 meet on the same plane (x = 2048). At the level where the slab's two sides cluster into a pair, its
			// border edges are used twice, so they are no rim at the next level, and the next level's border cluster there has no rim member:
			// its position must still not depend on how often each position occurs (an atlas splits vertices at its chart seams), or the
			// sibling nodes would place the slab's border vertices differently. The multiplicity itself is tested with a split vertex in
			// NeighbouringParentsGiveTheirSharedEdgeVerticesIdenticalPositions; these slabs happen not to need it.
			var west = Guid.NewGuid();
			var flat = Fixtures.Terrain((_, _) => 20);
			Prim[] Prims(float offset) => [Own(StructureBakeTests.Box(new Vector3(256 + offset, 100, (float)height), new Vector3(24, 12, (float)thickness)), west)];
			var a = await BakeAsync(flat, Prims(0), own: west, world: (1792, 0), hood: Hood(west, flat, RegionId, flat, 1));
			var b = await BakeAsync(flat, Prims(-256), own: RegionId, world: (2048, 0), hood: Hood(RegionId, flat, west, flat, -1));
			// The distinct positions (north, up) of a mesh's vertices on the line x = plane.
			static List<(double, double)> OnLine(StructureMesh mesh, double plane) => [.. Enumerable.Range(0, mesh.VertexCount)
				.Where(v => mesh.Positions[3 * v] == plane).Select(v => (mesh.Positions[3 * v + 1], mesh.Positions[3 * v + 2])).Distinct().Order()];
			Assert.That(OnLine(a.Mesh, 256), Is.Not.Empty);
			Assert.That(OnLine(b.Mesh, 0), Is.EqualTo(OnLine(a.Mesh, 256)), "the regions");
			Assert.That(OpenRim(b.Mesh, 0), Is.EqualTo(OpenRim(a.Mesh, 256)));
			StructureMesh westNode = a.Mesh, eastNode = b.Mesh;
			double westEdge = 256;
			for (int zoom = 2; zoom <= 4; ++zoom) {
				double size = 256d * (1 << (zoom - 1));
				westNode = StructureBake.BakeParent([new StructureBake.ParentPart(westNode, size - westEdge, 0)], zoom, CancellationToken.None);
				eastNode = StructureBake.BakeParent([new StructureBake.ParentPart(eastNode, 0, 0)], zoom, CancellationToken.None);
				westEdge = size;
				Assert.That(OnLine(westNode, size), Is.Not.Empty, $"zoom {zoom}");
				Assert.That(OnLine(eastNode, 0), Is.EqualTo(OnLine(westNode, size)), $"zoom {zoom}: the border vertices");
				// The rims are bit-identical up to the grandparents (zoom 3). Above them they can differ (the 0.8 m slab at zoom 4: 3 open edges
				// in the west, 5 in the east) while the border positions stay identical: where two sheets' rows merge on the border into reversed
				// pairs, whether a border edge is used an odd number of times depends on which interior cells their apexes fall in, and the 2 m
				// cells split them differently on the two sides (a known limit, ADR 0063).
				if (zoom <= 3) Assert.That(OpenRim(eastNode, 0), Is.EqualTo(OpenRim(westNode, size)), $"zoom {zoom}: the open rim");
			}
		}

		[TestCase(0.25, 2, 3)]
		[TestCase(2.0, 2, 3)]
		[TestCase(8.0, 2, 3)]
		[TestCase(0.25, 73, 400)]
		[TestCase(8.0, 73, 400)]
		public void ATerrainShadowOnTheDrapeIsAsLongAsTheHeightShadowsAtAnyBakeVoxel(double voxel, double degrees, double rise) {
			// The drape's receivers meet the terrain at their own height, as the 2D height shadow asks them, so a coarsened bake's
			// voxel does not cut voxel / tan(elevation) metres off a terrain shadow: a flat-topped mesa 3 m high under a sun 2 degrees up in the
			// west casts 3 / tan(2 deg), about 86 m, eastward over flat ground. And the terrain's reach is horizontal, as the 2D one's: a mesa
			// 400 m high under a sun 73 degrees up casts about 121 m, which a reach of 256 m along the ray (75 m across) cut short.
			var terrain = Fixtures.Terrain((x, y) => 20 + Math.Clamp(6 - Math.Max(Math.Abs(x - 40), Math.Abs(y - 128)), 0, 3) * rise / 3);
			double elevation = degrees * Math.PI / 180;
			var toLight = new Vec3(-Math.Cos(elevation), 0, Math.Sin(elevation));
			var heights = new float[256 * 256];
			for (int row = 0; row < 256; ++row)
				for (int column = 0; column < 256; ++column) heights[row * 256 + column] = (float)terrain.GetBlendedHeight(column, 255 - row);
			var flat = HeightShadow.Cast(heights, 256, 256, toLight);
			var traced = new ShadowTracer(null, TerrainAt(terrain), voxel).Sun(toLight, 256, 256);
			int row128 = 255 - 128;
			int Last(Func<int, double> occlusion) => Enumerable.Range(0, 256).Last(x => occlusion(x) > 0);
			int last2d = Last(x => flat.Occlusion(x, row128, terrain.GetBlendedHeight(x, 128)));
			int last3d = Last(x => traced.Occlusion(x, row128, terrain.GetBlendedHeight(x, 128)));
			Assert.That(last2d, Is.InRange(43 + rise / Math.Tan(elevation) - 1, 43 + rise / Math.Tan(elevation) + 1), "the 2D shadow's length");
			Assert.That(last3d, Is.InRange(last2d - 1, last2d + 1), "the traced shadow ends where the 2D one does");
			// The shadow is unbroken from the mesa's east rim to its end, and the slope and top facing the light are not shadowed by themselves.
			Assert.That(Enumerable.Range(44, last3d - 43).All(x => traced.Occlusion(x, row128, terrain.GetBlendedHeight(x, 128)) > 0), Is.True);
			Assert.That(Enumerable.Range(0, 44).All(x => traced.Occlusion(x, row128, terrain.GetBlendedHeight(x, 128)) == 0), Is.True);
		}

		[TestCase(3)]
		[TestCase(5)]
		public async Task AStructuresShadowOnTheDrapeOfACoarseBakeStartsAtMostAQuarterMetreUp(int level) {
			// In a coarsened bake (2 m or 8 m voxels) the drape still meets the structure solid from at most 0.25 m above the ground
			// (DrapeLift), so a box's shadow under a low sun ends where the ray from there grazes the solid's top east edge; lifted the whole
			// voxel, it would end voxel / tan(elevation) sooner (11 m at 2 m, 45 m at 8 m, under a 10 degree sun).
			var terrain = Fixtures.Terrain((_, _) => 20);
			var baked = await BakeAsync(terrain, [StructureBakeTests.Box(new Vector3(100, 128, 24), new Vector3(8, 8, 8))], level: level);
			var grid = baked.Geometry.Grid;
			double v = grid.Voxel;
			Assert.That(v, Is.EqualTo(StructureBake.RegionVoxel * (1 << level)));
			// The farthest a solid voxel of the row through y = 128 throws a ray from 0.25 m above the ground: from its top east corner.
			double elevation = 10 * Math.PI / 180, tangent = Math.Tan(elevation);
			int j = (int)Math.Floor((128 - grid.OriginY) / v);
			double expected = double.NegativeInfinity, top = double.NegativeInfinity;
			for (int i = 0; i < grid.SizeX; ++i)
				for (int k = 0; k < grid.SizeZ; ++k)
					if (grid.IsSolid(i, j, k)) {
						top = Math.Max(top, grid.Z0 + (k + 1) * v);
						expected = Math.Max(expected, grid.OriginX + (i + 1) * v + (grid.Z0 + (k + 1) * v - (20 + StructureBake.RegionVoxel)) / tangent);
					}
			Assert.That(top, Is.GreaterThan(27), "the box is solid in the grid");
			var sun = baked.Tracer(terrain).Sun(new Vec3(-Math.Cos(elevation), 0, Math.Sin(elevation)), 256, 256);
			int last = Enumerable.Range(0, 256).Last(x => sun.Occlusion(x, 255 - 128, 20) > 0);
			Assert.That(last, Is.InRange(expected - 1, expected + 1), "the shadow ends where a ray from 0.25 m up grazes the solid");
		}

		[Test]
		public void ATerrainCasterMoreThan256MetresAwayAcrossCastsNothing() {
			// The sun's terrain reach is 256 m measured horizontally, as the 2D height field's. A neighbour's 200 m cliff 296 m east
			// of a receiver, under a sun 10 degrees up in the east, would shade it with no reach (it needs 52 m); it does not, while a receiver
			// 246 m from the cliff is shaded.
			var flat = Fixtures.Terrain((_, _) => 20);
			var cliff = Fixtures.Terrain((x, _) => x < 240 ? 20 : 220);
			var hood = Hood(RegionId, flat, Guid.NewGuid(), cliff, 1);
			double elevation = 10 * Math.PI / 180;
			var sun = new ShadowTracer(null, TerrainAt(flat), 0.25, hood: hood).Sun(new Vec3(Math.Cos(elevation), 0, Math.Sin(elevation)), 256, 256);
			Assert.That(sun.Occlusion(250, 255 - 128, 20), Is.EqualTo(1), "246 m from the cliff's foot: shaded");
			Assert.That(sun.Occlusion(200, 255 - 128, 20), Is.EqualTo(0), "296 m: beyond the reach");
		}

		[Test]
		public void ATerrainRidgeShadesAProjectorsDrapeReceiverAsTheTerrainCasterDoesAtACoarseVoxel() {
			// A drape receiver meets the terrain on its way to a projector from its own height, as the 2D TerrainCaster does. A 3 m
			// ridge between the receiver and a projector 4 m up shades it at any bake voxel; lifted the voxel along its normal (the D2 code), an
			// 8 m bake's receiver would see over the ridge.
			var terrain = Fixtures.Terrain((x, _) => x == 100 ? 23 : 20);
			var projector = Projector.Create(new Vec3(80, 128, 24), new Vec3(1, 0, 0), new Vec3(0, 1, 0), new Vec3(0, 0, -1), new Vec3(0.5, 0.5, 0.5),
				new LightImageParams(Guid.Empty, 1.0f, 0, 0), 60, Guid.NewGuid());
			var receiver = new Vec3(110, 128, 20);
			Assert.That(new TerrainCaster(TerrainAt(terrain)).Blocks(receiver, projector.Origin), Is.True, "2D: shaded");
			foreach (double voxel in new[] { 0.25, 2, 8 })
				Assert.That(new ShadowTracer(null, TerrainAt(terrain), voxel).Projector(projector).Visibility(receiver, new Vec3(0, 0, 1)), Is.EqualTo(0),
					$"3D at a {voxel} m voxel: shaded");
			// A receiver past the ridge's shadow is lit (the projector's light reaches over the ridge there).
			Assert.That(new ShadowTracer(null, TerrainAt(terrain), 8).Projector(projector).Visibility(new Vec3(220, 128, 20), new Vec3(0, 0, 1)), Is.EqualTo(1));
		}

		[Test]
		public void ANeighboursTerrainCastsAndTheVoidDoesNot() {
			// Owner decision: no terrain outside the region square only where no neighbour exists; a neighbour's terrain casts.
			var flat = Fixtures.Terrain((_, _) => 20);
			var hill = Fixtures.Terrain((x, _) => x < 40 ? 60 : 20);
			var hood = Hood(RegionId, flat, Guid.NewGuid(), hill, 1);
			var toEast = Unit(Math.Cos(10 * Math.PI / 180), 0, Math.Sin(10 * Math.PI / 180));
			var toWest = Unit(-toEast.X, 0, toEast.Z);
			var traced = new ShadowTracer(null, TerrainAt(flat), 0.25, hood: hood);
			Assert.That(traced.SunBlocked(new Vec3(250, 100, 21), toEast), Is.True, "the east neighbour's hill");
			Assert.That(new ShadowTracer(null, TerrainAt(flat), 0.25).SunBlocked(new Vec3(250, 100, 21), toEast), Is.False, "without it");
			Assert.That(traced.SunBlocked(new Vec3(6, 100, 21), toWest), Is.False, "the void to the west has no ground");
			Assert.That(traced.SunBlocked(new Vec3(300, 100, 30), toWest), Is.True, "over the neighbour, toward its own hill");
			Assert.That(traced.SunBlocked(new Vec3(300, 100, 30), toEast), Is.False, "over the neighbour, toward the void");
			Assert.That(traced.SunBlocked(new Vec3(258, 100, 30), toEast), Is.True, "over the neighbour, under its hill");
		}

		/// <summary>Edges used other than twice, the mesh welded by position (an atlas splits its vertices along chart seams).</summary>
		private static List<((double X, double Y, double Z) A, (double X, double Y, double Z) B)> UnpairedEdges(StructureMesh mesh) {
			var ids = new Dictionary<(double, double, double), int>();
			int Id(int v) {
				var key = (mesh.Positions[3 * v], mesh.Positions[3 * v + 1], mesh.Positions[3 * v + 2]);
				if (!ids.TryGetValue(key, out int id)) ids.Add(key, id = ids.Count);
				return id;
			}
			var uses = new Dictionary<(int, int), int>();
			for (int t = 0; t < mesh.TriangleCount; ++t)
				for (int k = 0; k < 3; ++k) {
					int p = Id(mesh.Indices[3 * t + k]), q = Id(mesh.Indices[3 * t + (k + 1) % 3]);
					var e = (Math.Min(p, q), Math.Max(p, q));
					uses[e] = uses.GetValueOrDefault(e) + 1;
				}
			var back = ids.ToDictionary(kv => kv.Value, kv => kv.Key);
			return [.. uses.Where(kv => kv.Value != 2).Select(kv => (back[kv.Key.Item1], back[kv.Key.Item2]))];
		}

		[Test]
		public async Task AnObjectOverTheVoidIsWholeAndClosedHoweverFarItReaches() {
			// Owner, 2026-12-14: an object over the void is drawn whole and closed, not cut at the 8 m margin; the void has no ground, so its
			// parts under the water are drawn too.
			var terrain = Fixtures.Terrain((_, _) => 21, 20);
			var pier = Own(StructureBakeTests.Box(new Vector3(-20, 100, 22), new Vector3(52, 4, 2)), RegionId);
			var under = Own(StructureBakeTests.Box(new Vector3(-40, 120, 17), new Vector3(4, 4, 4)), RegionId);
			var baked = await BakeAsync(terrain, [pier, under, Own(StructureBakeTests.Box(new Vector3(100, 100, 25), new Vector3(2, 2, 2)), RegionId)],
				neighbours: 0, own: RegionId);
			var xs = Enumerable.Range(0, baked.Mesh.VertexCount).Select(v => baked.Mesh.Positions[3 * v]).ToList();
			Assert.That(xs.Min(), Is.EqualTo(-46).Within(0.4), "the pier reaches 46 m west, the box under the water 42 m");
			// Closed over the void: the only open edges are under the region's own ground, where the pier goes on two voxels deep (about 20.5 m, within the decimator's
			// tolerance of half a voxel), which is not drawn.
			var open = UnpairedEdges(baked.Mesh);
			Assert.That(open, Is.Not.Empty, "the pier is open on the ground");
			Assert.That(open.Where(e => !(e.A.X >= -0.02 && e.B.X >= -0.02 && e.A.Z is > 20.3 and < 21 && e.B.Z is > 20.3 and < 21)), Is.Empty, "closed over the void");
			var submerged = Enumerable.Range(0, baked.Mesh.VertexCount).Where(v => baked.Mesh.Positions[3 * v] < -38 && baked.Mesh.Positions[3 * v + 1] > 115).ToList();
			Assert.That(submerged.Select(v => baked.Mesh.Positions[3 * v + 2]).Min(), Is.EqualTo(15).Within(0.4), "drawn under the water");
		}

		[Test]
		public void EveryVertexIsInsideItsNodesBoxAndItsAncestors() {
			// Owner, 2026-12-14: a structure reaching 30 m past its region over the void, and the parents above it.
			var folder = Directory.CreateTempSubdirectory("anax-3d-");
			try {
				var output = new RegionTilesetOutput(folder.FullName, 3, 16);
				var reaching = StructureBakeTests.BoxMesh(-30, 10, 21, 20, 20, 25);
				var inside = StructureBakeTests.BoxMesh(10, 10, 21, 40, 20, 46);
				foreach (var (x, mesh) in new[] { (0, reaching), (1, inside) }) {
					using var drape = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul));
					drape.Erase(SKColors.Green);
					output.StageRegion(x, 0, Fixtures.Terrain((_, _) => 21, 20), drape, new RegionStructure(mesh, false, null, null), CancellationToken.None);
				}
				output.Commit(new HashSet<(int, int)> { (0, 0), (1, 0) }, true, true, null, CancellationToken.None);
				using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder.FullName, Tileset.FolderName, Tileset.IndexName)));
				int checkedVertices = 0;
				// Each tile's box in the grid frame, from the root down; every vertex of a content must be inside its own and every ancestor's.
				void Visit(System.Text.Json.JsonElement tile, double ox, double oy, List<(double, double, double, double, double, double)> boxes) {
					var t = tile.GetProperty("transform");
					ox += t[12].GetDouble(); oy += t[13].GetDouble();
					var b = tile.GetProperty("boundingVolume").GetProperty("box").EnumerateArray().Select(v => v.GetDouble()).ToArray();
					boxes = [.. boxes, (ox + b[0] - b[3], oy + b[1] - b[7], b[2] - b[11], ox + b[0] + b[3], oy + b[1] + b[7], b[2] + b[11])];
					if (tile.TryGetProperty("contents", out var contents))
						foreach (var content in contents.EnumerateArray()) {
							string uri = content.GetProperty("uri").GetString();
							if (Tileset.ParseStructureName(uri) == null) continue;
							var mesh = Glb.ReadStructure(File.ReadAllBytes(Path.Combine(folder.FullName, Tileset.FolderName, uri)));
							for (int v = 0; v < mesh.VertexCount; ++v) {
								double x = ox + mesh.Positions[3 * v], y = oy + mesh.Positions[3 * v + 1], z = mesh.Positions[3 * v + 2];
								foreach (var (x0, y0, z0, x1, y1, z1) in boxes)
									Assert.That(x >= x0 - 1e-9 && x <= x1 + 1e-9 && y >= y0 - 1e-9 && y <= y1 + 1e-9 && z >= z0 - 1e-9 && z <= z1 + 1e-9, Is.True,
										$"vertex ({x}, {y}, {z}) of {uri}");
								++checkedVertices;
							}
						}
					if (tile.TryGetProperty("children", out var children))
						foreach (var child in children.EnumerateArray()) Visit(child, ox, oy, boxes);
				}
				Visit(document.RootElement.GetProperty("root"), 0, 0, []);
				Assert.That(checkedVertices, Is.GreaterThan(16));
				var region = output.Current[new NodeKey(1, 0, 0)];
				Assert.That(region.Reach, Is.EqualTo(new Extent(-30, 0, 256, 256)), "fitted to the structure, not grown by a constant");
				Assert.That(output.Current[new NodeKey(1, 1, 0)].Reach, Is.Null);
			}
			finally { folder.Delete(true); }
		}
	}
}
