using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Anaximander.Plants;
using Anaximander.Tiles3D.Structures;
using LibreMetaverse;

namespace Anaximander.Tiles3D.Plants {
	/// <summary>
	/// One plant of a content: in the node's frame (metres east, north, up), the prim's rotation (z up) and the model's scale, and its baked light
	/// (ADR 0082, <see cref="PlantLighting"/>): a tree's light grid or a blade's one sample; null when unlit. <see cref="Water"/> is a submerged plant's
	/// tint (ADR 0087): the four bytes R, G, B, 255 its light is multiplied by for the water its middle lies under; null above the
	/// water, in a dry region or unlit.
	/// </summary>
	internal readonly record struct PlantInstance(Vector3 Translation, Quaternion Rotation, Vector3 Scale, byte[] Light = null, byte[] Water = null);

	/// <summary>The instances of one species model under one look.</summary>
	internal sealed class PlantGroup {
		internal PlantKind Kind { get; init; }
		internal int Species { get; init; }
		internal PlantLook Look { get; init; }
		internal List<PlantInstance> Instances { get; } = new();
	}

	/// <summary>
	/// A node's plant content (ADR 0080): Linden plants as scaled, turned copies of their species models, one glTF node per model with
	/// <c>EXT_mesh_gpu_instancing</c>, beside the node's terrain and structures (its own content of the tile, ADR 0073's multiple contents). A region
	/// tile holds level 0 models and every plant its 2D tile keeps (each tree in the region that owns it, each grass blade in the region its base
	/// point is in); a parent holds level 1 models and only the plants at least <see cref="MinimumSize"/> tall, at most <see cref="MaxParentInstances"/>.
	/// Materials follow the other contents: unlit, display values; leaves and blades are alpha masks (cutoff 0.5, the 2D cut of 128) drawn from both
	/// sides, bark is single-sided. Each node's <c>extras.anaximander.plant</c> names the model (kind, species, level) and its light table, so a parent
	/// rebuilds the cheaper model from the same look. Deterministic: equal inputs give equal bytes.
	/// <para>
	/// The light grids (ADR 0082) ride in <see cref="LightExtension"/>, which a client may ignore (it then sees every plant in full sun with no local
	/// light, as ADR 0080 drew them): the root's extension names a buffer view of the node's grids packed into one RGBA 3D texture of
	/// <c>4a x 4b x 4</c> texels (a tree's grid is slot <c>s</c> at texels <c>4 (s mod a)</c>, <c>4 (s div a)</c>; x, y and z are the glTF frame's
	/// east, up and south), a tree node's instances carry their slot as the float instance attribute <c>_LIGHTGRID</c>, a grass node's instances
	/// carry their one sample as the normalised byte instance attribute <c>_LIGHT</c> (VEC4), and each node's extension gives its grid's box in the
	/// model's glTF frame. Each mesh carries the sky-only vertex light as <c>_AMBIENT</c> (normalised bytes as <c>COLOR_0</c>, which stays the full-sun
	/// light). A lit node with a submerged plant (ADR 0087) also carries the normalised byte instance attribute <c>_WATER</c>
	/// (VEC4): the tint the water gives each instance's sun and sky light, <c>(255, 255, 255, 255)</c> for an instance above the water; a node with no
	/// submerged plant has no <c>_WATER</c>, so its bytes are what they were.
	/// </para>
	/// </summary>
	internal sealed class PlantContent {
		/// <summary>The most instances a parent's plant content holds: the tallest are kept (ties in the children's order).</summary>
		internal const int MaxParentInstances = 4096;
		internal const string Extension = "EXT_mesh_gpu_instancing";
		/// <summary>The light grids' extension (ADR 0082); used, never required.</summary>
		internal const string LightExtension = "ANAX_plant_light";
		/// <summary>The submerged plants' tint instance attribute (ADR 0087).</summary>
		internal const string WaterAttribute = "_WATER";

		internal int Lod { get; init; }
		internal List<PlantGroup> Groups { get; } = new();
		internal int InstanceCount => Groups.Sum(g => g.Instances.Count);

