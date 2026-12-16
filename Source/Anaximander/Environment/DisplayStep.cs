using System;
using System.Linq;
using SkiaSharp;

namespace Anaximander.Eep;

/// <summary>
/// The viewer's display step alone (<see cref="DisplayTransform"/>, ADR 0049) on a stored, graded, unhazed pixel: what ADR 0064 bakes into the
/// 3D drape and the structure atlas, so a generic 3D Tiles client sees 2D's tone, and what the page undoes before its haze. The 2D tile
/// keeps it inside <see cref="Haze"/>, after the overhead haze.
/// <list type="bullet">
/// <item>Legacy and classic paths: the viewer's <c>legacyGamma</c> on the stored encoded value, <c>1 - (1 - v / 255)^gamma</c>, which is the
/// identity at gamma 1 by construction (<see cref="DisplayTransform.LegacyGamma"/> returns its input), so Halcyon's own skies change no
/// byte.</item>
/// <item>HDR path: <see cref="DisplayTransform.DisplayHdr"/> of the pixel's linear colour, not separable per channel.</item>
/// </list>
/// Immutable; one instance serves any number of threads.
/// </summary>
internal sealed class DisplayStep {
    private readonly byte[] _table;

    internal bool Hdr { get; }
    /// <summary>Every pixel is left as it is (a legacy or classic sky whose table is the identity, gamma 1 among them).</summary>
    internal bool IsIdentity { get; }

    internal DisplayStep(EnvironmentFrame frame) {
        Hdr = frame.Path == LightingPath.Hdr;
        if (Hdr) return;
        _table = new byte[256];
        for (int v = 0; v < 256; ++v) _table[v] = DisplayTransform.ToByte(DisplayTransform.LegacyGamma(v / 255d, frame.Gamma));
        IsIdentity = _table.Select((b, v) => b == v).All(same => same);
    }

    internal SKColor Apply(SKColor color) {
        if (IsIdentity) return color;
        if (!Hdr) return new SKColor(_table[color.Red], _table[color.Green], _table[color.Blue], color.Alpha);
        var shown = DisplayTransform.DisplayHdr(new Vec3(WaterFog.SrgbToLinear(color.Red / 255d), WaterFog.SrgbToLinear(color.Green / 255d),
            WaterFog.SrgbToLinear(color.Blue / 255d)));
        return new SKColor(DisplayTransform.ToByte(shown.X), DisplayTransform.ToByte(shown.Y), DisplayTransform.ToByte(shown.Z), color.Alpha);
    }

    /// <summary>A packed 0xRRGGBB colour through the step.</summary>
    internal int Apply(int rgb) {
        if (IsIdentity) return rgb;
        var shown = Apply(new SKColor((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        return shown.Red << 16 | shown.Green << 8 | shown.Blue;
    }
}
