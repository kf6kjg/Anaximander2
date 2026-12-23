using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using Anaximander.Tiles3D;
using Anaximander.Tiles3D.Structures;
using CoreJ2K.Skia;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Eep;

namespace UnitTests.Rendering;

/// <summary>ADR 0096: the 3D tiles' KTX2 pictures (the encoder's determinism, its limits, hostile files, parents over several levels, tiles from before it) and the structures'
/// 16-bit lattice (neighbours' edges, parts, boxes, the file read back).</summary>
[TestFixture, Category("Rendering")]
public class Ktx2TileTests {
    private static readonly Guid RegionId = Guid.Parse("3c7f0a52-6d14-4b7e-9a0c-0b5d6e7f8a91");
    private DirectoryInfo _folder;

    [SetUp] public void SetUp() => _folder = Directory.CreateTempSubdirectory("anax-ktx2-");
    [TearDown] public void TearDown() => _folder.Delete(true);

    private static BasisTextures Textures => BasisTextures.Shared ?? throw new AssertionException($"The texture modules are not beside the tests: run `{BasisTextures.FetchHint}` and build again.");

    /// <summary>A picture with ramps, edges and grain.</summary>
    private static RgbaPicture Picture(int width, int height, int seed = 1) {
        var random = new Random(seed);
        var rgba = new byte[width * height * 4];
        for (int y = 0; y < height; ++y)
            for (int x = 0; x < width; ++x) {
                int at = 4 * (y * width + x), grain = random.Next(12), dark = (x / 24 + y / 16) % 3 == 0 ? 60 : 0;
                rgba[at] = (byte)Math.Clamp(40 + 150 * x / width + grain - dark, 0, 255);
                rgba[at + 1] = (byte)Math.Clamp(60 + 120 * y / height + grain - dark, 0, 255);
                rgba[at + 2] = (byte)Math.Clamp(90 + grain - dark, 0, 255);
                rgba[at + 3] = 255;
            }
        return new RgbaPicture(width, height, rgba);
    }

    private static double Error(RgbaPicture a, RgbaPicture b) {
        Assert.That((b.Width, b.Height), Is.EqualTo((a.Width, a.Height)));
        double sum = 0;
        for (int i = 0; i < a.Rgba.Length; ++i) sum += Math.Abs(a.Rgba[i] - b.Rgba[i]);
        return sum / (a.Rgba.Length * 0.75);
    }

    /// <summary>The decompressed blocks of every level: what the encoder made, whatever Zstandard the runtime has.</summary>
    private static string BlocksHash(byte[] file) {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        int levels = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(40));
        for (int level = 0; level < levels; ++level) {
            var entry = file.AsSpan(80 + 24 * level);
            var blocks = new byte[BinaryPrimitives.ReadInt64LittleEndian(entry[16..])];
            Assert.That(System.IO.Compression.ZstandardDecoder.TryDecompress(file.AsSpan((int)BinaryPrimitives.ReadInt64LittleEndian(entry), (int)BinaryPrimitives.ReadInt64LittleEndian(entry[8..])), blocks, out int written), Is.True);
            Assert.That(written, Is.EqualTo(blocks.Length));
            hash.AppendData(blocks);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    // ---- the encoder ----------------------------------------------------------------------------------------------------------------

    [Test]
    public void APictureComesBackCloseWithEveryMipLevelInItsFile([Values] bool drape) {
        var kind = drape ? PictureKind.Drape : PictureKind.StructurePage;
        foreach (var (width, height) in new[] { (256, 256), (512, 64), (4, 4), (100, 60) }) {
            var picture = Picture(width, height);
            byte[] file = Textures.Encode(picture, kind, CancellationToken.None);
            Assert.That((Ktx2.Is(file), Ktx2.Size(file)), Is.EqualTo((true, (width, height))));
            Assert.That(BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(40)), Is.EqualTo((int)Math.Log2(Math.Max(width, height)) + 1), "down to one texel");
            if (width > 4) Assert.That(Error(picture, Textures.Decode(file)), Is.LessThan(drape ? 4 : 2.5), $"{width} x {height}");
            Assert.That(Encoding.ASCII.GetString(file), Does.Contain("Anaximander2"));
        }
        Assert.Throws<ArgumentException>(() => Textures.Encode(Picture(6, 8), kind, CancellationToken.None), "not whole blocks");
    }

    [Test]
    public void TheSameInputGivesTheSameBytesOnAnyNumberOfThreads() {
        // Pinned: another processor or runtime that made other blocks would give a region new files for nothing.
        var pages = new[] { Picture(512, 512), Picture(128, 64, 2), Picture(256, 256, 3) };
        foreach (var (kind, expected) in new[] { (PictureKind.StructurePage, "c63a59fd5d679dfff9b8d6c1a8070f449185a0d504abb1ad114011706e04ee84"), (PictureKind.Drape, "ff1b7cee4c2e27bcef4959d10a0118464f4be148b25625cb6fff306e16a7ce7c") }) {
            byte[][] Encode(int degree) { using (RenderParallelism.Use(degree)) return Textures.Encode(pages, kind, CancellationToken.None); }
            var one = Encode(1);
            foreach (int degree in new[] { 2, 7 }) Assert.That(Encode(degree), Is.EqualTo(one), $"{degree} workers");
            Assert.That(Textures.Encode(pages[1], kind, CancellationToken.None), Is.EqualTo(one[1]), "alone or among others");
            string blocks = BlocksHash(one[0]);
            TestContext.Out.WriteLine($"{kind} {blocks} {string.Join(' ', one.Select(f => f.Length))} bytes");
            Assert.That(blocks, Is.EqualTo(expected));
        }
    }

