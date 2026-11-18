using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Anaximander.Geometry;
using LibreMetaverse;
using NUnit.Framework;

namespace UnitTests.Geometry;

/// <summary>
/// Mesh geometry adapter oracles: the native-to-image-row UV conversion, domain/normal decoding, face ordinals and the
/// viewer's mirror/invert behavior (llvolume.cpp 2622-2675), each stated independently of the production builder.
/// </summary>
[TestFixture]
public class MeshGeometryTests {
    private static GeometryMesh Pipeline(byte[] asset, int detail = 3) {
        var parsed = MeshAssetParser.Parse(asset, MeshLimits.Default, CancellationToken.None);
        Assert.That(parsed.Ok, Is.True, parsed.Detail);
        var simplified = MeshSimplifier.Simplify(parsed.Mesh, detail, MeshLimits.Default, CancellationToken.None, out var status);
        Assert.That(status, Is.EqualTo(MeshStatus.Ok));
        return MeshGeometryBuilder.Build(simplified);
    }

    private static MeshVertex Find(GeometryMesh mesh, int face, Func<MeshVertex, bool> predicate) {
        var used = mesh.Triangles.Where(t => t.Face == face).SelectMany(t => new[] { t.A, t.B, t.C }).Distinct().Select(i => mesh.Vertices[i]);
        return used.Single(predicate);
    }

    [Test]
    public void NativeBottomOriginUvIsConvertedToImageRowVExactlyOnceWithTheFixtureDomains() {
        // Fixture ring: UV domains U[0,2], V[-1,1]; encoded UV samples equal the position samples (see generate.py).
        var mesh = Pipeline(MeshTestAssets.FixtureBytes("high-only.llmesh"));
        foreach (var (sx, sy) in MeshTestAssets.RingPoints) {
            double x = -0.5 + sx / 65535d, y = -0.5 + sy / 65535d;
            var vertex = Find(mesh, 1, v => Math.Abs(v.Position.X - x) < 1e-6 && Math.Abs(v.Position.Y - y) < 1e-6);
            double nativeU = 0 + sx / 65535d * 2, nativeV = -1 + sy / 65535d * 2;
            Assert.That(vertex.UV.X, Is.EqualTo(nativeU).Within(1e-6), $"U of ({sx},{sy}) is unchanged");
            Assert.That(vertex.UV.Y, Is.EqualTo(1 - nativeV).Within(1e-6), $"V of ({sx},{sy}) is 1 - native V");
        }
        // Spot values: sample (0,0) is native (0,-1) -> image row (0,2); (39321,65535) is native (1.2,1) -> (1.2,0).
        Assert.That(Find(mesh, 1, v => Math.Abs(v.Position.X + 0.5) < 1e-6 && Math.Abs(v.Position.Y + 0.5) < 1e-6).UV, Is.EqualTo(new Vector2(0, 2)));
        var corner = Find(mesh, 1, v => Math.Abs(v.Position.X - 0.1) < 1e-4 && Math.Abs(v.Position.Y - 0.5) < 1e-6);
        Assert.That(corner.UV.X, Is.EqualTo(1.2f).Within(1e-5)); Assert.That(corner.UV.Y, Is.EqualTo(0f).Within(1e-6));
    }

    [Test]
    public void PositionsDecodeAsMinPlusSampleOver65535TimesRangeAndFlatAxesUseTheirDomainValue() {
        var mesh = Pipeline(MeshTestAssets.FixtureBytes("high-only.llmesh"));
        Assert.That(mesh.Triangles.Where(t => t.Face == 1).SelectMany(t => new[] { t.A, t.B, t.C }).Select(i => mesh.Vertices[i].Position.Z), Is.All.EqualTo(0.125f));
        Assert.That(mesh.Triangles.Where(t => t.Face == 2).SelectMany(t => new[] { t.A, t.B, t.C }).Select(i => mesh.Vertices[i].Position.Z), Is.All.EqualTo(0.25f));
        var triangle = Find(mesh, 2, v => Math.Abs(v.Position.X - (-0.5 + 45875 / 65535d)) < 1e-6 && Math.Abs(v.Position.Y - (-0.5 + 19661 / 65535d)) < 1e-6);
        Assert.That(triangle.Position.X, Is.EqualTo((float)(-0.5 + 45875 / 65535d)));
    }

