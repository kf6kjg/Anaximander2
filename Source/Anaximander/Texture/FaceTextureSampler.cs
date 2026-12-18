using System;
using Anaximander.Geometry;
using LibreMetaverse;
using SkiaSharp;

namespace Anaximander;

internal readonly record struct TextureCoordinate(double U, double V) {
    internal bool IsFinite => double.IsFinite(U) && double.IsFinite(V);
}

/// <summary>Immutable face state; geometry UVs and decoded image rows both have V downwards.</summary>
internal sealed class FaceTextureSampler {
    private readonly Texture _texture;
    private readonly Color4 _tint;
    private readonly double _repeatU, _repeatV, _offsetU, _offsetV, _cos, _sin;
    private readonly bool _planar;
    // Plants only (ADR 0039, refinement of 0030/0035): when set, the alpha sampled at the mip level in use is cut at this value, so a mask face is
    // fully opaque or fully clear at every scale. Null for every other face, whose sampled alpha is used as it is.
    private readonly byte? _hardCutoff;
    internal bool IsInvisible { get; }
    /// <summary>The decoded texture the face samples (the 3D plant content, ADR 0080, ships a Linden plant's species texture from it).</summary>
    internal Texture Texture => _texture;

    /// <param name="hardCutoff">A sampled alpha (after the face colour's alpha) at or above this is 255 and below it is 0; null leaves the alpha as sampled.</param>
    internal FaceTextureSampler(Texture texture, Primitive.TextureEntryFace face, byte? hardCutoff = null) {
        _hardCutoff = hardCutoff;
        _texture = texture;
        _tint = face.RGBA;
        _repeatU = face.RepeatU; _repeatV = face.RepeatV;
        _offsetU = face.OffsetU; _offsetV = face.OffsetV;
        _cos = Math.Cos(face.Rotation); _sin = Math.Sin(face.Rotation);
        _planar = face.TexMapType == MappingType.Planar;
        // A rounded 1x1 mean or original opaque share cannot establish absence
        // of visible samples. Check every retained alpha after face multiplication.
        IsInvisible = true;
        foreach (var level in texture.Levels)
            for (int offset = 3; offset < level.Pixels.Length; offset += 4)
                if (CutAlpha((byte)(_tint.A * level.Pixels[offset])) > SurfaceRasterizer.InvisibleAlpha) {
                    IsInvisible = false;
                    return;
                }
    }

    private byte CutAlpha(byte alpha) => _hardCutoff is byte cutoff ? (alpha >= cutoff ? (byte)255 : (byte)0) : alpha;

    internal TextureCoordinate Transform(MeshVertex vertex, Vector3 scale) {
        double u = vertex.UV.X, v = vertex.UV.Y;
        if (_planar) {
            // Pinned viewer llface.cpp planarProjection: local unit normal,
            // scale applied to local position before projection. Viewer T is
            // bottom-origin; convert exactly once to our image-row V here.
            var n = vertex.Normal;
            var binormal = Math.Abs(n.X) >= .5f ? new Vector3(0, n.X < 0 ? -1 : 1, 0)
                : new Vector3(n.Y > 0 ? -1 : 1, 0, 0);
            var tangent = Vector3.Cross(binormal, n);
            double x = (double)vertex.Position.X * scale.X, y = (double)vertex.Position.Y * scale.Y,
                z = (double)vertex.Position.Z * scale.Z;
            u = .5 + 2 * (binormal.X*x + binormal.Y*y + binormal.Z*z);
            v = .5 + 2 * (tangent.X*x + tangent.Y*y + tangent.Z*z);
        }
        // Conjugate the viewer's bottom-origin centered transform by V -> 1-V:
        // image U'=repeatU*(cos*dU-sin*dV)+offsetU+.5
        // image V'=repeatV*(sin*dU+cos*dV)-offsetV+.5.
        double du = u - .5, dv = v - .5;
        return new TextureCoordinate((_cos*du - _sin*dv)*_repeatU + _offsetU + .5,
            (_sin*du + _cos*dv)*_repeatV - _offsetV + .5);
    }

    internal TextureMip SelectLevel(double duDx, double duDy, double dvDx, double dvDy) {
        // Use the largest singular value in texels per output pixel. This is
        // conservative for oblique/anisotropic repeats, including centered rotation.
        for (int i = _texture.Levels.Length - 1; i > 0; --i) {
            var level = _texture.Levels[i];
            double a = level.Width * duDx, b = level.Width * duDy;
            double c = level.Height * dvDx, d = level.Height * dvDy;
            double first = a*a + c*c, second = b*b + d*d, cross = a*b + c*d;
            double discriminant = Math.Sqrt((first-second)*(first-second) + 4*cross*cross);
            double largest = (first + second + discriminant) * .5;
            if (double.IsFinite(largest) && largest <= 1.000000000001) return level;
        }
        return _texture.Levels[0];
    }

    internal SKColor Sample(TextureMip level, double u, double v) {
        // Nonfinite interpolants have uncertain visibility and contribute nothing.
        if (!double.IsFinite(u) || !double.IsFinite(v)) return default;
        int x = WrappedIndex(u, level.Width);
        int y = WrappedIndex(v, level.Height);
        int offset = (y*level.Width + x)*4;
        var pixels = level.Pixels;
        return new SKColor((byte)((int)(_tint.R*255f)*pixels[offset]/255),
            (byte)((int)(_tint.G*255f)*pixels[offset+1]/255),
            (byte)((int)(_tint.B*255f)*pixels[offset+2]/255), CutAlpha((byte)(_tint.A*pixels[offset+3])));
    }

    private static int WrappedIndex(double coordinate, int size) {
        if (size == 1) return 0;
        // For values immediately below zero, coordinate-floor(coordinate) can
        // round to exactly one. Preserve that side of the seam as the last
        // texel, while exact integer coordinates wrap to the first texel.
        int index = (int)Math.Floor((coordinate - Math.Floor(coordinate)) * size);
        return Math.Clamp(index, 0, size - 1);
    }
}
