// OceanTileGenerator.cs
//
// Author:
//       Ricky Curtice <ricky@rwcproductions.com>
//
// Copyright (c) 2016 Richard Curtice
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
// THE SOFTWARE.

using System;
using System.Collections.Generic;
using System.Drawing;
using SkiaSharp;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.Configuration;

namespace Anaximander {
	public class TileGenerator : IDisposable {
		private static readonly log4net.ILog LOG = log4net.LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

		private readonly int _pixelSize;
		private readonly string _imageFormat;

		private readonly OBBRenderer _regionRenderer;
		/// <summary>The region renderer, which also draws Anax-rendered live sprites (ADR 0056).</summary>
		internal OBBRenderer RegionRenderer => _regionRenderer;

		private readonly FlatTileRenderer _flatRenderer;

		private SKBitmap _oceanOverlay;
		private readonly TimeSpan _renderTimeout;
		/// <summary>The deadline of one tile: RenderTimeoutSeconds, or none with a cell size asked for (ADR 0091).</summary>
		internal TimeSpan RenderTimeout => _renderTimeout;
		// The resolved [Environment] Enabled (ADR 0048), shared with the region renderer; read when the void ocean tile is drawn.
		private readonly DataReader.EnvironmentSwitch _environment;

		public TileGenerator(AppConfiguration config, TextureCache textures, DataReader.EnvironmentSwitch environment = null) {
			var tileInfo = config.MapTileInfo;
			_renderTimeout = TimeSpan.FromSeconds(tileInfo.RenderTimeoutSeconds);
			if (_renderTimeout <= TimeSpan.Zero || _renderTimeout.TotalMilliseconds > uint.MaxValue - 1)
				throw new ArgumentOutOfRangeException("RenderTimeoutSeconds");
			// A cell size asked for (ADR 0091): a slow full-detail tile is finished, not abandoned. Database commands and asset reads keep their own timeouts,
			// so a render still ends, and the caller's cancellation still stops it.
			if (DetailCell.Of(config).IsExact) _renderTimeout = Timeout.InfiniteTimeSpan;
			_pixelSize = tileInfo.PixelScale;
			_imageFormat = string.Equals(tileInfo.ImageFormat, "PNG", StringComparison.OrdinalIgnoreCase) ? "PNG" : "JPEG";
			_environment = environment ?? DataReader.EnvironmentSwitch.FromSetting(config.Environment.Enabled);
			_regionRenderer = new OBBRenderer(config, textures, _environment);

			_flatRenderer = new FlatTileRenderer(config);

			var oceanOverlayPath = tileInfo.OceanOverlay;

			var pixelScale = tileInfo.PixelScale;

			if (!string.IsNullOrWhiteSpace(oceanOverlayPath)) {
				try {
					using var overlay = Imaging.Decode(oceanOverlayPath);
					_oceanOverlay = Imaging.Resize(overlay, pixelScale, pixelScale);
				}
				catch (Exception e) {
					LOG.Warn($"Error loading ocean overlay file '{oceanOverlayPath}', skipping.", e);
				}
			}
		}

		/// <summary>
		/// The void ocean tile, outside every region (also the placeholder of an offline region with no earlier tile). With environments enabled it
		/// is bottomless water under the grid's default environment, read from the grid (<see cref="OBBRenderer.DefaultFrameAsync"/>, ADR 0066), with its
		/// wavelets on the periodic lattice, so that it repeats seamlessly (the far ocean tile, ADR 0051; its mean is the void ocean colour of the ADR 0050
		/// amendment within a level). The OceanColor keys and OceanOverlay apply only with environments disabled, where the tile is exactly the
		/// configured colour and overlay.
		/// </summary>
		public Task<DirectBitmap> GenerateOceanTileAsync(CancellationToken cancellationToken = default) => GenerateOceanTileAsync(_environment.Enabled, cancellationToken);

