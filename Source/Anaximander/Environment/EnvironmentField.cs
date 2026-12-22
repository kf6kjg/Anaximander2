using System;
using System.Collections.Generic;
using System.Linq;

namespace Anaximander.Eep;

/// <summary>
/// Halcyon's parcel bitmap (<c>land.Bitmap</c>) and how a pixel finds its cell (ADR 0036). 512 bytes = 64 x 64 cells of 4 m; bit <c>k</c> of
/// byte <c>n</c> is cell number <c>8n + k</c> (least significant bit first); cell number = <c>y * 64 + x</c> with x east and y north, so row 0
/// is the <b>south</b> edge. A set bit means the cell belongs to the parcel. Verified in Halcyon <c>LandObject.convertLandBitmapToBytes</c> and
/// <c>convertBytesToLandBitmap</c>.
/// </summary>
internal static class ParcelBitmap {
    internal const int CellsPerSide = 64, CellCount = CellsPerSide * CellsPerSide, Bytes = CellCount / 8;
    internal const double CellMetres = 256d / CellsPerSide;

    /// <summary>The cell (x east, y north; y = 0 is the southern row) is part of the bitmap's parcel. The bitmap must be <see cref="Bytes"/> long.</summary>
    internal static bool Contains(ReadOnlySpan<byte> bitmap, int x, int y) {
        int cell = y * CellsPerSide + x;
        return ((bitmap[cell >> 3] >> (cell & 7)) & 1) != 0;
    }

    /// <summary>The column of cells (0 = west) holding the centre of image column <paramref name="x"/> of a tile <paramref name="width"/> pixels wide.
    /// Exact integer arithmetic; a centre on a cell edge belongs to the cell to the east.</summary>
    internal static int CellColumn(int x, int width) => (int)(((2L * x + 1) * CellsPerSide) / (2L * width));

    /// <summary>The row of cells (0 = south) holding the centre of image row <paramref name="row"/> (row 0 is the northern edge) of a tile
    /// <paramref name="height"/> pixels tall. A centre on a cell edge belongs to the cell to the north.</summary>
    internal static int CellRow(int row, int height) => (int)(((2L * (height - 1 - row) + 1) * CellsPerSide) / (2L * height));
}

/// <summary>One parcel's claim on the map: where it is and, lazily, what environment it shows.</summary>
/// <param name="Id">The parcel's <c>land.UUID</c>; the lowest id wins a cell several bitmaps claim.</param>
/// <param name="Bitmap">The 512-byte bitmap, or null for the whole region (a NULL column).</param>
/// <param name="Frame">Resolves the parcel's frame; called only for a parcel that owns at least one cell.</param>
internal readonly record struct ParcelClaim(Guid Id, byte[] Bitmap, Func<EnvironmentFrame> Frame);

/// <summary>
/// E5: which environment frame each 4 m cell of the region shows, as a small immutable table (ADR 0036). <see cref="Frames"/>[0] is the
/// region's frame; the cells claimed by no parcel, and every cell of a parcel that has no environment of its own, show it. Frames are
/// deduplicated by value, so a parcel whose environment equals the region's (or another parcel's) costs nothing and a region with no
/// distinct parcel environment is <see cref="IsUniform"/>, which renders exactly as the single-frame path always did.
/// <para>
/// <b>Bounds.</b> At most <see cref="MaxFrames"/> distinct frames (the rest use the region's, with a warning) and, of those, at most
/// <see cref="MaxShadowDirections"/> distinct light directions cast shadows (the rest are lit without cast shadows). Both are constants; a
/// cell size asked for (ADR 0091) lifts them to what the cell table can name, <see cref="MaxTableFrames"/>, more than the parcels a region's read gives.
/// </para>
/// </summary>
internal sealed class EnvironmentField {
    /// <summary>Most distinct frames of one region, the region's own included.</summary>
    internal const int MaxFrames = 32;
    /// <summary>Most distinct light directions that get a shadow sweep (each costs one pass over the tile and one float per pixel).</summary>
    internal const int MaxShadowDirections = 4;
    /// <summary>The frames a cell's one-byte entry can name.</summary>
    internal const int MaxTableFrames = 256;
    /// <summary>Two light directions closer than this (per component) share one sweep.</summary>
    internal const double DirectionTolerance = EnvironmentFrame.ValueTolerance;

    private readonly EnvironmentFrame[] _frames;
    private readonly byte[] _cellFrame;
    private readonly int[] _shadowGroup;
    private readonly Vec3[] _shadowDirections;

    /// <summary>The parcels have more distinct frames or light directions than the caps, so the field depends on whether a cell size is asked for (ADR 0091).</summary>
    internal bool PassedCap { get; private set; }

