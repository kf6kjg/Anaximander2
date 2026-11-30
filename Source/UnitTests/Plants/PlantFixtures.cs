using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Plants;
using CoreJ2K.Skia;
using DataReader;
using InWorldz.Data.Assets.Stratus;
using LibreMetaverse;
using SkiaSharp;
using UnitTests.Rendering;

namespace UnitTests.Plants;

/// <summary>
/// Synthetic plant inputs for Brief 05 T2: textures and prim rows invented here, never a library asset. A texture follows the viewer's
/// species-texture layout (bark in the left half, the leaf art in the upper right quadrant, everything else transparent) and is served
/// under the species' real texture UUID by a fake asset source, so the renderer reads exactly what it would from a grid store.
/// </summary>
internal static class PlantFixtures {
    internal const int TextureSize = 128;

    internal static readonly SKColor Bark = new(110, 70, 30);

    /// <summary>The leaf colour of a species' synthetic texture: distinct per species (hue steps of 47 degrees) so a mixed grove tells them apart.</summary>
    internal static SKColor Leaf(int species) => SKColor.FromHsv(species * 47 % 360, 80, 65);

    /// <summary>The exact colours a texture's texels can produce: the leaf colour, and the bark's two stripe colours.</summary>
    internal static readonly SKColor BarkDark = new(70, 40, 15);

