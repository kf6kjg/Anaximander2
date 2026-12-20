// PbrTerrain.cs
//
// PBR terrain at map scale (ADR 0086): a region whose region_terrain_materials row names four
// materials draws them instead of its four legacy detail textures, in the same height-and-noise composition (ADR 0065). Followed from Firestorm
// f73fec741f (read, not copied; shader paths under indra/newview/app_settings/shaders/):
//
//  - Weights (class1/deferred/pbrterrainUtilF.glsl 188-208, get_terrain_mix_weights): the legacy ramp's three alphas build the weight vector
//    mix(mix(w3, w2, a2), mix(w1, w0, a1), aFinal) (TerrainRamp.Weights), 0.1 (TERRAIN_RAMP_MIX_THRESHOLD) is subtracted, a weight at or below 0
//    is dropped and the rest are renormalized.
//  - Samples (pbrterrainUtilF.glsl 140-170 sample_pbr, 451-503 multiply_factors_pbr): base colour srgb_to_linear(texel) times its factor; the
//    metallic-roughness texture read linear as occlusion (red, unscaled), roughness (green) and metallic (blue) times their factors; emissive
//    srgb_to_linear(texel) times its factor; the normal map texel * 2 - 1. A missing texture is white (base, metallic-roughness, emissive) or a
//    flat normal (lldrawpoolterrain.cpp 384-455). The factors are uniforms, so the base colour factor is not quantized as a face's vertex colour is.
//  - Mapping (pbrterrainV.glsl, RenderTerrainPBRPlanarSampleCount 1): planar, the region position's xy in metres, scaled by
//    1 / RenderTerrainPBRScale (8 m) folded into the material's base colour KHR_texture_transform, which serves all of its textures
//    (lldrawpoolterrain.cpp 457-503); terrain_texture_transform (textureUtilV.glsl) flips y, applies offset * rotation * scale and flips back, so the
//    UV origin is the region's south-west corner with the transform's V running south. The image's decoded row 0 is at V = 0 (the legacy detail's
//    convention, ADR 0065), so an untransformed texture is upright on a north-up map.
//  - Normals (pbrterrainF.glsl mikktspace, pbrterrainV.glsl terrain_tangent_space_transform): each material's tangent-space normal goes through its
//    own tangent frame, the terrain's tangent (east, from the region-wide planar UVs, llvosurfacepatch.cpp gen_terrain_tangents) turned by the
//    transform's rotation and scale signs; the world normals are normalized, mixed by the weights and normalized again. Every material's frame
//    shares the normal and differs only by a turn in the tangent plane, so this is done in the terrain's own (east, north-ish, normal) frame.
//  - Mix (mix_pbr): base, occlusion-roughness-metallic, emissive and normal are mixed linearly by the weights.
//  - Alpha: ignored. A MASK material punches no hole, as legacy terrain alpha is ignored.
//
// Each texture is a kind 5 chain (alpha ignored, mips to 64 per axis) sampled bilinearly from the level whose texel is closest to the pixel's
// footprint in log scale, as ADR 0065 samples the legacy detail. Nothing here is stored or shipped: only the lit pixels leave the render.

using System;
using System.Collections.Generic;
using System.Linq;
using Anaximander.Eep;
using DataReader;

namespace Anaximander.ViewerTerrain {
	/// <summary>
	/// A region's terrain material set as its row names it (ADR 0083's reader; <see cref="TerrainMaterialsRow"/>): four material ids in slot order and
	/// the overrides blob. Only a row with four non-null ids is a set; anything else is the legacy textures.
	/// </summary>
	internal sealed record TerrainMaterialSet(Guid Region, IReadOnlyList<Guid> Materials, byte[] Overrides, long? OverridesOversizeBytes) {
		/// <summary>The set of a region's row, or null when the region uses its legacy textures (no table, no row, or a null id).</summary>
		internal static TerrainMaterialSet From(Guid region, TerrainMaterialsRow row) =>
			row is { HasSet: true } ? new TerrainMaterialSet(region, row.MaterialIds.ToArray(), row.Overrides, row.OverridesOversizeBytes) : null;

