using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Anaximander.Eep;
using NUnit.Framework;

namespace UnitTests.Eep;

/// <summary>
/// The owner's decision of 2026-12-16 (ADR 0064 and 0068 amended, ADR 0069): each shipped value's jitter is keyed on that value's own quantized
/// input alone, with a per-installation secret salt, so settings shared by many looks ship as one coded number and averaging looks gains nothing.
/// </summary>
[TestFixture]
public class LookJitterTests {
    /// <summary>The development grid's situation: 35 looks that differ in their sky (the sun's elevation) and share every water setting and the
    /// sky's densities, display step and reach.</summary>
    private static List<EnvironmentFrame> SharedSettingFrames() =>
        Enumerable.Range(0, 35).Select(i => TestFrames.Fixed(sky => sky with { SunRotation = TestFrames.Sun(4 + 2.2 * i) })).ToList();

    /// <summary>The line fit of one look's reflectance table over the view-normal cosine: the fresnel scale and offset it gives back.</summary>
    private static (double Scale, double Offset) Fit(WaterLook look) {
        var decoded = look.Decode();
        var points = Enumerable.Range(0, WaterLook.ReflectPoints).Where(k => decoded.Reflect[k] > 0).Select(k => (X: WaterLook.ReflectCosine(k), Y: decoded.Reflect[k])).ToList();
        double mx = points.Average(p => p.X), my = points.Average(p => p.Y);
        double scale = points.Sum(p => (p.X - mx) * (p.Y - my)) / points.Sum(p => (p.X - mx) * (p.X - mx));
        return (scale, my - scale * mx);
    }

    [Test]
    public void LooksSharingASettingShipTheSameCodedValueForIt() {
        var frames = SharedSettingFrames();
        var looks = frames.Select(f => AerialLook.Derive(f, TestSalt.Value)).ToList();
        Assert.That(looks.Select(l => l.Key).Distinct().Count(), Is.EqualTo(frames.Count), "the sun makes every look its own");
        void One<T>(string what, Func<AerialLook, T> value) where T : IEnumerable<int> =>
            Assert.That(looks.Select(l => string.Join(',', value(l))).Distinct().Count(), Is.EqualTo(1), what);
        One("ext", l => l.Ext); One("tone", l => l.Tone);
        Assert.That(looks.Select(l => l.Reach).Distinct().Count(), Is.EqualTo(1), "reach");
        Assert.That(looks.Select(l => l.Hdr).Distinct().Count(), Is.EqualTo(1), "hdr");
        One("fog", l => l.Water.Fog); One("reflect", l => l.Water.Reflect); One("lean", l => l.Water.Lean);
        Assert.That(looks.Select(l => l.Water.Thick).Distinct().Count(), Is.EqualTo(1), "thick");
    }

    [Test]
    public void AveragingTheFitsOfManyLooksSharingASettingGainsNothing() {
        var fits = SharedSettingFrames().Select(f => Fit(AerialLook.Derive(f, TestSalt.Value).Water)).ToList();
        var waves = TestFrames.Fixed(s => s).WaterWaves;
        double single = Math.Abs(fits[0].Scale - waves.FresnelScale), singleOffset = Math.Abs(fits[0].Offset - waves.FresnelOffset);
        double meanScale = fits.Average(f => f.Scale), meanOffset = fits.Average(f => f.Offset);
        TestContext.Out.WriteLine($"one look: scale {fits[0].Scale:0.0000} offset {fits[0].Offset:0.0000}; mean of {fits.Count}: scale {meanScale:0.0000} offset {meanOffset:0.0000} " +
            $"(source {waves.FresnelScale} {waves.FresnelOffset}); scale range {fits.Min(f => f.Scale):0.0000} to {fits.Max(f => f.Scale):0.0000}");
        // Every look gives the same fit, so the average is exactly as far from the source as one look: it is no closer.
        foreach (var fit in fits) { Assert.That(fit.Scale, Is.EqualTo(fits[0].Scale).Within(1e-12)); Assert.That(fit.Offset, Is.EqualTo(fits[0].Offset).Within(1e-12)); }
        Assert.That(Math.Abs(meanScale - waves.FresnelScale), Is.GreaterThanOrEqualTo(single - 1e-12));
        Assert.That(Math.Abs(meanOffset - waves.FresnelOffset), Is.GreaterThanOrEqualTo(singleOffset - 1e-12));
    }

