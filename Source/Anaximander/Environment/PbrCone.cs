using System;
using System.Threading;
using System.Threading.Tasks;

namespace Anaximander.Eep;

/// <summary>
/// The punctual specular averaged over a cone of view directions (2026-12-19; ADR 0083, amended).
/// <para>
/// <b>Why.</b> The 2D map lights every fragment as seen straight down, so at a high sun every flat metal face sits in the sun's specular glint
/// (rough gold read cream, blue metal near white). A perspective camera sees that glint only near its nadir. The owner chose to average the
/// punctual specular (the sun and the local lights) over a cone of view directions about the mode's view (straight down in 2D, head-on in 3D,
/// straight down in the sprites' yaw-averaged mode). The image-based (sky) term keeps its single view.
/// </para>
/// <para>
/// <b>The cone.</b> Half-angle <see cref="ConeHalfAngle"/> of the perceptual roughness (2026-12-19): <see cref="HalfAngleDegrees"/>
/// (60) at roughness <see cref="FullConeRoughness"/> (0.5) and above, shrinking in proportion to the roughness below it, to no cone for a perfect
/// mirror. A smooth face's glint is seen only from the narrow range of views that catches the sun's mirror image, so averaging it over 60 degrees
/// turned the F3 mirror near white where the viewer shows it sky blue; a rough face's wide lobe is what most views see. View directions are
/// uniform in solid angle. The cone is a constant of the material, so it costs nothing per pixel. The first suggestion was 30 degrees; at 30
/// the sun (17 degrees off the vertical at the dev grid's midday) still lies inside the cone, so the average keeps the glint (rough gold
/// (255, 218, 143), blue metal (172, 252, 255), the mirror white) and the cone's purpose is lost. 60 degrees gives (219, 177, 127) and
/// (114, 174, 234), and little changes beyond (the whole hemisphere: (192, 159, 121) and (94, 149, 218)). The exact quantity is
/// <c>mean over v in the cone of F(v.h) G(n.l, n.v) D(n.h) / (4 n.l n.v)</c> with the viewer's <c>pbrPunctual</c> terms, <c>h = (l + v)/|l + v|</c>.
/// </para>
/// <para>
/// <b>The approximation.</b> A closed form was tried first and does not meet the 2/255 bar over roughness 0.1 to 1 and sun heights 10 to 80
/// degrees. Tilting the view by <c>phi</c> tilts the half vector by about <c>phi/2</c>, so the cone acts as extra normal variance, folded into the
/// GGX lobe (Toksvig): <c>alpha'^2 = alpha^2 + c tan^2(thetaC / 2)</c>, with <c>c = </c><see cref="WideningFactor"/> fitted over random tilted
/// normals (mean 16/255 at 60 degrees, worst case far larger). The cone's edge is the trouble: for a narrow lobe the average is the unit step "the mirror
/// direction lies inside the cone" smoothed by the lobe, which no widened GGX has. The map therefore uses two parts, blended by the tilt of the
/// normal from the view <c>tau</c>:
/// </para>
/// <list type="bullet">
/// <item><b><c>tau</c> up to <see cref="TableTiltDegrees"/>:</b> a precomputed table of the exact cone average for the normal along the view (every
/// 3D texel, every flat roof in 2D, every flat roof's local lights), indexed by perceptual roughness (76 rows, logarithmic from the 8/255 floor to 1, each row with its own cone) and
/// the angle between the normal and the light (181 columns, half a degree). The Fresnel term is exactly separable, so two tables <c>A</c> and
/// <c>B</c> give <c>spec = F0 A + (r90 - F0) B</c>. Rows are built by our own quadrature at first use (like <see cref="PbrBrdfTable"/>), never shipped.
/// Roughness below the floor is the floor row blended toward the single view by roughness over the floor (<c>pbrPunctual</c> floors the roughness; the cone is zero at roughness 0)</item>
/// <item><b><c>tau</c> from <see cref="ToksvigTiltDegrees"/>:</b> the widened lobe (the closed form above), for a tilted normal, a sphere, a normal
/// map's perturbation or a sprite's turned normal.</item>
/// <item>Between, a smoothstep of <c>tau</c> mixes the two, so a curved surface has no seam.</item>
/// </list>
/// Immutable once built; safe to share across threads.
/// </summary>
internal static class PbrCone {
    /// <summary>The cone's largest half-angle, reached at <see cref="FullConeRoughness"/> and above: view directions within it of the mode's view are averaged.</summary>
    internal const double HalfAngleDegrees = 60;
    internal static readonly double HalfAngle = HalfAngleDegrees * Math.PI / 180;
    /// <summary>The perceptual roughness from which the cone is full; below it the half-angle is <c>HalfAngleDegrees * roughness / FullConeRoughness</c>
    /// (linear, the owner's suggestion, with no reason found for a smoother curve).</summary>
    internal const double FullConeRoughness = 0.5;
    /// <summary>The Toksvig constant <c>c</c>; the least mean error over random tilted normals at the full cone, roughness 0.1 to 1 and sun heights 10 to 80 degrees (not refitted for the smaller cones, whose widening is smaller still).</summary>
    internal const double WideningFactor = 0.2;