		/// <summary>
		/// The drape's conditional reuse-key term: written only for a region with a set, so no other region's key changes.
		/// The ids and the override bytes enter a one-way hash; nothing of them is stored in a readable form. The terrain is lit by <see cref="Eep.PbrShade"/>,
		/// so the PBR lighting version is a term too: a change to the PBR lighting bakes a region with a set again even when it has no PBR face.
		/// </summary>
		internal void WriteKey(Tiles3D.Structures.StructureInputKey.Writer w) {
			w.Text("pbr-terrain");
			w.Int(PbrTerrain.Version);
			foreach (var id in Materials) w.Guid(id);
			w.Bytes(Overrides ?? Array.Empty<byte>());
			w.Int(OverridesOversizeBytes ?? -1);
			w.Int(Tiles3D.Structures.StructureBake.PbrLightingVersion);
		}
	}

	/// <summary>One slot's effective material (document merged with the slot's override), made ready to sample. Immutable.</summary>
	internal sealed class PbrTerrainMaterial {
		/// <summary>The linear base colour factor (red, green, blue; alpha is ignored).</summary>
		internal Vec3 BaseFactor { get; }
		internal double Metallic { get; }
		internal double Roughness { get; }
		internal Vec3 EmissiveFactor { get; }
		/// <summary>The base colour texture's transform, which the viewer applies to all of the material's textures.</summary>
		internal PbrTransform Transform { get; }
		/// <summary>The textures, each a kind 5 chain; null is the viewer's default (white, or a flat normal).</summary>
		internal Texture Base { get; }
		internal Texture MetallicRoughness { get; }
		internal Texture Emissive { get; }
		internal Texture Normal { get; }

		// The texture coordinate: u = offsetX + cos * a + sin * b, row = 1 + offsetY - sin * a + cos * b, with a = scaleX x / 8 and b = -scaleY y / 8.
		private readonly double _cos, _sin, _scaleX, _scaleY;
		// The normal map's frame against the terrain's: a tangent-space (x, y) becomes (x * _nxx + y * _nxy, x * _nyx + y * _nyy) in (east, B).
		private readonly double _nxx, _nxy, _nyx, _nyy;

		internal PbrTerrainMaterial(PbrMaterialValues values, Texture baseTexture, Texture metallicRoughness, Texture emissive, Texture normal) {
			ArgumentNullException.ThrowIfNull(values);
			BaseFactor = new Vec3(Unit(values.BaseColor[0]), Unit(values.BaseColor[1]), Unit(values.BaseColor[2]));
			Metallic = Unit(values.Metallic); Roughness = Unit(values.Roughness);
			EmissiveFactor = new Vec3(Positive(values.Emissive[0]), Positive(values.Emissive[1]), Positive(values.Emissive[2]));
			Transform = values.Transforms[PbrMaterialValues.BaseColorSlot];
			Base = baseTexture; MetallicRoughness = metallicRoughness; Emissive = emissive; Normal = normal;
			_cos = Math.Cos(Transform.Rotation); _sin = Math.Sin(Transform.Rotation);
			_scaleX = Transform.ScaleX / PbrTerrain.RepeatMetres; _scaleY = Transform.ScaleY / PbrTerrain.RepeatMetres;
			// terrain_tangent_space_transform: weights (cos r * sign sx, sin r * sign sy), defaulted when zero, normalized, then y negated; the
			// tangent T' = wx T + wy B and the sign s = sign sx * sign sy (the face path's rule for a zero scale: the terrain's own sign, +1).
			double sx = Math.Sign(Transform.ScaleX), sy = Math.Sign(Transform.ScaleY);
			double wx = _cos * sx, wy = _sin * sy;
			wx += 1 - Math.Abs(Math.Sign(Math.Sign(wx) + 0.5 * Math.Sign(wy)));
			double length = Math.Sqrt(wx * wx + wy * wy);
			wx /= length; wy = -wy / length;
			double sign = sx * sy == 0 ? 1 : sx * sy;
			// n = x T' + y s cross(N, T') + z N = T (x wx - y s wy) + B (x wy + y s wx) + z N, since cross(N, B) = -T for the terrain's sign +1.
			_nxx = wx; _nxy = -sign * wy; _nyx = wy; _nyy = sign * wx;
		}

		private static double Unit(float value) => float.IsNaN(value) ? 0 : Math.Clamp(value, 0, 1);
		private static double Positive(float value) => float.IsNaN(value) ? 0 : Math.Max(value, 0);

		/// <summary>The texture coordinate at region position (<paramref name="x"/>, <paramref name="y"/>) metres (east, north): u in repeats and the
		/// image row in repeats from the image's top (wrapping).</summary>
		internal (double U, double Row) Coordinate(double x, double y) {
			double a = _scaleX * x, b = -_scaleY * y;
			return (Transform.OffsetX + _cos * a + _sin * b, 1d + Transform.OffsetY - _sin * a + _cos * b);
		}

