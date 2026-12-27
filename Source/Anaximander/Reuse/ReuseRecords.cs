using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Anaximander.Tiles3D;
using Anaximander.Tiles3D.Structures;

namespace Anaximander.Reuse;

/// <summary>A tile file as it was written: its size and when.</summary>
internal readonly record struct FileStamp(long Length, long WrittenTicks) {
    /// <summary>The stamp of a regular file, or null when there is none.</summary>
    internal static FileStamp? Of(string path) {
        var info = new FileInfo(path);
        return info.Exists && info.LinkTarget == null && info.Length > 0 ? new FileStamp(info.Length, info.LastWriteTimeUtc.Ticks) : null;
    }
}

/// <summary>A region's published 3D contents: the names, extents and error a later run needs to publish them again without baking.</summary>
internal sealed record RegionContents(string Terrain, string Structure, StructureBounds? StructureBounds, double StructureError, string Plants, StructureBounds? PlantsBounds);

/// <summary>What is known of a region's tiles as they were last drawn (ADR 0100).</summary>
/// <param name="Misses">Every asset read of the 2D render and the 3D bake that gave nothing.</param>
/// <param name="Contents">The 3D contents; null when none were made.</param>
internal sealed record RegionRecord(RegionState State, FileStamp Tile, IReadOnlyList<AssetMiss> Misses, RegionContents Contents);

/// <summary>
/// What the tiles above the regions were last composed from (ADR 0100). It is removed before an update's first write and written again after its last, so while it is missing the
/// ancestors cannot be trusted to match the tiles below them.
/// </summary>
/// <param name="Key">What the zoom tiles depend on besides their leaves: <see cref="RegionUpdater.GridKey"/>.</param>
/// <param name="Leaves">Every base position the zoom tiles were composed from: the regions' and the ocean ring's.</param>
internal sealed record GridRecord(byte[] Key, IReadOnlySet<(int X, int Y)> Leaves);

/// <summary>
/// The private records in MapTilePath's <see cref="FolderName"/> folder: one for each region, named by its grid position, and one for the grid. The folder lies among files that are
/// normally served to everyone, so its permissions admit only the owner and every record is sealed (AES-256-GCM) with a key derived from the database connection strings: a record
/// that is served by accident tells nothing, asset ids included, and one that was damaged or altered does not open. A record that cannot be read is no record; a store that cannot
/// be used only costs the renders it would have saved.
/// </summary>
internal sealed class ReuseRecords {
    internal const string FolderName = ".anaximander.regions";
    private const string GridName = "grid.record";
    /// <summary>The format of the files; one of another version is not read.</summary>
    private const byte Format = 1;
    private const int MaxBytes = 1 << 26, NonceBytes = 12, TagBytes = 16;
    private static readonly byte[] Magic = "anax-reuse"u8.ToArray();
    private static readonly byte[] KeyLabel = "anaximander reuse records v1"u8.ToArray();
    private static readonly log4net.ILog LOG = log4net.LogManager.GetLogger(typeof(ReuseRecords));

    private readonly string _folder;
    private readonly byte[] _key;
    private readonly Action<string> _warn;
    private int _readWarned, _writeWarned;

    /// <param name="privateConfiguration">The database connection strings, which nothing published holds.</param>
    internal ReuseRecords(string mapTilePath, Action<string> warn, params string[] privateConfiguration) {
        _folder = Path.Combine(Path.GetFullPath(mapTilePath), FolderName);
        _warn = warn ?? LOG.Warn;
        using var material = new MemoryStream();
        foreach (string value in privateConfiguration) {
            var bytes = Encoding.UTF8.GetBytes(value ?? "");
            material.Write(BitConverter.GetBytes(bytes.Length));
            material.Write(bytes);
        }
        _key = HKDF.DeriveKey(HashAlgorithmName.SHA256, material.ToArray(), 32, salt: null, info: KeyLabel);
    }

    internal string Folder => _folder;
    private static string NameOf(int x, int y) => string.Create(CultureInfo.InvariantCulture, $"{x}-{y}.record");

    // ---- Regions ----------------------------------------------------------------------------------------------------------------

