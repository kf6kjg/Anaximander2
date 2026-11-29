using System;
using System.Linq;
using System.Threading;
using Anaximander;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Rendering {
	/// <summary>The caster height field the rasterizer captures for E4 (ADR 0035): what it holds, and that it follows the picture's visibility rules.</summary>
	[TestFixture, Category("Rendering")]
	public class HeightFieldTests {
		private const int Size = 256;

		private static float[] Field(SurfaceRasterizer rasterizer, Terrain terrain, double floor = double.NegativeInfinity) {
			var field = new float[Size * Size];
			rasterizer.BuildHeightField(terrain, field, floor, CancellationToken.None);
			return field;
		}

		// A quad over world [x0, x1] x [y0, y1] at height z, as the two counterclockwise triangles the renderer submits.
		private static void Quad(SurfaceRasterizer r, float x0, float y0, float x1, float y1, float z, SKColor color) {
			r.AddTriangle(new Vector3(x0, y0, z), new Vector3(x1, y0, z), new Vector3(x1, y1, z), color);
			r.AddTriangle(new Vector3(x0, y0, z), new Vector3(x1, y1, z), new Vector3(x0, y1, z), color);
		}

		private static float At(float[] field, int worldX, int worldY) => field[(Size - 1 - worldY) * Size + worldX];

		[Test]
		public void WithoutAnyTriangleTheFieldIsTheTerrainAtEveryPixelCentre() {
			var terrain = Fixtures.Terrain((x, y) => 10 + x * 0.25 + y * 0.125, water: 0);
			var field = Field(new SurfaceRasterizer(Size, Size), terrain);
			for (int y = 0; y < Size; y += 17)
				for (int x = 0; x < Size; x += 13)
					Assert.That(field[y * Size + x], Is.EqualTo((float)SurfaceRasterizer.TerrainDepthAt(terrain, x, y, Size, Size)), $"{x},{y}");
			// North is row 0: the terrain rises toward +y (north) and +x (east).
			Assert.That(field[0 * Size + 200], Is.GreaterThan(field[255 * Size + 200]));
			Assert.That(field[100 * Size + 250], Is.GreaterThan(field[100 * Size + 5]));
		}

		[Test]
		public void AnOpaqueTopSurfaceAboveTheTerrainIsInTheFieldAtItsHeightAndOneBelowTheTerrainIsNot() {
			var terrain = Fixtures.Terrain((_, _) => 30, water: 0);
			var r = new SurfaceRasterizer(Size, Size);
			Quad(r, 100, 200, 140, 220, 60, SKColors.Red);        // A roof 30 m over the ground.
			Quad(r, 20, 20, 60, 60, 10, SKColors.Blue);           // Buried 20 m under it.
			var field = Field(r, terrain);
			Assert.That(At(field, 120, 210), Is.EqualTo(60f));
			Assert.That(At(field, 100, 200), Is.EqualTo(60f).Or.EqualTo(30f), "an edge pixel is either in or out, by the rasterizer's own fill rule");
			Assert.That(At(field, 139, 219), Is.EqualTo(60f));
			Assert.That(At(field, 141, 210), Is.EqualTo(30f));
			Assert.That(At(field, 40, 40), Is.EqualTo(30f), "hidden by the terrain, as in the picture");
			// The row order: world y 200..220 is image rows 35..55.
			Assert.That(field[(Size - 1 - 210) * Size + 120], Is.EqualTo(60f));
			Assert.That(field.Count(v => v == 60f), Is.EqualTo(40 * 20).Within(60));
		}

		[Test]
		public void TheHigherOfOverlappingOpaqueSurfacesWinsWhateverTheSubmissionOrder() {
			var terrain = Fixtures.Terrain((_, _) => 30, water: 0);
			foreach (bool lowFirst in new[] { true, false }) {
				var r = new SurfaceRasterizer(Size, Size);
				if (lowFirst) { Quad(r, 100, 100, 140, 140, 45, SKColors.Red); Quad(r, 120, 120, 160, 160, 70, SKColors.Blue); }
				else { Quad(r, 120, 120, 160, 160, 70, SKColors.Blue); Quad(r, 100, 100, 140, 140, 45, SKColors.Red); }
				var field = Field(r, terrain);
				Assert.That(At(field, 110, 110), Is.EqualTo(45f));
				Assert.That(At(field, 130, 130), Is.EqualTo(70f), "the overlap");
				Assert.That(At(field, 150, 150), Is.EqualTo(70f));
			}
		}

		[Test]
		public void TranslucentAndInvisibleSurfacesDoNotBlock() {
			var terrain = Fixtures.Terrain((_, _) => 30, water: 0);
			var r = new SurfaceRasterizer(Size, Size);
			Quad(r, 20, 20, 60, 60, 80, new SKColor(255, 0, 0, 254));    // Almost opaque is still translucent: it blends, it does not block.
			Quad(r, 80, 20, 120, 60, 80, new SKColor(255, 0, 0, 128));
			Quad(r, 140, 20, 180, 60, 80, new SKColor(255, 0, 0, 2));
			Quad(r, 200, 20, 240, 60, 80, new SKColor(255, 0, 0, SurfaceRasterizer.InvisibleAlpha));   // Not even drawn.
			Quad(r, 20, 100, 60, 140, 80, new SKColor(255, 0, 0, 255));  // The one solid thing.
			var field = Field(r, terrain);
			foreach (int x in new[] { 40, 100, 160, 220 }) Assert.That(At(field, x, 40), Is.EqualTo(30f), $"x={x}");
			Assert.That(At(field, 40, 120), Is.EqualTo(80f));
		}

		[Test]
		public void AnAlphaMaskedTextureBlocksOnlyWhereItsTexelsAreOpaque() {
			var terrain = Fixtures.Terrain((_, _) => 30, water: 0);
			// Texels left to right: opaque, clear, half transparent, opaque. Only the opaque ones are a visible surface.
			var texture = Texture.FromRgba(4, 1, new byte[] { 255, 0, 0, 255, 0, 0, 0, 0, 0, 0, 255, 128, 0, 255, 0, 255 });
			var face = new Primitive.TextureEntry(new UUID(Texture.BLANK_TEXTURE_ID)).DefaultTexture;
			var sampler = new FaceTextureSampler(texture, face);
			var r = new SurfaceRasterizer(Size, Size);
			// A 64 m wide quad at 70 m, one texel per 16 m, u running west to east.
			TextureCoordinate Uv(float x) => new((x - 100) / 64d, 0.5);
			var a = new Vector3(100, 100, 70); var b = new Vector3(164, 100, 70); var c = new Vector3(164, 120, 70); var d = new Vector3(100, 120, 70);
			r.AddTriangle(a, b, c, Uv(a.X), Uv(b.X), Uv(c.X), sampler);
			r.AddTriangle(a, c, d, Uv(a.X), Uv(c.X), Uv(d.X), sampler);
			var field = Field(r, terrain);
			Assert.That(At(field, 108, 110), Is.EqualTo(70f), "opaque texel");
			Assert.That(At(field, 124, 110), Is.EqualTo(30f), "clear texel");
			Assert.That(At(field, 140, 110), Is.EqualTo(30f), "half transparent texel");
			Assert.That(At(field, 156, 110), Is.EqualTo(70f), "opaque texel");
		}

		[Test]
		public void TheFieldIsClampedUpToTheWaterSurfaceAndNonFiniteTerrainIsTheFloor() {
			var terrain = Fixtures.Terrain((x, _) => x < 128 ? 5 : x < 200 ? 30 : double.NaN, water: 20);
			var r = new SurfaceRasterizer(Size, Size);
			Quad(r, 20, 20, 60, 60, 15, SKColors.Red);     // Under the water: standing in it, below its surface.
			Quad(r, 20, 100, 60, 140, 55, SKColors.Red);   // Over the water.
			var field = Field(r, terrain, floor: 20);
			Assert.That(At(field, 10, 200), Is.EqualTo(20f), "sea bed 5 m: the water surface is what a shadow falls on");
			Assert.That(At(field, 40, 40), Is.EqualTo(20f), "a prim whose top is under the surface casts nothing");
			Assert.That(At(field, 40, 120), Is.EqualTo(55f));
			Assert.That(At(field, 150, 200), Is.EqualTo(30f));
			Assert.That(field.All(float.IsFinite), Is.True);
			// Without a floor the terrain is as it is.
			Assert.That(At(Field(r, terrain), 10, 200), Is.EqualTo(5f));
		}

		[Test]
		public void BuildingTheFieldDoesNotChangeWhatDrawProducesAndMayBeRepeated() {
			var terrain = Fixtures.Terrain((x, y) => 20 + x / 8.0, water: 0);
			SurfaceRasterizer Scene() {
				var r = new SurfaceRasterizer(Size, Size);
				Quad(r, 100, 100, 140, 140, 70, new SKColor(200, 30, 30, 255));
				Quad(r, 120, 120, 160, 160, 80, new SKColor(30, 30, 200, 128));
				Quad(r, 30, 30, 90, 70, 60, new SKColor(30, 200, 30, 255));
				return r;
			}
			using var plain = new DirectBitmap(Size, Size);
			plain.Bitmap.Erase(new SKColor(9, 9, 9));
			Scene().Draw(terrain, plain, CancellationToken.None);
			using var after = new DirectBitmap(Size, Size);
			after.Bitmap.Erase(new SKColor(9, 9, 9));
			var withField = Scene();
			var first = Field(withField, terrain);
			var second = Field(withField, terrain);
			Assert.That(second, Is.EqualTo(first));
			withField.Draw(terrain, after, CancellationToken.None);
			Assert.That(after.Bitmap.Bytes, Is.EqualTo(plain.Bitmap.Bytes));
			// Adding a triangle after a build is honoured by the next one.
			Quad(withField, 200, 200, 230, 230, 90, SKColors.White);
			Assert.That(At(Field(withField, terrain), 215, 215), Is.EqualTo(90f));
		}

		[Test]
		public void AMismatchedFieldIsRefusedAndCancellationIsHonoured() {
			var terrain = Fixtures.Terrain((_, _) => 30, water: 0);
			var r = new SurfaceRasterizer(Size, Size);
			Assert.Throws<ArgumentException>(() => r.BuildHeightField(terrain, new float[10], 0, CancellationToken.None));
			using var cts = new CancellationTokenSource(); cts.Cancel();
			Assert.Throws<OperationCanceledException>(() => r.BuildHeightField(terrain, new float[Size * Size], 0, cts.Token));
		}
	}
}