		/// <summary>A tangent-space normal (x, y) in the terrain's tangent frame (east projected into the surface, then B = N x T).</summary>
		internal (double X, double Y) ToTerrainFrame(double x, double y) => (x * _nxx + y * _nxy, x * _nyx + y * _nyy);

		/// <summary>Metres per repeat along the texture's finer axis: 8 m over the transform's larger scale.</summary>
		internal double FinestRepeat => PbrTerrain.RepeatMetres / Math.Max(Math.Abs((double)Transform.ScaleX), Math.Abs((double)Transform.ScaleY));
	}

	/// <summary>A region's four terrain materials (see the file comment). Immutable; one instance serves any number of threads.</summary>
	internal sealed class PbrTerrain {
		/// <summary>The version of this composition's output for the same inputs: part of the drape's conditional reuse-key term only. 1: ADR 0086;
		/// 2: ADR 0086 amended (the sky's reflection read from the reflected-sky table).</summary>
		internal const int Version = 2;
		/// <summary>The viewer's <c>RenderTerrainPBRScale</c>: metres per repeat of an untransformed material.</summary>
		internal const double RepeatMetres = 8;
		/// <summary>The viewer's <c>TERRAIN_RAMP_MIX_THRESHOLD</c>.</summary>
		internal const double MixThreshold = 0.1;

		internal IReadOnlyList<PbrTerrainMaterial> Materials { get; }

		internal PbrTerrain(IReadOnlyList<PbrTerrainMaterial> materials) {
			ArgumentNullException.ThrowIfNull(materials);
			if (materials.Count != 4 || materials.Any(m => m == null)) throw new ArgumentException("A terrain set has four materials.", nameof(materials));
			Materials = materials;
		}

		/// <summary>
		/// The viewer's <c>get_terrain_mix_weights</c> after the ramp: each weight less <see cref="MixThreshold"/>, those at or below 0 dropped, the
		/// rest renormalized to sum to 1. At least one ramp weight is above 0.25, so at least one remains.
		/// </summary>
		internal static (double W0, double W1, double W2, double W3) Weights(double w0, double w1, double w2, double w3) {
			w0 = Math.Max(w0 - MixThreshold, 0); w1 = Math.Max(w1 - MixThreshold, 0);
			w2 = Math.Max(w2 - MixThreshold, 0); w3 = Math.Max(w3 - MixThreshold, 0);
			double sum = w0 + w1 + w2 + w3;
			return (w0 / sum, w1 / sum, w2 / sum, w3 / sum);
		}

		/// <summary>
		/// The classic path's colour of a slot: the material's effective mean base colour, its texture's mean (the chain's 1 x 1 level,
		/// alpha ignored; white without a texture) linearized, times the factor, and encoded for display as an sRGB byte triple.
		/// </summary>
		internal System.Drawing.Color MeanColor(int slot) {
			var material = Materials[slot];
			var mean = material.Base?.Levels[0].Pixels;
			byte Channel(int c, double factor) =>
				DisplayTransform.ToByte(WaterFog.LinearToSrgb(Math.Clamp((mean == null ? 1 : WaterFog.SrgbToLinear(mean.Value[c] / 255d)) * factor, 0, 1)));
			return System.Drawing.Color.FromArgb(Channel(0, material.BaseFactor.X), Channel(1, material.BaseFactor.Y), Channel(2, material.BaseFactor.Z));
		}

		/// <summary>The composition bound to one picture: the levels chosen for its footprint (metres per pixel).</summary>
		internal PbrTerrainField Bind(TerrainComposition composition, double footprint) => new(this, composition, footprint);
	}

	/// <summary>
	/// A region's PBR terrain bound to one picture: the composition, and each texture's level closest to the picture's footprint. Every method is a
	/// pure function of its arguments and read-only state, so rows may be computed in parallel (ADR 0085).
	/// </summary>
	internal sealed class PbrTerrainField {
		private readonly PbrTerrain _set;
		private readonly TerrainComposition _composition;
		// Per slot, per texture (base, metallic-roughness, emissive, normal): the chosen level, or null for the viewer's default.
		private readonly TextureMip[,] _levels = new TextureMip[4, 4];
		private readonly bool _anyEmissive, _anyNormal;
		private const int BaseKind = 0, OrmKind = 1, EmissiveKind = 2, NormalKind = 3;
		// srgb_to_linear of a stored value 0 to 255 at 1/16 steps, read with linear interpolation (within 1e-7 of the function).
		private const int LinearSteps = 16;
		private static readonly double[] LinearTable = BuildLinear();

