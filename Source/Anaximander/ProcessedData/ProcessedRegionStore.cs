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

    // Caller holds the authoritative membership lease, including offline members.
    internal void RemoveExcept(IReadOnlySet<Guid> authoritativeMembers, CancellationToken cancellationToken = default) {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        var options = new EnumerationOptions {
            AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false,
            RecurseSubdirectories = false, MatchCasing = MatchCasing.CaseSensitive
        };
        try {
            foreach (string path in Directory.EnumerateFiles(_directory, "*.region", options)) {
                cancellationToken.ThrowIfCancellationRequested();
                string filename = Path.GetFileName(path);
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(filename), "D", out var id) ||
                    filename != $"{id:D}.region" || authoritativeMembers.Contains(id)) continue;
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

    private static bool IsStoreError(Exception error) => error is IOException or InvalidDataException
        or UnauthorizedAccessException or SecurityException or CryptographicException or ArgumentException or NotSupportedException;

    public void Dispose() {
        _disposed = true;
        _lease.Dispose(); // Retain the lock file so competing opens always refer to the same inode.
    }
}
