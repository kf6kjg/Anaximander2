using System;

namespace Anaximander.LiveMap.Visibility
{
    /// <summary>The texture entry framing check of visibility.md: a prim whose entry fails it has no visible face.</summary>
    public static class TextureEntryFraming
    {
        private static readonly int[] Widths = { 16, 4, 4, 4, 2, 2, 2, 1, 1, 1 };
        private const int Glow = 9;
        private const int MaterialWidth = 16;
        private const ulong MaskLimit = 1UL << 45;

        public static bool IsValid(byte[] te) => Check(te) == null;

        /// <summary>Returns null when the framing is valid, otherwise a short description of the first problem.</summary>
        public static string Check(byte[] te)
        {
            if (te == null)
            {
                return "no entry";
            }

            int pos = 0;
            for (int field = 0; field < Widths.Length; field++)
            {
                var r = ReadField(te, ref pos, Widths[field], mayEndUnterminated: field == Glow);
                if (r != null)
                {
                    return r;
                }
            }

            if (pos == te.Length)
            {
                return null; // glow ended the entry
            }

            // Optional legacy material, then optional render material; nothing may follow the render material.
            var legacy = ReadField(te, ref pos, MaterialWidth, mayEndUnterminated: true);
            if (legacy != null)
            {
                return legacy;
            }

            if (pos == te.Length)
            {
                return null;
            }

            var render = ReadField(te, ref pos, MaterialWidth, mayEndUnterminated: true);
            if (render != null)
            {
                return render;
            }

            return pos == te.Length ? null : "bytes after the render material field";
        }

        /// <summary>Reads default value, overrides and terminator. When the data ends before a terminator that is acceptable only for the fields that may end the entry.</summary>
        private static string ReadField(byte[] te, ref int pos, int width, bool mayEndUnterminated)
        {
            if (pos + width > te.Length)
            {
                return "truncated default value";
            }

            pos += width;
            ulong seen = 0;
            while (true)
            {
                if (pos >= te.Length)
                {
                    return mayEndUnterminated ? null : "missing terminator";
                }

                if (te[pos] == 0)
                {
                    pos++;
                    return null;
                }

                if (te[pos] == 0x80)
                {
                    return "face mask with a leading zero group";
                }

                ulong mask = 0;
                while (true)
                {
                    if (pos >= te.Length)
                    {
                        return "truncated face mask";
                    }

                    byte b = te[pos++];
                    mask = (mask << 7) + (ulong)(b & 0x7f);
                    if (mask >= MaskLimit)
                    {
                        return "face mask beyond 45 faces";
                    }

                    if ((b & 0x80) == 0)
                    {
                        break;
                    }
                }

                if ((mask & seen) != 0)
                {
                    return "overlapping face masks";
                }

                seen |= mask;
                if (pos + width > te.Length)
                {
                    return "truncated override value";
                }

                pos += width;
            }
        }
    }
}