		/// <summary>The smallest plant a parent at <paramref name="zoom"/> keeps, metres: a quarter of its zoom's geometric error (a plant under about two
		/// pixels when the renderer shows that node). Zoom 2 keeps plants from 4 m, zoom 3 from 8 m, zoom 4 from 16 m; grass blades (at most 1.7 m) never.</summary>
		internal static double MinimumSize(int zoom) => Tileset.GeometricError(zoom) / 4;

		/// <summary>The height of an instance of a model: its model's height times the instance's scale along the model's up axis.</summary>
		internal static double SizeOf(PlantKind kind, int species, PlantInstance instance) {
			var model = PlantModels.Get(kind, species, 0);
			if (model == null) return 0;
			var (min, max) = PlantModels.Bounds(model);
			return (max.Z - min.Z) * instance.Scale.Z;
		}

		/// <summary>The group of (kind, species, look) in this content, made at the end when there is none.</summary>
		internal PlantGroup GroupFor(PlantKind kind, int species, PlantLook look) {
			foreach (var g in Groups) if (g.Kind == kind && g.Species == species && g.Look.SameAs(look)) return g;
			var group = new PlantGroup { Kind = kind, Species = species, Look = look };
			Groups.Add(group);
			return group;
		}

		/// <summary>The extent and height range of the content's surfaces in the node's frame (instances' model boxes, turned and scaled); null when empty.</summary>
		internal StructureBounds? Bounds() {
			double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
			double low = double.PositiveInfinity, high = double.NegativeInfinity;
			foreach (var group in Groups) {
				var model = PlantModels.Get(group.Kind, group.Species, Lod);
				if (model == null) continue;
				var (min, max) = PlantModels.Bounds(model);
				foreach (var instance in group.Instances)
					for (int c = 0; c < 8; ++c) {
						var corner = new Vector3((c & 1) == 0 ? min.X : max.X, (c & 2) == 0 ? min.Y : max.Y, (c & 4) == 0 ? min.Z : max.Z);
						var p = Place(corner, instance);
						minX = Math.Min(minX, p.X); maxX = Math.Max(maxX, p.X); minY = Math.Min(minY, p.Y); maxY = Math.Max(maxY, p.Y);
						low = Math.Min(low, p.Z); high = Math.Max(high, p.Z);
					}
			}
			return double.IsFinite(minX) ? new StructureBounds(new Extent(minX, minY, maxX, maxY), low, high) : null;
		}

		/// <summary>A model point placed by an instance: scaled, turned, moved.</summary>
		internal static Vector3 Place(Vector3 point, PlantInstance instance) => (point * instance.Scale) * instance.Rotation + instance.Translation;

		/// <summary>
		/// A parent's plant content from its children's (each with its offset in the parent's frame): every instance at least <see cref="MinimumSize"/> tall
		/// for <paramref name="zoom"/>, the tallest <see cref="MaxParentInstances"/> of them, as level 1 models under the children's looks. Null when none is left.
		/// </summary>
		/// <param name="maxInstances">The most instances kept: <see cref="MaxParentInstances"/>, or no limit with a cell size asked for (ADR 0091).</param>
		internal static PlantContent Compose(IEnumerable<(PlantContent Content, double East, double North)> children, int zoom, int maxInstances = MaxParentInstances) {
			double minimum = MinimumSize(zoom);
			var kept = new List<(PlantKind Kind, int Species, PlantLook Look, PlantInstance Instance, double Size, int Order)>();
			int order = 0;
			foreach (var (content, east, north) in children)
				foreach (var group in content.Groups)
					foreach (var instance in group.Instances) {
						double size = SizeOf(group.Kind, group.Species, instance);
						++order;
						if (!(size >= minimum)) continue;
						kept.Add((group.Kind, group.Species, group.Look, instance with { Translation = instance.Translation + new Vector3((float)east, (float)north, 0) }, size, order));
					}
			if (kept.Count == 0) return null;
			if (kept.Count > maxInstances)
				kept = kept.OrderByDescending(k => k.Size).ThenBy(k => k.Order).Take(maxInstances).OrderBy(k => k.Order).ToList();
			var parent = new PlantContent { Lod = 1 };
			foreach (var k in kept) parent.GroupFor(k.Kind, k.Species, k.Look).Instances.Add(k.Instance);
			return parent;
		}