    internal RegionRecord LoadRegion(int x, int y) => Load(NameOf(x, y), reader => {
        byte[] look = reader.ReadBytes(32), main = reader.ReadBytes(32), scripted = reader.ReadBytes(32);
        var state = new RegionState(look, main, scripted, ReadSketch(reader), ReadSketch(reader));
        var tile = new FileStamp(reader.ReadInt64(), reader.ReadInt64());
        int count = reader.ReadInt32();
        if (count is < 0 or > AssetMisses.MaxRecorded) throw new InvalidDataException("Too many missed reads.");
        var misses = new AssetMiss[count];
        for (int i = 0; i < count; ++i) misses[i] = new AssetMiss((AssetMissKind)reader.ReadInt32(), new Guid(reader.ReadBytes(16)), reader.ReadInt32());
        RegionContents contents = null;
        if (reader.ReadBoolean()) contents = new RegionContents(ReadName(reader), ReadName(reader), ReadBounds(reader), reader.ReadDouble(), ReadName(reader), ReadBounds(reader));
        return new RegionRecord(state, tile, misses, contents);
    });

    internal void SaveRegion(int x, int y, RegionRecord record, CancellationToken cancellationToken) => Save(NameOf(x, y), writer => {
        writer.Write(record.State.Look); writer.Write(record.State.Main); writer.Write(record.State.Scripted);
        WriteSketch(writer, record.State.MainSketch); WriteSketch(writer, record.State.ScriptedSketch);
        writer.Write(record.Tile.Length); writer.Write(record.Tile.WrittenTicks);
        if (record.Misses.Count > AssetMisses.MaxRecorded) throw new ArgumentException("Too many missed reads for a record.", nameof(record));
        writer.Write(record.Misses.Count);
        foreach (var miss in record.Misses) { writer.Write((int)miss.Kind); writer.Write(miss.Id.ToByteArray()); writer.Write(miss.Arg); }
        writer.Write(record.Contents != null);
        if (record.Contents is not { } c) return;
        WriteName(writer, c.Terrain); WriteName(writer, c.Structure); WriteBounds(writer, c.StructureBounds); writer.Write(c.StructureError);
        WriteName(writer, c.Plants); WriteBounds(writer, c.PlantsBounds);
    }, cancellationToken);

    /// <summary>Forgets a region's tiles, so that it is drawn at the next chance.</summary>
    internal void RemoveRegion(int x, int y) => Remove(NameOf(x, y));

    /// <summary>Removes the records of positions that are no region's. The caller holds the authority to remove their tiles (ADR 0011).</summary>
    internal void RemoveExcept(IReadOnlySet<(int X, int Y)> regions, CancellationToken cancellationToken) {
        try {
            if (!Directory.Exists(_folder)) return;
            foreach (string path in Directory.EnumerateFiles(_folder, "*.record")) {
                cancellationToken.ThrowIfCancellationRequested();
                var parts = Path.GetFileNameWithoutExtension(path).Split('-');
                if (parts.Length == 2 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int x)
                    && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int y) && NameOf(x, y) == Path.GetFileName(path) && !regions.Contains((x, y))) File.Delete(path);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { WarnWrite(error); }
    }

    // ---- The grid ---------------------------------------------------------------------------------------------------------------

    internal GridRecord LoadGrid() => Load(GridName, reader => {
        byte[] key = reader.ReadBytes(32);
        int count = reader.ReadInt32();
        if (count is < 0 or > MaxBytes / 8) throw new InvalidDataException("Too many positions.");
        var leaves = new HashSet<(int, int)>(count);
        for (int i = 0; i < count; ++i) leaves.Add((reader.ReadInt32(), reader.ReadInt32()));
        return new GridRecord(key, leaves);
    });

    internal void SaveGrid(GridRecord grid, CancellationToken cancellationToken) => Save(GridName, writer => {
        writer.Write(grid.Key); writer.Write(grid.Leaves.Count);
        foreach (var (x, y) in grid.Leaves) { writer.Write(x); writer.Write(y); }
    }, cancellationToken);

    /// <summary>
    /// The grid's tiles are about to change. Unlike every other failure here, a record that stays although it should go is an error: a stop after the next write would leave
    /// ancestors nobody knows to be stale.
    /// </summary>
    internal void RemoveGrid() {
        string path = Path.Combine(_folder, GridName);
        if (File.Exists(path)) File.Delete(path);
    }

    // ---- Files ------------------------------------------------------------------------------------------------------------------

