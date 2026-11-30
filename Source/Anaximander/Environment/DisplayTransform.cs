using System;

namespace Anaximander.Eep;

/// <summary>
/// The viewer's last step, from the finished linear picture to the 8-bit pixel, as a pure function of a linear value and the frame's gamma
/// (ADR 0049). Read in Firestorm 26.5.0 (<c>e5a7184a</c>), not copied.
/// <para>
/// <b>Which path the viewer takes.</b> <c>LLPipeline::tonemap</c> (<c>pipeline.cpp</c> 7891-7958) selects its shader from the sky's
/// <c>reflection_probe_ambiance</c>: when it is 0 the pass is <c>NO_POST</c> and <c>LEGACY_GAMMA</c> (7908-7915), whatever the HDR, exposure
/// and tonemap settings say. Every sky of Halcyon's default day stores <c>reflection_probe_ambiance</c> 0 (Halcyon <c>DefaultEnvironments.cs</c>
/// 342, <c>bin/assets/EnvironmentAssetSet/halcyon-day.llsd</c>). The key is present, so the viewer cannot "auto-adjust" the sky
/// (<c>llsettingssky.cpp</c> 1177-1185, 1825-1833) and is not in its classic mode (<c>llsettingsvo.cpp</c> 810); the sharpening pass that the
/// default <c>RenderCASSharpness</c> 0.4 runs instead of the tonemap's gamma step uses the same legacy gamma (8136-8142).
/// </para>
/// <list type="bullet">
/// <item><b>Exposure: none.</b> In <c>NO_POST</c> <c>postDeferredTonemap.glsl</c> never calls <c>toneMap</c> (58-62), so neither
/// <c>RenderExposure</c> (1.0, clamped to 0.5..4, <c>pipeline.cpp</c> 7937-7945) nor the auto-exposure map (<c>generateExposure</c>, 7776-7887,
/// which measures the screen's luminance) touches the picture. The scale is exactly 1: no constant is chosen here, and no camera measurement is
/// needed.</item>
/// <item><b>Tonemap: none.</b> Neither the ACES fit (<c>RenderTonemapType</c> 1) nor the Khronos neutral curve runs (<c>tonemapUtilF.glsl</c>
/// <c>toneMap</c>, 121-150, is not called), so <c>RenderTonemapMix</c> (0.7, which <c>llsettingsvo.cpp</c> 812-815 hands to such a sky) has
/// nothing to mix. The linear colour is clamped to 0..1 (<c>postDeferredTonemap.glsl</c> 61).</item>
/// <item><b>sRGB encoding</b>: <c>linear_to_srgb</c> (65).</item>
/// <item><b>Legacy gamma</b>: <c>1 - (1 - c)^gamma</c> on the encoded value, with the sky's own <c>gamma</c> (67-68 and 44-50;
/// <c>llsettingsvo.cpp</c> 868), then a clamp to 0..1 (73). Halcyon's default gamma is 1, so this is the identity there.</item>
/// </list>
/// The glow bloom and the sharpening that follow are screen-space effects of the viewer's window and are not modelled (ADR 0049). This is the
/// path of a sky whose <c>reflection_probe_ambiance</c> is 0 and of a classic-mode sky (the key absent: <c>getReflectionProbeAmbiance(false)</c>
/// returns the stored 0, so the pass is still <c>NO_POST</c> and <c>LEGACY_GAMMA</c>); a sky above 0 takes <see cref="DisplayHdr"/>.
/// </summary>
internal static class DisplayTransform {
    /// <summary>The exposure the viewer applies on this path: none, so 1 (see the class remarks; not a chosen constant).</summary>
    internal const double Exposure = 1;

    /// <summary>The displayed value, 0..1, of a linear channel value under a sky of the given gamma.</summary>
    internal static double Display(double linear, double gamma) {
        double clamped = Math.Clamp(double.IsNaN(linear) ? 0 : linear * Exposure, 0, 1);
        return LegacyGamma(WaterFog.LinearToSrgb(clamped), gamma);
    }

    /// <summary>The viewer's <c>legacyGamma</c> of an sRGB-encoded value: <c>1 - (1 - c)^gamma</c>, clamped. Gamma 1 is the identity.</summary>
    internal static double LegacyGamma(double encoded, double gamma) {
        double c = Math.Clamp(double.IsNaN(encoded) ? 0 : encoded, 0, 1);
        if (gamma == 1) return c;
        double result = 1 - Math.Pow(1 - c, Math.Max(double.IsNaN(gamma) ? 1 : gamma, 0));
        return Math.Clamp(double.IsNaN(result) ? 0 : result, 0, 1);
    }

