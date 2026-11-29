using System;
using System.Collections.Generic;
using Anaximander.Geometry;
using LibreMetaverse;

namespace Anaximander.Plants;

/// <summary>A tree placed in the world: world-space vertices (bark first, then the leaf cards) with their UVs, and triangles that index them.</summary>
internal sealed record PlacedPlant(MeshVertex[] Vertices, MeshTriangle[] Triangles) {
    /// <summary>Just the positions, in vertex order.</summary>
    internal Vector3[] Positions() {
        var positions = new Vector3[Vertices.Length];
        for (int i = 0; i < positions.Length; ++i) positions[i] = Vertices[i].Position;
        return positions;
    }
}

/// <summary>
/// The rules that turn a Linden tree prim into world geometry and decide whether it is drawn (Brief 05, ADR 0039): placement from the
/// committed template, and the scale filter on the plant's rendered size. Pure; nothing here is cached between renders.
/// </summary>
internal static class PlantPlacement {
    /// <summary>The viewer's tree scale: <c>radius = |scale| x 0.05</c> (llvotree.cpp updateMesh); an unusable scale gives 0.</summary>
    internal static float Radius(Vector3 primScale) {
        float length = primScale.Length();
        return float.IsFinite(length) ? length * 0.05f : 0f;
    }

    /// <summary>The tree's rendered size along each axis of its own (prim rotated) frame: the species' template bounds at unit radius times the radius.</summary>
    internal static Vector3 RenderedSize(TreeBounds bounds, float radius) => bounds.Size * radius;

    /// <summary>
    /// The plant form of the scale filter. A plant's rendered size can differ greatly from its prim scale (the viewer sizes a tree from
    /// |scale| alone), so the geometry query's <c>scale &gt; 1</c> test on each axis is applied to the larger of the prim's scale and the
    /// rendered plant's extent on that axis, all three axes in the prim's own frame (a tree's extent is measured in its rotated frame).
    /// </summary>
    internal static bool PassesScaleFilter(Vector3 primScale, Vector3 renderedSize) =>
        Math.Max(primScale.X, renderedSize.X) > 1f && Math.Max(primScale.Y, renderedSize.Y) > 1f && Math.Max(primScale.Z, renderedSize.Z) > 1f;

    /// <summary>
    /// The template at world placement: <c>world = position + rotation * (radius * p) + (0, 0, BaseOffsetZ)</c> for the bark, and the leaf
    /// cards turned about their branch axes by <see cref="TreeTemplate.PlaceLeafCards"/> (so the rule lives in one place). Bark triangles
    /// keep face 0, cards face 1 (<see cref="TreeTemplateBuilder.BarkFace"/>, <see cref="TreeTemplateBuilder.LeafFace"/>).
    /// </summary>
    internal static PlacedPlant Place(TreeTemplate template, Quaternion rotation, float radius, Vector3 position) {
        var bark = template.Mesh;
        var cards = template.PlaceLeafCards(rotation, radius, position);
        var vertices = new MeshVertex[bark.Vertices.Length + cards.Vertices.Length];
        var offset = new Vector3(0, 0, LindenPlantTable.BaseOffsetZ);
        for (int i = 0; i < bark.Vertices.Length; ++i) {
            var vertex = bark.Vertices[i];
            vertices[i] = vertex with { Position = vertex.Position * radius * rotation + position + offset };
        }
        cards.Vertices.CopyTo(vertices, bark.Vertices.Length);
        var triangles = new MeshTriangle[bark.Triangles.Length + cards.Triangles.Length];
        bark.Triangles.CopyTo(triangles);
        int shift = bark.Vertices.Length;
        for (int i = 0; i < cards.Triangles.Length; ++i) {
            var t = cards.Triangles[i];
            triangles[bark.Triangles.Length + i] = new MeshTriangle(t.A + shift, t.B + shift, t.C + shift, t.Face);
        }
        return new PlacedPlant(vertices, triangles);
    }
}

/// <summary>
/// Templates built during one render, by (species, sides). Created by the render and dropped with it, so nothing survives the render and no
/// static state exists. Thread-safe; bounded by <see cref="MaximumEntries"/> (the key space is 21 species x 3 side counts, so the bound is
/// never reached in practice; past it a template is built and not kept). A species whose template is over the triangle cap is remembered
/// as omitted for the render.
/// </summary>
internal sealed class TreeTemplateCache {
    internal const int MaximumEntries = 96;
    private readonly object _gate = new();
    private readonly Dictionary<(int Species, int Sides), TreeTemplate> _templates = new();
    private readonly int _maximumTriangles;

    internal TreeTemplateCache(int maximumTriangles = TreeTemplateBuilder.MaximumTriangles) => _maximumTriangles = maximumTriangles;

    /// <summary>Templates built by this cache so far (including omitted ones kept as null).</summary>
    internal int Count { get { lock (_gate) return _templates.Count; } }

    /// <summary>How many times <see cref="TreeTemplateBuilder.Build"/> ran for this cache.</summary>
    internal int Builds { get; private set; }

    /// <summary>The template, or null when the species is undefined or its template is over the cap (the plant is omitted, never simplified).</summary>
    internal TreeTemplate Get(int species, int sides) {
        lock (_gate) {
            if (_templates.TryGetValue((species, sides), out var cached)) return cached;
            var built = TreeTemplateBuilder.Build(species, sides, _maximumTriangles);
            ++Builds;
            if (_templates.Count < MaximumEntries) _templates.Add((species, sides), built);
            return built;
        }
    }
}
