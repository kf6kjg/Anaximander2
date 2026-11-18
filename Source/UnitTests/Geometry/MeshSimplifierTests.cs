using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Anaximander.Geometry;
using NUnit.Framework;

namespace UnitTests.Geometry;

/// <summary>
/// Exact-simplification oracles that do not call the simplifier: integer lattice sets, independently computed
/// signed areas, point-in-triangle sampling against the output, and barycentric UV interpolation compared with the
/// closed-form UV field of the input grids. Positions/UVs of the test grids are the 16-bit encoded samples
/// (spacing 511), so every quantity below is exact.
/// </summary>
[TestFixture]
public class MeshSimplifierTests {
    private const int Step = 511;
    private static readonly MeshLimits Default = MeshLimits.Default;

    private static ParsedMesh ParseOk(params LlsdMap[] faces) {
        var result = MeshAssetParser.Parse(MeshTestAssets.Asset(faces.Cast<object>().ToList()), Default, CancellationToken.None);
        Assert.That(result.Ok, Is.True, result.Detail);
        return result.Mesh;
    }

    private static SimplifiedMesh Simplify(ParsedMesh mesh, int detail = 3, MeshLimits limits = null) {
        var result = MeshSimplifier.Simplify(mesh, detail, limits ?? Default, CancellationToken.None, out var status);
        Assert.That(status, Is.EqualTo(MeshStatus.Ok));
        return result;
    }

    private readonly record struct Tri((long X, long Y, long Z, long U, long V) A, (long X, long Y, long Z, long U, long V) B, (long X, long Y, long Z, long U, long V) C);

    private static List<Tri> Triangles(SimplifiedFace face) {
        var list = new List<Tri>();
        (long, long, long, long, long) V(int i) => (face.Position[i * 3], face.Position[i * 3 + 1], face.Position[i * 3 + 2], face.TexCoord[i * 2], face.TexCoord[i * 2 + 1]);
        for (int t = 0; t < face.TriangleCount; ++t) list.Add(new Tri(V(face.Triangles[t * 3]), V(face.Triangles[t * 3 + 1]), V(face.Triangles[t * 3 + 2])));
        return list;
    }

    private static long Cross(Tri t) => (t.B.X - t.A.X) * (t.C.Y - t.A.Y) - (t.B.Y - t.A.Y) * (t.C.X - t.A.X);

    /// <summary>The triangle containing the point strictly inside (or null), with barycentric (a,b,c).</summary>
    private static (Tri Triangle, double A, double B, double C)? Locate(List<Tri> triangles, double x, double y) {
        foreach (var t in triangles) {
            double d = Cross(t);
            double a = ((t.B.X - x) * (t.C.Y - y) - (t.B.Y - y) * (t.C.X - x)) / d;
            double b = ((t.C.X - x) * (t.A.Y - y) - (t.C.Y - y) * (t.A.X - x)) / d;
            double c = 1 - a - b;
            if (a > 1e-9 && b > 1e-9 && c > 1e-9) return (t, a, b, c);
        }
        return null;
    }

    private static HashSet<(long, long, long, long, long)> Vertices(SimplifiedFace face) {
        var set = new HashSet<(long, long, long, long, long)>();
        for (int i = 0; i < face.VertexCount; ++i)
            set.Add((face.Position[i * 3], face.Position[i * 3 + 1], face.Position[i * 3 + 2], face.TexCoord[i * 2], face.TexCoord[i * 2 + 1]));
        return set;
    }

    // ---- Dense planar grid: the contract's reduction fixture --------------------------------------------------

    [TestCase(0, "axis-aligned plane")]
    [TestCase(37, "tilted plane z = 37 * ix")]
    public void DenseGrid129x129ReducesBelowBothOutputCapsKeepingBoundaryCoverageAndUv(int tilt, string name) {
        var mesh = ParseOk(MeshTestAssets.Grid(128, tilt));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = Simplify(mesh);
        TestContext.Out.WriteLine($"{name}: {clock.ElapsedMilliseconds} ms, pops {result.CandidatePops}, steps {result.PredicateSteps}, collapses {result.Collapses}");
        Assert.That(result.InputTriangles, Is.EqualTo(32768));
        Assert.That(result.CleanTriangles, Is.EqualTo(32768), "no trivial cleanup opportunity: any reduction proves the collapse path ran");
        Assert.That(result.CleanVertices, Is.EqualTo(16641));
        Assert.That(result.Triangles, Is.LessThanOrEqualTo(8192));
        Assert.That(result.Vertices, Is.LessThanOrEqualTo(16384));
        Assert.That(result.Collapses, Is.GreaterThanOrEqualTo((32768 - 8192) / 2));
        Assert.That(result.BudgetExhausted, Is.False);
        Assert.That(result.CandidatePops, Is.LessThanOrEqualTo(Default.MaxCandidatePops));
        Assert.That(result.PredicateSteps, Is.LessThanOrEqualTo(Default.MaxPredicateSteps));
        var face = result.Faces.Single();
        var triangles = Triangles(face);

        // Boundary vertices keep their exact positions and UVs: all 512 lattice boundary points are present.
        var vertices = Vertices(face);
        int boundary = 0;
        for (int i = 0; i <= 128; ++i)
            for (int j = 0; j <= 128; ++j) {
                if (i != 0 && i != 128 && j != 0 && j != 128) continue;
                ++boundary;
                Assert.That(vertices.Contains((i * Step, j * Step, tilt * i, i * Step, j * Step)), Is.True, $"boundary vertex ({i},{j}) kept");
            }
        Assert.That(boundary, Is.EqualTo(512));
        // Every surviving vertex lies on the original plane with the original UV (nothing was moved or interpolated).
        foreach (var v in vertices) {
            Assert.That(v.Item1 % Step, Is.EqualTo(0));
            Assert.That(v.Item3 * Step, Is.EqualTo(tilt * v.Item1), "on the plane");
            Assert.That((v.Item4, v.Item5), Is.EqualTo((v.Item1, v.Item2)), "UV is the original quantized U=X, V=Y");
        }
        // Exact coverage: every triangle keeps the orientation and their (doubled) areas sum to the square's.
        Assert.That(triangles.All(t => Cross(t) > 0), Is.True);
        Assert.That(triangles.Sum(Cross), Is.EqualTo(2L * 128 * Step * 128 * Step));
        // Independently chosen points: covered exactly once with the original UV field.
        var random = new Random(1234);
        for (int k = 0; k < 400; ++k) {
            double x = (0.001 + 0.998 * random.NextDouble()) * 128 * Step, y = (0.001 + 0.998 * random.NextDouble()) * 128 * Step;
            var hit = Locate(triangles, x, y);
            Assert.That(hit, Is.Not.Null, $"({x:F1},{y:F1}) is covered");
            var (t, a, b, c) = hit.Value;
            Assert.That(a * t.A.U + b * t.B.U + c * t.C.U, Is.EqualTo(x).Within(1e-6));
            Assert.That(a * t.A.V + b * t.B.V + c * t.C.V, Is.EqualTo(y).Within(1e-6));
        }
    }

