using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using DataReader;
using Chattel.Stratus;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Geometry;

namespace UnitTests.Rendering;

/// <summary>
/// Legacy-material rendering through the production renderer for parametric, sculpt and mesh prims. Pixel oracles come from
/// the generator's alpha-mask texture (4x4, column alpha 0, 64, 128, 255, constant RGB(200,100,40)), the fence cut-out
/// (7/16 bars) and plain geometry arithmetic; the same texture/material is rendered through all three prim kinds.
/// </summary>
[TestFixture, Category("Rendering")]
public class MaterialRenderTests {
    private static readonly SKColor Terrain = Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia();
    private static readonly SKColor Orange = new(200, 100, 40);
    private static readonly Guid Legacy = MaterialBlobTests.Asymmetric;
    private const sbyte MeshAssetType = 49;

    private static SKColor Over(SKColor source, int alpha, SKColor background) => new(
        (byte)((source.Red * alpha + background.Red * (255 - alpha) + 127) / 255),
        (byte)((source.Green * alpha + background.Green * (255 - alpha) + 127) / 255),
        (byte)((source.Blue * alpha + background.Blue * (255 - alpha) + 127) / 255));

    private static IEnumerable<(int X, int Y, SKColor Color)> AllPixels(DirectBitmap bitmap) {
        for (int y = 0; y < bitmap.Height; ++y) for (int x = 0; x < bitmap.Width; ++x) yield return (x, y, bitmap.Bitmap.GetPixel(x, y));
    }

    private static byte[] Blob(byte mode, byte cutoff = 0) => MaterialBlobTests.Blob((Legacy, mode, cutoff));

    private static Primitive.TextureEntry Entry(Guid texture, bool legacy = true, Action<Primitive.TextureEntry> more = null) {
        var entry = new Primitive.TextureEntry(new UUID(texture));
        entry.DefaultTexture.RGBA = Color4.White;
        if (legacy) entry.DefaultTexture.MaterialID = new UUID(Legacy);
        more?.Invoke(entry);
        return entry;
    }

    /// <summary>A flat parametric box (64x64x2 unless told otherwise) whose top face is the visible one.</summary>
    private static Prim Box(Primitive.TextureEntry entry, byte[] blob, Vector3? scale = null, Vector3? position = null) {
        var prim = TextureDetailTests.Prim(entry.DefaultTexture.TextureID.Guid, scale ?? new Vector3(64, 64, 2));
        Fixtures.Set(prim, "Texture", entry.GetBytes()); Fixtures.Set(prim, "Materials", blob);
        if (position != null) Fixtures.Set(prim, "GroupPosition", position.Value);
        return prim;
    }

    private static Task<DirectBitmap> Render(SculptRenderTests.Assets assets, params Prim[] prims) => MeshRenderTests.RenderAsync(assets, prims);

    private static (SculptRenderTests.Assets Assets, StratusAsset Texture) AlphaMask() {
        var assets = new SculptRenderTests.Assets();
        return (assets, assets.Add("textures/alpha-mask.jp2"));
    }

    // ---- Parametric: mask versus blend of the same texture ---------------------------------------------------------------------