    [Test]
    public void FaceOrdinalsComeFromTheArrayOrderWithTheEmptySlotKept() {
        var mesh = Pipeline(MeshTestAssets.FixtureBytes("high-only.llmesh"));
        Assert.That(mesh.Triangles.Count(t => t.Face == 0), Is.Zero);
        Assert.That(mesh.Triangles.Count(t => t.Face == 1), Is.EqualTo(8));
        Assert.That(mesh.Triangles.Count(t => t.Face == 2), Is.EqualTo(1));
        Assert.That(mesh.Triangles.Select(t => t.Face).Distinct().OrderBy(f => f), Is.EqualTo(new[] { 1, 2 }));
        // Every triangle references vertices of its own face only: faces never share vertices.
        var byFace = mesh.Triangles.GroupBy(t => t.Face).ToDictionary(g => g.Key, g => g.SelectMany(t => new[] { t.A, t.B, t.C }).ToHashSet());
        Assert.That(byFace[1].Overlaps(byFace[2]), Is.False);
        // Ordinals are never compressed: slots [empty, quad, empty, quad] -> faces 1 and 3.
        var quad = MeshTestAssets.Quad();
        var sparse = Pipeline(MeshTestAssets.Asset([new LlsdMap().With("NoGeometry", true), quad, new LlsdMap().With("NoGeometry", true), MeshTestAssets.Quad()]));
        Assert.That(sparse.Triangles.Select(t => t.Face).Distinct().OrderBy(f => f), Is.EqualTo(new[] { 1, 3 }));
    }

    [Test]
    public void MissingOptionalUvsAreNativeZeroAndMissingNormalsAreMarkedAbsent() {
        var mesh = Pipeline(MeshTestAssets.Asset([MeshTestAssets.Quad(withUv: false)]));
        Assert.That(mesh.Vertices.Select(v => v.UV), Is.All.EqualTo(new Vector2(0, 1)), "native (0,0) converted once: image-row (0,1); no box projection is invented");
        Assert.That(mesh.Vertices.Select(v => v.Normal), Is.All.EqualTo(Vector3.Zero), "a zero normal means no reliable source normal");
    }

    [Test]
    public void NormalsDecodeUnsignedOver65535TimesTwoMinusOneAndNonUnitNormalsAreMarkedAbsent() {
        var points = new (int, int, int)[] { (0, 0, 0), (65535, 0, 0), (0, 65535, 0) };
        LlsdMap Face(params (int, int, int)[] normals) => MeshTestAssets.Face(points, [0, 1, 2], [-0.5, -0.5, 0], [0.5, 0.5, 0], null, null, null, normals);
        var unit = Pipeline(MeshTestAssets.Asset([Face((65535, 32768, 32768), (32768, 65535, 32768), (32768, 32768, 0))]));
        var expected = new[] { new Vector3(1f, 32768 / 65535f * 2 - 1, 32768 / 65535f * 2 - 1), new Vector3(32768 / 65535f * 2 - 1, 1f, 32768 / 65535f * 2 - 1), new Vector3(32768 / 65535f * 2 - 1, 32768 / 65535f * 2 - 1, -1f) };
        for (int i = 0; i < 3; ++i) {
            var vertex = unit.Vertices[i];
            Assert.That(vertex.Normal.X, Is.EqualTo(expected[i].X).Within(1e-6)); Assert.That(vertex.Normal.Y, Is.EqualTo(expected[i].Y).Within(1e-6)); Assert.That(vertex.Normal.Z, Is.EqualTo(expected[i].Z).Within(1e-6));
        }
        var skewed = Pipeline(MeshTestAssets.Asset([Face((65535, 65535, 65535), (65535, 65535, 65535), (65535, 65535, 65535))]));
        Assert.That(skewed.Vertices.Select(v => v.Normal), Is.All.EqualTo(Vector3.Zero), "length^2 = 3 is not a normal");
        var mixed = Pipeline(MeshTestAssets.Asset([Face((65535, 32768, 32768), (65535, 32768, 32768), (65535, 65535, 65535))]));
        Assert.That(mixed.Vertices.Select(v => v.Normal), Is.All.EqualTo(Vector3.Zero), "one unusable normal marks the whole face");
    }

