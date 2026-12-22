using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
		/// <summary>ADR 0068: the water primitive's own vertices, indices and properties (depth, lit and sun share); null in a
		/// tile without view-dependent water, whose <see cref="Primitives"/> then hold the water quad too and whose <see cref="Image"/> is the drape.
		/// With them, <see cref="Image"/> is the bed picture. <see cref="WaterImage"/> is the baked water picture of a tile written before ADR 0078; null
		/// in the current layout.</summary>
		internal float[] WaterPositions { get; init; }
		internal float[] WaterTexCoords { get; init; }
		internal int[] WaterIndices { get; init; }
		internal byte[] WaterImage { get; init; }
		/// <summary>The water's properties as the file holds them: for depth, lit share and sun share the encoded image and its channel, or no image and
		/// the value every texel has (ADR 0094). A tile written before ADR 0094 has the three in one RGBA image.</summary>
		internal (byte[] Image, int Channel, byte Value)[] Property { get; init; }

		/// <summary>The water's properties as one opaque picture: red the depth code, green the lit share, blue the bed's sun share. The caller disposes it.</summary>
		internal SkiaSharp.SKBitmap PropertyPicture() {
			if (Property == null) return null;
			// The layout before ADR 0094: the picture is the image (blue is 0 in a tile from before the sun share).
			if (ReferenceEquals(Property[0].Image, Property[1].Image))
				return SkiaSharp.SKBitmap.Decode(Property[0].Image) ?? throw new InvalidDataException("The water property image cannot be decoded.");
			int width = 0, height = 0;
			var pixels = new System.Collections.Generic.Dictionary<byte[], byte[]>(ReferenceEqualityComparer.Instance);
			byte[] Values(int property) {
				var (image, channel, value) = Property[property];
				if (image != null && !pixels.ContainsKey(image)) pixels.Add(image, Glb.DecodePng(image, ref width, ref height, "A water property image"));
				var values = new byte[width * height];
				if (image == null) Array.Fill(values, value);
				else for (int i = 0; i < values.Length; ++i) values[i] = pixels[image][4 * i + channel];
				return values;
			}
			byte[] depth = Values(0), lit = Values(1), sun = Values(2);
			return new WaterProperty(width, height, depth, lit, sun).ToPicture();
		}
		/// <summary>The depth range the property image's codes are in, as the file states it (ADR 0076 amended 2026-12-21); null where it states none:
		/// 64 m, and a saturated code then means "64 m or deeper, unknown".</summary>
		internal double? DepthRange { get; init; }
		/// <summary>The water's side panes, their own vertices; null when the tile has none.</summary>
		internal float[] PanePositions { get; init; }
		internal int[] PaneIndices { get; init; }
		/// <summary>The water's flat base colour as the file carries it (sRGB display bytes; ADR 0078): the mean of the baked water. Null in a tile of the
		/// layout before ADR 0078, which carries <see cref="WaterImage"/> instead.</summary>
		internal (byte R, byte G, byte B)? WaterColour { get; init; }
		internal bool HasWater => WaterIndices != null;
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
		/// <summary>The largest file <see cref="Read"/> and <see cref="ReadStructure"/> accept: what one array holds, which is also the largest the writer
		/// can make (glTF's own 32-bit length is twice it). Only files whose bytes match the hash in their name are read, so this guards nothing more
		/// (ADR 0091: a full-detail region may pass the 256 MiB it was).</summary>
		internal static readonly long MaxBytes = Array.MaxLength;

		/// <summary>The glTF mime type of a drape's bytes, by their signature: JPEG or PNG; anything else is refused.</summary>
		internal static string DrapeMime(byte[] image) =>
			image is { Length: > 8 } && image[0] == 0xFF && image[1] == 0xD8 && image[2] == 0xFF ? "image/jpeg"
			: image is { Length: > 8 } && image[0] == 0x89 && image[1] == 0x50 && image[2] == 0x4E && image[3] == 0x47 ? "image/png"
			: Ktx2.Is(image) ? Ktx2Mime
			: throw new InvalidDataException("The drape is neither a JPEG, a PNG nor a KTX2 picture.");

		private const string Ktx2Mime = "image/ktx2", BasisExtension = "KHR_texture_basisu", QuantizationExtension = "KHR_mesh_quantization";

		/// <summary>The extensions a file uses, and of these the ones a client cannot do without: a KTX2 picture has no other beside it, and quantized vertices are in no
		/// other form (ADR 0096).</summary>
		private static void WriteExtensions(Utf8JsonWriter w, bool metadata, bool ktx2, bool quantized) {
			w.WriteStartArray("extensionsUsed");
			w.WriteStringValue("KHR_materials_unlit");
			if (metadata) w.WriteStringValue("EXT_structural_metadata");
			if (ktx2) w.WriteStringValue(BasisExtension);
			if (quantized) w.WriteStringValue(QuantizationExtension);
			w.WriteEndArray();
			if (!ktx2 && !quantized) return;
			w.WriteStartArray("extensionsRequired");
			if (ktx2) w.WriteStringValue(BasisExtension);
			if (quantized) w.WriteStringValue(QuantizationExtension);
			w.WriteEndArray();
		}

		/// <summary>A texture: a KTX2 picture is named by its extension, as <c>KHR_texture_basisu</c> asks.</summary>
		private static void WriteTexture(Utf8JsonWriter w, int sampler, int source, bool ktx2) {
			w.WriteStartObject(); w.WriteNumber("sampler", sampler);
			if (ktx2) { w.WriteStartObject("extensions"); w.WriteStartObject(BasisExtension); }
			w.WriteNumber("source", source);
			if (ktx2) { w.WriteEndObject(); w.WriteEndObject(); }
			w.WriteEndObject();
		}

		/// <summary>The image a texture shows: its KTX2 one when it has one.</summary>
		private static int SourceOf(JsonElement texture) =>
			(texture.TryGetProperty("extensions", out var extensions) && extensions.TryGetProperty(BasisExtension, out var basis) ? basis : texture).GetProperty("source").GetInt32();

		/// <summary>The texels of a drape's or a page's file, whatever its format; the caller disposes the picture. Throws <see cref="InvalidDataException"/> when there are none.</summary>
		internal static SkiaSharp.SKBitmap DecodePicture(byte[] image) {
			if (!Ktx2.Is(image)) return SkiaSharp.SKBitmap.Decode(image) ?? throw new InvalidDataException("the drape cannot be decoded");
			var picture = DecodeKtx2(image);
			// As Skia decodes a JPEG, so that a parent treats the two alike.
			var bitmap = new SkiaSharp.SKBitmap(new SkiaSharp.SKImageInfo(picture.Width, picture.Height, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Opaque));
			var pixels = picture.Rgba;
			for (int i = 0; i < pixels.Length; i += 4) { (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]); pixels[i + 3] = 255; }
			System.Runtime.InteropServices.Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
			return bitmap;
		}

		private static RgbaPicture DecodeKtx2(byte[] image) =>
			(BasisTextures.Shared ?? throw new InvalidDataException($"a KTX2 picture needs the texture modules, which are not there ({BasisTextures.FetchHint})")).Decode(image);

		/// <summary>Writes <paramref name="mesh"/> with <paramref name="png"/> (a JPEG, PNG or KTX2 image) as its drape.</summary>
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
				WriteExtensions(w, false, mime == Ktx2Mime, false);
				w.WriteNumber("scene", 0);
				w.WriteStartArray("scenes"); w.WriteStartObject(); w.WriteStartArray("nodes"); w.WriteNumberValue(0); w.WriteEndArray(); w.WriteEndObject(); w.WriteEndArray();
				w.WriteStartArray("nodes"); w.WriteStartObject(); w.WriteNumber("mesh", 0); w.WriteEndObject(); w.WriteEndArray();
				w.WriteStartArray("meshes"); w.WriteStartObject(); w.WriteStartArray("primitives");
				for (int p = 0; p < indexViews.Count; ++p) {
					w.WriteStartObject();
					w.WriteStartObject("attributes"); w.WriteNumber("POSITION", 0); w.WriteNumber("TEXCOORD_0", 1); w.WriteEndObject();
					w.WriteNumber("indices", 2 + p); w.WriteNumber("material", p); w.WriteNumber("mode", 4);
					w.WriteEndObject();
				}
				w.WriteEndArray(); w.WriteEndObject(); w.WriteEndArray();
				// The terrain is single-sided (ADR 0070, 0072); the page's own walls under its border face outward (ADR 0077).
				// The water quad, when there is one, is seen from below too, so it is double-sided (a second material, same drape).
				w.WriteStartArray("materials");
				for (int m = 0; m < indexViews.Count; ++m) {
					w.WriteStartObject();
					w.WriteStartObject("pbrMetallicRoughness");
					w.WriteStartObject("baseColorTexture"); w.WriteNumber("index", 0); w.WriteEndObject();
					w.WriteNumber("metallicFactor", 0); w.WriteNumber("roughnessFactor", 1);
					w.WriteEndObject();
					w.WriteBoolean("doubleSided", m > 0);
					w.WriteStartObject("extensions"); w.WriteStartObject("KHR_materials_unlit"); w.WriteEndObject(); w.WriteEndObject();
					w.WriteEndObject();
				}
				w.WriteEndArray();
				w.WriteStartArray("textures"); WriteTexture(w, 0, 0, mime == Ktx2Mime); w.WriteEndArray();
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

		/// <summary>The marker attribute of the skirt primitive that tiles written before ADR 0077 and 0078 carry (ADR 0075): one float per vertex. The server no
		/// longer writes skirts (the page builds its own walls); the reader leaves such a primitive out, so tiles of the old layout still compose into parents.</summary>
		internal const string SkirtAttribute = "_ANAXSKIRT";

		/// <summary>The water primitive's marker attribute (ADR 0068): the page's shader runs only where it is present.</summary>
		internal const string WaterAttribute = "_ANAXWATER";
		/// <summary>The panes' marker attribute: readers tell the panes from the terrain by it.</summary>
		internal const string PaneAttribute = "_ANAXPANE";
		/// <summary>The water property texture's class (EXT_structural_metadata).</summary>
		internal const string WaterClass = "water";
		/// <summary>The water primitive's stated depth range (<c>extras.anaximander</c>, metres; ADR 0076 amended 2026-12-21).</summary>
		internal const string DepthRangeField = "depthRange";

		/// <summary>A colour's glTF <c>baseColorFactor</c> (linear, alpha 1) from display bytes: the page and a generic client then show the display colour.</summary>
		internal static double[] ColourFactor((byte R, byte G, byte B) colour) {
			double Linear(byte c) => Math.Round(Eep.WaterFog.SrgbToLinear(c / 255d), 6);
			return new[] { Linear(colour.R), Linear(colour.G), Linear(colour.B), 1 };
		}

		/// <summary>The display bytes of a <c>baseColorFactor</c> (the inverse of <see cref="ColourFactor"/>).</summary>
		internal static (byte R, byte G, byte B) ColourOf(IReadOnlyList<double> factor) {
			byte Display(double c) => (byte)Math.Round(Math.Clamp(Eep.WaterFog.LinearToSrgb(Math.Clamp(c, 0, 1)), 0, 1) * 255, MidpointRounding.AwayFromZero);
			return (Display(factor[0]), Display(factor[1]), Display(factor[2]));
		}

		/// <summary>An unlit, flat-coloured material (ADR 0078): <c>baseColorFactor</c> and no texture.</summary>
		private static void WriteFlatMaterial(Utf8JsonWriter w, (byte R, byte G, byte B) colour, bool doubleSided, bool blend) {
			w.WriteStartObject();
			w.WriteStartObject("pbrMetallicRoughness");
			w.WriteStartArray("baseColorFactor"); foreach (double c in ColourFactor(colour)) w.WriteNumberValue(c); w.WriteEndArray();
			w.WriteNumber("metallicFactor", 0); w.WriteNumber("roughnessFactor", 1);
			w.WriteEndObject();
			// The water blends (alpha 1 in the file), so the page's shader can lower its alpha.
			if (blend) w.WriteString("alphaMode", "BLEND");
			w.WriteBoolean("doubleSided", doubleSided);
			w.WriteStartObject("extensions"); w.WriteStartObject("KHR_materials_unlit"); w.WriteEndObject(); w.WriteEndObject();
			w.WriteEndObject();
		}

		/// <summary>
		/// Writes a tile with view-dependent water (ADR 0068; trimmed by ADR 0078). The terrain primitive (<see cref="TileMesh.Terrain"/>)
		/// shows <paramref name="bed"/>, the lit bed before any water fog (the drape itself on land), unlit and single-sided. The water primitive
		/// (<see cref="TileMesh.Water"/>, its own vertices and drape coordinates) has no picture: its material is the flat colour <paramref name="water"/>,
		/// the mean of the baked water, unlit, <c>alphaMode: BLEND</c> at alpha 1, double-sided. It carries the marker attribute <see cref="WaterAttribute"/>
		/// and an <c>EXT_structural_metadata</c> property texture of <paramref name="property"/>: <c>depth</c> (channel 0 of a grey PNG), and <c>lit</c> and
		/// <c>sun</c> (the bed's sun share, ADR 0087) together in a second image, a channel each, so that a card holds a byte a value (ADR 0094); a
		/// share that is 0 or 1 everywhere is left out of the property texture and is its class property's <c>default</c>;
		/// the page's blend reference is the colour it draws behind the water, so no <c>bed</c> property is written. The water's side panes
		/// (<see cref="TileMesh.Panes"/>), when there are any, are a third primitive with their own vertices (positions only) and the marker
		/// <see cref="PaneAttribute"/>, unlit, double-sided and opaque in the same flat colour. The property texture has its own linear, unmipmapped,
		/// clamped sampler (EXT_structural_metadata allows only nearest or linear filtering). No skirts: the page builds its own (ADR 0077).
		/// A <paramref name="depthRange"/> over 64 m, the range the depth codes are in, is stated as the water primitive's
		/// <c>extras.anaximander.depthRange</c> (ADR 0076 amended 2026-12-21); a tile no deeper states nothing and keeps the bytes it had.
		/// Deterministic, as <see cref="Write(TileMesh, byte[])"/> is.
		/// </summary>
		internal static byte[] WriteWater(TileMesh mesh, byte[] bed, (byte R, byte G, byte B) water, WaterProperty property,
				double depthRange = Eep.WaterView.DepthRange) {
			if (mesh == null) throw new ArgumentNullException(nameof(mesh));
			if (!(depthRange >= Eep.WaterView.DepthRange && depthRange <= Eep.WaterView.MaxDepthRange)) throw new ArgumentOutOfRangeException(nameof(depthRange));
			if (mesh.Terrain.Count == 0 || mesh.Water.Count == 0) throw new ArgumentException("A water tile needs terrain and water triangles.", nameof(mesh));
			string bedMime = DrapeMime(bed);
			ArgumentNullException.ThrowIfNull(property);
			// The shares' picture holds the ones that vary, lit before sun; with none there is no picture (ADR 0094).
			byte? litEverywhere = WaterProperty.Constant(property.Lit), sunEverywhere = WaterProperty.Constant(property.Sun);
			var pictures = new List<(byte[] Bytes, string Mime)> { (bed, bedMime), (WaterProperty.EncodeGrey(property.Width, property.Height, property.Depth), "image/png") };
			if (litEverywhere == null && sunEverywhere == null) pictures.Add((WaterProperty.EncodePair(property.Width, property.Height, property.Lit, property.Sun), "image/png"));
			else if (litEverywhere == null || sunEverywhere == null)
				pictures.Add((WaterProperty.EncodeGrey(property.Width, property.Height, litEverywhere == null ? property.Lit : property.Sun), "image/png"));
			bool panes = mesh.Panes.Count > 0;
			// Each primitive gets its own vertices, in the mesh's order.
			(List<TileVertex> Vertices, List<int> Indices) Split(List<int> list) {
				var used = new SortedSet<int>(list);
				var map = new Dictionary<int, int>();
				var vertices = new List<TileVertex>();
				foreach (int i in used) {
					if ((uint)i >= (uint)mesh.Vertices.Count) throw new InvalidDataException("An index is out of range.");
					map[i] = vertices.Count; vertices.Add(mesh.Vertices[i]);
				}
				return (vertices, list.ConvertAll(i => map[i]));
			}
			var parts = panes ? new[] { Split(mesh.Terrain), Split(mesh.Water), Split(mesh.Panes) } : new[] { Split(mesh.Terrain), Split(mesh.Water) };
			using var bin = new MemoryStream();
			var four = new byte[4];
			void Float(float value) { BinaryPrimitives.WriteSingleLittleEndian(four, value); bin.Write(four); }
			// Per part: positions, texture coordinates (terrain and water), marker (water and panes), indices.
			var accessors = new List<(int View, int Count, string Type, int Component, float[] Min, float[] Max)>();
			var views = new List<(long Offset, long Length, int? Target)>();
			void View(long offset, int? target) { views.Add((offset, bin.Length - offset, target)); Pad(bin, 0); }
			for (int p = 0; p < parts.Length; ++p) {
				var (vertices, indices) = parts[p];
				var min = new[] { float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity };
				var max = new[] { float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity };
				long offset = bin.Length;
				foreach (var v in vertices) {
					var position = new[] { (float)v.East, (float)v.Up, (float)-v.North };
					for (int k = 0; k < 3; ++k) {
						if (!float.IsFinite(position[k])) throw new InvalidDataException("A vertex is not finite.");
						min[k] = Math.Min(min[k], position[k]); max[k] = Math.Max(max[k], position[k]);
						Float(position[k]);
					}
				}
				View(offset, 34962);
				accessors.Add((views.Count - 1, vertices.Count, "VEC3", 5126, min, max));
				if (p <= 1) {
					offset = bin.Length;
					foreach (var v in vertices) { Float((float)v.U); Float((float)v.V); }
					View(offset, 34962);
					accessors.Add((views.Count - 1, vertices.Count, "VEC2", 5126, null, null));
				}
				if (p >= 1) {
					offset = bin.Length;
					foreach (var _ in vertices) Float(1);
					View(offset, 34962);
					accessors.Add((views.Count - 1, vertices.Count, "SCALAR", 5126, null, null));
				}
				bool wide = vertices.Count > ushort.MaxValue;
				offset = bin.Length;
				foreach (int i in indices) {
					if (wide) { BinaryPrimitives.WriteUInt32LittleEndian(four, (uint)i); bin.Write(four); }
					else { BinaryPrimitives.WriteUInt16LittleEndian(four, (ushort)i); bin.Write(four, 0, 2); }
				}
				View(offset, 34963);
				accessors.Add((views.Count - 1, indices.Count, "SCALAR", wide ? 5125 : 5123, null, null));
			}
			var images = new List<(int View, string Mime)>();
			foreach (var (bytes, mime) in pictures) {
				long offset = bin.Length;
				bin.Write(bytes);
				View(offset, null);
				images.Add((views.Count - 1, mime));
			}

			using var json = new MemoryStream();
			using (var w = new Utf8JsonWriter(json)) {
				w.WriteStartObject();
				w.WriteStartObject("asset"); w.WriteString("version", "2.0"); w.WriteString("generator", "Anaximander2"); w.WriteEndObject();
				WriteExtensions(w, true, bedMime == Ktx2Mime, false);
				w.WriteStartObject("extensions"); w.WriteStartObject("EXT_structural_metadata");
				w.WriteStartObject("schema"); w.WriteString("id", "anaximander_water");
				w.WriteStartObject("classes"); w.WriteStartObject(WaterClass); w.WriteStartObject("properties");
				void Property(string name, byte? everywhere = null) {
					w.WriteStartObject(name); w.WriteString("type", "SCALAR"); w.WriteString("componentType", "UINT8"); w.WriteBoolean("normalized", true);
					// The value of a property the property texture leaves out, in its final (normalized) form: 0 or 1.
					if (everywhere is byte value) w.WriteNumber("default", value / 255);
					w.WriteEndObject();
				}
				Property("depth"); Property("lit", litEverywhere); Property("sun", sunEverywhere);
				w.WriteEndObject(); w.WriteEndObject(); w.WriteEndObject();
				w.WriteEndObject();
				w.WriteStartArray("propertyTextures"); w.WriteStartObject(); w.WriteString("class", WaterClass); w.WriteStartObject("properties");
				void Channels(string name, int texture, params int[] channels) {
					w.WriteStartObject(name); w.WriteNumber("index", texture); w.WriteNumber("texCoord", 0);
					w.WriteStartArray("channels"); foreach (int c in channels) w.WriteNumberValue(c); w.WriteEndArray();
					w.WriteEndObject();
				}
				Channels("depth", 1, 0);
				if (litEverywhere == null) Channels("lit", 2, 0);
				if (sunEverywhere == null) Channels("sun", 2, litEverywhere == null ? 1 : 0);
				w.WriteEndObject(); w.WriteEndObject(); w.WriteEndArray();
				w.WriteEndObject(); w.WriteEndObject();
				w.WriteNumber("scene", 0);
				w.WriteStartArray("scenes"); w.WriteStartObject(); w.WriteStartArray("nodes"); w.WriteNumberValue(0); w.WriteEndArray(); w.WriteEndObject(); w.WriteEndArray();
				w.WriteStartArray("nodes"); w.WriteStartObject(); w.WriteNumber("mesh", 0); w.WriteEndObject(); w.WriteEndArray();
				w.WriteStartArray("meshes"); w.WriteStartObject(); w.WriteStartArray("primitives");
				w.WriteStartObject();
				w.WriteStartObject("attributes"); w.WriteNumber("POSITION", 0); w.WriteNumber("TEXCOORD_0", 1); w.WriteEndObject();
				w.WriteNumber("indices", 2); w.WriteNumber("material", 0); w.WriteNumber("mode", 4);
				w.WriteEndObject();
				w.WriteStartObject();
				w.WriteStartObject("attributes"); w.WriteNumber("POSITION", 3); w.WriteNumber("TEXCOORD_0", 4); w.WriteNumber(WaterAttribute, 5); w.WriteEndObject();
				w.WriteNumber("indices", 6); w.WriteNumber("material", 1); w.WriteNumber("mode", 4);
				w.WriteStartObject("extensions"); w.WriteStartObject("EXT_structural_metadata");
				w.WriteStartArray("propertyTextures"); w.WriteNumberValue(0); w.WriteEndArray();
				w.WriteEndObject(); w.WriteEndObject();
				if (depthRange > Eep.WaterView.DepthRange) {
					w.WriteStartObject("extras"); w.WriteStartObject("anaximander"); w.WriteNumber(DepthRangeField, depthRange); w.WriteEndObject(); w.WriteEndObject();
				}
				w.WriteEndObject();
				if (panes) {
					w.WriteStartObject();
					w.WriteStartObject("attributes"); w.WriteNumber("POSITION", 7); w.WriteNumber(PaneAttribute, 8); w.WriteEndObject();
					w.WriteNumber("indices", 9); w.WriteNumber("material", 2); w.WriteNumber("mode", 4);
					w.WriteEndObject();
				}
				w.WriteEndArray(); w.WriteEndObject(); w.WriteEndArray();
				w.WriteStartArray("materials");
				// The terrain (the bed picture, single-sided: ADR 0070, 0072), the water (flat, blended, seen from both sides) and its panes (flat, opaque, both sides).
				w.WriteStartObject();
				w.WriteStartObject("pbrMetallicRoughness");
				w.WriteStartObject("baseColorTexture"); w.WriteNumber("index", 0); w.WriteEndObject();
				w.WriteNumber("metallicFactor", 0); w.WriteNumber("roughnessFactor", 1);
				w.WriteEndObject();
				w.WriteBoolean("doubleSided", false);
				w.WriteStartObject("extensions"); w.WriteStartObject("KHR_materials_unlit"); w.WriteEndObject(); w.WriteEndObject();
				w.WriteEndObject();
				WriteFlatMaterial(w, water, true, true);
				if (panes) WriteFlatMaterial(w, water, true, false);
				w.WriteEndArray();
				// 0 the bed picture, mipmapped; then the property images, unmipmapped.
				w.WriteStartArray("textures");
				for (int i = 0; i < pictures.Count; ++i) WriteTexture(w, Math.Min(i, 1), i, pictures[i].Mime == Ktx2Mime);
				w.WriteEndArray();
				w.WriteStartArray("samplers");
				w.WriteStartObject();
				w.WriteNumber("magFilter", 9729); w.WriteNumber("minFilter", 9987); w.WriteNumber("wrapS", 33071); w.WriteNumber("wrapT", 33071);
				w.WriteEndObject();
				w.WriteStartObject();
				w.WriteNumber("magFilter", 9729); w.WriteNumber("minFilter", 9729); w.WriteNumber("wrapS", 33071); w.WriteNumber("wrapT", 33071);
				w.WriteEndObject();
				w.WriteEndArray();
				w.WriteStartArray("images");
				foreach (var (view, mime) in images) { w.WriteStartObject(); w.WriteNumber("bufferView", view); w.WriteString("mimeType", mime); w.WriteEndObject(); }
				w.WriteEndArray();
				w.WriteStartArray("accessors");
				foreach (var a in accessors) {
					w.WriteStartObject();
					w.WriteNumber("bufferView", a.View); w.WriteNumber("componentType", a.Component); w.WriteNumber("count", a.Count); w.WriteString("type", a.Type);
					if (a.Min != null) {
						w.WriteStartArray("min"); foreach (float m in a.Min) w.WriteNumberValue(m); w.WriteEndArray();
						w.WriteStartArray("max"); foreach (float m in a.Max) w.WriteNumberValue(m); w.WriteEndArray();
					}
					w.WriteEndObject();
				}
				w.WriteEndArray();
				w.WriteStartArray("bufferViews");
				foreach (var (offset, length, target) in views) {
					w.WriteStartObject(); w.WriteNumber("buffer", 0); w.WriteNumber("byteOffset", offset); w.WriteNumber("byteLength", length);
					if (target is int t) w.WriteNumber("target", t);
					w.WriteEndObject();
				}
				w.WriteEndArray();
				w.WriteStartArray("buffers"); w.WriteStartObject(); w.WriteNumber("byteLength", bin.Length); w.WriteEndObject(); w.WriteEndArray();
				w.WriteEndObject();
			}
			Pad(json, (byte)' ');
			return Frame(json, bin);
		}

		/// <summary>
		/// Writes the plain ocean tile (ADR 0078): one primitive of flat rectangles at the ocean's height, positions only, one unlit, opaque,
		/// double-sided material of the single colour <paramref name="colour"/> (<c>baseColorFactor</c>): no texture, no marker attribute and no extension
		/// beyond <c>KHR_materials_unlit</c>, so any 3D Tiles client draws it as it is. Deterministic, as <see cref="Write(TileMesh, byte[])"/> is.
		/// </summary>
		internal static byte[] WritePlainOcean(OceanMesh mesh, (byte R, byte G, byte B) colour) {
			if (mesh == null) throw new ArgumentNullException(nameof(mesh));
			if (mesh.Indices.Count == 0) throw new ArgumentException("An ocean tile needs triangles.", nameof(mesh));
			int count = mesh.Vertices.Count;
			bool wide = count > ushort.MaxValue;
			using var bin = new MemoryStream();
			var four = new byte[4];
			void Float(float value) { BinaryPrimitives.WriteSingleLittleEndian(four, value); bin.Write(four); }
			var min = new[] { float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity };
			var max = new[] { float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity };
			foreach (var (east, north) in mesh.Vertices) {
				var position = new[] { (float)east, (float)OceanMesh.Height, (float)-north };
				for (int k = 0; k < 3; ++k) {
					if (!float.IsFinite(position[k])) throw new InvalidDataException("A vertex is not finite.");
					min[k] = Math.Min(min[k], position[k]); max[k] = Math.Max(max[k], position[k]);
					Float(position[k]);
				}
			}
			long positionsLength = bin.Length;
			foreach (int i in mesh.Indices) {
				if ((uint)i >= (uint)count) throw new InvalidDataException("An index is out of range.");
				if (wide) { BinaryPrimitives.WriteUInt32LittleEndian(four, (uint)i); bin.Write(four); }
				else { BinaryPrimitives.WriteUInt16LittleEndian(four, (ushort)i); bin.Write(four, 0, 2); }
			}
			long indicesLength = bin.Length - positionsLength;
			Pad(bin, 0);

			using var json = new MemoryStream();
			using (var w = new Utf8JsonWriter(json)) {
				w.WriteStartObject();
				w.WriteStartObject("asset"); w.WriteString("version", "2.0"); w.WriteString("generator", "Anaximander2"); w.WriteEndObject();
				w.WriteStartArray("extensionsUsed"); w.WriteStringValue("KHR_materials_unlit"); w.WriteEndArray();
				w.WriteNumber("scene", 0);
				w.WriteStartArray("scenes"); w.WriteStartObject(); w.WriteStartArray("nodes"); w.WriteNumberValue(0); w.WriteEndArray(); w.WriteEndObject(); w.WriteEndArray();
				w.WriteStartArray("nodes"); w.WriteStartObject(); w.WriteNumber("mesh", 0); w.WriteEndObject(); w.WriteEndArray();
				w.WriteStartArray("meshes"); w.WriteStartObject(); w.WriteStartArray("primitives"); w.WriteStartObject();
				w.WriteStartObject("attributes"); w.WriteNumber("POSITION", 0); w.WriteEndObject();
				w.WriteNumber("indices", 1); w.WriteNumber("material", 0); w.WriteNumber("mode", 4);
				w.WriteEndObject(); w.WriteEndArray(); w.WriteEndObject(); w.WriteEndArray();
				w.WriteStartArray("materials"); WriteFlatMaterial(w, colour, true, false); w.WriteEndArray();
				w.WriteStartArray("accessors");
				w.WriteStartObject();
				w.WriteNumber("bufferView", 0); w.WriteNumber("componentType", 5126); w.WriteNumber("count", count); w.WriteString("type", "VEC3");
				w.WriteStartArray("min"); foreach (float m in min) w.WriteNumberValue(m); w.WriteEndArray();
				w.WriteStartArray("max"); foreach (float m in max) w.WriteNumberValue(m); w.WriteEndArray();
				w.WriteEndObject();
				w.WriteStartObject();
				w.WriteNumber("bufferView", 1); w.WriteNumber("componentType", wide ? 5125 : 5123); w.WriteNumber("count", mesh.Indices.Count); w.WriteString("type", "SCALAR");
				w.WriteEndObject();
				w.WriteEndArray();
				w.WriteStartArray("bufferViews");
				w.WriteStartObject(); w.WriteNumber("buffer", 0); w.WriteNumber("byteOffset", 0); w.WriteNumber("byteLength", positionsLength); w.WriteNumber("target", 34962); w.WriteEndObject();
				w.WriteStartObject(); w.WriteNumber("buffer", 0); w.WriteNumber("byteOffset", positionsLength); w.WriteNumber("byteLength", indicesLength); w.WriteNumber("target", 34963); w.WriteEndObject();
				w.WriteEndArray();
				w.WriteStartArray("buffers"); w.WriteStartObject(); w.WriteNumber("byteLength", bin.Length); w.WriteEndObject(); w.WriteEndArray();
				w.WriteEndObject();
			}
			Pad(json, (byte)' ');
			return Frame(json, bin);
		}

		/// <summary>
		/// Writes a structure content. A textured mesh (ADR 0063, what a bake makes) as <see cref="Structures.StructureLattice.Cut"/> cuts it (ADR 0096): a node for each
		/// box, whose scale is the lattice's step and whose translation is the box's corner, and a primitive for each part, with its own vertices, POSITION as unsigned
		/// shorts and TEXCOORD_0 as normalized ones, 16-bit indices, and the unlit, double-sided material of its atlas page: one KTX2 or PNG image and one linear,
		/// trilinear, clamped sampler. A vertex-coloured mesh (ADR 0060, its contents and test
		/// fixtures): one unlit, double-sided white material, COLOR_0 as normalized unsigned bytes (VEC3, stride 4). Deterministic, as
		/// <see cref="Write(TileMesh, byte[])"/> is.
		/// </summary>
		/// <param name="textures">Makes the pages KTX2 pictures (ADR 0096); null for PNG ones.</param>
		internal static byte[] WriteStructure(Structures.StructureMesh mesh, BasisTextures textures = null, System.Threading.CancellationToken cancellationToken = default) {
			if (mesh == null) throw new ArgumentNullException(nameof(mesh));
			if (mesh.Textured) return WriteTexturedStructure(mesh, textures, cancellationToken);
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

		/// <summary>The PNG of an atlas page's sun share (ADR 0087): 8-bit grey, one value a texel, by Skia.</summary>
		internal static byte[] EncodeSun(Structures.AtlasPage page) => WaterProperty.EncodeGrey(page.Width, page.Height, page.Sun);

		/// <summary>Decodes a sun share PNG written by <see cref="EncodeSun"/> (the red channel of any PNG of the page's size), or throws.</summary>
		private static byte[] DecodeSun(byte[] png, int width, int height) {
			var pixels = DecodePng(png, ref width, ref height, "A sun share page");
			var sun = new byte[width * height];
			for (int i = 0; i < sun.Length; ++i) sun[i] = pixels[4 * i];
			return sun;
		}

		/// <summary>Decodes a PNG of <paramref name="width"/> x <paramref name="height"/> (of any size, which they receive, when 0) into RGBA bytes, or throws.</summary>
		internal static byte[] DecodePng(byte[] png, ref int width, ref int height, string what) {
			using var stream = new SkiaSharp.SKMemoryStream(png);
			using var codec = SkiaSharp.SKCodec.Create(stream) ?? throw new InvalidDataException($"{what} is not an image.");
			if (codec.EncodedFormat != SkiaSharp.SKEncodedImageFormat.Png) throw new InvalidDataException($"{what} is not a PNG.");
			if (width == 0) (width, height) = (codec.Info.Width, codec.Info.Height);
			if (codec.Info.Width != width || codec.Info.Height != height) throw new InvalidDataException($"{what} is not the size of the one it belongs to.");
			var info = new SkiaSharp.SKImageInfo(width, height, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Unpremul);
			var pixels = new byte[checked(width * height * 4)];
			var handle = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
			try {
				if (codec.GetPixels(info, handle.AddrOfPinnedObject()) != SkiaSharp.SKCodecResult.Success) throw new InvalidDataException($"{what} cannot be decoded.");
			}
			finally { handle.Free(); }
			return pixels;
		}

		/// <summary>The class of a structure content's sun share property texture (EXT_structural_metadata).</summary>
		internal const string StructureClass = "structure";

		/// <summary>The largest atlas page a structure content may hold, texels on a side.</summary>
		private const int MaxPageSide = Structures.StructureAtlas.MaxPage;

		/// <summary>Decodes an atlas page (KTX2, or any PNG up to <see cref="MaxPageSide"/> on a side) into RGB.</summary>
		private static Structures.AtlasPage DecodePage(byte[] png) {
			if (Ktx2.Is(png)) {
				var (across, down) = Ktx2.Size(png);
				if (across > MaxPageSide || down > MaxPageSide) throw new InvalidDataException("An atlas page is too large.");
				var picture = DecodeKtx2(png);
				var texels = new byte[across * down * 3];
				for (int i = 0; i < across * down; ++i) { texels[3 * i] = picture.Rgba[4 * i]; texels[3 * i + 1] = picture.Rgba[4 * i + 1]; texels[3 * i + 2] = picture.Rgba[4 * i + 2]; }
				return new Structures.AtlasPage(across, down, texels);
			}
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

		/// <summary>The atlas pages encoded at once: enough to keep every processor busy, and no more pictures in memory than that takes.</summary>
		private const int PagesAtOnce = 8;

		/// <summary>The pages' pictures: KTX2 by <paramref name="textures"/>, PNG without it.</summary>
		private static List<byte[]> EncodePages(IReadOnlyList<Structures.AtlasPage> pages, BasisTextures textures, System.Threading.CancellationToken cancellationToken) {
			var files = new List<byte[]>();
			if (textures == null || pages.Any(page => !BasisTextures.Fits(page.Width, page.Height))) {
				foreach (var page in pages) { cancellationToken.ThrowIfCancellationRequested(); files.Add(EncodePage(page)); }
				return files;
			}
			foreach (var some in pages.Chunk(PagesAtOnce))
				files.AddRange(textures.Encode(Array.ConvertAll(some, page => {
					var rgba = new byte[page.Width * page.Height * 4];
					for (int i = 0; i < page.Width * page.Height; ++i) {
						rgba[4 * i] = page.Rgb[3 * i]; rgba[4 * i + 1] = page.Rgb[3 * i + 1]; rgba[4 * i + 2] = page.Rgb[3 * i + 2]; rgba[4 * i + 3] = 255;
					}
					return new RgbaPicture(page.Width, page.Height, rgba);
				}), PictureKind.StructurePage, cancellationToken));
			return files;
		}

		private static byte[] WriteTexturedStructure(Structures.StructureMesh mesh, BasisTextures textures, System.Threading.CancellationToken cancellationToken) {
			if (mesh.VertexCount == 0 || mesh.TriangleCount == 0) throw new ArgumentException("A structure content needs triangles.", nameof(mesh));
			// A bake's mesh is on its tile's lattice; one made by hand is put on a region tile's.
			if (mesh.Step == 0) mesh = Structures.StructureLattice.Snap(mesh, Structures.StructureLattice.Step(1));
			foreach (double uv in mesh.Uvs) if (!double.IsFinite(uv)) throw new InvalidDataException("A texture coordinate is not finite.");
			var boxes = Structures.StructureLattice.Cut(mesh);
			using var bin = new MemoryStream();
			var four = new byte[4];
			void U16(int value) { BinaryPrimitives.WriteUInt16LittleEndian(four, (ushort)value); bin.Write(four, 0, 2); }
			// Each part has three accessors, in this order: positions (with their bounds in steps), texture coordinates, indices.
			var views = new List<(long Offset, long Length, int Stride, int? Target)>();
			var parts = new List<(Structures.StructureLattice.Part Part, int[] Min, int[] Max)>();
			foreach (var box in boxes)
				foreach (var part in box.Parts) {
					cancellationToken.ThrowIfCancellationRequested();
					int[] min = [ushort.MaxValue, ushort.MaxValue, ushort.MaxValue], max = [0, 0, 0];
					long offset = bin.Length;
					var p = new int[3];
					foreach (int v in part.Vertices) {
						// glTF is y up: (east, up, -north) from the box's corner, which is its northern edge there.
						p[0] = (int)(mesh.Positions[3 * v] / mesh.Step) - box.Low[0];
						p[1] = (int)(mesh.Positions[3 * v + 2] / mesh.Step) - box.Low[2];
						p[2] = box.High[1] - (int)(mesh.Positions[3 * v + 1] / mesh.Step);
						for (int k = 0; k < 3; ++k) { min[k] = Math.Min(min[k], p[k]); max[k] = Math.Max(max[k], p[k]); U16(p[k]); }
						U16(0); // a vertex starts at a multiple of four
					}
					views.Add((offset, bin.Length - offset, 8, 34962));
					offset = bin.Length;
					foreach (int v in part.Vertices)
						for (int k = 0; k < 2; ++k) U16((int)Math.Round(Math.Clamp(mesh.Uvs[2 * v + k], 0, 1) * ushort.MaxValue));
					views.Add((offset, bin.Length - offset, 0, 34962));
					offset = bin.Length;
					foreach (ushort index in part.Indices) U16(index);
					views.Add((offset, bin.Length - offset, 0, 34963));
					Pad(bin, 0);
					parts.Add((part, min, max));
				}
			int pages = mesh.Pages.Count, firstImageView = views.Count;
			var pictures = EncodePages(mesh.Pages, textures, cancellationToken);
			bool ktx2 = Ktx2.Is(pictures[0]);
			void Image(byte[] image) { long offset = bin.Length; bin.Write(image); views.Add((offset, image.Length, 0, null)); Pad(bin, 0); }
			foreach (byte[] picture in pictures) Image(picture);
			// The sun share of a page that has texels under water (ADR 0087): a grey PNG beside the page's own, named by a property texture.
			var sunPages = new List<int>();
			for (int p = 0; p < pages; ++p) if (mesh.Pages[p].Sun != null) { sunPages.Add(p); Image(EncodeSun(mesh.Pages[p])); }
			int sunCount = sunPages.Count;

			using var json = new MemoryStream();
			using (var w = new Utf8JsonWriter(json)) {
				w.WriteStartObject();
				w.WriteStartObject("asset"); w.WriteString("version", "2.0"); w.WriteString("generator", "Anaximander2"); w.WriteEndObject();
				WriteExtensions(w, sunCount > 0, ktx2, true);
				if (sunCount > 0) {
					// The sun share property textures: one per page that has one, `sun` in the grey PNG's channel 0 (the water's own class's `sun` is
					// channel 2 of its RGBA property image, ADR 0068).
					w.WriteStartObject("extensions"); w.WriteStartObject("EXT_structural_metadata");
					w.WriteStartObject("schema"); w.WriteString("id", "anaximander_structure");
					w.WriteStartObject("classes"); w.WriteStartObject(StructureClass); w.WriteStartObject("properties");
					w.WriteStartObject("sun"); w.WriteString("type", "SCALAR"); w.WriteString("componentType", "UINT8"); w.WriteBoolean("normalized", true); w.WriteEndObject();
					w.WriteEndObject(); w.WriteEndObject(); w.WriteEndObject(); w.WriteEndObject();
					w.WriteStartArray("propertyTextures");
					for (int k = 0; k < sunCount; ++k) {
						w.WriteStartObject(); w.WriteString("class", StructureClass); w.WriteStartObject("properties");
						w.WriteStartObject("sun"); w.WriteNumber("index", pages + k); w.WriteNumber("texCoord", 0);
						w.WriteStartArray("channels"); w.WriteNumberValue(0); w.WriteEndArray(); w.WriteEndObject();
						w.WriteEndObject(); w.WriteEndObject();
					}
					w.WriteEndArray();
					w.WriteEndObject(); w.WriteEndObject();
				}
				w.WriteNumber("scene", 0);
				w.WriteStartArray("scenes"); w.WriteStartObject(); w.WriteStartArray("nodes");
				for (int b = 0; b < boxes.Count; ++b) w.WriteNumberValue(b);
				w.WriteEndArray(); w.WriteEndObject(); w.WriteEndArray();
				w.WriteStartArray("nodes");
				for (int b = 0; b < boxes.Count; ++b) {
					w.WriteStartObject(); w.WriteNumber("mesh", b);
					w.WriteStartArray("translation");
					w.WriteNumberValue(boxes[b].Low[0] * mesh.Step); w.WriteNumberValue(boxes[b].Low[2] * mesh.Step); w.WriteNumberValue(-boxes[b].High[1] * mesh.Step);
					w.WriteEndArray();
					w.WriteStartArray("scale"); for (int k = 0; k < 3; ++k) w.WriteNumberValue(mesh.Step); w.WriteEndArray();
					w.WriteEndObject();
				}
				w.WriteEndArray();
				w.WriteStartArray("meshes");
				int at = 0;
				foreach (var box in boxes) {
					w.WriteStartObject(); w.WriteStartArray("primitives");
					foreach (var part in box.Parts) {
						w.WriteStartObject();
						w.WriteStartObject("attributes"); w.WriteNumber("POSITION", at); w.WriteNumber("TEXCOORD_0", at + 1); w.WriteEndObject();
						w.WriteNumber("indices", at + 2); w.WriteNumber("material", part.Page); w.WriteNumber("mode", 4);
						int sunIndex = sunPages.IndexOf(part.Page);
						if (sunIndex >= 0) {
							w.WriteStartObject("extensions"); w.WriteStartObject("EXT_structural_metadata");
							w.WriteStartArray("propertyTextures"); w.WriteNumberValue(sunIndex); w.WriteEndArray();
							w.WriteEndObject(); w.WriteEndObject();
						}
						w.WriteEndObject();
						at += 3;
					}
					w.WriteEndArray(); w.WriteEndObject();
				}
				w.WriteEndArray();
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
				for (int p = 0; p < pages; ++p) WriteTexture(w, 0, p, ktx2);
				// A property texture's sampler is linear and unmipmapped, clamped (EXT_structural_metadata allows nothing else); the page mips it as it loads.
				for (int k = 0; k < sunCount; ++k) WriteTexture(w, 1, pages + k, false);
				w.WriteEndArray();
				w.WriteStartArray("samplers"); w.WriteStartObject();
				w.WriteNumber("magFilter", 9729); w.WriteNumber("minFilter", 9987); w.WriteNumber("wrapS", 33071); w.WriteNumber("wrapT", 33071);
				w.WriteEndObject();
				if (sunCount > 0) { w.WriteStartObject(); w.WriteNumber("magFilter", 9729); w.WriteNumber("minFilter", 9729); w.WriteNumber("wrapS", 33071); w.WriteNumber("wrapT", 33071); w.WriteEndObject(); }
				w.WriteEndArray();
				w.WriteStartArray("images");
				for (int p = 0; p < pages + sunCount; ++p) {
					w.WriteStartObject(); w.WriteNumber("bufferView", firstImageView + p); w.WriteString("mimeType", p < pages && ktx2 ? Ktx2Mime : "image/png"); w.WriteEndObject();
				}
				w.WriteEndArray();
				w.WriteStartArray("accessors");
				for (int i = 0; i < parts.Count; ++i) {
					var (part, min, max) = parts[i];
					w.WriteStartObject();
					w.WriteNumber("bufferView", 3 * i); w.WriteNumber("componentType", 5123); w.WriteNumber("count", part.Vertices.Count); w.WriteString("type", "VEC3");
					w.WriteStartArray("min"); foreach (int m in min) w.WriteNumberValue(m); w.WriteEndArray();
					w.WriteStartArray("max"); foreach (int m in max) w.WriteNumberValue(m); w.WriteEndArray();
					w.WriteEndObject();
					w.WriteStartObject(); w.WriteNumber("bufferView", 3 * i + 1); w.WriteNumber("componentType", 5123); w.WriteBoolean("normalized", true);
					w.WriteNumber("count", part.Vertices.Count); w.WriteString("type", "VEC2"); w.WriteEndObject();
					w.WriteStartObject(); w.WriteNumber("bufferView", 3 * i + 2); w.WriteNumber("componentType", 5123);
					w.WriteNumber("count", part.Indices.Count); w.WriteString("type", "SCALAR"); w.WriteEndObject();
				}
				w.WriteEndArray();
				w.WriteStartArray("bufferViews");
				foreach (var (offset, length, stride, target) in views) {
					w.WriteStartObject(); w.WriteNumber("buffer", 0); w.WriteNumber("byteOffset", offset); w.WriteNumber("byteLength", length);
					if (stride > 0) w.WriteNumber("byteStride", stride);
					if (target is int t) w.WriteNumber("target", t);
					w.WriteEndObject();
				}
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

		internal static byte[] Frame(MemoryStream json, MemoryStream bin) {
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
			using var owned = document;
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
			// The vertices of a POSITION accessor in the tile's frame: float32 (a file from before ADR 0096), or unsigned shorts on the lattice `node` states.
			double step = 0;
			double[] Positions(int accessor, JsonElement node) {
				var pa = accessors[accessor];
				int type = pa.GetProperty("componentType").GetInt32(), number = pa.GetProperty("count").GetInt32();
				if (pa.GetProperty("type").GetString() != "VEC3" || type is not (5126 or 5123)) throw new InvalidDataException("Unexpected positions.");
				if (node.TryGetProperty("matrix", out _) || node.TryGetProperty("rotation", out _)) throw new InvalidDataException("Unexpected node transform.");
				var pv = View(pa.GetProperty("bufferView").GetInt32());
				int width = type == 5126 ? 12 : 6, stride = pv.Stride == 0 ? width : pv.Stride;
				if (number < 1 || stride < width || (long)(number - 1) * stride + width > pv.Length) throw new InvalidDataException("Positions out of range.");
				var found = new double[checked(number * 3)];
				if (type == 5126) {
					if (node.TryGetProperty("scale", out _) || node.TryGetProperty("translation", out _) || step != 0) throw new InvalidDataException("Unexpected node transform.");
					for (int v = 0; v < number; ++v) {
						var at = bin.AsSpan(pv.Offset + v * stride);
						float e = BinaryPrimitives.ReadSingleLittleEndian(at), u = BinaryPrimitives.ReadSingleLittleEndian(at[4..]), s = BinaryPrimitives.ReadSingleLittleEndian(at[8..]);
						if (!float.IsFinite(e) || !float.IsFinite(u) || !float.IsFinite(s)) throw new InvalidDataException("A value is not finite.");
						found[3 * v] = e; found[3 * v + 1] = -(double)s; found[3 * v + 2] = u;
					}
					return found;
				}
				double[] Three(string name) {
					var values = node.GetProperty(name);
					if (values.GetArrayLength() != 3) throw new InvalidDataException("Unexpected node transform.");
					return [values[0].GetDouble(), values[1].GetDouble(), values[2].GetDouble()];
				}
				double[] scale = Three("scale"), corner = Three("translation");
				if (!(scale[0] is > 0 and < 1e6) || scale[1] != scale[0] || scale[2] != scale[0] || step != 0 && step != scale[0]
						|| corner.Any(c => !(Math.Abs(c / scale[0]) <= 1 << 30) || c / scale[0] != Math.Floor(c / scale[0]))) throw new InvalidDataException("The vertices are on no lattice.");
				step = scale[0];
				for (int v = 0; v < number; ++v) {
					var at = bin.AsSpan(pv.Offset + v * stride);
					found[3 * v] = corner[0] + step * BinaryPrimitives.ReadUInt16LittleEndian(at);
					found[3 * v + 1] = -(corner[2] + step * BinaryPrimitives.ReadUInt16LittleEndian(at[4..]));
					found[3 * v + 2] = corner[1] + step * BinaryPrimitives.ReadUInt16LittleEndian(at[2..]);
				}
				return found;
			}
			double error = 0;
			if (root.TryGetProperty("extras", out var extras) && extras.ValueKind == JsonValueKind.Object && extras.TryGetProperty("anaximander", out var ours)
				&& ours.ValueKind == JsonValueKind.Object && ours.TryGetProperty("geometricError", out var stored)) {
				error = stored.GetDouble();
				if (!double.IsFinite(error) || error < 0) throw new InvalidDataException("Bad geometric error.");
			}
			int[] ReadIndices(JsonElement of, int count) {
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
			if (attributes.TryGetProperty("TEXCOORD_0", out _)) {
				// A textured content (ADR 0063): each atlas page is a material, and each primitive a part of a page's triangles. A file from before ADR 0096 has one node and
				// one primitive a page, which share their vertices; now each has its own (Structures.StructureLattice).
				var materials = root.GetProperty("materials");
				int pageCount = materials.GetArrayLength();
				var positions = new List<double[]>();
				var uvs = new List<double[]>();
				var bases = new Dictionary<(int Node, int Position, int Uv), int>();
				var indicesOf = new List<int>[pageCount];
				var sunOf = new JsonElement?[pageCount];
				int vertices = 0, nodeIndex = -1;
				foreach (var node in root.GetProperty("nodes").EnumerateArray()) {
					++nodeIndex;
					foreach (var each in root.GetProperty("meshes")[node.GetProperty("mesh").GetInt32()].GetProperty("primitives").EnumerateArray()) {
						if (each.TryGetProperty("mode", out var m) && m.GetInt32() != 4) throw new InvalidDataException("Only triangles are supported.");
						var a = each.GetProperty("attributes");
						var key = (nodeIndex, a.GetProperty("POSITION").GetInt32(), a.GetProperty("TEXCOORD_0").GetInt32());
						var ta = accessors[key.Item3];
						int count = ta.GetProperty("count").GetInt32();
						if (!bases.TryGetValue(key, out int first)) {
							if (ta.GetProperty("componentType").GetInt32() != 5123 || ta.GetProperty("type").GetString() != "VEC2"
								|| !(ta.TryGetProperty("normalized", out var normalized) && normalized.ValueKind == JsonValueKind.True))
								throw new InvalidDataException("Unexpected texture coordinates.");
							var tv = View(ta.GetProperty("bufferView").GetInt32());
							int uvStride = tv.Stride == 0 ? 4 : tv.Stride;
							if (count < 1 || uvStride < 4 || (long)(count - 1) * uvStride + 4 > tv.Length) throw new InvalidDataException("Texture coordinates out of range.");
							var read = new double[count * 2];
							for (int v = 0; v < count; ++v) {
								read[2 * v] = BinaryPrimitives.ReadUInt16LittleEndian(bin.AsSpan(tv.Offset + v * uvStride)) / (double)ushort.MaxValue;
								read[2 * v + 1] = BinaryPrimitives.ReadUInt16LittleEndian(bin.AsSpan(tv.Offset + v * uvStride + 2)) / (double)ushort.MaxValue;
							}
							var points = Positions(key.Item2, node);
							if (points.Length != 3 * count) throw new InvalidDataException("Attribute counts differ.");
							bases.Add(key, first = vertices);
							vertices = checked(vertices + count);
							positions.Add(points);
							uvs.Add(read);
						}
						int page = each.GetProperty("material").GetInt32();
						if (page < 0 || page >= pageCount) throw new InvalidDataException("A primitive has no page.");
						// The page's sun share, when its primitives name a property texture for it.
						sunOf[page] ??= SunImageOf(root, each);
						var list = indicesOf[page] ??= new List<int>();
						foreach (int index in ReadIndices(each, count)) list.Add(first + index);
					}
				}
				var all = new List<int>();
				var pageTriangles = new int[pageCount];
				var pages = new List<Structures.AtlasPage>();
				for (int p = 0; p < pageCount; ++p) {
					byte[] Bytes(JsonElement image) { var (offset, length, _) = View(image.GetProperty("bufferView").GetInt32()); return bin.AsSpan(offset, length).ToArray(); }
					var texture = root.GetProperty("textures")[materials[p].GetProperty("pbrMetallicRoughness").GetProperty("baseColorTexture").GetProperty("index").GetInt32()];
					var decoded = DecodePage(Bytes(root.GetProperty("images")[SourceOf(texture)]));
					if (sunOf[p] is JsonElement sun) decoded = new Structures.AtlasPage(decoded.Width, decoded.Height, decoded.Rgb, DecodeSun(Bytes(sun), decoded.Width, decoded.Height));
					pages.Add(decoded);
					if (indicesOf[p] == null) continue;
					all.AddRange(indicesOf[p]);
					pageTriangles[p] = indicesOf[p].Count / 3;
				}
				return new Structures.StructureMesh(positions.SelectMany(x => x).ToArray(), all.ToArray(), uvs.SelectMany(x => x).ToArray(), pageTriangles, pages) { Error = error, Step = step };
			}
			if (primitives.GetArrayLength() != 1) throw new InvalidDataException("A vertex-coloured structure content has one primitive.");
			var coloured = Positions(attributes.GetProperty("POSITION").GetInt32(), root.GetProperty("nodes")[0]);
			int count0 = coloured.Length / 3;
			var ca = accessors[attributes.GetProperty("COLOR_0").GetInt32()];
			if (ca.GetProperty("componentType").GetInt32() != 5121 || ca.GetProperty("type").GetString() != "VEC3" || ca.GetProperty("count").GetInt32() != count0)
				throw new InvalidDataException("Unexpected colours.");
			var cv = View(ca.GetProperty("bufferView").GetInt32());
			int stride = cv.Stride == 0 ? 3 : cv.Stride;
			if (stride < 3 || (long)(count0 - 1) * stride + 3 > cv.Length) throw new InvalidDataException("Colours out of range.");
			var colors = new byte[count0 * 3];
			for (int v = 0; v < count0; ++v) bin.AsSpan(cv.Offset + v * stride, 3).CopyTo(colors.AsSpan(3 * v));
			return new Structures.StructureMesh(coloured, colors, ReadIndices(primitive, count0)) { Error = error };
		}

		/// <summary>The image of a primitive's sun share property texture, or null when the primitive names none.</summary>
		private static JsonElement? SunImageOf(JsonElement root, JsonElement primitive) {
			if (!primitive.TryGetProperty("extensions", out var extensions) || !extensions.TryGetProperty("EXT_structural_metadata", out var own)
				|| !own.TryGetProperty("propertyTextures", out var named) || named.GetArrayLength() != 1) return null;
			var table = root.GetProperty("extensions").GetProperty("EXT_structural_metadata").GetProperty("propertyTextures");
			var texture = root.GetProperty("textures")[table[named[0].GetInt32()].GetProperty("properties").GetProperty("sun").GetProperty("index").GetInt32()];
			return root.GetProperty("images")[SourceOf(texture)];
		}

		internal static (JsonElement Root, byte[] Bin, JsonDocument Document) Chunks(ReadOnlySpan<byte> bytes) {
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
			int[] Indices(JsonElement primitive, int vertices) {
				if (primitive.TryGetProperty("mode", out var mode) && mode.GetInt32() != 4) throw new InvalidDataException("Only triangles are supported.");
				var a = accessors[primitive.GetProperty("indices").GetInt32()];
				int type = a.GetProperty("componentType").GetInt32(), count = a.GetProperty("count").GetInt32(), size = type == 5125 ? 4 : type == 5123 ? 2 : 0;
				long offset = a.TryGetProperty("byteOffset", out var o) ? o.GetInt64() : 0;
				var view = View(a.GetProperty("bufferView").GetInt32(), bin);
				if (size == 0 || count < 0 || count % 3 != 0 || offset < 0 || offset + (long)count * size > view.Length) throw new InvalidDataException("Bad indices.");
				var list = new int[count];
				for (int i = 0; i < count; ++i) {
					uint value = size == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(view[(int)(offset + i * 4L)..]) : BinaryPrimitives.ReadUInt16LittleEndian(view[(int)(offset + i * 2L)..]);
					if (value >= (uint)vertices) throw new InvalidDataException("An index is out of range.");
					list[i] = (int)value;
				}
				return list;
			}
			byte[] Image(int index) {
				var image = root.GetProperty("images")[index];
				var bytes = View(image.GetProperty("bufferView").GetInt32(), bin).ToArray();
				if (image.GetProperty("mimeType").GetString() != DrapeMime(bytes)) throw new InvalidDataException("An image must be a JPEG, a PNG or a KTX2 picture, as its mime type says.");
				return bytes;
			}
			// ADR 0068: the water primitive has its own vertices and the marker attribute; every other primitive is terrain.
			// The panes have their own vertices and marker too.
			JsonElement? waterPrimitive = null, panePrimitive = null;
			int? positionAccessor = null, texAccessor = null;
			foreach (var primitive in primitives.EnumerateArray()) {
				var attributes = primitive.GetProperty("attributes");
				// A tile of the layout before ADR 0077 and 0078 has a skirt primitive of its own (ADR 0075): it is read past, never used.
				if (attributes.TryGetProperty(SkirtAttribute, out _)) continue;
				if (attributes.TryGetProperty(PaneAttribute, out _)) {
					if (panePrimitive != null) throw new InvalidDataException("A tile has one pane primitive.");
					panePrimitive = primitive;
					continue;
				}
				if (attributes.TryGetProperty(WaterAttribute, out _)) {
					if (waterPrimitive != null) throw new InvalidDataException("A tile has one water primitive.");
					waterPrimitive = primitive;
					continue;
				}
				positionAccessor ??= attributes.GetProperty("POSITION").GetInt32();
				texAccessor ??= attributes.GetProperty("TEXCOORD_0").GetInt32();
				if (attributes.GetProperty("POSITION").GetInt32() != positionAccessor || attributes.GetProperty("TEXCOORD_0").GetInt32() != texAccessor)
					throw new InvalidDataException("Primitives must share one vertex list.");
			}
			if (positionAccessor == null) throw new InvalidDataException("A tile needs terrain.");
			var positions = Floats(positionAccessor.Value, "VEC3", 3);
			var tex = Floats(texAccessor.Value, "VEC2", 2);
			if (tex.Length / 2 != positions.Length / 3) throw new InvalidDataException("Attribute counts differ.");
			var lists = new List<int[]>();
			foreach (var primitive in primitives.EnumerateArray())
				if (!primitive.GetProperty("attributes").TryGetProperty(WaterAttribute, out _) && !primitive.GetProperty("attributes").TryGetProperty(PaneAttribute, out _)
						&& !primitive.GetProperty("attributes").TryGetProperty(SkirtAttribute, out _))
					lists.Add(Indices(primitive, positions.Length / 3));
			var drape = Image(0);
			bool unlit = root.GetProperty("materials")[0].TryGetProperty("extensions", out var ext) && ext.TryGetProperty("KHR_materials_unlit", out _);
			if (panePrimitive != null && waterPrimitive == null) throw new InvalidDataException("Panes come with water.");
			if (waterPrimitive is not { } wp)
				return new GlbContent {
					Positions = positions, TexCoords = tex, Primitives = lists, Image = drape, Unlit = unlit,
				};
			var waterAttributes = wp.GetProperty("attributes");
			var waterPositions = Floats(waterAttributes.GetProperty("POSITION").GetInt32(), "VEC3", 3);
			var waterTex = Floats(waterAttributes.GetProperty("TEXCOORD_0").GetInt32(), "VEC2", 2);
			if (waterTex.Length / 2 != waterPositions.Length / 3) throw new InvalidDataException("Attribute counts differ.");
			// The water's flat colour (ADR 0078); a tile of the layout before it has a baked water picture instead.
			var waterMaterial = root.GetProperty("materials")[wp.GetProperty("material").GetInt32()].GetProperty("pbrMetallicRoughness");
			byte[] waterImage = null;
			(byte R, byte G, byte B)? waterColour = null;
			if (waterMaterial.TryGetProperty("baseColorTexture", out var waterTexture))
				waterImage = Image(SourceOf(root.GetProperty("textures")[waterTexture.GetProperty("index").GetInt32()]));
			else if (waterMaterial.TryGetProperty("baseColorFactor", out var factor) && factor.ValueKind == JsonValueKind.Array && factor.GetArrayLength() >= 3) {
				var values = new List<double>();
				foreach (var v in factor.EnumerateArray()) values.Add(v.GetDouble());
				waterColour = ColourOf(values);
			}
			else throw new InvalidDataException("The water has neither a picture nor a colour.");
			var metadata = root.GetProperty("extensions").GetProperty("EXT_structural_metadata");
			var propertyTexture = metadata.GetProperty("propertyTextures")[0];
			var classProperties = metadata.GetProperty("schema").GetProperty("classes").GetProperty(propertyTexture.GetProperty("class").GetString()).GetProperty("properties");
			var propertyImages = new Dictionary<int, byte[]>();
			(byte[] Image, int Channel, byte Value) Property(string name) {
				if (propertyTexture.GetProperty("properties").TryGetProperty(name, out var stored)) {
					int source = root.GetProperty("textures")[stored.GetProperty("index").GetInt32()].GetProperty("source").GetInt32(), channel = stored.GetProperty("channels")[0].GetInt32();
					if (channel is < 0 or > 3) throw new InvalidDataException("A property's channel is out of range.");
					if (!propertyImages.TryGetValue(source, out var bytes)) propertyImages.Add(source, bytes = Image(source));
					return (bytes, channel, 0);
				}
				if (name == "depth") throw new InvalidDataException("The water has no depth.");
				// Left out: the same everywhere, as its class property says (ADR 0094); 0 where it says nothing (the sun share before ADR 0087).
				double everywhere = classProperties.TryGetProperty(name, out var declared) && declared.TryGetProperty("default", out var value) ? value.GetDouble() : 0;
				if (!(everywhere is >= 0 and <= 1)) throw new InvalidDataException("A property's default is out of range.");
				return (null, 0, (byte)Math.Round(everywhere * 255));
			}
			var property = new[] { Property("depth"), Property("lit"), Property("sun") };
			double? depthRange = null;
			if (wp.TryGetProperty("extras", out var extras) && extras.ValueKind == JsonValueKind.Object && extras.TryGetProperty("anaximander", out var own)
					&& own.ValueKind == JsonValueKind.Object && own.TryGetProperty(DepthRangeField, out var stated)) {
				if (stated.ValueKind != JsonValueKind.Number || !stated.TryGetDouble(out double range) || !(range > 0 && range <= Eep.WaterView.MaxDepthRange))
					throw new InvalidDataException("The water's depth range is not a depth.");
				depthRange = range;
			}
			float[] panePositions = null;
			int[] paneIndices = null;
			if (panePrimitive is { } pp) {
				panePositions = Floats(pp.GetProperty("attributes").GetProperty("POSITION").GetInt32(), "VEC3", 3);
				paneIndices = Indices(pp, panePositions.Length / 3);
			}
			return new GlbContent {
				PanePositions = panePositions, PaneIndices = paneIndices, WaterColour = waterColour,
				Positions = positions, TexCoords = tex, Primitives = lists, Image = drape, Unlit = unlit,
				WaterPositions = waterPositions, WaterTexCoords = waterTex, WaterIndices = Indices(wp, waterPositions.Length / 3),
				WaterImage = waterImage, Property = property, DepthRange = depthRange,
			};
		}
	}
}
