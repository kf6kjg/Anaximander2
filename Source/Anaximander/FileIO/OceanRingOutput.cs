using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.Eep;

namespace Anaximander {
	/// <summary>
	/// The ocean ring's base tiles on disk (ADR 0051): which ones are ours, and the only code that writes or removes them. Runs inside the serialized
	/// update and the output lease (ADR 0018), like every other output write.
	/// <para>
	/// <b>Ownership.</b> A ring tile is ours when its exact file name is listed in the manifest <see cref="ManifestName"/> in MapTilePath (lines
	/// <c>X,Y name</c>), which this class alone writes, atomically. A file at a ring position that is not listed is ours only when that position was a
	/// region's tile of ours (the caller's former region positions: the previous committed membership and the earlier failed attempts in server mode,
	/// the reverse lookups read before a startup's renders), which ADR 0011's cleanup would have removed anyway. Anything else at a ring position,
	/// a symbolic link or a directory included, is the operator's: it is never overwritten or deleted, and is reported once per position.
	/// </para>
	/// <para>
	/// <b>Order.</b> The manifest first grows by every tile about to be written (so a crash or cancellation after a write still finds the file
	/// recognized), then the tiles are written (each atomic, ADR 0017), then stale ring tiles of ours are removed (never a file that is now a region's
	/// own tile), then the manifest is rewritten to exactly the ring tiles of ours. An empty manifest is deleted, so with environments disabled
	/// nothing of the ring remains. The manifest is not a transaction across files: after an interruption it can list a tile not yet written, which
	/// the next update writes or drops.
	/// </para>
	/// </summary>
	internal sealed class OceanRingOutput {
		private static readonly log4net.ILog LOG = log4net.LogManager.GetLogger(typeof(OceanRingOutput));
		internal const string ManifestName = ".anaximander.ocean-ring";
		private const string Header = "anaximander-ocean-ring 1";

		private readonly TileImageWriter _writer;
		private readonly Func<(int X, int Y), IReadOnlyCollection<(int X, int Y)>, CancellationToken, Task<DirectBitmap>> _render;
		private readonly int _maxParallelism;
		private readonly HashSet<(int X, int Y)> _warned = new();
		// Replaced wholesale, never mutated, so IsOwnedTile may be read from the startup's parallel renders.
		private volatile Dictionary<string, (int X, int Y)> _owned;

		/// <param name="render">Draws the ring tile at a position next to the given regions (its neighbours).</param>
		/// <param name="maxParallelism">Tiles drawn at once (the configured MaxParallelism; -1 is unbounded).</param>
		internal OceanRingOutput(TileImageWriter writer, Func<(int X, int Y), IReadOnlyCollection<(int X, int Y)>, CancellationToken, Task<DirectBitmap>> render,
				int maxParallelism = 1) {
			_writer = writer ?? throw new ArgumentNullException(nameof(writer));
			_render = render ?? throw new ArgumentNullException(nameof(render));
			_maxParallelism = maxParallelism == 0 ? 1 : maxParallelism;
			_owned = ReadManifest();
		}

		internal string ManifestPath => Path.Combine(_writer.TileFolder, ManifestName);

		/// <summary>The ring tiles of ours as last written or read: file name to position.</summary>
		internal IReadOnlyDictionary<string, (int X, int Y)> Owned => _owned;

		/// <summary>True when the base tile at (<paramref name="x"/>, <paramref name="y"/>) is a ring tile of ours, so that an offline region newly
		/// at that position does not take it for its own earlier tile.</summary>
		internal bool IsOwnedTile(int x, int y) => _owned.ContainsKey(_writer.TileFileName(x, y, 1));

		/// <summary>What an update left: every ring position (kept from base-tile cleanup whoever holds it), the positions holding a ring tile of
		/// ours (zoom leaves), and the positions whose base tile this update wrote or removed (their ancestors are regenerated).</summary>
		internal sealed record Result(IReadOnlySet<(int X, int Y)> Ring, IReadOnlySet<(int X, int Y)> Live, IReadOnlySet<(int X, int Y)> Changed);

