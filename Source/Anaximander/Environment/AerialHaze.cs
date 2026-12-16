using System;
using System.Collections.Generic;
using System.Linq;

namespace Anaximander.Eep;

/// <summary>
/// The reference of the 3D page's aerial-perspective pass (fog boxes, owner 2026-12-15): E3 (ADR 0034, 0049) evaluated
/// per pixel along a view path from the derived look values, exactly as <c>eng/map-demo/view3d-aerial.js</c> evaluates it (its JavaScript
/// mirror and its GLSL). Pure.
/// <list type="bullet">
/// <item>Every region column, and in a parcel-split region every 4 m cell area, is a fog box with its look, from the region's lowest terrain
/// up to its water height plus the look's reach (<c>min(256, max_y)</c>). The void has no box. The page finds the pieces: the exact length
/// of the sightline inside each box it crosses, in order from the eye (a 2D DDA over the columns, <c>pathPieces</c> in the JavaScript).</item>
/// <item>The drawn value is undone to linear light through the surface look's tone table (the display step baked into the drape and the
/// structure atlas, V6), then <c>srgb_to_linear</c>.</item>
/// <item>Beer-Lambert through the boxes in turn, with no cap: per piece the viewer's glow argument <c>q = 1 - dot(Pn, (L.y, max(L.z, -0.1),
/// L.x)) * max(0, dot(dir, L))</c> (its mix of an eye-space direction and its light norm, <c>atmosphericsFuncs.glsl</c> 89-95, copied as a
/// quirk), then <c>A += S(q) * T * (1 - exp(-ext * d))</c>, <c>T *= exp(-ext * d)</c>. The box ceiling replaces the viewer's eye-space
/// reach clamp and V4's 256 m cap.</item>
/// <item>The haze is blended as <c>hazeF.glsl</c> does: <c>linear * T.r + srgb_to_linear(2 * min(A, 10))</c> (clamped to 1 first on the
/// legacy and classic paths, times <c>sky_hdr_scale</c> on the HDR path), then displayed through the surface look's tone table.</item>
/// </list>
/// One piece of one look and length <c>min(256, max_y)</c> is <see cref="Haze.Terms"/> exactly: straight down from 256 m above ground at the
/// water height (the box top at or above the camera), the 2D tile.
/// </summary>
internal static class AerialHaze {
    /// <summary>The number of equal pieces the tests cut a uniform path into (any number telescopes to one piece).</summary>
    internal const int Steps = 12;

    /// <summary>The displayed colour (each channel 0..1) of a drawn colour after the haze of its path.</summary>
    /// <param name="drawn">The drawn (baked, displayed) colour, each channel 0..1.</param>
    /// <param name="surface">The look of the surface's cell: its tone table undoes and redoes the display, and its HDR scale applies.</param>
    /// <param name="pieces">Each look and the metres of the sightline inside its box, from the eye outward.</param>
    /// <param name="direction">The sightline's unit direction, grid axes (x east, y north, z up).</param>
    /// <param name="eyeDirection">The same direction in eye space (x right, y up the screen, z toward the viewer).</param>
    internal static Vec3 Apply(Vec3 drawn, AerialValues surface, IReadOnlyList<(AerialValues Look, double Length)> pieces, Vec3 direction,
            Vec3 eyeDirection) {
        var linear = new Vec3(WaterFog.SrgbToLinear(surface.ToneInverse(drawn.X)), WaterFog.SrgbToLinear(surface.ToneInverse(drawn.Y)),
            WaterFog.SrgbToLinear(surface.ToneInverse(drawn.Z)));
        var (transmittance, additive) = Along(pieces, direction, eyeDirection);
        var hazed = linear * transmittance.X + Inscatter(additive, surface.Hdr);
        var encoded = hazed.Map(c => WaterFog.LinearToSrgb(Math.Clamp(double.IsNaN(c) ? 0 : c, 0, 1)));
        return new Vec3(surface.ToneForward(encoded.X), surface.ToneForward(encoded.Y), surface.ToneForward(encoded.Z));
    }

