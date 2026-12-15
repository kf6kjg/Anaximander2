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

    private const string StructureHeader = "anaximander-structure3d 2";
    private const int MaxStructureRecordBytes = 16384;

    /// <summary>A region's structure reuse record (ADR 0060): the input key, the published name (null for "none") and the missed reads.</summary>
    internal sealed record StructureRecord(string Key, string Name, IReadOnlyList<AssetMiss> Misses);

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
            if (lines.Length > 0 && lines[0].StartsWith("anaximander-structure3d ", StringComparison.Ordinal) && lines[0] != StructureHeader) return null;
            if (lines.Length < 6 || lines[0] != StructureHeader || lines[1] != regionId.ToString("D") || lines[^1] != ""
                || lines[2].Length != 64 || !IsLowerHex(lines[2]) || lines[3].Length == 0 || lines[3].Length > 256
                || !int.TryParse(lines[4], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int count)
                || count > AssetMisses.MaxRecorded || lines.Length != 6 + count)
                throw new InvalidDataException("Not a structure record of this region.");
            var misses = new List<AssetMiss>(count);
            for (int i = 0; i < count; ++i) {
                var parts = lines[5 + i].Split(' ');
                if (parts.Length != 3 || !Enum.TryParse<AssetMissKind>(parts[0], out var kind) || !Enum.IsDefined(kind) || int.TryParse(parts[0], out _)
                    || !Guid.TryParseExact(parts[1], "D", out var id) || id == Guid.Empty
                    || !int.TryParse(parts[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int arg))
                    throw new InvalidDataException("A missed read in the structure record is malformed.");
                misses.Add(new AssetMiss(kind, id, arg));
            }
            return new StructureRecord(lines[2], lines[3] == "none" ? null : lines[3], misses);
        } catch (FileNotFoundException) {
            return null;
        } catch (Exception error) when (IsStoreError(error)) {
            cancellationToken.ThrowIfCancellationRequested();
            if (error is not DirectoryNotFoundException) _warn($"Rebaking structures for region {regionId:D}: {error.Message}");
            return null;
        }
    }

    // Only the render owner may call this, after the region's 3D tile was staged from a bake with at most AssetMisses.MaxRecorded missed reads.
    internal void CommitStructureRecord(Guid regionId, string key, string name, IReadOnlyList<AssetMiss> misses = null, CancellationToken cancellationToken = default) {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (key == null || key.Length != 64 || !IsLowerHex(key)) throw new ArgumentException("A 64-digit lowercase hex key is required.", nameof(key));
        if (name == "none") throw new ArgumentException("The name 'none' is reserved.", nameof(name));
        misses ??= Array.Empty<AssetMiss>();
        if (misses.Count > AssetMisses.MaxRecorded) throw new ArgumentException("Too many missed reads for a record.", nameof(misses));
        var text = new System.Text.StringBuilder($"{StructureHeader}\n{regionId:D}\n{key}\n{name ?? "none"}\n{misses.Count}\n");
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