    // ---- Mirror / invert ----------------------------------------------------------------------------------------

    private static GeometryMesh AsymmetricTriangle() {
        // Position (+x,+y,+z) with distinct components, normals pointing +z, UVs distinct, face 2.
        var points = new (int, int, int)[] { (65535, 32768, 49152), (49152, 65535, 49152), (32768, 49152, 65535) };
        var uv = new (int, int)[] { (1000, 2000), (30000, 40000), (50000, 60000) };
        var normals = new (int, int, int)[] { (32768, 32768, 65535), (32768, 32768, 65535), (32768, 32768, 65535) };
        var face = MeshTestAssets.Face(points, [0, 1, 2], [-0.5, -0.5, -0.5], [0.5, 0.5, 0.5], uv, [0.0, 0.0], [1.0, 1.0], normals);
        return Pipeline(MeshTestAssets.Asset([new LlsdMap().With("NoGeometry", true), new LlsdMap().With("NoGeometry", true), face]));
    }

    [Test]
    public void MirrorIsAPointReflectionOfEveryPositionAndNormalComponentNotJustX() {
        var baseMesh = AsymmetricTriangle();
        var mirrored = MeshGeometryBuilder.ApplyModifiers(baseMesh, mirror: true, invert: false);
        for (int i = 0; i < 3; ++i) {
            var b = baseMesh.Vertices[i]; var m = mirrored.Vertices[i];
            Assert.That(m.Position, Is.EqualTo(new Vector3(-b.Position.X, -b.Position.Y, -b.Position.Z)), "X, Y and Z are negated (llvolume.cpp 2655-2662)");
            Assert.That(m.Normal, Is.EqualTo(new Vector3(-b.Normal.X, -b.Normal.Y, -b.Normal.Z)));
            Assert.That(m.UV, Is.EqualTo(b.UV), "UVs are unchanged");
        }
        Assert.That(baseMesh.Vertices[0].Position.Z, Is.GreaterThan(0), "the asymmetric fixture has positive Z, so an X-only reflection would differ");
        Assert.That(mirrored.Vertices[0].Position.Z, Is.LessThan(0));
        var (a, b2, c, face) = mirrored.Triangles[0];
        Assert.That((a, b2, c, face), Is.EqualTo((baseMesh.Triangles[0].A, baseMesh.Triangles[0].C, baseMesh.Triangles[0].B, 2)), "mirror alone swaps the 2nd and 3rd index");
    }

    [Test]
    public void InvertNegatesNormalsAndSwapsWindingAndMirrorTogetherWithInvertKeepsWindingAndNormals() {
        var baseMesh = AsymmetricTriangle();
        var inverted = MeshGeometryBuilder.ApplyModifiers(baseMesh, mirror: false, invert: true);
        for (int i = 0; i < 3; ++i) {
            Assert.That(inverted.Vertices[i].Position, Is.EqualTo(baseMesh.Vertices[i].Position));
            var n = baseMesh.Vertices[i].Normal;
            Assert.That(inverted.Vertices[i].Normal, Is.EqualTo(new Vector3(-n.X, -n.Y, -n.Z)));
        }
        var t = baseMesh.Triangles[0];
        Assert.That(inverted.Triangles[0], Is.EqualTo(new MeshTriangle(t.A, t.C, t.B, 2)));
        var both = MeshGeometryBuilder.ApplyModifiers(baseMesh, mirror: true, invert: true);
        for (int i = 0; i < 3; ++i) {
            var p = baseMesh.Vertices[i].Position;
            Assert.That(both.Vertices[i].Position, Is.EqualTo(new Vector3(-p.X, -p.Y, -p.Z)));
            Assert.That(both.Vertices[i].Normal, Is.EqualTo(baseMesh.Vertices[i].Normal), "mirror and invert each negate the normal");
        }
        Assert.That(both.Triangles[0], Is.EqualTo(t), "mirror XOR invert is false: winding unchanged");
    }

