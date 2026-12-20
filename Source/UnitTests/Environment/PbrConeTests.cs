using System;
using System.Collections.Generic;
using System.Linq;
using Anaximander;
using Anaximander.Eep;
using Anaximander.Geometry;
using NUnit.Framework;

namespace UnitTests.Eep;

/// <summary>
/// The sun's and the local lights' specular averaged over a cone of view directions (ADR 0083's amendment): the
/// precomputed cone table and the widened-lobe closed form against a brute-force average of the exact <c>pbrPunctual</c> specular over many view
/// directions (a Fibonacci spiral over the cone, independent of the table's ring quadrature), judged after the display at the test frames.
/// </summary>
[TestFixture]
public class PbrConeTests {
    private static readonly Vec3 Up = new(0, 0, 1);

    private static Vec3 Norm(Vec3 v) => v * (1 / v.Length);

    /// <summary>The mean of <c>pbrPunctual</c>'s specular over <paramref name="count"/> view directions uniform in solid angle within the roughness's own cone about <paramref name="center"/>.</summary>
    private static Vec3 BruteForceSpecular(Vec3 diffuse, Vec3 specular, double roughness, Vec3 n, Vec3 center, Vec3 l, int count = 60_000) {
        var axis = Norm(center);
        var helper = Math.Abs(axis.Z) > 0.9 ? new Vec3(1, 0, 0) : new Vec3(0, 0, 1);
        var x = Norm(new Vec3(helper.Y * axis.Z - helper.Z * axis.Y, helper.Z * axis.X - helper.X * axis.Z, helper.X * axis.Y - helper.Y * axis.X));
        var y = new Vec3(axis.Y * x.Z - axis.Z * x.Y, axis.Z * x.X - axis.X * x.Z, axis.X * x.Y - axis.Y * x.X);
        double cosCone = Math.Cos(PbrCone.ConeHalfAngle(roughness));
        Vec3 sum = default;
        for (int i = 0; i < count; ++i) {
            double cos = cosCone + (1 - cosCone) * ((i + 0.5) / count), sin = Math.Sqrt(1 - cos * cos), psi = i * 2.399963229728653;
            var v = x * (sin * Math.Cos(psi)) + y * (sin * Math.Sin(psi)) + axis * cos;
            sum += PbrShade.PunctualTerms(diffuse, specular, roughness, n, v, l).Specular;
        }
        return sum * (1d / count);
    }

    /// <summary>The cone terms as they were before ADR 0086, each part worked out whether or not it is used: the single view's
    /// whole <c>pbrPunctual</c> first, then the table, then the widened lobe's whole <c>pbrPunctual</c>.</summary>
    private static PbrShade.Punctual ConeTermsEveryPartWorkedOut(Vec3 diffuseColor, Vec3 specularColor, double roughness, Vec3 n, Vec3 v, Vec3 l) {
        var single = PbrShade.PunctualTerms(diffuseColor, specularColor, roughness, n, v, l);
        if (!(roughness > 0)) return single;
        double cosTilt = Math.Min(Math.Abs(n.Dot(v)), 1);
        double tilt = double.IsNaN(cosTilt) ? Math.PI / 2 : Math.Acos(cosTilt);
        double weight = PbrCone.ToksvigWeight(tilt);
        Vec3 specular = default;
        if (weight < 1) {
            var (a, b) = PbrCone.Lookup(roughness, Math.Acos(Math.Clamp(single.NdotL, 0, 1)));
            double reflectance = Math.Max(specularColor.X, Math.Max(specularColor.Y, specularColor.Z));
            double r90 = Math.Clamp(reflectance * 25, 0, 1);
            specular = new Vec3(specularColor.X * a + (r90 - specularColor.X) * b, specularColor.Y * a + (r90 - specularColor.Y) * b,
                specularColor.Z * a + (r90 - specularColor.Z) * b);
            if (roughness < PbrCone.MinRoughness) specular = single.Specular + (specular - single.Specular) * (roughness / PbrCone.MinRoughness);
        }
        if (weight > 0) {
            var widened = PbrShade.PunctualTerms(diffuseColor, specularColor, roughness, n, v, l, PbrCone.WideningAt(roughness)).Specular;
            specular = weight >= 1 ? widened : specular * (1 - weight) + widened * weight;
        }
        return new PbrShade.Punctual(single.NdotL, single.Diffuse, specular);
    }

