using System;
using Anaximander.Eep;

namespace Anaximander;

/// <summary>A PBR face's data textures (ADR 0083): the metallic-roughness texture (red occlusion, green roughness, blue metallic), the
/// emissive texture and the tangent-space normal map. Colour and alpha are the base colour texture's own business.</summary>
internal enum PbrDataKind { MetallicRoughness = 0, Emissive = 1, Normal = 2 }

/// <summary>What one fragment of a PBR face with data textures adds to the face's factors: the linear terms the light stage reads.</summary>
internal readonly record struct PbrFragmentData(double Occlusion, double Metallic, double Roughness, Vec3 Emissive, Vec3 Normal);

/// <summary>
/// The decoded data textures of one PBR face and each one's <c>KHR_texture_transform</c> (ADR 0083).
/// Every texture is a kind 5 chain (alpha ignored, mips to 64 per axis) read as the viewer reads it: metallic-roughness and normal as linear
/// bytes, emissive as sRGB (<c>emissive = factor * srgb_to_linear(texel)</c>). A slot with no texture is the viewer's default: white for
/// metallic-roughness and emissive (so the factors alone show), a flat normal for the normal map. Immutable.
/// <para>
/// Firestorm <c>f73fec741f</c> (read, not copied): <c>class1/deferred/pbropaqueF.glsl</c> 72-112 (the three reads and what each does with its
/// factor: roughness and metallic times their factors, occlusion not), <c>llfetchedgltfmaterial.cpp</c> 97-136 (the bound defaults),
/// <c>textureUtilV.glsl</c> 35-79 (each texture has its own transform).
/// </para>
/// </summary>
internal sealed class PbrDataSampler {
    private static readonly double[] SrgbToLinearTable = BuildSrgb();
    private readonly Texture[] _textures = new Texture[3];
    private readonly PbrTransform[] _transforms = new PbrTransform[3];
    private readonly double[] _cos = new double[3], _sin = new double[3];

    internal PbrDataSampler(Texture metallicRoughness, PbrTransform metallicRoughnessTransform, Texture emissive, PbrTransform emissiveTransform,
            Texture normal, PbrTransform normalTransform) {
        Set(PbrDataKind.MetallicRoughness, metallicRoughness, metallicRoughnessTransform);
        Set(PbrDataKind.Emissive, emissive, emissiveTransform);
        Set(PbrDataKind.Normal, normal, normalTransform);
    }

    private void Set(PbrDataKind kind, Texture texture, PbrTransform transform) {
        int i = (int)kind;
        _textures[i] = texture; _transforms[i] = transform;
        _cos[i] = Math.Cos(transform.Rotation); _sin[i] = Math.Sin(transform.Rotation);
    }

    /// <summary>The asset of each kind's texture (empty for none), so that finer chains of them can be asked for (ADR 0093).</summary>
    internal Guid[] TextureIds { get; init; } = new Guid[3];
    private bool _sharp; // set only on a new copy (Sharpened)

    /// <summary>The same data textures read at a cell size (ADR 0093), as <see cref="FaceTextureSampler.Sharpened"/>: <paramref name="textures"/> by kind, null for none.</summary>
    internal PbrDataSampler Sharpened(Texture[] textures) =>
        new(textures[0], _transforms[0], textures[1], _transforms[1], textures[2], _transforms[2]) { TextureIds = TextureIds, _sharp = true };

    internal Texture TextureOf(PbrDataKind kind) => _textures[(int)kind];
    internal bool Has(PbrDataKind kind) => _textures[(int)kind] != null;
    internal PbrTransform TransformOf(PbrDataKind kind) => _transforms[(int)kind];

    /// <summary>The texture's image-row coordinates for a fragment whose face texture coordinate (default or planar, no texture-entry transform) is
    /// (<paramref name="u"/>, <paramref name="v"/>): <c>KHR_texture_transform</c> in image-row coordinates, as the base colour's (see
    /// <see cref="FaceTextureSampler.Transform"/>).</summary>
    internal TextureCoordinate Transform(PbrDataKind kind, double u, double v) {
        int i = (int)kind;
        var t = _transforms[i];
        double su = u * t.ScaleX, sv = v * t.ScaleY;
        return new TextureCoordinate(_cos[i] * su + _sin[i] * sv + t.OffsetX, -_sin[i] * su + _cos[i] * sv + t.OffsetY);
    }