    [Test]
    public async Task AlphaMaskCutoff128ShowsColumnsTwoAndThreeOpaqueAndHidesTheRestWhileBlendShowsTheGradient() {
        var (assets, texture) = AlphaMask();
        using var mask = await Render(assets, Box(Entry(texture.Id), Blob(MaterialAlphaMode.Mask, 128)));
        using var blend = await Render(assets, Box(Entry(texture.Id), Blob(MaterialAlphaMode.Blend)));
        using var plain = await Render(assets, Box(Entry(texture.Id, legacy: false), null));
        Fixtures.Review("material-alphamask128-box.png", mask.Bitmap);
        Fixtures.Review("material-blend-box.png", blend.Bitmap);
        // The 64-pixel face spans x 96..160; texture columns are 16 pixels wide with alpha 0, 64, 128, 255.
        foreach (int y in new[] { 110, 128, 150 }) {
            Assert.That(mask.Bitmap.GetPixel(100, y), Is.EqualTo(Terrain), "column 0, alpha 0");
            Assert.That(mask.Bitmap.GetPixel(120, y), Is.EqualTo(Terrain), "column 1, alpha 64 is below the cutoff and is not blended in");
            Assert.That(mask.Bitmap.GetPixel(136, y), Is.EqualTo(Orange), "column 2, alpha 128 equals the cutoff and passes, fully opaque");
            Assert.That(mask.Bitmap.GetPixel(150, y), Is.EqualTo(Orange), "column 3");
            Assert.That(blend.Bitmap.GetPixel(100, y), Is.EqualTo(Terrain));
            Assert.That(blend.Bitmap.GetPixel(120, y), Is.EqualTo(Over(Orange, 64, Terrain)), "blend keeps the partial alpha");
            Assert.That(blend.Bitmap.GetPixel(136, y), Is.EqualTo(Over(Orange, 128, Terrain)));
            Assert.That(blend.Bitmap.GetPixel(150, y), Is.EqualTo(Orange));
        }
        Assert.That(AllPixels(plain).Select(p => p.Color), Is.EqualTo(AllPixels(blend).Select(p => p.Color)), "a blend material is the same as no material");
        Assert.That(AllPixels(mask).Select(p => p.Color).Distinct().OrderBy(c => (uint)c), Is.EqualTo(new[] { Terrain, Orange }.OrderBy(c => (uint)c)),
            "a mask face has exactly two colors: nothing partially transparent");
    }

    [TestCase((byte)129, 1)]
    [TestCase((byte)128, 2)]
    [TestCase((byte)65, 2)]
    [TestCase((byte)64, 3)]
    [TestCase((byte)1, 3)]
    [TestCase((byte)0, 3)]
    [TestCase((byte)255, 1)]
    public async Task EqualityPassesAndEveryCutoffSelectsTheRightColumns(byte cutoff, int opaqueColumns) {
        var (assets, texture) = AlphaMask();
        using var image = await Render(assets, Box(Entry(texture.Id), Blob(MaterialAlphaMode.Mask, cutoff)));
        int opaque = AllPixels(image).Count(p => p.Color == Orange);
        Assert.That(opaque, Is.EqualTo(opaqueColumns * 16 * 64).Within(64 * 2), $"cutoff {cutoff}: {opaqueColumns} of 4 columns");
        Assert.That(AllPixels(image).All(p => p.Color == Terrain || p.Color == Orange), Is.True);
        Assert.That(image.Bitmap.GetPixel(150, 128), Is.EqualTo(Orange), "the opaque column passes every cutoff");
    }

    [Test]
    public async Task CoverageAtOnePixelIsTheSourceTexelFractionNotTheMeanAlpha() {
        var (assets, texture) = AlphaMask();
        // A 1x1-pixel prim samples the 1x1 level: mask coverage 1/2 (alpha 128) against ordinary mean alpha floor(111.75) = 111.
        var position = new Vector3(128.5f, 128.5f, 30);
        using var mask = await Render(assets, Box(Entry(texture.Id), Blob(MaterialAlphaMode.Mask, 128), new Vector3(1, 1, 1), position));
        using var ordinary = await Render(assets, Box(Entry(texture.Id, legacy: false), null, new Vector3(1, 1, 1), position));
        Assert.That(mask.Bitmap.GetPixel(128, 127), Is.EqualTo(Over(Orange, 128, Terrain)));
        Assert.That(ordinary.Bitmap.GetPixel(128, 127), Is.EqualTo(Over(Orange, 111, Terrain)));
        Assert.That(mask.Bitmap.GetPixel(128, 127), Is.Not.EqualTo(ordinary.Bitmap.GetPixel(128, 127)));
        using var quarter = await Render(assets, Box(Entry(texture.Id), Blob(MaterialAlphaMode.Mask, 255), new Vector3(1, 1, 1), position));
        Assert.That(quarter.Bitmap.GetPixel(128, 127), Is.EqualTo(Over(Orange, 64, Terrain)), "cutoff 255 passes 1/4 of the texels");
    }

