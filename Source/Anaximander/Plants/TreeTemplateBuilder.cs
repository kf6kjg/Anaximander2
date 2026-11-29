using System;
using System.Collections.Immutable;
using Anaximander.Geometry;
using LibreMetaverse;

namespace Anaximander.Plants;

/// <summary>Axis-aligned bounds of a template in unit-radius tree space: the plant's OBB in its own (prim-rotated) frame.</summary>
internal readonly record struct TreeBounds(Vector3 Min, Vector3 Max) {
    internal Vector3 Center => (Min + Max) * 0.5f;
    /// <summary>Full edge lengths (not half extents).</summary>
    internal Vector3 Size => Max - Min;
}

/// <summary>
/// One leaf card in unit-radius tree space: anchored at its cluster's mid-height centre and constrained to its branch
/// axis. <see cref="Axis"/> is the unit growth direction of the cluster (its local Z); <see cref="Side"/> is the
/// square's edge (scale x leaf_scale); <see cref="Heading"/> is the cluster's original azimuth of its local X axis,
/// used only when the placed axis is exactly vertical (see <see cref="TreeTemplateBuilder.PlaceCard"/>).
/// </summary>
internal readonly record struct LeafCard(Vector3 Anchor, Vector3 Axis, float Side, float Heading);

/// <summary>
/// A leaf card placed in the world: its four corners and its unit normal. The corners run counterclockwise seen from
/// the normal's side and carry the leaf-quadrant UVs in this order: bottom left (U 0.52, image-row V 0.48), bottom right
/// (0.98, 0.48), top right (0.98, 0), top left (0.52, 0).
/// </summary>
internal readonly record struct PlacedLeafCard(Vector3 BottomLeft, Vector3 BottomRight, Vector3 TopRight, Vector3 TopLeft, Vector3 Normal);

/// <summary>
/// A built tree template. <see cref="Mesh"/> is the bark only (<see cref="TreeTemplateBuilder.BarkFace"/>), an
/// immutable mesh in unit-radius tree space. The leaf cards are data (<see cref="Cards"/>), because their pose depends on
/// the plant's rotation: place them with <see cref="PlaceLeafCards"/>, which writes triangles with
/// <see cref="TreeTemplateBuilder.LeafFace"/>.
/// </summary>
internal sealed record TreeTemplate(int Species, int Sides, GeometryMesh Mesh, ImmutableArray<LeafCard> Cards, TreeBounds Bounds, int SegmentCount, int CardCount) {
    /// <summary>Bark triangles plus two per card: the count against the per-plant cap and the tile budget.</summary>
    internal int TriangleCount => Mesh.Triangles.Length + 2 * Cards.Length;

    /// <summary>
    /// The cards of a plant at <paramref name="position"/> (the prim position) with the prim's unit
    /// <paramref name="rotation"/> and <paramref name="radius"/> (<c>|prim scale| x 0.05</c>), in world space, as one mesh
    /// of <see cref="TreeTemplateBuilder.LeafFace"/> triangles (4 vertices and 2 triangles per card, normals set). The
    /// viewer's base offset is added exactly as for the bark: <c>world = position + rotation * (radius * p) +
    /// (0, 0, BaseOffsetZ)</c>. Pure: equal arguments give equal meshes.
    /// </summary>
    internal GeometryMesh PlaceLeafCards(Quaternion rotation, float radius, Vector3 position) {
        if (!(radius > 0) || !float.IsFinite(radius)) throw new ArgumentOutOfRangeException(nameof(radius));
        var vertices = ImmutableArray.CreateBuilder<MeshVertex>(4 * Cards.Length);
        var triangles = ImmutableArray.CreateBuilder<MeshTriangle>(2 * Cards.Length);
        foreach (var card in Cards) {
            var placed = TreeTemplateBuilder.PlaceCard(card, rotation, radius, position);
            int o = vertices.Count;
            vertices.Add(new MeshVertex(placed.BottomLeft, placed.Normal, new Vector2(TreeTemplateBuilder.LeafLeft, TreeTemplateBuilder.LeafImageBottom)));
            vertices.Add(new MeshVertex(placed.BottomRight, placed.Normal, new Vector2(TreeTemplateBuilder.LeafRight, TreeTemplateBuilder.LeafImageBottom)));
            vertices.Add(new MeshVertex(placed.TopRight, placed.Normal, new Vector2(TreeTemplateBuilder.LeafRight, TreeTemplateBuilder.LeafImageTop)));
            vertices.Add(new MeshVertex(placed.TopLeft, placed.Normal, new Vector2(TreeTemplateBuilder.LeafLeft, TreeTemplateBuilder.LeafImageTop)));
            triangles.Add(new MeshTriangle(o, o + 1, o + 2, TreeTemplateBuilder.LeafFace));
            triangles.Add(new MeshTriangle(o, o + 2, o + 3, TreeTemplateBuilder.LeafFace));
        }
        return new GeometryMesh(vertices.MoveToImmutable(), triangles.MoveToImmutable());
    }
}

