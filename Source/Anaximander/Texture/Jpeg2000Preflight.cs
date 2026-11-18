using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;

namespace Anaximander;

// Bounds every allocation that hostile JPEG2000 metadata can drive inside CoreJ2K before the
// codec sees the stream (ADR 0028). The stream need not be
// complete: tile-parts may be missing, cut anywhere or run past the payload and the final EOC may
// be absent. Every header that is present is still parsed and bounded, and every tile of the SIZ
// grid is estimated (absent tiles with the main-header coding) so a missing tile cannot lower the
// bound. Unsupported Part 2 features, packed packet headers, PLT/TLM/POC/RGN markers, selective
// bypass, term-all and split tile-parts are rejected.
//
// Allocation model, CoreJ2K 2.4.1.108 (revision f5895ac7f8371d6cf1c23828516c66675e07a87a), with
// paths relative to CoreJ2K/CoreJ2K/j2k/codestream/reader/:
//  - PktDecoder.restart (PktDecoder.cs:319-445) rebuilds, for every tile and tile-component, the
//    scaffold of every resolution: per precinct two TagTreeDecoder[] rows, a PrecInfo
//    (PrecInfo.cs) and, per subband, two TagTreeDecoders (TagTreeDecoder.cs ctor) plus
//    CBlkCoordInfo[][] (fillPrecInfo/FillSubband, PktDecoder.cs:583-805); per subband the
//    CBlkInfo[][] and lblock int[][] grids (PktDecoder.cs:390-420). This depends only on header
//    counts, not on payload, and is allocated for absent tiles too (readTilePkts, FileBitstream-
//    ReaderAgent.cs:2179, runs for every tile).
//  - readPktHead (PktDecoder.cs:1010-1019) creates a CBlkInfo (CBlkInfo.cs ctor: four int[nl]
//    plus an int[nl][]) for every code-block of a precinct as soon as its first packet header is
//    read, before the inclusion test, so a few payload bytes make one non-empty packet allocate
//    CBlkInfo for every block of the precinct. Bounded by blocks x layers, which is what the
//    estimate charges for every block.
//  - Code-block data (getCodeBlock, FileBitstreamReaderAgent.cs:2953) is bounded by the stream
//    because readPktBody (PktDecoder.cs:1417) seeks past every length and rejects the packet at
//    end of stream.
//  - Tile-component sample buffers, the output InterleavedImage int[] (pooled, rounded up to a
//    power of two: InterleavedImage.cs:76) and the caller's own planes are sample-proportional
//    and bounded by the SIZ dimensions (SampleBytes).
internal static class Jpeg2000Preflight {
    internal const long MaximumMetadataBytes = 64L * 1024 * 1024;
    internal const long MaximumWorkBytes = 256L * 1024 * 1024;
    internal const long MaximumDecodeBytes = 192L * 1024 * 1024;
    internal const int MaximumTileComponents = 4096;
    /// <summary>
    /// MetadataBytes bounds the live coding scaffold: CoreJ2K builds one tile at a time, so it is the
    /// largest single tile. WorkBytes bounds the sum over every tile of the SIZ grid, which is what
    /// the codec allocates, touches and discards in total (time and garbage). DecodeBytes bounds
    /// the whole decode: sample buffers plus the live scaffold.
    /// </summary>
    internal readonly record struct Budget(long MetadataBytes = MaximumMetadataBytes, int MaximumLayers = 32,
        int MaximumDecompositions = 8, int MaximumMarkers = 4096, long DecodeBytes = MaximumDecodeBytes,
        long WorkBytes = MaximumWorkBytes);
    /// <summary>Estimated bytes CoreJ2K allocates for the declared structure.</summary>
    internal readonly record struct Estimate(long MetadataBytes, long WorkBytes, long SampleBytes) {
        internal long Total => checked(MetadataBytes + SampleBytes);
    }
    private sealed record Coding(int Levels, int BlockWidth, int BlockHeight, byte[] Precincts);
    private sealed record TileCoding(Coding[] Components, int Layers);

