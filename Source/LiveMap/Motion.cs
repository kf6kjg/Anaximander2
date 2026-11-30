using System;
using System.Collections.Generic;

namespace Anaximander.LiveMap
{
    public static class Layout
    {
        public const uint Full = 1, Coarse = 2;
        public static int RecordSize(uint layout) => layout == Full ? 11 : layout == Coarse ? 7 : 0;
    }

    /// <summary>
    /// One decoded motion record (protocol.md, "Motion records"). Layout 1: index, x, y, z (u16), vx, vy, vz (i8).
    /// Layout 2: index, x, y, z (u8), vx, vy (i8); <see cref="Vz"/> is 0 and absent on the wire.
    /// </summary>
    public readonly struct MotionRecord : IEquatable<MotionRecord>
    {
        public MotionRecord(uint index, int x, int y, int z, int vx, int vy, int vz)
        {
            Index = index; X = x; Y = y; Z = z; Vx = vx; Vy = vy; Vz = vz;
        }

        public uint Index { get; }
        public int X { get; }
        public int Y { get; }
        public int Z { get; }
        public int Vx { get; }
        public int Vy { get; }
        public int Vz { get; }

        public MotionRecord WithIndex(uint index) => new MotionRecord(index, X, Y, Z, Vx, Vy, Vz);

        /// <summary>The record's fields in layout order, without the index.</summary>
        public int[] Fields(uint layout) => layout == Layout.Full ? new[] { X, Y, Z, Vx, Vy, Vz } : new[] { X, Y, Z, Vx, Vy };

        /// <summary>The same record with a given index and the fields of a layout (index first), as the vectors list them.</summary>
        public int[] FieldsWithIndex(uint layout)
        {
            var f = Fields(layout);
            var r = new int[f.Length + 1];
            r[0] = (int)Index;
            Array.Copy(f, 0, r, 1, f.Length);
            return r;
        }

        public static MotionRecord FromFields(uint index, IReadOnlyList<int> fields, uint layout) => layout == Layout.Full
            ? new MotionRecord(index, fields[0], fields[1], fields[2], fields[3], fields[4], fields[5])
            : new MotionRecord(index, fields[0], fields[1], fields[2], fields[3], fields[4], 0);

        public bool Equals(MotionRecord o) => Index == o.Index && SameMotion(o);
        public bool SameMotion(MotionRecord o) => X == o.X && Y == o.Y && Z == o.Z && Vx == o.Vx && Vy == o.Vy && Vz == o.Vz;
        public override bool Equals(object obj) => obj is MotionRecord r && Equals(r);
        public override int GetHashCode() => HashCode.Combine(Index, X, Y, Z, Vx, Vy, Vz);
        public override string ToString() => $"#{Index} ({X},{Y},{Z}) v({Vx},{Vy},{Vz})";
    }

    /// <summary>Reading and writing the fixed-width little-endian record blob of <see cref="Frame.Motion"/>.</summary>
    public static class MotionBlob
    {
        /// <summary>Number of records, or -1 when the length is not a multiple of the record size (or the layout is unknown).</summary>
        public static int Count(byte[] blob, uint layout)
        {
            int size = Layout.RecordSize(layout);
            if (size == 0)
            {
                return -1;
            }

            int len = blob?.Length ?? 0;
            return len % size == 0 ? len / size : -1;
        }

        public static List<MotionRecord> Read(byte[] blob, uint layout)
        {
            int n = Count(blob, layout);
            if (n < 0)
            {
                throw new ArgumentException("motion length is not a multiple of the record size");
            }

            var list = new List<MotionRecord>(n);
            for (int i = 0; i < n; i++)
            {
                int o = i * Layout.RecordSize(layout);
                uint index = (uint)(blob[o] | (blob[o + 1] << 8));
                if (layout == Layout.Full)
                {
                    list.Add(new MotionRecord(index, blob[o + 2] | (blob[o + 3] << 8), blob[o + 4] | (blob[o + 5] << 8),
                        blob[o + 6] | (blob[o + 7] << 8), (sbyte)blob[o + 8], (sbyte)blob[o + 9], (sbyte)blob[o + 10]));
                }
                else
                {
                    list.Add(new MotionRecord(index, blob[o + 2], blob[o + 3], blob[o + 4], (sbyte)blob[o + 5], (sbyte)blob[o + 6], 0));
                }
            }

            return list;
        }

