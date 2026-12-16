using System;
using System.Collections.Generic;
using System.Linq;

namespace Anaximander.Eep;

/// <summary>
/// The derived, lossy water values the 3D page needs to draw view-dependent water over the baked fallback (ADR 0068; owner decision
/// amended). A pure function of one frame, shipped as one more entry of each look of the look file (<see cref="AerialLookFile"/>,
/// schema 4). As for <see cref="AerialLook"/>, only integer codes leave this class: each value is quantized many-to-one, then moved by -1, 0 or +1
/// steps keyed on that value's own quantized code under the installation's secret salt (ADR 0069), then clamped, so the same frame always gives the
/// same codes, a setting shared by many looks ships as one number, and no setting can be read back exactly.
/// <para>
/// What ships, and nothing else (no raw field, no fresnel parameter, no texture or UUID):
/// <list type="bullet">
/// <item><b>Fog</b>: the water fog colour (stored sRGB 0..1, <c>code / 1024</c>) and <b>thick</b>, how quickly it thickens
/// (<c>water_fog_density</c> on the extinction's log scale, <see cref="AerialLook.ExtOf"/>).</item>
/// <item><b>Reflect</b>: the reflectance-by-viewing-angle curve as a coarse 9-point table over the cosine between the view and a wave normal,
/// <c>-1 + k / 4</c> (the viewer's <c>max(0, cos * fresnel_scale + fresnel_offset)</c>, <c>waterF.glsl</c> <c>calculateFresnelFactors</c>), <c>code / 64</c>
/// (a line fit through the jittered points gives the two parameters only to a few hundredths).</item>
/// <item><b>Lean</b>: how far the reflection normal leans for a given wave, the normal scale as the ratios <c>(x, y) / (2 z)</c> that alone survive the
/// viewer's normalization (<c>waterF.glsl</c> <c>wave_ibl</c>), <c>code / 256</c>.</item>
/// <item><b>Sun</b>: the light's direction (sun or moon) as azimuth (clockwise from north) and elevation in quarters of a degree (owner;
/// sixteenths before): the glitter is a narrow peak, and the look's whole-degree light (<see cref="AerialLook.Light"/>) moves it visibly. The page
/// derives the viewer's <c>waterFogKS</c> from it too.</item>
/// <item><b>Glint</b>: the glitter's base reflectance (linear, three channels), its light colour (<c>sunlit</c>, three channels) and its GGX alpha (the
/// doubled, floored <c>blur_multiplier</c> squared), all seven on a coarse log scale, <see cref="GlintSteps"/> codes per octave (with the jitter
/// neither the blur multiplier nor the sunlight's hue converts back exactly).</item>
/// </list>
/// The reflected sky is the grid default's sky table (owner, 2026-12-14: everything grid-wide uses the grid default).
/// </para>
/// </summary>
internal sealed class WaterLook : IEquatable<WaterLook> {
    internal const int FogMax = 1024, ReflectMax = 4095, LeanMax = 65535, ExtMax = AerialLook.ExtMax;
    /// <summary>Reflectance codes per unit (1/64).</summary>
    internal const int ReflectScale = 64;
    /// <summary>Glint codes per octave and their range: <c>2^(code / GlintSteps - GlintBias)</c>, code 0 standing for 0.</summary>
    internal const int GlintSteps = 16, GlintBias = 24, GlintMax = 48 * GlintSteps;
    /// <summary>Sun codes per degree, and their ranges (azimuth 0 to 359 3/4 degrees, elevation -90 to 90).</summary>
    internal const int SunSteps = 4, AzimuthMax = 360 * SunSteps - 1, ElevationMax = 90 * SunSteps;
    /// <summary>Points of the reflectance table, over the view-normal cosine -1 to 1.</summary>
    internal const int ReflectPoints = 9;
    /// <summary>The smallest normal scale z used for the lean (a flat or upturned scale would divide by nothing).</summary>
    internal const double MinScaleZ = 1d / 512;

    internal int[] Fog { get; }
    internal int Thick { get; }
    internal int[] Reflect { get; }
    internal int[] Lean { get; }
    /// <summary>Azimuth and elevation, quarters of a degree.</summary>
    internal int[] Sun { get; }
    /// <summary>Base reflectance R, G, B; sunlit R, G, B; alpha code.</summary>
    internal int[] Glint { get; }

    private WaterLook(int[] fog, int thick, int[] reflect, int[] lean, int[] sun, int[] glint) {
        Fog = fog; Thick = thick; Reflect = reflect; Lean = lean; Sun = sun; Glint = glint;
    }

