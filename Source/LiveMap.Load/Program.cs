using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;

namespace Anaximander.LiveMap.Load
{
    public static class Program
    {
        private const string Usage = @"LiveMap.Load: load harness for the live map relay (docs/live-map-load.md)

  run      --relay-dll PATH [--scenarios default|FILE] [--only NAME,NAME] [--out DIR] [--reps N] [--scale X] [--relay-cpus LIST] [--self-cpus LIST]
           Launch the published relay as a process and run the scenarios against it with stand-in producers and subscriber clients.
  offline  [--entities 25,100,500,1000] [--steps 0,1,2,3,4,5,6,7,8] [--seconds 60] [--reps 3] [--moving 1.0] [--out DIR]
           Bytes on the wire and protocol CPU per frame at each ladder step, without a relay.
  list     [--scenarios default|FILE]         List scenarios and their sweep points.
  report   --in DIR                           Rebuild the summaries from the result files in DIR.
  describe                                    Print what is known about this host.
";

        public static async Task<int> Main(string[] args)
        {
            if (args.Length == 0 || args[0] is "-h" or "--help") { Console.Out.Write(Usage); return args.Length == 0 ? 2 : 0; }
            var opt = Options(args.Skip(1).ToArray());
            try
            {
                switch (args[0])
                {
                    case "run":
                        {
                            int? pinned = Repin(args, opt);
                            if (pinned != null) { return pinned.Value; }
                            return await RunAsync(opt);
                        }

                    case "offline": return Offline(opt);
                    case "list": return List(opt);
                    case "report": return ReportCmd(opt);
                    case "describe": Console.WriteLine(JsonSerializer.Serialize(Host.Describe(), ScenarioIo.Json)); return 0;
                    default: Console.Error.Write(Usage); return 2;
                }
            }
            catch (ArgumentException e)
            {
                Console.Error.WriteLine(e.Message);
                return 2;
            }
        }

        private static Dictionary<string, string> Options(string[] a)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < a.Length; i++)
            {
                if (!a[i].StartsWith("--", StringComparison.Ordinal)) { throw new ArgumentException("unexpected argument " + a[i]); }
                d[a[i].Substring(2)] = i + 1 < a.Length && !a[i + 1].StartsWith("--", StringComparison.Ordinal) ? a[++i] : "true";
            }

