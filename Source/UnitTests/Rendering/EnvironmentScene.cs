using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Configuration;
using DataReader;
using InWorldz.Data.Assets.Stratus;
using LibreMetaverse;
using SkiaSharp;

namespace UnitTests.Rendering {
	/// <summary>
	/// Brief 04 E1 scenes. This class uses only APIs that existed at the starting commit 2324f1b, so the same file renders the
	/// golden hashes in a disposable export of that commit (see EnvironmentWaterTests.GoldenHashes).
	/// </summary>
	internal static class EnvironmentScene {
		internal const double WaterHeight = 20;

		internal static Prim Box(float x, float y, float z, Color4 tint, float size = 24) {
			var prim = (Prim)Activator.CreateInstance(typeof(Prim), nonPublic: true);
			Fixtures.Set(prim, "Shape", PrimShape.Box);
			Fixtures.Set(prim, "GroupPosition", new Vector3(x, y, z));
			Fixtures.Set(prim, "Rotation", new Quaternion(0, 0, 0, 1));
			Fixtures.Set(prim, "Scale", new Vector3(size, size, 2));
			var entry = new Primitive.TextureEntry(new UUID(Guid.Parse(Texture.BLANK_TEXTURE_ID)));
			entry.DefaultTexture.RGBA = tint;
			Fixtures.Set(prim, "Texture", entry.GetBytes());
			return prim;
		}

		/// <summary>Islands and a seabed from about -13 to 52 m around a 20 m water level (half submerged), with the four fallback
		/// terrain colours graded by height.</summary>
		internal static Terrain Islands() {
			var terrain = Fixtures.Terrain((x, y) => 26 + 16 * Math.Sin(x / 37.0) + 10 * Math.Cos(y / 29.0) - x / 20.0, WaterHeight);
			foreach (string corner in new[] { "NW", "NE", "SW", "SE" }) {
				Fixtures.Set(terrain, "Elevation" + corner + "Low", 10d);
				Fixtures.Set(terrain, "Elevation" + corner + "High", 40d);
			}
			return terrain;
		}

		internal static Prim[] IslandPrims() => new[] {
			Box(174, 91, -4, new Color4(1f, 0f, 0f, 1f)),         // Deep (top 23 m under), opaque.
			Box(150, 120, 17, new Color4(1f, 1f, 0f, 1f)),        // Shallow (top 2 m under), opaque.
			Box(60, 40, 45, new Color4(0f, 0.8f, 0f, 1f)),        // Dry.
			Box(120, 100, 14, new Color4(0f, 0f, 1f, 0.5f), 40),  // Translucent, top 5 m under.
		};

		internal static AppConfiguration Config(string overlay = null) {
			var config = Fixtures.Config(".");
			config.MapTileInfo.OceanColorRed = 20; config.MapTileInfo.OceanColorGreen = 60; config.MapTileInfo.OceanColorBlue = 110;
			config.MapTileInfo.BeachColorRed = 60; config.MapTileInfo.BeachColorGreen = 150; config.MapTileInfo.BeachColorBlue = 170;
			if (overlay != null) config.MapTileInfo.WaterOverlay = overlay;
			return config;
		}

		/// <summary>A uniform premultiplied-white water overlay, written to a disposable file.</summary>
		internal static string WriteOverlay(string folder) {
			string path = Path.Combine(folder, "water-overlay.png");
			using var bitmap = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Unpremul));
			bitmap.Erase(new SKColor(255, 255, 255, 128));
			using var image = SKImage.FromBitmap(bitmap);
			using var data = image.Encode(SKEncodedImageFormat.Png, 100);
			using (var output = File.Create(path)) data.SaveTo(output);
			return path;
		}

		/// <summary>A 256 x 256 water overlay whose texels all differ: file pixel (x, r) is (x, r, 255 - x) at alpha 128, so a texel says which file
		/// column and row it came from (the render's overlay is the file resized to the pixel scale, which is the identity at 256).</summary>
		internal static string WriteGradientOverlay(string folder) {
			string path = Path.Combine(folder, "water-overlay-gradient.png");
			using var bitmap = new SKBitmap(new SKImageInfo(256, 256, SKColorType.Bgra8888, SKAlphaType.Unpremul));
			for (int r = 0; r < 256; ++r)
				for (int x = 0; x < 256; ++x) bitmap.SetPixel(x, r, new SKColor((byte)x, (byte)r, (byte)(255 - x), 128));
			using var image = SKImage.FromBitmap(bitmap);
			using var data = image.Encode(SKEncodedImageFormat.Png, 100);
			using (var output = File.Create(path)) data.SaveTo(output);
			return path;
		}

		internal static string Hash(DirectBitmap bitmap) => Convert.ToHexString(SHA256.HashData(bitmap.Bitmap.Bytes));

		/// <summary>The scene through the plain render path, as it is called at the starting commit.</summary>
		internal static async Task<DirectBitmap> RenderPlainAsync(AppConfiguration config) {
			await using var cache = new TextureCache((_, _) => Task.FromResult<StratusAsset>(null));
			var image = new DirectBitmap(256, 256);
			try {
				await new OBBRenderer(config, cache).RenderAsync(Islands(), new Vector2(1000, 1000), IslandPrims(), image);
				return image;
			} catch { image.Dispose(); throw; }
		}
	}
}