    [Test]
    public void SecondRunProducesByteIdenticalOutput() {
        var mesh = ParseOk(MeshTestAssets.Grid(128));
        var first = Simplify(mesh); var second = Simplify(mesh);
        Assert.That(first.Faces.Single().Triangles, Is.EqualTo(second.Faces.Single().Triangles));
        Assert.That(first.Faces.Single().Position, Is.EqualTo(second.Faces.Single().Position));
        Assert.That(first.Faces.Single().TexCoord, Is.EqualTo(second.Faces.Single().TexCoord));
        Assert.That(first.Collapses, Is.EqualTo(second.Collapses));
        var bytes1 = GeometryCodec.Encode(MeshGeometryBuilder.Build(first), Default.GeometryLimits);
        var bytes2 = GeometryCodec.Encode(MeshGeometryBuilder.Build(second), Default.GeometryLimits);
        Assert.That(bytes1, Is.EqualTo(bytes2));
    }

    [Test]
    public void SmallerFootprintDetailTargetsReduceFurtherWhileEverythingStaysExact() {
        var mesh = ParseOk(MeshTestAssets.Grid(64)); // 8192 triangles, already within the hard cap
        var counts = Enumerable.Range(0, 4).Select(detail => Simplify(mesh, detail).Triangles).ToArray();
        TestContext.Out.WriteLine(string.Join(", ", counts));
        Assert.That(counts[3], Is.EqualTo(8192), "the top detail leaves a mesh within the cap untouched");
        Assert.That(counts[2], Is.LessThanOrEqualTo(1024));
        Assert.That(counts[1], Is.LessThanOrEqualTo(300), "256 target; collapses can stall a little above it once the remaining candidates are blocked");
        Assert.That(counts[0], Is.LessThanOrEqualTo(counts[1]), "the 64-triangle target is below this grid's 254-triangle boundary fan: it reduces as far as is exact");
        Assert.That(counts[0], Is.LessThan(counts[3]));
        Assert.That(MeshSimplifier.DetailForFootprint(10), Is.EqualTo(0));
        Assert.That(new[] { 31.99, 32, 127.9, 128, 511.9, 512, 1e9, double.NaN, -1 }.Select(MeshSimplifier.DetailForFootprint), Is.EqualTo(new[] { 0, 1, 1, 2, 2, 3, 3, 0, 0 }));
    }

    // ---- Holes, face (material) boundaries, UV seams ----------------------------------------------------------

    [Test]
    public void RectangularHoleAndEveryBoundaryVertexSurviveAndNoPixelOfTheHoleIsCovered() {
        const int cells = 64, x0 = 20, x1 = 40, y0 = 24, y1 = 36; // hole cells [x0,x1) x [y0,y1)
        bool InHole(int ix, int iy) => ix >= x0 && ix < x1 && iy >= y0 && iy < y1;
        var mesh = ParseOk(MeshTestAssets.Grid(cells, 0, InHole));
        var result = Simplify(mesh, 0);
        Assert.That(result.Triangles, Is.LessThan(result.CleanTriangles / 4), "interior cells collapsed");
        var face = result.Faces.Single(); var triangles = Triangles(face); var vertices = Vertices(face);
        // Independent boundary set: a lattice point touched by fewer than four existing cells.
        bool Exists(int ix, int iy) => ix >= 0 && ix < cells && iy >= 0 && iy < cells && !InHole(ix, iy);
        int expectedBoundary = 0;
        for (int i = 0; i <= cells; ++i)
            for (int j = 0; j <= cells; ++j) {
                int incident = (Exists(i - 1, j - 1) ? 1 : 0) + (Exists(i, j - 1) ? 1 : 0) + (Exists(i - 1, j) ? 1 : 0) + (Exists(i, j) ? 1 : 0);
                if (incident == 0 || incident == 4) continue;
                ++expectedBoundary;
                Assert.That(vertices.Contains((i * Step, j * Step, 0, i * Step, j * Step)), Is.True, $"boundary/hole vertex ({i},{j}) kept");
            }
        Assert.That(expectedBoundary, Is.GreaterThan(0));
        // Exact coverage: the area of the square minus the hole.
        long expectedArea2 = 2L * (cells * cells - (x1 - x0) * (y1 - y0)) * Step * Step;
        Assert.That(triangles.Sum(Cross), Is.EqualTo(expectedArea2));
        Assert.That(triangles.All(t => Cross(t) > 0), Is.True);
        // Pixels (sample points) of the hole stay absent; every other sample stays covered.
        for (int i = 0; i < 60; ++i)
            for (int j = 0; j < 60; ++j) {
                double x = (i + 0.37) / 60 * cells * Step, y = (j + 0.61) / 60 * cells * Step;
                double cx = x / Step, cy = y / Step;
                bool inside = cx > x0 && cx < x1 && cy > y0 && cy < y1;
                Assert.That(Locate(triangles, x, y) == null, Is.EqualTo(inside), $"sample ({cx:F2},{cy:F2})");
            }
    }