    /// <summary>A water look from codes read back from a look file; <see cref="ArgumentException"/> when a code is out of range.</summary>
    internal static WaterLook FromCodes(int[] fog, int thick, int[] reflect, int[] lean, int[] sun, int[] glint) {
        static bool In(int value, int min, int max) => value >= min && value <= max;
        if (fog?.Length != 3 || !fog.All(v => In(v, 0, FogMax))) throw new ArgumentException("fog");
        if (!In(thick, 0, ExtMax)) throw new ArgumentException("thick");
        if (reflect?.Length != ReflectPoints || !reflect.All(v => In(v, 0, ReflectMax))) throw new ArgumentException("reflect");
        if (lean?.Length != 2 || !lean.All(v => In(v, -LeanMax, LeanMax))) throw new ArgumentException("lean");
        if (sun?.Length != 2 || !In(sun[0], 0, AzimuthMax) || !In(sun[1], -ElevationMax, ElevationMax)) throw new ArgumentException("sun");
        if (glint?.Length != 7 || !glint.All(v => In(v, 0, GlintMax))) throw new ArgumentException("glint");
        return new WaterLook((int[])fog.Clone(), thick, (int[])reflect.Clone(), (int[])lean.Clone(), (int[])sun.Clone(), (int[])glint.Clone());
    }

    /// <summary>The sun codes of a unit direction (grid axes).</summary>
    internal static int[] SunCodes(Vec3 direction) {
        double azimuth = Math.Atan2(direction.X, direction.Y) * 180 / Math.PI;
        int az = ((int)Math.Round(azimuth * SunSteps, MidpointRounding.AwayFromZero) % (360 * SunSteps) + 360 * SunSteps) % (360 * SunSteps);
        int el = (int)Math.Round(Math.Asin(Math.Clamp(direction.Z, -1, 1)) * 180 / Math.PI * SunSteps, MidpointRounding.AwayFromZero);
        return new[] { az, Math.Clamp(el, -ElevationMax, ElevationMax) };
    }

    /// <summary>The unit direction of sun codes.</summary>
    internal static Vec3 SunDirection(int azimuth, int elevation) {
        double a = azimuth * Math.PI / (180 * SunSteps), e = elevation * Math.PI / (180 * SunSteps);
        return new Vec3(Math.Sin(a) * Math.Cos(e), Math.Cos(a) * Math.Cos(e), Math.Sin(e));
    }

    /// <summary>The cosine of reflectance point <paramref name="k"/>.</summary>
    internal static double ReflectCosine(int k) => -1 + k * 2d / (ReflectPoints - 1);

    /// <summary>The frame's water look: exact values (<see cref="Exact"/>), quantized, jittered per value under <paramref name="salt"/> and clamped.</summary>
    internal static WaterLook Derive(EnvironmentFrame frame, LookSalt salt) {
        ArgumentNullException.ThrowIfNull(salt);
        var exact = Exact(frame);
        var fog = new[] { Code(exact.Fog.X, 1024, FogMax), Code(exact.Fog.Y, 1024, FogMax), Code(exact.Fog.Z, 1024, FogMax) };
        int thick = ExtCode(exact.Thick);
        var reflect = exact.Reflect.Select(g => Code(g, ReflectScale, ReflectMax)).ToArray();
        var lean = new[] { Signed(exact.Lean.X), Signed(exact.Lean.Y) };
        var sun = SunCodes(exact.Light);
        var glint = new[] { GlintCode(exact.Base.X), GlintCode(exact.Base.Y), GlintCode(exact.Base.Z),
            GlintCode(exact.Sunlit.X), GlintCode(exact.Sunlit.Y), GlintCode(exact.Sunlit.Z), GlintCode(exact.Alpha) };
        // Keyed per value (ADR 0069): the step of a code is that of its own field, position and quantized code under the installation's salt.
        int Step(string field, int index, int code) => salt.Step("anax-water/2 " + field, index, code);
        for (int c = 0; c < 3; ++c) fog[c] = Math.Clamp(fog[c] + Step("fog", c, fog[c]), 0, FogMax);
        thick = Math.Clamp(thick + Step("thick", 0, thick), 0, ExtMax);
        for (int c = 0; c < reflect.Length; ++c) reflect[c] = Math.Clamp(reflect[c] + Step("reflect", c, reflect[c]), 0, ReflectMax);
        for (int c = 0; c < 2; ++c) lean[c] = Math.Clamp(lean[c] + Step("lean", c, lean[c]), -LeanMax, LeanMax);
        sun[0] = ((sun[0] + Step("sun", 0, sun[0])) % (AzimuthMax + 1) + AzimuthMax + 1) % (AzimuthMax + 1);
        sun[1] = Math.Clamp(sun[1] + Step("sun", 1, sun[1]), -ElevationMax, ElevationMax);
        // Code 0 stands for 0 (no glitter) and stays; any other code moves but never to 0.
        for (int c = 0; c < 7; ++c) glint[c] = glint[c] == 0 ? 0 : Math.Clamp(glint[c] + Step("glint", c, glint[c]), 1, GlintMax);
        return new WaterLook(fog, thick, reflect, lean, sun, glint);
    }

