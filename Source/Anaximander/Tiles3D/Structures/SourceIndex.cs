using System;
using System.Collections.Generic;
using System.Threading;
using Anaximander.Eep;

namespace Anaximander.Tiles3D.Structures {
	/// <summary>
	/// A region bake's source triangles emitted again for its texture (ADR 0063), with their hierarchy, normals, prims and mips: the colour
	/// transfer reads them, and they are the projectors' shadow casters (<see cref="ProjectorBlocks"/>). Built once per bake, kept through the
	/// texture and the drape, and released with the bake. Immutable apart from mips filled on first use (the same value whichever thread does
	/// it), so any number of threads may ask it.
	/// </summary>
	internal sealed class SourceIndex {
		/// <summary>
		/// Memory per source (bytes) for the stop lines, beside the source itself (<see cref="StructureLimits.BytesPerSourceTriangle"/>): its
		/// hierarchy (<see cref="TriangleBvh.BytesPerTriangle"/>), its normal (24) and two mip references with their states (the colour
		/// transfer's and the casters', 18), 48 in all with rounding.
		/// </summary>
		internal const int BytesPerSource = TriangleBvh.BytesPerTriangle + 48;

		private readonly List<SourceTriangle> _sources;
		private readonly Vec3[] _normals;
		private readonly int[] _primStarts;
		private readonly Guid[] _prims;
		private readonly double _castSpacing;
		private readonly TextureMip[] _castMips;
		private readonly int[] _castMipState;

		/// <param name="sources">The sources (kept, not copied).</param>
		/// <param name="prims">Each prim's first source and its id, in source order (a prim's sources are consecutive).</param>
		/// <param name="voxel">The bake's voxel: the spacing a caster's texture is read at.</param>
		internal SourceIndex(List<SourceTriangle> sources, IReadOnlyList<(int Start, Guid Prim)> prims, double voxel, CancellationToken cancellationToken) {
			_sources = sources ?? throw new ArgumentNullException(nameof(sources));
			var vertices = new double[sources.Count * 9];
			for (int i = 0; i < sources.Count; ++i) {
				if ((i & 0x3FFF) == 0) cancellationToken.ThrowIfCancellationRequested();
				var t = sources[i];
				int o = 9 * i;
				vertices[o] = t.Ax; vertices[o + 1] = t.Ay; vertices[o + 2] = t.Az; vertices[o + 3] = t.Bx; vertices[o + 4] = t.By; vertices[o + 5] = t.Bz;
				vertices[o + 6] = t.Cx; vertices[o + 7] = t.Cy; vertices[o + 8] = t.Cz;
			}
			Bvh = new TriangleBvh(vertices, cancellationToken);
			_normals = new Vec3[sources.Count];
			for (int i = 0; i < sources.Count; ++i) _normals[i] = sources[i].Normal(out double nx, out double ny, out double nz, out _) ? new Vec3(nx, ny, nz) : default;
			int count = prims?.Count ?? 0;
			_primStarts = new int[count];
			_prims = new Guid[count];
			for (int i = 0; i < count; ++i) (_primStarts[i], _prims[i]) = prims[i];
			_castSpacing = voxel;
			_castMips = new TextureMip[sources.Count];
			_castMipState = new int[sources.Count];
		}

		internal int Count => _sources.Count;
		/// <summary>What of the sources is painted into the ground picture (ADR 0097): it lies in the ground and casts nothing. Null: nothing is.</summary>
		internal GroundPaint Paint { get; init; }
		internal TriangleBvh Bvh { get; }
		internal SourceTriangle this[int index] => _sources[index];
		/// <summary>The source's unit normal (counter-clockwise front), or zero for a degenerate one.</summary>
		internal Vec3 Normal(int index) => _normals[index];

		/// <summary>The prim a source came from, or <see cref="Guid.Empty"/> when unknown.</summary>
		internal Guid PrimOf(int index) {
			int at = Array.BinarySearch(_primStarts, index);
			if (at < 0) at = ~at - 1;
			return at >= 0 ? _prims[at] : Guid.Empty;
		}

		private TextureMip CastMip(int index) {
			if (Volatile.Read(ref _castMipState[index]) != 0) return _castMips[index];
			// Texture coordinates without a usable gradient read the coarsest level, as the 2D map's selection does for a zero footprint.
			var mip = SurfaceLattice.Level(_sources[index], _castSpacing) ?? _sources[index].Sampler?.SelectLevel(0, 0, 0, 0);
			_castMips[index] = mip;
			Volatile.Write(ref _castMipState[index], 1);
			return mip;
		}

		[ThreadStatic] private static List<(double T, int Index, double W0, double W1, double W2)> t_hits;

		/// <summary>
		/// Whether a source triangle casts on the segment from <paramref name="origin"/> along unit <paramref name="direction"/> for
		/// <paramref name="length"/> metres toward <paramref name="projector"/>'s origin, by ADR 0047's rules for its shadow map: the triangle faces
		/// the projector (back faces are culled), the hit lies past the shadow near plane (<see cref="Projector.Near"/> +
		/// <see cref="ProjectorShadowMap.NearOffset"/> along the axis) and not past its far plane (<see cref="Projector.Near"/> +
		/// <see cref="Projector.Size"/>), the triangle is not the projector's own prim's, and the texel hit is opaque (combined alpha 255, read
		/// at the bake's voxel). Unlike the 2D map there is no depth raster, so no receiver-plane bias and no 2 x 2 filtering: a hit is exact.
		/// </summary>
		internal bool ProjectorBlocks(Projector projector, Vec3 origin, Vec3 direction, double length) {
			var hits = t_hits ??= new List<(double, int, double, double, double)>();
			hits.Clear();
			Bvh.Hits(origin, direction, 0, length, hits);
			double near = projector.Near + ProjectorShadowMap.NearOffset, far = projector.Near + projector.Size;
			foreach (var (t, index, w0, w1, w2) in hits) {
				if (!(t > 0)) continue;
				var source = _sources[index];
				var normal = _normals[index];
				if (!(normal.Dot(projector.Origin - new Vec3(source.Ax, source.Ay, source.Az)) > 0)) continue;
				double w = (origin + direction * t - projector.Origin).Dot(projector.Forward);
				if (!(w > near) || w > far) continue;
				if (projector.Owner != Guid.Empty && PrimOf(index) == projector.Owner) continue;
				if (Paint != null && Paint.Covers(origin + direction * t, normal)) continue;
				if (source.Sampler != null) {
					double u = w0 * source.Ua.U + w1 * source.Ub.U + w2 * source.Uc.U, v = w0 * source.Ua.V + w1 * source.Ub.V + w2 * source.Uc.V;
					var mip = CastMip(index);
					if (source.Sampler.Sample(mip, u, v).Alpha != 255) continue;
				}
				return true;
			}
			return false;
		}
	}
}