            return d;
        }

        /// <summary>With --self-cpus, run this process again under taskset so every thread of the load generator stays on those CPUs.</summary>
        private static int? Repin(string[] args, Dictionary<string, string> opt)
        {
            if (!opt.TryGetValue("self-cpus", out string cpus) || Environment.GetEnvironmentVariable("LIVEMAP_LOAD_PINNED") == "1") { return null; }
            var psi = new ProcessStartInfo("taskset") { UseShellExecute = false };
            psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(cpus);
            psi.ArgumentList.Add(Environment.ProcessPath);
            psi.ArgumentList.Add(Assembly.GetEntryAssembly().Location);
            foreach (string a in args) { psi.ArgumentList.Add(a); }
            psi.Environment["LIVEMAP_LOAD_PINNED"] = "1";
            using var p = Process.Start(psi);
            p.WaitForExit();
            return p.ExitCode;
        }

        private static string ScenarioPath(Dictionary<string, string> opt)
        {
            string s = opt.GetValueOrDefault("scenarios", "default");
            return s == "default" ? Path.Combine(AppContext.BaseDirectory, "scenarios", "default.json") : s;
        }

        private static int List(Dictionary<string, string> opt)
        {
            foreach (var sc in ScenarioIo.Load(ScenarioPath(opt)))
            {
                var points = ScenarioIo.Expand(sc);
                Console.WriteLine($"{sc.Name}: {points.Count} point(s) x {sc.Reps} rep(s), {sc.WarmupSec}+{sc.DurationSec} s each  {sc.Description}");
                foreach (var (_, label) in points.Where(p => p.Point.Length > 0)) { Console.WriteLine("    " + label); }
            }

            return 0;
        }

        private static int Offline(Dictionary<string, string> opt)
        {
            var entities = opt.GetValueOrDefault("entities", "25,100,500,1000").Split(',').Select(int.Parse).ToList();
            var steps = opt.GetValueOrDefault("steps", "0,1,2,3,4,5,6,7,8").Split(',').Select(int.Parse).ToList();
            int seconds = int.Parse(opt.GetValueOrDefault("seconds", "60")), reps = int.Parse(opt.GetValueOrDefault("reps", "3"));
            double moving = double.Parse(opt.GetValueOrDefault("moving", "1.0"), System.Globalization.CultureInfo.InvariantCulture);
            string outDir = opt.GetValueOrDefault("out", "artifacts/live-map-load/results/offline");
            Directory.CreateDirectory(outDir);
            Console.WriteLine("host before: " + Host.SnapshotAsync().GetAwaiter().GetResult());
            var cells = OfflineBench.Run(entities, steps, seconds, reps, moving, Console.WriteLine);
            Console.WriteLine("host after: " + Host.SnapshotAsync().GetAwaiter().GetResult());
            File.WriteAllText(Path.Combine(outDir, "offline.csv"), OfflineBench.Csv(cells));
            string md = OfflineBench.Markdown(cells);
            File.WriteAllText(Path.Combine(outDir, "offline.md"), md);
            Console.WriteLine(md);
            return 0;
        }

        private static int ReportCmd(Dictionary<string, string> opt)
        {
            string dir = opt.GetValueOrDefault("in", "artifacts/live-map-load/results");
            var all = Report.ReadAll(dir);
            WriteSummaries(dir, all, ScenarioIo.Load(Path.Combine(AppContext.BaseDirectory, "scenarios", "default.json")));
            return 0;
        }

        private static void WriteSummaries(string dir, List<RunResult> all, List<Scenario> defs)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var g in all.GroupBy(r => r.Scenario).OrderBy(g => g.Key))
            {
                var def = defs.FirstOrDefault(d => d.Name == g.Key);
                string md = Report.Markdown(g.Key, def?.Description ?? "", g.OrderBy(r => r.Point).ThenBy(r => r.Rep), def?.Report);
                Directory.CreateDirectory(Path.Combine(dir, ScenarioRunner.Safe(g.Key)));
                File.WriteAllText(Path.Combine(dir, ScenarioRunner.Safe(g.Key), "summary.md"), md);
                sb.AppendLine(md);
            }

            File.WriteAllText(Path.Combine(dir, "summary.md"), sb.ToString());
            File.WriteAllText(Path.Combine(dir, "results.csv"), Report.Csv(all));
        }

        private static async Task<int> RunAsync(Dictionary<string, string> opt)
        {
            if (!opt.TryGetValue("relay-dll", out string dll) || !File.Exists(dll)) { throw new ArgumentException("--relay-dll PATH to the published LiveMap.Relay.dll is required"); }
            var ro = new RunOptions
            {
                RelayDll = Path.GetFullPath(dll),
                OutDir = opt.GetValueOrDefault("out", "artifacts/live-map-load/results"),
                DurationScale = double.Parse(opt.GetValueOrDefault("scale", "1"), System.Globalization.CultureInfo.InvariantCulture),
                RepsOverride = opt.TryGetValue("reps", out string r) ? int.Parse(r) : null,
                MaxRetries = int.Parse(opt.GetValueOrDefault("retries", "2")),
                TaintOtherCores = double.Parse(opt.GetValueOrDefault("taint-other-cores", "3.0"), System.Globalization.CultureInfo.InvariantCulture),
            };
            var defs = ScenarioIo.Load(ScenarioPath(opt));
            var only = opt.TryGetValue("only", out string o) ? o.Split(',').ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
            var chosen = defs.Where(d => only == null || only.Contains(d.Name)).ToList();
            if (chosen.Count == 0) { throw new ArgumentException("no scenario matches --only"); }
            if (opt.TryGetValue("relay-cpus", out string rc)) { foreach (var d in chosen) { d.Relay.Cpus = rc; } }
            Directory.CreateDirectory(ro.OutDir);
            File.WriteAllText(Path.Combine(ro.OutDir, "host.json"), JsonSerializer.Serialize(Host.Describe(), ScenarioIo.Json));
            var runner = new ScenarioRunner(ro);
            var all = new List<RunResult>();
            Console.WriteLine($"host: {string.Join("; ", Host.Describe().Select(kv => kv.Key + "=" + kv.Value))}");
            foreach (var sc in chosen)
            {
                Console.WriteLine($"== {sc.Name}: {sc.Description}");
                var results = await runner.RunScenarioAsync(sc, Console.WriteLine);
                all.AddRange(results);
                Console.WriteLine(Report.Markdown(sc.Name, "", results, sc.Report));
            }

            // Merge with whatever earlier invocations left in the same directory.
            WriteSummaries(ro.OutDir, Report.ReadAll(ro.OutDir), defs);
            return all.Any(x => x.Tainted) ? 1 : 0;
        }
    }
}
