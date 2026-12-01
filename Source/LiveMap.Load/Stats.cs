using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Anaximander.LiveMap.Load
{
    /// <summary>
    /// A latency histogram safe for concurrent writers: 1 ms buckets below one second, 10 ms buckets from one second to about 41 s
    /// (anything beyond lands in the last bucket). Percentiles are bucket lower edges.
    /// </summary>
    public sealed class Histogram
    {
        public const int Buckets = 1000 + 4000;
        private readonly long[] _b = new long[Buckets];

        public static int BucketOf(long ms)
        {
            if (ms < 0) { ms = 0; }
            return ms < 1000 ? (int)ms : 1000 + (int)Math.Min((ms - 1000) / 10, Buckets - 1001);
        }

        public static long EdgeOf(int bucket) => bucket < 1000 ? bucket : 1000 + (long)(bucket - 1000) * 10;

        public void Add(long ms) => Interlocked.Increment(ref _b[BucketOf(ms)]);

        public long[] Snapshot()
        {
            var s = new long[Buckets];
            for (int i = 0; i < Buckets; i++) { s[i] = Interlocked.Read(ref _b[i]); }
            return s;
        }

        public static long[] Diff(long[] later, long[] earlier)
        {
            var d = new long[Buckets];
            for (int i = 0; i < Buckets; i++) { d[i] = later[i] - (earlier?[i] ?? 0); }
            return d;
        }

        public static long Count(long[] c) => c.Sum();

        /// <summary>The lower edge of the bucket holding the p-th percentile (0 to 100); -1 when empty.</summary>
        public static double Percentile(long[] counts, double p)
        {
            long total = Count(counts);
            if (total == 0) { return -1; }
            long rank = (long)Math.Ceiling(p / 100.0 * total);
            rank = Math.Max(1, Math.Min(total, rank));
            long seen = 0;
            for (int i = 0; i < counts.Length; i++)
            {
                seen += counts[i];
                if (seen >= rank) { return EdgeOf(i); }
            }

            return EdgeOf(counts.Length - 1);
        }

        public static double Max(long[] counts)
        {
            for (int i = counts.Length - 1; i >= 0; i--)
            {
                if (counts[i] > 0) { return EdgeOf(i); }
            }

            return -1;
        }
    }

    public static class Stats
    {
        public static double Median(IReadOnlyList<double> values)
        {
            var v = values.Where(x => !double.IsNaN(x)).OrderBy(x => x).ToList();
            if (v.Count == 0) { return double.NaN; }
            return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2;
        }

        public static double Percentile(IReadOnlyList<double> values, double p)
        {
            var v = values.Where(x => !double.IsNaN(x)).OrderBy(x => x).ToList();
            if (v.Count == 0) { return double.NaN; }
            double rank = p / 100.0 * (v.Count - 1);
            int lo = (int)Math.Floor(rank), hi = (int)Math.Ceiling(rank);
            return v[lo] + (v[hi] - v[lo]) * (rank - lo);
        }

        public static double Mean(IReadOnlyList<double> values) => values.Count == 0 ? double.NaN : values.Average();

        /// <summary>Least-squares slope of y over x (units of y per unit of x).</summary>
        public static double Slope(IReadOnlyList<double> x, IReadOnlyList<double> y)
        {
            int n = Math.Min(x.Count, y.Count);
            if (n < 2) { return double.NaN; }
            double mx = x.Take(n).Average(), my = y.Take(n).Average(), num = 0, den = 0;
            for (int i = 0; i < n; i++)
            {
                num += (x[i] - mx) * (y[i] - my);
                den += (x[i] - mx) * (x[i] - mx);
            }

            return den == 0 ? double.NaN : num / den;
        }
    }
}
