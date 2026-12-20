using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using Chattel.Stratus;
using CoreJ2K.Skia;
using DataReader;
using LibreMetaverse;
using SkiaSharp;
using UnitTests.Eep;
using UnitTests.Geometry;
using UnitTests.Plants;

namespace UnitTests.Rendering;

/// <summary>
/// Synthetic stand-ins for the panels (F1 to F11 and the visibility pair F10a and F10b), for the
/// render goldens (ADR 0083). Panels are 20 m flat boxes on flat ground at 30 m (water at 20 m), every face named by the render-material parameter,
/// so the top is a PBR face. It also has the data textures: synthetic bricks (base colour, a tangent-space normal map and metallic-roughness with
/// occlusion) and a patterned emissive texture, made here and encoded as lossless JPEG 2000.
/// </summary>
internal static class PbrScene {
    internal const float Ground = 30, PanelTop = 31, Size = 20;
    internal static readonly Guid HalcyonTransparent = Guid.Parse("8dcd4a48-2d37-4909-9f78-f7a9eb4ef903");

    /// <summary>A material document: glTF JSON with the given factors, mode, and optional textures and base colour transform.</summary>
    internal static string Json(float[] baseColor, float metallic, float roughness, string mode = "OPAQUE", float cutoff = 0.5f, Guid? baseTexture = null,
            float[] offset = null, float[] scale = null, float? rotation = null, float[] emissive = null, Guid? emissiveTexture = null,
            Guid? normalTexture = null, Guid? metallicRoughnessTexture = null, float[] normalScale = null, float? normalRotation = null) {
        // Halcyon's writer always writes a real number (1.0, never 1): the viewer reads a transform only from reals.
        static string F(float value) {
            string text = value.ToString("R", CultureInfo.InvariantCulture);
            return text.AsSpan().IndexOfAny('.', 'E', 'e') >= 0 ? text : text + ".0";
        }
        static string Array(float[] values) => "[" + string.Join(",", values.Select(F)) + "]";
        var images = new List<Guid>();
        int Texture(Guid id) { images.Add(id); return images.Count - 1; }
        var pbr = new List<string> { $"\"baseColorFactor\":{Array(baseColor)}", $"\"metallicFactor\":{F(metallic)}", $"\"roughnessFactor\":{F(roughness)}" };
        if (baseTexture is Guid b) {
            var transform = new List<string>();
            if (offset != null) transform.Add($"\"offset\":{Array(offset)}");
            if (scale != null) transform.Add($"\"scale\":{Array(scale)}");
            if (rotation is float r) transform.Add($"\"rotation\":{F(r)}");
            string extensions = transform.Count == 0 ? "" : ",\"extensions\":{\"KHR_texture_transform\":{" + string.Join(",", transform) + "}}";
            pbr.Add($"\"baseColorTexture\":{{\"index\":{Texture(b)}{extensions}}}");
        }
        if (metallicRoughnessTexture is Guid mr) pbr.Add($"\"metallicRoughnessTexture\":{{\"index\":{Texture(mr)}}}");
        var material = new List<string> { "\"pbrMetallicRoughness\":{" + string.Join(",", pbr) + "}" };
        if (normalTexture is Guid n) {
            var transform = new List<string>();
            if (normalScale != null) transform.Add($"\"scale\":{Array(normalScale)}");
            if (normalRotation is float nr) transform.Add($"\"rotation\":{F(nr)}");
            string extensions = transform.Count == 0 ? "" : ",\"extensions\":{\"KHR_texture_transform\":{" + string.Join(",", transform) + "}}";
            material.Add($"\"normalTexture\":{{\"index\":{Texture(n)}{extensions}}}");
        }
        if (emissiveTexture is Guid e) material.Add($"\"emissiveTexture\":{{\"index\":{Texture(e)}}}");
        if (emissive != null) material.Add($"\"emissiveFactor\":{Array(emissive)}");
        material.Add($"\"alphaMode\":\"{mode}\""); material.Add($"\"alphaCutoff\":{F(cutoff)}"); material.Add("\"doubleSided\":false");
        string imageList = images.Count == 0 ? "" : ",\"images\":[" + string.Join(",", images.Select(id => $"{{\"uri\":\"{id:D}\"}}")) + "]"
            + ",\"textures\":[" + string.Join(",", images.Select((_, i) => $"{{\"source\":{i}}}")) + "]";
        return "{\"asset\":{\"version\":\"2.0\"}" + imageList + ",\"materials\":[{" + string.Join(",", material) + "}]}";
    }

