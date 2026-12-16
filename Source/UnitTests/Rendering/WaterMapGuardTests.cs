using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using Chattel.Stratus;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using UnitTests.Eep;

namespace UnitTests.Rendering {
	/// <summary>
	/// Guards against water silently losing its wavelets (ADR 0066). A water normal map that the asset store cannot serve is drawn as the viewer's
	/// grey image: flat sky-blue water with no pattern, and nothing but a quiet warning to say so. These render the water of a region with no
	/// environment row and of a region with a stored cycle on the production path (resolution, then the render), with a real, non-flat normal
	/// map available through the texture cache, and fail when the water comes out without the map's pattern or equals the grey render.
	/// </summary>
	[TestFixture, Category("Rendering")]
	public class WaterMapGuardTests {
		/// <summary>The map the grid's default names in these tests: any id the default names must be the one the cache is asked for.</summary>
		private static readonly Guid GridMap = Guid.Parse("f00d1e55-0000-4000-8000-000000000001");

		/// <summary>The id the dev grid serves Halcyon's default water normal map under (ADR 0066): the built-in fallback must name what a grid serves.</summary>
		private static readonly Guid DevGridMap = Guid.Parse("44452053-e1d5-5a13-baab-68776261dd79");

		private static StratusAsset Settings(string text) =>
			new() { Id = GridDefaultEnvironment.AssetId, Type = GridDefaultEnvironment.SettingsAssetType, Name = "default day", Data = Encoding.UTF8.GetBytes("<? llsd/notation ?>\n" + text) };

		/// <summary>A day cycle (the murky fixture) whose water names <see cref="GridMap"/>, as a grid whose default differs from the built-in one.</summary>
		private static string GridDay() => LlsdNotationTests.Fixture("murky-water.llsd").Replace("'water_fog_density':r14.0}", $"'water_fog_density':r14.0,'normal_map':u{GridMap}}}");

		/// <summary>A cache serving the ripple map under <paramref name="mapIds"/>, the grid's default day cycle when given, and nothing else.</summary>
		private static TextureCache Serving(StratusAsset day, params Guid[] mapIds) => new((id, _) =>
			Task.FromResult(id == GridDefaultEnvironment.AssetId ? day : mapIds.Contains(id) ? WaterTestMaps.Asset(id) : null));

		private static async Task<(DirectBitmap Image, List<string> Warnings, OBBRenderer Renderer)> RenderRegionAsync(TextureCache cache, EnvironmentRow row, bool pinBuiltIn) {
			var config = Fixtures.Config(".");
			config.Environment.Enabled = true;
			var warnings = new List<string>();
			var renderer = new OBBRenderer(config, cache) {
				EnvironmentWarning = warnings.Add,
				EnvironmentSource = (_, _) => Task.FromResult(row),
				ParcelSource = (_, _) => Task.FromResult(ParcelEnvironmentSet.Empty),
			};
			if (pinBuiltIn) renderer.GridDefault = GridDefaultEnvironment.Fixed(DefaultEnvironment.BuiltIn);
			// The production sequence of RenderTileFromAsync after its database reads: the region's resolved environment, then the render.
			var field = await renderer.ResolveEnvironmentFieldAsync(new Region(null) { Id = Guid.NewGuid() }, CancellationToken.None);
			var image = new DirectBitmap(256, 256);
			try {
				await renderer.RenderAsync(EnvironmentScene.Islands(), new Vector2(1000, 1000), EnvironmentScene.IslandPrims(), image, CancellationToken.None, field,
					Array.Empty<PrimLight>());
				return (image, warnings, renderer);
			} catch { image.Dispose(); throw; }
		}

		private static EnvironmentRow StoredCycle(string dayCycle) {
			var table = new System.Data.DataTable();
			table.Columns.Add("env_version", typeof(int)); table.Columns.Add("day_asset_id", typeof(string)); table.Columns.Add("allow_parcel_override", typeof(bool));
			table.Columns.Add("day_cycle_bytes", typeof(long)); table.Columns.Add("day_cycle", typeof(string));
			table.Columns.Add("script_overrides_bytes", typeof(long)); table.Columns.Add("script_overrides", typeof(string));
			table.Rows.Add(1, Guid.Empty.ToString(), true, dayCycle.Length, dayCycle, DBNull.Value, DBNull.Value);
			using var reader = table.CreateDataReader();
			reader.Read();
			return EnvironmentRow.FromRecord(reader, true);
		}

		/// <summary>The standard deviation of the displayed luminance over the deep open water of <see cref="EnvironmentScene.Islands"/>, and the pixels it used.</summary>
		private static (double Sigma, int Pixels) WaterSpread(DirectBitmap image) {
			var terrain = EnvironmentScene.Islands();
			var values = new List<double>();
			for (int y = 0; y < 256; ++y)
				for (int x = 0; x < 256; ++x) {
					if (terrain.GetBlendedHeight(x, 255 - y) > EnvironmentScene.WaterHeight - 6) continue;
					var c = image.Bitmap.GetPixel(x, y);
					values.Add(0.2126 * c.Red + 0.7152 * c.Green + 0.0722 * c.Blue);
				}
			double mean = values.Average();
			return (Math.Sqrt(values.Sum(v => (v - mean) * (v - mean)) / values.Count), values.Count);
		}

