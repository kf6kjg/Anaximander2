using System;
using System.Threading;
using System.Threading.Tasks;

namespace Anaximander.Eep;

/// <summary>
/// The split-sum table <c>(A, B)</c> of the PBR image-based light (ADR 0083 amendment): the scale and bias to <c>F0</c> in
/// <c>radiance * (F0 * A + B)</c>. Our own integration of the definition the viewer integrates at start-up (Firestorm <c>f73fec741f</c>,
/// <c>class1/deferred/genbrdflutF.glsl</c> 56-141, <c>pipeline.cpp</c> 1675; read, not copied), computed once at first use and never shipped:
/// <list type="bullet">
/// <item><b>Layout.</b> 512 x 512 texels; texel <c>(i, j)</c> holds the integral at <c>n.v = (i + 0.5) / 512</c> and perceptual roughness
/// <c>1 - (j + 0.5) / 512</c>: the second axis is the gloss. It is read bilinearly (the render target's filter; its mirrored-repeat
/// addressing reads the edge texel within 0..1, which is a clamp) at <c>(n.v, 1 - roughness)</c> (<c>deferredUtil.glsl</c> 369-372, 387).</item>
/// <item><b>Integral.</b> 1024 Hammersley points <c>(i / 1024, radical inverse of i)</c>, each mapped to a GGX half vector with
/// <c>alpha = roughness^2</c> about the normal in the generator's tangent frame (for the normal +z: tangent (0, -1, 0), bitangent (1, 0, 0));
/// the view is <c>(sqrt(1 - n.v^2), 0, n.v)</c>, the light its reflection about the half vector. A sample with <c>n.l &gt; 0</c> adds
/// <c>(1 - Fc) Gv</c> to A and <c>Fc Gv</c> to B, with <c>Fc = (1 - v.h)^5</c>, <c>Gv = G v.h / (n.h n.v)</c> and Smith-Schlick
/// <c>G</c> with <c>k = roughness^2 / 2 = alpha / 2</c>. The sums are divided by 1024.</item>
/// <item><b>Not modelled.</b> The generator adds a constant <c>0.1 random(n.xz)</c> to every sample's azimuth, a hash whose value depends
/// on the GPU's <c>sin</c>; this table uses 0 (the effect of a phase up to 0.1 is measured in the tests). The viewer stores the table as
/// 16-bit floats (a relative rounding of at most 2^-11); this one keeps doubles.</item>
/// </list>
/// Immutable once built; safe to share across threads.
/// </summary>
internal static class PbrBrdfTable {
    internal const int Size = 512, Samples = 1024;