		// ---- glTF binary -------------------------------------------------------------------------------------------------------------------

		/// <summary>The content's glb. Positions turn from (east, north, up) to glTF's y up as every content's do: (east, up, -north).</summary>
		internal byte[] Write() {
			if (InstanceCount == 0) throw new InvalidOperationException("A plant content needs instances.");
			using var bin = new MemoryStream();
			var four = new byte[4];
			void Float(float value) { if (!float.IsFinite(value)) throw new InvalidDataException("A plant value is not finite."); BinaryPrimitives.WriteSingleLittleEndian(four, value); bin.Write(four); }
			void Pad() { while (bin.Length % 4 != 0) bin.WriteByte(0); }
			static byte Unit(float value) => (byte)Math.Clamp((int)Math.Round(value * 255), 0, 255);
			var views = new List<(long Offset, long Length, int? Target)>();
			int View(long offset, int? target) { views.Add((offset, bin.Length - offset, target)); Pad(); return views.Count - 1; }
			var accessors = new List<Action<Utf8JsonWriter>>();
			int Accessor(int view, int componentType, int count, string type, float[] min = null, float[] max = null, bool normalized = false) {
				accessors.Add(w => {
					w.WriteStartObject(); w.WriteNumber("bufferView", view); w.WriteNumber("componentType", componentType);
					if (normalized) w.WriteBoolean("normalized", true);
					w.WriteNumber("count", count); w.WriteString("type", type);
					if (min != null) { w.WriteStartArray("min"); foreach (float m in min) w.WriteNumberValue(m); w.WriteEndArray(); w.WriteStartArray("max"); foreach (float m in max) w.WriteNumberValue(m); w.WriteEndArray(); }
					w.WriteEndObject();
				});
				return accessors.Count - 1;
			}
			// Images: one per distinct picture, in group order.
			var images = new List<(byte[] Png, int View)>();
			int ImageOf(byte[] png) {
				for (int i = 0; i < images.Count; ++i) if (images[i].Png.AsSpan().SequenceEqual(png)) return i;
				long offset = bin.Length;
				bin.Write(png);
				images.Add((png, View(offset, null)));
				return images.Count - 1;
			}
			var meshes = new List<(int Position, int Uv, int? Colour, int? Ambient, int? Bark, int? Leaves, int Image)>();
			var nodes = new List<(PlantGroup Group, int Mesh, int Translation, int Rotation, int Scale, int? Light, bool Grid, int? Water)>();
			// The trees' grids, in slot order (groups, then instances): packed into one 3D texture after the nodes.
			var grids = new List<byte[]>();
			int gridBytes = PlantLighting.GridBytes;
			foreach (var group in Groups) {
				if (group.Instances.Count == 0) continue;
				var model = PlantModels.Get(group.Kind, group.Species, Lod) ?? throw new InvalidDataException("A plant group names an undefined species.");
				int image = ImageOf(group.Look.Png);
				int n = model.VertexCount;
				var min = new[] { float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity };
				var max = new[] { float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity };
				long offset = bin.Length;
				for (int v = 0; v < n; ++v) {
					float[] p = [model.Positions[3 * v], model.Positions[3 * v + 2], -model.Positions[3 * v + 1]];
					for (int k = 0; k < 3; ++k) { min[k] = Math.Min(min[k], p[k]); max[k] = Math.Max(max[k], p[k]); Float(p[k]); }
				}
				int position = Accessor(View(offset, 34962), 5126, n, "VEC3", min, max);
				offset = bin.Length;
				for (int v = 0; v < 2 * n; ++v) Float(model.Uvs[v]);
				int uv = Accessor(View(offset, 34962), 5126, n, "VEC2");
				int? colour = null, ambient = null;
				if (group.Look.Ratios != null) {
					// A leaf or blade is seen from both sides: its colour is the mean of its two faces'.
					var leafVertex = new bool[n];
					foreach (int i in model.Leaves) leafVertex[i] = true;
					int Colours(Func<double, (float R, float G, float B)> table) {
						long start = bin.Length;
						for (int v = 0; v < n; ++v) {
							double up = model.Normals[3 * v + 2];
							var c = table(up);
							if (leafVertex[v]) { var back = table(-up); c = ((c.R + back.R) / 2, (c.G + back.G) / 2, (c.B + back.B) / 2); }
							// Normalised bytes (glTF's smallest colour form): four to a vertex, as attributes are aligned to four bytes.
							bin.WriteByte(Unit(c.R)); bin.WriteByte(Unit(c.G)); bin.WriteByte(Unit(c.B)); bin.WriteByte(255);
						}
						return Accessor(View(start, 34962), 5121, n, "VEC4", normalized: true);
					}
					colour = Colours(group.Look.Colour);
					if (group.Look.Ambient != null) ambient = Colours(group.Look.AmbientColour);
				}
				bool wide = n > ushort.MaxValue;
				int? Indices(int[] list) {
					if (list.Length == 0) return null;
					long start = bin.Length;
					foreach (int i in list) {
						if (wide) { BinaryPrimitives.WriteUInt32LittleEndian(four, (uint)i); bin.Write(four); }
						else { BinaryPrimitives.WriteUInt16LittleEndian(four, (ushort)i); bin.Write(four, 0, 2); }
					}
					return Accessor(View(start, 34963), wide ? 5125 : 5123, list.Length, "SCALAR");
				}
				int? bark = Indices(model.Bark), leaves = Indices(model.Leaves);
				meshes.Add((position, uv, colour, ambient, bark, leaves, image));
				// Instances: translation (y up), rotation (z up turned to y up: (x, z, -y, w)), scale in the model's axes turned likewise.
				int count = group.Instances.Count;
				offset = bin.Length;
				foreach (var i in group.Instances) { Float(i.Translation.X); Float(i.Translation.Z); Float(-i.Translation.Y); }
				int translation = Accessor(View(offset, null), 5126, count, "VEC3");
				offset = bin.Length;
				foreach (var i in group.Instances) {
					var q = Quaternion.Normalize(i.Rotation);
					Float(q.X); Float(q.Z); Float(-q.Y); Float(q.W);
				}
				int rotation = Accessor(View(offset, null), 5126, count, "VEC4");
				offset = bin.Length;
				foreach (var i in group.Instances) { Float(i.Scale.X); Float(i.Scale.Z); Float(i.Scale.Y); }
				int scale = Accessor(View(offset, null), 5126, count, "VEC3");
				// The light (ADR 0082): every instance of a lit group has it, or none does (a content read from before the grids).
				int? light = null;
				bool grid = group.Kind == PlantKind.Tree;
				if (group.Instances.TrueForAll(i => i.Light != null) && group.Look.Ambient != null) {
					offset = bin.Length;
					if (grid) {
						foreach (var i in group.Instances) {
							if (i.Light.Length != gridBytes) throw new InvalidDataException("A tree's light grid has the wrong size.");
							Float(grids.Count);
							grids.Add(i.Light);
						}
						light = Accessor(View(offset, null), 5126, count, "SCALAR");
					}
					else {
						foreach (var i in group.Instances) {
							if (i.Light.Length != 4) throw new InvalidDataException("A blade's light has the wrong size.");
							bin.Write(i.Light);
						}
						light = Accessor(View(offset, null), 5121, count, "VEC4", normalized: true);
					}
				}
				// The water's tint (ADR 0087): only on a lit node with a submerged plant; white for its instances above the water.
				int? water = null;
				if (light != null && group.Instances.Exists(i => i.Water != null)) {
					offset = bin.Length;
					foreach (var i in group.Instances) {
						if (i.Water == null) { bin.WriteByte(255); bin.WriteByte(255); bin.WriteByte(255); bin.WriteByte(255); }
						else if (i.Water.Length != 4) throw new InvalidDataException("A plant's water tint has the wrong size.");
						else bin.Write(i.Water);
					}
					water = Accessor(View(offset, null), 5121, count, "VEC4", normalized: true);
				}
				nodes.Add((group, meshes.Count - 1, translation, rotation, scale, light, grid, water));
			}

			// The grids packed into one 3D texture: a x b slots of side^3 texels, side texels deep.
			int gridSide = PlantLighting.GridSide, columns = 0, rows = 0;
			int? gridView = null;
			if (grids.Count > 0) {
				columns = (int)Math.Ceiling(Math.Sqrt(grids.Count));
				rows = (grids.Count + columns - 1) / columns;
				int width = columns * gridSide, height = rows * gridSide;
				var texels = new byte[width * height * gridSide * 4];
				for (int s = 0; s < grids.Count; ++s) {
					int x0 = s % columns * gridSide, y0 = s / columns * gridSide;
					for (int z = 0; z < gridSide; ++z)
						for (int y = 0; y < gridSide; ++y)
							Array.Copy(grids[s], 4 * ((z * gridSide + y) * gridSide), texels, 4 * ((z * height + y0 + y) * width + x0), 4 * gridSide);
				}
				long start = bin.Length;
				bin.Write(texels);
				gridView = View(start, null);
			}

			using var json = new MemoryStream();
			using (var w = new Utf8JsonWriter(json)) {
				w.WriteStartObject();
				w.WriteStartObject("asset"); w.WriteString("version", "2.0"); w.WriteString("generator", "Anaximander2"); w.WriteEndObject();
				bool lit = nodes.Exists(node => node.Light != null);
				w.WriteStartArray("extensionsUsed"); w.WriteStringValue("KHR_materials_unlit"); w.WriteStringValue(Extension); if (lit) w.WriteStringValue(LightExtension); w.WriteEndArray();
				if (lit) {
					w.WriteStartObject("extensions"); w.WriteStartObject(LightExtension);
					w.WriteNumber("localRange", PlantLighting.LocalRange);
					if (gridView is int view) {
						w.WriteStartObject("grid");
						w.WriteNumber("bufferView", view); w.WriteNumber("side", gridSide); w.WriteNumber("columns", columns); w.WriteNumber("rows", rows);
						w.WriteNumber("count", grids.Count);
						w.WriteEndObject();
					}
					w.WriteEndObject(); w.WriteEndObject();
				}
				// Without instancing every plant would stand at the node's corner: a client must have it.
				w.WriteStartArray("extensionsRequired"); w.WriteStringValue(Extension); w.WriteEndArray();
				w.WriteNumber("scene", 0);
				w.WriteStartArray("scenes"); w.WriteStartObject(); w.WriteStartArray("nodes"); for (int i = 0; i < nodes.Count; ++i) w.WriteNumberValue(i); w.WriteEndArray(); w.WriteEndObject(); w.WriteEndArray();
				w.WriteStartArray("nodes");
				foreach (var node in nodes) {
					w.WriteStartObject();
					w.WriteNumber("mesh", node.Mesh);
					w.WriteStartObject("extensions"); w.WriteStartObject(Extension); w.WriteStartObject("attributes");
					w.WriteNumber("TRANSLATION", node.Translation); w.WriteNumber("ROTATION", node.Rotation); w.WriteNumber("SCALE", node.Scale);
					if (node.Light is int light) w.WriteNumber(node.Grid ? "_LIGHTGRID" : "_LIGHT", light);
					if (node.Water is int water) w.WriteNumber(WaterAttribute, water);
					w.WriteEndObject(); w.WriteEndObject();
					if (node.Light != null) {
						var (boxMin, boxMax) = PlantLighting.GltfBox(node.Group.Kind, node.Group.Species);
						w.WriteStartObject(LightExtension);
						w.WriteString("mode", node.Grid ? "grid" : "instance");
						w.WriteStartArray("box");
						foreach (float v in (ReadOnlySpan<float>)[boxMin.X, boxMin.Y, boxMin.Z, boxMax.X, boxMax.Y, boxMax.Z]) w.WriteNumberValue(v);
						w.WriteEndArray();
						w.WriteEndObject();
					}
					w.WriteEndObject();
					w.WriteStartObject("extras"); w.WriteStartObject("anaximander"); w.WriteStartObject("plant");
					w.WriteString("kind", node.Group.Kind == PlantKind.Tree ? "tree" : "grass");
					w.WriteNumber("species", node.Group.Species);
					w.WriteNumber("lod", Lod);
					if (node.Group.Look.Ratios != null) w.WriteString("light", Convert.ToHexStringLower(node.Group.Look.Ratios));
					if (node.Group.Look.Ambient != null) w.WriteString("ambient", Convert.ToHexStringLower(node.Group.Look.Ambient));
					w.WriteEndObject(); w.WriteEndObject(); w.WriteEndObject();
					w.WriteEndObject();
				}
				w.WriteEndArray();
				w.WriteStartArray("meshes");
				for (int m = 0; m < meshes.Count; ++m) {
					var mesh = meshes[m];
					w.WriteStartObject(); w.WriteStartArray("primitives");
					void Primitive(int indices, int material) {
						w.WriteStartObject();
						w.WriteStartObject("attributes"); w.WriteNumber("POSITION", mesh.Position); w.WriteNumber("TEXCOORD_0", mesh.Uv);
						if (mesh.Colour is int c) w.WriteNumber("COLOR_0", c);
						if (mesh.Ambient is int a) w.WriteNumber("_AMBIENT", a);
						w.WriteEndObject();
						w.WriteNumber("indices", indices); w.WriteNumber("material", material); w.WriteNumber("mode", 4);
						w.WriteEndObject();
					}
					if (mesh.Bark is int b) Primitive(b, 2 * mesh.Image);
					if (mesh.Leaves is int l) Primitive(l, 2 * mesh.Image + 1);
					w.WriteEndArray(); w.WriteEndObject();
				}
				w.WriteEndArray();
				// Two materials per picture: bark (single-sided) and leaves or blades (double-sided); both alpha masks at the 2D cut.
				w.WriteStartArray("materials");
				for (int i = 0; i < images.Count; ++i)
					for (int side = 0; side < 2; ++side) {
						w.WriteStartObject();
						w.WriteStartObject("pbrMetallicRoughness");
						w.WriteStartObject("baseColorTexture"); w.WriteNumber("index", i); w.WriteEndObject();
						w.WriteNumber("metallicFactor", 0); w.WriteNumber("roughnessFactor", 1);
						w.WriteEndObject();
						w.WriteString("alphaMode", "MASK"); w.WriteNumber("alphaCutoff", 0.5);
						w.WriteBoolean("doubleSided", side == 1);
						w.WriteStartObject("extensions"); w.WriteStartObject("KHR_materials_unlit"); w.WriteEndObject(); w.WriteEndObject();
						w.WriteEndObject();
					}
				w.WriteEndArray();
				w.WriteStartArray("textures");
				for (int i = 0; i < images.Count; ++i) { w.WriteStartObject(); w.WriteNumber("sampler", 0); w.WriteNumber("source", i); w.WriteEndObject(); }
				w.WriteEndArray();
				// Linear, trilinear, repeated: the bark's V runs along each segment several times.
				w.WriteStartArray("samplers"); w.WriteStartObject();
				w.WriteNumber("magFilter", 9729); w.WriteNumber("minFilter", 9987); w.WriteNumber("wrapS", 10497); w.WriteNumber("wrapT", 10497);
				w.WriteEndObject(); w.WriteEndArray();
				w.WriteStartArray("images");
				foreach (var image in images) { w.WriteStartObject(); w.WriteNumber("bufferView", image.View); w.WriteString("mimeType", "image/png"); w.WriteEndObject(); }
				w.WriteEndArray();
				w.WriteStartArray("accessors"); foreach (var a in accessors) a(w); w.WriteEndArray();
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
			while (json.Length % 4 != 0) json.WriteByte((byte)' ');
			return Glb.Frame(json, bin);
		}

		/// <summary>Reads a plant content written by <see cref="Write"/>, checking what it reads; throws <see cref="InvalidDataException"/> for anything else.</summary>
		internal static PlantContent Read(ReadOnlySpan<byte> bytes) {
			try { return ReadChecked(bytes); }
			catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException or ArgumentException
				or IndexOutOfRangeException) {
				throw new InvalidDataException("Malformed plant glTF binary.", e);
			}
		}