    /// <summary>The displayed 8-bit value of a linear channel value.</summary>
    internal static byte DisplayByte(double linear, double gamma) => ToByte(Display(linear, gamma));

    /// <summary>The <c>tonemap_mix</c> the viewer gives a sky that is not in classic mode: <c>RenderTonemapMix</c> 0.7 (<c>settings.xml</c>
    /// 14106-14114; <c>llsettingsvo.cpp</c> 812-815).</summary>
    internal const double HdrTonemapMix = 0.7;
    /// <summary>The exposure the map uses on the HDR path: <c>RenderExposure</c> 1.0 (<c>settings.xml</c> 13169-13178) times the exposure map's
    /// value. The viewer's auto-exposure measures its own screen (<c>luminanceF.glsl</c>, <c>exposureF.glsl</c>) and settles between
    /// <c>1 / hdr_scale</c> and <c>hdr_scale</c> (<c>pipeline.cpp</c> 7858-7869), which a map cannot measure; the map takes the map's initial value,
    /// 1 (it is cleared to 1, <c>pipeline.cpp</c> 1699-1704), the geometric middle of that range (ADR 0049 amendment).</summary>
    internal const double HdrExposure = 1;

    /// <summary>
    /// The viewer's display step on the HDR path (a sky whose <c>reflection_probe_ambiance</c> is above 0): <c>toneMap</c> (<c>tonemapUtilF.glsl</c>
    /// 121-150) with <c>RenderTonemapType</c> 1, the ACES fit of <c>toneMapACES_Hill</c> (37-90), mixed with the exposed linear colour by
    /// <see cref="HdrTonemapMix"/>, clamped, then <c>linear_to_srgb</c> without the legacy gamma (<c>postDeferredTonemap.glsl</c> 58-73; the sky's
    /// gamma is used as <c>sky_hdr_scale</c> instead). Not separable per channel: the ACES matrices mix them.
    /// </summary>
    internal static Vec3 DisplayHdr(Vec3 linear) {
        var exposed = new Vec3(Finite(linear.X), Finite(linear.Y), Finite(linear.Z)) * HdrExposure;
        var tonemapped = AcesHill(exposed);
        var mixed = exposed + (tonemapped - exposed) * HdrTonemapMix;
        var clamped = mixed.Clamp(0, 1);
        return new Vec3(WaterFog.LinearToSrgb(clamped.X), WaterFog.LinearToSrgb(clamped.Y), WaterFog.LinearToSrgb(clamped.Z)).Clamp(0, 1);
    }

    private static double Finite(double value) => double.IsNaN(value) ? 0 : Math.Clamp(value, 0, 1e6);

    /// <summary><c>toneMapACES_Hill</c>: the input matrix, <c>RRTAndODTFit</c> per channel, the output matrix, clamped to 0..1.</summary>
    internal static Vec3 AcesHill(Vec3 c) {
        var v = new Vec3(0.59719 * c.X + 0.35458 * c.Y + 0.04823 * c.Z, 0.07600 * c.X + 0.90834 * c.Y + 0.01566 * c.Z,
            0.02840 * c.X + 0.13383 * c.Y + 0.83777 * c.Z);
        static double Fit(double x) => (x * (x + 0.0245786) - 0.000090537) / (x * (0.983729 * x + 0.4329510) + 0.238081);
        v = new Vec3(Fit(v.X), Fit(v.Y), Fit(v.Z));
        return new Vec3(1.60475 * v.X - 0.53108 * v.Y - 0.07367 * v.Z, -0.10208 * v.X + 1.10813 * v.Y - 0.00605 * v.Z,
            -0.00327 * v.X - 0.07276 * v.Y + 1.07602 * v.Z).Clamp(0, 1);
    }

    /// <summary>An encoded 0..1 value as a byte, rounded half away from zero.</summary>
    internal static byte ToByte(double encoded) =>
        (byte)Math.Round(Math.Clamp(double.IsNaN(encoded) ? 0 : encoded, 0, 1) * 255, MidpointRounding.AwayFromZero);
}
