using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using LibreMetaverse;

namespace Anaximander.Plants;

/// <summary>What a species model is of: a tree, or one grass blade.</summary>
internal enum PlantKind { Tree = 0, Grass = 1 }

/// <summary>
/// One species model of the 3D plant content (ADR 0080) in its own space: x east, y north, z up, metres at unit scale. A tree is at unit radius
/// (the instance scales it by the prim's <c>|scale| x 0.05</c>; the viewer's base offset is in the instance's translation, as it is added after
/// scaling); a grass blade is a unit quad standing on its base point, x across it, z up it. <see cref="Bark"/> holds the bark triangles (single
/// sided, counterclockwise from outside) and <see cref="Leaves"/> the leaf or blade quads, drawn from both sides by a double-sided material. UVs are
/// image-row V (top row 0), as glTF's. Immutable and shared; built once per process for each species and level of detail.
/// </summary>
internal sealed record PlantModel(PlantKind Kind, int Species, int Lod, float[] Positions, float[] Normals, float[] Uvs, int[] Bark, int[] Leaves) {
    internal int VertexCount => Positions.Length / 3;
    internal int TriangleCount => (Bark.Length + Leaves.Length) / 3;
}

/// <summary>
/// The species models of Linden plants (ADR 0080), built from the committed viewer data (<see cref="LindenPlantTable"/>, <see cref="GrassLayout"/>)
/// with the viewer's own 3D rules: a tree's bark is its tapered cylinders on the reference ring profile and each leaf cluster is two crossed quads in
/// the cluster's frame (local x or y -0.5 to 0.5, z 0 to 1) carrying the leaf quadrant of the species texture; a grass blade is a near-vertical quad
/// with the whole texture (U 0..1, native V 0..0.98 base to tip). The 2D tile keeps its top-down cards (ADR 0039); this is the 3D pose of the same data.
/// <list type="bullet">
/// <item>Level 0 (region tiles): bark at <see cref="TreeTemplateBuilder.MaximumSides"/> sides, every segment, every cluster crossed.</item>
/// <item>Level 1 (parent tiles): bark at 3 sides and only the segments at least <see cref="CheapBranchShare"/> of the trunk's width (the
/// twigs go), every cluster crossed (the canopy's silhouette is the leaves'). A grass blade is already the least a plant can be (two
/// triangles), so its level 1 is the same quad; parents leave grass out by size anyway (<see cref="PlantContent.MinimumSize"/>).</item>
/// </list>
/// </summary>
internal static class PlantModels {
    /// <summary>The share of the trunk's width a segment needs to keep its bark at level 1.</summary>
    internal const float CheapBranchShare = 0.25f;
    internal const int Levels = 2;

    private static readonly ConcurrentDictionary<(PlantKind, int, int), PlantModel> Built = new();

    /// <summary>The model of a species at a level of detail (0 or 1); null for an undefined species.</summary>
    internal static PlantModel Get(PlantKind kind, int species, int lod) {
        if (lod is < 0 or >= Levels) throw new ArgumentOutOfRangeException(nameof(lod));
        if (kind == PlantKind.Tree ? LindenPlantTable.FindTree(species) == null : LindenPlantTable.FindGrass(species) == null) return null;
        return Built.GetOrAdd((kind, species, lod), key => key.Item1 == PlantKind.Tree ? BuildTree(key.Item2, key.Item3) : BuildBlade(key.Item2, key.Item3));
    }

    private sealed class Builder {
        internal readonly List<float> Positions = new(), Normals = new(), Uvs = new();
        internal readonly List<int> Bark = new(), Leaves = new();
        internal int Vertex(Vector3 p, Vector3 n, float u, float v) {
            Positions.Add(p.X); Positions.Add(p.Y); Positions.Add(p.Z);
            Normals.Add(n.X); Normals.Add(n.Y); Normals.Add(n.Z);
            Uvs.Add(u); Uvs.Add(v);
            return Positions.Count / 3 - 1;
        }
        internal PlantModel Done(PlantKind kind, int species, int lod) =>
            new(kind, species, lod, Positions.ToArray(), Normals.ToArray(), Uvs.ToArray(), Bark.ToArray(), Leaves.ToArray());
    }

