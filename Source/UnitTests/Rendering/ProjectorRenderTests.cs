using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using CoreJ2K.Skia;
using DataReader;
using InWorldz.Data.Assets.Stratus;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Eep;
using UnitTests.Geometry;
using UnitTests.Plants;

namespace UnitTests.Rendering {
	/// <summary>
	/// Production-path renders of projectors as textured frustum lights (ADR 0047), synthetic scenes only. Nothing here was compared with a
	/// viewer or seen on a grid: the development grid's projector objects do not exist yet.
	/// </summary>
	[TestFixture, Category("Rendering")]
	public class ProjectorRenderTests {
		private static readonly Guid Quadrants = ExtraParamsLightImageTests.Quadrants;
		private static readonly Guid Missing = Guid.Parse("00000000-0000-4000-8000-00000000dead");
		private static readonly SKColor Black = new(0, 0, 0);
		private const float Ground = 30;

		// The quadrant image (rows from the top: red, green / blue, yellow), 16 x 16, as a lossless JPEG2000 codestream asset.
		internal static readonly Lazy<byte[]> QuadrantCodestream = new(() => {
			using var bitmap = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Rgba8888, SKAlphaType.Unpremul));
			for (int y = 0; y < 16; ++y)
				for (int x = 0; x < 16; ++x)
					bitmap.SetPixel(x, y, (x >= 8, y >= 8) switch {
						(false, false) => new SKColor(255, 0, 0), (true, false) => new SKColor(0, 255, 0),
						(false, true) => new SKColor(0, 0, 255), _ => new SKColor(255, 255, 0),
					});
			return PlantFixtures.Codestream(bitmap.EncodeToJ2KLossless());
		});

		/// <summary>Serves the quadrant image; <see cref="Missing"/> is absent, or replaced by <paramref name="missing"/> when given.</summary>
		internal static TextureCache Cache(StratusAsset missing = null, List<Guid> requested = null) => new((id, _) => {
			lock (requested ?? new List<Guid>()) requested?.Add(id);
			if (id == Quadrants) return Task.FromResult(new StratusAsset { Id = id, Type = 0, Name = "quadrants", Data = QuadrantCodestream.Value });
			return Task.FromResult(id == Missing ? missing : null);
		});

		private static Terrain Flat() => Fixtures.Terrain((_, _) => Ground, water: 20);

		private static PrimLight Projector(float x, float y, float z, Guid texture, float fov = 1.5f, float focus = 100, float ambiance = 0,
				Vector3? scale = null, Quaternion? rotation = null, Quaternion? root = null, Vector3 offset = default, float radius = 20) =>
			ProjectorTests.ProjectorPrim(new Vector3(x, y, z), rotation ?? Quaternion.Identity, scale ?? new Vector3(2, 2, 0.5f),
				ExtraParamsLightImageTests.ProjectorBlob(texture, fov, focus, ambiance, radius: radius), root, offset);

		private static PrimLight PointLight(float x, float y, float z, float radius = 20) =>
			new(Guid.NewGuid(), new Vector3(x, y, z), default, null, ExtraParamsLightTests.LightBlob(255, 255, 255, 255, radius, 0, 0.5f));

		/// <summary>A white plaza over the whole tile, its top 0.6 m above the ground, so a light's colour reads directly.</summary>
		private static Prim[] Plaza() => new[] { EnvironmentLightTests.Box(128, 128, Ground - 0.4f, new Color4(1f, 1f, 1f, 1f), size: 256) };

		private static async Task<DirectBitmap> RenderAsync(EnvironmentFrame frame, IEnumerable<PrimLight> lights, TextureCache cache = null,
				IEnumerable<Prim> prims = null, CancellationToken cancellationToken = default) {
			await using var owned = cache == null ? Cache() : null;
			var image = new DirectBitmap(256, 256);
			try {
				await new OBBRenderer(EnvironmentScene.Config(), cache ?? owned).RenderAsync(Flat(), new Vector2(1000, 1000), prims ?? Plaza(),
					image, cancellationToken, frame, lights?.ToArray());
				return image;
			} catch { image.Dispose(); throw; }
		}

		/// <summary>The pixel at world position (x, y) in a 256-pixel tile: north up, so row = 255 - y.</summary>
		private static SKColor At(DirectBitmap image, double x, double y) => image.Bitmap.GetPixel((int)x, 255 - (int)y);

		// The review scene, a pitch-black night over flat ground at 30 m. Every projector is 10 m up and points straight down unless said.
		private static PrimLight[] ReviewLights() => new[] {
			Projector(64, 192, 40, Quadrants),                                                            // square, sharp (focus beyond the ground)
			Projector(192, 192, 40, Quadrants, focus: -10),                                               // focused behind itself: the ground is two thirds blurred, edges faded
			Projector(64, 64, 40, Quadrants, scale: new Vector3(4, 2, 0.5f)),                             // aspect 2
			Projector(192, 64, 40, Missing),                                                              // missing image: the viewer's grey
			PointLight(128, 128, 40),                                                                     // the same light without its image
			Projector(128, 226, 40, Quadrants, fov: 0.8f, root: ProjectorTests.About(Vector3.UnitZ, 90)),                   // a child, its root yawed 90
			Projector(128, 30, 32, Quadrants, rotation: ProjectorTests.About(Vector3.UnitX, 90)),        // horizontal, 2 m up, pointing north
		};

		[Test]
		public async Task ADownwardSquareProjectorLightsATexturedRectangleAtNight() {
			using var image = await RenderAsync(TestFrames.PitchBlack(), new[] { Projector(64, 192, 40, Quadrants) });
			Fixtures.Review("projector-night-square.png", image.Bitmap);
			// Ground 10 m below, origin 10.6 m above it at FOV 1.5: the footprint is about 9.9 m either side.
			static string Hue(SKColor c) => c.Red > 0 && c.Green > 0 && c.Blue == 0 ? "yellow" : c.Red > 0 && c.Green == 0 && c.Blue == 0 ? "red"
				: c.Green > 0 && c.Red == 0 && c.Blue == 0 ? "green" : c.Blue > 0 && c.Red == 0 && c.Green == 0 ? "blue" : c.ToString();
			Assert.That(Hue(At(image, 60, 196)), Is.EqualTo("red"), "north-west");
			Assert.That(Hue(At(image, 68, 196)), Is.EqualTo("green"), "north-east");
			Assert.That(Hue(At(image, 60, 188)), Is.EqualTo("blue"), "south-west");
			Assert.That(Hue(At(image, 68, 188)), Is.EqualTo("yellow"), "south-east");
			// Outside the rectangle nothing, although a point light of the same radius reaches 30 m.
			foreach (var (x, y) in new[] { (64 + 12, 192), (64 - 12, 192), (64, 192 + 12), (64, 192 - 12), (64 + 12, 192 + 12) })
				Assert.That(At(image, x, y), Is.EqualTo(Black), $"{x},{y}");
			using var point = await RenderAsync(TestFrames.PitchBlack(), new[] { PointLight(64, 192, 40) });
			Assert.That(At(point, 64 + 12, 192), Is.Not.EqualTo(Black));
		}

		[Test]
		public async Task AMissingAnUndecodableAndANonTextureImageAllProjectTheSameGrey() {
			var lights = new[] { Projector(128, 128, 40, Missing) };
			using var missing = await RenderAsync(TestFrames.PitchBlack(), lights);
			// Neutral light, to the rounding of the per-channel calibration (the default sky's reference irradiance is not quite grey).
			var lit = At(missing, 128, 128);
			Assert.That(lit.Red, Is.GreaterThan(0));
			Assert.That(lit.Green, Is.EqualTo(lit.Red).Within(2));
			Assert.That(lit.Blue, Is.EqualTo(lit.Red).Within(2));
			string expected = EnvironmentScene.Hash(missing);
			await using (var corrupt = Cache(new StratusAsset { Id = Missing, Type = 0, Data = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 } })) {
				using var image = await RenderAsync(TestFrames.PitchBlack(), lights, corrupt);
				Assert.That(EnvironmentScene.Hash(image), Is.EqualTo(expected), "undecodable");
			}
			await using (var notTexture = Cache(new StratusAsset { Id = Missing, Type = 49, Data = QuadrantCodestream.Value })) {
				using var image = await RenderAsync(TestFrames.PitchBlack(), lights, notTexture);
				Assert.That(EnvironmentScene.Hash(image), Is.EqualTo(expected), "not a texture");
			}
		}

		[Test]
		public async Task WithoutProjectorsOrWithEnvironmentsDisabledNothingChanges() {
			var points = new[] { PointLight(64, 64, 40), PointLight(150, 170, 36, 12) };
			// Disabled: no frame, no light read, the projector is never looked at, and its image never requested.
			var requested = new List<Guid>();
			await using (var cache = Cache(requested: requested)) {
				using var disabled = await RenderAsync(null, ReviewLights(), cache);
				using var bare = await RenderAsync(null, null);
				Assert.That(EnvironmentScene.Hash(disabled), Is.EqualTo(EnvironmentScene.Hash(bare)));
				Assert.That(requested, Is.Empty);
			}
			// Point lights only: a light-image parameter with a null texture is an ordinary point light, pixel for pixel.
			var nullImage = points.Select(p => new PrimLight(Guid.NewGuid(), p.GroupPosition, default, null,
				ExtraParamsLightTests.Blob((0x20, p.ExtraParams[7..23]), (0x40, ExtraParamsLightImageTests.ImageValue(Guid.Empty, 0.3f, 2f, 1f))))).ToArray();
			using var plain = await RenderAsync(TestFrames.PitchBlack(), points);
			using var withNullImage = await RenderAsync(TestFrames.PitchBlack(), nullImage);
			Assert.That(EnvironmentScene.Hash(withNullImage), Is.EqualTo(EnvironmentScene.Hash(plain)));
			// A projector that gives no light (non-finite FOV, FOV 0, or a light image without a light) adds nothing.
			var dark = points.Concat(new[] {
				Projector(100, 100, 40, Quadrants, fov: float.NaN), Projector(110, 100, 40, Quadrants, fov: 0),
				new PrimLight(Guid.NewGuid(), new Vector3(120, 100, 40), default, null,
					ExtraParamsLightTests.Blob((0x40, ExtraParamsLightImageTests.ImageValue(Quadrants, 1f, 0f, 0f)))),
			});
			using var none = await RenderAsync(TestFrames.PitchBlack(), dark);
			Assert.That(EnvironmentScene.Hash(none), Is.EqualTo(EnvironmentScene.Hash(plain)));
		}

		[Test]
		public async Task ReviewImageOfProjectorsAtNight() {
			using var image = await RenderAsync(TestFrames.PitchBlack(), ReviewLights());
			// Right: every light as the map drew it before ADR 0047, a point light.
			using var point = await RenderAsync(TestFrames.PitchBlack(), ReviewLights().Select(l => new PrimLight(Guid.NewGuid(), l.GroupPosition, l.Position,
				l.RootRotation, ExtraParamsLightTests.Blob((0x20, l.ExtraParams[7..23])), l.Rotation, l.Scale)));
			using (var strip = new SKBitmap(512, 256)) {
				using (var canvas = new SKCanvas(strip)) { canvas.DrawBitmap(image.Bitmap, 0, 0); canvas.DrawBitmap(point.Bitmap, 256, 0); }
				Fixtures.Review("projector-night.png", strip);
			}
			// The grey projector is neutral, the blurred one mixes its quadrants and fades at its border, the aspect-2 one is twice as wide as tall.
			var grey = At(image, 192, 64);
			Assert.That(grey.Red, Is.GreaterThan(0));
			Assert.That(grey.Green, Is.EqualTo(grey.Red).Within(2));
			Assert.That(grey.Blue, Is.EqualTo(grey.Red).Within(2));
			// 2 m into the red quadrant the sharp image is pure red; the blurred one mixes in its green neighbour.
			Assert.That(At(image, 62, 194).Green, Is.EqualTo(0));
			var blurred = At(image, 190, 194);
			Assert.That(blurred.Red > 0 && blurred.Green > 0, $"{blurred}");
			Assert.That(At(image, 64 + 15, 64), Is.Not.EqualTo(Black), "aspect 2: 15 m east still lit");
			Assert.That(At(image, 64, 64 + 15), Is.EqualTo(Black), "aspect 2: 15 m north not");
			// The child under a root yawed 90 degrees: its local +X runs north, so the image's left edge (red, blue) lies south.
			Assert.That(At(image, 126, 223).Red, Is.GreaterThan(0));
			Assert.That(At(image, 126, 223).Green, Is.EqualTo(0));
			// The horizontal projector 2 m up lights the ground ahead of it (north) only.
			Assert.That(At(image, 128, 40), Is.Not.EqualTo(Black));
			Assert.That(At(image, 128, 22), Is.EqualTo(Black));
			Assert.That(EnvironmentScene.Hash(image), Is.EqualTo(ReviewGolden), "inspect projector-night.png before re-recording");
		}

		/// <summary>Pixel hash of the left half of <c>projector-night.png</c>, recorded after the image was inspected (ADR 0047).</summary>
		private const string ReviewGolden = "B9A6541D1CD4541CCB314728B8BC9C9FAD320B3FE160FFD203A258A09EF5DFE4";

		[Test]
		public async Task TheProjectorsImageIsReadOnceThroughTheCacheAndALateReadAfterCancellationIsNeverPersisted() {
			var requested = new List<Guid>();
			await using (var cache = Cache(requested: requested))
			using (await RenderAsync(TestFrames.PitchBlack(), new[] { Projector(64, 64, 40, Quadrants), Projector(192, 64, 40, Quadrants) }, cache)) { }
			Assert.That(requested, Is.EqualTo(new[] { Quadrants }), "one read for both projectors");

			// The render is cancelled while the projector's image is still being read: it stops, and the read that completes afterwards may
			// seed memory but has no live caller to give it persistence authority (AGENTS.md; TextureCache).
			var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var persisted = new List<Guid>();
			await using var slow = new TextureCache(async (id, _) => {
				reading.TrySetResult();
				await gate.Task.ConfigureAwait(false);
				return new StratusAsset { Id = id, Type = 0, Name = "late", Data = QuadrantCodestream.Value };
			}, persist: asset => { lock (persisted) persisted.Add(asset.Id); });
			using var cancel = new CancellationTokenSource();
			var render = RenderAsync(TestFrames.PitchBlack(), new[] { Projector(64, 64, 40, Quadrants) }, slow, cancellationToken: cancel.Token);
			await reading.Task.WaitAsync(TimeSpan.FromSeconds(60));
			cancel.Cancel();
			Assert.That(async () => { using var _ = await render; }, Throws.InstanceOf<OperationCanceledException>());
			gate.SetResult();
			for (int i = 0; i < 600 && slow.PendingCount > 0; ++i) await Task.Delay(50);
			Assert.That(slow.PendingCount, Is.Zero);
			Assert.That(persisted, Is.Empty);
		}
	}
}
