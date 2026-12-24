using System;
using System.Threading;
using Anaximander.Eep;
using Anaximander.Geometry;
using SkiaSharp;

namespace Anaximander.Tiles3D.Structures {
	/// <summary>
	/// A lit texel (ADR 0063): the albedo (0xRRGGBB), whether its face is emissive, its point and unit normal; returns 0xRRGGBB. <paramref name="pbr"/>
	/// is the material sample of a texel whose hit is a PBR face (ADR 0083), which takes the PBR model head-on; the default is a legacy texel.
	/// <paramref name="shading"/> is the normal the light falls on when it is not the baked face's own (<see cref="SmoothNormals"/>, ADR 0099); shadows are still traced off the face, and a PBR texel is seen along it as far as <see cref="SmoothNormals.ViewOf"/> allows.
	/// </summary>
	internal delegate int TexelShade(int rgb, bool emissive, Vec3 point, Vec3 normal, PbrTexel pbr = default, Vec3? shading = null);

	/// <summary>
	/// The light of a region's structure texels (ADR 0063): the one renderer's E2 grade (<see cref="LightGrade.Shade"/>, ADR 0049) under the
	/// frame of the 4 m cell holding the texel (the region's resolved environment field, as its 2D tile and drape), with the region's prim
	/// lights and projectors (ADR 0034, 0047) at the texel's 3D point and normal. The sun's (or moon's) share is traced from the texel through
	/// the bake's voxel grid and the terrain along its frame's shadow direction (ADR 0043's groups), for frames that cast; projectors' shadows
	/// are traced the same way. The region's placed plants cast on both too, through their leaves' masks (ADR 0082), when the bake has any. An
	/// emissive face is its albedo, and a texel whose hit is a PBR face is lit by <see cref="LightGrade.ShadePbrTexel"/> (<see cref="PbrShade"/>,
/// viewed head-on, the same sun share and lights) instead. A texel under the region's water (ADR 0087; given its water height, which only a wet
/// region has) is lit by the refracted sun (<see cref="Underwater"/>: <c>n . l_r</c> and the beam's factor on every path), its sun's and sky's light
/// dimmed per channel along their legs through the water, and shadowed along the bent ray. Every texel then takes its frame's display step, so a generic
	/// client sees 2D's tone; no haze or fog: the 3D page hazes per pixel and undoes the display step first.
	/// </summary>
	internal sealed class StructureLighting {
		private readonly EnvironmentField _field;
		private readonly SceneLights _lights;
		private readonly bool _castShadows, _castProjectorShadows;
		private readonly double _waterHeight;
		private readonly int _spreadRays;

		/// <param name="waterHeight">The region's water height when its texels under it are lit by the bent sun (ADR 0087; only a wet region passes it,
		/// <see cref="Underwater.IsWet"/>); negative infinity: every texel is lit as it was.</param>
		internal StructureLighting(EnvironmentField field, SceneLights lights, bool castShadows = true, bool castProjectorShadows = true,
				double waterHeight = double.NegativeInfinity, int spreadRays = SunSpread.Rays) {
			_waterHeight = waterHeight;
			_spreadRays = spreadRays;
			_field = field ?? throw new ArgumentNullException(nameof(field));
			_lights = lights ?? SceneLights.None;
			_castShadows = castShadows;
			_castProjectorShadows = castProjectorShadows;
		}

