using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using DataReader;
using InWorldz.Data.Assets.Stratus;
using LibreMetaverse;
using NUnit.Framework;
using UnitTests.Eep;
using UnitTests.Geometry;

namespace UnitTests.Rendering {
	/// <summary>
	/// Regressions for the findings of review 03 of Brief 04's projectors (docs/execution/brief-04-review-03-findings.md): H1 terrain
	/// shadowing itself, M1 the shadow budget charged for triangles no projector can see, L1 texture reads for faces no projector can see.
	/// </summary>
	[TestFixture, Category("Rendering")]
	public class ProjectorReviewRegressionTests {
		private static readonly Guid Grey = Guid.Parse("00000000-0000-4000-8000-00000000dead");

		private static PrimLight Down(float x, float y, float z, float fov = 1.5f, float radius = 20, Quaternion? rotation = null) =>
			new(Guid.NewGuid(), new Vector3(x, y, z), default, null, ExtraParamsLightImageTests.ProjectorBlob(Grey, fov, 100, 0, radius: radius),
				rotation ?? Quaternion.Identity, new Vector3(0.5f, 0.5f, 0.1f));

		private static async Task<DirectBitmap> RenderAsync(Terrain terrain, IEnumerable<Prim> prims, IEnumerable<PrimLight> lights, bool shadows,
				int size = 256, TextureCache cache = null, Action<OBBRenderer> configure = null, Action<OBBRenderer> inspect = null) {
			await using var owned = cache == null ? ProjectorRenderTests.Cache() : null;
			var image = new DirectBitmap(size, size);
			try {
				var renderer = new OBBRenderer(EnvironmentScene.Config(), cache ?? owned) { CastProjectorShadows = shadows };
				configure?.Invoke(renderer);
				await renderer.RenderAsync(terrain, new Vector2(1000, 1000), prims.ToArray(), image, CancellationToken.None, TestFrames.PitchBlack(), lights.ToArray());
				inspect?.Invoke(renderer);
				return image;
			} catch { image.Dispose(); throw; }
		}

		// ---- H1: terrain casts shadows onto terrain and prims (a ridge shades its lee); separately, a surface point must not be shadowed by its own
		// surface (no sampling-mismatch acne)

		// Identity renders are valid only where no genuine terrain-to-terrain occlusion exists from the projector. Here it hangs 12 m above the
		// middle (FOV 1.5, so every lit ray is at least 47 degrees above the horizontal): the plane cannot occlude itself; the parabolas and the
		// V valleys are convex, so the segment from a point above them to a point on them never dips below them; the ridge is seen from above its
		// crest along rays steeper than its 0.5 slope, and the sine hills' steepest slope (0.63, 32 degrees) is shallower than any lit ray.

		private static readonly (string Name, Func<int, int, double> Height)[] Terrains = {
			("flat", (x, y) => 30),
			("plane slope 0.3", (x, y) => 30 + 0.3 * (x - 128)),
			("convex ridge k=0.5", (x, y) => 40 - 0.5 * Math.Abs(x - 128)),
			("parabola c=0.1", (x, y) => 30 + 0.1 * (x - 128) * (x - 128)),
			("parabola c=0.2", (x, y) => 30 + 0.2 * (x - 128) * (x - 128)),
			("V valley k=0.25", (x, y) => 30 + 0.25 * Math.Abs(x - 128)),
			("V valley k=0.5", (x, y) => 30 + 0.5 * Math.Abs(x - 128)),
			("sine hills a=1 p=10", (x, y) => 32 + Math.Sin(x * 2 * Math.PI / 10) * Math.Sin(y * 2 * Math.PI / 10)),
		};

		[Test]
		public async Task WithNoPrimsAndNoGenuineOcclusionProjectorShadowsChangeNoPixel([Values(256, 512)] int size) {
			foreach (var (name, height) in Terrains) {
				var terrain = Fixtures.Terrain(height, water: 0);
				var lights = new[] { Down(128, 128, (float)height(128, 128) + 12) };
				using var on = await RenderAsync(terrain, Array.Empty<Prim>(), lights, true, size);
				using var off = await RenderAsync(terrain, Array.Empty<Prim>(), lights, false, size);
				int lit = 0;
				for (int y = 0; y < size; ++y)
					for (int x = 0; x < size; ++x) { var c = off.Bitmap.GetPixel(x, y); if (c.Red + c.Green + c.Blue > 3) ++lit; }
				Assert.That(lit, Is.GreaterThan(100), $"{name} at {size} px: the projector lights the ground");
				Assert.That(EnvironmentScene.Hash(on), Is.EqualTo(EnvironmentScene.Hash(off)), $"{name} at {size} px: a ground point was shadowed by its own surface (sampling-mismatch acne)");
			}
		}

		/// <summary>The picture's own terrain at a region point (256 px: pixel x lights sample x at x + 0.5), re-derived here independently.</summary>
		private static double Surface(Terrain terrain, double x, double y) =>
			terrain.GetBlendedHeight(Math.Clamp(x - 0.5, 0, 255), Math.Clamp(y - 0.5, 0, 255));