    /// <summary>Skipping the single view's specular where it is unused and sharing the geometry between the lobes changes no bit.</summary>
    [Test]
    public void TheConeTermsAreBitIdenticalToTheVersionThatWorkedEveryPartOut() {
        int checkedCount = 0;
        foreach (var (_, baseColor, metallic) in Materials())
            foreach (double roughness in new[] { 0, 0.002, 0.01, 0.0313, 0.05, 0.1, 0.3, 0.5, 0.9, 1 })
                foreach (double tiltDegrees in new[] { 0, 1, 2.9, 4, 8, 14.9, 15, 25, 50, 80 })
                    foreach (double sunHeight in new[] { 3, 17, 45, 80 }) {
                        var (diffuse, specular) = PbrShade.DiffuseSpecular(baseColor, metallic);
                        double tilt = tiltDegrees * Math.PI / 180, azimuth = 0.7;
                        var n = new Vec3(Math.Sin(tilt) * Math.Cos(azimuth), Math.Sin(tilt) * Math.Sin(azimuth), Math.Cos(tilt));
                        var l = SunAt(sunHeight, 2.1);
                        var expected = ConeTermsEveryPartWorkedOut(diffuse, specular, roughness, n, Up, l);
                        var actual = PbrShade.ConePunctualTerms(diffuse, specular, roughness, n, Up, l);
                        Assert.That(actual, Is.EqualTo(expected), $"roughness {roughness}, tilt {tiltDegrees}, sun {sunHeight}");
                        ++checkedCount;
                    }
        Assert.That(checkedCount, Is.GreaterThan(1000));
    }

    private static Vec3 SunAt(double height, double azimuth = 0) => TestFrames.Toward(height, azimuth);

    private static double Display(double linear, double gamma) => DisplayTransform.Display(linear, gamma);

    private static IEnumerable<(string Name, Vec3 Base, double Metallic)> Materials() {
        yield return ("rough gold (F2)", new Vec3(0.9, 0.6, 0.2), 1);
        yield return ("blue metal (F4)", new Vec3(0.2, 0.6, 0.9), 1);
        yield return ("half metal", new Vec3(0.7, 0.7, 0.75), 0.5);
        yield return ("green dielectric (F1)", new Vec3(0.3, 0.6, 0.25), 0);
        yield return ("white dielectric", new Vec3(1, 1, 1), 0);
    }

    /// <summary>
    /// The table (a flat face, the normal along the view, which is every 3D texel and every flat roof in 2D) against the brute-force average over
    /// roughness 0.1 to 1 (each with its own cone), sun heights 10 to 80 degrees, metals and dielectrics: the lit pixel after the display within
    /// 2/255 per channel at the test frames (a legacy-path day frame at each sun height). The check changes only the sun term, so it adds the
    /// difference of the two clamped punctual terms to the shaded value.
    /// </summary>
    [Test]
    public void TheConeTableAgreesWithABruteForceAverageAfterTheDisplay() => CheckTable(new[] { 0.1, 0.15, 0.2, 0.3, 0.4, 0.5, 0.65, 0.8, 1.0 }, 2.0);

    /// <summary>
    /// Roughness below 0.1 (cones under 12 degrees, lobes under a degree wide): the same check with a bar of 5/255. The average there is a step in the
    /// sun's angle as narrow as the lobe, so a sun within a degree of a cone's edge is the table's bilinear interpolation across rows and columns at its
    /// worst (measured 4.2/255 at roughness 0.07 with the sun 10 degrees off the view and the cone 8.4 degrees).
    /// </summary>
    [Test]
    public void TheConeTableBelowTenthRoughnessAgreesWithinFiveOver255() => CheckTable(new[] { 0.04, 0.07 }, 5.0);