    [Test]
    public void EachValuesStepDependsOnItsOwnCodeAndPositionAlone() {
        var salt = TestSalt.Value;
        Assert.That(salt.Step("f", 3, 1234), Is.EqualTo(salt.Step("f", 3, 1234)));
        int[] steps = Enumerable.Range(0, 3000).Select(code => salt.Step("f", 0, code)).ToArray();
        Assert.That(steps.Distinct().Order(), Is.EqualTo(new[] { -1, 0, 1 }));
        // ADR 0064's distribution: one byte of a hash modulo 3, so each step is about a third (86, 85 and 85 of 256).
        foreach (int step in new[] { -1, 0, 1 }) Assert.That(steps.Count(x => x == step), Is.InRange(850, 1150));
        Assert.That(Enumerable.Range(0, 3000).Count(code => salt.Step("f", 1, code) != steps[code]), Is.GreaterThan(1500), "the position is keyed");
        Assert.That(Enumerable.Range(0, 3000).Count(code => salt.Step("g", 0, code) != steps[code]), Is.GreaterThan(1500), "the field is keyed");
    }

    [Test]
    public void DifferentSaltsGiveDifferentCodes() {
        int differing = 0, total = 0;
        foreach (var (name, frame) in AerialLookTests.Frames()) {
            var a = AerialLook.Derive(frame, TestSalt.Value); var b = AerialLook.Derive(frame, TestSalt.Other);
            Assert.That(a.Key, Is.Not.EqualTo(b.Key), name);
            var ca = a.Ext.Concat(a.Scatter).Concat(a.Tone).Concat(a.Water.Reflect).ToArray(); var cb = b.Ext.Concat(b.Scatter).Concat(b.Tone).Concat(b.Water.Reflect).ToArray();
            differing += ca.Zip(cb).Count(p => p.First != p.Second); total += ca.Length;
        }
        Assert.That(differing, Is.GreaterThan(total / 3), "about four ninths of the codes differ between two salts");
        Assert.That(AerialSky.Table(EnvironmentFrame.Default, TestSalt.Value), Is.Not.EqualTo(AerialSky.Table(EnvironmentFrame.Default, TestSalt.Other)));
        Assert.That(AerialLookFile.Write(AerialLookTests.SampleRegions(), EnvironmentFrame.Default, TestSalt.Value),
            Is.Not.EqualTo(AerialLookFile.Write(AerialLookTests.SampleRegions(), EnvironmentFrame.Default, TestSalt.Other)), "so the look file's content address changes with the salt");
        Assert.That(TestSalt.Value.Fingerprint, Is.Not.EqualTo(TestSalt.Other.Fingerprint));
    }

    private static byte[] SaltBytes(string folder) => File.ReadAllBytes(Path.Combine(folder, LookSalt.FileName))[^LookSalt.Size..];

    private static IEnumerable<byte[]> Forms(byte[] salt) {
        yield return salt;
        yield return Encoding.ASCII.GetBytes(Convert.ToHexString(salt));
        yield return Encoding.ASCII.GetBytes(Convert.ToHexStringLower(salt));
        yield return Encoding.ASCII.GetBytes(Convert.ToBase64String(salt));
    }

    private static bool Contains(ReadOnlySpan<byte> haystack, byte[] needle) => haystack.IndexOf(needle) >= 0;

    private static LookSalt Seed(string tag) => LookSalt.FromConfiguration("seed " + tag, "rdb " + tag);