    [Test]
    public void MaterialFaceBoundaryIsNeverCrossedAndEachFaceKeepsItsOrdinalAndSeamVertices() {
        const int cells = 32;
        var left = MeshTestAssets.Grid(cells, 0, (ix, iy) => ix >= 16);
        var right = MeshTestAssets.Grid(cells, 0, (ix, iy) => ix < 16);
        var mesh = ParseOk(left, new LlsdMap().With("NoGeometry", true), right);
        var result = Simplify(mesh, 0);
        Assert.That(result.Faces.Select(f => f.Ordinal), Is.EqualTo(new[] { 0, 2 }), "ordinals are the original slot indices");
        Assert.That(result.Triangles, Is.LessThan(result.CleanTriangles / 2));
        foreach (var face in result.Faces) {
            var triangles = Triangles(face); var vertices = Vertices(face);
            bool isLeft = face.Ordinal == 0;
            foreach (var t in triangles)
                foreach (var v in new[] { t.A, t.B, t.C })
                    Assert.That(isLeft ? v.X <= 16 * Step : v.X >= 16 * Step, Is.True, $"face {face.Ordinal} stays on its side of the seam");
            for (int j = 0; j <= cells; ++j) Assert.That(vertices.Contains((16 * Step, j * Step, 0, 16 * Step, j * Step)), Is.True, $"seam vertex {j} kept in face {face.Ordinal}");
            Assert.That(triangles.Sum(Cross), Is.EqualTo(2L * 16 * cells * Step * Step));
        }
    }

    [Test]
    public void ContinuousUvKinkLocksTheSeamAndInterpolationFollowsTheTwoSidesNotTheirAverage() {
        const int cells = 32;
        // U = x up to the seam, then twice the slope: continuous across shared vertices, different affine field per side.
        int U(int ix) => ix <= 16 ? ix * Step : 16 * Step + (ix - 16) * 2 * Step;
        var mesh = ParseOk(MeshTestAssets.Grid(cells, 0, null, (ix, iy) => (U(ix), iy * Step)));
        var result = Simplify(mesh, 0);
        Assert.That(result.Triangles, Is.LessThan(result.CleanTriangles / 2));
        var face = result.Faces.Single(); var triangles = Triangles(face); var vertices = Vertices(face);
        for (int j = 0; j <= cells; ++j) Assert.That(vertices.Contains((16 * Step, j * Step, 0, 16 * Step, j * Step)), Is.True, $"seam vertex {j} kept");
        foreach (var t in triangles) {
            bool leftSide = t.A.X <= 16 * Step && t.B.X <= 16 * Step && t.C.X <= 16 * Step;
            bool rightSide = t.A.X >= 16 * Step && t.B.X >= 16 * Step && t.C.X >= 16 * Step;
            Assert.That(leftSide || rightSide, Is.True, "no collapse crosses the UV seam");
        }
        var random = new Random(99);
        for (int k = 0; k < 300; ++k) {
            double x = (0.001 + 0.998 * random.NextDouble()) * cells * Step, y = (0.001 + 0.998 * random.NextDouble()) * cells * Step;
            var (t, a, b, c) = Locate(triangles, x, y).Value;
            double expectedU = x <= 16 * Step ? x : 16 * Step + (x - 16 * Step) * 2;
            Assert.That(a * t.A.U + b * t.B.U + c * t.C.U, Is.EqualTo(expectedU).Within(1e-6), $"U at ({x:F1},{y:F1})");
            Assert.That(a * t.A.V + b * t.B.V + c * t.C.V, Is.EqualTo(y).Within(1e-6));
        }
    }

