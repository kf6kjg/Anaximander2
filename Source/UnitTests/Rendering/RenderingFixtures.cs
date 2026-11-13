using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using Anaximander;
using DataReader;
using InWorldz.Data.Assets.Stratus;
using LibreMetaverse;
using Nini.Config;
using SkiaSharp;

namespace UnitTests.Rendering {
	internal static class Fixtures {
		public static string Input(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);
		public static void Set(object target, string property, object value) => target.GetType().GetProperty(property).SetValue(target, value);
		public static StratusAsset Asset(Guid? id = null, string name = "texture.jp2", sbyte type = 0) => new() {
			Id = id ?? Guid.NewGuid(),
			Type = type,
			Name = "synthetic",
			Description = "CC0 fixture",
			Data = File.ReadAllBytes(Input(name)),
			CreateTime = new DateTime(2026, 11, 13)
		};
		public static IConfigSource Config(string folder, int pixels = 256, int maxZoom = 3, bool server = true, string format = "PNG") {
			var config = new IniConfigSource();
			config.AddConfig("Startup").Set("ServerMode", server);
			config.Configs["Startup"].Set("MaxParallelism", 1);
			config.AddConfig("Folders").Set("MapTilePath", folder);
			config.AddConfig("MapTileInfo").Set("PixelScale", pixels);
			config.Configs["MapTileInfo"].Set("ImageFormat", format);
			config.AddConfig("TileZooming").Set("HighestZoomLevel", maxZoom);
			return config;
		}
		public static Terrain Terrain(Func<int, int, double> height = null, double water = 0) {
			var terrain = (Terrain)Activator.CreateInstance(typeof(Terrain), BindingFlags.Instance | BindingFlags.NonPublic,
				binder: null, args: new object[] { null, Guid.Empty }, culture: null);
			var heights = (double[,])typeof(Terrain).GetField("_heightmap", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(terrain);
			for (int x = 0; x < 256; ++x)
				for (int y = 0; y < 256; ++y) heights[x, y] = height?.Invoke(x, y) ?? 20;
			Set(terrain, "WaterHeight", water);
			Set(terrain, "TerrainHeightMin", 0d);
			foreach (string corner in new[] { "NW", "NE", "SW", "SE" }) {
				Set(terrain, "Elevation" + corner + "Low", 500d);
				Set(terrain, "Elevation" + corner + "High", 600d);
			}
			return terrain;
		}
		public static Prim LinkedPrim(Guid texture) {
			var prim = (Prim)Activator.CreateInstance(typeof(Prim), nonPublic: true);
			Set(prim, "GroupPosition", new Vector3(100, 120, 30));
			Set(prim, "Position", new Vector3(8, 2, 4));
			Set(prim, "RootRotation", new Quaternion(0, 0, (float)Math.Sin(Math.PI / 4), (float)Math.Cos(Math.PI / 4)));
			Set(prim, "Rotation", new Quaternion(0, 0, (float)Math.Sin(Math.PI / 8), (float)Math.Cos(Math.PI / 8)));
			Set(prim, "Scale", new Vector3(4, 2, 6));
			var entry = new Primitive.TextureEntry(new UUID(texture));
			entry.DefaultTexture.RGBA = new Color4(1f, 0f, 0f, 1f);
			Set(prim, "Texture", entry.GetBytes());
			return prim;
		}
		public static RDBMap Map(params (int X, int Y, Guid Id)[] coordinates) {
			// No DB constructor/query: synthetic published reader state for the real zoom generator.
			var map = (RDBMap)RuntimeHelpers.GetUninitializedObject(typeof(RDBMap));
			var regions = new ConcurrentDictionary<Guid, Region>();
			var locations = new ConcurrentDictionary<Vector2, Region>();
			foreach (var point in coordinates) {
				var region = (Region)Activator.CreateInstance(typeof(Region), BindingFlags.Instance | BindingFlags.NonPublic,
					binder: null, args: new object[] { null }, culture: null);
				Set(region, "Id", point.Id); Set(region, "Location", new Vector2(point.X, point.Y));
				regions[point.Id] = region; locations[new Vector2(point.X, point.Y)] = region;
			}
			typeof(RDBMap).GetField("MAP", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(map, regions);
			typeof(RDBMap).GetField("COORD_MAP", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(map, locations);
			return map;
		}
		public static void Review(string name, SKBitmap bitmap) {
			string folder = Environment.GetEnvironmentVariable("ANAX_RENDER_REVIEW_DIR");
			if (string.IsNullOrEmpty(folder)) return;
			Directory.CreateDirectory(folder);
			using var image = SKImage.FromBitmap(bitmap);
			using var data = image.Encode(SKEncodedImageFormat.Png, 100);
			using var output = File.Create(Path.Combine(folder, name)); data.SaveTo(output);
		}
	}
}
