using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using Anaximander.Geometry;
using NUnit.Framework;

namespace UnitTests.Geometry;

/// <summary>An insertion-ordered LLSD map for building (possibly malformed) mesh assets in tests.</summary>
internal sealed class LlsdMap : List<(string Key, object Value)> {
    internal LlsdMap With(string key, object value) { Add((key, value)); return this; }
}

/// <summary>Raw bytes written verbatim into an LLSD stream, for malformed-token cases.</summary>
internal sealed record RawLlsd(byte[] Bytes);

/// <summary>
/// Independent test-side mesh asset writer (binary LLSD, network byte order lengths; ushort little-endian buffers),
/// written from the format description rather than from the production reader.
/// </summary>
internal static class MeshTestAssets {
    internal static readonly byte[] Marker = Encoding.ASCII.GetBytes("<?llsd/binary?>\n");

    internal static byte[] Llsd(object value) {
        using var stream = new MemoryStream();
        Write(stream, value);
        return stream.ToArray();
    }

    private static void Int32(Stream stream, int value) {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void Write(Stream stream, object value) {
        switch (value) {
            case null: stream.WriteByte((byte)'!'); break;
            case bool b: stream.WriteByte(b ? (byte)'1' : (byte)'0'); break;
            case int i: stream.WriteByte((byte)'i'); Int32(stream, i); break;
            case double d: {
                stream.WriteByte((byte)'r');
                Span<byte> bytes = stackalloc byte[8];
                BinaryPrimitives.WriteDoubleBigEndian(bytes, d);
                stream.Write(bytes);
                break;
            }
            case byte[] blob: stream.WriteByte((byte)'b'); Int32(stream, blob.Length); stream.Write(blob); break;
            case string text: {
                var raw = Encoding.UTF8.GetBytes(text);
                stream.WriteByte((byte)'s'); Int32(stream, raw.Length); stream.Write(raw);
                break;
            }
            case RawLlsd raw: stream.Write(raw.Bytes); break;
            case LlsdMap map:
                stream.WriteByte((byte)'{'); Int32(stream, map.Count);
                foreach (var (key, item) in map) {
                    var raw = Encoding.UTF8.GetBytes(key);
                    stream.WriteByte((byte)'k'); Int32(stream, raw.Length); stream.Write(raw);
                    Write(stream, item);
                }
                stream.WriteByte((byte)'}');
                break;
            case IEnumerable<object> array: {
                var items = array.ToList();
                stream.WriteByte((byte)'['); Int32(stream, items.Count);
                foreach (var item in items) Write(stream, item);
                stream.WriteByte((byte)']');
                break;
            }
            default: throw new ArgumentException(value.GetType().Name);
        }
    }

    internal static byte[] Ushorts(IEnumerable<int> values) {
        var list = values.ToList();
        var bytes = new byte[list.Count * 2];
        for (int i = 0; i < list.Count; ++i) BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2), checked((ushort)list[i]));
        return bytes;
    }

    internal static LlsdMap Domain(double[] min, double[] max) =>
        new LlsdMap().With("Min", min.Cast<object>().ToList()).With("Max", max.Cast<object>().ToList());

    /// <summary>One nonempty face slot. Positions are (x,y,z) encoded samples; <paramref name="uv"/> and <paramref name="normals"/> are optional.</summary>
    internal static LlsdMap Face(IReadOnlyList<(int X, int Y, int Z)> points, IEnumerable<int> indices,
            double[] positionMin = null, double[] positionMax = null,
            IReadOnlyList<(int U, int V)> uv = null, double[] uvMin = null, double[] uvMax = null,
            IReadOnlyList<(int X, int Y, int Z)> normals = null) {
        var face = new LlsdMap()
            .With("PositionDomain", Domain(positionMin ?? [-0.5, -0.5, -0.5], positionMax ?? [0.5, 0.5, 0.5]))
            .With("Position", Ushorts(points.SelectMany(p => new[] { p.X, p.Y, p.Z })));
        if (uv != null) face.With("TexCoord0Domain", Domain(uvMin ?? [0.0, 0.0], uvMax ?? [1.0, 1.0])).With("TexCoord0", Ushorts(uv.SelectMany(p => new[] { p.U, p.V })));
        if (normals != null) face.With("Normal", Ushorts(normals.SelectMany(p => new[] { p.X, p.Y, p.Z })));
        return face.With("TriangleList", Ushorts(indices));
    }

    internal static byte[] Compress(byte[] data, CompressionLevel level = CompressionLevel.Optimal) {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, level, leaveOpen: true)) zlib.Write(data);
        return output.ToArray();
    }

    internal static byte[] Block(IEnumerable<object> faces) => Compress([.. Marker, .. Llsd(faces.ToList())]);

    /// <summary>Header (with marker) + high block, optionally extra header entries and extra trailing bytes.</summary>
    internal static byte[] Asset(byte[] highBlock, LlsdMap extraHeader = null, byte[] trailing = null, int offset = 0, int? size = null) {
        var header = new LlsdMap().With("high_lod", new LlsdMap().With("offset", offset).With("size", size ?? highBlock.Length));
        if (extraHeader != null) foreach (var entry in extraHeader) header.Add(entry);
        return [.. Marker, .. Llsd(header), .. highBlock, .. (trailing ?? [])];
    }

    internal static byte[] Asset(IEnumerable<object> faces, LlsdMap extraHeader = null) => Asset(Block(faces), extraHeader);

    internal static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "geometry-fixtures", "meshes", name);
    internal static byte[] FixtureBytes(string name) => File.ReadAllBytes(Fixture(name));

    /// <summary>The fixture generator's ring face (ordinal 1) and triangle (ordinal 2): see tests/fixtures/geometry/generate.py.</summary>
    internal static readonly (int X, int Y)[] RingPoints = [(0, 0), (39321, 0), (39321, 65535), (0, 65535), (13107, 22937), (26214, 22937), (26214, 42598), (13107, 42598)];
    internal static readonly int[] RingIndices = [0, 1, 5, 0, 5, 4, 1, 2, 6, 1, 6, 5, 2, 3, 7, 2, 7, 6, 3, 0, 4, 3, 4, 7];

    /// <summary>A flat triangle fan-free simple face: the unit square as two triangles.</summary>
    internal static LlsdMap Quad(double z = 0.0, bool withUv = true) {
        var points = new (int, int, int)[] { (0, 0, 0), (65535, 0, 0), (65535, 65535, 0), (0, 65535, 0) };
        return Face(points, [0, 1, 2, 0, 2, 3], [-0.5, -0.5, z], [0.5, 0.5, z],
            withUv ? new (int, int)[] { (0, 0), (65535, 0), (65535, 65535), (0, 65535) } : null);
    }

    /// <summary>
    /// A (cells+1)^2 planar grid in the x-y plane (sample spacing 511), triangulated counter-clockwise, native UV (U,V) = (x,y)
    /// quantized sample, optional tilt (z = tilt*ix) and an optional predicate that removes cells (a hole).
    /// </summary>
    internal static LlsdMap Grid(int cells, int tilt = 0, Func<int, int, bool> omitCell = null, Func<int, int, (int U, int V)> uvOf = null, int step = 511) {
        int n = cells + 1;
        var points = new List<(int, int, int)>(); var uvs = new List<(int, int)>();
        for (int iy = 0; iy < n; ++iy)
            for (int ix = 0; ix < n; ++ix) {
                points.Add((ix * step, iy * step, tilt * ix));
                uvs.Add(uvOf?.Invoke(ix, iy) ?? (ix * step, iy * step));
            }
        var indices = new List<int>();
        for (int iy = 0; iy < cells; ++iy)
            for (int ix = 0; ix < cells; ++ix) {
                if (omitCell?.Invoke(ix, iy) == true) continue;
                int a = iy * n + ix, b = a + 1, c = a + n + 1, d = a + n;
                indices.AddRange([a, b, c, a, c, d]);
            }
        return Face(points, indices, [-0.5, -0.5, -0.5], [0.5, 0.5, 0.5], uvs, [0.0, 0.0], [1.0, 1.0]);
    }
}