    /// <summary>
    /// A texture of the viewer's layout: bark with darker stripes in the left half (U below 0.49, opaque unless <paramref name="barkAlpha"/> says otherwise), a leaf in
    /// the upper right quadrant (U 0.52..0.98, image rows 0..0.48) that is a disc with square holes and a ragged rim, and nothing elsewhere (alpha 0).
    /// Leaf texels are alpha 255 or 0, except the outer ring at alpha 100: below the mask cutoff of 128, so an ordinary blend would show it and a mask must not.
    /// <paramref name="leafAlpha"/> scales every leaf texel's alpha (0 makes the whole texture transparent when the bark is also hidden).
    /// </summary>
    internal static byte[] Texture(SKColor leaf, byte barkAlpha = 255, byte leafAlpha = 255, SKColor? flatBark = null) {
        using var bitmap = new SKBitmap(new SKImageInfo(TextureSize, TextureSize, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        bitmap.Erase(new SKColor(0, 0, 0, 0));
        int n = TextureSize;
        for (int y = 0; y < n; ++y)
            for (int x = 0; x < n * 49 / 100; ++x) {
                var color = flatBark ?? (x % 6 < 2 ? BarkDark : Bark);
                bitmap.SetPixel(x, y, color.WithAlpha(barkAlpha));
            }
        double cx = n * 0.75, cy = n * 0.25, radius = n * 0.2;
        for (int y = 0; y < n * 48 / 100; ++y)
            for (int x = n * 52 / 100; x < n; ++x) {
                double d = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                if (d > radius) continue;
                bool hole = ((x / 5 + y / 5) % 4 == 0) && d > radius * 0.3 || ((x * 7 + y * 13) % 11 == 0);
                if (hole) continue;
                byte alpha = d > radius * 0.9 ? (byte)100 : (byte)255;
                bitmap.SetPixel(x, y, leaf.WithAlpha((byte)(alpha * leafAlpha / 255)));
            }
        return Codestream(bitmap.EncodeToJ2KLossless());
    }

    /// <summary>The colours of a grass blade texture: dark at the base (image bottom), light at the tip (image top).</summary>
    internal static readonly SKColor GrassBase = new(20, 90, 20), GrassTip = new(150, 230, 60);

    /// <summary>
    /// A grass texture of the viewer's layout: the whole image is the blade (the viewer maps U 0..1 and native V 0..0.98 onto it): a tapering silhouette, wide at the
    /// base (bottom rows) and narrow at the tip, opaque inside and transparent outside, shading from <see cref="GrassBase"/> up to <see cref="GrassTip"/>.
    /// The top 2 percent of rows stay transparent (the viewer never samples them).
    /// </summary>
    internal static byte[] GrassTexture(byte alpha = 255) {
        using var bitmap = new SKBitmap(new SKImageInfo(TextureSize, TextureSize, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        bitmap.Erase(new SKColor(0, 0, 0, 0));
        int n = TextureSize, top = (int)Math.Ceiling(n * 0.02);
        for (int y = top; y < n; ++y) {
            double along = (y - top) / (double)(n - 1 - top);              // 0 at the tip, 1 at the base
            double half = n * (0.08 + 0.38 * along);
            var colour = new SKColor((byte)(GrassTip.Red + (GrassBase.Red - GrassTip.Red) * along), (byte)(GrassTip.Green + (GrassBase.Green - GrassTip.Green) * along),
                (byte)(GrassTip.Blue + (GrassBase.Blue - GrassTip.Blue) * along), alpha);
            for (int x = 0; x < n; ++x) if (Math.Abs(x + 0.5 - n / 2.0) <= half) bitmap.SetPixel(x, y, colour);
        }
        return Codestream(bitmap.EncodeToJ2KLossless());
    }

    /// <summary>The raw codestream of an encoded JP2 (its contiguous codestream box): the form the strict decoder preflight reads without a wrapper.</summary>
    internal static byte[] Codestream(byte[] jp2) {
        int position = 0;
        while (position + 8 <= jp2.Length) {
            uint length = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(jp2.AsSpan(position));
            uint type = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(jp2.AsSpan(position + 4));
            int end = length == 0 ? jp2.Length : checked(position + (int)length);
            if (type == 0x6a703263) return jp2[(position + 8)..end];
            position = end;
        }
        throw new InvalidOperationException("The encoder wrote no codestream box.");
    }

    /// <summary>A fake asset source: a texture per species (by its library UUID), with a read counter.</summary>
    internal sealed class Textures {
        public readonly Dictionary<Guid, StratusAsset> Map = new();
        public int Reads;
        public Task<StratusAsset> Read(Guid id, CancellationToken _) {
            Interlocked.Increment(ref Reads);
            lock (Requested) Requested.Add(id);
            return Task.FromResult(Map.TryGetValue(id, out var asset) ? asset : null);
        }

        public Textures() { }

        /// <summary>Serves a synthetic texture for the given species (all 21 when none is given), each leaf coloured by <see cref="Leaf"/>.</summary>
        public static Textures For(params int[] species) {
            var textures = new Textures();
            foreach (int s in species.Length == 0 ? Enumerable.Range(0, 21).ToArray() : species) textures.Add(s);
            return textures;
        }

        // The encoded standard texture of a species is immutable test data, encoded once per process.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte[]> Standard = new();

        /// <summary>Serves a synthetic blade texture for the given grass species (all six when none is given).</summary>
        public static Textures ForGrass(params int[] species) {
            var textures = new Textures();
            foreach (int s in species.Length == 0 ? Enumerable.Range(0, 6).ToArray() : species) textures.AddGrass(s);
            return textures;
        }

        public void Add(int species, byte[] data = null) {
            var id = LindenPlantTable.FindTree(species).Texture.Guid;
            Map[id] = new StratusAsset { Id = id, Type = 0, Name = "synthetic", Data = data ?? Standard.GetOrAdd(species, s => Texture(Leaf(s))) };
        }

        /// <summary>Serves a synthetic blade texture under the library UUID of a grass species.</summary>
        public void AddGrass(int species, byte[] data = null) {
            var id = LindenPlantTable.FindGrass(species).Texture.Guid;
            Map[id] = new StratusAsset { Id = id, Type = 0, Name = "synthetic", Data = data ?? Standard.GetOrAdd(-1 - species, _ => GrassTexture()) };
        }

        /// <summary>The distinct asset ids requested so far.</summary>
        public readonly List<Guid> Requested = new();
    }

    /// <summary>A grass prim row: PCode 95, the species in State. Its rotation is deliberately not the identity unless given: grass ignores it.</summary>
    internal static Prim Grass(float x, float y, float z, int species = 0, Vector3? scale = null, Quaternion? rotation = null) =>
        Tree(x, y, z, species, scale ?? new Vector3(4, 4, 2), rotation, pcode: 95);

    /// <summary>A tree prim row as the database yields it: PCode 255, the species in State, the viewer's default scale unless given.</summary>
    internal static Prim Tree(float x, float y, float z, int species = 0, Vector3? scale = null, Quaternion? rotation = null, int pcode = 255,
            byte[] texture = null) {
        var prim = (Prim)Activator.CreateInstance(typeof(Prim), nonPublic: true);
        Fixtures.Set(prim, "PCode", pcode);
        Fixtures.Set(prim, "State", species);
        Fixtures.Set(prim, "Shape", PrimShape.Box with { PCode = (byte)pcode });
        Fixtures.Set(prim, "GroupPosition", new Vector3(x, y, z));
        Fixtures.Set(prim, "Rotation", rotation ?? new Quaternion(0, 0, 0, 1));
        Fixtures.Set(prim, "Scale", scale ?? new Vector3(4, 4, 4));
        Fixtures.Set(prim, "Texture", texture ?? Array.Empty<byte>());
        return prim;
    }

    internal static async Task<DirectBitmap> RenderAsync(Textures textures, Terrain terrain, IEnumerable<Prim> prims, int size = 256,
            Anaximander.Eep.EnvironmentFrame frame = null, OBBRenderer[] used = null, Action<OBBRenderer> configure = null) {
        await using var cache = new TextureCache(textures.Read);
        var image = new DirectBitmap(size, size);
        try {
            var renderer = new OBBRenderer(EnvironmentScene.Config(), cache);
            configure?.Invoke(renderer);
            await renderer.RenderAsync(terrain, new Vector2(1000, 1000), prims.ToArray(), image, CancellationToken.None, frame, Array.Empty<PrimLight>());
            if (used != null) used[0] = renderer;
            return image;
        } catch { image.Dispose(); throw; }
    }
}
