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
	internal sealed record RegionBake(DirectBitmap Drape, Terrain Terrain, RegionStructure Structure, Eep.EnvironmentField Environment = null);

	/// <summary>
	/// Bakes or reuses a region's structures (ADR 0060) and, in production, its drape with them (ADR 0063: the drape takes the structures'
	/// traced shadows, so the two are one bake with one reuse key). At most <see cref="MaxConcurrentBakes"/> bakes run at once in the process
	/// (region and parent bakes alike), each under the render deadline. A bake that passes a stop line is baked again with voxels twice as large,
	/// until it fits; a deadline or any other failure throws, which the 3D stage treats as the 0058 isolation case; the caller's
	/// cancellation propagates.
	/// <para>
	/// With unlimited detail (ADR 0091, the renderer's <see cref="OBBRenderer.Detail"/>) a bake has no stop lines and no deadline once its reads are done:
	/// it asks <see cref="Memory"/> for the memory it is expected to need and waits for it. Its reuse key is the standard one when the bake would have
	/// passed no standard limit, as its output is then the same in both modes, and one of its own when it would have; the record says which
	/// (<see cref="ProcessedRegionStore.StructureRecord.LimitFree"/>), so switching the mode bakes only the regions a limit touches.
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
		private readonly bool _unlimited;
		private readonly int _drapeSize;

		/// <param name="limits">The bake's standard stop lines; null for <see cref="StructureLimits.Production"/> (tests force a small budget). With unlimited
		/// detail they stop nothing and only tell which regions they would have touched.</param>
		/// <param name="drapeSize">The drape's pixels on a side: <see cref="DrapeDensity.RegionLeafPixels"/> (0.25 m a texel, whatever PixelScale is, ADR 0067);
		/// tests use a smaller one. It is part of the reuse key, so a drape of another size is never reused.</param>
		internal RegionStructureBaker(OBBRenderer renderer, ProcessedRegionStore store, TimeSpan deadline, StructureLimits limits = null,
				int drapeSize = DrapeDensity.RegionLeafPixels) {
			_renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
			_store = store;
			_deadline = deadline;
			_limits = limits ?? StructureLimits.Production;
			_unlimited = renderer.Unlimited;
			if (drapeSize < 2) throw new ArgumentOutOfRangeException(nameof(drapeSize));
			_drapeSize = drapeSize;
		}

		/// <summary>The installation's look salt (ADR 0069): with environments on, a region's 3D tiles carry look values (the water panes' colour
		/// ramp), so a new salt is part of the reuse key and every region is baked again. Only its one-way fingerprint enters the key. Null in tests.</summary>
		internal Eep.LookSalt LookSalt { get; init; }

		/// <summary>The pixels across a region of the 2D tile whose plant set the 3D plant content takes (<c>MapTileInfo.PixelScale</c>, ADR 0080): the 2D
		/// pass counts its plants' footprints and budgets at that size, so a region with plants takes it into its reuse key.</summary>
		internal int PlantPixelScale { get; init; } = Constants.PixelScale;

		/// <summary>Where an unlimited bake asks for its memory (ADR 0091); null asks nowhere (tests, standard detail).</summary>
		internal MemoryGate Memory { get; init; }
		/// <summary>The peak estimate from which an unlimited bake is logged: what a standard bake may use at most.</summary>
		internal const long LargeBakeBytes = StructureBake.MemoryBudgetBytes;

		/// <summary>
		/// The reuse key of a bake that passed a standard limit with unlimited detail (ADR 0091), from the standard key of the same inputs: neither mode
		/// takes the other's output for its own.
		/// </summary>
		internal static string UnlimitedKey(string key) =>
			Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("anaximander-unlimited-detail 1\n" + key)));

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
		internal async Task<RegionBake> BakeRegionAsync(Region region, int x, int y, int neighbours, Func<string, bool> publishedStructure,
				Func<string, bool> publishedTerrain, CancellationToken cancellationToken, Func<string, bool> publishedPlants = null) {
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
				cancellationToken, hood: Neighbourhood.Of(region.Id, terrain, adjacent), publishedPlants: publishedPlants, terrainMaterials: terrainMaterials).ConfigureAwait(false);
		}

		/// <summary>As the production overload, from rows already read (tests and the measurement harness).</summary>
		/// <param name="environment">The region's resolved environment field; null when environments are disabled.</param>
		/// <param name="hood">The region's and its adjacent regions' terrains; null for the region's own terrain only.</param>
		/// <param name="terrainMaterials">The region's PBR terrain set (ADR 0086); null for the legacy textures.</param>
		internal Task<RegionBake> BakeRegionAsync(Guid regionId, int x, int y, Terrain terrain, IReadOnlyList<Prim> prims, int neighbours,
				LibreMetaverse.Vector2 location, Eep.EnvironmentField environment, IReadOnlyList<PrimLight> lights, Func<string, bool> publishedStructure,
				Func<string, bool> publishedTerrain, CancellationToken cancellationToken, BakeMeasurement measurement = null, Neighbourhood hood = null,
				Func<string, bool> publishedPlants = null, ViewerTerrain.TerrainMaterialSet terrainMaterials = null) =>
			BakeCoreAsync(regionId, x, y, terrain, prims, neighbours, new DrapeInputs(location, environment, lights, terrainMaterials), publishedTerrain,
				publishedStructure, measurement, cancellationToken, hood, publishedPlants);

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
			w.Int(DrapeDensity.EncodingId); w.Int(DrapeDensity.JpegQuality);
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
			foreach (var light in drape.Lights ?? Array.Empty<PrimLight>()) {
				w.Guid(light.Id);
				w.Float(light.GroupPosition.X); w.Float(light.GroupPosition.Y); w.Float(light.GroupPosition.Z);
				w.Float(light.Position.X); w.Float(light.Position.Y); w.Float(light.Position.Z);
				void Rotation(LibreMetaverse.Quaternion? q) { w.Int(q.HasValue ? 1 : 0); var r = q ?? default; w.Float(r.X); w.Float(r.Y); w.Float(r.Z); w.Float(r.W); }
				Rotation(light.RootRotation); Rotation(light.Rotation);
				w.Int(light.Scale.HasValue ? 1 : 0); var s = light.Scale ?? default; w.Float(s.X); w.Float(s.Y); w.Float(s.Z);
				w.Bytes(light.ExtraParams);
			}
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
			// The standard shares with unlimited detail too: a region whose plants stay under them has the same key in both modes (ADR 0091).
			w.Int(_unlimited ? OBBRenderer.DefaultPlantTriangleShare : _renderer.PlantTriangleShare); w.Int(_unlimited ? OBBRenderer.DefaultPlantPixelShare : _renderer.PlantPixelShare);
			w.Int(_unlimited ? OBBRenderer.DefaultGrassTriangleShare : _renderer.GrassTriangleShare); w.Int(_unlimited ? OBBRenderer.DefaultGrassPixelShare : _renderer.GrassPixelShare);
			w.Int(_renderer.PlantTemplateTriangleCap);
			w.Int(plants.Count);
			foreach (var prim in plants) StructureInputKey.WritePrim(w, prim, prim.RegionId != null && prim.RegionId != regionId);
		}

		/// <summary>A bake's input prims (<see cref="StructureBake.Inputs"/>): with a void edge, every one of the region's own prims (ADR 0063).</summary>
		private static List<Prim> InputsOf(Guid regionId, Terrain terrain, IEnumerable<Prim> prims, int neighbours, Neighbourhood hood) =>
			StructureBake.Inputs(prims, StructureBake.MaxPrimHeight(terrain), neighbours == StructureBake.AllNeighbours ? null : regionId, hood);

		/// <summary>
		/// The reuse key (ADR 0060, 0063): the code versions, the position, the terrain, every input prim row and whether it is the region's own,
		/// the neighbour mask, the adjacent regions' terrains and, for a production bake, the drape's inputs.
		/// </summary>
		private static string KeyOf(Guid regionId, int x, int y, Terrain terrain, IEnumerable<Prim> inputs, int neighbours, Neighbourhood hood,
				Action<StructureInputKey.Writer> drape, CancellationToken cancellationToken) =>
			StructureInputKey.Compute(StructureInputKey.CodeVersion, x, y, (hx, hy) => terrain.GetBlendedHeight(hx, hy), terrain.WaterHeight, inputs,
				cancellationToken, prim => prim.RegionId != regionId, w => {
					w.Int(neighbours);
					w.Int(hood == null ? 0 : 1);
					hood?.WriteKey(w);
					w.Int(drape == null ? 0 : 1);
					drape?.Invoke(w);
				});

		private async Task<RegionBake> BakeCoreAsync(Guid regionId, int x, int y, Terrain terrain, IReadOnlyList<Prim> prims, int neighbours, DrapeInputs drape,
				Func<string, bool> publishedTerrain, Func<string, bool> published, BakeMeasurement measurement, CancellationToken cancellationToken,
				Neighbourhood hood = null, Func<string, bool> publishedPlants = null) {
			await PoseAsync(regionId, prims, neighbours != StructureBake.AllNeighbours, cancellationToken).ConfigureAwait(false);
			// Only the prims that can reach the region and its margin are inputs: the key and the bake both use this list.
			var inputs = InputsOf(regionId, terrain, prims, neighbours, hood);
			bool ownWhole = neighbours != StructureBake.AllNeighbours;
			var world = (East: x * 256d, North: y * 256d);
			var node = new NodeKey(1, x, y);
			// The plants (ADR 0080) belong to the production bake: its drape takes their shadows and its environment lights them.
			var plantRows = drape == null ? new List<Prim>() : Plants.RegionPlants.Inputs(prims, StructureBake.MaxPrimHeight(terrain));
			string key = KeyOf(regionId, x, y, terrain, inputs, neighbours, hood,
				drape == null ? null : w => { WriteDrapeKey(w, terrain, drape); WritePlantKey(w, regionId, plantRows); }, cancellationToken);
			string unlimitedKey = _unlimited ? UnlimitedKey(key) : null;
			if (_store?.LoadStructureRecord(regionId, cancellationToken) is { } stored && (stored.Key == key ? !_unlimited || stored.LimitFree : stored.Key == unlimitedKey)
				&& (stored.Name == null || stored.Bounds != null && Tileset.ParseStructureName(stored.Name) == node && published(stored.Name))
				&& (drape == null || stored.Terrain != null && Tileset.ParseName(stored.Terrain) == node && publishedTerrain(stored.Terrain))
				&& (stored.Plants == null || stored.PlantsBounds != null && Tileset.ParsePlantsName(stored.Plants) == node && publishedPlants?.Invoke(stored.Plants) == true)
				&& await StillMissingAsync(stored.Misses, cancellationToken).ConfigureAwait(false))
				return new RegionBake(null, terrain, new RegionStructure(null, true, stored.Name, null) {
					ReusedTerrain = drape == null ? null : stored.Terrain, ReusedBounds = stored.Bounds, ReusedError = stored.Error,
					ReusedPlants = drape == null ? null : stored.Plants, ReusedPlantsBounds = drape == null ? null : stored.PlantsBounds,
				}, drape?.Environment);

			await Slots.WaitAsync(cancellationToken).ConfigureAwait(false);
			var misses = new AssetMisses();
			StructureMesh mesh = null;
			DirectBitmap bitmap = null;
			byte[] plantBytes = null;
			StructureBounds? plantBounds = null;
			// Whether a standard limit touches this region (ADR 0091): what a standard bake left out or coarsened, or an unlimited one kept past a line.
			bool limited = drape?.Environment?.PassedCap == true;
			try {
				var limits = _unlimited ? StructureLimits.Unlimited : _limits;
				using var lease = _unlimited ? Memory?.Open($"The 3D bake of region {regionId} at {x},{y}") : null;
				// A bake without detail limits has no deadline either: its asset reads keep their own, and the caller's cancellation still stops it.
				using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
				if (!_unlimited) deadline.CancelAfter(_deadline);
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
					string passed = null;
					for (int level = 0; ; ++level) {
						double voxel = StructureBake.RegionVoxel * (1 << level);
						// The sources are spent by a bake, so a coarser one emits them again (from the warm caches).
						var sources = await StructureBake.EmitAsync(_renderer, terrain, inputs, voxel, limits, ct, regionId, ownWhole, hood,
							lease == null ? null : triangles => lease.ReserveAsync(BakeCounts.EmissionBytes(triangles), ct)).ConfigureAwait(false);
						Done($"emit ({sources.Triangles.Count} triangles)");
						int budgetOmitted = sources.BudgetOmitted, shareOmitted = sources.ShareOmitted;
						var counts = new BakeCounts { Sources = sources.Triangles.Count, OccupancyPoints = sources.OccupancyPoints, AssetTriangles = sources.AssetTriangles };
						limited |= level > 0 || sources.AnySculpt || budgetOmitted > 0 || shareOmitted > 0;
						long estimate = 0;
						if (_unlimited) {
							// The bake's memory is asked for before its work, from what it was given to do (ADR 0091).
							estimate = BakeCounts.Estimate(sources.Triangles.Count, sources.OccupancyPoints,
								BakeCounts.EstimateGridBytes(sources.Triangles, terrain.TerrainHeightMin, voxel, limits)).PeakBytes();
							if (estimate >= LargeBakeBytes)
								LOG.Info($"3D bake of region {regionId} at {x},{y}: {sources.Triangles.Count} source triangles; it may need up to about {MemoryGate.Text(estimate)}.");
							if (lease != null) await lease.ReserveAsync(estimate, ct).ConfigureAwait(false);
						}
						try {
							var geometry = StructureBake.Geometry(sources.Triangles, terrainAt, terrain.WaterHeight, level, neighbours, limits, ct, measurement, world,
								hood, counts);
							sources = null;
							clock?.Restart();
							tracer = new ShadowTracer(geometry?.Grid, terrainAt, voxel, hood: hood);
							if (geometry != null) {
								// The texture reads the sources again (they were freed before the surface work, as above); indexed, they are the
								// projectors' casters for the structures and the drape too.
								var again = await StructureBake.EmitAsync(_renderer, terrain, inputs, voxel, limits, ct, regionId, ownWhole, hood).ConfigureAwait(false);
								Done("emit again");
								var index = new SourceIndex(again.Triangles, again.Prims, voxel, ct);
								tracer = new ShadowTracer(geometry.Grid, terrainAt, voxel, index, hood);
								Done("source index");
								long textureStart = bakeTimer.ElapsedMilliseconds;
								mesh = StructureBake.Texture(geometry, index, lighting?.Bind(tracer, occluder, packSun: true), limits, ct, measurement, counts);
								textureMs += bakeTimer.ElapsedMilliseconds - textureStart;
							}
							clock?.Restart();
							limited |= counts.Passes(_limits);
							if (estimate >= LargeBakeBytes)
								LOG.Info($"3D bake of region {regionId} at {x},{y}: {voxel} m voxels, {counts.SurfaceTriangles} surface triangles before decimation and {mesh?.TriangleCount ?? 0} after, "
									+ $"{counts.AtlasTexels} atlas texels; by these counts it needed about {MemoryGate.Text(counts.PeakBytes())}.");
							if (_unlimited && counts.HeightReach > limits.HeightAboveGround)
								LOG.Warn($"3D structures of region {regionId} are cut {limits.HeightAboveGround} m above and below its lowest ground: farther out a coordinate is too coarse for the bake's lattice.");
							if (passed != null)
								LOG.Warn($"3D structures of region {regionId} baked with {voxel} m voxels: at finer voxels the bake passed {(_unlimited ? "what its arrays can hold" : "its memory budget")} ({passed}); "
									+ $"its geometric error is {StructureBake.CoarseningError(voxel)} m, and it does not meet its neighbours at the region edges.");
						}
						catch (StructureLimitException limit) when (level < StructureBake.MaxRegionCoarsening) {
							passed = limit.Message;
							continue;
						}
						catch (StructureLimitException limit) {
							LOG.Warn($"3D structures of region {regionId} omitted: even with {voxel} m voxels {limit.Message}.");
							mesh = null;
							tracer = new ShadowTracer(null, terrainAt, voxel, hood: hood);
							limited = true;
						}
						if (budgetOmitted > 0)
							LOG.Warn($"{budgetOmitted} prim(s) of region {regionId} were left out of its 3D structures: the tile's emitted-triangle or occupancy budget would have been passed.");
						if (shareOmitted > 0)
							LOG.Warn($"{shareOmitted} sculpt/mesh prim(s) of region {regionId} were left out of its 3D structures: the 3D asset share of {limits.EmittedTriangles} triangles was spent.");
						break;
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
						await _renderer.RenderDrapeAsync(terrain, drape.Location, bitmap, ct, drape.Environment, drape.Lights, shadows, drape.TerrainMaterials)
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
			Action<string, string, string, CancellationToken> record = _store != null && missed.Count <= AssetMisses.MaxRecorded
				? (terrainName, name, plantsName, ct) => _store.CommitStructureRecord(regionId, _unlimited && limited ? unlimitedKey : key, name, missed, ct,
					drape == null ? null : terrainName, name == null ? null : bounds, name == null ? 0 : error, plantsName, plantsName == null ? null : plantBounds,
					limitFree: !limited)
				: null;
			return new RegionBake(bitmap, terrain, new RegionStructure(mesh, false, null,
				// Record (no plant content named) stays for a caller that publishes no plants; Commit uses RecordWithPlants.
				record == null ? null : (terrainName, name, ct) => record(terrainName, name, null, ct)) {
				RecordWithPlants = record, Plants = plantBytes, PlantsBounds = plantBounds },
				drape?.Environment);
		}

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
