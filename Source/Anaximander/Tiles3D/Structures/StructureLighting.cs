using System;
using Anaximander.Eep;
using SkiaSharp;

namespace Anaximander.Tiles3D.Structures {
	/// <summary>
	/// A lit texel (ADR 0063): the albedo (0xRRGGBB), whether its face is emissive, its point and unit normal; returns 0xRRGGBB. <paramref name="pbr"/>
	/// is the material sample of a texel whose hit is a PBR face (ADR 0083), which takes the PBR model head-on; the default is a legacy texel.
	/// </summary>
	internal delegate int TexelShade(int rgb, bool emissive, Vec3 point, Vec3 normal, PbrTexel pbr = default);

	/// <summary>
	/// The light of a region's structure texels (ADR 0063): the one renderer's E2 grade (<see cref="LightGrade.Shade"/>, ADR 0049) under the
	/// frame of the 4 m cell holding the texel (the region's resolved environment field, as its 2D tile and drape), with the region's prim
	/// lights and projectors (ADR 0034, 0047) at the texel's 3D point and normal. The sun's (or moon's) share is traced from the texel through
	/// the bake's voxel grid and the terrain along its frame's shadow direction (ADR 0043's groups), for frames that cast; projectors' shadows
	/// are traced the same way. The region's placed plants cast on both too, through their leaves' masks (ADR 0082), when the bake has any. An
	/// emissive face is its albedo, and a texel whose hit is a PBR face is lit by <see cref="LightGrade.ShadePbrTexel"/> (<see cref="PbrShade"/>,
/// viewed head-on, the same sun share and lights) instead. Every texel then takes its frame's display step, so a generic
	/// client sees 2D's tone; no haze or fog: the 3D page hazes per pixel and undoes the display step first.
	/// </summary>
	internal sealed class StructureLighting {
		private readonly EnvironmentField _field;
		private readonly SceneLights _lights;
		private readonly bool _castShadows, _castProjectorShadows;

		internal StructureLighting(EnvironmentField field, SceneLights lights, bool castShadows = true, bool castProjectorShadows = true) {
			_field = field ?? throw new ArgumentNullException(nameof(field));
			_lights = lights ?? SceneLights.None;
			_castShadows = castShadows;
			_castProjectorShadows = castProjectorShadows;
		}

		/// <summary>The shading of texels whose shadows <paramref name="tracer"/> traces, and <paramref name="plants"/> (null: none) cast too.</summary>
		internal TexelShade Bind(ShadowTracer tracer, Plants.PlantOccluder plants = null) {
			var structures = tracer.ForStructures();
			double lift = structures.Epsilon;
			IProjectorShadow ShadowOf(Projector projector) {
				var traced = structures.ProjectorShadowOf(projector);
				return plants == null ? traced : new WithPlants(traced, plants, projector, lift);
			}
			var lights = _castProjectorShadows ? _lights.WithProjectorShadows(index => ShadowOf(_lights.Lights[index].Projector)) : _lights;
			int count = _field.Frames.Count;
			var grades = new LightGrade[count];
			var displays = new DisplayStep[count];
			var toLight = new Vec3?[count];
			for (int i = 0; i < count; ++i) {
				grades[i] = new LightGrade(_field.Frames[i], lights);
				displays[i] = new DisplayStep(_field.Frames[i]);
				// A frame beyond the field's shadow groups (group -1) is lit without cast shadows, as in 2D (PixelEnvironment).
				if (_castShadows && grades[i].CastsShadows && _field.ShadowGroupOf(i) is int group and >= 0) toLight[i] = _field.ShadowDirections[group];
			}
			return (rgb, emissive, point, normal, pbr) => {
				int cx = Math.Clamp((int)Math.Floor(point.X / 4), 0, ParcelBitmap.CellsPerSide - 1), cy = Math.Clamp((int)Math.Floor(point.Y / 4), 0, ParcelBitmap.CellsPerSide - 1);
				int frame = _field.FrameOfCell(cx, cy);
				// An emissive texel is unlit, but displayed, as 2D displays every pixel.
				if (emissive) return displays[frame].Apply(rgb);
				double shadow = toLight[frame] is Vec3 l ? 1 - structures.SunVisibility(point, normal, l) : 0;
				// The plants (ADR 0082): a texel the structures and terrain leave lit is shaded by an opaque plant texel on its ray, from one voxel off its face.
				if (shadow < 1 && plants != null && toLight[frame] is Vec3 sun && normal.Dot(sun) > 0 && plants.SunBlocks(point + normal * lift, sun)) shadow = 1;
				if (pbr.Face != null) return displays[frame].Apply(grades[frame].ShadePbrTexel(rgb, pbr, point, normal, shadow));
				var lit = grades[frame].Shade(new SKColor((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb), new SurfacePoint(point.X, point.Y, point.Z, normal, false, shadow));
				// Graded and displayed, no haze, as the drape (OBBRenderer.DrawObjectsAsync): the 3D page hazes per pixel.
				return displays[frame].Apply(lit.Red << 16 | lit.Green << 8 | lit.Blue);
			};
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