    // Measured against CoreJ2K by CoreJ2kAllocationTests (every constant is at least the measured
    // allocation on its stress streams; see the test for the margins).
    internal static class Cost {
        internal const long TileComponent = 2048;        // SubbandSyn tree, specs, per-tile arrays
        internal const long Subband = 512;               // per subband of the 3 * levels + 1 tree
        internal const long PrecinctLowest = 1024;       // resolution 0: one subband
        internal const long Precinct = 2560;             // resolutions > 0: three subbands
        internal const long Block = 160;                 // CBlkCoordInfo + grids + tag-tree leaves
        internal const long BlockInfo = 320;             // CBlkInfo object and its five arrays
        internal const long BlockLayer = 32;             // per layer: off, len, ntp, pktIdx, segLen
        // An empty packet allocates fresh per-subband lists in readPktHead (PktDecoder.cs:~955);
        // measured marginal cost per precinct and layer: ~242 B at resolution 0, ~507-517 B above.
        internal const long PacketLowest = 288;
        internal const long Packet = 576;
        // Decoder scratch sized by the largest code-block width x height seen in any component or tile
        // header; measured 0.5-5 MB, independent of image size, only when the shapes differ.
        internal const long MixedBlockScratch = 8L * 1024 * 1024;
    }

    internal static Estimate Validate(ReadOnlySpan<byte> bytes, CancellationToken ct = default,
        Budget? limits = null) {
        // new Budget() would zero the fields of this struct; spell the defaults out.
        var budget = limits ?? new Budget(MaximumMetadataBytes, 32, 8, 4096, MaximumDecodeBytes, MaximumWorkBytes);
        Need(bytes.Length >= 44 && U16(bytes) == 0xff4f && U16(bytes[2..]) == 0xff51, "Invalid codestream.");
        var siz = bytes[2..];
        int components = U16(siz[38..]), sizLength = U16(siz[2..]);
        Need(components is >= 1 and <= 4 && sizLength == 38 + 3 * components && sizLength + 2 <= siz.Length,
            "Invalid SIZ.");
        Need(U16(siz[4..]) == 0, "Unsupported JPEG2000 capabilities.");
        long xs = U32(siz[6..]), ys = U32(siz[10..]), xo = U32(siz[14..]), yo = U32(siz[18..]);
        long tw = U32(siz[22..]), th = U32(siz[26..]), tx = U32(siz[30..]), ty = U32(siz[34..]);
        Need(tw > 0 && th > 0 && xs > xo && ys > yo && tx <= xo && ty <= yo && tx + tw > xo && ty + th > yo,
            "Invalid tile grid.");
        Need(xs - xo <= BoundedTextureDecoder.MaximumDimension && ys - yo <= BoundedTextureDecoder.MaximumDimension
            && (xs - xo) * (ys - yo) <= BoundedTextureDecoder.MaximumPixels, "Excessive image dimensions.");
        long nx = (xs - tx + tw - 1) / tw, ny = (ys - ty + th - 1) / th;
        Need(nx * ny * components <= MaximumTileComponents, "Excessive tile grid.");
        int tiles = (int)(nx * ny);
        var seen = new bool[tiles];
        var found = new TileCoding[tiles];
        var main = new Coding[components];
        int mainLayers = 0, position = 4 + sizLength, markers = 0;
        int length = bytes.Length;
        ReadHeader(bytes, ref position, length, main, ref mainLayers, true, false, budget, ref markers, ct);
        while (length - position >= 2) {
            ct.ThrowIfCancellationRequested();
            int marker = U16(bytes[position..]);
            if (marker == 0xffd9) break; // EOC; anything after it is ignored by the codec
            Need(marker == 0xff90, "Invalid tile-part header.");
            if (length - position < 12) break; // cut inside the SOT segment itself
            int origin = position;
            Need(U16(bytes[(position + 2)..]) == 10, "Invalid tile-part header.");
            int tile = U16(bytes[(position + 4)..]);
            uint size = U32(bytes[(position + 6)..]);
            Need(tile < tiles && !seen[tile] && bytes[position + 10] == 0 && bytes[position + 11] == 1,
                "Duplicate or unsupported split tile parts.");
            Need(size == 0 || size >= 14, "Invalid tile-part length.");
            // A tile-part may be cut anywhere: one that runs past the payload simply ends with it.
            long declared = size == 0 ? length : origin + (long)size;
            bool cut = declared > length;
            int end = (int)Math.Min(declared, length);
            if (size == 0 && end - position >= 2 && U16(bytes[(end - 2)..]) == 0xffd9) end -= 2;
            position += 12;
            var coding = (Coding[])main.Clone();
            int layers = mainLayers;
            ReadHeader(bytes, ref position, end, coding, ref layers, false, cut || size == 0, budget, ref markers, ct);
            found[tile] = new TileCoding(coding, layers);
            seen[tile] = true;
            position = end;
        }

        long peak = 0, work = 0;
        bool mixed = false;
        for (int tile = 0; tile < tiles; ++tile) {
            ct.ThrowIfCancellationRequested();
            var tileCoding = found[tile] ?? new TileCoding(main, mainLayers); // absent: main-header coding
            long tileX = tx + tile % nx * tw, tileY = ty + tile / nx * th;
            long left = Math.Max(xo, tileX), top = Math.Max(yo, tileY);
            long right = Math.Min(xs, tileX + tw), bottom = Math.Min(ys, tileY + th);
            long charge = 0;
            foreach (var parameters in tileCoding.Components) {
                ct.ThrowIfCancellationRequested();
                Need(parameters != null && tileCoding.Layers > 0, "Missing coding parameters.");
                mixed |= parameters.BlockWidth != main[0].BlockWidth || parameters.BlockHeight != main[0].BlockHeight;
                charge = checked(charge + EstimateTileComponent(left, top, right, bottom, parameters, tileCoding.Layers));
                Need(charge <= budget.MetadataBytes, "Excessive JPEG2000 coding metadata.");
            }
            peak = Math.Max(peak, charge);
            work = checked(work + charge);
            Need(work <= budget.WorkBytes, "Excessive JPEG2000 coding work.");
        }
        long tileSamples = Math.Min(tw, xs - xo) * Math.Min(th, ys - yo) * components;
        var estimate = new Estimate(peak, work, checked(EstimateSamples((xs - xo) * (ys - yo), components, tileSamples, length)
            + (mixed ? Cost.MixedBlockScratch : 0)));
        Need(estimate.Total <= budget.DecodeBytes, "Excessive JPEG2000 estimated decode memory.");
        return estimate;
    }

