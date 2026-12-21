using System;
using System.Linq;
using Anaximander.Eep;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Eep;

/// <summary>
/// ADR 0087: the sun's and the sky's legs through the water. The golden vectors were written out independently of the code from the
/// formulas (a short script: rule B's extinction, <c>exp(-K d / cos θr)</c> and <c>0.934 exp(-K 1.193 d)</c> for both development-grid
/// waters at 1, 5, 10 and 40 m under the grid's midday sun, 73.3 degrees up) and pasted here; the sky's two constants are integrated here from the
/// Fresnel power ratio, not taken from the code. The graded surfaces are then written by hand from the viewer's chain (as
/// <see cref="UnderwaterTests"/> writes it) with the golden legs put on the colours, and compared after the display step within one level.
/// </summary>
[TestFixture, Category("Rendering")]
public class UnderwaterLegsTests {
    private const double N = 1.333, Zenith = 90 - 73.3;
    private static readonly double[] Depths = [1, 5, 10, 40];

    private static readonly Vec3 CalmFog = new(0.03, 0.18, 0.28), MurkyFog = new(0.15, 0.35, 0.1);
    private const double CalmDensity = 2, MurkyDensity = 40;

    // ---- the golden vectors (independent write-out) ------------------------------------------------------------------------------------------

    private static readonly Vec3 CalmK = new(0.153058389975, 0.0747867069059, 0.040405414635);
    private static readonly Vec3 MurkyK = new(2.12864210333, 0.808108292701, 2.67088573295);

    /// <summary>The sun's leg and the sky's leg at 1, 5, 10 and 40 m.</summary>
    private static readonly (Vec3 Sun, Vec3 Sky)[] CalmLegs = [
        (new(0.854923029352, 0.926271885871, 0.959466071452), new(0.778117685142, 0.854277341473, 0.890045672272)),
        (new(0.456704278181, 0.681855601949, 0.813107766523), new(0.374833955293, 0.597870234677, 0.733962648657)),
        (new(0.208578797709, 0.46492706191, 0.66114423998), new(0.150428794476, 0.382707513397, 0.576767847562)),
        (new(0.00189269501842, 0.0467239233944, 0.191066643574), new(0.000628468148151, 0.0263285732468, 0.135819941891)),
    ];
    private static readonly (Vec3 Sun, Vec3 Sky)[] MurkyLegs = [
        (new(0.113053168313, 0.437111706059, 0.0648812105861), new(0.0737002660395, 0.356168254798, 0.0385944992107)),
        (new(1.84677373664e-05, 0.0159574020123, 1.14972697996e-06), new(2.85731270884e-06, 0.00753162236609, 1.12522544729e-07)),
        (new(3.41057323433e-10, 0.000254638678982, 1.32187212845e-12), new(8.74115194444e-12, 6.07337638815e-05, 1.35560204199e-14)),
        (new(1.35303651678e-38, 4.20433671494e-15, 3.05321777803e-48), new(7.16529457081e-45, 1.66986037052e-17, 4.14465350086e-56)),
    ];

    private static void Near(Vec3 actual, Vec3 expected, string what) {
        foreach (var (a, e, c) in new[] { (actual.X, expected.X, "r"), (actual.Y, expected.Y, "g"), (actual.Z, expected.Z, "b") })
            Assert.That(a, Is.EqualTo(e).Within(Math.Max(Math.Abs(e) * 1e-9, 1e-300)), $"{what} {c}: {actual} against {expected}");
    }

    private static Vec3 FromZenith(double zenithDegrees, double azimuthDegrees = 0) {
        double z = zenithDegrees * Math.PI / 180, a = azimuthDegrees * Math.PI / 180;
        return new Vec3(Math.Sin(z) * Math.Cos(a), Math.Sin(z) * Math.Sin(a), Math.Cos(z));
    }

    // ---- the sky's constants -------------------------------------------------------------------------------------------------------------------

    /// <summary>The transmitted power ratio from the amplitude coefficients, averaged over polarizations (not one minus the code's reflectance).</summary>
    private static double FresnelPower(double cosI) {
        if (!(cosI > 0)) return 0;
        double st = Math.Sqrt(Math.Max(1 - cosI * cosI, 0)) / N, ct = Math.Sqrt(1 - st * st);
        double ts = 2 * cosI / (cosI + N * ct), tp = 2 * cosI / (N * cosI + ct);
        return N * ct / cosI * (ts * ts + tp * tp) / 2;
    }