		private enum Kind { Missing, Regular, Other }

		private static Kind Inspect(string path) {
			var info = new FileInfo(path);
			if (info.LinkTarget != null || Directory.Exists(path)) return Kind.Other;
			if (!info.Exists) return Kind.Missing;
			return (info.Attributes & FileAttributes.ReparsePoint) != 0 ? Kind.Other : Kind.Regular;
		}

		/// <summary>
		/// Brings the ring up to date for the regions at <paramref name="regions"/>: with <paramref name="enabled"/> false there is no ring and every
		/// ring tile of ours is removed. <paramref name="evaluate"/> limits redrawing to those positions (null: the whole ring); ring positions without a
		/// tile of ours are always drawn, and stale ring tiles of ours are always removed.
		/// </summary>
		internal async Task<Result> UpdateAsync(bool enabled, IReadOnlySet<(int X, int Y)> regions, IReadOnlySet<(int X, int Y)> formerRegions,
				IEnumerable<(int X, int Y)> evaluate, CancellationToken cancellationToken) {
			ArgumentNullException.ThrowIfNull(regions);
			cancellationToken.ThrowIfCancellationRequested();
			formerRegions ??= new HashSet<(int X, int Y)>();
			var old = ReadManifest();
			var ring = enabled ? OceanRing.Positions(regions) : new HashSet<(int X, int Y)>();
			var consider = evaluate == null ? new HashSet<(int X, int Y)>(ring) : evaluate.Where(ring.Contains).ToHashSet();
			foreach (var p in ring) {
				string name = _writer.TileFileName(p.X, p.Y, 1);
				if (!old.TryGetValue(name, out var at) || at != p || Inspect(Path.Combine(_writer.TileFolder, name)) != Kind.Regular) consider.Add(p);
			}
			var writes = new List<(int X, int Y)>();
			var foreign = new List<string>();
			foreach (var p in consider.Order()) {
				string name = _writer.TileFileName(p.X, p.Y, 1);
				var kind = Inspect(Path.Combine(_writer.TileFolder, name));
				bool ours = kind == Kind.Missing || kind == Kind.Regular && (old.TryGetValue(name, out var at) && at == p || formerRegions.Contains(p));
				if (ours) { writes.Add(p); continue; }
				foreign.Add(name); // listed earlier but replaced since (a link or a directory now): no longer ours
				lock (_warned)
					if (_warned.Add(p))
						LOG.Warn($"Ocean ring position {p.X},{p.Y} holds '{name}', which this application did not write; leaving it untouched (ADR 0051).");
			}
			var regionNames = regions.Select(r => _writer.TileFileName(r.X, r.Y, 1)).ToHashSet(StringComparer.Ordinal);
			var pending = new Dictionary<string, (int X, int Y)>(old, StringComparer.Ordinal);
			foreach (var p in writes) pending[_writer.TileFileName(p.X, p.Y, 1)] = p;
			foreach (string name in foreign) pending.Remove(name);
			// Stale: listed, but no longer a ring position, or named by another naming scheme or format than the current one.
			var stale = pending.Where(e => !ring.Contains(e.Value) || e.Key != _writer.TileFileName(e.Value.X, e.Value.Y, 1)).ToArray();
			var onDisk = old;
			if (!SameEntries(pending, old)) { WriteManifest(pending, cancellationToken); onDisk = pending; }
			var changed = new HashSet<(int X, int Y)>();
			var options = new ParallelOptions { MaxDegreeOfParallelism = _maxParallelism, CancellationToken = cancellationToken };
			await Parallel.ForEachAsync(writes, options, async (p, ct) => {
				using var tile = await _render(p, OceanRing.Neighbours(p, regions), ct).ConfigureAwait(false);
				ct.ThrowIfCancellationRequested();
				_writer.WriteTile(p.X, p.Y, 1, Guid.Empty, tile.Bitmap, ct);
			}).ConfigureAwait(false);
			changed.UnionWith(writes);
			var final = new Dictionary<string, (int X, int Y)>(pending, StringComparer.Ordinal);
			foreach (var (name, p) in stale) {
				cancellationToken.ThrowIfCancellationRequested();
				final.Remove(name);
				// A ring tile of ours that a region now holds is that region's own tile (just rendered over it): leave the file.
				if (regionNames.Contains(name)) continue;
				string path = Path.Combine(_writer.TileFolder, name);
				if (Inspect(path) != Kind.Regular) continue;
				File.Delete(path);
				changed.Add(p);
			}
			if (!SameEntries(final, onDisk)) WriteManifest(final, cancellationToken);
			_owned = final;
			var live = final.Where(e => ring.Contains(e.Value) && Inspect(Path.Combine(_writer.TileFolder, e.Key)) == Kind.Regular).Select(e => e.Value).ToHashSet();
			return new Result(ring, live, changed);
		}

