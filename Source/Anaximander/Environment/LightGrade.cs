using System;
using SkiaSharp;

namespace Anaximander.Eep;

/// <summary>
/// E2: what lights a surface in a frame. A pure function of the frame, written so that a browser shader can implement the same
/// arithmetic and the server render stays its reference (Brief 04 "Following the day cycle"). Linear light throughout.
/// <para>
/// Irradiance on a surface with unit normal <c>n</c> is <c>ambient + direct * max(n . L, 0)</c> per channel, where <c>L</c> is the frame's
/// light direction (sun if up, else moon if up, else straight down; ADR 0033). From the viewer (Firestorm 26.5.0
/// <c>llsettingssky.cpp</c> <c>calculateLightSettings</c> and <c>atmosphericsFuncs.glsl</c> <c>calcAtmosphericVars</c>, read, not copied):
/// the ambient is <c>ambient + (1 - ambient) * cloud_shadow * 0.5</c>; the direct light is the sunlight colour attenuated by
/// <c>exp(-light_atten / L.z)</c> with <c>light_atten = (blue_density + 0.25 * haze_density) * density_multiplier * max_y</c> per channel
/// (a low sun is dim and red); at night the moon replaces the sun, scaled by <c>moon_brightness</c> (0.001 while the moon is down),
/// and nothing lights a surface from a body at or below the horizon. The cloud shadow does not dim direct light on surfaces in the
/// viewer, only the haze, so it does not here either.
/// </para>
/// </summary>
internal sealed class SkyLight {
    /// <summary>The viewer's floor of <c>1 / L.z</c> in the shader.</summary>
    internal const double MinLightZ = 1e-6;
    /// <summary>The moon brightness the viewer uses while the moon is below the horizon.</summary>
    internal const double MoonDownBrightness = 0.001;

    private static readonly Lazy<SkyLight> DefaultLight = new(() => new SkyLight(EnvironmentFrame.Default));
    /// <summary>The calibration baseline: the shipped default frame.</summary>
    internal static SkyLight Default => DefaultLight.Value;

    /// <summary>Linear irradiance from the sky on any surface (before the surface's own colour).</summary>
    internal Vec3 Ambient { get; }
    /// <summary>Linear irradiance of the light body on a surface facing it, brightness included; zero when the body is at or below the horizon.</summary>
    internal Vec3 Direct { get; }
    /// <summary>The light body's colour after the atmosphere, without the moon brightness (the haze shader uses this one).</summary>
    internal Vec3 BodyColor { get; }
    /// <summary>Unit vector towards the lighting body.</summary>
    internal Vec3 Direction { get; }
    internal EnvironmentFrame Frame { get; }

    internal SkyLight(EnvironmentFrame frame) {
        Frame = frame;
        Direction = frame.LightDirection;
        var ambient = frame.Ambient;
        Ambient = ambient + (new Vec3(1, 1, 1) - ambient) * (frame.CloudShadow * 0.5);
        double z = Direction.Z;
        if (z > 0) {
            var atten = (frame.BlueDensity + new Vec3(1, 1, 1) * (frame.HazeDensity * 0.25)) * (frame.DensityMultiplier * frame.MaxY);
            double factor = 1 / Math.Max(z, MinLightZ);
            BodyColor = frame.SunlightColor * new Vec3(Math.Exp(-atten.X * factor), Math.Exp(-atten.Y * factor), Math.Exp(-atten.Z * factor));
        }
        double brightness = frame.SunUp ? 1 : frame.MoonUp ? frame.MoonBrightness : MoonDownBrightness;
        Direct = BodyColor * brightness;
    }

    /// <summary>Linear irradiance on a surface with the given unit normal.</summary>
    internal Vec3 Irradiance(Vec3 normal) => Ambient + Direct * Math.Max(normal.Dot(Direction), 0);

    /// <summary>
    /// Irradiance on a surface that the light body reaches only by the fraction <c>1 - shadow</c> (E4, ADR 0035): a cast shadow takes away the
    /// direct term and nothing else, since the ambient is the sky light and does not come from the body. <c>shadow</c> is 0 (lit) to 1.
    /// </summary>
    internal Vec3 Irradiance(Vec3 normal, double shadow) =>
        Ambient + Direct * (Math.Max(normal.Dot(Direction), 0) * (1 - Math.Clamp(double.IsNaN(shadow) ? 0 : shadow, 0, 1)));

    /// <summary>The light body is above the horizon and has colour, so a structure or a hill can shade a surface from it.</summary>
    internal bool CanCastShadows => Direction.Z > 0 && (Frame.SunUp || Frame.MoonUp) && (Direct.X > 0 || Direct.Y > 0 || Direct.Z > 0);

    /// <summary>The irradiance of flat ground in the shipped default frame: the unit of the lighting gain (ADR 0034).</summary>
    internal static Vec3 Reference => Default.Irradiance(new Vec3(0, 0, 1));

    /// <summary>The inputs of the lighting (not of the haze colour) agree with the default's within <see cref="EnvironmentFrame.ValueTolerance"/>:
    /// the grade, the hillshade and the lights are skipped, so a frame that changes only water or haze looks as it did without E2.</summary>
    internal bool MatchesDefault() {
        var d = Default.Frame; var f = Frame;
        const double e = EnvironmentFrame.ValueTolerance;
        static bool Near(double a, double b) => Math.Abs(a - b) <= e;
        return f.SunUp == d.SunUp && f.MoonUp == d.MoonUp && f.LightDirection.Near(d.LightDirection, e) && f.SunlightColor.Near(d.SunlightColor, e)
            && Near(f.MoonBrightness, d.MoonBrightness) && f.Ambient.Near(d.Ambient, e) && Near(f.CloudShadow, d.CloudShadow) && Near(f.Gamma, d.Gamma)
            && f.BlueDensity.Near(d.BlueDensity, e) && Near(f.HazeDensity, d.HazeDensity) && Near(f.DensityMultiplier, d.DensityMultiplier)
            && Near(f.MaxY, d.MaxY);
    }
}