    [Test]
    public void ModifiersNeverMutateTheCachedBaseMeshAndNoFlagsReturnsTheSameInstance() {
        var baseMesh = AsymmetricTriangle();
        var vertices = baseMesh.Vertices; var triangles = baseMesh.Triangles;
        var snapshot = (vertices.ToArray(), triangles.ToArray());
        Assert.That(MeshGeometryBuilder.ApplyModifiers(baseMesh, false, false), Is.SameAs(baseMesh));
        foreach (var (mirror, invert) in new[] { (true, false), (false, true), (true, true) }) {
            var result = MeshGeometryBuilder.ApplyModifiers(baseMesh, mirror, invert);
            Assert.That(result, Is.Not.SameAs(baseMesh));
        }
        Assert.That(baseMesh.Vertices.SequenceEqual(snapshot.Item1), Is.True);
        Assert.That(baseMesh.Triangles.SequenceEqual(snapshot.Item2), Is.True);
        Assert.That(baseMesh.Vertices, Is.EqualTo(vertices));
    }

    // ---- Durable payload ------------------------------------------------------------------------------------------

    [Test]
    public void PayloadRoundTripsValidatesAndRejectsCorruptionOrOutOfBoundsGeometry() {
        var mesh = Pipeline(MeshTestAssets.FixtureBytes("high-ring-low-solid.llmesh"));
        var bytes = MeshGeometryPayload.Encode(mesh);
        Assert.That(MeshGeometryPayload.TryDecode(bytes, out var decoded), Is.True);
        Assert.That(decoded.Vertices, Is.EqualTo(mesh.Vertices)); Assert.That(decoded.Triangles, Is.EqualTo(mesh.Triangles));
        // The payload is the existing AXGM v1 format.
        Assert.That(bytes.AsSpan(0, 4).ToArray(), Is.EqualTo("AXGM"u8.ToArray()));
        for (int cut = 0; cut < bytes.Length; cut += 7) Assert.That(MeshGeometryPayload.TryDecode(bytes.AsSpan(0, cut), out _), Is.False, $"truncated to {cut}");
        Assert.That(MeshGeometryPayload.TryDecode([.. bytes, 0], out _), Is.False, "trailing byte");
        var corrupt = (byte[])bytes.Clone(); corrupt[4] = 9;
        Assert.That(MeshGeometryPayload.TryDecode(corrupt, out _), Is.False, "unsupported version");
        // A mesh outside the unit-box bound is not a valid mesh payload even though the generic codec would carry it.
        var outside = new GeometryMesh([new MeshVertex(new Vector3(0.9f, 0, 0), Vector3.Zero, Vector2.Zero), new MeshVertex(Vector3.Zero, Vector3.Zero, Vector2.Zero), new MeshVertex(new Vector3(0, .1f, 0), Vector3.Zero, Vector2.Zero)],
            [new MeshTriangle(0, 1, 2, 0)]);
        Assert.Throws<ArgumentException>(() => MeshGeometryPayload.Encode(outside));
        // Limits: a mesh above the (injectable) mesh limits is rejected by the shared codec.
        var tight = MeshLimits.Default with { MaxOutputTriangles = 5 };
        Assert.Throws<ArgumentException>(() => MeshGeometryPayload.Encode(mesh, tight));
        Assert.That(MeshGeometryPayload.TryDecode(bytes, out _, tight), Is.False);
    }

    [Test]
    public void BuilderOutputIsImmutableAndWithinTheCodecLimits() {
        var mesh = Pipeline(MeshTestAssets.Asset([MeshTestAssets.Grid(40)]));
        Assert.That(mesh.Vertices.IsDefault, Is.False);
        Assert.That(mesh.Vertices.Length, Is.LessThanOrEqualTo(MeshLimits.Default.MaxOutputVertices));
        Assert.That(mesh.Triangles.Length, Is.LessThanOrEqualTo(MeshLimits.Default.MaxOutputTriangles));
        Assert.That(() => GeometryCodec.Encode(mesh, MeshLimits.Default.GeometryLimits), Throws.Nothing);
        Assert.That(mesh.Triangles.All(t => t.A < mesh.Vertices.Length && t.B < mesh.Vertices.Length && t.C < mesh.Vertices.Length), Is.True);
    }
}