    private static void CheckTable(double[] roughnesses, double bar) {
        double worst = 0; string worstAt = null; int count = 0;
        var failures = new List<string>();
        foreach (double height in new double[] { 10, 20, 30, 40, 50, 55, 60, 65, 70, 80 }) {
            var frame = TestFrames.Fixed(s => s with { SunRotation = TestFrames.Sun(height) });
            var shade = new PbrShade(frame);
            Assert.That(shade.Path, Is.EqualTo(LightingPath.Legacy));
            var l = shade.Sky.Direction;
            foreach (var (name, baseColor, metallic) in Materials())
                foreach (double roughness in roughnesses) {
                    var sample = PbrSample.Plain(baseColor, metallic, roughness, Up);
                    var (diffuse, specular) = PbrShade.DiffuseSpecular(baseColor, metallic);
                    var cone = PbrShade.ConePunctualTerms(diffuse, specular, roughness, Up, Up, l);
                    var exact = BruteForceSpecular(diffuse, specular, roughness, Up, Up, l, roughness < 0.2 ? 400_000 : 50_000);
                    var approxLinear = shade.ShadeLinear(sample, Up, 1);
                    var coneTerm = ((cone.Diffuse + cone.Specular) * cone.NdotL).Clamp(0, 10);
                    var exactTerm = ((cone.Diffuse + exact) * cone.NdotL).Clamp(0, 10);
                    var exactLinear = approxLinear + (exactTerm - coneTerm) * shade.Sunlit * PbrShade.SunScale;
                    double d = 0;
                    foreach (var (a, b) in new[] { (approxLinear.X, exactLinear.X), (approxLinear.Y, exactLinear.Y), (approxLinear.Z, exactLinear.Z) })
                        d = Math.Max(d, Math.Abs(Display(a, frame.Gamma) - Display(b, frame.Gamma)));
                    ++count;
                    if (d > worst) { worst = d; worstAt = $"{name}, roughness {roughness}, sun {height}"; }
                    if (d * 255 > bar) failures.Add($"{name}, roughness {roughness}, sun {height}: {d * 255:F2}/255 (cone {cone.Specular}, exact {exact})");
                }
        }
        TestContext.Out.WriteLine($"{count} table cases; largest disagreement after the display {worst * 255:F3}/255 at {worstAt}");
        Assert.That(failures, Is.Empty, string.Join("\n", failures));
    }

    /// <summary>
    /// The closed form alone (Toksvig's widened lobe, <c>alpha'^2 = alpha^2 + c tan^2(thetaC / 2)</c>, c 0.2) for tilted normals (a sphere, a
    /// perturbed normal): recorded, not bounded by 2/255. It cannot be: the average of a narrow lobe over a cone is a smoothed step at the cone's
    /// edge, which a widened GGX lobe does not have. The mean error over random tilts and the finite, non-negative range are asserted.
    /// </summary>
    [Test]
    public void TheWidenedLobeIsTheRecordedClosedFormForTiltedNormals() {
        var rng = new Random(2026);
        var errors = new List<double>();
        var frame = TestFrames.Fixed(s => s with { SunRotation = TestFrames.Sun(60) });
        for (int i = 0; i < 150; ++i) {
            double tilt = (20 + 50 * rng.NextDouble()) * Math.PI / 180, azimuth = 2 * Math.PI * rng.NextDouble();
            var n = new Vec3(Math.Sin(tilt) * Math.Cos(azimuth), Math.Sin(tilt) * Math.Sin(azimuth), Math.Cos(tilt));
            var l = SunAt(10 + 70 * rng.NextDouble(), 360 * rng.NextDouble());
            if (n.Dot(l) < 0.1) continue;
            double roughness = 0.1 + 0.9 * rng.NextDouble();
            var (diffuse, specular) = PbrShade.DiffuseSpecular(new Vec3(0.9, 0.6, 0.2), 1);
            var widened = PbrShade.PunctualTerms(diffuse, specular, roughness, n, Up, l, PbrCone.WideningAt(roughness)).Specular;
            var exact = BruteForceSpecular(diffuse, specular, roughness, n, Up, l, 30_000);
            double nl = n.Dot(l);
            double Shown(double s) => Display(0.05 + 2.1 * nl * s, frame.Gamma);
            errors.Add(Math.Max(Math.Abs(Shown(widened.X) - Shown(exact.X)), Math.Max(Math.Abs(Shown(widened.Y) - Shown(exact.Y)), Math.Abs(Shown(widened.Z) - Shown(exact.Z)))) * 255);
            Assert.That(widened.X, Is.GreaterThanOrEqualTo(0));
        }
        TestContext.Out.WriteLine($"widened lobe, {errors.Count} random tilts: mean {errors.Average():F1}/255, worst {errors.Max():F1}/255");
        Assert.That(errors.Average(), Is.LessThan(20), "the closed form is the right shape on average");
    }