    private static readonly Lazy<double[]> Table = new(Build, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The bilinear lookup at <paramref name="nDotV"/> and perceptual <paramref name="roughness"/>, each clamped to 0..1.</summary>
    internal static (double A, double B) Lookup(double nDotV, double roughness) {
        var table = Table.Value;
        double s = Clamp01(nDotV), t = 1 - Clamp01(roughness);
        double x = Math.Clamp(s * Size - 0.5, 0, Size - 1), y = Math.Clamp(t * Size - 0.5, 0, Size - 1);
        int x0 = Math.Min((int)x, Size - 2), y0 = Math.Min((int)y, Size - 2);
        double fx = x - x0, fy = y - y0;
        int a = (y0 * Size + x0) * 2, b = a + 2, c = a + Size * 2, d = c + 2;
        double w00 = (1 - fx) * (1 - fy), w10 = fx * (1 - fy), w01 = (1 - fx) * fy, w11 = fx * fy;
        return (table[a] * w00 + table[b] * w10 + table[c] * w01 + table[d] * w11,
            table[a + 1] * w00 + table[b + 1] * w10 + table[c + 1] * w01 + table[d + 1] * w11);
    }

    /// <summary>The stored texel <c>(i, j)</c>: <c>n.v = (i + 0.5) / 512</c>, gloss <c>(j + 0.5) / 512</c>.</summary>
    internal static (double A, double B) Texel(int i, int j) {
        var table = Table.Value;
        int index = (j * Size + i) * 2;
        return (table[index], table[index + 1]);
    }

    private static double Clamp01(double value) => double.IsNaN(value) ? 0 : Math.Clamp(value, 0, 1);

    /// <summary>The radical inverse of <paramref name="i"/> in base 2 (the second Hammersley coordinate).</summary>
    internal static double RadicalInverse(uint i) {
        uint bits = (i << 16) | (i >> 16);
        bits = ((bits & 0x55555555u) << 1) | ((bits & 0xAAAAAAAAu) >> 1);
        bits = ((bits & 0x33333333u) << 2) | ((bits & 0xCCCCCCCCu) >> 2);
        bits = ((bits & 0x0F0F0F0Fu) << 4) | ((bits & 0xF0F0F0F0u) >> 4);
        bits = ((bits & 0x00FF00FFu) << 8) | ((bits & 0xFF00FF00u) >> 8);
        return bits * 2.3283064365386963e-10;
    }

    /// <summary>
    /// The integral at one point, by the definition above; <paramref name="phase"/> is the constant added to every sample's azimuth (0 in the
    /// table).
    /// </summary>
    internal static (double A, double B) Integrate(double nDotV, double roughness, double phase = 0) {
        double a = 0, b = 0;
        double alpha = roughness * roughness, alpha2 = alpha * alpha, k = alpha / 2;
        double sx = Math.Sqrt(Math.Max(0, 1 - nDotV * nDotV));
        for (uint i = 0; i < Samples; ++i) {
            var (cosTheta, sinSin) = HalfVector(i, alpha2, phase);
            Accumulate(nDotV, sx, k, cosTheta, sinSin, ref a, ref b);
        }
        return (a / Samples, b / Samples);
    }

    /// <summary>A sample's half vector: <c>cos theta</c> and its view-plane component <c>sin theta sin phi</c> (the generator's tangent frame
    /// puts <c>sin theta sin phi</c> on +x).</summary>
    private static (double CosTheta, double ViewPlane) HalfVector(uint i, double alpha2, double phase) {
        double xi1 = (double)i / Samples, xi2 = RadicalInverse(i);
        double phi = 2 * Math.PI * xi1 + phase;
        double cosTheta = Math.Sqrt((1 - xi2) / (1 + (alpha2 - 1) * xi2));
        double sinTheta = Math.Sqrt(Math.Max(0, 1 - cosTheta * cosTheta));
        return (cosTheta, sinTheta * Math.Sin(phi));
    }

    private static void Accumulate(double nDotV, double sx, double k, double cosTheta, double viewPlane, ref double a, ref double b) {
        double vDotH = Math.Max(sx * viewPlane + nDotV * cosTheta, 0);
        double nDotL = 2 * vDotH * cosTheta - nDotV;
        if (!(nDotL > 0)) return;
        double nDotH = Math.Max(cosTheta, 0), nv = Math.Max(nDotV, 0);
        double g = nDotL / (nDotL * (1 - k) + k) * (nv / (nv * (1 - k) + k));
        double gVis = g * vDotH / (nDotH * nv);
        double m = 1 - vDotH, m2 = m * m, fc = m2 * m2 * m;
        a += (1 - fc) * gVis;
        b += fc * gVis;
    }

    private static double[] Build() {
        var table = new double[Size * Size * 2];
        Parallel.For(0, Size, j => {
            double roughness = 1 - (j + 0.5) / Size;
            double alpha = roughness * roughness, alpha2 = alpha * alpha, k = alpha / 2;
            var cosTheta = new double[Samples];
            var viewPlane = new double[Samples];
            for (uint s = 0; s < Samples; ++s) (cosTheta[s], viewPlane[s]) = HalfVector(s, alpha2, 0);
            for (int i = 0; i < Size; ++i) {
                double nDotV = (i + 0.5) / Size, sx = Math.Sqrt(1 - nDotV * nDotV);
                double a = 0, b = 0;
                for (int s = 0; s < Samples; ++s) Accumulate(nDotV, sx, k, cosTheta[s], viewPlane[s], ref a, ref b);
                int index = (j * Size + i) * 2;
                table[index] = a / Samples;
                table[index + 1] = b / Samples;
            }
        });
        return table;
    }
}
