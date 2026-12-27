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
	/// The ocean ring's base tiles on disk (ADR 0051 and its amendment): which ones are ours, and the only code that writes or removes them. Runs
	/// inside the serialized update and the output lease (ADR 0018), like every other output write.
	/// <para>
	/// <b>Ownership.</b> As ADR 0011 treats tile names everywhere, a regular file at a ring position whose name is the <i>current</i> naming scheme's
	/// tile name there is ours: it may be redrawn (a lost manifest, a moved region's old image, an interrupted update all converge). Never touched:
	/// symbolic links, directories and anything that is not a non-empty regular file (FIFOs, sockets, devices and empty files: this application never
	/// writes an empty tile), and every name that is not a tile name. Such an entry is reported once per position per process.
	/// </para>
	/// <para>
	/// <b>The manifest</b> <see cref="ManifestName"/> in MapTilePath records, for each ring tile drawn, its position, the 8-bit mask of its neighbouring
	/// regions, the naming scheme and image format it was named under and the content key it was drawn with (frame, normal map, scale, format). A
	/// tile whose key and mask are unchanged and whose file is still a non-empty regular file is not redrawn; an entry outside the current ring is
	/// stale and its file removed. An entry's name is always computed from its recorded scheme and position, never read, so a manifest line cannot name
	/// any file but a tile; lines that fail this are ignored with one warning.
	/// </para>
	/// <para>
	/// <b>Order.</b> The manifest first grows by every tile about to be written, then the tiles are written (each atomic, ADR 0017), then stale tiles of
	/// ours are removed (never a name that is now a region's or a ring tile's own, compared ignoring case), then the manifest is rewritten to exactly the
	/// ring tiles of ours; an empty manifest is deleted. The positions an update wrote or removed are reported until <see cref="Commit"/>, so a retried
	/// update still regenerates the zoom ancestors of an earlier failed attempt's removals.
	/// </para>
	/// <para>
	/// <b>Ceiling.</b> A ring of more than <see cref="MaxRingTiles"/> positions is not drawn: the far tile serves all ocean, and one warning says so.
	/// </para>
	/// </summary>
	internal sealed class OceanRingOutput {
		private static readonly log4net.ILog LOG = log4net.LogManager.GetLogger(typeof(OceanRingOutput));
		internal const string ManifestName = ".anaximander.ocean-ring";
		private const string Header = "anaximander-ocean-ring 2";
		/// <summary>
		/// The largest ring drawn (ADR 0051 amendment). 2048 tiles are about 4.4 GB of PNG at 1024 px per region (about 2.2 bytes per pixel), 1.1 GB
		/// at 512 px, 0.6 GB as JPEG at 1024 px, and about 24 minutes of drawing on one core at 1024 px (0.7 s a tile), once (later updates redraw only
		/// changed tiles). That covers a grid of about 250 islands, or a contiguous grid of hundreds of thousands of regions (its ring is its perimeter);
		/// a grid of thousands of scattered single regions would otherwise add tens of gigabytes.
		/// </summary>
		internal const int MaxRingTiles = 2048;
		/// <summary>A larger manifest is not read (treated as unrecognized): at the ceiling it is under 100 kB.</summary>
		internal const long MaxManifestBytes = 64L << 20;
		/// <summary>Measured bytes per pixel of a ring tile (the tests' map; 512 and 1024 px): PNG at the fast level, JPEG at quality 75.</summary>
		internal const double PngBytesPerPixel = 2.2, JpegBytesPerPixel = 0.28;

		private readonly TileImageWriter _writer;
		private readonly Func<(int X, int Y), IReadOnlyCollection<(int X, int Y)>, CancellationToken, Task<DirectBitmap>> _render;
		private readonly Func<CancellationToken, Task<string>> _contentKey;
		private readonly int _maxParallelism;
		private readonly int _pixelScale;
		private readonly HashSet<(int X, int Y)> _warned = new();
		private readonly HashSet<(int X, int Y)> _uncommitted = new();
		private bool _ceilingWarned;
		// Replaced wholesale, never mutated, so IsOwnedTile may be read from the startup's parallel renders.
		private volatile Dictionary<string, Entry> _owned;

		/// <summary>One manifest entry: a ring tile drawn at (X, Y) for neighbour mask <see cref="Mask"/>, named by <see cref="Scheme"/> and
		/// <see cref="Format"/>, with content key <see cref="Key"/>; <see cref="Name"/> is computed from them.</summary>
		internal sealed record Entry(int X, int Y, int Mask, string Scheme, string Format, string Key) {
			internal string Name => TileImageWriter.SchemeFileName(Scheme, Format, X, Y, 1);
		}

		/// <param name="render">Draws the ring tile at a position next to the given regions (its neighbours).</param>
		/// <param name="contentKey">The key of what a ring tile depends on besides its position and neighbours: frame, normal map, scale and format.</param>
		/// <param name="maxParallelism">Tiles drawn at once (the configured MaxParallelism; -1 is unbounded).</param>
		internal OceanRingOutput(TileImageWriter writer, Func<(int X, int Y), IReadOnlyCollection<(int X, int Y)>, CancellationToken, Task<DirectBitmap>> render,
				Func<CancellationToken, Task<string>> contentKey, int pixelScale, int maxParallelism = 1) {
			_writer = writer ?? throw new ArgumentNullException(nameof(writer));
			_render = render ?? throw new ArgumentNullException(nameof(render));
			_contentKey = contentKey ?? throw new ArgumentNullException(nameof(contentKey));
			_pixelScale = pixelScale;
			_maxParallelism = maxParallelism == 0 ? 1 : maxParallelism;
			_owned = ReadManifest();
		}

		internal string ManifestPath => Path.Combine(_writer.TileFolder, ManifestName);

		/// <summary>The ring tiles of ours as last written or read: file name to entry.</summary>
		internal IReadOnlyDictionary<string, Entry> Owned => _owned;

		/// <summary>True when the base tile at (<paramref name="x"/>, <paramref name="y"/>) is listed as a ring tile of ours, so that an offline region
		/// newly at that position does not take it for its own earlier tile.</summary>
		internal bool IsOwnedTile(int x, int y) => _owned.ContainsKey(_writer.TileFileName(x, y, 1));

		/// <summary>What an update left: every ring position (kept from base-tile cleanup whoever holds it), the positions holding a ring tile of
		/// ours (zoom leaves), the positions whose base tile this or an uncommitted earlier update wrote or removed (their ancestors are regenerated),
		/// and how many tiles this update drew.</summary>
		internal sealed record Result(IReadOnlySet<(int X, int Y)> Ring, IReadOnlySet<(int X, int Y)> Live, IReadOnlySet<(int X, int Y)> Changed, int Drawn);

		/// <summary>
		/// What the 3D ocean is made from (ADR 0078): the far ocean tile as the 2D output wrote it, keyed by a hash of its bytes; the key is null
		/// when there is no far tile file. The ring tiles are no longer read: the 3D ocean is one plain tile of the far tile's mean colour.
		/// </summary>
		internal RegionTilesetOutput.OceanInput ThreeDInput() {
			string far = Path.Combine(_writer.TileFolder, _writer.OceanTileFileName);
			if (Inspect(far) != Kind.Regular) return new RegionTilesetOutput.OceanInput(null, null);
			byte[] bytes = File.ReadAllBytes(far);
			return new RegionTilesetOutput.OceanInput(Anaximander.Tiles3D.Tileset.Hash(bytes),
				() => SkiaSharp.SKBitmap.Decode(bytes) ?? throw new InvalidDataException("the far ocean tile is not an image"));
		}

		/// <summary>Every write of the update succeeded: forget the changed positions reported so far.</summary>
		internal void Commit() => _uncommitted.Clear();

		/// <summary>The estimated bytes of <paramref name="tiles"/> ring tiles at <paramref name="pixelScale"/> in <paramref name="format"/>.</summary>
		internal static double EstimatedBytes(int tiles, int pixelScale, string format) =>
			tiles * (double)pixelScale * pixelScale * (format == "PNG" ? PngBytesPerPixel : JpegBytesPerPixel);

		/// <summary>The key of an entry whose tile is yet to be drawn: no tile's, so a run that stops in between leaves nothing that looks up to date.</summary>
		private const string Undrawn = "0";

		/// <summary>
		/// A region's own tile is about to replace the ring's at (<paramref name="x"/>, <paramref name="y"/>): forget the entry, so that the file is not taken for the ring's
		/// when the region goes again, or stops answering, before the next update of the ring. Safe among parallel renders, not during <see cref="UpdateAsync"/>.
		/// </summary>
		internal void Disown(int x, int y, CancellationToken cancellationToken) {
			string name = _writer.TileFileName(x, y, 1);
			lock (_warned) {
				if (!_owned.ContainsKey(name)) return;
				var left = new Dictionary<string, Entry>(_owned, StringComparer.Ordinal);
				left.Remove(name);
				WriteManifest(left, cancellationToken);
				_owned = left;
			}
		}

		private enum Kind { Missing, Regular, Other }

		/// <summary>Missing; a non-empty regular file; or anything else (a link, a directory, an empty file, a FIFO, socket or device, which .NET shows
		/// as files of length 0).</summary>
		private static Kind Inspect(string path) {
			var info = new FileInfo(path);
			if (info.LinkTarget != null || Directory.Exists(path)) return Kind.Other;
			if (!info.Exists) return Kind.Missing;
			if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) return Kind.Other;
			return info.Length > 0 ? Kind.Regular : Kind.Other;
		}

		/// <summary>The neighbour mask of a position: bit i set when the i-th neighbour (rows from the south, west to east, the position itself
		/// skipped) is a region.</summary>
		internal static int Mask((int X, int Y) p, IReadOnlySet<(int X, int Y)> regions) {
			int mask = 0, bit = 0;
			for (int dy = -1; dy <= 1; ++dy)
				for (int dx = -1; dx <= 1; ++dx) {
					if (dx == 0 && dy == 0) continue;
					long x = (long)p.X + dx, y = (long)p.Y + dy;
					if (x >= 0 && y >= 0 && x <= OceanRing.MaxCoordinate && y <= OceanRing.MaxCoordinate && regions.Contains(((int)x, (int)y))) mask |= 1 << bit;
					++bit;
				}
			return mask;
		}

		/// <summary>
		/// Brings the ring up to date for the regions at <paramref name="regions"/>: with <paramref name="enabled"/> false, or a ring above
		/// <see cref="MaxRingTiles"/>, there is no ring and every ring tile of ours is removed. Only tiles whose key, mask or file changed are drawn.
		/// <para>
		/// <paramref name="cleanup"/> false (a member's position is unknown, ADR 0061; <paramref name="regions"/> then lacks it) holds every
		/// removal back: no ring tile of ours is deleted (its manifest entry stays) and a regular file that is not ours at a ring position is left
		/// as it is instead of being drawn over, since it may be the last tile of the member whose position is unknown.
		/// </para>
		/// </summary>
		/// <param name="redraw">Draw every ring tile, changed or not.</param>
		internal async Task<Result> UpdateAsync(bool enabled, IReadOnlySet<(int X, int Y)> regions, CancellationToken cancellationToken, bool cleanup = true, bool redraw = false) {
			ArgumentNullException.ThrowIfNull(regions);
			cancellationToken.ThrowIfCancellationRequested();
			var old = ReadManifest();
			var ring = enabled ? OceanRing.Positions(regions) : new HashSet<(int X, int Y)>();
			if (ring.Count > MaxRingTiles) {
				if (!_ceilingWarned) {
					_ceilingWarned = true;
					LOG.Warn($"The ocean ring would have {ring.Count} tiles, above the ceiling of {MaxRingTiles} (ADR 0051): it is not drawn and the repeating far ocean "
						+ "tile serves all ocean. The ring grows with the grid's coastline (8 tiles per lone region); grids with fewer separate islands stay below it.");
				}
				ring = new HashSet<(int X, int Y)>();
			}
			string scheme = _writer.TileNameFormat, format = _writer.ImageFormatName;
			string key = ring.Count > 0 ? await _contentKey(cancellationToken).ConfigureAwait(false) : null;
			var ringNames = new Dictionary<string, (int X, int Y)>(StringComparer.Ordinal);
			var writes = new List<Entry>();
			var keep = new List<Entry>();
			var foreign = new HashSet<string>(StringComparer.Ordinal);
			foreach (var p in ring.Order()) {
				string name = _writer.TileFileName(p.X, p.Y, 1);
				ringNames[name] = p;
				int mask = Mask(p, regions);
				var kind = Inspect(Path.Combine(_writer.TileFolder, name));
				if (kind == Kind.Other) {
					foreign.Add(name);
					lock (_warned)
						if (_warned.Add(p))
							LOG.Warn($"Ocean ring position {p.X},{p.Y} holds '{name}', which is not a regular tile file; leaving it untouched (ADR 0051).");
					continue;
				}
				if (!cleanup && kind == Kind.Regular && !old.ContainsKey(name)) {
					foreign.Add(name);
					lock (_warned)
						if (_warned.Add(p))
							LOG.Warn($"Ocean ring position {p.X},{p.Y} holds '{name}', which is not the ring's, while a member's position is unknown; leaving it untouched (ADR 0061).");
					continue;
				}
				var entry = new Entry(p.X, p.Y, mask, scheme, format, key);
				if (!redraw && kind == Kind.Regular && old.TryGetValue(name, out var known) && known == entry) keep.Add(entry);
				else writes.Add(entry);
			}
			var pending = new Dictionary<string, Entry>(old, StringComparer.Ordinal);
			foreach (string name in foreign) pending.Remove(name);
			foreach (var entry in writes) pending[entry.Name] = entry with { Key = Undrawn };
			// Stale: listed, but not a current ring tile name (no longer ring, or named by an earlier scheme or format).
			var stale = pending.Where(e => !ringNames.ContainsKey(e.Key)).ToArray();
			var onDisk = old;
			if (!SameEntries(pending, old)) { WriteManifest(pending, cancellationToken); onDisk = pending; }
			_owned = pending;
			if (writes.Count > 0)
				LOG.Info($"Ocean ring: {ring.Count} position(s), about {EstimatedBytes(ring.Count, _pixelScale, format) / 1e6:F0} MB as {format} at {_pixelScale} px; "
					+ $"drawing {writes.Count} tile(s), {keep.Count} unchanged.");
			var options = new ParallelOptions { MaxDegreeOfParallelism = _maxParallelism, CancellationToken = cancellationToken };
			await Parallel.ForEachAsync(writes, options, async (entry, ct) => {
				var p = (entry.X, entry.Y);
				using var share = RenderParallelism.Share(); // ADR 0085: the ring tiles drawn at once share the bound.
				using var tile = await _render(p, OceanRing.Neighbours(p, regions), ct).ConfigureAwait(false);
				ct.ThrowIfCancellationRequested();
				_writer.WriteTile(entry.X, entry.Y, 1, Guid.Empty, tile.Bitmap, ct, fastPng: true);
				lock (_uncommitted) _uncommitted.Add(p);
			}).ConfigureAwait(false);
			// Names a stale entry must never remove: a region's own tile and every current ring tile, ignoring case (a case-insensitive file system).
			var protectedNames = new HashSet<string>(regions.Select(r => _writer.TileFileName(r.X, r.Y, 1)), StringComparer.OrdinalIgnoreCase);
			protectedNames.UnionWith(ringNames.Keys);
			var final = new Dictionary<string, Entry>(pending, StringComparer.Ordinal);
			foreach (var entry in writes) final[entry.Name] = entry;
			foreach (var (name, entry) in stale) {
				cancellationToken.ThrowIfCancellationRequested();
				// Held back: the file and its manifest entry stay until every position is known (ADR 0061). A region's own tile is the one exception
				// to keeping the entry: dropping it deletes nothing, and it must not leave the region's tile looking like the ring's.
				if (!cleanup && !protectedNames.Contains(name)) continue;
				final.Remove(name);
				if (protectedNames.Contains(name)) continue;
				string path = Path.Combine(_writer.TileFolder, name);
				if (Inspect(path) != Kind.Regular) continue;
				File.Delete(path);
				_uncommitted.Add((entry.X, entry.Y));
			}
			if (!SameEntries(final, onDisk)) WriteManifest(final, cancellationToken);
			_owned = final;
			var live = keep.Concat(writes).Select(e => (e.X, e.Y)).ToHashSet();
			return new Result(ring, live, new HashSet<(int X, int Y)>(_uncommitted), writes.Count);
		}

		private static bool SameEntries(Dictionary<string, Entry> a, Dictionary<string, Entry> b) =>
			a.Count == b.Count && a.All(e => b.TryGetValue(e.Key, out var v) && v == e.Value);

		/// <summary>A name an entry may own: a tile name of its scheme that is never the manifest, the lock or the current ocean tile.</summary>
		private bool Acceptable(string name) => name != null && name == Path.GetFileName(name) && name is not ("." or "..")
			&& name != ManifestName && name != ".anaximander.server.lock" && !string.Equals(name, _writer.OceanTileFileName, StringComparison.OrdinalIgnoreCase);

		internal Dictionary<string, Entry> ReadManifest() {
			var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
			string path = ManifestPath;
			if (Directory.Exists(path)) {
				LOG.Warn($"The ocean ring manifest path {path} is a directory; no ring tile is treated as listed, and the ring cannot be recorded until it is removed.");
				return entries;
			}
			var kind = Inspect(path);
			if (kind == Kind.Missing) return entries;
			if (kind != Kind.Regular) { LOG.Warn("The ocean ring manifest is not a regular file; it is ignored."); return entries; }
			if (new FileInfo(path).Length > MaxManifestBytes) { LOG.Warn("The ocean ring manifest is too large to be ours; it is ignored."); return entries; }
			string[] lines;
			try { lines = File.ReadAllLines(path, Encoding.UTF8); }
			catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
				LOG.Warn("Cannot read the ocean ring manifest; no ring tile is treated as listed until it is rewritten.", error);
				return entries;
			}
			if (lines.Length == 0 || lines[0] != Header) {
				LOG.Warn("The ocean ring manifest is not recognized; no ring tile is treated as listed until it is rewritten.");
				return entries;
			}
			var schemes = new Dictionary<string, (string Format, string Scheme)>(StringComparer.Ordinal);
			var keys = new Dictionary<string, string>(StringComparer.Ordinal);
			int ignored = 0;
			foreach (string line in lines.Skip(1)) {
				if (line.Length == 0) continue;
				var parts = line.Split(' ', 4);
				if (parts[0] == "scheme" && parts.Length == 4 && parts[2] is "PNG" or "JPEG" && TileImageWriter.SchemeFileName(parts[3], parts[2], 0, 0, 1) != null) {
					schemes[parts[1]] = (parts[2], parts[3]);
					continue;
				}
				if (parts[0] == "key" && parts.Length == 3 && parts[2].Length is > 0 and <= 128 && parts[2].All(Uri.IsHexDigit)) { keys[parts[1]] = parts[2]; continue; }
				var position = parts[0].Split(',');
				if (parts.Length == 4 && position.Length == 2
					&& int.TryParse(position[0], NumberStyles.None, CultureInfo.InvariantCulture, out int x)
					&& int.TryParse(position[1], NumberStyles.None, CultureInfo.InvariantCulture, out int y)
					&& x <= OceanRing.MaxCoordinate && y <= OceanRing.MaxCoordinate
					&& int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int mask) && mask <= 255
					&& schemes.TryGetValue(parts[2], out var named) && keys.TryGetValue(parts[3], out string key)) {
					var entry = new Entry(x, y, mask, named.Scheme, named.Format, key);
					if (Acceptable(entry.Name)) { entries[entry.Name] = entry; continue; }
				}
				++ignored;
			}
			if (ignored > 0) LOG.Warn($"Ignoring {ignored} unrecognized line(s) of the ocean ring manifest; the files they name are not treated as listed.");
			return entries;
		}

		private void WriteManifest(Dictionary<string, Entry> entries, CancellationToken cancellationToken) {
			cancellationToken.ThrowIfCancellationRequested();
			if (Directory.Exists(ManifestPath))
				throw new IOException($"The ocean ring manifest path {ManifestPath} is a directory; remove it so that the ring can be recorded (ADR 0051).");
			if (entries.Count == 0) {
				if (Inspect(ManifestPath) == Kind.Regular) File.Delete(ManifestPath);
				return;
			}
			var schemes = new Dictionary<(string, string), int>();
			var keys = new Dictionary<string, int>(StringComparer.Ordinal);
			var text = new StringBuilder(Header).Append('\n');
			var body = new StringBuilder();
			foreach (var (_, e) in entries.OrderBy(e => e.Value.Y).ThenBy(e => e.Value.X).ThenBy(e => e.Key, StringComparer.Ordinal)) {
				if (!schemes.TryGetValue((e.Format, e.Scheme), out int s)) {
					schemes[(e.Format, e.Scheme)] = s = schemes.Count;
					text.Append("scheme ").Append(s.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(e.Format).Append(' ').Append(e.Scheme).Append('\n');
				}
				if (!keys.TryGetValue(e.Key, out int k)) {
					keys[e.Key] = k = keys.Count;
					text.Append("key ").Append(k.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(e.Key).Append('\n');
				}
				body.Append(e.X.ToString(CultureInfo.InvariantCulture)).Append(',').Append(e.Y.ToString(CultureInfo.InvariantCulture)).Append(' ')
					.Append(e.Mask.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(s.ToString(CultureInfo.InvariantCulture)).Append(' ')
					.Append(k.ToString(CultureInfo.InvariantCulture)).Append('\n');
			}
			byte[] bytes = Encoding.UTF8.GetBytes(text.Append(body).ToString());
			AtomicFile.Write(ManifestPath, stream => stream.Write(bytes), cancellationToken);
		}
	}
}
