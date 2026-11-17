using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using Anaximander;
using NUnit.Framework;

namespace UnitTests.Rendering;

[TestFixture, Category("Rendering")]
public class ProcessedStoreTests {
    private static readonly Guid Region = Guid.Parse("267caaa0-5104-44af-a8a3-d3dd8c04e5da");
    private static readonly Guid Asset = Guid.Parse("f03387fc-b49e-4fda-a8e3-815d24ba5806");
    private static readonly ProcessedAssetKey Texture = new(1, Asset);
    private static readonly ProcessedAssetKey Geometry = new(2, Asset);
    private static readonly ProcessedAssetKey SecondTexture = new(1, Guid.Parse("10abcdef-4321-9876-1234-000000000001"));
    private readonly List<string> _warnings = new();
    private DirectoryInfo _directory;
    private ProcessedRegionStore _store;
    private string RegionFile => Path.Combine(_directory.FullName, $"{Region:D}.region");

    [SetUp]
    public void SetUp() {
        _warnings.Clear();
        _directory = Directory.CreateTempSubdirectory("anax-processed-");
        _store = ProcessedRegionStore.TryOpen(_directory.FullName, _warnings.Add);
        Assert.That(_store, Is.Not.Null);
    }

    [TearDown]
    public void TearDown() {
        _store?.Dispose();
        _directory.Delete(true);
    }

    private static Dictionary<ProcessedAssetKey, byte[]> Entries() => new() {
        [Geometry] = [17],
        [Texture] = [10, 20, 30],
        [SecondTexture] = [225, 0]
    };

    [Test]
    public void RestartReadsSortedCanonicalBytesIndependentOfDiscoveryOrder() {
        var entries = Entries();
        _store.Commit(Region, 1, entries);
        byte[] original = File.ReadAllBytes(RegionFile);
        Assert.That(original.AsSpan(0, 8).SequenceEqual("ANAXREGN"u8), Is.True);
        Assert.That(original.AsSpan(16, 16).ToArray(), Is.EqualTo(Region.ToByteArray(bigEndian: true)));
        Assert.That(original.AsSpan(37, 16).ToArray(), Is.EqualTo(SecondTexture.Id.ToByteArray(bigEndian: true)));
        Assert.That(original.AsSpan(36 + 25 * 3, 6).ToArray(), Is.EqualTo(new byte[] { 225, 0, 10, 20, 30, 17 }));
        Assert.That(original[^32..], Is.EqualTo(SHA256.HashData(original.AsSpan(0, original.Length - 32))));

        _store.Dispose();
        _store = ProcessedRegionStore.TryOpen(_directory.FullName, _warnings.Add);
        var loaded = _store.Load(Region, 1);
        Assert.That(loaded.Keys, Is.EquivalentTo(entries.Keys));
        foreach (var pair in entries) Assert.That(loaded[pair.Key], Is.EqualTo(pair.Value));

        _store.Commit(Region, 1, entries.Reverse().ToDictionary());
        Assert.That(File.ReadAllBytes(RegionFile), Is.EqualTo(original));
        Assert.That(_warnings, Is.Empty);
    }

