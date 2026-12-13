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

	/// <summary>A published tile: its content file name and the height range of its content in its own frame.</summary>
	internal sealed record TileEntry(string Name, double MinUp, double MaxUp);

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

		/// <summary>The content file name of a node with these bytes: <c>&lt;z&gt;-&lt;x&gt;-&lt;y&gt;-&lt;first 16 hex digits of SHA-256&gt;.glb</c>.</summary>
		internal static string NameFor(NodeKey key, ReadOnlySpan<byte> content) =>
			string.Create(CultureInfo.InvariantCulture, $"{key.Zoom}-{key.X}-{key.Y}-{Hash(content)}.glb");

		internal static string Hash(ReadOnlySpan<byte> content) =>
			Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content), 0, 8);

		/// <summary>The node a content name belongs to, or null when it is not one of ours (wrong shape, out of range, or not aligned).</summary>
		internal static NodeKey? ParseName(string name) {
			if (name == null) return null;
			var match = ContentName.Match(name);
			if (!match.Success) return null;
			int z = int.Parse(match.Groups["z"].Value, CultureInfo.InvariantCulture);
			if (!int.TryParse(match.Groups["x"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int x)
				|| !int.TryParse(match.Groups["y"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int y)) return null;
			var key = NodeKey.Holding(x, y, z);
			return key.X == x && key.Y == y ? key : null;
		}

		/// <summary>The hash part of a content name.</summary>
		internal static string HashOf(string name) => ContentName.Match(name).Groups["h"].Value;

		/// <summary>A refinement hint: 0 for a region tile, 8 * 2^(zoom-1) metres above it.</summary>
		internal static double GeometricError(int zoom) => zoom <= 1 ? 0 : 8d * (1L << (zoom - 1));

		/// <summary>
		/// The <c>tileset.json</c> bytes for <paramref name="nodes"/> (every zoom from 1 to <paramref name="maxZoom"/>), nested as the quadtree.
		/// </summary>
		internal static byte[] Write(IReadOnlyDictionary<NodeKey, TileEntry> nodes, int maxZoom) {
			// Each node's box covers its content and its descendants.
			var ranges = new Dictionary<NodeKey, (double Min, double Max)>();
			foreach (var key in nodes.Keys.OrderBy(k => k)) {
				var entry = nodes[key];
				double min = entry.MinUp, max = entry.MaxUp;
				foreach (var child in key.Children())
					if (ranges.TryGetValue(child, out var r)) { min = Math.Min(min, r.Min); max = Math.Max(max, r.Max); }
				ranges[key] = (min, max);
			}
			var tops = nodes.Keys.Where(k => k.Zoom == maxZoom).OrderBy(k => k).ToList();
			double rootError = 2 * Math.Max(GeometricError(maxZoom), 8);
			using var stream = new MemoryStream();
			using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true })) {
				w.WriteStartObject();
				w.WriteStartObject("asset"); w.WriteString("version", "1.1"); w.WriteString("generator", "Anaximander2"); w.WriteEndObject();
				w.WriteNumber("geometricError", rootError);
				w.WriteStartObject("root");
				w.WriteStartArray("transform"); foreach (double v in Translation(0, 0)) w.WriteNumberValue(v); w.WriteEndArray();
				// The root's box spans its children in the grid frame.
				if (tops.Count == 0) Box(w, 0, 0, 0, 0, 0, 0);
				else {
					double minX = tops.Min(k => 256d * k.X), minY = tops.Min(k => 256d * k.Y);
					double maxX = tops.Max(k => 256d * k.X + k.Size), maxY = tops.Max(k => 256d * k.Y + k.Size);
					Box(w, minX, minY, ranges.Where(p => p.Key.Zoom == maxZoom).Min(p => p.Value.Min), maxX, maxY, ranges.Where(p => p.Key.Zoom == maxZoom).Max(p => p.Value.Max));
				}
				w.WriteNumber("geometricError", rootError);
				w.WriteString("refine", "REPLACE");
				w.WriteStartArray("children");
				foreach (var top in tops) Node(w, top, 0, 0);
				w.WriteEndArray();
				w.WriteEndObject();
				w.WriteEndObject();

				void Node(Utf8JsonWriter writer, NodeKey key, double parentX, double parentY) {
					double x = 256d * key.X, y = 256d * key.Y;
					var range = ranges[key];
					writer.WriteStartObject();
					writer.WriteStartArray("transform"); foreach (double v in Translation(x - parentX, y - parentY)) writer.WriteNumberValue(v); writer.WriteEndArray();
					Box(writer, 0, 0, range.Min, key.Size, key.Size, range.Max);
					writer.WriteNumber("geometricError", GeometricError(key.Zoom));
					writer.WriteString("refine", "REPLACE");
					writer.WriteStartObject("content"); writer.WriteString("uri", nodes[key].Name); writer.WriteEndObject();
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
		/// The nodes of an index written by <see cref="Write"/>: every content whose URI is one of our names for its own node, with the box's height
		/// range (which covers its descendants too, so it is a safe stand-in for the content's). Throws <see cref="InvalidDataException"/> when the
		/// document is not such an index.
		/// </summary>
		internal static Dictionary<NodeKey, TileEntry> Read(ReadOnlySpan<byte> json) {
			var nodes = new Dictionary<NodeKey, TileEntry>();
			try {
				using var document = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { MaxDepth = 64 });
				var root = document.RootElement.GetProperty("root");
				void Visit(JsonElement tile) {
					if (tile.TryGetProperty("content", out var content) && content.TryGetProperty("uri", out var uri) && uri.ValueKind == JsonValueKind.String) {
						string name = uri.GetString();
						if (ParseName(name) is NodeKey key && tile.TryGetProperty("boundingVolume", out var volume) && volume.TryGetProperty("box", out var box)
							&& box.GetArrayLength() == 12) {
							double center = box[2].GetDouble(), half = Math.Abs(box[11].GetDouble());
							if (double.IsFinite(center) && double.IsFinite(half)) nodes[key] = new TileEntry(name, center - half, center + half);
						}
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
