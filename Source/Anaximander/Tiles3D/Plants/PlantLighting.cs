using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.Eep;
using Anaximander.Plants;
using Anaximander.Tiles3D.Structures;
using LibreMetaverse;

namespace Anaximander.Tiles3D.Plants {
	/// <summary>
	/// The plants' per-instance light (ADR 0082): what a placed plant's place does to its light, baked so the page lights it with no live lights.
	/// A tree carries a light grid of <see cref="GridSide"/>³ samples over its species model's box (level 0, in the model's own frame, so it turns and
	/// scales with the instance and serves the cheaper level too); a grass blade carries one sample at its middle. Each sample holds, as four bytes:
	/// <list type="bullet">
	/// <item>R, G, B: the local light (the region's point lights, ADR 0034, without shadows as ADR 0063 has them; and ADR 0047's projectors with their
	/// shadows traced through the structures, the terrain and the plants), as the share of the look's reference colour it adds to the species' mean
	/// colour on a side face (<see cref="PlantLookLight.LocalShare"/>), encoded <c>round(255 sqrt(share / LocalRange))</c>;</item>
	/// <item>A: the sun's (or moon's) visibility, <c>round(255 v)</c>: the share of <see cref="Jitter"/> rays toward the light body, from points spread a
	/// quarter of a cell about the sample, that meet neither the structure solid nor the terrain (<see cref="ShadowTracer.SunBlocked"/>, ADR 0063) nor a
	/// plant's opaque texel (<see cref="PlantOccluder"/>, so crowns shade trunks and each other). It scales only the sun's share of the vertex light.
	/// A ray from under the region's water is bent at the water's top (<see cref="ShadowTracer.SunBlockedBent"/>, ADR 0087); the grid's meaning is
	/// unchanged.</item>
	/// </list>
	/// A plant whose middle lies under the region's water (ADR 0087) also carries a tint, <see cref="PlantInstance.Water"/>: the
	/// ratio, per channel, of its look's mean colour on a side face lit at its middle's depth (the refracted sun and both legs through the water,
	/// <see cref="PlantLookLight.WaterTint"/>) to the same colour above the water, at the instance's mean visibility, displayed as the vertex light is.
	/// The page multiplies the sun-and-sky light <c>mix(ambient, full, A)</c> by it; the local light is not dimmed.
	/// A leaf is lit from both sides, so a point light's facing is the mean of <c>|n . l|</c> over directions, a half, and a projector's the mean of its
	/// light on a face toward it and one away from it (its ambiance), whatever the leaf's turn: the grid is yaw-invariant in the model's frame as the
	/// vertex light is. Projector patterns finer than a grid cell are averaged by the samples; their colour wash stays.
	/// </summary>
	internal static class PlantLighting {
		/// <summary>Samples along each side of a tree's light grid (ADR 0082; the measurement on a 24-tree grove against a 16³ grid, read
		/// trilinearly as the page reads it): a lamp's fall-off is within 0.3% of the largest share on average at 4 (0.7% at 2, 0.1% at 8); the sun's
		/// visibility is off by 0.15 on average at 4 (0.25 at 2, 0.09 at 8), most of it leaf-scale holes no grid this coarse holds, while the crown-scale
		/// shading (a building's shadow edge, the crown's own far side) is kept. 8 costs eight times the bytes (2 KiB a tree) for that.</summary>
		internal const int GridSide = 4;
		/// <summary>The local light's share at a byte of 255 (16 times the reference colour); the byte holds its square root.</summary>
		internal const double LocalRange = 16;
		/// <summary>Sun rays per sample.</summary>
		internal const int Jitter = 8;
		/// <summary>How far along its ray a sample's test of the plants starts (metres): clear of the leaf a sample lies on.</summary>
		internal const double PlantNear = 0.02;

		/// <summary>The bytes of a tree's grid.</summary>
		internal static int GridBytes => 4 * GridSide * GridSide * GridSide;

