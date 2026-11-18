using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Anaximander;
using Anaximander.Geometry;
using NUnit.Framework;
using UnitTests.Rendering;

namespace UnitTests.Geometry;

/// <summary>Grouped sculpt and mesh geometry payloads for the processed store: round trips, bounds, forged-payload rejection.</summary>
[TestFixture, Category("Rendering")]
public class GeometryGroupCodecTests {
    internal static GeometryMesh Sculpt(int sides, byte type = 3, bool mirror = false, bool invert = true) {
        var map = BoundedTextureDecoder.Decode(TextureDecodeTests.Asset("sculpts/plane-16.jp2"));
        return SculptMesher.Build(new SculptReference(Guid.NewGuid(), type, mirror, invert), map, sides, CancellationToken.None);
    }

    internal static GeometryMesh Mesh(int detail, string fixture = "high-ring-low-solid.llmesh") {
        var parsed = MeshAssetParser.Parse(MeshTestAssets.FixtureBytes(fixture), MeshLimits.Default, CancellationToken.None);
        Assert.That(parsed.Ok, Is.True);
        return MeshGeometryBuilder.Build(MeshSimplifier.Simplify(parsed.Mesh, detail, MeshLimits.Default, CancellationToken.None, out _));
    }

    internal static void AssertSame(GeometryMesh expected, GeometryMesh actual) {
        Assert.That(actual.Vertices.ToArray(), Is.EqualTo(expected.Vertices.ToArray()));
        Assert.That(actual.Triangles.ToArray(), Is.EqualTo(expected.Triangles.ToArray()));
    }

    private static void AssertForgedSculpt(byte[] bytes, string why) => Assert.Throws<InvalidDataException>(() => SculptGeometryGroupCodec.Decode(bytes), why);
    private static void AssertForgedMesh(byte[] bytes, string why) => Assert.Throws<InvalidDataException>(() => MeshGeometryGroupCodec.Decode(bytes), why);

    // ---- Sculpt groups ----------------------------------------------------------------------------------------------------------

    [Test]
    public void ASculptGroupOfSeveralTypesFlagsAndDetailsRoundTripsEveryVertexAndTriangle() {
        var variants = new[] {
            (new SculptVariantKey(1, false, false, 4), Sculpt(4, 1, false, false)),
            (new SculptVariantKey(3, false, true, 8), Sculpt(8, 3, false, true)),
            (new SculptVariantKey(3, false, true, 16), Sculpt(16, 3, false, true)),
            (new SculptVariantKey(3, true, true, 16), Sculpt(16, 3, true, true)),
            (new SculptVariantKey(4, true, false, 8), Sculpt(8, 4, true, false)),
        };
        Assert.That(variants.All(v => v.Item2 != null), Is.True);
        var bytes = SculptGeometryGroupCodec.Encode(variants);
        Assert.That(bytes[..4], Is.EqualTo("AXSG"u8.ToArray())); Assert.That(bytes[4], Is.EqualTo(SculptGeometryGroupCodec.Version)); Assert.That(bytes[5], Is.EqualTo(5));
        var decoded = SculptGeometryGroupCodec.Decode(bytes);
        Assert.That(decoded.Select(d => d.Key), Is.EqualTo(variants.Select(v => v.Item1)));
        for (int i = 0; i < variants.Length; ++i) AssertSame(variants[i].Item2, decoded[i].Mesh);
        Assert.That(SculptGeometryGroupCodec.Encode(decoded.Select(d => (d.Key, d.Mesh)).ToArray()), Is.EqualTo(bytes), "re-encoding is byte stable");
    }