		/// <summary>
		/// The shading of texels whose shadows <paramref name="tracer"/> traces, and <paramref name="plants"/> (null: none) cast too. With
		/// <paramref name="packSun"/> a submerged texel's sun share <c>f</c> (ADR 0087: the texel graded with and without the sun's direct term,
		/// <see cref="Underwater.SunShare"/>, as the drape's bed does) rides in bits 24 to 31 of the returned colour, where
		/// <see cref="StructureAtlas"/> keeps it as the page's <see cref="AtlasPage.Sun"/>; every other texel, and every texel of a dry region, returns what it did.
		/// </summary>
		internal TexelShade Bind(ShadowTracer tracer, Plants.PlantOccluder plants = null, bool packSun = false) {
			var structures = tracer.ForStructures();
			double lift = structures.Epsilon;
			// The face of the texel being lit, for the projectors' rays, when it is lit with another normal.
			var face = new ThreadLocal<Vec3?>();
			IProjectorShadow ShadowOf(Projector projector) {
				var traced = structures.ProjectorShadowOf(projector);
				return new OffFace(plants == null ? traced : new WithPlants(traced, plants, projector, lift), face);
			}
			var lights = _castProjectorShadows ? _lights.WithProjectorShadows(index => ShadowOf(_lights.Lights[index].Projector)) : _lights;
			int count = _field.Frames.Count;
			var grades = new LightGrade[count];
			var displays = new DisplayStep[count];
			var toLight = new Vec3?[count];
			// A wet region's frames spread the sun under water by their waves (ADR 0087); a dry region has no use for it.
			var spreads = new SunSpread[count];
			var plantBlocks = new Func<Vec3, Vec3?, bool>[count];
			for (int i = 0; i < count; ++i) {
				grades[i] = new LightGrade(_field.Frames[i], lights);
				displays[i] = new DisplayStep(_field.Frames[i]);
				// A frame beyond the field's shadow groups (group -1) is lit without cast shadows, as in 2D (PixelEnvironment).
				if (_castShadows && grades[i].CastsShadows && _field.ShadowGroupOf(i) is int group and >= 0) toLight[i] = _field.ShadowDirections[group];
				if (toLight[i] is Vec3 direction) {
					if (double.IsFinite(_waterHeight)) spreads[i] = SunSpread.For(_field.Frames[i], direction, _spreadRays);
					if (plants != null) plantBlocks[i] = (origin, under) => plants.SunBlocksBent(origin, direction, _waterHeight, 0, under);
				}
			}
			return (rgb, emissive, point, normal, pbr, shading) => {
				int cx = Math.Clamp((int)Math.Floor(point.X / 4), 0, ParcelBitmap.CellsPerSide - 1), cy = Math.Clamp((int)Math.Floor(point.Y / 4), 0, ParcelBitmap.CellsPerSide - 1);
				int frame = _field.FrameOfCell(cx, cy);
				// An emissive texel is unlit, but displayed, as 2D displays every pixel.
				if (emissive) return displays[frame].Apply(rgb);
				// A texel under the water lights and casts by the refracted sun, dimmed through its depth of water (ADR 0087).
				bool submerged = point.Z < _waterHeight;
				double depth = submerged ? _waterHeight - point.Z : 0;
				// The shadow is the share of the sun's rays that do not reach the texel: one along the bent ray above the water, a spread of them below it (ADR
				// 0087). The plants (ADR 0082) also shade a texel the structures and terrain leave lit: an opaque plant texel on a ray, from one voxel
				// off its face (along that bent ray under the water).
				double shadow = 0;
				if (toLight[frame] is Vec3 sun) shadow = 1 - structures.SunVisibility(point, normal, sun, _waterHeight, submerged ? spreads[frame] : null, plantBlocks[frame], shading);
				var lightOn = shading ?? normal;
				face.Value = shading.HasValue ? normal : null;
				if (pbr.Face != null) {
					var view = SmoothNormals.ViewOf(lightOn, normal);
					int graded = displays[frame].Apply(grades[frame].ShadePbrTexel(rgb, pbr, point, lightOn, shadow, depth, view));
					if (!packSun || !submerged) return graded;
					var withSun = grades[frame].ShadePbrTexelLinear(rgb, pbr, point, lightOn, shadow, depth, view);
					var withoutSun = grades[frame].ShadePbrTexelLinear(rgb, pbr, point, lightOn, 1, depth, view);
					return graded | Underwater.SunShare(withSun, withoutSun) << 24;
				}
				var albedo = new SKColor((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
				var surface = new SurfacePoint(point.X, point.Y, point.Z, lightOn, false, shadow, depth);
				var lit = grades[frame].Shade(albedo, surface);
				// Graded and displayed, no haze, as the drape (OBBRenderer.DrawObjectsAsync): the 3D page hazes per pixel.
				int shown = displays[frame].Apply(lit.Red << 16 | lit.Green << 8 | lit.Blue);
				if (!packSun || !submerged) return shown;
				return shown | Underwater.SunShare(grades[frame].ShadeLinear(albedo, surface), grades[frame].ShadeLinear(albedo, surface with { Shadow = 1 })) << 24;
			};
		}

		/// <summary>A projector's shadow traced off the texel's face, whatever normal the texel is lit with.</summary>
		private sealed class OffFace(IProjectorShadow inner, ThreadLocal<Vec3?> face) : IProjectorShadow {
			public double Visibility(Vec3 point, Vec3 normal) => inner.Visibility(point, face.Value ?? normal);
		}

		/// <summary>A projector's traced shadow on a structure texel, the plants on its segment too (from one voxel off the face).</summary>
		private sealed class WithPlants(IProjectorShadow inner, Plants.PlantOccluder plants, Projector projector, double lift) : IProjectorShadow {
			public double Visibility(Vec3 point, Vec3 normal) {
				double structures = inner.Visibility(point, normal);
				if (!(structures > 0)) return structures;
				return plants.ProjectorBlocks(projector, point + normal * lift) ? 0 : structures;
			}
		}
	}
}
