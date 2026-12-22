using System;
using System.Collections.Immutable;
using System.Threading;
using LibreMetaverse;

namespace Anaximander.Geometry;

/// <summary>
/// Bounded sculpt-map mesher. It reproduces the pinned Firestorm (f0d759899192a4e33269a879aae299b4f1a7c76b)
/// <c>llvolume.cpp</c> sculpt sampling and quad pattern for a fixed coarse level of detail:
/// <list type="bullet">
/// <item><c>sculptGenerateMapVertices</c> (3031-3115): integer grid samples, pole pinch, wrapping,
/// X negation for mirror, reversed horizontal sampling for mirror XOR invert;</item>
/// <item><c>sculpt_calc_mesh_resolution</c> (3152-3183): grid size from map size and aspect ratio;</item>
/// <item><c>sculptGetSurfaceArea</c> and <c>sculpt()</c> (2935-2974, 3223-3243): degenerate-area rejection;</item>
/// <item><c>LLVolumeFace::createSide</c> (6537-6850): UVs, quad indices and stitched normals.</item>
/// </list>
/// Viewer raw images are stored bottom row first (llimagej2coj.cpp 281-296 copies rows from
/// <c>height - 1</c> down to 0 into raw rows 0..height-1), so viewer sample row 0 is the BOTTOM row of
/// the decoded image. <see cref="DecodedTexture"/> rows run top to bottom, hence the explicit flip here.
/// Decoded RGB is coordinate data: it is never premultiplied, averaged or alpha-weighted.
/// </summary>
internal static class SculptMesher {
    /// <summary>Largest side count per axis (the viewer's SCULPT_REZ_3). A grid has sides + 1 points per axis.</summary>
    internal const int MaximumSides = 16;
    /// <summary>Quantized grid details (sides per axis). Every detail is at or below the viewer-derived grid for its map.</summary>
    internal static readonly int[] DetailSides = { 4, 8, 16 };
    /// <summary>
    /// The viewer's finest grid (SCULPT_REZ_4), taken when a cell size is asked for (ADR 0093). Never stored with a region, whose format knows
    /// <see cref="DetailSides"/> alone.
    /// </summary>
    internal const int FinestSides = 32;
    /// <summary>
    /// The grid of a sculpt at a cell size (ADR 0093): the finest, as one point of a map can be a feature of any size, unless the whole sculpt fits in a
    /// cell, where nothing a coarser grid leaves out is larger than one.
    /// </summary>
    internal static int SidesForCell(Vector3 scale, double cell) => Math.Max(scale.X, Math.Max(scale.Y, scale.Z)) <= cell ? DetailSides[1] : FinestSides;
    /// <summary>Whether this mesher builds a grid of at most <paramref name="sides"/> sides.</summary>
    internal static bool IsDetail(int sides) => sides == FinestSides || Array.IndexOf(DetailSides, sides) >= 0;
    /// <summary>Projected top-down footprints (render pixels, larger horizontal extent) below which fewer sides are used.</summary>
    internal const double FourSidesBelowPixels = 32, EightSidesBelowPixels = 64;

    /// <summary>
    /// Grid detail for a sculpt whose larger horizontal extent covers <paramref name="footprintPixels"/> pixels at
    /// the render resolution: at least about 4 px per grid side (4 sides below 32 px, 8 below 64 px, else 16).
    /// Non-finite footprints get the cheapest detail; the area gate does not depend on this choice.
    /// </summary>
    internal static int SidesForFootprint(double footprintPixels) =>
        !(footprintPixels >= FourSidesBelowPixels) ? DetailSides[0] : footprintPixels < EightSidesBelowPixels ? DetailSides[1] : DetailSides[2];
    /// <summary>Maps smaller than this on either axis have no non-degenerate viewer grid and are omitted.</summary>
    internal const int MinimumDimension = 8;
    /// <summary>Viewer SCULPT_MIN_AREA / SCULPT_MAX_AREA in normalized local units.</summary>
    internal const float MinimumArea = 0.002f, MaximumArea = 384f;

    internal const byte Sphere = 1, Torus = 2, Plane = 3, Cylinder = 4;