		/// <summary>The void ocean tile for a given resolved value of [Environment] Enabled (as <see cref="GenerateOceanTileAsync(CancellationToken)"/>).</summary>
		public async Task<DirectBitmap> GenerateOceanTileAsync(bool environmentEnabled, CancellationToken cancellationToken = default) {
			var far = environmentEnabled ? await _regionRenderer.FarOceanAsync(await _regionRenderer.DefaultFrameAsync(cancellationToken).ConfigureAwait(false), _pixelSize, cancellationToken).ConfigureAwait(false) : null;
			var bitmap = new DirectBitmap(_pixelSize, _pixelSize);
			try {
				if (far != null) Eep.OceanTiles.CopyTo(far, bitmap.Bitmap);
				else _flatRenderer.RenderToBitmap(bitmap, _oceanOverlay);
				return bitmap;
			}
			catch { bitmap.Dispose(); throw; }
		}

		/// <summary>
		/// The ocean ring tile at grid <paramref name="tile"/> next to <paramref name="regions"/> (its neighbouring region positions; ADR 0051): bottomless
		/// default water at its global grid coordinates crossfaded into the far ocean tile by distance from the nearest region. Environments enabled only.
		/// </summary>
		internal async Task<string> RingKeyAsync(CancellationToken cancellationToken = default) =>
			await _regionRenderer.RingKeyAsync(await _regionRenderer.DefaultFrameAsync(cancellationToken).ConfigureAwait(false), _pixelSize, _imageFormat, cancellationToken).ConfigureAwait(false);

		internal async Task<DirectBitmap> RenderRingTileAsync((int X, int Y) tile, IReadOnlyCollection<(int X, int Y)> regions, CancellationToken cancellationToken = default) {
			var pixels = await _regionRenderer.RingOceanAsync(await _regionRenderer.DefaultFrameAsync(cancellationToken).ConfigureAwait(false), _pixelSize, tile, regions, cancellationToken).ConfigureAwait(false);
			var bitmap = new DirectBitmap(_pixelSize, _pixelSize);
			try { Eep.OceanTiles.CopyTo(pixels, bitmap.Bitmap); return bitmap; }
			catch { bitmap.Dispose(); throw; }
		}

		/// <summary>The void ocean colour of the grid's default environment at the configured pixel scale: the mean displayed pixel of its
		/// bottomless water with its wavelets, its normal map read through the texture cache (a missing one is the viewer's grey), cached per
		/// water, map and scale (ADR 0050 amendment).</summary>
		public async Task<SKColor> VoidOceanColorAsync(CancellationToken cancellationToken = default) =>
			await _regionRenderer.VoidOceanColorAsync(await _regionRenderer.DefaultFrameAsync(cancellationToken).ConfigureAwait(false), _pixelSize, cancellationToken).ConfigureAwait(false);

		/// <summary>
		/// The MapTileInfo water keys set to something other than their defaults (OceanColor*, BeachColor*, OceanOverlay, WaterOverlay). They
		/// describe the classic water and apply only while environments are disabled (ADR 0049).
		/// </summary>
		internal static IReadOnlyList<string> ClassicWaterKeysSet(Configuration.MapTileInfoOptions tileInfo) {
			var defaults = new Configuration.MapTileInfoOptions();
			var set = new List<string>();
			void Check(string name, bool differs) { if (differs) set.Add(name); }
			Check(nameof(tileInfo.OceanColorRed), tileInfo.OceanColorRed != defaults.OceanColorRed);
			Check(nameof(tileInfo.OceanColorGreen), tileInfo.OceanColorGreen != defaults.OceanColorGreen);
			Check(nameof(tileInfo.OceanColorBlue), tileInfo.OceanColorBlue != defaults.OceanColorBlue);
			Check(nameof(tileInfo.BeachColorRed), tileInfo.BeachColorRed != defaults.BeachColorRed);
			Check(nameof(tileInfo.BeachColorGreen), tileInfo.BeachColorGreen != defaults.BeachColorGreen);
			Check(nameof(tileInfo.BeachColorBlue), tileInfo.BeachColorBlue != defaults.BeachColorBlue);
			Check(nameof(tileInfo.OceanOverlay), !string.IsNullOrWhiteSpace(tileInfo.OceanOverlay));
			Check(nameof(tileInfo.WaterOverlay), !string.IsNullOrWhiteSpace(tileInfo.WaterOverlay));
			return set;
		}

