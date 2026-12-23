// OBBRenderer.Animesh.cs
//
// Animated objects (ADR 0092): which prims of a read are drawn on a skeleton, and in which pose. Everything after this (tiles, the 3D bake and its key, sprites) takes a
// prim's pose from the prim and draws it by the one per-prim path.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.Geometry;
using DataReader;
using LibreMetaverse;

namespace Anaximander {
	public partial class OBBRenderer {
		// One warning a cause for the renderer's life, so neither a region drawn again nor a creature placed fifty times repeats it. At most one small entry a linkset, mesh or
		// region database problem named.
		private readonly ConcurrentDictionary<(Guid, string), bool> _animeshWarned = new();
		/// <summary>Test seam: receives the warnings about animated objects that would be logged.</summary>
		internal Action<string> AnimeshWarning { get; set; }
		/// <summary>Test seam: the skeleton animated objects are posed on; production reads the application's own (<see cref="AvatarSkeleton.Standard"/>).</summary>
		internal Func<AvatarSkeleton> Skeleton { get; set; } = () => AvatarSkeleton.Standard;

		private void WarnAnimesh(Guid about, string message) {
			if (!_animeshWarned.TryAdd((about, message), true)) return;
			if (AnimeshWarning != null) AnimeshWarning(message); else LOG.Warn(message);
		}

		/// <summary>
		/// The most vertices one read of a region's prims places for its animated objects with standard detail, 256 of the largest meshes: some seconds of work, where the
		/// render deadline is two minutes. Any one linkset fits (255 prims of 131,072 vertices), and so do the 100 objects Halcyon lets run in a region at the 300,000
		/// vertices it refuses to mark past.
		/// </summary>
		internal const long DefaultPosedVertices = 1L << 25;
		/// <summary>Test seam: <see cref="DefaultPosedVertices"/>, which unlimited detail (ADR 0091) does not have.</summary>
		internal long PosedVertices { get; set; } = DefaultPosedVertices;

		/// <summary>One prim whose pose is known and whose vertices are not placed yet.</summary>
		private readonly record struct Unmeasured(Prim Prim, Guid Mesh, AnimeshPose Pose, int Vertices);

		/// <summary>
		/// Poses the rigged meshes of every linkset whose root is marked an animated object, once (<see cref="Prim.Pose"/> stays with the prim), and returns the prims. The
		/// viewer poses a linkset on one skeleton when some mesh of it is rigged (<c>LLViewerObject::updateControlAvatar</c>); its other prims, and every prim of a linkset that
		/// is not marked, keep their stored places. The frame is the start of the loop of the linkset's one animation, else the rest pose. A rigged mesh that cannot be posed
		/// is omitted with a warning. Transport failures and cancellation propagate, as for every asset (ADR 0024).
		/// <para>
		/// First every pose, from the rigs alone, with bounds for its extents; what these show to lie outside the region and its margin goes no further. Then the vertices of the
		/// rest, for their extents, a mesh at a time, up to <see cref="PosedVertices"/>; a linkset that does not fit is left out whole, with one warning. The region's own
		/// linksets come first, by the place of their roots, and then in the order of their ids, so a neighbour's cannot take what they need.
		/// </para>
		/// </summary>
		/// <param name="chargeRead">Called with every asset before it is read; it may throw to refuse the read.</param>
		/// <param name="smallest">The size rule's metres (ADR 0044): a posed mesh is drawn when its longest side passes it.</param>
		/// <param name="everywhere">Pose what lies outside the region too (a sprite has none).</param>
		/// <param name="whole">The region whose own prims are drawn however far they reach (<see cref="Tiles3D.Structures.StructureBake.Inputs"/>); null for none.</param>
		/// <param name="readDeadline">What the asset reads may take together, the work between them not counted; past it a read throws <see cref="OperationCanceledException"/>.
		/// Null leaves them to their own.</param>
		internal async Task<IEnumerable<Prim>> PoseAnimeshAsync(IEnumerable<Prim> prims, CancellationToken cancellationToken, Action<Guid> chargeRead = null, float smallest = 1f,
				bool everywhere = false, Guid? whole = null, TimeSpan? readDeadline = null) {
			if (_textures == null) return prims;
			var all = prims as IReadOnlyCollection<Prim> ?? prims.ToArray();
			bool Whole(Prim prim) => everywhere || whole.HasValue && prim.RegionId == whole;
			var linksets = all.Where(prim => prim != null && prim.RootExtraParams != null && prim.InAnimatedLinkset).GroupBy(prim => (prim.RegionId, prim.LinksetId))
				.Where(linkset => linkset.Any(prim => prim.Pose == null || prim.Pose == AnimeshPose.Elsewhere && Whole(prim)))
				.Select(linkset => (linkset.Key.RegionId, Id: linkset.Key.LinksetId, Prims: linkset.ToArray()))
				.OrderBy(linkset => linkset.Prims[0].GroupPosition is { X: >= 0 and < 256, Y: >= 0 and < 256 } ? 0 : 1).ThenBy(linkset => linkset.Id).ToArray();
			if (linksets.Length == 0) return all;

			using var reads = new ReadClock(readDeadline, cancellationToken);
			var waiting = new List<Unmeasured>();
			long left = Unlimited ? long.MaxValue : PosedVertices;
			int omitted = 0;
			Guid first = default;
			foreach (var (region, id, members) in linksets) {
				cancellationToken.ThrowIfCancellationRequested();
				var drawn = await PoseLinksetAsync(region, id, members, reads, cancellationToken, chargeRead, smallest, Whole).ConfigureAwait(false);
				long vertices = drawn.Sum(part => (long)part.Vertices);
				if (vertices > left) {
					if (omitted == 0) first = id;
					omitted += drawn.Count;
					foreach (var part in drawn) part.Prim.Pose = AnimeshPose.NotDrawn;
					continue;
				}
				left -= vertices;
				waiting.AddRange(drawn);
			}
			if (omitted > 0)
				WarnAnimesh(first, $"{omitted} rigged mesh(es) of animated objects, those of {first} the first, are left out of a region's map: the animated objects that reach it have more than {PosedVertices} vertices together.");

			// A mesh at a time, those in memory first, so that each is read again at most once however many linksets share it.
			foreach (var mesh in waiting.GroupBy(part => part.Mesh).OrderBy(mesh => _textures.HoldsRiggedMesh(mesh.Key) ? 0 : 1)) {
				var rigged = (await reads.Read(token => _textures.GetRiggedMeshAsync(mesh.Key, token)).ConfigureAwait(false))?.Mesh;
				foreach (var part in mesh) part.Prim.Pose = rigged == null ? AnimeshPose.NotDrawn : part.Pose.Measured(rigged, smallest, cancellationToken);
			}
			return all;
		}