		/// <summary>An independent oracle: the least clearance of the segment from a receiver to the projector's origin above the picture's terrain,
		/// sampled every 2 cm, ignoring the first 0.1 m next to the receiver; null where the segment leaves the region before any decision.</summary>
		private static double Clearance(Terrain terrain, Vec3 receiver, Vec3 origin) {
			var delta = origin - receiver;
			double horizontal = Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y);
			int steps = Math.Max(1, (int)Math.Ceiling(horizontal / 0.02));
			double least = double.PositiveInfinity;
			for (int i = 1; i <= steps; ++i) {
				double s = (double)i / steps;
				if (s * horizontal < 0.1) continue;
				var p = receiver + delta * s;
				if (p.X < 0.5 || p.X > 255.5 || p.Y < 0.5 || p.Y > 255.5) break;
				least = Math.Min(least, p.Z - Surface(terrain, p.X, p.Y));
			}
			return least;
		}

		/// <summary>
		/// Renders <paramref name="terrain"/> lit by one projector with and without its shadows and compares every lit pixel with the oracle: where
		/// the ray clears the terrain by more than the tolerance the pixel must be unchanged, where it passes more than the tolerance below it the
		/// pixel must be darker. Pixels within the tolerance band of a terminator are not judged. Returns (unoccluded, occluded) pixel counts.
		/// </summary>
		private static async Task<(int Clear, int Blocked)> AssertMatchesTheOracle(string name, Terrain terrain, PrimLight light, double tolerance = 0.05) {
			var origin = OBBRenderer.SceneLightsOf(new[] { light }, 10_000, default).Single().Projector.Origin;
			using var on = await RenderAsync(terrain, Array.Empty<Prim>(), new[] { light }, true);
			using var off = await RenderAsync(terrain, Array.Empty<Prim>(), new[] { light }, false);
			using var dark = await RenderAsync(terrain, Array.Empty<Prim>(), Array.Empty<PrimLight>(), false);
			int clear = 0, blocked = 0;
			for (int row = 0; row < 256; ++row)
				for (int x = 0; x < 256; ++x) {
					// Only the pixels the projector's light changes are judged (water keeps its painted colour, the night is black).
					var lit = off.Bitmap.GetPixel(x, row);
					if (lit == dark.Bitmap.GetPixel(x, row)) continue;
					int y = 255 - row;
					var receiver = new Vec3(x + 0.5, y + 0.5, terrain.GetBlendedHeight(x, y));
					double clearance = Clearance(terrain, receiver, origin);
					var shaded = on.Bitmap.GetPixel(x, row);
					if (clearance > tolerance) {
						++clear;
						Assert.That(shaded, Is.EqualTo(lit), $"{name}: pixel {x},{row} is clear of the terrain by {clearance:F3} m but shadowed");
					}
					else if (clearance < -tolerance) {
						++blocked;
						Assert.That(shaded.Red + shaded.Green + shaded.Blue, Is.LessThan(lit.Red + lit.Green + lit.Blue),
							$"{name}: pixel {x},{row} is {-clearance:F3} m behind the terrain but lit");
					}
				}
			TestContext.Out.WriteLine($"{name}: {clear} clear, {blocked} blocked");
			return (clear, blocked);
		}

		[Test]
		public async Task OnCurvedGroundOnlyGenuineTerrainOcclusionDarkensAPixel() {
			// Oblique projectors, low over V valleys and rolling hills, where a lee side may legitimately be dark: the oracle decides.
			var east60 = ProjectorTests.About(Vector3.UnitY, -60);
			foreach (var (name, height, light) in new (string, Func<int, int, double>, PrimLight)[] {
					("V valley k=0.25", (x, y) => 30 + 0.25 * Math.Abs(x - 128), Down(116, 128, 30 + 3 + 3, rotation: east60)),
					("V valley k=0.5", (x, y) => 30 + 0.5 * Math.Abs(x - 128), Down(116, 128, 30 + 6 + 3, rotation: east60)),
					("sine hills a=1 p=10", (x, y) => 32 + Math.Sin(x * 2 * Math.PI / 10) * Math.Sin(y * 2 * Math.PI / 10),
						Down(120, 128, 34.5f, rotation: ProjectorTests.About(Vector3.UnitY, -72))),
				}) {
				var (clear, _) = await AssertMatchesTheOracle(name, Fixtures.Terrain(height, water: 0), light);
				Assert.That(clear, Is.GreaterThan(100), $"{name}: the projector lights the ground");
			}
		}

		[Test]
		public async Task ARidgeShadesItsLeeSide() {
			// Flat ground at 30 m with a ridge 6 m high along x = 122 (slope 2 each side); a projector 3.5 m above the ground 10 m west of the crest,
			// aimed east and 15 degrees down. The ground and the slope facing it are lit; the flat ground in the ridge's lee is the ridge's shadow,
			// terrain on terrain, as in-world.
			var ridge = Fixtures.Terrain((x, y) => Math.Max(30, 36 - 2 * Math.Abs(x - 122)), water: 0);
			var (clear, blocked) = await AssertMatchesTheOracle("ridge lee", ridge, Down(112, 128, 33.5f, rotation: ProjectorTests.About(Vector3.UnitY, -75)));
			Assert.That(clear, Is.GreaterThan(50), "the ground before the ridge is lit");
			Assert.That(blocked, Is.GreaterThan(30), "the ground in the ridge's lee is shadowed by the terrain");
		}

