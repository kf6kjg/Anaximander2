using System;

namespace Anaximander.Eep;

/// <summary>
/// The 3D page's view-dependent water (ADR 0068), as a C# reference: the arithmetic the page's custom shader runs on every water fragment
/// (<c>eng/map-demo/view3d-water.js</c>, its JavaScript mirror checked against golden vectors made here). It is E1 (<see cref="WaterFog"/>) along the
/// view path and E7 (<see cref="WaterSurface"/>) for the actual view instead of a camera straight down, from the shipped, derived values only
/// (<see cref="WaterLook"/>, <see cref="AerialLook"/>, the grid default's sky table).
/// <para>
/// <b>What it computes.</b> For a view <c>v</c> (unit, eye to surface, grid axes) at distance <c>dist</c>, the water's depth <c>d</c> under the surface
/// point, the surface's sun lit share and the three wave normals there:
/// <list type="number">
/// <item>The view path in the water, <c>l = max(d, 0.1) / max(-v.z, 0.02)</c> (a flat bed; no refraction), capped at <see cref="MaxPath"/>; E1's
/// transmittance <c>T = 0.98^(l kd)</c> and in-scatter <c>L</c> with <c>ks = 1 / max(light.x, 0.3)</c> from the look's light.</item>
/// <item>The viewer's fresnel factors from the reflectance table at the cosines <c>v.w1</c>, <c>v.(w2 + w3) / 2</c>, <c>v.w3</c> and <c>v.wavef</c>
/// (<c>k = min(1, df2.x)</c>).</item>
/// <item>The sky reflected about the leaned normal, from the grid default's sky table (bilinear, as the page samples it), its display step undone
/// through the void look's tone table.</item>
/// <item>The glitter: the viewer's <c>pbrPunctual</c> for metallic 1 on <c>normalize(normalize(wavef) + up max(dist, 32) / 32 (1 - vdu))</c>,
/// <c>vdu = clamp(-2 v.z, 0, 1)</c>, clamped to 0..10, times the light colour and the lit share.</item>
/// <item>Linear: <c>(1 - k)(T bed + L fog) + k rad df2.y + glint</c>, clamped, then the look's display step (tone table).</item>
/// </list>
/// </para>
/// <para>
/// <b>Blending.</b> The page cannot read the picture behind the water; it draws the water translucent over the bed (and anything under the surface)
/// that the terrain and structures drew, and CesiumJS blends in display (sRGB-encoded) values. So the shader returns an alpha <c>A</c> and a colour
/// <c>C</c> with <c>A C + (1 - A) b</c> exact at the bed colour <c>b0</c> under the surface point (the property texture's <c>bed</c>, the terrain's own
/// picture there) and of the right slope around it: <c>1 - A</c> is the mean over the channels of the displayed result's derivative by the bed's
/// displayed value at <c>b0</c> (central difference, <see cref="SlopeStep"/>). Anything else seen through the water (the bed farther along the view,
/// a pier) is blended with that slope.
/// </para>
/// </summary>
internal static class WaterView {
    /// <summary>The thickness floor of E1 and the view's vertical floor (a grazing view still has a finite path).</summary>
    internal const double MinThickness = WaterFog.MinThickness, MinDown = 0.02;
    /// <summary>The longest view path in the water, metres.</summary>
    internal const double MaxPath = 4096;
    /// <summary>The depth a property texture code can hold: <c>d = 64 (code / 255)^2</c> metres (finer near the surface).</summary>
    internal const double DepthRange = 64;
    /// <summary>The half step of the blend's central difference, in displayed units.</summary>
    internal const double SlopeStep = 1d / 32;
    /// <summary>Below this alpha the colour is the target itself (nothing of the water to blend).</summary>
    internal const double MinAlpha = 1d / 1024;

    /// <summary>The depth the ocean's water has (ADR 0070): the longest path, so the bed shows nothing and the ocean is bottomless.</summary>
    internal const double OceanDepth = 4096;
    /// <summary>The share of the wave slope the open sea keeps: a ripple of 0 (256 m or more from a coast) keeps this, a ripple of 1 (at a coast) all.
    /// A design choice of this application, not a viewer constant.</summary>
    internal const double FarRipple = 0.35;