    /// <summary>No tile has a see-through picture yet; the encoder and the file keep one whole, and an opaque file says nothing of alpha.</summary>
    [Test]
    public void AlphaSurvivesTheFileAndLeavesTheColourUnderItAlone() {
        const int channel = 80 + 24 * 7 + 4 + 24 + 3; // the sample's channel in the descriptor of a file of seven levels
        var opaque = Picture(64, 64);
        var glass = new RgbaPicture(64, 64, (byte[])opaque.Rgba.Clone());
        for (int i = 3; i < glass.Rgba.Length; i += 4) glass.Rgba[i] = (byte)(i / 4 % 64 < 32 ? 60 : 200);
        byte[] plain = Textures.Encode(opaque, PictureKind.StructurePage, CancellationToken.None), clear = Textures.Encode(glass, PictureKind.StructurePage, CancellationToken.None);
        Assert.That((plain[channel], clear[channel]), Is.EqualTo(((byte)0, (byte)3)), "RGB and RGBA");
        var back = Textures.Decode(clear);
        double alpha = 0, colour = 0;
        for (int i = 0; i < back.Rgba.Length; ++i) if (i % 4 == 3) alpha += Math.Abs(back.Rgba[i] - glass.Rgba[i]); else colour += Math.Abs(back.Rgba[i] - glass.Rgba[i]);
        Assert.That(alpha / (64 * 64), Is.LessThan(4));
        Assert.That(colour / (64 * 64 * 3), Is.LessThan(5));
        Assert.That(Textures.Decode(plain).Rgba.Where((_, i) => i % 4 == 3), Is.All.EqualTo(255));
    }

    [Test]
    public void AMipLevelIsTheMeanOfFourTexelsStoredValues() {
        var next = BasisTextures.NextLevel(new RgbaPicture(4, 2, [0, 10, 255, 255, 1, 10, 255, 255, 9, 9, 9, 255, 9, 9, 9, 255, 0, 10, 254, 255, 1, 11, 254, 255, 9, 9, 9, 255, 9, 9, 10, 255]));
        Assert.That((next.Width, next.Height), Is.EqualTo((2, 1)));
        Assert.That(next.Rgba, Is.EqualTo(new byte[] { 1, 10, 255, 255, 9, 9, 9, 255 }));
        var last = BasisTextures.NextLevel(next);
        Assert.That((last.Width, last.Height, last.Rgba[0]), Is.EqualTo((1, 1, (byte)5)));
    }