    /// <summary>The cone's half-angle in radians at perceptual <paramref name="roughness"/>: 0 for a perfect mirror, <see cref="HalfAngle"/> from <see cref="FullConeRoughness"/>.</summary>
    internal static double ConeHalfAngle(double roughness) => HalfAngle * Math.Clamp(roughness / FullConeRoughness, 0, 1);

    /// <summary>The widening added to <c>alpha^2</c> (the GGX <c>alpha</c> is the perceptual roughness squared) at <paramref name="roughness"/>: <c>c tan^2(thetaC / 2)</c>, zero without a cone.</summary>
    internal static double WideningAt(double roughness) => WideningFactor * Math.Pow(Math.Tan(ConeHalfAngle(roughness) / 2), 2);
    /// <summary>The normal's tilt from the view up to which the table alone is used, and from which the widened lobe alone is.</summary>
    internal const double TableTiltDegrees = 3, ToksvigTiltDegrees = 15;

    /// <summary>The table's rows: perceptual roughness from <see cref="MinRoughness"/> to 1, logarithmic (<see cref="RowRoughness"/>), and its columns: <c>n.l</c> angles in half degrees.
    /// Each row is averaged over its own cone (<see cref="ConeHalfAngle"/>). The first row is the roughness floor of <c>pbrPunctual</c> (8/255).</summary>
    internal const int Rows = 76, Columns = 181;
    internal const double MinRoughness = 8.0 / 255.0, ColumnStepDegrees = 0.5;
    private const double MinCosine = 0.001;

