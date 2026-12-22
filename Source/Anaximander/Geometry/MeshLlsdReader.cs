using System;
using System.Buffers.Binary;
using System.Text;

namespace Anaximander.Geometry;

/// <summary>
/// Bounded scanner for the subset of binary LLSD that mesh assets use. It never builds an object graph: callers
/// receive offsets into the caller's byte array. Lengths and counts are validated against the remaining input and
/// the limits before use; every scanned value is counted, nesting is bounded and cancellation is observed for every
/// value. Duplicate map keys are rejected (the pinned viewer silently keeps the last one; an ambiguous asset is
/// omitted instead). Tokens (llsd binary): <c>{</c> signed32 BE count then <c>k</c> signed32 BE length + UTF-8 key
/// and a value per entry then <c>}</c>; <c>[</c> count values <c>]</c>; <c>i</c> signed32 BE; <c>r</c> and <c>d</c>
/// binary64 BE; <c>b</c>, <c>s</c>, <c>l</c> signed32 BE length + bytes; <c>u</c> 16 bytes; <c>!</c>, <c>0</c>,
/// <c>1</c> no payload.
/// </summary>
internal sealed class MeshLlsdReader {
    /// <summary>Handles the value of a map entry by reading it through this reader; false leaves it to be skipped.</summary>
    internal delegate bool EntryHandler(ReadOnlySpan<byte> key);

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly byte[] _data;
    private readonly int _end;
    private readonly MeshLimits _limits;
    private readonly MeshWork _work;
    private readonly MeshStage _stage;
    private int _pos, _depth, _values;

    internal MeshLlsdReader(byte[] data, int start, int end, MeshLimits limits, MeshWork work, MeshStage stage) {
        if ((uint)start > (uint)end || end > data.Length) throw new ArgumentOutOfRangeException(nameof(start));
        _data = data; _pos = start; _end = end; _limits = limits; _work = work; _stage = stage;
    }

    internal int Position => _pos;
    internal int Remaining => _end - _pos;

    /// <summary>The next token byte without consuming it, or -1 at the end of the input.</summary>
    internal int PeekToken() => _pos < _end ? _data[_pos] : -1;

    private static MeshRejectedException Reject(MeshStatus status, string message) => new(status, message);

    private void Need(long count) {
        if (count < 0 || count > _end - _pos) throw Reject(MeshStatus.BadBlock, "Truncated LLSD value.");
    }

    private byte Take() {
        Need(1);
        return _data[_pos++];
    }

    private int TakeInt32() {
        Need(4);
        int value = BinaryPrimitives.ReadInt32BigEndian(_data.AsSpan(_pos, 4));
        _pos += 4;
        return value;
    }

    private void Count() {
        _work.Check(_stage, _values);
        if (++_values > _limits.MaxLlsdValues) throw Reject(MeshStatus.LimitExceeded, "Too many LLSD values.");
    }

    private void Expect(byte token, string what) {
        if (Take() != token) throw Reject(MeshStatus.BadBlock, $"Expected {what}.");
    }