		private static PlantContent ReadChecked(ReadOnlySpan<byte> bytes) {
			var (root, bin, document) = Glb.Chunks(bytes);
			using var owned = document;
			var views = root.GetProperty("bufferViews");
			var accessors = root.GetProperty("accessors");
			(int Offset, int Length) View(int index) {
				var view = views[index];
				if (view.GetProperty("buffer").GetInt32() != 0 || view.TryGetProperty("byteStride", out _)) throw new InvalidDataException("Unexpected buffer view.");
				long offset = view.TryGetProperty("byteOffset", out var o) ? o.GetInt64() : 0, length = view.GetProperty("byteLength").GetInt64();
				if (offset < 0 || length < 0 || offset + length > bin.Length) throw new InvalidDataException("A buffer view is out of range.");
				return ((int)offset, (int)length);
			}
			float[] Floats(int accessor, string type, int size) {
				var a = accessors[accessor];
				if (a.GetProperty("componentType").GetInt32() != 5126 || a.GetProperty("type").GetString() != type) throw new InvalidDataException("Unexpected plant attribute.");
				int count = a.GetProperty("count").GetInt32();
				var view = View(a.GetProperty("bufferView").GetInt32());
				if (count < 1 || (long)count * size * 4 > view.Length) throw new InvalidDataException("A plant attribute is out of range.");
				var values = new float[count * size];
				for (int i = 0; i < values.Length; ++i) {
					values[i] = BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(view.Offset + 4 * i));
					if (!float.IsFinite(values[i])) throw new InvalidDataException("A plant value is not finite.");
				}
				return values;
			}
			// The light grids' texture (ADR 0082), when the content has one: a tree's grid is read back out of its slot.
			int side = 0, columns = 0, rows = 0, slotCount = 0;
			(int Offset, int Length) gridView = default;
			if (root.TryGetProperty("extensions", out var rootExtensions) && rootExtensions.TryGetProperty(LightExtension, out var lightRoot)
				&& lightRoot.TryGetProperty("grid", out var gridDef)) {
				side = gridDef.GetProperty("side").GetInt32(); columns = gridDef.GetProperty("columns").GetInt32(); rows = gridDef.GetProperty("rows").GetInt32();
				slotCount = gridDef.GetProperty("count").GetInt32();
				gridView = View(gridDef.GetProperty("bufferView").GetInt32());
				if (side != PlantLighting.GridSide || columns < 1 || rows < 1 || slotCount < 1 || slotCount > columns * rows
					|| (long)columns * rows * side * side * side * 4 != gridView.Length)
					throw new InvalidDataException("A plant light grid is malformed.");
			}
			byte[] Grid(float slot) {
				int s = (int)slot;
				if (side == 0 || s != slot || s < 0 || s >= slotCount) throw new InvalidDataException("A plant light grid slot is out of range.");
				int width = columns * side, height = rows * side, x0 = s % columns * side, y0 = s / columns * side;
				var grid = new byte[4 * side * side * side];
				for (int z = 0; z < side; ++z)
					for (int y = 0; y < side; ++y)
						bin.AsSpan(gridView.Offset + 4 * ((z * height + y0 + y) * width + x0), 4 * side).CopyTo(grid.AsSpan(4 * ((z * side + y) * side)));
				return grid;
			}
			int lod = -1;
			var content = (PlantContent)null;
			foreach (var node in root.GetProperty("nodes").EnumerateArray()) {
				var plant = node.GetProperty("extras").GetProperty("anaximander").GetProperty("plant");
				var kind = plant.GetProperty("kind").GetString() switch { "tree" => PlantKind.Tree, "grass" => PlantKind.Grass, _ => throw new InvalidDataException("Unknown plant kind.") };
				int species = plant.GetProperty("species").GetInt32();
				int nodeLod = plant.GetProperty("lod").GetInt32();
				if (lod >= 0 && nodeLod != lod || nodeLod is < 0 or >= PlantModels.Levels) throw new InvalidDataException("Mixed plant levels.");
				lod = nodeLod;
				content ??= new PlantContent { Lod = lod };
				if (PlantModels.Get(kind, species, lod) == null) throw new InvalidDataException("Undefined plant species.");
				byte[] ratios = plant.TryGetProperty("light", out var light) ? Convert.FromHexString(light.GetString()) : null;
				byte[] ambientTable = plant.TryGetProperty("ambient", out var ambientText) ? Convert.FromHexString(ambientText.GetString()) : null;
				var mesh = root.GetProperty("meshes")[node.GetProperty("mesh").GetInt32()];
				var material = root.GetProperty("materials")[mesh.GetProperty("primitives")[0].GetProperty("material").GetInt32()];
				var texture = root.GetProperty("textures")[material.GetProperty("pbrMetallicRoughness").GetProperty("baseColorTexture").GetProperty("index").GetInt32()];
				var imageView = View(root.GetProperty("images")[texture.GetProperty("source").GetInt32()].GetProperty("bufferView").GetInt32());
				var look = PlantLook.Read(bin.AsSpan(imageView.Offset, imageView.Length).ToArray(), ratios, ambientTable);
				var attributes = node.GetProperty("extensions").GetProperty(Extension).GetProperty("attributes");
				var t = Floats(attributes.GetProperty("TRANSLATION").GetInt32(), "VEC3", 3);
				var r = Floats(attributes.GetProperty("ROTATION").GetInt32(), "VEC4", 4);
				var s = Floats(attributes.GetProperty("SCALE").GetInt32(), "VEC3", 3);
				int count = t.Length / 3;
				if (r.Length != 4 * count || s.Length != 3 * count) throw new InvalidDataException("Plant instance attributes differ in count.");
				var lights = new byte[count][];
				if (attributes.TryGetProperty("_LIGHTGRID", out var slotAccessor)) {
					var slots = Floats(slotAccessor.GetInt32(), "SCALAR", 1);
					if (slots.Length != count) throw new InvalidDataException("Plant instance attributes differ in count.");
					for (int i = 0; i < count; ++i) lights[i] = Grid(slots[i]);
				}
				else if (attributes.TryGetProperty("_LIGHT", out var lightAccessor)) {
					var a = accessors[lightAccessor.GetInt32()];
					if (a.GetProperty("componentType").GetInt32() != 5121 || a.GetProperty("type").GetString() != "VEC4" || a.GetProperty("count").GetInt32() != count)
						throw new InvalidDataException("Unexpected plant light attribute.");
					var view = View(a.GetProperty("bufferView").GetInt32());
					if ((long)count * 4 > view.Length) throw new InvalidDataException("A plant attribute is out of range.");
					for (int i = 0; i < count; ++i) lights[i] = bin.AsSpan(view.Offset + 4 * i, 4).ToArray();
				}
				var waters = new byte[count][];
				if (attributes.TryGetProperty(WaterAttribute, out var waterAccessor)) {
					var a = accessors[waterAccessor.GetInt32()];
					if (a.GetProperty("componentType").GetInt32() != 5121 || a.GetProperty("type").GetString() != "VEC4" || a.GetProperty("count").GetInt32() != count)
						throw new InvalidDataException("Unexpected plant water attribute.");
					var view = View(a.GetProperty("bufferView").GetInt32());
					if ((long)count * 4 > view.Length) throw new InvalidDataException("A plant attribute is out of range.");
					// White is an instance above the water: none, so a parent's node keeps the attribute only for a submerged plant it keeps.
					for (int i = 0; i < count; ++i) {
						var tint = bin.AsSpan(view.Offset + 4 * i, 4);
						if (tint[0] != 255 || tint[1] != 255 || tint[2] != 255 || tint[3] != 255) waters[i] = tint.ToArray();
					}
				}
				var group = content.GroupFor(kind, species, look);
				for (int i = 0; i < count; ++i)
					group.Instances.Add(new PlantInstance(new Vector3(t[3 * i], -t[3 * i + 2], t[3 * i + 1]), new Quaternion(r[4 * i], -r[4 * i + 2], r[4 * i + 1], r[4 * i + 3]),
						new Vector3(s[3 * i], s[3 * i + 2], s[3 * i + 1]), lights[i], waters[i]));
			}
			return content ?? throw new InvalidDataException("A plant content has no plants.");
		}
	}
}