		internal PbrTerrainField(PbrTerrain set, TerrainComposition composition, double footprint) {
			_set = set ?? throw new ArgumentNullException(nameof(set));
			_composition = composition ?? throw new ArgumentNullException(nameof(composition));
			for (int slot = 0; slot < 4; ++slot) {
				var material = set.Materials[slot];
				var textures = new[] { material.Base, material.MetallicRoughness, material.Emissive, material.Normal };
				for (int kind = 0; kind < 4; ++kind)
					if (textures[kind] != null) _levels[slot, kind] = textures[kind].Levels[LevelFor(textures[kind], footprint, material.FinestRepeat)];
				_anyEmissive |= material.EmissiveFactor.X > 0 || material.EmissiveFactor.Y > 0 || material.EmissiveFactor.Z > 0;
				_anyNormal |= material.Normal != null;
			}
		}

		/// <summary>The index of the level (0 is 1 x 1) whose texel, at <paramref name="repeat"/> metres per repeat, is closest to <paramref name="footprint"/>
		/// metres in log scale, ties to the coarser (ADR 0065's rule at the material's own repeat).</summary>
		internal static int LevelFor(Texture texture, double footprint, double repeat) {
			int best = 0; double bestDistance = double.PositiveInfinity;
			double logFootprint = Math.Log2(footprint);
			for (int i = 0; i < texture.Levels.Length; ++i) {
				var level = texture.Levels[i];
				double distance = Math.Abs(Math.Log2(repeat / Math.Max(level.Width, level.Height)) - logFootprint);
				if (distance < bestDistance) { best = i; bestDistance = distance; }
			}
			return best;
		}

		/// <summary>The four weights at region position (<paramref name="x"/>, <paramref name="y"/>) metres: the ramp's, thresholded (<see cref="PbrTerrain.Weights"/>).</summary>
		internal (double W0, double W1, double W2, double W3) WeightsAt(double x, double y) {
			var (comp, row) = _composition.At(x, y);
			var (w0, w1, w2, w3) = TerrainRamp.Weights(comp, row);
			return PbrTerrain.Weights(w0, w1, w2, w3);
		}

		/// <summary>The mixed linear base colour at region position (<paramref name="x"/>, <paramref name="y"/>) metres.</summary>
		internal Vec3 BaseAt(double x, double y) {
			var (w0, w1, w2, w3) = WeightsAt(x, y);
			var sum = new Vec3(0, 0, 0);
			if (w0 > 0) sum += BaseOf(0, x, y) * w0;
			if (w1 > 0) sum += BaseOf(1, x, y) * w1;
			if (w2 > 0) sum += BaseOf(2, x, y) * w2;
			if (w3 > 0) sum += BaseOf(3, x, y) * w3;
			return sum;
		}

		/// <summary>
		/// The mixed material sample at region position (<paramref name="x"/>, <paramref name="y"/>) metres, lit at <paramref name="normal"/> (the
		/// terrain's hillshade normal, a unit vector) perturbed by the mixed normal map.
		/// </summary>
		internal PbrSample SampleAt(double x, double y, Vec3 normal) {
			var (w0, w1, w2, w3) = WeightsAt(x, y);
			Vec3 baseColor = default, emissive = default;
			double occlusion = 0, roughness = 0, metallic = 0, nx = 0, ny = 0, nz = 0;
			void Add(int slot, double weight) {
				if (!(weight > 0)) return;
				var material = _set.Materials[slot];
				baseColor += BaseOf(slot, x, y) * weight;
				if (_levels[slot, OrmKind] is { } orm) {
					var (u, row) = material.Coordinate(x, y);
					var (o, r, m) = Bilinear(orm, u, row);
					occlusion += o / 255 * weight; roughness += r / 255 * material.Roughness * weight; metallic += m / 255 * material.Metallic * weight;
				}
				else { occlusion += weight; roughness += material.Roughness * weight; metallic += material.Metallic * weight; }
				if (_anyEmissive) {
					var factor = material.EmissiveFactor;
					if (_levels[slot, EmissiveKind] is { } level) {
						var (u, row) = material.Coordinate(x, y);
						var (r, g, b) = Bilinear(level, u, row);
						emissive += new Vec3(factor.X * Linear(r), factor.Y * Linear(g), factor.Z * Linear(b)) * weight;
					}
					else emissive += factor * weight;
				}
				if (_anyNormal) {
					double tx = 0, ty = 0, tz = 1;
					if (_levels[slot, NormalKind] is { } level) {
						var (u, row) = material.Coordinate(x, y);
						var (r, g, b) = Bilinear(level, u, row);
						double vx = r / 255 * 2 - 1, vy = g / 255 * 2 - 1, vz = b / 255 * 2 - 1;
						double length = Math.Sqrt(vx * vx + vy * vy + vz * vz);
						if (length > 1e-9) {
							// mikktspace normalizes each material's world normal before the mix; the frame is orthonormal, so normalize here.
							(tx, ty) = material.ToTerrainFrame(vx / length, vy / length);
							tz = vz / length;
						}
					}
					nx += tx * weight; ny += ty * weight; nz += tz * weight;
				}
			}
			Add(0, w0); Add(1, w1); Add(2, w2); Add(3, w3);
			var shading = _anyNormal ? Perturb(normal, nx, ny, nz) : normal;
			return new PbrSample(baseColor, metallic, roughness, occlusion, emissive, shading);
		}