/// <summary>
/// Builds a Linden tree as top-down readable geometry from the committed <see cref="LindenPlantTable"/> skeleton. This
/// deliberately departs from the viewer's geometry (see ADR 0039): the viewer draws leaves as crossed vertical quads with
/// almost no area from above, so each leaf cluster becomes one square card that turns about its branch axis only, to
/// face up (see <see cref="PlaceCard"/>). Trunk and branches stay coarse tapered cylinders on the viewer's reference ring
/// profile, without its radius noise.
///
/// Face ordinals (texture-entry faces of the synthesized entry): <see cref="BarkFace"/> for trunk and branches,
/// <see cref="LeafFace"/> for cards. Both sample the species texture; they differ by the texture region their UVs use.
/// UVs follow <see cref="GeometryMesh"/>: image-row V (top row 0), converted once here from the viewer's native
/// bottom-origin V. Bark uses the texture's left half (U 0..0.49) with V repeated <c>repeat_z</c> times along a segment
/// (so V leaves 0..1 and the sampler must tile); cards use the leaf quadrant (U 0.52..0.98, native V 0.52..1.0, which is
/// image-row V 0..0.48). Bark triangles are counterclockwise seen from outside; card triangles are counterclockwise seen
/// from above (their normals never point down).
///
/// The builder is pure and cheap: the same (species, sides) always gives an equal mesh. Caching per render is the
/// caller's job. A template above the triangle cap is omitted (null), never simplified into another shape.
/// </summary>
internal static class TreeTemplateBuilder {
    internal const int BarkFace = 0, LeafFace = 1, FaceCount = 2;
    /// <summary>Sides around each segment. The viewer's own levels use 10, 5, 4 or 3 ring points including a seam duplicate.</summary>
    internal const int MinimumSides = 3, MaximumSides = 5;
    /// <summary>Per-plant triangle cap, the same as one simplified mesh (<see cref="MeshLimits.MaxOutputTriangles"/>).</summary>
    internal const int MaximumTriangles = 8192;
    /// <summary>Top-down footprints (render pixels, larger horizontal extent) below which fewer sides are used, as for sculpts.</summary>
    internal const double FourSidesFromPixels = 32, FiveSidesFromPixels = 64;

    /// <summary>A card whose placed axis is closer to vertical than this (sin of the angle: the axis's horizontal part, 15 degrees) is laid flat.</summary>
    internal const float VerticalAxisThreshold = 0.25881905f; // sin 15 degrees

    internal const float LeafLeft = 0.52f, LeafRight = 0.98f, LeafImageBottom = 1 - 0.52f, LeafImageTop = 1 - 1.0f;
    private const float BarkSeamU = 0.49f;

