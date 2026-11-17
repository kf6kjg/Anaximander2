using System;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using Anaximander;
using DataReader;
using InWorldz.Data.Assets.Stratus;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Rendering {
	[TestFixture, Category("Rendering")]
	public class VisibilityTests {
		private static Prim Box(float x, float z, Color4 tint, Guid? texture = null, Quaternion? rotation = null) {
			var prim = (Prim)Activator.CreateInstance(typeof(Prim), nonPublic: true);
			Fixtures.Set(prim, "Shape", PrimShape.Box);
			Fixtures.Set(prim, "GroupPosition", new Vector3(x, 128, z));
			Fixtures.Set(prim, "Rotation", rotation ?? new Quaternion(0, 0, 0, 1));
			Fixtures.Set(prim, "Scale", new Vector3(32, 32, 2));
			var entry = new Primitive.TextureEntry(new UUID(texture ?? Guid.Parse(Texture.BLANK_TEXTURE_ID)));
			entry.DefaultTexture.RGBA = tint;
			Fixtures.Set(prim, "Texture", entry.GetBytes());
			return prim;
		}

		private static async Task<DirectBitmap> RenderAsync(TextureCache cache, Terrain terrain, params Prim[] prims) {
			var image = new DirectBitmap(256, 256);
			try {
				await new OBBRenderer(Fixtures.Config("."), cache).RenderAsync(terrain, Vector2.Zero, prims, image);
				return image;
			}
			catch {
				image.Dispose();
				throw;
			}
		}

		private static TextureCache EmptyCache() => new((_, _) => Task.FromResult<StratusAsset>(null));

		// Lossless OpenJPEG 2x2 JP2 images with straight red and the indicated alpha.
		private static StratusAsset RedAsset(bool transparent) => new() {
			Id = Guid.NewGuid(), Type = 0,
			Data = Convert.FromBase64String(transparent
				? "AAAADGpQICANCocKAAAAFGZ0eXBqcDIgAAAAAGpwMiAAAABPanAyaAAAABZpaGRyAAAAAgAAAAIABAcHAAAAAAAPY29scgEAAAAAABAAAAAiY2RlZgAEAAAAAAABAAEAAAACAAIAAAADAAMAAQAAAAAAoGpwMmP/T/9RADIAAAAAAAIAAAACAAAAAAAAAAAAAAACAAAAAgAAAAAAAAAAAAQHAQEHAQEHAQEHAQH/UgAMAAAAAQABBAQAAf9cAAdAQEhIUP9kACUAAUNyZWF0ZWQgYnkgT3BlbkpQRUcgdmVyc2lvbiAyLjUuNP+QAAoAAAAAACIAAf+Tz7QEAN+ACAffgAgH34AIB4CAgID/2Q=="
				: "AAAADGpQICANCocKAAAAFGZ0eXBqcDIgAAAAAGpwMiAAAABPanAyaAAAABZpaGRyAAAAAgAAAAIABAcHAAAAAAAPY29scgEAAAAAABAAAAAiY2RlZgAEAAAAAAABAAEAAAACAAIAAAADAAMAAQAAAAAAnWpwMmP/T/9RADIAAAAAAAIAAAACAAAAAAAAAAAAAAACAAAAAgAAAAAAAAAAAAQHAQEHAQEHAQEHAQH/UgAMAAAAAQABBAQAAf9cAAdAQEhIUP9kACUAAUNyZWF0ZWQgYnkgT3BlbkpQRUcgdmVyc2lvbiAyLjUuNP+QAAoAAAAAAB8AAf+Tz7QEAN+ACAffgAgHgICAgID/2Q==")
		};

		[Test]
		public void TextureSummaryUsesEveryPixelAndWeightsColorByAlpha() {
			using var bitmap = new SKBitmap(new SKImageInfo(3, 1, SKColorType.Bgra8888, SKAlphaType.Unpremul));
			bitmap.SetPixel(0, 0, new SKColor(255, 0, 0, 0));
			bitmap.SetPixel(1, 0, new SKColor(0, 255, 0, 128));
			bitmap.SetPixel(2, 0, new SKColor(0, 0, 255, 250));

			var summary = Texture.FromBitmap(bitmap);

			Assert.That(summary.AverageColor.ToArgb(), Is.EqualTo(Color.FromArgb(126, 0, 86, 168).ToArgb()));
			Assert.That(summary.OpaqueShare, Is.EqualTo(1d / 3));
		}

		[TestCase("e97cf410-8e61-7005-ec06-629eba4cd1fb", 1f)]
		[TestCase("38b86f85-2575-52a9-a531-23108d8da837", 1f)]
		[TestCase("3a367d1c-bef1-6d43-7595-e88c1e3aadb3", 1f)]
		[TestCase("8dcd4a48-2d37-4909-9f78-f7a9eb4ef903", 1f)]
		[TestCase("b15ca21d-a787-4106-a0dc-f32d7ac6509a", 0f)]
		[TestCase("b15ca21d-a787-4106-a0dc-f32d7ac6509a", 0.004f)]
		public async Task KnownInvisibleFaceDoesNotLookUpTheAssetOrPaint(string id, float alpha) {
			await using var cache = new TextureCache((id, _) => throw new InvalidOperationException($"Unexpected asset lookup {id}"));
			using var image = await RenderAsync(cache, Fixtures.Terrain(),
				Box(128, 35, new Color4(1f, 0f, 0f, alpha), Guid.Parse(id)));

			Assert.That(image.Bitmap.GetPixel(128, 128), Is.EqualTo(Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia()));
		}

		[Test]
		public async Task FullyTransparentDecodedTextureDoesNotPaint() {
			var asset = RedAsset(transparent: true);
			await using var cache = new TextureCache((id, _) => Task.FromResult(id == asset.Id ? asset : null));
			using var image = await RenderAsync(cache, Fixtures.Terrain(),
				Box(128, 35, new Color4(1f, 1f, 1f, 1f), asset.Id));

			var summary = await cache.GetAsync(asset.Id);
			Assert.That(summary.AverageColor.A, Is.Zero);
			Assert.That(summary.OpaqueShare, Is.Zero);
			Assert.That(image.Bitmap.GetPixel(128, 128), Is.EqualTo(Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia()));
			Fixtures.Review("visibility-transparent-texture.png", image.Bitmap);
		}

		[Test]
		public async Task FaceAlphaMultipliesDecodedTextureAlpha() {
			var asset = RedAsset(transparent: false);
			await using var cache = new TextureCache((id, _) => Task.FromResult(id == asset.Id ? asset : null));
			using var image = await RenderAsync(cache, Fixtures.Terrain(),
				Box(128, 35, new Color4(1f, 1f, 1f, 0.5f), asset.Id),
				Box(128, 25, new Color4(0f, 1f, 0f, 1f)));

			var summary = await cache.GetAsync(asset.Id);
			Assert.That(summary.AverageColor.A, Is.EqualTo(128));
			var pixel = image.Bitmap.GetPixel(128, 128);
			Assert.That(pixel.Red, Is.EqualTo(64).Within(1));
			Assert.That(pixel.Green, Is.EqualTo(191).Within(1));
			Assert.That(pixel.Blue, Is.Zero);
		}

		[Test]
		public async Task CrossingBoxFacesUseLocalDepthRegardlessOfInputOrder() {
			await using var cache = EmptyCache();
			var terrain = Fixtures.Terrain();
			float halfAngle = MathF.PI / 12;
			var red = Box(128, 36, new Color4(1f, 0f, 0f, 1f),
				rotation: new Quaternion(0, MathF.Sin(halfAngle), 0, MathF.Cos(halfAngle)));
			var blue = Box(128, 36, new Color4(0f, 0f, 1f, 1f),
				rotation: new Quaternion(0, -MathF.Sin(halfAngle), 0, MathF.Cos(halfAngle)));
			using var first = await RenderAsync(cache, terrain, red, blue);
			using var reverse = await RenderAsync(cache, terrain, blue, red);

			foreach (var image in new[] { first, reverse }) {
				Assert.That(image.Bitmap.GetPixel(120, 128), Is.EqualTo(SKColors.Red));
				Assert.That(image.Bitmap.GetPixel(136, 128), Is.EqualTo(SKColors.Blue));
			}
			Fixtures.Review("visibility-crossing-depth.png", first.Bitmap);
		}

		[Test]
		public async Task TranslucentLayersBlendBackToFrontWithoutDoublingSharedEdges() {
			await using var cache = EmptyCache();
			var terrain = Fixtures.Terrain();
			var green = Box(128, 30, new Color4(0f, 1f, 0f, 1f));
			var blue = Box(128, 35, new Color4(0f, 0f, 1f, 0.5f));
			var red = Box(128, 40, new Color4(1f, 0f, 0f, 0.5f));
			var hidden = Box(128, 25, new Color4(1f, 1f, 1f, 0.5f));
			using var image = await RenderAsync(cache, terrain, red, hidden, blue, green);

			// The quad diagonal passes through the exact center of pixel (125, 130).
			var pixel = image.Bitmap.GetPixel(125, 130);
			Assert.That(image.Bitmap.GetPixel(124, 130), Is.EqualTo(pixel));
			Assert.That(pixel.Red, Is.EqualTo(128).Within(1));
			Assert.That(pixel.Green, Is.EqualTo(64).Within(1));
			Assert.That(pixel.Blue, Is.EqualTo(64).Within(1));
			Assert.That(pixel.Alpha, Is.EqualTo(255));
			Fixtures.Review("visibility-alpha-depth.png", image.Bitmap);
		}

		[Test]
		public async Task TerrainOccludesOnlyTheBuriedPortionOfAFace() {
			await using var cache = EmptyCache();
			var terrain = Fixtures.Terrain((x, _) => x < 128 ? 40 : 20);
			using var image = await RenderAsync(cache, terrain,
				Box(128, 35, new Color4(1f, 0f, 0f, 1f)),
				Box(80, 30, new Color4(1f, 0f, 0f, 1f)));

			Assert.That(image.Bitmap.GetPixel(80, 128), Is.EqualTo(Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia()));
			Assert.That(image.Bitmap.GetPixel(120, 128), Is.EqualTo(Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia()));
			Assert.That(image.Bitmap.GetPixel(136, 128), Is.EqualTo(SKColors.Red));
			Fixtures.Review("visibility-terrain-depth.png", image.Bitmap);
		}

		[Test]
		public async Task WaterAttenuatesSubmergedGeometryAboveTerrain() {
			await using var cache = EmptyCache();
			var terrain = Fixtures.Terrain((_, _) => 5, water: 20);
			var red = new Color4(1f, 0f, 0f, 1f);
			using var image = await RenderAsync(cache, terrain, Box(24, 3, red), Box(76, 8, red),
				Box(128, 18, red), Box(180, 22, red));

			var water = image.Bitmap.GetPixel(235, 128);
			var deep = image.Bitmap.GetPixel(76, 128);
			var shallow = image.Bitmap.GetPixel(128, 128);
			Assert.That(image.Bitmap.GetPixel(24, 128), Is.EqualTo(water));
			Assert.That(image.Bitmap.GetPixel(180, 128), Is.EqualTo(SKColors.Red));
			Assert.That(deep.Red, Is.GreaterThan(water.Red));
			Assert.That(shallow.Red, Is.GreaterThan(deep.Red).And.LessThan(255));
			Fixtures.Review("visibility-water-depth.png", image.Bitmap);
		}

		[Test]
		public async Task NonUnitOriginalRotationsCannotLiftBuriedGeometryOrScaleChildOffsets() {
			await using var cache = EmptyCache();
			var red = new Color4(1f, 0f, 0f, 1f);
			var buried = Box(100, 15, red, rotation: new Quaternion(0, 0, 0, 2));
			Fixtures.Set(buried, "Scale", new Vector3(32, 32, 4));
			var child = Box(160, 15, red, rotation: new Quaternion(0, 0, 0, 0.5f));
			Fixtures.Set(child, "RootRotation", new Quaternion(0, 0, 0, 2));
			Fixtures.Set(child, "Position", new Vector3(0, 0, 2));
			var valid = Box(220, 35, red, rotation: new Quaternion(0, 0, 0, 1.0001f));
			var nearUnitBuried = Box(40, -44.05f, red, rotation: new Quaternion(0, 0, 0, 1.0004f));
			Fixtures.Set(nearUnitBuried, "Scale", new Vector3(32, 32, 128));
			using var image = await RenderAsync(cache, Fixtures.Terrain(), buried, child, valid, nearUnitBuried);
			Assert.That(image.Bitmap.GetPixel(40, 128), Is.EqualTo(Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia()));
			Assert.That(image.Bitmap.GetPixel(100, 128), Is.EqualTo(Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia()));
			Assert.That(image.Bitmap.GetPixel(160, 128), Is.EqualTo(Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia()));
			Assert.That(image.Bitmap.GetPixel(220, 128), Is.EqualTo(SKColors.Red));
		}

		[TestCase(false)]
		[TestCase(true)]
		public async Task LayerOverflowOmitsEntireObjectPixelAndHiddenLayersDoNotConsumeBudget(bool reverse) {
			await using var cache = EmptyCache();
			var opaque = Box(128, 28, new Color4(0f, 1f, 0f, 1f));
			Fixtures.Set(opaque, "Scale", new Vector3(128, 64, 2));
			var visible = Enumerable.Range(0, 17).Select(i => Box(128, 32 + i, new Color4(1, 0, 0, 0.1f))).ToArray();
			var hidden = Enumerable.Range(0, 17).Select(i => Box(128, 23, new Color4(0, 0, 1, 0.5f))).ToArray();
			Prim[] Order(int count) {
				var all = new[] { opaque }.Concat(visible.Take(count)).Concat(hidden);
				return (reverse ? all.Reverse() : all).ToArray();
			}
			using var atLimit = await RenderAsync(cache, Fixtures.Terrain(), Order(16));
			Assert.That(atLimit.Bitmap.GetPixel(128, 128), Is.Not.EqualTo(Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia()));
			Assert.That(atLimit.Bitmap.GetPixel(128, 128).Red, Is.GreaterThan(100));
			using var overflow = await RenderAsync(cache, Fixtures.Terrain(), Order(17));
			Assert.That(overflow.Bitmap.GetPixel(128, 128), Is.EqualTo(Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia()));
			Assert.That(overflow.Bitmap.GetPixel(80, 128), Is.EqualTo(SKColors.Lime));
		}

		[Test]
		public async Task InvalidTransformsAndTextureEntriesDoNotSuppressLaterPrims() {
			await using var cache = EmptyCache();
			var red = new Color4(1f, 0f, 0f, 1f);
			var invalidTransform = Box(34, 40, red, rotation: new Quaternion(0, 0, 0, float.NaN));
			var truncated = Box(75, 40, red);
			Fixtures.Set(truncated, "Texture", truncated.Texture.Take(23).ToArray());
			var nonfiniteRepeat = Box(120, 40, red);
			// With zero face overrides the default RepeatU starts at byte 22.
			nonfiniteRepeat.Texture[22] = 0;
			nonfiniteRepeat.Texture[23] = 0;
			nonfiniteRepeat.Texture[24] = 128;
			nonfiniteRepeat.Texture[25] = 127;
			var trailing = Box(165, 40, red);
			Fixtures.Set(trailing, "Texture", trailing.Texture.Append((byte)0x80).ToArray());
			using var image = await RenderAsync(cache, Fixtures.Terrain(),
				invalidTransform, truncated, nonfiniteRepeat, trailing, Box(215, 35, red));

			foreach (int x in new[] { 34, 75, 120, 165 })
				Assert.That(image.Bitmap.GetPixel(x, 128), Is.EqualTo(Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia()));
			Assert.That(image.Bitmap.GetPixel(215, 128), Is.EqualTo(SKColors.Red));
		}
	}
}