		/// <summary>The terrain's normal turned by a tangent-space vector in its own frame: T is east projected into the surface, B = N x T.</summary>
		internal static Vec3 Perturb(Vec3 normal, double x, double y, double z) {
			var tangent = new Vec3(1, 0, 0) - normal * normal.X;
			double length = tangent.Length;
			if (!(length > 1e-9)) return normal;
			tangent *= 1 / length;
			var bitangent = new Vec3(normal.Y * tangent.Z - normal.Z * tangent.Y, normal.Z * tangent.X - normal.X * tangent.Z, normal.X * tangent.Y - normal.Y * tangent.X);
			var n = tangent * x + bitangent * y + normal * z;
			double nLength = n.Length;
			return nLength > 1e-9 && double.IsFinite(nLength) ? n * (1 / nLength) : normal;
		}

		private Vec3 BaseOf(int slot, double x, double y) {
			var material = _set.Materials[slot];
			if (_levels[slot, BaseKind] is not { } level) return material.BaseFactor;
			var (u, row) = material.Coordinate(x, y);
			var (r, g, b) = Bilinear(level, u, row);
			return new Vec3(Linear(r) * material.BaseFactor.X, Linear(g) * material.BaseFactor.Y, Linear(b) * material.BaseFactor.Z);
		}

		/// <summary>The level's stored bytes (0 to 255) at texture coordinate (<paramref name="u"/>, <paramref name="row"/>) repeats, bilinear and wrapped,
		/// texel centres at half integers, as <see cref="TerrainDetail.Sample"/> reads the legacy detail.</summary>
		internal static (double R, double G, double B) Bilinear(TextureMip level, double u, double row) {
			int width = level.Width, height = level.Height;
			u -= Math.Floor(u); row -= Math.Floor(row);
			if (!double.IsFinite(u) || !double.IsFinite(row)) { u = 0; row = 0; }
			double tx = u * width - 0.5, ty = row * height - 0.5;
			double fx = Math.Floor(tx), fy = Math.Floor(ty);
			double ax = tx - fx, ay = ty - fy;
			int x0 = Wrap((int)fx, width), x1 = Wrap((int)fx + 1, width), y0 = Wrap((int)fy, height), y1 = Wrap((int)fy + 1, height);
			var pixels = level.Pixels;
			int p00 = (y0 * width + x0) * 4, p10 = (y0 * width + x1) * 4, p01 = (y1 * width + x0) * 4, p11 = (y1 * width + x1) * 4;
			double Channel(int c) {
				double top = pixels[p00 + c] + (pixels[p10 + c] - pixels[p00 + c]) * ax;
				double bottom = pixels[p01 + c] + (pixels[p11 + c] - pixels[p01 + c]) * ax;
				return top + (bottom - top) * ay;
			}
			return (Channel(0), Channel(1), Channel(2));
		}

		private static int Wrap(int index, int size) { int m = index % size; return m < 0 ? m + size : m; }

		/// <summary><c>srgb_to_linear</c> of a filtered stored value 0 to 255.</summary>
		internal static double Linear(double stored) {
			double position = Math.Clamp(stored, 0, 255) * LinearSteps;
			int i = Math.Min((int)position, 255 * LinearSteps - 1);
			double t = position - i;
			return LinearTable[i] + (LinearTable[i + 1] - LinearTable[i]) * t;
		}

		private static double[] BuildLinear() {
			var table = new double[255 * LinearSteps + 1];
			for (int i = 0; i < table.Length; ++i) table[i] = WaterFog.SrgbToLinear(i / (255d * LinearSteps));
			return table;
		}
	}
}
