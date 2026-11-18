using System;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Anaximander.Geometry;
using LibreMetaverse;
using NUnit.Framework;

namespace UnitTests.Geometry;

[TestFixture]
public class GeometryCodecTests {
    private const int Header = 16, VertexBytes = 32, TriangleBytes = 13;

    private static GeometryMesh Sample() => new(
        ImmutableArray.Create(
            new MeshVertex(new Vector3(-.5f, -.25f, 0), new Vector3(0, 0, 1), new Vector2(0, 1)),
            new MeshVertex(new Vector3(.5f, -.25f, .125f), new Vector3(0, 0, 1), new Vector2(1, 1)),
            new MeshVertex(new Vector3(0, .5f, .25f), new Vector3(0, 0, 1), new Vector2(.5f, 0)),
            new MeshVertex(new Vector3(.25f, .25f, -.5f), new Vector3(0, 1, 0), new Vector2(-1.5f, 2.25f))),
        ImmutableArray.Create(new MeshTriangle(0, 1, 2, 0), new MeshTriangle(2, 1, 3, 31), new MeshTriangle(3, 0, 1, 63)));

    private static byte[] Valid() => GeometryCodec.Encode(Sample());

    private static int VertexOffset(int index) => Header + index * VertexBytes;
    private static int TriangleOffset(int vertices, int index) => Header + vertices * VertexBytes + index * TriangleBytes;

    private static void AssertRejected(byte[] bytes, GeometryLimits? limits = null) {
        Assert.Throws<InvalidDataException>(() => GeometryCodec.Decode(bytes, limits));
        Assert.That(GeometryCodec.TryDecode(bytes, out var mesh, limits), Is.False);
        Assert.That(mesh, Is.Null);
    }

