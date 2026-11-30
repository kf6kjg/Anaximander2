using System;
using SkiaSharp;

namespace Anaximander.Eep;

/// <summary>
/// E1: a surface seen straight down through <paramref name="depth"/> metres of water fogged by a frame's water settings.
/// Pure function of (surface colour, depth, frame), the base later environment effects build on (ADR 0033).
/// <para>
/// Re-implemented from Firestorm 26.5.0 (<c>e5a7184a</c>) <c>class1/environment/waterFogF.glsl</c> <c>getWaterFogViewNoClip</c>, for
/// a camera above the water looking straight down (eye depth 0, view-to-plane cosine 1): thickness <c>l = max(depth, 0.1)</c>,
/// <c>kd = water_fog_density</c>, in-scatter <c>L = min(kd / (kd + ks) * (1 - 0.98^((kd + ks) * l)), 1)^(1/1.7)</c>,
/// transmittance <c>D = 0.98^(l * kd)</c>, result <c>surface * D + srgb_to_linear(water_fog_color) * L</c> in linear light.
/// </para>
/// <para>
/// <c>ks = 1 / max(c, 0.3)</c> comes from <c>llsettingsvo.cpp</c> (<c>WATER_FOG_LIGHT_CLAMP</c> 0.3), where <c>c</c> is the third
/// component of <c>LLEnvironment::getClampedLightNorm()</c>. That vector is the light direction permuted into OpenGL axes by
/// <c>toLightNorm</c> (region x, y, z to y, z, x), so its third component is the region <b>east</b> (x) component, not the
/// vertical one; re-verified in source for this stage and followed as the viewer computes it.
/// </para>
/// The surface colour's sRGB bytes are converted to linear light and back with the standard sRGB transfer functions (the
/// viewer's <c>srgb_to_linear</c>); reflections are not modelled. Alpha is kept. Every frame, Halcyon's default included, fogs its water this
/// way: there is no configured ocean or beach palette while environments are enabled (ADR 0049).
/// </summary>
internal static class WaterFog {
    internal const double Falloff = 0.98, MinThickness = 0.1, LightClamp = 0.3, InScatterExponent = 1 / 1.7;

    /// <summary>The viewer's <c>waterFogKS</c> for a frame (see the class remarks for which component it reads).</summary>
    internal static double LightScatter(EnvironmentFrame frame) => 1 / Math.Max(frame.LightDirection.X, LightClamp);

    /// <summary>
    /// E1 on a linear, unclamped surface colour (ADR 0049 amendment, L4): what the viewer does with the lit colour it hands to its fog, with no
    /// 8-bit step and no clamp in between. The result is linear and not clamped.
    /// </summary>
    internal static Vec3 ShadeLinear(Vec3 surface, double depth, EnvironmentFrame frame) {
        double l = Math.Max(double.IsFinite(depth) ? depth : MinThickness, MinThickness);
        double kd = frame.WaterFogDensity, ks = LightScatter(frame);
        double inScatter = Math.Pow(Math.Min(kd / (kd + ks) * (1 - Math.Pow(Falloff, (kd + ks) * l)), 1), InScatterExponent);
        double transmittance = Math.Pow(Falloff, l * kd);
        var fog = frame.WaterFogColor;
        return surface * transmittance + new Vec3(SrgbToLinear(fog.X), SrgbToLinear(fog.Y), SrgbToLinear(fog.Z)) * inScatter;
    }

    /// <summary>A linear colour clamped to 0..1 and encoded as sRGB bytes.</summary>
    internal static SKColor Encode(Vec3 linear, byte alpha) =>
        new(ToByte(LinearToSrgb(Math.Clamp(double.IsNaN(linear.X) ? 0 : linear.X, 0, 1))), ToByte(LinearToSrgb(Math.Clamp(double.IsNaN(linear.Y) ? 0 : linear.Y, 0, 1))),
            ToByte(LinearToSrgb(Math.Clamp(double.IsNaN(linear.Z) ? 0 : linear.Z, 0, 1))), alpha);

    internal static SKColor Shade(SKColor surface, double depth, EnvironmentFrame frame) {
        double l = Math.Max(double.IsFinite(depth) ? depth : MinThickness, MinThickness);
        double kd = frame.WaterFogDensity, ks = LightScatter(frame);
        double inScatter = Math.Pow(Math.Min(kd / (kd + ks) * (1 - Math.Pow(Falloff, (kd + ks) * l)), 1), InScatterExponent);
        double transmittance = Math.Pow(Falloff, l * kd);
        var fog = frame.WaterFogColor;
        return new SKColor(
            Channel(surface.Red, fog.X, transmittance, inScatter),
            Channel(surface.Green, fog.Y, transmittance, inScatter),
            Channel(surface.Blue, fog.Z, transmittance, inScatter),
            surface.Alpha);
    }

    /// <summary>
    /// Water with no bottom in sight, such as the void ocean outside every region (ADR 0049): the limit of <see cref="Shade"/> as the depth grows,
    /// where nothing of a surface is left (<c>D = 0</c>) and the in-scatter is <c>min(kd / (kd + ks), 1)^(1/1.7)</c>. Opaque.
    /// </summary>
    internal static SKColor Deep(EnvironmentFrame frame) {
        double kd = frame.WaterFogDensity, ks = LightScatter(frame);
        double inScatter = Math.Pow(Math.Min(kd / (kd + ks), 1), InScatterExponent);
        var fog = frame.WaterFogColor;
        return new SKColor(ToByte(LinearToSrgb(SrgbToLinear(fog.X) * inScatter)), ToByte(LinearToSrgb(SrgbToLinear(fog.Y) * inScatter)),
            ToByte(LinearToSrgb(SrgbToLinear(fog.Z) * inScatter)), 255);
    }

    private static byte Channel(byte surface, double fog, double transmittance, double inScatter) =>
        ToByte(LinearToSrgb(SrgbToLinear(surface / 255d) * transmittance + SrgbToLinear(fog) * inScatter));

    internal static double SrgbToLinear(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    internal static double LinearToSrgb(double c) => c <= 0.0031308 ? c * 12.92 : 1.055 * Math.Pow(c, 1 / 2.4) - 0.055;
    private static byte ToByte(double c) => (byte)Math.Round(Math.Clamp(c, 0, 1) * 255, MidpointRounding.AwayFromZero);
}