		/// <summary>The startup info line for <see cref="ClassicWaterKeysSet"/> while environments are enabled, or null when there is nothing to say.</summary>
		internal static string ClassicWaterKeysIgnoredMessage(Configuration.MapTileInfoOptions tileInfo, bool environmentEnabled) {
			if (!environmentEnabled) return null;
			var set = ClassicWaterKeysSet(tileInfo);
			return set.Count == 0 ? null
				: $"[MapTileInfo] {string.Join(", ", set)} {(set.Count == 1 ? "is" : "are")} set but ignored while [Environment] Enabled is true: "
					+ "water, the void ocean included, follows the environment (EEP); these keys apply only when environments are disabled.";
		}

		public DirectBitmap GenerateConstantColorTile(Color color) {
			var bitmap = new DirectBitmap(_pixelSize, _pixelSize);
			try { FlatTileRenderer.RenderToBitmap(color, bitmap); return bitmap; }
			catch { bitmap.Dispose(); throw; }
		}

		public async Task<DirectBitmap> RenderRegionTileAsync(DataReader.Region region, CancellationToken cancellationToken = default) =>
			(await RenderRegionAsync(region, adjacentTerrain: false, cancellationToken).ConfigureAwait(false)).Tile;

		/// <summary>
		/// The rows a region's tiles are drawn from (ADR 0100), under the same deadline as its tile.
		/// </summary>
		internal async Task<RegionRows> ReadRegionRowsAsync(DataReader.Region region, bool adjacentTerrain, CancellationToken cancellationToken) {
			using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			deadline.CancelAfter(_renderTimeout);
			return await _regionRenderer.ReadRowsAsync(region, adjacentTerrain, deadline.Token).ConfigureAwait(false);
		}

		/// <summary>A region's 2D tile and the rows it was drawn from, which its change record and its 3D bake take. The caller owns the tile.</summary>
		/// <param name="adjacentTerrain">Read the adjacent regions' terrains too, for the 3D bake.</param>
		internal async Task<(DirectBitmap Tile, RegionRows Rows)> RenderRegionAsync(DataReader.Region region, bool adjacentTerrain, CancellationToken cancellationToken) {
			using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			deadline.CancelAfter(_renderTimeout);
			var ct = deadline.Token;
			ct.ThrowIfCancellationRequested();
			var watch = System.Diagnostics.Stopwatch.StartNew();

			var bitmap = new DirectBitmap(_pixelSize, _pixelSize);
			watch.Stop();
			LOG.Debug($"Init'd image for {region.Id} in " + (watch.ElapsedMilliseconds) + " ms");

			// Draw the terrain.
			LOG.Debug($"Rendering region {region.Id}");
			watch.Restart();
			RegionRows rows;
			try {
				rows = await _regionRenderer.ReadRowsAsync(region, adjacentTerrain, ct).ConfigureAwait(false);
				await _regionRenderer.RenderTileFromAsync(region, rows, bitmap, ct).ConfigureAwait(false);
				ct.ThrowIfCancellationRequested();
			}
			catch { bitmap.Dispose(); throw; }
			watch.Stop();
			LOG.Info($"Completed render for {region.Id} in " + (watch.ElapsedMilliseconds) + " ms");

			return (bitmap, rows);
		}
		/// <summary>
		/// The region's 3D drape at the region-leaf density, 0.25 m a texel whatever PixelScale is (ADR 0058, 0067), under the same render deadline as
		/// its tile, and the terrain it was drawn from. The caller owns and disposes the bitmap.
		/// </summary>
		internal async Task<(DirectBitmap Drape, DataReader.Terrain Terrain)> RenderRegionDrapeAsync(DataReader.Region region, CancellationToken cancellationToken = default) {
			using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			deadline.CancelAfter(_renderTimeout);
			var ct = deadline.Token;
			ct.ThrowIfCancellationRequested();
			var bitmap = new DirectBitmap(Tiles3D.DrapeDensity.RegionLeafPixels, Tiles3D.DrapeDensity.RegionLeafPixels);
			try {
				var terrain = await _regionRenderer.RenderDrapeFromAsync(region, bitmap, ct).ConfigureAwait(false);
				ct.ThrowIfCancellationRequested();
				return (bitmap, terrain);
			}
			catch { bitmap.Dispose(); throw; }
		}

		public void Dispose() { _oceanOverlay?.Dispose(); _oceanOverlay = null; }

	}
}