    /// <summary>The path's transmittance and its additive haze colour <c>min(A, 10)</c>, piece by piece from the eye outward.</summary>
    internal static (Vec3 Transmittance, Vec3 Additive) Along(IReadOnlyList<(AerialValues Look, double Length)> pieces, Vec3 direction, Vec3 eyeDirection) {
        var t = new Vec3(1, 1, 1);
        var a = new Vec3(0, 0, 0);
        foreach (var (look, d) in pieces) {
            var l = look.Light;
            double q = 1 - eyeDirection.Dot(new Vec3(l.Y, Math.Max(l.Z, -0.1), l.X)) * Math.Max(0, direction.Dot(l));
            var s = look.ScatterAt(q);
            var tr = new Vec3(Math.Exp(-look.Ext.X * d), Math.Exp(-look.Ext.Y * d), Math.Exp(-look.Ext.Z * d));
            a += s * t * (new Vec3(1, 1, 1) - tr);
            t *= tr;
        }
        return (t, new Vec3(Math.Min(a.X, Haze.AdditiveCap), Math.Min(a.Y, Haze.AdditiveCap), Math.Min(a.Z, Haze.AdditiveCap)));
    }

    /// <summary>The pieces of a uniform path: <paramref name="n"/> equal pieces of one look.</summary>
    internal static (AerialValues, double)[] Uniform(AerialValues look, double length, int n = 1) =>
        Enumerable.Range(0, n).Select(_ => (look, length / n)).ToArray();

    /// <summary><c>srgb_to_linear(2 * additive)</c>, clamped to 1 first with no HDR scale (0), else times it.</summary>
    internal static Vec3 Inscatter(Vec3 additive, double hdr) =>
        additive.Map(c => hdr == 0 ? WaterFog.SrgbToLinear(Math.Clamp(c * 2, 0, 1)) : WaterFog.SrgbToLinear(Math.Max(c * 2, 0)) * hdr);
}

/// <summary>
/// The grid-wide sky of the 3D page (the owner's "grid-wide sky": always the grid's default environment, ADR 0049's Halcyon default):
/// the viewer's sky colour (Firestorm <c>f73fec741f</c> <c>class1/deferred/skyF.glsl</c> 105-213, read, not copied; rainbow and halo left out,
/// as Halcyon's defaults are 0; the dome at infinity, so <c>rel_pos</c> is scaled to <c>max_y / y</c> above the horizon and <c>32000 / |y|</c>
/// below), made linear and scaled by <c>sky_hdr_scale</c> (<c>softenLightF.glsl</c> 195-205), displayed by the sky's display step, as sRGB8.
/// Rows at <c>sin(elevation) = (r - 8) / 8</c>, columns at <c>c * 180 / 7</c> degrees from the light; each value jittered by one level, keyed on its own byte under the installation's salt (ADR 0069).
/// </summary>
internal static class AerialSky {
    internal const int Rows = 17, Columns = 8;

    /// <summary>The table, <c>Rows * Columns * 3</c> bytes, row-major from the lowest elevation.</summary>
    internal static byte[] Table(EnvironmentFrame frame, LookSalt salt) {
        ArgumentNullException.ThrowIfNull(salt);
        var bytes = new byte[Rows * Columns * 3];
        for (int r = 0; r < Rows; ++r)
            for (int c = 0; c < Columns; ++c) {
                var shown = Displayed(frame, (r - 8) / 8d, Math.Cos(c * Math.PI / 7));
                int o = (r * Columns + c) * 3;
                bytes[o] = DisplayTransform.ToByte(shown.X); bytes[o + 1] = DisplayTransform.ToByte(shown.Y); bytes[o + 2] = DisplayTransform.ToByte(shown.Z);
            }
        // Each value moves by the step of its own position and byte under the salt (ADR 0069).
        for (int i = 0; i < bytes.Length; ++i) bytes[i] = (byte)Math.Clamp(bytes[i] + salt.Step("anax-aerial-sky/2", i, bytes[i]), 0, 255);
        return bytes;
    }

