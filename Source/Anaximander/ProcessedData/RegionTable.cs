using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Anaximander;

internal readonly record struct ProcessedAssetKey(byte Kind, Guid Id) : IComparable<ProcessedAssetKey> {
    public int CompareTo(ProcessedAssetKey other) {
        int kindOrder = Kind.CompareTo(other.Kind);
        return kindOrder == 0 ? Id.CompareTo(other.Id) : kindOrder;
    }
}

// Little-endian Int32 fields, RFC/network-order UUIDs. Every offset is absolute.
// Header: magic, format, processor, region UUID, count.
// Index: ascending (kind, UUID), offset, length. Contiguous blobs, then SHA-256 of all preceding bytes.
internal static class RegionTable {
    internal const int MaxFileBytes = 32 * 1024 * 1024;
    internal const int MaxValueBytes = 1024 * 1024;
    private const int MaxEntries = 65_536;
    private const int FormatVersion = 1;
    private const int HeaderBytes = 36;
    private const int IndexRowBytes = 25;
    private const int DigestBytes = SHA256.HashSizeInBytes;
    private static ReadOnlySpan<byte> Magic => "ANAXREGN"u8;

    internal static IReadOnlyDictionary<ProcessedAssetKey, byte[]> Read(
        Stream stream, Guid regionId, int processorVersion, CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        long fileLength = stream.Length;
        if (fileLength < HeaderBytes + DigestBytes || fileLength > MaxFileBytes)
            throw new InvalidDataException("Region file length is outside the supported range.");

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> header = stackalloc byte[HeaderBytes];
        ReadHashed(stream, header, hash);
        if (!header[..8].SequenceEqual(Magic) || ReadInt32LittleEndian(header[8..]) != FormatVersion)
            throw new InvalidDataException("Unknown region file format.");
        if (ReadInt32LittleEndian(header[12..]) != processorVersion || new Guid(header[16..32], bigEndian: true) != regionId)
            throw new InvalidDataException("Region file processor version or region ID differs.");

        int count = ReadInt32LittleEndian(header[32..]);
        int contentEnd = (int)fileLength - DigestBytes;
        int cursor = IndexEnd(count);
        if (cursor > contentEnd) throw new InvalidDataException("Truncated region file index.");
        byte[] index = new byte[cursor - HeaderBytes];
        ReadHashed(stream, index, hash);

        var results = new Dictionary<ProcessedAssetKey, byte[]>(count);
        ProcessedAssetKey previous = default;
        for (int i = 0; i < count; i++) {
            cancellationToken.ThrowIfCancellationRequested();
            var row = index.AsSpan(i * IndexRowBytes, IndexRowBytes);
            var key = new ProcessedAssetKey(row[0], new Guid(row[1..17], bigEndian: true));
            if (i != 0 && previous.CompareTo(key) >= 0)
                throw new InvalidDataException("Region keys are duplicated or out of order.");
            int offset = ReadInt32LittleEndian(row[17..]);
            int length = ReadInt32LittleEndian(row[21..]);
            if (offset != cursor || length < 0 || length > MaxValueBytes || length > contentEnd - cursor)
                throw new InvalidDataException("Invalid region blob extent.");
            var blob = new byte[length];
            ReadHashed(stream, blob, hash);
            results.Add(key, blob);
            previous = key;
            cursor += length;
        }
        if (cursor != contentEnd) throw new InvalidDataException("Unindexed content at the end of the region file.");

        Span<byte> expected = stackalloc byte[DigestBytes];
        stream.ReadExactly(expected);
        if (!expected.SequenceEqual(hash.GetHashAndReset()) || stream.ReadByte() != -1)
            throw new InvalidDataException("Invalid region file checksum or trailing bytes.");
        cancellationToken.ThrowIfCancellationRequested();
        return results;
    }

    // The render owns this finalized collection and its values until the synchronous write returns.
    internal static void Write(Stream stream, Guid regionId, int processorVersion,
        IReadOnlyDictionary<ProcessedAssetKey, byte[]> entries, CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        int count = entries.Count;
        int cursor = IndexEnd(count);
        var keys = entries.Keys.Order().ToArray();
        var headerAndIndex = new byte[cursor];
        Magic.CopyTo(headerAndIndex);
        WriteInt32LittleEndian(headerAndIndex.AsSpan(8), FormatVersion);
        WriteInt32LittleEndian(headerAndIndex.AsSpan(12), processorVersion);
        regionId.TryWriteBytes(headerAndIndex.AsSpan(16, 16), bigEndian: true, out _);
        WriteInt32LittleEndian(headerAndIndex.AsSpan(32), count);

        for (int i = 0; i < count; i++) {
            cancellationToken.ThrowIfCancellationRequested();
            var key = keys[i];
            byte[] blob = entries[key];
            if (blob == null || blob.Length > MaxValueBytes || blob.Length > MaxFileBytes - DigestBytes - cursor)
                throw new InvalidDataException("Processed assets exceed the region file limits.");
            var row = headerAndIndex.AsSpan(HeaderBytes + i * IndexRowBytes, IndexRowBytes);
            row[0] = key.Kind;
            key.Id.TryWriteBytes(row[1..17], bigEndian: true, out _);
            WriteInt32LittleEndian(row[17..], cursor);
            WriteInt32LittleEndian(row[21..], blob.Length);
            cursor += blob.Length;
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        WriteHashed(stream, headerAndIndex, hash);
        foreach (var key in keys) {
            cancellationToken.ThrowIfCancellationRequested();
            WriteHashed(stream, entries[key], hash);
        }
        stream.Write(hash.GetHashAndReset());
    }

    private static int IndexEnd(int count) {
        if (count < 0 || count > MaxEntries) throw new InvalidDataException("Invalid region entry count.");
        return HeaderBytes + count * IndexRowBytes;
    }

    private static void ReadHashed(Stream stream, Span<byte> bytes, IncrementalHash hash) {
        stream.ReadExactly(bytes);
        hash.AppendData(bytes);
    }

    private static void WriteHashed(Stream stream, ReadOnlySpan<byte> bytes, IncrementalHash hash) {
        stream.Write(bytes);
        hash.AppendData(bytes);
    }
}