    [Test]
    public async Task FenceCutOutWithAnAlphaMaskKeepsItsBarsAndHolesAndNeverShowsTheHoleRgb() {
        var assets = new SculptRenderTests.Assets(); var fence = assets.Add("textures/fence-cutout.jp2");
        using var mask = await Render(assets, Box(Entry(fence.Id), Blob(MaterialAlphaMode.Mask, 128)));
        using var blend = await Render(assets, Box(Entry(fence.Id), Blob(MaterialAlphaMode.Blend)));
        Fixtures.Review("material-fence-mask.png", mask.Bitmap);
        Fixtures.Review("material-fence-blend.png", blend.Bitmap);
        var bar = new SKColor(32, 180, 80);
        int terrain = 0, bars = 0, mixed = 0;
        for (int y = 98; y < 158; ++y)
            for (int x = 98; x < 158; ++x) {
                var color = mask.Bitmap.GetPixel(x, y);
                if (color == Terrain) ++terrain; else if (color == bar) ++bars; else ++mixed;
                // Every pixel lies on the segment between terrain and bar color: the hole's RGB(250,1,240) never appears.
                double a = (color.Red - Terrain.Red) / (double)(bar.Red - Terrain.Red);
                Assert.That(color.Green, Is.EqualTo(Terrain.Green + a * (bar.Green - Terrain.Green)).Within(2), $"({x},{y}) {color}");
                Assert.That(color.Blue, Is.EqualTo(Terrain.Blue + a * (bar.Blue - Terrain.Blue)).Within(2), $"({x},{y}) {color}");
            }
        Assert.That(terrain, Is.GreaterThan(1000)); Assert.That(bars, Is.GreaterThan(1000));
        // The fence's alpha is binary, so a mask and a blend of it cover the same share: mean alpha equals source texel fraction.
        double maskShare = AllPixels(mask).Count(p => p.Color != Terrain), blendShare = AllPixels(blend).Count(p => p.Color != Terrain);
        Assert.That(maskShare, Is.EqualTo(blendShare).Within(blendShare * .02));
    }

    [Test]
    public async Task HiddenPictureWithAMaskStillReducesToGrayBecauseCoverageIsFromTheOriginalTexels() {
        var assets = new SculptRenderTests.Assets(); var hidden = assets.Add("textures/hidden-picture.jp2");
        using var image = await Render(assets, Box(Entry(hidden.Id), Blob(MaterialAlphaMode.Mask, 128), new Vector3(16, 16, 2)));
        Fixtures.Review("material-hidden-picture-mask.png", image.Bitmap);
        for (int y = 121; y < 135; ++y) for (int x = 121; x < 135; ++x)
            Assert.That(image.Bitmap.GetPixel(x, y), Is.EqualTo(new SKColor(128, 128, 128)), "area reduction cannot reveal the sparse-sampled X");
    }

    [Test]
    public async Task AnAlphaZeroTextureUnderAMaskAtCutoffZeroDrawsNothing() {
        var assets = new SculptRenderTests.Assets(); var texture = assets.Add("textures/alpha-zero-rgb.jp2");
        foreach (byte cutoff in new byte[] { 0, 1, 128 }) {
            using var image = await Render(assets, Box(Entry(texture.Id), Blob(MaterialAlphaMode.Mask, cutoff)));
            Assert.That(AllPixels(image).All(p => p.Color == Terrain), Is.True, "cutoff " + cutoff + ": alpha 0 never passes and its RGB is never shown");
        }
    }

