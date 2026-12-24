using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using Anaximander.Geometry;
using Anaximander.Sprites;
using Anaximander.Tiles3D;
using Anaximander.Tiles3D.Structures;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Eep;
using UnitTests.Geometry;

namespace UnitTests.Rendering {
	/// <summary>A surface is lit with the normals the viewer shades it with, alike in the 2D tile, a sprite and the 3D bake (ADR 0099).</summary>
	[TestFixture, Category("Rendering")]
	public class SmoothNormalRenderTests {
		private static readonly PrimShape Ball = PrimShape.Box with { PathCurve = 32, ProfileCurve = 5 };
		private static readonly Color4 Grey = new(0.6f, 0.6f, 0.6f, 1f);
		private static Prim Shaped(PrimShape shape, Vector3 at, Vector3 scale, Quaternion? turn = null, Color4? colour = null) =>
			ShapeRenderTests.Prim(shape, at, scale, turn, StructureBakeTests.Solid(colour ?? Grey));
		private static Prim Drum(SculptRenderTests.Assets assets, bool? smooth, Vector3 at, Vector3 scale, Quaternion? turn = null, Primitive.TextureEntry entry = null) =>
			MeshRenderTests.MeshPrim(StructureTextureTests.Drum(assets, 12, smooth), 0, at, scale, turn, entry ?? StructureBakeTests.Solid(Grey));
		private static readonly Quaternion Lying = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2);
		private static int Difference(SKColor a, SKColor b) => Math.Max(Math.Abs(a.Red - b.Red), Math.Max(Math.Abs(a.Green - b.Green), Math.Abs(a.Blue - b.Blue)));

		/// <summary>The largest difference across the picture between a pixel and the next one along x, over the pixels of a surface.</summary>
		private static int LargestStep(Func<int, SKColor> at, int from, int to) => Enumerable.Range(from, to - from).Max(x => Difference(at(x), at(x + 1)));