    /// <summary>Viewer vertex counts (sides + 1) for a map; null when the map has no usable grid.</summary>
    internal static (int Rows, int Columns)? GridSize(int width, int height, int maxSides = MaximumSides) {
        if (!IsDetail(maxSides)) return null;
        if (width < MinimumDimension || height < MinimumDimension
            || width > BoundedTextureDecoder.MaximumDimension || height > BoundedTextureDecoder.MaximumDimension
            || (long)width * height > BoundedTextureDecoder.MaximumPixels) return null;
        // sculpt_calc_mesh_resolution, 32-bit float and integer arithmetic as in the viewer.
        int maxVerticesMap = width * height / 4;
        int vertices = Math.Min(maxSides * maxSides, maxVerticesMap);
        float ratio = (float)width / (float)height;
        int s = (int)MathF.Sqrt((float)vertices / ratio);
        s = Math.Max(s, 4);
        int t = vertices / s;
        t = Math.Max(t, 4);
        s = vertices / t;
        if (s < 4 || t < 4) return null;
        return (s + 1, t + 1); // the viewer path/profile generators emit sides + 1 points
    }

    /// <summary>
    /// Builds the mesh for sculpt types 1-4 from straight (unassociated) 8-bit RGBA rows, top row first.
    /// Returns null for unsupported types, malformed input or degenerate geometry. Never a fallback shape.
    /// </summary>
    internal static GeometryMesh Build(SculptReference reference, DecodedTexture map, CancellationToken cancellationToken = default) =>
        Build(reference, map, MaximumSides, cancellationToken);

    internal static GeometryMesh Build(SculptReference reference, DecodedTexture map, int maxSides, CancellationToken cancellationToken) =>
        map == null ? null : Build(reference.Type, reference.Mirror, reference.Invert, map.Width, map.Height, map.Rgba, maxSides, cancellationToken);

    internal static GeometryMesh Build(byte type, bool mirror, bool invert, int width, int height,
            ReadOnlySpan<byte> rgba, CancellationToken cancellationToken = default) =>
        Build(type, mirror, invert, width, height, rgba, MaximumSides, cancellationToken);

    internal static GeometryMesh Build(byte type, bool mirror, bool invert, int width, int height,
            ReadOnlySpan<byte> rgba, int maxSides, CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        if (type is < Sphere or > Cylinder) return null;
        var size = GridSize(width, height, maxSides);
        if (size == null || rgba.Length != checked(width * height * 4)) return null;
        var (rows, columns) = size.Value;
        var positions = Sample(type, mirror, invert, width, height, rgba, rows, columns, cancellationToken);
        // The area gate always runs on the full-detail grid so that whether a sculpt is omitted never depends
        // on the footprint-chosen detail.
        var (gateRows, gateColumns) = GridSize(width, height).Value;
        var gate = maxSides == MaximumSides ? positions : Sample(type, mirror, invert, width, height, rgba, gateRows, gateColumns, cancellationToken);
        if (!AreaAllowed(gate, gateRows, gateColumns)) return null;
        return Triangulate(type, mirror != invert, positions, rows, columns);
    }

    private static Vector3[] Sample(byte type, bool mirror, bool invert, int width, int height,
            ReadOnlySpan<byte> rgba, int rows, int columns, CancellationToken cancellationToken) {
        bool reverseHorizontal = invert ? !mirror : mirror; // viewer: mirror XOR invert
        bool pinchPoles = type == Sphere;
        bool wrapColumns = type is Sphere or Torus or Cylinder;
        bool wrapRows = type == Torus;

        var positions = new Vector3[rows * columns];
        for (int row = 0; row < rows; ++row) {
            cancellationToken.ThrowIfCancellationRequested();
            for (int column = 0; column < columns; ++column) {
                int reversed = reverseHorizontal ? columns - column - 1 : column;
                // (U32)((F32)t / (size - 1) * (F32)width), truncating float arithmetic.
                uint x = (uint)((float)reversed / (float)(columns - 1) * (float)width);
                uint y = (uint)((float)row / (float)(rows - 1) * (float)height);
                if (y == 0 && pinchPoles) x = (uint)(width / 2);
                if (y == height) {
                    y = wrapRows ? 0u : (uint)(height - 1);
                    if (pinchPoles) x = (uint)(width / 2);
                }
                if (x == width) x = wrapColumns ? 0u : (uint)(width - 1);
                // Viewer row y counts from the bottom; decoded rows count from the top.
                int imageRow = height - 1 - (int)y;
                int offset = (imageRow * width + (int)x) * 4;
                // sculpt_rgb_to_vector: byte * (1/255) - 0.5. Alpha is deliberately ignored.
                float px = rgba[offset] * (1f / 255f) - 0.5f;
                float py = rgba[offset + 1] * (1f / 255f) - 0.5f;
                float pz = rgba[offset + 2] * (1f / 255f) - 0.5f;
                if (mirror) px = -px;
                positions[row * columns + column] = new Vector3(px, py, pz);
            }
        }
        return positions;
    }