    [Test]
    public void ADisplacedInteriorVertexAndVaryingNormalsLeaveTheirGeometryExact() {
        // One vertex lifted by a single sample makes its neighbours non-coplanar: it stays at the lifted position.
        const int cells = 16;
        var points = new List<(int, int, int)>(); var uvs = new List<(int, int)>(); var indices = new List<int>();
        for (int iy = 0; iy <= cells; ++iy)
            for (int ix = 0; ix <= cells; ++ix) { points.Add((ix * Step, iy * Step, ix == 8 && iy == 8 ? 1 : 0)); uvs.Add((ix * Step, iy * Step)); }
        for (int iy = 0; iy < cells; ++iy)
            for (int ix = 0; ix < cells; ++ix) { int a = iy * (cells + 1) + ix, b = a + 1, c = a + cells + 2, d = a + cells + 1; indices.AddRange([a, b, c, a, c, d]); }
        var lifted = MeshTestAssets.Face(points, indices, [-0.5, -0.5, -0.5], [0.5, 0.5, 0.5], uvs, [0.0, 0.0], [1.0, 1.0]);
        var result = Simplify(ParseOk(lifted), 0);
        Assert.That(result.Triangles, Is.LessThan(result.CleanTriangles));
        Assert.That(Vertices(result.Faces.Single()).Contains((8 * Step, 8 * Step, 1, 8 * Step, 8 * Step)), Is.True);

        // Varying encoded normals: every triangle is its own patch, so nothing collapses.
        var normals = points.Select((p, i) => (p.Item1 / Step * 100, 0, 65535)).ToList();
        var shaded = MeshTestAssets.Face(points.Select(p => (p.Item1, p.Item2, 0)).ToList(), indices, [-0.5, -0.5, -0.5], [0.5, 0.5, 0.5], uvs, [0.0, 0.0], [1.0, 1.0], normals);
        var untouched = Simplify(ParseOk(shaded), 0);
        Assert.That(untouched.Triangles, Is.EqualTo(untouched.CleanTriangles), "smooth-shaded geometry is exact");
        // The same grid with one constant normal collapses.
        var constant = MeshTestAssets.Face(points.Select(p => (p.Item1, p.Item2, 0)).ToList(), indices, [-0.5, -0.5, -0.5], [0.5, 0.5, 0.5], uvs, [0.0, 0.0], [1.0, 1.0],
            points.Select(_ => (32768, 32768, 65535)).ToList());
        Assert.That(Simplify(ParseOk(constant), 0).Triangles, Is.LessThanOrEqualTo(256), "reduced to the detail-0 target");
        Assert.That(Simplify(ParseOk(constant), 0).Triangles, Is.LessThan(untouched.Triangles));
    }

    [Test]
    public void ANormalChangeBetweenNeighboursLocksThePatchBoundaryEvenWhenEverySeedTriangleHasConstantNormals() {
        const int cells = 32;
        var points = new List<(int, int, int)>(); var uvs = new List<(int, int)>(); var normals = new List<(int, int, int)>(); var indices = new List<int>();
        for (int iy = 0; iy <= cells; ++iy)
            for (int ix = 0; ix <= cells; ++ix) {
                points.Add((ix * Step, iy * Step, 0)); uvs.Add((ix * Step, iy * Step));
                normals.Add(ix <= 15 ? (32768, 32768, 65535) : (20000, 32768, 60000));
            }
        for (int iy = 0; iy < cells; ++iy)
            for (int ix = 0; ix < cells; ++ix) { int a = iy * (cells + 1) + ix, b = a + 1, c = a + cells + 2, d = a + cells + 1; indices.AddRange([a, b, c, a, c, d]); }
        var result = Simplify(ParseOk(MeshTestAssets.Face(points, indices, [-0.5, -0.5, -0.5], [0.5, 0.5, 0.5], uvs, [0.0, 0.0], [1.0, 1.0], normals)), 0);
        Assert.That(result.Triangles, Is.LessThan(result.CleanTriangles / 2));
        var face = result.Faces.Single(); var vertices = Vertices(face);
        for (int j = 0; j <= cells; ++j) foreach (int column in new[] { 15, 16 })
            Assert.That(vertices.Contains((column * Step, j * Step, 0, column * Step, j * Step)), Is.True, $"vertex ({column},{j}) at the normal seam is kept");
        for (int i = 0; i < face.VertexCount; ++i) {
            int x = face.Position[i * 3] / Step;
            var expected = x <= 15 ? (32768, 32768, 65535) : (20000, 32768, 60000);
            Assert.That((face.Normal[i * 3], face.Normal[i * 3 + 1], face.Normal[i * 3 + 2]), Is.EqualTo(expected), "every survivor keeps its own normal");
        }
    }

    // ---- Curved input, caps and budgets --------------------------------------------------------------------------

    private static LlsdMap Saddle(int cells) {
        // z = 6 * ix * iy: every cell is a non-planar quad, so no two triangles are coplanar.
        int n = cells + 1;
        var points = new List<(int, int, int)>(); var indices = new List<int>();
        for (int iy = 0; iy < n; ++iy) for (int ix = 0; ix < n; ++ix) points.Add((ix * 600, iy * 600, 6 * ix * iy));
        for (int iy = 0; iy < cells; ++iy)
            for (int ix = 0; ix < cells; ++ix) { int a = iy * n + ix; indices.AddRange([a, a + 1, a + n + 1, a, a + n + 1, a + n]); }
        return MeshTestAssets.Face(points, indices, [-0.5, -0.5, -0.5], [0.5, 0.5, 0.5]);
    }

    [Test]
    public void CurvedGeometryIsNeverApproximatedAndOneThatCannotMeetTheCapsIsOmitted() {
        var small = ParseOk(Saddle(30)); // 1800 triangles, within the cap
        foreach (int detail in new[] { 0, 3 }) {
            var result = Simplify(small, detail);
            Assert.That(result.Triangles, Is.EqualTo(1800), "curved patches remain exact whatever the target");
            Assert.That(result.Collapses, Is.Zero);
            Assert.That(result.Vertices, Is.EqualTo(961));
        }
        var big = ParseOk(Saddle(100)); // 20000 triangles > 8192 and no exact collapse exists
        Assert.That(MeshSimplifier.Simplify(big, 3, Default, CancellationToken.None, out var status), Is.Null);
        Assert.That(status, Is.EqualTo(MeshStatus.LimitExceeded), "omitted: no LOD fallback, hull, box or clustering");
    }

