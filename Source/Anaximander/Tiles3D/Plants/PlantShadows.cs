using System;
using System.Collections.Generic;
using System.Threading;
using Anaximander.Eep;
using Anaximander.Tiles3D.Structures;

namespace Anaximander.Tiles3D.Plants {
	/// <summary>
	/// The region's placed plants as shadow casters (ADR 0080, 0082): every kept plant's level 0 model as placed, its leaves and blades through their
	/// textures' alpha masks (cut at 2D's 128, as drawn), in a triangle hierarchy. The drape (<see cref="PlantShadows"/>), the structures' texels
	/// (<see cref="StructureLighting"/>) and the plants' own light grids (<see cref="PlantLighting"/>) ask it whether a ray toward the sun or a
	/// projector meets an opaque texel. Pure after construction; any number of threads may ask it.
	/// </summary>
	internal sealed class PlantOccluder {
		private readonly TriangleBvh _bvh;
		private readonly float[] _uvs;
		private readonly PlantLook[] _looks;
		private readonly double _top;
		[ThreadStatic] private static List<(double T, int Index, double W0, double W1, double W2)> _hits;

		/// <summary>Triangles traced: the casters' count (tests).</summary>
		internal int Triangles => _bvh.Count;
		/// <summary>The highest point of any caster (metres up).</summary>
		internal double Top => _top;

		internal PlantOccluder(IReadOnlyList<(Anaximander.Plants.PlantModel Model, PlantLook Look, PlantInstance Instance)> casters, CancellationToken cancellationToken) {
			var vertices = new List<double>();
			var uvs = new List<float>();
			var looks = new List<PlantLook>();
			double top = double.NegativeInfinity;
			foreach (var (model, look, instance) in casters) {
				cancellationToken.ThrowIfCancellationRequested();
				var placed = new LibreMetaverse.Vector3[model.VertexCount];
				for (int v = 0; v < placed.Length; ++v) {
					placed[v] = PlantContent.Place(new LibreMetaverse.Vector3(model.Positions[3 * v], model.Positions[3 * v + 1], model.Positions[3 * v + 2]), instance);
					top = Math.Max(top, placed[v].Z);
				}
				foreach (var list in new[] { model.Bark, model.Leaves })
					for (int i = 0; i < list.Length; i += 3)
						for (int k = 0; k < 3; ++k) {
							var p = placed[list[i + k]];
							vertices.Add(p.X); vertices.Add(p.Y); vertices.Add(p.Z);
							uvs.Add(model.Uvs[2 * list[i + k]]); uvs.Add(model.Uvs[2 * list[i + k] + 1]);
							if (k == 0) looks.Add(look);
						}
			}
			_bvh = new TriangleBvh(vertices.ToArray(), cancellationToken);
			_uvs = uvs.ToArray();
			_looks = looks.ToArray();
			_top = top;
		}

		/// <summary>Whether the ray from <paramref name="origin"/> along unit <paramref name="direction"/> meets an opaque plant texel between
		/// <paramref name="near"/> and <paramref name="far"/> metres.</summary>
		internal bool Blocks(Vec3 origin, Vec3 direction, double near, double far) {
			if (_bvh.Count == 0 || !(far > near)) return false;
			var hits = _hits ??= new List<(double, int, double, double, double)>();
			hits.Clear();
			_bvh.Hits(origin, direction, near, far, hits);
			foreach (var (_, index, w0, w1, w2) in hits) {
				int o = 6 * index;
				double u = w0 * _uvs[o] + w1 * _uvs[o + 2] + w2 * _uvs[o + 4], v = w0 * _uvs[o + 1] + w1 * _uvs[o + 3] + w2 * _uvs[o + 5];
				if (_looks[index].Opaque(u, v)) return true;
			}
			return false;
		}

		/// <summary>Whether the sun ray from <paramref name="origin"/> along unit <paramref name="toLight"/> meets a plant, from <paramref name="near"/> metres on
		/// (above the plants' top it cannot).</summary>
		internal bool SunBlocks(Vec3 origin, Vec3 toLight, double near = 0) {
			if (_bvh.Count == 0 || !(toLight.Z > 0) || !(origin.Z < _top)) return false;
			return Blocks(origin, toLight, near, (_top - origin.Z) / toLight.Z + 1);
		}

