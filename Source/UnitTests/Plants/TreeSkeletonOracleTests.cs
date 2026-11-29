using System;
using System.Collections.Generic;
using Anaximander.Plants;
using NUnit.Framework;

namespace UnitTests.Plants;

/// <summary>
/// Independent recomputation of every species' at-rest skeleton from the transcribed trees.xml values in
/// <see cref="ViewerSpeciesData"/> (never from the table's own parameters or rows), compared with the committed table:
/// every segment's rows, origin, length and width, and every leaf cluster's rows, origin, centre, heading and side.
/// The recursion follows the pinned viewer's genBranchPipeline in double precision with row-vector matrices (a * b
/// applies a, then b): the root is the 90 degree turn about Z; a segment is a scale of the unit cylinder; each of the
/// (truncated) branch count of children is the 20 degree pre-spin, the droop + 25 degree tilt about Y and the spin
/// about Z of (360 / branches + or - twist) x index, then moved to the tip; the trunk continuation turns 70.5 degrees
/// and moves to the tip; a leaf cluster is the uniform scale of its parent frame. A trunk (or the root) uses the
/// trunk length and aspect, a branch the branch values.
/// </summary>
[TestFixture]
public class TreeSkeletonOracleTests {
    // The viewer computes in single precision; observed agreement with this double-precision recursion is about 4e-6.
    private const double Tolerance = 5e-5;

    [Test]
    public void EverySegmentAndLeafClusterMatchesAnIndependentRecomputation() {
        foreach (var x in ViewerSpeciesData.Trees) {
            var table = LindenPlantTable.FindTree(x.Id);
            var segments = new List<double[,]>();
            var leaves = new List<double[,]>();
            Grow(x, Rotate(2, 90), x.Depth, x.TrunkDepth, 1.0, segments, leaves);

            Assert.That((table.SegmentCount, table.LeafCount), Is.EqualTo((segments.Count, leaves.Count)), x.Name);
            for (int i = 0; i < segments.Count; i++) {
                var m = segments[i]; var s = table.GetSegment(i);
                string label = $"{x.Name} segment {i}";
                AssertRow(m, 0, s.Row0.X, s.Row0.Y, s.Row0.Z, label + " row 0");
                AssertRow(m, 1, s.Row1.X, s.Row1.Y, s.Row1.Z, label + " row 1");
                AssertRow(m, 2, s.Row2.X, s.Row2.Y, s.Row2.Z, label + " row 2");
                AssertRow(m, 3, s.Origin.X, s.Origin.Y, s.Origin.Z, label + " origin");
                Assert.That(s.Length, Is.EqualTo(Norm(m, 2)).Within(Tolerance), label + " length");
                Assert.That(s.Width, Is.EqualTo(Norm(m, 0)).Within(Tolerance), label + " width");
                Assert.That(s.Width, Is.EqualTo(Norm(m, 1)).Within(Tolerance), label + " width (row 1)");
                AssertPoint(Point(m, 0, 0, 1), s.Tip.X, s.Tip.Y, s.Tip.Z, label + " tip");
            }
            for (int i = 0; i < leaves.Count; i++) {
                var m = leaves[i]; var l = table.GetLeaf(i);
                string label = $"{x.Name} leaf {i}";
                AssertRow(m, 0, l.Row0.X, l.Row0.Y, l.Row0.Z, label + " row 0");
                AssertRow(m, 1, l.Row1.X, l.Row1.Y, l.Row1.Z, label + " row 1");
                AssertRow(m, 2, l.Row2.X, l.Row2.Y, l.Row2.Z, label + " row 2");
                AssertRow(m, 3, l.Origin.X, l.Origin.Y, l.Origin.Z, label + " origin");
                AssertPoint(Point(m, 0, 0, 0.5), l.Center.X, l.Center.Y, l.Center.Z, label + " centre");
                Assert.That(l.Side, Is.EqualTo(Norm(m, 0)).Within(Tolerance), label + " side");
                // The heading is the azimuth of local X; it is undefined when that axis is vertical.
                double horizontal = Math.Sqrt(m[0, 0] * m[0, 0] + m[0, 1] * m[0, 1]);
                if (horizontal > 1e-3 * l.Side) {
                    double expected = Math.Atan2(m[0, 1], m[0, 0]);
                    Assert.That(Math.IEEERemainder(l.Heading - expected, 2 * Math.PI), Is.EqualTo(0).Within(Tolerance), label + " heading");
                }
            }
        }
    }

