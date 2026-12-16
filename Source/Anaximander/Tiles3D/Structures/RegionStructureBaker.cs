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
		private readonly int _drapeSize;

		/// <param name="limits">The bake's stop lines; null for <see cref="StructureLimits.Production"/> (tests force a small budget).</param>
		/// <param name="drapeSize">The drape's pixels on a side: <see cref="DrapeDensity.RegionLeafPixels"/> (0.25 m a texel, whatever PixelScale is, ADR 0067);
		/// tests use a smaller one. It is part of the reuse key, so a drape of another size is never reused.</param>
		internal RegionStructureBaker(OBBRenderer renderer, ProcessedRegionStore store, TimeSpan deadline, StructureLimits limits = null,
				int drapeSize = DrapeDensity.RegionLeafPixels) {
			_renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
			_store = store;
			_deadline = deadline;
			_limits = limits ?? StructureLimits.Production;
			if (drapeSize < 2) throw new ArgumentOutOfRangeException(nameof(drapeSize));
			_drapeSize = drapeSize;
		}

		/// <summary>The installation's look salt (ADR 0069): with environments on, a region's 3D tiles carry look values (the water panes' colour
		/// ramp), so a new salt is part of the reuse key and every region is baked again. Only its one-way fingerprint enters the key. Null in tests.</summary>
		internal Eep.LookSalt LookSalt { get; init; }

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
		internal async Task<RegionBake> BakeRegionAsync(Region region, int x, int y, int neighbours, Func<string, bool> publishedStructure,
				Func<string, bool> publishedTerrain, CancellationToken cancellationToken) {
			cancellationToken.ThrowIfCancellationRequested();
			Terrain terrain;
			IReadOnlyList<Prim> prims;
			Eep.EnvironmentField environment;
			IReadOnlyList<PrimLight> lights;
			IReadOnlyList<AdjacentTerrain> adjacent;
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
				}
				catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
					throw new TimeoutException($"The reads for the 3D bake of region {region.Id} passed the render deadline of {_deadline.TotalSeconds:0} s.");
				}
			}
			return await BakeRegionAsync(region.Id, x, y, terrain, prims, neighbours, region.Location.Value, environment, lights, publishedStructure, publishedTerrain,
				cancellationToken, hood: Neighbourhood.Of(region.Id, terrain, adjacent)).ConfigureAwait(false);
		}

		/// <summary>As the production overload, from rows already read (tests and the measurement harness).</summary>
		/// <param name="environment">The region's resolved environment field; null when environments are disabled.</param>
		/// <param name="hood">The region's and its adjacent regions' terrains; null for the region's own terrain only.</param>
		internal Task<RegionBake> BakeRegionAsync(Guid regionId, int x, int y, Terrain terrain, IReadOnlyList<Prim> prims, int neighbours,
				LibreMetaverse.Vector2 location, Eep.EnvironmentField environment, IReadOnlyList<PrimLight> lights, Func<string, bool> publishedStructure,
				Func<string, bool> publishedTerrain, CancellationToken cancellationToken, BakeMeasurement measurement = null, Neighbourhood hood = null) =>
			BakeCoreAsync(regionId, x, y, terrain, prims, neighbours, new DrapeInputs(location, environment, lights), publishedTerrain, publishedStructure, measurement,
				cancellationToken, hood);

		/// <summary>The drape's inputs beyond the terrain: the grid location, the environment field (null: disabled) and the lights.</summary>
		private sealed record DrapeInputs(LibreMetaverse.Vector2 Location, Eep.EnvironmentField Environment, IReadOnlyList<PrimLight> Lights);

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
				Eep.EnvironmentField environment, IReadOnlyList<PrimLight> lights, int terrainPassVersion = ViewerTerrain.TerrainComposition.Version) {
			var drape = new DrapeInputs(location, environment, lights);
			return KeyOf(regionId, x, y, terrain, InputsOf(regionId, terrain, prims, StructureBake.AllNeighbours, null), StructureBake.AllNeighbours, null,
				w => WriteDrapeKey(w, terrain, drape, terrainPassVersion), CancellationToken.None);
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
				Neighbourhood hood = null) {
			// Only the prims that can reach the region and its margin are inputs: the key and the bake both use this list.
			var inputs = InputsOf(regionId, terrain, prims, neighbours, hood);
			bool ownWhole = neighbours != StructureBake.AllNeighbours;
			var world = (East: x * 256d, North: y * 256d);
			var node = new NodeKey(1, x, y);
			string key = KeyOf(regionId, x, y, terrain, inputs, neighbours, hood, drape == null ? null : w => WriteDrapeKey(w, terrain, drape), cancellationToken);
			if (_store?.LoadStructureRecord(regionId, cancellationToken) is { } stored && stored.Key == key
				&& (stored.Name == null || stored.Bounds != null && Tileset.ParseStructureName(stored.Name) == node && published(stored.Name))
				&& (drape == null || stored.Terrain != null && Tileset.ParseName(stored.Terrain) == node && publishedTerrain(stored.Terrain))
				&& await StillMissingAsync(stored.Misses, cancellationToken).ConfigureAwait(false))
				return new RegionBake(null, terrain, new RegionStructure(null, true, stored.Name, null) {
					ReusedTerrain = drape == null ? null : stored.Terrain, ReusedBounds = stored.Bounds, ReusedError = stored.Error,
				}, drape?.Environment);

			await Slots.WaitAsync(cancellationToken).ConfigureAwait(false);
			var misses = new AssetMisses();
			StructureMesh mesh = null;
			DirectBitmap bitmap = null;
			try {
				using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
				deadline.CancelAfter(_deadline);
				var ct = deadline.Token;
				AssetMisses.Current = misses;
				try {
					Interlocked.Increment(ref _baked);
					Func<double, double, double> terrainAt = (hx, hy) => terrain.GetBlendedHeight(hx, hy);
					StructureLighting lighting = null;
					if (drape?.Environment != null) {
						var scene = await _renderer.SceneLightsForAsync(terrain, drape.Lights ?? Array.Empty<PrimLight>(), ct).ConfigureAwait(false);
						lighting = new StructureLighting(drape.Environment, scene, _renderer.CastShadows, _renderer.CastProjectorShadows);
					}
					ShadowTracer tracer = null;
					string passed = null;
					var clock = measurement?.Phase != null ? System.Diagnostics.Stopwatch.StartNew() : null;
					void Done(string phase) { if (clock != null) { measurement.Phase(phase, clock.ElapsedMilliseconds); clock.Restart(); } }
					for (int level = 0; ; ++level) {
						double voxel = StructureBake.RegionVoxel * (1 << level);
						// The sources are spent by a bake, so a coarser one emits them again (from the warm caches).
						var sources = await StructureBake.EmitAsync(_renderer, terrain, inputs, voxel, _limits, ct, regionId, ownWhole, hood).ConfigureAwait(false);
						Done($"emit ({sources.Triangles.Count} triangles)");
						int budgetOmitted = sources.BudgetOmitted, shareOmitted = sources.ShareOmitted;
						try {
							var geometry = StructureBake.Geometry(sources.Triangles, terrainAt, terrain.WaterHeight, level, neighbours, _limits, ct, measurement, world,
								hood);
							sources = null;
							clock?.Restart();
							tracer = new ShadowTracer(geometry?.Grid, terrainAt, voxel, hood: hood);
							if (geometry != null) {
								// The texture reads the sources again (they were freed before the surface work, as above); indexed, they are the
								// projectors' casters for the structures and the drape too.
								var again = await StructureBake.EmitAsync(_renderer, terrain, inputs, voxel, _limits, ct, regionId, ownWhole, hood).ConfigureAwait(false);
								Done("emit again");
								var index = new SourceIndex(again.Triangles, again.Prims, voxel, ct);
								tracer = new ShadowTracer(geometry.Grid, terrainAt, voxel, index, hood);
								Done("source index");
								mesh = StructureBake.Texture(geometry, index, lighting?.Bind(tracer), _limits, ct, measurement);
							}
							clock?.Restart();
							if (passed != null)
								LOG.Warn($"3D structures of region {regionId} baked with {voxel} m voxels: at finer voxels the bake passed its memory budget ({passed}); "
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
						}
						if (budgetOmitted > 0)
							LOG.Warn($"{budgetOmitted} prim(s) of region {regionId} were left out of its 3D structures: the tile's emitted-triangle or occupancy budget would have been passed.");
						if (shareOmitted > 0)
							LOG.Warn($"{shareOmitted} sculpt/mesh prim(s) of region {regionId} were left out of its 3D structures: the 3D asset share of {_limits.EmittedTriangles} triangles was spent.");
						break;
					}
					if (drape != null) {
						// The drape with the structures' traced shadows (ADR 0063), at the drape's own size; the grid is released after it.
						bitmap = new DirectBitmap(_drapeSize, _drapeSize);
						await _renderer.RenderDrapeAsync(terrain, drape.Location, bitmap, ct, drape.Environment, drape.Lights, tracer).ConfigureAwait(false);
						// The water's side panes follow what lies across each edge; the neighbourhood is in the reuse key.
						if (bitmap.Water != null) bitmap.Water.Across = DrapeWater.AcrossOf(hood);
						Done("drape");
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
			Action<string, string, CancellationToken> record = _store != null && missed.Count <= AssetMisses.MaxRecorded
				? (terrainName, name, ct) => _store.CommitStructureRecord(regionId, key, name, missed, ct, drape == null ? null : terrainName,
					name == null ? null : bounds, name == null ? 0 : error)
				: null;
			return new RegionBake(bitmap, terrain, new RegionStructure(mesh, false, null, record), drape?.Environment);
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
