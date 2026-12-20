using System;
using System.Collections.Generic;

namespace Anaximander.LiveMap
{
    /// <summary>
    /// A root orientation in the 24-bit "smallest three" form of protocol.md, "Orientation records": a unit quaternion (x, y, z, w) whose
    /// largest component is dropped (and made nonnegative by the canonical sign), the other three kept as 7-bit signed steps.
    /// Bits 0-1: index of the dropped component (0 x, 1 y, 2 z, 3 w); bits 2-8, 9-15 and 16-22: the three kept components in
    /// ascending component order, each q + 63 (q from -63 to 63, steps of 1 / (63 sqrt 2)); bit 23 is reserved and zero.
    /// </summary>
    public static class Orientation
    {
        /// <summary>The identity rotation's code: dropped w (index 3), kept components all zero (q = 0, stored 63).</summary>
        public const uint Identity = 3u | (63u << 2) | (63u << 9) | (63u << 16);

        /// <summary>Largest value a kept component stores (q = 63), and the scale: q = round(c * 63 sqrt 2).</summary>
        private const int Steps = 63;
        private static readonly double Scale = Steps * Math.Sqrt(2);

        /// <summary>Whether a 24-bit value is a code a sender may produce: bit 23 clear and no kept component stored as 127.</summary>
        public static bool IsValid(uint code) =>
            code <= 0x7FFFFF && ((code >> 2) & 0x7F) <= 2 * Steps && ((code >> 9) & 0x7F) <= 2 * Steps && ((code >> 16) & 0x7F) <= 2 * Steps;

        /// <summary>
        /// Quantizes a rotation. Components are widened to double. A non-finite component or a length below 1e-6 gives the identity;
        /// otherwise the quaternion is normalized, then the largest component (the lowest index on a tie) is dropped and made
        /// nonnegative by negating the whole quaternion when it is negative.
        /// </summary>
        public static uint Encode(float x, float y, float z, float w)
        {
            double[] c = { x, y, z, w };
            double sq = 0;
            foreach (double v in c)
            {
                if (!double.IsFinite(v)) { return Identity; }
                sq += v * v;
            }

            if (!(sq >= 1e-12) || !double.IsFinite(sq)) { return Identity; }

            double inv = 1 / Math.Sqrt(sq);
            int largest = 0;
            for (int i = 0; i < 4; i++)
            {
                c[i] *= inv;
                if (Math.Abs(c[i]) > Math.Abs(c[largest])) { largest = i; }
            }

            double sign = c[largest] < 0 ? -1 : 1;
            uint code = (uint)largest;
            int shift = 2;
            for (int i = 0; i < 4; i++)
            {
                if (i == largest) { continue; }
                int q = (int)Math.Clamp(Math.Floor(sign * c[i] * Scale + 0.5), -Steps, Steps);
                code |= (uint)(q + Steps) << shift;
                shift += 7;
            }

            return code;
        }

        /// <summary>The rotation a valid code stands for, as a unit quaternion (x, y, z, w) with the dropped component nonnegative. Throws for an invalid code.</summary>
        public static (double X, double Y, double Z, double W) Decode(uint code)
        {
            if (!IsValid(code)) { throw new ArgumentOutOfRangeException(nameof(code)); }
            int largest = (int)(code & 3);
            var c = new double[4];
            double sum = 0;
            int shift = 2;
            for (int i = 0; i < 4; i++)
            {
                if (i == largest) { continue; }
                int q = (int)((code >> shift) & 0x7F) - Steps;
                c[i] = q / Scale;
                sum += c[i] * c[i];
                shift += 7;
            }

            c[largest] = Math.Sqrt(Math.Max(0, 1 - sum));
            double len = Math.Sqrt(sum + c[largest] * c[largest]);
            return (c[0] / len, c[1] / len, c[2] / len, c[3] / len);
        }

        /// <summary>The angle in radians between two rotations (the shorter way: q and -q are one rotation).</summary>
        public static double AngleBetween((double X, double Y, double Z, double W) a, (double X, double Y, double Z, double W) b)
        {
            double dot = Math.Abs(a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W);
            return 2 * Math.Acos(Math.Min(1, dot));
        }

        /// <summary>
        /// The heading a top-down map needs: the angle, clockwise seen from above (from north), by which the root's frame at rest (+X east, +Y north)
        /// has turned about the vertical. It is the horizontal direction of the rotated +X axis (a vehicle's front), or of the rotated +Y axis when
        /// +X points within about 6 degrees of straight up or down. Returns turns in [0, 1).
        /// </summary>
        public static double HeadingTurns((double X, double Y, double Z, double W) q)
        {
            double ax = 1 - 2 * (q.Y * q.Y + q.Z * q.Z), ay = 2 * (q.X * q.Y + q.W * q.Z);
            double counterclockwise;
            if (Math.Sqrt(ax * ax + ay * ay) >= 0.1)
            {
                counterclockwise = Math.Atan2(ay, ax);
            }
            else
            {
                double bx = 2 * (q.X * q.Y - q.W * q.Z), by = 1 - 2 * (q.X * q.X + q.Z * q.Z);
                counterclockwise = Math.Atan2(by, bx) - Math.PI / 2;
            }

            double turns = -counterclockwise / (2 * Math.PI);
            return turns - Math.Floor(turns);
        }
    }

    /// <summary>One decoded orientation record: an entity's index and its 24-bit orientation code.</summary>
    public readonly struct OrientationRecord : IEquatable<OrientationRecord>
    {
        public OrientationRecord(uint index, uint code) { Index = index; Code = code; }
        public uint Index { get; }
        public uint Code { get; }
        public bool Equals(OrientationRecord o) => Index == o.Index && Code == o.Code;
        public override bool Equals(object obj) => obj is OrientationRecord r && Equals(r);
        public override int GetHashCode() => HashCode.Combine(Index, Code);
        public override string ToString() => $"#{Index} q{Code:X6}";
    }

    /// <summary>Reading and writing the fixed-width little-endian record blob of <see cref="Frame.Orientation"/>: index u16, code u24 (5 bytes).</summary>
    public static class OrientationBlob
    {
        public const int RecordSize = 5;

        /// <summary>Number of records, or -1 when the length is not a multiple of the record size.</summary>
        public static int Count(byte[] blob)
        {
            int len = blob?.Length ?? 0;
            return len % RecordSize == 0 ? len / RecordSize : -1;
        }

        public static List<OrientationRecord> Read(byte[] blob)
        {
            int n = Count(blob);
            if (n < 0) { throw new ArgumentException("orientation length is not a multiple of the record size"); }
            var list = new List<OrientationRecord>(n);
            for (int i = 0; i < n; i++)
            {
                int o = i * RecordSize;
                list.Add(new OrientationRecord((uint)(blob[o] | (blob[o + 1] << 8)), (uint)(blob[o + 2] | (blob[o + 3] << 8) | (blob[o + 4] << 16))));
            }

            return list;
        }

        public static byte[] Write(IReadOnlyList<OrientationRecord> records)
        {
            if (records.Count == 0) { return null; }
            var b = new byte[records.Count * RecordSize];
            for (int i = 0; i < records.Count; i++)
            {
                int o = i * RecordSize;
                var r = records[i];
                b[o] = (byte)r.Index; b[o + 1] = (byte)(r.Index >> 8);
                b[o + 2] = (byte)r.Code; b[o + 3] = (byte)(r.Code >> 8); b[o + 4] = (byte)(r.Code >> 16);
            }

            return b;
        }
    }
}