    // Sample-proportional allocations: the pooled int[] output (rounded to a power of two), the
    // caller's RGBA and one component plane, the largest tile's working buffers, and the two
    // copies of the compressed stream (CoreJ2K's input cache and the per-block code-block data).
    internal static long EstimateSamples(long pixels, int components, long tileSamples, long compressedBytes) {
        long output = checked((long)System.Numerics.BitOperations.RoundUpToPowerOf2((ulong)(pixels * components)) * 4);
        return checked(output + pixels * 4 + pixels + tileSamples * 5 + compressedBytes * 2);
    }

    private static bool ReadHeader(ReadOnlySpan<byte> bytes, ref int position, int end, Coding[] coding,
        ref int layers, bool main, bool mayBeCut, Budget budget, ref int markers, CancellationToken ct) {
        bool cod = false;
        var overrides = new bool[coding.Length];
        while (true) {
            ct.ThrowIfCancellationRequested();
            if (main && position == end) break; // a main header with no tile-part after it: every tile is absent
            if (position + 2 > end) return Truncated(main, mayBeCut, "Truncated marker.");
            int marker = U16(bytes[position..]);
            if (marker == (main ? 0xff90 : 0xff93)) break;
            if (main && marker == 0xffd9) break; // no tile-part at all
            Need(++markers <= budget.MaximumMarkers, "Excessive markers.");
            if (position + 4 > end) return Truncated(main, mayBeCut, "Truncated marker.");
            int length = U16(bytes[(position + 2)..]);
            Need(length >= 2, "Marker outside header.");
            if (length > end - position - 2) return Truncated(main, mayBeCut, "Marker outside header.");
            var data = bytes.Slice(position + 4, length - 2);
            if (marker == 0xff52) {
                Need(!cod && !Array.Exists(overrides, value => value) && data.Length >= 10,
                    "Duplicate or misplaced COD.");
                Need((data[0] & ~7) == 0 && data[1] <= 4 && data[4] <= 1, "Unsupported COD style.");
                layers = U16(data[2..]);
                Need(layers > 0 && layers <= budget.MaximumLayers, "Excessive coding layers.");
                var parameters = ParseCoding(data[5..], (data[0] & 1) != 0, budget);
                Array.Fill(coding, parameters); cod = true;
            }
            else if (marker == 0xff53) {
                Need(data.Length >= 7 && data[0] < coding.Length && !overrides[data[0]] && coding[data[0]] != null
                    && data[1] <= 1, "Invalid COC.");
                coding[data[0]] = ParseCoding(data[2..], data[1] == 1, budget);
                overrides[data[0]] = true;
            }
            else {
                // Quantization and comments have bounded segment payloads (QCD/QCC arrays are
                // sized by the decomposition levels, HeaderDecoder.cs:1100-1211, and a comment
                // is at most 64 KiB inside an 8 MiB stream); reject progression overrides,
                // packed headers, Part 2 transforms and indexes.
                Need(marker is 0xff5c or 0xff5d or 0xff64, "Unsupported JPEG2000 header marker.");
                if (marker == 0xff5d)
                    Need(data.Length >= 2 && data[0] < coding.Length, "Invalid component metadata.");
            }
            position += length + 2;
        }
        Need(!main || cod, "Missing main COD.");
        return true;
    }