    // sculptGetSurfaceArea: the viewer swaps its placeholder in outside this range.
    private static bool AreaAllowed(Vector3[] positions, int rows, int columns) {
        double area = 0;
        for (int row = 0; row < rows - 1; ++row)
            for (int column = 0; column < columns - 1; ++column) {
                var p1 = positions[row * columns + column];
                var p2 = positions[(row + 1) * columns + column];
                var p3 = positions[row * columns + column + 1];
                var p4 = positions[(row + 1) * columns + column + 1];
                area += (Vector3.Cross(p1 - p2, p1 - p3).Length() + Vector3.Cross(p4 - p2, p4 - p3).Length()) / 2.0;
            }
        return double.IsFinite(area) && area >= MinimumArea && area <= MaximumArea;
    }

    private static GeometryMesh Triangulate(byte type, bool reverseHorizontal, Vector3[] positions, int rows, int columns) {
        bool pinchPoles = type == Sphere;
        bool wrapColumns = type is Sphere or Torus or Cylinder;
        bool wrapRows = type == Torus;

        var triangleIndices = ImmutableArray.CreateBuilder<(int A, int B, int C)>((rows - 1) * (columns - 1) * 2);
        // createSide normals: per-triangle cross products with the viewer's doubled-corner quirk.
        var sums = new Vector3[positions.Length];
        int triangleNumber = 0;
        for (int row = 0; row < rows - 1; ++row)
            for (int column = 0; column < columns - 1; ++column) {
                int bottomLeft = column + columns * row, topLeft = column + columns * (row + 1);
                int bottomRight = column + 1 + columns * row, topRight = column + 1 + columns * (row + 1);
                AddTriangle(bottomLeft, topRight, topLeft);
                AddTriangle(bottomLeft, bottomRight, topRight);
            }
        void AddTriangle(int a, int b, int c) {
            var normal = Vector3.Cross(positions[b] - positions[a], positions[c] - positions[a]);
            sums[a] += normal; sums[b] += normal; sums[c] += normal;
            if (triangleNumber % 2 == 0) sums[b] += normal; else sums[c] += normal;
            ++triangleNumber;
            triangleIndices.Add((a, b, c));
        }
        if (pinchPoles) {
            var north = Vector3.Zero; var south = Vector3.Zero;
            for (int column = 0; column < columns; ++column) { north += sums[column]; south += sums[column + columns * (rows - 1)]; }
            for (int column = 0; column < columns; ++column) { sums[column] = north; sums[column + columns * (rows - 1)] = south; }
        }
        if (wrapColumns)
            for (int row = 0; row < rows; ++row) {
                var sum = sums[columns * row] + sums[columns * row + columns - 1];
                sums[columns * row] = sums[columns * row + columns - 1] = sum;
            }
        if (wrapRows)
            for (int column = 0; column < columns; ++column) {
                var sum = sums[column] + sums[columns * (rows - 1) + column];
                sums[column] = sums[columns * (rows - 1) + column] = sum;
            }

        var vertices = ImmutableArray.CreateBuilder<MeshVertex>(positions.Length);
        for (int row = 0; row < rows; ++row) {
            // Viewer path TexT is bottom origin; GeometryMesh V is an image row.
            float v = 1f - (float)row / (float)(rows - 1);
            for (int column = 0; column < columns; ++column) {
                float u = (float)column / (float)(columns - 1);
                if (reverseHorizontal) u = 1f - u;
                var sum = sums[row * columns + column];
                float length = sum.Length();
                var normal = float.IsFinite(length) && length > 0 ? sum / length : Vector3.UnitZ;
                vertices.Add(new MeshVertex(positions[row * columns + column], normal, new Vector2(u, v)));
            }
        }

        var triangles = ImmutableArray.CreateBuilder<MeshTriangle>(triangleIndices.Count);
        foreach (var (a, b, c) in triangleIndices) {
            var cross = Vector3.Cross(positions[b] - positions[a], positions[c] - positions[a]);
            float length = cross.Length();
            if (!float.IsFinite(length)) return null;
            float edgeScale = Math.Max(Vector3.Dot(positions[b] - positions[a], positions[b] - positions[a]),
                Math.Max(Vector3.Dot(positions[c] - positions[a], positions[c] - positions[a]),
                    Vector3.Dot(positions[c] - positions[b], positions[c] - positions[b])));
            // Pole pinches and constant regions leave zero-area triangles that must not claim a face.
            if (length <= Math.Max(0.00000001f, 0.000001f * edgeScale)) continue;
            triangles.Add(new MeshTriangle(a, b, c, 0));
        }
        return triangles.Count == 0 ? null : new GeometryMesh(vertices.MoveToImmutable(), triangles.ToImmutable());
    }
}
