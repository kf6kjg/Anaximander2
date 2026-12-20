using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Configuration;
using Anaximander.Geometry;
using Chattel;
using DataReader;
using NUnit.Framework;

namespace UnitTests.Rendering;

/// <summary>
/// The stop-line check against a real grid (ADR 0083): every material asset the grid's prims and terrain name must come back through this
/// application's own asset path as Halcyon's canonical document. Explicit and read-only: it needs a configured grid (<c>ANAX_CONFIG</c> names the
/// configuration file; the file is read by the application's loader and never printed), reads rows with SELECT, reads assets with the cache's
/// no-write rule and reports only counts and statuses, never an id or a field of the artist's data.
/// Run: <c>ANAX_CONFIG=PATH mise exec -- dotnet test Source/UnitTests/IntegrationTests.csproj --filter "TestCategory=DevGrid"</c>.
/// </summary>
[Category("DevGrid"), Explicit("reads a real grid; needs ANAX_CONFIG")]
public class PbrDevGridTests {
    [Test]
    public async Task EveryMaterialTheGridNamesComesBackAsACanonicalDocument() {
        string path = Environment.GetEnvironmentVariable("ANAX_CONFIG");
        if (string.IsNullOrEmpty(path)) Assert.Ignore("ANAX_CONFIG is not set.");
        var config = ConfigurationLoader.Load(Array.Empty<string>());
        config.AssetsRead.DatabaseFolderPath = null; // Reads use SkipWrite; nothing is stored locally.

        var servers = new List<IEnumerable<IAssetServer>>();
        var byName = new Dictionary<string, IAssetServer>();
        foreach (var group in config.AssetsRead.GetServerGroups()) {
            var list = new List<IAssetServer>();
            foreach (string item in group) {
                string name = item.Trim();
                var source = config.Upstreams[name];
                if (!byName.TryGetValue(name, out var server)) byName[name] = server = new AssetServerWHIP(name, source.Host, source.Port, source.Password);
                list.Add(server);
            }
            servers.Add(list);
        }
        var chattelConfig = new ChattelConfiguration(null, servers) { ReadGroupTimeout = TimeSpan.FromSeconds(config.AssetsRead.ReadGroupTimeoutSeconds) };
        var storage = new AssetStorageSimpleFolderTree(chattelConfig);
        var reader = new ChattelReader(chattelConfig, storage);
        await using var cache = new TextureCache(reader, storage, config.AssetsRead.DecodedColorCacheEntries,
            TimeSpan.FromSeconds(config.AssetsRead.ReadTimeoutSeconds), config.AssetsRead.MaxConcurrentTextureDecodes);

        var map = new RDBMap(config);
        var ids = new HashSet<Guid>();
        var seen = new HashSet<Guid>();
        var pbrRegions = new HashSet<Guid>();
        int regions = 0, pbrPrims = 0, pbrFaces = 0, uncertainPrims = 0, overridePrims = 0, terrainSets = 0, terrainOverrideBlobs = 0, terrainUncertain = 0;
        foreach (var regionId in map.GetRegionUUIDs()) {
            var region = map.GetRegionByUUID(regionId);
            ++regions;
            foreach (var prim in await region.GetPrimsAsync()) {
                Anaximander.Geometry.ExtraParams.TryRead(prim.ExtraParams, out _, out _, out _, out var faces);
                if (faces == null || faces.Count == 0) continue;
                if (!seen.Add(prim.Id)) continue; // A neighbour read repeats the prims of the next region.
                pbrRegions.Add(prim.RegionId ?? regionId);
                ++pbrPrims;
                var materials = new PrimMaterials(prim.Materials, pbr: faces);
                bool uncertain = false, hasOverride = false;
                foreach (int face in faces.Faces) {
                    var found = materials.PbrFaceAt(face);
                    ++pbrFaces;
                    ids.Add(faces.TryGet(face, out var id) ? id : Guid.Empty);
                    if (found is { Certain: false }) uncertain = true;
                    if (found is { Override: not null }) hasOverride = true;
                }
                if (uncertain) ++uncertainPrims;
                if (hasOverride) ++overridePrims;
            }
            var terrain = await region.GetTerrainMaterialsAsync();
            if (!terrain.HasSet) continue;
            ++terrainSets;
            foreach (var id in terrain.MaterialIds) ids.Add(id);
            if (terrain.Overrides != null) {
                ++terrainOverrideBlobs;
                if (!PbrOverrideBlob.ReadTerrain(terrain.Overrides).IsUsable) ++terrainUncertain;
            }
        }

        var statuses = new Dictionary<PbrMaterialStatus, int>();
        var reasons = new SortedSet<string>();
        foreach (var id in ids) {
            var result = await cache.GetMaterialAsync(id);
            statuses[result.Status] = statuses.GetValueOrDefault(result.Status) + 1;
            if (result.Reason != null) reasons.Add(result.Reason);
        }
        TestContext.Out.WriteLine($"regions {regions}, with PBR prims {pbrRegions.Count}; distinct PBR prims {pbrPrims}, PBR faces {pbrFaces}, prims with an uncertain face {uncertainPrims}, prims with overrides {overridePrims}");
        TestContext.Out.WriteLine($"terrain sets {terrainSets}, with an overrides blob {terrainOverrideBlobs}, of which unreadable {terrainUncertain}");
        TestContext.Out.WriteLine($"distinct materials {ids.Count}: " + string.Join(", ", statuses.Select(s => $"{s.Key} {s.Value}")));
        foreach (string reason in reasons) TestContext.Out.WriteLine("reason: " + reason);

        Assert.That(ids, Is.Not.Empty, "the grid names no material");
        Assert.That(statuses.GetValueOrDefault(PbrMaterialStatus.Ok), Is.EqualTo(ids.Count), "a material did not come back as the canonical document");
        Assert.That(uncertainPrims, Is.Zero);
        Assert.That(terrainUncertain, Is.Zero);
    }
}