    /// <summary>The coarsest level whose texels are no larger than a pixel (the largest singular value of the Jacobian in texels per pixel), as
    /// <see cref="FaceTextureSampler.SelectLevel"/> selects the base colour's.</summary>
    internal TextureMip SelectLevel(PbrDataKind kind, double duDx, double duDy, double dvDx, double dvDy) {
        var levels = _textures[(int)kind].Levels;
        if (_sharp) return TextureFootprint.Select(levels, duDx, duDy, dvDx, dvDy);
        for (int i = levels.Length - 1; i > 0; --i) {
            var level = levels[i];
            double a = level.Width * duDx, b = level.Width * duDy;
            double c = level.Height * dvDx, d = level.Height * dvDy;
            double first = a * a + c * c, second = b * b + d * d, cross = a * b + c * d;
            double discriminant = Math.Sqrt((first - second) * (first - second) + 4 * cross * cross);
            double largest = (first + second + discriminant) * .5;
            if (double.IsFinite(largest) && largest <= 1.000000000001) return level;
        }
        return levels[0];
    }

    /// <summary>The texel's red, green and blue bytes at image-row coordinates (wrapping, nearest), or white when the coordinate is not finite.</summary>
    internal static (byte R, byte G, byte B) Texel(TextureMip level, double u, double v) {
        if (!double.IsFinite(u) || !double.IsFinite(v)) return (255, 255, 255);
        if (level.Footprint is { } footprint) {
            var (r, g, b, _) = footprint.Average(level, u, v);
            return (r, g, b);
        }
        int offset = TextureFootprint.Offset(level, u, v);
        var pixels = level.Pixels;
        return (pixels[offset], pixels[offset + 1], pixels[offset + 2]);
    }

    internal static double Linear(byte srgb) => SrgbToLinearTable[srgb];

    private static double[] BuildSrgb() {
        var table = new double[256];
        for (int i = 0; i < 256; ++i) table[i] = WaterFog.SrgbToLinear(i / 255d);
        return table;
    }
}

/// <summary>
/// The per-triangle tangent frame of a PBR face's normal map and the data textures' coordinates and levels at the triangle's
/// vertices (ADR 0083), built once when the rasterizer accepts the triangle and read for every fragment. Only a face with data
/// textures has one.
/// <para>
/// <b>Tangents.</b> From the face's texture coordinate gradient: <c>T = dP/du</c> projected into the face's plane and normalized, the normal map's
/// green axis <c>+dP/dv</c> (the face's native V runs up the image, as the viewer's; ADR 0083 corrected an earlier sign, which had taken V to run down the image and drew every normal map's relief lit from the opposite side top to bottom), the sign the handedness (a mirrored triangle has <c>-1</c>), so that
/// <c>B = sign * cross(N, T)</c> is the viewer's mikktspace bitangent (<c>pbropaqueF.glsl</c> 84-91). A triangle's frame is flat, where the viewer's
/// is smooth per vertex; the faces here also carry flat normals. The normal map's own <c>KHR_texture_transform</c> then turns the tangent as the
/// viewer's <c>tangent_space_transform</c> does (<c>textureUtilV.glsl</c> 114-151): the inverse rotation and the scale signs weigh the tangent
/// and the bitangent, and a mirrored scale flips the sign.
/// </para>
/// </summary>
internal sealed class PbrTriangleFrame {
    // Per data kind: the coordinates at the three vertices in the rasterizer's stored order (A, C, B) and the level.
    private readonly TextureCoordinate[,] _uv = new TextureCoordinate[3, 3];
    private readonly TextureMip[] _levels = new TextureMip[3];
    private readonly Vec3 _normal;
    private readonly Vec3 _tangent;
    private readonly double _sign;
    private readonly bool _hasFrame;

    private PbrTriangleFrame(Vec3 normal, Vec3 tangent, double sign, bool hasFrame) {
        _normal = normal; _tangent = tangent; _sign = sign; _hasFrame = hasFrame;
    }

    /// <summary>One vertex or screen point.</summary>
    internal readonly record struct Point(double X, double Y);

