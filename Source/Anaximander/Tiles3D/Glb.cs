using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Anaximander.Tiles3D {
	/// <summary>
	/// What <see cref="Glb.Read"/> returns from a tile written by <see cref="Glb.Write"/>: float32 positions as glTF stores them (x east, y up,
	/// z south), texture coordinates, the index list of each primitive (terrain first, then water if any) and the embedded drape image (JPEG since ADR 0067; a PNG drape is still read).
	/// </summary>
	internal sealed class GlbContent {
		internal float[] Positions { get; init; }
		internal float[] TexCoords { get; init; }
		internal List<int[]> Primitives { get; init; }
		/// <summary>The drape's encoded bytes, JPEG (ADR 0067) or PNG.</summary>
		internal byte[] Image { get; init; }
		internal bool Unlit { get; init; }
		internal int VertexCount => Positions.Length / 3;
		/// <summary>Vertex <paramref name="index"/> in the tile's own frame: (east, north, up) in metres.</summary>
		internal (double East, double North, double Up) Point(int index) =>
			(Positions[index * 3], -(double)Positions[index * 3 + 2], Positions[index * 3 + 1]);
	}

	/// <summary>
	/// A minimal glTF 2.0 binary writer and reader for the 3D tiles (ADR 0058): one node, one mesh, one unlit material whose base colour texture is
	/// the embedded drape image (JPEG q85, ADR 0067), float32 POSITION and TEXCOORD_0, unsigned 16- or 32-bit indices. No dependency beyond the base library. The output is
	/// deterministic: the same mesh and drape bytes give the same bytes, which the content-addressed file names rely on.
	/// </summary>
	internal static class Glb {
		private const uint Magic = 0x46546C67; // "glTF"
		private const uint JsonChunk = 0x4E4F534A;
		private const uint BinChunk = 0x004E4942;
		/// <summary>The largest file <see cref="Read"/> accepts.</summary>
		internal const long MaxBytes = 256L * 1024 * 1024;

		/// <summary>The glTF mime type of a drape's bytes, by their signature: JPEG or PNG; anything else is refused.</summary>
		internal static string DrapeMime(byte[] image) =>
			image is { Length: > 8 } && image[0] == 0xFF && image[1] == 0xD8 && image[2] == 0xFF ? "image/jpeg"
			: image is { Length: > 8 } && image[0] == 0x89 && image[1] == 0x50 && image[2] == 0x4E && image[3] == 0x47 ? "image/png"
			: throw new InvalidDataException("The drape is neither a JPEG nor a PNG.");

		/// <summary>Writes <paramref name="mesh"/> with <paramref name="png"/> (a JPEG or PNG image) as its drape.</summary>
		internal static byte[] Write(TileMesh mesh, byte[] png) {
			if (mesh == null) throw new ArgumentNullException(nameof(mesh));
			if (png == null || png.Length == 0) throw new ArgumentException("The drape image is required.", nameof(png));
			string mime = DrapeMime(png);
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
				w.WriteStartArray("images"); w.WriteStartObject(); w.WriteNumber("bufferView", imageView); w.WriteString("mimeType", mime); w.WriteEndObject(); w.WriteEndArray();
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
		/// Writes a structure content. A textured mesh (ADR 0063, what a bake makes): float32 POSITION and TEXCOORD_0 as normalized unsigned
		/// shorts shared by one primitive per atlas page, each with its own unlit, double-sided material, texture and PNG image (8-bit RGB), one
		/// linear, trilinear, clamped sampler, unsigned 16- or 32-bit indices. A vertex-coloured mesh (ADR 0060's contents and test
		/// fixtures): one unlit, double-sided white material, COLOR_0 as normalized unsigned bytes (VEC3, stride 4). Deterministic, as
		/// <see cref="Write(TileMesh, byte[])"/> is.
		/// </summary>
		internal static byte[] WriteStructure(Structures.StructureMesh mesh) {
			if (mesh == null) throw new ArgumentNullException(nameof(mesh));
			if (mesh.Textured) return WriteTexturedStructure(mesh);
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

		/// <summary>The PNG of an atlas page: 8-bit RGB, opaque, by Skia.</summary>
		internal static byte[] EncodePage(Structures.AtlasPage page) {
			using var bitmap = new SkiaSharp.SKBitmap(new SkiaSharp.SKImageInfo(page.Width, page.Height, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Opaque));
			var pixels = new byte[page.Width * page.Height * 4];
			for (int i = 0; i < page.Width * page.Height; ++i) {
				pixels[4 * i] = page.Rgb[3 * i]; pixels[4 * i + 1] = page.Rgb[3 * i + 1]; pixels[4 * i + 2] = page.Rgb[3 * i + 2]; pixels[4 * i + 3] = 255;
			}
			System.Runtime.InteropServices.Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
			using var image = SkiaSharp.SKImage.FromBitmap(bitmap);
			using var encoded = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100) ?? throw new InvalidDataException("Skia cannot encode PNG.");
			return encoded.ToArray();
		}

		/// <summary>The largest atlas page a structure content may hold, texels on a side.</summary>
		private const int MaxPageSide = Structures.StructureAtlas.MaxPage;

		/// <summary>Decodes an atlas page written by <see cref="EncodePage"/> (any PNG up to <see cref="MaxPageSide"/> on a side) into RGB.</summary>
		private static Structures.AtlasPage DecodePage(byte[] png) {
			using var stream = new SkiaSharp.SKMemoryStream(png);
			using var codec = SkiaSharp.SKCodec.Create(stream) ?? throw new InvalidDataException("An atlas page is not an image.");
			if (codec.EncodedFormat != SkiaSharp.SKEncodedImageFormat.Png) throw new InvalidDataException("An atlas page is not a PNG.");
			int width = codec.Info.Width, height = codec.Info.Height;
			if (width < 1 || height < 1 || width > MaxPageSide || height > MaxPageSide) throw new InvalidDataException("An atlas page is too large.");
			var info = new SkiaSharp.SKImageInfo(width, height, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Unpremul);
			var pixels = new byte[width * height * 4];
			var handle = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
			try {
				if (codec.GetPixels(info, handle.AddrOfPinnedObject()) != SkiaSharp.SKCodecResult.Success) throw new InvalidDataException("An atlas page cannot be decoded.");
			}
			finally { handle.Free(); }
			var rgb = new byte[width * height * 3];
			for (int i = 0; i < width * height; ++i) { rgb[3 * i] = pixels[4 * i]; rgb[3 * i + 1] = pixels[4 * i + 1]; rgb[3 * i + 2] = pixels[4 * i + 2]; }
			return new Structures.AtlasPage(width, height, rgb);
		}

		private static byte[] WriteTexturedStructure(Structures.StructureMesh mesh) {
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
			foreach (double uv in mesh.Uvs) {
				if (!double.IsFinite(uv)) throw new InvalidDataException("A texture coordinate is not finite.");
				BinaryPrimitives.WriteUInt16LittleEndian(four, (ushort)Math.Round(Math.Clamp(uv, 0, 1) * ushort.MaxValue)); bin.Write(four, 0, 2);
			}
			long uvLength = bin.Length - positionsLength;
			Pad(bin, 0);
			var views = new List<(long Offset, long Length, int Count)>();
			int triangle = 0;
			foreach (int pageTriangles in mesh.PageTriangles) {
				long offset = bin.Length;
				for (int i = 3 * triangle; i < 3 * (triangle + pageTriangles); ++i) {
					int index = mesh.Indices[i];
					if ((uint)index >= (uint)count) throw new InvalidDataException("An index is out of range.");
					if (wide) { BinaryPrimitives.WriteUInt32LittleEndian(four, (uint)index); bin.Write(four); }
					else { BinaryPrimitives.WriteUInt16LittleEndian(four, (ushort)index); bin.Write(four, 0, 2); }
				}
				views.Add((offset, bin.Length - offset, 3 * pageTriangles));
				triangle += pageTriangles;
				Pad(bin, 0);
			}
			var images = new List<(long Offset, long Length)>();
			foreach (var page in mesh.Pages) {
				byte[] png = EncodePage(page);
				long offset = bin.Length;
				bin.Write(png);
				images.Add((offset, png.Length));
				Pad(bin, 0);
			}
			int pages = mesh.Pages.Count;

			using var json = new MemoryStream();
			using (var w = new Utf8JsonWriter(json)) {
				w.WriteStartObject();
				w.WriteStartObject("asset"); w.WriteString("version", "2.0"); w.WriteString("generator", "Anaximander2"); w.WriteEndObject();
				w.WriteStartArray("extensionsUsed"); w.WriteStringValue("KHR_materials_unlit"); w.WriteEndArray();
				w.WriteNumber("scene", 0);
				w.WriteStartArray("scenes"); w.WriteStartObject(); w.WriteStartArray("nodes"); w.WriteNumberValue(0); w.WriteEndArray(); w.WriteEndObject(); w.WriteEndArray();
				w.WriteStartArray("nodes"); w.WriteStartObject(); w.WriteNumber("mesh", 0); w.WriteEndObject(); w.WriteEndArray();
				w.WriteStartArray("meshes"); w.WriteStartObject(); w.WriteStartArray("primitives");
				for (int p = 0; p < pages; ++p) {
					w.WriteStartObject();
					w.WriteStartObject("attributes"); w.WriteNumber("POSITION", 0); w.WriteNumber("TEXCOORD_0", 1); w.WriteEndObject();
					w.WriteNumber("indices", 2 + p); w.WriteNumber("material", p); w.WriteNumber("mode", 4);
					w.WriteEndObject();
				}
				w.WriteEndArray(); w.WriteEndObject(); w.WriteEndArray();
				w.WriteStartArray("materials");
				for (int p = 0; p < pages; ++p) {
					w.WriteStartObject();
					w.WriteStartObject("pbrMetallicRoughness");
					w.WriteStartObject("baseColorTexture"); w.WriteNumber("index", p); w.WriteEndObject();
					w.WriteNumber("metallicFactor", 0); w.WriteNumber("roughnessFactor", 1);
					w.WriteEndObject();
					w.WriteBoolean("doubleSided", true);
					w.WriteStartObject("extensions"); w.WriteStartObject("KHR_materials_unlit"); w.WriteEndObject(); w.WriteEndObject();
					w.WriteEndObject();
				}
				w.WriteEndArray();
				w.WriteStartArray("textures");
				for (int p = 0; p < pages; ++p) { w.WriteStartObject(); w.WriteNumber("sampler", 0); w.WriteNumber("source", p); w.WriteEndObject(); }
				w.WriteEndArray();
				w.WriteStartArray("samplers"); w.WriteStartObject();
				w.WriteNumber("magFilter", 9729); w.WriteNumber("minFilter", 9987); w.WriteNumber("wrapS", 33071); w.WriteNumber("wrapT", 33071);
				w.WriteEndObject(); w.WriteEndArray();
				int firstImageView = 2 + pages;
				w.WriteStartArray("images");
				for (int p = 0; p < pages; ++p) { w.WriteStartObject(); w.WriteNumber("bufferView", firstImageView + p); w.WriteString("mimeType", "image/png"); w.WriteEndObject(); }
				w.WriteEndArray();
				w.WriteStartArray("accessors");
				w.WriteStartObject();
				w.WriteNumber("bufferView", 0); w.WriteNumber("componentType", 5126); w.WriteNumber("count", count); w.WriteString("type", "VEC3");
				w.WriteStartArray("min"); foreach (float m in min) w.WriteNumberValue(m); w.WriteEndArray();
				w.WriteStartArray("max"); foreach (float m in max) w.WriteNumberValue(m); w.WriteEndArray();
				w.WriteEndObject();
				w.WriteStartObject(); w.WriteNumber("bufferView", 1); w.WriteNumber("componentType", 5123); w.WriteBoolean("normalized", true);
				w.WriteNumber("count", count); w.WriteString("type", "VEC2"); w.WriteEndObject();
				for (int p = 0; p < pages; ++p) {
					w.WriteStartObject(); w.WriteNumber("bufferView", 2 + p); w.WriteNumber("componentType", wide ? 5125 : 5123);
					w.WriteNumber("count", views[p].Count); w.WriteString("type", "SCALAR"); w.WriteEndObject();
				}
				w.WriteEndArray();
				w.WriteStartArray("bufferViews");
				void View(long offset, long length, int? target) {
					w.WriteStartObject(); w.WriteNumber("buffer", 0); w.WriteNumber("byteOffset", offset); w.WriteNumber("byteLength", length);
					if (target is int t) w.WriteNumber("target", t);
					w.WriteEndObject();
				}
				View(0, positionsLength, 34962);
				View(positionsLength, uvLength, 34962);
				foreach (var view in views) View(view.Offset, view.Length, 34963);
				foreach (var image in images) View(image.Offset, image.Length, null);
				w.WriteEndArray();
				w.WriteStartArray("buffers"); w.WriteStartObject(); w.WriteNumber("byteLength", bin.Length); w.WriteEndObject(); w.WriteEndArray();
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
			if (primitives.GetArrayLength() < 1) throw new InvalidDataException("A structure content has a primitive.");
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
			double error = 0;
			if (root.TryGetProperty("extras", out var extras) && extras.ValueKind == JsonValueKind.Object && extras.TryGetProperty("anaximander", out var ours)
				&& ours.ValueKind == JsonValueKind.Object && ours.TryGetProperty("geometricError", out var stored)) {
				error = stored.GetDouble();
				if (!double.IsFinite(error) || error < 0) throw new InvalidDataException("Bad geometric error.");
			}
			int[] ReadIndices(JsonElement of) {
				var ia = accessors[of.GetProperty("indices").GetInt32()];
				int type = ia.GetProperty("componentType").GetInt32(), indexCount = ia.GetProperty("count").GetInt32(), size = type == 5125 ? 4 : type == 5123 ? 2 : 0;
				var iv = View(ia.GetProperty("bufferView").GetInt32());
				if (size == 0 || indexCount < 3 || indexCount % 3 != 0 || (long)indexCount * size > iv.Length) throw new InvalidDataException("Bad indices.");
				var read = new int[indexCount];
				for (int i = 0; i < indexCount; ++i) {
					uint value = size == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(bin.AsSpan(iv.Offset + i * 4)) : BinaryPrimitives.ReadUInt16LittleEndian(bin.AsSpan(iv.Offset + i * 2));
					if (value >= (uint)count) throw new InvalidDataException("An index is out of range.");
					read[i] = (int)value;
				}
				return read;
			}
			if (attributes.TryGetProperty("TEXCOORD_0", out var texcoord)) {
				// A textured content (ADR 0063): every primitive shares POSITION and TEXCOORD_0 and has its own page.
				int uvAccessor = texcoord.GetInt32();
				var ta = accessors[uvAccessor];
				if (ta.GetProperty("componentType").GetInt32() != 5123 || ta.GetProperty("type").GetString() != "VEC2" || ta.GetProperty("count").GetInt32() != count
					|| !(ta.TryGetProperty("normalized", out var normalized) && normalized.ValueKind == JsonValueKind.True))
					throw new InvalidDataException("Unexpected texture coordinates.");
				var tv = View(ta.GetProperty("bufferView").GetInt32());
				int uvStride = tv.Stride == 0 ? 4 : tv.Stride;
				if (uvStride < 4 || (long)(count - 1) * uvStride + 4 > tv.Length) throw new InvalidDataException("Texture coordinates out of range.");
				var uvs = new double[count * 2];
				for (int v = 0; v < count; ++v) {
					uvs[2 * v] = BinaryPrimitives.ReadUInt16LittleEndian(bin.AsSpan(tv.Offset + v * uvStride)) / (double)ushort.MaxValue;
					uvs[2 * v + 1] = BinaryPrimitives.ReadUInt16LittleEndian(bin.AsSpan(tv.Offset + v * uvStride + 2)) / (double)ushort.MaxValue;
				}
				var all = new List<int>();
				var pageTriangles = new int[primitives.GetArrayLength()];
				var pages = new List<Structures.AtlasPage>();
				for (int p = 0; p < primitives.GetArrayLength(); ++p) {
					var each = primitives[p];
					if (each.TryGetProperty("mode", out var m) && m.GetInt32() != 4) throw new InvalidDataException("Only triangles are supported.");
					var a = each.GetProperty("attributes");
					if (a.GetProperty("POSITION").GetInt32() != attributes.GetProperty("POSITION").GetInt32() || a.GetProperty("TEXCOORD_0").GetInt32() != uvAccessor)
						throw new InvalidDataException("The primitives do not share their vertices.");
					var material = root.GetProperty("materials")[each.GetProperty("material").GetInt32()];
					var texture = root.GetProperty("textures")[material.GetProperty("pbrMetallicRoughness").GetProperty("baseColorTexture").GetProperty("index").GetInt32()];
					var image = root.GetProperty("images")[texture.GetProperty("source").GetInt32()];
					var imageView = View(image.GetProperty("bufferView").GetInt32());
					pages.Add(DecodePage(bin.AsSpan(imageView.Offset, imageView.Length).ToArray()));
					var indicesOf = ReadIndices(each);
					all.AddRange(indicesOf);
					pageTriangles[p] = indicesOf.Length / 3;
				}
				return new Structures.StructureMesh(positions, all.ToArray(), uvs, pageTriangles, pages) { Error = error };
			}
			if (primitives.GetArrayLength() != 1) throw new InvalidDataException("A vertex-coloured structure content has one primitive.");
			var ca = accessors[attributes.GetProperty("COLOR_0").GetInt32()];
			if (ca.GetProperty("componentType").GetInt32() != 5121 || ca.GetProperty("type").GetString() != "VEC3" || ca.GetProperty("count").GetInt32() != count)
				throw new InvalidDataException("Unexpected colours.");
			var cv = View(ca.GetProperty("bufferView").GetInt32());
			int stride = cv.Stride == 0 ? 3 : cv.Stride;
			if (stride < 3 || (long)(count - 1) * stride + 3 > cv.Length) throw new InvalidDataException("Colours out of range.");
			var colors = new byte[count * 3];
			for (int v = 0; v < count; ++v) bin.AsSpan(cv.Offset + v * stride, 3).CopyTo(colors.AsSpan(3 * v));
			return new Structures.StructureMesh(positions, colors, ReadIndices(primitive)) { Error = error };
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
			var drape = View(image.GetProperty("bufferView").GetInt32(), bin).ToArray();
			if (image.GetProperty("mimeType").GetString() != DrapeMime(drape)) throw new InvalidDataException("The drape must be a JPEG or a PNG, as its mime type says.");
			bool unlit = root.GetProperty("materials")[0].TryGetProperty("extensions", out var ext) && ext.TryGetProperty("KHR_materials_unlit", out _);
			return new GlbContent { Positions = positions, TexCoords = tex, Primitives = lists, Image = drape, Unlit = unlit };
		}
	}
}