    /// <summary>Every distinct frame; index 0 is the region's.</summary>
    internal IReadOnlyList<EnvironmentFrame> Frames => _frames;
    internal EnvironmentFrame RegionFrame => _frames[0];
    /// <summary>Every cell shows the region's frame.</summary>
    internal bool IsUniform => _cellFrame == null;
    /// <summary>The table index of the frame shown by cell (x east, y north; y = 0 the southern row).</summary>
    internal int FrameOfCell(int x, int y) => _cellFrame == null ? 0 : _cellFrame[y * ParcelBitmap.CellsPerSide + x];
    /// <summary>The light directions that get a shadow sweep, one per group.</summary>
    internal IReadOnlyList<Vec3> ShadowDirections => _shadowDirections;
    /// <summary>The sweep (index into <see cref="ShadowDirections"/>) that serves frame <paramref name="frameIndex"/>, or -1: it casts none.</summary>
    internal int ShadowGroupOf(int frameIndex) => _shadowGroup[frameIndex];

    private EnvironmentField(EnvironmentFrame[] frames, byte[] cellFrame, Action<string> warn, bool unlimited = false) {
        _frames = frames; _cellFrame = cellFrame;
        _shadowGroup = new int[frames.Length];
        var directions = new List<Vec3>();
        int dropped = 0;
        for (int i = 0; i < frames.Length; ++i) {
            _shadowGroup[i] = -1;
            if (!new LightGrade(frames[i], null).CastsShadows) continue;
            var direction = frames[i].LightDirection;
            int group = directions.FindIndex(d => d.Near(direction, DirectionTolerance));
            if (group < 0 && (unlimited || directions.Count < MaxShadowDirections)) { group = directions.Count; directions.Add(direction); }
            if (group < 0) ++dropped; else _shadowGroup[i] = group;
        }
        _shadowDirections = directions.ToArray();
        PassedCap = dropped > 0 || directions.Count > MaxShadowDirections || frames.Length > MaxFrames;
        if (dropped > 0) warn?.Invoke($"{dropped} environment(s) of the region's parcels have a light direction beyond the {MaxShadowDirections} that cast shadows; they are lit without cast shadows.");
    }

    /// <summary>The whole region shows one frame, or null for a disabled environment.</summary>
    internal static EnvironmentField Uniform(EnvironmentFrame frame) => frame == null ? null : new EnvironmentField(new[] { frame }, null, null);

    /// <summary>
    /// Places parcels over the region's frame. Parcels are applied in ascending id order (ordinal text, as the database sorts them) and a
    /// cell several bitmaps claim goes to the first, the lowest id, with one warning. A parcel with no cell left is never resolved. The result
    /// is deterministic for a set of claims whatever order they arrive in.
    /// </summary>
    /// <param name="unlimited">Keep every distinct frame and give every light direction its shadows (ADR 0091).</param>
    internal static EnvironmentField Build(EnvironmentFrame region, IReadOnlyList<ParcelClaim> parcels, Action<string> warn, bool unlimited = false) {
        ArgumentNullException.ThrowIfNull(region);
        if (parcels == null || parcels.Count == 0) return Uniform(region);
        var ordered = parcels.OrderBy(p => p.Id.ToString("D"), StringComparer.Ordinal).ToArray();

        var owner = new short[ParcelBitmap.CellCount];
        Array.Fill(owner, (short)-1);
        var owned = new int[ordered.Length];
        int contested = 0;
        for (int p = 0; p < ordered.Length; ++p) {
            var bitmap = ordered[p].Bitmap;
            if (bitmap != null && bitmap.Length != ParcelBitmap.Bytes) continue; // The caller rejects these first; never trust the shape.
            for (int y = 0; y < ParcelBitmap.CellsPerSide; ++y)
                for (int x = 0; x < ParcelBitmap.CellsPerSide; ++x) {
                    if (bitmap != null && !ParcelBitmap.Contains(bitmap, x, y)) continue;
                    int cell = y * ParcelBitmap.CellsPerSide + x;
                    if (owner[cell] < 0) { owner[cell] = (short)p; ++owned[p]; } else ++contested;
                }
        }
        if (contested > 0) warn?.Invoke($"Parcel bitmaps claim {contested} cell(s) more than once; each goes to the lowest parcel id.");

        var frames = new List<EnvironmentFrame> { region };
        var index = new int[ordered.Length];
        int overflow = 0, maxFrames = unlimited ? MaxTableFrames : MaxFrames;
        for (int p = 0; p < ordered.Length; ++p) {
            if (owned[p] == 0) continue;
            var frame = ordered[p].Frame() ?? region;
            int found = frames.FindIndex(f => ReferenceEquals(f, frame) || f.HasSameValues(frame));
            if (found < 0) {
                if (frames.Count < maxFrames) { found = frames.Count; frames.Add(frame); }
                else { found = 0; ++overflow; }
            }
            index[p] = found;
        }
        if (overflow > 0) warn?.Invoke($"{overflow} parcel(s) have more distinct environments than the {maxFrames} the map holds; they show the region's environment.");

        byte[] cellFrame = null;
        if (frames.Count > 1) {
            cellFrame = new byte[ParcelBitmap.CellCount];
            for (int cell = 0; cell < cellFrame.Length; ++cell) cellFrame[cell] = owner[cell] < 0 ? (byte)0 : (byte)index[owner[cell]];
        }
        var field = new EnvironmentField(frames.ToArray(), cellFrame, warn, unlimited);
        field.PassedCap |= overflow > 0;
        return field;
    }
}
