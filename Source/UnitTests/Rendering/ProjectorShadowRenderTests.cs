using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Eep;
using UnitTests.Geometry;

namespace UnitTests.Rendering {
	/// <summary>
	/// Production-path renders of projector shadows (ADR 0047, Brief 04 stage P2), synthetic scenes only, a pitch-black night over a white
	/// plaza so a projector's light and its shadows read directly. Not compared with a viewer.
	/// </summary>
	[TestFixture, Category("Rendering")]
	public class ProjectorShadowRenderTests {
		private static readonly Guid Quadrants = ExtraParamsLightImageTests.Quadrants;
		private static readonly Guid White = Guid.Parse("00000000-0000-4000-8000-00000000dead"); // not in the cache: the viewer's grey
		private static readonly SKColor Black = new(0, 0, 0);
		private const float Ground = 30, Plaza = 30.6f;

		internal static Prim Block(float x, float y, float z, Vector3 scale, Color4? tint = null, Guid? id = null, Quaternion? rotation = null) {
			var prim = (Prim)Activator.CreateInstance(typeof(Prim), nonPublic: true);
			Fixtures.Set(prim, "Id", id ?? Guid.NewGuid());
			Fixtures.Set(prim, "Shape", PrimShape.Box);
			Fixtures.Set(prim, "GroupPosition", new Vector3(x, y, z));
			Fixtures.Set(prim, "Rotation", rotation ?? Quaternion.Identity);
			Fixtures.Set(prim, "Scale", scale);
			var entry = new Primitive.TextureEntry(new UUID(Guid.Parse(Texture.BLANK_TEXTURE_ID)));
			entry.DefaultTexture.RGBA = tint ?? new Color4(0.6f, 0.6f, 0.6f, 1f);
			Fixtures.Set(prim, "Texture", entry.GetBytes());
			return prim;
		}

		private static Prim PlazaPrim() => Block(128, 128, Plaza - 1, new Vector3(256, 256, 2), new Color4(1f, 1f, 1f, 1f));

		private static PrimLight Projector(float x, float y, float z, Guid texture, float fov = 1.5f, Quaternion? rotation = null, float radius = 20, Guid? id = null) =>
			new(id ?? Guid.NewGuid(), new Vector3(x, y, z), default, null, ExtraParamsLightImageTests.ProjectorBlob(texture, fov, 100, 0, radius: radius),
				rotation ?? Quaternion.Identity, new Vector3(0.5f, 0.5f, 0.1f));

		private static async Task<DirectBitmap> RenderAsync(IEnumerable<Prim> prims, IEnumerable<PrimLight> lights, bool shadows = true,
				Action<OBBRenderer> configure = null) {
			await using var cache = ProjectorRenderTests.Cache();
			var image = new DirectBitmap(256, 256);
			try {
				var renderer = new OBBRenderer(EnvironmentScene.Config(), cache) { CastProjectorShadows = shadows };
				configure?.Invoke(renderer);
				await renderer.RenderAsync(Fixtures.Terrain((_, _) => Ground, water: 20), new Vector2(1000, 1000), new[] { PlazaPrim() }.Concat(prims).ToArray(),
					image, CancellationToken.None, TestFrames.PitchBlack(), lights.ToArray());
				return image;
			} catch { image.Dispose(); throw; }
		}

		private static SKColor At(DirectBitmap image, double x, double y) => image.Bitmap.GetPixel((int)x, 255 - (int)y);
		private static double Luma(SKColor c) => 0.2126 * c.Red + 0.7152 * c.Green + 0.0722 * c.Blue;

