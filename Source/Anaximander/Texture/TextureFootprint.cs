using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Numerics;
using Anaximander.Eep;

namespace Anaximander;

/// <summary>
/// How a cell reads a texture when a cell size is asked for (ADR 0093, amending ADR 0027 for that case): the level is the coarsest whose texels are no
/// larger than the cell along either of the picture's axes (the finest there is when none is), and the cell's colour is the mean of that level over the
/// cell, from samples at most a texel apart. ADR 0027's own rule reads one texel of a level whose texels are no smaller than the cell in any direction,
/// so a picture stretched along one axis is blurred by the other. Immutable: a triangle's level carries it (<see cref="TextureMip.Footprint"/>).
/// </summary>
internal sealed record TextureFootprint(int CountX, int CountY, double DuDx, double DuDy, double DvDx, double DvDy) {
    /// <summary>The most samples of one cell. A picture squeezed so far that a cell would need more is read from a coarser level, never sparsely.</summary>
    internal const int MaximumSamples = 256;
    // Rounding of the single-precision coordinates, as a share of a texel: one exactly a cell wide is enough, and is read once.
    private const double Rounding = 1e-4;

    /// <summary>The level for a cell over which the coordinates change by these amounts along its two sides, with its footprint when it is not one texel.</summary>
    internal static TextureMip Select(ImmutableArray<TextureMip> levels, double duDx, double duDy, double dvDx, double dvDy) {
        double u = Math.Sqrt(duDx * duDx + duDy * duDy), v = Math.Sqrt(dvDx * dvDx + dvDy * dvDy);
        if (!double.IsFinite(u + v)) return levels[0];
        if (u + v == 0) return levels[^1]; // one point of the picture: its own texel
        int at = 0;
        // An axis along which the coordinate does not change asks for nothing.
        while (at < levels.Length - 1 && (u > 0 && levels[at].Width * u < 1 - Rounding || v > 0 && levels[at].Height * v < 1 - Rounding)) ++at;
        for (; at > 0; --at) {
            var level = levels[at];
            var (ax, ay, bx, by) = Straighten(level.Width * duDx, level.Width * duDy, level.Height * dvDx, level.Height * dvDy);
            double x = Math.Max(1, Math.Ceiling(Math.Max(Math.Abs(ax), Math.Abs(bx)) - Rounding)), y = Math.Max(1, Math.Ceiling(Math.Max(Math.Abs(ay), Math.Abs(by)) - Rounding));
            if (x * y == 1) return level;
            if (x * y <= MaximumSamples)
                return level with { Footprint = new TextureFootprint((int)x, (int)y, ax / level.Width, ay / level.Width, bx / level.Height, by / level.Height) };
        }
        return levels[0];
    }

    /// <summary>
    /// The cell turned about its centre so that its two sides lie across each other in the picture too (in texels): a stretched picture is then sampled along
    /// its stretch however it is turned on the face, not in both directions at the density of the finer one.
    /// </summary>
    private static (double Ax, double Ay, double Bx, double By) Straighten(double ax, double ay, double bx, double by) {
        double first = ax * ax + bx * bx, second = ay * ay + by * by, together = ax * ay + bx * by;
        if (Math.Abs(together) <= Rounding * (first + second)) return (ax, ay, bx, by);
        var (sin, cos) = Math.SinCos(Math.Atan2(2 * together, first - second) / 2);
        return (ax * cos + ay * sin, ay * cos - ax * sin, bx * cos + by * sin, by * cos - bx * sin);
    }

    /// <summary>The mean of <paramref name="level"/> over the cell centred on (<paramref name="u"/>, <paramref name="v"/>): the colour weighted by alpha, straight, and the mean alpha.</summary>
    internal (byte R, byte G, byte B, byte A) Average(TextureMip level, double u, double v) {
        long r = 0, g = 0, b = 0, a = 0;
        var pixels = level.Pixels;
        for (int j = 0; j < CountY; ++j) {
            double y = (j + 0.5) / CountY - 0.5;
            for (int i = 0; i < CountX; ++i) {
                double x = (i + 0.5) / CountX - 0.5;
                int offset = Offset(level, u + x * DuDx + y * DuDy, v + x * DvDx + y * DvDy), alpha = pixels[offset + 3];
                r += pixels[offset] * alpha; g += pixels[offset + 1] * alpha; b += pixels[offset + 2] * alpha; a += alpha;
            }
        }
        if (a == 0) return default;
        int count = CountX * CountY;
        return ((byte)((r + a / 2) / a), (byte)((g + a / 2) / a), (byte)((b + a / 2) / a), (byte)((a + count / 2) / count));
    }

    /// <summary>The first byte of the texel that holds a coordinate (wrapping, image rows downward).</summary>
    internal static int Offset(TextureMip level, double u, double v) => (Wrapped(v, level.Height) * level.Width + Wrapped(u, level.Width)) * 4;

    private static int Wrapped(double coordinate, int size) {
        if (size == 1) return 0;
        // For values immediately below zero, coordinate-floor(coordinate) can
        // round to exactly one. Preserve that side of the seam as the last
        // texel, while exact integer coordinates wrap to the first texel.
        int index = (int)Math.Floor((coordinate - Math.Floor(coordinate)) * size);
        return Math.Clamp(index, 0, size - 1);
    }

    /// <summary>One triangle of a face, for <see cref="TexelsFor"/>: how much each coordinate changes in a metre of it, and its area.</summary>
    internal readonly record struct Stretch(double U, double V, double Area);

    /// <summary>A triangle's <see cref="Stretch"/>, or null when it has no area or no usable coordinates.</summary>
    internal static Stretch? StretchOf(Vec3 a, Vec3 b, Vec3 c, TextureCoordinate ua, TextureCoordinate ub, TextureCoordinate uc) {
        Vec3 e1 = b - a, e2 = c - a;
        double length = e1.Length, along = length > 0 ? e1.Dot(e2) / length : 0, across = Math.Sqrt(Math.Max(0, e2.Dot(e2) - along * along));
        if (!(length > 1e-9) || !(across > 1e-9)) return null;
        double Slope(double d1, double d2) { double x = d1 / length, y = (d2 - along * x) / across; return Math.Sqrt(x * x + y * y); }
        double u = Slope(ub.U - ua.U, uc.U - ua.U), v = Slope(ub.V - ua.V, uc.V - ua.V);
        return double.IsFinite(u + v) ? new Stretch(u, v, length * across / 2) : null;
    }

    /// <summary>
    /// The texels a repeat of the picture needs along each axis for none to be larger than <paramref name="cell"/> metres on the face, as powers of two up to
    /// the largest picture there can be. The most stretched triangles are left out while together they are smaller than one cell, so a sliver does not ask
    /// for a whole picture; (1, 1) for a face that small. Sorts the list.
    /// </summary>
    internal static (int Width, int Height) TexelsFor(List<Stretch> triangles, double cell) {
        int Needed(Func<Stretch, double> slope) {
            triangles.Sort((a, b) => slope(a).CompareTo(slope(b)));
            double left = cell * cell;
            foreach (var triangle in triangles) {
                if (!(slope(triangle) > 1e-9)) continue; // the coordinate does not change: one texel shows all there is
                left -= triangle.Area;
                if (left > 0) continue;
                double texels = Math.Clamp((1 - Rounding) / (slope(triangle) * cell), 1, TextureMipBuilder.MaximumSourceAxis);
                return (int)BitOperations.RoundUpToPowerOf2((uint)Math.Ceiling(texels));
            }
            return 1;
        }
        return (Needed(t => t.U), Needed(t => t.V));
    }
}
