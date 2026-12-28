using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Plants;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using UnitTests.Rendering;

namespace UnitTests.Plants;

/// <summary>
/// Linden plants as instanced species models (ADR 0080): the grove fixture and the 2D identity guard.
/// </summary>
[TestFixture, Category("Rendering")]
public class PlantInstanceTests {
    internal static readonly Guid GroveRegion = Guid.Parse("5d1c3b7a-9e24-4f61-8a0d-2c4b6e8f1a3d");

    /// <summary>
    /// A lab-sized grove (about the dev grid's densest lab region): 176 trees of every species and 16 grass patches of every grass species, at
    /// seeded positions and rotations in a 96 m square around (128, 128), owned by <see cref="GroveRegion"/>, on terrain at <paramref name="ground"/> m.
    /// </summary>
    internal static List<Prim> Grove(double ground = 30) {
        var random = new Random(1020_1010);
        var prims = new List<Prim>();
        for (int i = 0; i < 176; ++i) {
            float x = 80 + (float)random.NextDouble() * 96, y = 80 + (float)random.NextDouble() * 96;
            float yaw = (float)(random.NextDouble() * 2 * Math.PI), tilt = (float)((random.NextDouble() - 0.5) * 0.2);
            var rotation = Quaternion.CreateFromEulers(tilt, 0, yaw);
            float size = 3 + (float)random.NextDouble() * 6;
            // Every third tree was PCode 111 until ADR 0081 (no viewer draws 111); it was drawn as a 255, so the pinned 2D tiles are unchanged.
            prims.Add(Own(PlantFixtures.Tree(x, y, (float)ground, i % 21, new Vector3(size, size, size * 1.5f), rotation)));
        }
        for (int i = 0; i < 16; ++i) {
            float x = 90 + (float)random.NextDouble() * 76, y = 90 + (float)random.NextDouble() * 76;
            prims.Add(Own(PlantFixtures.Grass(x, y, (float)ground, i % 6, new Vector3(6 + i % 4, 5 + i % 3, 1.5f))));
        }
        return prims;
    }

    internal static Prim Own(Prim prim, Guid? region = null) { Fixtures.Set(prim, "RegionId", (Guid?)(region ?? GroveRegion)); return prim; }

    internal static PlantFixtures.Textures GroveTextures() {
        var textures = PlantFixtures.Textures.For();
        for (int s = 0; s < 6; ++s) textures.AddGrass(s);
        return textures;
    }

    // ---- 2D stays byte-identical -------------------------------------------------------------------------------------------------

    /// <summary>
    /// The 2D tile of the grove, lit (the default environment frame) and classic, at 256 and 512 pixels: the hashes were taken at commit eec175c0, before
    /// the plants' 3D path existed, so any change to the 2D plant pass that that refactor could make shows here.
    /// </summary>
    [TestCase(256, true, "AF410EAE4B9DDAC980B445AEDCA511ADB1E2D6CBA481EB919DE5EDA861801E2A")]
    [TestCase(512, true, "C0A523857ED29090C3ED652AFBC483065A24530CDA27D727DD50B07967F866B3")]
    [TestCase(512, false, "A597C6C7B30631F33445C5187087BAE88E04308759D92039FEBFDF0906666716")]
    public async Task TheGrovesTwoDimensionalTileIsTheOneDrawnBeforeTheInstancedPath(int size, bool lit, string expected) {
        var textures = GroveTextures();
        var used = new OBBRenderer[1];
        using var image = await PlantFixtures.RenderAsync(textures, Fixtures.Terrain((x, y) => 30 + 0.01 * x, water: 0), Grove(), size,
            lit ? Anaximander.Eep.EnvironmentFrame.Default : null, used);
        TestContext.Out.WriteLine($"{size} {lit}: {EnvironmentScene.Hash(image)} drawn {used[0].LastPlants.Drawn}");
        Assert.That(used[0].LastPlants.Drawn, Is.GreaterThan(150));
        Assert.That(EnvironmentScene.Hash(image), Is.EqualTo(expected));
    }

    // ---- plant-free regions keep their key and bytes -----------------------------------------------------------------------------

    /// <summary>
    /// A plant-free region's production bake: its reuse key, structure content and drape, pinned at commit eec175c0. A region without plants is
    /// neither re-baked nor changed by the plants' path.
    /// </summary>
    [Test]
    public async Task APlantFreeRegionKeepsItsReuseKeyStructureAndDrape() {
        var terrain = Fixtures.Terrain((x, y) => 20 + 0.02 * x);
        var prims = new[] { Own(StructureBakeTests.Box(new Vector3(100, 100, 25), new Vector3(4, 4, 10))) };
        var field = Anaximander.Eep.EnvironmentField.Uniform(EnvironmentShadowTests.SunAt(45, 0));
        await using var cache = new TextureCache((_, _) => Task.FromResult<Chattel.Stratus.StratusAsset>(null));
        var renderer = new OBBRenderer(Fixtures.Config("."), cache) { DrawWaterSurface = false };
        var baker = new Anaximander.Tiles3D.Structures.RegionStructureBaker(renderer, null, TimeSpan.FromMinutes(5), drapeSize: 64);
        string key = baker.DrapeKey(GroveRegion, 3, 4, terrain, prims, new Vector2(3, 4), field, []);
        var bake = await baker.BakeRegionAsync(GroveRegion, 3, 4, terrain, prims, Anaximander.Tiles3D.Structures.StructureBake.AllNeighbours, new Vector2(3, 4),
            field, [], _ => false, _ => false, System.Threading.CancellationToken.None);
        using (bake.Drape) {
            string structure = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Anaximander.Tiles3D.Glb.WriteStructure(bake.Structure.Mesh)));
            string drape = EnvironmentScene.Hash(bake.Drape);
            TestContext.Out.WriteLine($"key {key} structure {structure} drape {drape}");
            // The key is BakeVersion 15's and LightingVersion 3's (ADR 0099), the structure's layout 12's (ADR 0096), and the drape's texels are the ones from before that.
            Assert.That((key, structure, drape), Is.EqualTo(("9bbc76f162a543ad817ee535fdc8c13a3c481fb8a52af814301385048a359eaa", "92885D1104E55EFE38F5AFF8A245D2C6E60791D7495B5748E062BFBA0CE7D1B9", "674F10E49EB7A4520C881FC9E4B2A9B65D13EA1AAB5262083BCACCB85DF45503")));
        }
    }
}