[TestFixture]
public class MeshParserTests {
    private static readonly MeshLimits Default = MeshLimits.Default;
    private static MeshParseResult Parse(byte[] asset, MeshLimits limits = null, Action<int> onChunk = null) =>
        MeshAssetParser.Parse(asset, limits ?? Default, CancellationToken.None, onChunk);

    private static byte[] Ring() => MeshTestAssets.Asset([
        MeshTestAssets.Face(MeshTestAssets.RingPoints.Select(p => (p.X, p.Y, 0)).ToList(), MeshTestAssets.RingIndices,
            [-0.5, -0.5, 0.125], [0.5, 0.5, 0.125], MeshTestAssets.RingPoints.Select(p => (p.X, p.Y)).ToList(), [0.0, -1.0], [2.0, 1.0])]);

    private static void AssertOmitted(MeshParseResult result, MeshStatus status, string why = null) {
        Assert.That(result.Ok, Is.False, why);
        Assert.That(result.Mesh, Is.Null, "a failed parse never returns a partial mesh");
        Assert.That(result.Status, Is.EqualTo(status), result.Detail);
    }

    // ---- Every committed fixture through the production reader ----------------------------------------------

    [Test]
    public void HighOnlyAndHighRingLowSolidParseToTheSameHighGeometryWithTheEmptySlotKept() {
        foreach (var name in new[] { "high-only.llmesh", "high-ring-low-solid.llmesh" }) {
            var result = Parse(MeshTestAssets.FixtureBytes(name));
            Assert.That(result.Ok, Is.True, name + ": " + result.Detail);
            var slots = result.Mesh.Slots;
            Assert.That(slots.Length, Is.EqualTo(3), "three array slots");
            Assert.That(slots[0], Is.Null, "slot 0 is NoGeometry and keeps its ordinal");
            Assert.That(slots.Skip(1).Select(s => s.Ordinal), Is.EqualTo(new[] { 1, 2 }));
            Assert.That(result.Mesh.TotalVertices, Is.EqualTo(11));
            Assert.That(result.Mesh.TotalTriangles, Is.EqualTo(9));
            var ring = slots[1];
            Assert.That(ring.VertexCount, Is.EqualTo(8));
            Assert.That(ring.Position.Take(24), Is.EqualTo(MeshTestAssets.RingPoints.SelectMany(p => new[] { p.X, p.Y, 0 }).Select(v => (ushort)v)));
            Assert.That(ring.Indices, Is.EqualTo(MeshTestAssets.RingIndices.Select(i => (ushort)i)));
            Assert.That(ring.PositionMin, Is.EqualTo(new[] { -0.5, -0.5, 0.125 }));
            Assert.That(ring.TexMin, Is.EqualTo(new[] { 0.0, -1.0 }), "nonzero, signed, outside-unit UV domains are accepted");
            Assert.That(ring.TexMax, Is.EqualTo(new[] { 2.0, 1.0 }));
            Assert.That(slots[2].VertexCount, Is.EqualTo(3));
            Assert.That(slots[2].PositionMin[2], Is.EqualTo(0.25));
        }
    }

    [Test]
    public void LowLodOfTheDivergentFixtureIsNeverRead() {
        // high-ring-low-solid has a different, solid low_lod; its quad (4 vertices, 2 triangles) must not appear.
        var result = Parse(MeshTestAssets.FixtureBytes("high-ring-low-solid.llmesh"));
        Assert.That(result.Mesh.Slots.Where(s => s != null).Sum(s => s.VertexCount), Is.EqualTo(11));
    }

    [TestCase("invalid-index.llmesh", "Invalid")]
    [TestCase("nan-domain.llmesh", "Invalid")]
    [TestCase("huge-bounds-truncated-position.llmesh", "Invalid")]
    [TestCase("oversized-descriptor.llmesh", "BadDescriptor")]
    [TestCase("negative-offset.llmesh", "BadDescriptor")]
    [TestCase("truncated-zlib.llmesh", "BadCompression")]
    [TestCase("unrecognized-encoding.llmesh", "BadHeader")]
    [TestCase("low-only.llmesh", "NoHighLod")]
    public void EveryMalformedFixtureIsOmittedWithItsReasonAndNoPartialMesh(string name, string status) =>
        AssertOmitted(Parse(MeshTestAssets.FixtureBytes(name)), Enum.Parse<MeshStatus>(status), name);

    [Test]
    public void DecompressionBombFixtureIsRejectedInsideTheInflaterAtAnInjectedBound() {
        var bytes = MeshTestAssets.FixtureBytes("decompression-bomb.llmesh");
        // Within the default bound the padded block inflates (2 MiB) and holds no geometry.
        AssertOmitted(Parse(bytes), MeshStatus.Invalid, "an all-NoGeometry mesh has nothing to draw");
        var limits = Default with { MaxInflatedBytes = 64 * 1024 };
        long produced = 0; int chunks = 0;
        AssertOmitted(Parse(bytes, limits, n => { produced += n; ++chunks; }), MeshStatus.TooLarge);
        Assert.That(produced, Is.LessThanOrEqualTo(limits.MaxInflatedBytes), "never more than the bound is accepted into the buffer");
        Assert.That(chunks, Is.GreaterThan(1), "the bound was enforced between inflater reads, not after one big allocation");
        Assert.That(produced, Is.LessThan(2 * 1024 * 1024), "the bomb was not inflated to completion");
    }

    // ---- Header: marker, descriptors, overflow, duplicates, unknown tokens ----------------------------------

    private static byte[] Block1() => MeshTestAssets.Block([MeshTestAssets.Quad()]);

    [Test]
    public void MarkerVariantsAndAMissingMarkerAreAccepted() {
        var block = Block1();
        var header = MeshTestAssets.Llsd(new LlsdMap().With("high_lod", new LlsdMap().With("offset", 0).With("size", block.Length)));
        foreach (var marker in new[] { "<?llsd/binary?>\n", "<? llsd/binary ?>\n", "<? LLSD/Binary ?>\n", "<? LLSD/Binary ?>\r\n", "<?llsd/binary?>", "" })
            Assert.That(Parse([.. Encoding.ASCII.GetBytes(marker), .. header, .. block]).Ok, Is.True, marker);
        foreach (var bad in new[] { "<?xml version=\"1.0\"?>", "<?llsd/notation?>", "< ?llsd/binary?>", "<?llsd/binary" })
            AssertOmitted(Parse([.. Encoding.ASCII.GetBytes(bad), .. header, .. block]), MeshStatus.BadHeader, bad);
    }

    [Test]
    public void NoWhitespaceIsSkippedAfterTheHeaderMapBecauseItCouldBeABlockByte() {
        // The offset origin is the exact byte after the closing '}'. Blocks that start there are read from there; a
        // descriptor offset of 1 starts one byte into the zlib stream (which then cannot inflate), proving no skip happens.
        var block = Block1();
        Assert.That(Parse(MeshTestAssets.Asset(block)).Ok, Is.True);
        AssertOmitted(Parse(MeshTestAssets.Asset(block, offset: 1, size: block.Length - 1)), MeshStatus.BadCompression);
        // And an ASCII-whitespace first block byte is a block byte, not whitespace to skip (a stored block that starts with 0x20).
        byte[] fake = [0x20, .. block[1..]];
        AssertOmitted(Parse(MeshTestAssets.Asset(fake)), MeshStatus.BadCompression);
    }

    [Test]
    public void NonHighDescriptorsAreSkippedWithoutBeingFollowedOrInflated() {
        var block = Block1();
        var extra = new LlsdMap().With("low_lod", new LlsdMap().With("offset", 5).With("size", 2000000000))
            .With("medium_lod", new LlsdMap().With("offset", -7).With("size", 0)).With("physics_mesh", "text").With("junk", new object[] { 1, 2.5, true, null, new byte[3] });
        Assert.That(Parse(MeshTestAssets.Asset(block, extra)).Ok, Is.True);
    }