    [Test]
    public void ANormalAlongTheViewIsTheTableAndATiltedOneBlendsToTheWidenedLobeWithoutASeam() {
        var l = SunAt(60);
        var (diffuse, specular) = PbrShade.DiffuseSpecular(new Vec3(0.9, 0.6, 0.2), 1);
        var flat = PbrShade.ConePunctualTerms(diffuse, specular, 0.4, Up, Up, l).Specular;
        var (a, b) = PbrCone.Lookup(0.4, Math.Acos(Up.Dot(l)));
        double r90 = Math.Clamp(0.9 * 25, 0, 1);
        Assert.That(flat.X, Is.EqualTo(0.9 * a + (r90 - 0.9) * b).Within(1e-12));
        // The blend is continuous in the tilt and the widened lobe takes over from 15 degrees.
        Vec3 previous = flat;
        for (double tilt = 0; tilt <= 20; tilt += 0.25) {
            double t = tilt * Math.PI / 180;
            var n = new Vec3(Math.Sin(t), 0, Math.Cos(t));
            var s = PbrShade.ConePunctualTerms(diffuse, specular, 0.4, n, Up, l).Specular;
            Assert.That(Math.Abs(s.X - previous.X), Is.LessThan(0.08), $"tilt {tilt}");
            previous = s;
        }
        var tilted = new Vec3(Math.Sin(0.4), 0, Math.Cos(0.4));
        Assert.That(PbrShade.ConePunctualTerms(diffuse, specular, 0.4, tilted, Up, l).Specular,
            Is.EqualTo(PbrShade.PunctualTerms(diffuse, specular, 0.4, tilted, Up, l, PbrCone.WideningAt(0.4)).Specular));
        Assert.That(PbrCone.ToksvigWeight(0), Is.EqualTo(0));
        Assert.That(PbrCone.ToksvigWeight(15 * Math.PI / 180), Is.EqualTo(1).Within(1e-12));
    }

    [Test]
    public void OnlyTheSunAndLocalLightsAreAveragedTheSkyTermsKeepTheSingleView() {
        // Out of the sun's light (lit share 0) and with no local light, the cone changes nothing: the image-based light and the diffuse keep the view.
        var frame = TestFrames.Fixed(s => s with { SunRotation = TestFrames.Sun(73) });
        var sample = PbrSample.Plain(new Vec3(0.9, 0.6, 0.2), 1, 0.5, Up);
        var cone = new PbrShade(frame).ShadeLinear(sample, Up, 0);
        var single = new PbrShade(frame, coneAveraged: false).ShadeLinear(sample, Up, 0);
        Assert.That(Math.Max(Math.Abs(cone.X - single.X), Math.Max(Math.Abs(cone.Y - single.Y), Math.Abs(cone.Z - single.Z))), Is.EqualTo(0));
        // A local light is averaged too: a point light straight above a flat face lies inside every cone, so the flat gold takes less specular than
        // the single view (the single view sits in the glint's peak, the cone spreads it).
        var lights = SceneLights.Create(new[] { new SceneLight(100, 100, 20, new Vec3(1, 1, 1), 30, 0) });
        var dark = TestFrames.PitchBlack();
        var near = new Vec3(100, 100, 10);
        var coneLit = new PbrShade(dark, lights).ShadeLinear(sample, Up, 1, near);
        var singleLit = new PbrShade(dark, lights, coneAveraged: false).ShadeLinear(sample, Up, 1, near);
        Assert.That(singleLit.X, Is.GreaterThan(coneLit.X));
        Assert.That(coneLit.X, Is.GreaterThan(0));
    }