		/// <summary>A deadline for reads that stands still between them, so that no work done with what they gave is counted (ADR 0091).</summary>
		private sealed class ReadClock(TimeSpan? deadline, CancellationToken cancellationToken) : IDisposable {
			private readonly CancellationTokenSource _source = deadline == null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			private TimeSpan _left = deadline ?? TimeSpan.Zero;

			internal async Task<T> Read<T>(Func<CancellationToken, Task<T>> read) {
				if (_source == null) return await read(cancellationToken).ConfigureAwait(false);
				long started = Stopwatch.GetTimestamp();
				_source.CancelAfter(_left);
				try { return await read(_source.Token).ConfigureAwait(false); }
				finally {
					_source.CancelAfter(Timeout.InfiniteTimeSpan);
					_left -= Stopwatch.GetElapsedTime(started);
					if (_left < TimeSpan.Zero) _left = TimeSpan.Zero;
				}
			}
			public void Dispose() => _source?.Dispose();
		}

		/// <summary>Whether the pose may reach the region's square grown by the 3D bake's margin, the farthest any picture of the region looks for a prim that is not its own.</summary>
		private bool Near(AnimeshPose pose) {
			// The margin the bake itself reads with (StructureLimits.ReadMarginFor): a large cell size reads farther than 8 m (ADR 0093).
			var limits = Unlimited ? Tiles3D.Structures.StructureLimits.Unlimited : Tiles3D.Structures.StructureLimits.Production;
			float margin = (float)limits.ReadMarginFor(Detail.Metres);
			return pose.Max.X > -margin && pose.Min.X < 256 + margin && pose.Max.Y > -margin && pose.Min.Y < 256 + margin;
		}