    /// <summary>Sides for a plant whose larger horizontal extent covers <paramref name="footprintPixels"/> render pixels.</summary>
    internal static int SidesForFootprint(double footprintPixels) =>
        !(footprintPixels >= FourSidesFromPixels) ? 3 : footprintPixels < FiveSidesFromPixels ? 4 : 5;

    private static readonly Lazy<TreeBounds?>[] BoundsBySpecies = Array.ConvertAll(LindenPlantTable.Trees,
        t => new Lazy<TreeBounds?>(() => Build(t.Species, MaximumSides)?.Bounds));

    /// <summary>
    /// Detail-independent bounds of a species, for the renderer's scale filter, or null for an undefined species or one
    /// whose template exceeds the cap. They come from the 5-sided template at unit radius (multiply by the prim's
    /// <c>|scale| x 0.05</c>), before the base offset (<see cref="LindenPlantTable.BaseOffsetZ"/>) and in tree space,
    /// so they include the trunk's peaked base 0.1 trunk lengths below the origin. They hold the bark and every card in
    /// both poses at the template's own rotation (identity): as placed by the billboard rule and in the neutral flat pose
    /// (horizontal at the cluster's original heading). They do not hold billboards placed under another rotation, whose
    /// corners move about the unchanged anchors by at most the card's half diagonal; the filter uses sizes, which this
    /// leaves within that margin. A 3- or 4-sided trunk can reach slightly farther than the pentagon in one direction;
    /// the cards dominate every species' extent. Computed once per species.
    /// </summary>
    internal static TreeBounds? GetBounds(int species) {
        var record = LindenPlantTable.FindTree(species);
        return record == null ? null : BoundsBySpecies[Array.FindIndex(LindenPlantTable.Trees, t => t.Species == record.Species)].Value;
    }

    /// <summary>
    /// The template for <paramref name="species"/> at <paramref name="sides"/> (3..5), or null when the species is not
    /// defined or its template would exceed <paramref name="maximumTriangles"/>.
    /// </summary>
    internal static TreeTemplate Build(int species, int sides, int maximumTriangles = MaximumTriangles) {
        if (sides is < MinimumSides or > MaximumSides) throw new ArgumentOutOfRangeException(nameof(sides));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumTriangles);
        var record = LindenPlantTable.FindTree(species);
        if (record == null) return null;

        int rings = record.RingCount;
        var ringZ = new float[rings]; var ringRadius = new float[rings]; var ringV = new float[rings];
        for (int k = 0; k < rings; k++) (ringZ[k], ringRadius[k], ringV[k]) = record.GetRing(k);
        var cos = new float[sides + 1]; var sin = new float[sides + 1]; var u = new float[sides + 1];
        for (int j = 0; j <= sides; j++) {
            // The last ring point closes the seam: same position as the first, bark U 0.49 (the viewer's slop factor).
            double angle = j == sides ? 0 : 2 * Math.PI * j / sides;
            cos[j] = (float)Math.Cos(angle); sin[j] = (float)Math.Sin(angle);
            u[j] = j == sides ? BarkSeamU : 0.5f * j / sides;
        }

        var vertices = ImmutableArray.CreateBuilder<MeshVertex>();
        var triangles = ImmutableArray.CreateBuilder<MeshTriangle>();
        var min = new Vector3(float.PositiveInfinity); var max = new Vector3(float.NegativeInfinity);
        var points = new Vector3[rings, sides + 1];