    /// <summary>A wave normal with its slope scaled by the ocean's ripple strength (0..1): <see cref="FarRipple"/> of it at 0, all of it at 1.</summary>
    internal static Vec3 Flatten(Vec3 w, double ripple) {
        double keep = FarRipple + (1 - FarRipple) * Math.Clamp(double.IsNaN(ripple) ? 0 : ripple, 0, 1);
        return Unit(new Vec3(w.X * keep, w.Y * keep, w.Z));
    }

    /// <summary>The ocean at one fragment: the same water over a bed of nothing, bottomless, with the waves flattened by <paramref name="ripple"/> (0..1).
    /// The ocean primitive is opaque and shows the returned displayed colour as it is.</summary>
    internal static Vec3 ShadeOcean(Inputs input, double ripple, AerialValues look, WaterValues water, AerialValues voidLook, byte[] sky) =>
        Shade(input with { Depth = OceanDepth, Bed = new Vec3(0, 0, 0), W1 = Flatten(input.W1, ripple), W2 = Flatten(input.W2, ripple), W3 = Flatten(input.W3, ripple) },
            look, water, voidLook, sky).Target;

    internal static double DepthOf(double code01) => DepthRange * code01 * code01;
    internal static byte DepthCode(double depth) =>
        (byte)Math.Round(255 * Math.Sqrt(Math.Clamp(double.IsFinite(depth) ? depth : 0, 0, DepthRange) / DepthRange), MidpointRounding.AwayFromZero);

    /// <param name="View">Unit, from the eye to the surface point, grid axes (x east, y north, z up).</param>
    /// <param name="Distance">Metres from the eye.</param>
    /// <param name="Depth">Metres of water under the surface point.</param>
    /// <param name="Lit">The sun's unshadowed share at the surface (0..1).</param>
    /// <param name="Bed">The bed's displayed colour under the surface point (0..1 per channel).</param>
    /// <param name="Path">Metres of water along the view ray, from the surface point to the opaque surface behind it (the page reads it from the
    /// scene depth, as the viewer does), or NaN where the page cannot (nothing was drawn behind: the flat-bed path from <c>Depth</c> is used and the bed
    /// picture is trusted whole).</param>
    internal readonly record struct Inputs(Vec3 View, double Distance, double Depth, double Lit, Vec3 Bed, Vec3 W1, Vec3 W2, Vec3 W3, double Path = double.NaN);

    /// <summary>The bed colour assumed where the bed picture does not stand for what is seen behind the water (<see cref="BedTrust"/> 0).</summary>
    internal const double BedReference = 0.5;
    /// <summary>The thresholds of <see cref="BedTrust"/>: the path's relative difference from the flat-bed path (trusted below the first, not above the second),
    /// the path's sideways run in metres, and the floor of the flat path it is measured against.</summary>
    internal static readonly double[] TrustLength = { 0.05, 0.3 }, TrustLateral = { 0.25, 1.5 };
    internal const double TrustMinFlat = 0.5;

    private static double Smoothstep(double lo, double hi, double x) { double t = Math.Clamp((x - lo) / (hi - lo), 0, 1); return t * t * (3 - 2 * t); }

    /// <summary>How far the bed picture at the surface point (the property texture's <c>bed</c>) stands for the colour the page really has behind the water
    /// there (0..1), once the scene depth is known: 1 where the view ray reaches the bed about as far as a flat bed under the point would put it, and nearly
    /// straight down (the bed texel under the point is then the one seen); 0 where it hits something else (a pit wall, a submerged object) or runs far
    /// sideways. The blend is exact at the bed colour it assumes; where the assumption fails the page assumes <see cref="BedReference"/> instead, which leaves
    /// the water's own effect right and lets whatever is behind show through linearly, instead of a shadow's footprint in the bed picture lighting or
    /// darkening the surface (owner report 2026-12-16, regions 1021,1001 and 1010,1000).</summary>
    internal static double BedTrust(double path, double flat, Vec3 view) {
        double mismatch = Math.Abs(path - flat) / Math.Max(flat, TrustMinFlat);
        double lateral = path * Math.Sqrt(view.X * view.X + view.Y * view.Y);
        return (1 - Smoothstep(TrustLength[0], TrustLength[1], mismatch)) * (1 - Smoothstep(TrustLateral[0], TrustLateral[1], lateral));
    }

