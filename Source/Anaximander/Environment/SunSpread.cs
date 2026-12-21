using System;

namespace Anaximander.Eep;

/// <summary>
/// The sun's directions under water as the waves spread them (ADR 0087): a fixed set of <see cref="Rays"/> refracted
/// directions, stratified over the distribution of the surface's slope, so a shadow's visibility under water is the share of rays that reach the sun.
/// Underwater, a shadow edge is soft because the waves tilt the surface that bends the sun: each point sees the sun through a surface of all the
/// slopes the waves have, and the baked light is the time average over them (the page's water is static, so its time average is its spatial one).
/// <list type="bullet">
/// <item><b>The distribution</b> is the waves as the surface shows them: the page's three layers of the code-made normal map (a tileable field,
/// <see cref="WaveSlopes"/>) combined as <see cref="WaterSurface.Combine"/> and leaned by the receiver's frame's <see cref="WaterValues.Lean"/>, at their
/// full slope (the slope the sky's reflection reads, not the refraction's half or the glint's cut). The three layers are independent samples of one
/// map, so the combined slope is a zero-mean Gaussian whose covariance is the map's, scaled by the layers' weights, the lean and the mean height of
/// the normal. It is derived from the code-made map alone: no region texture and no artist value is read.</item>
/// <item><b>The strata.</b> Radii at the midpoint quantiles of the Gaussian's radial distribution, one per antipodal pair of rays (so the mean slope is
/// exactly zero), at angles spaced by the golden ratio so that every direction across the shadow's edge is covered; then whitened so that the set's
/// second moments equal the distribution's, exactly. No random source: the same bytes on every run, at any parallelism.</item>
/// <item><b>The ray.</b> For a slope, the surface normal is tilted and the sun's air direction refracted at it (Snell's law, <see cref="WaterView.Refract"/>);
/// the ray goes along that direction up to the plane of the flat water top, then on along the air direction, as <see cref="Underwater"/>'s bent ray.
/// The beam's factor and the legs' dimming are the flat surface's (they are means).</item>
/// </list>
/// A frame whose lean is zero has no spread: every direction is the flat refracted one and every visibility is 0 or 1, as before ADR 0087.
/// </summary>
internal sealed class SunSpread {
    /// <summary>The rays of a spread (ADR 0087's N; the fallback is 4).</summary>
    internal const int Rays = 8;

    private readonly Vec3[] _directions;
    private readonly (double X, double Y)[] _slopes;

    private SunSpread(Vec3[] directions, (double X, double Y)[] slopes) { _directions = directions; _slopes = slopes; }

    /// <summary>The number of rays.</summary>
    internal int Count => _directions.Length;

    /// <summary>The unit direction toward the sun under water of ray <paramref name="index"/> (modulo the count): its z is positive.</summary>
    internal Vec3 this[int index] => _directions[((index % _directions.Length) + _directions.Length) % _directions.Length];

    /// <summary>The surface slopes (east, north) the rays stand for, leaned: their mean is zero and their covariance is the distribution's.</summary>
    internal ReadOnlySpan<(double X, double Y)> Slopes => _slopes;

    /// <summary>The spread of a frame's water for the air direction <paramref name="toLight"/>, or null when there is no sun to bend (the light body is
    /// not up). The lean is the frame's, exactly as <see cref="WaterLook.Exact"/> derives it.</summary>
    internal static SunSpread For(EnvironmentFrame frame, Vec3 toLight, int rays = Rays) {
        var waves = frame.WaterWaves;
        double z = Math.Max(waves.NormalScale.Z, WaterLook.MinScaleZ);
        return For(toLight, waves.NormalScale.X / (2 * z), waves.NormalScale.Y / (2 * z), rays);
    }

    /// <summary>The spread for a lean (the leaned normal's scale per axis) from the code-made map's slopes.</summary>
    internal static SunSpread For(Vec3 toLight, double leanX, double leanY, int rays = Rays) => For(toLight, leanX, leanY, WaveSlopes.CodeMade, rays);

    /// <summary>The spread for a lean from the statistics of a normal map (tests give their own).</summary>
    internal static SunSpread For(Vec3 toLight, double leanX, double leanY, WaveSlopes waves, int rays = Rays) {
        if (Underwater.Refract(toLight) is not { } flat || rays < 1) return null;
        var slopes = Stratified(leanX, leanY, waves, rays);
        var directions = new Vec3[slopes.Length];
        var unit = toLight * (1 / toLight.Length);
        for (int i = 0; i < directions.Length; ++i) {
            var (sx, sy) = slopes[i];
            directions[i] = sx == 0 && sy == 0 ? flat.Direction : Bend(unit, sx, sy) ?? flat.Direction;
        }
        return new SunSpread(directions, slopes);
    }

    /// <summary>The air direction <paramref name="toLight"/> (unit) refracted at a surface of slope (<paramref name="sx"/>, <paramref name="sy"/>): the unit
    /// direction toward the sun under water, or null when the tilted surface does not let it through (the flat one's is then used).</summary>
    internal static Vec3? Bend(Vec3 toLight, double sx, double sy) {
        double length = Math.Sqrt(sx * sx + sy * sy + 1);
        var normal = new Vec3(sx / length, sy / length, 1 / length);
        var travelling = WaterView.Refract(toLight * -1, normal);
        if (!(travelling.Z < 0) || !travelling.IsFinite) return null;
        return travelling.Normalized() * -1;
    }