        for (int s = 0; s < record.SegmentCount; s++) {
            var segment = record.GetSegment(s);
            // A mirrored transform would turn the surface inside out; the viewer's rotations and positive scales never do.
            if (Vector3.Dot(Vector3.Cross(segment.Row0, segment.Row1), segment.Row2) < 0) return null;
            for (int k = 0; k < rings; k++)
                for (int j = 0; j <= sides; j++)
                    points[k, j] = segment.Row0 * (cos[j] * ringRadius[k]) + segment.Row1 * (sin[j] * ringRadius[k]) +
                        segment.Row2 * ringZ[k] + segment.Origin;
            for (int k = 0; k + 1 < rings; k++) {
                float v0 = 1 - ringV[k], v1 = 1 - ringV[k + 1];
                for (int j = 0; j < sides; j++) {
                    // Quad (k,j) (k,j+1) (k+1,j+1) (k+1,j): angle grows counterclockwise about local Z and the quad
                    // climbs Z, so this order faces outward. Apex rings collapse one triangle of the quad.
                    if (ringRadius[k] != 0 && !Add(points[k, j], points[k, j + 1], points[k + 1, j + 1],
                            new Vector2(u[j], v0), new Vector2(u[j + 1], v0), new Vector2(u[j + 1], v1), BarkFace)) return null;
                    if (ringRadius[k + 1] != 0 && !Add(points[k, j], points[k + 1, j + 1], points[k + 1, j],
                            new Vector2(u[j], v0), new Vector2(u[j + 1], v1), new Vector2(u[j], v1), BarkFace)) return null;
                }
            }
        }

        var cards = ImmutableArray.CreateBuilder<LeafCard>(record.LeafCount);
        for (int l = 0; l < record.LeafCount; l++) {
            var leaf = record.GetLeaf(l);
            float axisLength = leaf.Row2.Length();
            if (!Finite(leaf.Center) || !(leaf.Side > 1e-6f) || !float.IsFinite(leaf.Side) || !float.IsFinite(leaf.Heading) || !(axisLength > 0) || !float.IsFinite(axisLength)) return null;
            var card = new LeafCard(leaf.Center, leaf.Row2 / axisLength, leaf.Side, leaf.Heading);
            cards.Add(card);
            // Bounds hold the card as the rule places it at the identity rotation and in the neutral flat pose.
            float half = 0.5f * card.Side;
            foreach (var corner in Corners(Pose(card.Axis, card.Heading), card.Anchor, half)) Include(corner);
            foreach (var corner in Corners(FlatPose(card.Heading), card.Anchor, half)) Include(corner);
        }

        if (triangles.Count == 0 && cards.Count == 0) return null;
        if (triangles.Count + 2 * cards.Count > maximumTriangles) return null;
        return new TreeTemplate(species, sides, new GeometryMesh(vertices.ToImmutable(), triangles.ToImmutable()), cards.ToImmutable(),
            new TreeBounds(min, max), record.SegmentCount, record.LeafCount);

        void Include(Vector3 p) { min = Vector3.Min(min, p); max = Vector3.Max(max, p); }

