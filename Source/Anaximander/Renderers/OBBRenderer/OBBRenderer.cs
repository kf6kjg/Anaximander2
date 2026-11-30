// OBBRenderer.cs
//
// Author:
//       Ricky Curtice <ricky@rwcproductions.com>
//
// Copyright (c) 2017 Richard Curtice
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
using System.Linq;
using DataReader;
using Anaximander.Configuration;
using LibreMetaverse;
using Anaximander.Geometry;
using Anaximander.Eep;
using System.Collections.Concurrent;

namespace Anaximander {
	/// <summary>A render's projector shadow work (ADR 0047): shadow maps built, caster triangles charged and shadow-map texel tests.</summary>
	internal readonly record struct ProjectorShadowStats(int Maps, long Triangles, long TexelTests);

	public partial class OBBRenderer : IRegionRenderer {
		private static readonly log4net.ILog LOG = log4net.LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

		private readonly Color _waterColor;
		private readonly Color _beachColor;
		private readonly Color[,] _waterOverlay;

		// [Environment] Enabled (Brief 04, ADR 0033), resolved (ADR 0048): true, false, or auto as the grid's EEP schema decides, shared with the
		// update scheduler so that neither probes. Off: no environment row is read and every pixel is as before. Read once per render.
		private readonly EnvironmentSwitch _environment;
		/// <summary>Test seam: where the region's environment row comes from. Production reads the region database on every render,
		/// so an Environment notification (or any re-render) always sees the current row; nothing is cached between renders.</summary>
		internal Func<Region, CancellationToken, Task<EnvironmentRow>> EnvironmentSource { get; set; } = (region, ct) => region.GetEnvironmentAsync(ct);
		// Warnings are not repeated on every render of a region. Both maps hold at most one small entry per region (the last thing
		// warned about), so they stay bounded by the number of regions: a database that lacks the table or the script_overrides column
		// warns once per region and process, and unusable stored text warns once per region and distinct content (source hash).
		private readonly ConcurrentDictionary<Guid, EnvironmentRowStatus> _schemaWarned = new();
		private readonly ConcurrentDictionary<Guid, string> _textWarned = new();
		private readonly ConcurrentDictionary<Guid, ParcelEnvironmentStatus> _parcelSchemaWarned = new();
		private readonly ConcurrentDictionary<Guid, string> _parcelWarned = new();
		// E7: water normal maps already warned about (missing or undecodable), so a grid without one warns once per renderer, not per render.
		private readonly ConcurrentDictionary<Guid, bool> _waterMapWarned = new();
		// A region whose sky takes a viewer path other than Halcyon's default skies' (ADR 0049 amendment) is named once per renderer and path.
		private readonly ConcurrentDictionary<(Guid, LightingPath), bool> _pathNoted = new();
		/// <summary>Test seam: receives the lighting-path notes that would be logged at info level.</summary>
		internal Action<string> PathNote { get; set; }
		/// <summary>Test seam: where a region's parcel environments (the parcels with a day cycle of their own, with their land bitmaps) come from.
		/// Production reads them from the region database on every render, and only when environments are enabled and the region allows
		/// parcel overrides; a disabled or disallowing region never calls it (ADR 0036).</summary>
		internal Func<Region, CancellationToken, Task<ParcelEnvironmentSet>> ParcelSource { get; set; } = (region, ct) => region.GetParcelEnvironmentsAsync(ct);
		/// <summary>Test seam: where an environment's prim lights come from. Production reads the light-only query
		/// (<see cref="Region.GetLightPrimsAsync"/>), which is independent of the geometry filters. It is never called when environments are
		/// disabled; with `[Environment] Enabled` every region is lit, the default frame included, so it runs for every render (ADR 0043,
		/// which replaces ADR 0034's skip for a default or default-lighting frame).</summary>
		internal Func<Region, CancellationToken, Task<PrimLightSet>> LightSource { get; set; } = (region, ct) => region.GetLightPrimsAsync(ct);
		/// <summary>Test seam: false renders a non-default environment's light without E4's cast shadows (the E2 picture). Production always casts.</summary>
		internal bool CastShadows { get; set; } = true;
		/// <summary>Test seam: false renders projectors without their shadows (the ADR 0047 P1 picture). Production always casts.</summary>
		internal bool CastProjectorShadows { get; set; } = true;
		/// <summary>Test seam: E7's water surface (ADR 0050) on water pixels when environments are enabled. Off, water is E1's fog alone, as before E7.</summary>
		internal bool DrawWaterSurface { get; set; } = true;
		/// <summary>Test/diagnostic: the projector shadow work of the most recent render that had projectors (last writer wins, as for
		/// <see cref="LastShadowMilliseconds"/>).</summary>
		internal ProjectorShadowStats LastProjectorShadows { get; private set; }
		/// <summary>Test seams: the per-tile projector shadow budget (ADR 0047): prim caster triangles and shadow-map texel tests.</summary>
		internal long ProjectorShadowTriangles { get; set; } = ProjectorShadowBudget.DefaultMaxTriangles;
		internal long ProjectorShadowTexelTests { get; set; } = ProjectorShadowBudget.DefaultMaxTexelTests;
		private long _lastShadowMilliseconds;
		/// <summary>Test/diagnostic: milliseconds some recent render spent building the caster field and its shadow planes (0 when it cast none).
		/// The renderer is shared by concurrent renders, so this is last-writer-wins: each render stores its own figure once, after its sweeps
		/// (atomically, never torn), and a reader sees the figure of whichever render finished that step last. A test that needs its own
		/// render's figure uses a renderer of its own.</summary>
		internal long LastShadowMilliseconds => Volatile.Read(ref _lastShadowMilliseconds);
		private long _lastWaterSurfaceMilliseconds;
		/// <summary>Diagnostic: milliseconds the most recent water surface pass took (E7), 0 when none ran.</summary>
		internal long LastWaterSurfaceMilliseconds => Volatile.Read(ref _lastWaterSurfaceMilliseconds);
		/// <summary>Test seam: receives the light-read warnings that would be logged.</summary>
		internal Action<string> LightWarning { get; set; }
		/// <summary>Test seam: receives the environment warnings that would be logged.</summary>
		internal Action<string> EnvironmentWarning { get; set; }
		private void WarnEnvironment(string message) { if (EnvironmentWarning != null) EnvironmentWarning(message); else LOG.Warn(message); }

		private static readonly Guid BlankTextureId = new(Texture.BLANK_TEXTURE_ID);
		private static readonly HashSet<Guid> InvisibleTextureIds = new() {
			new("e97cf410-8e61-7005-ec06-629eba4cd1fb"), // Legacy viewer invisiprim.
			new("38b86f85-2575-52a9-a531-23108d8da837"), // Legacy viewer invisiprim.
			new("3a367d1c-bef1-6d43-7595-e88c1e3aadb3"), // Viewer invisible / Halcyon default alpha layer.
			new("8dcd4a48-2d37-4909-9f78-f7a9eb4ef903"), // Halcyon default transparent texture.
		};

		// The rasterizer aborts the whole tile when more than its triangle budget is submitted. Triangles of asset-derived prims
		// (sculpts and meshes) are the only ones whose count depends on untrusted content, so together they may use at most half
		// of that budget per render; a prim that would pass the share is omitted, in prim order, instead of aborting the tile.
		// The rasterizer's own constant is used, not copied, so the two can never drift apart.
		private const int RasterTriangleBudget = SurfaceRasterizer.MaxTriangles;
		/// <summary>Per-render triangle share of all asset-derived (sculpt and mesh) prims: half of the raster triangle budget.</summary>
		internal static readonly int DefaultAssetTriangleShare = RasterTriangleBudget / 2;
		/// <summary>Test seam: the share applied by this renderer.</summary>
		internal int AssetTriangleShare { get; set; } = DefaultAssetTriangleShare;
		/// <summary>Test/diagnostic: asset-derived triangles counted by the most recent render and prims omitted for the share.</summary>
		internal (long Triangles, int Omitted) LastAssetShare { get; private set; }

		private readonly TextureCache _textures;
		private readonly ParametricMesher _mesher = new();
		private readonly AssetGeometryCache _assetGeometry;

		/// <param name="environment">The resolved [Environment] Enabled. Null takes the configured value, where <c>auto</c> stays off because nothing resolved it.</param>
		public OBBRenderer(AppConfiguration config, TextureCache textures, EnvironmentSwitch environment = null) {
			_textures = textures;
			_assetGeometry = new AssetGeometryCache((id, ct) => _textures.GetSculptMapAsync(id, ct),
				(id, detail, ct) => _textures.GetMeshAsync(id, detail, ct), scope: () => _textures.CurrentScope);
			var tileInfo = config.MapTileInfo;
			_environment = environment ?? EnvironmentSwitch.FromSetting(config.Environment.Enabled);

			_waterColor = Color.FromArgb(
				tileInfo.OceanColorRed,
				tileInfo.OceanColorGreen,
				tileInfo.OceanColorBlue
			);
			_beachColor = Color.FromArgb(
				tileInfo.BeachColorRed,
				tileInfo.BeachColorGreen,
				tileInfo.BeachColorBlue
			);

			var waterOverlayPath = tileInfo.WaterOverlay;

			var pixelScale = tileInfo.PixelScale;

			if (!string.IsNullOrWhiteSpace(waterOverlayPath)) {
				try {
					using var overlay = Imaging.Decode(waterOverlayPath);
					using var scaled = Imaging.Resize(overlay, pixelScale, pixelScale);
					_waterOverlay = new Color[pixelScale, pixelScale];
					for (int y = 0; y < pixelScale; ++y)
						for (int x = 0; x < pixelScale; ++x) {
							var c = scaled.GetPixel(x, y);
							_waterOverlay[x, y] = Color.FromArgb(c.Alpha,
								c.Red * c.Alpha / 255, c.Green * c.Alpha / 255, c.Blue * c.Alpha / 255);
						}
				}
				catch (Exception e) {
					LOG.Warn($"Error loading water overlay '{waterOverlayPath}', skipping.", e);
				}
			}
		}