    [TestCase(-1, 10, "negative offset")]
    [TestCase(0, 0, "zero size")]
    [TestCase(0, -5, "negative size")]
    [TestCase(int.MaxValue, 1, "offset past the asset")]
    [TestCase(int.MaxValue, int.MaxValue, "signed32 overflow of offset + size")]
    [TestCase(0, int.MaxValue, "size beyond the asset")]
    [TestCase(1 << 30, 1 << 30, "sum of two valid int32 overflowing int32")]
    public void DescriptorOffsetAndSizeMustDescribeABlockInsideTheAsset(int offset, int size, string why) {
        var block = Block1();
        var header = new LlsdMap().With("high_lod", new LlsdMap().With("offset", offset).With("size", size));
        AssertOmitted(Parse([.. MeshTestAssets.Marker, .. MeshTestAssets.Llsd(header), .. block]), MeshStatus.BadDescriptor, why);
    }

    [Test]
    public void DescriptorExactlyFittingTheAssetIsAcceptedAndOneByteMoreIsNot() {
        var block = Block1();
        Assert.That(Parse(MeshTestAssets.Asset(block)).Ok, Is.True);
        var header = MeshTestAssets.Llsd(new LlsdMap().With("high_lod", new LlsdMap().With("offset", 0).With("size", block.Length + 1)));
        AssertOmitted(Parse([.. MeshTestAssets.Marker, .. header, .. block]), MeshStatus.BadDescriptor);
        // Offsets are relative to the end of the header map: a pad of 7 bytes then the block.
        var padded = new LlsdMap().With("high_lod", new LlsdMap().With("offset", 7).With("size", block.Length));
        Assert.That(Parse([.. MeshTestAssets.Marker, .. MeshTestAssets.Llsd(padded), .. new byte[7], .. block]).Ok, Is.True);
        var tooFar = new LlsdMap().With("high_lod", new LlsdMap().With("offset", 8).With("size", block.Length));
        AssertOmitted(Parse([.. MeshTestAssets.Marker, .. MeshTestAssets.Llsd(tooFar), .. new byte[7], .. block]), MeshStatus.BadDescriptor);
    }

    [Test]
    public void MissingOrWrongTypedHighLodDescriptorsFailWithoutFallingBackToAnotherLod() {
        var block = Block1();
        byte[] Make(LlsdMap header) => [.. MeshTestAssets.Marker, .. MeshTestAssets.Llsd(header), .. block];
        AssertOmitted(Parse(Make(new LlsdMap().With("low_lod", new LlsdMap().With("offset", 0).With("size", block.Length)))), MeshStatus.NoHighLod);
        AssertOmitted(Parse(Make(new LlsdMap())), MeshStatus.NoHighLod);
        AssertOmitted(Parse(Make(new LlsdMap().With("high_lod", "text"))), MeshStatus.BadDescriptor);
        AssertOmitted(Parse(Make(new LlsdMap().With("high_lod", new LlsdMap().With("offset", 0)))), MeshStatus.BadDescriptor);
        AssertOmitted(Parse(Make(new LlsdMap().With("high_lod", new LlsdMap().With("offset", 0.0).With("size", block.Length)))), MeshStatus.BadDescriptor);
    }

    [Test]
    public void DuplicateAndTruncatedLlsdKeysAreRejected() {
        var block = Block1();
        var dup = new LlsdMap().With("high_lod", new LlsdMap().With("offset", 0).With("size", block.Length)).With("high_lod", new LlsdMap().With("offset", 0).With("size", block.Length));
        AssertOmitted(Parse([.. MeshTestAssets.Marker, .. MeshTestAssets.Llsd(dup), .. block]), MeshStatus.BadHeader, "duplicate high_lod");
        var innerDup = new LlsdMap().With("high_lod", new LlsdMap().With("offset", 0).With("offset", 0).With("size", block.Length));
        AssertOmitted(Parse([.. MeshTestAssets.Marker, .. MeshTestAssets.Llsd(innerDup), .. block]), MeshStatus.BadDescriptor, "duplicate descriptor key");
        var skippedDup = new LlsdMap().With("high_lod", new LlsdMap().With("offset", 0).With("size", block.Length)).With("meta", new LlsdMap().With("a", 1).With("a", 2));
        AssertOmitted(Parse([.. MeshTestAssets.Marker, .. MeshTestAssets.Llsd(skippedDup), .. block]), MeshStatus.BadHeader, "duplicate key inside a skipped map");
        // Every truncation of the header map (before the block) fails: no prefix is accepted.
        var good = MeshTestAssets.Asset(block);
        int headerEnd = MeshTestAssets.Marker.Length + MeshTestAssets.Llsd(new LlsdMap().With("high_lod", new LlsdMap().With("offset", 0).With("size", block.Length))).Length;
        for (int cut = 0; cut < headerEnd; ++cut)
            Assert.That(Parse(good[..cut]).Ok, Is.False, $"header truncated at {cut}");
    }

    [Test]
    public void UnknownTokensTruncatedValuesAndBadLengthsAreRejectedInHeaderAndBlock() {
        var block = Block1();
        byte[] HeaderWith(object skipped) => [.. MeshTestAssets.Marker, .. MeshTestAssets.Llsd(new LlsdMap()
            .With("high_lod", new LlsdMap().With("offset", 0).With("size", block.Length)).With("x", skipped)), .. block];
        AssertOmitted(Parse(HeaderWith(new RawLlsd([(byte)'Q']))), MeshStatus.BadHeader, "unknown token");
        AssertOmitted(Parse(HeaderWith(new RawLlsd([(byte)'i', 0, 0]))), MeshStatus.BadHeader, "truncated integer");
        AssertOmitted(Parse(HeaderWith(new RawLlsd([(byte)'s', 0xff, 0xff, 0xff, 0xff]))), MeshStatus.BadHeader, "negative string length");
        AssertOmitted(Parse(HeaderWith(new RawLlsd([(byte)'b', 0x7f, 0xff, 0xff, 0xff]))), MeshStatus.BadHeader, "binary length beyond the data");
        AssertOmitted(Parse(HeaderWith(new RawLlsd([(byte)'u', 1, 2, 3]))), MeshStatus.BadHeader, "truncated uuid");
        // Valid skipped tokens.
        Assert.That(Parse(HeaderWith(new RawLlsd([(byte)'u', .. new byte[16]]))).Ok, Is.True);
        Assert.That(Parse(HeaderWith(new RawLlsd([(byte)'d', .. new byte[8]]))).Ok, Is.True);
        Assert.That(Parse(HeaderWith(new RawLlsd([(byte)'l', 0, 0, 0, 2, (byte)'h', (byte)'i']))).Ok, Is.True);
        // The same tokens inside the inflated block.
        AssertOmitted(Parse(MeshTestAssets.Asset([MeshTestAssets.Quad().With("Extra", new RawLlsd([(byte)'Q']))])), MeshStatus.BadBlock, "unknown token in block");
        AssertOmitted(Parse(MeshTestAssets.Asset(new object[] { new RawLlsd([(byte)'Q']) })), MeshStatus.BadBlock, "unknown array element");
        AssertOmitted(Parse(MeshTestAssets.Asset(new object[] { 7 })), MeshStatus.BadBlock, "array element that is not a map");
    }

    [Test]
    public void InvalidUtf8KeysAreRejectedWhileOtherUnusualKeysAreSkipped() {
        var block = Block1();
        // 'k' length 2 then 0xC3 0x28 (an invalid UTF-8 sequence), value integer 1.
        var raw = new List<byte> { (byte)'{', 0, 0, 0, 1, (byte)'k', 0, 0, 0, 2, 0xC3, 0x28, (byte)'i', 0, 0, 0, 1, (byte)'}' };
        AssertOmitted(Parse([.. MeshTestAssets.Marker, .. raw, .. block]), MeshStatus.BadHeader, "invalid UTF-8 key");
        var unusual = new LlsdMap().With("high_lod", new LlsdMap().With("offset", 0).With("size", block.Length)).With("\u0000k\u00e9", 1);
        Assert.That(Parse([.. MeshTestAssets.Marker, .. MeshTestAssets.Llsd(unusual), .. block]).Ok, Is.True, "valid UTF-8 keys (even NUL or accented) are skipped");
    }

    // ---- Every count/length boundary at limit and limit + 1 -------------------------------------------------

    private static MeshStatus StatusOf(byte[] asset, MeshLimits limits) => Parse(asset, limits).Status;