    /// <summary>The displayed sky (each channel 0..1) at a direction with this sine of elevation and cosine of the angle to the light.</summary>
    internal static Vec3 Displayed(EnvironmentFrame frame, double sinElevation, double cosToLight) {
        var linear = Radiance(frame, sinElevation, cosToLight);
        if (frame.Path == LightingPath.Hdr) return DisplayTransform.DisplayHdr(linear);
        return linear.Map(c => DisplayTransform.Display(c, frame.Gamma));
    }

    /// <summary>The sky's linear colour, before the display step.</summary>
    internal static Vec3 Radiance(EnvironmentFrame frame, double sinElevation, double cosToLight) {
        var sky = new SkyLight(frame);
        double y = Math.Clamp(sinElevation, -1, 1);
        double length = y > 0 ? frame.MaxY / y : y < 0 ? 32000 / -y : 1e9;
        double lightUp = Math.Max(frame.LightDirection.Z, -0.1);
        var sunlight = frame.SunUp ? sky.LightColor : sky.LightColor * 0.7;
        var lightAtten = (frame.BlueDensity + new Vec3(1, 1, 1) * (frame.HazeDensity * 0.25)) * (frame.DensityMultiplier * frame.MaxY);
        double offAxis = 1 / Math.Max(1e-6, Math.Max(0, y) + lightUp);
        sunlight = new Vec3(sunlight.X * Math.Exp(-lightAtten.X * offAxis), sunlight.Y * Math.Exp(-lightAtten.Y * offAxis), sunlight.Z * Math.Exp(-lightAtten.Z * offAxis));
        double glowFactor = frame.SunUp ? 1 : frame.MoonUp ? frame.MoonBrightness * 0.25 : 0;
        double glow = glowFactor < 1 ? 0 : glowFactor * (AerialLook.GlowTerm(1 - cosToLight, frame.Glow) + Haze.GlowFloor);
        var ambient = frame.Ambient;
        var cloudAmbient = ambient + new Vec3(Math.Max(0, 1 - ambient.X), Math.Max(0, 1 - ambient.Y), Math.Max(0, 1 - ambient.Z)) * (frame.CloudShadow * 0.5);
        double density = length * frame.DensityMultiplier;
        double Channel(double blueDensity, double blueHorizon, double sun, double amb, double cloudAmb) {
            double combined = Math.Max(Math.Abs(blueDensity) + Math.Abs(frame.HazeDensity), 1e-6);
            double blueWeight = blueDensity / combined, hazeWeight = frame.HazeDensity / combined;
            double haze = Math.Exp(-combined * density);
            double above = (blueHorizon * blueWeight * (sun + amb) + frame.HazeHorizon * hazeWeight * (sun * glow + amb)) * (1 - haze);
            double dimmed = sun * Math.Max(0, 1 - frame.CloudShadow);
            double below = blueHorizon * blueWeight * (dimmed + cloudAmb) + frame.HazeHorizon * hazeWeight * (dimmed * glow + cloudAmb);
            double color = above + (below - above) * (1 - Math.Sqrt(Math.Sqrt(haze)));
            return WaterFog.SrgbToLinear(Math.Clamp(color * 2, 0, 5)) * sky.HdrScale;
        }
        return new Vec3(Channel(frame.BlueDensity.X, frame.BlueHorizon.X, sunlight.X, ambient.X, cloudAmbient.X),
            Channel(frame.BlueDensity.Y, frame.BlueHorizon.Y, sunlight.Y, ambient.Y, cloudAmbient.Y),
            Channel(frame.BlueDensity.Z, frame.BlueHorizon.Z, sunlight.Z, ambient.Z, cloudAmbient.Z));
    }
}
