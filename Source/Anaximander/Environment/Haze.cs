using System;
using System.Threading;
using SkiaSharp;

namespace Anaximander.Eep;

/// <summary>
/// E3: aerial perspective for a map, seen by a nominal camera straight above every surface point. A pure function of the frame: for
/// a camera <see cref="NominalCameraHeight"/> metres above the point (or <c>max_y</c> when that is smaller, the viewer clamps the vertical
/// reach there) every pixel is blended toward the haze colour by the same factors, so the effect is one affine map per channel in linear
/// light, <c>out = in * a + b</c>.
/// <para>
/// From the viewer's legacy haze (Firestorm 26.5.0 <c>atmosphericsFuncs.glsl</c> <c>calcAtmosphericVars</c>, <c>atmosphericsF.glsl</c>
/// <c>atmosFragLighting</c>, described, not copied): with <c>combined = blue_density + haze_density</c> per channel and
/// <c>d</c> the camera distance, the transmittance is <c>atten = exp(-combined * density_multiplier * distance_multiplier * d)</c>;
/// the haze colour is <c>(blue_horizon * blue_weight * (cs + ambient') + haze_horizon * haze_weight * (cs * glow + ambient')) * (1 - atten)</c>
/// with <c>blue_weight = blue_density / combined</c>, <c>haze_weight = haze_density / combined</c>, <c>cs</c> the light body's colour after
/// the atmosphere times <c>1 - cloud_shadow</c> and <c>ambient'</c> the cloud-adjusted ambient (both from <see cref="SkyLight"/>), capped at 10;
/// the final colour is <c>surface * atten.r + srgb_to_linear(additive * 2)</c>. The shader scales the surface by the <i>red</i> transmittance
/// only (<c>light *= atten.r</c>), which keeps the surface's hue, while the haze colour is per channel. The glow term has no field in the
/// frame: an object lit from a vertical view has <c>pow(glow.x, glow.z) + 0.25</c> of the viewer's default glow (5, 0.001, -0.4799), times
/// the sun/moon glow factor (1 with the sun up, a quarter of the moon brightness at night, else 0).
/// </para>
/// <para>
/// <b>Calibration.</b> The viewer's final blend depends on its HDR and tonemapping settings, which a map cannot know, so the effect is
/// taken relative to the shipped default frame: <c>a = atten.r / atten.r(default)</c> and <c>b = haze colour - haze colour(default) * a</c>
/// in linear light. A frame whose haze equals the default's has <c>a = 1, b = 0</c> and the pass is skipped, so today's pixels (which carry
/// the default's own faint haze) are the identity; dense fog drives <c>a</c> to 0 and the pixel to the haze colour; thinner air than the default
/// slightly clears the picture. Emissive pixels are fogged too, as in the viewer; there is no per-surface input.
/// </para>
/// Immutable after construction.
/// </summary>
internal sealed class Haze {
    /// <summary>The overhead camera's nominal height above every surface point, metres. A constant, not configuration.</summary>
    internal const double NominalCameraHeight = 256;
    /// <summary>Viewer default glow: size (x) and focus (z) of the legacy <c>glow</c> value, and the minimum anti-solar term.</summary>
    internal const double GlowSize = 5, GlowFocus = -0.4799, GlowFloor = 0.25;
    /// <summary>The viewer's sanity clamp of the additive term.</summary>
    internal const double AdditiveCap = 10;

    private static readonly Lazy<(double Atten, Vec3 Color)> DefaultTerms = new(() => Terms(EnvironmentFrame.Default));

    private readonly byte[][] _table;