    [Test]
    public void EveryCountAndLengthLimitAcceptsTheBoundaryAndRejectsOneMore() {
        var block = Block1();
        byte[] Header(object extra) => [.. MeshTestAssets.Marker, .. MeshTestAssets.Llsd(new LlsdMap()
            .With("high_lod", new LlsdMap().With("offset", 0).With("size", block.Length)).With("x", extra)), .. block];

        // Map entries per map: the face map of Quad() holds 5 entries, the header 2.
        Assert.That(StatusOf(Header(1), Default with { MaxMapEntries = 5 }), Is.EqualTo(MeshStatus.Ok));
        Assert.That(StatusOf(Header(1), Default with { MaxMapEntries = 4 }), Is.EqualTo(MeshStatus.LimitExceeded));
        byte[] BigHeader(int entries) {
            var header = new LlsdMap().With("high_lod", new LlsdMap().With("offset", 0).With("size", block.Length));
            for (int i = 1; i < entries; ++i) header.With("m" + i, 1);
            return [.. MeshTestAssets.Marker, .. MeshTestAssets.Llsd(header), .. block];
        }
        Assert.That(StatusOf(BigHeader(64), Default with { MaxLlsdValues = 4096 }), Is.EqualTo(MeshStatus.Ok), "64 entries is the limit");
        Assert.That(StatusOf(BigHeader(65), Default with { MaxLlsdValues = 4096 }), Is.EqualTo(MeshStatus.LimitExceeded));
        // UTF-8 key bytes.
        Assert.That(StatusOf(Header(1), Default with { MaxKeyBytes = 15 }), Is.EqualTo(MeshStatus.Ok), "'TexCoord0Domain' is the longest key (15 bytes)");
        Assert.That(StatusOf(Header(1), Default with { MaxKeyBytes = 14 }), Is.EqualTo(MeshStatus.LimitExceeded));
        byte[] KeyHeader(int length) => [.. MeshTestAssets.Marker, .. MeshTestAssets.Llsd(new LlsdMap()
            .With("high_lod", new LlsdMap().With("offset", 0).With("size", block.Length)).With(new string('k', length), 1)), .. block];
        Assert.That(StatusOf(KeyHeader(128), Default), Is.EqualTo(MeshStatus.Ok), "128 key bytes is the default limit");
        Assert.That(StatusOf(KeyHeader(129), Default), Is.EqualTo(MeshStatus.LimitExceeded));
        // Skipped string bytes.
        var text = new string('a', 20);
        Assert.That(StatusOf(Header(text), Default with { MaxSkippedStringBytes = 20 }), Is.EqualTo(MeshStatus.Ok));
        Assert.That(StatusOf(Header(text), Default with { MaxSkippedStringBytes = 19 }), Is.EqualTo(MeshStatus.LimitExceeded));
        // Nesting: header map (1) -> x (2) -> inner arrays.
        object Nested(int levels) { object value = 1; for (int i = 0; i < levels; ++i) value = new object[] { value }; return value; }
        Assert.That(StatusOf(Header(Nested(2)), Default with { MaxLlsdDepth = 4 }), Is.EqualTo(MeshStatus.Ok), "depth 1 map + 2 arrays");
        Assert.That(StatusOf(Header(Nested(3)), Default with { MaxLlsdDepth = 3 }), Is.EqualTo(MeshStatus.LimitExceeded));
        Assert.That(StatusOf(Header(Nested(3)), Default with { MaxLlsdDepth = 4 }), Is.EqualTo(MeshStatus.Ok));
        Assert.That(StatusOf(Header(Nested(17)), Default), Is.EqualTo(MeshStatus.LimitExceeded), "default nesting limit is 16");
        // Values plus keys, counted per document. Header: map + 2 keys + high_lod map + 2 keys + 2 ints + x value = 9 (the block
        // needs more, so the header boundary is reached with BigHeader below). Block of Quad(): array 1 + map 1 + 5 keys +
        // PositionDomain (map 1, 2 keys, 2 arrays of 1+3) 11 + Position 1 + TexCoord0Domain (1+2+2*(1+2)) 9 + TexCoord0 1 + TriangleList 1 = 30.
        Assert.That(StatusOf(Header(1), Default with { MaxLlsdValues = 30 }), Is.EqualTo(MeshStatus.Ok));
        Assert.That(StatusOf(Header(1), Default with { MaxLlsdValues = 29 }), Is.EqualTo(MeshStatus.LimitExceeded));
        byte[] ValueHeader(int extras) {
            var header = new LlsdMap().With("high_lod", new LlsdMap().With("offset", 0).With("size", block.Length));
            for (int i = 0; i < extras; ++i) header.With("v" + i, 1);
            return [.. MeshTestAssets.Marker, .. MeshTestAssets.Llsd(header), .. block];
        }
        // 7 header values/keys before extras (map, key, inner map, 2 keys, 2 ints); 2 per extra: 12 extras = 31 exactly.
        Assert.That(StatusOf(ValueHeader(12), Default with { MaxLlsdValues = 31 }), Is.EqualTo(MeshStatus.Ok));
        Assert.That(StatusOf(ValueHeader(12), Default with { MaxLlsdValues = 30 }), Is.EqualTo(MeshStatus.LimitExceeded));
        // Header bytes.
        int headerBytes = MeshTestAssets.Marker.Length + MeshTestAssets.Llsd(new LlsdMap().With("high_lod", new LlsdMap().With("offset", 0).With("size", block.Length)).With("x", 1)).Length;
        Assert.That(StatusOf(Header(1), Default with { MaxHeaderBytes = headerBytes }), Is.EqualTo(MeshStatus.Ok));
        Assert.That(StatusOf(Header(1), Default with { MaxHeaderBytes = headerBytes - 1 }), Is.Not.EqualTo(MeshStatus.Ok));
        // Asset bytes and compressed block bytes.
        var asset = Header(1);
        Assert.That(StatusOf(asset, Default with { MaxAssetBytes = asset.Length }), Is.EqualTo(MeshStatus.Ok));
        Assert.That(StatusOf(asset, Default with { MaxAssetBytes = asset.Length - 1 }), Is.EqualTo(MeshStatus.TooLarge));
        Assert.That(StatusOf(asset, Default with { MaxCompressedBlockBytes = block.Length }), Is.EqualTo(MeshStatus.Ok));
        Assert.That(StatusOf(asset, Default with { MaxCompressedBlockBytes = block.Length - 1 }), Is.EqualTo(MeshStatus.TooLarge));
    }

