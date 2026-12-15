using System;
using Anaximander.Eep;
using SkiaSharp;

namespace Anaximander.Tiles3D.Structures {
	/// <summary>A lit texel (ADR 0063): the albedo (0xRRGGBB), whether its face is emissive, its point and unit normal; returns 0xRRGGBB.</summary>
	internal delegate int TexelShade(int rgb, bool emissive, Vec3 point, Vec3 normal);

	/// <summary>
	/// The light of a region's structure texels (ADR 0063): the one renderer's E2 grade (<see cref="LightGrade.Shade"/>, ADR 0049) under the
	/// frame of the 4 m cell holding the texel (the region's resolved environment field, as its 2D tile and drape), with the region's prim
	/// lights and projectors (ADR 0034, 0047) at the texel's 3D point and normal. The sun's (or moon's) share is traced from the texel through
	/// the bake's voxel grid and the terrain along its frame's shadow direction (ADR 0043's groups), for frames that cast; projectors' shadows
	/// are traced the same way. An emissive face is its albedo. No haze, display step or fog: the viewer applies its own over the content.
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

		/// <summary>The shading of texels whose shadows <paramref name="tracer"/> traces.</summary>
		internal TexelShade Bind(ShadowTracer tracer) {
			var structures = tracer.ForStructures();
			var lights = _castProjectorShadows ? _lights.WithProjectorShadows(index => structures.ProjectorShadowOf(_lights.Lights[index].Projector)) : _lights;
			int count = _field.Frames.Count;
			var grades = new LightGrade[count];
			var toLight = new Vec3?[count];
			for (int i = 0; i < count; ++i) {
				grades[i] = new LightGrade(_field.Frames[i], lights);
				// A frame beyond the field's shadow groups (group -1) is lit without cast shadows, as in 2D (PixelEnvironment).
				if (_castShadows && grades[i].CastsShadows && _field.ShadowGroupOf(i) is int group and >= 0) toLight[i] = _field.ShadowDirections[group];
			}
			return (rgb, emissive, point, normal) => {
				if (emissive) return rgb;
				int cx = Math.Clamp((int)Math.Floor(point.X / 4), 0, ParcelBitmap.CellsPerSide - 1), cy = Math.Clamp((int)Math.Floor(point.Y / 4), 0, ParcelBitmap.CellsPerSide - 1);
				int frame = _field.FrameOfCell(cx, cy);
				double shadow = toLight[frame] is Vec3 l ? 1 - structures.SunVisibility(point, normal, l) : 0;
				var lit = grades[frame].Shade(new SKColor((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb), new SurfacePoint(point.X, point.Y, point.Z, normal, false, shadow));
				// Graded only: no haze and no display step (DisplayTransform, applied with the haze in 2D), as for the drape (OBBRenderer.DrawObjectsAsync).
				return lit.Red << 16 | lit.Green << 8 | lit.Blue;
			};
		}
	}
}
