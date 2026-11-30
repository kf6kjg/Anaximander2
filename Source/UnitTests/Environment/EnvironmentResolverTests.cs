using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Anaximander.Eep;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Eep;

[TestFixture]
public class EnvironmentResolverTests {
    private readonly List<string> _warnings = new();
    [SetUp] public void Clear() => _warnings.Clear();

    private EnvironmentFrame Resolve(string dayCycle, string overrides = null, long? cycleOversize = null, long? overridesOversize = null) =>
        EnvironmentResolver.Resolve(new EnvironmentInputs(dayCycle, overrides, cycleOversize, overridesOversize), _warnings.Add);

    private static string DefaultCycleText() => TestNotation.Write(TestNotation.Cycle(HalcyonDefaultEnvironment.DayCycle, "Halcyon Day"));
    private static double Elevation(Vec3 direction) => Math.Asin(direction.Z) * 180 / Math.PI;

    [Test]
    public void NothingStoredIsTheDefaultWithoutWarnings() {
        Assert.That(EnvironmentResolver.Resolve(null, _warnings.Add), Is.SameAs(EnvironmentFrame.Default));
        Assert.That(Resolve(null), Is.SameAs(EnvironmentFrame.Default));
        Assert.That(_warnings, Is.Empty);
    }

    [Test]
    public void ExplicitDefaultContentIsRecognisedAsTheDefault() {
        var frame = Resolve(DefaultCycleText());
        Assert.That(frame.IsDefault, Is.True);
        Assert.That(frame.SourceHash, Is.Not.EqualTo(EnvironmentFrame.Default.SourceHash));
        Assert.That(Resolve("<? llsd/notation ?>\n" + DefaultCycleText()).IsDefault, Is.True);
        Assert.That(_warnings, Is.Empty);
    }

    [Test]
    public void ACustomCycleResolvesToItsMiddayFrame() {
        var frame = Resolve(LlsdNotationTests.Fixture("murky-water.llsd"));
        Assert.That(frame.IsDefault, Is.False);
        Assert.That(frame.DayPosition, Is.EqualTo(0.375));
        Assert.That(Elevation(frame.SunDirection), Is.EqualTo(60).Within(1e-3)); // The fixture's rotation has 6 decimals.
        Assert.That(frame.LightDirection, Is.EqualTo(frame.SunDirection));
        Assert.That(frame.WaterFogColor, Is.EqualTo(new Vec3(0.12, 0.2, 0.06)));
        Assert.That(frame.WaterFogDensity, Is.EqualTo(14));
        Assert.That(frame.HazeDensity, Is.EqualTo(3));
        Assert.That(frame.OverridesApplied, Is.False);
        Assert.That(_warnings, Is.Empty);
    }

    [Test]
    public void ANightCycleLightsFromTheMoonOrStraightDown() {
        var frame = Resolve(LlsdNotationTests.Fixture("night-only.llsd"));
        Assert.That(frame.DayPosition, Is.EqualTo(0.5));
        Assert.That(frame.SunUp, Is.False);
        Assert.That(frame.MoonUp, Is.True);
        Assert.That(frame.LightDirection, Is.EqualTo(frame.MoonDirection));
    }

    [TestCase("{'type':'daycycle'")]
    [TestCase("not notation")]
    [TestCase("{'type':'daycycle','tracks':[[],[]],'frames':{}}")]
    [TestCase("[rnan]")]
    [TestCase("{'tracks':[[{'key_keyframe':r0,'key_name':'w'}],[{'key_keyframe':r0,'key_name':'s'}]],'frames':{'w':{'type':'water','water_fog_color':[r0,r0,r0],'water_fog_density':r1},'s':{'type':'sky','sun_rotation':[r0,r0,r0,r0],'moon_rotation':[r0,r0,r0,r1],'sunlight_color':[r1,r1,r1],'gamma':r1,'max_y':r1,'cloud_shadow':r0}}}")]
    public void UnusableCycleFallsBackToTheDefaultWithOneWarning(string text) {
        var frame = Resolve(text);
        Assert.That(frame.IsDefault, Is.True);
        Assert.That(frame.HasSameValues(EnvironmentFrame.Default));
        Assert.That(_warnings, Has.Count.EqualTo(1));
        Assert.That(_warnings[0], Does.Contain("default day cycle"));
        Assert.That(_warnings[0], Does.Not.Contain(text));
    }