    // A header cut by the end of the stream is partial data the codec conceals; a malformed
    // header inside a complete part is a decode failure. The main header must be complete.
    private static bool Truncated(bool main, bool mayBeCut, string message) {
        Need(!main && mayBeCut, message);
        return false;
    }

    private static Coding ParseCoding(ReadOnlySpan<byte> data, bool explicitPrecincts, Budget budget) {
        Need(data.Length >= 5, "Truncated coding parameters.");
        int levels = data[0], bx = data[1], by = data[2];
        Need(levels <= budget.MaximumDecompositions && bx <= 8 && by <= 8 && bx + by <= 8
            && (data[3] & ~58) == 0 && data[4] <= 1, "Unsupported coding parameters.");
        Need(data.Length == 5 + (explicitPrecincts ? levels + 1 : 0), "Invalid precinct parameters.");
        byte[] precincts = new byte[levels + 1];
        Array.Fill(precincts, (byte)0xff);
        if (explicitPrecincts) data[5..].CopyTo(precincts);
        for (int r = 1; r <= levels; ++r)
            Need((precincts[r] & 15) > 0 && (precincts[r] >> 4) > 0, "Invalid high-resolution precinct.");
        return new Coding(levels, 1 << (bx + 2), 1 << (by + 2), precincts);
    }

    /// <summary>Structure counts of one tile-component, exactly as CoreJ2K derives them (B.6, B.7).</summary>
    internal readonly record struct Counts(long Subbands, long LowestPrecincts, long Precincts, long Blocks) {
        public static Counts operator +(Counts a, Counts b) => new(a.Subbands + b.Subbands,
            a.LowestPrecincts + b.LowestPrecincts, a.Precincts + b.Precincts, a.Blocks + b.Blocks);
    }

