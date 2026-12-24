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
		// The same overlay image at the 3D drape's size (ADR 0067: the region-leaf drape is a constant 1024 px); the very array above when PixelScale is 1024.
		private readonly Color[,] _waterOverlayDrape;

		// [Environment] Enabled (ADR 0033), resolved (ADR 0048): true, false, or auto as the grid's EEP schema decides, shared with the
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
		/// <summary>
		/// <c>[MapTileInfo] DetailCellSize</c> (ADR 0093, 0091). With a size this renderer has no triangle, pixel, layer, light, plant or shadow budget, and draws
		/// round prims, sculpts and textures as finely as its pixels need (<see cref="PrimPass.Cell"/>); <see cref="Memory"/> then bounds what runs at once.
		/// </summary>
		internal DetailCell Detail { get; }
		/// <summary>A cell size is asked for, so the detail budgets are lifted.</summary>
		internal bool Unlimited => Detail.IsExact;
		/// <summary>Where 2D renders without budgets ask for the memory of a large triangle list; null asks nowhere (tests, auto).</summary>
		internal MemoryGate Memory { get; set; }

		/// <summary>The finer texture levels a 2D render may hold before it asks for memory: about what the standard triangle budget takes.</summary>
		private const long LargeTextureBytes = 64L << 20;

		/// <summary>Test seam: the share applied by this renderer.</summary>
		internal int AssetTriangleShare { get; set; } = DefaultAssetTriangleShare;
		/// <summary>Test/diagnostic: asset-derived triangles counted by the most recent render and prims omitted for the share.</summary>
		internal (long Triangles, int Omitted) LastAssetShare { get; private set; }

		private readonly TextureCache _textures;
		/// <summary>
		/// The grid's default environment (ADR 0066): what a region with no environment row of its own, and an unusable stored cycle, resolve to,
		/// read from the grid's asset server through the texture cache's reader, the built-in transcription (with a warning) when it cannot be
		/// read. Test seam: <see cref="GridDefaultEnvironment.Fixed"/> pins it without a read.
		/// </summary>
		internal GridDefaultEnvironment GridDefault { get; set; }
		/// <summary>The grid's default frame, as the void ocean, the ring and a region with no row draw it (<see cref="GridDefault"/>).</summary>
		internal async Task<EnvironmentFrame> DefaultFrameAsync(CancellationToken cancellationToken) =>
			(await GridDefault.GetAsync(cancellationToken).ConfigureAwait(false)).Frame;
		/// <summary>The default frame most recently resolved, for a caller that cannot wait (the built-in one before any resolution).</summary>
		internal EnvironmentFrame CurrentDefaultFrame => GridDefault.Current.Frame;
		/// <summary>Test seam: where the environments-enabled terrain pass takes its four detail chains (ADR 0065). Production asks the texture
		/// cache (<see cref="TextureCache.GetTerrainDetailAsync"/>).</summary>
		internal Func<Guid, Color, CancellationToken, Task<Texture>> TerrainDetailSource { get; set; }
		private readonly ParametricMesher _mesher = new();
		private readonly AssetGeometryCache _assetGeometry;

		/// <param name="environment">The resolved [Environment] Enabled. Null takes the configured value, where <c>auto</c> stays off because nothing resolved it.</param>
		public OBBRenderer(AppConfiguration config, TextureCache textures, EnvironmentSwitch environment = null) {
			_textures = textures;
			GridDefault = new GridDefaultEnvironment(_textures == null ? null : (id, ct) => _textures.GetAssetBytesIfPresentAsync(id, ct), WarnEnvironment, info: message => LOG.Info(message));
			TerrainDetailSource = (id, fallback, ct) => _textures.GetTerrainDetailAsync(id, fallback, ct);
			_assetGeometry = new AssetGeometryCache((id, ct) => _textures.GetSculptMapAsync(id, ct),
				(id, detail, ct) => _textures.GetMeshAsync(id, detail, ct), scope: () => _textures.CurrentScope);
			Detail = DetailCell.Of(config);
			if (Unlimited) {
				AssetTriangleShare = PlantTriangleShare = GrassTriangleShare = int.MaxValue;
				PlantPixelShare = GrassPixelShare = ProjectorShadowTriangles = ProjectorShadowTexelTests = long.MaxValue;
			}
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
					var atScale = ScaledOverlay(overlay, pixelScale);
					var atDrape = pixelScale == Tiles3D.DrapeDensity.RegionLeafPixels ? atScale : ScaledOverlay(overlay, Tiles3D.DrapeDensity.RegionLeafPixels);
					_waterOverlay = atScale;
					_waterOverlayDrape = atDrape;
				}
				catch (Exception e) {
					LOG.Warn($"Error loading water overlay '{waterOverlayPath}', skipping.", e);
				}
			}
		}

		// The overlay image resized to size x size, premultiplied: the arrays the classic water pass indexes by pixel.
		private static Color[,] ScaledOverlay(SKBitmap overlay, int size) {
			using var scaled = Imaging.Resize(overlay, size, size);
			var pixels = new PixelAccess(scaled);
			var result = new Color[size, size];
			for (int y = 0; y < size; ++y) {
				var row = pixels.Row(y);
				for (int x = 0; x < size; ++x) {
					var c = pixels.Read(row[x]);
					result[x, y] = Color.FromArgb(c.Alpha,
						c.Red * c.Alpha / 255, c.Green * c.Alpha / 255, c.Blue * c.Alpha / 255);
				}
			}
			return result;
		}

		// The overlay for a bitmap of this width: the drape's own when it is the region-leaf size and PixelScale is not.
		private Color[,] OverlayFor(int width) =>
			_waterOverlayDrape != null && width == _waterOverlayDrape.GetLength(0) ? _waterOverlayDrape : _waterOverlay;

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
			var terrainMaterials = await ReadTerrainMaterialsAsync(region, cancellationToken).ConfigureAwait(false);
			return await RenderAsync(terrain, region.Location.Value, prims, bitmap, cancellationToken, environment, lights, terrainMaterials).ConfigureAwait(false);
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
			// The grid's default (ADR 0066): what no row, an unreadable table and an unusable stored cycle all resolve to.
			var defaults = await GridDefault.GetAsync(cancellationToken).ConfigureAwait(false);
			if (row.Status is EnvironmentRowStatus.NoTable or EnvironmentRowStatus.NoOverridesColumn) {
				// Halcyon d881bc44 reads these tables and columns unconditionally, so on such a database it answers with its default
				// day too: nothing a visitor sees is described by a partial row here.
				if (!_schemaWarned.TryGetValue(region.Id, out var warned) || warned != row.Status) {
					_schemaWarned[region.Id] = row.Status;
					WarnEnvironment(row.Status == EnvironmentRowStatus.NoTable
						? $"Region {region.Id}: its database has no region_environment table (Halcyon region database upgrade 2 not run); rendering the default environment."
						: $"Region {region.Id}: its region_environment table has no script_overrides column (Halcyon region database upgrade 3 not run); rendering the default environment.");
				}
				return new RegionEnvironment(defaults.Frame, false);
			}
			if (row.Status != EnvironmentRowStatus.Present) return new RegionEnvironment(defaults.Frame, true);
			var inputs = new EnvironmentInputs(row.DayCycle, row.ScriptOverrides, row.DayCycleOversizeBytes, row.ScriptOverridesOversizeBytes);
			var warnings = new List<string>();
			var frame = EnvironmentResolver.Resolve(inputs, warnings.Add, cancellationToken, defaults);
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
			var defaults = await GridDefault.GetAsync(cancellationToken).ConfigureAwait(false);
			var claims = new List<ParcelClaim>(set.Parcels.Count);
			foreach (var parcel in set.Parcels) {
				cancellationToken.ThrowIfCancellationRequested();
				if (parcel.NoLand) { warnings.Add($"Parcel {parcel.ParcelId}: it has an environment but no land row; ignored."); continue; }
				if (parcel.BadBitmapBytes is long bad) { warnings.Add($"Parcel {parcel.ParcelId}: its land bitmap is {bad} bytes, not {ParcelEnvironmentRow.BitmapBytes}; ignored."); continue; }
				if (!parcel.WholeRegion && parcel.Bitmap is not { Length: ParcelEnvironmentRow.BitmapBytes }) continue;
				var current = parcel;
				claims.Add(new ParcelClaim(parcel.ParcelId, parcel.WholeRegion ? null : parcel.Bitmap, () => {
					var inputs = new EnvironmentInputs(current.DayCycle, current.ScriptOverrides, current.DayCycleOversizeBytes, current.ScriptOverridesOversizeBytes);
					return EnvironmentResolver.ResolveParcel(inputs, resolved.Frame, message => warnings.Add($"Parcel {current.ParcelId}: {message}"), cancellationToken, defaults);
				}));
			}
			var field = EnvironmentField.Build(resolved.Frame, claims, warnings.Add, Unlimited);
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
				DirectBitmap bitmap, CancellationToken cancellationToken = default, EnvironmentFrame environment = null, IEnumerable<PrimLight> lights = null,
				ViewerTerrain.TerrainMaterialSet terrainMaterials = null) =>
			RenderAsync(terrain, location, prims, bitmap, cancellationToken, EnvironmentField.Uniform(environment), lights, terrainMaterials);

		// The same, for a field of frames (ADR 0036): each pixel takes the frame of its 4 m cell. Only a null field takes exactly the configured
		// MapTileInfo path; a field of default frames is drawn by its own values like any other (ADR 0049). A terrain material set (ADR 0086) draws
		// PBR terrain; null, or a set that cannot be drawn, the legacy textures.
		internal async Task<DirectBitmap> RenderAsync(Terrain terrain, Vector2 location, IEnumerable<Prim> prims,
				DirectBitmap bitmap, CancellationToken cancellationToken, EnvironmentField environment, IEnumerable<PrimLight> lights = null,
				ViewerTerrain.TerrainMaterialSet terrainMaterials = null) {
			prims = await PoseAnimeshAsync(prims, cancellationToken).ConfigureAwait(false);
			var pixels = environment == null ? null : new PixelEnvironment(environment, bitmap.Width, bitmap.Height);
			// E2 grades the terrain's own colour before the water fog, so an environment keeps each pixel's unfogged colour until
			// the prims (and so the lights) are known. Only a render without environments allocates nothing.
			var terrainColors = pixels == null ? null : new SKColor[checked(bitmap.Width * bitmap.Height)];
			var pbrTerrain = await LoadPbrTerrainAsync(terrainMaterials, cancellationToken).ConfigureAwait(false);
			var pbrField = await TerrainToBitmapAsync(terrain, location, bitmap, cancellationToken, pixels, terrainColors, pbrTerrain).ConfigureAwait(false);
			await DrawObjectsAsync(prims, terrain, bitmap, cancellationToken, pixels, terrainColors, lights, location, pbrTerrain: pbrField).ConfigureAwait(false);
			return bitmap;
		}

		// HSV terrain palette for one land pixel of the classic pass, in two steps (ADR 0085): TerrainBand, a pure function of the pixel, then BandHsv.
		// HSV.InterpolateHSV may move its receiver's hue by 360 degrees, and the land path has always let that persist in the render's four palette
		// locals, so BandHsv takes them by reference and runs in the original pixel order; the water path uses copies (see the caller).
		// TerrainBand: 0 too low, 1 too high, 2 to 4 the three interpolated bands with their ratio.
		private static int TerrainBand(double hmod, double low, double high, out float ratio) {
			ratio = 0;
			if (hmod <= low) return 0; // too low
			if (hmod >= high) return 1; // too high
			// HSV-interpolate along the colors
			// first, rescale h to 0.0 - 1.0
			hmod = (hmod - low) / (high - low);
			// now we have to split: 0.00 => color1, 0.33 => color2, 0.67 => color3, 1.00 => color4
			if (hmod < 1d / 3d) { ratio = (float)(hmod * 3d); return 2; }
			if (hmod < 2d / 3d) { ratio = (float)((hmod * 3d) - 1d); return 3; }
			ratio = (float)((hmod * 3d) - 2d);
			return 4;
		}

		private static HSV BandHsv(int band, float ratio, ref HSV hsv1, ref HSV hsv2, ref HSV hsv3, ref HSV hsv4) => band switch {
			0 => hsv1,
			1 => hsv4,
			2 => hsv1.InterpolateHSV(ref hsv2, ratio),
			3 => hsv2.InterpolateHSV(ref hsv3, ratio),
			_ => hsv3.InterpolateHSV(ref hsv4, ratio),
		};

		private Color OverlayWater(Color baseColor, int x, int y, Color[,] overlay) {
			if (overlay == null) return baseColor;
			var overlayColor = overlay[x, y];
			var resultR = overlayColor.R + (baseColor.R * (255 - overlayColor.A) / 255);
			var resultG = overlayColor.G + (baseColor.G * (255 - overlayColor.A) / 255);
			var resultB = overlayColor.B + (baseColor.B * (255 - overlayColor.A) / 255);
			return Color.FromArgb(resultR, resultG, resultB);
		}

		// The terrain pass. With environments disabled (no PixelEnvironment) it is the classic pass, unchanged: the four textures' means
		// interpolated in HSV over three bands with OpenSim's noise, and palette water (byte-identical). With environments enabled it is the
		// viewer's legacy terrain (ADR 0065): every pixel's unfogged colour goes to terrainColors for E2, E1 and E7, as before. With a PBR terrain set
		// (ADR 0086) the classic pass takes the materials' mean colours and the enabled pass the materials; the enabled pass then returns the field
		// the light grade samples the materials from, else null.
		internal async Task<ViewerTerrain.PbrTerrainField> TerrainToBitmapAsync(Terrain terrain, Vector2 location, DirectBitmap mapbmp, CancellationToken cancellationToken,
				PixelEnvironment environment, SKColor[] terrainColors, ViewerTerrain.PbrTerrain pbr = null) {
			if (environment == null) { await ClassicTerrainToBitmapAsync(terrain, location, mapbmp, cancellationToken, pbr).ConfigureAwait(false); return null; }
			return await ViewerTerrainToBitmapAsync(terrain, location, mapbmp, cancellationToken, environment, terrainColors, pbr).ConfigureAwait(false);
		}

		private static readonly Color[] TerrainDefaults = { Texture.TERRAIN_TEXTURE_1_COLOR, Texture.TERRAIN_TEXTURE_2_COLOR, Texture.TERRAIN_TEXTURE_3_COLOR, Texture.TERRAIN_TEXTURE_4_COLOR };

		private async Task ClassicTerrainToBitmapAsync(Terrain terrain, Vector2 location, DirectBitmap mapbmp, CancellationToken cancellationToken,
				ViewerTerrain.PbrTerrain pbr = null) {
			var ids = new[] { terrain.TerrainTexture1, terrain.TerrainTexture2, terrain.TerrainTexture3, terrain.TerrainTexture4 };
			var defaults = TerrainDefaults;
			var textures = new Texture[4];
			// PBR terrain: the materials' mean base colours replace the textures' means; no legacy texture is read.
			for (int i = 0; i < 4 && pbr != null; ++i) textures[i] = new Texture(pbr.MeanColor(i));
			for (int i = 0; i < 4 && pbr == null; ++i) {
				cancellationToken.ThrowIfCancellationRequested();
				try { textures[i] = await _textures.GetAsync(ids[i], defaults[i], cancellationToken).ConfigureAwait(false); }
				catch (TextureDecodeException error) {
					LOG.Warn($"Corrupt terrain texture {ids[i]}; using fallback color without caching the failure.", error);
					textures[i] = new Texture(defaults[i]);
				}
			}

			// the four terrain colors as HSVs for interpolation
			var overlay = OverlayFor(mapbmp.Width);
			var hsv1 = new HSV(textures[0].AverageColor);
			var hsv2 = new HSV(textures[1].AverageColor);
			var hsv3 = new HSV(textures[2].AverageColor);
			var hsv4 = new HSV(textures[3].AverageColor);

			// Rows in parallel (ADR 0085): every pixel's height, noise and band are its own. The water palette is too, so a submerged pixel is
			// written at once. The land palette is not: HSV.InterpolateHSV may move a palette local's hue by 360 degrees and that persists, so
			// land pixels keep their band and ratio here and are coloured afterwards (BandHsv), serially, in the original column-major order,
			// which is exactly the sequence of palette states the serial pass went through.
			int width = mapbmp.Width, height = mapbmp.Height;
			var pixels = new PixelAccess(mapbmp.Bitmap, write: true);
			var bands = new byte[checked(width * height)]; // 0: water, written; else TerrainBand + 1
			var work = new uint[bands.Length]; // a land pixel's ratio (float bits), then its stored colour
			RenderParallelism.For(0, height, cancellationToken, yr => {
				// Y flip the cordinates for the bitmap: hf origin is lower left, bm origin is upper left
				int y = (height - 1) - yr;
				var row = pixels.Row(yr);
				var rowRatio = (double)y / (height - 1); // 0 - 1, for interpolation
				for (int x = 0; x < width; x++) {
					var columnRatio = (double)x / (width - 1); // 0 - 1, for interpolation

					var heightvalue = width == 256 ?
						terrain.GetBlendedHeight(x, y) :
						terrain.GetBlendedHeight(255 * columnRatio, 255 * rowRatio)
					;

					if (double.IsInfinity(heightvalue) || double.IsNaN(heightvalue)) {
						heightvalue = 0d;
					}

					var tileScalarX = 256f / width; // Used to hack back in those constants that were hand-tuned to 256px tiles.
					var tileScalarY = 256f / height; // Used to hack back in those constants that were hand-tuned to 256px tiles.

					// add a bit noise for breaking up those flat colors:
					// - a large-scale noise, for the "patches" (using an doubled s-curve for sharper contrast)
					// - a small-scale noise, for bringing in some small scale variation
					var hmod =
						heightvalue +
						TerrainUtil.InterpolatedNoise(tileScalarX * (x + 33 + (int)location.X * width), tileScalarY * (y + 43 + (int)location.Y * height)) * 1.5f + 1.5f + // 0 - 3
						MathUtilities.SCurve(MathUtilities.SCurve(TerrainUtil.InterpolatedNoise(tileScalarX * (x + (int)location.X * width) / 8.0, tileScalarY * (y + (int)location.Y * height) / 8.0) * .5f + .5f)) * 10f; // 0 - 10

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

					int index = yr * width + x;
					if (heightvalue > terrain.WaterHeight) {
						// Above water: coloured below, in order.
						bands[index] = (byte)(TerrainBand(hmod, low, high, out float ratio) + 1);
						work[index] = BitConverter.SingleToUInt32Bits(ratio);
						continue;
					}
					// Under water, environments disabled: the configured palette.
					var deepwater = new HSV(_waterColor);
					var beachwater = new HSV(_beachColor);

					var waterColor = deepwater.InterpolateHSV(ref beachwater, (float)MathUtilities.SCurve(heightvalue / terrain.WaterHeight));

					// Overlay the water image, if any
					row[x] = pixels.Write(OverlayWater(waterColor.ToColor(), x, y, overlay).ToSkia());
				}
			});
			for (int x = 0; x < width; x++) {
				cancellationToken.ThrowIfCancellationRequested();
				for (int y = 0; y < height; y++) {
					int index = ((height - 1) - y) * width + x;
					if (bands[index] == 0) continue;
					var land = BandHsv(bands[index] - 1, BitConverter.UInt32BitsToSingle(work[index]), ref hsv1, ref hsv2, ref hsv3, ref hsv4);
					work[index] = pixels.Write(land.ToColor().ToSkia());
				}
			}
			RenderParallelism.For(0, height, cancellationToken, yr => {
				var row = pixels.Row(yr);
				for (int x = 0, index = yr * width; x < width; x++, index++) if (bands[index] != 0) row[x] = work[index];
			});
			pixels.Changed();
		}

		/// <summary>Test/diagnostic: milliseconds the most recent environments-enabled terrain pass took (last writer wins).</summary>
		internal long LastTerrainMilliseconds => Volatile.Read(ref _lastTerrainMilliseconds);
		private long _lastTerrainMilliseconds;

		// The viewer's legacy terrain at map scale (ADR 0065): per pixel, the composition and ramp row bilinear from the region's 1 m
		// lattice, the alpha ramp's four weights, and the four detail textures sampled at 12 m repeats in global grid metres from the mip closest
		// to the pixel's footprint, mixed in stored sRGB. Above water that is the pixel; under water it is the bed, seen through E1's fog
		// (every frame, the default's included: ADR 0049; no palette, no WaterOverlay). GradeTerrain then lights it from terrainColors.
		private async Task<ViewerTerrain.PbrTerrainField> ViewerTerrainToBitmapAsync(Terrain terrain, Vector2 location, DirectBitmap mapbmp,
				CancellationToken cancellationToken, PixelEnvironment environment, SKColor[] terrainColors, ViewerTerrain.PbrTerrain pbr = null) {
			if (pbr != null) return PbrTerrainToBitmap(terrain, location, mapbmp, cancellationToken, pbr);
			var started = System.Diagnostics.Stopwatch.StartNew();
			var ids = new[] { terrain.TerrainTexture1, terrain.TerrainTexture2, terrain.TerrainTexture3, terrain.TerrainTexture4 };
			var textures = new Texture[4];
			for (int i = 0; i < 4; ++i) {
				cancellationToken.ThrowIfCancellationRequested();
				try { textures[i] = await TerrainDetailSource(ids[i], TerrainDefaults[i], cancellationToken).ConfigureAwait(false); }
				catch (TextureDecodeException error) {
					LOG.Warn($"Corrupt terrain texture {ids[i]}; using fallback color without caching the failure.", error);
					textures[i] = new Texture(TerrainDefaults[i]);
				}
			}
			int width = mapbmp.Width, height = mapbmp.Height;
			var composition = ViewerTerrain.TerrainComposition.Build(terrain, location, cancellationToken);
			double footprint = Math.Max(255d / (width - 1), 255d / (height - 1));
			var level0 = textures[0].Levels[ViewerTerrain.TerrainDetail.LevelFor(textures[0], footprint)];
			var level1 = textures[1].Levels[ViewerTerrain.TerrainDetail.LevelFor(textures[1], footprint)];
			var level2 = textures[2].Levels[ViewerTerrain.TerrainDetail.LevelFor(textures[2], footprint)];
			var level3 = textures[3].Levels[ViewerTerrain.TerrainDetail.LevelFor(textures[3], footprint)];
			double originX = location.X * 256d, originY = location.Y * 256d;

			// Rows in parallel (ADR 0085): every input is read only (the lattice, the ramp and detail tables, the frames).
			var pixels = new PixelAccess(mapbmp.Bitmap, write: true);
			RenderParallelism.For(0, height, cancellationToken, yr => {
				int y = (height - 1) - yr; // bitmap row 0 is north; y counts from the south
				var rowRatio = (double)y / (height - 1);
				double my = width == 256 ? y : 255 * rowRatio;
				var pixelRow = pixels.Row(yr);
				for (int x = 0; x < width; x++) {
					var columnRatio = (double)x / (width - 1);
					// The pixel's terrain position, exactly as its height is read: x metres at 256 px, else stretched over 0 to 255.
					double mx = width == 256 ? x : 255 * columnRatio;
					var heightvalue = width == 256 ? terrain.GetBlendedHeight(x, y) : terrain.GetBlendedHeight(255 * columnRatio, 255 * rowRatio);
					if (double.IsInfinity(heightvalue) || double.IsNaN(heightvalue)) heightvalue = 0d;

					var (comp, row) = composition.At(mx, my);
					var (w0, w1, w2, w3) = ViewerTerrain.TerrainRamp.Weights(comp, row);
					double gx = originX + mx, gy = originY + my;
					var c0 = ViewerTerrain.TerrainDetail.Sample(level0, gx, gy);
					var c1 = ViewerTerrain.TerrainDetail.Sample(level1, gx, gy);
					var c2 = ViewerTerrain.TerrainDetail.Sample(level2, gx, gy);
					var c3 = ViewerTerrain.TerrainDetail.Sample(level3, gx, gy);
					var ground = new SKColor(
						ToByte(w0 * c0.R + w1 * c1.R + w2 * c2.R + w3 * c3.R),
						ToByte(w0 * c0.G + w1 * c1.G + w2 * c2.G + w3 * c3.G),
						ToByte(w0 * c0.B + w1 * c1.B + w2 * c2.B + w3 * c3.B));
					terrainColors[yr * width + x] = ground;
					// Under water: the bed seen through the frame's fog. GradeTerrain then replaces the pixel with the lit bed, fogged.
					var result = heightvalue > terrain.WaterHeight ? ground : WaterFog.Shade(ground, terrain.WaterHeight - heightvalue, environment.WaterAt(x, yr));
					pixelRow[x] = pixels.Write(new SKColor(result.Red, result.Green, result.Blue));
				}
			});
			pixels.Changed();
			Volatile.Write(ref _lastTerrainMilliseconds, started.ElapsedMilliseconds);
			return null;
		}

		// PBR terrain (ADR 0086): ADR 0065's composition, lattice and ramp unchanged, the ramp's weights thresholded as the
		// viewer's PBR terrain thresholds them, and the four materials sampled at 8 m repeats in region metres through their own transforms and mixed in
		// linear light. The light grade samples the whole material (PbrTerrainField) at every pixel and lights it with PbrShade, replacing the pixel
		// and reading nothing of the first pass (every terrain pixel is opaque), so this pass only binds the field; the unfogged mixed base colour is
		// worked out only for a pixel that has no look (PbrGroundPixel, from GradeTerrain; every frame has one once the looks are built, so none
		// is). The first-pass base sample of every pixel was overwritten unread.
		private ViewerTerrain.PbrTerrainField PbrTerrainToBitmap(Terrain terrain, Vector2 location, DirectBitmap mapbmp, CancellationToken cancellationToken,
				ViewerTerrain.PbrTerrain pbr) {
			var started = System.Diagnostics.Stopwatch.StartNew();
			int width = mapbmp.Width, height = mapbmp.Height;
			var composition = ViewerTerrain.TerrainComposition.Build(terrain, location, cancellationToken);
			var field = pbr.Bind(composition, Math.Max(255d / (width - 1), 255d / (height - 1)));
			Volatile.Write(ref _lastTerrainMilliseconds, started.ElapsedMilliseconds);
			return field;
		}

		/// <summary>
		/// What the PBR terrain pass drew at bitmap pixel (<paramref name="x"/>, <paramref name="yr"/>) before the light grade replaced it: the mixed base
		/// colour, encoded (returned as <paramref name="ground"/>, the pixel's unfogged colour), or under water the bed seen through the frame's fog.
		/// </summary>
		internal static SKColor PbrGroundPixel(Terrain terrain, ViewerTerrain.PbrTerrainField field, PixelEnvironment environment, int width, int height, int x, int yr,
				out SKColor ground) {
			int y = (height - 1) - yr; // bitmap row 0 is north; y counts from the south
			var rowRatio = (double)y / (height - 1);
			double my = width == 256 ? y : 255 * rowRatio;
			var columnRatio = (double)x / (width - 1);
			// The pixel's terrain position, exactly as its height is read (ADR 0065).
			double mx = width == 256 ? x : 255 * columnRatio;
			var heightvalue = width == 256 ? terrain.GetBlendedHeight(x, y) : terrain.GetBlendedHeight(255 * columnRatio, 255 * rowRatio);
			if (double.IsInfinity(heightvalue) || double.IsNaN(heightvalue)) heightvalue = 0d;
			ground = WaterFog.Encode(field.BaseAt(mx, my), 255);
			var result = heightvalue > terrain.WaterHeight ? ground : WaterFog.Shade(ground, terrain.WaterHeight - heightvalue, environment.WaterAt(x, yr));
			return new SKColor(result.Red, result.Green, result.Blue);
		}

		/// <summary>A blended stored value to a byte, half up.</summary>
		private static byte ToByte(double value) => (byte)Math.Clamp((int)Math.Floor(value + 0.5), 0, 255);

		private async Task DrawObjectsAsync(IEnumerable<Prim> prims, Terrain terrain, DirectBitmap mapbmp, CancellationToken cancellationToken,
				PixelEnvironment environment, SKColor[] terrainColors, IEnumerable<PrimLight> primLights, Vector2 location, bool overheadHaze = true,
				IDrapeShadows traced = null, ViewerTerrain.PbrTerrainField pbrTerrain = null, Tiles3D.Structures.GroundPaint paint = null) {
			var rasterizer = new SurfaceRasterizer(mapbmp.Width, mapbmp.Height, Unlimited);
			// Without budgets (ADR 0091): past the triangles the standard budget allows, the render asks for the memory its lists take before they grow.
			using var lease = Unlimited ? Memory?.Open($"The 2D tile of the region at {(int)location.X},{(int)location.Y}") : null;
			// The tile's prims (ADR 0056): the region square, the asset share counted as the rasterizer will count it, emissive faces under an environment.
			PrimPass objects = null;
			objects = new PrimPass(this, (a, b, c, uvA, uvB, uvC, sampler, emissive) => rasterizer.AddTriangle(a, b, c, uvA, uvB, uvC, sampler, emissive, objects.VertexNormals), mapbmp.Width, mapbmp.Height, regionBounded: true) {
				AssetTriangleShare = AssetTriangleShare,
				CountAssetTriangles = (drawn, vertices) => CountRasterized(drawn, vertices, mapbmp.Width, mapbmp.Height),
				ShareChanged = () => LastAssetShare = (objects.AssetTriangles, objects.ShareOmitted),
				ReadEmissive = environment != null, ReadNormals = environment != null,
				Cell = Unlimited ? 256d / mapbmp.Width : 0, // the 2D tile's own cell is its pixel, whatever the 3D one is
			};
			var plants = new PlantPass(this, rasterizer, mapbmp, terrain);

			// Issue #23: keep the existing altitude filter for locally owned prim centers.
			double maxPrimHeight = terrain.TerrainHeightMin + 256.0;
			// The render's lights are known before the geometry (they come from their own query), so the projectors that will shine are known
			// too, and the geometry pass can collect what shadows them (ADR 0047, P2). Without a projector nothing is collected.
			SceneLights sceneLights = null;
			ProjectorCasters casters = null;
			if (environment != null) {
				sceneLights = SceneLights.Create(SceneLightsOf(primLights, maxPrimHeight, cancellationToken), Unlimited);
				// The 3D drape (ADR 0063) shades its projectors by segments traced through the structure bake's voxel grid and the terrain instead
				// of the 2D depth maps; the 2D tile is unchanged.
				if (CastProjectorShadows && traced == null) casters = ProjectorCasters.For(sceneLights, new ProjectorShadowBudget(ProjectorShadowTriangles, ProjectorShadowTexelTests));
				else if (CastProjectorShadows) {
					var unshadowed = sceneLights;
					sceneLights = unshadowed.WithProjectorShadows(index => traced.Projector(unshadowed.Lights[index].Projector));
				}
			}
			plants.Casters = casters;
			objects.Casters = casters;
			// The one prim loop (shared with the 3D structure bake, ADR 0060). A plant's ExtraParams, texture entry and materials are the prim's
			// own and not what the viewer draws, so none of them is looked at.
			Task Fits() {
				long shadowing = casters?.Budget.Triangles ?? 0;
				return lease == null || rasterizer.TriangleCount + shadowing <= SurfaceRasterizer.MaxTriangles && objects.TextureBytes < LargeTextureBytes ? Task.CompletedTask
					: lease.ReserveAsync(rasterizer.MemoryBytes + ProjectorCasters.MemoryFor(shadowing) + objects.TextureBytes, cancellationToken);
			}
			await ForEachRegionPrimAsync(prims, maxPrimHeight,
				async (prim, pos, rot) => {
					await (prim.IsTree ? plants.AddTreeAsync(prim, pos, rot, cancellationToken) : plants.AddGrassAsync(prim, pos, cancellationToken)).ConfigureAwait(false);
					await Fits().ConfigureAwait(false);
				},
				async (prim, pos, rot) => {
					await objects.AddAsync(prim, pos, rot, cancellationToken).ConfigureAwait(false);
					await Fits().ConfigureAwait(false);
				}, cancellationToken).ConfigureAwait(false);

			LastAssetShare = (objects.AssetTriangles, objects.ShareOmitted);
			plants.Finish();
			if (objects.ShareOmitted > 0)
				LOG.Warn($"{objects.ShareOmitted} sculpt/mesh prim(s) were omitted because the asset-derived triangles of this render reached their share of {AssetTriangleShare} triangles.");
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
					static string Of(long spent, long most) => most == long.MaxValue ? $"{spent}" : $"{spent} of at most {most}";
					LOG.Info($"Projector shadows: {casters.Projectors} map(s), {Of(spent.Triangles, spent.MaxTriangles)} caster triangles, " +
						$"{Of(spent.TexelTests, spent.MaxTexelTests)} shadow-map texel tests.");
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
			// A wet region (ADR 0087): the lowest of its terrain samples lies under its water. Only such a region has a submerged receiver, in the 3D drape
			// or in the 2D tile; a dry region (flat land at exactly the water's height included) is lit and shadowed as before.
			bool wet = environment != null && Underwater.IsWet((x, y) => terrain.GetBlendedHeight(x, y), terrain.WaterHeight);
			double waterTop = wet ? terrain.WaterHeight : double.NegativeInfinity;
			if (environment != null && CastShadows) {
				var groups = Enumerable.Range(0, environment.Field.ShadowDirections.Count).Where(environment.GroupCasts).ToArray();
				if (groups.Length > 0 && traced != null) {
					// The 3D drape (ADR 0063): each direction's sun share is traced from the receiver through the structure bake's voxel grid and the
					// terrain, not read from the 2D height field.
					// A bed under the water takes the share of the waves' spread of bent rays that reach the sun (ADR 0087), the spread of its own
					// cell's frame. The tracer asks for it only of a receiver below the water, so a dry region never reads it.
					foreach (int group in groups) {
						var direction = environment.Field.ShadowDirections[group];
						var spreads = SpreadsOf(environment, group, direction, SunSpread.Rays);
						environment.SetShadow(group, traced.Sun(direction, mapbmp.Width, mapbmp.Height, waterTop, (x, y) => spreads[environment.IndexAt(x, y)]));
					}
				}
				else if (groups.Length > 0) {
					var clock = System.Diagnostics.Stopwatch.StartNew();
					var field = new float[checked(mapbmp.Width * mapbmp.Height)];
					rasterizer.BuildHeightField(terrain, field, terrain.WaterHeight, cancellationToken);
					// A wet region's 2D tile lights what is under the water by the bent sun (ADR 0087): its shadow asks the height field where the ray
					// enters the water (WaterEntryShadow). The field is clamped up to the water, so the pixels where something stands above it are kept first.
					bool[] covered = null;
					if (wet) {
						covered = new bool[field.Length];
						float top = (float)terrain.WaterHeight;
						for (int i = 0; i < field.Length; ++i) covered[i] = field[i] > top;
					}
					ISunShadow Entry(ISunShadow cast, int group) {
						if (!wet) return cast;
						var direction = environment.Field.ShadowDirections[group];
						var spreads = SpreadsOf(environment, group, direction, TileSpreadRays);
						return new WaterEntryShadow(cast, direction, mapbmp.Width, mapbmp.Height, terrain.WaterHeight, (x, y) => spreads[environment.IndexAt(x, y)], covered);
					}
					if (groups.Length == 1) {
						// One direction: the sweep consumes the field in place, so the memory is that one array.
						var shadow = HeightShadow.Cast(field, mapbmp.Width, mapbmp.Height, environment.Field.ShadowDirections[groups[0]], consume: true,
							cancellationToken: cancellationToken);
						environment.SetShadow(groups[0], shadow.IsNone ? null : Entry(shadow, groups[0]));
					}
					else {
						// Several directions, one at a time: the field is only read, and each direction writes the planes of the pixels it owns into the
						// one planes array, so the memory is the field plus ONE plane however many directions there are. A pixel is only ever asked
						// for the plane of its own frame's direction, so the result is what separate sweeps would give.
						// A wet region's bed is asked where its ray enters the water, which may be a pixel of another parcel's frame (ADR 0087): there each
						// direction keeps a plane of its own over the whole tile (at most MaxShadowDirections of them), so a pixel's answer is its frame's alone.
						var planes = wet ? null : HeightShadow.NewPlanes(mapbmp.Width, mapbmp.Height);
						var composite = wet ? null : HeightShadow.Wrap(planes, mapbmp.Width, mapbmp.Height);
						foreach (int group in groups) {
							cancellationToken.ThrowIfCancellationRequested();
							var own = wet ? HeightShadow.NewPlanes(mapbmp.Width, mapbmp.Height) : planes;
							bool cast = HeightShadow.CastInto(field, own, mapbmp.Width, mapbmp.Height, environment.Field.ShadowDirections[group],
								wet ? (_, _) => true : (x, y) => environment.OwnsShadow(x, y, group), cancellationToken: cancellationToken);
							environment.SetShadow(group, cast ? Entry(wet ? HeightShadow.Wrap(own, mapbmp.Width, mapbmp.Height) : composite, group) : null);
						}
					}
					field = null; // Released before the picture is graded and drawn.
					shadowMilliseconds = clock.ElapsedMilliseconds;
				}
			}
			Volatile.Write(ref _lastShadowMilliseconds, shadowMilliseconds);
			// E7 (ADR 0050): which pixels show the water surface on top, from the terrain pass and then the rasterizer's opaque tops.
			var surface = environment != null && DrawWaterSurface ? new WaterSurfaceMask(mapbmp.Width, mapbmp.Height) : null;
			// ADR 0068: a 3D drape drawn with environments also keeps the lit bed under the water, its depth and the surface's sun share.
			Tiles3D.DrapeWater water = null;
			if (environment != null && !overheadHaze) {
				mapbmp.Water?.Dispose();
				mapbmp.Water = water = new Tiles3D.DrapeWater(mapbmp.Width, mapbmp.Height);
			}
			if (environment != null) GradeTerrain(terrain, mapbmp, environment, terrainColors, surface, cancellationToken, drape: traced != null, water, pbrTerrain, wet);
			// The overlay is indexed as the terrain pass has always indexed it: by the south-up row, the loop's `y`, while the rasterizer speaks
			// image rows (row 0 north). Both must read the same overlay texel at the same image pixel. With environments there is no overlay
			// (ADR 0049): the water is the frame's.
			int lastRow = mapbmp.Height - 1;
			var overlay = OverlayFor(mapbmp.Width);
			rasterizer.Draw(terrain, mapbmp, cancellationToken, overlay == null || environment != null ? null : (x, row, fogged) => {
				var overlaid = OverlayWater(Color.FromArgb(fogged.Red, fogged.Green, fogged.Blue), x, lastRow - row, overlay);
				return new SKColor(overlaid.R, overlaid.G, overlaid.B, fogged.Alpha);
			}, environment, surface);
			if (paint != null) {
				var ground = SurfaceRasterizer.ForGround(mapbmp.Width, mapbmp.Height);
				paint.AddTo(ground, cancellationToken);
				ground.PaintGround(paint, terrain, mapbmp, environment, water, wet, cancellationToken);
			}
			cancellationToken.ThrowIfCancellationRequested();
			if (surface != null && surface.Any) {
				// The terrain colours are no longer needed: they become the pass's copy of the picture under the water.
				await BindWaterSurfacesAsync(environment, location, cancellationToken).ConfigureAwait(false);
				var clock = System.Diagnostics.Stopwatch.StartNew();
				WaterSurfacePass.Apply(mapbmp.Bitmap, surface, environment, location.X, location.Y, terrain.WaterHeight, terrainColors, cancellationToken);
				Volatile.Write(ref _lastWaterSurfaceMilliseconds, clock.ElapsedMilliseconds);
			}
			cancellationToken.ThrowIfCancellationRequested();
			// E3 models the overhead map camera; the 3D drape (ADR 0058) is seen from any angle and skips it. E3 also carries the display step
			// (DisplayTransform, via Haze); the drape takes the display step alone, as the structure texels do (StructureLighting),
			// and the 3D page undoes it before its own haze.
			if (water != null) {
				// The bed picture: the drape as drawn (land, and anything above the water), with each submerged texel's lit bed instead; then both take
				// the display step.
				water.Bed = PixelAccess.Copy(mapbmp.Bitmap) ?? throw new InvalidOperationException("Cannot copy the drape.");
				var bed = new PixelAccess(water.Bed, write: true);
				int bedWidth = water.Width;
				RenderParallelism.For(0, water.Height, cancellationToken, y => {
					var row = bed.Row(y);
					for (int x = 0, i = y * bedWidth; x < bedWidth; ++x, ++i)
						if (water.Submerged[i]) row[x] = bed.Write(water.LitBed[i]);
				});
				bed.Changed();
				environment.ApplyDisplay(water.Bed, cancellationToken);
			}
			if (overheadHaze) environment?.ApplyHaze(mapbmp.Bitmap, cancellationToken);
			else environment?.ApplyDisplay(mapbmp.Bitmap, cancellationToken);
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
				if (texture == null) {
					LOG.Debug($"Projector texture {id} is missing; projecting the viewer's grey.");
					AssetMisses.Note(AssetMissKind.Texture, id); // A 3D bake's reuse record lists it (ADR 0063); nothing else reads it.
				}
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
		private async Task BindWaterSurfacesAsync(PixelEnvironment environment, Vector2 location, CancellationToken cancellationToken) {
			bool grey = false;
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
				grey |= map.IsGrey || next.IsGrey;
				surfaces[frame] = new WaterSurface(frame, map, next);
			}
			cancellationToken.ThrowIfCancellationRequested();
			environment.BuildWaterSurfaces(frame => surfaces[frame]);
			// Every render that falls back is named, not only the first use of a missing id (that warning is once per map and renderer, and a
			// log read long after it was written never shows which regions lost their wavelets).
			if (grey) NoteWaterFallback($"{(int)location.X},{(int)location.Y}", region: true);
		}

		// Water that fell back to the viewer's grey image since the last summary: region positions, and the void ocean and ring under the default water.
		private readonly ConcurrentDictionary<string, bool> _waterFallbacks = new();

		private void NoteWaterFallback(string where, bool region) {
			_waterFallbacks[where] = true;
			if (region) WarnEnvironment($"Region {where}: its water is drawn with the viewer's default grey image (no wavelets, mostly sky reflection) because a water normal map is missing or cannot be decoded; the warning for that map names it.");
		}

		/// <summary>
		/// Warns once, naming every region (and the ocean) whose water fell back to the viewer's grey image since the last call, and forgets them.
		/// Called when a batch of renders ends (the startup batch, an update's renders), so a missing normal map shows up in the log as the list of
		/// what it cost, not only in the picture. Returns the names, for tests.
		/// </summary>
		internal IReadOnlyList<string> SummarizeWaterFallbacks() {
			var names = new List<string>();
			foreach (var name in _waterFallbacks.Keys) if (_waterFallbacks.TryRemove(name, out _)) names.Add(name);
			if (names.Count == 0) return names;
			names.Sort(StringComparer.Ordinal);
			const int Shown = 50;
			string list = string.Join("; ", names.Take(Shown)) + (names.Count > Shown ? $"; and {names.Count - Shown} more" : "");
			WarnEnvironment($"The water of {names.Count} place(s) was drawn with the viewer's default grey image (no wavelets) in this render because a water normal map is missing or cannot be decoded: {list}.");
			return names;
		}

		/// <summary>
		/// One water normal map through the texture cache (ADR 0050): a missing map, one that does not decode and an asset that is not a texture are
		/// the viewer's default grey image, each id warned about once per renderer; other read failures (the cache's deadline) propagate.
		/// </summary>
		internal async Task<WaterNormalMap> ReadWaterNormalMapAsync(Guid id, CancellationToken cancellationToken) {
			cancellationToken.ThrowIfCancellationRequested();
			try {
				var texture = await _textures.GetIfPresentAsync(id, cancellationToken).ConfigureAwait(false);
				if (texture == null) AssetMisses.Note(AssetMissKind.Texture, id); // A 3D bake's reuse record lists it (ADR 0063).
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
			// The void ocean, the far ocean tile and the ring draw the default water: named in the summary, not warned per call.
			if (map.IsGrey || next.IsGrey) NoteWaterFallback("the void ocean and ocean ring", region: false);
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
		// The 3D drape (ADR 0063) lights each pixel at its own terrain sample, the point of the 3D ground it is draped on, so its
		// traced projector and local-light shadows start where the mesh is; the 2D picture keeps its pixel centres.
		// PBR terrain (ADR 0086): each pixel's material is sampled from the field at the pixel's terrain position and lit by PbrShade at the hillshade
		// normal perturbed by the mixed normal map, seen straight down (the drape is the same top-down picture).
		private void GradeTerrain(Terrain terrain, DirectBitmap mapbmp, PixelEnvironment environment, SKColor[] terrainColors, WaterSurfaceMask surface,
				CancellationToken cancellationToken, bool drape = false, Tiles3D.DrapeWater water = null, ViewerTerrain.PbrTerrainField pbr = null, bool wet = false) {
			int width = mapbmp.Width, height = mapbmp.Height;
			// The depth codes' range is the region's own (ADR 0076 amended 2026-12-21), found before the first texel is coded.
			if (water != null) water.Range = WaterView.DepthRangeOf(terrain.GetBlendedHeight, terrain.WaterHeight);
			// Rows in parallel (ADR 0085): the looks, shadows and lights are built before this pass and only read (LightGrade's PBR shading is
			// built once, thread-safely, on first use); each pixel writes only its own bitmap pixel and its own index of the masks.
			var pixels = new PixelAccess(mapbmp.Bitmap, write: true);
			RenderParallelism.For(0, height, cancellationToken, yr => {
				int y = (height - 1) - yr;
				var rowRatio = (double)y / (height - 1);
				var pixelRow = pixels.Row(yr);
				for (int x = 0; x < width; ++x) {
					var columnRatio = (double)x / (width - 1);
					var look = environment.LookAt(x, yr);
					if (look == null) {
						// A pixel without a look keeps what the terrain pass draws; the PBR pass left it to be worked out here (it has none to lose).
						if (pbr != null) {
							var drawn = PbrGroundPixel(terrain, pbr, environment, width, height, x, yr, out var unfogged);
							terrainColors[yr * width + x] = unfogged;
							pixelRow[x] = pixels.Write(drawn);
						}
						continue;
					}
					var shadow = environment.ShadowAt(x, yr);
					// The same terrain coordinates the terrain pass sampled for this pixel.
					double sampleX = width == 256 ? x : 255 * columnRatio, sampleY = width == 256 ? y : 255 * rowRatio;
					double ground = terrain.GetBlendedHeight(sampleX, sampleY);
					if (!double.IsFinite(ground)) ground = 0;
					// A bed under the water of a wet region (ADR 0087) is lit by the refracted sun through its depth of water, in the 2D tile as in the 3D drape:
					// the depth is the one shared threshold below the water's top, and only a wet region has one.
					double underWater = wet ? Underwater.DepthBelow(terrain.WaterHeight, ground) : 0;
					// The 3D drape's traced shadow asks the bed at its own height, water never blocking light but bending it (ADR 0063). The 2D height field's casters
					// are clamped up to the water: a submerged bed's shadow is asked where its bent ray enters it (WaterEntryShadow), else at the surface above it.
					double shaded;
					if (shadow == null) shaded = 0;
					else if (underWater > 0 && shadow is IWaterEntryShadow entry) shaded = entry.BedOcclusion(x, yr, underWater);
					else {
						double receiver = shadow.TracesFromBed ? ground
							: Math.Max(SurfaceRasterizer.TerrainDepthAt(terrain, x, yr, width, height), terrain.WaterHeight);
						shaded = shadow.Occlusion(x, yr, receiver);
					}
					var point = drape ? new SurfacePoint(sampleX, sampleY, ground, TerrainNormal(terrain, sampleX, sampleY), false, shaded, underWater)
						: new SurfacePoint((x + 0.5) * (256d / width), (y + 0.5) * (256d / height), ground, TerrainNormal(terrain, sampleX, sampleY), false, shaded, underWater);
					var bed = terrainColors[yr * width + x];
					byte alpha = pbr == null ? bed.Alpha : (byte)255; // every terrain pixel is opaque; the PBR pass leaves terrainColors unwritten
					var material = pbr == null ? default : pbr.SampleAt(sampleX, sampleY, point.Normal);
					if (ground > terrain.WaterHeight) {
						pixelRow[x] = pixels.Write(pbr == null ? look.Light.Shade(bed, point) : look.Light.ShadePbrTerrain(material, point, alpha));
						continue;
					}
					if (surface != null) surface.Water[yr * width + x] = true;
					// The lit bed reaches the fog in linear light, unclamped, as in the viewer (ADR 0049 amendment, L4).
					var litBed = pbr == null ? look.Light.ShadeLinear(bed, point) : look.Light.ShadePbrTerrainLinear(material, point);
					pixelRow[x] = pixels.Write(WaterFog.Encode(WaterFog.ShadeLinear(litBed, terrain.WaterHeight - ground, look.Frame), alpha));
					if (water != null) {
						// The same lit bed before the fog, the depth, and the surface's sun share as the water surface pass reads it.
						int index = yr * width + x;
						water.Submerged[index] = true;
						water.LitBed[index] = WaterFog.Encode(litBed, alpha);
						water.Depth[index] = WaterView.DepthCode(terrain.WaterHeight - ground, water.Range);
						double lit = shadow == null ? 1 : 1 - shadow.Occlusion(x, yr, terrain.WaterHeight);
						water.Lit[index] = (byte)Math.Clamp((int)Math.Round(lit * 255, MidpointRounding.AwayFromZero), 0, 255);
						// ADR 0087: the bed's sun share, the same texel graded again with the sun fully blocked (every light path's direct
						// term takes min(da, 1 - shadow)), for the page's caustic gain.
						var dark = point with { Shadow = 1 };
						var unlit = pbr == null ? look.Light.ShadeLinear(bed, dark) : look.Light.ShadePbrTerrainLinear(material, dark);
						water.Sun[index] = Underwater.SunShare(litBed, unlit);
					}
				}
			});
			pixels.Changed();
		}

		/// <summary>The waves' spreads of the sun under water (ADR 0087) of the frames of one shadow direction, by frame index (null for another direction's).</summary>
		private static SunSpread[] SpreadsOf(PixelEnvironment environment, int group, Vec3 direction, int rays) {
			var spreads = new SunSpread[environment.Field.Frames.Count];
			for (int i = 0; i < spreads.Length; ++i)
				if (environment.Field.ShadowGroupOf(i) == group) spreads[i] = SunSpread.For(environment.Field.Frames[i], direction, rays);
			return spreads;
		}

		/// <summary>The rays of the waves' spread of a wet region's 2D tile (the fallback, hard refracted edges in 2D, is 0). The 3D bake's is
		/// <see cref="SunSpread.Rays"/>.</summary>
		internal const int TileSpreadRays = SunSpread.Rays;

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
		internal static IEnumerable<MeshTriangle> WithoutUnmappableTriangles(GeometryMesh mesh, Primitive.TextureEntry entry) {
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
				// A PBR face (ADR 0083) reads nothing of its texture entry but the texture generation, so only its material can omit it, and that
				// is read after the geometry.
				if (materials.PbrFaces.Contains((int)face) && texture.TexMapType is MappingType.Default or MappingType.Planar
					&& materials.Resolve(texture, (int)face).Kind == FaceMaterialKind.Pbr) return false;
				var tint = texture.RGBA;
				var id = texture.TextureID.Guid;
				bool omitted = id == Guid.Empty || InvisibleTextureIds.Contains(id)
					|| !UnitChannel(tint.R) || !UnitChannel(tint.G) || !UnitChannel(tint.B) || !UnitChannel(tint.A)
					|| tint.A <= SurfaceRasterizer.InvisibleAlpha / 255f
					|| !float.IsFinite(texture.RepeatU) || !float.IsFinite(texture.RepeatV)
					|| !float.IsFinite(texture.OffsetU) || !float.IsFinite(texture.OffsetV)
					|| !float.IsFinite(texture.Rotation)
					|| texture.TexMapType is not (MappingType.Default or MappingType.Planar)
					|| materials.Resolve(texture, (int)face).Kind == FaceMaterialKind.Omit;
				if (!omitted) return false;
			}
			return true;
		}

		/// <summary>Larger horizontal extent of the rotated scale box, in pixels of the render bitmap.</summary>
		private static double FootprintPixels(Vector3 scale, Quaternion rotation, DirectBitmap bitmap) =>
			FootprintPixels(scale, rotation, bitmap.Width, bitmap.Height);

		/// <summary>Larger horizontal extent of the rotated scale box, in pixels at a density of <paramref name="width"/> by <paramref name="height"/> pixels per 256 m.</summary>
		private static double FootprintPixels(Vector3 scale, Quaternion rotation, double width, double height) {
			var x = Vector3.UnitX * rotation; var y = Vector3.UnitY * rotation; var z = Vector3.UnitZ * rotation;
			double halfX = 0.5 * (Math.Abs((double)x.X) * scale.X + Math.Abs((double)y.X) * scale.Y + Math.Abs((double)z.X) * scale.Z);
			double halfY = 0.5 * (Math.Abs((double)x.Y) * scale.X + Math.Abs((double)y.Y) * scale.Y + Math.Abs((double)z.Y) * scale.Z);
			return Math.Max(2 * halfX * width / 256d, 2 * halfY * height / 256d);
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
		internal static bool HasValidTextureEntry(ReadOnlySpan<byte> bytes) {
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
		private Task<FaceTextureSampler> GetFaceTextureAsync(Prim prim, uint face, Primitive.TextureEntryFace faceTexture,
				PrimMaterials materials, CancellationToken cancellationToken, FaceMaterial? forcedMaterial = null) =>
			MakeFaceSamplerAsync(_textures, faceTexture, materials, cancellationToken, forcedMaterial, prim: prim, face: face);

		// A sprite part (ADR 0056) has no prim: it passes none, and its texture reads go through chargeRead first.
		// The prim and face only name the face in log messages, formatted when one is written.
		internal static async Task<FaceTextureSampler> MakeFaceSamplerAsync(TextureCache textures, Primitive.TextureEntryFace faceTexture,
				PrimMaterials materials, CancellationToken cancellationToken, FaceMaterial? forcedMaterial = null,
				Action<Guid> chargeRead = null, Prim prim = null, uint face = 0) {
			// A PBR face (ADR 0083) is drawn from its material: none of the texture-entry tests below applies to it.
			if (forcedMaterial == null && materials != null && materials.PbrFaces.Contains((int)face))
				return await MakePbrSamplerAsync(textures, faceTexture, materials, cancellationToken, chargeRead, prim, face).ConfigureAwait(false);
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

			var material = forcedMaterial ?? materials.Resolve(faceTexture, (int)face);
			if (material.Kind == FaceMaterialKind.Omit) {
				// Attributed by the face's own reason: only a parse failure is a data fault worth a warning, and only once per prim.
				if (material.Reason == MaterialOmission.MalformedBlob && materials.TryTakeMalformedNotice())
					LOG.Warn(prim == null
						? $"Malformed Materials blob on a sprite part ({materials.MalformedReason}); omitting faces that reference a material."
						: $"Malformed Materials blob on prim {prim.Id} in region {prim.RegionId} ({materials.MalformedReason}); omitting faces that reference a material.");
				else LOG.Debug(prim == null
					? $"Omitting sprite face {face}: material {material.Reason}."
					: $"Omitting face {face} of prim {prim.Id}: material {material.Reason}.");
				return default;
			}

			if (id != BlankTextureId) {
				if (textures == null) return null;
				chargeRead?.Invoke(id);
			}
			Texture texture;
			try {
				if (id == BlankTextureId) texture = Texture.DEFAULT; // Built-in blank: opaque everywhere, so any mask passes it whole.
				else if (material.Kind == FaceMaterialKind.Mask) {
					// Alpha-mask material: coverage is the fraction of ORIGINAL source texels with alpha at or above the cutoff
					// (equality passes; alpha 0 never passes), reduced from a full-resolution decode, never from averaged alpha.
					// The face is opaque here: a mask material on a face below 0.999 alpha resolves to ordinary blending.
					byte threshold = PrimMaterials.EffectiveThreshold(material.Cutoff);
					var variant = await textures.GetMaskAsync(id, threshold, cancellationToken).ConfigureAwait(false);
					if (variant == null) { AssetMisses.Note(AssetMissKind.Mask, id, threshold); return default; } // Missing asset: never memoized, nothing to show.
					texture = variant.ToTexture();
				}
				else texture = await textures.GetAsync(id, Color.Transparent, cancellationToken).ConfigureAwait(false);
			}
			catch (TextureDecodeException error) {
				LOG.Warn(prim == null
					? $"Cannot decode texture {id} on sprite face {face}; omitting the face."
					: $"Cannot decode texture {id} on face {face} of prim {prim.Id} in region {prim.RegionId}; omitting the face.", error);
				return default;
			}

			// A plant's forced alpha mask is cut at the sampled alpha (ADR 0039); every other face keeps the alpha it samples.
			var sampler = new FaceTextureSampler(texture, faceTexture,
				forcedMaterial is { Kind: FaceMaterialKind.Mask } forced ? PrimMaterials.EffectiveThreshold(forced.Cutoff) : null) {
				Source = id == BlankTextureId ? null
					: material.Kind == FaceMaterialKind.Mask ? new TextureSource(id, TextureChain.Mask, PrimMaterials.EffectiveThreshold(material.Cutoff)) : new TextureSource(id, TextureChain.Color),
			};
			return sampler.IsInvisible ? null : sampler;
		}

		/// <summary>
		/// A PBR face's sampler (ADR 0083), or null to omit the face. Of the texture entry only the texture
		/// generation is read (default or planar; anything else is omitted, as for a legacy face). The face is omitted, never drawn as its legacy
		/// entry: when its override cannot be relied on, its material is missing or not Halcyon's canonical document, the
		/// effective material cannot be drawn (<see cref="PbrFaceMaterial.TryCreate"/>), or its base colour, metallic-roughness, emissive or normal
		/// texture (ADR 0083: kind 5 chains, alpha ignored) is missing or undecodable. A missing material or texture is noted for a 3D
		/// bake's reuse record. Transport failures, the read deadline and cancellation propagate, as for every asset (ADR 0024).
		/// </summary>
		private static async Task<FaceTextureSampler> MakePbrSamplerAsync(TextureCache textures, Primitive.TextureEntryFace faceTexture,
				PrimMaterials materials, CancellationToken cancellationToken, Action<Guid> chargeRead, Prim prim, uint face) {
			string Where() => prim == null ? $"sprite face {face}" : $"face {face} of prim {prim.Id}";
			if (faceTexture.TexMapType is not (MappingType.Default or MappingType.Planar)) return default;
			if (materials.Resolve(faceTexture, (int)face).Kind != FaceMaterialKind.Pbr || materials.PbrFaceAt((int)face) is not { Certain: true } pbr) {
				LOG.Debug($"Omitting PBR {Where()}: {materials.PbrFaceAt((int)face)?.UncertainReason ?? "its material cannot be relied on"}.");
				return default;
			}
			if (textures == null) return null;
			chargeRead?.Invoke(pbr.Material);
			var read = await textures.GetMaterialAsync(pbr.Material, cancellationToken).ConfigureAwait(false);
			cancellationToken.ThrowIfCancellationRequested();
			if (read.Status != PbrMaterialStatus.Ok) {
				AssetMisses.Note(AssetMissKind.Material, pbr.Material); // A 3D bake's reuse record lists it (ADR 0063).
				LOG.Debug($"Omitting PBR {Where()}: material {pbr.Material} {(read.Status == PbrMaterialStatus.Missing ? "is missing" : "is not readable: " + read.Reason)}.");
				return default;
			}
			var drawable = PbrFaceMaterial.TryCreate(PbrMaterialMerge.Apply(read.Values, pbr.Override), out var reason);
			if (drawable == null) {
				LOG.Debug($"Omitting PBR {Where()}: {reason}.");
				return default;
			}
			Texture texture;
			var id = drawable.BaseTexture;
			if (id == Guid.Empty) texture = Texture.DEFAULT; // The viewer binds white: the factor alone shows.
			else {
				chargeRead?.Invoke(id);
				try {
					switch (drawable.AlphaMode) {
						case PbrMaterialValues.AlphaOpaque:
							// The texture's alpha is ignored entirely: the alpha-ignored chain (kind 5) keeps every texel's stored colour.
							texture = await textures.GetTerrainDetailIfPresentAsync(id, cancellationToken, forPbr: true).ConfigureAwait(false);
							if (texture == null) AssetMisses.Note(AssetMissKind.Texture, id);
							break;
						case PbrMaterialValues.AlphaMask:
							var variant = await textures.GetMaskAsync(id, drawable.Threshold, cancellationToken).ConfigureAwait(false);
							if (variant == null) AssetMisses.Note(AssetMissKind.Mask, id, drawable.Threshold);
							texture = variant?.ToTexture();
							break;
						default:
							texture = await textures.GetIfPresentAsync(id, cancellationToken).ConfigureAwait(false);
							if (texture == null) AssetMisses.Note(AssetMissKind.Texture, id);
							break;
					}
				}
				catch (TextureDecodeException error) {
					LOG.Warn($"Cannot decode the base colour texture {id} of PBR {Where()}{(prim == null ? "" : $" in region {prim.RegionId}")}; omitting the face.", error);
					return default;
				}
				if (texture == null) {
					LOG.Debug($"Omitting PBR {Where()}: its base colour texture {id} is missing.");
					return default;
				}
			}
			// The data textures: each a kind 5 chain (alpha ignored), read as bytes the viewer reads linear (metallic-roughness, normal) or
			// as sRGB (emissive). A missing or undecodable one omits the face, as a missing base colour texture does.
			PbrDataSampler data = null;
			if (drawable.MetallicRoughnessTexture != Guid.Empty || drawable.EmissiveTexture != Guid.Empty || drawable.NormalTexture != Guid.Empty) {
				async Task<(bool Ok, Texture Texture)> LoadData(Guid dataId, string what) {
					if (dataId == Guid.Empty) return (true, null);
					chargeRead?.Invoke(dataId);
					try {
						var loaded = await textures.GetTerrainDetailIfPresentAsync(dataId, cancellationToken, forPbr: true).ConfigureAwait(false);
						if (loaded == null) {
							AssetMisses.Note(AssetMissKind.Texture, dataId);
							LOG.Debug($"Omitting PBR {Where()}: its {what} texture {dataId} is missing.");
							return (false, null);
						}
						return (true, loaded);
					}
					catch (TextureDecodeException error) {
						LOG.Warn($"Cannot decode the {what} texture {dataId} of PBR {Where()}{(prim == null ? "" : $" in region {prim.RegionId}")}; omitting the face.", error);
						return (false, null);
					}
				}
				var (okMr, mr) = await LoadData(drawable.MetallicRoughnessTexture, "metallic-roughness").ConfigureAwait(false);
				if (!okMr) return default;
				var (okEmissive, emissive) = await LoadData(drawable.EmissiveTexture, "emissive").ConfigureAwait(false);
				if (!okEmissive) return default;
				var (okNormal, normal) = await LoadData(drawable.NormalTexture, "normal").ConfigureAwait(false);
				if (!okNormal) return default;
				data = new PbrDataSampler(mr, drawable.MetallicRoughnessTransform, emissive, drawable.EmissiveTransform, normal, drawable.NormalTransform) {
					TextureIds = [drawable.MetallicRoughnessTexture, drawable.EmissiveTexture, drawable.NormalTexture] };
			}
			var sampler = new FaceTextureSampler(texture, drawable, faceTexture.TexMapType == MappingType.Planar, data) {
				Source = id == Guid.Empty ? null : drawable.AlphaMode switch {
					PbrMaterialValues.AlphaOpaque => new TextureSource(id, TextureChain.Opaque),
					PbrMaterialValues.AlphaMask => new TextureSource(id, TextureChain.Mask, drawable.Threshold),
					_ => new TextureSource(id, TextureChain.Color),
				},
			};
			return sampler.IsInvisible ? null : sampler;
		}

		private static bool UnitChannel(float value) => value >= 0 && value <= 1;

		#endregion
	}
}