    private static Vector3 Unit(Vector3 v, Vector3 fallback) {
        float length = v.Length();
        return length > 1e-12f && float.IsFinite(length) ? v / length : fallback;
    }

    private static PlantModel BuildTree(int species, int lod) {
        var record = LindenPlantTable.FindTree(species);
        var b = new Builder();
        int sides = lod == 0 ? TreeTemplateBuilder.MaximumSides : TreeTemplateBuilder.MinimumSides;
        float trunk = 0;
        for (int s = 0; s < record.SegmentCount; ++s) trunk = Math.Max(trunk, record.GetSegment(s).Width);
        int rings = record.RingCount;
        for (int s = 0; s < record.SegmentCount; ++s) {
            var segment = record.GetSegment(s);
            if (lod > 0 && segment.Width < CheapBranchShare * trunk) continue;
            // A mirrored frame would turn the surface inside out; the viewer's never are, and the 2D builder refuses such a species too.
            if (Vector3.Dot(Vector3.Cross(segment.Row0, segment.Row1), segment.Row2) < 0) continue;
            var points = new Vector3[rings, sides + 1];
            var radial = new Vector3[sides + 1];
            var us = new float[sides + 1];
            for (int j = 0; j <= sides; ++j) {
                double angle = j == sides ? 0 : 2 * Math.PI * j / sides;
                radial[j] = Unit(segment.Row0 * (float)Math.Cos(angle) + segment.Row1 * (float)Math.Sin(angle), Vector3.UnitZ);
            }
            for (int k = 0; k < rings; ++k) {
                var (z, radius, _) = record.GetRing(k);
                for (int j = 0; j <= sides; ++j) {
                    double angle = j == sides ? 0 : 2 * Math.PI * j / sides;
                    points[k, j] = segment.Row0 * ((float)Math.Cos(angle) * radius) + segment.Row1 * ((float)Math.Sin(angle) * radius) + segment.Row2 * z + segment.Origin;
                }
            }
            // The 2D builder's bark U: 0 to 0.49 around (the viewer's seam slop), V the native ring V turned to image rows, repeated along the segment.
            for (int j = 0; j <= sides; ++j) us[j] = j == sides ? 0.49f : 0.5f * j / sides;
            // The segment's surface is one grid of shared vertices, each with its ring's outward normal (the light is read from the normal's up).
            var index = new int[rings, sides + 1];
            for (int k = 0; k < rings; ++k) for (int j = 0; j <= sides; ++j) index[k, j] = -1;
            int At(int k, int j) => index[k, j] >= 0 ? index[k, j] : index[k, j] = b.Vertex(points[k, j], radial[j], us[j], 1 - record.GetRing(k).NativeV);
            for (int k = 0; k + 1 < rings; ++k) {
                float r0 = record.GetRing(k).Radius, r1 = record.GetRing(k + 1).Radius;
                for (int j = 0; j < sides; ++j) {
                    if (r0 != 0) Triangle(k, j, k, j + 1, k + 1, j + 1);
                    if (r1 != 0) Triangle(k, j, k + 1, j + 1, k + 1, j);
                }
            }

            void Triangle(int k0, int j0, int k1, int j1, int k2, int j2) {
                Vector3 p0 = points[k0, j0], p1 = points[k1, j1], p2 = points[k2, j2];
                float length = Vector3.Cross(p1 - p0, p2 - p0).Length();
                float edge = Math.Max(Vector3.Dot(p1 - p0, p1 - p0), Math.Max(Vector3.Dot(p2 - p0, p2 - p0), Vector3.Dot(p2 - p1, p2 - p1)));
                // Zero-length segments and zero-taper tips have no surface (as in the 2D builder).
                if (!(length > Math.Max(1e-12f, 1e-6f * edge))) return;
                b.Bark.Add(At(k0, j0)); b.Bark.Add(At(k1, j1)); b.Bark.Add(At(k2, j2));
            }
        }
        for (int l = 0; l < record.LeafCount; ++l) {
            var leaf = record.GetLeaf(l);
            Vector3 At(float x, float y, float z) => leaf.Row0 * x + leaf.Row1 * y + leaf.Row2 * z + leaf.Origin;
            // Quad A in the cluster's XZ plane, quad B in its YZ plane; both span z 0..1 with the leaf quadrant, its base at the bottom.
            Quad(At(-0.5f, 0, 0), At(0.5f, 0, 0), At(0.5f, 0, 1), At(-0.5f, 0, 1));
            Quad(At(0, -0.5f, 0), At(0, 0.5f, 0), At(0, 0.5f, 1), At(0, -0.5f, 1));
        }
        return b.Done(PlantKind.Tree, species, lod);

        void Quad(Vector3 bottomLeft, Vector3 bottomRight, Vector3 topRight, Vector3 topLeft) {
            var normal = Unit(Vector3.Cross(bottomRight - bottomLeft, topLeft - bottomLeft), Vector3.UnitZ);
            int o = b.Vertex(bottomLeft, normal, TreeTemplateBuilder.LeafLeft, TreeTemplateBuilder.LeafImageBottom);
            b.Vertex(bottomRight, normal, TreeTemplateBuilder.LeafRight, TreeTemplateBuilder.LeafImageBottom);
            b.Vertex(topRight, normal, TreeTemplateBuilder.LeafRight, TreeTemplateBuilder.LeafImageTop);
            b.Vertex(topLeft, normal, TreeTemplateBuilder.LeafLeft, TreeTemplateBuilder.LeafImageTop);
            b.Leaves.AddRange([o, o + 1, o + 2, o, o + 2, o + 3]);
        }
    }

