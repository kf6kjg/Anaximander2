using System;
using Anaximander.Eep;
using Vector3 = LibreMetaverse.Vector3;

namespace Anaximander.Geometry;

/// <summary>
/// The vertex normals of one drawn triangle, for its light (ADR 0099): the 2D tile, a sprite, the ground paint and the 3D structure bake all light a point of it with
/// <see cref="TryAt"/> and <see cref="Shading"/>, so the same surface is lit alike in each. Twelve bytes: a normal takes 16 bits an axis on the octahedron unfolded into a
/// square (within 0.004 degrees). The default is a triangle the viewer shades flat, which is lit with its own normal as before.
/// </summary>
internal readonly record struct SmoothNormals(int A, int B, int C) {
    /// <summary>Vertex normals all within this angle of the triangle's own are those of a flat face, which needs none.</summary>
    internal const double FlatDegrees = 0.5;
    private static readonly double FlatCosine = Math.Cos(FlatDegrees * Math.PI / 180);

    /// <summary>
    /// The cosine between a surface's smooth normal and its face's (120 degrees) from which it is lit with the face's own. Up to a right angle it is lit with the smooth one alone, as
    /// the viewer lights it, and between the two it turns from one to the other. So a crown of leaf cards with normals bent outward is lit as one soft ball whatever facets
    /// it is drawn with, and a normal that points away from the surface does not light it from behind.
    /// </summary>
    internal const double OpposedCosine = -0.5;

    internal bool IsFlat => A == 0;

    /// <summary>The normals of a triangle with the unit normal <paramref name="face"/>; the default for a flat one and for one with a vertex that has no normal (zero).</summary>
    internal static SmoothNormals Of(in (Vector3 A, Vector3 B, Vector3 C) normals, Vec3 face) {
        if (normals.A == Vector3.Zero || normals.B == Vector3.Zero || normals.C == Vector3.Zero) return default;
        bool Curved(Vector3 n) => new Vec3(n.X, n.Y, n.Z).Dot(face) < FlatCosine;
        return Curved(normals.A) || Curved(normals.B) || Curved(normals.C) ? new SmoothNormals(Pack(normals.A), Pack(normals.B), Pack(normals.C)) : default;
    }

    /// <summary>The surface's unit normal where the barycentric weights are (<paramref name="a"/>, <paramref name="b"/>, <paramref name="c"/>), as the viewer has it between
    /// its vertices. False for a flat triangle and where the vertex normals cancel.</summary>
    internal bool TryAt(double a, double b, double c, out Vec3 normal) {
        normal = default;
        if (IsFlat) return false;
        // The leaf cards of a tree and most curved faces' neighbours along the straight side carry one normal: it needs no weighing.
        if (A == B && B == C) { normal = Unpack(A); return true; }
        var sum = Unpack(A) * a + Unpack(B) * b + Unpack(C) * c;
        double length = sum.Length;
        if (!(length > 1e-3) || !double.IsFinite(length)) return false;
        normal = sum * (1 / length);
        return true;
    }

    /// <summary>The normal a surface with the unit normal <paramref name="face"/> is lit with where its smooth normal is <paramref name="smooth"/> (<see cref="OpposedCosine"/>).</summary>
    internal static Vec3 Shading(Vec3 smooth, Vec3 face) {
        double cosine = smooth.Dot(face);
        if (cosine >= 0) return smooth;
        double share = Math.Clamp(1 - cosine / OpposedCosine, 0, 1);
        share *= share * (3 - 2 * share);
        var blend = smooth * share + face * (1 - share);
        double length = blend.Length;
        return length > 1e-9 && double.IsFinite(length) ? blend * (1 / length) : face;
    }

    /// <summary>
    /// The direction a PBR texel lit with the normal <paramref name="lit"/> is seen from in the bake, which sees a surface head-on: along its face's own normal, but never farther than
    /// 45 degrees from the one it is lit with, so far as the reflection of a dielectric keeps its head-on strength. Along the lit normal instead, whatever leaf card faces the sun would
    /// be a mirror of it, a pale patch in a crown; along a face at a right angle to it, a card would have the sheen of a surface seen edge-on.
    /// </summary>
    internal static Vec3 ViewOf(Vec3 lit, Vec3 face) {
        double cosine = lit.Dot(face), half = Math.Sqrt(0.5);
        if (cosine >= half) return face;
        var across = face - lit * cosine;
        double length = across.Length;
        return length > 1e-9 ? (lit + across * (1 / length)) * half : lit;
    }

    /// <summary>
    /// A normal map's normal, found on a triangle with the unit normal <paramref name="from"/>, on the surface as it is lit: turned with the shortest turn that takes
    /// <paramref name="from"/> to <paramref name="to"/>, so the map tilts the smooth normal as it tilted the flat one.
    /// </summary>
    internal static Vec3 Carry(Vec3 mapped, Vec3 from, Vec3 to) {
        var middle = from + to;
        double along = 1 + from.Dot(to);
        if (!(along > 1e-6)) return to;
        var turned = mapped - middle * (mapped.Dot(middle) / along) + to * (2 * mapped.Dot(from));
        double length = turned.Length;
        return length > 1e-9 && double.IsFinite(length) ? turned * (1 / length) : to;
    }

    /// <summary>A local normal in the region's axes: divided by the scale (the inverse transpose, as the viewer does it, so a stretched ball stays smooth), turned, of unit
    /// length; zero when that gives no direction.</summary>
    internal static Vector3 Turn(Vector3 normal, Vector3 scale, LibreMetaverse.Quaternion rotation) {
        var unit = Unit(new Vector3(normal.X / scale.X, normal.Y / scale.Y, normal.Z / scale.Z));
        return unit == Vector3.Zero ? unit : Unit(unit * rotation);
    }

    /// <summary><paramref name="v"/> of unit length; zero when it has no direction.</summary>
    internal static Vector3 Unit(Vector3 v) {
        float length = v.Length();
        return float.IsFinite(length) && length > 0 ? v / length : Vector3.Zero;
    }

    private static int Pack(Vector3 n) {
        var (x, y) = Unfold(n.X, n.Y, n.Z);
        static uint Code(double c) => (uint)Math.Round((Math.Clamp(c, -1, 1) + 1) * 32767) + 1;
        return (int)(Code(x) << 16 | Code(y));
    }

    private static Vec3 Unpack(int packed) => Fold((((uint)packed >> 16) - 1) / 32767d - 1, (((uint)packed & 0xFFFF) - 1) / 32767d - 1);

    /// <summary>A unit normal in 16 bits (within a degree), for the many samples that keep one; never 0, which stands for none.</summary>
    internal static ushort PackCoarse(Vec3 n) {
        var (x, y) = Unfold(n.X, n.Y, n.Z);
        static int Code(double c) => (int)Math.Round((Math.Clamp(c, -1, 1) + 1) * 127) + 1;
        return (ushort)(Code(x) << 8 | Code(y));
    }

    internal static Vec3 UnpackCoarse(ushort packed) => Fold(((packed >> 8) - 1) / 127d - 1, ((packed & 0xFF) - 1) / 127d - 1);

    private static (double X, double Y) Unfold(double x, double y, double z) {
        double sum = Math.Abs(x) + Math.Abs(y) + Math.Abs(z);
        (x, y) = (x / sum, y / sum);
        return z < 0 ? ((1 - Math.Abs(y)) * (x < 0 ? -1 : 1), (1 - Math.Abs(x)) * (y < 0 ? -1 : 1)) : (x, y);
    }

    private static Vec3 Fold(double x, double y) {
        double z = 1 - Math.Abs(x) - Math.Abs(y);
        if (z < 0) (x, y) = ((1 - Math.Abs(y)) * (x < 0 ? -1 : 1), (1 - Math.Abs(x)) * (y < 0 ? -1 : 1));
        var n = new Vec3(x, y, z);
        return n * (1 / n.Length);
    }
}