        public static byte[] Write(IReadOnlyList<MotionRecord> records, uint layout)
        {
            int size = Layout.RecordSize(layout);
            if (records.Count == 0)
            {
                return null;
            }

            var b = new byte[records.Count * size];
            for (int i = 0; i < records.Count; i++)
            {
                var r = records[i];
                int o = i * size;
                b[o] = (byte)r.Index;
                b[o + 1] = (byte)(r.Index >> 8);
                if (layout == Layout.Full)
                {
                    b[o + 2] = (byte)r.X; b[o + 3] = (byte)(r.X >> 8);
                    b[o + 4] = (byte)r.Y; b[o + 5] = (byte)(r.Y >> 8);
                    b[o + 6] = (byte)r.Z; b[o + 7] = (byte)(r.Z >> 8);
                    b[o + 8] = (byte)(sbyte)r.Vx; b[o + 9] = (byte)(sbyte)r.Vy; b[o + 10] = (byte)(sbyte)r.Vz;
                }
                else
                {
                    b[o + 2] = (byte)r.X; b[o + 3] = (byte)r.Y; b[o + 4] = (byte)r.Z;
                    b[o + 5] = (byte)(sbyte)r.Vx; b[o + 6] = (byte)(sbyte)r.Vy;
                }
            }

            return b;
        }
    }

    /// <summary>Quantization of simulator floats to motion records and back (protocol.md, "Motion records").</summary>
    public static class Quantizer
    {
        /// <summary>Whether a position belongs to the region: finite and 0 &lt;= x, y &lt; 256 (z only has to be finite).</summary>
        public static bool IsReportable(float x, float y, float z) =>
            float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(z) && x >= 0 && x < 256 && y >= 0 && y < 256;

        /// <summary>
        /// Quantizes a float position and velocity. Returns false when the entity is not reported by this region. The inputs
        /// are widened to double first; positions use floor; avatars first have z replaced by the centre of its 4 m band.
        /// </summary>
        public static bool TryQuantize(uint layout, uint kind, float px, float py, float pz, float vx, float vy, float vz, uint index, out MotionRecord record)
        {
            record = default;
            if (!IsReportable(px, py, pz))
            {
                return false;
            }

            double x = px, y = py, z = pz;
            if (kind == EntityKind.Avatar)
            {
                z = Math.Floor(z / 4) * 4 + 2;
            }

            if (layout == Layout.Full)
            {
                int qx = (int)Math.Clamp(Math.Floor(x * 256), 0, 65535);
                int qy = (int)Math.Clamp(Math.Floor(y * 256), 0, 65535);
                int qz = (int)Math.Clamp(Math.Floor(z * 16), 0, 65535);
                record = new MotionRecord(index, qx, qy, qz, VelFull(vx), VelFull(vy), VelFull(vz));
                return true;
            }

            if (layout == Layout.Coarse)
            {
                int qx = (int)Math.Clamp(Math.Floor(x), 0, 255);
                int qy = (int)Math.Clamp(Math.Floor(y), 0, 255);
                int qz = (int)Math.Clamp(Math.Floor(z / 16), 0, 255);
                record = new MotionRecord(index, qx, qy, qz, VelCoarse(vx), VelCoarse(vy), 0);
                return true;
            }

            throw new ArgumentOutOfRangeException(nameof(layout));
        }

        private static int VelFull(float v) => float.IsFinite(v) ? (int)Math.Clamp(Math.Floor((double)v * 4 + 0.5), -128, 127) : 0;
        private static int VelCoarse(float v) => float.IsFinite(v) ? (int)Math.Clamp(Math.Floor((double)v + 0.5), -128, 127) : 0;

        /// <summary>The decoded position and velocity of a record: x, y, z in metres, then vx, vy, vz in m/s.</summary>
        public static double[] Dequantize(uint layout, MotionRecord r) => layout == Layout.Full
            ? new[] { (r.X + 0.5) / 256, (r.Y + 0.5) / 256, (r.Z + 0.5) / 16, r.Vx / 4.0, r.Vy / 4.0, r.Vz / 4.0 }
            : new[] { r.X + 0.5, r.Y + 0.5, r.Z * 16.0 + 8, (double)r.Vx, r.Vy, 0.0 };

        /// <summary>
        /// The relay's derivation of a coarse record from a full one (protocol.md, Relay derivations): x, y, z = q &gt;&gt; 8,
        /// v = clamp(floor((q + 2) / 4), -128, 127), vz dropped.
        /// </summary>
        public static MotionRecord Coarsen(MotionRecord full) => new MotionRecord(full.Index, full.X >> 8, full.Y >> 8, full.Z >> 8,
            Math.Clamp((full.Vx + 2) >> 2, -128, 127), Math.Clamp((full.Vy + 2) >> 2, -128, 127), 0);
    }
}