    [Test]
    public void TheSaltIsKeptPrivatelyIsStableAndRestoredFromItsSeedWithOneWarning() {
        var folder = Directory.CreateTempSubdirectory("anax-salt-");
        try {
            var warnings = new List<string>();
            var seed = Seed("a");
            var first = LookSalt.LoadOrCreate(folder.FullName, warnings.Add, seed);
            Assert.That(warnings, Has.Count.EqualTo(1), "created: one warning that says the content addresses can change once");
            Assert.That(warnings[0], Does.Contain("changes once"));
            Assert.That(first.Fingerprint, Is.EqualTo(seed.Fingerprint), "a fresh store is seeded with the derived salt, never a random one");
            string path = Path.Combine(folder.FullName, LookSalt.FileName);
            if (!OperatingSystem.IsWindows()) Assert.That(File.GetUnixFileMode(path), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));
            // The kept copy wins over a later seed: a changed configuration does not move a pinned salt.
            var again = LookSalt.LoadOrCreate(folder.FullName, warnings.Add, Seed("b"));
            Assert.That(warnings, Has.Count.EqualTo(1), "stable across runs, with nothing said");
            Assert.That(again.Fingerprint, Is.EqualTo(first.Fingerprint));
            Assert.That(again.Step("f", 0, 77), Is.EqualTo(first.Step("f", 0, 77)));
            Assert.That(folder.GetFiles().Select(f => f.Name), Is.EqualTo(new[] { LookSalt.FileName }), "no temporary file is left");

            // A damaged, long or missing file is replaced by the seed, each time with one warning.
            var other = Seed("c");
            foreach (var damage in new Action[] { () => File.WriteAllBytes(path, new byte[] { 1, 2, 3 }), () => File.WriteAllBytes(path, new byte[100]), () => File.Delete(path) }) {
                damage();
                warnings.Clear();
                var replaced = LookSalt.LoadOrCreate(folder.FullName, warnings.Add, other);
                Assert.That(warnings, Has.Count.EqualTo(1));
                Assert.That(replaced.Fingerprint, Is.EqualTo(other.Fingerprint));
                Assert.That(replaced.Fingerprint, Is.Not.EqualTo(first.Fingerprint));
                Assert.That(LookSalt.LoadOrCreate(folder.FullName, warnings.Add, seed).Fingerprint, Is.EqualTo(replaced.Fingerprint));
                Assert.That(warnings, Has.Count.EqualTo(1), "the replacement is stable");
                foreach (var form in Forms(SaltBytes(folder.FullName))) Assert.That(Contains(Encoding.UTF8.GetBytes(warnings[0]), form), Is.False, "the warning carries no salt");
            }

            // A place that cannot be written leaves the seed in use for this run, with a warning.
            warnings.Clear();
            string blocked = Path.Combine(folder.FullName, "file");
            File.WriteAllText(blocked, "x");
            Assert.That(LookSalt.LoadOrCreate(Path.Combine(blocked, "inside"), warnings.Add, seed).Fingerprint, Is.EqualTo(seed.Fingerprint));
            Assert.That(warnings, Has.Count.EqualTo(1));
            Assert.That(warnings[0], Does.Contain("this run only"));
        }
        finally { folder.Delete(true); }
    }

    [Test]
    public void TwoFreshStoresOfOneConfigurationGiveOneSaltAndOnePaneRampByteForByte() {
        // Two renders of the same grid and configuration, each into its own disposable processed store, must write the same look values and the same
        // water side-pane ramp (the owner's repeatability report, 2026-12-16: a store used to draw its own random salt, so the two differed by a level).
        var one = Directory.CreateTempSubdirectory("anax-salt-fresh-a-");
        var two = Directory.CreateTempSubdirectory("anax-salt-fresh-b-");
        var three = Directory.CreateTempSubdirectory("anax-salt-fresh-c-");
        try {
            var warnings = new List<string>();
            var first = LookSalt.Resolve(one.FullName, warnings.Add, Master, Rdb);
            var second = LookSalt.Resolve(two.FullName, warnings.Add, Master, Rdb);
            Assert.That(second.Fingerprint, Is.EqualTo(first.Fingerprint));
            foreach (var frame in new[] { EnvironmentFrame.Default, UnitTests.Eep.TestFrames.DenseFog() }) {
                var a = AerialLook.Derive(frame, first);
                var b = AerialLook.Derive(frame, second);
                Assert.That(b.Key, Is.EqualTo(a.Key));
                Assert.That(Anaximander.Tiles3D.PaneRamp.Encode(new[] { b }), Is.EqualTo(Anaximander.Tiles3D.PaneRamp.Encode(new[] { a })));
            }
            Assert.That(AerialSky.Table(EnvironmentFrame.Default, second), Is.EqualTo(AerialSky.Table(EnvironmentFrame.Default, first)));
            // Another configuration is another salt.
            Assert.That(LookSalt.Resolve(three.FullName, warnings.Add, Master + "x", Rdb).Fingerprint, Is.Not.EqualTo(first.Fingerprint));
        }
        finally { one.Delete(true); two.Delete(true); three.Delete(true); }
    }

    private const string Master = "Data Source=db.example;Database=halcyon;User ID=root;Password=hunter2;";
    private const string Rdb = "Database=halcyon;User ID=root;Password=hunter2;";

    [Test]
    public void WithNoProcessedStoreTheSaltIsDerivedFromThePrivateConfigurationAndIsStable() {
        var warnings = new List<string>();
        var first = LookSalt.Resolve(null, warnings.Add, Master, Rdb);
        var second = LookSalt.Resolve(null, warnings.Add, Master, Rdb); // a second start with the same configuration
        Assert.That(second.Fingerprint, Is.EqualTo(first.Fingerprint));
        Assert.That(second.Step("f", 4, 99), Is.EqualTo(first.Step("f", 4, 99)));
        Assert.That(AerialLook.Derive(EnvironmentFrame.Default, second).Key, Is.EqualTo(AerialLook.Derive(EnvironmentFrame.Default, first).Key));
        Assert.That(warnings, Is.Empty, "nothing is stored, so nothing is warned");
        // A different connection string, in either position, or the two strings run together, gives another salt.
        Assert.That(LookSalt.Resolve(null, warnings.Add, Master.Replace("hunter2", "hunter3"), Rdb).Fingerprint, Is.Not.EqualTo(first.Fingerprint));
        Assert.That(LookSalt.Resolve(null, warnings.Add, Master, Rdb.Replace("hunter2", "hunter3")).Fingerprint, Is.Not.EqualTo(first.Fingerprint));
        Assert.That(LookSalt.Resolve(null, warnings.Add, Master + Rdb, "").Fingerprint, Is.Not.EqualTo(first.Fingerprint));
        Assert.That(AerialLook.Derive(EnvironmentFrame.Default, LookSalt.FromConfiguration(Master + "x", Rdb)).Key, Is.Not.EqualTo(AerialLook.Derive(EnvironmentFrame.Default, first).Key));
        // With a processed store a fresh store holds the derived salt, and the kept copy is used whatever the configuration says later.
        var folder = Directory.CreateTempSubdirectory("anax-salt-store-");
        try {
            var stored = LookSalt.Resolve(folder.FullName, warnings.Add, Master, Rdb);
            Assert.That(stored.Fingerprint, Is.EqualTo(first.Fingerprint));
            Assert.That(LookSalt.Resolve(folder.FullName, warnings.Add, "other", "other").Fingerprint, Is.EqualTo(stored.Fingerprint));
        }
        finally { folder.Delete(true); }
    }

    [Test]
    public void TheDerivedSaltAndTheConnectionStringsAreNeverPublishedOrPrinted() {
        var folder = Directory.CreateTempSubdirectory("anax-salt-derived-");
        try {
            var warnings = new List<string>();
            var salt = LookSalt.Resolve(null, warnings.Add, Master, Rdb);
            // The derived key is not observable but through its steps and fingerprint; recompute its bytes the same way to look for them.
            var derived = System.Security.Cryptography.HKDF.DeriveKey(System.Security.Cryptography.HashAlgorithmName.SHA256,
                new[] { Master, Rdb }.SelectMany(v => BitConverter.GetBytes(Encoding.UTF8.GetByteCount(v)).Concat(Encoding.UTF8.GetBytes(v))).ToArray(),
                LookSalt.Size, null, Encoding.ASCII.GetBytes("anaximander look salt v1"));
            Assert.That(salt.Fingerprint, Is.EqualTo(new LookSalt(derived).Fingerprint), "the documented derivation");
            var secrets = Forms(derived).Concat(new[] { Encoding.UTF8.GetBytes(Master), Encoding.UTF8.GetBytes(Rdb), Encoding.UTF8.GetBytes("hunter2") }).ToList();
            string published = Path.Combine(folder.FullName, "tiles");
            var output = new Anaximander.RegionTilesetOutput(published, 2, 16) { LookSalt = salt };
            using (var drape = new SkiaSharp.SKBitmap(new SkiaSharp.SKImageInfo(16, 16, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul))) {
                drape.Erase(SkiaSharp.SKColors.Green);
                output.StageRegion(1000, 1000, UnitTests.Rendering.Fixtures.Terrain((_, _) => 25, 21), drape, null, System.Threading.CancellationToken.None, EnvironmentField.Uniform(EnvironmentFrame.Default));
            }
            Assert.That(output.Commit(new HashSet<(int X, int Y)> { (1000, 1000) }, true, true, null, System.Threading.CancellationToken.None).Failed, Is.False);
            foreach (string file in Directory.GetFiles(published, "*", SearchOption.AllDirectories)) {
                var bytes = File.ReadAllBytes(file);
                foreach (var secret in secrets) Assert.That(Contains(bytes, secret), Is.False, file);
            }
            Assert.That(Directory.GetFiles(folder.FullName, "*", SearchOption.AllDirectories).Any(f => Path.GetFileName(f) == LookSalt.FileName), Is.False, "nothing is persisted");
            foreach (string text in new[] { salt.ToString(), salt.Fingerprint, string.Join('\n', warnings) })
                foreach (var secret in secrets) Assert.That(Contains(Encoding.UTF8.GetBytes(text), secret), Is.False, text);
            Assert.That(warnings, Is.Empty);
        }
        finally { folder.Delete(true); }
    }

    [Test]
    public void NothingPublishedOrPrintedContainsTheSalt() {
        var folder = Directory.CreateTempSubdirectory("anax-salt-out-");
        try {
            var warnings = new List<string>();
            string privateFolder = Path.Combine(folder.FullName, "private");
            var salt = LookSalt.LoadOrCreate(privateFolder, warnings.Add, Seed("published"));
            var forms = Forms(SaltBytes(privateFolder)).ToList();
            string published = Path.Combine(folder.FullName, "tiles");
            var output = new Anaximander.RegionTilesetOutput(published, 2, 16) { LookSalt = salt };
            foreach (var (x, frame) in new[] { (1000, EnvironmentFrame.Default), (1001, TestFrames.DenseFog()) }) {
                using var drape = new SkiaSharp.SKBitmap(new SkiaSharp.SKImageInfo(16, 16, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul));
                drape.Erase(SkiaSharp.SKColors.Green);
                output.StageRegion(x, 1000, UnitTests.Rendering.Fixtures.Terrain((_, _) => 25, 21), drape, null, System.Threading.CancellationToken.None, EnvironmentField.Uniform(frame));
            }
            Assert.That(output.Commit(new HashSet<(int X, int Y)> { (1000, 1000), (1001, 1000) }, true, true, null, System.Threading.CancellationToken.None).Failed, Is.False);
            var files = Directory.GetFiles(published, "*", SearchOption.AllDirectories);
            Assert.That(files.Any(f => Path.GetFileName(f).StartsWith("environment-", StringComparison.Ordinal)), Is.True, "the look file is among them");
            foreach (string file in files) {
                var bytes = File.ReadAllBytes(file);
                foreach (var form in forms) Assert.That(Contains(bytes, form), Is.False, file);
                Assert.That(Contains(bytes, Encoding.ASCII.GetBytes(salt.Fingerprint)), Is.False, file + " carries the fingerprint");
            }
            foreach (string text in new[] { salt.ToString(), string.Join('\n', warnings), salt.Fingerprint })
                foreach (var form in forms) Assert.That(Contains(Encoding.UTF8.GetBytes(text), form), Is.False, text);
            Assert.That(salt.ToString(), Is.EqualTo("LookSalt"));
        }
        finally { folder.Delete(true); }
    }
}