    [Test]
    public void OperationBudgetsBoundWorkAndOverBudgetMeshesThatExceedTheCapsAreOmitted() {
        var dense = ParseOk(MeshTestAssets.Grid(128));
        foreach (var limits in new[] { Default with { MaxCandidatePops = 50 }, Default with { MaxPredicateSteps = 400_000 } }) {
            Assert.That(MeshSimplifier.Simplify(dense, 3, limits, CancellationToken.None, out var status), Is.Null);
            Assert.That(status, Is.EqualTo(MeshStatus.LimitExceeded));
        }
        // A mesh already within the caps keeps its exact partial reduction when the budget runs out (flagged), never a fallback.
        var within = ParseOk(MeshTestAssets.Grid(32)); // 2048 triangles
        var full = Simplify(within, 0);
        var starved = Simplify(within, 0, Default with { MaxCandidatePops = 25 });
        Assert.That(starved.BudgetExhausted, Is.True);
        Assert.That(starved.CandidatePops, Is.LessThanOrEqualTo(26));
        Assert.That(starved.Triangles, Is.InRange(full.Triangles, 2048));
        Assert.That(starved.Triangles, Is.LessThan(2048));
        // Initial adjacency/patch work is budgeted too: a tiny budget ends before any collapse, leaving the exact cleaned mesh.
        var stepStarved = Simplify(within, 0, Default with { MaxPredicateSteps = 30_000 });
        Assert.That(stepStarved.BudgetExhausted, Is.True);
        Assert.That(stepStarved.Triangles, Is.EqualTo(2048));
        Assert.That(stepStarved.PredicateSteps, Is.LessThan(30_000 + 10_000), "overrun bounded by one 256-triangle work chunk");
        // A budget that covers setup but not all collapses stops part-way: still exact, bounded overrun.
        // Setup (adjacency, patches: about 45 steps per triangle) is charged first; about 60 steps per collapse follow.
        long limit = full.PredicateSteps - 30_000;
        var partial = Simplify(within, 0, Default with { MaxPredicateSteps = limit });
        Assert.That(partial.BudgetExhausted, Is.True);
        Assert.That(partial.Triangles, Is.InRange(full.Triangles + 1, 2047));
        Assert.That(partial.PredicateSteps, Is.LessThan(limit + 20_000), "overrun is bounded by one candidate's local work");
        Assert.That(full.BudgetExhausted, Is.False);
    }

    [Test]
    public void OutputCapsAreEnforcedForTrianglesAndVertices() {
        var mesh = ParseOk(MeshTestAssets.Grid(32));
        Assert.That(Simplify(mesh, 3, Default with { MaxOutputTriangles = 400 }).Triangles, Is.LessThanOrEqualTo(400));
        // The 32x32 grid cannot go below its 128-vertex boundary fan (126 triangles): a lower cap omits it.
        Assert.That(MeshSimplifier.Simplify(mesh, 3, Default with { MaxOutputTriangles = 100 }, CancellationToken.None, out var status), Is.Null);
        Assert.That(status, Is.EqualTo(MeshStatus.LimitExceeded));
        // Vertex cap: three-vertex triangles that share nothing cannot collapse; 6000 of them are 18000 vertices.
        var points = new List<(int, int, int)>(); var indices = new List<int>();
        for (int t = 0; t < 6000; ++t) {
            int bx = t % 100 * 600, by = t / 100 * 900;
            points.Add((bx, by, 0)); points.Add((bx + 300, by, 0)); points.Add((bx, by + 300, 0));
            indices.AddRange([t * 3, t * 3 + 1, t * 3 + 2]);
        }
        var scattered = ParseOk(MeshTestAssets.Face(points, indices, [-0.5, -0.5, -0.5], [0.5, 0.5, 0.5]));
        Assert.That(MeshSimplifier.Simplify(scattered, 3, Default, CancellationToken.None, out status), Is.Null);
        Assert.That(status, Is.EqualTo(MeshStatus.LimitExceeded), "18000 vertices exceed 16384 and nothing can collapse");
    }

    [Test]
    public void HighValenceFansStayExactAndModerateFansCollapse() {
        LlsdMap Fan(int rim) {
            var points = new List<(int, int, int)> { (32768, 32768, 0) }; var indices = new List<int>();
            for (int i = 0; i < rim; ++i) { double a = 2 * Math.PI * i / rim; points.Add(((int)(32768 + 30000 * Math.Cos(a)), (int)(32768 + 30000 * Math.Sin(a)), 0)); }
            for (int i = 0; i < rim; ++i) indices.AddRange([0, 1 + i, 1 + (i + 1) % rim]);
            return MeshTestAssets.Face(points, indices, [-0.5, -0.5, -0.5], [0.5, 0.5, 0.5]);
        }
        // The centre of a 65-triangle fan exceeds the 64-triangle local limit: exact, and over a cap of 64 it is omitted.
        var limits = Default with { MaxOutputTriangles = 64 };
        Assert.That(MeshSimplifier.Simplify(ParseOk(Fan(65)), 3, limits, CancellationToken.None, out var status), Is.Null);
        Assert.That(status, Is.EqualTo(MeshStatus.LimitExceeded));
        // A 60-triangle fan's centre collapses onto a rim vertex: 58 triangles.
        var reduced = Simplify(ParseOk(Fan(60)), 3, Default with { MaxOutputTriangles = 59 });
        Assert.That(reduced.Triangles, Is.EqualTo(58));
        Assert.That(Triangles(reduced.Faces.Single()).Sum(Cross), Is.EqualTo(Triangles(Simplify(ParseOk(Fan(60))).Faces.Single()).Sum(Cross)), "same polygon area");
        // The local fan limit is injectable downward.
        Assert.That(MeshSimplifier.Simplify(ParseOk(Fan(60)), 3, Default with { MaxOutputTriangles = 59, MaxLocalFan = 16 }, CancellationToken.None, out status), Is.Null);
    }