    [Test]
    public void TheFlatGoldPanelIsNoLongerInTheSunsGlintAtTheDevGridsMiddayFrame() {
        var frame = EnvironmentFrame.Default;
        var shade = new PbrShade(frame);
        var single = new PbrShade(frame, coneAveraged: false);
        foreach (var (name, baseColor, metallic, roughness) in new[] { ("F2", new Vec3(0.9, 0.6, 0.2), 1.0, 0.5), ("F4", new Vec3(0.2, 0.6, 0.9), 0.8, 0.3) }) {
            var sample = PbrSample.Plain(baseColor, metallic, roughness, Up);
            Vec3 Shown(PbrShade s) {
                var linear = s.ShadeLinear(sample, Up, 1);
                return new Vec3(Display(linear.X, frame.Gamma), Display(linear.Y, frame.Gamma), Display(linear.Z, frame.Gamma)) * 255;
            }
            TestContext.Out.WriteLine($"{name} at the default midday frame: single view {Shown(single)}, cone {Shown(shade)}");
            // F2 (roughness 0.5, the full cone) is not clipped by the glint any more (the single view clips its red). F4 (roughness 0.3) has a 36 degree
            // cone, which still holds the sun (17 degrees off the view) and its glint, so it is recorded, not bounded.
            var shown = Shown(shade);
            if (name == "F2") Assert.That(Math.Max(shown.X, Math.Max(shown.Y, shown.Z)), Is.LessThan(250), name);
        }
    }

