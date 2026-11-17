using System.Data;

namespace DataReader {
    /// <summary>Immutable, packed protocol shape values, before viewer unit conversion.</summary>
    public sealed record PrimShape {
        public byte PCode { get; init; }
        public byte PathCurve { get; init; }
        public ushort PathBegin { get; init; }
        public ushort PathEnd { get; init; }
        public byte PathScaleX { get; init; }
        public byte PathScaleY { get; init; }
        // Shear uses an unsigned storage byte interpreted as signed by the protocol.
        public byte PathShearX { get; init; }
        public byte PathShearY { get; init; }
        public sbyte PathSkew { get; init; }
        public sbyte PathRadiusOffset { get; init; }
        public byte PathRevolutions { get; init; }
        public sbyte PathTaperX { get; init; }
        public sbyte PathTaperY { get; init; }
        public sbyte PathTwist { get; init; }
        public sbyte PathTwistBegin { get; init; }
        public byte ProfileCurve { get; init; }
        public ushort ProfileBegin { get; init; }
        public ushort ProfileEnd { get; init; }
        public ushort ProfileHollow { get; init; }

        public static PrimShape Box { get; } = new() {
            PCode = 9, PathCurve = 16, ProfileCurve = 1, PathScaleX = 100, PathScaleY = 100
        };

        internal static PrimShape FromRecord(IDataRecord record) {
            // Read errors (including a missing column) propagate. Invalid persisted shape
            // values only omit this object's geometry; they must never invent a box.
            string[] names = { "PCode", "PathCurve", "PathBegin", "PathEnd", "PathScaleX", "PathScaleY",
                "PathShearX", "PathShearY", "PathSkew", "PathRadiusOffset", "PathRevolutions", "PathTaperX",
                "PathTaperY", "PathTwist", "PathTwistBegin", "ProfileCurve", "ProfileBegin", "ProfileEnd", "ProfileHollow" };
            var values = new long[names.Length];
            bool valid = true;
            for (int i = 0; i < names.Length; i++) {
                object raw = record[names[i]];
                bool signed = i is 8 or 9 or 11 or 12 or 13 or 14;
                long max = i is 2 or 3 or 16 or 17 or 18 ? ushort.MaxValue : signed ? sbyte.MaxValue : byte.MaxValue;
                long min = signed ? sbyte.MinValue : 0;
                long? number = raw switch {
                    sbyte n => n, byte n => n, short n => n, ushort n => n,
                    int n => n, uint n => n, long n => n,
                    ulong n when n <= long.MaxValue => (long)n, _ => null
                };
                if (!number.HasValue || number.Value < min || number.Value > max) valid = false;
                else values[i] = number.Value;
            }
            if (!valid) return null;
            return new PrimShape {
                PCode = (byte)values[0], PathCurve = (byte)values[1], PathBegin = (ushort)values[2], PathEnd = (ushort)values[3],
                PathScaleX = (byte)values[4], PathScaleY = (byte)values[5], PathShearX = (byte)values[6], PathShearY = (byte)values[7],
                PathSkew = (sbyte)values[8], PathRadiusOffset = (sbyte)values[9], PathRevolutions = (byte)values[10],
                PathTaperX = (sbyte)values[11], PathTaperY = (sbyte)values[12], PathTwist = (sbyte)values[13], PathTwistBegin = (sbyte)values[14],
                ProfileCurve = (byte)values[15], ProfileBegin = (ushort)values[16], ProfileEnd = (ushort)values[17], ProfileHollow = (ushort)values[18]
            };
        }
    }
}
