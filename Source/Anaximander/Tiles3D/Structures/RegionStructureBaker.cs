using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DataReader;

namespace Anaximander.Tiles3D.Structures {
	/// <summary>
	/// What a region's 3D tile carries for structures (ADR 0060): a fresh bake (<see cref="Mesh"/>, null when nothing survived or a stop line
	/// omitted it), or a reused published content (<see cref="Reused"/>, its name or null for "none"). <see cref="Record"/>, when set, writes the
	/// reuse record once the tile is staged, with the structure name it was staged with.
	/// </summary>
	internal sealed record RegionStructure(StructureMesh Mesh, bool Reused, string ReusedName, Action<string, CancellationToken> Record);

	/// <summary>
	/// Bakes or reuses a region's structures (ADR 0060). At most <see cref="MaxConcurrentBakes"/> bakes run at once in the process (region and
	/// parent bakes alike), each under the render deadline. A bake that passes a stop line is baked again with voxels twice as large, until it
	/// fits; a deadline or any other failure throws, which the 3D stage treats as the 0058 isolation case; the caller's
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

		/// <param name="limits">The bake's stop lines; null for <see cref="StructureLimits.Production"/> (tests force a small budget).</param>
		internal RegionStructureBaker(OBBRenderer renderer, ProcessedRegionStore store, TimeSpan deadline, StructureLimits limits = null) {
			_renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
			_store = store;
			_deadline = deadline;
			_limits = limits ?? StructureLimits.Production;
		}

		/// <summary>Tests only: the number of region bakes run (not reused) by this baker.</summary>
		internal int Baked => Volatile.Read(ref _baked);
		private int _baked;

		/// <param name="x">The region's grid position (its node), part of the key and checked against a reused name.</param>
		/// <param name="published">Whether a structure name is a verified published content file in the 3D folder.</param>
		internal async Task<RegionStructure> BakeAsync(Region region, int x, int y, Terrain terrain, Func<string, bool> published, CancellationToken cancellationToken) {
			cancellationToken.ThrowIfCancellationRequested();
			var prims = await region.GetPrimsAsync(cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException($"Prim read failed for {region.Id}.");
			return await BakeAsync(region.Id, x, y, terrain, prims, published, cancellationToken).ConfigureAwait(false);
		}

		internal async Task<RegionStructure> BakeAsync(Guid regionId, int x, int y, Terrain terrain, IReadOnlyList<Prim> prims, Func<string, bool> published,
				CancellationToken cancellationToken) {
			// Only the prims that can reach the region and its margin are inputs: the key and the bake both use this list.
			var inputs = StructureBake.Inputs(prims, StructureBake.MaxPrimHeight(terrain));
			string key = StructureInputKey.Compute(x, y, (hx, hy) => terrain.GetBlendedHeight(hx, hy), terrain.WaterHeight, inputs, cancellationToken);
			if (_store?.LoadStructureRecord(regionId, cancellationToken) is { } stored && stored.Key == key
				&& (stored.Name == null || Tileset.ParseStructureName(stored.Name) == new NodeKey(1, x, y) && published(stored.Name))
				&& await StillMissingAsync(stored.Misses, cancellationToken).ConfigureAwait(false))
				return new RegionStructure(null, true, stored.Name, null);

			await Slots.WaitAsync(cancellationToken).ConfigureAwait(false);
			var misses = new AssetMisses();
			StructureMesh mesh = null;
			try {
				using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
				deadline.CancelAfter(_deadline);
				var ct = deadline.Token;
				AssetMisses.Current = misses;
				try {
					Interlocked.Increment(ref _baked);
					string passed = null;
					for (int level = 0; ; ++level) {
						// The sources are spent by a bake, so a coarser one emits them again (from the warm caches).
						var sources = await StructureBake.EmitAsync(_renderer, terrain, inputs, StructureBake.RegionVoxel * (1 << level), _limits, ct).ConfigureAwait(false);
						int budgetOmitted = sources.BudgetOmitted, shareOmitted = sources.ShareOmitted;
						try {
							mesh = StructureBake.BakeRegion(sources.Triangles, (hx, hy) => terrain.GetBlendedHeight(hx, hy), terrain.WaterHeight, level, _limits, ct);
							if (passed != null)
								LOG.Warn($"3D structures of region {regionId} baked with {StructureBake.RegionVoxel * (1 << level)} m voxels: at finer voxels the bake passed its memory budget ({passed}); "
									+ $"its geometric error is {StructureBake.CoarseningError(StructureBake.RegionVoxel * (1 << level))} m, and it does not meet its neighbours at the region edges.");
						}
						catch (StructureLimitException limit) when (level < StructureBake.MaxRegionCoarsening) {
							passed = limit.Message;
							continue;
						}
						catch (StructureLimitException limit) {
							LOG.Warn($"3D structures of region {regionId} omitted: even with {StructureBake.RegionVoxel * (1 << level)} m voxels {limit.Message}.");
							mesh = null;
						}
						if (budgetOmitted > 0)
							LOG.Warn($"{budgetOmitted} prim(s) of region {regionId} were left out of its 3D structures: the tile's emitted-triangle or occupancy budget would have been passed.");
						if (shareOmitted > 0)
							LOG.Warn($"{shareOmitted} sculpt/mesh prim(s) of region {regionId} were left out of its 3D structures: the 3D asset share of {_limits.EmittedTriangles} triangles was spent.");
						break;
					}
				}
				catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
					throw new TimeoutException($"The 3D structure bake of region {regionId} passed the render deadline of {_deadline.TotalSeconds:0} s.");
				}
				finally { AssetMisses.Current = null; }
			}
			finally { Slots.Release(); }
			cancellationToken.ThrowIfCancellationRequested();
			var missed = misses.Misses;
			Action<string, CancellationToken> record = _store != null && missed.Count <= AssetMisses.MaxRecorded
				? (name, ct) => _store.CommitStructureRecord(regionId, key, name, missed, ct)
				: null;
			return new RegionStructure(mesh, false, null, record);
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