    [Test]
    public void TheSkysConstantsAreTheIntegralsOfAUniformSkyThroughTheSurface() {
        // A uniform sky: the irradiance on the surface is weighted by cos θ sin θ dθ over the hemisphere; what crosses is T_F of it; under the water
        // each ray runs 1 / cos θr per metre of depth.
        const int steps = 200_000;
        double incident = 0, crossed = 0, path = 0;
        for (int i = 0; i < steps; ++i) {
            double theta = (i + 0.5) / steps * Math.PI / 2, c = Math.Cos(theta), w = c * Math.Sin(theta);
            double t = FresnelPower(c), sinR = Math.Sin(theta) / N, cosR = Math.Sqrt(1 - sinR * sinR);
            incident += w; crossed += t * w; path += t * w / cosR;
        }
        double transmittance = crossed / incident, meanPath = path / crossed;
        TestContext.Out.WriteLine($"diffuse transmittance {transmittance:0.000000}, mean path {meanPath:0.000000}");
        Assert.That(transmittance, Is.EqualTo(0.934).Within(0.002), "the expected 0.934");
        Assert.That(Underwater.SkyTransmittance, Is.EqualTo(transmittance).Within(0.002));
        Assert.That(Underwater.SkyPath, Is.EqualTo(meanPath).Within(0.002), "the code's path factor (1.19 is it to two places)");
        Assert.That(meanPath, Is.EqualTo(1.19).Within(0.0035), "the two-place figure");
    }

    // ---- rule B --------------------------------------------------------------------------------------------------------------------------------

    [Test]
    public void RuleBGivesEachWaterItsExtinction() {
        Near(Underwater.Extinction(CalmFog, CalmDensity), CalmK, "calm");
        Near(Underwater.Extinction(MurkyFog, MurkyDensity), MurkyK, "murky");
        // A black channel is floored at 1/255 in linear light; the clearest channel loses at the viewer's grey rate.
        Near(Underwater.Extinction(new Vec3(0, 0, 0.5), 10), new Vec3(1.01007001173, 1.01007001173, 0.202027073175), "floored");
        var grey = Underwater.Extinction(new Vec3(0.4, 0.4, 0.4), 3);
        Assert.That(grey.X, Is.EqualTo(3 * Math.Log(1 / 0.98)).Within(1e-12));
        Assert.That(grey.Y, Is.EqualTo(grey.X));
        // From a frame: its own fog.
        var frame = Calm(73.3);
        Near(Underwater.Extinction(frame), CalmK, "calm frame");
        Near(new SkyLight(Murky(73.3)).WaterExtinction, MurkyK, "murky frame");
    }

    [Test]
    public void TheLegsAreTheGoldenVectorsAtEveryDepth() {
        var sun = Underwater.Refract(FromZenith(Zenith, 35))!.Value;
        for (int i = 0; i < Depths.Length; ++i) {
            double d = Depths[i];
            Near(Underwater.SunLeg(CalmK, d, sun), CalmLegs[i].Sun, $"calm sun {d} m");
            Near(Underwater.SkyLeg(CalmK, d), CalmLegs[i].Sky, $"calm sky {d} m");
            Near(Underwater.SunLeg(MurkyK, d, sun), MurkyLegs[i].Sun, $"murky sun {d} m");
            Near(Underwater.SkyLeg(MurkyK, d), MurkyLegs[i].Sky, $"murky sky {d} m");
        }
        // Red goes first in the grid's own water, and the murky water is green and nearly dark by 3 m.
        Assert.That(CalmLegs[2].Sun.X, Is.LessThan(CalmLegs[2].Sun.Y));
        Assert.That(CalmLegs[2].Sun.Y, Is.LessThan(CalmLegs[2].Sun.Z));
        var murky3 = Underwater.SunLeg(MurkyK, 3, sun);
        Assert.That(murky3.Y, Is.GreaterThan(murky3.X * 10));
        Assert.That(murky3.Y, Is.LessThan(0.1));
    }

    // ---- the light paths -----------------------------------------------------------------------------------------------------------------------

    private static EnvironmentFrame With(double elevation, Vec3 fog, double density, bool? probe) => TestFrames.Fixed(
        s => probe is bool p ? s with { SunRotation = TestFrames.Body(elevation, 35), ProbePresent = p, ProbeAmbiance = p ? 0.5 : 0 } : s with { SunRotation = TestFrames.Body(elevation, 35) },
        w => w with { FogColor = fog, FogDensity = density });
    private static EnvironmentFrame Calm(double elevation, bool? probe = null) => With(elevation, CalmFog, CalmDensity, probe);
    private static EnvironmentFrame Murky(double elevation, bool? probe = null) => With(elevation, MurkyFog, MurkyDensity, probe);

