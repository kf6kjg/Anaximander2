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
using System.Drawing;
using SkiaSharp;
using System.Threading;
using System.Threading.Tasks;
using Nini.Config;

namespace Anaximander {
	public class TileGenerator : IDisposable {
		private static readonly log4net.ILog LOG = log4net.LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

		private readonly int _pixelSize;

		private readonly IRegionRenderer _regionRenderer;

		private readonly FlatTileRenderer _flatRenderer;

		private SKBitmap _oceanOverlay;
		private readonly TimeSpan _renderTimeout;

		public TileGenerator(IConfigSource config, TextureCache textures) {
			var tileInfo = config.Configs["MapTileInfo"];
			_renderTimeout = TimeSpan.FromSeconds(tileInfo?.GetInt("RenderTimeoutSeconds", 120) ?? 120);
			if (_renderTimeout <= TimeSpan.Zero || _renderTimeout.TotalMilliseconds > uint.MaxValue - 1)
				throw new ArgumentOutOfRangeException("RenderTimeoutSeconds");
			_pixelSize = tileInfo?.GetInt("PixelScale", Constants.PixelScale) ?? Constants.PixelScale;
			var rendererName = tileInfo?.GetString("RenderTechnique", Constants.RenderTechnique) ?? Constants.RenderTechnique;

			switch (rendererName.ToLowerInvariant()) {
				case "obbrenderer":
					_regionRenderer = new OBBRenderer(config, textures);
					break;
				default:
					LOG.Error($"Unknown renderer '{rendererName}', defaulting to 'OBBRenderer'.");
					_regionRenderer = new OBBRenderer(config, textures);
					break;
			}

			_flatRenderer = new FlatTileRenderer(config);

			var oceanOverlayPath = tileInfo?.GetString("OceanOverlay", Constants.OceanOverlay) ?? Constants.OceanOverlay;

			var pixelScale = tileInfo?.GetInt("PixelScale", Constants.PixelScale) ?? Constants.PixelScale;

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

		public DirectBitmap GenerateOceanTile() {
			var bitmap = new DirectBitmap(_pixelSize, _pixelSize);
			try { _flatRenderer.RenderToBitmap(bitmap, _oceanOverlay); return bitmap; }
			catch { bitmap.Dispose(); throw; }
		}

		public DirectBitmap GenerateConstantColorTile(Color color) {
			var bitmap = new DirectBitmap(_pixelSize, _pixelSize);
			try { FlatTileRenderer.RenderToBitmap(color, bitmap); return bitmap; }
			catch { bitmap.Dispose(); throw; }
		}

		public async Task<DirectBitmap> RenderRegionTileAsync(DataReader.Region region, CancellationToken cancellationToken = default) {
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
			try {
				await _regionRenderer.RenderTileFromAsync(region, bitmap, ct).ConfigureAwait(false);
				ct.ThrowIfCancellationRequested();
			}
			catch { bitmap.Dispose(); throw; }
			watch.Stop();
			LOG.Info($"Completed render for {region.Id} in " + (watch.ElapsedMilliseconds) + " ms");

			return bitmap;
		}
		public void Dispose() { _oceanOverlay?.Dispose(); _oceanOverlay = null; }

	}
}

