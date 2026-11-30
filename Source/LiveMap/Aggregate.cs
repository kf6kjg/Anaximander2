using System;
using System.Collections.Generic;

namespace Anaximander.LiveMap
{
    /// <summary>Aggregate cell counts: four blocks in kind order, each n x n bytes, row-major from the south-west cell (protocol.md, "Aggregate cells").</summary>
    public static class AggregateCells
    {
        public static int N(uint cellM) => cellM == 16 || cellM == 32 || cellM == 64 ? (int)(256 / cellM) : 0;

        public static int ExpectedLength(uint cellM) => 4 * N(cellM) * N(cellM);

        /// <summary>
        /// Counts entities per cell and kind. Each entity is given as (kind, x, y) with its sampled region-local position;
        /// kinds outside <paramref name="kindsMask"/> count 0 and counts saturate at 255.
        /// </summary>
        public static byte[] Compute(uint cellM, uint kindsMask, IEnumerable<(uint Kind, float X, float Y)> entities)
        {
            int n = N(cellM);
            if (n == 0)
            {
                throw new ArgumentOutOfRangeException(nameof(cellM));
            }

            var counts = new int[4 * n * n];
            foreach (var (kind, x, y) in entities)
            {
                if (kind < 1 || kind > 4 || (kindsMask & EntityKind.Bit(kind)) == 0 || !Quantizer.IsReportable(x, y, 0))
                {
                    continue;
                }

                int i = (int)Math.Floor(x / cellM), j = (int)Math.Floor(y / cellM);
                counts[(int)(kind - 1) * n * n + j * n + i]++;
            }

            var b = new byte[counts.Length];
            for (int k = 0; k < b.Length; k++)
            {
                b[k] = (byte)Math.Min(255, counts[k]);
            }

            return b;
        }

        /// <summary>Whether every count of a kind outside the mask is zero (kinds not in Params.kinds count 0).</summary>
        public static bool DroppedKindsAreZero(byte[] aggregate, uint cellM, uint kindsMask)
        {
            int n = N(cellM);
            for (uint kind = 1; kind <= 4; kind++)
            {
                if ((kindsMask & EntityKind.Bit(kind)) != 0)
                {
                    continue;
                }

                for (int k = 0; k < n * n; k++)
                {
                    if (aggregate[(int)(kind - 1) * n * n + k] != 0)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        public static byte[] Block(byte[] aggregate, uint cellM, uint kind)
        {
            int n = N(cellM);
            var b = new byte[n * n];
            Array.Copy(aggregate, (int)(kind - 1) * n * n, b, 0, n * n);
            return b;
        }
    }
}