    private static long FloorDiv(long a, long b) => a / b - (a % b != 0 && (a < 0) != (b < 0) ? 1 : 0);
    private static long CeilDiv(long a, long b) => -FloorDiv(-a, b);
    // Number of cells of a grid anchored at zero with the given pitch that overlap [start, end).
    private static long Cells(long start, long end, long pitch) => end > start ? CeilDiv(end, pitch) - FloorDiv(start, pitch) : 0;

    // The tile-component [x0,x1) x [y0,y1) in reference-grid samples (components are never
    // subsampled here). Precinct counts follow PktDecoder.CountPrecincts (PktDecoder.cs:458-481);
    // code-blocks are the cells of the nominal block grid over each subband
    // (PktDecoder.fillPrecInfo, PktDecoder.cs:583-805), which a precinct boundary never splits
    // because the block size is clipped to the precinct size.
    internal static Counts Count(long x0, long y0, long x1, long y1, int levels, int blockWidth, int blockHeight,
        ReadOnlySpan<byte> precincts) {
        long precinctsLow = 0, precinctsHigh = 0, blocks = 0;
        for (int r = 0; r <= levels; ++r) {
            int shift = levels - r;
            long rx0 = CeilDiv(x0, 1L << shift), ry0 = CeilDiv(y0, 1L << shift);
            long rx1 = CeilDiv(x1, 1L << shift), ry1 = CeilDiv(y1, 1L << shift);
            long pw = 1L << (precincts[r] & 15), ph = 1L << (precincts[r] >> 4);
            long count = checked(Cells(rx0, rx1, pw) * Cells(ry0, ry1, ph));
            if (r == 0) {
                precinctsLow += count;
                blocks = checked(blocks + Cells(rx0, rx1, Math.Min(blockWidth, pw)) * Cells(ry0, ry1, Math.Min(blockHeight, ph)));
                continue;
            }
            precinctsHigh += count;
            long bw = Math.Min(blockWidth, pw / 2), bh = Math.Min(blockHeight, ph / 2);
            long half = 1L << (shift); // 2^(n-1) with n = levels - r + 1 decomposition levels
            long full = half * 2;
            for (int band = 1; band <= 3; ++band) {
                long ox = (band & 1) != 0 ? half : 0, oy = (band & 2) != 0 ? half : 0;
                long bx0 = CeilDiv(x0 - ox, full), bx1 = CeilDiv(x1 - ox, full);
                long by0 = CeilDiv(y0 - oy, full), by1 = CeilDiv(y1 - oy, full);
                blocks = checked(blocks + Cells(bx0, bx1, bw) * Cells(by0, by1, bh));
            }
        }
        return new Counts(3L * levels + 1, precinctsLow, precinctsHigh, blocks);
    }

    // One tile-component, charged as if every precinct's first packet were read: the scaffold
    // for each precinct and block, and a CBlkInfo with per-layer arrays for every block.
    internal static long Charge(Counts counts, int layers) => checked(Cost.TileComponent + Cost.Subband * counts.Subbands
        + Cost.PrecinctLowest * counts.LowestPrecincts + Cost.Precinct * counts.Precincts
        + layers * (Cost.PacketLowest * counts.LowestPrecincts + Cost.Packet * counts.Precincts)
        + counts.Blocks * (Cost.Block + Cost.BlockInfo + Cost.BlockLayer * layers));

    private static long EstimateTileComponent(long x0, long y0, long x1, long y1, Coding coding, int layers) =>
        Charge(Count(x0, y0, x1, y1, coding.Levels, coding.BlockWidth, coding.BlockHeight, coding.Precincts), layers);

    private static int U16(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16BigEndian(bytes);
    private static uint U32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32BigEndian(bytes);
    private static void Need(bool condition, string message) {
        if (!condition) throw new InvalidDataException(message);
    }
}