    /// <summary>Adds a material asset (type 57, Halcyon's canonical LLSD binary wrapper) and returns its id.</summary>
    internal static Guid Material(SculptRenderTests.Assets assets, string json) => assets.Add(PbrWire.Document(json), 57).Id;

    /// <summary>The synthetic data textures of the panels F7 and F8: bricks and an emissive pattern.</summary>
    internal sealed record DataTextures(Guid BricksBase, Guid BricksNormal, Guid BricksOrm, Guid EmissivePattern);

    private const int BrickSize = 32, PatternSize = 16;

    // Bricks, 32 x 32 texels: four courses of eight rows (two mortar rows and six brick rows), bricks 16 wide with 2 mortar columns, every other course
    // offset by half a brick. Row 0 is the top of the image.
    private static bool Mortar(int x, int y) {
        int course = (y % BrickSize) / 8;
        int column = (((x + (course % 2 == 1 ? 8 : 0)) % 16) + 16) % 16;
        return y % 8 < 2 || column < 2;
    }

    private static double BrickHeight(int x, int y) {
        // Distance in texels to the nearest mortar texel (wrapping), bevelled over two texels.
        double nearest = 3;
        for (int dy = -2; dy <= 2; ++dy)
            for (int dx = -2; dx <= 2; ++dx)
                if (Mortar(((x + dx) % BrickSize + BrickSize) % BrickSize, ((y + dy) % BrickSize + BrickSize) % BrickSize))
                    nearest = Math.Min(nearest, Math.Sqrt(dx * dx + dy * dy));
        return Math.Min(1, nearest / 2.5);
    }

    private static byte[] Encode(SKBitmap bitmap) => PlantFixtures.Codestream(bitmap.EncodeToJ2KLossless());