		/// <summary>
		/// A model's box in the glTF frame of its content (x east, y up, z south), level 0's for every level: the grid's extent. Min then max.
		/// </summary>
		internal static (Vector3 Min, Vector3 Max) GltfBox(PlantKind kind, int species) {
			var (min, max) = PlantModels.Bounds(PlantModels.Get(kind, species, 0));
			return (new Vector3(min.X, min.Z, -max.Y), new Vector3(max.X, max.Z, -min.Y));
		}

		/// <summary>The model point (east, north, up) of a glTF-frame point.</summary>
		private static Vector3 FromGltf(double x, double y, double z) => new((float)x, (float)-z, (float)y);

		/// <summary>The light a region bake gives each delivered plant (<see cref="RegionPlants.Delivered"/>), written into its instance.</summary>
		/// <param name="field">The region's environment field; the plants are unlit (and carry no light) without one.</param>
		/// <param name="tracer">The bake's tracer (drape-type receivers: no leading skip).</param>
		/// <param name="lights">The region's scene lights with their projectors' images bound (no shadows bound).</param>
		/// <param name="waterHeight">The region's water height when its samples under it are shadowed along the bent sun ray (ADR 0087; only a wet
		/// region passes it); negative infinity: every ray is straight.</param>
		internal static void Bake(RegionPlants plants, EnvironmentField field, ShadowTracer tracer, PlantOccluder occluder, SceneLights lights,
				bool castShadows, bool castProjectorShadows, CancellationToken cancellationToken, int side = GridSide,
				double waterHeight = double.NegativeInfinity) {
			if (field == null || plants.Delivered.Count == 0) return;
			var sampler = new Sampler(field, tracer, occluder, lights, castShadows, castProjectorShadows, waterHeight);
			var results = new byte[plants.Delivered.Count][];
			var options = new ParallelOptions { CancellationToken = cancellationToken };
			Parallel.For(0, plants.Delivered.Count, options, i => {
				var (group, index, frame) = plants.Delivered[i];
				results[i] = Light(sampler, group.Kind, group.Species, group.Look, group.Instances[index], frame, side, cancellationToken);
			});
			for (int i = 0; i < results.Length; ++i) {
				var (group, index, _) = plants.Delivered[i];
				var instance = group.Instances[index];
				group.Instances[index] = instance with { Light = results[i], Water = WaterTint(group.Kind, group.Species, group.Look, instance, results[i], waterHeight) };
			}
		}

		/// <summary>
		/// A plant's water tint (ADR 0087): null unless its model box's middle lies under <paramref name="waterHeight"/> (only a wet
		/// region passes one) and its look is lit; else <see cref="PlantLookLight.WaterTint"/> at the middle's depth and the mean of the light's visibilities.
		/// </summary>
		internal static byte[] WaterTint(PlantKind kind, int species, PlantLook look, PlantInstance instance, byte[] light, double waterHeight) {
			if (!double.IsFinite(waterHeight) || look?.Light == null || light == null || light.Length < 4) return null;
			var (min, max) = PlantModels.Bounds(PlantModels.Get(kind, species, 0));
			double depth = waterHeight - PlantContent.Place((min + max) * 0.5f, instance).Z;
			if (!(depth > 0)) return null;
			long sum = 0;
			for (int i = 3; i < light.Length; i += 4) sum += light[i];
			return look.Light.WaterTint(sum / (255.0 * (light.Length / 4)), depth);
		}

		/// <summary>One instance's light bytes: a tree's grid (glTF axes, x fastest, then y up, then z south) or a blade's one sample.</summary>
		internal static byte[] Light(Sampler sampler, PlantKind kind, int species, PlantLook look, PlantInstance instance, int frame, int side, CancellationToken cancellationToken) {
			var (min, max) = GltfBox(kind, species);
			var size = max - min;
			if (kind == PlantKind.Grass) {
				var centre = FromGltf((min.X + max.X) / 2, (min.Y + max.Y) / 2, (min.Z + max.Z) / 2);
				return sampler.Sample(look, instance, frame, centre, FromGltf(size.X, size.Y, size.Z) * 0.25f, NearLights(sampler, instance, kind, species));
			}
			var near = NearLights(sampler, instance, kind, species);
			var grid = new byte[4 * side * side * side];
			var cell = new Vector3(size.X / side, size.Y / side, size.Z / side);
			var jitter = FromGltf(cell.X * 0.25, cell.Y * 0.25, cell.Z * 0.25);
			for (int z = 0; z < side; ++z) {
				cancellationToken.ThrowIfCancellationRequested();
				for (int y = 0; y < side; ++y)
					for (int x = 0; x < side; ++x) {
						var point = FromGltf(min.X + (x + 0.5) * cell.X, min.Y + (y + 0.5) * cell.Y, min.Z + (z + 0.5) * cell.Z);
						var sample = sampler.Sample(look, instance, frame, point, jitter, near);
						Array.Copy(sample, 0, grid, 4 * ((z * side + y) * side + x), 4);
					}
			}
			return grid;
		}