    /// <param name="Target">The displayed colour of the water at the bed colour <c>b0</c>.</param>
    /// <param name="Alpha">The water's alpha for the page's blend.</param>
    /// <param name="Color">The water's displayed colour for the page's blend.</param>
    internal readonly record struct Result(Vec3 Target, double Alpha, Vec3 Color);

    private static readonly Vec3 Up = new(0, 0, 1);

    /// <summary>The page's water at one fragment. <paramref name="look"/> is the surface cell's look (its light and tone table), <paramref name="water"/>
    /// its water values, <paramref name="voidLook"/> the grid default's (its light aims the sky table, its tone table undoes it), <paramref name="sky"/> the
    /// look file's sky table.</summary>
    internal static Result Shade(Inputs input, AerialValues look, WaterValues water, AerialValues voidLook, byte[] sky) {
        var v = input.View;
        // 1. E1 along the view path.
        double flat = Math.Clamp(Math.Max(input.Depth, MinThickness) / Math.Max(-v.Z, MinDown), MinThickness, MaxPath);
        double l = double.IsFinite(input.Path) ? Math.Clamp(input.Path, MinThickness, MaxPath) : flat;
        double trust = double.IsFinite(input.Path) ? BedTrust(l, flat, v) : 1;
        double kd = water.Thick, ks = 1 / Math.Max(water.Light.X, WaterFog.LightClamp);
        double inScatter = Math.Pow(Math.Min(kd / (kd + ks) * (1 - Math.Pow(WaterFog.Falloff, (kd + ks) * l)), 1), WaterFog.InScatterExponent);
        double transmittance = Math.Pow(WaterFog.Falloff, l * kd);
        var fog = water.Fog.Map(WaterFog.SrgbToLinear);
        // 2. Fresnel.
        var wavef = WaterSurface.Combine(input.W1, input.W2, input.W3);
        double g1 = water.ReflectAt(v.Dot(input.W1)), g2 = water.ReflectAt(v.Dot((input.W2 + input.W3) * 0.5)), g3 = water.ReflectAt(v.Dot(input.W3));
        double dx = g1 * g1 + g2 * g2 + g3 * g3, dy = water.ReflectAt(v.Dot(wavef));
        double k = Math.Min(1, dx);
        // 3. The reflected sky.
        var lean = new Vec3(wavef.X * water.Lean.X, wavef.Y * water.Lean.Y, wavef.Z);
        var n = Unit(lean);
        var r = v - n * (2 * v.Dot(n));
        var shown = Sky(sky, voidLook.Light, r);
        var radiance = shown.Map(c => WaterFog.SrgbToLinear(voidLook.ToneInverse(c)));
        // 4. The glitter.
        double vdu = Math.Clamp(-2 * v.Z, 0, 1);
        var glintNormal = Unit(Unit(wavef) + Up * (Math.Max(input.Distance, 32) / 32 * (1 - vdu)));
        var glint = Punctual(glintNormal, v * -1, water.Light, water) * water.Sunlit * Math.Clamp(input.Lit, 0, 1);
        // 5. Linear, then displayed.
        var add = fog * (inScatter * (1 - k)) + radiance * (k * dy) + glint;
        double through = transmittance * (1 - k);
        double Displayed(double bed, double extra) {
            double linear = through * WaterFog.SrgbToLinear(look.ToneInverse(Math.Clamp(bed, 0, 1))) + extra;
            return look.ToneForward(WaterFog.LinearToSrgb(Math.Clamp(double.IsNaN(linear) ? 0 : linear, 0, 1)));
        }
        var reference = new Vec3(BedReference, BedReference, BedReference);
        var b0 = reference + (input.Bed - reference) * trust;
        var target = new Vec3(Displayed(b0.X, add.X), Displayed(b0.Y, add.Y), Displayed(b0.Z, add.Z));
        double Slope(double bed, double extra) {
            double lo = Math.Max(bed - SlopeStep, 0), hi = Math.Min(bed + SlopeStep, 1);
            return (Displayed(hi, extra) - Displayed(lo, extra)) / (hi - lo);
        }
        double slope = Math.Clamp((Slope(b0.X, add.X) + Slope(b0.Y, add.Y) + Slope(b0.Z, add.Z)) / 3, 0, 1);
        double alpha = 1 - slope;
        if (alpha < MinAlpha) return new Result(target, alpha, target);
        var color = new Vec3((target.X - slope * b0.X) / alpha, (target.Y - slope * b0.Y) / alpha, (target.Z - slope * b0.Z) / alpha).Clamp(0, 1);
        return new Result(target, alpha, color);
    }

