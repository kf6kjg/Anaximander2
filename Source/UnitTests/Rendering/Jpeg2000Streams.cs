using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

namespace UnitTests.Rendering;

/// <summary>
/// Builds raw JPEG2000 codestreams with valid main and tile headers and arbitrary packet bytes.
/// The packet bytes are not a real image: they exist so a decode can be driven through the
/// codec's packet reader (or stopped by a cut) without encoding anything, and so hostile-but-
/// well-formed headers (huge precinct or code-block counts, many layers) fit in a few bytes.
/// </summary>
public static class Jpeg2000Streams {
    public sealed record Spec(int Width, int Height, int Components = 4, int TileWidth = 0, int TileHeight = 0,
        int Levels = 5, int BlockWidthExponent = 6, int BlockHeightExponent = 6, int Layers = 1,
        byte[] Precincts = null, int StyleFlags = 0, int Progression = 0, int OriginX = 0, int OriginY = 0,
        int TileOriginX = 0, int TileOriginY = 0) {
        internal int TileW => TileWidth > 0 ? TileWidth : OriginX - TileOriginX + Width;
        internal int TileH => TileHeight > 0 ? TileHeight : OriginY - TileOriginY + Height;
        internal int TilesX => (OriginX + Width - TileOriginX + TileW - 1) / TileW;
        internal int TilesY => (OriginY + Height - TileOriginY + TileH - 1) / TileH;
        internal int Tiles => TilesX * TilesY;
        /// <summary>Tile bounds on the reference grid (the part of the tile inside the image).</summary>
        internal (long X0, long Y0, long X1, long Y1) TileBounds(int tile) {
            long left = TileOriginX + (long)(tile % TilesX) * TileW, top = TileOriginY + (long)(tile / TilesX) * TileH;
            return (Math.Max(OriginX, left), Math.Max(OriginY, top),
                Math.Min(OriginX + Width, left + TileW), Math.Min(OriginY + Height, top + TileH));
        }
    }

