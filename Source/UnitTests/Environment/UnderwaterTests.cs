using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Anaximander.Eep;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Eep;

/// <summary>
/// ADR 0087: the sun's leg through the water's surface and the light a submerged receiver is graded by, here just under the surface
/// (<see cref="Thin"/>), where ADR 0087's legs through the water leave the sun whole and the sky at the surface's diffuse transmittance. The oracles are written from
/// the formulas (Snell's law; the unpolarized Fresnel transmittance as a power ratio of the transmitted beam, not as one minus the reflectance the
/// code uses) and, for the light, from the viewer's chain as <see cref="LightingPathTests"/> writes it, with the substitutions of ADR 0087
/// applied by hand.
/// </summary>
[TestFixture, Category("Rendering")]
public class UnderwaterTests {
    private const double N = 1.333;
    /// <summary>A receiver just under the surface: the bend and the surface's losses with no water to cross, so the sun's leg is 1
    /// to 1e-9 and the sky's is the surface's diffuse transmittance, <see cref="Underwater.SkyTransmittance"/>.</summary>
    private const double Thin = 1e-9;
    private static readonly double[] Zeniths = [0, 16.66, 30, 60, 80];

    private static double Rad(double degrees) => degrees * Math.PI / 180;
    private static Vec3 FromZenith(double zenithDegrees, double azimuthDegrees = 25) {
        double z = Rad(zenithDegrees), a = Rad(azimuthDegrees);
        return new Vec3(Math.Sin(z) * Math.Cos(a), Math.Sin(z) * Math.Sin(a), Math.Cos(z));
    }

    /// <summary>The transmitted power ratio from the amplitude coefficients (the transmitted beam's energy over the incident's), averaged over polarizations.</summary>
    private static double TransmittanceOracle(double zenithDegrees) {
        double ci = Math.Cos(Rad(zenithDegrees)), st = Math.Sin(Rad(zenithDegrees)) / N, ct = Math.Sqrt(1 - st * st);
        double ts = 2 * ci / (ci + N * ct), tp = 2 * ci / (N * ci + ct);
        return N * ct / ci * (ts * ts + tp * tp) / 2;
    }

    [Test]
    public void TheSunBendsByTheLawOfSnellAboutTheSameAzimuth() {
        foreach (double zenith in Zeniths) {
            var air = FromZenith(zenith);
            var water = Underwater.Refract(air) ?? throw new AssertionException("a sun above the horizon refracts");
            var l = water.Direction;
            Assert.That(l.Length, Is.EqualTo(1).Within(1e-12), $"unit at {zenith}");
            Assert.That(l.Z, Is.GreaterThan(0));
            double sinI = Math.Sqrt(air.X * air.X + air.Y * air.Y), sinR = Math.Sqrt(l.X * l.X + l.Y * l.Y);
            Assert.That(sinI, Is.EqualTo(N * sinR).Within(1e-12), $"Snell at {zenith}");
            // The same azimuth: the horizontal parts are parallel and point the same way.
            Assert.That(air.X * l.Y - air.Y * l.X, Is.EqualTo(0).Within(1e-12), $"azimuth at {zenith}");
            if (sinI > 0) Assert.That(air.X * l.X + air.Y * l.Y, Is.GreaterThan(0));
        }
        var up = Underwater.Refract(new Vec3(0, 0, 1))!.Value;
        Assert.That(up.Direction, Is.EqualTo(new Vec3(0, 0, 1)), "straight down stays straight");
        // The ground's tangent ratio: a 60 degree zenith is bent to 40.6 degrees (the tabulated value is 40.5).
        Assert.That(Math.Acos(Underwater.Refract(FromZenith(60))!.Value.Direction.Z) * 180 / Math.PI, Is.EqualTo(40.5).Within(0.1));
    }