		private static bool SameEntries(Dictionary<string, (int X, int Y)> a, Dictionary<string, (int X, int Y)> b) =>
			a.Count == b.Count && a.All(e => b.TryGetValue(e.Key, out var v) && v == e.Value);

		/// <summary>A name the manifest may own: a plain file name in MapTilePath with an image extension, never a hidden file or the ocean tile.</summary>
		private bool Acceptable(string name) => name.Length is > 0 and < 256 && name == Path.GetFileName(name) && !name.StartsWith('.')
			&& name.IndexOfAny(new[] { '/', '\\', '\0' }) < 0 && name != _writer.OceanTileFileName
			&& (name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase));

		internal Dictionary<string, (int X, int Y)> ReadManifest() {
			var entries = new Dictionary<string, (int X, int Y)>(StringComparer.Ordinal);
			string path = ManifestPath;
			if (Inspect(path) != Kind.Regular) return entries;
			string[] lines;
			try { lines = File.ReadAllLines(path, Encoding.UTF8); }
			catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
				LOG.Warn("Cannot read the ocean ring manifest; no ring tile is treated as ours until it is rewritten.", error);
				return entries;
			}
			if (lines.Length == 0 || lines[0] != Header) {
				LOG.Warn("The ocean ring manifest is not recognized; no ring tile is treated as ours until it is rewritten.");
				return entries;
			}
			foreach (string line in lines.Skip(1)) {
				if (line.Length == 0) continue;
				int space = line.IndexOf(' ');
				var coordinates = space > 0 ? line[..space].Split(',') : Array.Empty<string>();
				string name = space > 0 ? line[(space + 1)..] : "";
				if (coordinates.Length == 2 && int.TryParse(coordinates[0], NumberStyles.None, CultureInfo.InvariantCulture, out int x)
					&& int.TryParse(coordinates[1], NumberStyles.None, CultureInfo.InvariantCulture, out int y)
					&& x <= OceanRing.MaxCoordinate && y <= OceanRing.MaxCoordinate && Acceptable(name)) entries[name] = (x, y);
				else LOG.Warn("Ignoring an unrecognized line of the ocean ring manifest.");
			}
			return entries;
		}

		private void WriteManifest(Dictionary<string, (int X, int Y)> entries, CancellationToken cancellationToken) {
			cancellationToken.ThrowIfCancellationRequested();
			if (entries.Count == 0) {
				if (Inspect(ManifestPath) == Kind.Regular) File.Delete(ManifestPath);
				return;
			}
			var text = new StringBuilder(Header).Append('\n');
			foreach (var (name, p) in entries.OrderBy(e => e.Key, StringComparer.Ordinal))
				text.Append(p.X.ToString(CultureInfo.InvariantCulture)).Append(',').Append(p.Y.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(name).Append('\n');
			byte[] bytes = Encoding.UTF8.GetBytes(text.ToString());
			AtomicFile.Write(ManifestPath, stream => stream.Write(bytes), cancellationToken);
		}
	}
}