    private static byte[] U16(int value) { var b = new byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, (ushort)value); return b; }
    private static byte[] U32(uint value) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, value); return b; }
    private static byte[] Cat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    /// <summary>SIZ segment (with marker) for 8-bit unsigned, unsubsampled components.</summary>
    internal static byte[] Siz(Spec spec) => Cat(
        new byte[] { 0xff, 0x51 }, U16(38 + 3 * spec.Components), U16(0),
        U32((uint)(spec.OriginX + spec.Width)), U32((uint)(spec.OriginY + spec.Height)),
        U32((uint)spec.OriginX), U32((uint)spec.OriginY),
        U32((uint)spec.TileW), U32((uint)spec.TileH), U32((uint)spec.TileOriginX), U32((uint)spec.TileOriginY),
        U16(spec.Components),
        Enumerable.Range(0, spec.Components).SelectMany(_ => new byte[] { 7, 1, 1 }).ToArray());

    /// <summary>COD marker segment: explicit precincts when <see cref="Spec.Precincts"/> is set.</summary>
    internal static byte[] Cod(Spec spec) {
        byte[] precincts = spec.Precincts ?? Array.Empty<byte>();
        byte scod = (byte)(spec.StyleFlags | (precincts.Length > 0 ? 1 : 0));
        return Cat(new byte[] { 0xff, 0x52 }, U16(12 + precincts.Length), new[] { scod, (byte)spec.Progression },
            U16(spec.Layers), new byte[] { 0 /* no MCT */, (byte)spec.Levels, (byte)(spec.BlockWidthExponent - 2),
            (byte)(spec.BlockHeightExponent - 2), 0, 1 /* reversible 5-3 */ }, precincts);
    }

    /// <summary>COC marker segment giving one component its own levels and code-block shape (no precincts).</summary>
    public static byte[] Coc(int component, Spec spec) => Cat(new byte[] { 0xff, 0x53 }, U16(9),
        new byte[] { (byte)component, 0, (byte)spec.Levels, (byte)(spec.BlockWidthExponent - 2),
            (byte)(spec.BlockHeightExponent - 2), 0, 1 });

    /// <summary>A header with extra marker segments (COC, COM...) after the COD and before the QCD.</summary>
    public static byte[] MainHeaderWith(Spec spec, params byte[][] extra) =>
        Cat(new byte[] { 0xff, 0x4f }, Siz(spec), Cod(spec), Cat(extra), Qcd(spec));

    /// <summary>Comment marker segments with an unregistered Rcom, which CoreJ2K reports as a warning each.</summary>
    public static byte[] Comments(int count) => Cat(Enumerable.Range(0, count)
        .Select(i => Cat(new byte[] { 0xff, 0x64 }, U16(8), U16(2), new byte[] { 1, 2, 3, 4 })).ToArray());

    /// <summary>QCD marker segment for no quantization (reversible), 8-bit samples.</summary>
    internal static byte[] Qcd(Spec spec) {
        int bands = 3 * spec.Levels + 1;
        var steps = new byte[bands];
        for (int i = 0; i < bands; ++i) steps[i] = (byte)((i == 0 ? 8 : 9 + (i - 1) % 3 / 2) << 3);
        return Cat(new byte[] { 0xff, 0x5c }, U16(3 + bands), new byte[] { (byte)(2 << 5) }, steps);
    }

    internal static byte[] MainHeader(Spec spec) => Cat(new byte[] { 0xff, 0x4f }, Siz(spec), Cod(spec), Qcd(spec));

    /// <summary>A tile-part (SOT, optional extra header markers, SOD, packet bytes) with a correct Psot.</summary>
    internal static byte[] TilePart(int tile, byte[] packets, byte[] headerMarkers = null) {
        headerMarkers ??= Array.Empty<byte>();
        int length = 12 + headerMarkers.Length + 2 + packets.Length;
        return Cat(new byte[] { 0xff, 0x90 }, U16(10), U16(tile), U32((uint)length), new byte[] { 0, 1 },
            headerMarkers, new byte[] { 0xff, 0x93 }, packets);
    }

    /// <summary>
    /// A complete stream. Tiles whose <paramref name="packets"/> delegate returns null are absent.
    /// </summary>
    internal static byte[] Build(Spec spec, Func<int, byte[]> packets, bool eoc = true) {
        var parts = new List<byte[]> { MainHeader(spec) };
        for (int tile = 0; tile < spec.Tiles; ++tile) {
            byte[] data = packets(tile);
            if (data != null) parts.Add(TilePart(tile, data));
        }
        if (eoc) parts.Add(new byte[] { 0xff, 0xd9 });
        return Cat(parts.ToArray());
    }

    /// <summary>
    /// Packet bytes that make CoreJ2K's packet reader materialize its per-block structures: every
    /// 0x80 byte is one non-empty packet header whose inclusion tag-trees read "not included", so
    /// each packet allocates a CBlkInfo for every block of its precinct and costs one byte.
    /// </summary>
    internal static byte[] Visiting(long packets) => Enumerable.Repeat((byte)0x80, checked((int)packets)).ToArray();

    /// <summary>Upper bound on the number of packets of one tile (all precincts, layers, components).</summary>
    internal static long PacketCount(Spec spec, int tileWidth, int tileHeight) {
        long packets = 0;
        for (int r = 0; r <= spec.Levels; ++r) {
            long scale = 1L << (spec.Levels - r);
            long w = (tileWidth + scale - 1) / scale + 1, h = (tileHeight + scale - 1) / scale + 1;
            byte p = spec.Precincts != null && spec.Precincts.Length > r ? spec.Precincts[r] : (byte)0xff;
            long pw = 1L << (p & 15), ph = 1L << (p >> 4);
            packets += ((w + pw - 1) / pw + 1) * ((h + ph - 1) / ph + 1);
        }
        return packets * spec.Layers * spec.Components;
    }
}