		[Test]
		public async Task ARoofACrownAndAColumnSeenStraightDownAreLitAlikeInTheTileAndTheBake() {
			var terrain = Fixtures.Terrain((_, _) => 20);
			var assets = new SculptRenderTests.Assets();
			var frame = EnvironmentShadowTests.SunAt(35, 200);
			var haze = new Haze(frame);
			var scenes = new (string Name, Prim Prim, double Top, int Allowed)[] {
				("a roof leaning 25 degrees", Shaped(PrimShape.Box, new(128, 128, 30), new(20, 20, 4), Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.44f)), 45, 8), // flat: lit with the baked face's normal, which leans a degree or two
				("a ball prim", Shaped(Ball, new(128, 128, 30), new(24, 24, 24)), 45, 6),
				("a column on its side", Shaped(PrimShape.Box with { ProfileCurve = 0 }, new(128, 128, 30), new(20, 20, 30), Lying), 45, 6),
				("a drum mesh on its side", Drum(assets, true, new(128, 128, 30), new(20, 20, 30), Lying), 45, 6),
			};
			foreach (var (name, prim, top, allowed) in scenes) {
				await using var cache = new TextureCache(assets.Read);
				var renderer = new OBBRenderer(EnvironmentScene.Config(), cache) { CastShadows = false, DrawWaterSurface = false };
				using var tile = new DirectBitmap(256, 256);
				await renderer.RenderAsync(terrain, new Vector2(1000, 1000), [prim], tile, CancellationToken.None, frame, []);
				var baked = await StructureTextureTests.BakeAsync(terrain, [prim], new StructureLighting(EnvironmentField.Uniform(frame), SceneLights.None, castShadows: false), assets: assets);
				var probe = new StructureTextureTests.Probe(baked.Mesh);
				int worst = 0, seen = 0;
				for (int x = 120; x <= 136; x += 2)
					for (int y = 120; y <= 136; y += 2) {
						if (probe.Under(x + 0.5, y + 0.5, top) is not { } texel) continue;
						++seen; worst = Math.Max(worst, Difference(haze.Apply(texel), tile.Bitmap.GetPixel(x, 255 - y)));
					}
				TestContext.Out.WriteLine($"{name}: {seen} points, off by at most {worst}");
				Assert.That(seen, Is.GreaterThan(60), name);
				Assert.That(worst, Is.LessThanOrEqualTo(allowed), name);
			}
		}

		[Test]
		public async Task ATileShowsARoundPrimAsOneCurveAndAFlatOneAsItWas() {
			var frame = EnvironmentShadowTests.SunAt(35, 90);
			var terrain = Fixtures.Terrain((_, _) => 20);
			var assets = new SculptRenderTests.Assets();
			async Task<DirectBitmap> Of(Prim prim, EnvironmentFrame lit) {
				await using var cache = new TextureCache(assets.Read);
				var image = new DirectBitmap(256, 256);
				await new OBBRenderer(EnvironmentScene.Config(), cache) { CastShadows = false, DrawWaterSurface = false }.RenderAsync(terrain, new Vector2(1000, 1000), [prim], image, CancellationToken.None, lit, []);
				return image;
			}
			// A drum on its side across the light: its 12 sides are 10 m wide, so flat ones step by 30 degrees at once.
			var turn = Lying; var scale = new Vector3(40, 40, 60);
			using var round = await Of(Drum(assets, true, new(128, 128, 30), scale, turn), frame);
			using var faceted = await Of(Drum(assets, false, new(128, 128, 30), scale, turn), frame);
			int smooth = LargestStep(x => round.Bitmap.GetPixel(x, 128), 112, 143), steps = LargestStep(x => faceted.Bitmap.GetPixel(x, 128), 112, 143);
			Assert.That(steps, Is.GreaterThan(3 * smooth), $"a step of {smooth} from pixel to pixel, {steps} with flat sides");
			// Without an environment nothing is lit, whatever normals the mesh has: the classic picture is the same bytes.
			using var classic = await Of(Drum(assets, true, new(128, 128, 30), scale, turn), null);
			using var classicFlat = await Of(Drum(assets, null, new(128, 128, 30), scale, turn), null);
			Assert.That(EnvironmentScene.Hash(classic), Is.EqualTo(EnvironmentScene.Hash(classicFlat)));
		}

		[Test]
		public void ANormalMapTiltsTheSmoothNormalInBothPictures() {
			// A face of a round column whose own normal leans 15 degrees, seen where its smooth normal is upright; its map tilts by 20 degrees to the east.
			static Vec3 East(double degrees) => new(Math.Sin(degrees * Math.PI / 180), 0, Math.Cos(degrees * Math.PI / 180));
			var tilted = SmoothNormals.Carry(East(15 + 20), East(15), East(0));
			Assert.That((tilted - East(20)).Length, Is.LessThan(1e-9));
			Assert.That(SmoothNormals.Carry(East(35), East(15), East(15)), Is.EqualTo(East(35)).Using<Vec3, Vec3>((a, b) => (a - b).Length < 1e-12), "a flat face's as it was");
		}

		[Test]
		public void AGlossyLeafIsNeitherAMirrorOfTheSunNorSeenEdgeOnWhateverFaceItIsBakedOn() {
			// A crown's facets each take the normal of the leaf card behind them. Seen along that normal, the one card that faces the sun showed its glint whole: a pale patch.
			var frame = EnvironmentShadowTests.SunAt(25, 230);
			var grade = new LightGrade(frame, SceneLights.None);
			var texel = new PbrTexel(new PbrFaceShading(0, 0.35, default, PbrLightPass.Deferred), false, default, default);
			var sun = grade.Sky.Direction;
			double level = Math.Sqrt(sun.X * sun.X + sun.Y * sun.Y);
			var across = new Vec3(-sun.Y, sun.X, 0) * (1 / level);
			Vec3 Face(double degrees) => sun * Math.Cos(degrees * Math.PI / 180) + across * Math.Sin(degrees * Math.PI / 180);
			// The leaf's green has next to no blue: what blue it shows is reflected.
			double Blue(Vec3 normal, Vec3 face) => grade.ShadePbrTexelLinear(0x4A6400, texel, default, normal, 0, 0, SmoothNormals.ViewOf(normal, face)).Z;
			double mirrored = Blue(sun, sun);
			for (int d = 45; d <= 120; d += 15) Assert.That(Blue(sun, Face(d)), Is.LessThan(0.6 * mirrored), $"the glint on a face {d} degrees off");
			var away = Face(100); // a card the sun does not reach shows the sky alone
			for (int d = 0; d <= 200; d += 10) Assert.That(Blue(away, Face(d)), Is.LessThan(1.3 * Blue(away, away)), $"the sheen on a face at {d} degrees");
			Assert.That(SmoothNormals.ViewOf(sun, Face(30)), Is.EqualTo(Face(30)), "near the lit normal it is seen along the face, as a flat one always is");
			Assert.That(SmoothNormals.ViewOf(sun, Face(80)).Dot(sun), Is.EqualTo(Math.Sqrt(0.5)).Within(1e-12));
		}

		[Test]
		public async Task ATexelThatMeetsNoSourceTakesTheNormalOfTheSampleItsColourIsFrom() {
			var frame = EnvironmentShadowTests.SunAt(30, 200);
			var terrain = Fixtures.Terrain((_, _) => 20);
			var assets = new SculptRenderTests.Assets();
			await using var cache = new TextureCache(assets.Read);
			var prim = Drum(assets, true, new(128, 128, 27), new(20, 20, 12));
			var sources = await StructureBake.EmitAsync(new OBBRenderer(Fixtures.Config("."), cache), terrain, [prim], CancellationToken.None);
			var copy = new List<SourceTriangle>(sources.Triangles);
			var geometry = StructureBake.Geometry(sources.Triangles, (_, _) => 20, terrain.WaterHeight, 0, StructureBake.AllNeighbours, StructureLimits.Production, CancellationToken.None);
			var lighting = new StructureLighting(EnvironmentField.Uniform(frame), SceneLights.None, castShadows: false);
			StructureTextureTests.Probe Of(List<SourceTriangle> hits) {
				var index = new SourceIndex(hits, null, geometry.Voxel, CancellationToken.None);
				return new(StructureBake.Texture(geometry, index, lighting.Bind(new ShadowTracer(geometry.Grid, (_, _) => 20, geometry.Voxel, index)), StructureLimits.Production, CancellationToken.None));
			}
			var hit = Of(copy);
			var missed = Of([copy[0]]); // all but one triangle gone: every texel elsewhere falls back to its nearest sample
			int worst = 0;
			for (int i = 0; i < 90; ++i) {
				double angle = 2 * Math.PI * i / 90, x = 128 + 10 * Math.Cos(angle), y = 128 + 10 * Math.Sin(angle);
				worst = Math.Max(worst, Difference(hit.At(x, y, 27), missed.At(x, y, 27)));
			}
			Assert.That(worst, Is.LessThanOrEqualTo(6), "lit as the same curve, not as facets");
		}

		[Test]
		public async Task TwoRegionsLightASharedRoundObjectAlikeAtTheirEdge() {
			var west = Guid.NewGuid(); var east = Guid.NewGuid();
			var terrain = Fixtures.Terrain((_, _) => 20);
			var assets = new SculptRenderTests.Assets();
			var frame = EnvironmentShadowTests.SunAt(30, 200);
			var lighting = new StructureLighting(EnvironmentField.Uniform(frame), SceneLights.None, castShadows: false);
			var turn = Quaternion.CreateFromAxisAngle(new Vector3(0.3f, 0.5f, 0.812f), 0.9f);
			Prim[] Prims(float offset) => [
				StructureTextureTests.Own(Shaped(Ball, new(255 + offset, 40, 27), new(16, 14, 12), turn), west),
				StructureTextureTests.Own(Drum(assets, true, new(257 + offset, 90, 27), new(18, 12, 12), turn), east),
				StructureTextureTests.Own(Shaped(PrimShape.Box with { ProfileCurve = 0, PathTwist = 30, PathScaleX = 140 }, new(256 + offset, 140, 27), new(12, 16, 12)), west),
			];
			var a = await StructureTextureTests.BakeAsync(terrain, Prims(0), lighting, own: west, assets: assets, world: (768, 0), hood: StructureTextureTests.Hood(west, terrain, east, terrain, 1));
			var b = await StructureTextureTests.BakeAsync(terrain, Prims(-256), lighting, own: east, assets: assets, world: (1024, 0), hood: StructureTextureTests.Hood(east, terrain, west, terrain, -1));
			StructureTextureTests.Probe left = new(a.Mesh), right = new(b.Mesh);
			// Each region's own vertices in the plane between them are the same (their rims); the colour there is asked of both.
			var rim = Enumerable.Range(0, a.Mesh.VertexCount).Where(v => a.Mesh.Positions[3 * v] == 256).Select(v => (Y: a.Mesh.Positions[3 * v + 1], Z: a.Mesh.Positions[3 * v + 2])).Distinct().ToList();
			Assert.That(rim, Has.Count.GreaterThan(30));
			// The ball and the drum's side are round there; the drum's ends meet its side in a hard edge that crosses the plane, which each region's bake rounds for itself.
			foreach (var (name, from, to, most, middle) in new[] { ("the ball", 25, 60, 4, 1), ("the drum", 70, 110, 255, 2), ("the twisted cone", 120, 160, 255, 1) }) {
				var off = rim.Where(p => p.Y > from && p.Y < to).Select(p => Difference(left.At(256, p.Y, p.Z), right.At(0, p.Y, p.Z))).Order().ToList();
				TestContext.Out.WriteLine($"{name}: {off.Count} points of the rim, off by {off[off.Count / 2]} at the middle and {off[^1]} at most");
				Assert.That(off, Has.Count.GreaterThan(30), name);
				Assert.That(off[off.Count / 2], Is.LessThanOrEqualTo(middle), name);
				Assert.That(off[^1], Is.LessThanOrEqualTo(most), name);
			}
		}

		[Test]
		public async Task ASpriteIsLitByItsOwnSlopesForEveryHeading() {
			// A box leaning 40 degrees: its picture is the yaw-averaged grade of that slope, not of the slope as the picture stretches it.
			var frame = EnvironmentShadowTests.SunAt(35, 200);
			var lean = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 40 * MathF.PI / 180);
			var renderer = new OBBRenderer(new Anaximander.Configuration.AppConfiguration(), null);
			async Task<SKBitmap> Of(PrimShape shape, Quaternion turn, float size) {
				var entry = StructureBakeTests.Solid(Grey, Guid.Parse(Texture.BLANK_TEXTURE_ID));
				var sprite = await renderer.RenderSpriteAsync(new SpriteSnapshot([new(1, [0, 0, 0], [0, 0, 0, 1], [0.5f, 0.5f, 0.5f], PrimShape.Box, entry.GetBytes()),
					new(2, [0, 0, 0], [turn.X, turn.Y, turn.Z, turn.W], [size, size, size], shape, entry.GetBytes())]).ToPrims(), 1024, frame, CancellationToken.None);
				return SKBitmap.Decode(sprite.Png);
			}
			var grade = new LightGrade(frame, null, yawAveraged: true);
			var haze = new Haze(frame);
			using var box = await Of(PrimShape.Box, lean, 12);
			double angle = 40 * Math.PI / 180;
			var slope = haze.Apply(grade.Shade(new SKColor(153, 153, 153), new SurfacePoint(0, 0, 0, new Vec3(0, -Math.Sin(angle), Math.Cos(angle)), false)));
			var seen = Enumerable.Range(0, box.Height).Select(y => box.GetPixel(box.Width / 2, y)).Where(c => c.Alpha == 255).ToList();
			Assert.That(seen.Min(c => Difference(c, slope)), Is.LessThanOrEqualTo(2), $"the slope is {slope}");
			// A ball turned about the vertical by 90 degrees gives the same pixels turned: no heading in its light.
			using var ball = await Of(Ball, Quaternion.Identity, 12);
			int middle = ball.Width / 2;
			for (int d = 3; d < middle - 3; d += 3) {
				var around = new[] { ball.GetPixel(middle + d, middle), ball.GetPixel(middle - d, middle), ball.GetPixel(middle, middle + d), ball.GetPixel(middle, middle - d) };
				Assert.That(around.Max(c => Difference(c, around[0])), Is.LessThanOrEqualTo(6), $"{d} pixels from the middle: {string.Join(' ', around)}");
			}
		}
	}
}