    [TestCase("checksum")]
    [TestCase("truncated")]
    [TestCase("magic")]
    [TestCase("format")]
    [TestCase("processor")]
    [TestCase("region")]
    [TestCase("count")]
    [TestCase("negative-count")]
    [TestCase("truncated-index")]
    [TestCase("duplicate")]
    [TestCase("unsorted")]
    [TestCase("offset")]
    [TestCase("overlapping-blobs")]
    [TestCase("gap")]
    [TestCase("length")]
    [TestCase("negative-length")]
    [TestCase("oversized-blob")]
    [TestCase("unindexed")]
    public void RejectedFileProvidesNoEntriesAndCanBeRebuilt(string defect) {
        _store.Commit(Region, 1, Entries());
        byte[] bytes = File.ReadAllBytes(RegionFile);
        const int index = 36, row = 25, key = 17;
        switch (defect) {
            case "checksum": bytes[^33] ^= 1; break;
            case "truncated": Array.Resize(ref bytes, index + 1); break;
            case "magic": bytes[0] ^= 1; break;
            case "format": bytes[8]++; break;
            case "processor": bytes[12]++; break;
            case "region": bytes[16] ^= 1; break;
            case "count": BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(32), int.MaxValue); break;
            case "negative-count": BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(32), -1); break;
            case "truncated-index": BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(32), 40); break;
            case "duplicate": bytes.AsSpan(index, key).CopyTo(bytes.AsSpan(index + row)); break;
            case "unsorted": bytes[index] = 9; break;
            case "offset": BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(index + row + key), int.MinValue); break;
            case "overlapping-blobs": bytes[index + row + key]--; break;
            case "gap": bytes[index + row + key]++; break;
            case "length": BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(index + row + key + 4), int.MaxValue); break;
            case "negative-length": BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(index + row + key + 4), -1); break;
            case "oversized-blob":
                // All extents fit exactly within the file. Only the per-value limit rejects it.
                Array.Resize(ref bytes, bytes.Length + RegionTable.MaxValueBytes);
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(index + 2 * row + key + 4), RegionTable.MaxValueBytes + 1);
                break;
            case "unindexed": Array.Resize(ref bytes, bytes.Length + 1); break;
        }
        // Re-sign structural defects to test bounds and identity independently of checksum validation.
        if (defect != "checksum" && defect != "truncated")
            SHA256.HashData(bytes.AsSpan(0, bytes.Length - 32)).CopyTo(bytes, bytes.Length - 32);
        File.WriteAllBytes(RegionFile, bytes);
        Assert.That(_store.Load(Region, 1), Is.Empty);
        Assert.That(_warnings, Has.Count.EqualTo(1));

        _store.Commit(Region, 1, Entries());
        Assert.That(_store.Load(Region, 1), Has.Count.EqualTo(3));
    }

    [Test]
    public void MissingAndOversizedFilesAreRecoverableMisses() {
        Assert.That(_store.Load(Region, 1), Is.Empty);
        using (var sparse = File.Create(RegionFile)) sparse.SetLength(RegionTable.MaxFileBytes + 1L);
        Assert.That(_store.Load(Region, 1), Is.Empty);
        Assert.That(_warnings, Has.Count.EqualTo(2));
    }

    [Test]
    public void RegionWithNoSuccessfulAssetsReplacesPriorEntriesWithValidEmptyTable() {
        _store.Commit(Region, 1, Entries());
        _store.Commit(Region, 1, new Dictionary<ProcessedAssetKey, byte[]>());
        Assert.That(new FileInfo(RegionFile).Length, Is.EqualTo(36 + 32));
        Assert.That(_store.Load(Region, 1), Is.Empty);
        Assert.That(_warnings, Is.Empty);
    }

    [Test]
    public void CancellationAndFailedEncodingPreserveLastGoodTableAndUnrelatedTemporary() {
        _store.Commit(Region, 1, Entries());
        byte[] lastGood = File.ReadAllBytes(RegionFile);
        string unrelated = Path.Combine(_directory.FullName, ".anax-owner.tmp");
        File.WriteAllText(unrelated, "owner");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Catch<OperationCanceledException>(() => _store.Commit(Region, 1, Entries(), cancelled.Token));
        Assert.Catch<OperationCanceledException>(() => _store.Load(Region, 1, cancelled.Token));
        Assert.Catch<OperationCanceledException>(() => _store.RemoveExcept(new HashSet<Guid>(), cancelled.Token));
        Assert.That(File.ReadAllBytes(RegionFile), Is.EqualTo(lastGood));
        Assert.That(_warnings, Is.Empty);

        using var beforeRename = new CancellationTokenSource();
        Assert.Catch<OperationCanceledException>(() => AtomicFile.Write(RegionFile, stream => {
            RegionTable.Write(stream, Region, 2, Entries(), beforeRename.Token);
            beforeRename.Cancel();
        }, beforeRename.Token));
        Assert.That(File.ReadAllBytes(RegionFile), Is.EqualTo(lastGood));

        _store.Commit(Region, 1, new Dictionary<ProcessedAssetKey, byte[]> {
            [Texture] = new byte[RegionTable.MaxValueBytes + 1]
        });
        Assert.That(_warnings, Has.Count.EqualTo(1));
        Assert.That(File.ReadAllBytes(RegionFile), Is.EqualTo(lastGood));
        Assert.That(Directory.GetFiles(_directory.FullName, "*.tmp"), Is.EqualTo(new[] { unrelated }));
    }

    [Test]
    public void LockDisablesContenderUntilDisposalAndRemainsOnDisk() {
        using var contender = ProcessedRegionStore.TryOpen(_directory.FullName, _warnings.Add);
        Assert.That(contender, Is.Null);
        Assert.That(_warnings, Has.Count.EqualTo(1));
        string lockFile = Path.Combine(_directory.FullName, ".anaximander.processed.lock");
        _store.Dispose();
        Assert.That(File.Exists(lockFile), Is.True);
        _store = ProcessedRegionStore.TryOpen(_directory.FullName, _warnings.Add);
        Assert.That(_store, Is.Not.Null);
        Assert.That(ProcessedRegionStore.TryOpen("", _warnings.Add), Is.Null);
        Assert.That(_warnings, Has.Count.EqualTo(1));
    }

    [Test]
    public void SuccessfulReplacementDropsUnusedAssetsAndAuthoritativeCleanupKeepsOfflineAndForeignFiles() {
        _store.Commit(Region, 1, Entries());
        _store.Commit(Region, 1, new Dictionary<ProcessedAssetKey, byte[]> { [Texture] = [77] });
        var loaded = _store.Load(Region, 1);
        Assert.That(loaded.Keys, Is.EqualTo(new[] { Texture }));
        Assert.That(loaded[Texture], Is.EqualTo(new byte[] { 77 }));

        Guid departed = Guid.NewGuid();
        _store.Commit(departed, 1, Entries());
        string nested = Directory.CreateDirectory(Path.Combine(_directory.FullName, "other")).FullName;
        string[] foreign = [
            Path.Combine(_directory.FullName, "operator.region"), Path.Combine(nested, $"{departed:D}.region"),
            Path.Combine(_directory.FullName, $"{departed:N}.region"), Path.Combine(_directory.FullName, $"{departed:D}.backup")
        ];
        foreach (string path in foreign) File.WriteAllText(path, "owner");
        _store.RemoveExcept(new HashSet<Guid> { Region });
        Assert.That(File.Exists(RegionFile), Is.True);
        Assert.That(File.Exists(Path.Combine(_directory.FullName, $"{departed:D}.region")), Is.False);
        foreach (string path in foreign) Assert.That(File.ReadAllText(path), Is.EqualTo("owner"));
        Assert.That(_warnings, Is.Empty);
    }
}