    /// <summary>
    /// Builds the frame. <paramref name="a"/>, <paramref name="b"/> and <paramref name="c"/> are the world vertices in the order the sampler's
    /// coordinates were made (<paramref name="uvA"/>, <paramref name="uvB"/>, <paramref name="uvC"/> carry the native face coordinates);
    /// <paramref name="screenA"/>, <paramref name="screenB"/> and <paramref name="screenC"/> are the projections of A, C and B in the rasterizer's
    /// vertex order, with <paramref name="area"/> twice their signed area.
    /// </summary>
    internal static PbrTriangleFrame Create(PbrDataSampler data, (double X, double Y, double Z) a, (double X, double Y, double Z) b, (double X, double Y, double Z) c,
            TextureCoordinate uvA, TextureCoordinate uvB, TextureCoordinate uvC, Vec3 normal, Point screenA, Point screenB, Point screenC, double area) {
        Vec3 tangent = default; double sign = 1; bool hasFrame = false;
        if (data.Has(PbrDataKind.Normal) && TryTangent(a, b, c, uvA, uvB, uvC, normal, out tangent, out sign)) {
            (tangent, sign) = ApplyNormalTransform(tangent, sign, normal, data.TransformOf(PbrDataKind.Normal));
            hasFrame = true;
        }
        var frame = new PbrTriangleFrame(normal, tangent, sign, hasFrame);
        double x1 = screenB.X - screenA.X, x2 = screenC.X - screenA.X, y1 = screenB.Y - screenA.Y, y2 = screenC.Y - screenA.Y;
        for (int kind = 0; kind < 3; ++kind) {
            var k = (PbrDataKind)kind;
            if (!data.Has(k)) continue;
            // Stored order: vertex A, then C (the rasterizer's second), then B.
            var ta = data.Transform(k, uvA.U, uvA.V);
            var tb = data.Transform(k, uvB.U, uvB.V);
            var tc = data.Transform(k, uvC.U, uvC.V);
            frame._uv[kind, 0] = ta; frame._uv[kind, 1] = tc; frame._uv[kind, 2] = tb;
            double du1 = tc.U - ta.U, du2 = tb.U - ta.U, dv1 = tc.V - ta.V, dv2 = tb.V - ta.V;
            frame._levels[kind] = data.SelectLevel(k, (du1 * y2 - du2 * y1) / area, (du2 * x1 - du1 * x2) / area,
                (dv1 * y2 - dv2 * y1) / area, (dv2 * x1 - dv1 * x2) / area);
        }
        return frame;
    }

    /// <summary><c>T</c> and the handedness sign of a triangle from its coordinate gradient, or false when the coordinates are degenerate.</summary>
    internal static bool TryTangent((double X, double Y, double Z) a, (double X, double Y, double Z) b, (double X, double Y, double Z) c,
            TextureCoordinate uvA, TextureCoordinate uvB, TextureCoordinate uvC, Vec3 normal, out Vec3 tangent, out double sign) {
        tangent = default; sign = 1;
        var e1 = new Vec3(b.X - a.X, b.Y - a.Y, b.Z - a.Z);
        var e2 = new Vec3(c.X - a.X, c.Y - a.Y, c.Z - a.Z);
        double du1 = uvB.U - uvA.U, dv1 = uvB.V - uvA.V, du2 = uvC.U - uvA.U, dv2 = uvC.V - uvA.V;
        double det = du1 * dv2 - du2 * dv1;
        double scale = (Math.Abs(du1) + Math.Abs(du2)) * (Math.Abs(dv1) + Math.Abs(dv2));
        if (!double.IsFinite(det) || !(Math.Abs(det) > 1e-9 * scale) || scale == 0) return false;
        var dPdu = (e1 * dv2 - e2 * dv1) * (1 / det);
        var dPdv = (e2 * du1 - e1 * du2) * (1 / det);
        var t = dPdu - normal * normal.Dot(dPdu);
        double length = t.Length;
        if (!(length > 1e-12) || !double.IsFinite(length)) return false;
        tangent = t * (1 / length);
        var green = dPdv; // the face's native V runs up the image, as the viewer's mikktspace bitangent does (ADR 0083 amendment)
        sign = Cross(normal, tangent).Dot(green) < 0 ? -1 : 1;
        return true;
    }