    private static Vec3 Unit(Vec3 v) {
        double length = v.Length;
        return length > 1e-12 && double.IsFinite(length) ? v * (1 / length) : Up;
    }

    /// <summary>The sky table (displayed, 0..1) in a direction, bilinear between its texels as the page's linear sampler reads it: row
    /// <c>8 + 8 dir.z</c>, column <c>7 acos(dir.light) / pi</c>, both clamped to the table.</summary>
    internal static Vec3 Sky(byte[] table, Vec3 light, Vec3 dir) {
        double row = Math.Clamp(Math.Clamp(dir.Z, -1, 1) * 8 + 8, 0, AerialSky.Rows - 1);
        double column = Math.Clamp(Math.Acos(Math.Clamp(dir.Dot(light), -1, 1)) / Math.PI * 7, 0, AerialSky.Columns - 1);
        int r0 = Math.Min((int)Math.Floor(row), AerialSky.Rows - 2), c0 = Math.Min((int)Math.Floor(column), AerialSky.Columns - 2);
        double fr = row - r0, fc = column - c0;
        Vec3 At(int r, int c) { int o = (r * AerialSky.Columns + c) * 3; return new Vec3(table[o], table[o + 1], table[o + 2]) * (1d / 255); }
        return Vec3.Lerp(Vec3.Lerp(At(r0, c0), At(r0, c0 + 1), fc), Vec3.Lerp(At(r0 + 1, c0), At(r0 + 1, c0 + 1), fc), fr);
    }

    /// <summary>The viewer's <c>pbrPunctual</c> specular for metallic 1 times <c>NdotL</c>, clamped to 0..10 per channel, per unit of light.</summary>
    internal static Vec3 Punctual(Vec3 normal, Vec3 toEye, Vec3 light, WaterValues water) {
        var half = Unit(light + toEye);
        double nDotL = Math.Clamp(normal.Dot(light), 0.001, 1);
        double nDotV = Math.Clamp(Math.Abs(normal.Dot(toEye)), 0.001, 1);
        double nDotH = Math.Clamp(normal.Dot(half), 0, 1);
        double vDotH = Math.Clamp(toEye.Dot(half), 0, 1);
        var f0 = water.Base;
        double r90 = Math.Clamp(Math.Max(f0.X, Math.Max(f0.Y, f0.Z)) * 25, 0, 1);
        double schlick = Math.Pow(1 - vDotH, 5);
        var fresnel = f0 + (new Vec3(r90, r90, r90) - f0) * schlick;
        double r = water.Alpha, r2 = r * r;
        double g = 2 * nDotL / (nDotL + Math.Sqrt(r2 + (1 - r2) * nDotL * nDotL)) * (2 * nDotV / (nDotV + Math.Sqrt(r2 + (1 - r2) * nDotV * nDotV)));
        double f = (nDotH * r2 - nDotH) * nDotH + 1;
        double d = r2 / (Math.PI * f * f);
        double common = g * d / (4 * nDotL * nDotV) * nDotL;
        return (fresnel * common).Clamp(0, WaterSurface.PunctualClamp);
    }
}
