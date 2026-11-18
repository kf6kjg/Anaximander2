using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using NUnit.Framework;

namespace UnitTests.Database;

public partial class DatabaseTests {
    [Test]
    public async Task PublishedRestartUsesPrivateProcessedDataAndAuthoritativeCleanupPreservesOfflineMembers() {
        await using var whip = await WhipService.Start(); ConfigureWhip(whip);
        string maps = Path.Combine(_output.FullName, "maps"), processed = Path.Combine(_output.FullName, "processed");
        _config.Folders.MapTilePath = maps; _config.Folders.ProcessedDataPath = processed;
        Directory.CreateDirectory(Path.Combine(maps, "by_uuid"));
        File.WriteAllText(Path.Combine(maps, "by_uuid", _offlineId.ToString()), "1000,1001");
        await SeedProcessTerrain(); await TerrainTexture(TextureId); await whip.Put(WhipAsset(TextureId));
        using (var store = ProcessedRegionStore.TryOpen(processed, _ => { }))
            store.Commit(_offlineId, TextureCache.ProcessorVersion, new System.Collections.Generic.Dictionary<ProcessedAssetKey, byte[]>());
        var config = ProcessConfig(false);
        async Task Batch() {
            await using var batch = new ChildApplication(PublishedApp, config.Config, config.Log, _output.FullName, isolated: true);
            Assert.That(await batch.Exit(), Is.Zero, batch.Output);
        }
        await Batch();
        string localFile = Path.Combine(processed, _localId + ".region");
        string offlineFile = Path.Combine(processed, _offlineId + ".region");
        Assert.That(File.Exists(localFile), Is.True);
        Assert.That(File.Exists(offlineFile), Is.True);
        Assert.That(Directory.GetFiles(maps, "*.region", SearchOption.AllDirectories), Is.Empty);
        byte[] goodImage = File.ReadAllBytes(Path.Combine(maps, "map-1-1000-1000-objects.png"));
        // No local raw store or upstream can satisfy asset reads after restart.
        // The legacy WHIP constructor eagerly connects even when every asset is
        // cached, so remove the upstream before stopping our owned server.
        _config.AssetsRead.Servers = ""; _config.Upstreams.Clear();
        config = ProcessConfig(false);
        await whip.Stop();
        try {
            await Batch();
            Assert.That(File.ReadAllBytes(Path.Combine(maps, "map-1-1000-1000-objects.png")), Is.EqualTo(goodImage));
            await Execute(_core, "DELETE FROM estate_map WHERE RegionID=@id", ("id", _localId.ToString()));
            await Batch();
            Assert.That(File.Exists(localFile), Is.False);
            Assert.That(File.Exists(offlineFile), Is.True, "Offline membership retains its previous processed file.");
        }
        finally { await whip.Restart(); }
    }
}