    /// <summary>The viewer's <c>tangent_space_transform</c> for the normal map's transform (no texture animation): the tangent and the sign the
    /// fragment shader uses.</summary>
    internal static (Vec3 Tangent, double Sign) ApplyNormalTransform(Vec3 tangent, double sign, Vec3 normal, PbrTransform transform) {
        double rotation = transform.Rotation;
        double sx = Math.Sign(transform.ScaleX), sy = Math.Sign(transform.ScaleY);
        double wx = Math.Cos(rotation) * sx, wy = Math.Sin(rotation) * sy;
        // "Set weights to default if 0 for some reason."
        wx += 1 - Math.Abs(Math.Sign(Math.Sign(wx) + 0.5 * Math.Sign(wy)));
        double length = Math.Sqrt(wx * wx + wy * wy);
        wx /= length; wy /= length;
        wy = -wy;
        var binormal = Cross(normal, tangent) * sign;
        var turned = tangent * wx + binormal * wy;
        double turnedLength = turned.Length;
        if (!(turnedLength > 1e-12) || !double.IsFinite(turnedLength)) return (tangent, sign);
        double flipped = sign * sx * sy;
        return (turned * (1 / turnedLength), flipped == 0 ? sign : flipped);
    }

    private static Vec3 Cross(Vec3 a, Vec3 b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

    /// <summary>
    /// The fragment's data samples. <paramref name="t0"/> and <paramref name="t1"/> are the rasterizer's interpolation weights of vertices 0 and 1
    /// (<c>edge0 * inverseArea</c>, <c>edge1 * inverseArea</c>); the third vertex takes the rest.
    /// </summary>
    internal PbrFragmentData Evaluate(PbrFaceShading shading, double t0, double t1) {
        var data = shading.Data;
        double occlusion = 1, metallic = shading.Metallic, roughness = shading.Roughness;
        var emissive = shading.Emissive;
        var normal = _normal;
        if (data.Has(PbrDataKind.MetallicRoughness)) {
            var uv = At((int)PbrDataKind.MetallicRoughness, t0, t1);
            var (r, g, b) = PbrDataSampler.Texel(_levels[(int)PbrDataKind.MetallicRoughness], uv.U, uv.V);
            occlusion = r / 255d; roughness = shading.Roughness * (g / 255d); metallic = shading.Metallic * (b / 255d);
        }
        if (data.Has(PbrDataKind.Emissive)) {
            var uv = At((int)PbrDataKind.Emissive, t0, t1);
            var (r, g, b) = PbrDataSampler.Texel(_levels[(int)PbrDataKind.Emissive], uv.U, uv.V);
            emissive = new Vec3(shading.Emissive.X * PbrDataSampler.Linear(r), shading.Emissive.Y * PbrDataSampler.Linear(g), shading.Emissive.Z * PbrDataSampler.Linear(b));
        }
        if (_hasFrame) {
            var uv = At((int)PbrDataKind.Normal, t0, t1);
            var (r, g, b) = PbrDataSampler.Texel(_levels[(int)PbrDataKind.Normal], uv.U, uv.V);
            var tangentSpace = new Vec3(r / 255d * 2 - 1, g / 255d * 2 - 1, b / 255d * 2 - 1);
            var bitangent = Cross(_normal, _tangent) * _sign;
            var n = _tangent * tangentSpace.X + bitangent * tangentSpace.Y + _normal * tangentSpace.Z;
            double length = n.Length;
            if (length > 1e-9 && double.IsFinite(length)) normal = n * (1 / length);
        }
        return new PbrFragmentData(occlusion, metallic, roughness, emissive, normal);
    }

    private TextureCoordinate At(int kind, double t0, double t1) {
        var p0 = _uv[kind, 0]; var p1 = _uv[kind, 1]; var p2 = _uv[kind, 2];
        return new TextureCoordinate(p2.U + t0 * (p0.U - p2.U) + t1 * (p1.U - p2.U), p2.V + t0 * (p0.V - p2.V) + t1 * (p1.V - p2.V));
    }
}

/// <summary>
/// The material sample the 3D structure bake's colour transfer carries for one texel whose hit is a PBR face (ADR 0083; ADR 0063's
/// transfer amendment): the face's side-table entry (<see cref="Face"/>, null for a legacy texel, the default) and, for a face with data textures,
/// the hit fragment's own terms (<see cref="Data"/>, with <see cref="SourceNormal"/> the source triangle's unit normal they were made against).
/// Built per texel on the stack, never stored per triangle or per texel: the bake's records do not grow.
/// </summary>
internal readonly record struct PbrTexel(PbrFaceShading Face, bool HasData, PbrFragmentData Data, Vec3 SourceNormal);