    private static double S2L(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    private static double L2S(double c) { c = Math.Clamp(c, 0, 1); return c < 0.0031308 ? c * 12.92 : 1.055 * Math.Pow(c, 1 / 2.4) - 0.055; }
    private static byte Byte(double linear) => (byte)Math.Round(255 * L2S(double.IsNaN(linear) ? 0 : linear), MidpointRounding.AwayFromZero);
    private static SKColor Encode(Vec3 linear) => new(Byte(linear.X), Byte(linear.Y), Byte(linear.Z));

    private static readonly SKColor[] Albedos = [new(120, 140, 90), new(200, 180, 160), new(60, 90, 150), new(255, 255, 255)];
    private static readonly Vec3[] Normals = [new(0, 0, 1), new Vec3(0.5, 0.2, 0.84).Normalized(), new Vec3(-0.7, 0.1, 0.7).Normalized(), new(1, 0, 0)];

    private static void Within(SKColor actual, SKColor expected, string what) {
        Assert.That(Math.Abs(actual.Red - expected.Red), Is.LessThanOrEqualTo(1), $"{what}: {actual} against {expected}");
        Assert.That(Math.Abs(actual.Green - expected.Green), Is.LessThanOrEqualTo(1), $"{what}: {actual} against {expected}");
        Assert.That(Math.Abs(actual.Blue - expected.Blue), Is.LessThanOrEqualTo(1), $"{what}: {actual} against {expected}");
    }

    private static (EnvironmentFrame Frame, (Vec3 Sun, Vec3 Sky)[] Legs, string Name)[] Waters(bool? probe) =>
        [(Calm(73.3, probe), CalmLegs, "calm"), (Murky(73.3, probe), MurkyLegs, "murky")];

    [Test]
    public void TheLegacyAndHdrPathsPutTheLegsOnTheSunlitAndTheAmbientColours([Values(null, true)] bool? probe) {
        int compared = 0;
        foreach (var (frame, legs, name) in Waters(probe)) {
            Assert.That(frame.Path, Is.Not.EqualTo(LightingPath.Classic));
            var grade = new LightGrade(frame, null);
            var display = new DisplayStep(frame);
            var sky = new SkyLight(frame);
            var water = Underwater.Refract(frame.LightDirection)!.Value;
            for (int i = 0; i < Depths.Length; ++i)
                foreach (var albedo in Albedos)
                    foreach (var n in Normals)
                        foreach (double shadow in new[] { 0, 0.5, 1 }) {
                            var (sun, skyLeg) = legs[i];
                            double facing = Math.Min(Math.Max(n.Dot(water.Direction), 0) * water.Beam, 1);
                            double ambient = sky.AmbientIrradiance(n);
                            var irradiance = new Vec3(ambient, ambient, ambient) * skyLeg + sky.Direct * sun * Math.Min(facing, 1 - shadow);
                            var expected = display.Apply(Encode(new Vec3(S2L(albedo.Red / 255d), S2L(albedo.Green / 255d), S2L(albedo.Blue / 255d)) * irradiance));
                            var actual = display.Apply(grade.Shade(albedo, new SurfacePoint(5, 5, 0, n, false, shadow, Depths[i])));
                            Within(actual, expected, $"{frame.Path} {name} {Depths[i]} m {albedo} n={n} shadow={shadow}");
                            ++compared;
                        }
        }
        TestContext.Out.WriteLine($"{compared} graded colours within one level after display");
    }

    [Test]
    public void TheClassicPathPutsTheLegsOnItsColoursInsideItsSrgbMixing() {
        foreach (var (frame, legs, name) in Waters(false)) {
            Assert.That(frame.Path, Is.EqualTo(LightingPath.Classic));
            var grade = new LightGrade(frame, null);
            var display = new DisplayStep(frame);
            var sky = new SkyLight(frame);
            var water = Underwater.Refract(frame.LightDirection)!.Value;
            for (int i = 0; i < Depths.Length; ++i)
                foreach (var albedo in Albedos)
                    foreach (var n in Normals)
                        foreach (double lit in new[] { 1, 0.5, 0 }) {
                            var (sunLeg, skyLeg) = legs[i];
                            double da = Math.Min(Math.Max(n.Dot(water.Direction), 0) * water.Beam, 1);
                            double sun = L2S(Math.Min(Math.Pow(da, 1.2), lit));
                            var amblit = sky.ClassicAmblit(n) * skyLeg;
                            var body = sky.BodyColor * sunLeg;
                            double Channel(double a, double b) => 1.1 * S2L(a * 0.9 + sun * b * 1.35 * 0.7);
                            var irradiance = new Vec3(Channel(amblit.X, body.X), Channel(amblit.Y, body.Y), Channel(amblit.Z, body.Z));
                            var expected = display.Apply(Encode(new Vec3(S2L(albedo.Red / 255d), S2L(albedo.Green / 255d), S2L(albedo.Blue / 255d)) * irradiance));
                            var actual = display.Apply(grade.Shade(albedo, new SurfacePoint(5, 5, 0, n, false, 1 - lit, Depths[i])));
                            Within(actual, expected, $"classic {name} {Depths[i]} m {albedo} n={n} lit={lit}");
                        }
        }
    }

    private static PbrSample Material(double roughness, double metallic, Vec3 normal) => PbrSample.Plain(new Vec3(0.5, 0.35, 0.2), metallic, roughness, normal);

    [Test]
    public void ThePbrSunTermTakesTheSunsLegAndItsSkyTermsTheSkys([Values(null, true)] bool? probe) {
        foreach (var (frame, legs, name) in Waters(probe)) {
            var pbr = new PbrShade(frame);
            var display = new DisplayStep(frame);
            var water = Underwater.Refract(frame.LightDirection)!.Value;
            var view = new Vec3(0, 0, 1);
            foreach (var sample in new[] { Material(0.6, 0, view), Material(0.25, 1, view), Material(1, 0, new Vec3(0.2, 0.1, 0.97).Normalized()) })
                for (int i = 0; i < Depths.Length; ++i) {
                    var (sunLeg, skyLeg) = legs[i];
                    var (diffuse, specular) = PbrShade.DiffuseSpecular(sample.Base, sample.Metallic);
                    var punctual = PbrShade.ConePunctualTerms(diffuse, specular, sample.Roughness, sample.Normal, view, water.Direction);
                    var skyOnly = pbr.ShadeLinear(sample, view, 0) * skyLeg;
                    var sunTerm = punctual.Clamped * pbr.Sunlit * sunLeg * (PbrShade.SunScale * water.Beam);
                    var withSun = pbr.ShadeLinear(sample, view, 1, depth: Depths[i]);
                    var withoutSun = pbr.ShadeLinear(sample, view, 0, depth: Depths[i]);
                    Assert.That(withoutSun.Near(skyOnly, 1e-9), Is.True, $"{frame.Path} {name} {Depths[i]} m: sky {withoutSun} against {skyOnly}");
                    Assert.That((withSun - withoutSun).Near(sunTerm, 1e-9), Is.True, $"{frame.Path} {name} {Depths[i]} m: sun {withSun - withoutSun} against {sunTerm}");
                    Within(display.Apply(Encode(withSun)), display.Apply(Encode(skyOnly + sunTerm)), $"{frame.Path} {name} {Depths[i]} m displayed");
                }
        }
    }

    [Test]
    public void TheClassicPbrPathPutsTheLegsOnItsAmbientAndSunlitColours() {
        static double Combine(double ambient, double sun) => S2L(L2S(ambient) + L2S(sun) * 1.1);
        foreach (var (frame, legs, name) in Waters(false)) {
            Assert.That(frame.Path, Is.EqualTo(LightingPath.Classic));
            var pbr = new PbrShade(frame);
            var display = new DisplayStep(frame);
            var water = Underwater.Refract(frame.LightDirection)!.Value;
            var view = new Vec3(0, 0, 1);
            foreach (var sample in new[] { Material(0.6, 0, view), Material(0.9, 0, new Vec3(0.2, 0.1, 0.97).Normalized()) })
                for (int i = 0; i < Depths.Length; ++i) {
                    var (sunLeg, skyLeg) = legs[i];
                    var n = sample.Normal;
                    var (diffuse, specular) = PbrShade.DiffuseSpecular(sample.Base, sample.Metallic);
                    var irradiance = pbr.Irradiance(n);
                    Vec3 Ambient(Vec3 leg) => (irradiance * leg).Map(c => S2L(c * 0.9)) * diffuse;
                    // The image-based specular, from the dry sky-only result: (Combine(ambient, 0) + specular) times classic's final scale 1.1.
                    var iblSpecular = pbr.ShadeLinear(sample, view, 0) * (1 / 1.1) - Ambient(new Vec3(1, 1, 1));
                    var punctual = PbrShade.ConePunctualTerms(diffuse, specular, sample.Roughness, n, view, water.Direction);
                    double contribution = L2S(Math.Min(Math.Pow(Math.Min(punctual.NdotL * water.Beam, 1), 1.2), 1));
                    var sunContribution = (pbr.Sunlit * sunLeg).Map(c => S2L(contribution * c * 0.7) * Math.PI);
                    var sun = (sunContribution * (punctual.Diffuse + punctual.Specular)).Clamp(0, PbrShade.PunctualClamp);
                    var ambient = Ambient(skyLeg);
                    var expected = (new Vec3(Combine(ambient.X, sun.X), Combine(ambient.Y, sun.Y), Combine(ambient.Z, sun.Z)) + iblSpecular * skyLeg) * 1.1;
                    var actual = pbr.ShadeLinear(sample, view, 1, depth: Depths[i]);
                    Assert.That(actual.Near(expected, 1e-9), Is.True, $"{name} {Depths[i]} m: {actual} against {expected}");
                    var skyExpected = (ambient + iblSpecular * skyLeg) * 1.1;
                    Assert.That(pbr.ShadeLinear(sample, view, 0, depth: Depths[i]).Near(skyExpected, 1e-9), Is.True, $"{name} {Depths[i]} m sky alone");
                    Within(display.Apply(Encode(actual)), display.Apply(Encode(expected)), $"classic PBR {name} {Depths[i]} m displayed");
                }
        }
    }

    [Test]
    public void ADryPointIsLitAsBeforeAndTheEmissiveAndLocalLightsAreNotDimmed() {
        var frame = Calm(40);
        var grade = new LightGrade(frame, null);
        var colour = new SKColor(150, 120, 90);
        foreach (var n in Normals) {
            var dry = grade.ShadeLinear(colour, new SurfacePoint(3, 3, 0, n, false, 0.3));
            Assert.That(grade.ShadeLinear(colour, new SurfacePoint(3, 3, 0, n, false, 0.3, 0)), Is.EqualTo(dry));
            Assert.That(grade.ShadeLinear(colour, new SurfacePoint(3, 3, 0, n, false, 0.3, -4)), Is.EqualTo(dry), "above the water: no legs");
            Assert.That(grade.ShadeLinear(colour, new SurfacePoint(3, 3, 0, n, false, 0.3, double.NaN)), Is.EqualTo(dry));
        }
        Assert.That(grade.Shade(colour, new SurfacePoint(3, 3, 0, Normals[0], true, 0, 40)), Is.EqualTo(colour), "an emissive surface is its own colour");
        var pbr = new PbrShade(frame);
        var glowing = PbrSample.Plain(new Vec3(0.2, 0.2, 0.2), 0, 0.5, new Vec3(0, 0, 1)) with { Emissive = new Vec3(0.3, 0.1, 0.05) };
        var deep = pbr.ShadeLinear(glowing, new Vec3(0, 0, 1), 1, depth: 1000);
        Assert.That(deep.Near(glowing.Emissive, 1e-6), Is.True, $"a deep emissive fragment keeps its own light: {deep}");
    }

    [Test]
    public void TheLightFadesWithDepthRedFirstInTheGridsWater() {
        var frame = Calm(73.3);
        var grade = new LightGrade(frame, null);
        var white = new SKColor(255, 255, 255);
        Vec3 previous = grade.ShadeLinear(white, new SurfacePoint(1, 1, 0, Normals[0], false, 0, 1e-9));
        foreach (double d in new[] { 1.0, 2, 5, 10, 20, 40 }) {
            var lit = grade.ShadeLinear(white, new SurfacePoint(1, 1, 0, Normals[0], false, 0, d));
            Assert.That(lit.X, Is.LessThan(previous.X));
            Assert.That(lit.Y, Is.LessThan(previous.Y));
            Assert.That(lit.Z, Is.LessThan(previous.Z));
            Assert.That(lit.X / lit.Z, Is.LessThan(previous.X / previous.Z), "red goes before blue");
            previous = lit;
        }
    }

    [Test]
    public void ABodyBelowTheHorizonSendsNoDirectLightUnderWater() {
        var frame = TestFrames.Fixed(s => s with { SunRotation = TestFrames.Body(-5, 0), MoonRotation = TestFrames.Body(-30, 0) });
        var sky = new SkyLight(frame);
        Assert.That(sky.SunUnderWater, Is.Null);
        var wall = new Vec3(1, 0, 0);
        var lit = sky.Irradiance(wall, 0, 3);
        var shadowed = sky.Irradiance(wall, 1, 3);
        Assert.That(lit, Is.EqualTo(shadowed));
        Assert.That(lit.Near(sky.Irradiance(wall, 1) * Underwater.SkyLeg(sky.WaterExtinction, 3), 1e-12), Is.True);
    }
}