    [Test]
    public void LinkConditionBlocksACollapseThatWouldDuplicateAnEdgeElsewhere() {
        // A hexagonal fan (centre v, ring r0..r5) plus six extra triangles that join ring vertices two apart (r_i, r_i+2, q_i)
        // below the plane. Every ring vertex u then has a chord to a ring vertex that is not one of the two edge-opposite
        // vertices, so each v -> u collapse would give the edge (u, x) a third triangle. All directions are blocked.
        var points = new List<(int, int, int)> { (32768, 32768, 0) }; var indices = new List<int>();
        for (int i = 0; i < 6; ++i) { double a = 2 * Math.PI * i / 6; points.Add(((int)(32768 + 20000 * Math.Cos(a)), (int)(32768 + 20000 * Math.Sin(a)), 0)); }
        for (int i = 0; i < 6; ++i) indices.AddRange([0, 1 + i, 1 + (i + 1) % 6]);
        for (int i = 0; i < 6; ++i) { points.Add((points[1 + i].Item1, points[1 + i].Item2 / 2, 20000 + i)); indices.AddRange([1 + i, 1 + (i + 2) % 6, 7 + i]); }
        var face = MeshTestAssets.Face(points, indices, [-0.5, -0.5, -0.5], [0.5, 0.5, 0.5]);
        var mesh = ParseOk(face);
        var baseline = Simplify(mesh, 3);
        Assert.That(baseline.Triangles, Is.EqualTo(12));
        Assert.That(MeshSimplifier.Simplify(mesh, 3, Default with { MaxOutputTriangles = 11 }, CancellationToken.None, out var status), Is.Null,
            "no collapse is permitted, so the 12 triangles cannot meet a cap of 11");
        Assert.That(status, Is.EqualTo(MeshStatus.LimitExceeded));
    }

    // ---- Cleanup -------------------------------------------------------------------------------------------------

    [Test]
    public void CleanupRemovesDegenerateDuplicateAndUnusedGeometryAndMergesOnlyIdenticalVerticesWithinAFace() {
        var points = new List<(int, int, int)> {
            (0, 0, 0), (60000, 0, 0), (60000, 60000, 0), (0, 60000, 0),
            (30000, 0, 0),             // 4: collinear with 0 and 1 -> zero-area triangle (0,4,1)
            (0, 0, 0),                 // 5: exact duplicate of vertex 0 (same uv) -> merged
            (5, 5, 5),                 // 6: unused
            (0, 0, 0),                 // 7: same position as vertex 0 but a different UV -> NOT merged
        };
        var uvs = new List<(int, int)> { (0, 0), (60000, 0), (60000, 60000), (0, 60000), (30000, 0), (0, 0), (9, 9), (111, 222) };
        var indices = new[] {
            0, 1, 2,   // kept
            1, 2, 0,   // same oriented triangle, rotated: duplicate -> removed
            5, 1, 2,   // same triangle through the duplicate vertex: duplicate after merging -> removed
            0, 2, 1,   // opposite orientation: a distinct (back) triangle -> kept
            0, 4, 1,   // zero area -> removed
            7, 2, 3,   // distinct UV on vertex 7 -> kept
        };
        var result = Simplify(ParseOk(MeshTestAssets.Face(points, indices, [-0.5, -0.5, 0.0], [0.5, 0.5, 0.0], uvs, [0.0, 0.0], [1.0, 1.0])), 3);
        Assert.That(result.InputTriangles, Is.EqualTo(6));
        Assert.That(result.CleanTriangles, Is.EqualTo(3));
        Assert.That(result.CleanVertices, Is.EqualTo(5), "vertices 0,1,2,3 and the distinct-UV copy; 4, 5, 6 are gone");
        var face = result.Faces.Single();
        Assert.That(Triangles(face).Select(Cross).OrderBy(c => c), Is.EqualTo(new long[] { -60000L * 60000, 60000L * 60000, 60000L * 60000 }));
    }

    [Test]
    public void ZeroWidthDomainAxesAreIgnoredForIdentityAndAFaceThatIsAPointOrLineVanishes() {
        // Flat Z domain: samples that differ only in Z are the same vertex.
        var points = new List<(int, int, int)> { (0, 0, 0), (65535, 0, 7), (65535, 65535, 9), (0, 0, 55), (0, 65535, 1) };
        var uvs = new List<(int, int)> { (0, 0), (65535, 0), (65535, 65535), (0, 0), (0, 65535) };
        var face = MeshTestAssets.Face(points, [0, 1, 2, 3, 2, 4], [-0.5, -0.5, 0.25], [0.5, 0.5, 0.25], uvs, [0.0, 0.0], [1.0, 1.0]);
        var result = Simplify(ParseOk(face));
        Assert.That(result.CleanVertices, Is.EqualTo(4), "vertex 3 equals vertex 0 on the flat axis");
        Assert.That(result.CleanTriangles, Is.EqualTo(2));
        Assert.That(result.Faces.Single().Position.Where((_, i) => i % 3 == 2), Is.All.EqualTo(0), "flat axes are stored as zero");
        // Two flat axes: every triangle is collinear, nothing is drawable.
        var line = MeshTestAssets.Face(points, [0, 1, 2], [-0.5, 0.0, 0.25], [0.5, 0.0, 0.25]);
        Assert.That(MeshSimplifier.Simplify(ParseOk(line), 3, Default, CancellationToken.None, out var status), Is.Null);
        Assert.That(status, Is.EqualTo(MeshStatus.Invalid));
    }

