using System;
using Anaximander.Eep;
using Anaximander.Geometry;
using LibreMetaverse;
using SkiaSharp;

namespace Anaximander;

// Two doubles on purpose: the 3D bake's source triangle holds three of them and its memory budget is counted in them.
internal readonly record struct TextureCoordinate(double U, double V) {
    internal bool IsFinite => double.IsFinite(U) && double.IsFinite(V);
}

/// <summary>Immutable face state; geometry UVs and decoded image rows both have V downwards.</summary>
internal sealed class FaceTextureSampler {
    // The texture, the sharp rule and a PBR face's shading are changed only on a new copy (Sharpened).
    private Texture _texture;
    private bool _sharp;
    private readonly Color4 _tint;
    private readonly double _repeatU, _repeatV, _offsetU, _offsetV, _cos, _sin;
    private readonly bool _planar;
    // Plants only (ADR 0039, refinement of 0030/0035): when set, the alpha sampled at the mip level in use is cut at this value, so a mask face is
    // fully opaque or fully clear at every scale. Null for every other face, whose sampled alpha is used as it is.
    private readonly byte? _hardCutoff;
    internal bool IsInvisible { get; }
    /// <summary>The decoded texture the face samples (the 3D plant content, ADR 0080, ships a Linden plant's species texture from it).</summary>
    internal Texture Texture => _texture;
    // PBR faces only (ADR 0083): the face's draw-ready material and its base colour per texel byte, or null for a legacy face.
    private readonly PbrFaceMaterial _pbr;
    private readonly byte[] _pbrRed, _pbrGreen, _pbrBlue;
    /// <summary>The per-face part of a PBR fragment's material sample (the light stage's side table), or null for a legacy face.</summary>
    internal PbrFaceShading Pbr => _pbrShading;
    private PbrFaceShading _pbrShading;
    /// <summary>The stored picture <see cref="Texture"/> was made from, so that a finer chain of it can be asked for (ADR 0093); null for a built-in one.</summary>
    internal TextureSource? Source { get; init; }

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

    /// <summary>
    /// A PBR face (ADR 0083). Nothing of the texture entry is read but its texture generation (default or
    /// planar): the colour, alpha, repeats, offsets and rotation are the viewer's to ignore. <paramref name="texture"/> is the base colour chain
    /// of the material's alpha mode: alpha-ignored (kind 5) for <c>OPAQUE</c>, the mask variant at <see cref="PbrFaceMaterial.Threshold"/>
    /// (kind 4) for <c>MASK</c>, the alpha-weighted chain (kind 1) for <c>BLEND</c>, or one white texel for no texture. A texel's colour is
    /// <c>linear_to_srgb(srgb_to_linear(texel) * factor)</c> as a byte, which the light stage reads back as the linear base colour (within half
    /// a step of the 8-bit sRGB fragment). Its alpha: 255 (<c>OPAQUE</c>, the texture's alpha ignored entirely), the variant's passing share
    /// (<c>MASK</c>, ADR 0030's source-texel coverage with the factor's alpha folded into the threshold) or <c>texel alpha * factor alpha</c>
    /// rounded (<c>BLEND</c>).
    /// </summary>
    /// <param name="data">The face's decoded data textures, or null when it names none.</param>
    internal FaceTextureSampler(Texture texture, PbrFaceMaterial pbr, bool planar, PbrDataSampler data = null) {
        ArgumentNullException.ThrowIfNull(texture); ArgumentNullException.ThrowIfNull(pbr);
        _texture = texture; _pbr = pbr; _planar = planar;
        _pbrShading = data == null ? pbr.Shading : pbr.Shading with { Data = data };
        var transform = pbr.BaseTransform;
        _repeatU = transform.ScaleX; _repeatV = transform.ScaleY; _offsetU = transform.OffsetX; _offsetV = transform.OffsetY;
        _cos = Math.Cos(transform.Rotation); _sin = Math.Sin(transform.Rotation);
        _pbrRed = BaseColorTable(pbr.FactorRed); _pbrGreen = BaseColorTable(pbr.FactorGreen); _pbrBlue = BaseColorTable(pbr.FactorBlue);
        IsInvisible = true;
        // The data textures' coordinates start from the face's native coordinate, which a base transform that collapses an axis (scale 0) cannot give
        // back (see NativeOf); such a face is not drawn, as an uncertain one is not (a degenerate case no real material has).
        if (data != null && !(Math.Abs(transform.ScaleX) > 1e-9 && Math.Abs(transform.ScaleY) > 1e-9)) return;
        foreach (var level in texture.Levels)
            for (int offset = 3; offset < level.Pixels.Length; offset += 4)
                if (PbrAlpha(level.Pixels[offset]) > SurfaceRasterizer.InvisibleAlpha) {
                    IsInvisible = false;
                    return;
                }
    }