    private static readonly Lazy<double[]> Table = new(Build, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The cone average of <c>G D / (4 n.l n.v)</c> (A) and of the same times <c>(1 - v.h)^5</c> (B), for the normal along the view, by
    /// bilinear lookup at perceptual <paramref name="roughness"/> and the angle <paramref name="thetaNl"/> (radians) between normal and light.</summary>
    internal static (double A, double B) Lookup(double roughness, double thetaNl) {
        var table = Table.Value;
        double row = Math.Clamp(Math.Log(Math.Max(roughness, MinRoughness) / MinRoughness) / Math.Log(1 / MinRoughness) * (Rows - 1), 0, Rows - 1);
        double column = Math.Clamp(thetaNl * 180 / Math.PI / ColumnStepDegrees, 0, Columns - 1);
        int r0 = Math.Min((int)row, Rows - 2), c0 = Math.Min((int)column, Columns - 2);
        double fr = row - r0, fc = column - c0;
        int a = (r0 * Columns + c0) * 2, b = a + 2, c = a + Columns * 2, d = c + 2;
        double w00 = (1 - fr) * (1 - fc), w01 = (1 - fr) * fc, w10 = fr * (1 - fc), w11 = fr * fc;
        return (table[a] * w00 + table[b] * w01 + table[c] * w10 + table[d] * w11,
            table[a + 1] * w00 + table[b + 1] * w01 + table[c + 1] * w10 + table[d + 1] * w11);
    }

    /// <summary>The weight of the widened lobe (0 table, 1 widened) for a normal tilted by <paramref name="tilt"/> radians from the view.</summary>
    internal static double ToksvigWeight(double tilt) {
        double t = Math.Clamp((tilt * 180 / Math.PI - TableTiltDegrees) / (ToksvigTiltDegrees - TableTiltDegrees), 0, 1);
        return t * t * (3 - 2 * t);
    }

    internal static double RowRoughness(int row) => MinRoughness * Math.Pow(1 / MinRoughness, row / (double)(Rows - 1));

    /// <summary>
    /// The exact quantities of one table cell by quadrature: the normal +z is the view, the light is at <paramref name="thetaNl"/> from it, and the
    /// cone is sampled in rings of polar angle (midpoints) with an azimuth count that keeps the arc spacing at the ring spacing, finer for a
    /// narrow lobe. The light lies in the xz plane, so the azimuth runs over half a turn and is doubled. The cone is the roughness's own
    /// (<see cref="ConeHalfAngle"/>) unless <paramref name="halfAngle"/> says otherwise.
    /// </summary>
    internal static (double A, double B) Integrate(double roughness, double thetaNl, double halfAngle = -1) {
        if (halfAngle < 0) halfAngle = ConeHalfAngle(roughness);
        double alpha = roughness * roughness, alpha2 = alpha * alpha;
        double nl = Math.Clamp(Math.Cos(thetaNl), MinCosine, 1);
        var l = new Vec3(Math.Sin(thetaNl), 0, Math.Cos(thetaNl));
        int rings = (int)Math.Clamp(Math.Ceiling(halfAngle / (0.5 * alpha)), 24, 192);
        double step = halfAngle / rings, sumA = 0, sumB = 0;
        for (int i = 0; i < rings; ++i) {
            double phi = (i + 0.5) * step, sinPhi = Math.Sin(phi), cosPhi = Math.Cos(phi);
            int azimuths = Math.Max(8, (int)Math.Ceiling(Math.PI * sinPhi / step));
            double ringA = 0, ringB = 0;
            for (int j = 0; j < azimuths; ++j) {
                double psi = Math.PI * (j + 0.5) / azimuths;
                var v = new Vec3(sinPhi * Math.Cos(psi), sinPhi * Math.Sin(psi), cosPhi);
                var h = l + v;
                h *= 1 / h.Length;
                double nv = Math.Clamp(cosPhi, MinCosine, 1), nh = Math.Clamp(h.Z, 0, 1), vh = Math.Clamp(v.Dot(h), 0, 1);
                double g = 2 * nl / (nl + Math.Sqrt(alpha2 + (1 - alpha2) * nl * nl)) * (2 * nv / (nv + Math.Sqrt(alpha2 + (1 - alpha2) * nv * nv)));
                double denominator = (nh * alpha2 - nh) * nh + 1;
                double value = g * (alpha2 / (Math.PI * denominator * denominator)) / (4 * nl * nv);
                double m = Math.Clamp(1 - vh, 0, 1), schlick = m * m * m * m * m;
                ringA += value;
                ringB += value * schlick;
            }
            double weight = sinPhi * step * 2 * Math.PI / azimuths;
            sumA += ringA * weight;
            sumB += ringB * weight;
        }
        double solidAngle = 2 * Math.PI * (1 - Math.Cos(halfAngle));
        return (sumA / solidAngle, sumB / solidAngle);
    }

    private static double[] Build() {
        var table = new double[Rows * Columns * 2];
        Parallel.For(0, Rows * Columns, cell => {
            int row = cell / Columns, column = cell % Columns;
            var (a, b) = Integrate(RowRoughness(row), column * ColumnStepDegrees * Math.PI / 180);
            table[cell * 2] = a;
            table[cell * 2 + 1] = b;
        });
        return table;
    }
}
