using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading;
using Anaximander.Geometry;
using DataReader;
using LibreMetaverse;

namespace Anaximander.Tiles3D.Structures {
	/// <summary>
	/// The startup reuse key of a region's structure bake (ADR 0060): SHA-256 over the code versions (<see cref="CodeVersion"/>),
	/// the region's position (a moved or swapped region never matches its old record), the terrain's 256 x 256 heights and
	/// water height, and every field of every input prim row (<see cref="StructureBake.Inputs"/>), in query order. Assets are immutable by UUID, so the ids inside the texture
	/// entry, ExtraParams and Materials bytes stand for the assets' content. Each field is written with a tag and, for byte strings, a length,
	/// so no two inputs share an encoding.
	/// </summary>
	internal static class StructureInputKey {
		/// <summary>The code that decides a bake's output: the bake, the shared per-prim path and the texture processing.</summary>
		internal static readonly string CodeVersion =
			$"bake {StructureBake.BakeVersion}; geometry {StructureBake.GeometryVersion}; lighting {StructureBake.LightingVersion}; processor {TextureCache.ProcessedValuesVersion}";

		/// <summary>The tagged, length-prefixed field writer of a key (no two inputs share an encoding).</summary>
		internal sealed class Writer {
			private readonly IncrementalHash _hash;
			private readonly byte[] _eight = new byte[8];
			internal Writer(IncrementalHash hash) => _hash = hash;
			internal void Int(long value) { BinaryPrimitives.WriteInt64LittleEndian(_eight, value); _hash.AppendData(_eight); }
			internal void Double(double value) => Int(BitConverter.DoubleToInt64Bits(value));
			internal void Float(float value) => Int(BitConverter.SingleToInt32Bits(value));
			internal void Bytes(byte[] value) {
				if (value == null) { Int(-1); return; }
				Int(value.Length);
				_hash.AppendData(value);
			}
			internal void Guid(Guid value) => _hash.AppendData(value.ToByteArray());
			internal void Text(string value) => Bytes(value == null ? null : System.Text.Encoding.UTF8.GetBytes(value));
		}

		internal static string Compute(int x, int y, Func<int, int, double> height, double waterHeight, IEnumerable<Prim> prims, CancellationToken cancellationToken) =>
			Compute(CodeVersion, x, y, height, waterHeight, prims, cancellationToken);

		/// <param name="foreign">Whether a prim is another region's (ADR 0063: kept whole over a void edge only when it is the region's own); null: none is.</param>
		/// <param name="context">The bake's other inputs (ADR 0063: neighbours, lighting, the drape's), written after the prims; null for none.</param>
		internal static string Compute(string codeVersion, int x, int y, Func<int, int, double> height, double waterHeight, IEnumerable<Prim> prims,
				CancellationToken cancellationToken, Func<Prim, bool> foreign = null, Action<Writer> context = null) {
			using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
			var writer = new Writer(hash);
			void Int(long value) => writer.Int(value);
			void Double(double value) => writer.Double(value);

			hash.AppendData("anaximander-structure3d-input"u8);
			writer.Bytes(System.Text.Encoding.UTF8.GetBytes(codeVersion));
			Int(x); Int(y);
			for (int hx = 0; hx < 256; ++hx) {
				cancellationToken.ThrowIfCancellationRequested();
				for (int hy = 0; hy < 256; ++hy) Double(height(hx, hy));
			}
			Double(waterHeight);
			bool anyPbr = false;
			foreach (var prim in prims) {
				cancellationToken.ThrowIfCancellationRequested();
				WritePrim(writer, prim, foreign == null ? null : foreign(prim));
				anyPbr |= PbrFaceSet.HasAny(prim.ExtraParams);
			}
			// ADR 0083: the PBR versions are part of a key only when a PBR face is among its prims, so no other region is baked again.
			WritePbrTerms(writer, anyPbr);
			if (context != null) { Int(0x636F6E74); context(writer); } // "cont"
			return Convert.ToHexStringLower(hash.GetHashAndReset());
		}