    private T Load<T>(string name, Func<BinaryReader, T> read) where T : class {
        string path = Path.Combine(_folder, name);
        try {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            if (info.LinkTarget != null || info.Length > MaxBytes) throw new InvalidDataException("not a file of ours");
            byte[] file = File.ReadAllBytes(path);
            int head = Magic.Length + 1;
            if (file.Length < head + NonceBytes + TagBytes || !file.AsSpan(0, Magic.Length).SequenceEqual(Magic)) throw new InvalidDataException("not a file of ours");
            if (file[Magic.Length] != Format) throw new InvalidDataException($"format {file[Magic.Length]}, not {Format}");
            var plain = new byte[file.Length - head - NonceBytes - TagBytes];
            using (var aes = new AesGcm(_key, TagBytes))
                aes.Decrypt(file.AsSpan(head, NonceBytes), file.AsSpan(head + NonceBytes + TagBytes), file.AsSpan(head + NonceBytes, TagBytes), plain, Associated(name));
            using var reader = new BinaryReader(new MemoryStream(plain));
            if (reader.ReadInt32() != RegionState.Version) throw new InvalidDataException("another version");
            var value = read(reader);
            if (reader.BaseStream.Position != plain.Length) throw new InvalidDataException("not read to its end");
            return value;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or CryptographicException or ArgumentException) {
            if (Interlocked.Exchange(ref _readWarned, 1) == 0)
                _warn($"A record of what was drawn cannot be used ({name}: {error.Message}); its tiles are drawn again. Others like it are not named.");
            return null;
        }
    }

    private void Save(string name, Action<BinaryWriter> write, CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        try {
            using var content = new MemoryStream();
            using (var writer = new BinaryWriter(content, Encoding.UTF8, leaveOpen: true)) { writer.Write(RegionState.Version); write(writer); }
            var plain = content.ToArray();
            var file = new byte[Magic.Length + 1 + NonceBytes + TagBytes + plain.Length];
            int head = Magic.Length + 1;
            Magic.CopyTo(file, 0); file[Magic.Length] = Format;
            RandomNumberGenerator.Fill(file.AsSpan(head, NonceBytes));
            using (var aes = new AesGcm(_key, TagBytes))
                aes.Encrypt(file.AsSpan(head, NonceBytes), plain, file.AsSpan(head + NonceBytes + TagBytes), file.AsSpan(head + NonceBytes, TagBytes), Associated(name));
            CreateFolder();
            AtomicFile.Write(Path.Combine(_folder, name), stream => stream.Write(file), cancellationToken);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { WarnWrite(error); }
    }

    // A record that stays although it should go does no harm: the tile it describes has another size or time by now.
    private void Remove(string name) {
        string path = Path.Combine(_folder, name);
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { WarnWrite(error); }
    }

    private void CreateFolder() {
        if (new DirectoryInfo(_folder).LinkTarget != null) throw new IOException($"'{_folder}' is a symbolic link");
        if (OperatingSystem.IsWindows()) { Directory.CreateDirectory(_folder); return; }
        const UnixFileMode Owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        if (!Directory.Exists(_folder)) Directory.CreateDirectory(_folder, Owner);
        else if (File.GetUnixFileMode(_folder) != Owner) File.SetUnixFileMode(_folder, Owner);
    }

    private void WarnWrite(Exception error) {
        if (Interlocked.Exchange(ref _writeWarned, 1) == 0) _warn($"The records of what was drawn cannot be kept in '{_folder}' ({error.Message}); tiles without one are drawn again next time.");
    }

    // A record holds for the position in its name only: a file put in another's place does not open.
    private static byte[] Associated(string name) => [.. Magic, Format, .. Encoding.ASCII.GetBytes(name)];

    // ---- Values -----------------------------------------------------------------------------------------------------------------

    private static ChangeSketch ReadSketch(BinaryReader reader) {
        var bytes = reader.ReadBytes(ChangeSketch.Length * 4);
        if (bytes.Length != ChangeSketch.Length * 4) throw new EndOfStreamException();
        var values = new float[ChangeSketch.Length];
        for (int i = 0; i < values.Length; ++i) values[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * 4));
        return new ChangeSketch(values);
    }
    private static void WriteSketch(BinaryWriter writer, ChangeSketch sketch) { foreach (float value in sketch.Values) writer.Write(value); }
    private static string ReadName(BinaryReader reader) => reader.ReadBoolean() ? reader.ReadString() : null;
    private static void WriteName(BinaryWriter writer, string name) { writer.Write(name != null); if (name != null) writer.Write(name); }
    private static StructureBounds? ReadBounds(BinaryReader reader) {
        if (!reader.ReadBoolean()) return null;
        var reach = new Extent(reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble());
        return new StructureBounds(reach, reader.ReadDouble(), reader.ReadDouble());
    }
    private static void WriteBounds(BinaryWriter writer, StructureBounds? bounds) {
        writer.Write(bounds.HasValue);
        if (bounds is not { } b) return;
        foreach (double value in (ReadOnlySpan<double>)[b.Reach.MinX, b.Reach.MinY, b.Reach.MaxX, b.Reach.MaxY, b.MinUp, b.MaxUp]) writer.Write(value);
    }
}
