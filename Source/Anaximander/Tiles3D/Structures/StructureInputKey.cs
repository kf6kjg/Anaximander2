using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading;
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
			$"bake {StructureBake.BakeVersion}; geometry {StructureBake.GeometryVersion}; lighting {StructureBake.LightingVersion}; processor {TextureCache.ProcessorVersion}";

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
			void Float(float value) => writer.Float(value);
			void Bytes(byte[] value) => writer.Bytes(value);
			void OptionalInt(int? value) { Int(value.HasValue ? 1 : 0); Int(value ?? 0); }
			void Vector(Vector3? value) { Int(value.HasValue ? 1 : 0); var v = value ?? default; Float(v.X); Float(v.Y); Float(v.Z); }
			void Rotation(Quaternion? value) { Int(value.HasValue ? 1 : 0); var q = value ?? default; Float(q.X); Float(q.Y); Float(q.Z); Float(q.W); }

			hash.AppendData("anaximander-structure3d-input"u8);
			Bytes(System.Text.Encoding.UTF8.GetBytes(codeVersion));
			Int(x); Int(y);
			for (int hx = 0; hx < 256; ++hx) {
				cancellationToken.ThrowIfCancellationRequested();
				for (int hy = 0; hy < 256; ++hy) Double(height(hx, hy));
			}
			Double(waterHeight);
			foreach (var prim in prims) {
				cancellationToken.ThrowIfCancellationRequested();
				Int(0x7072696D); // "prim"
				hash.AppendData(prim.Id.ToByteArray());
				OptionalInt(prim.PCode); OptionalInt(prim.ObjectFlags); OptionalInt(prim.State);
				Vector(prim.GroupPosition); Vector(prim.Position); Vector(prim.Scale);
				Rotation(prim.Rotation); Rotation(prim.RootRotation);
				if (prim.Shape is PrimShape s) {
					Int(1);
					foreach (long field in (ReadOnlySpan<long>)[s.PCode, s.PathCurve, s.PathBegin, s.PathEnd, s.PathScaleX, s.PathScaleY, s.PathShearX, s.PathShearY,
						s.PathSkew, s.PathRadiusOffset, s.PathRevolutions, s.PathTaperX, s.PathTaperY, s.PathTwist, s.PathTwistBegin, s.ProfileCurve,
						s.ProfileBegin, s.ProfileEnd, s.ProfileHollow])
						Int(field);
				}
				else Int(0);
				Bytes(prim.Texture); Bytes(prim.ExtraParams); Bytes(prim.Materials);
				if (foreign != null) Int(foreign(prim) ? 1 : 0);
			}
			if (context != null) { Int(0x636F6E74); context(writer); } // "cont"
			return Convert.ToHexStringLower(hash.GetHashAndReset());
		}
	}
}