    // ---- Combined face alpha ----------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task TextureEntryAlphaMultipliesTextureAlphaForBlendNoneAndEmissiveMaterials() {
        var (assets, texture) = AlphaMask();
        foreach (byte mode in new[] { MaterialAlphaMode.None, MaterialAlphaMode.Blend, MaterialAlphaMode.Emissive }) {
            var entry = Entry(texture.Id, more: e => e.DefaultTexture.RGBA = new Color4(1f, 1f, 1f, .5f));
            var stored = new Primitive.TextureEntry(entry.GetBytes(), 0, entry.GetBytes().Length).GetFace(0).RGBA.A;
            using var image = await Render(assets, Box(entry, Blob(mode)));
            Assert.That(image.Bitmap.GetPixel(100, 128), Is.EqualTo(Terrain), $"mode {mode}: texture alpha 0 stays absent");
            foreach (var (x, source) in new[] { (120, 64), (136, 128), (150, 255) })
                Assert.That(image.Bitmap.GetPixel(x, 128), Is.EqualTo(Over(Orange, (byte)(stored * source), Terrain)), $"mode {mode} column at {x}: face alpha x texture alpha");
        }
    }

    [Test]
    public async Task APartiallyTransparentMaskFaceDrawsAsOrdinaryBlendingWithNoCutoffAndAnOpaqueOneStillMasks() {
        var (assets, texture) = AlphaMask();
        // Viewer: below 0.999 the face is alpha blended (texture alpha x face alpha) whatever the material's mode.
        foreach (float alpha in new[] { .5f, .99f, 254f / 255 }) {
            Primitive.TextureEntry Faded(byte[] _) => Entry(texture.Id, more: e => e.DefaultTexture.RGBA = new Color4(1f, 1f, 1f, alpha));
            using var mask = await Render(assets, Box(Faded(null), Blob(MaterialAlphaMode.Mask, 100)));
            using var blend = await Render(assets, Box(Faded(null), Blob(MaterialAlphaMode.Blend)));
            using var plain = await Render(assets, Box(Entry(texture.Id, legacy: false, more: e => e.DefaultTexture.RGBA = new Color4(1f, 1f, 1f, alpha)), null));
            if (alpha == .5f) Fixtures.Review("material-mask-faded-as-blend.png", mask.Bitmap);
            Assert.That(AllPixels(mask).Select(p => p.Color), Is.EqualTo(AllPixels(blend).Select(p => p.Color)), "face alpha " + alpha + ": identical to the blend material");
            Assert.That(AllPixels(mask).Select(p => p.Color), Is.EqualTo(AllPixels(plain).Select(p => p.Color)), "and to no material at all");
            // Alpha 64 (column 1) is below the cutoff of 100 and would vanish under a mask, but it blends here.
            Assert.That(mask.Bitmap.GetPixel(120, 128), Is.Not.EqualTo(Terrain), "no cutoff is applied");
        }
        using var opaque = await Render(assets, Box(Entry(texture.Id, more: e => e.DefaultTexture.RGBA = new Color4(1f, 1f, 1f, 1f)), Blob(MaterialAlphaMode.Mask, 100)));
        Assert.That(opaque.Bitmap.GetPixel(136, 128), Is.EqualTo(Orange));
        Assert.That(opaque.Bitmap.GetPixel(120, 128), Is.EqualTo(Terrain), "fully opaque: the mask applies");
        using var invisible = await Render(assets, Box(Entry(texture.Id, more: e => e.DefaultTexture.RGBA = new Color4(1f, 1f, 1f, 0f)), Blob(MaterialAlphaMode.Mask, 0)));
        Assert.That(AllPixels(invisible).All(p => p.Color == Terrain), Is.True);
    }

    [Test]
    public async Task TintAppliesToMaskedFacesLikeOrdinaryOnes() {
        var (assets, texture) = AlphaMask();
        using var image = await Render(assets, Box(Entry(texture.Id, more: e => e.DefaultTexture.RGBA = new Color4(1f, 0f, 0f, 1f)), Blob(MaterialAlphaMode.Mask, 128)));
        Assert.That(image.Bitmap.GetPixel(150, 128), Is.EqualTo(new SKColor(200, 0, 0)));
        Assert.That(image.Bitmap.GetPixel(120, 128), Is.EqualTo(Terrain));
    }

    // ---- Omission, decided before reads ------------------------------------------------------------------------------------------------------

    private static Guid Pbr => Guid.Parse("fedcba98-7654-3210-0123-456789abcdef");

    [Test]
    public async Task PbrMalformedUnknownDefaultAndUnknownModeFacesAreOmittedWithoutAnyAssetRead() {
        var (assets, texture) = AlphaMask();
        var cases = new (string Name, Primitive.TextureEntry Entry, byte[] Blob)[] {
            ("PBR identity", Entry(texture.Id, true, e => e.DefaultTexture.RenderMaterialID = new UUID(Pbr)), Blob(MaterialAlphaMode.Mask, 128)),
            ("PBR without legacy id", Entry(texture.Id, false, e => e.DefaultTexture.RenderMaterialID = new UUID(Pbr)), null),
            ("truncated blob", Entry(texture.Id), File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "geometry-fixtures", "materials", "truncated.pb"))),
            ("duplicate keys", Entry(texture.Id), MaterialBlobTests.Blob((Legacy, 2, 128), (Legacy, 1, 0))),
            ("no blob", Entry(texture.Id), null),
            ("unknown id", Entry(texture.Id), MaterialBlobTests.Blob((Guid.Parse("11111111-1111-1111-1111-111111111111"), 2, 128))),
            ("mode default", Entry(texture.Id), Blob(MaterialAlphaMode.Default, 128)),
            ("mode 5", Entry(texture.Id), Blob(5, 128)),
            ("mode 255", Entry(texture.Id), Blob(255, 128)),
        };
        foreach (var (name, entry, blob) in cases) {
            using var image = await Render(assets, Box(entry, blob));
            Assert.That(AllPixels(image).All(p => p.Color == Terrain), Is.True, name);
        }
        Assert.That(assets.Reads, Is.Zero, "every case is decided from the entry and blob alone");
    }

    /// <summary>The prim's extra parameters with a render-material parameter (0x80) appended that lists the given faces (ADR 0083).</summary>
    private static byte[] WithPbrFaces(byte[] extraParams, params byte[] faces) {
        var parameters = extraParams is { Length: > 0 } ? extraParams : [0];
        var entries = PbrWire.RenderMaterialValue(faces.Select(f => (f, Pbr)).ToArray());
        var bytes = new List<byte> { (byte)(parameters[0] + 1) };
        bytes.AddRange(parameters.AsSpan(1).ToArray());
        bytes.AddRange(BitConverter.GetBytes((ushort)0x80)); bytes.AddRange(BitConverter.GetBytes(entries.Length)); bytes.AddRange(entries);
        return bytes.ToArray();
    }

    [Test]
    public async Task AFaceNamedByTheRenderMaterialParameterIgnoresItsTextureEntryAndIsOmittedWhenItsMaterialIsMissing() {
        // The texture entry is an ordinary opaque texture with a legacy mask material: before ADR 0083 this drew, because Halcyon never writes the
        // texture-entry render-material id the old rule looked at. Halcyon lists the PBR face in the 0x80 extra parameter instead. Since
        // ADR 0083 the face is drawn from its material document; this one's (Pbr) is not in the store, so the face is omitted.
        var (assets, texture) = AlphaMask();
        Prim PbrBox(params byte[] faces) {
            var prim = Box(Entry(texture.Id), Blob(MaterialAlphaMode.Mask, 128));
            Fixtures.Set(prim, "ExtraParams", WithPbrFaces(null, faces));
            return prim;
        }
        using var plain = await Render(assets, Box(Entry(texture.Id), Blob(MaterialAlphaMode.Mask, 128)));
        Assert.That(AllPixels(plain).Any(p => p.Color == Orange), Is.True, "the same box draws without the parameter");
        var readsBefore = assets.Reads;
        using (var top = await Render(assets, PbrBox(0)))
            Assert.That(AllPixels(top).All(p => p.Color == Terrain), Is.True, "face 0 is the top, the only face seen from above: the box vanishes");
        Assert.That(assets.Reads, Is.EqualTo(readsBefore + 1), "the missing material is read once and the texture entry's texture never");
        // A PBR face that is not the top leaves the top as it was.
        using (var side = await Render(assets, PbrBox(1, 2, 3, 4, 5)))
            Assert.That(AllPixels(side).Select(p => p.Color), Is.EqualTo(AllPixels(plain).Select(p => p.Color)));
        // A listed face that is 45 or more, or has a null id, is no PBR face.
        var dropped = Box(Entry(texture.Id), Blob(MaterialAlphaMode.Mask, 128));
        Fixtures.Set(dropped, "ExtraParams", ExtraParamsLightTests.Blob((0x80, PbrWire.RenderMaterialValue((45, Pbr), (0, Guid.Empty)))));
        using (var kept = await Render(assets, dropped))
            Assert.That(AllPixels(kept).Select(p => p.Color), Is.EqualTo(AllPixels(plain).Select(p => p.Color)));
    }

    [Test]
    public async Task EveryFaceOfAMeshNamedByTheRenderMaterialParameterSkipsTheMeshReadOnlyWhenNoneCanBeDrawn() {
        var assets = new SculptRenderTests.Assets(); var mesh = assets.Add(MeshTestAssets.FixtureBytes("high-only.llmesh"), MeshAssetType);
        var entry = new Primitive.TextureEntry(new UUID(Guid.Parse(Texture.BLANK_TEXTURE_ID)));
        entry.DefaultTexture.RGBA = new Color4(0f, 1f, 0f, 1f);
        Prim MeshPrim(byte[] materials, params byte[] pbrFaces) {
            var prim = MeshRenderTests.MeshPrim(mesh.Id, 0, new Vector3(128, 128, 60), new Vector3(100, 100, 40), entry: entry);
            if (pbrFaces.Length > 0) Fixtures.Set(prim, "ExtraParams", WithPbrFaces(SculptRenderTests.BuildExtraParams(mesh.Id, 5), pbrFaces));
            if (materials != null) Fixtures.Set(prim, "Materials", materials);
            return prim;
        }
        using (var drawn = await Render(assets, MeshPrim(null))) Assert.That(AllPixels(drawn).Any(p => p.Color == SKColors.Lime), Is.True);
        // Since ADR 0083 a certain PBR face is drawn from its material, which is read after the geometry: the mesh is read. This material is
        // missing, so every face is still omitted.
        var readsBefore = assets.Reads;
        using (var missing = await Render(assets, MeshPrim(null, 0, 1, 2, 3, 4, 5, 6, 7))) Assert.That(AllPixels(missing).All(p => p.Color == Terrain), Is.True);
        Assert.That(assets.Reads, Is.GreaterThan(readsBefore), "a certain PBR face may draw: the mesh asset is read");
        // Uncertain PBR faces (an override set naming ten faces, which no viewer applies) are omitted before any read.
        var uncertain = PbrWire.Materials(null, Enumerable.Range(0, 10).Select(f => PbrWire.Record(f, PbrWire.Fixed32(8, 0.5f))).ToArray());
        readsBefore = assets.Reads;
        using (var none = await Render(assets, MeshPrim(uncertain, 0, 1, 2, 3, 4, 5, 6, 7))) Assert.That(AllPixels(none).All(p => p.Color == Terrain), Is.True);
        Assert.That(assets.Reads, Is.EqualTo(readsBefore), "all eight possible faces are uncertain PBR faces: the mesh asset is not read");
    }

    [Test]
    public async Task AMalformedBlobOmitsOnlyFacesThatReferenceAMaterialOnAMeshAndPbrOmitsOnlyItsFace() {
        var assets = new SculptRenderTests.Assets(); var mesh = assets.Add(MeshTestAssets.FixtureBytes("high-only.llmesh"), MeshAssetType);
        var blank = Guid.Parse(Texture.BLANK_TEXTURE_ID);
        Primitive.TextureEntry Faces(Action<Primitive.TextureEntry> more) {
            var entry = new Primitive.TextureEntry(new UUID(blank));
            entry.DefaultTexture.RGBA = new Color4(0f, 1f, 0f, 1f);
            entry.CreateFace(1).RGBA = new Color4(1f, 0f, 0f, 1f); entry.CreateFace(2).RGBA = new Color4(0f, 0f, 1f, 1f);
            more(entry); return entry;
        }
        Prim MeshPrim(Primitive.TextureEntry entry, byte[] blob) {
            var prim = MeshRenderTests.MeshPrim(mesh.Id, 0, new Vector3(128, 128, 60), new Vector3(100, 100, 40), entry: entry);
            Fixtures.Set(prim, "Materials", blob); return prim;
        }
        SKColor At(DirectBitmap bitmap, double x, double y) => bitmap.Bitmap.GetPixel((int)Math.Floor(128 + 100 * x), (int)Math.Floor(128 - 100 * y));
        // Face 1 (the ring) references a material in a malformed blob; face 2 (the triangle) references none.
        using (var malformed = await Render(assets, MeshPrim(Faces(e => e.CreateFace(1).MaterialID = new UUID(Legacy)), [0x0a, 0x7f, 1, 2]))) {
            Fixtures.Review("material-mesh-malformed-ring-omitted.png", malformed.Bitmap);
            Assert.That(At(malformed, 0, 0), Is.EqualTo(Terrain), "the referencing face is omitted");
            Assert.That(At(malformed, 0.28, -0.42), Is.EqualTo(SKColors.Blue), "an unrelated face still draws");
        }
        // PBR on face 1 only.
        using (var pbr = await Render(assets, MeshPrim(Faces(e => e.CreateFace(1).RenderMaterialID = new UUID(Pbr)), null))) {
            Assert.That(At(pbr, 0, 0), Is.EqualTo(Terrain)); Assert.That(At(pbr, 0.28, -0.42), Is.EqualTo(SKColors.Blue));
        }
        // A mask material on a blank-textured face (opaque everywhere) passes it whole, at any cutoff.
        foreach (byte cutoff in new byte[] { 0, 128, 255 })
            using (var ok = await Render(assets, MeshPrim(Faces(e => e.CreateFace(1).MaterialID = new UUID(Legacy)), Blob(MaterialAlphaMode.Mask, cutoff)))) {
                Assert.That(At(ok, 0, 0), Is.EqualTo(SKColors.Red), "cutoff " + cutoff);
                Assert.That(At(ok, -0.2, 0), Is.EqualTo(Terrain), "the ring's hole stays open");
            }
        // Every face of a mesh omitted by its material skips the geometry read as well.
        var readsBefore = assets.Reads;
        var all = Faces(e => { e.DefaultTexture.RenderMaterialID = new UUID(Pbr); });
        using (var none = await Render(assets, MeshPrim(all, null))) Assert.That(AllPixels(none).All(p => p.Color == Terrain), Is.True);
        Assert.That(assets.Reads, Is.EqualTo(readsBefore), "all eight possible faces are omitted before the mesh asset is read");
    }

    [Test]
    public async Task ACorruptMissingOrFailingMaskTextureOmitsOrFailsLikeAnOrdinaryTexture() {
        var assets = new SculptRenderTests.Assets();
        var corrupt = assets.Add([1, 2, 3, 4], 0);
        using (var image = await Render(assets, Box(Entry(corrupt.Id), Blob(MaterialAlphaMode.Mask, 128))))
            Assert.That(AllPixels(image).All(p => p.Color == Terrain), Is.True, "undecodable: omitted, not memoized");
        using (var missing = await Render(assets, Box(Entry(Guid.NewGuid()), Blob(MaterialAlphaMode.Mask, 128))))
            Assert.That(AllPixels(missing).All(p => p.Color == Terrain), Is.True, "missing asset: omitted");
        // A transport failure aborts the render so the previous output is kept.
        await using var cache = new TextureCache((_, _) => throw new IOException("transport"));
        using var bitmap = new DirectBitmap(256, 256);
        await Assert.ThrowsAsync<IOException>(async () => await new OBBRenderer(Fixtures.Config("."), cache)
            .RenderAsync(Fixtures.Terrain(), Vector2.Zero, [Box(Entry(Guid.NewGuid()), Blob(MaterialAlphaMode.Mask, 128))], bitmap));
    }

    // ---- The same texture and material on every prim kind ---------------------------------------------------------------------------------------

    private static Prim SculptPlane(Guid sculpt, Primitive.TextureEntry entry, byte[] blob, Vector3 scale) {
        // Type 3 plane with invert faces up (see SculptRenderTests).
        var prim = ShapeRenderTests.Prim(PrimShape.Box, new Vector3(128, 128, 60), scale, null, entry);
        Fixtures.Set(prim, "ExtraParams", SculptRenderTests.BuildExtraParams(sculpt, 3 | 0x40)); Fixtures.Set(prim, "Materials", blob);
        return prim;
    }

    private static Prim MeshQuad(Guid mesh, Primitive.TextureEntry entry, byte[] blob, Vector3 scale) {
        var prim = MeshRenderTests.MeshPrim(mesh, 0, new Vector3(128, 128, 60), scale, entry: entry);
        Fixtures.Set(prim, "Materials", blob); return prim;
    }

    [Test]
    public async Task ParametricSculptAndMeshPrimsApplyTheSameMaskIdenticallyThroughTheSameFaceFunction() {
        var (assets, texture) = AlphaMask();
        var sculpt = assets.Add("sculpts/plane-16.jp2");
        var quad = assets.Add(MeshTestAssets.Asset([MeshTestAssets.Quad()]), MeshAssetType);
        var blank = Guid.Parse(Texture.BLANK_TEXTURE_ID);
        var kinds = new (string Name, Func<Primitive.TextureEntry, byte[], Prim> Make)[] {
            ("parametric", (entry, blob) => Box(entry, blob, new Vector3(64, 64, 2))),
            ("sculpt", (entry, blob) => SculptPlane(sculpt.Id, entry, blob, new Vector3(64, 64, 20))),
            ("mesh", (entry, blob) => MeshQuad(quad.Id, entry, blob, new Vector3(64, 64, 20))),
        };
        foreach (var (name, make) in kinds) {
            // Reference footprint: the same prim with an opaque blank texture and no material.
            using var full = await Render(assets, make(Entry(blank, legacy: false), null));
            int area = AllPixels(full).Count(p => p.Color != Terrain);
            Assert.That(area, Is.GreaterThan(3500), name + " covers its face");
            using var mask = await Render(assets, make(Entry(texture.Id), Blob(MaterialAlphaMode.Mask, 128)));
            using var blend = await Render(assets, make(Entry(texture.Id), Blob(MaterialAlphaMode.Blend)));
            Fixtures.Review($"material-alphamask128-{name}.png", mask.Bitmap);
            Fixtures.Review($"material-blend-{name}.png", blend.Bitmap);
            var colors = AllPixels(mask).Select(p => p.Color).Distinct().ToList();
            Assert.That(colors.Except([Terrain, Orange]), Is.Empty, $"{name}: nothing partially transparent appears");
            int opaque = AllPixels(mask).Count(p => p.Color == Orange);
            Assert.That(opaque, Is.EqualTo(area / 2).Within(area * .04), $"{name}: half of the face's area passes cutoff 128");
            Assert.That(AllPixels(blend).Select(p => p.Color).Distinct().Count(), Is.GreaterThan(3), $"{name}: blend keeps its gradient");
            // Mask never exceeds what blend draws, and drawn texture area is only ever a subset of the face.
            Assert.That(AllPixels(mask).Count(p => p.Color != Terrain), Is.LessThan(AllPixels(blend).Count(p => p.Color != Terrain)));
        }
    }

    [Test]
    public async Task ManyFacesReferencingTheSameMaterialShareOneTextureRead() {
        var (assets, texture) = AlphaMask();
        var entry = Entry(texture.Id, more: e => { for (uint f = 1; f < 6; ++f) e.CreateFace(f).MaterialID = new UUID(Legacy); });
        using var image = await Render(assets, Box(entry, Blob(MaterialAlphaMode.Mask, 128)));
        Assert.That(image.Bitmap.GetPixel(150, 128), Is.EqualTo(Orange));
        Assert.That(assets.Reads, Is.EqualTo(1), "one texture read and one mask variant serve every face of the prim");
    }
}