    private static int Code(double value, double scale, int max) =>
        double.IsFinite(value) ? Math.Clamp((int)Math.Round(value * scale, MidpointRounding.AwayFromZero), 0, max) : 0;
    private static int Signed(double value) =>
        double.IsFinite(value) ? Math.Clamp((int)Math.Round(value * 256, MidpointRounding.AwayFromZero), -LeanMax, LeanMax) : 0;
    private static int GlintCode(double value) =>
        value <= 0 || !double.IsFinite(value) ? 0 : Math.Clamp((int)Math.Round(GlintSteps * (Math.Log2(value) + GlintBias), MidpointRounding.AwayFromZero), 1, GlintMax);
    internal static double GlintOf(int code) => code <= 0 ? 0 : Math.Pow(2, code / (double)GlintSteps - GlintBias);
    private static int ExtCode(double value) =>
        value <= 0 || !double.IsFinite(value) ? 0 : Math.Clamp((int)Math.Round(128 * (Math.Log2(value) + 24), MidpointRounding.AwayFromZero), 0, ExtMax);

    /// <summary>The water values with no quantization or jitter (the reference's exact form and the error bound).</summary>
    internal static WaterValues Exact(EnvironmentFrame frame) {
        var waves = frame.WaterWaves;
        var fog = frame.WaterFogColor.Clamp(0, 1);
        var reflect = new double[ReflectPoints];
        for (int k = 0; k < ReflectPoints; ++k) reflect[k] = Math.Max(0, ReflectCosine(k) * waves.FresnelScale + waves.FresnelOffset);
        double z = Math.Max(waves.NormalScale.Z, MinScaleZ);
        var lean = (waves.NormalScale.X / (2 * z), waves.NormalScale.Y / (2 * z));
        double roughness = Math.Max(Math.Max(waves.BlurMultiplier, 0) * 2, WaterSurface.MinRoughness);
        return new WaterValues(fog, Math.Max(frame.WaterFogDensity, 0), reflect, lean, frame.LightDirection, WaterSurface.SpecularBase(frame),
            new SkyLight(frame).WaterSunlit, roughness * roughness);
    }

    /// <summary>The values the codes stand for.</summary>
    internal WaterValues Decode() =>
        new(new Vec3(Fog[0], Fog[1], Fog[2]) * (1d / 1024), AerialLook.ExtOf(Thick), Reflect.Select(r => r / (double)ReflectScale).ToArray(), (Lean[0] / 256d, Lean[1] / 256d),
            SunDirection(Sun[0], Sun[1]), new Vec3(GlintOf(Glint[0]), GlintOf(Glint[1]), GlintOf(Glint[2])), new Vec3(GlintOf(Glint[3]), GlintOf(Glint[4]), GlintOf(Glint[5])),
            GlintOf(Glint[6]));

    /// <summary>The codes in file order, joined.</summary>
    internal string Key => string.Join(',', Fog.Append(Thick).Concat(Reflect).Concat(Lean).Concat(Sun).Concat(Glint));

    public bool Equals(WaterLook other) => other != null && Key == other.Key;
    public override bool Equals(object obj) => Equals(obj as WaterLook);
    public override int GetHashCode() => Key.GetHashCode(StringComparison.Ordinal);
}

/// <summary>A water look's values as doubles: the fog colour (stored sRGB), its density, the reflectance table, the reflection lean, the light's
/// direction, the glitter's base reflectance (linear) and light colour, and its GGX alpha.</summary>
internal sealed record WaterValues(Vec3 Fog, double Thick, double[] Reflect, (double X, double Y) Lean, Vec3 Light, Vec3 Base, Vec3 Sunlit, double Alpha) {
    /// <summary>The reflectance root at a view-normal cosine, linear between the table's points (clamped to -1..1).</summary>
    internal double ReflectAt(double cosine) {
        double x = (Math.Clamp(double.IsNaN(cosine) ? 0 : cosine, -1, 1) + 1) * (WaterLook.ReflectPoints - 1) / 2;
        int k = Math.Min((int)Math.Floor(x), WaterLook.ReflectPoints - 2);
        return Reflect[k] + (Reflect[k + 1] - Reflect[k]) * (x - k);
    }
}
