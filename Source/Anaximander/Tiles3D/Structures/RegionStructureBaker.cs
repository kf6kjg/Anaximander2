using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DataReader;

namespace Anaximander.Tiles3D.Structures {
	/// <summary>
	/// What a region's 3D tile carries for structures (ADR 0060): a fresh bake (<see cref="Mesh"/>, null when nothing survived or a stop line
	/// omitted it), or a reused published content (<see cref="Reused"/>, its name or null for "none"). <see cref="Record"/>, when set, writes the
	/// reuse record once the tile is staged, with the terrain and structure names it was staged with. A reused production bake also reuses
	/// the terrain content the bake's drape was published in (<see cref="ReusedTerrain"/>, ADR 0063), as the drape is part of the same bake.
	/// </summary>
	internal sealed record RegionStructure(StructureMesh Mesh, bool Reused, string ReusedName, Action<string, string, CancellationToken> Record) {
		internal string ReusedTerrain { get; init; }
		/// <summary>A reused structure's extent and geometric error, from its record: it is staged without being read back.</summary>
		internal StructureBounds? ReusedBounds { get; init; }
		internal double ReusedError { get; init; }
		/// <summary>A fresh bake's plant content (ADR 0080): its bytes and extent; null when the region delivers no plant.</summary>
		internal byte[] Plants { get; init; }
		internal StructureBounds? PlantsBounds { get; init; }
		/// <summary>A reused bake's published plant content and its recorded extent; null when it has none.</summary>
		internal string ReusedPlants { get; init; }
		internal StructureBounds? ReusedPlantsBounds { get; init; }
		/// <summary>The reuse record of a production bake (ADR 0080): as <see cref="Record"/>, with the plant content's staged name (null: none);
		/// <see cref="Commit"/> uses it instead of <see cref="Record"/> when set (a production bake sets both; its Record names no plants).</summary>
		internal Action<string, string, string, CancellationToken> RecordWithPlants { get; init; }

		/// <summary>Writes the reuse record with the names the tile was staged with.</summary>
		internal void Commit(string terrainName, string structureName, string plantsName, CancellationToken cancellationToken) {
			if (RecordWithPlants != null) RecordWithPlants(terrainName, structureName, plantsName, cancellationToken);
			else Record?.Invoke(terrainName, structureName, cancellationToken);
		}
	}

	/// <summary>A region's production 3D bake (ADR 0063): its drape (null when reused; the caller owns it), the terrain read and the structures.</summary>
	/// <param name="Environment">The environment field the region was baked with, reused or not (ADR 0064: its look file entry); null when
	/// environments are disabled.</param>
	/// <param name="Misses">The asset reads that gave nothing (ADR 0100), a reused bake's as recorded; null when the bake must be made again whatever they say
	/// (it was given up for want of memory).</param>
	internal sealed record RegionBake(DirectBitmap Drape, Terrain Terrain, RegionStructure Structure, Eep.EnvironmentField Environment = null,
		IReadOnlyList<AssetMiss> Misses = null);

	/// <summary>
	/// Bakes or reuses a region's structures (ADR 0060) and, in production, its drape with them (ADR 0063: the drape takes the structures'
	/// traced shadows, so the two are one bake with one reuse key). At most <see cref="MaxConcurrentBakes"/> bakes run at once in the process
	/// (region and parent bakes alike), each under the render deadline. A bake that passes a stop line is baked again with voxels twice as large,
	/// until it fits; a deadline or any other failure throws, which the 3D stage treats as the 0058 isolation case; the caller's
	/// cancellation propagates.
	/// <para>
	/// With a cell size asked for (ADR 0093, the renderer's <see cref="OBBRenderer.Detail"/>) every bake has exactly that voxel: it is never made coarser, has no stop
	/// lines and no deadline once its reads are done, and asks <see cref="Memory"/> for the memory it is expected to need and waits for it. Each size has a
	/// reuse key of its own, except where the output is known to be the same as auto's (<see cref="ProcessedRegionStore.StructureRecord.Cells"/>): a region with
	/// nothing in it at any size, and one of plain boxes in single colours that no budget touches at 0.25 m.
	/// </para>
	/// <para>
	/// Such a bake that would need more memory than the machine or container could ever give (<see cref="MemoryGate.Limit"/>, by its own counts) is skipped with one warning
	/// (ADR 0091 amended 2026-12-22). A region with a published tile with structures keeps it: the bake throws <see cref="BakeMemoryException"/>. Any other region gets its
	/// terrain, water and plants without structures. Neither writes a reuse record, so the next update or start tries again.
	/// </para>
	/// </summary>
	internal sealed class RegionStructureBaker {
		private static readonly log4net.ILog LOG = log4net.LogManager.GetLogger(typeof(RegionStructureBaker));
		internal const int MaxConcurrentBakes = 2;
		/// <summary>The process-wide bake slots.</summary>
		internal static readonly SemaphoreSlim Slots = new(MaxConcurrentBakes, MaxConcurrentBakes);

		private readonly OBBRenderer _renderer;
		private readonly ProcessedRegionStore _store;
		private readonly TimeSpan _deadline;
		private readonly StructureLimits _limits;
		private readonly bool _exact;
		private readonly DetailCell _cell;
		private readonly int _drapeSize;

		/// <param name="limits">The bake's standard stop lines; null for <see cref="StructureLimits.Production"/> (tests force a small budget). With a cell
		/// size they stop nothing and only tell which regions they would have touched.</param>
		/// <param name="drapeSize">The drape's pixels on a side: <see cref="DrapeDensity.RegionLeafPixels"/> (0.25 m a texel, whatever PixelScale is, ADR 0067);
		/// tests use a smaller one. It is part of the reuse key, so a drape of another size is never reused.</param>
		internal RegionStructureBaker(OBBRenderer renderer, ProcessedRegionStore store, TimeSpan deadline, StructureLimits limits = null,
				int drapeSize = DrapeDensity.RegionLeafPixels) {
			_renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
			_store = store;
			_deadline = deadline;
			_limits = limits ?? StructureLimits.Production;
			_cell = renderer.Detail;
			_exact = _cell.IsExact;
			Working = _exact ? StructureLimits.Unlimited : _limits;
			if (drapeSize < 2) throw new ArgumentOutOfRangeException(nameof(drapeSize));
			_drapeSize = drapeSize;
		}

