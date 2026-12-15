using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Anaximander.Tiles3D {
	/// <summary>
	/// What <see cref="Glb.Read"/> returns from a tile written by <see cref="Glb.Write"/>: float32 positions as glTF stores them (x east, y up,
	/// z south), texture coordinates, the index list of each primitive (terrain first, then water if any) and the embedded PNG.
	/// </summary>
	internal sealed class GlbContent {
		internal float[] Positions { get; init; }
		internal float[] TexCoords { get; init; }
		internal List<int[]> Primitives { get; init; }
		internal byte[] Png { get; init; }
		internal bool Unlit { get; init; }
		internal int VertexCount => Positions.Length / 3;
		/// <summary>Vertex <paramref name="index"/> in the tile's own frame: (east, north, up) in metres.</summary>
		internal (double East, double North, double Up) Point(int index) =>
			(Positions[index * 3], -(double)Positions[index * 3 + 2], Positions[index * 3 + 1]);
	}

	/// <summary>
	/// A minimal glTF 2.0 binary writer and reader for the 3D tiles (ADR 0058): one node, one mesh, one unlit material whose base colour texture is
	/// the embedded PNG drape, float32 POSITION and TEXCOORD_0, unsigned 16- or 32-bit indices. No dependency beyond the base library. The output is
	/// deterministic: the same mesh and PNG give the same bytes, which the content-addressed file names rely on.
	/// </summary>
	internal static class Glb {
		private const uint Magic = 0x46546C67; // "glTF"
		private const uint JsonChunk = 0x4E4F534A;
		private const uint BinChunk = 0x004E4942;
		/// <summary>The largest file <see cref="Read"/> accepts.</summary>
		internal const long MaxBytes = 256L * 1024 * 1024;

		/// <summary>Writes <paramref name="mesh"/> with <paramref name="png"/> as its drape.</summary>
		internal static byte[] Write(TileMesh mesh, byte[] png) {
			if (mesh == null) throw new ArgumentNullException(nameof(mesh));
			if (png == null || png.Length == 0) throw new ArgumentException("The drape PNG is required.", nameof(png));
			int count = mesh.Vertices.Count;
			if (count == 0 || mesh.Terrain.Count == 0) throw new ArgumentException("A tile needs terrain triangles.", nameof(mesh));
			bool wide = count > ushort.MaxValue;
			using var bin = new MemoryStream();
			// Positions: glTF is y up; 3D Tiles turns y up into its z up. (east, north, up) -> (east, up, -north). Doubles become float32 here only.
			var min = new[] { float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity };
			var max = new[] { float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity };
			var four = new byte[4];
			void Float(float value) { BinaryPrimitives.WriteSingleLittleEndian(four, value); bin.Write(four); }
			foreach (var v in mesh.Vertices) {
				var p = new[] { (float)v.East, (float)v.Up, (float)-v.North };
				for (int k = 0; k < 3; ++k) {
					if (!float.IsFinite(p[k])) throw new InvalidDataException("A vertex is not finite.");
					min[k] = Math.Min(min[k], p[k]); max[k] = Math.Max(max[k], p[k]);
					Float(p[k]);
				}
			}
			long positionsLength = bin.Length;
			foreach (var v in mesh.Vertices) { Float((float)v.U); Float((float)v.V); }
			long texLength = bin.Length - positionsLength;
			var indexViews = new List<(long Offset, long Length, int Count)>();
			foreach (var list in new[] { mesh.Terrain, mesh.Water }) {
				if (list.Count == 0) continue;
				long offset = bin.Length;
				foreach (int i in list) {
					if ((uint)i >= (uint)count) throw new InvalidDataException("An index is out of range.");
					if (wide) { BinaryPrimitives.WriteUInt32LittleEndian(four, (uint)i); bin.Write(four); }
					else { BinaryPrimitives.WriteUInt16LittleEndian(four, (ushort)i); bin.Write(four, 0, 2); }
				}
				indexViews.Add((offset, bin.Length - offset, list.Count));
				Pad(bin, 0);
			}
			long imageOffset = bin.Length;
			bin.Write(png);
			long imageLength = png.Length;
			Pad(bin, 0);

			using var json = new MemoryStream();
			using (var w = new Utf8JsonWriter(json)) {
				w.WriteStartObject();
				w.WriteStartObject("asset"); w.WriteString("version", "2.0"); w.WriteString("generator", "Anaximander2"); w.WriteEndObject();
				w.WriteStartArray("extensionsUsed"); w.WriteStringValue("KHR_materials_unlit"); w.WriteEndArray();
				w.WriteNumber("scene", 0);
				w.WriteStartArray("scenes"); w.WriteStartObject(); w.WriteStartArray("nodes"); w.WriteNumberValue(0); w.WriteEndArray(); w.WriteEndObject(); w.WriteEndArray();
				w.WriteStartArray("nodes"); w.WriteStartObject(); w.WriteNumber("mesh", 0); w.WriteEndObject(); w.WriteEndArray();
				w.WriteStartArray("meshes"); w.WriteStartObject(); w.WriteStartArray("primitives");
				for (int p = 0; p < indexViews.Count; ++p) {
					w.WriteStartObject();
					w.WriteStartObject("attributes"); w.WriteNumber("POSITION", 0); w.WriteNumber("TEXCOORD_0", 1); w.WriteEndObject();
					w.WriteNumber("indices", 2 + p); w.WriteNumber("material", 0); w.WriteNumber("mode", 4);
					w.WriteEndObject();
				}
				w.WriteEndArray(); w.WriteEndObject(); w.WriteEndArray();
				w.WriteStartArray("materials"); w.WriteStartObject();
				w.WriteStartObject("pbrMetallicRoughness");
				w.WriteStartObject("baseColorTexture"); w.WriteNumber("index", 0); w.WriteEndObject();
				w.WriteNumber("metallicFactor", 0); w.WriteNumber("roughnessFactor", 1);
				w.WriteEndObject();
				w.WriteBoolean("doubleSided", true);
				w.WriteStartObject("extensions"); w.WriteStartObject("KHR_materials_unlit"); w.WriteEndObject(); w.WriteEndObject();
				w.WriteEndObject(); w.WriteEndArray();
				w.WriteStartArray("textures"); w.WriteStartObject(); w.WriteNumber("sampler", 0); w.WriteNumber("source", 0); w.WriteEndObject(); w.WriteEndArray();
				// Linear, trilinear minification, clamped: the drape covers exactly the unit square.
				w.WriteStartArray("samplers"); w.WriteStartObject();
				w.WriteNumber("magFilter", 9729); w.WriteNumber("minFilter", 9987); w.WriteNumber("wrapS", 33071); w.WriteNumber("wrapT", 33071);
				w.WriteEndObject(); w.WriteEndArray();
				int imageView = 2 + indexViews.Count;
				w.WriteStartArray("images"); w.WriteStartObject(); w.WriteNumber("bufferView", imageView); w.WriteString("mimeType", "image/png"); w.WriteEndObject(); w.WriteEndArray();
				w.WriteStartArray("accessors");
				w.WriteStartObject();
				w.WriteNumber("bufferView", 0); w.WriteNumber("componentType", 5126); w.WriteNumber("count", count); w.WriteString("type", "VEC3");
				w.WriteStartArray("min"); foreach (float m in min) w.WriteNumberValue(m); w.WriteEndArray();
				w.WriteStartArray("max"); foreach (float m in max) w.WriteNumberValue(m); w.WriteEndArray();
				w.WriteEndObject();
				w.WriteStartObject(); w.WriteNumber("bufferView", 1); w.WriteNumber("componentType", 5126); w.WriteNumber("count", count); w.WriteString("type", "VEC2"); w.WriteEndObject();
				for (int p = 0; p < indexViews.Count; ++p) {
					w.WriteStartObject(); w.WriteNumber("bufferView", 2 + p); w.WriteNumber("componentType", wide ? 5125 : 5123);
					w.WriteNumber("count", indexViews[p].Count); w.WriteString("type", "SCALAR"); w.WriteEndObject();
				}
				w.WriteEndArray();
				w.WriteStartArray("bufferViews");
				void View(long offset, long length, int? target) {
					w.WriteStartObject(); w.WriteNumber("buffer", 0); w.WriteNumber("byteOffset", offset); w.WriteNumber("byteLength", length);
					if (target is int t) w.WriteNumber("target", t);
					w.WriteEndObject();
				}
				View(0, positionsLength, 34962);
				View(positionsLength, texLength, 34962);
				foreach (var view in indexViews) View(view.Offset, view.Length, 34963);
				View(imageOffset, imageLength, null);
				w.WriteEndArray();
				w.WriteStartArray("buffers"); w.WriteStartObject(); w.WriteNumber("byteLength", bin.Length); w.WriteEndObject(); w.WriteEndArray();
				w.WriteEndObject();
			}
			Pad(json, (byte)' ');

			long total = 12 + 8 + json.Length + 8 + bin.Length;
			if (total > uint.MaxValue) throw new InvalidDataException("The tile is too large for glTF binary.");
			using var output = new MemoryStream(checked((int)total));
			void U32(uint value) { BinaryPrimitives.WriteUInt32LittleEndian(four, value); output.Write(four); }
			U32(Magic); U32(2); U32((uint)total);
			U32((uint)json.Length); U32(JsonChunk); json.Position = 0; json.CopyTo(output);
			U32((uint)bin.Length); U32(BinChunk); bin.Position = 0; bin.CopyTo(output);
			return output.ToArray();
		}

		private static void Pad(Stream stream, byte value) { while (stream.Length % 4 != 0) stream.WriteByte(value); }

		/// <summary>
		/// Writes a structure content (ADR 0060): one unlit, double-sided white material, float32 POSITION, COLOR_0 as normalized unsigned bytes
		/// (VEC3, stride 4), unsigned 16- or 32-bit indices. Deterministic, as <see cref="Write(TileMesh, byte[])"/> is.
		/// </summary>
		internal static byte[] WriteStructure(Structures.StructureMesh mesh) {
			if (mesh == null) throw new ArgumentNullException(nameof(mesh));
			int count = mesh.VertexCount;
			if (count == 0 || mesh.TriangleCount == 0) throw new ArgumentException("A structure content needs triangles.", nameof(mesh));
			bool wide = count > ushort.MaxValue;
			using var bin = new MemoryStream();
			var min = new[] { float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity };
			var max = new[] { float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity };
			var four = new byte[4];
			for (int v = 0; v < count; ++v) {
				var p = new[] { (float)mesh.Positions[3 * v], (float)mesh.Positions[3 * v + 2], (float)-mesh.Positions[3 * v + 1] };
				for (int k = 0; k < 3; ++k) {
					if (!float.IsFinite(p[k])) throw new InvalidDataException("A vertex is not finite.");
					min[k] = Math.Min(min[k], p[k]); max[k] = Math.Max(max[k], p[k]);
					BinaryPrimitives.WriteSingleLittleEndian(four, p[k]); bin.Write(four);
				}
			}
			long positionsLength = bin.Length;
			for (int v = 0; v < count; ++v) { bin.Write(mesh.Colors, 3 * v, 3); bin.WriteByte(0); }
			long colorLength = bin.Length - positionsLength;
			long indexOffset = bin.Length;
			foreach (int i in mesh.Indices) {
				if ((uint)i >= (uint)count) throw new InvalidDataException("An index is out of range.");
				if (wide) { BinaryPrimitives.WriteUInt32LittleEndian(four, (uint)i); bin.Write(four); }
				else { BinaryPrimitives.WriteUInt16LittleEndian(four, (ushort)i); bin.Write(four, 0, 2); }
			}
			long indexLength = bin.Length - indexOffset;
			Pad(bin, 0);

			using var json = new MemoryStream();
			using (var w = new Utf8JsonWriter(json)) {
				w.WriteStartObject();
				w.WriteStartObject("asset"); w.WriteString("version", "2.0"); w.WriteString("generator", "Anaximander2"); w.WriteEndObject();
				w.WriteStartArray("extensionsUsed"); w.WriteStringValue("KHR_materials_unlit"); w.WriteEndArray();
				w.WriteNumber("scene", 0);
				w.WriteStartArray("scenes"); w.WriteStartObject(); w.WriteStartArray("nodes"); w.WriteNumberValue(0); w.WriteEndArray(); w.WriteEndObject(); w.WriteEndArray();
				w.WriteStartArray("nodes"); w.WriteStartObject(); w.WriteNumber("mesh", 0); w.WriteEndObject(); w.WriteEndArray();
				w.WriteStartArray("meshes"); w.WriteStartObject(); w.WriteStartArray("primitives");
				w.WriteStartObject();
				w.WriteStartObject("attributes"); w.WriteNumber("POSITION", 0); w.WriteNumber("COLOR_0", 1); w.WriteEndObject();
				w.WriteNumber("indices", 2); w.WriteNumber("material", 0); w.WriteNumber("mode", 4);
				w.WriteEndObject();
				w.WriteEndArray(); w.WriteEndObject(); w.WriteEndArray();
				w.WriteStartArray("materials"); w.WriteStartObject();
				w.WriteStartObject("pbrMetallicRoughness");
				w.WriteStartArray("baseColorFactor"); for (int k = 0; k < 4; ++k) w.WriteNumberValue(1); w.WriteEndArray();
				w.WriteNumber("metallicFactor", 0); w.WriteNumber("roughnessFactor", 1);
				w.WriteEndObject();
				w.WriteBoolean("doubleSided", true);
				w.WriteStartObject("extensions"); w.WriteStartObject("KHR_materials_unlit"); w.WriteEndObject(); w.WriteEndObject();
				w.WriteEndObject(); w.WriteEndArray();
				w.WriteStartArray("accessors");
				w.WriteStartObject();
				w.WriteNumber("bufferView", 0); w.WriteNumber("componentType", 5126); w.WriteNumber("count", count); w.WriteString("type", "VEC3");
				w.WriteStartArray("min"); foreach (float m in min) w.WriteNumberValue(m); w.WriteEndArray();
				w.WriteStartArray("max"); foreach (float m in max) w.WriteNumberValue(m); w.WriteEndArray();
				w.WriteEndObject();
				w.WriteStartObject(); w.WriteNumber("bufferView", 1); w.WriteNumber("componentType", 5121); w.WriteBoolean("normalized", true);
				w.WriteNumber("count", count); w.WriteString("type", "VEC3"); w.WriteEndObject();
				w.WriteStartObject(); w.WriteNumber("bufferView", 2); w.WriteNumber("componentType", wide ? 5125 : 5123);
				w.WriteNumber("count", mesh.Indices.Length); w.WriteString("type", "SCALAR"); w.WriteEndObject();
				w.WriteEndArray();
				w.WriteStartArray("bufferViews");
				w.WriteStartObject(); w.WriteNumber("buffer", 0); w.WriteNumber("byteOffset", 0); w.WriteNumber("byteLength", positionsLength); w.WriteNumber("target", 34962); w.WriteEndObject();
				w.WriteStartObject(); w.WriteNumber("buffer", 0); w.WriteNumber("byteOffset", positionsLength); w.WriteNumber("byteLength", colorLength);
				w.WriteNumber("byteStride", 4); w.WriteNumber("target", 34962); w.WriteEndObject();
				w.WriteStartObject(); w.WriteNumber("buffer", 0); w.WriteNumber("byteOffset", indexOffset); w.WriteNumber("byteLength", indexLength); w.WriteNumber("target", 34963); w.WriteEndObject();
				w.WriteEndArray();
				w.WriteStartArray("buffers"); w.WriteStartObject(); w.WriteNumber("byteLength", bin.Length); w.WriteEndObject(); w.WriteEndArray();
				// A coarser bake's geometric error (ADR 0060), only when there is one, so other contents keep their bytes.
				if (mesh.Error > 0) {
					if (!double.IsFinite(mesh.Error)) throw new InvalidDataException("The geometric error is not finite.");
					w.WriteStartObject("extras"); w.WriteStartObject("anaximander"); w.WriteNumber("geometricError", mesh.Error); w.WriteEndObject(); w.WriteEndObject();
				}
				w.WriteEndObject();
			}
			Pad(json, (byte)' ');
			return Frame(json, bin);
		}

		private static byte[] Frame(MemoryStream json, MemoryStream bin) {
			var four = new byte[4];
			long total = 12 + 8 + json.Length + 8 + bin.Length;
			if (total > uint.MaxValue || total > int.MaxValue) throw new InvalidDataException("The tile is too large for glTF binary.");
			using var output = new MemoryStream((int)total);
			void U32(uint value) { BinaryPrimitives.WriteUInt32LittleEndian(four, value); output.Write(four); }
			U32(Magic); U32(2); U32((uint)total);
			U32((uint)json.Length); U32(JsonChunk); json.Position = 0; json.CopyTo(output);
			U32((uint)bin.Length); U32(BinChunk); bin.Position = 0; bin.CopyTo(output);
			return output.ToArray();
		}

		/// <summary>
		/// Parses a structure content written by <see cref="WriteStructure"/>, checking every offset and index, into the tile's own frame (east,
		/// north, up). Throws <see cref="InvalidDataException"/> for anything else.
		/// </summary>
		internal static Structures.StructureMesh ReadStructure(ReadOnlySpan<byte> bytes) {
			try { return ReadStructureChecked(bytes); }
			catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException or ArgumentException
				or IndexOutOfRangeException) {
				throw new InvalidDataException("Malformed structure glTF binary.", e);
			}
		}

		private static Structures.StructureMesh ReadStructureChecked(ReadOnlySpan<byte> bytes) {
			var (root, bin, document) = Chunks(bytes);
			using var _ = document;
			var views = root.GetProperty("bufferViews");
			var accessors = root.GetProperty("accessors");
			(int Offset, int Length, int Stride) View(int index) {
				var view = views[index];
				if (view.GetProperty("buffer").GetInt32() != 0) throw new InvalidDataException("Only the BIN buffer is supported.");
				long offset = view.TryGetProperty("byteOffset", out var o) ? o.GetInt64() : 0, length = view.GetProperty("byteLength").GetInt64();
				int stride = view.TryGetProperty("byteStride", out var s) ? s.GetInt32() : 0;
				if (offset < 0 || length < 0 || offset + length > bin.Length || stride < 0) throw new InvalidDataException("A buffer view is out of range.");
				return ((int)offset, (int)length, stride);
			}
			var primitives = root.GetProperty("meshes")[0].GetProperty("primitives");
			if (primitives.GetArrayLength() != 1) throw new InvalidDataException("A structure content has one primitive.");
			var primitive = primitives[0];
			if (primitive.TryGetProperty("mode", out var mode) && mode.GetInt32() != 4) throw new InvalidDataException("Only triangles are supported.");
			var attributes = primitive.GetProperty("attributes");
			var pa = accessors[attributes.GetProperty("POSITION").GetInt32()];
			if (pa.GetProperty("componentType").GetInt32() != 5126 || pa.GetProperty("type").GetString() != "VEC3") throw new InvalidDataException("Unexpected positions.");
			int count = pa.GetProperty("count").GetInt32();
			var pv = View(pa.GetProperty("bufferView").GetInt32());
			if (count < 1 || pv.Stride is not (0 or 12) || (long)count * 12 > pv.Length) throw new InvalidDataException("Positions out of range.");
			var positions = new double[count * 3];
			for (int v = 0; v < count; ++v) {
				float e = BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(pv.Offset + v * 12)), u = BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(pv.Offset + v * 12 + 4)),
					s = BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(pv.Offset + v * 12 + 8));
				if (!float.IsFinite(e) || !float.IsFinite(u) || !float.IsFinite(s)) throw new InvalidDataException("A value is not finite.");
				positions[3 * v] = e; positions[3 * v + 1] = -(double)s; positions[3 * v + 2] = u;
			}
			var ca = accessors[attributes.GetProperty("COLOR_0").GetInt32()];
			if (ca.GetProperty("componentType").GetInt32() != 5121 || ca.GetProperty("type").GetString() != "VEC3" || ca.GetProperty("count").GetInt32() != count)
				throw new InvalidDataException("Unexpected colours.");
			var cv = View(ca.GetProperty("bufferView").GetInt32());
			int stride = cv.Stride == 0 ? 3 : cv.Stride;
			if (stride < 3 || (long)(count - 1) * stride + 3 > cv.Length) throw new InvalidDataException("Colours out of range.");
			var colors = new byte[count * 3];
			for (int v = 0; v < count; ++v) bin.AsSpan(cv.Offset + v * stride, 3).CopyTo(colors.AsSpan(3 * v));
			var ia = accessors[primitive.GetProperty("indices").GetInt32()];
			int type = ia.GetProperty("componentType").GetInt32(), indexCount = ia.GetProperty("count").GetInt32(), size = type == 5125 ? 4 : type == 5123 ? 2 : 0;
			var iv = View(ia.GetProperty("bufferView").GetInt32());
			if (size == 0 || indexCount < 3 || indexCount % 3 != 0 || (long)indexCount * size > iv.Length) throw new InvalidDataException("Bad indices.");
			var indices = new int[indexCount];
			for (int i = 0; i < indexCount; ++i) {
				uint value = size == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(bin.AsSpan(iv.Offset + i * 4)) : BinaryPrimitives.ReadUInt16LittleEndian(bin.AsSpan(iv.Offset + i * 2));
				if (value >= (uint)count) throw new InvalidDataException("An index is out of range.");
				indices[i] = (int)value;
			}
			double error = 0;
			if (root.TryGetProperty("extras", out var extras) && extras.ValueKind == JsonValueKind.Object && extras.TryGetProperty("anaximander", out var ours)
				&& ours.ValueKind == JsonValueKind.Object && ours.TryGetProperty("geometricError", out var stored)) {
				error = stored.GetDouble();
				if (!double.IsFinite(error) || error < 0) throw new InvalidDataException("Bad geometric error.");
			}
			return new Structures.StructureMesh(positions, colors, indices) { Error = error };
		}

		private static (JsonElement Root, byte[] Bin, JsonDocument Document) Chunks(ReadOnlySpan<byte> bytes) {
			if (bytes.Length < 20 || bytes.Length > MaxBytes) throw new InvalidDataException("Not a glTF binary of a usable size.");
			if (BinaryPrimitives.ReadUInt32LittleEndian(bytes) != Magic || BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]) != 2)
				throw new InvalidDataException("Not a glTF 2.0 binary.");
			if (BinaryPrimitives.ReadUInt32LittleEndian(bytes[8..]) != bytes.Length) throw new InvalidDataException("glTF length mismatch.");
			int jsonLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..]));
			if (BinaryPrimitives.ReadUInt32LittleEndian(bytes[16..]) != JsonChunk || jsonLength > bytes.Length - 20) throw new InvalidDataException("Missing JSON chunk.");
			int binStart = 20 + jsonLength;
			if (binStart + 8 > bytes.Length) throw new InvalidDataException("Missing BIN chunk.");
			int binLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes[binStart..]));
			if (BinaryPrimitives.ReadUInt32LittleEndian(bytes[(binStart + 4)..]) != BinChunk || binLength > bytes.Length - binStart - 8)
				throw new InvalidDataException("Missing BIN chunk.");
			var document = JsonDocument.Parse(bytes.Slice(20, jsonLength).ToArray());
			return (document.RootElement, bytes.Slice(binStart + 8, binLength).ToArray(), document);
		}

		/// <summary>
		/// Parses a tile written by <see cref="Write"/> (or any glTF binary of the same shape), checking every offset and index. Throws
		/// <see cref="InvalidDataException"/> for anything else.
		/// </summary>
		internal static GlbContent Read(ReadOnlySpan<byte> bytes) {
			try { return ReadChecked(bytes); }
			catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException or ArgumentException) {
				throw new InvalidDataException("Malformed glTF binary.", e);
			}
		}

		private static GlbContent ReadChecked(ReadOnlySpan<byte> bytes) {
			if (bytes.Length < 20 || bytes.Length > MaxBytes) throw new InvalidDataException("Not a glTF binary of a usable size.");
			if (BinaryPrimitives.ReadUInt32LittleEndian(bytes) != Magic || BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]) != 2)
				throw new InvalidDataException("Not a glTF 2.0 binary.");
			if (BinaryPrimitives.ReadUInt32LittleEndian(bytes[8..]) != bytes.Length) throw new InvalidDataException("glTF length mismatch.");
			int jsonLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..]));
			if (BinaryPrimitives.ReadUInt32LittleEndian(bytes[16..]) != JsonChunk || jsonLength > bytes.Length - 20) throw new InvalidDataException("Missing JSON chunk.");
			var jsonBytes = bytes.Slice(20, jsonLength);
			int binStart = 20 + jsonLength;
			if (binStart + 8 > bytes.Length) throw new InvalidDataException("Missing BIN chunk.");
			int binLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes[binStart..]));
			if (BinaryPrimitives.ReadUInt32LittleEndian(bytes[(binStart + 4)..]) != BinChunk || binLength > bytes.Length - binStart - 8)
				throw new InvalidDataException("Missing BIN chunk.");
			byte[] bin = bytes.Slice(binStart + 8, binLength).ToArray();
			using var document = JsonDocument.Parse(jsonBytes.ToArray());
			var root = document.RootElement;
			var views = root.GetProperty("bufferViews");
			var accessors = root.GetProperty("accessors");
			ReadOnlySpan<byte> View(int index, byte[] data) {
				var view = views[index];
				if (view.GetProperty("buffer").GetInt32() != 0) throw new InvalidDataException("Only the BIN buffer is supported.");
				long offset = view.TryGetProperty("byteOffset", out var o) ? o.GetInt64() : 0, length = view.GetProperty("byteLength").GetInt64();
				if (offset < 0 || length < 0 || offset + length > data.Length) throw new InvalidDataException("A buffer view is out of range.");
				return data.AsSpan((int)offset, (int)length);
			}
			float[] Floats(int accessor, string type, int components) {
				var a = accessors[accessor];
				if (a.GetProperty("componentType").GetInt32() != 5126 || a.GetProperty("type").GetString() != type) throw new InvalidDataException("Unexpected accessor.");
				int count = a.GetProperty("count").GetInt32();
				long offset = a.TryGetProperty("byteOffset", out var o) ? o.GetInt64() : 0;
				var view = View(a.GetProperty("bufferView").GetInt32(), bin);
				if (count < 0 || offset < 0 || offset + (long)count * components * 4 > view.Length) throw new InvalidDataException("An accessor is out of range.");
				var values = new float[count * components];
				for (int i = 0; i < values.Length; ++i) {
					values[i] = BinaryPrimitives.ReadSingleLittleEndian(view[(int)(offset + i * 4L)..]);
					if (!float.IsFinite(values[i])) throw new InvalidDataException("A value is not finite.");
				}
				return values;
			}
			var primitives = root.GetProperty("meshes")[0].GetProperty("primitives");
			var first = primitives[0].GetProperty("attributes");
			int positionAccessor = first.GetProperty("POSITION").GetInt32(), texAccessor = first.GetProperty("TEXCOORD_0").GetInt32();
			var positions = Floats(positionAccessor, "VEC3", 3);
			var tex = Floats(texAccessor, "VEC2", 2);
			if (tex.Length / 2 != positions.Length / 3) throw new InvalidDataException("Attribute counts differ.");
			var lists = new List<int[]>();
			foreach (var primitive in primitives.EnumerateArray()) {
				var attributes = primitive.GetProperty("attributes");
				if (attributes.GetProperty("POSITION").GetInt32() != positionAccessor || attributes.GetProperty("TEXCOORD_0").GetInt32() != texAccessor)
					throw new InvalidDataException("Primitives must share one vertex list.");
				if (primitive.TryGetProperty("mode", out var mode) && mode.GetInt32() != 4) throw new InvalidDataException("Only triangles are supported.");
				var a = accessors[primitive.GetProperty("indices").GetInt32()];
				int type = a.GetProperty("componentType").GetInt32(), count = a.GetProperty("count").GetInt32(), size = type == 5125 ? 4 : type == 5123 ? 2 : 0;
				long offset = a.TryGetProperty("byteOffset", out var o) ? o.GetInt64() : 0;
				var view = View(a.GetProperty("bufferView").GetInt32(), bin);
				if (size == 0 || count < 0 || count % 3 != 0 || offset < 0 || offset + (long)count * size > view.Length) throw new InvalidDataException("Bad indices.");
				var list = new int[count];
				for (int i = 0; i < count; ++i) {
					uint value = size == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(view[(int)(offset + i * 4L)..]) : BinaryPrimitives.ReadUInt16LittleEndian(view[(int)(offset + i * 2L)..]);
					if (value >= (uint)(positions.Length / 3)) throw new InvalidDataException("An index is out of range.");
					list[i] = (int)value;
				}
				lists.Add(list);
			}
			var image = root.GetProperty("images")[0];
			if (image.GetProperty("mimeType").GetString() != "image/png") throw new InvalidDataException("The drape must be PNG.");
			var png = View(image.GetProperty("bufferView").GetInt32(), bin).ToArray();
			bool unlit = root.GetProperty("materials")[0].TryGetProperty("extensions", out var ext) && ext.TryGetProperty("KHR_materials_unlit", out _);
			return new GlbContent { Positions = positions, TexCoords = tex, Primitives = lists, Png = png, Unlit = unlit };
		}
	}
}
