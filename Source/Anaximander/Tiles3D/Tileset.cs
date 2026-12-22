using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Anaximander.Tiles3D {
	/// <summary>A quadtree node: zoom (1 = region) and its south-west region coordinates, aligned as the 2D zoom tiles are.</summary>
	internal readonly record struct NodeKey(int Zoom, int X, int Y) : IComparable<NodeKey> {
		/// <summary>The node at <paramref name="zoom"/> holding region (<paramref name="x"/>, <paramref name="y"/>).</summary>
		internal static NodeKey Holding(int x, int y, int zoom) => new(zoom, (x >> (zoom - 1)) << (zoom - 1), (y >> (zoom - 1)) << (zoom - 1));
		internal NodeKey Parent => Holding(X, Y, Zoom + 1);
		/// <summary>The tile's width in metres.</summary>
		internal double Size => 256d * (1L << (Zoom - 1));
		/// <summary>The four possible children (zoom 2 and above), south-west first, then south-east, north-west, north-east.</summary>
		internal IEnumerable<NodeKey> Children() {
			if (Zoom < 2) yield break;
			int step = 1 << (Zoom - 2);
			for (int dy = 0; dy < 2; ++dy)
				for (int dx = 0; dx < 2; ++dx) yield return new NodeKey(Zoom - 1, X + dx * step, Y + dy * step);
		}
		public int CompareTo(NodeKey other) => Zoom != other.Zoom ? Zoom.CompareTo(other.Zoom) : Y != other.Y ? Y.CompareTo(other.Y) : X.CompareTo(other.X);
	}

	/// <summary>
	/// A published tile: its terrain content file name, its structure content file name (ADR 0060) or null when it has none, and the height range
	/// of all its content in its own frame.
	/// </summary>
	/// <param name="StaleStructure">
	/// The structure was kept from before because its rebuild failed (ADR 0060): it is not a function of the current children, so it
	/// is never kept as unchanged and is rebuilt when the node is next composed. Written to the index as tile <c>extras</c>.
	/// </param>
	/// <param name="StructureFailures">
	/// How many times in a row the node's structure bake has failed: after one the last structure is kept, stale; after a second
	/// the node has terrain only. A success clears it. Written to the index as tile <c>extras</c> beside the stale flag.
	/// </param>
	/// <param name="StructureError">
	/// The geometric error of the node's structure content when it was baked coarser than its zoom's own voxel or cell, metres;
	/// 0 otherwise. The node's published error is the largest of its zoom's, this and its children's. Written to the index as tile
	/// <c>extras</c> when there is one.
	/// </param>
	/// <param name="Reach">
	/// How far the node's contents reach east and north in its own frame (ADR 0063): null for its square, which the terrain fills; a
	/// structure over a void edge can reach past it. Read back from an index, it is the box's, which covers the descendants too.
	/// </param>
	/// <param name="Aerial">
	/// A region tile's entry in the look file: its water height and cell looks, from the field it was staged with or read back from the
	/// published look file; null for a parent, with environments disabled, or when nothing is known. Not written to the index.
	/// </param>
	/// <param name="Plants">The node's plant content file name (ADR 0080: the Linden plants as instanced species models), or null when it has none.
	/// Written as the last of the node's <c>contents</c>.</param>
	internal sealed record TileEntry(string Name, double MinUp, double MaxUp, string Structure = null, bool StaleStructure = false, int StructureFailures = 0,
		double StructureError = 0, Extent? Reach = null, Eep.AerialRegion Aerial = null, string Plants = null);

	/// <summary>
	/// An ocean tile of the index (ADR 0070): a child of the root with its own content, outside the region tree. <c>Far</c> is the one far
	/// tile; a ring tile is at grid position (<c>X</c>, <c>Y</c>). <c>Source</c> names what its picture and shape were made from (the ring tile's
	/// content key, its neighbour mask and this layout's version; the far tile's picture and the cells it leaves out), so an unchanged tile is not
	/// made again; <c>Area</c> is its extent in the grid frame, metres.
	/// </summary>
	internal sealed record OceanTile(string Name, string Source, Extent Area);

	/// <summary>A horizontal extent in a node's frame, metres east and north.</summary>
	internal readonly record struct Extent(double MinX, double MinY, double MaxX, double MaxY) {
		internal static Extent Square(double size) => new(0, 0, size, size);
		internal Extent Union(Extent other) =>
			new(Math.Min(MinX, other.MinX), Math.Min(MinY, other.MinY), Math.Max(MaxX, other.MaxX), Math.Max(MaxY, other.MaxY));
		internal Extent Shifted(double east, double north) => new(MinX + east, MinY + north, MaxX + east, MaxY + north);
	}

	/// <summary>
	/// The names, tree and <c>tileset.json</c> of the 3D output (ADR 0058). The tileset frame is the grid frame (x east, y north, z up, metres,
	/// origin at region (0,0)'s south-west corner, height 0); a content-less root with an identity transform holds the top-zoom nodes, and every
	/// node's transform translates from its parent's frame to its own south-west corner.
	/// </summary>
	internal static class Tileset {
		internal const string FolderName = "3d";
		internal const string IndexName = "tileset.json";
		internal const int MaxZoom = 24;
		/// <summary>The largest index read back at startup.</summary>
		internal const long MaxIndexBytes = 64L * 1024 * 1024;

		private static readonly Regex ContentName = new(@"^(?<z>[1-9]|1[0-9]|2[0-4])-(?<x>0|[1-9][0-9]{0,9})-(?<y>0|[1-9][0-9]{0,9})-(?<h>[0-9a-f]{16})\.glb\z",
			RegexOptions.CultureInvariant);
		private static readonly Regex StructureContentName = new(@"^(?<z>[1-9]|1[0-9]|2[0-4])-(?<x>0|[1-9][0-9]{0,9})-(?<y>0|[1-9][0-9]{0,9})-structure-(?<h>[0-9a-f]{16})\.glb\z",
			RegexOptions.CultureInvariant);

		private static readonly Regex PlantsContentName = new(@"^(?<z>[1-9]|1[0-9]|2[0-4])-(?<x>0|[1-9][0-9]{0,9})-(?<y>0|[1-9][0-9]{0,9})-plants-(?<h>[0-9a-f]{16})\.glb\z",
			RegexOptions.CultureInvariant);

		private static readonly Regex EnvironmentFileName = new(@"^environment-(?<h>[0-9a-f]{16})\.json\z", RegexOptions.CultureInvariant);

		/// <summary>The look file's name for these bytes: <c>environment-&lt;first 16 hex digits of SHA-256&gt;.json</c>.</summary>
		internal static string EnvironmentNameFor(ReadOnlySpan<byte> content) => $"environment-{Hash(content)}.json";

		/// <summary>Whether a name is one of our look file names.</summary>
		internal static bool IsEnvironmentName(string name) => name != null && EnvironmentFileName.IsMatch(name);

		private static readonly Regex WaterNormalFileName = new(@"^water-normal-(?<h>[0-9a-f]{16})\.png\z", RegexOptions.CultureInvariant);

		/// <summary>The water normal map's name for these bytes (ADR 0068): <c>water-normal-&lt;first 16 hex digits of SHA-256&gt;.png</c>.</summary>
		internal static string WaterNormalNameFor(ReadOnlySpan<byte> content) => $"water-normal-{Hash(content)}.png";

		/// <summary>Whether a name is one of our water normal map names.</summary>
		internal static bool IsWaterNormalName(string name) => name != null && WaterNormalFileName.IsMatch(name);

		private static readonly Regex OceanPlainFileName = new(@"^ocean-(?<h>[0-9a-f]{16})\.glb\z", RegexOptions.CultureInvariant);
		// Names of the layout before ADR 0078 (ADR 0070, superseded in part by 0078): no longer written, but still ours, so that cleanup removes them once the
		// index stops naming them and the retention time has passed.
		private static readonly Regex OceanRingFileName = new(@"^ocean-ring-(?<x>0|[1-9][0-9]{0,9})-(?<y>0|[1-9][0-9]{0,9})-(?<h>[0-9a-f]{16})\.glb\z", RegexOptions.CultureInvariant);
		private static readonly Regex OceanFarFileName = new(@"^ocean-far-(?<h>[0-9a-f]{16})\.glb\z", RegexOptions.CultureInvariant);

		/// <summary>The plain ocean tile's name for these bytes (ADR 0078): <c>ocean-&lt;first 16 hex digits of SHA-256&gt;.glb</c>.</summary>
		internal static string OceanPlainNameFor(ReadOnlySpan<byte> content) => $"ocean-{Hash(content)}.glb";

		/// <summary>Whether a name is our plain ocean tile name.</summary>
		internal static bool IsOceanPlainName(string name) => name != null && OceanPlainFileName.IsMatch(name);

		/// <summary>Whether a name is one of the superseded ocean ring or far tile names (ADR 0070): never written now, still removed by cleanup.</summary>
		internal static bool IsSupersededOceanName(string name) => name != null && (OceanRingFileName.IsMatch(name) || OceanFarFileName.IsMatch(name));

		/// <summary>Whether a name is one of our ocean tile names: the plain tile, or a ring or far tile of an earlier layout.</summary>
		internal static bool IsOceanName(string name) => IsOceanPlainName(name) || IsSupersededOceanName(name);

		/// <summary>Every name cleanup may ever remove: a content name of ours (terrain, structure or plants), a look file name, a water normal map name or an ocean tile name.</summary>
		internal static bool IsOwnedName(string name) => ParseOwnedName(name) != null || IsEnvironmentName(name) || IsWaterNormalName(name) || IsOceanName(name);

		/// <summary>The content file name of a node with these bytes: <c>&lt;z&gt;-&lt;x&gt;-&lt;y&gt;-&lt;first 16 hex digits of SHA-256&gt;.glb</c>.</summary>
		internal static string NameFor(NodeKey key, ReadOnlySpan<byte> content) =>
			string.Create(CultureInfo.InvariantCulture, $"{key.Zoom}-{key.X}-{key.Y}-{Hash(content)}.glb");

		/// <summary>
		/// The structure content file name of a node with these bytes (ADR 0060):
		/// <c>&lt;z&gt;-&lt;x&gt;-&lt;y&gt;-structure-&lt;first 16 hex digits of SHA-256&gt;.glb</c>.
		/// </summary>
		internal static string StructureNameFor(NodeKey key, ReadOnlySpan<byte> content) =>
			string.Create(CultureInfo.InvariantCulture, $"{key.Zoom}-{key.X}-{key.Y}-structure-{Hash(content)}.glb");

		/// <summary>
		/// The plant content file name of a node with these bytes (ADR 0080):
		/// <c>&lt;z&gt;-&lt;x&gt;-&lt;y&gt;-plants-&lt;first 16 hex digits of SHA-256&gt;.glb</c>.
		/// </summary>
		internal static string PlantsNameFor(NodeKey key, ReadOnlySpan<byte> content) =>
			string.Create(CultureInfo.InvariantCulture, $"{key.Zoom}-{key.X}-{key.Y}-plants-{Hash(content)}.glb");

		internal static string Hash(ReadOnlySpan<byte> content) =>
			Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content), 0, 8);

		/// <summary>The node a content name belongs to, or null when it is not one of ours (wrong shape, out of range, or not aligned).</summary>
		internal static NodeKey? ParseName(string name) => Parse(ContentName, name);

		/// <summary>The node a structure content name belongs to, or null when it is not one of our structure names.</summary>
		internal static NodeKey? ParseStructureName(string name) => Parse(StructureContentName, name);

		/// <summary>The node a plant content name belongs to (ADR 0080), or null when it is not one of our plant content names.</summary>
		internal static NodeKey? ParsePlantsName(string name) => Parse(PlantsContentName, name);

		/// <summary>The node of any content name of ours, terrain, structure or plants: the names cleanup may ever remove (ADR 0058, 0060, 0080).</summary>
		internal static NodeKey? ParseOwnedName(string name) => ParseName(name) ?? ParseStructureName(name) ?? ParsePlantsName(name);

		private static NodeKey? Parse(Regex pattern, string name) {
			if (name == null) return null;
			var match = pattern.Match(name);
			if (!match.Success) return null;
			int z = int.Parse(match.Groups["z"].Value, CultureInfo.InvariantCulture);
			if (!int.TryParse(match.Groups["x"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int x)
				|| !int.TryParse(match.Groups["y"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int y)) return null;
			var key = NodeKey.Holding(x, y, z);
			return key.X == x && key.Y == y ? key : null;
		}

		/// <summary>The hash part of a content name, terrain or structure.</summary>
		internal static string HashOf(string name) {
			var match = ContentName.Match(name);
			if (!match.Success) match = StructureContentName.Match(name);
			if (!match.Success) match = PlantsContentName.Match(name);
			if (!match.Success) match = EnvironmentFileName.Match(name);
			if (!match.Success) match = WaterNormalFileName.Match(name);
			if (!match.Success) match = OceanPlainFileName.Match(name);
			if (!match.Success) match = OceanRingFileName.Match(name);
			return (match.Success ? match : OceanFarFileName.Match(name)).Groups["h"].Value;
		}

		/// <summary>A refinement hint: 0 for a region tile, 8 * 2^(zoom-1) metres above it.</summary>
		internal static double GeometricError(int zoom) => zoom <= 1 ? 0 : 8d * (1L << (zoom - 1));

		/// <summary>
		/// The published geometric error of each node: the largest of its zoom's <see cref="GeometricError(int)"/>, its structure's
		/// coarsening error and its children's published errors, so a node is never below its zoom's error and never below a child's.
		/// </summary>
		internal static Dictionary<NodeKey, double> GeometricErrors(IReadOnlyDictionary<NodeKey, TileEntry> nodes) {
			var errors = new Dictionary<NodeKey, double>();
			foreach (var key in nodes.Keys.OrderBy(k => k)) {
				var entry = nodes[key];
				double error = Math.Max(GeometricError(key.Zoom), entry.Structure != null ? entry.StructureError : 0);
				foreach (var child in key.Children())
					if (errors.TryGetValue(child, out double e)) error = Math.Max(error, e);
				errors[key] = error;
			}
			return errors;
		}

		/// <summary>
		/// The <c>tileset.json</c> bytes for <paramref name="nodes"/> (every zoom from 1 to <paramref name="maxZoom"/>), nested as the quadtree.
		/// </summary>
		/// <param name="environment">The look file's name, written as the root's <c>extras.anaximander.environment</c>; null for none.</param>
		/// <param name="waterNormal">The water normal map's name (ADR 0068), the root's <c>extras.anaximander.waterNormal</c>; null for none.</param>
		/// <param name="ocean">The plain ocean tile (ADR 0078): a child of the root beside the region tree, its height named by the root's <c>extras.anaximander.ocean</c>; null for none.</param>
		/// <param name="version">The index's <c>asset.tilesetVersion</c>; <see cref="Version"/> when null.</param>
		internal static byte[] Write(IReadOnlyDictionary<NodeKey, TileEntry> nodes, int maxZoom, string environment = null, string waterNormal = null,
				IReadOnlyList<OceanTile> ocean = null, string version = null) {
			ocean = ocean is { Count: > 0 } ? ocean.OrderBy(t => t.Name, StringComparer.Ordinal).ToList() : null;
			// Each node's box covers its contents as they are and its descendants' boxes: nothing is assumed to reach past the square.
			var ranges = new Dictionary<NodeKey, (double Min, double Max)>();
			var extents = new Dictionary<NodeKey, Extent>();
			foreach (var key in nodes.Keys.OrderBy(k => k)) {
				var entry = nodes[key];
				double min = entry.MinUp, max = entry.MaxUp;
				var extent = entry.Reach ?? Extent.Square(key.Size);
				foreach (var child in key.Children()) {
					if (ranges.TryGetValue(child, out var r)) { min = Math.Min(min, r.Min); max = Math.Max(max, r.Max); }
					if (extents.TryGetValue(child, out var e)) extent = extent.Union(e.Shifted(256d * (child.X - key.X), 256d * (child.Y - key.Y)));
				}
				ranges[key] = (min, max);
				extents[key] = extent;
			}
			var tops = nodes.Keys.Where(k => k.Zoom == maxZoom).OrderBy(k => k).ToList();
			var errors = GeometricErrors(nodes);
			double rootError = 2 * Math.Max(Math.Max(GeometricError(maxZoom), 8), tops.Count == 0 ? 0 : tops.Max(k => errors[k]));
			using var stream = new MemoryStream();
			using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true })) {
				w.WriteStartObject();
				w.WriteStartObject("asset"); w.WriteString("version", "1.1"); w.WriteString("tilesetVersion", version ?? Version); w.WriteString("generator", "Anaximander2");
				w.WriteEndObject();
				w.WriteNumber("geometricError", rootError);
				w.WriteStartObject("root");
				w.WriteStartArray("transform"); foreach (double v in Translation(0, 0)) w.WriteNumberValue(v); w.WriteEndArray();
				// The root's box spans its children in the grid frame.
				if (tops.Count == 0) Box(w, 0, 0, 0, 0, 0, 0);
				else {
					var all = tops.Select(k => extents[k].Shifted(256d * k.X, 256d * k.Y)).Aggregate((a, b) => a.Union(b));
					double low = ranges.Where(p => p.Key.Zoom == maxZoom).Min(p => p.Value.Min), high = ranges.Where(p => p.Key.Zoom == maxZoom).Max(p => p.Value.Max);
					// The ocean's tiles are children too, so the root's box covers them (a tile is not drawn when its parent's box is out of view).
					if (ocean != null) {
						foreach (var t in ocean) all = all.Union(t.Area);
						low = Math.Min(low, OceanMesh.Height); high = Math.Max(high, OceanMesh.Height);
					}
					Box(w, all.MinX, all.MinY, low, all.MaxX, all.MaxY, high);
				}
				w.WriteNumber("geometricError", rootError);
				w.WriteString("refine", "REPLACE");
				if (environment != null || waterNormal != null || ocean != null) {
					w.WriteStartObject("extras"); w.WriteStartObject("anaximander");
					if (environment != null) w.WriteString("environment", environment);
					if (waterNormal != null) w.WriteString("waterNormal", waterNormal);
					// The ocean's level, for the page's haze over the void.
					if (ocean != null) { w.WriteStartObject("ocean"); w.WriteNumber("height", OceanMesh.Height); w.WriteEndObject(); }
					w.WriteEndObject(); w.WriteEndObject();
				}
				w.WriteStartArray("children");
				foreach (var top in tops) Node(w, top, 0, 0);
				if (ocean != null) foreach (var tile in ocean) OceanNode(w, tile);
				w.WriteEndArray();
				w.WriteEndObject();
				w.WriteEndObject();

				static void OceanNode(Utf8JsonWriter writer, OceanTile tile) {
					writer.WriteStartObject();
					writer.WriteStartArray("transform"); foreach (double v in Translation(tile.Area.MinX, tile.Area.MinY)) writer.WriteNumberValue(v); writer.WriteEndArray();
					Box(writer, 0, 0, OceanMesh.Height, tile.Area.MaxX - tile.Area.MinX, tile.Area.MaxY - tile.Area.MinY, OceanMesh.Height);
					writer.WriteNumber("geometricError", 0);
					writer.WriteString("refine", "REPLACE");
					writer.WriteStartObject("content"); writer.WriteString("uri", tile.Name); writer.WriteEndObject();
					writer.WriteStartObject("extras"); writer.WriteStartObject("anaximander"); writer.WriteStartObject("ocean");
					writer.WriteString("kind", "plain");
					writer.WriteString("source", tile.Source);
					writer.WriteEndObject(); writer.WriteEndObject(); writer.WriteEndObject();
					writer.WriteEndObject();
				}

				void Node(Utf8JsonWriter writer, NodeKey key, double parentX, double parentY) {
					double x = 256d * key.X, y = 256d * key.Y;
					var range = ranges[key];
					writer.WriteStartObject();
					writer.WriteStartArray("transform"); foreach (double v in Translation(x - parentX, y - parentY)) writer.WriteNumberValue(v); writer.WriteEndArray();
					var extent = extents[key];
					Box(writer, extent.MinX, extent.MinY, range.Min, extent.MaxX, extent.MaxY, range.Max);
					writer.WriteNumber("geometricError", errors[key]);
					writer.WriteString("refine", "REPLACE");
					// A node with structures or plants holds several contents (3D Tiles 1.1, ADR 0060, 0080): the terrain first, then the structure
					// mesh, then the plants.
					if (nodes[key].Structure != null || nodes[key].Plants != null) {
						writer.WriteStartArray("contents");
						foreach (string uri in (ReadOnlySpan<string>)[nodes[key].Name, nodes[key].Structure, nodes[key].Plants])
							if (uri != null) { writer.WriteStartObject(); writer.WriteString("uri", uri); writer.WriteEndObject(); }
						writer.WriteEndArray();
					}
					else { writer.WriteStartObject("content"); writer.WriteString("uri", nodes[key].Name); writer.WriteEndObject(); }
					bool stale = nodes[key].StaleStructure && nodes[key].Structure != null;
					bool coarse = nodes[key].StructureError > 0 && nodes[key].Structure != null;
					if (stale || nodes[key].StructureFailures > 0 || coarse) {
						writer.WriteStartObject("extras"); writer.WriteStartObject("anaximander");
						if (stale) writer.WriteBoolean("staleStructure", true);
						if (nodes[key].StructureFailures > 0) writer.WriteNumber("structureFailures", nodes[key].StructureFailures);
						if (coarse) writer.WriteNumber("structureError", nodes[key].StructureError);
						writer.WriteEndObject(); writer.WriteEndObject();
					}
					var children = key.Children().Where(nodes.ContainsKey).ToList();
					if (children.Count > 0) {
						writer.WriteStartArray("children");
						foreach (var child in children) Node(writer, child, x, y);
						writer.WriteEndArray();
					}
					writer.WriteEndObject();
				}
			}
			return stream.ToArray();
		}

		private static double[] Translation(double x, double y) => new[] { 1d, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, x, y, 0, 1 };

		private static void Box(Utf8JsonWriter w, double minX, double minY, double minZ, double maxX, double maxY, double maxZ) {
			// At least half a metre thick, so a flat tile still has a volume.
			if (maxZ - minZ < 1) { double mid = (minZ + maxZ) / 2; minZ = mid - 0.5; maxZ = mid + 0.5; }
			w.WriteStartObject("boundingVolume");
			w.WriteStartArray("box");
			foreach (double v in new[] { (minX + maxX) / 2, (minY + maxY) / 2, (minZ + maxZ) / 2, (maxX - minX) / 2, 0, 0, 0, (maxY - minY) / 2, 0, 0, 0, (maxZ - minZ) / 2 })
				w.WriteNumberValue(v);
			w.WriteEndArray();
			w.WriteEndObject();
		}

		/// <summary>
		/// The index's <c>asset.tilesetVersion</c> (ADR 0060): the structure bake version its parents' structures were made with, so
		/// a later process keeps a parent's structure only when it would bake the same one. CesiumJS 1.148.1 appends it as <c>?v=</c> to the
		/// index's base path, so every content request carries it: harmless, as content names are content-addressed.
		/// </summary>
		internal static string Version => $"anaximander-structures-{Structures.StructureBake.BakeVersion}";
		/// <summary>The version of an index whose parents were made for <paramref name="cell"/> (ADR 0093): <see cref="Version"/> for auto, and another for each size,
		/// so a change of the setting makes the parents again (a parent does not say what coarsened it).</summary>
		internal static string VersionFor(DetailCell cell) => cell.IsAuto ? Version : $"{Version}-cell-{cell.Name}";

		/// <summary>The look file an index names (the root's <c>extras.anaximander.environment</c>), or null when none, not ours or unreadable.</summary>
		internal static string ReadEnvironmentName(ReadOnlySpan<byte> json) => ReadRootName(json, "environment", IsEnvironmentName);

		/// <summary>The water normal map an index names (the root's <c>extras.anaximander.waterNormal</c>), or null when none, not ours or unreadable.</summary>
		internal static string ReadWaterNormalName(ReadOnlySpan<byte> json) => ReadRootName(json, "waterNormal", IsWaterNormalName);

		private static readonly Regex OceanSource = new(@"^[0-9a-z.\-]{1,200}\z", RegexOptions.CultureInvariant);

		/// <summary>
		/// The plain ocean tile of an index written by <see cref="Write"/>: each child of the root whose content is our plain ocean tile
		/// name, with its recorded source and the extent its transform and box give. Anything else about a child is ignored, the ring and far tiles of
		/// an index from before ADR 0078 included (they are not carried into the next index; <see cref="ReadOceanNames"/> keeps them protected until the
		/// commit that stops naming them, and cleanup removes them later); an unreadable document gives none.
		/// </summary>
		internal static List<OceanTile> ReadOcean(ReadOnlySpan<byte> json) {
			var found = new List<OceanTile>();
			try {
				using var document = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { MaxDepth = 64 });
				if (!document.RootElement.TryGetProperty("root", out var root) || !root.TryGetProperty("children", out var children) || children.ValueKind != JsonValueKind.Array) return found;
				foreach (var tile in children.EnumerateArray()) {
					if (tile.ValueKind != JsonValueKind.Object || !tile.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Object
						|| !content.TryGetProperty("uri", out var uri) || uri.ValueKind != JsonValueKind.String) continue;
					string name = uri.GetString();
					if (!IsOceanPlainName(name) || !tile.TryGetProperty("extras", out var extras) || extras.ValueKind != JsonValueKind.Object
						|| !extras.TryGetProperty("anaximander", out var ours) || ours.ValueKind != JsonValueKind.Object
						|| !ours.TryGetProperty("ocean", out var ocean) || ocean.ValueKind != JsonValueKind.Object
						|| !ocean.TryGetProperty("source", out var source) || source.ValueKind != JsonValueKind.String || !OceanSource.IsMatch(source.GetString())
						|| !tile.TryGetProperty("transform", out var transform) || transform.ValueKind != JsonValueKind.Array || transform.GetArrayLength() != 16
						|| !tile.TryGetProperty("boundingVolume", out var volume) || !volume.TryGetProperty("box", out var box) || box.ValueKind != JsonValueKind.Array || box.GetArrayLength() != 12) continue;
					double west = transform[12].GetDouble(), south = transform[13].GetDouble(), halfX = Math.Abs(box[3].GetDouble()), halfY = Math.Abs(box[7].GetDouble());
					if (!double.IsFinite(west) || !double.IsFinite(south) || !double.IsFinite(halfX) || !double.IsFinite(halfY)) continue;
					var area = new Extent(west, south, west + 2 * halfX, south + 2 * halfY);
					found.Add(new OceanTile(name, source.GetString(), area));
				}
			}
			catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { found.Clear(); }
			return found;
		}

		/// <summary>
		/// Every ocean tile name an index lists as a child of its root (ADR 0078): the plain tile and the ring and far tiles of an index from before
		/// ADR 0078. Those are not reusable (see <see cref="ReadOcean"/>) but the index still names them, so they are protected until an index stops
		/// naming them. Names only; an unreadable document gives none.
		/// </summary>
		internal static List<string> ReadOceanNames(ReadOnlySpan<byte> json) {
			var found = new List<string>();
			try {
				using var document = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { MaxDepth = 64 });
				if (!document.RootElement.TryGetProperty("root", out var root) || !root.TryGetProperty("children", out var children) || children.ValueKind != JsonValueKind.Array) return found;
				foreach (var tile in children.EnumerateArray()) {
					if (tile.ValueKind != JsonValueKind.Object || !tile.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Object
						|| !content.TryGetProperty("uri", out var uri) || uri.ValueKind != JsonValueKind.String) continue;
					string name = uri.GetString();
					if (IsOceanName(name) && !found.Contains(name)) found.Add(name);
				}
			}
			catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { found.Clear(); }
			return found;
		}

		private static string ReadRootName(ReadOnlySpan<byte> json, string property, Func<string, bool> isOurs) {
			try {
				using var document = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { MaxDepth = 64 });
				return document.RootElement.TryGetProperty("root", out var root) && root.ValueKind == JsonValueKind.Object
					&& root.TryGetProperty("extras", out var extras) && extras.ValueKind == JsonValueKind.Object
					&& extras.TryGetProperty("anaximander", out var ours) && ours.ValueKind == JsonValueKind.Object
					&& ours.TryGetProperty(property, out var name) && name.ValueKind == JsonValueKind.String && isOurs(name.GetString())
					? name.GetString() : null;
			}
			catch (JsonException) { return null; }
		}

		/// <summary>The <c>asset.tilesetVersion</c> of an index, or null when it has none or cannot be read.</summary>
		internal static string ReadVersion(ReadOnlySpan<byte> json) {
			try {
				using var document = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { MaxDepth = 64 });
				return document.RootElement.TryGetProperty("asset", out var asset) && asset.ValueKind == JsonValueKind.Object
					&& asset.TryGetProperty("tilesetVersion", out var version) && version.ValueKind == JsonValueKind.String ? version.GetString() : null;
			}
			catch (JsonException) { return null; }
		}

		/// <summary>
		/// The nodes of an index written by <see cref="Write"/>: every terrain content whose URI is one of our names for its own node (a single
		/// <c>content</c>, or the first of <c>contents</c> with an optional structure content of the same node second and an optional plant content of the
		/// same node last), with the box's height range
		/// (which covers its descendants too, so it is a safe stand-in for the content's). Throws <see cref="InvalidDataException"/> when the
		/// document is not such an index.
		/// </summary>
		internal static Dictionary<NodeKey, TileEntry> Read(ReadOnlySpan<byte> json) {
			var nodes = new Dictionary<NodeKey, TileEntry>();
			try {
				using var document = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { MaxDepth = 64 });
				var root = document.RootElement.GetProperty("root");
				static string Uri(JsonElement content) =>
					content.ValueKind == JsonValueKind.Object && content.TryGetProperty("uri", out var uri) && uri.ValueKind == JsonValueKind.String ? uri.GetString() : null;
				void Visit(JsonElement tile) {
					string name = null, structure = null, plants = null;
					if (tile.TryGetProperty("content", out var content)) name = Uri(content);
					else if (tile.TryGetProperty("contents", out var contents) && contents.ValueKind == JsonValueKind.Array && contents.GetArrayLength() is >= 1 and <= 3) {
						name = Uri(contents[0]);
						// After the terrain: an optional structure content, then an optional plant content (ADR 0080).
						for (int i = 1; i < contents.GetArrayLength(); ++i) {
							string uri = Uri(contents[i]);
							if (ParsePlantsName(uri) != null) plants ??= uri;
							else if (i == 1) structure = uri;
						}
					}
					if (ParseName(name) is NodeKey key && tile.TryGetProperty("boundingVolume", out var volume) && volume.TryGetProperty("box", out var box)
						&& box.GetArrayLength() == 12) {
						double center = box[2].GetDouble(), half = Math.Abs(box[11].GetDouble());
						double cx = box[0].GetDouble(), hx = Math.Abs(box[3].GetDouble()), cy = box[1].GetDouble(), hy = Math.Abs(box[7].GetDouble());
						if (ParseStructureName(structure) != key) structure = null;
						if (ParsePlantsName(plants) != key) plants = null;
						bool stale = false;
						int failures = 0;
						double structureError = 0;
						if (tile.TryGetProperty("extras", out var extras) && extras.ValueKind == JsonValueKind.Object
							&& extras.TryGetProperty("anaximander", out var ours) && ours.ValueKind == JsonValueKind.Object) {
							stale = structure != null && ours.TryGetProperty("staleStructure", out var flag) && flag.ValueKind == JsonValueKind.True;
							if (ours.TryGetProperty("structureFailures", out var count) && count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out int n) && n > 0)
								failures = n;
							if (structure != null && ours.TryGetProperty("structureError", out var coarse) && coarse.ValueKind == JsonValueKind.Number
								&& coarse.TryGetDouble(out double e) && double.IsFinite(e) && e > 0)
								structureError = e;
						}
						Extent? reach = null;
						if (double.IsFinite(cx) && double.IsFinite(hx) && double.IsFinite(cy) && double.IsFinite(hy)) {
							var read = new Extent(cx - hx, cy - hy, cx + hx, cy + hy);
							if (read != Extent.Square(key.Size)) reach = read;
						}
						if (double.IsFinite(center) && double.IsFinite(half))
							nodes[key] = new TileEntry(name, center - half, center + half, structure, stale, failures, structureError, reach, Plants: plants);
					}
					if (tile.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
						foreach (var child in children.EnumerateArray()) Visit(child);
				}
				Visit(root);
			}
			catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or IndexOutOfRangeException) {
				throw new InvalidDataException("Not an Anaximander tileset index.", e);
			}
			return nodes;
		}
	}
}
