using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.Eep;
using NUnit.Framework;

namespace UnitTests.Eep;

/// <summary>The grid's default environment (ADR 0066): read from the asset server, kept, and the built-in transcription only as a loud fallback.</summary>
[TestFixture]
public class GridDefaultEnvironmentTests {
    private sealed class Clock : TimeProvider {
        private long _ticks;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, (long)by.TotalMilliseconds);
    }

    private static readonly Guid Map = Guid.Parse("f00d1e55-0000-4000-8000-000000000002");

    private static byte[] Asset(string text) => Encoding.UTF8.GetBytes("<? llsd/notation ?>\n" + text);
    private static string GridDay() => LlsdNotationTests.Fixture("murky-water.llsd").Replace("'water_fog_density':r14.0}", $"'water_fog_density':r14.0,'normal_map':u{Map}}}");

    private sealed class Grid {
        internal readonly List<string> Warnings = new(), Infos = new();
        internal int Reads;
        internal Guid? LastId;
        internal Func<(byte[], int)?> Answer = () => null;
        internal readonly Clock Clock = new();
        internal GridDefaultEnvironment Default;
        internal Grid() {
            Default = new GridDefaultEnvironment((id, _) => { Interlocked.Increment(ref Reads); LastId = id; return Task.FromResult(Answer()); }, Warnings.Add, Clock, Infos.Add);
        }
    }

    [Test]
    public async Task TheGridsDefaultDayCycleIsReadOnceAndItsFrameFollowsIt() {
        var grid = new Grid { Answer = () => (Asset(GridDay()), GridDefaultEnvironment.SettingsAssetType) };
        var first = await grid.Default.GetAsync();
        var second = await grid.Default.GetAsync();
        Assert.That(second, Is.SameAs(first));
        Assert.That(grid.Reads, Is.EqualTo(1));
        Assert.That(grid.LastId, Is.EqualTo(Guid.Parse("9d9d1bce-5423-5afe-b01a-ef4cef2cca61")));
        Assert.That(grid.Warnings, Is.Empty);
        Assert.That(grid.Infos, Has.Count.EqualTo(1));
        Assert.That(first.FromGrid);
        Assert.That(first.Frame.IsDefault);
        Assert.That(first.Frame.WaterFogDensity, Is.EqualTo(14), "the grid's water, not the built-in's");
        Assert.That(first.Frame.WaterWaves.NormalMap, Is.EqualTo(Map), "the grid's normal map, not the built-in's");
        Assert.That(first.Frame.HasSameValues(EnvironmentFrame.Default), Is.False);
        Assert.That(grid.Default.Current, Is.SameAs(first));
    }

    [Test]
    public async Task TheSameAssetIsTheSameFrameAndAChangedOneIsADifferentHash() {
        var a = DefaultEnvironment.FromAsset(Asset(GridDay()));
        var b = DefaultEnvironment.FromAsset(Asset(GridDay()));
        var c = DefaultEnvironment.FromAsset(Asset(GridDay().Replace("r14.0", "r13.0")));
        Assert.That(b.Frame.SourceHash, Is.EqualTo(a.Frame.SourceHash));
        Assert.That(c.Frame.SourceHash, Is.Not.EqualTo(a.Frame.SourceHash));
        Assert.That(a.Frame.SourceHash, Is.Not.EqualTo(EnvironmentFrame.Default.SourceHash));
        await Task.CompletedTask;
    }

    [TestCase("missing", "no such asset")]
    [TestCase("type", "not a settings asset")]
    [TestCase("garbage", "unreadable")]
    [TestCase("notacycle", "not a usable day cycle")]
    [TestCase("oversize", "over the")]
    [TestCase("throws", "reading it failed")]
    public async Task AnUnreadableDefaultFallsBackToTheBuiltInWithOneWarningNamingWhy(string failure, string reason) {
        var grid = new Grid();
        grid.Answer = failure switch {
            "missing" => () => null,
            "type" => () => (Asset(GridDay()), 0),
            "garbage" => () => (Asset("{'type':'daycycle','tracks':[[{"), GridDefaultEnvironment.SettingsAssetType),
            "notacycle" => () => (Asset("{'type':'sky'}"), GridDefaultEnvironment.SettingsAssetType),
            "oversize" => () => (new byte[600 * 1024], GridDefaultEnvironment.SettingsAssetType),
            _ => () => throw new InvalidOperationException("the secret detail"),
        };
        var got = await grid.Default.GetAsync();
        Assert.That(got, Is.SameAs(DefaultEnvironment.BuiltIn));
        Assert.That(got.Frame, Is.SameAs(EnvironmentFrame.Default));
        Assert.That(grid.Warnings, Has.Count.EqualTo(1));
        Assert.That(grid.Warnings[0], Does.Contain(reason).And.Contain("9d9d1bce-5423-5afe-b01a-ef4cef2cca61").And.Contain("built-in"));
        Assert.That(grid.Warnings[0], Does.Not.Contain("secret detail"), "an exception's text is not echoed");
    }

    [Test]
    public async Task NoAssetSourceIsAFallbackWithAWarning() {
        var warnings = new List<string>();
        var none = new GridDefaultEnvironment(null, warnings.Add);
        Assert.That(await none.GetAsync(), Is.SameAs(DefaultEnvironment.BuiltIn));
        Assert.That(warnings.Single(), Does.Contain("no asset source"));
    }

    [Test]
    public async Task AFailureIsSharedForAMinuteThenTheGridIsAskedAgainAndFollowedOnceItAnswers() {
        var grid = new Grid();
        for (int i = 0; i < 5; ++i) await grid.Default.GetAsync();
        Assert.That(grid.Reads, Is.EqualTo(1), "a burst of renders shares one attempt");
        Assert.That(grid.Warnings, Has.Count.EqualTo(1));
        grid.Clock.Advance(TimeSpan.FromSeconds(59));
        await grid.Default.GetAsync();
        Assert.That(grid.Reads, Is.EqualTo(1));
        grid.Clock.Advance(TimeSpan.FromSeconds(2));
        await grid.Default.GetAsync();
        Assert.That(grid.Reads, Is.EqualTo(2), "asked again after the interval");
        Assert.That(grid.Warnings, Has.Count.EqualTo(2), "and warned again, since the fallback was used again");
        grid.Answer = () => (Asset(GridDay()), GridDefaultEnvironment.SettingsAssetType);
        grid.Clock.Advance(TimeSpan.FromSeconds(61));
        var followed = await grid.Default.GetAsync();
        Assert.That(followed.FromGrid);
        grid.Answer = () => null;
        grid.Clock.Advance(TimeSpan.FromHours(1));
        Assert.That(await grid.Default.GetAsync(), Is.SameAs(followed), "a default once read is kept: an asset id never changes");
        Assert.That(grid.Reads, Is.EqualTo(3));
    }

    [Test]
    public async Task ConcurrentRendersShareOneRead() {
        var release = new TaskCompletionSource<(byte[], int)?>();
        int reads = 0;
        var warnings = new List<string>();
        var shared = new GridDefaultEnvironment((_, _) => { Interlocked.Increment(ref reads); return release.Task; }, warnings.Add);
        var waiting = Enumerable.Range(0, 8).Select(_ => shared.GetAsync()).ToArray();
        release.SetResult((Asset(GridDay()), GridDefaultEnvironment.SettingsAssetType));
        var results = await Task.WhenAll(waiting);
        Assert.That(reads, Is.EqualTo(1));
        Assert.That(results.Distinct().Count(), Is.EqualTo(1));
    }

    [Test]
    public async Task ACallersCancellationPropagatesAndDoesNotCancelTheSharedRead() {
        var release = new TaskCompletionSource<(byte[], int)?>();
        var shared = new GridDefaultEnvironment((_, _) => release.Task, _ => { });
        using var cancel = new CancellationTokenSource();
        var cancelled = shared.GetAsync(cancel.Token);
        var other = shared.GetAsync();
        cancel.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await cancelled);
        release.SetResult((Asset(GridDay()), GridDefaultEnvironment.SettingsAssetType));
        Assert.That((await other).FromGrid);
    }

    [Test]
    public void TheResolverTakesTheGridsDefaultForNoRowAndForAnUnusableStoredCycle() {
        var grid = DefaultEnvironment.FromAsset(Asset(GridDay()));
        var warnings = new List<string>();
        Assert.That(EnvironmentResolver.Resolve(EnvironmentInputs.None, warnings.Add, default, grid), Is.SameAs(grid.Frame));
        Assert.That(EnvironmentResolver.Resolve(EnvironmentInputs.None, warnings.Add), Is.SameAs(EnvironmentFrame.Default));
        var broken = EnvironmentResolver.Resolve(new EnvironmentInputs("{broken", null), warnings.Add, default, grid);
        Assert.That(broken.WaterFogDensity, Is.EqualTo(14), "an unusable stored cycle is replaced by the grid's default cycle");
        Assert.That(broken.IsDefault, "and is the default frame");
        Assert.That(warnings, Has.Count.EqualTo(1));
        // A stored cycle with the grid's own values is the default frame, whatever the built-in says.
        var same = EnvironmentResolver.Resolve(new EnvironmentInputs(GridDay(), null), warnings.Add, default, grid);
        Assert.That(same.IsDefault);
        Assert.That(EnvironmentResolver.Resolve(new EnvironmentInputs(GridDay(), null), warnings.Add).IsDefault, Is.False);
    }
}
