using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Threading;

namespace Anaximander;

// One lease per configured directory. The lifetime owner drains render/cleanup work before disposal.
internal sealed class ProcessedRegionStore : IDisposable {
    private readonly string _directory;
    private readonly FileStream _lease;
    private readonly Action<string> _warn;
    private bool _disposed;

    private ProcessedRegionStore(string directory, FileStream lease, Action<string> warn) {
        _directory = directory;
        _lease = lease;
        _warn = warn;
    }

    /// <summary>The store's full directory, where its other private files (the look salt, ADR 0069) are kept.</summary>
    internal string PrivateFolder => _directory;

    internal static ProcessedRegionStore TryOpen(string path, Action<string> warn) {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try {
            string directory = Path.GetFullPath(path);
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
            else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var lease = new FileStream(Path.Combine(directory, ".anaximander.processed.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return new ProcessedRegionStore(directory, lease, warn);
        } catch (Exception error) when (IsStoreError(error)) {
            warn($"Processed data store disabled for '{path}': {error.Message}");
            return null;
        }
    }

    internal IReadOnlyDictionary<ProcessedAssetKey, byte[]> Load(Guid regionId, int processorVersion,
        CancellationToken cancellationToken = default) {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        try {
            using var source = new FileStream(RegionPath(regionId), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return RegionTable.Read(source, regionId, processorVersion, cancellationToken);
        } catch (Exception error) when (IsStoreError(error)) {
            cancellationToken.ThrowIfCancellationRequested();
            _warn($"Recomputing processed data for region {regionId:D}: {error.Message}");
            return ReadOnlyDictionary<ProcessedAssetKey, byte[]>.Empty;
        }
    }

    // Only the render owner may call Commit, after its tile has completed successfully.
    internal void Commit(Guid regionId, int processorVersion, IReadOnlyDictionary<ProcessedAssetKey, byte[]> entries,
        CancellationToken cancellationToken = default) {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        try {
            AtomicFile.Write(RegionPath(regionId),
                stream => RegionTable.Write(stream, regionId, processorVersion, entries, cancellationToken), cancellationToken);
        } catch (Exception error) when (IsStoreError(error)) {
            cancellationToken.ThrowIfCancellationRequested();
            _warn($"Could not save processed data for region {regionId:D}: {error.Message}");
        }
    }

    private const string StructureHeader = "anaximander-structure3d 4";
    /// <summary>Format 5 (ADR 0080): format 4 with the published plant content's name and extent after the structure's. Only a bake with plants
    /// writes it, so a region without plants keeps its format 4 record and is not baked again.</summary>
    private const string PlantsHeader = "anaximander-structure3d 5";
    /// <summary>
    /// Follows either header with the cell sizes the output holds for (ADR 0093), separated by commas, <see cref="AnyCell"/> alone for all of them. Without it, as
    /// <c>auto</c> and every build before the setting write a record, or with the <c> limit-free</c> an unreleased build wrote: <c>auto</c> alone.
    /// </summary>
    private const string CellsMark = " cells ", UnreleasedMark = " limit-free";
    /// <summary>The mark of an output that does not depend on the cell size at all.</summary>
    internal const string AnyCell = "any";
    internal const string AutoCell = "auto";
    /// <summary><c>auto</c> for a bake that left no structure and was not coarsened past 2 m (ADR 0093 amended 2026-12-22); with <see cref="AutoCell"/> alone such a
    /// record may be of an earlier build that lost the structures near a shared edge.</summary>
    internal const string NarrowAuto = AutoCell + ",narrow";
    private const int MaxStructureRecordBytes = 16384;

    /// <summary>
    /// A region's structure reuse record (ADR 0060; format 4, ADR 0063): the input key, the published structure name (null for "none"),
    /// the missed reads, the published terrain content baked with it (null when the bake drew no drape, as a test's) and, with a name, the
    /// structure's extent and geometric error (a reused region is staged without reading its content back). <c>Cells</c> are the
    /// cell sizes the output holds for (ADR 0093), as <see cref="CellsMark"/> writes them.
    /// </summary>
    internal sealed record StructureRecord(string Key, string Name, IReadOnlyList<AssetMiss> Misses, string Terrain = null,
        Tiles3D.Structures.StructureBounds? Bounds = null, double Error = 0, string Plants = null, Tiles3D.Structures.StructureBounds? PlantsBounds = null, string Cells = AutoCell) {
        /// <summary>Whether the output holds for this cell size.</summary>
        internal bool HoldsFor(DetailCell cell) => Cells == AnyCell || Array.IndexOf(Cells.Split(','), cell.Name) >= 0;
    }

    /// <summary>
    /// The region's structure reuse record: the input key (64 lowercase hex digits), the published structure content name (null for "none")
    /// and the asset reads the bake missed (at most <see cref="AssetMisses.MaxRecorded"/>), or null when there is no usable record.
    /// A malformed record is ignored with a warning, as a malformed table is; a record of an older format is ignored quietly.
    /// </summary>
    internal StructureRecord LoadStructureRecord(Guid regionId, CancellationToken cancellationToken = default) {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        string path = StructurePath(regionId);
        try {
            using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (source.Length > MaxStructureRecordBytes) throw new InvalidDataException("The structure record is too large.");
            var buffer = new byte[source.Length];
            source.ReadExactly(buffer);
            var lines = System.Text.Encoding.UTF8.GetString(buffer).Split('\n');
            string cells = AutoCell;
            if (lines[0].EndsWith(UnreleasedMark, StringComparison.Ordinal)) lines[0] = lines[0][..^UnreleasedMark.Length];
            else if (lines[0].IndexOf(CellsMark, StringComparison.Ordinal) is > 0 and int mark) (lines[0], cells) = (lines[0][..mark], lines[0][(mark + CellsMark.Length)..]);
            if (lines.Length > 0 && lines[0].StartsWith("anaximander-structure3d ", StringComparison.Ordinal) && lines[0] != StructureHeader && lines[0] != PlantsHeader)
                return null;
            int plantLines = lines.Length > 0 && lines[0] == PlantsHeader ? 2 : 0, first = 7 + plantLines;
            if (lines.Length < 8 + plantLines || lines[0] != StructureHeader && lines[0] != PlantsHeader || lines[1] != regionId.ToString("D") || lines[^1] != ""
                || lines[2].Length != 64 || !IsLowerHex(lines[2]) || lines[3].Length == 0 || lines[3].Length > 256 || lines[4].Length == 0 || lines[4].Length > 256
                || !int.TryParse(lines[first - 1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int count)
                || count > AssetMisses.MaxRecorded || lines.Length != first + 1 + count)
                throw new InvalidDataException("Not a structure record of this region.");
            Tiles3D.Structures.StructureBounds? bounds = null;
            double error = 0;
            if (lines[4] == "none") { if (lines[5] != "none") throw new InvalidDataException("A structure record without a structure has an extent."); }
            else (bounds, error) = ParseExtent(lines[5], "structure");
            string plants = null;
            Tiles3D.Structures.StructureBounds? plantsBounds = null;
            if (plantLines > 0) {
                if (lines[6].Length == 0 || lines[6].Length > 256 || lines[6] == "none") throw new InvalidDataException("The structure record's plant content is malformed.");
                plants = lines[6];
                (plantsBounds, _) = ParseExtent(lines[7], "plant content");
            }
            var misses = new List<AssetMiss>(count);
            for (int i = 0; i < count; ++i) {
                var parts = lines[first + i].Split(' ');
                if (parts.Length != 3 || !Enum.TryParse<AssetMissKind>(parts[0], out var kind) || !Enum.IsDefined(kind) || int.TryParse(parts[0], out _)
                    || !Guid.TryParseExact(parts[1], "D", out var id) || id == Guid.Empty
                    || !int.TryParse(parts[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int arg))
                    throw new InvalidDataException("A missed read in the structure record is malformed.");
                misses.Add(new AssetMiss(kind, id, arg));
            }
            return new StructureRecord(lines[2], lines[4] == "none" ? null : lines[4], misses, lines[3] == "none" ? null : lines[3], bounds, error, plants, plantsBounds,
                cells);
        } catch (FileNotFoundException) {
            return null;
        } catch (Exception error) when (IsStoreError(error)) {
            cancellationToken.ThrowIfCancellationRequested();
            if (error is not DirectoryNotFoundException) _warn($"Rebaking structures for region {regionId:D}: {error.Message}");
            return null;
        }
    }

    /// <summary>An extent line: the reach, the heights and a geometric error (zero for a plant content's).</summary>
    private static (Tiles3D.Structures.StructureBounds Bounds, double Error) ParseExtent(string line, string what) {
        var values = line.Split(' ');
        var parsed = new double[7];
        if (values.Length != 7) throw new InvalidDataException($"The structure record's {what} extent is malformed.");
        for (int i = 0; i < 7; ++i)
            if (!double.TryParse(values[i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out parsed[i])
                || !double.IsFinite(parsed[i]))
                throw new InvalidDataException($"The structure record's {what} extent is malformed.");
        if (parsed[0] > parsed[2] || parsed[1] > parsed[3] || parsed[4] > parsed[5] || parsed[6] < 0)
            throw new InvalidDataException($"The structure record's {what} extent is malformed.");
        return (new Tiles3D.Structures.StructureBounds(new Tiles3D.Extent(parsed[0], parsed[1], parsed[2], parsed[3]), parsed[4], parsed[5]), parsed[6]);
    }

    private static string FormatExtent(Tiles3D.Structures.StructureBounds b, double error, string parameter) {
        double[] values = [b.Reach.MinX, b.Reach.MinY, b.Reach.MaxX, b.Reach.MaxY, b.MinUp, b.MaxUp, error];
        if (!Array.TrueForAll(values, double.IsFinite)) throw new ArgumentException("The extent is not finite.", parameter);
        return string.Join(' ', Array.ConvertAll(values, v => v.ToString("R", System.Globalization.CultureInfo.InvariantCulture)));
    }

    // Only the render owner may call this, after the region's 3D tile was staged from a bake with at most AssetMisses.MaxRecorded missed reads.
    internal void CommitStructureRecord(Guid regionId, string key, string name, IReadOnlyList<AssetMiss> misses = null, CancellationToken cancellationToken = default,
            string terrain = null, Tiles3D.Structures.StructureBounds? bounds = null, double structureError = 0, string plants = null,
            Tiles3D.Structures.StructureBounds? plantsBounds = null, string cells = AutoCell) {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (key == null || key.Length != 64 || !IsLowerHex(key)) throw new ArgumentException("A 64-digit lowercase hex key is required.", nameof(key));
        if (name == "none" || terrain == "none" || plants == "none") throw new ArgumentException("The name 'none' is reserved.", nameof(name));
        misses ??= Array.Empty<AssetMiss>();
        if (misses.Count > AssetMisses.MaxRecorded) throw new ArgumentException("Too many missed reads for a record.", nameof(misses));
        if ((name == null) != (bounds == null)) throw new ArgumentException("A structure name needs its extent, and only a name has one.", nameof(bounds));
        if (!(structureError >= 0) || !double.IsFinite(structureError)) throw new ArgumentOutOfRangeException(nameof(structureError));
        if ((plants == null) != (plantsBounds == null)) throw new ArgumentException("A plant content name needs its extent, and only a name has one.", nameof(plantsBounds));
        string extent = bounds is { } b ? FormatExtent(b, structureError, nameof(bounds)) : "none";
        var text = new System.Text.StringBuilder($"{(plants == null ? StructureHeader : PlantsHeader)}{(cells == AutoCell ? "" : CellsMark + cells)}\n{regionId:D}\n{key}\n{terrain ?? "none"}\n{name ?? "none"}\n{extent}\n");
        if (plants != null) text.Append($"{plants}\n{FormatExtent(plantsBounds.Value, 0, nameof(plantsBounds))}\n");
        text.Append(System.Globalization.CultureInfo.InvariantCulture, $"{misses.Count}\n");
        foreach (var miss in misses) {
            if (!Enum.IsDefined(miss.Kind) || miss.Id == Guid.Empty || miss.Arg < 0) throw new ArgumentException("A missed read is not recordable.", nameof(misses));
            text.Append(System.Globalization.CultureInfo.InvariantCulture, $"{miss.Kind} {miss.Id:D} {miss.Arg}\n");
        }
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(text.ToString());
        try {
            AtomicFile.Write(StructurePath(regionId), stream => stream.Write(bytes), cancellationToken);
        } catch (Exception error) when (IsStoreError(error)) {
            cancellationToken.ThrowIfCancellationRequested();
            _warn($"Could not save the structure record for region {regionId:D}: {error.Message}");
        }
    }

    private static bool IsLowerHex(string text) {
        foreach (char c in text) if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }

    // Caller holds the authoritative membership lease, including offline members.
    internal void RemoveExcept(IReadOnlySet<Guid> authoritativeMembers, CancellationToken cancellationToken = default) {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        var options = new EnumerationOptions {
            AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false,
            RecurseSubdirectories = false, MatchCasing = MatchCasing.CaseSensitive
        };
        foreach (string extension in (ReadOnlySpan<string>)[".region", ".structure3d"])
        try {
            foreach (string path in Directory.EnumerateFiles(_directory, "*" + extension, options)) {
                cancellationToken.ThrowIfCancellationRequested();
                string filename = Path.GetFileName(path);
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(filename), "D", out var id) ||
                    filename != $"{id:D}{extension}" || authoritativeMembers.Contains(id)) continue;
                try {
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Delete(path);
                } catch (Exception error) when (IsStoreError(error)) {
                    cancellationToken.ThrowIfCancellationRequested();
                    _warn($"Could not remove processed data for region {id:D}: {error.Message}");
                }
            }
        } catch (Exception error) when (IsStoreError(error)) {
            cancellationToken.ThrowIfCancellationRequested();
            _warn($"Could not enumerate processed data files: {error.Message}");
        }
    }

    private string RegionPath(Guid regionId) => Path.Combine(_directory, $"{regionId:D}.region");
    private string StructurePath(Guid regionId) => Path.Combine(_directory, $"{regionId:D}.structure3d");

    private static bool IsStoreError(Exception error) => error is IOException or InvalidDataException
        or UnauthorizedAccessException or SecurityException or CryptographicException or ArgumentException or NotSupportedException;

    public void Dispose() {
        _disposed = true;
        _lease.Dispose(); // Retain the lock file so competing opens always refer to the same inode.
    }
}