    [Test]
    public void OversizedTextIsNotParsedAndWarns() {
        var frame = Resolve(null, null, cycleOversize: 600_000, overridesOversize: 700_000);
        Assert.That(frame.IsDefault, Is.True);
        Assert.That(_warnings, Has.Count.EqualTo(2));
        Assert.That(frame.SourceHash, Is.Not.EqualTo(EnvironmentFrame.Default.SourceHash));
        // Over 512 KiB of text that reaches the resolver anyway is refused by the parser.
        _warnings.Clear();
        Assert.That(Resolve(new string(' ', 600_000)).IsDefault, Is.True);
        Assert.That(_warnings, Has.Count.EqualTo(1));
    }

    [Test]
    public void ScriptWaterOverridesApplyToTheDefaultCycle() {
        var frame = Resolve(null, LlsdNotationTests.Fixture("overrides-red-water.llsd"));
        Assert.That(frame.IsDefault, Is.False);
        Assert.That(frame.OverridesApplied, Is.True);
        Assert.That(frame.WaterFogColor, Is.EqualTo(new Vec3(0.6, 0.1, 0.1)));
        Assert.That(frame.WaterFogDensity, Is.EqualTo(6));
        Assert.That(frame.DayPosition, Is.EqualTo(EnvironmentFrame.Default.DayPosition));
        Assert.That(frame.SunDirection, Is.EqualTo(EnvironmentFrame.Default.SunDirection));
        Assert.That(_warnings, Is.Empty);
    }

    [Test]
    public void ScriptSkyOverridesLayerBeforeTheMiddaySearch() {
        // The overridden sun is fixed all day, so the search falls back to 0.5: the default's sunset frame, with the overrides.
        var frame = Resolve(null, LlsdNotationTests.Fixture("overrides-fixed-sun.llsd"));
        Assert.That(frame.DayPosition, Is.EqualTo(0.5));
        Assert.That(Elevation(frame.SunDirection), Is.EqualTo(45).Within(1e-3));
        Assert.That(frame.HazeDensity, Is.EqualTo(2.5)); // Slot '1' legacy_haze, merged key by key.
        Assert.That(frame.HazeHorizon, Is.EqualTo(HalcyonDefaultEnvironment.Sunset.HazeHorizon));
        Assert.That(frame.Gamma, Is.EqualTo(HalcyonDefaultEnvironment.Sunset.Gamma)); // Slot '3' is not the ground track.
        Assert.That(frame.SunlightColor, Is.EqualTo(HalcyonDefaultEnvironment.Sunset.SunlightColor));
        Assert.That(frame.WaterFogDensity, Is.EqualTo(9));
    }

    [Test]
    public void TheTrackSlotBeatsAll() {
        var frame = Resolve(LlsdNotationTests.Fixture("murky-water.llsd"), "{'sky':{'1':{'gamma':r3},'all':{'gamma':r5,'max_y':r700}}}");
        Assert.That(frame.Gamma, Is.EqualTo(3));
        Assert.That(frame.MaxY, Is.EqualTo(700));
    }

    [TestCase("{'sky':{'5':{'gamma':r1}}}")]
    [TestCase("{'clouds':{}}")]
    [TestCase("{'water':{'water_fog_density':i3}}")]
    [TestCase("{'water':{'water_fog_color':[r1,r1]}}")]
    [TestCase("{'sky':{'all':{'sun_rotation':[r0,r0,r0,r0]}}}")]
    [TestCase("{'sky':{'all':{'legacy_haze':r1}}}")]
    [TestCase("{'sky':{'all':r1}}")]
    [TestCase("[r1]")]
    [TestCase("{'water':")]
    public void BadOverridesAreIgnoredWithAWarning(string overrides) {
        var plain = Resolve(LlsdNotationTests.Fixture("clear-water.llsd"));
        _warnings.Clear();
        var frame = Resolve(LlsdNotationTests.Fixture("clear-water.llsd"), overrides);
        Assert.That(frame.HasSameValues(plain));
        Assert.That(frame.OverridesApplied, Is.False);
        Assert.That(_warnings, Has.Count.EqualTo(1));
        Assert.That(_warnings[0], Does.Contain("script overrides"));
    }