    private static byte[] Bitmap(int size, Func<int, int, SKColor> texel) {
        using var bitmap = new SKBitmap(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        for (int y = 0; y < size; ++y)
            for (int x = 0; x < size; ++x) bitmap.SetPixel(x, y, texel(x, y));
        return Encode(bitmap);
    }

    /// <summary>
    /// The bricks and the emissive pattern as assets. The normal map is the viewer's (OpenGL) convention: red to the right, green up the image, blue out of
    /// the surface, a unit normal of the bevelled height field; metallic-roughness is red occlusion (the mortar is occluded), green roughness (the mortar is
    /// rougher) and blue metallic (the mortar is metal, the bricks are not). The emissive pattern is 4 x 4 texel cells of white, mid grey (sRGB 128) and black.
    /// </summary>
    internal static DataTextures Data(SculptRenderTests.Assets assets) {
        var brickBase = Bitmap(BrickSize, (x, y) => Mortar(x, y) ? new SKColor(170, 170, 160) : new SKColor(190, 80, 60));
        var normal = Bitmap(BrickSize, (x, y) => {
            // Height gradient per texel: u to the right, v up the image (the row index grows downwards).
            double du = (BrickHeight(x + 1, y) - BrickHeight(x - 1, y)) / 2, dv = -(BrickHeight(x, y + 1) - BrickHeight(x, y - 1)) / 2;
            double nx = -du * 2.5, ny = -dv * 2.5, nz = 1, length = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            static byte Channel(double v) => (byte)Math.Clamp(Math.Round((v + 1) * 127.5), 0, 255);
            return new SKColor(Channel(nx / length), Channel(ny / length), Channel(nz / length));
        });
        var orm = Bitmap(BrickSize, (x, y) => Mortar(x, y) ? new SKColor(102, 242, 255) : new SKColor(255, 140, 0));
        var pattern = Bitmap(PatternSize, (x, y) => (((x / 4) + (y / 4)) % 3) switch { 0 => new SKColor(255, 255, 255), 1 => new SKColor(128, 128, 128), _ => new SKColor(0, 0, 0) });
        return new DataTextures(assets.Add(brickBase).Id, assets.Add(normal).Id, assets.Add(orm).Id, assets.Add(pattern).Id);
    }

    /// <summary>A plain opaque legacy texture entry ("plywood"): what the viewer ignores on a PBR face.</summary>
    internal static Primitive.TextureEntry Plywood(Action<Primitive.TextureEntryFace> more = null) {
        var entry = new Primitive.TextureEntry(new UUID(Guid.Parse(Texture.BLANK_TEXTURE_ID)));
        entry.DefaultTexture.RGBA = new Color4(0.8f, 0.65f, 0.45f, 1f);
        more?.Invoke(entry.DefaultTexture);
        return entry;
    }

    /// <summary>A fully transparent legacy texture entry (Halcyon's default transparent texture, alpha 0): invisible as a legacy face.</summary>
    internal static Primitive.TextureEntry Transparent() {
        var entry = new Primitive.TextureEntry(new UUID(HalcyonTransparent));
        entry.DefaultTexture.RGBA = new Color4(1f, 1f, 1f, 0f);
        return entry;
    }

    /// <summary>A flat panel (or <paramref name="shape"/>) whose faces 0 to 5 name <paramref name="material"/>.</summary>
    internal static Prim Panel(float x, float y, Guid material, Primitive.TextureEntry entry = null, byte[] materials = null, PrimShape shape = null,
            float z = PanelTop, Vector3? scale = null) {
        var prim = ShapeRenderTests.Prim(shape ?? PrimShape.Box, new Vector3(x, y, z), scale ?? new Vector3(Size, Size, 1), entry: entry ?? Plywood());
        Fixtures.Set(prim, "ExtraParams", ExtraParamsLightTests.Blob((0x80, PbrWire.RenderMaterialValue(Enumerable.Range(0, 6).Select(f => ((byte)f, material)).ToArray()))));
        if (materials != null) Fixtures.Set(prim, "Materials", materials);
        return prim;
    }

    internal static PrimShape Sphere => PrimShape.Box with { PathCurve = 32, ProfileCurve = 5 };

    /// <summary>Flat ground at 30 m with water at 20 m over one basin (x 130 to 165, y 110 to 145, floor 10 m) for the submerged panel.</summary>
    internal static Terrain Flat() => Fixtures.Terrain((x, y) => x is >= 130 and <= 165 && y is >= 110 and <= 145 ? 10 : Ground, water: 20);

    /// <summary>The F9 override on faces 0 to 5: a red base colour and roughness 0.1 (member 2 of the Materials blob).</summary>
    internal static byte[] RedOverride() => PbrWire.Materials(null, Enumerable.Range(0, 6)
        .Select(face => PbrWire.Record(face, PbrWire.Packed(6, 1f, 0f, 0f, 1f), PbrWire.Fixed32(9, 0.1f))).ToArray());

    /// <summary>
    /// The day row: every panel case of section 4.3 that a top-down view can see. Returns the prims and the world position (panel centre) of each
    /// case, for pixel checks. F8 is the bricks with a normal map and metallic-roughness (and, beside it, the same bricks without the normal map, with the
    /// normal map mirrored, and with it rotated); the textured F7 is a patterned emissive texture.
    /// </summary>
    internal static (Prim[] Prims, Dictionary<string, (float X, float Y)> Where) DayRow(SculptRenderTests.Assets assets) {
        var mask = assets.Add("textures/alpha-mask.jp2").Id;
        var arrow = assets.Add("textures/asymmetric-repeat.jp2").Id;
        var fence = assets.Add("textures/fence-cutout.jp2").Id;
        var data = Data(assets);
        var where = new Dictionary<string, (float X, float Y)>();
        var prims = new List<Prim>();
        void Add(string name, float x, float y, Prim prim) { where[name] = (x, y); prims.Add(prim); }
        float c0 = 18, c1 = 50, c2 = 82, c3 = 114, c4 = 146, c5 = 178, c6 = 210, c7 = 240;
        float r0 = 230, r1 = 196, r2 = 162, r3 = 128;
        // Row 0: factors only.
        Add("F1", c0, r0, Panel(c0, r0, Material(assets, Json([0.3f, 0.6f, 0.25f, 1f], 0, 1))));
        Add("F2", c1, r0, Panel(c1, r0, Material(assets, Json([0.9f, 0.6f, 0.2f, 1f], 1, 0.5f))));
        Add("F3", c2, r0, Panel(c2, r0, Material(assets, Json([0.95f, 0.95f, 0.95f, 1f], 1, 0))));
        Add("F4", c3, r0, Panel(c3, r0, Material(assets, Json([0.2f, 0.6f, 0.9f, 1f], 0.8f, 0.3f))));
        Add("F9", c4, r0, Panel(c4, r0, Material(assets, Json([0.9f, 0.6f, 0.2f, 1f], 1, 0.5f)), materials: RedOverride()));
        Add("F10a", c5, r0, Panel(c5, r0, Material(assets, Json([0.4f, 0.5f, 0.6f, 0f], 0, 0.8f, mode: "BLEND"))));
        Add("F10b", c6, r0, Panel(c6, r0, Material(assets, Json([0.4f, 0.5f, 0.6f, 1f], 0, 0.8f)), entry: Transparent()));
        Add("F1-fullbright", c7, r0, Panel(c7, r0, Material(assets, Json([0.3f, 0.6f, 0.25f, 1f], 0, 1)),
            entry: Plywood(face => { face.Fullbright = true; face.Glow = 0.5f; }), scale: new Vector3(12, 20, 1)));
        // Row 1: the alpha modes on one texture (columns of alpha 0, 64, 128 and 255), F5a over a fully transparent legacy entry.
        Add("F5a", c0, r1, Panel(c0, r1, Material(assets, Json([1, 1, 1, 1], 0, 0.7f, baseTexture: mask)), entry: Transparent()));
        Add("F5b", c1, r1, Panel(c1, r1, Material(assets, Json([1, 1, 1, 1], 0, 0.7f, mode: "MASK", cutoff: 0.5f, baseTexture: mask))));
        Add("F5c", c2, r1, Panel(c2, r1, Material(assets, Json([1, 1, 1, 1], 0, 0.7f, mode: "BLEND", baseTexture: mask))));
        Add("F5b-alpha", c3, r1, Panel(c3, r1, Material(assets, Json([1, 1, 1, 0.6f], 0, 0.7f, mode: "MASK", cutoff: 0.5f, baseTexture: mask))));
        Add("F5c-alpha", c4, r1, Panel(c4, r1, Material(assets, Json([1, 1, 1, 0.5f], 0, 0.7f, mode: "BLEND", baseTexture: mask))));
        Add("fence-mask", c5, r1, Panel(c5, r1, Material(assets, Json([0.9f, 0.9f, 1, 1], 0, 0.6f, mode: "MASK", cutoff: 0.5f, baseTexture: fence))));
        Add("fence-opaque", c6, r1, Panel(c6, r1, Material(assets, Json([0.9f, 0.9f, 1, 1], 0, 0.6f, baseTexture: fence))));
        // Row 2: transforms. F6 with legacy repeats 4 x 4 and rotation 45 degrees that must be ignored; the same texture untransformed beside it.
        Add("F6", c0, r2, Panel(c0, r2, Material(assets, Json([1, 1, 1, 1], 0, 0.8f, baseTexture: arrow, offset: [0.25f, 0.1f], scale: [2, 3],
            rotation: MathF.PI / 6)), entry: Plywood(face => { face.RepeatU = 4; face.RepeatV = 4; face.Rotation = MathF.PI / 4; })));
        Add("F6-plain", c1, r2, Panel(c1, r2, Material(assets, Json([1, 1, 1, 1], 0, 0.8f, baseTexture: arrow))));
        Add("F6-rotation", c2, r2, Panel(c2, r2, Material(assets, Json([1, 1, 1, 1], 0, 0.8f, baseTexture: arrow, rotation: MathF.PI / 2))));
        Add("F6-offset", c3, r2, Panel(c3, r2, Material(assets, Json([1, 1, 1, 1], 0, 0.8f, baseTexture: arrow, offset: [0.5f, 0.25f]))));
        // F7: emissive factor on a dark base; the same with an emissive texture; F8 the bricks with a normal map and metallic-roughness.
        Add("F7", c4, r2, Panel(c4, r2, Material(assets, Json([0.05f, 0.05f, 0.05f, 1f], 0, 0.9f, emissive: [1, 0.5f, 0]))));
        Add("F7-texture", c5, r2, Panel(c5, r2, Material(assets, Json([0.05f, 0.05f, 0.05f, 1f], 0, 0.9f, emissive: [1, 0.5f, 0], emissiveTexture: data.EmissivePattern))));
        Add("F8", c6, r2, Panel(c6, r2, Material(assets, Json([1, 1, 1, 1], 1, 1, baseTexture: data.BricksBase, normalTexture: data.BricksNormal, metallicRoughnessTexture: data.BricksOrm))));
        Add("F8-flat", c7, r2, Panel(c7, r2, Material(assets, Json([1, 1, 1, 1], 1, 1, baseTexture: data.BricksBase, metallicRoughnessTexture: data.BricksOrm))));
        Add("F8-mirror", c7, r1, Panel(c7, r1, Material(assets, Json([1, 1, 1, 1], 1, 1, baseTexture: data.BricksBase, normalTexture: data.BricksNormal, metallicRoughnessTexture: data.BricksOrm,
            normalScale: [-1f, 1f]))));
        Add("F8-rotated", c6, r3, Panel(c6, r3, Material(assets, Json([1, 1, 1, 1], 1, 1, baseTexture: data.BricksBase, normalTexture: data.BricksNormal, metallicRoughnessTexture: data.BricksOrm,
            normalRotation: MathF.PI / 2))));
        // Row 3: F11, the curved panels (spheres in F2 and F3), and an F2 panel under 5 m of water.
        Add("F11-F2", c0, r3, Panel(c0, r3, Material(assets, Json([0.9f, 0.6f, 0.2f, 1f], 1, 0.5f)), shape: Sphere, z: Ground + 10, scale: new Vector3(20, 20, 20)));
        Add("F11-F3", c1 + 6, r3, Panel(c1 + 6, r3, Material(assets, Json([0.95f, 0.95f, 0.95f, 1f], 1, 0)), shape: Sphere, z: Ground + 10, scale: new Vector3(20, 20, 20)));
        Add("F11-F1", c2 + 12, r3, Panel(c2 + 12, r3, Material(assets, Json([0.3f, 0.6f, 0.25f, 1f], 0, 1)), shape: Sphere, z: Ground + 10, scale: new Vector3(20, 20, 20)));
        Add("F2-submerged", c4, r3, Panel(c4, r3, Material(assets, Json([0.9f, 0.6f, 0.2f, 1f], 1, 0.5f)), z: 15));
        // The legacy twin of F1: the same colour drawn as a legacy face, for comparison.
        var twin = ShapeRenderTests.Prim(PrimShape.Box, new Vector3(c5, r3, PanelTop), new Vector3(Size, Size, 1), entry: Plywood(face => face.RGBA = new Color4(0.3f, 0.6f, 0.25f, 1f)));
        Add("F1-legacy", c5, r3, twin);
        return (prims.ToArray(), where);
    }

    /// <summary>
    /// The night set (section 4.3: F7's copy and F11's F1 spheres in Map Lab Night): an F1 sphere 4 m across under a point light 8 m above the ground, one under a
    /// projector 20 m up, 6 m panels around them (F1, F2 and a BLEND F1), the F7 panel and a legacy twin of F1 by the point light. Returns the prims, the lights and the
    /// world positions of the cases.
    /// </summary>
    internal static (Prim[] Prims, PrimLight[] Lights, Dictionary<string, (float X, float Y)> Where) NightSet(SculptRenderTests.Assets assets) {
        var f1 = Material(assets, Json([0.3f, 0.6f, 0.25f, 1f], 0, 1));
        var f2 = Material(assets, Json([0.9f, 0.6f, 0.2f, 1f], 1, 0.5f));
        var f7 = Material(assets, Json([0.05f, 0.05f, 0.05f, 1f], 0, 0.9f, emissive: [1, 0.5f, 0]));
        var blend = Material(assets, Json([0.3f, 0.6f, 0.25f, 0.7f], 0, 1, mode: "BLEND"));
        var f7Pattern = Material(assets, Json([0.05f, 0.05f, 0.05f, 1f], 0, 0.9f, emissive: [1, 0.5f, 0], emissiveTexture: Data(assets).EmissivePattern));
        // Each light's cases sit within a few metres of it: the sphere under it, panels 6 m wide on three sides and the legacy twin on the fourth.
        var where = new Dictionary<string, (float X, float Y)> {
            ["sphere-point"] = (64, 192), ["panel-point"] = (72, 192), ["F2-point"] = (56, 192), ["blend-point"] = (64, 184), ["legacy-point"] = (64, 200),
            ["sphere-projector"] = (64, 64), ["panel-projector"] = (72, 64), ["F7"] = (192, 128), ["F7-pattern"] = (192, 96),
        };
        var six = new Vector3(6, 6, 1);
        var prims = new[] {
            Panel(64, 192, f1, shape: Sphere, z: Ground + 2, scale: new Vector3(4, 4, 4)),
            Panel(72, 192, f1, scale: six),
            Panel(56, 192, f2, scale: six),
            Panel(64, 184, blend, scale: six),
            ShapeRenderTests.Prim(PrimShape.Box, new Vector3(64, 200, PanelTop), six, entry: Plywood(face => face.RGBA = new Color4(0.3f, 0.6f, 0.25f, 1f))),
            Panel(64, 64, f1, shape: Sphere, z: Ground + 2, scale: new Vector3(4, 4, 4)),
            Panel(72, 64, f1, scale: six),
            Panel(192, 128, f7),
            Panel(192, 96, f7Pattern, scale: new Vector3(16, 16, 1)),
        };
        var lights = new[] {
            new PrimLight(Guid.NewGuid(), new Vector3(64, 192, Ground + 8), default, null, ExtraParamsLightTests.LightBlob(255, 255, 255, 255, 16, 0, 0.5f)),
            ProjectorTests.ProjectorPrim(new Vector3(64, 64, Ground + 20), Quaternion.Identity, new Vector3(2, 2, 0.5f),
                ExtraParamsLightImageTests.ProjectorBlob(ExtraParamsLightImageTests.Quadrants, 1.2f, 100, 0.2f, radius: 30)),
        };
        return (prims, lights, where);
    }

    /// <summary>Serves the scene's assets and the projector's quadrant image.</summary>
    internal static TextureCache Cache(SculptRenderTests.Assets assets) => new((id, ct) =>
        id == ExtraParamsLightImageTests.Quadrants
            ? Task.FromResult(new StratusAsset { Id = id, Type = 0, Name = "quadrants", Data = ProjectorRenderTests.QuadrantCodestream.Value })
            : assets.Read(id, ct));

    internal static async Task<DirectBitmap> RenderAsync(SculptRenderTests.Assets assets, EnvironmentFrame frame, IEnumerable<Prim> prims,
            IEnumerable<PrimLight> lights = null, Terrain terrain = null) {
        await using var cache = Cache(assets);
        var image = new DirectBitmap(256, 256);
        try {
            await new OBBRenderer(EnvironmentScene.Config(), cache) { DrawWaterSurface = false }.RenderAsync(terrain ?? Flat(), new Vector2(1000, 1000),
                prims.ToArray(), image, CancellationToken.None, frame, lights?.ToArray() ?? Array.Empty<PrimLight>());
            return image;
        } catch { image.Dispose(); throw; }
    }

    /// <summary>The frames of the goldens: Halcyon's default (the legacy path), a classic-mode sky, an HDR sky, a moonlit night, none.</summary>
    internal static IEnumerable<(string Name, EnvironmentFrame Frame)> DayFrames() {
        yield return ("default", EnvironmentFrame.Default);
        yield return ("classic", TestFrames.Fixed(s => s with { ProbePresent = false, ProbeAmbiance = 0 }));
        yield return ("hdr", TestFrames.Fixed(s => s with { ProbeAmbiance = 0.5 }));
        yield return ("low-sun", TestFrames.Fixed(s => s with { SunRotation = TestFrames.Body(20, 200) }));
        yield return ("moonlit", TestFrames.Moonlit(0.6));
        yield return ("disabled", null);
    }

    /// <summary>The pixel at world position (x, y) in a 256-pixel tile: north up, so row = 255 - y.</summary>
    internal static SKColor At(DirectBitmap image, double x, double y) => image.Bitmap.GetPixel((int)x, 255 - (int)y);
}