    [Test]
    public void RoundTripIsExactAndDeterministicForHandBuiltParametricAndSculptMeshes() {
        var sample = Sample();
        var bytes = GeometryCodec.Encode(sample);
        Assert.That(bytes.Length, Is.EqualTo(Header + 4 * VertexBytes + 3 * TriangleBytes));
        Assert.That(bytes, Is.EqualTo(GeometryCodec.Encode(sample)));
        Assert.That(bytes.AsSpan(0, 4).ToArray(), Is.EqualTo("AXGM"u8.ToArray()));
        Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(4)), Is.EqualTo(GeometryCodec.Version));
        var decoded = GeometryCodec.Decode(bytes);
        Assert.That(decoded.Vertices, Is.EqualTo(sample.Vertices));
        Assert.That(decoded.Triangles, Is.EqualTo(sample.Triangles));

        foreach (var shape in new[] { ShapeMeshTests.Cylinder, ShapeMeshTests.Torus, ShapeMeshTests.CutSphere }) {
            var mesh = new ParametricMesher().GetMesh(shape, default);
            var again = GeometryCodec.Decode(GeometryCodec.Encode(mesh));
            Assert.That(again.Vertices, Is.EqualTo(mesh.Vertices));
            Assert.That(again.Triangles, Is.EqualTo(mesh.Triangles));
        }
        var sculpt = SculptMesher.Build(1, true, false, 16, 16, SculptMeshTests.PlaneRgba());
        var sculptAgain = GeometryCodec.Decode(GeometryCodec.Encode(sculpt));
        Assert.That(sculptAgain.Vertices, Is.EqualTo(sculpt.Vertices));
        Assert.That(sculptAgain.Triangles, Is.EqualTo(sculpt.Triangles));
    }

    [Test]
    public void LayoutIsLittleEndianAtDocumentedOffsets() {
        var bytes = Valid();
        Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8)), Is.EqualTo(4u));
        Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12)), Is.EqualTo(3u));
        Assert.That(BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(VertexOffset(0))), Is.EqualTo(-.5f));
        Assert.That(BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(VertexOffset(3) + 28)), Is.EqualTo(2.25f));
        Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(TriangleOffset(4, 1) + 8)), Is.EqualTo(3u));
        Assert.That(bytes[TriangleOffset(4, 2) + 12], Is.EqualTo(63));
    }

    [Test]
    public void HeaderMagicVersionAndReservedFieldAreValidated() {
        foreach (int index in new[] { 0, 1, 2, 3 }) { var bytes = Valid(); bytes[index] ^= 0x20; AssertRejected(bytes); }
        var version = Valid(); BinaryPrimitives.WriteUInt16LittleEndian(version.AsSpan(4), 2); AssertRejected(version);
        var zero = Valid(); BinaryPrimitives.WriteUInt16LittleEndian(zero.AsSpan(4), 0); AssertRejected(zero);
        var reserved = Valid(); reserved[6] = 1; AssertRejected(reserved);
        AssertRejected(Array.Empty<byte>());
        AssertRejected(Valid().AsSpan(0, Header - 1).ToArray());
    }

    [Test]
    public void ForgedCountsAreRejectedBeforeAnyAllocationOrRead() {
        foreach (uint vertices in new[] { 0u, 1u, 2u, (uint)ParametricMesher.MaximumVertices + 1, 0x7fffffffu, 0xffffffffu }) {
            var bytes = Valid(); BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), vertices); AssertRejected(bytes);
        }
        foreach (uint triangles in new[] { 0u, (uint)ParametricMesher.MaximumTriangles + 1, 0x40000000u, 0xffffffffu }) {
            var bytes = Valid(); BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12), triangles); AssertRejected(bytes);
        }
        // Counts within the limits that claim more bytes than exist are truncation, not allocation.
        var claimsMore = Valid(); BinaryPrimitives.WriteUInt32LittleEndian(claimsMore.AsSpan(8), (uint)ParametricMesher.MaximumVertices); AssertRejected(claimsMore);
        // Counts that disagree with the byte length in the other direction leave trailing bytes.
        var claimsFewer = Valid(); BinaryPrimitives.WriteUInt32LittleEndian(claimsFewer.AsSpan(12), 2); AssertRejected(claimsFewer);
        // Caller limits are authoritative, including for an otherwise valid mesh.
        AssertRejected(Valid(), new GeometryLimits(3, 10, 63, 4f));
        AssertRejected(Valid(), new GeometryLimits(10, 2, 63, 4f));
        AssertRejected(Valid(), new GeometryLimits(10, 10, 30, 4f));
    }

    [Test]
    public void ForgedIndicesAndFacesAreRejected() {
        foreach (var (triangle, field, value) in new[] { (0, 0, 4u), (1, 4, 4u), (2, 8, 0xffffffffu), (0, 0, 0x80000000u) }) {
            var bytes = Valid();
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(TriangleOffset(4, triangle) + field), value);
            AssertRejected(bytes);
        }
        var face = Valid(); face[TriangleOffset(4, 0) + 12] = 64; AssertRejected(face);
        var high = Valid(); high[TriangleOffset(4, 2) + 12] = 255; AssertRejected(high);
    }

    [Test]
    public void NonFiniteAndOutOfRangeValuesAreRejectedInEveryComponent() {
        for (int component = 0; component < 8; ++component)
            foreach (float bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity }) {
                var bytes = Valid();
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(VertexOffset(2) + component * 4), bad);
                AssertRejected(bytes);
            }
        var far = Valid(); BinaryPrimitives.WriteSingleLittleEndian(far.AsSpan(VertexOffset(1)), 4.5f); AssertRejected(far);
        var normal = Valid(); BinaryPrimitives.WriteSingleLittleEndian(normal.AsSpan(VertexOffset(1) + 12), 2f); AssertRejected(normal);
    }

    [Test]
    public void TruncationAndTrailingBytesAreRejectedAtEveryLength() {
        var bytes = Valid();
        for (int length = 0; length < bytes.Length; ++length) AssertRejected(bytes.AsSpan(0, length).ToArray());
        foreach (int extra in new[] { 1, 4, 13, 32 }) AssertRejected(bytes.Concat(new byte[extra]).ToArray());
        Assert.That(GeometryCodec.TryDecode(bytes, out var mesh), Is.True);
        Assert.That(mesh.Triangles.Length, Is.EqualTo(3));
    }

    [Test]
    public void EncodeRefusesInvalidMeshesAndEmptyGeometry() {
        var sample = Sample();
        Assert.Throws<ArgumentNullException>(() => GeometryCodec.Encode(null));
        Assert.Throws<ArgumentException>(() => GeometryCodec.Encode(new GeometryMesh(default, default)));
        Assert.Throws<ArgumentException>(() => GeometryCodec.Encode(sample with { Triangles = ImmutableArray<MeshTriangle>.Empty }));
        Assert.Throws<ArgumentException>(() => GeometryCodec.Encode(sample with { Triangles = ImmutableArray.Create(new MeshTriangle(0, 1, 4, 0)) }));
        Assert.Throws<ArgumentException>(() => GeometryCodec.Encode(sample with { Triangles = ImmutableArray.Create(new MeshTriangle(0, -1, 2, 0)) }));
        Assert.Throws<ArgumentException>(() => GeometryCodec.Encode(sample with { Triangles = ImmutableArray.Create(new MeshTriangle(0, 1, 2, 64)) }));
        Assert.Throws<ArgumentException>(() => GeometryCodec.Encode(sample with { Triangles = ImmutableArray.Create(new MeshTriangle(0, 1, 2, -1)) }));
        var nan = sample with { Vertices = sample.Vertices.SetItem(0, sample.Vertices[0] with { UV = new Vector2(float.NaN, 0) }) };
        Assert.Throws<ArgumentException>(() => GeometryCodec.Encode(nan));
        Assert.Throws<ArgumentException>(() => GeometryCodec.Encode(sample, new GeometryLimits(3, 10, 63, 4f)));
        Assert.Throws<ArgumentOutOfRangeException>(() => GeometryCodec.Encode(sample, new GeometryLimits(0, 10, 63, 4f)));
        Assert.Throws<ArgumentOutOfRangeException>(() => GeometryCodec.Decode(Valid(), new GeometryLimits(10, 10, 300, 4f)));
        Assert.Throws<ArgumentOutOfRangeException>(() => GeometryCodec.Decode(Valid(), new GeometryLimits(10, 10, 63, float.NaN)));
    }

    [Test]
    public void LargestAllowedMeshRoundTripsWithoutLossOrExtraBytes() {
        int vertices = ParametricMesher.MaximumVertices, triangles = ParametricMesher.MaximumTriangles;
        var builder = ImmutableArray.CreateBuilder<MeshVertex>(vertices);
        for (int i = 0; i < vertices; ++i)
            builder.Add(new MeshVertex(new Vector3(i % 7 / 7f - .5f, i % 11 / 11f - .5f, i % 13 / 13f - .5f), Vector3.UnitZ, new Vector2(i % 5, i % 3)));
        var triangleBuilder = ImmutableArray.CreateBuilder<MeshTriangle>(triangles);
        for (int i = 0; i < triangles; ++i) triangleBuilder.Add(new MeshTriangle(i * 3, i * 3 + 1, i * 3 + 2, i % 32));
        var mesh = new GeometryMesh(builder.MoveToImmutable(), triangleBuilder.MoveToImmutable());
        var bytes = GeometryCodec.Encode(mesh);
        Assert.That(bytes.Length, Is.EqualTo(Header + vertices * VertexBytes + triangles * TriangleBytes));
        var decoded = GeometryCodec.Decode(bytes);
        Assert.That(decoded.Vertices, Is.EqualTo(mesh.Vertices));
        Assert.That(decoded.Triangles, Is.EqualTo(mesh.Triangles));
    }
}