    /// <summary>
    /// Skips an optional <c>&lt;? llsd/binary ?&gt;</c> style marker and up to <paramref name="maxWhitespace"/> bytes of ASCII
    /// whitespace after it. A missing marker is accepted (the pinned parser accepts it); nothing is searched for.
    /// Whitespace is skipped only after a marker, because the first byte after the header map is a block byte.
    /// </summary>
    internal void SkipMarker(int maxWhitespace = 16) {
        if (_pos >= _end || _data[_pos] != (byte)'<') return;
        int p = _pos, limit = Math.Min(_end, _pos + 40);
        if (p + 1 >= limit || _data[p + 1] != (byte)'?') throw Reject(MeshStatus.BadBlock, "Unrecognized marker.");
        p += 2;
        while (p < limit && _data[p] == (byte)' ') ++p;
        ReadOnlySpan<byte> name = "llsd/binary"u8;
        if (limit - p < name.Length) throw Reject(MeshStatus.BadBlock, "Unrecognized marker.");
        for (int i = 0; i < name.Length; ++i)
            if ((_data[p + i] | 0x20) != name[i]) throw Reject(MeshStatus.BadBlock, "Unrecognized marker.");
        p += name.Length;
        while (p < limit && _data[p] == (byte)' ') ++p;
        if (limit - p < 2 || _data[p] != (byte)'?' || _data[p + 1] != (byte)'>') throw Reject(MeshStatus.BadBlock, "Unrecognized marker.");
        p += 2;
        int skipped = 0;
        while (p < _end && skipped < maxWhitespace && _data[p] is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r' or 0x0b or 0x0c) { ++p; ++skipped; }
        _pos = p;
    }

    /// <summary>Scans a map. Each key is passed to <paramref name="handler"/>, which reads the value or returns false to skip it.</summary>
    internal void ScanMap(EntryHandler handler) {
        Count();
        Enter();
        Expect((byte)'{', "a map");
        int count = TakeInt32();
        // Each entry needs at least a key token and a value token.
        if (count < 0 || count > _limits.MaxMapEntries || (long)count * 6 > _end - _pos)
            throw Reject(count > _limits.MaxMapEntries ? MeshStatus.LimitExceeded : MeshStatus.BadBlock, "Invalid map entry count.");
        Span<int> starts = stackalloc int[Math.Max(count, 1)];
        Span<int> lengths = stackalloc int[Math.Max(count, 1)];
        for (int i = 0; i < count; ++i) {
            if (Take() != (byte)'k') throw Reject(MeshStatus.BadBlock, "Expected a map key.");
            int length = TakeInt32();
            if (length < 0 || length > _limits.MaxKeyBytes) throw Reject(length < 0 ? MeshStatus.BadBlock : MeshStatus.LimitExceeded, "Invalid key length.");
            Need(length);
            var key = new ReadOnlySpan<byte>(_data, _pos, length);
            if (!IsValidUtf8(key)) throw Reject(MeshStatus.BadBlock, "Invalid UTF-8 key.");
            for (int k = 0; k < i; ++k)
                if (lengths[k] == length && key.SequenceEqual(new ReadOnlySpan<byte>(_data, starts[k], length)))
                    throw Reject(MeshStatus.BadBlock, "Duplicate map key.");
            starts[i] = _pos; lengths[i] = length;
            _pos += length;
            Count(); // the key
            if (handler == null || !handler(key)) Skip();
        }
        Expect((byte)'}', "the end of a map");
        --_depth;
    }

    /// <summary>Scans an array of at most <paramref name="maxCount"/> elements and returns the count; <paramref name="element"/> reads element i or the element is skipped.</summary>
    internal int ScanArray(int maxCount, Action<int> element) {
        Count();
        Enter();
        Expect((byte)'[', "an array");
        int count = TakeInt32();
        if (count < 0 || count > maxCount || count > _end - _pos)
            throw Reject(count > maxCount ? MeshStatus.LimitExceeded : MeshStatus.BadBlock, "Invalid array count.");
        for (int i = 0; i < count; ++i) {
            long before = _values;
            if (element != null) element(i); else Skip();
            if (_values == before) throw Reject(MeshStatus.BadBlock, "Array element was not read."); // handler contract
        }
        Expect((byte)']', "the end of an array");
        --_depth;
        return count;
    }

    private void Enter() {
        if (++_depth > _limits.MaxLlsdDepth) throw Reject(MeshStatus.LimitExceeded, "LLSD nesting is too deep.");
    }

    /// <summary>Skips one value of any type with full length and count validation.</summary>
    internal void Skip() {
        if (_pos >= _end) throw Reject(MeshStatus.BadBlock, "Truncated LLSD value.");
        switch (_data[_pos]) {
            case (byte)'{': ScanMap(null); return;
            case (byte)'[': ScanArray(_limits.MaxLlsdValues, null); return;
        }
        Count();
        switch (Take()) {
            case (byte)'!': case (byte)'0': case (byte)'1': return;
            case (byte)'i': Need(4); _pos += 4; return;
            case (byte)'r': case (byte)'d': Need(8); _pos += 8; return;
            case (byte)'u': Need(16); _pos += 16; return;
            case (byte)'s': case (byte)'l': {
                int length = TakeInt32();
                if (length < 0 || length > _limits.MaxSkippedStringBytes) throw Reject(length < 0 ? MeshStatus.BadBlock : MeshStatus.LimitExceeded, "Invalid string length.");
                Need(length); _pos += length; return;
            }
            case (byte)'b': {
                int length = TakeInt32();
                if (length < 0) throw Reject(MeshStatus.BadBlock, "Invalid binary length.");
                Need(length); _pos += length; return;
            }
            default: throw Reject(MeshStatus.BadBlock, "Unknown LLSD token.");
        }
    }

    internal int ReadInt32() {
        Count();
        if (Take() != (byte)'i') throw Reject(MeshStatus.BadBlock, "Expected an integer.");
        return TakeInt32();
    }

    /// <summary>Reads an integer or real as a finite double; non-finite values are rejected.</summary>
    internal double ReadNumber() {
        Count();
        byte token = Take();
        double value;
        if (token == (byte)'r') {
            Need(8);
            value = BinaryPrimitives.ReadDoubleBigEndian(_data.AsSpan(_pos, 8));
            _pos += 8;
        }
        else if (token == (byte)'i') value = TakeInt32();
        else throw Reject(MeshStatus.BadBlock, "Expected a number.");
        if (!double.IsFinite(value)) throw Reject(MeshStatus.Invalid, "Non-finite number.");
        return value;
    }

    /// <summary>Reads a string of at most <paramref name="maxBytes"/> bytes of UTF-8.</summary>
    internal string ReadString(int maxBytes) {
        Count();
        if (Take() != (byte)'s') throw Reject(MeshStatus.BadBlock, "Expected a string.");
        int length = TakeInt32();
        if (length < 0 || length > maxBytes) throw Reject(length < 0 ? MeshStatus.BadBlock : MeshStatus.LimitExceeded, "Invalid string length.");
        Need(length);
        var bytes = new ReadOnlySpan<byte>(_data, _pos, length);
        if (!IsValidUtf8(bytes)) throw Reject(MeshStatus.BadBlock, "Invalid UTF-8 string.");
        _pos += length;
        return StrictUtf8.GetString(bytes);
    }

    /// <summary>Reads a binary value and returns its offset and length inside the underlying array.</summary>
    internal (int Offset, int Length) ReadBinary() {
        Count();
        if (Take() != (byte)'b') throw Reject(MeshStatus.BadBlock, "Expected binary data.");
        int length = TakeInt32();
        if (length < 0) throw Reject(MeshStatus.BadBlock, "Invalid binary length.");
        Need(length);
        int offset = _pos;
        _pos += length;
        return (offset, length);
    }

    private static bool IsValidUtf8(ReadOnlySpan<byte> bytes) {
        try { StrictUtf8.GetCharCount(bytes); return true; }
        catch (ArgumentException) { return false; }
    }
}