		// ---- M1: only triangles a projector can see are charged

		private static Prim Shaped(float x, float y, float z, Vector3 scale, PrimShape shape) {
			var prim = ProjectorShadowRenderTests.Block(x, y, z, scale);
			Fixtures.Set(prim, "Shape", shape);
			return prim;
		}

		/// <summary>The review's "club": a 40 x 40 m floor with 100 cylinders and 60 spheres on it, about 12 000 triangles within every projector's reach.</summary>
		internal static List<Prim> Club() {
			var prims = new List<Prim> { ProjectorShadowRenderTests.Block(128, 128, 29.4f, new Vector3(256, 256, 2)) };
			var random = new Random(7);
			for (int i = 0; i < 100; ++i)
				prims.Add(Shaped(108 + (float)random.NextDouble() * 40, 108 + (float)random.NextDouble() * 40, 31.5f, new Vector3(0.8f, 0.8f, 3), ShapeMeshTests.Cylinder));
			for (int i = 0; i < 60; ++i)
				prims.Add(Shaped(108 + (float)random.NextDouble() * 40, 108 + (float)random.NextDouble() * 40, 31f, new Vector3(1.2f, 1.2f, 1.2f),
					PrimShape.Box with { PathCurve = 32, ProfileCurve = 5 }));
			return prims;
		}

		internal static PrimLight[] ClubProjectors(int count) =>
			Enumerable.Range(0, count).Select(i => Down(113 + i % 6 * 6, 113 + i / 6 * 8, 38, fov: 1.2f)).ToArray();

		[TestCase(16)]
		[TestCase(24)]
		public async Task ABusyClubWithManyProjectorsRendersWithinTheBudget(int projectors) {
			var terrain = Fixtures.Terrain((_, _) => 30, water: 0);
			ProjectorShadowStats stats = default;
			using (await RenderAsync(terrain, Club(), ClubProjectors(projectors), true, configure: r => { }, inspect: r => stats = r.LastProjectorShadows)) { }
			TestContext.Out.WriteLine($"club, {projectors} projectors: {stats.Maps} maps, {stats.Triangles} caster triangles, {stats.TexelTests} texel tests");
			Assert.That(stats.Maps, Is.EqualTo(projectors));
			Assert.That(stats.Triangles, Is.LessThan(ProjectorShadowBudget.DefaultMaxTriangles / 2), "at least twice the headroom");
		}

		[Test]
		public async Task PrimsNoProjectorCanSeeSpendNoBudget() {
			var terrain = Fixtures.Terrain((_, _) => 30, water: 0);
			// Projectors 8 m up pointing straight up: every prim below them is within reach, behind them and outside every frustum.
			var up = ProjectorTests.About(Vector3.UnitX, 180);
			var lights = Enumerable.Range(0, 8).Select(i => Down(110 + i * 5, 128, 38, rotation: up)).ToArray();
			using var image = await RenderAsync(terrain, Club(), lights, true, configure: r => r.ProjectorShadowTriangles = 0);
		}

		// ---- L1: no texture is read for a face that only a projector could need, when no projector can see it

		[Test]
		public async Task FacesNoProjectorCanSeeReadNoTexture() {
			var terrain = Fixtures.Terrain((_, _) => 30, water: 0);
			var sides = Guid.Parse("00000000-0000-4000-8000-0000000051de");
			// A box whose top is the built-in blank and whose other faces (sides, bottom: never seen from above) name their own texture.
			var box = ProjectorShadowRenderTests.Block(128, 128, 32, new Vector3(3, 3, 3));
			var entry = new Primitive.TextureEntry(new UUID(sides));
			entry.CreateFace(0).TextureID = new UUID(Guid.Parse(Texture.BLANK_TEXTURE_ID));
			Fixtures.Set(box, "Texture", entry.GetBytes());
			async Task<List<Guid>> ReadsAsync(PrimLight[] lights, bool shadows) {
				var requested = new List<Guid>();
				await using var cache = ProjectorRenderTests.Cache(requested: requested);
				using (await RenderAsync(terrain, new[] { box }, lights, shadows, cache: cache)) { }
				return requested;
			}
			// A projector whose light sphere reaches the box but whose frustum (pointing up, from 6 m above it) cannot see it.
			var blind = new[] { Down(128, 128, 39, rotation: ProjectorTests.About(Vector3.UnitX, 180)) };
			var withShadows = await ReadsAsync(blind, true);
			var without = await ReadsAsync(blind, false);
			Assert.That(withShadows, Is.EquivalentTo(without));
			Assert.That(withShadows, Does.Not.Contain(sides));
			// A projector that sees the box's sides does need them.
			var seeing = new[] { Down(122, 128, 34, rotation: ProjectorTests.About(Vector3.UnitY, -90)) };
			Assert.That(await ReadsAsync(seeing, true), Does.Contain(sides));
		}
	}
}