    [Test]
    public void FaceSlotVertexTriangleAndInflatedLimitsAcceptTheBoundaryAndRejectOneMore() {
        var quad = MeshTestAssets.Quad();
        Assert.That(StatusOf(MeshTestAssets.Asset([quad, quad, quad]), Default with { MaxFaceSlots = 3 }), Is.EqualTo(MeshStatus.Ok));
        Assert.That(StatusOf(MeshTestAssets.Asset([quad, quad, quad, quad]), Default with { MaxFaceSlots = 3 }), Is.EqualTo(MeshStatus.LimitExceeded));
        Assert.That(StatusOf(MeshTestAssets.Asset([quad, quad, quad, quad, quad, quad, quad, quad, quad]), Default), Is.EqualTo(MeshStatus.LimitExceeded), "nine slots at the default");
        Assert.That(StatusOf(MeshTestAssets.Asset(Array.Empty<object>()), Default), Is.EqualTo(MeshStatus.BadBlock), "zero slots");
        // Vertices per face / total vertices / total triangles / total indices.
        Assert.That(StatusOf(MeshTestAssets.Asset([quad]), Default with { MaxVerticesPerFace = 4 }), Is.EqualTo(MeshStatus.Ok));
        Assert.That(StatusOf(MeshTestAssets.Asset([quad]), Default with { MaxVerticesPerFace = 3 }), Is.EqualTo(MeshStatus.LimitExceeded));
        Assert.That(StatusOf(MeshTestAssets.Asset([quad, quad]), Default with { MaxTotalVertices = 8 }), Is.EqualTo(MeshStatus.Ok));
        Assert.That(StatusOf(MeshTestAssets.Asset([quad, quad]), Default with { MaxTotalVertices = 7 }), Is.EqualTo(MeshStatus.LimitExceeded));
        Assert.That(StatusOf(MeshTestAssets.Asset([quad, quad]), Default with { MaxTotalTriangles = 4 }), Is.EqualTo(MeshStatus.Ok));
        Assert.That(StatusOf(MeshTestAssets.Asset([quad, quad]), Default with { MaxTotalTriangles = 3 }), Is.EqualTo(MeshStatus.LimitExceeded));
        Assert.That(StatusOf(MeshTestAssets.Asset([quad, quad]), Default with { MaxTotalIndices = 12 }), Is.EqualTo(MeshStatus.Ok));
        Assert.That(StatusOf(MeshTestAssets.Asset([quad, quad]), Default with { MaxTotalIndices = 11 }), Is.EqualTo(MeshStatus.LimitExceeded));
        // The contract maxima themselves with real data: 65536 vertices in one face, then one more is impossible (ushort indices),
        // and three 50,000-vertex faces exceed the 131,072 total vertices.
        LlsdMap Big(int vertices) => MeshTestAssets.Face(Enumerable.Range(0, vertices).Select(i => (i % 65536, (i * 7) % 65536, 0)).ToList(), [0, 1, 2]);
        Assert.That(StatusOf(MeshTestAssets.Asset([Big(65536)]), Default), Is.EqualTo(MeshStatus.Ok));
        Assert.That(StatusOf(MeshTestAssets.Asset([Big(65537)]), Default), Is.EqualTo(MeshStatus.LimitExceeded));
        Assert.That(StatusOf(MeshTestAssets.Asset([Big(50000), Big(50000), Big(50000)]), Default), Is.EqualTo(MeshStatus.LimitExceeded));
        Assert.That(StatusOf(MeshTestAssets.Asset([Big(65536), Big(65536)]), Default), Is.EqualTo(MeshStatus.Ok), "131072 total vertices is exactly the limit");
        Assert.That(StatusOf(MeshTestAssets.Asset([Big(65536), Big(65536), Big(3)]), Default), Is.EqualTo(MeshStatus.LimitExceeded));
        // Inflated bytes: exactly at the bound passes, one below fails.
        var block = MeshTestAssets.Block([quad]);
        int inflated = MeshTestAssets.Marker.Length + MeshTestAssets.Llsd(new object[] { quad }).Length;
        Assert.That(StatusOf(MeshTestAssets.Asset(block), Default with { MaxInflatedBytes = inflated }), Is.EqualTo(MeshStatus.Ok));
        Assert.That(StatusOf(MeshTestAssets.Asset(block), Default with { MaxInflatedBytes = inflated - 1 }), Is.EqualTo(MeshStatus.TooLarge));
    }