    /// <summary>The frame's red transmittance and linear haze colour for the nominal camera (before the calibration).</summary>
    internal static (double Atten, Vec3 Color) Terms(EnvironmentFrame frame) {
        var sky = new SkyLight(frame);
        double distance = Math.Min(NominalCameraHeight, frame.MaxY);
        double span = distance * frame.DensityMultiplier * frame.DistanceMultiplier;
        double Atten(double blue) => Math.Exp(-Math.Max(blue + frame.HazeDensity, 1e-6) * span);
        var atten = new Vec3(Atten(frame.BlueDensity.X), Atten(frame.BlueDensity.Y), Atten(frame.BlueDensity.Z));

        double glowFactor = frame.SunUp ? 1 : frame.MoonUp ? frame.MoonBrightness * 0.25 : 0;
        double glow = (Math.Pow(GlowSize, GlowFocus) + GlowFloor) * glowFactor;
        double Additive(double blueDensity, double blueHorizon, double ambient, double cs, double att) {
            double combined = Math.Max(blueDensity + frame.HazeDensity, 1e-6);
            double blueWeight = blueDensity / combined, hazeWeight = frame.HazeDensity / combined;
            double sum = blueHorizon * blueWeight * (cs + ambient) + frame.HazeHorizon * hazeWeight * (cs * glow + ambient);
            return Math.Min(sum * (1 - att), AdditiveCap);
        }
        double cloud = 1 - frame.CloudShadow;
        var body = sky.BodyColor * cloud;
        var additive = new Vec3(
            Additive(frame.BlueDensity.X, frame.BlueHorizon.X, sky.Ambient.X, body.X, atten.X),
            Additive(frame.BlueDensity.Y, frame.BlueHorizon.Y, sky.Ambient.Y, body.Y, atten.Y),
            Additive(frame.BlueDensity.Z, frame.BlueHorizon.Z, sky.Ambient.Z, body.Z, atten.Z));
        var color = additive.Map(a => WaterFog.SrgbToLinear(Math.Clamp(a * 2, 0, 1)));
        return (atten.X, color);
    }

    /// <summary>The calibrated map <c>out = in * Scale + Offset</c> (linear light, per channel).</summary>
    internal double Scale { get; }
    internal Vec3 Offset { get; }
    /// <summary>The frame's haze equals the default's within <see cref="EnvironmentFrame.ValueTolerance"/>: <see cref="Apply(SKColor)"/> is the identity.</summary>
    internal bool IsNeutral { get; }

    internal Haze(EnvironmentFrame frame) {
        var (atten, color) = Terms(frame);
        var (defaultAtten, defaultColor) = DefaultTerms.Value;
        Scale = atten / Math.Max(defaultAtten, 1e-12);
        Offset = color - defaultColor * Scale;
        const double e = EnvironmentFrame.ValueTolerance;
        IsNeutral = Math.Abs(Scale - 1) <= e && Math.Abs(Offset.X) <= e && Math.Abs(Offset.Y) <= e && Math.Abs(Offset.Z) <= e;
        _table = new byte[3][];
        if (IsNeutral) return;
        for (int channel = 0; channel < 3; ++channel) {
            double offset = channel == 0 ? Offset.X : channel == 1 ? Offset.Y : Offset.Z;
            var row = new byte[256];
            for (int value = 0; value < 256; ++value) {
                double linear = Math.Clamp(WaterFog.SrgbToLinear(value / 255d) * Scale + offset, 0, 1);
                row[value] = (byte)Math.Round(Math.Clamp(WaterFog.LinearToSrgb(linear), 0, 1) * 255, MidpointRounding.AwayFromZero);
            }
            _table[channel] = row;
        }
    }

    internal SKColor Apply(SKColor color) => IsNeutral ? color
        : new SKColor(_table[0][color.Red], _table[1][color.Green], _table[2][color.Blue], color.Alpha);

    /// <summary>Applies the haze to every pixel of an opaque map tile in place.</summary>
    internal void Apply(SKBitmap bitmap, CancellationToken cancellationToken = default) {
        if (IsNeutral) return;
        for (int y = 0; y < bitmap.Height; ++y) {
            cancellationToken.ThrowIfCancellationRequested();
            for (int x = 0; x < bitmap.Width; ++x) bitmap.SetPixel(x, y, Apply(bitmap.GetPixel(x, y)));
        }
    }
}