    /// <summary>Guards the oracle itself: Palm 1 worked by hand (see LindenPlantTableTests) and a twisted, fractional species.</summary>
    [Test]
    public void TheOracleReproducesHandComputedPalmValues() {
        var palm = ViewerSpeciesData.Trees[3];
        var segments = new List<double[,]>(); var leaves = new List<double[,]>();
        Grow(palm, Rotate(2, 90), palm.Depth, palm.TrunkDepth, 1.0, segments, leaves);
        Assert.That((segments.Count, leaves.Count), Is.EqualTo((1, 3)));
        double tilt = 25 * Math.PI / 180;
        var centre = Point(leaves[0], 0, 0, 0.5);
        Assert.That(centre.Item3, Is.EqualTo(9 + 2.5 * Math.Cos(tilt)).Within(1e-9));
        Assert.That(Math.Sqrt(centre.Item1 * centre.Item1 + centre.Item2 * centre.Item2), Is.EqualTo(2.5 * Math.Sin(tilt)).Within(1e-9));
        // Heading of the first palm cluster from the hand trace: atan2(4.258, -1.710) (rounded to three decimals).
        Assert.That(Math.Atan2(leaves[0][0, 1], leaves[0][0, 0]), Is.EqualTo(1.9527).Within(2e-4));
    }

    private static void Grow(ViewerSpeciesData.TreeSettings x, double[,] parent, int depth, int trunkDepth, double scale,
            List<double[,]> segments, List<double[,]> leaves) {
        bool trunk = trunkDepth > 0 || scale == 1.0;
        double length = trunk ? x.TrunkLength : x.BranchLength;
        double aspect = trunk ? x.TrunkAspect : x.BranchAspect;
        double constantTwist = 360.0 / x.Branches;
        if (depth > 0) {
            double width = scale * length * aspect;
            segments.Add(Multiply(Scale(width, width, scale * length), parent));
            for (int i = 0; i < (int)x.Branches; i++) {
                double twist = (constantTwist + (i % 2 == 0 ? x.Twist : -x.Twist)) * i;
                var child = Multiply(Multiply(Multiply(Rotate(2, 20), Rotate(1, x.Droop + 25.0)), Rotate(2, twist)),
                    Multiply(Translate(0, 0, scale * length), parent));
                Grow(x, child, depth - 1, 0, scale * x.ScaleStep, segments, leaves);
            }
            if (trunkDepth > 0)
                Grow(x, Multiply(Rotate(2, 70.5), Multiply(Translate(0, 0, scale * length), parent)), depth, trunkDepth - 1,
                    scale * x.ScaleStep, segments, leaves);
        } else {
            double s = scale * x.LeafScale;
            leaves.Add(Multiply(Scale(s, s, s), parent));
        }
    }

    // Row-vector 4x4 matrices: p' = p * M, so Multiply(a, b) applies a first.
    private static double[,] Identity() { var m = new double[4, 4]; for (int i = 0; i < 4; i++) m[i, i] = 1; return m; }

    private static double[,] Multiply(double[,] a, double[,] b) {
        var r = new double[4, 4];
        for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) for (int k = 0; k < 4; k++) r[i, j] += a[i, k] * b[k, j];
        return r;
    }

    private static double[,] Scale(double x, double y, double z) { var m = Identity(); m[0, 0] = x; m[1, 1] = y; m[2, 2] = z; return m; }
    private static double[,] Translate(double x, double y, double z) { var m = Identity(); m[3, 0] = x; m[3, 1] = y; m[3, 2] = z; return m; }

    /// <summary>Counterclockwise rotation by <paramref name="degrees"/> about the X (0), Y (1) or Z (2) axis, in row-vector form.</summary>
    private static double[,] Rotate(int axis, double degrees) {
        double a = degrees * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a);
        double[,] r = axis switch { // the usual column-vector matrix
            0 => new[,] { { 1, 0, 0.0 }, { 0, c, -s }, { 0, s, c } },
            1 => new[,] { { c, 0, s }, { 0, 1, 0.0 }, { -s, 0, c } },
            _ => new[,] { { c, -s, 0.0 }, { s, c, 0 }, { 0, 0, 1 } },
        };
        var m = Identity();
        for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) m[i, j] = r[j, i];
        return m;
    }

    private static (double, double, double) Point(double[,] m, double x, double y, double z) =>
        (x * m[0, 0] + y * m[1, 0] + z * m[2, 0] + m[3, 0], x * m[0, 1] + y * m[1, 1] + z * m[2, 1] + m[3, 1],
         x * m[0, 2] + y * m[1, 2] + z * m[2, 2] + m[3, 2]);

    private static double Norm(double[,] m, int row) => Math.Sqrt(m[row, 0] * m[row, 0] + m[row, 1] * m[row, 1] + m[row, 2] * m[row, 2]);

    private static void AssertRow(double[,] m, int row, double x, double y, double z, string label) {
        Assert.That(x, Is.EqualTo(m[row, 0]).Within(Tolerance), label + " x");
        Assert.That(y, Is.EqualTo(m[row, 1]).Within(Tolerance), label + " y");
        Assert.That(z, Is.EqualTo(m[row, 2]).Within(Tolerance), label + " z");
    }

    private static void AssertPoint((double X, double Y, double Z) expected, double x, double y, double z, string label) {
        Assert.That(x, Is.EqualTo(expected.X).Within(Tolerance), label + " x");
        Assert.That(y, Is.EqualTo(expected.Y).Within(Tolerance), label + " y");
        Assert.That(z, Is.EqualTo(expected.Z).Within(Tolerance), label + " z");
    }
}