		/// <summary>The installation's look salt (ADR 0069): with environments on, a region's 3D tiles carry look values (the water panes' colour
		/// ramp), so a new salt is part of the reuse key and every region is baked again. Only its one-way fingerprint enters the key. Null in tests.</summary>
		internal Eep.LookSalt LookSalt { get; init; }

		/// <summary>The pixels across a region of the 2D tile whose plant set the 3D plant content takes (<c>MapTileInfo.PixelScale</c>, ADR 0080): the 2D
		/// pass counts its plants' footprints and budgets at that size, so a region with plants takes it into its reuse key.</summary>
		internal int PlantPixelScale { get; init; } = Constants.PixelScale;

		/// <summary>Whether the tile's pictures are written as KTX2 (ADR 0096; <see cref="RegionTilesetOutput.Textures"/>): part of the reuse key.</summary>
		internal bool Textures { get; init; }

		/// <summary>Where a bake at a cell size asks for its memory, and what it may need at most (ADR 0091); null asks nowhere and has no limit (tests, auto).</summary>
		internal MemoryGate Memory { get; init; }
		/// <summary>The peak estimate from which such a bake is logged: what a standard bake may use at most.</summary>
		internal const long LargeBakeBytes = StructureBake.MemoryBudgetBytes;

		/// <summary>The version of what a cell size changes in a bake (ADR 0093): the round prims' sides, the texture rule, the margin. Part of <see cref="CellKey"/>.</summary>
		private const int CellVersion = 1;
		/// <summary>
		/// The reuse key of a bake at a cell size (ADR 0093), from the key of the same inputs under auto: no size takes another's output, or auto's, for its own.
		/// </summary>
		internal static string CellKey(string key, DetailCell cell) =>
			cell.IsAuto ? key : Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"anaximander-detail-cell {CellVersion} {cell.Name}\n{key}")));

		/// <summary>The version of what a bake reads that auto coarsens until it reads farther than 8 m (ADR 0093 amended 2026-12-22). Part of <see cref="WideKey"/>.</summary>
		private const int WideVersion = 1;
		/// <summary>
		/// The reuse key of an automatic bake that ended at <paramref name="voxel"/> metres and read farther than 8 m (<see cref="StructureLimits.ReadMarginFor"/>), from the key of the inputs as far as it read. Its
		/// output depends on prims the ordinary key does not hold, and an earlier build lost structures there and wrote the ordinary key.
		/// </summary>
		internal static string WideKey(string key, double voxel) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
			System.Text.Encoding.UTF8.GetBytes(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"anaximander-auto-margin {WideVersion} {voxel}\n{key}"))));
		/// <summary>Whether a budgeted bake at <paramref name="voxel"/> metres reads farther than the ordinary 8 m: every one but those at 0.25 m.</summary>
		private bool IsWide(double voxel) => !_exact && Working.ReadMarginFor(voxel) > StructureBake.RegionMargin;

		/// <summary>The lines and the margin this baker works with: the standard ones, or none with a cell size (tests set some, which no array of theirs reaches).</summary>
		internal StructureLimits Working { get; init; }

		/// <summary>The drape's pixels on a side.</summary>
		internal int DrapeSize => _drapeSize;
		/// <summary>The production drape size (tests compare keys against it).</summary>
		internal const int ProductionDrapeSize = DrapeDensity.RegionLeafPixels;

		/// <summary>Tests only: the number of region bakes run (not reused) by this baker.</summary>
		internal int Baked => Volatile.Read(ref _baked);
		private int _baked;

		/// <summary>Structures only (no drape, no lighting): tests and ADR 0060's callers.</summary>
		/// <param name="x">The region's grid position (its node), part of the key and checked against a reused name.</param>
		/// <param name="published">Whether a structure name is a verified published content file in the 3D folder.</param>
		internal async Task<RegionStructure> BakeAsync(Region region, int x, int y, Terrain terrain, Func<string, bool> published, CancellationToken cancellationToken) {
			cancellationToken.ThrowIfCancellationRequested();
			var prims = await region.GetPrimsAsync(cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException($"Prim read failed for {region.Id}.");
			return await BakeAsync(region.Id, x, y, terrain, prims, published, cancellationToken).ConfigureAwait(false);
		}

		/// <param name="neighbours">The region's neighbour mask (<see cref="StructureBake.NeighbourBit"/>); every neighbour present by default.</param>
		/// <param name="hood">The region's and its adjacent regions' terrains; null for the region's own terrain only.</param>
		internal async Task<RegionStructure> BakeAsync(Guid regionId, int x, int y, Terrain terrain, IReadOnlyList<Prim> prims, Func<string, bool> published,
				CancellationToken cancellationToken, int neighbours = StructureBake.AllNeighbours, Neighbourhood hood = null) =>
			(await BakeCoreAsync(regionId, x, y, terrain, prims, neighbours, null, null, published, null, cancellationToken, hood).ConfigureAwait(false)).Structure;

		/// <summary>
		/// The production bake of a region's 3D tile (ADR 0063): reads its terrain, prims, environment and lights, and either reuses its published
		/// terrain and structure contents (same key, both still published, every missed read still missing) or bakes its structures, lit, and
		/// draws its drape with their traced shadows.
		/// </summary>
		/// <param name="neighbours">The region's neighbour mask: a member region at each set bit's position, online or offline with a known position.</param>
		/// <param name="publishedTerrain">Whether a terrain name is a verified published content file in the 3D folder.</param>
		/// <param name="publishedPlants">Whether a plant content name is a verified published file in the 3D folder (ADR 0080); null: none is.</param>
		/// <param name="keepsStructures">Whether the region's position has a published tile with structures that a skipped bake leaves in place
		/// (<see cref="RegionTilesetOutput.HasStructures"/>); null: none has.</param>
		/// <exception cref="BakeMemoryException">The bake needs more memory than there is and the published tile is kept; the warning is logged.</exception>
		internal async Task<RegionBake> BakeRegionAsync(Region region, int x, int y, int neighbours, Func<string, bool> publishedStructure,
				Func<string, bool> publishedTerrain, CancellationToken cancellationToken, Func<string, bool> publishedPlants = null, Func<bool> keepsStructures = null) {
			cancellationToken.ThrowIfCancellationRequested();
			Terrain terrain;
			IReadOnlyList<Prim> prims;
			Eep.EnvironmentField environment;
			IReadOnlyList<PrimLight> lights;
			IReadOnlyList<AdjacentTerrain> adjacent;
			ViewerTerrain.TerrainMaterialSet terrainMaterials;
			// The region's reads come under the render deadline, as the 2D drape's did, its adjacent regions' terrains among them
			//; the key, record and file checks after them do not.
			using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)) {
				deadline.CancelAfter(_deadline);
				var ct = deadline.Token;
				try {
					terrain = await region.GetTerrainAsync(ct).ConfigureAwait(false) ?? throw new InvalidOperationException($"Terrain read failed for {region.Id}.");
					prims = await region.GetPrimsAsync(ct).ConfigureAwait(false) ?? throw new InvalidOperationException($"Prim read failed for {region.Id}.");
					environment = await _renderer.ResolveEnvironmentFieldAsync(region, ct).ConfigureAwait(false);
					lights = await _renderer.ResolveFieldLightsAsync(region, environment, ct).ConfigureAwait(false);
					adjacent = await region.GetAdjacentTerrainsAsync(ct).ConfigureAwait(false);
					terrainMaterials = await _renderer.ReadTerrainMaterialsAsync(region, ct).ConfigureAwait(false);
				}
				catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
					throw new TimeoutException($"The reads for the 3D bake of region {region.Id} passed the render deadline of {_deadline.TotalSeconds:0} s.");
				}
			}
			return await BakeRegionAsync(region.Id, x, y, terrain, prims, neighbours, region.Location.Value, environment, lights, publishedStructure, publishedTerrain,
				cancellationToken, hood: Neighbourhood.Of(region.Id, terrain, adjacent), publishedPlants: publishedPlants, terrainMaterials: terrainMaterials,
				keepsStructures: keepsStructures).ConfigureAwait(false);
		}

		/// <summary>As the production overload, from the rows the region's 2D tile was drawn from (ADR 0100).</summary>
		/// <param name="drawnFrom">Everything the region's two tiles are drawn from (<see cref="Reuse.RegionState.Whole"/>), as part of the reuse key: whatever draws the 2D tile
		/// again bakes this one too, and only a bake from the very same state, by the same code, is taken again. Null leaves the key to the bake's own inputs.</param>
		/// <param name="fresh">Bake even when the published contents could be reused.</param>
		internal Task<RegionBake> BakeRegionAsync(Region region, int x, int y, int neighbours, RegionRows rows, Func<string, bool> publishedStructure,
				Func<string, bool> publishedTerrain, CancellationToken cancellationToken, Func<string, bool> publishedPlants = null, Func<bool> keepsStructures = null, byte[] drawnFrom = null, bool fresh = false) =>
			BakeCoreAsync(region.Id, x, y, rows.Terrain, rows.Prims, neighbours, new DrapeInputs(region.Location.Value, rows.Environment, rows.Lights, rows.TerrainMaterials),
				publishedTerrain, publishedStructure, null, cancellationToken, Neighbourhood.Of(region.Id, rows.Terrain, rows.Adjacent), publishedPlants, keepsStructures, drawnFrom, fresh);

		/// <summary>As the production overload, from rows already read (tests and the measurement harness).</summary>
		/// <param name="environment">The region's resolved environment field; null when environments are disabled.</param>
		/// <param name="hood">The region's and its adjacent regions' terrains; null for the region's own terrain only.</param>
		/// <param name="terrainMaterials">The region's PBR terrain set (ADR 0086); null for the legacy textures.</param>
		internal Task<RegionBake> BakeRegionAsync(Guid regionId, int x, int y, Terrain terrain, IReadOnlyList<Prim> prims, int neighbours,
				LibreMetaverse.Vector2 location, Eep.EnvironmentField environment, IReadOnlyList<PrimLight> lights, Func<string, bool> publishedStructure,
				Func<string, bool> publishedTerrain, CancellationToken cancellationToken, BakeMeasurement measurement = null, Neighbourhood hood = null,
				Func<string, bool> publishedPlants = null, ViewerTerrain.TerrainMaterialSet terrainMaterials = null, Func<bool> keepsStructures = null) =>
			BakeCoreAsync(regionId, x, y, terrain, prims, neighbours, new DrapeInputs(location, environment, lights, terrainMaterials), publishedTerrain,
				publishedStructure, measurement, cancellationToken, hood, publishedPlants, keepsStructures);

		/// <summary>The drape's inputs beyond the terrain: the grid location, the environment field (null: disabled), the lights and the PBR terrain
		/// set (null: the legacy textures).</summary>
		private sealed record DrapeInputs(LibreMetaverse.Vector2 Location, Eep.EnvironmentField Environment, IReadOnlyList<PrimLight> Lights,
			ViewerTerrain.TerrainMaterialSet TerrainMaterials = null);

		/// <summary>The drape's size is the key's first value: a drape drawn at another size (before ADR 0067 the drape followed PixelScale, 512 px
		/// at the development grid) is never reused for this one. The rest of the key: its field (frames and cell map) and, when enabled, the terrain pass's version, its lights, the
		/// terrain's textures and elevations, and the renderer's own.</summary>
		private void WriteDrapeKey(StructureInputKey.Writer w, Terrain terrain, DrapeInputs drape,
				int terrainPassVersion = ViewerTerrain.TerrainComposition.Version) {
			w.Int(_drapeSize);
			// The drape's stored encoding (ADR 0067): a published PNG leaf is never reused as the JPEG one.
			var (format, settings) = DrapeDensity.EncodingId(Textures);
			w.Int(format); w.Int(settings);
			w.Int(drape.Environment == null ? 0 : 1);
			if (drape.Environment is { } field) {
				w.Int(field.Frames.Count);
				foreach (var frame in field.Frames) w.Bytes(Eep.EnvironmentFrameCodec.Encode(frame));
				for (int cy = 0; cy < Eep.ParcelBitmap.CellsPerSide; ++cy)
					for (int cx = 0; cx < Eep.ParcelBitmap.CellsPerSide; ++cx) w.Int(field.FrameOfCell(cx, cy));
				// The enabled terrain pass (ADR 0065): a change to it re-bakes enabled drapes only; the classic drape does not use it.
				w.Int(terrainPassVersion);
				if (LookSalt != null) w.Text(LookSalt.Fingerprint);
			}
			w.Int(drape.Lights?.Count ?? -1);
			foreach (var light in drape.Lights ?? Array.Empty<PrimLight>()) StructureInputKey.WriteLight(w, light);
			w.Guid(terrain.TerrainTexture1); w.Guid(terrain.TerrainTexture2); w.Guid(terrain.TerrainTexture3); w.Guid(terrain.TerrainTexture4);
			foreach (double e in (ReadOnlySpan<double>)[terrain.ElevationNWLow, terrain.ElevationNWHigh, terrain.ElevationNELow, terrain.ElevationNEHigh,
				terrain.ElevationSWLow, terrain.ElevationSWHigh, terrain.ElevationSELow, terrain.ElevationSEHigh, terrain.TerrainHeightMin])
				w.Double(e);
			_renderer.WriteDrapeKey(w);
			// PBR terrain (ADR 0086): only a region with a set writes its ids, override bytes and the PBR terrain pass's version,
			// so no other region's key changes and TerrainComposition.Version is untouched. It changes the classic drape too.
			drape.TerrainMaterials?.WriteKey(w);
			// Underwater sunlight (ADR 0087): only a wet region's key carries the submerged light's version, so a dry region's keys,
			// files and bytes stay as they were and a stage that changes submerged light re-bakes the wet regions alone.
			if (drape.Environment != null && Eep.Underwater.IsWet((x, y) => terrain.GetBlendedHeight(x, y), terrain.WaterHeight)) {
				WriteUnderwaterKey(w, Eep.WaveSlopes.CodeMadeFingerprint);
				WriteDepthRangeKey(w, Eep.WaterView.DepthRangeOf(terrain.GetBlendedHeight, terrain.WaterHeight));
			}
		}

		/// <summary>
		/// The key's term of a region with water deeper than 64 m, whose tile states its depth <paramref name="range"/> (ADR 0076 amended 2026-12-21). Only such
		/// a region writes it, so its tile written before (its codes saturated at 64 m) is drawn again, and no shallower region's key, file or name changes.
		/// </summary>
		internal static void WriteDepthRangeKey(StructureInputKey.Writer w, double range) {
			if (!(range > Eep.WaterView.DepthRange)) return;
			w.Text("depth-range");
			w.Double(range);
		}

		/// <summary>
		/// A wet region's term of the key (ADR 0087): the submerged light's version, and the content of the code-made normal map that drives the softening,
		/// so a change to either re-bakes the wet regions. The map's fingerprint is a parameter so a test can show it enters the key.
		/// </summary>
		internal static void WriteUnderwaterKey(StructureInputKey.Writer w, string normalMapFingerprint) {
			w.Text("underwater");
			w.Int(Eep.Underwater.Version);
			w.Text(normalMapFingerprint);
		}

		/// <summary>The reuse key of a structures-only bake (no drape, no lighting) of <paramref name="prims"/>: tests compute a record's key with it.</summary>
		internal static string StructuresKey(Guid regionId, int x, int y, Terrain terrain, IEnumerable<Prim> prims, int neighbours = StructureBake.AllNeighbours,
				Neighbourhood hood = null) =>
			KeyOf(regionId, x, y, terrain, InputsOf(regionId, terrain, prims, neighbours, hood), neighbours, hood, null, CancellationToken.None);

		/// <summary>
		/// The reuse key of a production bake with a drape (tests): as <see cref="BakeRegionAsync"/> computes it, with the terrain pass's version
		/// given, so a test can show where <see cref="ViewerTerrain.TerrainComposition.Version"/> enters the key.
		/// </summary>
		internal string DrapeKey(Guid regionId, int x, int y, Terrain terrain, IEnumerable<Prim> prims, LibreMetaverse.Vector2 location,
				Eep.EnvironmentField environment, IReadOnlyList<PrimLight> lights, int terrainPassVersion = ViewerTerrain.TerrainComposition.Version,
				ViewerTerrain.TerrainMaterialSet terrainMaterials = null) {
			var drape = new DrapeInputs(location, environment, lights, terrainMaterials);
			var rows = prims as IReadOnlyList<Prim> ?? new List<Prim>(prims);
			var plants = Plants.RegionPlants.Inputs(rows, StructureBake.MaxPrimHeight(terrain));
			return KeyOf(regionId, x, y, terrain, InputsOf(regionId, terrain, rows, StructureBake.AllNeighbours, null), StructureBake.AllNeighbours, null,
				w => { WriteDrapeKey(w, terrain, drape, terrainPassVersion); WritePlantKey(w, regionId, plants); }, CancellationToken.None);
		}

		/// <summary>
		/// A plant region's key material (ADR 0080), written only when the 2D plant pass has rows to read, so a region without plants keeps the key it
		/// had before plants had a 3D content: the plant version, the 2D tile size and the plant shares the set is counted at, and every plant row the
		/// pass reads (neighbours' too: they share the budgets) in query order.
		/// </summary>
		private void WritePlantKey(StructureInputKey.Writer w, Guid regionId, IReadOnlyList<Prim> plants) {
			if (plants.Count == 0) return;
			w.Text("plants");
			w.Int(Plants.RegionPlants.Version); w.Int(PlantPixelScale);
			// The standard shares with a cell size too: a region whose plants stay under them has auto's key where its output is auto's (ADR 0091).
			w.Int(_exact ? OBBRenderer.DefaultPlantTriangleShare : _renderer.PlantTriangleShare); w.Int(_exact ? OBBRenderer.DefaultPlantPixelShare : _renderer.PlantPixelShare);
			w.Int(_exact ? OBBRenderer.DefaultGrassTriangleShare : _renderer.GrassTriangleShare); w.Int(_exact ? OBBRenderer.DefaultGrassPixelShare : _renderer.GrassPixelShare);
			w.Int(_renderer.PlantTemplateTriangleCap);
			w.Int(plants.Count);
			foreach (var prim in plants) StructureInputKey.WritePrim(w, prim, prim.RegionId != null && prim.RegionId != regionId);
		}

		/// <summary>A bake's input prims (<see cref="StructureBake.Inputs"/>): with a void edge, every one of the region's own prims (ADR 0063).</summary>
		private static List<Prim> InputsOf(Guid regionId, Terrain terrain, IEnumerable<Prim> prims, int neighbours, Neighbourhood hood, double margin = StructureBake.RegionMargin) =>
			StructureBake.Inputs(prims, StructureBake.MaxPrimHeight(terrain), neighbours == StructureBake.AllNeighbours ? null : regionId, hood, margin);

		/// <summary>
		/// The reuse key (ADR 0060, 0063): the code versions, the position, the terrain, every input prim row and whether it is the region's own,
		/// the neighbour mask, the adjacent regions' terrains and, for a production bake, the drape's inputs.
		/// </summary>
		/// <param name="margin">How far past the region's square <paramref name="inputs"/> were read, metres.</param>
		private static string KeyOf(Guid regionId, int x, int y, Terrain terrain, IReadOnlyList<Prim> inputs, int neighbours, Neighbourhood hood,
				Action<StructureInputKey.Writer> drape, CancellationToken cancellationToken, double margin = StructureBake.RegionMargin) =>
			StructureInputKey.Compute(StructureInputKey.CodeVersion, x, y, (hx, hy) => terrain.GetBlendedHeight(hx, hy), terrain.WaterHeight, inputs,
				cancellationToken, prim => prim.RegionId != regionId, w => {
					w.Int(neighbours);
					w.Int(hood == null ? 0 : 1);
					hood?.WriteKey(w);
					w.Int(drape == null ? 0 : 1);
					drape?.Invoke(w);
					// Surfaces near the ground (ADR 0097): only a region that may have one writes the rule, so any other keeps its key, files and bytes.
					if (MayPaint(terrain, inputs, neighbours, hood, margin)) { w.Text("ground-paint"); w.Int(GroundPaint.Version); w.Double(GroundPaint.Limit); }
				});

		/// <summary>Whether anything of <paramref name="inputs"/> may be painted into the ground (<see cref="GroundPaint.May"/>); a bake looks for it only then.</summary>
		private static bool MayPaint(Terrain terrain, IReadOnlyList<Prim> inputs, int neighbours, Neighbourhood hood, double margin) =>
			GroundPaint.May(inputs, (x, y) => terrain.GetBlendedHeight(x, y), terrain.WaterHeight, neighbours, hood, margin);

		private async Task<RegionBake> BakeCoreAsync(Guid regionId, int x, int y, Terrain terrain, IReadOnlyList<Prim> prims, int neighbours, DrapeInputs drape,
				Func<string, bool> publishedTerrain, Func<string, bool> published, BakeMeasurement measurement, CancellationToken cancellationToken,
				Neighbourhood hood = null, Func<string, bool> publishedPlants = null, Func<bool> keepsStructures = null, byte[] drawnFrom = null, bool fresh = false) {
			await PoseAsync(regionId, prims, neighbours != StructureBake.AllNeighbours, cancellationToken).ConfigureAwait(false);
			// Only the prims that can reach the region and its margin are inputs: the key and the bake both use this list.
			var inputs = InputsOf(regionId, terrain, prims, neighbours, hood, Working.ReadMarginFor(_cell.Metres));
			bool ownWhole = neighbours != StructureBake.AllNeighbours;
			var world = (East: x * 256d, North: y * 256d);
			var node = new NodeKey(1, x, y);
			// The plants (ADR 0080) belong to the production bake: its drape takes their shadows and its environment lights them.
			var plantRows = drape == null ? new List<Prim>() : Plants.RegionPlants.Inputs(prims, StructureBake.MaxPrimHeight(terrain));
			string KeyFor(List<Prim> read, double margin) => KeyOf(regionId, x, y, terrain, read, neighbours, hood, drape == null ? null : w => {
				WriteDrapeKey(w, terrain, drape); WritePlantKey(w, regionId, plantRows);
				if (drawnFrom != null) { w.Text("drawn-from"); w.Bytes(drawnFrom); }
			}, cancellationToken, margin);
			string key = KeyFor(inputs, Working.ReadMarginFor(_cell.Metres));
			// What auto wrote, under its key, serves a size only when its record says so; what a size wrote has a key of its own. The margin of the largest sizes
			// is wider, so a region with prims there has other inputs, and another key, than auto's.
			string cellKey = CellKey(key, _cell);
			// What a bake at this voxel reads: the inputs, and past an 8 m margin the prims farther off, after the others, so that a line on the sources never leaves
			// out one of the inputs for them.
			List<Prim> ReadAt(double voxel) {
				if (!IsWide(voxel)) return inputs;
				var near = new HashSet<Prim>(inputs, ReferenceEqualityComparer.Instance);
				var read = new List<Prim>(inputs);
				foreach (var prim in InputsOf(regionId, terrain, prims, neighbours, hood, Working.ReadMarginFor(voxel))) if (!near.Contains(prim)) read.Add(prim);
				return read;
			}
			string WideKeyAt(double voxel) => WideKey(KeyFor(ReadAt(voxel), Working.ReadMarginFor(voxel)), voxel);
			bool HoldsHere(ProcessedRegionStore.StructureRecord stored) {
				if (_exact) return stored.Key == cellKey || stored.Key == key && stored.HoldsFor(_cell);
				bool wide = MayBeWide(stored, inputs.Count > 0);
				if (stored.Key == key) return stored.HoldsFor(_cell) && !wide;
				if (!wide) return false;
				for (int level = 0; level <= StructureBake.MaxRegionCoarsening; ++level)
					if (StructureBake.RegionVoxel * (1 << level) is var voxel && IsWide(voxel) && stored.Key == WideKeyAt(voxel)) return true;
				return false;
			}
			var last = _store?.LoadStructureRecord(regionId, cancellationToken);
			if (!fresh && last is { } stored && HoldsHere(stored)
				&& (stored.Name == null || stored.Bounds != null && Tileset.ParseStructureName(stored.Name) == node && published(stored.Name))
				&& (drape == null || stored.Terrain != null && Tileset.ParseName(stored.Terrain) == node && publishedTerrain(stored.Terrain))
				&& (stored.Plants == null || stored.PlantsBounds != null && Tileset.ParsePlantsName(stored.Plants) == node && publishedPlants?.Invoke(stored.Plants) == true)
				&& await StillMissingAsync(stored.Misses, cancellationToken).ConfigureAwait(false))
				return new RegionBake(null, terrain, new RegionStructure(null, true, stored.Name, null) {
					ReusedTerrain = drape == null ? null : stored.Terrain, ReusedBounds = stored.Bounds, ReusedError = stored.Error,
					ReusedPlants = drape == null ? null : stored.Plants, ReusedPlantsBounds = drape == null ? null : stored.PlantsBounds,
				}, drape?.Environment, stored.Misses);

			await Slots.WaitAsync(cancellationToken).ConfigureAwait(false);
			var misses = new AssetMisses();
			StructureMesh mesh = null;
			DirectBitmap bitmap = null;
			byte[] plantBytes = null;
			StructureBounds? plantBounds = null;
			// Whether a standard limit touches this region (ADR 0091): what an automatic bake left out or coarsened, or one at a cell size kept past a line; and
			// whether anything in it is drawn for the cell size.
			bool limited = drape?.Environment?.PassedCap == true, dependsOnCell = false;
			double baked = _cell.Metres;
			// The bake was given up for want of memory: what is made is the region's tile without structures, and no record of it.
			bool skipped = false;
			try {
				var limits = Working;
				using var lease = _exact ? Memory?.Open($"The 3D bake of region {regionId} at {x},{y}") : null;
				// A bake without detail limits has no deadline either: its asset reads keep their own, and the caller's cancellation still stops it.
				using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
				if (!_exact) deadline.CancelAfter(_deadline);
				var ct = deadline.Token;
				AssetMisses.Current = misses;
				try {
					Interlocked.Increment(ref _baked);
					// Per-region timing of the lit phases (ADR 0087 measures its cost on the wet regions).
					var bakeTimer = System.Diagnostics.Stopwatch.StartNew();
					long textureMs = 0, plantLightMs = 0, drapeMs = 0;
					Func<double, double, double> terrainAt = (hx, hy) => terrain.GetBlendedHeight(hx, hy);
					StructureLighting lighting = null;
					Eep.SceneLights scene = null;
					double underWater = double.NegativeInfinity;
					if (drape?.Environment != null) {
						scene = await _renderer.SceneLightsForAsync(terrain, drape.Lights ?? Array.Empty<PrimLight>(), ct).ConfigureAwait(false);
						limited |= scene.PassedCap;
						// A wet region's texels and plant samples under its water take the bent sun (ADR 0087); a dry region's are traced as before.
						if (Eep.Underwater.IsWet(terrainAt, terrain.WaterHeight)) underWater = terrain.WaterHeight;
						lighting = new StructureLighting(drape.Environment, scene, _renderer.CastShadows, _renderer.CastProjectorShadows, underWater);
					}
					// The plants (ADR 0080) first: the 2D tile's set as instanced species models, lit by the region's frames; every kept plant casts on the
					// structures' texels (ADR 0082), the drape and the plants' own light grids.
					var clock = measurement?.Phase != null ? System.Diagnostics.Stopwatch.StartNew() : null;
					void Done(string phase) { if (clock != null) { measurement.Phase(phase, clock.ElapsedMilliseconds); clock.Restart(); } }
					Plants.RegionPlants plants = null;
					Plants.PlantOccluder occluder = null;
					if (plantRows.Count > 0) {
						plants = await Plants.RegionPlants.BuildAsync(_renderer, regionId, terrain, prims, drape.Environment, PlantPixelScale, ct).ConfigureAwait(false);
						limited |= plants.Stats.ReachedShare;
						if (plants.Casters.Count > 0) occluder = new Plants.PlantOccluder(plants.Casters, ct);
						if (plants.Stats.OmittedForBudget > 0)
							LOG.Warn($"{plants.Stats.OmittedForBudget} plant(s) of region {regionId} are left out of its 3D tile as of its 2D tile: the plants reached their share of the tile's budget.");
						Done($"plants ({plants.Content.InstanceCount} instances, {plants.Casters.Count} casters)");
					}
					ShadowTracer tracer = null;
					// What lies on the ground (ADR 0097): painted into the drape by it, and left out of the solid.
					GroundPaint paint = null;
					string passed = null;
					long memoryLimit = lease == null ? long.MaxValue : Memory.Limit;
					// In a method of its own, so that nothing of a bake that is given up stays in memory for the rest of the tile.
					async Task BakeStructuresAsync() {
						for (int level = _cell.Level; ; ++level) {
							double voxel = baked = StructureBake.RegionVoxel * (1 << level);
							var read = ReadAt(voxel);
							var counts = new BakeCounts { MemoryLimit = memoryLimit };
							// The sources are spent by a bake, so a coarser one emits them again (from the warm caches).
							var sources = await StructureBake.EmitAsync(_renderer, terrain, read, voxel, limits, ct, regionId, ownWhole, hood,
								lease == null ? null : (triangles, textures) => ReserveAsync(BakeCounts.EmissionBytes(triangles) + textures), counts.Require).ConfigureAwait(false);
							Done($"emit ({sources.Triangles.Count} triangles)");
							int budgetOmitted = sources.BudgetOmitted, shareOmitted = sources.ShareOmitted;
							counts.Sources = sources.Triangles.Count; counts.OccupancyPoints = sources.OccupancyPoints; counts.AssetTriangles = sources.AssetTriangles;
							counts.TextureBytes = sources.TextureBytes;
							limited |= level > _cell.Level || budgetOmitted > 0 || shareOmitted > 0;
							double margin = limits.ReadMarginFor(voxel);
							paint = null;
							if (MayPaint(terrain, read, neighbours, hood, margin))
								try {
									paint = GroundPaint.Of(sources.Triangles, new DrawnGround(terrainAt, terrain.WaterHeight, neighbours, hood), margin, world, ct, counts.RequireBesideSources, limits.PaintNodes);
								}
								catch (StructureLimitException limit) {
									// Coarser voxels would not make it smaller, so the region is baked as it was before anything was painted.
									limited = true;
									LOG.Warn($"Nothing is painted into the 3D ground of region {regionId}; what lies on it is structure: {limit.Message}, which passes the bake's memory budget.");
								}
							counts.PaintBytes = paint?.Bytes ?? 0;
							if (paint != null) Done($"ground paint ({paint.Painted} columns from {paint.Nodes} nodes)");
							dependsOnCell |= sources.DependsOnCell;
							long estimate = 0;
							if (_exact) {
								// The bake's memory is asked for before its work, from what it was given to do (ADR 0091).
								estimate = BakeCounts.Estimate(sources.Triangles.Count, sources.OccupancyPoints,
									BakeCounts.EstimateGridBytes(sources.Triangles, terrain.TerrainHeightMin, voxel, limits), sources.TextureBytes).PeakBytes();
								if (estimate >= LargeBakeBytes)
									LOG.Info($"3D bake of region {regionId} at {x},{y}: {sources.Triangles.Count} source triangles, {MemoryGate.Text(sources.TextureBytes)} of finer textures; it may need up to about {MemoryGate.Text(estimate)}."
										+ (estimate > memoryLimit ? $" That is more than the {MemoryGate.Text(memoryLimit)} a bake may use here, but the estimate is high: it goes on alone, and stops if its own counts pass that." : ""));
								if (lease != null) await ReserveAsync(estimate).ConfigureAwait(false);
							}
							try {
								var geometry = StructureBake.Geometry(sources.Triangles, terrainAt, terrain.WaterHeight, level, neighbours, limits, ct, measurement, world,
									hood, counts, paint);
								sources = null;
								clock?.Restart();
								// Without structures nothing depends on the cell size (ADR 0093), the plants' light included.
								tracer = new ShadowTracer(geometry?.Grid, terrainAt, geometry == null && _exact ? StructureBake.RegionVoxel : voxel, hood: hood);
								if (geometry != null) {
									// The texture reads the sources again (they were freed before the surface work); indexed, they are the
									// projectors' casters for the structures and the drape too.
									counts.RequireAtlas(0);
									var again = await StructureBake.EmitAsync(_renderer, terrain, read, voxel, limits, ct, regionId, ownWhole, hood).ConfigureAwait(false);
									Done("emit again");
									var index = new SourceIndex(again.Triangles, again.Prims, voxel, ct) { Paint = paint };
									paint?.DrawFrom(source => index[source], index.Count);
									tracer = new ShadowTracer(geometry.Grid, terrainAt, voxel, index, hood);
									Done("source index");
									long textureStart = bakeTimer.ElapsedMilliseconds;
									mesh = StructureBake.Texture(geometry, index, lighting?.Bind(tracer, occluder, packSun: true), limits, ct, measurement, counts);
									textureMs += bakeTimer.ElapsedMilliseconds - textureStart;
								}
								else await PaintAloneAsync(read, voxel).ConfigureAwait(false);
								clock?.Restart();
								limited |= counts.Passes(_limits);
								if (estimate >= LargeBakeBytes)
									LOG.Info($"3D bake of region {regionId} at {x},{y}: {voxel} m voxels, {counts.SurfaceTriangles} surface triangles before decimation and {mesh?.TriangleCount ?? 0} after, "
										+ $"{counts.AtlasTexels} atlas texels; by these counts it needed about {MemoryGate.Text(counts.PeakBytes())}.");
								if (_exact && counts.HeightReach > limits.HeightAboveGround)
									LOG.Warn($"3D structures of region {regionId} are cut {limits.HeightAboveGround} m above and below its lowest ground: farther out a coordinate is too coarse for the bake's lattice.");
								if (passed != null)
									LOG.Warn($"3D structures of region {regionId} baked with {voxel} m voxels: at finer voxels the bake passed its memory budget ({passed}); "
										+ $"its geometric error is {StructureBake.CoarseningError(voxel)} m, and it meets its neighbours at the region edges only where they are baked with the same voxels.");
							}
							catch (StructureLimitException limit) when (!_exact && level < StructureBake.MaxRegionCoarsening) {
								passed = limit.Message;
								continue;
							}
							catch (StructureLimitException limit) {
								LOG.Warn(_exact
									? $"3D structures of region {regionId} omitted: they cannot be baked at the {_cell.Name} m of {DetailCell.Key} ({limit.Message}), and that size is never made coarser."
									: $"3D structures of region {regionId} omitted: even with {voxel} m voxels {limit.Message}.");
								mesh = null;
								tracer = new ShadowTracer(null, terrainAt, voxel, hood: hood);
								limited = true;
								await PaintAloneAsync(read, voxel).ConfigureAwait(false);
							}
							if (budgetOmitted > 0)
								LOG.Warn($"{budgetOmitted} prim(s) of region {regionId} were left out of its 3D structures: the tile's emitted-triangle or occupancy budget would have been passed.");
							if (shareOmitted > 0)
								LOG.Warn($"{shareOmitted} sculpt/mesh prim(s) of region {regionId} were left out of its 3D structures: the 3D asset share of {limits.EmittedTriangles} triangles was spent.");
							break;
						}
					}
					// The paint of a region with no solid at all: the sources again, which only the drape reads.
					async Task PaintAloneAsync(List<Prim> read, double voxel) {
						if (paint == null || drape == null) return;
						var again = await StructureBake.EmitAsync(_renderer, terrain, read, voxel, limits, ct, regionId, ownWhole, hood).ConfigureAwait(false);
						paint.DrawFrom(source => again.Triangles[source], again.Triangles.Count);
					}
					// Never more than the limit: past it the bake's own counts end it, and it waits for its turn alone.
					Task ReserveAsync(long bytes) => lease.ReserveAsync(Math.Min(bytes, memoryLimit), ct, announced: bytes > memoryLimit);
					try { await BakeStructuresAsync().ConfigureAwait(false); }
					catch (BakeMemoryException need) {
						skipped = true;
						lease.Dispose(); // what follows is small, as in a bake with budgets
						// A tile at this position is the region's own unless its last bake was elsewhere (it moved here).
						bool moved = last?.Terrain != null && Tileset.ParseName(last.Terrain) != node || last?.Name != null && Tileset.ParseStructureName(last.Name) != node;
						bool keep = !moved && keepsStructures?.Invoke() == true;
						LOG.Warn($"3D structures of region {regionId} at {x},{y} skipped: {need.Message}. "
							+ (keep ? "Its published 3D tile is kept" : "Its 3D tile shows its terrain and water without them") + ", and its next update or the next start tries again.");
						if (keep) throw;
						mesh = null;
						paint = null;
						tracer = new ShadowTracer(null, terrainAt, StructureBake.RegionVoxel, hood: hood);
					}
					Eep.IDrapeShadows shadows = tracer;
					if (plants != null) {
						// Each delivered plant's light grid (ADR 0082): the sun through the structures, terrain and plants, the local lights and projectors.
						long plantStart = bakeTimer.ElapsedMilliseconds;
						Plants.PlantLighting.Bake(plants, drape.Environment, tracer, occluder, scene, _renderer.CastShadows, _renderer.CastProjectorShadows, ct,
								waterHeight: underWater);
						plantLightMs = bakeTimer.ElapsedMilliseconds - plantStart;
						if (plants.Content.InstanceCount > 0) { plantBytes = plants.Content.Write(); plantBounds = plants.Content.Bounds(); }
						if (occluder != null && tracer != null) shadows = new Plants.PlantShadows(tracer, occluder);
						Done("plant light");
					}
					if (drape != null) {
						// The drape with the structures' traced shadows (ADR 0063) and the plants' (ADR 0080), at the drape's own size; the grid is released after it.
						bitmap = new DirectBitmap(_drapeSize, _drapeSize);
						long drapeStart = bakeTimer.ElapsedMilliseconds;
						await _renderer.RenderDrapeAsync(terrain, drape.Location, bitmap, ct, drape.Environment, drape.Lights, shadows, drape.TerrainMaterials, paint)
							.ConfigureAwait(false);
						// The water's side panes follow what lies across each edge; the neighbourhood is in the reuse key.
						if (bitmap.Water != null) bitmap.Water.Across = DrapeWater.AcrossOf(hood);
						drapeMs = bakeTimer.ElapsedMilliseconds - drapeStart;
						Done("drape");
						LOG.Info($"3D bake of region {regionId} at {x},{y} ({(double.IsFinite(underWater) ? "wet" : "dry")}): structure texels {textureMs} ms, plant light {plantLightMs} ms, "
							+ $"drape {drapeMs} ms, total {bakeTimer.ElapsedMilliseconds} ms.");
					}
				}
				catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
					bitmap?.Dispose();
					throw new TimeoutException($"The 3D bake of region {regionId} passed the render deadline of {_deadline.TotalSeconds:0} s.");
				}
				catch { bitmap?.Dispose(); throw; }
				finally { AssetMisses.Current = null; }
			}
			finally { Slots.Release(); }
			if (cancellationToken.IsCancellationRequested) { bitmap?.Dispose(); cancellationToken.ThrowIfCancellationRequested(); }
			var missed = misses.Misses;
			StructureBounds? bounds = mesh?.Bounds();
			double error = mesh?.Error ?? 0;
			// The other sizes this output holds for (ADR 0093): every one without a prim to bake; 0.25 m and auto when nothing in it is drawn for the cell size.
			bool any = !limited && inputs.Count == 0, shared = any || !limited && !dependsOnCell && _cell.Metres == StructureBake.RegionVoxel;
			string cells = any ? ProcessedRegionStore.AnyCell : shared ? "auto,0.25" : _cell.Name;
			bool isWide = IsWide(baked);
			// Without a structure a record does not show how coarse the bake was (MayBeWide), so one that was not wide says so.
			if (cells == ProcessedRegionStore.AutoCell && mesh == null && !isWide) cells = ProcessedRegionStore.NarrowAuto;
			Action<string, string, string, CancellationToken> record = _store != null && !skipped && missed.Count <= AssetMisses.MaxRecorded
				? (terrainName, name, plantsName, ct) => _store.CommitStructureRecord(regionId, shared ? key : isWide ? WideKeyAt(baked) : cellKey, name, missed, ct,
					drape == null ? null : terrainName, name == null ? null : bounds, name == null ? 0 : error, plantsName, plantsName == null ? null : plantBounds,
					cells: cells)
				: null;
			return new RegionBake(bitmap, terrain, new RegionStructure(mesh, false, null,
				// Record (no plant content named) stays for a caller that publishes no plants; Commit uses RecordWithPlants.
				record == null ? null : (terrainName, name, ct) => record(terrainName, name, null, ct)) {
				RecordWithPlants = record, Plants = plantBytes, PlantsBounds = plantBounds },
				drape?.Environment, skipped ? null : missed);
		}

		/// <summary>
		/// Whether auto's record is of a bake that ended coarser than 0.25 m and so read farther than the inputs of the ordinary key: its geometric error says so and, where nothing was left to have
		/// one, only that there was something to bake (ADR 0093 amended).
		/// </summary>
		private static bool MayBeWide(ProcessedRegionStore.StructureRecord stored, bool hasInputs) =>
			stored.Name == null ? hasInputs && stored.Cells == ProcessedRegionStore.AutoCell : stored.Error >= StructureBake.CoarseningError(2 * StructureBake.RegionVoxel);

		/// <summary>
		/// Poses the prims' animated objects (ADR 0092) before anything asks how far they reach, so the inputs, the key and the bake see one pose. Its reads are bake reads, in
		/// the bake's share of the decoders and together under a render deadline, which the work between them does not use up (ADR 0091). What they miss needs no record: it
		/// changes the pose, and so the key.
		/// </summary>
		/// <param name="ownWhole">The region has a void edge, so its own prims are inputs however far they reach.</param>
		private async Task PoseAsync(Guid regionId, IReadOnlyList<Prim> prims, bool ownWhole, CancellationToken cancellationToken) {
			AssetMisses.Current = new AssetMisses(); // this method's own flow, as in StillMissingAsync
			try { await _renderer.PoseAnimeshAsync(prims, cancellationToken, whole: ownWhole ? regionId : null, readDeadline: _deadline).ConfigureAwait(false); }
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
				throw new TimeoutException($"The reads for the animated objects of region {regionId} passed the render deadline of {_deadline.TotalSeconds:0} s.");
			}
			finally { AssetMisses.Current = null; }
		}

		/// <summary>
		/// Whether every read the recorded bake missed still gives nothing: an asset still absent, over a limit or invalid leaves
		/// the bake's output as it was; one that now gives something (or cannot be read now) needs a bake. The reads run as bake reads, in the
		/// bake's share of the decoders, under one render deadline for all of them; a deadline means "cannot confirm", so the region is baked.
		/// </summary>
		private async Task<bool> StillMissingAsync(IReadOnlyList<AssetMiss> misses, CancellationToken cancellationToken) {
			if (misses.Count == 0) return true;
			using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			deadline.CancelAfter(_deadline);
			// A throwaway set marks these reads as the bake's (this async method's own flow; the caller's is unchanged on return).
			AssetMisses.Current = new AssetMisses();
			try {
				foreach (var miss in misses)
					if (!await _renderer.ReadsNothingAsync(miss, deadline.Token).ConfigureAwait(false)) return false;
				return true;
			}
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
			finally { AssetMisses.Current = null; }
		}
	}
}