		public async Task<DirectBitmap> RenderTileFromAsync(Region region, DirectBitmap bitmap, CancellationToken cancellationToken = default) {
			cancellationToken.ThrowIfCancellationRequested();
			var terrain = await region.GetTerrainAsync(cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException($"Terrain read failed for {region.Id}.");
			cancellationToken.ThrowIfCancellationRequested();
			var prims = await region.GetPrimsAsync(cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException($"Prim read failed for {region.Id}.");
			cancellationToken.ThrowIfCancellationRequested();
			var environment = await ResolveEnvironmentFieldAsync(region, cancellationToken).ConfigureAwait(false);
			cancellationToken.ThrowIfCancellationRequested();
			NotePaths(region.Id, environment);
			var lights = await ResolveFieldLightsAsync(region, environment, cancellationToken).ConfigureAwait(false);
			return await RenderAsync(terrain, region.Location.Value, prims, bitmap, cancellationToken, environment, lights).ConfigureAwait(false);
		}

		/// <summary>
		/// Names, once per renderer, region and path, a region whose sky (or a parcel's) takes the viewer's classic mode (no
		/// <c>reflection_probe_ambiance</c>) or its HDR path (above 0), so a tile that differs from Halcyon's default skies' path is never silent
		/// (ADR 0049 amendment).
		/// </summary>
		internal void NotePaths(Guid region, EnvironmentField environment) {
			if (environment == null) return;
			foreach (var frame in environment.Frames) {
				var path = frame.Path;
				if (path == LightingPath.Legacy || !_pathNoted.TryAdd((region, path), true)) continue;
				string message = path == LightingPath.Classic
					? $"Region {region}: a sky without reflection_probe_ambiance is drawn in the viewer's classic mode (coloured ambient, sunlit x 1.35, final scale 1.1)."
					: $"Region {region}: a sky with reflection_probe_ambiance {frame.ProbeAmbiance:0.###} is drawn on the viewer's HDR path (haze x sqrt(gamma) x 2, ACES mixed 0.7 at exposure 1); its auto-exposure and reflection-probe ambient are not modelled.";
				if (PathNote != null) PathNote(message); else LOG.Info(message);
			}
		}

		/// <summary>
		/// The region's prim lights, or null when none are wanted. Lights come from their own query; a disabled environment resolves to no
		/// frame, so then the query is not even run and nothing extra is read. Every enabled frame is lit, the default's included (ADR 0043).
		/// </summary>
		internal Task<IReadOnlyList<PrimLight>> ResolveLightsAsync(Region region, EnvironmentFrame environment, CancellationToken cancellationToken) =>
			ResolveFieldLightsAsync(region, EnvironmentField.Uniform(environment), cancellationToken);

		/// <summary>As for a frame, for a region whose parcels may show other frames: the query runs whenever environments are enabled.</summary>
		internal async Task<IReadOnlyList<PrimLight>> ResolveFieldLightsAsync(Region region, EnvironmentField environment, CancellationToken cancellationToken) {
			if (environment == null) return null;
			var read = await LightSource(region, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException($"Light read failed for {region.Id}.");
			cancellationToken.ThrowIfCancellationRequested();
			if (read.Truncated > 0) {
				string message = $"Region {region.Id}: more than {Prim.MaxLightRows} light-bearing prims in {read.Truncated} region database(s); the excess, in UUID order, does not light the map.";
				if (LightWarning != null) LightWarning(message); else LOG.Warn(message);
			}
			return read.Lights;
		}

		/// <summary>
		/// The region's resolved frame, or null when environments are disabled (then no row is even read). Unusable stored text
		/// resolves to the default frame with a warning; a database read failure propagates like the terrain and prim reads.
		/// </summary>
		internal async Task<EnvironmentFrame> ResolveEnvironmentAsync(Region region, CancellationToken cancellationToken) =>
			(await ResolveRegionEnvironmentAsync(region, cancellationToken).ConfigureAwait(false))?.Frame;

		private sealed record RegionEnvironment(EnvironmentFrame Frame, bool ParcelsApply);

		// The region row to the region's frame, and whether parcel environments may be shown at all (Halcyon EnvironmentState: a region with no
		// row allows them; a row's allow_parcel_override switch hides every parcel's when 0; a database Halcyon cannot load shows none).
		private async Task<RegionEnvironment> ResolveRegionEnvironmentAsync(Region region, CancellationToken cancellationToken) {
			if (!_environment.Enabled) return null;
			var row = await EnvironmentSource(region, cancellationToken).ConfigureAwait(false) ?? EnvironmentRow.NoRow;
			cancellationToken.ThrowIfCancellationRequested();
			if (row.Status is EnvironmentRowStatus.NoTable or EnvironmentRowStatus.NoOverridesColumn) {
				// Halcyon d881bc44 reads these tables and columns unconditionally, so on such a database it answers with its default
				// day too: nothing a visitor sees is described by a partial row here.
				if (!_schemaWarned.TryGetValue(region.Id, out var warned) || warned != row.Status) {
					_schemaWarned[region.Id] = row.Status;
					WarnEnvironment(row.Status == EnvironmentRowStatus.NoTable
						? $"Region {region.Id}: its database has no region_environment table (Halcyon region database upgrade 2 not run); rendering the default environment."
						: $"Region {region.Id}: its region_environment table has no script_overrides column (Halcyon region database upgrade 3 not run); rendering the default environment.");
				}
				return new RegionEnvironment(EnvironmentFrame.Default, false);
			}
			if (row.Status != EnvironmentRowStatus.Present) return new RegionEnvironment(EnvironmentFrame.Default, true);
			var inputs = new EnvironmentInputs(row.DayCycle, row.ScriptOverrides, row.DayCycleOversizeBytes, row.ScriptOverridesOversizeBytes);
			var warnings = new List<string>();
			var frame = EnvironmentResolver.Resolve(inputs, warnings.Add, cancellationToken);
			if (warnings.Count > 0) {
				// The frame carries the hash of exactly the text that produced these warnings.
				string source = Convert.ToHexString(frame.SourceHash.AsSpan());
				if (!_textWarned.TryGetValue(region.Id, out var last) || last != source) {
					_textWarned[region.Id] = source;
					foreach (string message in warnings) WarnEnvironment($"Region {region.Id}: {message}");
				}
			}
			return new RegionEnvironment(frame, row.AllowParcelOverride);
		}

		/// <summary>
		/// The region's environment as a field of frames (E5, ADR 0036), or null when environments are disabled (then nothing is read). The
		/// region's frame comes from <see cref="ResolveEnvironmentAsync"/>. Parcels are read only when the region allows parcel environments
		/// (no row, or <c>allow_parcel_override</c> = 1; a database without the EEP tables or the script_overrides column shows none), and each
		/// parcel's own cycle and overrides become its frame; a parcel whose cycle is unusable shows the region's frame. A read failure
		/// propagates like the terrain and prim reads. Every render reads the current rows; nothing is kept between renders.
		/// </summary>
		internal async Task<EnvironmentField> ResolveEnvironmentFieldAsync(Region region, CancellationToken cancellationToken) {
			var resolved = await ResolveRegionEnvironmentAsync(region, cancellationToken).ConfigureAwait(false);
			if (resolved == null) return null;
			if (!resolved.ParcelsApply) return EnvironmentField.Uniform(resolved.Frame);
			var set = await ParcelSource(region, cancellationToken).ConfigureAwait(false) ?? ParcelEnvironmentSet.Empty;
			cancellationToken.ThrowIfCancellationRequested();
			var warnings = new List<string>();
			if (set.Status != ParcelEnvironmentStatus.Read) {
				if (!_parcelSchemaWarned.TryGetValue(region.Id, out var warned) || warned != set.Status) {
					_parcelSchemaWarned[region.Id] = set.Status;
					WarnEnvironment(set.Status == ParcelEnvironmentStatus.NoTable
						? $"Region {region.Id}: its database has no parcel_environment table (Halcyon region database upgrade 2 not run); no parcel has an environment of its own."
						: $"Region {region.Id}: its parcel_environment table has no script_overrides column (Halcyon region database upgrade 3 not run); no parcel has an environment of its own.");
				}
				return EnvironmentField.Uniform(resolved.Frame);
			}
			_parcelSchemaWarned.TryRemove(region.Id, out _);
			if (set.Truncated) warnings.Add($"More than {ParcelEnvironmentSet.MaxParcels} parcels have an environment of their own; the rest, in parcel id order, show the region's.");
			if (set.SkippedForBudget > 0) warnings.Add($"{set.SkippedForBudget} parcel environment(s) were left out because the parcels' day cycles exceed {ParcelEnvironmentSet.MaxTotalTextBytes} bytes together; they show the region's.");
			if (set.InvalidIds > 0) warnings.Add($"{set.InvalidIds} parcel environment row(s) have no valid parcel id and are ignored.");
			var claims = new List<ParcelClaim>(set.Parcels.Count);
			foreach (var parcel in set.Parcels) {
				cancellationToken.ThrowIfCancellationRequested();
				if (parcel.NoLand) { warnings.Add($"Parcel {parcel.ParcelId}: it has an environment but no land row; ignored."); continue; }
				if (parcel.BadBitmapBytes is long bad) { warnings.Add($"Parcel {parcel.ParcelId}: its land bitmap is {bad} bytes, not {ParcelEnvironmentRow.BitmapBytes}; ignored."); continue; }
				if (!parcel.WholeRegion && parcel.Bitmap is not { Length: ParcelEnvironmentRow.BitmapBytes }) continue;
				var current = parcel;
				claims.Add(new ParcelClaim(parcel.ParcelId, parcel.WholeRegion ? null : parcel.Bitmap, () => {
					var inputs = new EnvironmentInputs(current.DayCycle, current.ScriptOverrides, current.DayCycleOversizeBytes, current.ScriptOverridesOversizeBytes);
					return EnvironmentResolver.ResolveParcel(inputs, resolved.Frame, message => warnings.Add($"Parcel {current.ParcelId}: {message}"), cancellationToken);
				}));
			}
			var field = EnvironmentField.Build(resolved.Frame, claims, warnings.Add);
			WarnParcels(region, warnings);
			return field;
		}

		// A region's parcel warnings are repeated only when they change: one small hash per region.
		private void WarnParcels(Region region, List<string> warnings) {
			if (warnings.Count == 0) { _parcelWarned.TryRemove(region.Id, out _); return; }
			string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", warnings))));
			if (_parcelWarned.TryGetValue(region.Id, out var last) && last == key) return;
			_parcelWarned[region.Id] = key;
			foreach (string message in warnings) WarnEnvironment($"Region {region.Id}: {message}");
		}

		// The same production render path is used by synthetic pixel/geometry fixtures without DB I/O. A null environment frame takes
		// exactly the configured MapTileInfo path (palette water, WaterOverlay); every frame, the default's included, lights and shadows the
		// land and the prims (ADR 0043) and fogs its own water with no palette and no overlay (ADR 0049).
		// Prim lights are taken only from `lights` (the light query), never from `prims`: a lamp that draws nothing still lights the map, and
		// a lamp that draws is not counted twice.
		internal Task<DirectBitmap> RenderAsync(Terrain terrain, Vector2 location, IEnumerable<Prim> prims,
				DirectBitmap bitmap, CancellationToken cancellationToken = default, EnvironmentFrame environment = null, IEnumerable<PrimLight> lights = null) =>
			RenderAsync(terrain, location, prims, bitmap, cancellationToken, EnvironmentField.Uniform(environment), lights);

		// The same, for a field of frames (ADR 0036): each pixel takes the frame of its 4 m cell. Only a null field takes exactly the configured
		// MapTileInfo path; a field of default frames is drawn by its own values like any other (ADR 0049).
		internal async Task<DirectBitmap> RenderAsync(Terrain terrain, Vector2 location, IEnumerable<Prim> prims,
				DirectBitmap bitmap, CancellationToken cancellationToken, EnvironmentField environment, IEnumerable<PrimLight> lights = null) {
			var pixels = environment == null ? null : new PixelEnvironment(environment, bitmap.Width, bitmap.Height);
			// E2 grades the terrain's own colour before the water fog, so an environment keeps each pixel's unfogged colour until
			// the prims (and so the lights) are known. Only a render without environments allocates nothing.
			var terrainColors = pixels == null ? null : new SKColor[checked(bitmap.Width * bitmap.Height)];
			await TerrainToBitmapAsync(terrain, location, bitmap, cancellationToken, pixels, terrainColors).ConfigureAwait(false);
			await DrawObjectsAsync(prims, terrain, bitmap, cancellationToken, pixels, terrainColors, lights, location).ConfigureAwait(false);
			return bitmap;
		}

		// HSV terrain palette for one pixel: shared by land and, with environments enabled, the bed under the water.
		// HSV.InterpolateHSV may move its receiver's hue by 360 degrees, and the land path has always let that persist in the
		// render's four palette locals, so they are passed by reference; the water path passes copies (see the caller).
		private static HSV TerrainHsv(double hmod, double low, double high, ref HSV hsv1, ref HSV hsv2, ref HSV hsv3, ref HSV hsv4) {
			if (hmod <= low) return hsv1; // too low
			if (hmod >= high) return hsv4; // too high
			// HSV-interpolate along the colors
			// first, rescale h to 0.0 - 1.0
			hmod = (hmod - low) / (high - low);
			// now we have to split: 0.00 => color1, 0.33 => color2, 0.67 => color3, 1.00 => color4
			if (hmod < 1d / 3d) return hsv1.InterpolateHSV(ref hsv2, (float)(hmod * 3d));
			if (hmod < 2d / 3d) return hsv2.InterpolateHSV(ref hsv3, (float)((hmod * 3d) - 1d));
			return hsv3.InterpolateHSV(ref hsv4, (float)((hmod * 3d) - 2d));
		}

		private Color OverlayWater(Color baseColor, int x, int y) {
			if (_waterOverlay == null) return baseColor;
			var overlayColor = _waterOverlay[x, y];
			var resultR = overlayColor.R + (baseColor.R * (255 - overlayColor.A) / 255);
			var resultG = overlayColor.G + (baseColor.G * (255 - overlayColor.A) / 255);
			var resultB = overlayColor.B + (baseColor.B * (255 - overlayColor.A) / 255);
			return Color.FromArgb(resultR, resultG, resultB);
		}

		private async Task TerrainToBitmapAsync(Terrain terrain, Vector2 location, DirectBitmap mapbmp, CancellationToken cancellationToken,
				PixelEnvironment environment, SKColor[] terrainColors) {
			var ids = new[] { terrain.TerrainTexture1, terrain.TerrainTexture2, terrain.TerrainTexture3, terrain.TerrainTexture4 };
			var defaults = new[] { Texture.TERRAIN_TEXTURE_1_COLOR, Texture.TERRAIN_TEXTURE_2_COLOR, Texture.TERRAIN_TEXTURE_3_COLOR, Texture.TERRAIN_TEXTURE_4_COLOR };
			var textures = new Texture[4];
			for (int i = 0; i < 4; ++i) {
				cancellationToken.ThrowIfCancellationRequested();
				try { textures[i] = await _textures.GetAsync(ids[i], defaults[i], cancellationToken).ConfigureAwait(false); }
				catch (TextureDecodeException error) {
					LOG.Warn($"Corrupt terrain texture {ids[i]}; using fallback color without caching the failure.", error);
					textures[i] = new Texture(defaults[i]);
				}
			}

			// the four terrain colors as HSVs for interpolation
			var hsv1 = new HSV(textures[0].AverageColor);
			var hsv2 = new HSV(textures[1].AverageColor);
			var hsv3 = new HSV(textures[2].AverageColor);
			var hsv4 = new HSV(textures[3].AverageColor);

			for (int x = 0; x < mapbmp.Width; x++) {
				cancellationToken.ThrowIfCancellationRequested();
				var columnRatio = (double)x / (mapbmp.Width - 1); // 0 - 1, for interpolation

				for (int y = 0; y < mapbmp.Height; y++) {
					var rowRatio = (double)y / (mapbmp.Height - 1); // 0 - 1, for interpolation

					// Y flip the cordinates for the bitmap: hf origin is lower left, bm origin is upper left
					var yr = (mapbmp.Height - 1) - y;

					var heightvalue = mapbmp.Width == 256 ?
						terrain.GetBlendedHeight(x, y) :
						terrain.GetBlendedHeight(255 * columnRatio, 255 * rowRatio)
					;

					if (double.IsInfinity(heightvalue) || double.IsNaN(heightvalue)) {
						heightvalue = 0d;
					}

					var tileScalarX = 256f / mapbmp.Width; // Used to hack back in those constants that were hand-tuned to 256px tiles.
					var tileScalarY = 256f / mapbmp.Height; // Used to hack back in those constants that were hand-tuned to 256px tiles.

					// add a bit noise for breaking up those flat colors:
					// - a large-scale noise, for the "patches" (using an doubled s-curve for sharper contrast)
					// - a small-scale noise, for bringing in some small scale variation
					//float bigNoise = (float)TerrainUtil.InterpolatedNoise(x / 8.0, y / 8.0) * .5f + .5f; // map to 0.0 - 1.0
					//float smallNoise = (float)TerrainUtil.InterpolatedNoise(x + 33, y + 43) * .5f + .5f;
					//float hmod = heightvalue + smallNoise * 3f + S(S(bigNoise)) * 10f;
					var hmod =
						heightvalue +
						TerrainUtil.InterpolatedNoise(tileScalarX * (x + 33 + (int)location.X * mapbmp.Width), tileScalarY * (y + 43 + (int)location.Y * mapbmp.Height)) * 1.5f + 1.5f + // 0 - 3
						MathUtilities.SCurve(MathUtilities.SCurve(TerrainUtil.InterpolatedNoise(tileScalarX * (x + (int)location.X * mapbmp.Width) / 8.0, tileScalarY * (y + (int)location.Y * mapbmp.Height) / 8.0) * .5f + .5f)) * 10f; // 0 - 10

					// find the low/high values for this point (interpolated bilinearily)
					// (and remember, x=0,y=0 is SW)
					var low = terrain.ElevationSWLow * (1f - rowRatio) * (1f - columnRatio) +
						terrain.ElevationSELow * (1f - rowRatio) * columnRatio +
						terrain.ElevationNWLow * rowRatio * (1f - columnRatio) +
						terrain.ElevationNELow * rowRatio * columnRatio
					;
					var high = terrain.ElevationSWHigh * (1f - rowRatio) * (1f - columnRatio) +
						terrain.ElevationSEHigh * (1f - rowRatio) * columnRatio +
						terrain.ElevationNWHigh * rowRatio * (1f - columnRatio) +
						terrain.ElevationNEHigh * rowRatio * columnRatio
					;
					if (high < low) {
						// someone tried to fool us. High value should be higher than low every time
						var tmp = high;
						high = low;
						low = tmp;
					}

					Color result;
					// The frame of this pixel (null only without environments: then the configured palette).
					var water = environment?.WaterAt(x, yr);
					if (heightvalue > terrain.WaterHeight) {
						// Above water
						result = TerrainHsv(hmod, low, high, ref hsv1, ref hsv2, ref hsv3, ref hsv4).ToColor();
						if (terrainColors != null) terrainColors[yr * mapbmp.Width + x] = result.ToSkia();
					}
					else if (water != null) {
						// Under water with environments (E1, every frame, the default's included: ADR 0049): the bed's own terrain color seen
						// through the frame's water fog; no ocean/beach palette and no WaterOverlay. Palette copies keep the land pixels' hue
						// state untouched. GradeTerrain then replaces this pixel with the lit bed, fogged.
						HSV bed1 = hsv1, bed2 = hsv2, bed3 = hsv3, bed4 = hsv4;
						var bed = TerrainHsv(hmod, low, high, ref bed1, ref bed2, ref bed3, ref bed4).ToColor();
						if (terrainColors != null) terrainColors[yr * mapbmp.Width + x] = bed.ToSkia();
						var fogged = WaterFog.Shade(bed.ToSkia(), terrain.WaterHeight - heightvalue, water);
						result = Color.FromArgb(fogged.Red, fogged.Green, fogged.Blue);
					}
					else {
						// Under water, environments disabled: the configured palette.
						var deepwater = new HSV(_waterColor);
						var beachwater = new HSV(_beachColor);

						var waterColor = deepwater.InterpolateHSV(ref beachwater, (float)MathUtilities.SCurve(heightvalue / terrain.WaterHeight));

						// Overlay the water image, if any
						result = OverlayWater(waterColor.ToColor(), x, y);
					}

					// Shade the terrain for shadows
					//if (x < (mapbmp.Width - 1) && y < (mapbmp.Height - 1)) {
					//	var hfvaluecompare = getHeight(region.heightmapData, (x + 1) / (mapbmp.Width - 1), (y + 1) / (mapbmp.Height - 1)); // light from north-east => look at land height there
					//	if (Double.IsInfinity(hfvaluecompare) || Double.IsNaN(hfvaluecompare))
					//		hfvaluecompare = 0d;
					//
					//	var hfdiff = heightvalue - hfvaluecompare;  // => positive if NE is lower, negative if here is lower
					//	hfdiff *= 0.06d; // some random factor so "it looks good"
					//	if (hfdiff > 0.02d) {
					//		var highlightfactor = 0.18d;
					//		// NE is lower than here
					//		// We have to desaturate and lighten the land at the same time
					//		hsv.s = (hsv.s - (hfdiff * highlightfactor) > 0d) ? (float)(hsv.s - (hfdiff * highlightfactor)) : 0f;
					//		hsv.v = (hsv.v + (hfdiff * highlightfactor) < 1d) ? (float)(hsv.v + (hfdiff * highlightfactor)) : 1f;
					//	}
					//	else if (hfdiff < -0.02f) {
					//		var highlightfactor = 1.0d;
					//		// here is lower than NE:
					//		// We have to desaturate and blacken the land at the same time
					//		hsv.s = (hsv.s + (hfdiff * highlightfactor) > 0f) ? (float)(hsv.s + (hfdiff * highlightfactor)) : 0f;
					//		hsv.v = (hsv.v + (hfdiff * highlightfactor) > 0f) ? (float)(hsv.v + (hfdiff * highlightfactor)) : 0f;
					//	}
					//}

					mapbmp.Bitmap.SetPixel(x, yr, result.ToSkia());
				}
			}

		}

		private async Task DrawObjectsAsync(IEnumerable<Prim> prims, Terrain terrain, DirectBitmap mapbmp, CancellationToken cancellationToken,
				PixelEnvironment environment, SKColor[] terrainColors, IEnumerable<PrimLight> primLights, Vector2 location) {
			var rasterizer = new SurfaceRasterizer(mapbmp.Width, mapbmp.Height);
			long assetTriangles = 0; int shareOmitted = 0;
			// Render-local only: (asset, detail) pairs already judged unusable in THIS render. Never persisted, never carried to the
			// next render, never a success cache: it only stops N identical omitted meshes costing N reads, parses and warnings.
			var omittedMeshes = new HashSet<(Guid, int)>();
			var plants = new PlantPass(this, rasterizer, mapbmp, terrain);

			// Issue #23: keep the existing altitude filter for locally owned prim centers.
			double maxPrimHeight = terrain.TerrainHeightMin + 256.0;
			// The render's lights are known before the geometry (they come from their own query), so the projectors that will shine are known
			// too, and the geometry pass can collect what shadows them (ADR 0047, P2). Without a projector nothing is collected.
			SceneLights sceneLights = null;
			ProjectorCasters casters = null;
			if (environment != null) {
				sceneLights = SceneLights.Create(SceneLightsOf(primLights, maxPrimHeight, cancellationToken));
				if (CastProjectorShadows) casters = ProjectorCasters.For(sceneLights, new ProjectorShadowBudget(ProjectorShadowTriangles, ProjectorShadowTexelTests));
			}
			plants.Casters = casters;
			foreach (var prim in prims) {
				cancellationToken.ThrowIfCancellationRequested();
				if (prim.Rotation is not Quaternion localRotation || !IsUsable(localRotation)
					|| prim.RootRotation is Quaternion rootRotation && !IsUsable(rootRotation)) continue;
				// A Linden plant (ADR 0039) is drawn from its species and |scale| alone, so an axis of zero does not make it unusable.
				bool plant = prim.IsPlant;
				if (prim.GroupPosition is not Vector3 pos || !IsFinite(pos) || !IsFinite(prim.Scale)
					|| (plant ? !(prim.Scale.Length() > 0) : prim.Scale.X <= 0 || prim.Scale.Y <= 0 || prim.Scale.Z <= 0))
					continue;
				var rot = Normalize(localRotation);
				if (prim.RootRotation is Quaternion root) {
					if (prim.Position is not Vector3 offset || !IsFinite(offset)) continue;
					root = Normalize(root);
					pos += offset * root;
					rot = Normalize(root * rot);
				}
				if (!IsFinite(pos)) continue;
				if (pos.X >= 0f && pos.X < 256f && pos.Y >= 0f && pos.Y < 256f && pos.Z >= maxPrimHeight)
					continue;

				if (plant) {
					// Trees only in this stage; grass is skipped without any read (Brief 05 T3). A plant's ExtraParams, texture entry and
					// materials are the prim's own and not what the viewer draws, so none of them is looked at.
					if (prim.IsTree) await plants.AddTreeAsync(prim, pos, rot, cancellationToken).ConfigureAwait(false);
					else await plants.AddGrassAsync(prim, pos, cancellationToken).ConfigureAwait(false);
					continue;
				}
				if (!ExtraParams.TryRead(prim.ExtraParams, out var assetShape)) continue;
				// Once the share is spent no further asset prim can fit: do not even read its asset.
				if (assetShape != null && assetTriangles >= AssetTriangleShare) { ++shareOmitted; continue; }
				GeometryMesh mesh;
				Primitive.TextureEntry entry = null;
				// Legacy materials apply to every prim kind through the one per-face sampler function below.
				// The blob is parsed at most once, and only if some face of this prim references a material.
				var materials = new PrimMaterials(prim.Materials, ct: cancellationToken);
				var faceTextures = new Dictionary<int, FaceTextureSampler>();
				var meshPlanarFilter = false;
				if (assetShape is SculptReference meshReference && meshReference.Type == AssetGeometryCache.MeshType) {
					// Type 5: an uploaded mesh. Its simplified HIGH LOD becomes ordinary coarse geometry with the asset's
					// face ordinals as TE faces. Anything invalid, unsupported, missing, oversized or undecodable is
					// omitted: never a box or parametric fallback, never cached as success. Faces whose legacy material
					// cannot be drawn with certainty (PBR, malformed blob, unknown id, default mode) are omitted too.
					if (prim.Shape == null || prim.Shape.PCode != 9) continue;
					float meshReach = prim.Scale.Length() * 0.5f;
					if (pos.X + meshReach <= 0 || pos.X - meshReach >= 256 || pos.Y + meshReach <= 0 || pos.Y - meshReach >= 256) continue;
					if (!HasValidTextureEntry(prim.Texture)) continue;
					entry = new Primitive.TextureEntry(prim.Texture, 0, prim.Texture.Length);
					// Face 0 may legitimately be an empty slot, so only a mesh whose every possible face is invisible skips the read.
					if (AllMeshFacesInvisible(entry, materials)) continue;
					var meshKey = (meshReference.Asset, MeshSimplifier.DetailForFootprint(FootprintPixels(prim.Scale, rot, mapbmp)));
					if (omittedMeshes.Contains(meshKey)) continue;
					mesh = await _assetGeometry.GetMeshAsync(meshKey.Asset, meshKey.Item2, cancellationToken).ConfigureAwait(false);
					if (mesh == null) { omittedMeshes.Add(meshKey); continue; }
					mesh = MeshGeometryBuilder.ApplyModifiers(mesh, meshReference.Mirror, meshReference.Invert);
					meshPlanarFilter = true;
				}
				else if (assetShape is SculptReference sculpt) {
					// Types 1-4 are coarse sculpt maps. Like every invalid, missing or failed sculpt they are
					// omitted rather than replaced by a box or parametric fallback.
					if (prim.Shape == null || prim.Shape.PCode != 9) continue;
					// A sculpt's local extent is at most half its scale diagonal from the center; skip the
					// asset read when even that sphere lies wholly outside the region (the exact mesh bounds
					// below are tighter, so this never changes a rendered result).
					float reach = prim.Scale.Length() * 0.5f;
					if (pos.X + reach <= 0 || pos.X - reach >= 256 || pos.Y + reach <= 0 || pos.Y - reach >= 256) continue;
					// Cheap omissions come before the expensive asset read: a malformed texture entry, or a
					// sculpt face that is invisible (alpha, invisiprim, unusable texture), never loads its map.
					if (!HasValidTextureEntry(prim.Texture)) continue;
					entry = new Primitive.TextureEntry(prim.Texture, 0, prim.Texture.Length);
					var face0 = await GetFaceTextureAsync(prim, 0, entry.GetFace(0), materials, cancellationToken).ConfigureAwait(false);
					if (face0 == null) continue;
					faceTextures.Add(0, face0);
					// Grid detail follows the projected top-down footprint at this render resolution, so
					// small sculpts cost few triangles (the rasterizer aborts a tile over its triangle budget).
					mesh = await _assetGeometry.GetSculptAsync(sculpt, SculptMesher.SidesForFootprint(FootprintPixels(prim.Scale, rot, mapbmp)),
						cancellationToken).ConfigureAwait(false);
				}
				else mesh = _mesher.GetMesh(prim.Shape, cancellationToken);
				if (mesh == null) continue;
				var vertices = mesh.Vertices.Select(vertex => {
					var p = vertex.Position;
					return new Vector3(p.X * prim.Scale.X, p.Y * prim.Scale.Y, p.Z * prim.Scale.Z) * rot + pos;
				}).ToArray();
				if (Array.Exists(vertices, vertex => !IsFinite(vertex))) continue;
				float minX = vertices.Min(v => v.X), maxX = vertices.Max(v => v.X);
				float minY = vertices.Min(v => v.Y), maxY = vertices.Max(v => v.Y);
				if (minX >= 256 || maxX <= 0 || minY >= 256 || maxY <= 0) continue;
				if (!HasValidTextureEntry(prim.Texture)) continue;

				entry ??= new Primitive.TextureEntry(prim.Texture, 0, prim.Texture.Length);
				IReadOnlyList<MeshTriangle> drawn = meshPlanarFilter ? WithoutUnmappableTriangles(mesh, entry).ToArray() : mesh.Triangles;
				if (assetShape != null) {
					int counted = CountRasterized(drawn, vertices, mapbmp.Width, mapbmp.Height);
					if (assetTriangles + counted > AssetTriangleShare) { ++shareOmitted; LastAssetShare = (assetTriangles, shareOmitted); continue; }
					assetTriangles += counted; LastAssetShare = (assetTriangles, shareOmitted);
				}
				var faceEmissive = environment == null ? null : new Dictionary<int, bool>();
				// P2: the projectors this prim may shadow (its every drawn face can block one, not only those facing up), or null.
				var shadowing = casters?.Reaching(new Vec3(minX, minY, vertices.Min(v => v.Z)), new Vec3(maxX, maxY, vertices.Max(v => v.Z)));
				foreach (var triangle in drawn) {
					cancellationToken.ThrowIfCancellationRequested();
					var (a, b, c, face) = triangle;
					// The picture's own test, unchanged (a NaN cross product is not "downward"): only an upward face is drawn.
					bool downward = MathUtilities.ZOfCrossDiff(ref vertices[a], ref vertices[b], ref vertices[c]) <= 0;
					// The projectors that see this triangle (facing them, inside their frustum), or null. A face that only a projector could need
					// is not even textured when none sees it (review 03 L1).
					var seeing = shadowing == null ? null : casters.Seeing(shadowing, ToVec3(vertices[a]), ToVec3(vertices[b]), ToVec3(vertices[c]));
					if (downward && seeing == null)
						continue;
					if (!faceTextures.TryGetValue(face, out var sampler)) {
						sampler = await GetFaceTextureAsync(prim, (uint)face, entry.GetFace((uint)face), materials, cancellationToken).ConfigureAwait(false);
						faceTextures.Add(face, sampler);
					}
					cancellationToken.ThrowIfCancellationRequested();
					if (sampler == null) continue;
					if (seeing != null)
						casters.Add(seeing, prim.Id, ToVec3(vertices[a]), ToVec3(vertices[b]), ToVec3(vertices[c]), sampler,
							sampler.Transform(mesh.Vertices[a], prim.Scale), sampler.Transform(mesh.Vertices[b], prim.Scale), sampler.Transform(mesh.Vertices[c], prim.Scale));
					if (downward) continue;
					// Fullbright and glow are read from the face's texture-entry fields (bump byte bit 5; the glow byte).
					bool emissive = false;
					if (faceEmissive != null && !faceEmissive.TryGetValue(face, out emissive)) {
						var texture = entry.GetFace((uint)face);
						faceEmissive.Add(face, emissive = texture.Fullbright || texture.Glow > 0);
					}
					rasterizer.AddTriangle(vertices[a], vertices[b], vertices[c],
                        sampler.Transform(mesh.Vertices[a], prim.Scale), sampler.Transform(mesh.Vertices[b], prim.Scale),
                        sampler.Transform(mesh.Vertices[c], prim.Scale), sampler, emissive);
				}
			}

			LastAssetShare = (assetTriangles, shareOmitted);
			plants.Finish();
			if (shareOmitted > 0)
				LOG.Warn($"{shareOmitted} sculpt/mesh prim(s) were omitted because the asset-derived triangles of this render reached their share of {AssetTriangleShare} triangles.");
			// E2 then E3 for every pixel, whatever its frame: the default's frame is lit and shadowed too (ADR 0043). Only a haze map that is the
			// identity (the default's, by construction) is skipped.
			if (environment != null) {
				// P2: one shadow map per kept projector, from the triangles collected above and the terrain the picture lights; the maps live
				// with the looks until the render returns.
				if (casters != null) {
					int width = mapbmp.Width, height = mapbmp.Height;
					sceneLights = casters.Build((x, y) => TerrainSurfaceAt(terrain, x, y, width, height),
						projector => TerrainTopUnder(terrain, projector, width, height), cancellationToken);
					var spent = casters.Budget;
					LastProjectorShadows = new ProjectorShadowStats(casters.Projectors, spent.Triangles, spent.TexelTests);
					LOG.Info($"Projector shadows: {casters.Projectors} map(s), {spent.Triangles} of at most {spent.MaxTriangles} caster triangles, " +
						$"{spent.TexelTests} of at most {spent.MaxTexelTests} shadow-map texel tests.");
					casters = null;
				}
				environment.BuildLooks(await BindProjectorTexturesAsync(sceneLights, cancellationToken).ConfigureAwait(false));
			}
			// E4: a frame whose sun (or moon) is up and bright casts shadows, the default's included. The caster field
			// is the picture's own top surface, so it is captured from the rasterizer after every prim has been submitted. Frames sharing a
			// light direction share one sweep; each distinct direction (at most EnvironmentField.MaxShadowDirections) costs one pass over the
			// tile. Directions are swept one at a time, so the memory is the field plus one plane, however many; a single direction sweeps in
			// place and needs the field alone (ADR 0035, memory per render).
			long shadowMilliseconds = 0;
			if (environment != null && CastShadows) {
				var groups = Enumerable.Range(0, environment.Field.ShadowDirections.Count).Where(environment.GroupCasts).ToArray();
				if (groups.Length > 0) {
					var clock = System.Diagnostics.Stopwatch.StartNew();
					var field = new float[checked(mapbmp.Width * mapbmp.Height)];
					rasterizer.BuildHeightField(terrain, field, terrain.WaterHeight, cancellationToken);
					if (groups.Length == 1) {
						// One direction: the sweep consumes the field in place, so the memory is that one array.
						var shadow = HeightShadow.Cast(field, mapbmp.Width, mapbmp.Height, environment.Field.ShadowDirections[groups[0]], consume: true,
							cancellationToken: cancellationToken);
						environment.SetShadow(groups[0], shadow.IsNone ? null : shadow);
					}
					else {
						// Several directions, one at a time: the field is only read, and each direction writes the planes of the pixels it owns into the
						// one planes array, so the memory is the field plus ONE plane however many directions there are. A pixel is only ever asked
						// for the plane of its own frame's direction, so the result is what separate sweeps would give.
						var planes = HeightShadow.NewPlanes(mapbmp.Width, mapbmp.Height);
						var composite = HeightShadow.Wrap(planes, mapbmp.Width, mapbmp.Height);
						foreach (int group in groups) {
							cancellationToken.ThrowIfCancellationRequested();
							bool cast = HeightShadow.CastInto(field, planes, mapbmp.Width, mapbmp.Height, environment.Field.ShadowDirections[group],
								(x, y) => environment.OwnsShadow(x, y, group), cancellationToken: cancellationToken);
							environment.SetShadow(group, cast ? composite : null);
						}
					}
					field = null; // Released before the picture is graded and drawn.
					shadowMilliseconds = clock.ElapsedMilliseconds;
				}
			}
			Volatile.Write(ref _lastShadowMilliseconds, shadowMilliseconds);
			// E7 (ADR 0050): which pixels show the water surface on top, from the terrain pass and then the rasterizer's opaque tops.
			var surface = environment != null && DrawWaterSurface ? new WaterSurfaceMask(mapbmp.Width, mapbmp.Height) : null;
			if (environment != null) GradeTerrain(terrain, mapbmp, environment, terrainColors, surface, cancellationToken);
			// The overlay is indexed as the terrain pass has always indexed it: by the south-up row, the loop's `y`, while the rasterizer speaks
			// image rows (row 0 north). Both must read the same overlay texel at the same image pixel. With environments there is no overlay
			// (ADR 0049): the water is the frame's.
			int lastRow = mapbmp.Height - 1;
			rasterizer.Draw(terrain, mapbmp, cancellationToken, _waterOverlay == null || environment != null ? null : (x, row, fogged) => {
				var overlaid = OverlayWater(Color.FromArgb(fogged.Red, fogged.Green, fogged.Blue), x, lastRow - row);
				return new SKColor(overlaid.R, overlaid.G, overlaid.B, fogged.Alpha);
			}, environment, surface);
			cancellationToken.ThrowIfCancellationRequested();
			if (surface != null && surface.Any) {
				// The terrain colours are no longer needed: they become the pass's copy of the picture under the water.
				await BindWaterSurfacesAsync(environment, cancellationToken).ConfigureAwait(false);
				var clock = System.Diagnostics.Stopwatch.StartNew();
				WaterSurfacePass.Apply(mapbmp.Bitmap, surface, environment, location.X, location.Y, terrain.WaterHeight, terrainColors, cancellationToken);
				Volatile.Write(ref _lastWaterSurfaceMilliseconds, clock.ElapsedMilliseconds);
			}
			cancellationToken.ThrowIfCancellationRequested();
			environment?.ApplyHaze(mapbmp.Bitmap, cancellationToken);
			cancellationToken.ThrowIfCancellationRequested();
		}

		/// <summary>
		/// The map's lights from the light query: one per usable light parameter, placed exactly as the geometry loop places a prim (finite
		/// group position, usable root rotation normalized for a child, the same altitude bound) so a lamp that is also drawn is lit from
		/// where it is drawn. A blob that <see cref="ExtraParams.TryReadLight"/> refuses, or without a light parameter, adds nothing. A
		/// projector (ADR 0047) also needs the prim's render rotation, composed with the root's for a child exactly as the geometry loop
		/// composes it, and a finite scale; without them, or with a frustum that is not a number, it gives no light. Order does not matter:
		/// <see cref="SceneLights.Create"/> ranks and sorts.
		/// </summary>
		internal static IEnumerable<SceneLight> SceneLightsOf(IEnumerable<PrimLight> lights, double maxPrimHeight, CancellationToken cancellationToken) {
			if (lights == null) yield break;
			foreach (var light in lights) {
				cancellationToken.ThrowIfCancellationRequested();
				if (light == null || !IsFinite(light.GroupPosition)) continue;
				var pos = light.GroupPosition;
				Quaternion? root = null;
				if (light.RootRotation is Quaternion rootRotation) {
					if (!IsUsable(rootRotation) || !IsFinite(light.Position)) continue;
					root = Normalize(rootRotation);
					pos += light.Position * root.Value;
				}
				if (!IsFinite(pos)) continue;
				if (pos.X >= 0f && pos.X < 256f && pos.Y >= 0f && pos.Y < 256f && pos.Z >= maxPrimHeight) continue;
				if (!ExtraParams.TryReadLight(light.ExtraParams, out var found, out var image)) continue;
				var sceneLight = SceneLight.From(pos.X, pos.Y, pos.Z, found);
				if (image is LightImageParams projector) {
					if (light.Rotation is not Quaternion own || !IsUsable(own) || light.Scale is not Vector3 scale || !IsFinite(scale)) continue;
					var rot = Normalize(own);
					if (root is Quaternion parent) rot = Normalize(parent * rot);
					var frustum = Projector.Create(new Vec3(pos.X, pos.Y, pos.Z), ToVec3(new Vector3(1, 0, 0) * rot), ToVec3(new Vector3(0, 1, 0) * rot),
						ToVec3(new Vector3(0, 0, -1) * rot), ToVec3(scale), projector, sceneLight.Size, light.Id);
					if (frustum == null) continue;
					sceneLight = sceneLight with { Projector = frustum };
				}
				yield return sceneLight;
			}
		}

		private static Vec3 ToVec3(Vector3 value) => new(value.X, value.Y, value.Z);

		/// <summary>
		/// The height of the terrain surface the picture lights at region point (x, y): <see cref="GradeTerrain"/> lights pixel column c at
		/// x = (c + 0.5) 256 / width with the blended height of sample c (at 256 px) or 255 c / (width - 1), and likewise for rows. Inverting that
		/// mapping gives the terrain caster the very surface its receivers lie on: terrain casts shadows onto terrain and prims, and a surface
		/// point is never shadowed by its own surface (no sampling-mismatch acne).
		/// </summary>
		/// <summary>
		/// The highest terrain sample under a projector's reach and its origin (an upper bound of <see cref="TerrainSurfaceAt"/> there, since the
		/// blended height interpolates samples bilinearly), so the terrain caster can stop following a rising segment once it is above it.
		/// </summary>
		internal static double TerrainTopUnder(Terrain terrain, Projector projector, int width, int height) {
			double minX = Math.Min(projector.Centre.X - projector.Size, projector.Origin.X), maxX = Math.Max(projector.Centre.X + projector.Size, projector.Origin.X);
			double minY = Math.Min(projector.Centre.Y - projector.Size, projector.Origin.Y), maxY = Math.Max(projector.Centre.Y + projector.Size, projector.Origin.Y);
			double Sample(double metres, int size) {
				double index = metres * size / 256d - 0.5;
				return size == 256 ? index : 255 * index / (size - 1);
			}
			int x0 = (int)Math.Clamp(Math.Floor(Sample(Math.Clamp(minX, 0, 256), width)) - 1, 0, 255), x1 = (int)Math.Clamp(Math.Ceiling(Sample(Math.Clamp(maxX, 0, 256), width)) + 1, 0, 255);
			int y0 = (int)Math.Clamp(Math.Floor(Sample(Math.Clamp(minY, 0, 256), height)) - 1, 0, 255), y1 = (int)Math.Clamp(Math.Ceiling(Sample(Math.Clamp(maxY, 0, 256), height)) + 1, 0, 255);
			double top = double.NegativeInfinity;
			for (int y = y0; y <= y1; ++y)
				for (int x = x0; x <= x1; ++x) {
					double h = terrain.GetBlendedHeight(x, y);
					top = Math.Max(top, double.IsFinite(h) ? h : 0);
				}
			return double.IsFinite(top) ? top : double.PositiveInfinity;
		}

		internal static double TerrainSurfaceAt(Terrain terrain, double x, double y, int width, int height) {
			double column = x * width / 256d - 0.5, row = y * height / 256d - 0.5;
			double sampleX = width == 256 ? column : 255 * column / (width - 1), sampleY = width == 256 ? row : 255 * row / (height - 1);
			double h = terrain.GetBlendedHeight(Math.Clamp(sampleX, 0, 255), Math.Clamp(sampleY, 0, 255));
			return double.IsFinite(h) ? h : 0;
		}

		/// <summary>
		/// Binds each kept projector's image (ADR 0047): through the texture cache, like a face texture, so the processed store keeps the same
		/// colour summary for it. A missing asset, one that does not decode and one that is not a texture project the viewer's grey; other read
		/// failures (a deadline) fail the tile as for any texture. Only the lights that survived the cap are looked up.
		/// </summary>
		private async Task<SceneLights> BindProjectorTexturesAsync(SceneLights lights, CancellationToken cancellationToken) {
			var ids = lights.ProjectorTextureIds;
			if (ids.Count == 0) return lights;
			var images = new Dictionary<Guid, ProjectorTexture>();
			foreach (var id in ids) {
				cancellationToken.ThrowIfCancellationRequested();
				Texture texture = null;
				try { texture = await _textures.GetIfPresentAsync(id, cancellationToken).ConfigureAwait(false); }
				catch (TextureDecodeException error) {
					LOG.Warn($"Cannot decode projector texture {id}; projecting the viewer's grey without caching the failure.", error);
					images.Add(id, ProjectorTexture.Grey);
					continue;
				}
				if (texture == null) LOG.Debug($"Projector texture {id} is missing; projecting the viewer's grey.");
				images.Add(id, texture == null ? ProjectorTexture.Grey : ProjectorTexture.From(texture));
			}
			cancellationToken.ThrowIfCancellationRequested();
			return lights.WithProjectorTextures(id => images[id]);
		}

		/// <summary>The viewer's built-in default water normal map, which it binds for a null <c>normal_map</c> (<c>indra_constants.cpp</c> 73,
		/// <c>lldrawpoolwater.cpp</c> 87-93). Halcyon names its own map instead and does not serve this id, so on a Halcyon grid it is usually missing.</summary>
		internal static readonly Guid ViewerDefaultWaterNormalMap = Guid.Parse("822ded49-9a6c-f61c-cb89-6df54f42cdf4");

		/// <summary>The two maps the viewer binds for a frame (<c>LLDrawPoolWater::setNormalMaps</c>, <c>lldrawpoolwater.cpp</c> 87-93): a null map is the
		/// viewer's default; a null next map is the map itself. The same id twice means one map and no blend (213-223).</summary>
		internal static (Guid Map, Guid Next) WaterNormalMapIds(WaterWaves waves) {
			var map = waves.NormalMap == Guid.Empty ? ViewerDefaultWaterNormalMap : waves.NormalMap;
			var next = waves.NextNormalMap != Guid.Empty ? waves.NextNormalMap : map;
			return (map, next);
		}

		/// <summary>
		/// E7 (ADR 0050): every frame's water surface, its normal maps read through the texture cache as projector images are, with the caller's
		/// cancellation (a read finishing after every caller cancelled never persists, as for any texture). A missing map, one that does not decode and
		/// an asset that is not a texture bind the viewer's default grey image, as the viewer does for a texture without data; each such id warns once.
		/// Other read failures (the cache's deadline) fail the tile, as for any texture.
		/// </summary>
		private async Task BindWaterSurfacesAsync(PixelEnvironment environment, CancellationToken cancellationToken) {
			var maps = new Dictionary<Guid, WaterNormalMap>();
			async Task<WaterNormalMap> Map(Guid id) {
				if (maps.TryGetValue(id, out var known)) return known;
				var map = await ReadWaterNormalMapAsync(id, cancellationToken).ConfigureAwait(false);
				maps[id] = map;
				return map;
			}
			var surfaces = new Dictionary<EnvironmentFrame, WaterSurface>(ReferenceEqualityComparer.Instance);
			foreach (var frame in environment.Field.Frames) {
				if (surfaces.ContainsKey(frame)) continue;
				var (first, second) = WaterNormalMapIds(frame.WaterWaves);
				var map = await Map(first).ConfigureAwait(false);
				var next = second == first ? map : await Map(second).ConfigureAwait(false);
				surfaces[frame] = new WaterSurface(frame, map, next);
			}
			cancellationToken.ThrowIfCancellationRequested();
			environment.BuildWaterSurfaces(frame => surfaces[frame]);
		}

		/// <summary>
		/// One water normal map through the texture cache (ADR 0050): a missing map, one that does not decode and an asset that is not a texture are
		/// the viewer's default grey image, each id warned about once per renderer; other read failures (the cache's deadline) propagate.
		/// </summary>
		internal async Task<WaterNormalMap> ReadWaterNormalMapAsync(Guid id, CancellationToken cancellationToken) {
			cancellationToken.ThrowIfCancellationRequested();
			try {
				var texture = await _textures.GetIfPresentAsync(id, cancellationToken).ConfigureAwait(false);
				if (texture == null && _waterMapWarned.TryAdd(id, true))
					WarnEnvironment($"Water normal map {id} is missing; drawing its water with the viewer's default grey image as the viewer does (no glitter, mostly sky reflection).");
				return texture == null ? WaterNormalMap.Grey : WaterNormalMap.From(texture);
			}
			catch (TextureDecodeException error) {
				if (_waterMapWarned.TryAdd(id, true))
					LOG.Warn($"Cannot decode water normal map {id}; drawing its water with the viewer's default grey image without caching the failure.", error);
				return WaterNormalMap.Grey;
			}
		}

		/// <summary>
		/// The void ocean colour under a frame (ADR 0050 amendment): the mean of its bottomless water's wave field with the frame's own normal
		/// map(s), read like any water map (a missing or undecodable one is the viewer's grey, consistently), at a pixel scale, cached by values, texels and scale.
		/// </summary>
		internal async Task<SKColor> VoidOceanColorAsync(EnvironmentFrame frame, int pixelScale, CancellationToken cancellationToken) {
			var (map, next) = await WaterNormalMapsAsync(frame, cancellationToken).ConfigureAwait(false);
			return VoidOcean.Color(frame, map, next, pixelScale);
		}

		/// <summary>A frame's two water normal maps, read like any water map (ADR 0050).</summary>
		internal async Task<(WaterNormalMap Map, WaterNormalMap Next)> WaterNormalMapsAsync(EnvironmentFrame frame, CancellationToken cancellationToken) {
			var (first, second) = WaterNormalMapIds(frame.WaterWaves);
			var map = await ReadWaterNormalMapAsync(first, cancellationToken).ConfigureAwait(false);
			var next = second == first ? map : await ReadWaterNormalMapAsync(second, cancellationToken).ConfigureAwait(false);
			cancellationToken.ThrowIfCancellationRequested();
			return (map, next);
		}

		/// <summary>The far ocean tile's pixels under a frame (ADR 0051): its bottomless water on the periodic lattice, cached per values, texels and scale.</summary>
		internal async Task<SKColor[]> FarOceanAsync(EnvironmentFrame frame, int pixelScale, CancellationToken cancellationToken) {
			var (map, next) = await WaterNormalMapsAsync(frame, cancellationToken).ConfigureAwait(false);
			return OceanTiles.Far(frame, map, next, pixelScale, cancellationToken);
		}

		/// <summary>The ring tiles' content key under a frame (ADR 0051 amendment).</summary>
		internal async Task<string> RingKeyAsync(EnvironmentFrame frame, int pixelScale, string imageFormat, CancellationToken cancellationToken) {
			var (map, next) = await WaterNormalMapsAsync(frame, cancellationToken).ConfigureAwait(false);
			return OceanTiles.RingKey(frame, map, next, pixelScale, imageFormat);
		}

		/// <summary>The ring tile at a grid position next to <paramref name="regions"/> under a frame (ADR 0051).</summary>
		internal async Task<SKColor[]> RingOceanAsync(EnvironmentFrame frame, int pixelScale, (int X, int Y) tile, IReadOnlyCollection<(int X, int Y)> regions,
				CancellationToken cancellationToken) {
			var (map, next) = await WaterNormalMapsAsync(frame, cancellationToken).ConfigureAwait(false);
			var far = OceanTiles.Far(frame, map, next, pixelScale, cancellationToken);
			return OceanTiles.Ring(frame, map, next, pixelScale, tile, regions, far, cancellationToken);
		}

		// E2 on the terrain: every pixel's own unfogged colour (kept by the terrain pass) lit at the pixel's position by the terrain's slope,
		// then the frame's water fog for submerged pixels, every frame alike (ADR 0049). The viewer lights a surface first and fogs it afterwards.
		// E4: a terrain pixel is shadowed by the caster field at the water-clamped height of the same terrain sample the field used.
		private void GradeTerrain(Terrain terrain, DirectBitmap mapbmp, PixelEnvironment environment, SKColor[] terrainColors, WaterSurfaceMask surface,
				CancellationToken cancellationToken) {
			int width = mapbmp.Width, height = mapbmp.Height;
			for (int x = 0; x < width; ++x) {
				cancellationToken.ThrowIfCancellationRequested();
				var columnRatio = (double)x / (width - 1);
				for (int y = 0; y < height; ++y) {
					var rowRatio = (double)y / (height - 1);
					var yr = (height - 1) - y;
					var look = environment.LookAt(x, yr);
					if (look == null) continue;
					var shadow = environment.ShadowAt(x, yr);
					// The same terrain coordinates the terrain pass sampled for this pixel.
					double sampleX = width == 256 ? x : 255 * columnRatio, sampleY = width == 256 ? y : 255 * rowRatio;
					double ground = terrain.GetBlendedHeight(sampleX, sampleY);
					if (!double.IsFinite(ground)) ground = 0;
					double shaded = shadow == null ? 0 : shadow.Occlusion(x, yr, Math.Max(SurfaceRasterizer.TerrainDepthAt(terrain, x, yr, width, height), terrain.WaterHeight));
					var point = new SurfacePoint((x + 0.5) * (256d / width), (y + 0.5) * (256d / height), ground, TerrainNormal(terrain, sampleX, sampleY), false, shaded);
					var bed = terrainColors[yr * width + x];
					if (ground > terrain.WaterHeight) { mapbmp.Bitmap.SetPixel(x, yr, look.Light.Shade(bed, point)); continue; }
					if (surface != null) surface.Water[yr * width + x] = true;
					// The lit bed reaches the fog in linear light, unclamped, as in the viewer (ADR 0049 amendment, L4).
					mapbmp.Bitmap.SetPixel(x, yr, WaterFog.Encode(WaterFog.ShadeLinear(look.Light.ShadeLinear(bed, point), terrain.WaterHeight - ground, look.Frame), bed.Alpha));
				}
			}
		}

		/// <summary>The unit normal of the blended terrain at a sample point, from a central difference over about 2 m.</summary>
		internal static Vec3 TerrainNormal(Terrain terrain, double x, double y) {
			double x0 = Math.Max(x - 1, 0), x1 = Math.Min(x + 1, 255), y0 = Math.Max(y - 1, 0), y1 = Math.Min(y + 1, 255);
			double slopeX = x1 > x0 ? (terrain.GetBlendedHeight(x1, y) - terrain.GetBlendedHeight(x0, y)) / (x1 - x0) : 0;
			double slopeY = y1 > y0 ? (terrain.GetBlendedHeight(x, y1) - terrain.GetBlendedHeight(x, y0)) / (y1 - y0) : 0;
			if (!double.IsFinite(slopeX) || !double.IsFinite(slopeY)) return SurfacePoint.Up;
			double length = Math.Sqrt(slopeX * slopeX + slopeY * slopeY + 1);
			return new Vec3(-slopeX / length, -slopeY / length, 1 / length);
		}

		/// <summary>
		/// Triangles of a prim that the rasterizer would count against its budget: front-facing (as the draw loop tests), positive
		/// projected area and a bounding box holding at least one pixel centre inside the tile. A conservative stand-in: faces whose
		/// texture later turns out invisible are counted too.
		/// </summary>
		private static int CountRasterized(IReadOnlyList<MeshTriangle> triangles, Vector3[] vertices, int width, int height) =>
			CountRasterized(triangles, vertices, width, height, out _);

		/// <summary>As above, also reporting the pixel tests the rasterizer would add for those triangles (their clipped bounding boxes).</summary>
		private static int CountRasterized(IReadOnlyList<MeshTriangle> triangles, Vector3[] vertices, int width, int height, out long pixelTests) {
			double sx = width / 256d, sy = height / 256d;
			int count = 0;
			pixelTests = 0;
			foreach (var (a, b, c, _) in triangles) {
				if (MathUtilities.ZOfCrossDiff(ref vertices[a], ref vertices[b], ref vertices[c]) <= 0) continue;
				// Same projection and vertex order as SurfaceRasterizer.AddTriangle.
				double ax = vertices[a].X * sx, ay = height - vertices[a].Y * sy, bx = vertices[c].X * sx, by = height - vertices[c].Y * sy,
					cx = vertices[b].X * sx, cy = height - vertices[b].Y * sy;
				double area = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);
				if (!double.IsFinite(area) || area <= 0) continue;
				double left = Math.Max(0, Math.Ceiling(Math.Min(ax, Math.Min(bx, cx)) - 0.5)), top = Math.Max(0, Math.Ceiling(Math.Min(ay, Math.Min(by, cy)) - 0.5));
				double right = Math.Min(width - 1, Math.Floor(Math.Max(ax, Math.Max(bx, cx)) - 0.5)), bottom = Math.Min(height - 1, Math.Floor(Math.Max(ay, Math.Max(by, cy)) - 0.5));
				if (left <= right && top <= bottom) { ++count; pixelTests += ((long)right - (long)left + 1) * ((long)bottom - (long)top + 1); }
			}
			return count;
		}

		// A mesh vertex normal of exactly zero means the asset has no reliable source normal. Planar texture mapping needs a
		// viewer-equivalent normal; none is proven, so such triangles are omitted instead of mapped differently.
		private static IEnumerable<MeshTriangle> WithoutUnmappableTriangles(GeometryMesh mesh, Primitive.TextureEntry entry) {
			var planar = new Dictionary<int, bool>();
			foreach (var triangle in mesh.Triangles) {
				if (!planar.TryGetValue(triangle.Face, out bool isPlanar))
					planar[triangle.Face] = isPlanar = entry.GetFace((uint)triangle.Face).TexMapType == MappingType.Planar;
				if (isPlanar && mesh.Vertices[triangle.A].Normal == Vector3.Zero) continue;
				yield return triangle;
			}
		}

		// Static omission conditions of GetFaceTextureAsync, evaluated for every face a mesh can have (ordinals 0-7),
		// before any texture is loaded. Face 0 alone is not enough: it can be an empty NoGeometry slot.
		private static bool AllMeshFacesInvisible(Primitive.TextureEntry entry, PrimMaterials materials) {
			for (uint face = 0; face < 8; ++face) {
				var texture = entry.GetFace(face);
				var tint = texture.RGBA;
				var id = texture.TextureID.Guid;
				bool omitted = id == Guid.Empty || InvisibleTextureIds.Contains(id)
					|| !UnitChannel(tint.R) || !UnitChannel(tint.G) || !UnitChannel(tint.B) || !UnitChannel(tint.A)
					|| tint.A <= SurfaceRasterizer.InvisibleAlpha / 255f
					|| !float.IsFinite(texture.RepeatU) || !float.IsFinite(texture.RepeatV)
					|| !float.IsFinite(texture.OffsetU) || !float.IsFinite(texture.OffsetV)
					|| !float.IsFinite(texture.Rotation)
					|| texture.TexMapType is not (MappingType.Default or MappingType.Planar)
					|| materials.Resolve(texture).Kind == FaceMaterialKind.Omit;
				if (!omitted) return false;
			}
			return true;
		}

		/// <summary>Larger horizontal extent of the rotated scale box, in pixels of the render bitmap.</summary>
		private static double FootprintPixels(Vector3 scale, Quaternion rotation, DirectBitmap bitmap) {
			var x = Vector3.UnitX * rotation; var y = Vector3.UnitY * rotation; var z = Vector3.UnitZ * rotation;
			double halfX = 0.5 * (Math.Abs((double)x.X) * scale.X + Math.Abs((double)y.X) * scale.Y + Math.Abs((double)z.X) * scale.Z);
			double halfY = 0.5 * (Math.Abs((double)x.Y) * scale.X + Math.Abs((double)y.Y) * scale.Y + Math.Abs((double)z.Y) * scale.Z);
			return Math.Max(2 * halfX * bitmap.Width / 256d, 2 * halfY * bitmap.Height / 256d);
		}

		private static bool IsFinite(Vector3 value) =>
			float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

		private static bool IsUsable(Quaternion value) {
			double normSquared = (double)value.X * value.X + (double)value.Y * value.Y
				+ (double)value.Z * value.Z + (double)value.W * value.W;
			// Vector rotation assumes unit quaternions. Persisted float rounding is
			// tolerated, but arbitrary scale must never lift buried geometry.
			return double.IsFinite(normSquared) && Math.Abs(normSquared - 1d) <= 0.001d;
		}

		private static Quaternion Normalize(Quaternion value) {
			double inverse = 1d / Math.Sqrt((double)value.X * value.X + (double)value.Y * value.Y
				+ (double)value.Z * value.Z + (double)value.W * value.W);
			return new Quaternion((float)(value.X * inverse), (float)(value.Y * inverse),
				(float)(value.Z * inverse), (float)(value.W * inverse));
		}

		// LibreMetaverse's reader tolerates truncated optional fields. Validate framing before handing it the original bytes.
		private static bool HasValidTextureEntry(ReadOnlySpan<byte> bytes) {
			ReadOnlySpan<byte> fieldWidths = [16, 4, 4, 4, 2, 2, 2, 1, 1];
			foreach (int width in fieldWidths)
				if (!ReadTextureField(ref bytes, width, mayEnd: false)) return false;

			// Glow is the last required field. Legacy material and render material UUID groups may follow.
			if (!ReadTextureField(ref bytes, 1, mayEnd: true)) return false;
			for (int i = 0; i < 2 && !bytes.IsEmpty; ++i)
				if (!ReadTextureField(ref bytes, 16, mayEnd: true)) return false;
			return bytes.IsEmpty;
		}

		private static bool ReadTextureField(ref ReadOnlySpan<byte> bytes, int width, bool mayEnd) {
			if (bytes.Length < width) return false;
			bytes = bytes[width..];
			ulong seenFaces = 0;
			while (!bytes.IsEmpty) {
				if (bytes[0] == 0) {
					bytes = bytes[1..];
					return true;
				}
				if (bytes[0] == 0x80) return false; // Noncanonical leading zero in a continuing mask.

				ulong mask = 0;
				byte value;
				do {
					if (bytes.IsEmpty || mask >= 1UL << (Primitive.TextureEntry.MAX_FACES - 7)) return false;
					value = bytes[0];
					bytes = bytes[1..];
					mask = (mask << 7) | (uint)(value & 0x7f);
				} while ((value & 0x80) != 0);

				if ((seenFaces & mask) != 0 || bytes.Length < width) return false;
				seenFaces |= mask;
				bytes = bytes[width..];
			}
			return mayEnd;
		}

		#region Utility Helpers

		internal static Vector3[] ComputeVertices(Vector3 pos, Quaternion rot, Vector3 scale) {
			var vertices = new Vector3[8];
			var radial_scale = scale * 0.5f;
			Vector3 rotated_radial_scale;

			/* * * * * * * * * * * * * * * * * * */
			// OBB VERTEX COMPUTATION
			/* * * * * * * * * * * * * * * * * * */

			/*
			Vertex pattern:
			# XYZ
			0 --+
			1 +-+
			2 +++
			3 -++
			4 ---
			5 +--
			6 ++-
			7 -+-
			*/
			rotated_radial_scale = new Vector3(-radial_scale.X, -radial_scale.Y, radial_scale.Z);
			rotated_radial_scale *= rot;
			vertices[0] = new Vector3(pos.X + rotated_radial_scale.X, pos.Y + rotated_radial_scale.Y, pos.Z + rotated_radial_scale.Z);

			rotated_radial_scale = new Vector3(radial_scale.X, -radial_scale.Y, radial_scale.Z);
			rotated_radial_scale *= rot;
			vertices[1] = new Vector3(pos.X + rotated_radial_scale.X, pos.Y + rotated_radial_scale.Y, pos.Z + rotated_radial_scale.Z);

			rotated_radial_scale = new Vector3(radial_scale.X, radial_scale.Y, radial_scale.Z);
			rotated_radial_scale *= rot;
			vertices[2] = new Vector3(pos.X + rotated_radial_scale.X, pos.Y + rotated_radial_scale.Y, pos.Z + rotated_radial_scale.Z);

			rotated_radial_scale = new Vector3(-radial_scale.X, radial_scale.Y, radial_scale.Z);
			rotated_radial_scale *= rot;
			vertices[3] = new Vector3(pos.X + rotated_radial_scale.X, pos.Y + rotated_radial_scale.Y, pos.Z + rotated_radial_scale.Z);

			rotated_radial_scale = new Vector3(-radial_scale.X, -radial_scale.Y, -radial_scale.Z);
			rotated_radial_scale *= rot;
			vertices[4] = new Vector3(pos.X + rotated_radial_scale.X, pos.Y + rotated_radial_scale.Y, pos.Z + rotated_radial_scale.Z);

			rotated_radial_scale = new Vector3(radial_scale.X, -radial_scale.Y, -radial_scale.Z);
			rotated_radial_scale *= rot;
			vertices[5] = new Vector3(pos.X + rotated_radial_scale.X, pos.Y + rotated_radial_scale.Y, pos.Z + rotated_radial_scale.Z);

			rotated_radial_scale = new Vector3(radial_scale.X, radial_scale.Y, -radial_scale.Z);
			rotated_radial_scale *= rot;
			vertices[6] = new Vector3(pos.X + rotated_radial_scale.X, pos.Y + rotated_radial_scale.Y, pos.Z + rotated_radial_scale.Z);

			rotated_radial_scale = new Vector3(-radial_scale.X, radial_scale.Y, -radial_scale.Z);
			rotated_radial_scale *= rot;
			vertices[7] = new Vector3(pos.X + rotated_radial_scale.X, pos.Y + rotated_radial_scale.Y, pos.Z + rotated_radial_scale.Z);

			return vertices;
		}

		// The one per-face sampler builder for every prim kind (parametric, sculpt, mesh). Every omission that can be decided
		// from the texture entry or the Materials blob happens here before any texture is read.
		// A plant passes the material it is always drawn with (an alpha mask, ADR 0039) instead of one resolved from a Materials blob.
		private async Task<FaceTextureSampler> GetFaceTextureAsync(Prim prim, uint face, Primitive.TextureEntryFace faceTexture,
				PrimMaterials materials, CancellationToken cancellationToken, FaceMaterial? forcedMaterial = null) {
			var tint = faceTexture.RGBA;
			var id = faceTexture.TextureID.Guid;
			if (id == Guid.Empty || InvisibleTextureIds.Contains(id)
				|| !UnitChannel(tint.R) || !UnitChannel(tint.G) || !UnitChannel(tint.B) || !UnitChannel(tint.A)
				|| tint.A <= SurfaceRasterizer.InvisibleAlpha / 255f
				|| !float.IsFinite(faceTexture.RepeatU) || !float.IsFinite(faceTexture.RepeatV)
				|| !float.IsFinite(faceTexture.OffsetU) || !float.IsFinite(faceTexture.OffsetV)
				|| !float.IsFinite(faceTexture.Rotation)
				|| faceTexture.TexMapType is not (MappingType.Default or MappingType.Planar))
				return default;

			var material = forcedMaterial ?? materials.Resolve(faceTexture);
			if (material.Kind == FaceMaterialKind.Omit) {
				// Attributed by the face's own reason: only a parse failure is a data fault worth a warning, and only once per prim.
				if (material.Reason == MaterialOmission.MalformedBlob && materials.TryTakeMalformedNotice())
					LOG.Warn($"Malformed Materials blob on prim {prim.Id} in region {prim.RegionId} ({materials.MalformedReason}); omitting faces that reference a material.");
				else LOG.Debug($"Omitting face {face} of prim {prim.Id}: material {material.Reason}.");
				return default;
			}

			Texture texture;
			try {
				if (id == BlankTextureId) texture = Texture.DEFAULT; // Built-in blank: opaque everywhere, so any mask passes it whole.
				else if (material.Kind == FaceMaterialKind.Mask) {
					// Alpha-mask material: coverage is the fraction of ORIGINAL source texels with alpha at or above the cutoff
					// (equality passes; alpha 0 never passes), reduced from a full-resolution decode, never from averaged alpha.
					// The face is opaque here: a mask material on a face below 0.999 alpha resolves to ordinary blending.
					byte threshold = PrimMaterials.EffectiveThreshold(material.Cutoff);
					var variant = await _textures.GetMaskAsync(id, threshold, cancellationToken).ConfigureAwait(false);
					if (variant == null) return default; // Missing asset: never memoized, nothing to show.
					texture = variant.ToTexture();
				}
				else texture = await _textures.GetAsync(id, Color.Transparent, cancellationToken).ConfigureAwait(false);
			}
			catch (TextureDecodeException error) {
				LOG.Warn($"Cannot decode texture {id} on face {face} of prim {prim.Id} in region {prim.RegionId}; omitting the face.", error);
				return default;
			}

			// A plant's forced alpha mask is cut at the sampled alpha (ADR 0039); every other face keeps the alpha it samples.
			var sampler = new FaceTextureSampler(texture, faceTexture,
				forcedMaterial is { Kind: FaceMaterialKind.Mask } forced ? PrimMaterials.EffectiveThreshold(forced.Cutoff) : null);
			return sampler.IsInvisible ? null : sampler;
		}

		private static bool UnitChannel(float value) => value >= 0 && value <= 1;

		#endregion
	}
}