		// The review scene. Every projector is 0.5 x 0.5 x 0.1 m like the development grid's lab projectors.
		private static (Prim[] Prims, PrimLight[] Lights) Scene() {
			var prims = new List<Prim>();
			var lights = new List<PrimLight>();
			// North-west: the quadrant projector 10 m up, a 3 m box on the plaza 2.5 m east and 1.5 m north of its axis (as lab case 10).
			lights.Add(Projector(64, 192, Plaza + 10, Quadrants));
			prims.Add(Block(66.5f, 193.5f, Plaza + 1.5f, new Vector3(3, 3, 3)));
			// North-east: a 12 x 12 x 0.3 m roof on four posts, its underside 4 m up, the projector 0.5 m under it and 1.5 m inside its north edge,
			// pointing 45 degrees down and north past the eave (as lab case 11).
			prims.Add(Block(192, 184, Plaza + 4.15f, new Vector3(12, 12, 0.3f)));
			foreach (var (dx, dy) in new[] { (-5.5f, -5.5f), (5.5f, -5.5f), (-5.5f, 5.5f), (5.5f, 5.5f) })
				prims.Add(Block(192 + dx, 184 + dy, Plaza + 2, new Vector3(0.4f, 0.4f, 4)));
			lights.Add(Projector(192, 188.5f, Plaza + 3.5f, White, fov: 1f, rotation: ProjectorTests.About(Vector3.UnitX, 45), radius: 15));
			// South-west: two downward projectors 12 m apart, a 2 m box between them on the plaza.
			lights.Add(Projector(58, 64, Plaza + 10, White));
			lights.Add(Projector(70, 64, Plaza + 10, White));
			prims.Add(Block(64, 64, Plaza + 1, new Vector3(2, 2, 2)));
			// South-east: a projector 2 m up pointing north at a 10 x 0.5 x 6 m wall 8 m away (as lab case 3).
			lights.Add(Projector(192, 56, Plaza + 2, White, fov: 1f, rotation: ProjectorTests.About(Vector3.UnitX, 90), radius: 12));
			prims.Add(Block(192, 64, Plaza + 3, new Vector3(10, 0.5f, 6)));
			return (prims.ToArray(), lights.ToArray());
		}

		[Test]
		public async Task ReviewImageOfProjectorShadowsAtNight() {
			var (prims, lights) = Scene();
			using var image = await RenderAsync(prims, lights);
			using var unshadowed = await RenderAsync(prims, lights, shadows: false);
			using (var strip = new SKBitmap(512, 256)) {
				using (var canvas = new SKCanvas(strip)) { canvas.DrawBitmap(image.Bitmap, 0, 0); canvas.DrawBitmap(unshadowed.Bitmap, 256, 0); }
				Fixtures.Review("projector-shadows.png", strip);
			}
			// The box's shadow: the plaza north-east of the box, away from the projector, is dark; without shadows it is lit.
			var behindBox = (69.0, 194.0);
			Assert.That(At(image, behindBox.Item1, behindBox.Item2), Is.EqualTo(Black));
			Assert.That(At(unshadowed, behindBox.Item1, behindBox.Item2), Is.Not.EqualTo(Black));
			// The texture still shows outside the shadow: the north-west quadrant is red.
			var red = At(image, 60, 196);
			Assert.That(red.Red > 0 && red.Green == 0 && red.Blue == 0, $"{red}");
			// The eave: the roof above the projector blocks nothing; the plaza lit north of the roof is exactly as lit as without shadows.
			for (double y = 191; y <= 199; y += 1) {
				Assert.That(At(image, 192, y), Is.Not.EqualTo(Black), $"eave {y}");
				Assert.That(At(image, 192, y), Is.EqualTo(At(unshadowed, 192, y)), $"eave {y}");
			}
			// Two projectors: east of the box, the west projector's shadow falls where the east one still lights, so it is lit, but less.
			var oneShadow = At(image, 66.5, 64);
			Assert.That(Luma(oneShadow), Is.GreaterThan(0));
			Assert.That(Luma(oneShadow), Is.LessThan(Luma(At(unshadowed, 66.5, 64))));
			// The wall: the plaza between the projector and the wall is lit; behind the wall, nothing.
			Assert.That(At(image, 192, 61), Is.Not.EqualTo(Black));
			Assert.That(At(image, 192, 67), Is.EqualTo(Black));
			Assert.That(At(unshadowed, 192, 67), Is.Not.EqualTo(Black));
			Assert.That(EnvironmentScene.Hash(image), Is.EqualTo(ReviewGolden), "inspect projector-shadows.png before re-recording");
		}

