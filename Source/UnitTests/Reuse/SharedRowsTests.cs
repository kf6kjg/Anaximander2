using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;

namespace UnitTests.Reuse;

/// <summary>ADR 0100: a region's rows are read once for itself and its neighbours, and kept no longer than one of them needs them.</summary>
[TestFixture]
public class SharedRowsTests {
    private readonly List<Guid> _loaded = new();
    private Region[] _row;
    private RDBMap _map;

    /// <summary>Four regions in a row, west to east.</summary>
    [SetUp] public void Create() {
        _loaded.Clear();
        _map = new RDBMap(Enumerable.Range(0, 4).Select(x => new Region(null) { Id = Guid.NewGuid(), Location = new Vector2(1000 + x, 1000), Size = new Vector2(256, 256) }));
        _row = _map.GetRegionUUIDs().Select(_map.GetRegionByUUID).OrderBy(region => region.Location.Value.X).ToArray();
    }

    private Task<string> Read(Region region, long weight = 10, CancellationToken ct = default) =>
        region.Shared.ReadAsync(region, _ => { lock (_loaded) _loaded.Add(region.Id); return Task.FromResult(region.Id.ToString()); }, _ => weight, ct);
    private async Task ReadAround(int at, long weight = 10) { for (int i = Math.Max(0, at - 1); i <= Math.Min(3, at + 1); ++i) Assert.That(await Read(_row[i], weight), Is.EqualTo(_row[i].Id.ToString())); }

    [Test]
    public async Task EachRegionIsReadOnceAndLetGoAfterItsLastReader() {
        await using var shared = _map.ShareRows(_row.Select(region => region.Id), default);
        var held = new List<int>();
        for (int i = 0; i < 4; ++i) {
            await ReadAround(i);
            held.Add(shared.Held.Entries);
            shared.Done(_row[i].Id); shared.Done(_row[i].Id);
        }
        Assert.That(_loaded, Is.EqualTo(_row.Select(region => region.Id)));
        Assert.That(held, Is.EqualTo(new[] { 2, 3, 3, 2 }), "never a region that no later reader needs");
        Assert.That(shared.Held, Is.EqualTo((0, 0L)));
    }

    [Test]
    public async Task NothingIsSharedOutsideAScopeOrForARegionNobodyNamed() {
        await Read(_row[0]); await Read(_row[0]);
        Assert.That(_loaded, Has.Count.EqualTo(2));
        await using (var shared = _map.ShareRows([_row[0].Id], default)) {
            await Read(_row[3]); await Read(_row[3]);
            Assert.That(_loaded, Has.Count.EqualTo(4));
            Assert.Throws<InvalidOperationException>(() => _map.ShareRows([], default));
        }
        await using (_map.ShareRows([], default)) { }
    }

    [Test]
    public async Task WhatDoesNotFitOrMayNotBeKeptIsReadAgain() {
        await using var shared = _row[0].Shared.Open(_row, default, capacity: 25);
        await Read(_row[0]); await Read(_row[1]);
        await Read(_row[2]); await Read(_row[2]);
        Assert.That(_loaded, Has.Count.EqualTo(4), "the third is past the limit");
        Assert.That(shared.Held, Is.EqualTo((2, 20L)));
        await Read(_row[3], weight: -1); await Read(_row[3], weight: -1);
        Assert.That(_loaded, Has.Count.EqualTo(6));
    }

    [Test]
    public async Task AFailureIsNotKeptAndAReaderThatGivesUpDoesNotFailTheOthers() {
        await using var shared = _map.ShareRows(_row.Select(region => region.Id), default);
        var store = _row[0].Shared;
        await Assert.ThrowsAsync<DatabaseException>(() => store.ReadAsync<string>(_row[0], _ => Task.FromException<string>(new DatabaseException("gone")), _ => 1, default));
        Assert.That(await Read(_row[0]), Is.Not.Null);
        var answer = new TaskCompletionSource<int[]>();
        using var impatient = new CancellationTokenSource();
        var first = store.ReadAsync(_row[1], _ => answer.Task, _ => 1, impatient.Token);
        var second = store.ReadAsync(_row[1], _ => Task.FromResult(new[] { 2 }), _ => 1, default);
        impatient.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(() => first);
        answer.SetResult([1]);
        Assert.That(await second, Is.EqualTo(new[] { 1 }), "the read that was under way");
    }

    [Test]
    public async Task EndingTheScopeStopsItsReadsAndWaitsForThem() {
        var shared = _map.ShareRows(_row.Select(region => region.Id), default);
        bool ended = false;
        var read = _row[0].Shared.ReadAsync<string>(_row[0], async ct => { try { await Task.Delay(Timeout.Infinite, ct); } finally { ended = true; } return null; }, _ => 1, default);
        await shared.DisposeAsync();
        Assert.That(ended, Is.True);
        await Assert.CatchAsync<OperationCanceledException>(() => read);
        await shared.DisposeAsync();
    }
}
