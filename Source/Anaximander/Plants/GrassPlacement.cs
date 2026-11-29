using System;
using System.Collections.Generic;
using Anaximander.Geometry;
using DataReader;
using LibreMetaverse;

namespace Anaximander.Plants;

/// <summary>One blade of the fixed grass layout (see <see cref="GrassLayout"/>): offset in units of the prim's scale, heading, and size factor w.</summary>
internal readonly record struct GrassBlade(float X, float Y, float Heading, float W);

/// <summary>
/// Grass as flat top-down cards on the terrain (Brief 05 stage T3, ADR 0039). The viewer's blades are near-vertical quads that a map seen from above hardly
/// shows, so each blade becomes one horizontal card: the blade's width (<c>0.25 x blade_size_x x w</c>) by its height (<c>0.5 x blade_size_y x w</c>) laid
/// flat at the blade's heading with the whole texture on it (U 0..1, native V 0..0.98 from base to tip), centred on the blade's base point and lifted to the
/// terrain height under that point plus half the blade height, which keeps it clear of the terrain surface. The base points are the committed layout's
/// offsets times the prim's scale per axis around the prim's X and Y; like the viewer's, grass ignores the prim's rotation and Z.
/// </summary>
internal static class GrassPlacement {
    /// <summary>The viewer's native V at the blade tip (the texture's top 2 percent is not used).</summary>
    internal const float NativeTopV = 0.98f;
    /// <summary>Image-row V (top row 0) at the base and at the tip: the viewer's bottom-origin V converted once, as for trees.</summary>
    internal const float BaseV = 1f, TipV = 1f - NativeTopV;
    /// <summary>The one texture-entry face a grass object has.</summary>
    internal const int Face = 0;

    internal static float BladeWidth(GrassSpeciesRecord species, float w) => LindenPlantTable.GrassBladeBase * species.BladeSizeX * w;
    internal static float BladeHeight(GrassSpeciesRecord species, float w) => LindenPlantTable.GrassBladeHeight * species.BladeSizeY * w;

    /// <summary>
    /// The terrain height a blade stands on: the blended height at the world X and Y, exactly the sample the terrain pass and the depth test take (the last metre clamped to
    /// 255, where the heightmap ends), or NaN where the sample is not finite (a void, which the depth test treats as covering everything).
    /// </summary>
    internal static double GroundAt(Terrain terrain, double x, double y) {
        double ground = terrain.GetBlendedHeight(Math.Min(x, 255), Math.Min(y, 255));
        return double.IsFinite(ground) ? ground : double.NaN;
    }

    /// <summary>The card's width and length axes for a heading: U across the blade, V from base to tip, with U x V up so the art is not mirrored seen from above.</summary>
    private static (Vector3 U, Vector3 V) Axes(float heading) =>
        (new Vector3(MathF.Sin(heading), MathF.Cos(heading), 0), new Vector3(-MathF.Cos(heading), MathF.Sin(heading), 0));

    /// <summary>
    /// The rendered plant's extent for the scale filter: region-aligned (grass ignores rotation), X and Y the extent of every blade card around the prim
    /// position for this prim scale, Z the tallest blade's height. The layout's offsets scale with the prim; the blades do not.
    /// </summary>
    internal static Vector3 RenderedSize(GrassSpeciesRecord species, Vector3 primScale) {
        float minX = float.PositiveInfinity, maxX = float.NegativeInfinity, minY = float.PositiveInfinity, maxY = float.NegativeInfinity, height = 0;
        foreach (var blade in GrassLayout.Blades) {
            var (u, v) = Axes(blade.Heading);
            float halfWidth = 0.5f * BladeWidth(species, blade.W), halfLength = 0.5f * BladeHeight(species, blade.W);
            var extent = new Vector3(MathF.Abs(u.X) * halfWidth + MathF.Abs(v.X) * halfLength, MathF.Abs(u.Y) * halfWidth + MathF.Abs(v.Y) * halfLength, 0);
            float cx = blade.X * primScale.X, cy = blade.Y * primScale.Y;
            minX = Math.Min(minX, cx - extent.X); maxX = Math.Max(maxX, cx + extent.X);
            minY = Math.Min(minY, cy - extent.Y); maxY = Math.Max(maxY, cy + extent.Y);
            height = Math.Max(height, BladeHeight(species, blade.W));
        }
        return new Vector3(maxX - minX, maxY - minY, height);
    }

    /// <summary>
    /// The blades of one grass object as world-space cards (4 vertices and 2 triangles each, all face 0). <paramref name="ground"/> gives the terrain height at a
    /// world X and Y, or a non-finite value where there is none; a blade whose base point is outside the region (0 to 256 m) or has no finite terrain under it is left
    /// out and counted in <paramref name="omittedBlades"/>, never drawn at a guessed height. Returns null when no blade remains.
    /// </summary>
    internal static PlacedPlant Place(GrassSpeciesRecord species, Vector3 primScale, Vector3 position, Func<double, double, double> ground, out int omittedBlades) {
        var vertices = new List<MeshVertex>(4 * GrassLayout.BladeCount);
        var triangles = new List<MeshTriangle>(2 * GrassLayout.BladeCount);
        omittedBlades = 0;
        foreach (var blade in GrassLayout.Blades) {
            float cx = position.X + blade.X * primScale.X, cy = position.Y + blade.Y * primScale.Y;
            if (!(cx >= 0 && cx < 256 && cy >= 0 && cy < 256)) { ++omittedBlades; continue; }
            double height = ground(cx, cy);
            if (!double.IsFinite(height)) { ++omittedBlades; continue; }
            float length = BladeHeight(species, blade.W);
            float z = (float)height + 0.5f * length;
            var (u, v) = Axes(blade.Heading);
            var across = u * (0.5f * BladeWidth(species, blade.W)); var along = v * (0.5f * length);
            var centre = new Vector3(cx, cy, z);
            var up = new Vector3(0, 0, 1);
            int o = vertices.Count;
            vertices.Add(new MeshVertex(centre - across - along, up, new Vector2(0, BaseV)));
            vertices.Add(new MeshVertex(centre + across - along, up, new Vector2(1, BaseV)));
            vertices.Add(new MeshVertex(centre + across + along, up, new Vector2(1, TipV)));
            vertices.Add(new MeshVertex(centre - across + along, up, new Vector2(0, TipV)));
            triangles.Add(new MeshTriangle(o, o + 1, o + 2, Face));
            triangles.Add(new MeshTriangle(o, o + 2, o + 3, Face));
        }
        return vertices.Count == 0 ? null : new PlacedPlant(vertices.ToArray(), triangles.ToArray());
    }
}