    [Test]
    public void AGrazingSunBendsToTheCriticalAngleAtMost() {
        var water = Underwater.Refract(FromZenith(89.999))!.Value;
        Assert.That(Math.Asin(Math.Sqrt(water.Direction.X * water.Direction.X + water.Direction.Y * water.Direction.Y)), Is.EqualTo(Math.Asin(1 / N)).Within(1e-4));
        Assert.That(water.Beam, Is.EqualTo(0).Within(1e-4), "no light crosses a horizon-grazing surface");
    }

    [Test]
    public void AnUpSunIsNeededToRefractAnything() {
        Assert.That(Underwater.Refract(new Vec3(1, 0, 0)), Is.Null, "on the horizon");
        Assert.That(Underwater.Refract(new Vec3(0.6, 0, -0.8)), Is.Null, "below it");
        Assert.That(Underwater.Refract(new Vec3(double.NaN, 0, 1)), Is.Null);
    }

    [Test]
    public void TheFresnelTransmittanceIsTheClosedForm() {
        for (double zenith = 0; zenith < 89.95; zenith += 0.55)
            Assert.That(Underwater.Transmittance(Math.Cos(Rad(zenith))), Is.EqualTo(TransmittanceOracle(zenith)).Within(1e-12), $"at {zenith}");
        // A table at its angles; straight on it is 1 - ((n - 1) / (n + 1))^2.
        Assert.That(Underwater.Transmittance(1), Is.EqualTo(1 - Math.Pow((N - 1) / (N + 1), 2)).Within(1e-12));
        foreach (var (zenith, expected) in new[] { (16.66, 0.980), (30.0, 0.979), (60.0, 0.940), (80.0, 0.652) })
            Assert.That(Underwater.Transmittance(Math.Cos(Rad(zenith))), Is.EqualTo(expected).Within(0.0015), $"at {zenith}");
        Assert.That(Underwater.Transmittance(0), Is.EqualTo(0).Within(1e-12), "nothing crosses at grazing");
    }

    [Test]
    public void ABedFlatUnderTheSurfaceReceivesTheFluxThatCrossesIt() {
        // The energy identity: the beam widens, so a horizontal bed gets S T_F cos(theta_i), the flux through the surface.
        foreach (double zenith in Zeniths.Concat([5, 45, 70, 85])) {
            var air = FromZenith(zenith);
            var water = Underwater.Refract(air)!.Value;
            double cosI = Math.Cos(Rad(zenith)), cosR = water.Direction.Z;
            Assert.That(water.Beam, Is.EqualTo(TransmittanceOracle(zenith) * cosI / cosR).Within(1e-12), $"beam at {zenith}");
            Assert.That(water.Facing(new Vec3(0, 0, 1)), Is.EqualTo(TransmittanceOracle(zenith) * cosI).Within(1e-12), $"flux at {zenith}");
            Assert.That(water.Beam, Is.InRange(0, 1));
        }
    }

    [Test]
    public void AFaceCanFaceTheRefractedSunWhileTurnedFromTheAirSun() {
        // A face tilted 45 degrees away from a sun 60 degrees from the zenith: n . l < 0 in air, n . l_r > 0 in the water (40.5 + 45 < 90).
        var air = FromZenith(60, 0);
        double tilt = Rad(45);
        var normal = new Vec3(-Math.Sin(tilt), 0, Math.Cos(tilt));
        Assert.That(normal.Dot(air), Is.LessThan(0));
        var water = Underwater.Refract(air)!.Value;
        Assert.That(normal.Dot(water.Direction), Is.GreaterThan(0.05));
        Assert.That(water.Facing(normal), Is.GreaterThan(0));
        Assert.That(water.Facing(new Vec3(1, 0, 0) * -1), Is.EqualTo(0), "a vertical wall turned from the sun stays dark");
    }

