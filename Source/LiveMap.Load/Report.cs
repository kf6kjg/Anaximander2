using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Anaximander.LiveMap.Load
{
    public static class Report
    {
        public static readonly string[] StandardMetrics =
        {
            "prod_active_mean", "prod_in_bps_per_region", "prod_fps_per_region", "sub_connected_mean", "relay_cpu_cores_mean", "relay_cpu_pct_of_pinned", "relay_rss_mb_max",
            "sub_bps_per_sub", "sub_msgs_ps", "lat_p50", "lat_p99", "step0_frac", "load_cpu_cores_mean", "other_cores_mean",
        };

        private static string Fmt(double v) => double.IsNaN(v) ? "n/a" : Math.Abs(v) >= 1000 ? v.ToString("0", CultureInfo.InvariantCulture) : Math.Abs(v) >= 10 ? v.ToString("0.#", CultureInfo.InvariantCulture) : v.ToString("0.##", CultureInfo.InvariantCulture);

        /// <summary>"median (min-max)" of a metric over the repetitions of a point.</summary>
        public static string Spread(IReadOnlyList<RunResult> reps, string metric)
        {
            var v = reps.Where(r => r.Metrics.TryGetValue(metric, out double d) && !double.IsNaN(d)).Select(r => r.Metrics[metric]).ToList();
            if (v.Count == 0) { return "n/a"; }
            if (v.Count == 1) { return Fmt(v[0]); }
            return $"{Fmt(Stats.Median(v))} ({Fmt(v.Min())}-{Fmt(v.Max())})";
        }

        public static string Markdown(string scenario, string description, IEnumerable<RunResult> results, IReadOnlyList<string> metrics = null)
        {
            metrics = metrics == null || metrics.Count == 0 ? StandardMetrics : metrics;
            var sb = new StringBuilder();
            sb.AppendLine($"### {scenario}");
            if (description.Length > 0) { sb.AppendLine().AppendLine(description); }
            sb.AppendLine();
            sb.AppendLine("| Point | Reps | " + string.Join(" | ", metrics) + " |");
            sb.AppendLine("| --- | ---: | " + string.Join(" | ", metrics.Select(_ => "---:")) + " |");
            foreach (var g in results.Where(r => !r.Tainted).GroupBy(r => r.Point))
            {
                var reps = g.ToList();
                sb.AppendLine($"| {(g.Key.Length == 0 ? "-" : g.Key)} | {reps.Count} | " + string.Join(" | ", metrics.Select(m => Spread(reps, m))) + " |");
            }

            int dropped = results.Count(r => r.Tainted);
            if (dropped > 0) { sb.AppendLine().AppendLine($"{dropped} run(s) discarded as tainted (see the result files)."); }
            return sb.ToString();
        }

        public static string Csv(IEnumerable<RunResult> results)
        {
            var list = results.ToList();
            var cols = list.SelectMany(r => r.Metrics.Keys).Distinct().OrderBy(k => k, StringComparer.Ordinal).ToList();
            var sb = new StringBuilder("scenario,point,rep,attempt,tainted," + string.Join(",", cols) + "\n");
            foreach (var r in list)
            {
                sb.AppendLine($"{r.Scenario},\"{r.Point}\",{r.Rep},{r.Attempt},{(r.Tainted ? 1 : 0)}," + string.Join(",", cols.Select(c => r.Metrics.TryGetValue(c, out double v) ? v.ToString("0.###", CultureInfo.InvariantCulture) : "")));
            }

            return sb.ToString();
        }

        /// <summary>Reads every repetition file below a results directory (the last attempt of each repetition that was not tainted).</summary>
        public static List<RunResult> ReadAll(string dir)
        {
            var list = new List<RunResult>();
            foreach (string f in Directory.EnumerateFiles(dir, "rep*.json", SearchOption.AllDirectories))
            {
                try { list.Add(JsonSerializer.Deserialize<RunResult>(File.ReadAllText(f), ScenarioIo.Json)); } catch (Exception) { }
            }

            return list;
        }
    }
}
