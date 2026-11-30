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
/// The glow bloom and the sharpening that follow are screen-space effects of the viewer's window and are not modelled (ADR 0049).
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

    /// <summary>An encoded 0..1 value as a byte, rounded half away from zero.</summary>
    internal static byte ToByte(double encoded) =>
        (byte)Math.Round(Math.Clamp(double.IsNaN(encoded) ? 0 : encoded, 0, 1) * 255, MidpointRounding.AwayFromZero);
}