    [Test]
    public void SculptEncodeRejectsEmptyTooManyUnsortedDuplicateAndInvalidKeys() {
        var mesh = Sculpt(4);
        (SculptVariantKey, GeometryMesh) V(byte type, bool m, bool i, int sides) => (new SculptVariantKey(type, m, i, sides), mesh);
        Assert.Throws<ArgumentException>(() => SculptGeometryGroupCodec.Encode([]));
        Assert.Throws<ArgumentException>(() => SculptGeometryGroupCodec.Encode([V(3, false, false, 8), V(3, false, false, 4)]), "descending sides");
        Assert.Throws<ArgumentException>(() => SculptGeometryGroupCodec.Encode([V(3, false, false, 4), V(3, false, false, 4)]), "duplicate");
        Assert.Throws<ArgumentException>(() => SculptGeometryGroupCodec.Encode([V(3, false, true, 4), V(3, true, false, 4)]), "invert-only (2) before mirror-only (1)");
        Assert.DoesNotThrow(() => SculptGeometryGroupCodec.Encode([V(3, true, false, 4), V(3, false, true, 4)]), "mirror-only (1) then invert-only (2) is ascending");
        Assert.Throws<ArgumentException>(() => SculptGeometryGroupCodec.Encode([V(0, false, false, 4)]), "type 0");
        Assert.Throws<ArgumentException>(() => SculptGeometryGroupCodec.Encode([V(5, false, false, 4)]), "type 5 is a mesh");
        Assert.Throws<ArgumentException>(() => SculptGeometryGroupCodec.Encode([V(3, false, false, 5)]), "sides outside the detail set");
        Assert.Throws<ArgumentNullException>(() => SculptGeometryGroupCodec.Encode(null));
        Assert.Throws<ArgumentNullException>(() => SculptGeometryGroupCodec.Encode([(new SculptVariantKey(3, false, false, 4), (GeometryMesh)null)]), "null mesh");
        // The group maximum: 4 types x 4 flag combinations x 3 grid details.
        var all = new List<(SculptVariantKey, GeometryMesh)>();
        for (byte type = 1; type <= 4; ++type) foreach (int flags in new[] { 0, 1, 2, 3 }) foreach (int sides in SculptMesher.DetailSides)
            all.Add((new SculptVariantKey(type, (flags & 1) != 0, (flags & 2) != 0, sides), mesh));
        Assert.That(all, Has.Count.EqualTo(SculptGeometryGroupCodec.MaximumVariants));
        var full = SculptGeometryGroupCodec.Encode(all);
        Assert.That(SculptGeometryGroupCodec.Decode(full), Has.Length.EqualTo(48));
        Assert.Throws<ArgumentException>(() => SculptGeometryGroupCodec.Encode([.. all, V(4, true, true, 16)]), "49 variants");
    }

    [Test]
    public void EverySculptGroupFitsTheStoresValueCapAtTheLargestViewerGrid() {
        int maxVertices = 0, maxTriangles = 0;
        for (int width = 8; width <= 700; ++width)
            for (int height = 8; height <= 700; height += width % 3 == 0 ? 1 : 7)
                foreach (int sides in SculptMesher.DetailSides)
                    if (SculptMesher.GridSize(width, height, sides) is var (rows, columns)) {
                        maxVertices = Math.Max(maxVertices, rows * columns); maxTriangles = Math.Max(maxTriangles, 2 * (rows - 1) * (columns - 1));
                    }
        Assert.That(maxVertices, Is.LessThanOrEqualTo(SculptGeometryGroupCodec.Limits.Vertices));
        Assert.That(maxTriangles, Is.LessThanOrEqualTo(SculptGeometryGroupCodec.Limits.Triangles));
        long worst = 6 + SculptGeometryGroupCodec.MaximumVariants * (7 + 16 + maxVertices * 32L + maxTriangles * 13L);
        TestContext.Out.WriteLine($"sculpt maxima: {maxVertices} vertices, {maxTriangles} triangles per variant; worst 48-variant group {worst} bytes; mask group maximum {MaskVariantCodec.MaximumBytes} bytes");
        Assert.That(worst, Is.LessThan(1024 * 1024), "even 48 largest variants stay under the 1 MiB per-value cap (largest grid " + maxVertices + " vertices)");
    }