		/// <summary>The lights whose reach meets the instance's placed box (indices into the scene's lights).</summary>
		private static int[] NearLights(Sampler sampler, PlantInstance instance, PlantKind kind, int species) {
			var lights = sampler.Lights.Lights;
			if (lights.Count == 0) return Array.Empty<int>();
			var (min, max) = PlantModels.Bounds(PlantModels.Get(kind, species, 0));
			double x0 = double.MaxValue, y0 = double.MaxValue, z0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue, z1 = double.MinValue;
			for (int c = 0; c < 8; ++c) {
				var p = PlantContent.Place(new Vector3((c & 1) == 0 ? min.X : max.X, (c & 2) == 0 ? min.Y : max.Y, (c & 4) == 0 ? min.Z : max.Z), instance);
				x0 = Math.Min(x0, p.X); y0 = Math.Min(y0, p.Y); z0 = Math.Min(z0, p.Z); x1 = Math.Max(x1, p.X); y1 = Math.Max(y1, p.Y); z1 = Math.Max(z1, p.Z);
			}
			var near = new List<int>();
			for (int i = 0; i < lights.Count; ++i) {
				var l = lights[i];
				double dx = Math.Max(0, Math.Max(x0 - l.X, l.X - x1)), dy = Math.Max(0, Math.Max(y0 - l.Y, l.Y - y1)), dz = Math.Max(0, Math.Max(z0 - l.Z, l.Z - z1));
				if (dx * dx + dy * dy + dz * dz < l.Size * l.Size) near.Add(i);
			}
			return near.ToArray();
		}

		/// <summary>The bytes of a light value: the local share's encoding and the visibility.</summary>
		internal static byte[] Encode(Vec3 local, double visibility) {
			static byte Local(double share) => (byte)Math.Clamp((int)Math.Round(255 * Math.Sqrt(Math.Clamp(share, 0, LocalRange) / LocalRange)), 0, 255);
			return [Local(local.X), Local(local.Y), Local(local.Z), (byte)Math.Clamp((int)Math.Round(255 * visibility), 0, 255)];
		}

		/// <summary>The local share a byte holds (the page's decoding).</summary>
		internal static double DecodeLocal(byte value) => LocalRange * (value / 255.0) * (value / 255.0);

		/// <summary>What a sample is measured with: the field's frames, the tracer, the plants and the lights (projectors with traced shadows).</summary>
		internal sealed class Sampler {
			private readonly EnvironmentField _field;
			private readonly ShadowTracer _tracer;
			private readonly PlantOccluder _plants;
			private readonly Vec3?[] _toLight;
			private readonly SunSpread[] _spreads;
			private readonly double _waterHeight;
			internal SceneLights Lights { get; }
			private readonly Projector[] _projectors;