    [Test]
    public void LimitsCannotBeRaisedAboveTheContractMaxima() {
        Assert.Throws<ArgumentOutOfRangeException>(() => Parse(Ring(), Default with { MaxInflatedBytes = Default.MaxInflatedBytes + 1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Parse(Ring(), Default with { MaxFaceSlots = 9 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Parse(Ring(), Default with { MaxLlsdDepth = 0 }));
        Assert.That(Parse(Ring()).Ok, Is.True);
    }

    // ---- Faces: buffers, domains, optional data, rigging ----------------------------------------------------

    [Test]
    public void FaceBufferLengthsDomainsAndIndicesAreValidatedStrictly() {
        var p3 = new (int, int, int)[] { (0, 0, 0), (65535, 0, 0), (0, 65535, 0) };
        LlsdMap F() => MeshTestAssets.Face(p3, [0, 1, 2], [-0.5, -0.5, 0.0], [0.5, 0.5, 0.0]);
        MeshStatus Of(LlsdMap face) => Parse(MeshTestAssets.Asset([face])).Status;
        Assert.That(Of(F()), Is.EqualTo(MeshStatus.Ok));
        // Position length not a multiple of 6, fewer than three vertices, empty buffers.
        Assert.That(Of(Replace(F(), "Position", new byte[7])), Is.EqualTo(MeshStatus.Invalid));
        Assert.That(Of(Replace(F(), "Position", new byte[12])), Is.EqualTo(MeshStatus.Invalid), "two vertices");
        Assert.That(Of(Replace(F(), "Position", new byte[0])), Is.EqualTo(MeshStatus.Invalid));
        Assert.That(Of(Replace(F(), "TriangleList", new byte[0])), Is.EqualTo(MeshStatus.Invalid));
        Assert.That(Of(Replace(F(), "TriangleList", new byte[4])), Is.EqualTo(MeshStatus.Invalid), "two indices");
        Assert.That(Of(Replace(F(), "TriangleList", MeshTestAssets.Ushorts([0, 1, 3]))), Is.EqualTo(MeshStatus.Invalid), "index == vertex count");
        Assert.That(Of(Replace(F(), "TriangleList", MeshTestAssets.Ushorts([0, 1, 65535]))), Is.EqualTo(MeshStatus.Invalid));
        // Missing required entries.
        Assert.That(Of(Without(F(), "Position")), Is.EqualTo(MeshStatus.Invalid));
        Assert.That(Of(Without(F(), "TriangleList")), Is.EqualTo(MeshStatus.Invalid));
        Assert.That(Of(Without(F(), "PositionDomain")), Is.EqualTo(MeshStatus.Invalid));
        // Wrong types.
        Assert.That(Of(Replace(F(), "Position", "text")), Is.EqualTo(MeshStatus.BadBlock));
        Assert.That(Of(Replace(F(), "PositionDomain", 5)), Is.EqualTo(MeshStatus.BadBlock));
        // Domains: component counts, order, finiteness, bounds.
        Assert.That(Of(Replace(F(), "PositionDomain", MeshTestAssets.Domain([-0.5, -0.5], [0.5, 0.5]))), Is.EqualTo(MeshStatus.Invalid));
        Assert.That(Of(Replace(F(), "PositionDomain", new LlsdMap().With("Min", new object[] { -0.5, -0.5, -0.5 }))), Is.EqualTo(MeshStatus.Invalid), "Max missing");
        Assert.That(Of(Replace(F(), "PositionDomain", MeshTestAssets.Domain([0.5, -0.5, -0.5], [-0.5, 0.5, 0.5]))), Is.EqualTo(MeshStatus.Invalid), "Min above Max");
        Assert.That(Of(Replace(F(), "PositionDomain", MeshTestAssets.Domain([double.NaN, -0.5, -0.5], [0.5, 0.5, 0.5]))), Is.EqualTo(MeshStatus.Invalid));
        Assert.That(Of(Replace(F(), "PositionDomain", MeshTestAssets.Domain([-0.5, -0.5, -0.5], [double.PositiveInfinity, 0.5, 0.5]))), Is.EqualTo(MeshStatus.Invalid));
        Assert.That(Of(Replace(F(), "PositionDomain", MeshTestAssets.Domain([-0.5001, -0.5, -0.5], [0.5001, 0.5, 0.5]))), Is.EqualTo(MeshStatus.Ok), "the bound itself");
        Assert.That(Of(Replace(F(), "PositionDomain", MeshTestAssets.Domain([-0.5002, -0.5, -0.5], [0.5, 0.5, 0.5]))), Is.EqualTo(MeshStatus.Unsupported));
        Assert.That(Of(Replace(F(), "PositionDomain", MeshTestAssets.Domain([-1e300, -1e300, -1e300], [1e300, 1e300, 1e300]))), Is.EqualTo(MeshStatus.Unsupported));
        Assert.That(Of(Replace(F(), "PositionDomain", MeshTestAssets.Domain([0.0, 0.0, 0.0], [0.0, 0.0, 0.0]))), Is.EqualTo(MeshStatus.Ok), "a degenerate domain is valid; the faces simply vanish later");
    }

    private static LlsdMap Replace(LlsdMap map, string key, object value) {
        var copy = new LlsdMap();
        foreach (var (k, v) in map) copy.Add((k, k == key ? value : v));
        return copy;
    }

    private static LlsdMap Without(LlsdMap map, string key) {
        var copy = new LlsdMap();
        foreach (var (k, v) in map) if (k != key) copy.Add((k, v));
        return copy;
    }

    [Test]
    public void MalformedOptionalBuffersAreRejectedAndAbsentOnesAreAccepted() {
        var points = new (int, int, int)[] { (0, 0, 0), (65535, 0, 0), (0, 65535, 0) };
        var uv = new (int, int)[] { (0, 0), (65535, 0), (0, 65535) };
        var normals = new (int, int, int)[] { (32768, 32768, 65535), (32768, 32768, 65535), (32768, 32768, 65535) };
        LlsdMap F(bool withUv, bool withNormals) => MeshTestAssets.Face(points, [0, 1, 2], [-0.5, -0.5, 0], [0.5, 0.5, 0], withUv ? uv : null, null, null, withNormals ? normals : null);
        MeshStatus Of(LlsdMap face) => Parse(MeshTestAssets.Asset([face])).Status;
        Assert.That(Of(F(false, false)), Is.EqualTo(MeshStatus.Ok), "missing optional UV and normals are valid");
        Assert.That(Of(F(true, true)), Is.EqualTo(MeshStatus.Ok));
        Assert.That(Of(Replace(F(true, true), "Normal", new byte[12])), Is.EqualTo(MeshStatus.Invalid), "Normal for two of three vertices");
        Assert.That(Of(Replace(F(true, true), "Normal", new byte[19])), Is.EqualTo(MeshStatus.Invalid));
        Assert.That(Of(Replace(F(true, true), "Normal", new byte[24])), Is.EqualTo(MeshStatus.Invalid), "too long");
        Assert.That(Of(Replace(F(true, true), "TexCoord0", new byte[8])), Is.EqualTo(MeshStatus.Invalid));
        Assert.That(Of(Replace(F(true, true), "TexCoord0", new byte[16])), Is.EqualTo(MeshStatus.Invalid));
        Assert.That(Of(Without(F(true, true), "TexCoord0Domain")), Is.EqualTo(MeshStatus.Invalid), "UVs need their domain");
        Assert.That(Of(Replace(F(true, true), "TexCoord0Domain", MeshTestAssets.Domain([0.0, 0.0, 0.0], [1.0, 1.0, 1.0]))), Is.EqualTo(MeshStatus.Invalid));
        Assert.That(Of(Replace(F(true, true), "TexCoord0Domain", MeshTestAssets.Domain([1.0, 0.0], [0.0, 1.0]))), Is.EqualTo(MeshStatus.Invalid), "unordered");
        Assert.That(Of(Replace(F(true, true), "TexCoord0Domain", MeshTestAssets.Domain([-4096.0, -4096.0], [4096.0, 4096.0]))), Is.EqualTo(MeshStatus.Ok));
        Assert.That(Of(Replace(F(true, true), "TexCoord0Domain", MeshTestAssets.Domain([-4096.5, 0.0], [1.0, 1.0]))), Is.EqualTo(MeshStatus.Unsupported));
        Assert.That(Of(Replace(F(true, true), "TexCoord0Domain", MeshTestAssets.Domain([0.0, double.NaN], [1.0, 1.0]))), Is.EqualTo(MeshStatus.Invalid));
        Assert.That(Of(Replace(F(true, true), "TexCoord0", "text")), Is.EqualTo(MeshStatus.BadBlock));
        // TexCoord1 and unknown entries are bounded metadata.
        Assert.That(Of(F(true, true).With("TexCoord1", new byte[12]).With("Tangent", 1)), Is.EqualTo(MeshStatus.Ok));
        // A domain without its buffer is ignored (the viewer reads no UVs then).
        var onlyDomain = Without(F(true, true), "TexCoord0");
        Assert.That(Of(onlyDomain), Is.EqualTo(MeshStatus.Ok));
        Assert.That(Parse(MeshTestAssets.Asset([onlyDomain])).Mesh.Slots[0].TexCoord, Is.Null);
    }

    [Test]
    public void DuplicateKeysInsideFaceBlocksAreRejected() {
        var face = MeshTestAssets.Quad();
        Assert.That(Parse(MeshTestAssets.Asset([face.With("Position", new byte[18])])).Status, Is.EqualTo(MeshStatus.BadBlock));
        Assert.That(Parse(MeshTestAssets.Asset([face.With("NoGeometry", true)])).Status, Is.EqualTo(MeshStatus.BadBlock));
    }

    [Test]
    public void NoGeometryIsPresenceNotTruthAndKeepsOrdinalsEvenWhenFalse() {
        var quad = MeshTestAssets.Quad();
        foreach (object value in new object[] { true, false, 0, "no", null }) {
            var result = Parse(MeshTestAssets.Asset([new LlsdMap().With("NoGeometry", value), quad, new LlsdMap().With("NoGeometry", value).With("Position", new byte[6]), quad]));
            Assert.That(result.Ok, Is.True, $"NoGeometry={value ?? "undef"}: {result.Detail}");
            Assert.That(result.Mesh.Slots.Select(s => s?.Ordinal), Is.EqualTo(new int?[] { null, 1, null, 3 }), "ordinals are never compressed");
        }
        // A mistyped buffer is a malformed block even in an otherwise empty slot: nothing is guessed.
        AssertOmitted(Parse(MeshTestAssets.Asset([quad, new LlsdMap().With("NoGeometry", false).With("Position", "garbage")])), MeshStatus.BadBlock);
        // A mesh made only of empty slots draws nothing and is omitted.
        AssertOmitted(Parse(MeshTestAssets.Asset([new LlsdMap().With("NoGeometry", true)])), MeshStatus.Invalid);
    }

    [Test]
    public void ARiggedMeshReadsAsAnOrdinaryOneWhateverItsWeightsAndSkinHold() {
        var points = new (int, int, int)[] { (0, 0, 0), (65535, 0, 0), (0, 65535, 0) };
        var weighted = MeshTestAssets.Face(points, [0, 1, 2], [-0.5, -0.5, 0], [0.5, 0.5, 0]).With("Weights", new byte[] { 1, 0xff, 0xff, 0xff });
        Assert.That(Parse(MeshTestAssets.Asset([weighted])).Ok, Is.True, "the viewer ignores the weights of a mesh that is not in an animated object (ADR 0092), damaged ones too");
        var emptyWeights = MeshTestAssets.Face(points, [0, 1, 2], [-0.5, -0.5, 0], [0.5, 0.5, 0]).With("Weights", new byte[0]);
        Assert.That(Parse(MeshTestAssets.Asset([emptyWeights])).Ok, Is.True, "empty Weights carry no skinning");
        var skin = new LlsdMap().With("skin", new LlsdMap().With("offset", 100).With("size", 40));
        Assert.That(Parse(MeshTestAssets.Asset([MeshTestAssets.Quad()], skin)).Ok, Is.True, "a skin block outside the asset is not even looked at");
        var emptySkin = new LlsdMap().With("skin", new LlsdMap().With("offset", 100).With("size", 0));
        Assert.That(Parse(MeshTestAssets.Asset([MeshTestAssets.Quad()], emptySkin)).Ok, Is.True, "a zero-size skin block is no skin");
        var version = new LlsdMap().With("version", 1000);
        AssertOmitted(Parse(MeshTestAssets.Asset([MeshTestAssets.Quad()], version)), MeshStatus.Unsupported, "viewer MAX_MESH_VERSION");
        Assert.That(Parse(MeshTestAssets.Asset([MeshTestAssets.Quad()], new LlsdMap().With("version", 999))).Ok, Is.True);
    }

    [Test]
    public void BlockTrailingBytesAfterTheArrayAreIgnoredLikeTheViewerAndATruncatedArrayIsNot() {
        var quad = MeshTestAssets.Quad();
        byte[] raw = [.. MeshTestAssets.Marker, .. MeshTestAssets.Llsd(new object[] { quad }), .. "trailing junk"u8.ToArray()];
        Assert.That(Parse(MeshTestAssets.Asset(MeshTestAssets.Compress(raw))).Ok, Is.True);
        // Every truncation of the inflated array fails.
        var clean = MeshTestAssets.Llsd(new object[] { quad });
        for (int cut = 0; cut < clean.Length; cut += Math.Max(1, cut < 60 ? 1 : 7))
            Assert.That(Parse(MeshTestAssets.Asset(MeshTestAssets.Compress([.. MeshTestAssets.Marker, .. clean[..cut]]))).Ok, Is.False, $"array cut at {cut}");
        // The marker is optional in the block too, and a block that is a map instead of an array is wrong.
        Assert.That(Parse(MeshTestAssets.Asset(MeshTestAssets.Compress(clean))).Ok, Is.True);
        AssertOmitted(Parse(MeshTestAssets.Asset(MeshTestAssets.Compress(MeshTestAssets.Llsd(new LlsdMap())))), MeshStatus.BadBlock);
    }

    // ---- Strict zlib -------------------------------------------------------------------------------------------

    private static (byte[] Buffer, int Length) Inflate(byte[] stream, MeshLimits limits = null, Action<int> onChunk = null) =>
        MeshAssetParser.Inflate(stream, 0, stream.Length, limits ?? Default, new MeshWork(CancellationToken.None, null), onChunk);

    private static MeshStatus InflateStatus(byte[] stream, MeshLimits limits = null) {
        try { var (buffer, _) = Inflate(stream, limits); System.Buffers.ArrayPool<byte>.Shared.Return(buffer); return MeshStatus.Ok; }
        catch (MeshRejectedException e) { return e.Status; }
    }

    [Test]
    public void EveryProperPrefixOfACompleteZlibBlockIsRejectedAndTheCompleteBlockIsAccepted() {
        var plain = new byte[4000]; new Random(5).NextBytes(plain);
        foreach (var level in new[] { CompressionLevel.Optimal, CompressionLevel.NoCompression, CompressionLevel.Fastest, CompressionLevel.SmallestSize }) {
            var stream = MeshTestAssets.Compress(plain, level);
            Assert.That(InflateStatus(stream), Is.EqualTo(MeshStatus.Ok), level.ToString());
            for (int cut = 0; cut < stream.Length; ++cut)
                Assert.That(InflateStatus(stream[..cut]), Is.EqualTo(MeshStatus.BadCompression), $"{level}: truncated to {cut} of {stream.Length}");
        }
    }

    [Test]
    public void ChecksumCorruptionIsRejectedAndTrailingBytesAreIgnoredLikeTheViewer() {
        var plain = Enumerable.Range(0, 3000).Select(i => (byte)(i * 31)).ToArray();
        var stream = MeshTestAssets.Compress(plain);
        var corrupt = (byte[])stream.Clone(); corrupt[^1] ^= 0x5a;
        Assert.That(InflateStatus(corrupt), Is.EqualTo(MeshStatus.BadCompression), "bad Adler-32");
        var header = (byte[])stream.Clone(); header[0] = 0x00;
        Assert.That(InflateStatus(header), Is.EqualTo(MeshStatus.BadCompression), "bad zlib header (it is not skipped)");
        // Trailing bytes and a second concatenated stream: zlib stops at Z_STREAM_END and the viewer never looks at the rest.
        var (buffer, length) = Inflate([.. stream, .. "junk"u8.ToArray()]);
        Assert.That(buffer.AsSpan(0, length).ToArray(), Is.EqualTo(plain));
        System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        (buffer, length) = Inflate([.. stream, .. MeshTestAssets.Compress([1, 2, 3])]);
        Assert.That(length, Is.EqualTo(plain.Length), "only the first stream is read");
        System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
    }

    [Test]
    public void LargeBlocksCrossingManyInflateBufferAndInputReadBoundariesRoundTrip() {
        // Incompressible data makes the compressed block much larger than the inflater's read-ahead buffer (fragmented input
        // reads); 3 MiB of output crosses several buffer growths and many 32 KiB chunk reads.
        var plain = new byte[3 * 1024 * 1024 + 123]; new Random(11).NextBytes(plain);
        var stream = MeshTestAssets.Compress(plain, CompressionLevel.Fastest);
        Assert.That(stream.Length, Is.GreaterThan(1024 * 1024));
        int chunks = 0; long produced = 0;
        var (buffer, length) = Inflate(stream, Default, n => { ++chunks; produced += n; });
        try {
            Assert.That(length, Is.EqualTo(plain.Length));
            Assert.That(buffer.AsSpan(0, length).SequenceEqual(plain), Is.True);
            Assert.That(chunks, Is.GreaterThan(plain.Length / Default.InflateChunkBytes - 1));
            Assert.That(produced, Is.EqualTo(plain.Length));
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
        // Small chunk sizes work too (more iterations, same bytes).
        var smallChunks = Default with { InflateChunkBytes = 1000 };
        var small = new byte[10_000]; new Random(3).NextBytes(small);
        var (b2, l2) = Inflate(MeshTestAssets.Compress(small), smallChunks);
        Assert.That(b2.AsSpan(0, l2).SequenceEqual(small), Is.True);
        System.Buffers.ArrayPool<byte>.Shared.Return(b2);
    }

    [Test]
    public void InflateBoundAcceptsExactlyTheLimitAndRejectsOneByteMoreWithinChunks() {
        var plain = new byte[100_000];
        var stream = MeshTestAssets.Compress(plain);
        Assert.That(InflateStatus(stream, Default with { MaxInflatedBytes = 100_000 }), Is.EqualTo(MeshStatus.Ok));
        Assert.That(InflateStatus(stream, Default with { MaxInflatedBytes = 99_999 }), Is.EqualTo(MeshStatus.TooLarge));
        // A pure bomb: 8 MiB of zeros in a few KiB, bound 100 KiB, chunk 4 KiB: stopped after about 26 chunks.
        var bomb = MeshTestAssets.Compress(new byte[8 * 1024 * 1024], CompressionLevel.SmallestSize);
        long produced = 0; int chunks = 0;
        try { Inflate(bomb, Default with { MaxInflatedBytes = 100 * 1024, InflateChunkBytes = 4096 }, n => { produced += n; ++chunks; }); Assert.Fail("expected rejection"); }
        catch (MeshRejectedException e) { Assert.That(e.Status, Is.EqualTo(MeshStatus.TooLarge)); }
        Assert.That(produced, Is.EqualTo(100 * 1024));
        Assert.That(chunks, Is.EqualTo(25));
    }

    // ---- Cancellation inside the work ---------------------------------------------------------------------------

    [Test]
    public void ParserChecksCancellationInsideInflateAndLlsdScanningAndDecodeLoops() {
        var asset = MeshTestAssets.Asset([MeshTestAssets.Grid(40)]); // 41*41 vertices, 3200 triangles
        var highest = new Dictionary<MeshStage, int>();
        var observe = Default with { Checkpoint = (stage, n) => highest[stage] = Math.Max(highest.GetValueOrDefault(stage), n) };
        Assert.That(MeshAssetParser.Parse(asset, observe, CancellationToken.None).Ok, Is.True);
        foreach (var stage in new[] { MeshStage.Header, MeshStage.Inflate, MeshStage.Llsd, MeshStage.Decode, MeshStage.Index })
            Assert.That(highest.ContainsKey(stage), Is.True, stage + " checked cancellation");
        Assert.That(highest[MeshStage.Decode], Is.GreaterThanOrEqualTo(1024), "the sample decode loops check at least every 1024 samples");
        Assert.That(highest[MeshStage.Index], Is.GreaterThanOrEqualTo(1024), "the index validation loop is its own cancellation site");

        foreach (var stage in new[] { MeshStage.Header, MeshStage.Inflate, MeshStage.Llsd, MeshStage.Decode, MeshStage.Index }) {
            foreach (int at in new[] { 0, highest[stage] / 2, highest[stage] }) {
                using var cts = new CancellationTokenSource();
                bool cancelled = false;
                var limits = Default with { Checkpoint = (s, n) => { if (s == stage && n >= at && !cancelled) { cancelled = true; cts.Cancel(); } } };
                Assert.Throws<OperationCanceledException>(() => MeshAssetParser.Parse(asset, limits, cts.Token), $"cancel in {stage} at {at}");
            }
        }
    }

    // ---- Viewer-faithful empties -----------------------------------------------------------------------

    [Test]
    public void ASlotWithoutAUsableIndexListIsSkippedKeepingItsOrdinalWhileTheOtherFacesDraw() {
        // Viewer llvolume.cpp 2444-2448: `if (idx.empty() || face.mNumIndices < 3) { ...; continue; }` - the face is skipped.
        var quad = MeshTestAssets.Quad();
        foreach (var (name, face) in new (string, LlsdMap)[] {
            ("empty TriangleList", Replace(MeshTestAssets.Quad(), "TriangleList", new byte[0])),
            ("absent TriangleList", Without(MeshTestAssets.Quad(), "TriangleList")),
            ("two indices", Replace(MeshTestAssets.Quad(), "TriangleList", MeshTestAssets.Ushorts([0, 1]))),
            ("empty list and Weights", Replace(MeshTestAssets.Quad(), "TriangleList", new byte[0]).With("Weights", new byte[] { 1, 2, 3 })),
            ("empty list, no Position", new LlsdMap().With("TriangleList", new byte[0])),
        }) {
            var result = Parse(MeshTestAssets.Asset([face, quad]));
            Assert.That(result.Ok, Is.True, name + ": " + result.Detail);
            Assert.That(result.Mesh.Slots.Select(s => s?.Ordinal), Is.EqualTo(new int?[] { null, 1 }), name);
            Assert.That(result.Mesh.TotalTriangles, Is.EqualTo(2), name);
        }
        // Nothing left to draw: omitted.
        AssertOmitted(Parse(MeshTestAssets.Asset([Replace(MeshTestAssets.Quad(), "TriangleList", new byte[0])])), MeshStatus.Invalid);
        // Three indices is the smallest list; a nonempty list of the wrong size is still malformed, as is a bad index.
        Assert.That(Parse(MeshTestAssets.Asset([Replace(MeshTestAssets.Quad(), "TriangleList", MeshTestAssets.Ushorts([0, 1, 2]))])).Ok, Is.True);
        AssertOmitted(Parse(MeshTestAssets.Asset([quad, Replace(MeshTestAssets.Quad(), "TriangleList", MeshTestAssets.Ushorts([0, 1, 2, 3]))])), MeshStatus.Invalid);
    }

    [Test]
    public void EmptyNormalAndTexCoord0BlobsAreAbsentAsInTheViewer() {
        // Viewer llvolume.cpp 2502 `if (!norm.empty())` and 2526 `if (!tc.empty())`: empty buffers mean zero normals / UVs.
        var face = Replace(Replace(MeshTestAssets.Quad(), "TexCoord0", new byte[0]), "TexCoord0Domain", MeshTestAssets.Domain([0.0, 0.0], [1.0, 1.0])).With("Normal", new byte[0]);
        var result = Parse(MeshTestAssets.Asset([face]));
        Assert.That(result.Ok, Is.True, result.Detail);
        Assert.That(result.Mesh.Slots[0].Normal, Is.Null); Assert.That(result.Mesh.Slots[0].TexCoord, Is.Null);
        // Empty TexCoord0 does not even need its domain.
        Assert.That(Parse(MeshTestAssets.Asset([Replace(Without(MeshTestAssets.Quad(), "TexCoord0Domain"), "TexCoord0", new byte[0])])).Ok, Is.True);
        // An empty Position with indices is still malformed (the viewer would index nothing).
        AssertOmitted(Parse(MeshTestAssets.Asset([Replace(MeshTestAssets.Quad(), "Position", new byte[0])])), MeshStatus.Invalid);
    }

    // ---- Fixed-seed mutation fuzz ----------------------------------------------------------------------

    private static byte[] Inflated(byte[] asset, int offset, int size) {
        using var input = new MemoryStream(asset, offset, size);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        zlib.CopyTo(output);
        return output.ToArray();
    }

    [Test]
    public void FixedSeedMutationFuzzOfEveryFixtureAndSyntheticAssetOnlyProducesHandledOutcomes() {
        var random = new Random(20260118);
        var seeds = new List<(string Name, byte[] Asset)>();
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(MeshTestAssets.Fixture("x"))!, "*.llmesh").OrderBy(f => f, StringComparer.Ordinal))
            seeds.Add((Path.GetFileName(file), File.ReadAllBytes(file)));
        var blocks = new List<(string Name, byte[] Raw)> {
            ("fixture-high-only", Inflated(MeshTestAssets.FixtureBytes("high-only.llmesh"), 71, 287)),
            ("fixture-ring-low", Inflated(MeshTestAssets.FixtureBytes("high-ring-low-solid.llmesh"), 119, 287)),
            ("grid-normals", [.. MeshTestAssets.Marker, .. MeshTestAssets.Llsd(new List<object> { MeshTestAssets.Face(
                Enumerable.Range(0, 25).Select(i => (i % 5 * 16000, i / 5 * 16000, 0)).ToList(),
                Enumerable.Range(0, 16).SelectMany(c => { int a = c / 4 * 5 + c % 4; return new[] { a, a + 1, a + 6, a, a + 6, a + 5 }; }),
                [-0.5, -0.5, 0.0], [0.5, 0.5, 0.0], Enumerable.Range(0, 25).Select(i => (i % 5 * 16000, i / 5 * 16000)).ToList(), [0.0, 0.0], [1.0, 1.0],
                Enumerable.Range(0, 25).Select(_ => (32768, 32768, 65535)).ToList()) })]),
        };
        var outcomes = new SortedDictionary<string, int>();
        int total = 0;
        void Run(string name, byte[] asset) {
            ++total;
            MeshParseResult result;
            try { result = MeshAssetParser.Parse(asset, Default, CancellationToken.None); }
            catch (Exception e) { Assert.Fail($"{name}: parser threw {e.GetType().Name}: {e.Message}"); return; }
            outcomes.TryGetValue(result.Status.ToString(), out int n); outcomes[result.Status.ToString()] = n + 1;
            if (!result.Ok) { Assert.That(result.Mesh, Is.Null); return; }
            Assert.That(result.Mesh.TotalVertices, Is.LessThanOrEqualTo(Default.MaxTotalVertices));
            foreach (int detail in new[] { 0, 3 }) {
                SimplifiedMesh simplified;
                MeshStatus status;
                try { simplified = MeshSimplifier.Simplify(result.Mesh, detail, Default, CancellationToken.None, out status); }
                catch (Exception e) { Assert.Fail($"{name}: simplifier threw {e.GetType().Name}: {e.Message}"); return; }
                if (simplified == null) { Assert.That(status, Is.EqualTo(MeshStatus.Invalid).Or.EqualTo(MeshStatus.LimitExceeded)); continue; }
                Assert.That(simplified.Triangles, Is.LessThanOrEqualTo(Default.MaxOutputTriangles));
                Assert.That(simplified.Vertices, Is.LessThanOrEqualTo(Default.MaxOutputVertices));
                Assert.That(() => GeometryCodec.Encode(MeshGeometryBuilder.Build(simplified), Default.GeometryLimits), Throws.Nothing, name);
            }
        }
        byte[] Mutate(byte[] source) {
            var copy = (byte[])source.Clone();
            switch (random.Next(4)) {
                case 0: copy[random.Next(copy.Length)] ^= (byte)(1 << random.Next(8)); break;
                case 1: for (int i = 0, n = 1 + random.Next(4); i < n; ++i) copy[random.Next(copy.Length)] = (byte)random.Next(256); break;
                case 2: return copy[..random.Next(1, copy.Length)];
                default: { int at = random.Next(copy.Length); var tail = copy[at..]; return [.. copy[..at], .. new[] { (byte)random.Next(256) }, .. tail]; }
            }
            return copy;
        }
        foreach (var (name, asset) in seeds) {
            Run(name, asset);
            for (int i = 0; i < 150; ++i) Run(name + " whole-asset mutation", Mutate(asset));
        }
        foreach (var (name, raw) in blocks) {
            for (int i = 0; i < 600; ++i) Run(name + " block mutation", MeshTestAssets.Asset(MeshTestAssets.Compress(Mutate(raw))));
        }
        TestContext.Out.WriteLine($"{total} cases: " + string.Join(", ", outcomes.Select(o => $"{o.Key}={o.Value}")));
        Assert.That(total, Is.GreaterThan(3000));
        Assert.That(outcomes.ContainsKey("Ok"), Is.True, "the corpus reaches the simplifier");
        Assert.That(outcomes.Keys.Except(["Ok", "BadHeader", "NoHighLod", "BadDescriptor", "BadCompression", "BadBlock", "LimitExceeded", "Invalid", "Unsupported", "TooLarge"]), Is.Empty);
    }

    [Test]
    public void AnAlreadyCancelledTokenStopsBeforeAnyWork() {
        using var cts = new CancellationTokenSource(); cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => MeshAssetParser.Parse(Ring(), Default, cts.Token));
    }
}