    private static PlantModel BuildBlade(int species, int lod) {
        var b = new Builder();
        // Across +x, up +z, facing +y; the instance turns it to its heading and scales it to the blade's width and height.
        var normal = Vector3.UnitY;
        int o = b.Vertex(new Vector3(-0.5f, 0, 0), normal, 0, GrassPlacement.BaseV);
        b.Vertex(new Vector3(0.5f, 0, 0), normal, 1, GrassPlacement.BaseV);
        b.Vertex(new Vector3(0.5f, 0, 1), normal, 1, GrassPlacement.TipV);
        b.Vertex(new Vector3(-0.5f, 0, 1), normal, 0, GrassPlacement.TipV);
        b.Leaves.AddRange([o, o + 1, o + 2, o, o + 2, o + 3]);
        return b.Done(PlantKind.Grass, species, lod);
    }

    /// <summary>The axis-aligned bounds (min, max) of a model's vertices.</summary>
    internal static (Vector3 Min, Vector3 Max) Bounds(PlantModel model) {
        var min = new Vector3(float.PositiveInfinity); var max = new Vector3(float.NegativeInfinity);
        for (int v = 0; v < model.VertexCount; ++v) {
            var p = new Vector3(model.Positions[3 * v], model.Positions[3 * v + 1], model.Positions[3 * v + 2]);
            min = Vector3.Min(min, p); max = Vector3.Max(max, p);
        }
        return (min, max);
    }

    /// <summary>
    /// A grass blade's instance (ADR 0080): the blade of the committed layout at <paramref name="blade"/> standing on the terrain at its base point
    /// (<paramref name="ground"/>), turned to its heading (the 2D card's U axis, so a blade is the card stood up) and scaled to its width and height.
    /// </summary>
    internal static (Vector3 Translation, Quaternion Rotation, Vector3 Scale) Blade(GrassSpeciesRecord species, GrassBlade blade, float x, float y, float ground) {
        // The model's +x goes to (sin h, cos h, 0): a turn about z by pi/2 - h.
        float angle = MathF.PI / 2 - blade.Heading;
        var rotation = new Quaternion(0, 0, MathF.Sin(angle / 2), MathF.Cos(angle / 2));
        return (new Vector3(x, y, ground), rotation, new Vector3(GrassPlacement.BladeWidth(species, blade.W), 1, GrassPlacement.BladeHeight(species, blade.W)));
    }
}