		/// <summary>
		/// <see cref="SunBlocks"/> for a receiver under the water's top at <paramref name="waterHeight"/> (ADR 0087): the ray goes along the refracted
		/// direction (or <paramref name="underDirection"/>, a ray of a <see cref="SunSpread"/>) up to the plane of the top, then on along
		/// <paramref name="toLight"/>. An origin at or above the water takes the straight ray.
		/// </summary>
		internal bool SunBlocksBent(Vec3 origin, Vec3 toLight, double waterHeight, double near = 0, Vec3? underDirection = null) {
			if (!(origin.Z < waterHeight) || Underwater.Refract(toLight) is not { } water) return SunBlocks(origin, toLight, near);
			if (_bvh.Count == 0 || !(origin.Z < _top)) return false;
			var under = underDirection ?? water.Direction;
			double legLength = (waterHeight - origin.Z) / under.Z;
			if (Blocks(origin, under, near, legLength)) return true;
			var top = origin + under * legLength;
			return SunBlocks(top, toLight);
		}

		/// <summary>Whether the segment from <paramref name="point"/> to a projector's origin meets a plant, from <paramref name="near"/> metres on.</summary>
		internal bool ProjectorBlocks(Projector projector, Vec3 point, double near = 0) {
			var toward = projector.Origin - point;
			double distance = toward.Length;
			if (!(distance > near) || !double.IsFinite(distance)) return false;
			return Blocks(point, toward * (1 / distance), near, distance);
		}
	}

	/// <summary>
	/// The plants' shadows in a region's drape (ADR 0080; projectors ADR 0082): the drape's sun share at a texel also traces toward the light through
	/// the region's plants (<see cref="PlantOccluder"/>), and each projector's light the segment to it, so a grove shadows its ground and water the
	/// way the structures do (ADR 0063), under the same grade. Wraps the structure bake's own drape shadows.
	/// </summary>
	internal sealed class PlantShadows : IDrapeShadows {
		/// <summary>How far above its receiver a texel's ray starts, metres: clear of the terrain triangles under a blade's foot.</summary>
		internal const double Lift = 0.02;

		private readonly IDrapeShadows _inner;
		private readonly PlantOccluder _plants;

		/// <summary>Triangles traced: the casters' count (tests).</summary>
		internal int Triangles => _plants.Triangles;

		/// <param name="inner">The structures' drape shadows (the bake's tracer).</param>
		/// <param name="plants">The plants that cast, in the region's frame (each tree the 2D tile keeps, wherever it stands, and the tile's grass blades).</param>
		internal PlantShadows(IDrapeShadows inner, PlantOccluder plants) {
			_inner = inner ?? throw new ArgumentNullException(nameof(inner));
			_plants = plants ?? throw new ArgumentNullException(nameof(plants));
		}

		public ISunShadow Sun(Vec3 toLight, int width, int height, double waterHeight = double.NegativeInfinity, Func<int, int, SunSpread> spreadAt = null) =>
			new PlantSun(this, _inner.Sun(toLight, width, height, waterHeight, spreadAt), toLight, width, height, waterHeight);

		public IProjectorShadow Projector(Projector projector) => new PlantProjector(_plants, _inner.Projector(projector), projector);

		/// <summary>Whether the ray from <paramref name="point"/> toward the light meets an opaque texel of a plant; under <paramref name="waterHeight"/>
		/// the ray is bent at the water's top (ADR 0087).</summary>
		internal bool Blocked(Vec3 point, Vec3 toLight, double waterHeight = double.NegativeInfinity, Vec3? under = null) =>
			_plants.SunBlocksBent(point + new Vec3(0, 0, Lift), toLight, waterHeight, 0, under);

		private sealed class PlantSun(PlantShadows plants, ISunShadow inner, Vec3 toLight, int width, int height, double waterHeight) : ISunShadow {
			public bool TracesFromBed => inner.TracesFromBed;

			public double Occlusion(int x, int y, double receiver) {
				// Each ray of a submerged bed's spread is blocked by the structures or by a plant (ADR 0087).
				if (inner is IBentSunShadow bent)
					return bent.Occlusion(x, y, receiver, (point, under) => plants.Blocked(point, toLight, waterHeight, under));
				double structures = inner.Occlusion(x, y, receiver);
				if (structures >= 1 || !double.IsFinite(receiver)) return structures;
				var (east, north) = ShadowTracer.DrapeSample(x, height - 1 - y, width, height);
				return plants.Blocked(new Vec3(east, north, receiver), toLight, waterHeight) ? 1 : structures;
			}
		}

		private sealed class PlantProjector(PlantOccluder plants, IProjectorShadow inner, Projector projector) : IProjectorShadow {
			public double Visibility(Vec3 point, Vec3 normal) {
				double structures = inner.Visibility(point, normal);
				if (!(structures > 0)) return structures;
				return plants.ProjectorBlocks(projector, point + normal * Lift) ? 0 : structures;
			}
		}
	}
}