		/// <summary>The conditional PBR terms (ADR 0083): nothing at all unless a PBR face is among the key's prims, so no other region's key changes.</summary>
		internal static void WritePbrTerms(Writer writer, bool anyPbr) {
			if (!anyPbr) return;
			writer.Text("pbr"); writer.Int(StructureBake.PbrGeometryVersion); writer.Int(StructureBake.PbrLightingVersion);
		}

		/// <summary>One row of the light query.</summary>
		internal static void WriteLight(Writer w, PrimLight light) {
			w.Guid(light.Id);
			w.Float(light.GroupPosition.X); w.Float(light.GroupPosition.Y); w.Float(light.GroupPosition.Z);
			w.Float(light.Position.X); w.Float(light.Position.Y); w.Float(light.Position.Z);
			void Rotation(Quaternion? q) { w.Int(q.HasValue ? 1 : 0); var r = q ?? default; w.Float(r.X); w.Float(r.Y); w.Float(r.Z); w.Float(r.W); }
			Rotation(light.RootRotation); Rotation(light.Rotation);
			w.Int(light.Scale.HasValue ? 1 : 0); var s = light.Scale ?? default; w.Float(s.X); w.Float(s.Y); w.Float(s.Z);
			w.Bytes(light.ExtraParams);
		}

		/// <summary>A prim's packed shape, or that it has none.</summary>
		internal static void WriteShape(Writer w, PrimShape shape) {
			if (shape is not PrimShape s) { w.Int(0); return; }
			w.Int(1);
			foreach (long field in (ReadOnlySpan<long>)[s.PCode, s.PathCurve, s.PathBegin, s.PathEnd, s.PathScaleX, s.PathScaleY, s.PathShearX, s.PathShearY,
				s.PathSkew, s.PathRadiusOffset, s.PathRevolutions, s.PathTaperX, s.PathTaperY, s.PathTwist, s.PathTwistBegin, s.ProfileCurve,
				s.ProfileBegin, s.ProfileEnd, s.ProfileHollow])
				w.Int(field);
		}

		/// <summary>One prim row of a key, as <see cref="Compute(string, int, int, Func{int, int, double}, double, IEnumerable{Prim}, CancellationToken, Func{Prim, bool}, Action{Writer})"/>
		/// writes it: a plant region's plant rows (ADR 0080) are written the same way.</summary>
		/// <param name="foreign">Whether the prim is another region's; null when the key does not say.</param>
		internal static void WritePrim(Writer w, Prim prim, bool? foreign) {
			void OptionalInt(int? value) { w.Int(value.HasValue ? 1 : 0); w.Int(value ?? 0); }
			void Vector(Vector3? value) { w.Int(value.HasValue ? 1 : 0); var v = value ?? default; w.Float(v.X); w.Float(v.Y); w.Float(v.Z); }
			void Rotation(Quaternion? value) { w.Int(value.HasValue ? 1 : 0); var q = value ?? default; w.Float(q.X); w.Float(q.Y); w.Float(q.Z); w.Float(q.W); }
			w.Int(0x7072696D); // "prim"
			w.Guid(prim.Id);
			OptionalInt(prim.PCode); OptionalInt(prim.ObjectFlags); OptionalInt(prim.State);
			Vector(prim.GroupPosition); Vector(prim.Position); Vector(prim.Scale);
			Rotation(prim.Rotation); Rotation(prim.RootRotation);
			WriteShape(w, prim.Shape);
			w.Bytes(prim.Texture); w.Bytes(prim.ExtraParams); w.Bytes(prim.Materials);
			if (foreign.HasValue) w.Int(foreign.Value ? 1 : 0);
			// A shifted prim is placed from what its own region stores (ADR 0097), which its shifted position may have rounded away.
			if (prim.FrameOffset != default) { w.Text("stored"); Vector(prim.StoredGroupPosition); }
			// ADR 0092: a mesh posed on a skeleton adds its pose. Nothing is written for any other prim, so no other region's key changes.
			if (prim.Pose is AnimeshPose { Omitted: false } pose) pose.WriteKey(w.Text, w.Int);
		}
	}
}
