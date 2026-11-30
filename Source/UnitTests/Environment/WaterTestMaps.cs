using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using CoreJ2K.Skia;
using InWorldz.Data.Assets.Stratus;
using SkiaSharp;
using UnitTests.Plants;

namespace UnitTests.Eep;

/// <summary>
/// Synthetic water normal maps for E7 tests (ADR 0050). Written for these tests from a sum of sine waves with whole numbers of periods across the
/// picture, so they wrap; no viewer or Halcyon picture is used. The normal is <c>(-dh/du, -dh/dt, 1)</c> normalised (t up the picture, as the shader
/// reads it), stored as <c>round((n + 1) * 127.5)</c>, scaled to a chosen root-mean-square slope.
/// </summary>
internal static class WaterTestMaps {
    /// <summary>(cycles across u, cycles across t, amplitude, phase) of each wave.</summary>
    private static readonly (int U, int T, double A, double P)[] Waves = {
        (1, 0, 1.0, 0.3), (0, 1, 0.9, 1.1), (2, 1, 0.5, 2.0), (1, -2, 0.45, 0.7), (3, 2, 0.25, 4.0), (4, -1, 0.2, 5.5), (5, 3, 0.12, 1.9),
    };

    /// <summary>RGB bytes, rows from the top of the picture, of a size x size map whose slopes have the given root-mean-square.</summary>
    internal static byte[] RippleRgb(int size = 32, double rmsSlope = 0.15) {
        var slopes = new (double Du, double Dt)[size * size];
        double sum = 0;
        for (int row = 0; row < size; ++row)
            for (int column = 0; column < size; ++column) {
                double u = (column + 0.5) / size, t = 1 - (row + 0.5) / size, du = 0, dt = 0;
                foreach (var w in Waves) {
                    double c = Math.Cos(2 * Math.PI * (w.U * u + w.T * t) + w.P) * w.A * 2 * Math.PI;
                    du += c * w.U; dt += c * w.T;
                }
                slopes[row * size + column] = (du, dt);
                sum += du * du + dt * dt;
            }
        double scale = rmsSlope / Math.Sqrt(sum / (size * size));
        var rgb = new byte[size * size * 3];
        for (int i = 0; i < size * size; ++i) {
            var n = new Vec3(-slopes[i].Du * scale, -slopes[i].Dt * scale, 1).Normalized();
            rgb[i * 3] = Byte(n.X); rgb[i * 3 + 1] = Byte(n.Y); rgb[i * 3 + 2] = Byte(n.Z);
        }
        return rgb;
    }

    private static byte Byte(double v) => (byte)Math.Clamp(Math.Round((v + 1) * 127.5), 0, 255);

    internal static WaterNormalMap Ripples(int size = 32, double rmsSlope = 0.15) => WaterNormalMap.FromRgb(size, size, RippleRgb(size, rmsSlope));

    /// <summary>The ripple map as a lossless JPEG2000 codestream asset of the given id.</summary>
    internal static StratusAsset Asset(Guid id, int size = 32, double rmsSlope = 0.15) {
        byte[] rgb = RippleRgb(size, rmsSlope);
        using var bitmap = new SKBitmap(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        for (int y = 0; y < size; ++y)
            for (int x = 0; x < size; ++x) {
                int i = (y * size + x) * 3;
                bitmap.SetPixel(x, y, new SKColor(rgb[i], rgb[i + 1], rgb[i + 2], 255));
            }
        return new StratusAsset { Id = id, Type = 0, Name = "synthetic water normal map", Data = PlantFixtures.Codestream(bitmap.EncodeToJ2KLossless()) };
    }

    private static readonly Lazy<StratusAsset> HalcyonAsset = new(() => Asset(WaterWaves.HalcyonNormalMap));

    /// <summary>A texture cache that serves the ripple map under Halcyon's default normal map id and nothing else (every other id is missing).</summary>
    internal static TextureCache Cache(List<Guid> requested = null) => new((id, _) => {
        if (requested != null) lock (requested) requested.Add(id);
        return Task.FromResult(id == WaterWaves.HalcyonNormalMap ? HalcyonAsset.Value : null);
    });
}