    [Test]
    public void UnusedOverrideKeysAndOtherTracksChangeNothing() {
        var frame = Resolve(null, "{'sky':{'2':{'gamma':r9},'all':{'cloud_color':[r1,r1,r1],'star_brightness':r9}},'water':{'underwater_fog_mod':r3,'scale_below':r0.9}}");
        Assert.That(frame.IsDefault, Is.True);
        Assert.That(_warnings, Is.Empty);
    }

    [Test]
    public void InvalidCycleWithValidOverridesUsesTheDefaultCycleUnderTheOverrides() {
        var frame = Resolve("{'broken'", LlsdNotationTests.Fixture("overrides-red-water.llsd"));
        Assert.That(frame.WaterFogColor, Is.EqualTo(new Vec3(0.6, 0.1, 0.1)));
        Assert.That(frame.SunDirection, Is.EqualTo(EnvironmentFrame.Default.SunDirection));
        Assert.That(_warnings, Has.Count.EqualTo(1));
    }

    [Test]
    public void CancellationPropagatesInsteadOfFallingBack() {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => EnvironmentResolver.Resolve(
            new EnvironmentInputs(LlsdNotationTests.Fixture("murky-water.llsd"), null), _warnings.Add, cancelled.Token));
        Assert.Throws<OperationCanceledException>(() => EnvironmentResolver.Resolve(EnvironmentInputs.None, _warnings.Add, cancelled.Token));
        Assert.That(_warnings, Is.Empty);
    }

    [Test]
    public void SourceHashFollowsContentOnly() {
        string murky = LlsdNotationTests.Fixture("murky-water.llsd");
        var hashes = new[] {
            new EnvironmentInputs(null, null), new EnvironmentInputs(murky, null), new EnvironmentInputs(murky + " ", null),
            new EnvironmentInputs(null, murky), new EnvironmentInputs(murky, murky), new EnvironmentInputs(null, null, 600_000),
            new EnvironmentInputs(null, null, 600_001), new EnvironmentInputs(null, null, null, 600_000), new EnvironmentInputs("", null),
        }.Select(i => Convert.ToHexString(i.Hash())).ToArray();
        Assert.That(hashes.Distinct().Count(), Is.EqualTo(hashes.Length));
        Assert.That(new EnvironmentInputs(murky, null).Hash(), Is.EqualTo(new EnvironmentInputs(new string(murky.ToCharArray()), null).Hash()));
    }

    [Test]
    public void TheSharedDefaultIsImmutableByConstruction() {
        // A frame copies the hash it is given, and the static default cycle cannot be altered through its lists.
        byte[] hash = new byte[32];
        var frame = EnvironmentFrame.FromCycle(HalcyonDefaultEnvironment.DayCycle, hash, overridesApplied: false);
        hash[0] = 9;
        Assert.That(frame.SourceHash[0], Is.EqualTo(0));
        Assert.That(frame.With(isDefault: true).SourceHash, Is.EqualTo(frame.SourceHash));
        Assert.Throws<NotSupportedException>(() =>
            ((IList<Keyframe<SkySettings>>)HalcyonDefaultEnvironment.DayCycle.Sky).Add(default));
        Assert.Throws<NotSupportedException>(() =>
            ((IList<Keyframe<WaterSettings>>)HalcyonDefaultEnvironment.DayCycle.Water)[0] = default);
        Assert.That(EnvironmentFrame.Default.SourceHash, Is.EqualTo(EnvironmentInputs.None.Hash()));
    }

    // ---- frame codec

    [Test]
    public void FrameCodecRoundTrips() {
        foreach (var frame in new[] { EnvironmentFrame.Default, Resolve(LlsdNotationTests.Fixture("murky-water.llsd")),
                Resolve(LlsdNotationTests.Fixture("night-only.llsd")), Resolve(null, LlsdNotationTests.Fixture("overrides-fixed-sun.llsd")) }) {
            byte[] bytes = EnvironmentFrameCodec.Encode(frame);
            Assert.That(bytes, Has.Length.EqualTo(EnvironmentFrameCodec.EncodedBytes));
            var decoded = EnvironmentFrameCodec.Decode(bytes);
            Assert.That(decoded.HasSameValues(frame) && decoded.IsDefault == frame.IsDefault && decoded.OverridesApplied == frame.OverridesApplied);
            Assert.That(decoded.DayPosition, Is.EqualTo(frame.DayPosition));
            Assert.That(decoded.SourceHash, Is.EqualTo(frame.SourceHash));
            Assert.That(EnvironmentFrameCodec.Encode(decoded), Is.EqualTo(bytes));
        }
    }

    [Test]
    public void FrameCodecRefusesCorruption() {
        byte[] good = EnvironmentFrameCodec.Encode(Resolve(LlsdNotationTests.Fixture("murky-water.llsd")));
        byte[] Changed(Action<byte[]> change) { var copy = (byte[])good.Clone(); change(copy); return copy; }
        void Double(byte[] bytes, int index, double value) => BitConverter.TryWriteBytes(bytes.AsSpan(13 + index * 8), value);
        var corrupt = new[] {
            good[..^1], good.Concat(new byte[1]).ToArray(), Changed(b => b[0] = (byte)'X'), Changed(b => b[4] = 99), Changed(b => b[8] |= 0x20),
            Changed(b => b[8] ^= 2), Changed(b => b[9] = 2), Changed(b => Double(b, 0, double.NaN)), Changed(b => Double(b, 0, 1.5)),
            Changed(b => Double(b, 1, 2)), Changed(b => Double(b, 33, 0)), Changed(b => Double(b, 30, 1.5)),
        };
        foreach (var bytes in corrupt) Assert.Throws<InvalidDataException>(() => EnvironmentFrameCodec.Decode(bytes));
    }

    // ---- E1 water function

    private static EnvironmentFrame Water(double r, double g, double b, double density, Vec3? light = null) {
        var murky = Resolve(LlsdNotationTests.Fixture("murky-water.llsd"), _ => { });
        return new EnvironmentFrame {
            SourceHash = murky.SourceHash, SunDirection = light ?? murky.SunDirection, MoonDirection = murky.MoonDirection, SunUp = true,
            LightDirection = light ?? murky.LightDirection, WaterFogColor = new Vec3(r, g, b), WaterFogDensity = density,
        };
    }
    private static EnvironmentFrame Resolve(string text, Action<string> warn) => EnvironmentResolver.Resolve(new EnvironmentInputs(text, null), warn);

    // An independent transcription of the documented Firestorm form, for the tests only.
    internal static SKColor ExpectedShade(SKColor surface, double depth, Vec3 fog, double density, double lightEast) {
        static double ToLinear(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        static double ToSrgb(double c) => c <= 0.0031308 ? 12.92 * c : 1.055 * Math.Pow(c, 1 / 2.4) - 0.055;
        double l = Math.Max(depth, 0.1), ks = 1 / Math.Max(lightEast, 0.3);
        double L = Math.Pow(Math.Min(density / (density + ks) * (1 - Math.Pow(0.98, (density + ks) * l)), 1), 1 / 1.7);
        double D = Math.Pow(0.98, l * density);
        byte C(byte s, double f) => (byte)Math.Round(Math.Clamp(ToSrgb(ToLinear(s / 255d) * D + ToLinear(f) * L), 0, 1) * 255, MidpointRounding.AwayFromZero);
        return new SKColor(C(surface.Red, fog.X), C(surface.Green, fog.Y), C(surface.Blue, fog.Z), surface.Alpha);
    }

    /// <summary>The same for a lit surface handed over in linear light, unclamped (ADR 0049 amendment, L4).</summary>
    internal static SKColor ExpectedShadeLinear(Vec3 surface, double depth, Vec3 fog, double density, double lightEast, byte alpha = 255) {
        static double ToLinear(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        static double ToSrgb(double c) => c <= 0.0031308 ? 12.92 * c : 1.055 * Math.Pow(c, 1 / 2.4) - 0.055;
        double l = Math.Max(depth, 0.1), ks = 1 / Math.Max(lightEast, 0.3);
        double L = Math.Pow(Math.Min(density / (density + ks) * (1 - Math.Pow(0.98, (density + ks) * l)), 1), 1 / 1.7);
        double D = Math.Pow(0.98, l * density);
        byte C(double s, double f) => (byte)Math.Round(ToSrgb(Math.Clamp(s * D + ToLinear(f) * L, 0, 1)) * 255, MidpointRounding.AwayFromZero);
        return new SKColor(C(surface.X, fog.X), C(surface.Y, fog.Y), C(surface.Z, fog.Z), alpha);
    }

    [Test]
    public void WaterFogMatchesTheDocumentedFormula() {
        var frame = Water(0.12, 0.2, 0.06, 14);
        Assert.That(WaterFog.LightScatter(frame), Is.EqualTo(1 / frame.LightDirection.X)); // East component 0.5 of a 60-degree eastern sun.
        foreach (double depth in new[] { 0, 0.05, 0.1, 0.5, 1, 3, 10, 40, 200 })
            foreach (var surface in new[] { new SKColor(165, 137, 118), new SKColor(255, 255, 255, 128), new SKColor(0, 0, 0) })
                Assert.That(WaterFog.Shade(surface, depth, frame), Is.EqualTo(ExpectedShade(surface, depth, frame.WaterFogColor, 14, frame.LightDirection.X)),
                    $"depth {depth}");
    }

    [Test]
    public void WaterFogHasAMinimumThicknessKeepsAlphaAndFadesTowardTheFogWithDepth() {
        var frame = Water(0.6, 0.1, 0.1, 6);
        var sand = new SKColor(200, 190, 150, 77);
        Assert.That(WaterFog.Shade(sand, 0, frame), Is.EqualTo(WaterFog.Shade(sand, 0.1, frame)));
        Assert.That(WaterFog.Shade(sand, -5, frame), Is.EqualTo(WaterFog.Shade(sand, 0.1, frame)));
        Assert.That(WaterFog.Shade(sand, double.NaN, frame), Is.EqualTo(WaterFog.Shade(sand, 0.1, frame)));
        Assert.That(WaterFog.Shade(sand, 7, frame).Alpha, Is.EqualTo(77));
        var deep = WaterFog.Shade(sand, 1000, frame);
        Assert.That(WaterFog.Shade(new SKColor(0, 0, 0), 1000, frame), Is.EqualTo(new SKColor(deep.Red, deep.Green, deep.Blue)));
        // In-scatter alone (a black bed) only grows with depth; transmittance alone (black fog) only shrinks.
        var black = new SKColor(0, 0, 0);
        var noFog = Water(0, 0, 0, 6);
        SKColor previousScatter = WaterFog.Shade(black, 0.1, frame), previousTransmit = WaterFog.Shade(sand, 0.1, noFog);
        foreach (double depth in new[] { 1, 2, 5, 10, 20, 50 }) {
            var scatter = WaterFog.Shade(black, depth, frame);
            var transmit = WaterFog.Shade(sand, depth, noFog);
            Assert.That(scatter.Red >= previousScatter.Red && scatter.Green >= previousScatter.Green && scatter.Blue >= previousScatter.Blue, $"depth {depth}");
            Assert.That(transmit.Red <= previousTransmit.Red && transmit.Green <= previousTransmit.Green && transmit.Blue <= previousTransmit.Blue, $"depth {depth}");
            previousScatter = scatter; previousTransmit = transmit;
        }
        Assert.That(WaterFog.Shade(sand, 0.1, noFog).Red, Is.EqualTo(sand.Red).Within(2)); // Shallow water barely veils the bed.
        Assert.That(deep.Red, Is.GreaterThan(deep.Green)); // Red fog reads red when deep.
    }

    [Test]
    public void WaterFogUsesTheClampedEastComponentOfTheLight() {
        var west = Water(0.1, 0.3, 0.4, 3, light: new Vec3(-0.6, 0, 0.8));
        var down = Water(0.1, 0.3, 0.4, 3, light: new Vec3(0, 0, -1));
        var east = Water(0.1, 0.3, 0.4, 3, light: new Vec3(0.8, 0, 0.6));
        Assert.That(WaterFog.LightScatter(west), Is.EqualTo(1 / 0.3));
        Assert.That(WaterFog.LightScatter(down), Is.EqualTo(1 / 0.3));
        Assert.That(WaterFog.LightScatter(east), Is.EqualTo(1 / 0.8));
    }
}