    [Test]
    public void ADamagedOrHostileFileIsRefusedAndTheNextOneIsRead() {
        var picture = Picture(128, 128);
        byte[] good = Textures.Encode(picture, PictureKind.StructurePage, CancellationToken.None);
        void Refused(byte[] file, string what) => Assert.Throws<InvalidDataException>(() => Textures.Decode(file), what);
        foreach (int length in new[] { 0, 11, 80, 81, 200, good.Length / 2, good.Length - 1 }) Refused(good[..length], $"cut to {length}");
        byte[] With(int at, uint value) { var copy = (byte[])good.Clone(); BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(at), value); return copy; }
        foreach (var (at, value, what) in new[] { (20, 0u, "no width"), (20, 0x7ffffffcu, "a vast width"), (24, 130u, "half a block"), (28, 4u, "a depth"), (32, 7u, "layers"), (36, 6u, "faces"), (40, 0u, "no levels"),
                (40, 4000u, "too many levels"), (80, 0xffffff00u, "a level outside the file"), (88, 0xffffffffu, "a level longer than the file"), (96, 0x7fffffffu, "a level that unpacks to more than it may"), (44, 1u, "another compression"), (12, 37u, "a Vulkan format") })
            Refused(With(at, value), what);
        // Noise in its body: refused, or read as some picture of the stated size, and never more than that.
        var random = new Random(4);
        for (int i = 0; i < 60; ++i) {
            var noisy = (byte[])good.Clone();
            for (int k = 0; k < 6; ++k) noisy[random.Next(80, noisy.Length)] = (byte)random.Next(256);
            try { Assert.That(Textures.Decode(noisy).Rgba, Has.Length.EqualTo(128 * 128 * 4)); }
            catch (InvalidDataException) { }
        }
        Assert.That(Error(picture, Textures.Decode(good)), Is.LessThan(2.5), "a good file after them");
        // The runtime's own fault handling is as it was with the modules loaded.
        string nothing = null;
        Assert.Throws<NullReferenceException>(() => _ = nothing.Length);
    }

    [Test]
    public void ACancelledEncodeStopsAndLeavesThePlacesFree() {
        using var cancel = new CancellationTokenSource();
        cancel.CancelAfter(100);
        Assert.That(() => Textures.Encode(Enumerable.Range(0, 24).Select(i => Picture(1024, 1024, i)).ToArray(), PictureKind.StructurePage, cancel.Token), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(Textures.Encode(Picture(64, 64), PictureKind.Drape, CancellationToken.None), Is.Not.Empty);
    }

    [Test]
    public void WithoutThePinnedModulesThereIsAMessageAndTheOldPictures() {
        string said = null;
        Assert.That(BasisTextures.Open(_folder.FullName, message => said = message), Is.Null);
        Assert.That(said, Does.Contain(BasisTextures.FetchHint).And.Contain("JPEG and PNG"));
        foreach (string name in new[] { BasisTextures.EncoderFile, BasisTextures.DecoderFile }) File.WriteAllBytes(Path.Combine(_folder.FullName, name), [0, 0x61, 0x73, 0x6d]);
        said = null;
        Assert.That(BasisTextures.Open(_folder.FullName, message => said = message), Is.Null);
        Assert.That(said, Does.Contain("not the pinned file"));
        using var bitmap = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.That(Glb.DrapeMime(RegionTilesetOutput.EncodeDrape(bitmap, null, CancellationToken.None)), Is.EqualTo("image/jpeg"));
        Assert.That(Glb.DrapeMime(RegionTilesetOutput.EncodeDrape(bitmap, Textures, CancellationToken.None)), Is.EqualTo("image/ktx2"));
        using var odd = new SKBitmap(new SKImageInfo(18, 18, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.That(Glb.DrapeMime(RegionTilesetOutput.EncodeDrape(odd, Textures, CancellationToken.None)), Is.EqualTo("image/jpeg"), "not whole blocks");
        // A region is drawn again once when they come or go.
        Assert.That(DrapeDensity.EncodingId(true), Is.Not.EqualTo(DrapeDensity.EncodingId(false)));
        string Key(bool ktx2) => new RegionStructureBaker(new OBBRenderer(Fixtures.Config("."), new TextureCache((_, _) => Task.FromResult<Chattel.Stratus.StratusAsset>(null))), null, TimeSpan.FromMinutes(1), drapeSize: 64) { Textures = ktx2 }
            .DrapeKey(RegionId, 0, 0, Fixtures.Terrain((_, _) => 20), [], Vector2.Zero, null, []);
        Assert.That(Key(true), Is.Not.EqualTo(Key(false)));
    }

    private static string TestData(string name) {
        var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Anaximander.slnx"))) root = root.Parent;
        return Path.Combine(root.FullName, "eng", "map-demo", "testdata", name);
    }

    /// <summary>
    /// The browser check's tiles (eng/test-demo-browser.mjs, ADR 0096): flat ground at 20 m under a drape of soft stripes, and on it a block 60 m square and 24 m tall in stripes
    /// of its own with a plate 2,000 m above it (a frame of its own), as the renderer writes them with KTX2 pictures and without.
    /// </summary>
    [Test]
    public void TheBrowserTilesAreCurrent() {
        static byte Wave(double x) => (byte)(120 + 90 * Math.Sin(x));
        using var drape = new SKBitmap(new SKImageInfo(128, 128, SKColorType.Bgra8888, SKAlphaType.Premul));
        for (int y = 0; y < 128; ++y) for (int x = 0; x < 128; ++x) drape.SetPixel(x, y, new SKColor(40, Wave(x / 9.0), Wave(y / 14.0)));
        var ground = TileMesh.ForRegion(Fixtures.Terrain((_, _) => 20), 128, 128);
        var positions = new List<double>(); var indices = new List<int>();
        void Box(double e0, double n0, double u0, double e1, double n1, double u1) {
            int first = positions.Count / 3;
            foreach (double u in new[] { u0, u1 }) foreach (var (e, n) in new[] { (e0, n0), (e1, n0), (e1, n1), (e0, n1) }) positions.AddRange([e, n, u]);
            foreach (int k in new[] { 4, 5, 6, 4, 6, 7, 0, 1, 5, 0, 5, 4, 1, 2, 6, 1, 6, 5, 2, 3, 7, 2, 7, 6, 3, 0, 4, 3, 4, 7 }) indices.Add(first + k);
        }
        Box(98, 98, 20, 158, 158, 44);
        Box(120, 120, 2044, 136, 136, 2046);
        var structure = StructureAtlas.Bake(positions.ToArray(), indices.ToArray(), 0.5, 1 << 22, (_, p, _) => Wave(p.X / 5 + p.Z / 3) << 16 | Wave(p.Y / 4) << 8 | 30, CancellationToken.None);
        bool write = System.Environment.GetEnvironmentVariable("ANAX_WRITE_GOLDEN") == "1";
        foreach (var (kind, textures) in new[] { ("ktx2", Textures), ("plain", null) }) {
            byte[] terrain = Glb.Write(ground, RegionTilesetOutput.EncodeDrape(drape, textures, CancellationToken.None)), block = Glb.WriteStructure(structure, textures);
            if (write) { File.WriteAllBytes(TestData($"{kind}-terrain.glb"), terrain); File.WriteAllBytes(TestData($"{kind}-structure.glb"), block); }
            // By what is in them: the picture files' bytes may follow the runtime's compressors.
            GlbContent stored = Glb.Read(File.ReadAllBytes(TestData($"{kind}-terrain.glb"))), made = Glb.Read(terrain);
            Assert.That((stored.Positions, stored.TexCoords, Glb.DrapeMime(stored.Image)), Is.EqualTo((made.Positions, made.TexCoords, Glb.DrapeMime(made.Image))), "regenerate with ANAX_WRITE_GOLDEN=1");
            StructureMesh storedBlock = Glb.ReadStructure(File.ReadAllBytes(TestData($"{kind}-structure.glb"))), madeBlock = Glb.ReadStructure(block);
            Assert.That((storedBlock.Positions, storedBlock.Uvs, storedBlock.Pages[0].Rgb), Is.EqualTo((madeBlock.Positions, madeBlock.Uvs, madeBlock.Pages[0].Rgb)), "regenerate with ANAX_WRITE_GOLDEN=1");
        }
    }

    /// <summary>The page tests' picture (eng/map-demo/view3d-ktx2.test.js) is the encoder's: 16 x 8 texels, dark blue and orange.</summary>
    [Test]
    public void TheBrowserKtx2FixtureIsCurrent() {
        var rgba = new byte[16 * 8 * 4];
        for (int i = 0; i < 16 * 8; ++i) (i % 16 < 8 ? new byte[] { 20, 30, 120, 255 } : [230, 130, 20, 255]).CopyTo(rgba, 4 * i);
        byte[] file = Textures.Encode(new RgbaPicture(16, 8, rgba), PictureKind.StructurePage, CancellationToken.None);
        string path = TestData("two-colours.ktx2");
        if (System.Environment.GetEnvironmentVariable("ANAX_WRITE_GOLDEN") == "1") File.WriteAllBytes(path, file);
        Assert.That(BlocksHash(File.ReadAllBytes(path)), Is.EqualTo(BlocksHash(file)), "regenerate with ANAX_WRITE_GOLDEN=1");
    }

    // ---- the lattice ----------------------------------------------------------------------------------------------------------------

    /// <summary>A flat strip of quads, <paramref name="quads"/> along east from <paramref name="east"/>, each with vertices of its own, on one page of 64 x 64 texels.</summary>
    private static StructureMesh Quads(int quads, double east = 0, double up = 20, double side = 0.001, int pages = 1) {
        var positions = new List<double>(); var indices = new List<int>(); var uvs = new List<double>();
        for (int q = 0; q < quads * pages; ++q) {
            foreach (var (x, y) in new[] { (0, 0), (1, 0), (1, 1), (0, 1) }) { positions.AddRange([east + (q % 4096 + x) * side * 8, (q / 4096 + y) * side * 8, up]); uvs.AddRange([x, y]); }
            foreach (int k in new[] { 0, 1, 2, 0, 2, 3 }) indices.Add(4 * q + k);
        }
        return new StructureMesh(positions.ToArray(), indices.ToArray(), uvs.ToArray(), Enumerable.Repeat(2 * quads, pages).ToArray(),
            Enumerable.Range(0, pages).Select(p => new AtlasPage(64, 64, Enumerable.Repeat((byte)(40 + p), 64 * 64 * 3).ToArray())).ToList());
    }

    [Test]
    public void APointOnACommonEdgeIsTheSamePointInBothTiles() {
        var random = new Random(9);
        for (int zoom = 1; zoom <= 7; ++zoom) {
            double step = StructureLattice.Step(zoom), size = 256 * Math.Pow(2, zoom - 1);
            Assert.That(size / step, Is.EqualTo(32768));
            for (int i = 0; i < 2000; ++i) {
                // The west tile's east edge is the east tile's west edge; the bake gives both the same north and up, and exactly the edge.
                double north = random.NextDouble() * size, up = random.NextDouble() * 500 - 20;
                StructureMesh At(double east) => new([east, north, up, east, north, up, east, north, up], [0, 1, 2], new double[6], [1], [new AtlasPage(4, 4, new byte[48])]);
                double[] west = StructureLattice.Snap(At(size), step).Positions, eastern = StructureLattice.Snap(At(0), step).Positions;
                Assert.That((west[0], west[1], west[2]), Is.EqualTo((size, eastern[1], eastern[2])));
                Assert.That(eastern[0], Is.Zero);
                Assert.That(Math.Abs(west[1] - north), Is.LessThanOrEqualTo(step / 2));
            }
        }
        Assert.Throws<InvalidDataException>(() => StructureLattice.Snap(Quads(1, double.NaN), 1));
    }

    [Test]
    public async Task WhatStandsAcrossARegionEdgeMeetsItselfInTheFilesAndInTheParentsFiles() {
        Prim[] Prims(float offset) => [
            StructureBakeTests.Box(new Vector3(256 + offset, 100, 26), new Vector3(6, 4, 10)), StructureBakeTests.Box(new Vector3(255 + offset, 103, 24), new Vector3(3, 3, 3)),
            StructureBakeTests.Box(new Vector3(253.5f + offset, 140, 27), new Vector3(17, 6, 8)),
        ];
        async Task<StructureMesh> Tile(float offset, double east) {
            var mesh = (await StructureTextureTests.BakeAsync(Fixtures.Terrain((x, y) => 20 + 0.013 * y), Prims(offset), world: (east, 0))).Mesh;
            Assert.That(mesh.Step, Is.EqualTo(1 / 128d), "a bake's mesh is on its lattice");
            return Written(mesh);
        }
        static StructureMesh Written(StructureMesh mesh) {
            var read = Glb.ReadStructure(Glb.WriteStructure(mesh, Textures));
            Assert.That(read.Indices.Select(i => (read.Positions[3 * i], read.Positions[3 * i + 1], read.Positions[3 * i + 2])),
                Is.EqualTo(mesh.Indices.Select(i => (mesh.Positions[3 * i], mesh.Positions[3 * i + 1], mesh.Positions[3 * i + 2]))), "the file holds the bake's own vertices");
            Assert.That(read.Bounds(), Is.EqualTo(mesh.Bounds()), "and their extent");
            return read;
        }
        StructureMesh west = await Tile(0, 256), east = await Tile(-256, 512);
        var rim = StructureTextureTests.RimVertices(west, 256);
        Assert.That(rim, Has.Count.GreaterThan(10));
        Assert.That(StructureTextureTests.RimVertices(east, 0), Is.EqualTo(rim));
        StructureMesh Parent(StructureMesh child, double at, int zoom) => Written(StructureBake.BakeParent([new StructureBake.ParentPart(child, at, 0)], zoom, CancellationToken.None));
        StructureMesh parentWest = Parent(west, 256, 2), parentEast = Parent(east, 0, 2);
        Assert.That(parentWest.Step, Is.EqualTo(1 / 64d));
        Assert.That(StructureTextureTests.RimVertices(parentWest, 512), Is.Not.Empty.And.EqualTo(StructureTextureTests.RimVertices(parentEast, 0)));
        Assert.That(StructureTextureTests.RimVertices(Parent(parentWest, 512, 3), 1024), Is.EqualTo(StructureTextureTests.RimVertices(Parent(parentEast, 0, 3), 0)));
    }

    [Test]
    public void ALongPageIsCutIntoPartsOf16BitIndicesAndASkyboxGetsAFrameOfItsOwn() {
        // 40,000 quads of their own 4 vertices: three parts on the first page; and 4 quads 3,000 m up, more than one 16-bit frame above the rest.
        var ground = Quads(40_000, side: 1 / 128d / 8 * 4);
        var sky = Quads(4, up: 3020, side: 0.5);
        int count = ground.VertexCount;
        var mesh = new StructureMesh([.. ground.Positions, .. sky.Positions], [.. ground.Indices, .. sky.Indices.Select(i => i + count)], [.. ground.Uvs, .. sky.Uvs], [ground.TriangleCount, sky.TriangleCount],
            [ground.Pages[0], sky.Pages[0]]) { Error = 0.5 };
        var snapped = StructureLattice.Snap(mesh, StructureLattice.Step(1));
        var boxes = StructureLattice.Cut(snapped);
        Assert.That(boxes.Select(b => b.Parts.Count), Is.EqualTo(new[] { 3, 1 }));
        Assert.That(boxes.SelectMany(b => b.Parts).Max(p => p.Vertices.Count), Is.LessThanOrEqualTo(65535));
        byte[] glb = Glb.WriteStructure(mesh, Textures);
        var back = Glb.ReadStructure(glb);
        Assert.That((back.TriangleCount, back.Error, back.Step), Is.EqualTo((mesh.TriangleCount, 0.5, 1 / 128d)));
        Assert.That(back.VertexCount, Is.InRange(mesh.VertexCount, mesh.VertexCount + 6), "a part repeats what it shares with the one before");
        Assert.That(back.PageTriangles, Is.EqualTo(mesh.PageTriangles));
        // The same triangles with the same corners and coordinates, in the same order on each page.
        for (int i = 0; i < mesh.Indices.Length; ++i)
            for (int k = 0; k < 3; ++k) if (back.Positions[3 * back.Indices[i] + k] != snapped.Positions[3 * mesh.Indices[i] + k]) Assert.Fail($"corner {i} moved");
        var (root, _, document) = Glb.Chunks(glb);
        using (document) {
            Assert.That(root.GetProperty("extensionsRequired").EnumerateArray().Select(e => e.GetString()), Is.EquivalentTo(new[] { "KHR_texture_basisu", "KHR_mesh_quantization" }));
            Assert.That(root.GetProperty("nodes").GetArrayLength(), Is.EqualTo(2));
            foreach (var accessor in root.GetProperty("accessors").EnumerateArray()) Assert.That(accessor.GetProperty("componentType").GetInt32(), Is.EqualTo(5123));
            foreach (var view in root.GetProperty("bufferViews").EnumerateArray()) Assert.That(view.GetProperty("byteOffset").GetInt64() % 4, Is.Zero);
            foreach (var texture in root.GetProperty("textures").EnumerateArray()) Assert.That(texture.TryGetProperty("source", out _), Is.False, "no picture for a client without the extension");
        }
        Assert.That(Glb.WriteStructure(back, Textures).Length, Is.EqualTo(glb.Length).Within(glb.Length / 50));
    }

    /// <summary>The review of ADR 0096, L1: an island region under a mega prim lost its whole 3D tile, because a triangle longer than the 512 m of a frame could not be stored.</summary>
    [TestCase(700, "4")]
    public async Task ATriangleLargerThanAFrameIsHalvedSoAMegaPrimOverTheVoidIsStored(double size, string cell) {
        await using var cache = new TextureCache(new SculptRenderTests.Assets().Read);
        var config = Fixtures.Config(".");
        config.MapTileInfo.DetailCellSize = cell;
        var region = Guid.NewGuid();
        Prim[] prims = [GroundPaintScenes.Box(128, 128, 60, size, size, 2, StructureBakeTests.Solid(new Color4(1f, 0f, 0f, 1f)), region: region)];
        var mesh = (await new RegionStructureBaker(new OBBRenderer(config, cache), null, TimeSpan.FromMinutes(5)).BakeAsync(region, 0, 0, Fixtures.Terrain((_, _) => 22), prims, _ => false, CancellationToken.None, neighbours: 0)).Mesh;
        var back = Glb.ReadStructure(Glb.WriteStructure(mesh, Textures));
        var bounds = back.Bounds();
        Assert.That((bounds.Reach.MinX, bounds.Reach.MaxX), Is.EqualTo((128 - size / 2, 128 + size / 2)).Within(4.01));
        Assert.That(bounds, Is.EqualTo(mesh.Bounds()));
        for (int i = 0; i < back.Indices.Length; ++i)
            for (int axis = 0; axis < 3; ++axis) Assert.That(Math.Abs(back.Positions[3 * back.Indices[i] + axis] - back.Positions[3 * back.Indices[i % 3 == 2 ? i - 2 : i + 1] + axis]), Is.LessThan(512));
        // Closed as before: every side of a triangle is another's too, the halved ones among them.
        var uses = new Dictionary<((double, double, double), (double, double, double)), int>();
        for (int i = 0; i < back.Indices.Length; ++i) {
            (double, double, double) At(int v) => (back.Positions[3 * v], back.Positions[3 * v + 1], back.Positions[3 * v + 2]);
            var a = At(back.Indices[i]); var b = At(back.Indices[i % 3 == 2 ? i - 2 : i + 1]);
            if (a == b) continue; // two corners a hundredth of a metre apart are one place on the lattice
            var side = a.CompareTo(b) < 0 ? (a, b) : (b, a);
            uses[side] = uses.GetValueOrDefault(side) + 1;
        }
        Assert.That(uses.Values.Where(n => n % 2 != 0), Is.Empty);
    }

    /// <summary>The review of ADR 0096, L3: a picture the encoder fails on, in a parent, put off the whole 3D commit, and on a first render nothing was published.</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void AParentsDrapeThatCannotBeEncodedIsAJpegAndTheRestIsPublished(bool serial) {
        const int size = 64;
        var output = new RegionTilesetOutput(Path.Combine(_folder.FullName, "failing"), 3, size) {
            Textures = Textures, BeforeParentDrape = node => { if (node == new NodeKey(2, 0, 0)) throw new InvalidDataException("The texture module stopped: a test"); },
        };
        var positions = new HashSet<(int, int)> { (0, 0), (1, 1) };
        if (!serial) positions.Add((2, 0)); // a second parent at zoom 2, composed at once with the first
        foreach (var (x, y) in positions) {
            using var drape = Drape(size, x + 10 * y);
            output.StageRegion(x, y, Fixtures.Terrain((_, _) => 20), drape, CancellationToken.None);
        }
        Assert.That(output.CommitOrDefer(positions, true, true, null, CancellationToken.None).Failed, Is.False);
        var mimes = output.Current.ToDictionary(node => node.Key, node => Glb.DrapeMime(Glb.Read(File.ReadAllBytes(Path.Combine(output.Folder, node.Value.Name))).Image));
        Assert.That(mimes.Where(node => node.Value == "image/jpeg").Select(node => node.Key), Is.EqualTo(new[] { new NodeKey(2, 0, 0) }));
        Assert.That(mimes.Values.Count(mime => mime == "image/ktx2"), Is.EqualTo(mimes.Count - 1).And.GreaterThan(2));
        Assert.That(File.Exists(Path.Combine(output.Folder, "tileset.json")), Is.True);
    }

    [Test]
    public void AHalvedSideMeetsItselfInTheNextTileAndKeepsItsPictureAndPages() {
        // One triangle with a side of 1,500 m along the edge, and the same side seen by the tile to the east.
        StructureMesh At(double x, double far) => new([x, -700.3, 10.2, x, 800.1, 33.7, far, 20, 12], [0, 1, 2, 0, 2, 1], [0, 0, 1, 0, 0, 1], [1, 1], [new AtlasPage(4, 4, new byte[48]), new AtlasPage(4, 4, new byte[48])]);
        var west = StructureLattice.Snap(At(256, 250), StructureLattice.Step(1)); var east = StructureLattice.Snap(At(0, 6), StructureLattice.Step(1));
        Assert.That(StructureTextureTests.RimVertices(west, 256), Has.Count.EqualTo(5).And.EqualTo(StructureTextureTests.RimVertices(east, 0)));
        Assert.That(west.PageTriangles, Is.EqualTo(new[] { west.TriangleCount / 2, west.TriangleCount / 2 }));
        for (int v = 0; v < west.VertexCount; ++v)
            if (west.Positions[3 * v] == 256) Assert.That(west.Uvs[2 * v], Is.EqualTo((west.Positions[3 * v + 1] + 700.3) / 1500.4).Within(1e-4), "a point's own place in the picture");
        Assert.That(StructureLattice.Cut(west).Sum(box => box.Parts.Sum(part => part.Indices.Count)), Is.EqualTo(west.Indices.Length));
    }

    [Test]
    public void ADamagedStructureIsRefused() {
        byte[] glb = Glb.WriteStructure(Quads(64, pages: 2), Textures);
        byte[] With(string from, string to) {
            string json = Encoding.Latin1.GetString(glb);
            Assert.That((json.Contains(from), from.Length), Is.EqualTo((true, to.Length)));
            return Encoding.Latin1.GetBytes(json.Replace(from, to));
        }
        foreach (var (from, to) in new[] { ("\"scale\":[0.0078125,", "\"scale\":[0.0078124,"), ("\"componentType\":5123", "\"componentType\":5121"), ("\"material\":1", "\"material\":7"), ("\"byteStride\":8", "\"byteStride\":4"),
                ("\"count\":256", "\"count\":999"), ("KHR_texture_basisu\":{\"source\":1", "KHR_texture_basisu\":{\"source\":9") })
            Assert.Throws<InvalidDataException>(() => Glb.ReadStructure(With(from, to)), $"{from} -> {to}");
    }

    /// <summary>A structure as it was written before ADR 0096: float32 positions and a vertex list shared by a primitive a page, PNG pages.</summary>
    private static byte[] OldStructure(StructureMesh mesh) {
        using var bin = new MemoryStream();
        var w = new BinaryWriter(bin);
        for (int v = 0; v < mesh.VertexCount; ++v) { w.Write((float)mesh.Positions[3 * v]); w.Write((float)mesh.Positions[3 * v + 2]); w.Write((float)-mesh.Positions[3 * v + 1]); }
        long uvAt = bin.Length;
        foreach (double uv in mesh.Uvs) w.Write((ushort)Math.Round(uv * 65535));
        long indexAt = bin.Length;
        foreach (int i in mesh.Indices) w.Write(i);
        var views = new List<object> { new { buffer = 0, byteOffset = 0L, byteLength = uvAt }, new { buffer = 0, byteOffset = uvAt, byteLength = indexAt - uvAt } };
        var accessors = new List<object> { new { bufferView = 0, componentType = 5126, count = mesh.VertexCount, type = "VEC3" }, new { bufferView = 1, componentType = 5123, normalized = true, count = mesh.VertexCount, type = "VEC2" } };
        long at = indexAt;
        foreach (int triangles in mesh.PageTriangles) {
            accessors.Add(new { bufferView = views.Count, componentType = 5125, count = 3 * triangles, type = "SCALAR" });
            views.Add(new { buffer = 0, byteOffset = at, byteLength = 12L * triangles });
            at += 12L * triangles;
        }
        int firstImage = views.Count;
        foreach (var page in mesh.Pages) {
            byte[] png = Glb.EncodePage(page);
            views.Add(new { buffer = 0, byteOffset = bin.Length, byteLength = (long)png.Length });
            w.Write(png);
            while (bin.Length % 4 != 0) w.Write((byte)0);
        }
        var pages = Enumerable.Range(0, mesh.Pages.Count).ToList();
        string json = JsonSerializer.Serialize(new {
            asset = new { version = "2.0" }, scene = 0, scenes = new[] { new { nodes = new[] { 0 } } }, nodes = new[] { new { mesh = 0 } },
            meshes = new[] { new { primitives = pages.Select(p => new { attributes = new { POSITION = 0, TEXCOORD_0 = 1 }, indices = 2 + p, material = p, mode = 4 }) } },
            materials = pages.Select(p => new { pbrMetallicRoughness = new { baseColorTexture = new { index = p } } }), textures = pages.Select(p => new { source = p }),
            images = pages.Select(p => new { bufferView = firstImage + p, mimeType = "image/png" }), accessors, bufferViews = views, buffers = new[] { new { byteLength = bin.Length } },
        });
        using var text = new MemoryStream(Encoding.UTF8.GetBytes(json.PadRight((json.Length + 3) / 4 * 4)));
        return Glb.Frame(text, bin);
    }

    [Test]
    public void AStructureFromBeforeTheLatticeIsReadAndComposesIntoAParent() {
        var mesh = Quads(200, east: 10.123, side: 0.07, pages: 2);
        var old = Glb.ReadStructure(OldStructure(mesh));
        Assert.That((old.Step, old.VertexCount, old.Pages.Count), Is.EqualTo((0d, mesh.VertexCount, 2)));
        Assert.That(old.Positions, Is.EqualTo(mesh.Positions).Within(1e-4));
        Assert.That(old.PageTriangles, Is.EqualTo(mesh.PageTriangles));
        Assert.That(old.Pages[1].Rgb, Is.EqualTo(mesh.Pages[1].Rgb));
        var parent = StructureBake.BakeParent([new StructureBake.ParentPart(old, 0, 0), new StructureBake.ParentPart(Glb.ReadStructure(Glb.WriteStructure(mesh, Textures)), 256, 0)], 2, CancellationToken.None);
        Assert.That(parent.Step, Is.EqualTo(1 / 64d));
        // The two children are the same thing 256 m apart, one read from each layout: so are their halves of the parent, within a step.
        var halves = Enumerable.Range(0, parent.VertexCount).Select(v => parent.Positions[3 * v]).ToLookup(x => x < 256);
        Assert.That(halves[false].Max() - 256, Is.EqualTo(halves[true].Max()).Within(2 / 64d));
    }

    // ---- the output -----------------------------------------------------------------------------------------------------------------

    private static SKBitmap Drape(int size, int seed) {
        var picture = Picture(size, size, seed);
        var bitmap = new SKBitmap(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul));
        for (int y = 0; y < size; ++y) for (int x = 0; x < size; ++x) { int at = 4 * (y * size + x); bitmap.SetPixel(x, y, new SKColor(picture.Rgba[at], picture.Rgba[at + 1], picture.Rgba[at + 2])); }
        return bitmap;
    }

    [Test]
    public void ParentsStayCloseOverSeveralLevelsAndTilesOfBothKindsComposeTogether() {
        const int size = 128, zoom = 5;
        var positions = new HashSet<(int, int)>();
        for (int y = 0; y < 4; ++y) for (int x = 0; x < 4; ++x) positions.Add((x, y));
        RegionTilesetOutput Output(string name, BasisTextures textures) => new(Path.Combine(_folder.FullName, name), zoom, size) { Textures = textures };
        void Stage(RegionTilesetOutput output, (int X, int Y) at) {
            using var drape = Drape(size, at.X + 10 * at.Y);
            output.StageRegion(at.X, at.Y, Fixtures.Terrain((_, _) => 20), drape, CancellationToken.None);
        }
        var output = Output("new", Textures);
        foreach (var at in positions) Stage(output, at);
        output.Commit(positions, true, true, null, CancellationToken.None);
        RgbaPicture Of(RegionTilesetOutput from, NodeKey key) {
            byte[] image = Glb.Read(File.ReadAllBytes(Path.Combine(from.Folder, from.Current[key].Name))).Image;
            using var picture = Glb.DecodePicture(image);
            var rgba = new byte[size * size * 4];
            for (int y = 0; y < size; ++y) for (int x = 0; x < size; ++x) { var c = picture.GetPixel(x, y); int at = 4 * (y * size + x); (rgba[at], rgba[at + 1], rgba[at + 2], rgba[at + 3]) = (c.Red, c.Green, c.Blue, 255); }
            return new RgbaPicture(size, size, rgba);
        }
        // The lossless parents: the mean of 2 x 2 texels of what is below, north on top.
        RgbaPicture Exact(NodeKey key) {
            if (key.Zoom == 1) return Picture(size, size, key.X + 10 * key.Y);
            var whole = new byte[size * size * 4];
            foreach (var child in key.Children()) {
                bool present = child.X < 4 && child.Y < 4;
                var half = present ? BasisTextures.NextLevel(Exact(child)) : null;
                if (half == null) continue;
                int left = child.X > key.X ? size / 2 : 0, top = child.Y > key.Y ? 0 : size / 2;
                for (int y = 0; y < size / 2; ++y) Array.Copy(half.Rgba, y * size * 2, whole, ((top + y) * size + left) * 4, size * 2);
            }
            return new RgbaPicture(size, size, whole);
        }
        // A parent of decoded children is hardly farther off than one made of lossless ones would be.
        for (int z = 1; z <= 3; ++z) {
            var exact = Exact(new NodeKey(z, 0, 0));
            double chain = Error(exact, Of(output, new NodeKey(z, 0, 0))), once = Error(exact, Textures.Decode(Textures.Encode(exact, PictureKind.Drape, CancellationToken.None)));
            TestContext.Out.WriteLine($"zoom {z}: {chain:0.00} levels off, {once:0.00} from lossless children");
            Assert.That(chain, Is.LessThan(once + 0.5));
        }
        foreach (string file in Directory.GetFiles(output.Folder, "*.glb")) Assert.That(Glb.DrapeMime(Glb.Read(File.ReadAllBytes(file)).Image), Is.EqualTo("image/ktx2"));
        Assert.That(File.ReadAllText(Path.Combine(output.Folder, "tileset.json")), Does.Contain(Tileset.Version + "-ktx2"));

        // Tiles from before: the published folder of a build without the encoder, one region drawn again by one with it.
        var before = Output("mixed", null);
        foreach (var at in positions) Stage(before, at);
        before.Commit(positions, true, true, null, CancellationToken.None);
        var after = Output("mixed", Textures);
        Stage(after, (0, 0));
        after.Commit(positions, true, false, null, CancellationToken.None);
        string Mime(NodeKey key) => Glb.DrapeMime(Glb.Read(File.ReadAllBytes(Path.Combine(after.Folder, after.Current[key].Name))).Image);
        Assert.That(new[] { Mime(new NodeKey(1, 0, 0)), Mime(new NodeKey(1, 1, 1)), Mime(new NodeKey(2, 0, 0)), Mime(new NodeKey(2, 2, 2)) }, Is.EqualTo(new[] { "image/ktx2", "image/jpeg", "image/ktx2", "image/jpeg" }));
        Assert.That(Error(Exact(new NodeKey(2, 0, 0)), Of(after, new NodeKey(2, 0, 0))), Is.LessThan(5));
    }

    // ---- a grid to look at ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Renders nine synthetic regions, lit, with textured and coloured buildings, a pond and parents, twice: with PNG and JPEG pictures and with KTX2 ones, into the folder
    /// <c>ANAX_KTX2_GRID</c> names (`png/3d` and `ktx2/3d`), and each region's lossless drape beside them. For the quality figures of ADR 0096; skipped without the variable.
    /// </summary>
    [Test, Explicit("writes a grid for the quality comparison")]
    public async Task WriteTheComparisonGrid() {
        string target = System.Environment.GetEnvironmentVariable("ANAX_KTX2_GRID");
        if (string.IsNullOrEmpty(target)) Assert.Ignore("ANAX_KTX2_GRID names no folder.");
        var assets = new SculptRenderTests.Assets();
        Guid Asset(Func<int, int, SKColor> colour) {
            using var bitmap = new SKBitmap(new SKImageInfo(256, 256, SKColorType.Rgba8888, SKAlphaType.Unpremul));
            for (int y = 0; y < 256; ++y) for (int x = 0; x < 256; ++x) bitmap.SetPixel(x, y, colour(x, y));
            return assets.Add(Plants.PlantFixtures.Codestream(bitmap.EncodeToJ2KLossless())).Id;
        }
        var grain = new Random(5);
        var brick = Asset((x, y) => { bool mortar = y % 32 < 3 || (x + (y / 32 % 2) * 32) % 64 < 3; int n = grain.Next(24); return mortar ? new SKColor((byte)(170 + n), (byte)(165 + n), (byte)(155 + n)) : new SKColor((byte)(140 + n), (byte)(60 + n), (byte)(45 + n)); });
        var glass = Asset((x, y) => x % 64 < 6 || y % 64 < 6 ? new SKColor(40, 42, 48) : new SKColor((byte)(90 + y / 4), (byte)(140 + y / 5), (byte)(190 + y / 8)));
        var sign = Asset((x, y) => (x / 16 + y / 16) % 2 == 0 ? new SKColor(255, 20, 140) : new SKColor(10, 240, 230));
        var wood = Asset((x, y) => { double g = Math.Sin(x * 0.12 + Math.Sin(y * 0.02) * 4) * 18 + grain.Next(10); return new SKColor((byte)(120 + g), (byte)(82 + g), (byte)(48 + g)); });
        Guid?[] kinds = [brick, glass, sign, wood, null, null];
        var field = EnvironmentField.Uniform(EnvironmentShadowTests.SunAt(42, 30));
        var regions = new Dictionary<(int X, int Y), (Terrain Terrain, Prim[] Prims)>();
        for (int y = 0; y < 3; ++y)
            for (int x = 0; x < 3; ++x) {
                var random = new Random(100 * y + x);
                int px = x, py = y;
                var terrain = Fixtures.Terrain((hx, hy) => 24 + 4 * Math.Sin((hx + 256 * px) / 40.0) * Math.Cos((hy + 256 * py) / 33.0) - (Math.Pow(hx - 190, 2) + Math.Pow(hy - 60, 2) < 1600 ? 9 : 0), water: 20);
                var prims = Enumerable.Range(0, 70).Select(i => {
                    var kind = kinds[random.Next(kinds.Length)];
                    var size = new Vector3(3 + 14 * random.NextSingle(), 3 + 14 * random.NextSingle(), 4 + 26 * random.NextSingle() * random.NextSingle());
                    var entry = new Primitive.TextureEntry(new UUID(kind ?? Guid.Parse(Texture.BLANK_TEXTURE_ID)));
                    entry.DefaultTexture.RGBA = kind == null ? new Color4(random.NextSingle(), random.NextSingle(), random.NextSingle(), 1) : new Color4(1, 1, 1, 1);
                    entry.DefaultTexture.RepeatU = size.X / 4; entry.DefaultTexture.RepeatV = size.Z / 4;
                    entry.DefaultTexture.Fullbright = kind == sign;
                    var prim = ShapeRenderTests.Prim(i % 5 == 0 ? UnitTests.Geometry.ShapeMeshTests.Cylinder : PrimShape.Box, new Vector3(12 + 232 * random.NextSingle(), 12 + 232 * random.NextSingle(), 24 + size.Z / 2 - 2), size,
                        Quaternion.CreateFromEulers(0, 0, random.NextSingle() * 3), entry);
                    Fixtures.Set(prim, "RegionId", (Guid?)RegionId);
                    return prim;
                }).ToArray();
                regions[(1000 + x, 1000 + y)] = (terrain, prims);
            }
        await using var cache = new TextureCache(assets.Read);
        var renderer = new OBBRenderer(EnvironmentScene.Config(), cache) { DrawWaterSurface = false };
        var baker = new RegionStructureBaker(renderer, null, TimeSpan.FromMinutes(20));
        var outputs = new[] { ("png", (BasisTextures)null), ("ktx2", Textures) }.Select(kind => new RegionTilesetOutput(Path.Combine(target, kind.Item1), 6, 512) { Textures = kind.Item2, LookSalt = LookSalt.FromConfiguration("seed", "rdb") }).ToArray();
        Directory.CreateDirectory(Path.Combine(target, "drapes"));
        foreach (var (at, (terrain, prims)) in regions) {
            var bake = await baker.BakeRegionAsync(RegionId, at.X, at.Y, terrain, prims, StructureBake.AllNeighbours, new Vector2(at.X, at.Y), field, [], _ => false, _ => false, CancellationToken.None);
            using (bake.Drape) {
                foreach (var output in outputs) output.StageRegion(at.X, at.Y, bake.Terrain, bake.Drape.Bitmap, bake.Structure, CancellationToken.None, field, bake.Drape.Water);
                using var image = SKImage.FromBitmap(bake.Drape.Water?.Bed ?? bake.Drape.Bitmap);
                using var png = image.Encode(SKEncodedImageFormat.Png, 100);
                File.WriteAllBytes(Path.Combine(target, "drapes", $"1-{at.X}-{at.Y}.png"), png.ToArray());
            }
        }
        foreach (var output in outputs) {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            output.Commit(regions.Keys.ToHashSet(), true, true, null, CancellationToken.None);
            TestContext.Out.WriteLine($"{output.Folder}: {output.Current.Count} nodes, commit {clock.ElapsedMilliseconds} ms");
        }
        // The pictures of every KTX2 tile as the server reads them, for the comparison script.
        string decoded = Directory.CreateDirectory(Path.Combine(target, "decoded")).FullName;
        foreach (var (key, entry) in outputs[1].Current) {
            using (var drape = Glb.DecodePicture(Glb.Read(File.ReadAllBytes(Path.Combine(outputs[1].Folder, entry.Name))).Image)) {
                using var image = SKImage.FromBitmap(drape);
                using var png = image.Encode(SKEncodedImageFormat.Png, 100);
                File.WriteAllBytes(Path.Combine(decoded, $"{key.Zoom}-{key.X}-{key.Y}.png"), png.ToArray());
            }
            if (entry.Structure == null) continue;
            var pages = Glb.ReadStructure(File.ReadAllBytes(Path.Combine(outputs[1].Folder, entry.Structure))).Pages;
            for (int p = 0; p < pages.Count; ++p) File.WriteAllBytes(Path.Combine(decoded, $"{key.Zoom}-{key.X}-{key.Y}-structure_{p}.png"), Glb.EncodePage(pages[p]));
        }
    }
}
