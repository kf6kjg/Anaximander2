using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Anaximander;
using Anaximander.Geometry;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Rendering;

namespace UnitTests.Geometry;

/// <summary>
/// Oracles in this file are independent of SculptMesher: closed-form coordinate maps copied from the
/// fixture generator formulas, an integer re-statement of the pinned Firestorm llvolume.cpp sampling
/// rules (valid for the 16x16 maps, whose grid is 8 sides), explicit hand-computed constants, and PNG
/// companions decoded by Skia rather than the native JPEG 2000 codec.
///
/// Orientation, verified in the pinned viewer: raw decoded sculpt rows are stored bottom row first
/// (llimagej2coj.cpp 281-296, llimagej2ckdu.cpp 449), so grid row 0 samples the BOTTOM image row.
/// Quads are (c,r),(c+1,r+1),(c,r+1) and (c,r),(c+1,r),(c+1,r+1) in viewer (column,row) order.
///
/// Facing of the synthetic fixtures under those rules (the renderer keeps only faces looking up):
/// the sphere (+Z pole at the top image row, X increasing counterclockwise to the right) faces outward;
/// the plane (G increasing down the image, so grid rows run toward -Y) faces DOWN and is culled from above
/// unless inverted or turned over; the cylinder (radius and Z grow with the image row) and torus
/// (tube angle grows down the image) are inside-out. Mirror keeps the parity, invert flips it.
/// </summary>
[TestFixture]
public class SculptMeshTests {
    internal static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "geometry-fixtures", name);

    /// <summary>Straight RGBA rows (top first) decoded from the PNG companion, independent of the JP2 codec.</summary>
    internal static (int Width, int Height, byte[] Rgba) Png(string name) {
        using var codec = SKCodec.Create(Fixture(name));
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bitmap = SKBitmap.Decode(codec, info);
        return (info.Width, info.Height, bitmap.GetPixelSpan().ToArray());
    }

    /// <summary>The asymmetric 16x16 plane of the fixture generator: R=17x, G=17y, B=32+3x+5y.</summary>
    internal static byte[] PlaneRgba(byte alpha = 255) {
        var rgba = new byte[16 * 16 * 4];
        for (int y = 0; y < 16; ++y)
            for (int x = 0; x < 16; ++x) {
                int o = (y * 16 + x) * 4;
                rgba[o] = (byte)(x * 17); rgba[o + 1] = (byte)(y * 17); rgba[o + 2] = (byte)(32 + 3 * x + 5 * y); rgba[o + 3] = alpha;
            }
        return rgba;
    }

    /// <summary>
    /// Integer re-statement of sculptGenerateMapVertices for a 16x16 map and an 8x8 side grid: viewer
    /// sample (x, y) with y counted from the bottom, returned as (x, top-first image row).
    /// </summary>
    private static (int X, int Row) ViewerSource(int type, bool mirror, bool invert, int s, int t) {
        const int n = 16;
        int reversedT = mirror != invert ? 8 - t : t;
        int x = reversedT * n / 8, y = s * n / 8;
        if (y == 0 && type == 1) x = n / 2;
        if (y == n) { y = type == 2 ? 0 : n - 1; if (type == 1) x = n / 2; }
        if (x == n) x = type == 3 ? n - 1 : 0;
        return (x, n - 1 - y);
    }

    private static Vector3 PlanePosition(int x, int row, bool mirror) =>
        new Vector3((x * 17) / 255f - .5f, (row * 17) / 255f - .5f, (32 + 3 * x + 5 * row) / 255f - .5f) * new Vector3(mirror ? -1 : 1, 1, 1);

    [TestCase(16, 16, 9, 9)]      // 64 vertices -> 8 x 8 sides
    [TestCase(32, 32, 17, 17)]    // 256 vertices -> 16 x 16 sides
    [TestCase(64, 64, 17, 17)]    // bounded at 16 sides regardless of map size
    [TestCase(4096, 1024, 9, 33)] // sqrt(256/4)=8 sides, 256/8=32 sides
    [TestCase(1024, 4096, 33, 9)]
    [TestCase(8, 8, 5, 5)]        // 16 vertices -> 4 x 4 sides
    [TestCase(64, 32, 12, 24)]    // ratio 2: s=floor(sqrt(128))=11, t=256/11=23, s=256/23=11
    [TestCase(32, 64, 24, 12)]
    [TestCase(4096, 8, 5, 65)]    // extreme aspect keeps the viewer's minimum of four sides
    public void GridSizeFollowsViewerResolutionFormulaWithBoundedSides(int width, int height, int rows, int columns) {
        Assert.That(SculptMesher.GridSize(width, height), Is.EqualTo((rows, columns)));
        Assert.That(rows * columns, Is.LessThanOrEqualTo(330), "Coarse bound: sides never exceed 16 per axis or 64 on the long axis.");
    }

    [TestCase(7, 64)]
    [TestCase(64, 7)]
    [TestCase(0, 0)]
    [TestCase(4097, 16)]
    [TestCase(4096, 4096)]
    public void GridSizeOmitsMapsOutsideTheBoundedDomain(int width, int height) =>
        Assert.That(SculptMesher.GridSize(width, height), Is.Null);

    [Test]
    public void GridDimensionsStayBoundedForEveryAspectRatio() {
        for (int width = 8; width <= 4096; width = width < 64 ? width + 3 : width * 3 / 2)
            for (int height = 8; height <= 4096; height = height < 64 ? height + 3 : height * 3 / 2) {
                if ((long)width * height > BoundedTextureDecoder.MaximumPixels) continue;
                var grid = SculptMesher.GridSize(width, height);
                Assert.That(grid, Is.Not.Null, $"{width}x{height}");
                Assert.That(grid.Value.Rows, Is.InRange(5, 65)); Assert.That(grid.Value.Columns, Is.InRange(5, 65));
                Assert.That(grid.Value.Rows * grid.Value.Columns, Is.LessThanOrEqualTo(330), $"{width}x{height}");
            }
    }

    [Test]
    public void DefaultPlaneUsesBottomUpRowsHandComputedCornersAndViewerQuadIndices() {
        var mesh = SculptMesher.Build(3, false, false, 16, 16, PlaneRgba());
        Assert.That(mesh.Vertices.Length, Is.EqualTo(81));
        Assert.That(mesh.Triangles.Length, Is.EqualTo(128));
        // Hand computed: grid (col0,row0) samples x=0 and raw row 0 = IMAGE row 15, pixel RGB(0,255,107).
        Assert.That(mesh.Vertices[0].Position, Is.EqualTo(new Vector3(-.5f, .5f, 107 / 255f - .5f)).Using<Vector3, Vector3>(NearComparer));
        // Last column samples x=16 which clamps to 15, last row y=16 clamps to raw 15 = image row 0: RGB(255,0,77).
        Assert.That(mesh.Vertices[8 * 9 + 8].Position, Is.EqualTo(new Vector3(.5f, -.5f, 77 / 255f - .5f)).Using<Vector3, Vector3>(NearComparer));
        // Interior (col4,row4): x=8, raw row 8 = image row 7: RGB(136,119,32+24+35).
        Assert.That(mesh.Vertices[4 * 9 + 4].Position, Is.EqualTo(new Vector3(136 / 255f - .5f, 119 / 255f - .5f, 91 / 255f - .5f)).Using<Vector3, Vector3>(NearComparer));
        // The quad pattern is the pinned createSide order, face 0 only.
        var expected = new List<MeshTriangle>();
        for (int r = 0; r < 8; ++r)
            for (int c = 0; c < 8; ++c) {
                int bl = r * 9 + c, tl = (r + 1) * 9 + c, br = r * 9 + c + 1, tr = (r + 1) * 9 + c + 1;
                expected.Add(new MeshTriangle(bl, tr, tl, 0)); expected.Add(new MeshTriangle(bl, br, tr, 0));
            }
        Assert.That(mesh.Triangles, Is.EqualTo(expected));
        // Texture V is an image row: grid row 0 is the bottom of the texture.
        Assert.That(mesh.Vertices[0].UV, Is.EqualTo(new Vector2(0, 1)));
        Assert.That(mesh.Vertices[8].UV, Is.EqualTo(new Vector2(1, 1)));
        Assert.That(mesh.Vertices[8 * 9].UV, Is.EqualTo(new Vector2(0, 0)));
    }

    private static readonly Func<Vector3, Vector3, bool> NearComparer = (a, b) => (a - b).Length() < 0.000002f;

    [Test, Combinatorial]
    public void EveryTypeAndFlagSamplesTheIndependentIntegerViewerGridWithUvs(
            [Values(1, 2, 3, 4)] int type, [Values(false, true)] bool mirror, [Values(false, true)] bool invert) {
        var mesh = SculptMesher.Build((byte)type, mirror, invert, 16, 16, PlaneRgba());
        Assert.That(mesh, Is.Not.Null);
        bool reverse = mirror != invert;
        for (int s = 0; s <= 8; ++s)
            for (int t = 0; t <= 8; ++t) {
                var (x, row) = ViewerSource(type, mirror, invert, s, t);
                var vertex = mesh.Vertices[s * 9 + t];
                Assert.That(vertex.Position, Is.EqualTo(PlanePosition(x, row, mirror)).Using<Vector3, Vector3>(NearComparer), $"type {type} s{s} t{t}");
                Assert.That(vertex.UV.X, Is.EqualTo(reverse ? 1 - t / 8f : t / 8f).Within(0.0000001));
                Assert.That(vertex.UV.Y, Is.EqualTo(1 - s / 8f).Within(0.0000001));
            }
    }

    [Test]
    public void RegeneratedFixtureTopologyProbesAgreeWithTheMesherForEveryTypeAndFlag() {
        // Oracle independent of SculptMesher: the generator's viewer-convention probes (raw viewer row y counted
        // from the bottom image row, source_xy = image coordinates with row 0 on top) plus the Skia-decoded PNG.
        using var document = JsonDocument.Parse(File.ReadAllBytes(Fixture("expected.json")));
        var contract = document.RootElement.GetProperty("sculpts/plane-16.jp2");
        Assert.That(contract.GetProperty("row_origin").GetString(), Does.Contain("BOTTOM image row"));
        var (w, h, png) = Png("sculpts/plane-16.png");
        var decoded = BoundedTextureDecoder.Decode(TextureDecodeTests.Asset("sculpts/plane-16.jp2"));
        var meshes = new Dictionary<int, GeometryMesh>();
        int probes = 0;
        foreach (var probe in contract.GetProperty("topology_grid9_probes").EnumerateArray()) {
            int flags = probe.GetProperty("type_flags").GetInt32(), s = probe.GetProperty("s").GetInt32(), t = probe.GetProperty("t").GetInt32();
            var raw = probe.GetProperty("viewer_raw_xy").EnumerateArray().Select(e => e.GetInt32()).ToArray();
            var xy = probe.GetProperty("source_xy").EnumerateArray().Select(e => e.GetInt32()).ToArray();
            var expected = probe.GetProperty("local_xyz").EnumerateArray().Select(e => e.GetDouble()).ToArray();
            Assert.That(xy[1], Is.EqualTo(15 - raw[1]), "image row counts from the top, viewer row from the bottom");
            Assert.That(raw[1], Is.EqualTo(Math.Min(s * 2, 15)).Or.EqualTo(0), $"flags {flags:x} s{s}");
            if (!meshes.TryGetValue(flags, out var mesh))
                meshes[flags] = mesh = SculptMesher.Build(new SculptReference(Guid.NewGuid(), (byte)(flags & 0x3f), (flags & 0x80) != 0, (flags & 0x40) != 0), decoded);
            // The probe's own pixel, decoded by Skia, yields the probe's coordinate...
            int o = (xy[1] * w + xy[0]) * 4;
            double sign = (flags & 0x80) != 0 ? -1 : 1;
            Assert.That(sign * (png[o] / 255.0 - .5), Is.EqualTo(expected[0]).Within(1e-9));
            Assert.That(png[o + 1] / 255.0 - .5, Is.EqualTo(expected[1]).Within(1e-9));
            Assert.That(png[o + 2] / 255.0 - .5, Is.EqualTo(expected[2]).Within(1e-9));
            // ...and the mesher produced it at that grid vertex.
            var vertex = mesh.Vertices[s * 9 + t].Position;
            Assert.That(new[] { vertex.X, vertex.Y, vertex.Z }.Select(v => (double)v).ToArray(), Is.EqualTo(expected).Within(2e-6), $"flags {flags:x} s{s} t{t}");
            ++probes;
        }
        Assert.That(probes, Is.EqualTo(4 * 4 * 7));
    }

    [Test]
    public void SpherePinchesBothPolesAtTheCentralXWhilePlaneAndTorusDoNot() {
        var plane = PlaneRgba();
        var sphere = SculptMesher.Build(1, false, false, 16, 16, plane);
        // Pole rows hold the same position, taken from x=8: bottom image row 15 and top image row 0.
        for (int c = 0; c <= 8; ++c) {
            Assert.That(sphere.Vertices[c].Position, Is.EqualTo(PlanePosition(8, 15, false)).Using<Vector3, Vector3>(NearComparer));
            Assert.That(sphere.Vertices[8 * 9 + c].Position, Is.EqualTo(PlanePosition(8, 0, false)).Using<Vector3, Vector3>(NearComparer));
        }
        var planeMesh = SculptMesher.Build(3, false, false, 16, 16, plane);
        Assert.That(planeMesh.Vertices[0].Position, Is.Not.EqualTo(planeMesh.Vertices[1].Position));
        // Torus wraps Y: the closing grid row repeats the first (bottom image row 15), plane clamps to the top row.
        var torus = SculptMesher.Build(2, false, false, 16, 16, plane);
        for (int c = 0; c < 8; ++c) Assert.That(torus.Vertices[8 * 9 + c].Position, Is.EqualTo(torus.Vertices[c].Position).Using<Vector3, Vector3>(NearComparer));
        for (int c = 0; c < 8; ++c) Assert.That(planeMesh.Vertices[8 * 9 + c].Position.Y, Is.EqualTo(-.5f).Within(0.000001));
    }

    [Test]
    public void ColumnWrapSharesTheSeamForPeriodicTypesAndClampsThePlane() {
        var plane = PlaneRgba();
        foreach (byte type in new byte[] { 1, 2, 4 }) {
            var mesh = SculptMesher.Build(type, false, false, 16, 16, plane);
            for (int r = 1; r < 8; ++r)
                Assert.That(mesh.Vertices[r * 9 + 8].Position, Is.EqualTo(mesh.Vertices[r * 9].Position).Using<Vector3, Vector3>(NearComparer), $"type {type}");
        }
        var clamped = SculptMesher.Build(3, false, false, 16, 16, plane);
        Assert.That(clamped.Vertices[4 * 9 + 8].Position.X, Is.EqualTo(.5f).Within(0.000001));
        Assert.That(clamped.Vertices[4 * 9].Position.X, Is.EqualTo(-.5f).Within(0.000001));
    }

    [Test]
    public void AlphaChannelNeverChangesCoordinatesPremultipliedOrNot() {
        var opaque = SculptMesher.Build(3, false, false, 16, 16, PlaneRgba(255));
        foreach (byte alpha in new byte[] { 0, 1, 127 }) {
            var other = SculptMesher.Build(3, false, false, 16, 16, PlaneRgba(alpha));
            Assert.That(other.Vertices, Is.EqualTo(opaque.Vertices));
            Assert.That(other.Triangles, Is.EqualTo(opaque.Triangles));
        }
    }

    // Geometric front faces. Viewer: quad (c,r),(c+1,r+1),(c,r+1) is counterclockwise for the face seen
    // from outside. Reversed horizontal sampling flips it, X negation flips it. Hence default/mirror keep
    // the viewer front face while invert/mirror+invert expose the inside; the fixture plane's rows go -Y.
    [TestCase(false, false, -1)]
    [TestCase(true, false, -1)]
    [TestCase(false, true, 1)]
    [TestCase(true, true, 1)]
    public void PlaneFrontFaceFollowsMirrorAndInvertParity(bool mirror, bool invert, int expectedSignZ) {
        var mesh = SculptMesher.Build(3, mirror, invert, 16, 16, PlaneRgba());
        foreach (var t in mesh.Triangles) {
            var a = mesh.Vertices[t.A].Position; var b = mesh.Vertices[t.B].Position; var c = mesh.Vertices[t.C].Position;
            Assert.That(Math.Sign(Vector3.Cross(b - a, c - a).Z), Is.EqualTo(expectedSignZ));
            Assert.That(Math.Sign(mesh.Vertices[t.A].Normal.Z), Is.EqualTo(expectedSignZ));
        }
    }

    // The fixture sphere has +Z at the image top and X increasing counterclockwise to the right: with the
    // bottom-up rows the viewer quad pattern then faces outward; invert turns it inside out.
    [TestCase(false, false, true)]
    [TestCase(true, false, true)]
    [TestCase(false, true, false)]
    [TestCase(true, true, false)]
    public void SphereFixtureFrontFacesOutwardOnlyWhenParityEven(bool mirror, bool invert, bool outward) {
        var (w, h, rgba) = Png("sculpts/sphere-32.png");
        var mesh = SculptMesher.Build(1, mirror, invert, w, h, rgba);
        Assert.That(mesh.Triangles.Length, Is.GreaterThan(400));
        foreach (var t in mesh.Triangles) {
            var a = mesh.Vertices[t.A].Position; var b = mesh.Vertices[t.B].Position; var c = mesh.Vertices[t.C].Position;
            float facing = Vector3.Dot(Vector3.Cross(b - a, c - a), (a + b + c) / 3);
            Assert.That(facing > 0, Is.EqualTo(outward));
            Assert.That(Vector3.Dot(mesh.Vertices[t.A].Normal, a) > 0, Is.EqualTo(outward), "Vertex normals follow the front face.");
        }
    }

    [Test]
    public void SphereFixtureLiesOnItsGeneratingEllipsoidAndMirrorOnlyReflectsX() {
        var (w, h, rgba) = Png("sculpts/sphere-32.png");
        var mesh = SculptMesher.Build(1, false, false, w, h, rgba);
        foreach (var v in mesh.Vertices) {
            double e = Math.Pow(v.Position.X / .4, 2) + Math.Pow(v.Position.Y / .3, 2) + Math.Pow(v.Position.Z / .45, 2);
            Assert.That(e, Is.EqualTo(1).Within(.06));
        }
        var mirror = SculptMesher.Build(1, true, false, w, h, rgba);
        // Mirror samples columns in reverse and negates X, so the surface is the same set of points reflected
        // through X = 0: every mirrored vertex is a reflection of one in the unmirrored mesh.
        foreach (var v in mirror.Vertices) {
            var reflected = new Vector3(-v.Position.X, v.Position.Y, v.Position.Z);
            Assert.That(mesh.Vertices.Any(o => (o.Position - reflected).Length() < 0.0001f), Is.True);
        }
    }

    [Test]
    public void TorusAndCylinderFixturesHaveTheirAnalyticRadiiAndFrontFaceParity() {
        var (tw, th, torusRgba) = Png("sculpts/torus-32.png");
        var torus = SculptMesher.Build(2, false, false, tw, th, torusRgba);
        foreach (var v in torus.Vertices) {
            double radius = Math.Sqrt(Math.Pow(v.Position.X, 2) + Math.Pow(v.Position.Y / .8, 2));
            Assert.That(radius, Is.InRange(.155, .405));
            Assert.That(Math.Abs(v.Position.Z), Is.LessThanOrEqualTo(.182));
        }
        var (cw, ch, cylinderRgba) = Png("sculpts/cylinder-32.png");
        var cylinder = SculptMesher.Build(4, false, false, cw, ch, cylinderRgba);
        foreach (var v in cylinder.Vertices) {
            Assert.That(Math.Sqrt(Math.Pow(v.Position.X, 2) + Math.Pow(v.Position.Y, 2)), Is.InRange(.245, .375));
            Assert.That(v.Position.Z, Is.InRange(-.405, .405));
        }
        // Bottom-up rows: the first grid row is image row 31 (z=+.4, radius .37).
        Assert.That(cylinder.Vertices[0].Position.Z, Is.EqualTo(.4f).Within(.005));
        // Each cylinder triangle's outward normal (radial) agrees with the front face for the inverted flag only.
        var inverted = SculptMesher.Build(4, false, true, cw, ch, cylinderRgba);
        foreach (var (mesh, expectedInward) in new[] { (cylinder, true), (inverted, false) })
            foreach (var t in mesh.Triangles) {
                var a = mesh.Vertices[t.A].Position; var b = mesh.Vertices[t.B].Position; var c = mesh.Vertices[t.C].Position;
                var centroid = (a + b + c) / 3; var n = Vector3.Cross(b - a, c - a);
                Assert.That(n.X * centroid.X + n.Y * centroid.Y < 0, Is.EqualTo(expectedInward));
            }
    }

    [Test]
    public void NativeDecodedFixturesMatchTheIndependentPngDecodeForEveryTypeAndFlag() {
        foreach (var (name, type) in new[] { ("plane-16", 3), ("sphere-16", 1), ("torus-32", 2), ("cylinder-16", 4), ("plane-alpha-zero-16", 3) }) {
            var decoded = BoundedTextureDecoder.Decode(TextureDecodeTests.Asset($"sculpts/{name}.jp2"));
            var (w, h, rgba) = Png($"sculpts/{name}.png");
            Assert.That((decoded.Width, decoded.Height), Is.EqualTo((w, h)));
            Assert.That(decoded.Rgba, Is.EqualTo(rgba), $"{name}: RGB (including under alpha 0) decodes exactly");
            foreach (var (mirror, invert) in new[] { (false, false), (true, false), (false, true), (true, true) })
                Assert.That(SculptMesher.Build(new SculptReference(Guid.NewGuid(), (byte)type, mirror, invert), decoded).Vertices,
                    Is.EqualTo(SculptMesher.Build((byte)type, mirror, invert, w, h, rgba).Vertices));
        }
        var visible = SculptMesher.Build(3, false, false, 16, 16, PlaneRgba());
        var invisible = SculptMesher.Build(new SculptReference(Guid.NewGuid(), 3, false, false),
            BoundedTextureDecoder.Decode(TextureDecodeTests.Asset("sculpts/plane-alpha-zero-16.jp2")));
        Assert.That(invisible.Vertices, Is.EqualTo(visible.Vertices), "RGB beneath alpha zero still drives the geometry.");
    }

    [Test]
    public void DefaultsAndUnsupportedTypesAreOmittedNeverGuessedAsPlanes() {
        var rgba = PlaneRgba();
        foreach (byte type in new byte[] { 0, 5, 6, 7, 8, 63, 255 })
            Assert.That(SculptMesher.Build(type, false, false, 16, 16, rgba), Is.Null, $"type {type}");
    }

    [Test]
    public void MalformedBuffersAndDegenerateGeometryAreOmitted() {
        var rgba = PlaneRgba();
        Assert.That(SculptMesher.Build(3, false, false, 16, 16, rgba.AsSpan(0, rgba.Length - 1)), Is.Null, "short buffer");
        Assert.That(SculptMesher.Build(3, false, false, 16, 16, new byte[rgba.Length + 4]), Is.Null, "long buffer");
        Assert.That(SculptMesher.Build(3, false, false, 4, 16, new byte[4 * 16 * 4]), Is.Null, "below the minimum dimension");
        Assert.That(SculptMesher.Build(3, false, false, 4097, 8, new byte[4097 * 8 * 4]), Is.Null, "above the decoder axis limit");
        Assert.That(SculptMesher.Build(new SculptReference(Guid.NewGuid(), 3, false, false), null), Is.Null);
        // A constant map has zero surface area; the viewer swaps its placeholder, this application omits.
        var constant = new byte[16 * 16 * 4];
        for (int i = 0; i < constant.Length; i += 4) { constant[i] = 90; constant[i + 1] = 140; constant[i + 2] = 200; constant[i + 3] = 255; }
        Assert.That(SculptMesher.Build(3, false, false, 16, 16, constant), Is.Null);
        // A tiny map extent is below SCULPT_MIN_AREA (0.002): values within two byte steps.
        var tiny = new byte[16 * 16 * 4];
        for (int y = 0; y < 16; ++y) for (int x = 0; x < 16; ++x) { int o = (y * 16 + x) * 4; tiny[o] = (byte)(128 + x / 8); tiny[o + 1] = (byte)(128 + y / 8); tiny[o + 2] = 128; tiny[o + 3] = 255; }
        Assert.That(SculptMesher.Build(3, false, false, 16, 16, tiny), Is.Null);
    }

    // The viewer's area gate (SCULPT_MAX_AREA 384) is evaluated on the full 16-side grid. Alternating the four
    // corners of a regular tetrahedron inscribed in the unit cube makes every quad 2 x (sqrt(3)/4 x 2) = 1.732
    // square units, so the 16x16 quads of a 32x32 map total 443 > 384 (the 8x8 quads of a 16x16 map would be 111).
    private static byte[] TetrahedronMap(int n, byte high, byte low) {
        var rgba = new byte[n * n * 4];
        for (int row = 0; row < n; ++row)
            for (int x = 0; x < n; ++x) {
                int bx = (x >> 1) & 1, by = ((n - 1 - row) >> 1) & 1; // sampled grid vertices sit at even x and raw y
                int o = (row * n + x) * 4;
                // (0,0)=(-,-,-) (1,0)=(-,+,+) (0,1)=(+,-,+) (1,1)=(+,+,-)
                rgba[o] = (bx, by) is (0, 1) or (1, 1) ? high : low;
                rgba[o + 1] = (bx, by) is (1, 0) or (1, 1) ? high : low;
                rgba[o + 2] = (bx, by) is (1, 0) or (0, 1) ? high : low;
                rgba[o + 3] = 255;
            }
        return rgba;
    }

    [Test]
    public void SurfaceAreaAboveTheViewerMaximumIsOmittedAtEveryDetailAndJustBelowItIsKept() {
        foreach (int sides in SculptMesher.DetailSides)
            Assert.That(SculptMesher.Build(2, false, false, 32, 32, TetrahedronMap(32, 255, 0), sides, default), Is.Null,
                $"area 443 exceeds 384 on the 16-side gate grid, whatever the {sides}-side render grid is");
        // Half amplitude is a quarter of the area (111): inside the limit, so the sculpt is kept.
        var kept = SculptMesher.Build(2, false, false, 32, 32, TetrahedronMap(32, 191, 64), 16, default);
        Assert.That(kept, Is.Not.Null);
        Assert.That(kept.Triangles.Length, Is.EqualTo(512));
    }

    [TestCase(10, false)] // extent 10/255: area about (10/255)^2 = .0015, below SCULPT_MIN_AREA .002
    [TestCase(13, true)]  // (13/255)^2 = .0026
    public void SurfaceAreaAroundTheViewerMinimumIsGatedOnThePlaneExtent(int extentBytes, bool kept) {
        var rgba = new byte[16 * 16 * 4];
        for (int y = 0; y < 16; ++y) for (int x = 0; x < 16; ++x) {
            int o = (y * 16 + x) * 4;
            rgba[o] = (byte)(128 + (int)Math.Round(x * extentBytes / 15.0)); rgba[o + 1] = (byte)(128 + (int)Math.Round(y * extentBytes / 15.0)); rgba[o + 2] = 128; rgba[o + 3] = 255;
        }
        Assert.That(SculptMesher.Build(3, false, false, 16, 16, rgba) != null, Is.EqualTo(kept));
    }

    [Test]
    public void LowerDetailsAreSubsamplesOfTheSameSurfaceAndStayWithinTheirBounds() {
        var (w, h, rgba) = Png("sculpts/sphere-32.png");
        foreach (var (sides, vertices, triangleBound) in new[] { (4, 25, 32), (8, 81, 128), (16, 289, 512) }) {
            var mesh = SculptMesher.Build(1, false, false, w, h, rgba, sides, default);
            Assert.That(mesh.Vertices.Length, Is.EqualTo(vertices)); Assert.That(mesh.Triangles.Length, Is.InRange(1, triangleBound));
            foreach (var v in mesh.Vertices) {
                double e = Math.Pow(v.Position.X / .4, 2) + Math.Pow(v.Position.Y / .3, 2) + Math.Pow(v.Position.Z / .45, 2);
                Assert.That(e, Is.EqualTo(1).Within(.06), $"{sides} sides lie on the generating ellipsoid");
            }
        }
        Assert.That(SculptMesher.Build(1, false, false, w, h, rgba, 5, default), Is.Null, "details are quantized to 4, 8 and 16");
    }

    // Independent integer restatement of the viewer sampling for ANY map and side counts, valid where t*W/T is
    // not within float rounding of an integer (true for the sizes used: only the exact endpoints are integral).
    private static (int X, int Row) ViewerSourceGeneral(int type, bool mirror, bool invert, int s, int t, int rowsSides, int columnSides, int w, int h) {
        int reversedT = mirror != invert ? columnSides - t : t;
        int x = reversedT * w / columnSides, y = s * h / rowsSides;
        if (y == 0 && type == 1) x = w / 2;
        if (y == h) { y = type == 2 ? 0 : h - 1; if (type == 1) x = w / 2; }
        if (x == w) x = type == 3 ? w - 1 : 0;
        return (x, h - 1 - y);
    }

    [TestCase(64, 32, 12, 24)]
    [TestCase(32, 64, 24, 12)]
    [TestCase(24, 40, 21, 13)]
    public void NonPowerOfTwoGridsSampleTheIndependentIntegerViewerFormulaForEveryTypeAndFlag(int w, int h, int rows, int columns) {
        Assert.That(SculptMesher.GridSize(w, h), Is.EqualTo((rows, columns)));
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; ++y) for (int x = 0; x < w; ++x) {
            int o = (y * w + x) * 4;
            rgba[o] = (byte)(x * 255 / (w - 1)); rgba[o + 1] = (byte)(y * 255 / (h - 1)); rgba[o + 2] = (byte)((x * 7 + y * 13) % 256); rgba[o + 3] = 255;
        }
        foreach (int type in new[] { 1, 2, 3, 4 })
            foreach (var (mirror, invert) in new[] { (false, false), (true, false), (false, true), (true, true) }) {
                var mesh = SculptMesher.Build((byte)type, mirror, invert, w, h, rgba);
                Assert.That(mesh, Is.Not.Null);
                for (int s = 0; s < rows; ++s)
                    for (int t = 0; t < columns; ++t) {
                        var (x, row) = ViewerSourceGeneral(type, mirror, invert, s, t, rows - 1, columns - 1, w, h);
                        int o = (row * w + x) * 4;
                        var expected = new Vector3((mirror ? -1 : 1) * (rgba[o] / 255f - .5f), rgba[o + 1] / 255f - .5f, rgba[o + 2] / 255f - .5f);
                        Assert.That((mesh.Vertices[s * columns + t].Position - expected).Length(), Is.LessThan(0.000003f), $"{w}x{h} type {type} {mirror}/{invert} s{s} t{t}");
                    }
            }
    }

    [Test]
    public void PoleCollapsedSpheresOmitZeroAreaTrianglesButKeepEveryVertexOnce() {
        var mesh = SculptMesher.Build(1, false, false, 16, 16, PlaneRgba());
        Assert.That(mesh.Vertices.Length, Is.EqualTo(81));
        // Quads touching the collapsed pole rows lose their degenerate half.
        Assert.That(mesh.Triangles.Length, Is.EqualTo(128 - 16));
        foreach (var t in mesh.Triangles) {
            var a = mesh.Vertices[t.A].Position; var b = mesh.Vertices[t.B].Position; var c = mesh.Vertices[t.C].Position;
            Assert.That(Vector3.Cross(b - a, c - a).Length(), Is.GreaterThan(1e-6));
        }
    }

    [Test]
    public void MeshesAreFiniteBoundedUnitNormalAndSingleFace() {
        foreach (var name in new[] { "plane-16", "plane-32", "sphere-16", "sphere-32", "cylinder-16", "cylinder-32", "torus-16", "torus-32" }) {
            var (w, h, rgba) = Png($"sculpts/{name}.png");
            int type = name.StartsWith("sphere") ? 1 : name.StartsWith("torus") ? 2 : name.StartsWith("plane") ? 3 : 4;
            var mesh = SculptMesher.Build((byte)type, false, true, w, h, rgba);
            Assert.That(mesh, Is.Not.Null, name);
            Assert.That(mesh.Vertices.Length, Is.LessThanOrEqualTo(289));
            Assert.That(mesh.Triangles.Length, Is.InRange(1, 512));
            Assert.That(mesh.Triangles.Select(t => t.Face).Distinct(), Is.EqualTo(new[] { 0 }));
            foreach (var v in mesh.Vertices) {
                Assert.That(Math.Abs(v.Position.X) <= .5f && Math.Abs(v.Position.Y) <= .5f && Math.Abs(v.Position.Z) <= .5f, Is.True);
                Assert.That(v.Normal.Length(), Is.EqualTo(1).Within(.001));
                Assert.That(float.IsFinite(v.UV.X) && float.IsFinite(v.UV.Y), Is.True);
            }
            foreach (var t in mesh.Triangles) Assert.That(new[] { t.A, t.B, t.C }.All(i => i >= 0 && i < mesh.Vertices.Length));
        }
    }

    [Test]
    public void ExtremeAspectMapsStayWithinTheVertexBudget() {
        // Wide and tall maps drive the 4-side minimum; the mesh must still be coarse.
        foreach (var (w, h) in new[] { (4096, 8), (8, 1024) }) {
            var rgba = new byte[w * h * 4];
            for (int y = 0; y < h; ++y) for (int x = 0; x < w; ++x) {
                int o = (y * w + x) * 4; rgba[o] = (byte)(x * 255 / (w - 1)); rgba[o + 1] = (byte)(y * 255 / (h - 1)); rgba[o + 2] = (byte)((x + y) % 256); rgba[o + 3] = 255;
            }
            var mesh = SculptMesher.Build(3, false, false, w, h, rgba);
            Assert.That(mesh, Is.Not.Null);
            Assert.That(mesh.Vertices.Length, Is.LessThanOrEqualTo(330));
            Assert.That(mesh.Triangles.Length, Is.LessThanOrEqualTo(660));
        }
    }

    [Test]
    public void CancellationIsHonouredBeforeGeneration() {
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => SculptMesher.Build(3, false, false, 16, 16, PlaneRgba(), cancelled.Token));
        Assert.Throws<OperationCanceledException>(() => SculptMesher.Build(
            new SculptReference(Guid.NewGuid(), 3, false, false), new DecodedTexture(16, 16, PlaneRgba()), cancelled.Token));
    }

    [Test]
    public void ExtraParamsBuilderMatchesTheFixtureFilesAndTypesRoundTrip() {
        var id = Guid.Parse("12345678-9abc-def0-1234-56789abcdef0");
        foreach (var (file, flags) in new[] { ("plane.bin", (byte)3), ("sphere.bin", (byte)1), ("torus.bin", (byte)2), ("cylinder.bin", (byte)4),
                ("mesh.bin", (byte)5), ("plane-mirror.bin", (byte)0x83), ("plane-invert.bin", (byte)0x43), ("plane-mirror-invert.bin", (byte)0xc3) }) {
            var bytes = File.ReadAllBytes(Fixture("extra-params/" + file));
            Assert.That(SculptRenderTests.BuildExtraParams(id, flags), Is.EqualTo(bytes), file);
            Assert.That(ExtraParams.TryRead(bytes, out var reference), Is.True);
            Assert.That(reference, Is.EqualTo(new SculptReference(id, (byte)(flags & 0x3f), (flags & 0x80) != 0, (flags & 0x40) != 0)));
        }
    }
}