		/// <summary>The mean absolute per-channel difference over the same deep water.</summary>
		private static double WaterDifference(DirectBitmap a, DirectBitmap b) {
			var terrain = EnvironmentScene.Islands();
			double sum = 0; int count = 0;
			for (int y = 0; y < 256; ++y)
				for (int x = 0; x < 256; ++x) {
					if (terrain.GetBlendedHeight(x, 255 - y) > EnvironmentScene.WaterHeight - 6) continue;
					var p = a.Bitmap.GetPixel(x, y); var q = b.Bitmap.GetPixel(x, y);
					sum += Math.Abs(p.Red - q.Red) + Math.Abs(p.Green - q.Green) + Math.Abs(p.Blue - q.Blue); ++count;
				}
			return sum / count / 3;
		}

		/// <summary>Asserts the water carries the map's pattern: it is not the grey render's, and its pixels vary where the grey image's do not.</summary>
		private static void AssertPatterned(DirectBitmap mapped, DirectBitmap grey, string what) {
			var (patterned, pixels) = WaterSpread(mapped);
			var (flat, _) = WaterSpread(grey);
			double difference = WaterDifference(mapped, grey);
			TestContext.Out.WriteLine($"{what}: {pixels} water pixels, spread {patterned:0.00} against grey {flat:0.00}, mean difference {difference:0.00}");
			Assert.That(pixels, Is.GreaterThan(5000), "the scene has open water to judge");
			Assert.That(difference, Is.GreaterThan(3.0), $"{what}: the water equals the grey-image render, so its normal map was lost");
			Assert.That(patterned, Is.GreaterThan(flat * 2 + 0.2), $"{what}: the water is less than twice as varied as flat grey water, so its normal map was lost");
		}

		/// <summary>The same region with the same default day cycle served and every map missing: its water is the viewer's grey image, nothing else differs.</summary>
		private static async Task<DirectBitmap> GreyAsync(EnvironmentRow row, StratusAsset day = null) {
			await using var none = Serving(day);
			var (image, _, _) = await RenderRegionAsync(none, row, pinBuiltIn: day == null);
			return image;
		}

		[Test]
		public async Task ARegionWithNoRowKeepsTheGridDefaultWatersPattern() {
			// The grid's default day cycle names a map the built-in transcription does not: the water must follow the grid.
			await using var cache = Serving(Settings(GridDay()), GridMap);
			var (image, warnings, renderer) = await RenderRegionAsync(cache, EnvironmentRow.NoRow, pinBuiltIn: false);
			using var _ = image;
			using var grey = await GreyAsync(EnvironmentRow.NoRow, Settings(GridDay()));
			Assert.That(warnings.Where(w => w.Contains("default day cycle")), Is.Empty, "the grid's default was read: no fallback warning");
			Assert.That(renderer.SummarizeWaterFallbacks(), Is.Empty);
			AssertPatterned(image, grey, "no-row region, grid default");
		}

		[Test]
		public async Task ARegionWithNoRowOnTheBuiltInFallbackKeepsTheMapTheDevGridServes() {
			// The grid's default cannot be read: the built-in transcription answers, with a warning, and must name a map a grid serves.
			await using var cache = Serving(null, DevGridMap);
			var (image, warnings, renderer) = await RenderRegionAsync(cache, EnvironmentRow.NoRow, pinBuiltIn: false);
			using var _ = image;
			using var grey = await GreyAsync(EnvironmentRow.NoRow);
			Assert.That(warnings.Count(w => w.Contains("default day cycle") && w.Contains("no such asset")), Is.EqualTo(1), string.Join("\n", warnings));
			Assert.That(renderer.SummarizeWaterFallbacks(), Is.Empty);
			AssertPatterned(image, grey, "no-row region, built-in fallback");
		}

		[Test]
		public async Task ARegionWithAStoredCycleKeepsItsWatersPattern() {
			var row = StoredCycle(GridDay()); // A viewer-made cycle names its own map explicitly.
			await using var cache = Serving(null, GridMap);
			var (image, _, renderer) = await RenderRegionAsync(cache, row, pinBuiltIn: false);
			using var _ = image;
			using var grey = await GreyAsync(row);
			Assert.That(renderer.SummarizeWaterFallbacks(), Is.Empty);
			AssertPatterned(image, grey, "stored cycle");
		}

		[Test]
		public async Task WaterWithoutItsMapIsNamedInAWarningPerRenderAndASummary() {
			var row = StoredCycle(GridDay());
			await using var none = Serving(null);
			var (image, warnings, renderer) = await RenderRegionAsync(none, row, pinBuiltIn: true);
			using var _ = image;
			Assert.That(warnings.Any(w => w.StartsWith("Region 1000,1000:") && w.Contains("grey image")), string.Join("\n", warnings));
			warnings.Clear();
			using var again = new DirectBitmap(256, 256);
			await renderer.RenderAsync(EnvironmentScene.Islands(), new Vector2(1010, 1000), EnvironmentScene.IslandPrims(), again, CancellationToken.None,
				EnvironmentField.Uniform(EnvironmentFrame.Default), Array.Empty<PrimLight>());
			var names = renderer.SummarizeWaterFallbacks();
			Assert.That(names, Is.EqualTo(new[] { "1000,1000", "1010,1000" }));
			Assert.That(warnings.Single(w => w.StartsWith("The water of 2 place(s)")), Does.Contain("1000,1000").And.Contain("1010,1000"));
			Assert.That(renderer.SummarizeWaterFallbacks(), Is.Empty, "a summary is taken once");
		}

		[Test]
		public void TheBuiltInFallbackNamesTheMapTheDevGridServes() {
			Assert.That(DefaultEnvironment.BuiltIn.Frame.WaterWaves.NormalMap, Is.EqualTo(DevGridMap));
			Assert.That(GridDefaultEnvironment.AssetId, Is.EqualTo(Guid.Parse("9d9d1bce-5423-5afe-b01a-ef4cef2cca61")));
		}
	}
}