/// <summary>
/// A point of a visible surface as the shading functions see it. Region axes, metres; <see cref="Normal"/> is a unit vector.
/// <see cref="Shadow"/> is the fraction (0 lit, 1 shadowed) of the direct light that structures or terrain between the point and the light
/// body take away (<see cref="HeightShadow"/>); it is part of the point because it is a property of the surface's surroundings, not of the frame.
/// </summary>
internal readonly record struct SurfacePoint(double X, double Y, double Z, Vec3 Normal, bool Emissive, double Shadow = 0) {
    internal static readonly Vec3 Up = new(0, 0, 1);
    internal static SurfacePoint Flat(double x, double y, double z, bool emissive = false) => new(x, y, z, Up, emissive);
}

/// <summary>
/// E2 as a per-surface function: <c>shade(surface colour, surface point, frame, lights) -> colour</c>.
/// <list type="bullet">
/// <item><b>Gain.</b> <c>gain = (sky irradiance(n) + light irradiance) / reference</c> per channel, where the reference is the irradiance of
/// <i>flat</i> ground under the shipped default frame (<see cref="SkyLight.Reference"/>). So flat ground in the default sky has gain 1, a frame
/// differing from the default only in haze or water leaves the lighting alone (and the whole grade is skipped, see
/// <see cref="IsNeutral"/>), a dimmer sun darkens everything, a slope facing the sun is brighter than flat ground and one facing away is darker.</item>
/// <item><b>Colour.</b> The 8-bit sRGB colour is converted to linear light (the viewer's <c>srgb_to_linear</c>), multiplied by the gain,
/// clamped to 0..1, passed through the soft clip <c>1 - (1 - c)^g</c> with <c>g = frame gamma / default gamma</c> (identity at the default;
/// the viewer's CPU <c>gammaCorrect</c> has this shape and newer viewers tonemap instead, so the gamma is calibrated, not absolute), and converted back.</item>
/// <item><b>Shadow</b> (E4): a surface whose <see cref="SurfacePoint.Shadow"/> is s gets <c>ambient + direct * max(n . L, 0) * (1 - s)</c>:
/// the cast shadow removes the direct term only, never the sky's ambient light and never a prim light.</item>
/// <item><b>Emissive</b> surfaces (a fullbright or glowing face) are returned unchanged: no darkening and no hillshade, no lights, no shadow.</item>
/// <item>Alpha is kept.</item>
/// </list>
/// Immutable after construction; one instance serves any number of threads.
/// </summary>
internal sealed class LightGrade {
    private readonly SkyLight _sky;
    private readonly SceneLights _lights;
    private readonly Vec3 _inverseReference;
    private readonly double _gammaRatio;
    private readonly double[] _toLinear = new double[256];

    /// <summary>True when the frame's lighting equals the default's: <see cref="Shade"/> returns every colour unchanged.</summary>
    internal bool IsNeutral { get; }
    internal SkyLight Sky => _sky;
    internal SceneLights Lights => _lights;

    internal LightGrade(EnvironmentFrame frame, SceneLights lights) {
        _sky = new SkyLight(frame);
        _lights = lights ?? SceneLights.None;
        IsNeutral = _sky.MatchesDefault();
        var reference = SkyLight.Reference;
        const double floor = 1e-6;
        _inverseReference = new Vec3(1 / Math.Max(reference.X, floor), 1 / Math.Max(reference.Y, floor), 1 / Math.Max(reference.Z, floor));
        _gammaRatio = Math.Max(frame.Gamma / SkyLight.Default.Frame.Gamma, 0);
        for (int i = 0; i < 256; ++i) _toLinear[i] = WaterFog.SrgbToLinear(i / 255d);
    }

    /// <summary>The per-channel gain at a surface point (see the class remarks); not clamped.</summary>
    internal Vec3 Gain(in SurfacePoint point) =>
        (_sky.Irradiance(point.Normal, point.Shadow) + _lights.Irradiance(point.X, point.Y, point.Z, point.Normal)) * _inverseReference;

    /// <summary>E4 can change a pixel for this grade: the lighting is not the default's and a light body above the horizon shines.
    /// A neutral grade (the frame's lighting equals the default's) never casts shadows, which keeps today's pictures exactly.</summary>
    internal bool CastsShadows => !IsNeutral && _sky.CanCastShadows;

    internal SKColor Shade(SKColor surface, in SurfacePoint point) {
        if (IsNeutral || point.Emissive) return surface;
        var gain = Gain(point);
        return new SKColor(Channel(surface.Red, gain.X), Channel(surface.Green, gain.Y), Channel(surface.Blue, gain.Z), surface.Alpha);
    }

    private byte Channel(byte surface, double gain) {
        double linear = Math.Clamp(_toLinear[surface] * gain, 0, 1);
        if (_gammaRatio != 1) linear = 1 - Math.Pow(1 - linear, _gammaRatio);
        return (byte)Math.Round(Math.Clamp(WaterFog.LinearToSrgb(linear), 0, 1) * 255, MidpointRounding.AwayFromZero);
    }
}