    [Test]
    public void ForgedSculptGroupsAreRejectedBeforeAnyLargeAllocation() {
        var good = SculptGeometryGroupCodec.Encode([(new SculptVariantKey(3, false, true, 4), Sculpt(4)), (new SculptVariantKey(3, false, true, 8), Sculpt(8))]);
        Assert.DoesNotThrow(() => SculptGeometryGroupCodec.Decode(good));
        for (int length = 0; length < good.Length; length += Math.Max(1, length < 80 ? 1 : 37)) AssertForgedSculpt(good[..length], $"prefix {length}");
        AssertForgedSculpt(good[..^1], "one byte short"); AssertForgedSculpt([.. good, 0], "trailing byte");
        byte[] With(int index, byte value) { var copy = (byte[])good.Clone(); copy[index] = value; return copy; }
        AssertForgedSculpt(With(0, (byte)'Z'), "magic"); AssertForgedSculpt(With(4, 0), "version 0"); AssertForgedSculpt(With(4, 2), "version 2");
        AssertForgedSculpt(With(5, 0), "no variants"); AssertForgedSculpt(With(5, 49), "49 variants"); AssertForgedSculpt(With(5, 1), "count below the payload"); AssertForgedSculpt(With(5, 3), "count above the payload");
        AssertForgedSculpt(With(6, 0), "type 0"); AssertForgedSculpt(With(6, 5), "type 5"); AssertForgedSculpt(With(6, 255), "type 255");
        AssertForgedSculpt(With(7, 4), "reserved flag bit"); AssertForgedSculpt(With(7, 3), "flags 3 sort after the second variant's flags 2");
        AssertForgedSculpt(With(8, 5), "sides 5"); AssertForgedSculpt(With(8, 0), "sides 0"); AssertForgedSculpt(With(8, 32), "sides 32");
        // Lying lengths: huge claims are compared with the bytes present before anything is allocated.
        foreach (uint claimed in new uint[] { 0, 1, (uint)good.Length, 0x7fffffff, uint.MaxValue }) {
            var forged = (byte[])good.Clone(); BinaryPrimitives.WriteUInt32LittleEndian(forged.AsSpan(9), claimed);
            long before = GC.GetAllocatedBytesForCurrentThread();
            AssertForgedSculpt(forged, "length " + claimed);
            Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.LessThan(256 * 1024), "claimed " + claimed);
        }
        // Out of order second variant.
        int second = 6 + 7 + (int)BinaryPrimitives.ReadUInt32LittleEndian(good.AsSpan(9));
        AssertForgedSculpt(With(second + 2, 4), "duplicate key: sides 4 again");
        // Inner payload damage and a payload that is valid AXGM but outside the sculpt limits.
        AssertForgedSculpt(With(6 + 7, (byte)'Z'), "inner magic");
        var outside = GeometryCodec.Encode(Mesh(3));
        var framed = new byte[6 + 7 + outside.Length];
        "AXSG"u8.CopyTo(framed); framed[4] = 1; framed[5] = 1; framed[6] = 3; framed[7] = 2; framed[8] = 4;
        BinaryPrimitives.WriteUInt32LittleEndian(framed.AsSpan(9), (uint)outside.Length); outside.CopyTo(framed.AsSpan(13));
        AssertForgedSculpt(framed, "a mesh with face ordinals above 0 is not a sculpt");
        AssertForgedSculpt(new byte[SculptGeometryGroupCodec.MaximumVariants * 100000], "over the store's value cap");
    }

    // ---- Mesh groups ------------------------------------------------------------------------------------------------------------

    [Test]
    public void AMeshGroupRoundTripsEveryDetailTierExactly() {
        var variants = Enumerable.Range(0, 4).Select(d => (d, Mesh(d, "high-only.llmesh"))).ToArray();
        var bytes = MeshGeometryGroupCodec.Encode(variants);
        Assert.That(bytes[..4], Is.EqualTo("AXMG"u8.ToArray())); Assert.That(bytes[4], Is.EqualTo(MeshGeometryGroupCodec.Version)); Assert.That(bytes[5], Is.EqualTo(4));
        var decoded = MeshGeometryGroupCodec.Decode(bytes);
        Assert.That(decoded.Select(d => d.Detail), Is.EqualTo(new[] { 0, 1, 2, 3 }));
        for (int i = 0; i < 4; ++i) AssertSame(variants[i].Item2, decoded[i].Mesh);
        Assert.That(MeshGeometryGroupCodec.Encode(decoded.Select(d => (d.Detail, d.Mesh)).ToArray()), Is.EqualTo(bytes));
        // A sparse selection of tiers is valid too.
        Assert.That(MeshGeometryGroupCodec.Decode(MeshGeometryGroupCodec.Encode([(1, variants[1].Item2), (3, variants[3].Item2)])).Select(d => d.Detail), Is.EqualTo(new[] { 1, 3 }));
    }

    [Test]
    public void MeshEncodeRejectsEmptyTooManyUnsortedDuplicateAndInvalidDetails() {
        var mesh = Mesh(3, "high-only.llmesh");
        Assert.Throws<ArgumentException>(() => MeshGeometryGroupCodec.Encode([]));
        Assert.Throws<ArgumentException>(() => MeshGeometryGroupCodec.Encode([(2, mesh), (1, mesh)]), "descending");
        Assert.Throws<ArgumentException>(() => MeshGeometryGroupCodec.Encode([(1, mesh), (1, mesh)]), "duplicate");
        Assert.Throws<ArgumentException>(() => MeshGeometryGroupCodec.Encode([(4, mesh)]), "detail 4");
        Assert.Throws<ArgumentException>(() => MeshGeometryGroupCodec.Encode([(-1, mesh)]), "detail -1");
        Assert.Throws<ArgumentException>(() => MeshGeometryGroupCodec.Encode([(0, mesh), (1, mesh), (2, mesh), (3, mesh), (3, mesh)]), "five variants");
        Assert.Throws<ArgumentNullException>(() => MeshGeometryGroupCodec.Encode(null));
        // A mesh outside the mesh invariants (coordinates beyond the exporter box) is not written.
        var outside = new GeometryMesh(System.Collections.Immutable.ImmutableArray.CreateRange(mesh.Vertices.Select(v => v with { Position = v.Position * 3f })), mesh.Triangles);
        Assert.Throws<ArgumentException>(() => MeshGeometryGroupCodec.Encode([(0, outside)]));
    }

    private static GeometryMesh BigMesh(int vertices, int triangles) {
        var verts = Enumerable.Range(0, vertices).Select(i => new MeshVertex(new LibreMetaverse.Vector3((i % 100) / 250f - .2f, (i / 100 % 100) / 250f - .2f, 0), LibreMetaverse.Vector3.UnitZ, new LibreMetaverse.Vector2(0, 0))).ToArray();
        var tris = Enumerable.Range(0, triangles).Select(i => new MeshTriangle(i % vertices, (i + 1) % vertices, (i + 2) % vertices, 0)).ToArray();
        return new GeometryMesh(System.Collections.Immutable.ImmutableArray.Create(verts), System.Collections.Immutable.ImmutableArray.Create(tris));
    }

    /// <summary>A non-planar (z grows with x*y) grid of cells x cells quads: only exact planar collapses reduce, so nothing here can.</summary>
    private static byte[] CurvedGridAsset(int cells) {
        int n = cells + 1; const int step = 1023;
        var points = new List<(int, int, int)>(); var uvs = new List<(int, int)>(); var indices = new List<int>();
        for (int iy = 0; iy < n; ++iy) for (int ix = 0; ix < n; ++ix) { points.Add((ix * step, iy * step, (ix * iy * 13) % 65536)); uvs.Add((ix * step, iy * step)); }
        for (int iy = 0; iy < cells; ++iy) for (int ix = 0; ix < cells; ++ix) {
            int a = iy * n + ix, b = a + 1, c = a + n, d = c + 1;
            indices.AddRange([a, b, d, a, d, c]);
        }
        return MeshTestAssets.Asset([MeshTestAssets.Face(points, indices, [-.5, -.5, -.5], [.5, .5, .5], uvs, [0, 0], [1, 1])]);
    }

    [Test]
    public void TheMeshGroupSizeModelUsesRealPerTierSizesBecauseTheSimplifierTargetIsAdvisory() {
        // Review 05c F3: a curved mesh keeps its full size at every tier (the per-tier target is advisory).
        var parsed = MeshAssetParser.Parse(CurvedGridAsset(63), MeshLimits.Default, CancellationToken.None);
        Assert.That(parsed.Ok, Is.True, parsed.Detail);
        var tiers = Enumerable.Range(0, 4).Select(d => MeshGeometryBuilder.Build(MeshSimplifier.Simplify(parsed.Mesh, d, MeshLimits.Default, CancellationToken.None, out _))).ToArray();
        Assert.That(tiers.Select(t => t.Triangles.Length), Is.All.EqualTo(7938), "no tier reduced the curved grid: the targets 64/256/1024 are not caps");
        var sizes = tiers.Select(t => MeshGeometryPayload.Encode(t).Length).ToArray();
        TestContext.Out.WriteLine($"curved 7,938-triangle grid: {tiers[0].Vertices.Length} vertices, payload {sizes[0]} bytes per tier");
        for (int count = 1; count <= 4; ++count) {
            long expected = 6 + sizes.Take(count).Sum(size => 5L + size);
            var variants = Enumerable.Range(0, count).Select(d => (d, tiers[d])).ToArray();
            if (expected <= 1024 * 1024) Assert.That(MeshGeometryGroupCodec.Encode(variants), Has.Length.EqualTo(expected), count + " tiers");
            else Assert.Throws<ArgumentException>(() => MeshGeometryGroupCodec.Encode(variants), count + " tiers = " + expected + " bytes exceeds the cap");
        }
        // The hard maximum of one simplified mesh (16,384 vertices, 8,192 triangles) is 630,800 payload bytes: one tier fits, two cannot.
        var worst = BigMesh(16384, 8192);
        int worstBytes = MeshGeometryPayload.Encode(worst).Length;
        Assert.That(worstBytes, Is.EqualTo(32 * 16384 + 13 * 8192 + 16)); Assert.That(worstBytes, Is.EqualTo(630_800));
        Assert.That(MeshGeometryGroupCodec.Encode([(3, worst)]), Has.Length.EqualTo(6 + 5 + 630_800));
        Assert.Throws<ArgumentException>(() => MeshGeometryGroupCodec.Encode([(2, worst), (3, worst)]), "two worst-case tiers are 1,261,616 bytes");
        Assert.That(MeshGeometryGroupCodec.Decode(MeshGeometryGroupCodec.Encode([(3, worst)]))[0].Mesh.Triangles.Length, Is.EqualTo(8192));
        // Two tiers of an 8,000-triangle, 8,000-vertex unreducible mesh round trip (3 x 8,000 x ... stays under the cap).
        var medium = BigMesh(8000, 8000); int mediumBytes = MeshGeometryPayload.Encode(medium).Length;
        Assert.That(6 + 2 * (5 + mediumBytes), Is.LessThan(1024 * 1024));
        Assert.That(MeshGeometryGroupCodec.Decode(MeshGeometryGroupCodec.Encode([(2, medium), (3, medium)])), Has.Length.EqualTo(2));
    }

    [Test]
    public void ForgedMeshGroupsAreRejected() {
        var good = MeshGeometryGroupCodec.Encode([(0, Mesh(0, "high-only.llmesh")), (3, Mesh(3, "high-only.llmesh"))]);
        Assert.DoesNotThrow(() => MeshGeometryGroupCodec.Decode(good));
        for (int length = 0; length < good.Length; length += Math.Max(1, length < 60 ? 1 : 29)) AssertForgedMesh(good[..length], $"prefix {length}");
        AssertForgedMesh([.. good, 0], "trailing byte");
        byte[] With(int index, byte value) { var copy = (byte[])good.Clone(); copy[index] = value; return copy; }
        AssertForgedMesh(With(0, 0), "magic"); AssertForgedMesh(With(4, 2), "version"); AssertForgedMesh(With(5, 0), "zero count"); AssertForgedMesh(With(5, 5), "five variants");
        AssertForgedMesh(With(5, 1), "count below payload"); AssertForgedMesh(With(5, 3), "count above payload");
        AssertForgedMesh(With(6, 4), "detail 4"); AssertForgedMesh(With(6, 255), "detail 255");
        int second = 6 + 5 + (int)BinaryPrimitives.ReadUInt32LittleEndian(good.AsSpan(7));
        AssertForgedMesh(With(second, 0), "equal details"); AssertForgedMesh(With(6, 3), "descending details");
        foreach (uint claimed in new uint[] { 0, 1, 0x7fffffff, uint.MaxValue }) {
            var forged = (byte[])good.Clone(); BinaryPrimitives.WriteUInt32LittleEndian(forged.AsSpan(7), claimed);
            long before = GC.GetAllocatedBytesForCurrentThread();
            AssertForgedMesh(forged, "length " + claimed);
            Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.LessThan(256 * 1024));
        }
        AssertForgedMesh(With(6 + 5, (byte)'Z'), "inner magic");
        AssertForgedMesh(new byte[1024 * 1024 + 1], "over the value cap");
    }

    [Test]
    public void SeededByteFlipsOfValidGroupsNeverThrowAnythingButInvalidData() {
        var sculpt = SculptGeometryGroupCodec.Encode([(new SculptVariantKey(3, false, true, 4), Sculpt(4))]);
        var mesh = MeshGeometryGroupCodec.Encode([(1, Mesh(1, "high-only.llmesh"))]);
        var random = new Random(404);
        foreach (var (good, decode) in new (byte[], Action<byte[]>)[] { (sculpt, b => SculptGeometryGroupCodec.Decode(b)), (mesh, b => MeshGeometryGroupCodec.Decode(b)) })
            for (int round = 0; round < 1500; ++round) {
                var bytes = (byte[])good.Clone();
                for (int edits = random.Next(1, 4); edits > 0; --edits) bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
                try { decode(bytes); } catch (InvalidDataException) { }
            }
    }

    // ---- Stored groups are no looser than the live path (review 05c F5) --------------------------------------------------------------------

    private static GeometryMesh Map(GeometryMesh mesh, Func<MeshVertex, MeshVertex> change) =>
        new(System.Collections.Immutable.ImmutableArray.CreateRange(mesh.Vertices.Select(change)), mesh.Triangles);

    private static byte[] FrameSculpt(SculptVariantKey key, byte[] payload) {
        var bytes = new byte[13 + payload.Length];
        "AXSG"u8.CopyTo(bytes); bytes[4] = 1; bytes[5] = 1; bytes[6] = key.Type; bytes[7] = key.Flags; bytes[8] = (byte)key.Sides;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(9), (uint)payload.Length); payload.CopyTo(bytes.AsSpan(13)); return bytes;
    }

    private static byte[] FrameMesh(int detail, byte[] payload) {
        var bytes = new byte[11 + payload.Length];
        "AXMG"u8.CopyTo(bytes); bytes[4] = 1; bytes[5] = 1; bytes[6] = (byte)detail;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(7), (uint)payload.Length); payload.CopyTo(bytes.AsSpan(11)); return bytes;
    }

    [Test]
    public void EveryLiveProducedSculptAndMeshStillRoundTripsThroughTheStricterGroups() {
        int sculpts = 0, meshes = 0;
        var decoded = new Dictionary<string, DecodedTexture>();
        foreach (string name in new[] { "plane", "sphere", "cylinder", "torus" }) foreach (int size in new[] { 16, 32 })
            decoded[$"{name}-{size}"] = BoundedTextureDecoder.Decode(TextureDecodeTests.Asset($"sculpts/{name}-{size}.jp2"));
        foreach (string extra in new[] { "plane-rgb-16.jp2", "plane-lossy-16.jp2", "plane-alpha-zero-16.jp2" }) decoded[extra] = BoundedTextureDecoder.Decode(TextureDecodeTests.Asset("sculpts/" + extra));
        foreach (var (name, map) in decoded)
            for (byte type = 1; type <= 4; ++type) foreach (int flags in new[] { 0, 1, 2, 3 }) foreach (int sides in SculptMesher.DetailSides) {
                var key = new SculptVariantKey(type, (flags & 1) != 0, (flags & 2) != 0, sides);
                var mesh = SculptMesher.Build(new SculptReference(Guid.NewGuid(), type, key.Mirror, key.Invert), map, sides, CancellationToken.None);
                if (mesh == null) continue;
                var back = SculptGeometryGroupCodec.Decode(SculptGeometryGroupCodec.Encode([(key, mesh)]));
                AssertSame(mesh, back[0].Mesh); ++sculpts;
            }
        Assert.That(sculpts, Is.GreaterThan(150));
        var assets = new List<byte[]> { MeshTestAssets.FixtureBytes("high-only.llmesh"), MeshTestAssets.FixtureBytes("high-ring-low-solid.llmesh"),
            MeshTestAssets.Asset([MeshTestAssets.Quad()]), MeshTestAssets.Asset([MeshTestAssets.Quad(withUv: false)]), MeshTestAssets.Asset([MeshTestAssets.Grid(40)]), CurvedGridAsset(20),
            MeshTestAssets.Asset([MeshTestAssets.Face(new (int, int, int)[] { (0, 0, 0), (65535, 0, 0), (65535, 65535, 0), (0, 65535, 0) }, [0, 1, 2, 0, 2, 3], [-.5, -.5, 0], [.5, .5, 0],
                new (int, int)[] { (0, 0), (65535, 0), (65535, 65535), (0, 65535) }, [-4096, -4096], [4096, 4096],
                Enumerable.Repeat((32768, 32768, 65535), 4).ToList())]) };
        foreach (var asset in assets) {
            var parsed = MeshAssetParser.Parse(asset, MeshLimits.Default, CancellationToken.None);
            Assert.That(parsed.Ok, Is.True, parsed.Detail);
            for (int detail = 0; detail < 4; ++detail) {
                var mesh = MeshGeometryBuilder.Build(MeshSimplifier.Simplify(parsed.Mesh, detail, MeshLimits.Default, CancellationToken.None, out _));
                AssertSame(mesh, MeshGeometryGroupCodec.Decode(MeshGeometryGroupCodec.Encode([(detail, mesh)]))[0].Mesh); ++meshes;
            }
        }
        Assert.That(meshes, Is.EqualTo(assets.Count * 4));
    }

    [Test]
    public void ASculptVariantOutsideTheLiveMesherRangesOrItsKeyIsRejectedByDecodeAndEncode() {
        var key = new SculptVariantKey(3, false, true, 8); var live = Sculpt(8);
        Assert.That(live.Vertices.Length, Is.EqualTo(81), "16x16 map: a 9 x 9 grid (64 cells = 8^2)");
        void Forged(GeometryMesh mesh, SculptVariantKey with, string rule) {
            var payload = GeometryCodec.Encode(mesh);
            AssertForgedSculpt(FrameSculpt(with, payload), rule + " (decode)");
            Assert.Throws<ArgumentException>(() => SculptGeometryGroupCodec.Encode([(with, mesh)]), rule + " (encode)");
        }
        Assert.DoesNotThrow(() => SculptGeometryGroupCodec.Decode(FrameSculpt(key, GeometryCodec.Encode(live))), "the live mesh with its own key is accepted");
        Forged(Map(live, v => v with { Position = v.Position * 1.4f }), key, "positions beyond +-.5 (live byte/255 - .5)");
        Forged(Map(live, v => v with { UV = new LibreMetaverse.Vector2(v.UV.X + 1.5f, v.UV.Y) }), key, "U beyond [0,1]");
        Forged(Map(live, v => v with { UV = new LibreMetaverse.Vector2(v.UV.X, v.UV.Y - 1.5f) }), key, "V beyond [0,1]");
        Forged(Map(live, v => v with { Normal = v.Normal * .5f }), key, "normal not unit length");
        Forged(Map(live, v => v with { Normal = LibreMetaverse.Vector3.Zero }), key, "zero normal (the live sculpt falls back to +Z, never zero)");
        Forged(live, new SculptVariantKey(3, false, true, 4), "an 81-vertex grid keyed for 4 sides (at most 16 cells)");
        var tooManyTriangles = new GeometryMesh(live.Vertices, System.Collections.Immutable.ImmutableArray.CreateRange(live.Triangles.Concat(live.Triangles.Take(2).Concat(live.Triangles))));
        Forged(tooManyTriangles, key, "more than two triangles per grid cell");
        var notAGrid = new GeometryMesh(System.Collections.Immutable.ImmutableArray.CreateRange(live.Vertices.Take(79)), System.Collections.Immutable.ImmutableArray.CreateRange(live.Triangles.Where(t => t.A < 79 && t.B < 79 && t.C < 79)));
        Forged(notAGrid, key, "79 vertices (prime) cannot be a grid of at least 5 x 5");
        var secondFace = new GeometryMesh(live.Vertices, System.Collections.Immutable.ImmutableArray.CreateRange(live.Triangles.Select((t, i) => i == 0 ? t with { Face = 1 } : t)));
        AssertForgedSculpt(FrameSculpt(key, GeometryCodec.Encode(secondFace)), "a sculpt has one face ordinal (decode)");
        Assert.Throws<ArgumentException>(() => SculptGeometryGroupCodec.Encode([(key, secondFace)]), "face ordinal (encode)");
    }

    [Test]
    public void AMeshVariantOutsideTheLiveMeshRangesIsRejectedByDecodeAndEncode() {
        var live = Mesh(3, "high-only.llmesh");
        Assert.DoesNotThrow(() => MeshGeometryGroupCodec.Decode(FrameMesh(3, MeshGeometryPayload.Encode(live))));
        void Forged(GeometryMesh mesh, string rule) {
            var payload = GeometryCodec.Encode(mesh);
            AssertForgedMesh(FrameMesh(3, payload), rule + " (decode)");
            Assert.Throws<ArgumentException>(() => MeshGeometryGroupCodec.Encode([(3, mesh)]), rule + " (encode)");
        }
        Forged(Map(live, v => v with { UV = new LibreMetaverse.Vector2(5000f, v.UV.Y) }), "U beyond the 4096 domain bound");
        Forged(Map(live, v => v with { UV = new LibreMetaverse.Vector2(v.UV.X, -5000f) }), "V below 1 - 4096");
        Forged(Map(live, v => v with { UV = new LibreMetaverse.Vector2(v.UV.X, 5000f) }), "V above 1 + 4096");
        Forged(Map(live, v => v with { Normal = LibreMetaverse.Vector3.UnitX * .5f }), "normal of squared length .25 (neither zero nor unit)");
        Forged(Map(live, v => v with { Position = v.Position * 3f }), "positions beyond the exporter box");
        var face8 = new GeometryMesh(live.Vertices, System.Collections.Immutable.ImmutableArray.CreateRange(live.Triangles.Select((t, i) => i == 0 ? t with { Face = 8 } : t)));
        AssertForgedMesh(FrameMesh(3, GeometryCodec.Encode(face8)), "face ordinal 8 (decode)");
        Assert.Throws<ArgumentException>(() => MeshGeometryGroupCodec.Encode([(3, face8)]), "face ordinal 8 (encode)");
        // Zero normals and absent UVs (0,1) are live values and stay valid.
        Assert.DoesNotThrow(() => MeshGeometryGroupCodec.Encode([(0, Map(live, v => v with { Normal = LibreMetaverse.Vector3.Zero, UV = new LibreMetaverse.Vector2(0f, 1f) }))]));
    }
}