    [Test]
    public void TheBakeAndThePageShareTheIndexOfRefraction() {
        Assert.That(Underwater.Ior, Is.EqualTo(1.333));
        Assert.That(Underwater.Ior, Is.EqualTo(WaterView.Ior));
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Anaximander.slnx"))) dir = dir.Parent;
        var page = File.ReadAllText(Path.Combine(dir?.FullName ?? throw new DirectoryNotFoundException("repository root"), "eng", "map-demo", "view3d-water.js"));
        var match = Regex.Match(page, @"export const IOR = ([0-9.]+)\b");
        Assert.That(match.Success, Is.True, "view3d-water.js exports IOR");
        Assert.That(double.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), Is.EqualTo(Underwater.Ior), "the page's IOR is the bake's");
    }

    [Test]
    public void OnlyARegionWithWaterOverItsTerrainIsWet() {
        Assert.That(Underwater.IsWet((_, _) => 30, 20), Is.False, "ground all above the water");
        Assert.That(Underwater.IsWet((_, _) => 20, 20), Is.False, "ground exactly at the water has no depth");
        Assert.That(Underwater.IsWet((x, y) => x == 255 && y == 255 ? 19.9 : 30, 20), Is.True, "one corner sample under it");
        Assert.That(Underwater.IsWet((_, _) => 5, double.NaN), Is.False);
        Assert.That(Underwater.IsWet((_, _) => double.NaN, 20), Is.False);
    }

    // ---- the light model ----------------------------------------------------------------------------------------------------------------

    private static double S2L(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    private static double L2S(double c) { c = Math.Clamp(c, 0, 1); return c < 0.0031308 ? c * 12.92 : 1.055 * Math.Pow(c, 1 / 2.4) - 0.055; }

    private static EnvironmentFrame Legacy(double elevation, double azimuth = 0) => TestFrames.Fixed(s => s with { SunRotation = TestFrames.Body(elevation, azimuth) });
    private static EnvironmentFrame Hdr(double elevation, double azimuth = 0) =>
        TestFrames.Fixed(s => s with { SunRotation = TestFrames.Body(elevation, azimuth), ProbePresent = true, ProbeAmbiance = 0.5 });
    private static EnvironmentFrame Classic(double elevation, double azimuth = 0) =>
        TestFrames.Fixed(s => s with { SunRotation = TestFrames.Body(elevation, azimuth), ProbePresent = false, ProbeAmbiance = 0 });

    [Test]
    public void TheLegacyAndHdrPathsTakeTheRefractedFacingWhereTheirDirectTermWas() {
        foreach (var frame in new[] { Legacy(30), Hdr(30), Legacy(73.3), Hdr(12, 140) }) {
            Assert.That(frame.Path, Is.Not.EqualTo(LightingPath.Classic));
            var sky = new SkyLight(frame);
            var l = frame.LightDirection;
            var water = Underwater.Refract(l)!.Value;
            var normals = new[] { new Vec3(0, 0, 1), new Vec3(1, 0, 0), new Vec3(-0.6, 0.3, 0.74).Normalized(), new Vec3(0.2, -0.9, 0.3).Normalized() };
            foreach (var n in normals)
                foreach (double shadow in new[] { 0, 0.4, 1 }) {
                    // The sky's own term is the fully shadowed result; the sun's term is the rest.
                    var ambient = sky.Irradiance(n, 1, Thin);
                    Assert.That(ambient.Near(sky.Irradiance(n, 1) * Underwater.SkyTransmittance, 1e-9), Is.True,
                        "just under the surface the sky's term keeps the surface's diffuse transmittance");
                    var submerged = sky.Irradiance(n, shadow, Thin) - ambient;
                    double facing = Math.Min(Math.Max(n.Dot(water.Direction), 0) * water.Beam, 1);
                    var expected = sky.Direct * Math.Min(facing, 1 - shadow);
                    Assert.That(submerged.Near(expected, 1e-9), Is.True, $"{frame.Path} n={n} shadow={shadow}: {submerged} against {expected}");
                }
            // A horizontal bed: the flux through the surface, S T_F cos(theta_i).
            var bed = sky.Irradiance(new Vec3(0, 0, 1), 0, Thin) - sky.Irradiance(new Vec3(0, 0, 1), 1, Thin);
            Assert.That(bed.Near(sky.Direct * (water.Transmittance * l.Z), 1e-9), Is.True, $"{frame.Path}: {bed}");
        }
    }

    [Test]
    public void TheClassicPathTakesTheRefractedFacingInsideItsOwnSrgbMixing() {
        foreach (var frame in new[] { Classic(30), Classic(73.3), Classic(10, 200) }) {
            Assert.That(frame.Path, Is.EqualTo(LightingPath.Classic));
            var sky = new SkyLight(frame);
            var l = frame.LightDirection;
            var water = Underwater.Refract(l)!.Value;
            foreach (var n in new[] { new Vec3(0, 0, 1), new Vec3(0.8, 0.1, 0.5).Normalized(), new Vec3(-0.3, 0.2, 0.9).Normalized() })
                foreach (double lit in new[] { 1, 0.5, 0 }) {
                    // softenLightF.glsl's legacy branch in classic mode with da replaced by the refracted facing.
                    double half = 0.5 * Math.Min(Math.Abs(n.Dot(l)), 1), ambientFacing = 1 - half * half;
                    double da = Math.Min(Math.Max(n.Dot(water.Direction), 0) * water.Beam, 1);
                    double sun = L2S(Math.Min(Math.Pow(da, 1.2), lit));
                    var body = sky.BodyColor;
                    double Amb(double a) => Math.Pow(a + (1 - a) * frame.CloudShadow * 0.5, 0.9) * 0.57 * ambientFacing * Underwater.SkyTransmittance;
                    double Channel(double a, double b) => 1.1 * S2L(Amb(a) * 0.9 + sun * b * 1.35 * 0.7);
                    var expected = new Vec3(Channel(frame.Ambient.X, body.X), Channel(frame.Ambient.Y, body.Y), Channel(frame.Ambient.Z, body.Z));
                    var actual = sky.Irradiance(n, 1 - lit, Thin);
                    Assert.That(actual.Near(expected, 1e-9), Is.True, $"n={n} lit={lit}: {actual} against {expected}");
                }
        }
    }

    [Test]
    public void AGradedSubmergedPointIsTheDryOneWithTheSubstitutedLight() {
        var frame = Legacy(30);
        var grade = new LightGrade(frame, null);
        var colour = new SKColor(120, 140, 90);
        var up = new Vec3(0, 0, 1);
        var dry = grade.Shade(colour, new SurfacePoint(10, 10, 0, up, false));
        var wet = grade.Shade(colour, new SurfacePoint(10, 10, 0, up, false, Depth: Thin));
        Assert.That(wet.Red, Is.LessThan(dry.Red), "T_F cos < cos on a horizontal bed");
        var shadowedWet = grade.ShadeLinear(colour, new SurfacePoint(10, 10, 0, up, false, 1, Depth: Thin));
        Assert.That(shadowedWet.Near(grade.ShadeLinear(colour, new SurfacePoint(10, 10, 0, up, false, 1)) * Underwater.SkyTransmittance, 1e-9), Is.True,
            "in shadow the sun's term is gone either way: the sky's term crosses the surface");
        var linearWet = grade.ShadeLinear(colour, new SurfacePoint(10, 10, 0, up, false, Depth: Thin));
        Assert.That(linearWet.X, Is.LessThan(grade.ShadeLinear(colour, new SurfacePoint(10, 10, 0, up, false)).X));
        var emissive = new SurfacePoint(10, 10, 0, up, true, Depth: 30);
        Assert.That(grade.Shade(colour, emissive), Is.EqualTo(colour), "an emissive surface is its own colour");
    }

    // ---- PBR ----------------------------------------------------------------------------------------------------------------------------

    private static PbrSample Material(double roughness = 0.6, double metallic = 0) => PbrSample.Plain(new Vec3(0.5, 0.35, 0.2), metallic, roughness, new Vec3(0, 0, 1));

    [Test]
    public void ThePbrSunTermTakesTheRefractedDirectionAndTheBeamFactor() {
        foreach (var frame in new[] { Legacy(30), Hdr(30), Legacy(60, 90) }) {
            var pbr = new PbrShade(frame);
            var l = frame.LightDirection;
            var water = Underwater.Refract(l)!.Value;
            var normal = new Vec3(0.2, 0.1, 0.97).Normalized();
            var view = new Vec3(0, 0, 1);
            foreach (var sample in new[] { Material(0.6), Material(0.25, 1), Material(1, 0) with { Normal = normal } }) {
                var (diffuse, specular) = PbrShade.DiffuseSpecular(sample.Base, sample.Metallic);
                var n = sample.Normal;
                // The sun term of pbrBaseLight (non-classic): clamp(n.l (diff + spec), 0, 10) * sunlit * 3 * scol, here at l_r, times the beam's factor.
                var punctual = PbrShade.ConePunctualTerms(diffuse, specular, sample.Roughness, n, view, water.Direction);
                var expected = punctual.Clamped * pbr.Sunlit * (PbrShade.SunScale * water.Beam);
                var withSun = pbr.ShadeLinear(sample, view, 1, depth: Thin);
                var withoutSun = pbr.ShadeLinear(sample, view, 0, depth: Thin);
                Assert.That((withSun - withoutSun).Near(expected, 1e-9), Is.True, $"{frame.Path}: {withSun - withoutSun} against {expected}");
                // Everything else (the sky's terms) is what it was above the water, through the surface's diffuse transmittance.
                Assert.That(withoutSun.Near(pbr.ShadeLinear(sample, view, 0) * Underwater.SkyTransmittance, 1e-9), Is.True);
            }
        }
    }

    [Test]
    public void TheClassicPbrPathKeepsItsSkyAndDimsItsSunByTheBeamInsideTheMixing() {
        var frame = Classic(35);
        var pbr = new PbrShade(frame);
        var sample = Material(0.6);
        var up = new Vec3(0, 0, 1);
        var skyOnly = pbr.ShadeLinear(sample, up, 0, depth: Thin);
        Assert.That(skyOnly.X, Is.LessThan(pbr.ShadeLinear(sample, up, 0).X), "no sun: the sky alone, through the surface");
        var dry = pbr.ShadeLinear(sample, up, 1);
        var wet = pbr.ShadeLinear(sample, up, 1, depth: Thin);
        Assert.That(wet.X + wet.Y + wet.Z, Is.LessThan(dry.X + dry.Y + dry.Z), "the beam and the refracted n.l lose to the air sun on a horizontal bed");
        var sky = pbr.ShadeLinear(sample, up, 0, depth: Thin);
        Assert.That(wet.X + wet.Y + wet.Z, Is.GreaterThan(sky.X + sky.Y + sky.Z), "but the sun still adds light");
        // A dry receiver is the same call as before.
        Assert.That(pbr.ShadeLinear(sample, up, 1, depth: 0), Is.EqualTo(dry));
    }

    [Test]
    public void ThePbrTerrainAndTexelEntriesTakeTheSubmergedLight() {
        var frame = Legacy(40);
        var grade = new LightGrade(frame, null);
        var sample = Material(0.8);
        var dry = grade.ShadePbrTerrainLinear(sample, new SurfacePoint(1, 1, 0, new Vec3(0, 0, 1), false));
        var wet = grade.ShadePbrTerrainLinear(sample, new SurfacePoint(1, 1, 0, new Vec3(0, 0, 1), false, Depth: Thin));
        Assert.That(wet, Is.Not.EqualTo(dry));
        Assert.That(wet.X, Is.LessThan(dry.X));
        var shadowed = grade.ShadePbrTerrainLinear(sample, new SurfacePoint(1, 1, 0, new Vec3(0, 0, 1), false, 1, Depth: Thin));
        Assert.That(shadowed.Near(grade.ShadePbrTerrainLinear(sample, new SurfacePoint(1, 1, 0, new Vec3(0, 0, 1), false, 1)) * Underwater.SkyTransmittance, 1e-9),
            Is.True, "shadowed: the sky's light alone, through the surface");
    }
}