    // ---- Review 05a F1/F7 ----------------------------------------------------------------------------------------

    /// <summary>One planar face: hub H with v neighbours on an inner ring and on an outer ring (3v triangles, 2v+1 vertices).</summary>
    private static (LlsdMap Face, List<(long X, long Y)> Outer) Hub(int v) {
        var points = new List<(int, int, int)> { (32768, 32768, 0) }; var indices = new List<int>(); var outer = new List<(long, long)>();
        for (int i = 0; i < v; ++i) { double a = 2 * Math.PI * i / v; points.Add(((int)Math.Round(32768 + 12000 * Math.Cos(a)), (int)Math.Round(32768 + 12000 * Math.Sin(a)), 0)); }
        for (int i = 0; i < v; ++i) {
            double a = 2 * Math.PI * i / v;
            var p = ((int)Math.Round(32768 + 30000 * Math.Cos(a)), (int)Math.Round(32768 + 30000 * Math.Sin(a)), 0);
            points.Add(p); outer.Add((p.Item1, p.Item2));
        }
        for (int i = 0; i < v; ++i) {
            int a = 1 + i, b = 1 + (i + 1) % v, c = 1 + v + i, d = 1 + v + (i + 1) % v;
            indices.AddRange([0, a, b, a, c, d, a, d, b]);
        }
        return (MeshTestAssets.Face(points, indices, [-0.5, -0.5, -0.5], [0.5, 0.5, 0.5], points.Select(p => (p.Item1, p.Item2)).ToList(), [0.0, 0.0], [1.0, 1.0]), outer);
    }