    /// <summary>
    /// The face's native texture coordinate (default or planar mapping, before any transform) of a coordinate <see cref="Transform"/> made, for a PBR
    /// face: the base colour's <c>KHR_texture_transform</c> undone. The data textures apply their own transform to the native coordinate.
    /// Exact to rounding because the constructor refuses a face whose base scale is zero on an axis.
    /// </summary>
    internal TextureCoordinate NativeOf(TextureCoordinate transformed) {
        double du = transformed.U - _offsetU, dv = transformed.V - _offsetV;
        double su = _cos * du - _sin * dv, sv = _sin * du + _cos * dv;
        return new TextureCoordinate(su / _repeatU, sv / _repeatV);
    }

    /// <summary>
    /// The same face read at a cell size (ADR 0093): each cell takes the mean of the picture over it (<see cref="TextureFootprint"/>), from
    /// <paramref name="texture"/>, which may hold finer levels of the same picture. A face with data textures takes <paramref name="data"/> for them.
    /// </summary>
    internal FaceTextureSampler Sharpened(Texture texture, PbrDataSampler data) {
        var copy = (FaceTextureSampler)MemberwiseClone();
        copy._texture = texture; copy._sharp = true;
        if (data != null) copy._pbrShading = _pbrShading with { Data = data };
        return copy;
    }

    private static readonly double[] SrgbToLinear = BuildSrgbToLinear();

    private static double[] BuildSrgbToLinear() {
        var table = new double[256];
        for (int i = 0; i < 256; ++i) table[i] = WaterFog.SrgbToLinear(i / 255d);
        return table;
    }

    /// <summary>The base colour byte of every texel byte for one factor byte: <c>linear_to_srgb(srgb_to_linear(texel) * factor / 255)</c>, rounded.</summary>
    private static byte[] BaseColorTable(byte factor) {
        var table = new byte[256];
        for (int i = 0; i < 256; ++i) table[i] = DisplayTransform.ToByte(WaterFog.LinearToSrgb(Math.Clamp(SrgbToLinear[i] * (factor / 255d), 0, 1)));
        return table;
    }

    private byte PbrAlpha(byte texel) => _pbr.AlphaMode switch {
        PbrMaterialValues.AlphaOpaque => 255,
        PbrMaterialValues.AlphaMask => texel,
        _ => (byte)((texel * _pbr.FactorAlpha + 127) / 255),
    };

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
        if (_pbr != null) {
            // KHR_texture_transform (class1/deferred/textureUtilV.glsl 35-79): the viewer flips V, applies offset * rotation * scale (GLSL's
            // column-major rotation, [cos sin; -sin cos] as rows) and flips V back. Its flip is our image-row conversion (imageRowV = 1 - nativeV),
            // so in image-row coordinates the transform applies as it is and the conversion stays the single place V is flipped.
            double su = u * _repeatU, sv = v * _repeatV;
            return new TextureCoordinate(_cos * su + _sin * sv + _offsetU, -_sin * su + _cos * sv + _offsetV);
        }
        // Conjugate the viewer's bottom-origin centered transform by V -> 1-V:
        // image U'=repeatU*(cos*dU-sin*dV)+offsetU+.5
        // image V'=repeatV*(sin*dU+cos*dV)-offsetV+.5.
        double du = u - .5, dv = v - .5;
        return new TextureCoordinate((_cos*du - _sin*dv)*_repeatU + _offsetU + .5,
            (_sin*du + _cos*dv)*_repeatV - _offsetV + .5);
    }

    internal TextureMip SelectLevel(double duDx, double duDy, double dvDx, double dvDy) {
        if (_sharp) return TextureFootprint.Select(_texture.Levels, duDx, duDy, dvDx, dvDy);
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
        byte r, g, b, a;
        if (level.Footprint is { } footprint) (r, g, b, a) = footprint.Average(level, u, v);
        else {
            int offset = TextureFootprint.Offset(level, u, v);
            var pixels = level.Pixels;
            (r, g, b, a) = (pixels[offset], pixels[offset+1], pixels[offset+2], pixels[offset+3]);
        }
        if (_pbr != null) return new SKColor(_pbrRed[r], _pbrGreen[g], _pbrBlue[b], PbrAlpha(a));
        return new SKColor((byte)((int)(_tint.R*255f)*r/255), (byte)((int)(_tint.G*255f)*g/255),
            (byte)((int)(_tint.B*255f)*b/255), CutAlpha((byte)(_tint.A*a)));
    }
}