        bool Add(Vector3 a, Vector3 b, Vector3 c, Vector2 ua, Vector2 ub, Vector2 uc, int face) {
            if (!Finite(a) || !Finite(b) || !Finite(c)) return false;
            Vector3 normal = Vector3.Cross(b - a, c - a);
            float length = normal.Length();
            float edgeScale = Math.Max(Vector3.Dot(b - a, b - a), Math.Max(Vector3.Dot(c - a, c - a), Vector3.Dot(c - b, c - b)));
            // Zero-length segments (species with zero trunk or branch length) and zero-taper tips have no surface.
            if (!(length > Math.Max(1e-12f, 1e-6f * edgeScale))) return true;
            if (triangles.Count >= maximumTriangles) return false;
            normal /= length;
            int offset = vertices.Count;
            vertices.Add(new MeshVertex(a, normal, ua)); vertices.Add(new MeshVertex(b, normal, ub)); vertices.Add(new MeshVertex(c, normal, uc));
            triangles.Add(new MeshTriangle(offset, offset + 1, offset + 2, face));
            Include(a); Include(b); Include(c);
            return true;
        }
    }

    /// <summary>
    /// The card in world space for a plant at <paramref name="position"/> (the prim position), unit
    /// <paramref name="rotation"/> and <paramref name="radius"/>: <c>world = position + rotation * (radius * p) +
    /// (0, 0, BaseOffsetZ)</c> for the anchor, and the axis becomes <c>a = rotation * Axis</c>.
    ///
    /// The card keeps its anchor and its extent along <c>a</c>, and turns about <c>a</c> alone to face up: normal
    /// <c>n = normalize(up - (up.a) a)</c>, width direction <c>a x n</c>, so its V runs along <c>a</c> (as the viewer's
    /// leaf art runs up the cluster) and its U along the width (U x V = n, so the art is not mirrored seen from above).
    /// When the axis is within 15 degrees of vertical (its horizontal part below <see cref="VerticalAxisThreshold"/>)
    /// that rule would give an edge-on card, so the brief's flat card is used instead: normal +Z, V along the axis's
    /// azimuth, or along the cluster's original heading plus a quarter turn when the axis is exactly vertical. The
    /// normal's Z is therefore never negative and no card is back-face culled.
    ///
    /// The two forms are not blended. At the threshold the billboard's normal is 75 degrees from up, so the switch jumps
    /// the card to flat; a blend would need a normal anywhere between, with a heading defined at the vertical where the
    /// billboard's width direction is not, a third state to test, and no gain the map shows (the jump happens only for
    /// cards whose billboard form projects under 26 percent of its area from above). Deep branches of an upright tree
    /// can also have near-vertical axes, so the flat form occurs for upright plants too.
    /// </summary>
    internal static PlacedLeafCard PlaceCard(LeafCard card, Quaternion rotation, float radius, Vector3 position) {
        var anchor = card.Anchor * radius * rotation + position + new Vector3(0, 0, LindenPlantTable.BaseOffsetZ);
        var axis = Vector3.Normalize(card.Axis * rotation);
        var (u, v, n) = Pose(axis, card.Heading);
        float half = 0.5f * card.Side * radius;
        var corners = Corners((u, v, n), anchor, half);
        return new PlacedLeafCard(corners[0], corners[1], corners[2], corners[3], n);
    }

    /// <summary>The orthonormal card frame (U, V, normal) for a unit placed axis: the billboard rule or its flat fallback.</summary>
    private static (Vector3 U, Vector3 V, Vector3 Normal) Pose(Vector3 axis, float heading) {
        float horizontal = MathF.Sqrt(axis.X * axis.X + axis.Y * axis.Y);
        if (horizontal >= VerticalAxisThreshold) {
            var normal = new Vector3(-axis.Z * axis.X, -axis.Z * axis.Y, horizontal * horizontal) / horizontal;
            return (Vector3.Cross(axis, normal), axis, normal);
        }
        float azimuth = horizontal > 1e-6f ? MathF.Atan2(axis.Y, axis.X) : heading + MathF.PI / 2;
        return (new Vector3(MathF.Sin(azimuth), -MathF.Cos(azimuth), 0), new Vector3(MathF.Cos(azimuth), MathF.Sin(azimuth), 0), new Vector3(0, 0, 1));
    }

    /// <summary>The viewer-heading flat card: U along the cluster's X azimuth, V a quarter turn counterclockwise from it, normal up.</summary>
    private static (Vector3 U, Vector3 V, Vector3 Normal) FlatPose(float heading) =>
        (new Vector3(MathF.Cos(heading), MathF.Sin(heading), 0), new Vector3(-MathF.Sin(heading), MathF.Cos(heading), 0), new Vector3(0, 0, 1));

    /// <summary>Bottom left, bottom right, top right, top left: counterclockwise seen from the normal's side because U x V = normal.</summary>
    private static Vector3[] Corners((Vector3 U, Vector3 V, Vector3 Normal) pose, Vector3 center, float half) {
        var u = pose.U * half; var v = pose.V * half;
        return [center - u - v, center + u - v, center + u + v, center - u + v];
    }

    private static bool Finite(Vector3 p) => float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z);
}