    /// <summary>
    /// The <paramref name="rays"/> stratified slopes of a surface leaned by (<paramref name="leanX"/>, <paramref name="leanY"/>) (see the class): the
    /// antipodal pairs' radii at the midpoint quantiles of the Gaussian, golden-ratio angles, whitened to the distribution's covariance. An odd count
    /// adds the flat slope. All zero when the distribution has no spread.
    /// </summary>
    internal static (double X, double Y)[] Stratified(double leanX, double leanY, WaveSlopes waves, int rays = Rays) {
        var result = new (double X, double Y)[rays];
        int pairs = rays / 2;
        if (pairs == 0) return result;
        // The leaned slope's covariance: the three layers' weights squared, the lean on each axis, the normal's mean height.
        double weight = LayerVariance / (waves.MeanZ * waves.MeanZ);
        double sxx = weight * leanX * leanX * waves.VarianceX, syy = weight * leanY * leanY * waves.VarianceY, sxy = weight * leanX * leanY * waves.Covariance;
        if (!double.IsFinite(sxx) || !double.IsFinite(syy) || !double.IsFinite(sxy) || !(sxx > 0 || syy > 0)) return result;
        // The standardized set.
        var z = new (double X, double Y)[2 * pairs];
        double quantiles = 0;
        var radius = new double[pairs];
        for (int k = 0; k < pairs; ++k) { radius[k] = -2 * Math.Log(1 - (k + 0.5) / pairs); quantiles += radius[k]; }
        double scale = Math.Sqrt(2 * pairs / quantiles);
        for (int k = 0; k < pairs; ++k) {
            double r = scale * Math.Sqrt(radius[k]);
            double angle = Math.PI * (0.1 + k * GoldenConjugate - Math.Floor(0.1 + k * GoldenConjugate));
            z[2 * k] = (r * Math.Cos(angle), r * Math.Sin(angle));
            z[2 * k + 1] = (-z[2 * k].X, -z[2 * k].Y);
        }
        // Whiten: the set's second moments to the identity (Cholesky of its covariance, inverted), when it has two dimensions.
        double mxx = 0, myy = 0, mxy = 0;
        foreach (var (x, y) in z) { mxx += x * x; myy += y * y; mxy += x * y; }
        mxx /= z.Length; myy /= z.Length; mxy /= z.Length;
        double a = Math.Sqrt(mxx), b = a > 0 ? mxy / a : 0, d2 = myy - b * b;
        if (a > 1e-9 && d2 > 1e-9) {
            double c = Math.Sqrt(d2);
            for (int i = 0; i < z.Length; ++i) {
                double u = z[i].X / a;
                z[i] = (u, (z[i].Y - b * u) / c);
            }
        }
        // Leaned slopes: the Cholesky factor of the slope covariance on the whitened set.
        double fa = Math.Sqrt(sxx), fb = fa > 0 ? sxy / fa : 0, fc = Math.Sqrt(Math.Max(syy - fb * fb, 0));
        for (int i = 0; i < z.Length; ++i) result[i] = (fa * z[i].X, fb * z[i].X + fc * z[i].Y);
        return result;
    }

    /// <summary>The golden ratio's fractional part.</summary>
    private const double GoldenConjugate = 0.6180339887498949;

    /// <summary>The weights squared of <see cref="WaterSurface.Combine"/>'s three layers, <c>(1/2)² + (0.4/2)² + (0.6/2)²</c>.</summary>
    internal const double LayerVariance = 0.25 + 0.04 + 0.09;
}

/// <summary>
/// The slope statistics of the page's code-made water normal map (<see cref="Anaximander.Tiles3D.WaterNormalTexture"/>): the variance of its normal's
/// two horizontal components, their covariance and the mean height component, read from its 8-bit RGB as the page decodes it (<c>byte / 255 * 2 - 1</c>).
/// </summary>
internal sealed record WaveSlopes(double VarianceX, double VarianceY, double Covariance, double MeanZ) {
    /// <summary>The code-made map's.</summary>
    internal static WaveSlopes CodeMade => _codeMade.Value;
    private static readonly Lazy<WaveSlopes> _codeMade = new(() => Of(Anaximander.Tiles3D.WaterNormalTexture.Rgb()));

    /// <summary>
    /// A fingerprint of the code-made map the softening reads (ADR 0087): a SHA-256 of its bytes, in the wet regions' keys, so a change to the map
    /// (and so to the spread of every wet region's shadows) re-bakes them. Derived from the code-made map alone; no region data.
    /// </summary>
    internal static string CodeMadeFingerprint => _fingerprint.Value;
    private static readonly Lazy<string> _fingerprint = new(() =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Anaximander.Tiles3D.WaterNormalTexture.Rgb())));

    /// <summary>The statistics of an RGB normal map (three bytes a texel).</summary>
    internal static WaveSlopes Of(byte[] rgb) {
        int count = rgb.Length / 3;
        if (count == 0) return new WaveSlopes(0, 0, 0, 1);
        double mx = 0, my = 0, mz = 0;
        for (int i = 0; i < count; ++i) { mx += rgb[3 * i] / 255d * 2 - 1; my += rgb[3 * i + 1] / 255d * 2 - 1; mz += rgb[3 * i + 2] / 255d * 2 - 1; }
        mx /= count; my /= count; mz /= count;
        double vx = 0, vy = 0, c = 0;
        for (int i = 0; i < count; ++i) {
            double x = rgb[3 * i] / 255d * 2 - 1 - mx, y = rgb[3 * i + 1] / 255d * 2 - 1 - my;
            vx += x * x; vy += y * y; c += x * y;
        }
        return new WaveSlopes(vx / count, vy / count, c / count, mz > 0 ? mz : 1);
    }
}