    /// <summary>
    /// The yaw-averaged live-sprite path lights a PBR fragment with 32 headings of the sun and local-light terms (each now a cone lookup)
    /// and the sky's irradiance. Timed per fragment against the legacy yaw-averaged shading and the PBR path without the cone.
    /// Explicit: timing is measured on a quiet machine.
    /// </summary>
    [Test, Explicit("timing; run on a quiet machine")]
    public void TheYawAveragedSpritePathCostsAboutAsMuchPerFragmentAsItsLegacyTwin() {
        var tableWatch = System.Diagnostics.Stopwatch.StartNew();
        PbrCone.Lookup(0.5, 0.3); // the table is built on first use (once per process, in parallel)
        TestContext.Progress.WriteLine($"cone table first use (build): {tableWatch.Elapsed.TotalMilliseconds:F0} ms");
        var frame = TestFrames.Fixed(s => s with { ProbeAmbiance = 0.5, SunRotation = TestFrames.Body(30, 200) });
        var legacy = new LightGrade(frame, null, yawAveraged: true);
        var withCone = legacy.Pbr;
        var withoutCone = new PbrShade(frame, null, yawAveraged: true, coneAveraged: false);
        var point = SurfacePoint.Flat(100, 100, 30);
        var face = new PbrFaceShading(1, 0.5, new Vec3(0, 0, 0), PbrLightPass.Deferred);
        var surface = new SkiaSharp.SKColor(230, 150, 50);
        var sample = PbrSample.Plain(new Vec3(0.8, 0.3, 0.03), 1, 0.5, Up);
        const int count = 300_000;
        double Time(Func<int, double> shade) {
            double sink = 0;
            for (int i = 0; i < 20_000; ++i) sink += shade(i); // warm-up
            var watch = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < count; ++i) sink += shade(i);
            watch.Stop();
            GC.KeepAlive(sink);
            return watch.Elapsed.TotalMilliseconds * 1e6 / count; // ns per fragment
        }
        double Median(Func<int, double> shade) { var runs = Enumerable.Range(0, 5).Select(_ => Time(shade)).OrderBy(x => x).ToArray(); return runs[2]; }
        double legacyNs = Median(i => legacy.Shade(surface, point).Red);
        double singleNs = Median(i => withoutCone.ShadeLinear(sample, Up, 1).X);
        double coneNs = Median(i => withCone.ShadeLinear(sample, Up, 1).X);
        TestContext.Progress.WriteLine($"yaw-averaged per fragment: legacy {legacyNs:F0} ns, PBR single view {singleNs:F0} ns, PBR cone {coneNs:F0} ns (cone / single {coneNs / singleNs:F2})");
    }

    /// <summary>The cone is 60 degrees from roughness 0.5, shrinks in proportion below it and is none for a perfect mirror.</summary>
    [Test]
    public void TheConeShrinksWithRoughnessToNoneForAMirror() {
        Assert.That(PbrCone.ConeHalfAngle(0), Is.EqualTo(0));
        Assert.That(PbrCone.ConeHalfAngle(0.25) * 180 / Math.PI, Is.EqualTo(30).Within(1e-9));
        Assert.That(PbrCone.ConeHalfAngle(0.5) * 180 / Math.PI, Is.EqualTo(60).Within(1e-9));
        Assert.That(PbrCone.ConeHalfAngle(1) * 180 / Math.PI, Is.EqualTo(60).Within(1e-9));
        Assert.That(PbrCone.WideningAt(0), Is.EqualTo(0));
        Assert.That(PbrCone.WideningAt(0.5), Is.EqualTo(PbrCone.WideningFactor * Math.Pow(Math.Tan(Math.PI / 6), 2)).Within(1e-12));
        // A perfect mirror keeps the single view exactly, flat or tilted.
        var l = SunAt(73);
        var (diffuse, specular) = PbrShade.DiffuseSpecular(new Vec3(0.95, 0.95, 0.95), 1);
        foreach (var n in new[] { Up, new Vec3(Math.Sin(0.3), 0, Math.Cos(0.3)) })
            Assert.That(PbrShade.ConePunctualTerms(diffuse, specular, 0, n, Up, l).Specular,
                Is.EqualTo(PbrShade.PunctualTerms(diffuse, specular, 0, n, Up, l).Specular));
        // The shading is continuous in the roughness through the table's first row and the full cone's start.
        var frame = EnvironmentFrame.Default;
        var shade = new PbrShade(frame);
        double previous = double.NaN;
        for (double roughness = 0; roughness <= 1.0001; roughness += 0.001) {
            var s = shade.ShadeLinear(PbrSample.Plain(new Vec3(0.95, 0.95, 0.95), 1, roughness, Up), Up, 1);
            double shown = Display(s.X, frame.Gamma) * 255;
            if (!double.IsNaN(previous)) Assert.That(Math.Abs(shown - previous), Is.LessThan(9), $"roughness {roughness}"); // steepest where the cone's edge crosses the sun's mirror image (about 6 per 0.001 near roughness 0.11)
            previous = shown;
        }
    }

    /// <summary>The F3 mirror at the dev grid's midday frame is the sky's reflection again, and F2 and F4 (roughness 0.5 and 0.3) lie under their cones.</summary>
    [Test]
    public void TheMirrorReadsSkyBlueAtTheDevGridsMiddayFrame() {
        var frame = EnvironmentFrame.Default;
        Vec3 Shown(Vec3 baseColor, double metallic, double roughness, bool cone) {
            var l = new PbrShade(frame, coneAveraged: cone).ShadeLinear(PbrSample.Plain(baseColor, metallic, roughness, Up), Up, 1);
            return new Vec3(Display(l.X, frame.Gamma), Display(l.Y, frame.Gamma), Display(l.Z, frame.Gamma)) * 255;
        }
        var mirror = Shown(new Vec3(0.95, 0.95, 0.95), 1, 0, true);
        var single = Shown(new Vec3(0.95, 0.95, 0.95), 1, 0, false);
        TestContext.Out.WriteLine($"F3 cone {mirror}, single view {single}");
        Assert.That(mirror, Is.EqualTo(single));
        Assert.That(mirror.Z, Is.GreaterThan(mirror.X + 60), "blue, not white");
        // F2 keeps its full 60 degree cone (roughness 0.5).
        var f2 = Shown(new Vec3(0.9, 0.6, 0.2), 1, 0.5, true);
        Assert.That(f2.X, Is.EqualTo(219.3).Within(3));
    }

    [Test]
    public void TheTableIsFiniteAndNonNegativeEverywhere() {
        for (int row = 0; row < PbrCone.Rows; ++row)
            for (int column = 0; column < PbrCone.Columns; column += 7) {
                var (a, b) = PbrCone.Lookup(PbrCone.RowRoughness(row), column * PbrCone.ColumnStepDegrees * Math.PI / 180);
                Assert.That(double.IsFinite(a) && a >= 0 && double.IsFinite(b) && b >= 0 && b <= a + 1e-9, Is.True, $"row {row}, column {column}: {a}, {b}");
            }
        // Below the table's first row (the 8/255 roughness floor) the first row is read; PbrShade blends it toward the single view.
        Assert.That(PbrCone.Lookup(0.01, 0.3), Is.EqualTo(PbrCone.Lookup(PbrCone.MinRoughness, 0.3)));
    }
}