			internal Sampler(EnvironmentField field, ShadowTracer tracer, PlantOccluder plants, SceneLights lights, bool castShadows, bool castProjectorShadows,
					double waterHeight = double.NegativeInfinity, int spreadRays = SunSpread.Rays) {
				_waterHeight = waterHeight;
				_field = field;
				_tracer = tracer;
				_plants = plants;
				Lights = lights ?? SceneLights.None;
				_toLight = new Vec3?[field.Frames.Count];
				for (int i = 0; i < _toLight.Length; ++i)
					if (castShadows && new SkyLight(field.Frames[i]).CanCastShadows && field.ShadowGroupOf(i) is int group and >= 0) _toLight[i] = field.ShadowDirections[group];
				// A wet region's frames spread the sun under water by their waves (ADR 0087): the sample's 8 rays take the spread's.
				_spreads = new SunSpread[_toLight.Length];
				if (double.IsFinite(waterHeight))
					for (int i = 0; i < _spreads.Length; ++i)
						if (_toLight[i] is Vec3 direction) _spreads[i] = SunSpread.For(field.Frames[i], direction, spreadRays);
				_projectors = new Projector[Lights.Count];
				for (int i = 0; i < Lights.Count; ++i)
					if (Lights.Lights[i].Projector is Projector projector)
						_projectors[i] = castProjectorShadows ? projector.WithShadow(new Shadow(this, projector)) : projector;
			}

			/// <summary>A sample at model point <paramref name="point"/> of <paramref name="instance"/>: its local light and the sun's visibility, as bytes.</summary>
			internal byte[] Sample(PlantLook look, PlantInstance instance, int frame, Vector3 point, Vector3 jitter, int[] near) {
				int frameIndex = Math.Clamp(frame, 0, _toLight.Length - 1);
				var toLight = _toLight[frameIndex];
				var spread = _spreads[frameIndex];
				int open = 0;
				var local = new Vec3(0, 0, 0);
				for (int j = 0; j < Jitter; ++j) {
					var offset = new Vector3((j & 1) == 0 ? -jitter.X : jitter.X, (j & 2) == 0 ? -jitter.Y : jitter.Y, (j & 4) == 0 ? -jitter.Z : jitter.Z);
					var placed = PlantContent.Place(point + offset, instance);
					var at = new Vec3(placed.X, placed.Y, placed.Z);
					// Under the water, ray j goes along the spread's ray j (ADR 0087); above it, or without a spread, the one bent ray.
					Vec3? under = spread != null && at.Z < _waterHeight ? spread[j] : null;
					if (toLight is not Vec3 l || !(l.Z > 0) || !(_tracer.SunBlockedBent(at, l, _waterHeight, under) || _plants != null && _plants.SunBlocksBent(at, l, _waterHeight, PlantNear, under))) ++open;
					local += Local(at, near);
				}
				double visibility = (double)open / Jitter;
				var share = look?.Light?.LocalShare(visibility, local * (1d / Jitter)) ?? default;
				return Encode(share, visibility);
			}

			/// <summary>The local lights' linear irradiance at a point of a leaf lit from both sides.</summary>
			private Vec3 Local(Vec3 at, int[] near) {
				var sum = new Vec3(0, 0, 0);
				foreach (int i in near) {
					var light = Lights.Lights[i];
					var centre = new Vec3(light.X, light.Y, light.Z);
					double distance = (centre - at).Length;
					double atten = light.Attenuation(distance);
					if (!(atten > 0)) continue;
					if (_projectors[i] is Projector projector) {
						var toward = projector.Origin - at;
						double length = toward.Length;
						if (!(length > 1e-9)) continue;
						var l = toward * (1 / length);
						var facing = projector.Factor(at, l, centre, atten);
						var away = projector.Factor(at, l * -1, centre, atten);
						sum += new Vec3(light.Color.X * (facing.X + away.X), light.Color.Y * (facing.Y + away.Y), light.Color.Z * (facing.Z + away.Z)) * 0.5;
					}
					else sum += light.Color * (atten * 0.5);
				}
				return sum;
			}

			/// <summary>A projector's shadow at a plant sample: the structures and terrain (ADR 0063's tracer) and the plants on the segment.</summary>
			private sealed class Shadow(Sampler sampler, Projector projector) : IProjectorShadow {
				public double Visibility(Vec3 point, Vec3 normal) {
					var toward = projector.Origin - point;
					double length = toward.Length;
					if (!(length > 1e-9)) return 1;
					// The sample is offset toward the projector, not along a face normal: a plant sample has none.
					var l = toward * (1 / length);
					if (sampler._tracer.ProjectorVisibility(projector, point, l) <= 0) return 0;
					return sampler._plants != null && sampler._plants.ProjectorBlocks(projector, point, PlantNear) ? 0 : 1;
				}
			}
		}
	}
}