    [Test]
    public void AHubVertexInEveryRingCannotMakeTheWorkSuperLinearAndTheAccountingSeesAllOfIt() {
        // Review 05a F1: every inner-ring vertex has the hub in its ring, and the hub's incidence list used to be rescanned
        // and List.Remove'd for each of the ~v collapses (O(v^2), unaccounted). Counter-based assertions do not depend on timing.
        var (face, outer) = Hub(2500);
        var mesh = ParseOk(face);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = Simplify(mesh, 0);
        TestContext.Out.WriteLine($"hub 2500: {clock.ElapsedMilliseconds} ms, visits {result.IncidenceVisits}, steps {result.PredicateSteps}, pops {result.CandidatePops}, collapses {result.Collapses}");
        Assert.That(result.CleanTriangles, Is.EqualTo(7500));
        Assert.That(result.Collapses, Is.GreaterThan(2000));
        Assert.That(result.BudgetExhausted, Is.False);
        Assert.That(result.IncidenceVisits, Is.LessThan(64L * result.CleanTriangles), "incidence scans stay proportional to the input, not to hub valence x collapses");
        Assert.That(result.PredicateSteps, Is.LessThan(400L * result.CleanTriangles));
        Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)), "outer sanity bound only");
        // Exact coverage of the outer polygon, positive orientation, and determinism.
        var triangles = Triangles(result.Faces.Single());
        long expected = 0;
        for (int i = 0; i < outer.Count; ++i) { var (x0, y0) = outer[i]; var (x1, y1) = outer[(i + 1) % outer.Count]; expected += x0 * y1 - x1 * y0; }
        Assert.That(triangles.All(t => Cross(t) > 0), Is.True);
        Assert.That(triangles.Sum(Cross), Is.EqualTo(expected), "the union of the triangles is still the outer polygon");
        var again = Simplify(mesh, 0);
        Assert.That(again.Faces.Single().Triangles, Is.EqualTo(result.Faces.Single().Triangles));
        Assert.That(again.IncidenceVisits, Is.EqualTo(result.IncidenceVisits));
    }

    [Test]
    public void AHubWithSixteenThousandNeighboursFinishesFastAndWithinItsBudgetsOrIsOmittedNeverHanging() {
        var (face, _) = Hub(16000); // 48,000 triangles, 32,001 vertices: within every input limit
        var mesh = ParseOk(face);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = MeshSimplifier.Simplify(mesh, 0, Default, CancellationToken.None, out var status);
        TestContext.Out.WriteLine($"hub 16000: {clock.ElapsedMilliseconds} ms status {status}");
        Assert.That(status, Is.EqualTo(MeshStatus.Ok).Or.EqualTo(MeshStatus.LimitExceeded));
        Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(10)), "previously about 4 s here and 18 s at 32,000; outer sanity bound");
        if (result != null) {
            Assert.That(result.IncidenceVisits, Is.LessThan(64L * result.CleanTriangles));
            Assert.That(result.PredicateSteps, Is.LessThanOrEqualTo(Default.MaxPredicateSteps));
        }
    }

    private static LlsdMap WithDisjointTriangles(LlsdMap fan, List<(int, int, int)> points, List<int> indices, int extra) {
        for (int t = 0; t < extra; ++t) {
            int bx = 1000 + (t % 10) * 1500, by = 1000 + (t / 10) * 1500, first = points.Count;
            points.Add((bx, by, 0)); points.Add((bx + 300, by, 0)); points.Add((bx, by + 300, 0));
            indices.AddRange([first, first + 1, first + 2]);
        }
        return MeshTestAssets.Face(points, indices, [-0.5, -0.5, -0.5], [0.5, 0.5, 0.5]);
    }

    [Test]
    public void ABranchPointFanThatWindsTwiceAroundItsCentreIsNeverCollapsedEvenThoughEveryTriangleIsPositive() {
        // Review 05a F7: a centre whose eight positive triangles cover 720 degrees (radii 10000 then 11000) passes every other
        // guard; only the "winds exactly once" test rejects it. Seventy disjoint triangles push the face over the detail-0 target.
        var points = new List<(int, int, int)> { (32768, 32768, 0) }; var indices = new List<int>();
        for (int k = 0; k < 8; ++k) {
            int radius = k < 4 ? 10000 : 11000; int[] dx = [1, 0, -1, 0], dy = [0, 1, 0, -1];
            points.Add((32768 + radius * dx[k % 4], 32768 + radius * dy[k % 4], 0));
        }
        for (int k = 0; k < 8; ++k) indices.AddRange([0, 1 + k, 1 + (k + 1) % 8]);
        var result = Simplify(ParseOk(WithDisjointTriangles(null, points, indices, 70)), 0);
        Assert.That(result.CleanTriangles, Is.EqualTo(78));
        Assert.That(result.Collapses, Is.Zero, "the branch point is not a simple star-shaped fan");
        Assert.That(result.Triangles, Is.EqualTo(78));
    }

    [Test]
    public void AFanWithOneFlippedTriangleIsNotCollapsedWhateverThePairedOrientationGuardsDo() {
        // Review 05a F7: seed orientation (patch membership) and old-fan positivity guard the same hazard; this fan has one
        // negative triangle (r2 is angularly before r1). The new-fan positivity guard also rejects it, so the three overlap.
        var points = new List<(int, int, int)> { (32768, 32768, 0) }; var indices = new List<int>();
        int[] angles = [0, 100, 60, 180, 240, 300];
        foreach (int a in angles) points.Add(((int)Math.Round(32768 + 10000 * Math.Cos(a * Math.PI / 180)), (int)Math.Round(32768 + 10000 * Math.Sin(a * Math.PI / 180)), 0));
        for (int k = 0; k < 6; ++k) indices.AddRange([0, 1 + k, 1 + (k + 1) % 6]);
        var result = Simplify(ParseOk(WithDisjointTriangles(null, points, indices, 70)), 0);
        Assert.That(result.Collapses, Is.Zero);
        Assert.That(result.Triangles, Is.EqualTo(76));
    }

    [Test]
    public void TheLocalFanCapIsEnforcedByItsOwnCheckNotByTheSixtyFourBitVisitedMask() {
        // With the cap at 16 a 17-triangle fan is one over it, while the survivor-valence rule alone (2 + 17 - 4 = 15) would
        // allow the collapse; only the explicit fan check keeps it exact, so a 16-triangle cap leaves 17 triangles > 16: omitted.
        LlsdMap Fan(int rim) {
            var points = new List<(int, int, int)> { (32768, 32768, 0) }; var indices = new List<int>();
            for (int i = 0; i < rim; ++i) { double a = 2 * Math.PI * i / rim; points.Add(((int)(32768 + 30000 * Math.Cos(a)), (int)(32768 + 30000 * Math.Sin(a)), 0)); }
            for (int i = 0; i < rim; ++i) indices.AddRange([0, 1 + i, 1 + (i + 1) % rim]);
            return MeshTestAssets.Face(points, indices, [-0.5, -0.5, -0.5], [0.5, 0.5, 0.5]);
        }
        var limits = Default with { MaxOutputTriangles = 16, MaxLocalFan = 16 };
        Assert.That(MeshSimplifier.Simplify(ParseOk(Fan(17)), 3, limits, CancellationToken.None, out var status), Is.Null);
        Assert.That(status, Is.EqualTo(MeshStatus.LimitExceeded));
        // One fewer triangle in the fan is within the cap and collapses to 15 triangles.
        Assert.That(Simplify(ParseOk(Fan(16)), 3, limits).Triangles, Is.LessThanOrEqualTo(16));
        // The default 64: a 66-triangle fan (past the 64-bit mask width) is likewise never collapsed.
        Assert.That(MeshSimplifier.Simplify(ParseOk(Fan(66)), 3, Default with { MaxOutputTriangles = 64 }, CancellationToken.None, out status), Is.Null);
    }

    [Test]
    public void SimplifierChecksCancellationInsideCleanupAndEveryCandidatePop() {
        var mesh = ParseOk(MeshTestAssets.Grid(64));
        var highest = new Dictionary<MeshStage, int>();
        var observe = Default with { Checkpoint = (stage, n) => highest[stage] = Math.Max(highest.GetValueOrDefault(stage), n) };
        Assert.That(MeshSimplifier.Simplify(mesh, 0, observe, CancellationToken.None, out _), Is.Not.Null);
        Assert.That(highest[MeshStage.Cleanup], Is.GreaterThanOrEqualTo(4096), "cleanup checks every 1024 triangles");
        Assert.That(highest[MeshStage.Simplify], Is.GreaterThan(4000), "the candidate loop checks at every pop");
        foreach (var stage in new[] { MeshStage.Cleanup, MeshStage.Simplify }) {
            foreach (int at in new[] { 0, highest[stage] / 2, highest[stage] }) {
                using var cts = new CancellationTokenSource(); bool cancelled = false;
                var limits = Default with { Checkpoint = (s, n) => { if (s == stage && n >= at && !cancelled) { cancelled = true; cts.Cancel(); } } };
                Assert.Throws<OperationCanceledException>(() => MeshSimplifier.Simplify(mesh, 0, limits, cts.Token, out _), $"cancelled in {stage} at {at}");
            }
        }
    }
}