		/// <summary>Poses one linkset from its rigs and gives the prims whose vertices are still to be placed; every other rigged prim has its <see cref="Prim.Pose"/>.</summary>
		private async Task<List<Unmeasured>> PoseLinksetAsync(Guid? region, Guid id, Prim[] prims, ReadClock reads, CancellationToken cancellationToken, Action<Guid> chargeRead,
				float smallest, Func<Prim, bool> whole) {
			var drawn = new List<Unmeasured>();
			static SculptReference? MeshOf(byte[] extraParams) =>
				ExtraParams.TryRead(extraParams, out var shape) && shape is { Type: AssetGeometryCache.MeshType } mesh ? mesh : null;
			string Where() => id == Guid.Empty ? "a live sprite's animated object" : $"the animated object {id} in region {region}";
			// The prims with a mesh the ordinary path would draw, by the tests it makes before it reads one.
			var meshes = new List<(Prim Prim, SculptReference Mesh)>();
			foreach (var prim in prims)
				if (prim.Shape?.PCode == 9 && MeshOf(prim.ExtraParams) is { } mesh && UsablePlace(prim)) meshes.Add((prim, mesh));
			if (meshes.Count == 0) return drawn;

			// The root's mesh counts for the skeleton even when the root itself is not among the prims read.
			var rootMesh = MeshOf(prims[0].RootExtraParams)?.Asset;
			var rigs = new Dictionary<Guid, RiggedMeshResult>();
			foreach (var asset in meshes.Select(m => m.Mesh.Asset).Prepend(rootMesh ?? Guid.Empty)) {
				if (asset == Guid.Empty || rigs.ContainsKey(asset)) continue;
				chargeRead?.Invoke(asset);
				var result = await reads.Read(token => _textures.GetRigAsync(asset, token)).ConfigureAwait(false);
				rigs.Add(asset, result);
				if (result?.Detail != null)
					WarnAnimesh(asset, result.Status == RigStatus.Damaged ? $"Rigged mesh {asset} cannot be posed ({result.Detail}); omitting it."
						: $"Mesh {asset} of {Where()} is drawn without a skeleton, as the viewer draws it: {result.Detail}.");
			}
			foreach (var (prim, mesh) in meshes) if (rigs[mesh.Asset] is { Status: RigStatus.Damaged }) prim.Pose = AnimeshPose.NotDrawn;
			var rigged = rigs.Where(pair => pair.Value?.Rig != null).ToDictionary(pair => pair.Key, pair => pair.Value.Rig);
			var posed = meshes.Where(m => rigged.ContainsKey(m.Mesh.Asset)).ToArray();
			if (posed.Length == 0) return drawn;

			AvatarSkeleton skeleton;
			try { skeleton = Skeleton(); }
			catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Xml.XmlException) {
				WarnAnimesh(Guid.Empty, $"The avatar skeleton ({AvatarSkeleton.RelativePath}) is missing from this installation or cannot be read; omitting every animated object's rigged meshes.");
				foreach (var (prim, _) in posed) prim.Pose = AnimeshPose.NotDrawn;
				return drawn;
			}
			var frame = await AnimationFrameOfAsync(prims[0].Animation, id, Where, skeleton, reads).ConfigureAwait(false);
			var (place, facing) = (posed[0].Prim.GroupPosition.Value, Normalize((posed[0].Prim.RootRotation ?? posed[0].Prim.Rotation).Value));
			var poses = AnimeshPose.PoseLinkset(skeleton, rigged, rootMesh is { } root ? rigged.GetValueOrDefault(root) : null, frame, place, facing,
				posed.Select(m => new AnimeshPose.Part(m.Mesh, rigged[m.Mesh.Asset])).ToArray(), smallest, cancellationToken, posed[0].Prim.StoredGroupPosition);
			for (int i = 0; i < poses.Length; ++i) {
				var (prim, mesh) = posed[i];
				if (poses[i].Omitted) prim.Pose = poses[i];
				else if (!whole(prim) && !Near(poses[i])) prim.Pose = AnimeshPose.Elsewhere;
				else drawn.Add(new Unmeasured(prim, mesh.Asset, poses[i], rigged[mesh.Asset].Vertices));
			}
			return drawn;
		}

		/// <summary>The frame of the linkset's one animation, or null for the rest pose (ADR 0092, the rules table).</summary>
		private async Task<AnimationFrame> AnimationFrameOfAsync(LinksetAnimation animation, Guid id, Func<string> where, AvatarSkeleton skeleton, ReadClock reads) {
			switch (animation?.Status) {
				case LinksetAnimationStatus.Unreadable:
					WarnAnimesh(Guid.Empty, $"The inventories of animated objects cannot be read ({animation.Failure}); drawing them in their rest poses.");
					return null;
				case LinksetAnimationStatus.One:
					var frame = animation.Asset == Guid.Empty ? null : await reads.Read(token => _textures.GetAnimationFrameAsync(animation.Asset, skeleton, token)).ConfigureAwait(false);
					if (frame is { Failure: null }) return frame;
					WarnAnimesh(id, $"The animation {animation.Asset} of {where()} {(frame == null ? "is missing" : $"cannot be used: {frame.Failure}")}; drawing its rest pose.");
					return null;
				default:
					return null;
			}
		}

		/// <summary>Whether the prim, drawn in its stored place, would have one: the test of <see cref="TryPlace"/>, with the size rule set aside.</summary>
		private static bool UsablePlace(Prim prim) => prim.Rotation is { } own && IsUsable(own) && (prim.RootRotation is not { } root || IsUsable(root))
			&& prim.GroupPosition is { } group && IsFinite(group) && IsFinite(prim.Scale) && prim.Scale.X > 0 && prim.Scale.Y > 0 && prim.Scale.Z > 0;
	}
}