		/// <summary>Pixel hash of the left half of <c>projector-shadows.png</c>, recorded after the image was inspected (ADR 0047, P2).</summary>
		private const string ReviewGolden = "1901BF283CEA4CFDE6D2AB50DEC26329A03A71BCE3EF11E903772B826F2156B3";

		[Test]
		public async Task TheResultDoesNotDependOnPrimOrLightOrder() {
			var (prims, lights) = Scene();
			using var forward = await RenderAsync(prims, lights);
			using var backward = await RenderAsync(prims.Reverse(), lights.Reverse());
			Assert.That(EnvironmentScene.Hash(backward), Is.EqualTo(EnvironmentScene.Hash(forward)));
		}

		[Test]
		public async Task OnlyWhatThePictureDrawsOpaqueCasts() {
			var lights = new[] { Projector(128, 128, Plaza + 10, White) };
			foreach (var (tint, casts) in new[] { (new Color4(0.6f, 0.6f, 0.6f, 1f), true), (new Color4(0.6f, 0.6f, 0.6f, 0.5f), false), (new Color4(0.6f, 0.6f, 0.6f, 0f), false) }) {
				var slab = new[] { Block(128, 128, Plaza + 5, new Vector3(4, 4, 0.2f), tint) };
				using var shadowed = await RenderAsync(slab, lights);
				using var open = await RenderAsync(slab, lights, shadows: false);
				// Beside the slab's own footprint, inside its shadow.
				var at = (128 + 2.6, 128.0);
				Assert.That(At(shadowed, at.Item1, at.Item2) != At(open, at.Item1, at.Item2), Is.EqualTo(casts), $"alpha {tint.A}");
			}
		}

		[Test]
		public async Task TheProjectorsOwnPrimDoesNotShadowIt() {
			var id = Guid.NewGuid();
			// A plate carrying the projector's prim id, 2 m below the light: any other prim there shadows most of the frustum.
			var own = new[] { Block(128, 128, Plaza + 8, new Vector3(4, 4, 0.1f), id: id) };
			var lights = new[] { Projector(128, 128, Plaza + 10, White, id: id) };
			using var shadowed = await RenderAsync(own, lights);
			using var open = await RenderAsync(own, lights, shadows: false);
			Assert.That(EnvironmentScene.Hash(shadowed), Is.EqualTo(EnvironmentScene.Hash(open)));
			using var stranger = await RenderAsync(new[] { Block(128, 128, Plaza + 8, new Vector3(4, 4, 0.1f)) }, lights);
			Assert.That(At(stranger, 133, 128), Is.EqualTo(Black));
			Assert.That(At(shadowed, 133, 128), Is.Not.EqualTo(Black));
		}

		[Test]
		public async Task ABlownBudgetFailsTheTileWithAMessage() {
			var (prims, lights) = Scene();
			ProjectorShadowBudgetException error = null;
			try { using var _ = await RenderAsync(prims, lights, configure: r => r.ProjectorShadowTexelTests = 10_000); }
			catch (ProjectorShadowBudgetException caught) { error = caught; }
			Assert.That(error, Is.Not.Null);
			Assert.That(error.Message, Does.Contain("projector shadow budget").And.Contain("the tile is not rendered"));
			bool thrown = false;
			try { using var _ = await RenderAsync(prims, lights, configure: r => r.ProjectorShadowTriangles = 20); }
			catch (ProjectorShadowBudgetException) { thrown = true; }
			Assert.That(thrown, Is.True, "the caster triangle budget");
			// Without projectors the budget is never touched.
			using var none = await RenderAsync(prims, Array.Empty<PrimLight>(), configure: r => { r.ProjectorShadowTexelTests = 0; r.ProjectorShadowTriangles = 0; });
		}
	}
}
