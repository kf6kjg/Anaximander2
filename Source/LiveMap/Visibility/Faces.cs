using System;
using System.Collections.Generic;
using System.Linq;

namespace Anaximander.LiveMap.Visibility
{
    public static class InvisibleTextures
    {
        public static readonly Guid Blank = new Guid("5748decc-f629-461c-9a36-a35a221fe21f");
        public static readonly Guid[] Ids =
        {
            new Guid("e97cf410-8e61-7005-ec06-629eba4cd1fb"),
            new Guid("38b86f85-2575-52a9-a531-23108d8da837"),
            new Guid("3a367d1c-bef1-6d43-7595-e88c1e3aadb3"),
            new Guid("8dcd4a48-2d37-4909-9f78-f7a9eb4ef903"),
        };

        public static bool IsInvisible(Guid id) => Array.IndexOf(Ids, id) >= 0;
    }

    /// <summary>A texture's summary (visibility.md, "Texture summary"), from the full-resolution decode.</summary>
    public sealed class TextureSummary
    {
        public int MinAlpha { get; private set; }
        public int MaxAlpha { get; private set; }
        public int[] WeightedRgb { get; private set; }
        public int[] PlainRgb { get; private set; }

        public static readonly TextureSummary OpaqueWhite = FromTexels(new[] { (255, 255, 255, 255) });

        public static TextureSummary FromTexels(IReadOnlyList<(int R, int G, int B, int A)> texels)
        {
            if (texels.Count == 0)
            {
                throw new ArgumentException("a texture has at least one texel");
            }

            long sumA = 0;
            var sumCa = new long[3];
            var sumC = new long[3];
            int min = 255, max = 0;
            foreach (var (r, g, b, a) in texels)
            {
                min = Math.Min(min, a);
                max = Math.Max(max, a);
                sumA += a;
                var c = new[] { r, g, b };
                for (int i = 0; i < 3; i++)
                {
                    sumCa[i] += (long)c[i] * a;
                    sumC[i] += c[i];
                }
            }

            var w = new int[3];
            var p = new int[3];
            for (int i = 0; i < 3; i++)
            {
                w[i] = sumA == 0 ? 0 : (int)(sumCa[i] / sumA);
                p[i] = (int)(sumC[i] / texels.Count);
            }

            return new TextureSummary { MinAlpha = min, MaxAlpha = max, WeightedRgb = w, PlainRgb = p };
        }
    }

    public enum MaterialKind { None, Pbr, Missing, Malformed, Legacy }

    public sealed class FaceMaterial
    {
        public MaterialKind Kind { get; set; } = MaterialKind.None;
        public int Mode { get; set; }
        public int Cutoff { get; set; }
    }

    /// <summary>One face as the producer sees it. Either the stored bytes (<see cref="Alpha"/>, <see cref="Color"/>) or a float colour (<see cref="RgbaFloat"/>).</summary>
    public sealed class FaceInput
    {
        public Guid Texture { get; set; }
        public int Alpha { get; set; } = 255;
        public int[] Color { get; set; } = { 255, 255, 255 };
        public float[] RgbaFloat { get; set; }
        public bool Finite { get; set; } = true;
        public int Mapping { get; set; }
        public FaceMaterial Material { get; set; } = new FaceMaterial();
    }

    public sealed class FaceResult
    {
        public bool Counts { get; set; }
        public string Reason { get; set; }
        public bool RendererMayDraw { get; set; }
        public int[] Rgb { get; set; }
    }

    /// <summary>The per-face live visibility rules of visibility.md, "Faces".</summary>
    public static class FaceRules
    {
        /// <summary>The stored byte of a float channel A in [0, 1]: floor(A * 255) in single precision, as LibreMetaverse serializes it.</summary>
        public static int StoredByte(float v) => (int)(v * 255f);

        public static FaceResult Evaluate(FaceInput face, Func<Guid, TextureSummary> summaryOf)
        {
            int aF = face.Alpha;
            int[] cF = face.Color;
            if (face.RgbaFloat != null)
            {
                foreach (float c in face.RgbaFloat)
                {
                    if (float.IsNaN(c) || c < 0f || c > 1f)
                    {
                        return Fail("colour-out-of-range", false);
                    }
                }

                cF = new[] { StoredByte(face.RgbaFloat[0]), StoredByte(face.RgbaFloat[1]), StoredByte(face.RgbaFloat[2]) };
                aF = StoredByte(face.RgbaFloat[3]);
            }

            // 1-2
            if (face.Texture == Guid.Empty) { return Fail("no-texture", false); }
            if (InvisibleTextures.IsInvisible(face.Texture)) { return Fail("invisible-texture", false); }
            // 3
            if (aF < 2) { return Fail("transparent-face", false); }
            // 4
            if (!face.Finite) { return Fail("non-finite-mapping", false); }
            // 5
            if (face.Mapping != 0 && face.Mapping != 2) { return Fail("unsupported-mapping", false); }
            // 6
            bool mask = false;
            int threshold = 0;
            var m = face.Material;
            switch (m.Kind)
            {
                case MaterialKind.None:
                    break;
                case MaterialKind.Pbr:
                    return Fail("material-pbr", false);
                case MaterialKind.Malformed:
                    return Fail("material-malformed", false);
                case MaterialKind.Missing:
                    return Fail("material-missing", false);
                default:
                    if (m.Mode == 4) { return Fail("material-default-mode", false); }
                    if (m.Mode > 4 || m.Mode < 0) { return Fail("material-unknown-mode", false); }
                    if (m.Mode == 2 && aF == 255)
                    {
                        mask = true;
                        threshold = Math.Max(1, m.Cutoff);
                    }

                    break;
            }

            // 7
            var s = face.Texture == InvisibleTextures.Blank ? TextureSummary.OpaqueWhite : summaryOf(face.Texture);
            if (s == null) { return Fail("texture-uncertain", false); }

            // 8
            bool counts = mask ? s.MinAlpha >= threshold : aF * s.MinAlpha >= Constants.LiveAlphaProduct;
            if (!counts)
            {
                bool mayDraw = mask ? s.MaxAlpha >= threshold : aF * s.MaxAlpha >= 510;
                return Fail(mayDraw ? "below-live-threshold" : "transparent-texture", mayDraw);
            }

            var ct = mask ? s.PlainRgb : s.WeightedRgb;
            return new FaceResult
            {
                Counts = true,
                Reason = "visible",
                RendererMayDraw = true,
                Rgb = new[] { (cF[0] * ct[0] + 127) / 255, (cF[1] * ct[1] + 127) / 255, (cF[2] * ct[2] + 127) / 255 },
            };
        }

        private static FaceResult Fail(string reason, bool rendererMayDraw) => new FaceResult { Counts = false, Reason = reason, RendererMayDraw = rendererMayDraw };

        /// <summary>The colour of an object: the mean of its counted faces' colours, each weighted equally, as 0x01RRGGBB; 0 when no face counted.</summary>
        public static uint ObjectColour(IReadOnlyList<int[]> countedFaceRgb)
        {
            int n = countedFaceRgb.Count;
            if (n == 0)
            {
                return 0;
            }

            uint rgb = 0x01000000;
            for (int i = 0; i < 3; i++)
            {
                int sum = countedFaceRgb.Sum(c => c[i]);
                rgb |= (uint)((sum + n / 2) / n) << (16 - 8 * i);
            }

            return rgb;
        }
    }
}
