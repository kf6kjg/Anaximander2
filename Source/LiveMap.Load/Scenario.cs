using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Anaximander.LiveMap.Load
{
    /// <summary>Settings for the relay process: CPU pinning, GC mode and TOML values ("Section.Key": value).</summary>
    public sealed class RelayConfig
    {
        /// <summary>CPU list for taskset ("8-11"); empty runs the relay unpinned.</summary>
        public string Cpus { get; set; } = "";
        /// <summary>"workstation" (the framework default, concurrent) or "server".</summary>
        public string Gc { get; set; } = "default";
        public Dictionary<string, JsonElement> Config { get; set; } = new Dictionary<string, JsonElement>();
    }

    /// <summary>The stand-in producers: one per region, each with a synthetic world.</summary>
    public sealed class ProducerConfig
    {
        public int Regions { get; set; } = 1;
        /// <summary>Entities per region, the clock probe included.</summary>
        public int Entities { get; set; } = 100;
        /// <summary>Percent of avatars, physical objects, vehicles and emitters.</summary>
        public int[] Mix { get; set; } = { 40, 30, 20, 10 };
        /// <summary>Share of the movable entities that move (the rest stand still and send no motion).</summary>
        public double MovingFraction { get; set; } = 1.0;
        /// <summary>Entities per region whose colour is set every <see cref="FlickerPeriodMs"/> (a flickering-texture script); the producer's state limit decides what is sent.</summary>
        public int Flicker { get; set; }
        public int FlickerPeriodMs { get; set; } = 250;
        /// <summary>Entities replaced (derezzed and created) per second per region.</summary>
        public double ChurnPerSec { get; set; }
        /// <summary>Opt-out events per minute per region (an avatar opts out for three seconds).</summary>
        public double OptOutPerMin { get; set; }
        /// <summary>Connections are started evenly over this time.</summary>
        public int StartupSpreadMs { get; set; } = 2000;
        public int TickMs { get; set; } = 20;
        /// <summary>Regions are laid out row by row in a square of this width (0 picks the smallest multiple of 8 that fits).</summary>
        public int Width { get; set; }
    }

    public sealed class SubscriberGroup
    {
        public string Name { get; set; } = "";
        public int Count { get; set; }
        public int Zoom { get; set; } = 1;
        public int TilesX { get; set; } = 4;
        public int TilesY { get; set; } = 4;
        /// <summary>Kinds filter (0 = all).</summary>
        public uint Kinds { get; set; }
        /// <summary>A pause after every message read: a slow reader.</summary>
        public int ReadDelayMs { get; set; }
        /// <summary>Connect and subscribe, then do not read for <see cref="StallSec"/> seconds (0 with Stalled: until the run ends).</summary>
        public bool Stalled { get; set; }
        public int StallSec { get; set; }
        public int StartAtSec { get; set; }
        /// <summary>Connections are started evenly over this time.</summary>
        public int SpreadMs { get; set; } = 3000;
        /// <summary>"random" places each viewport at random within the regions; "origin" puts every viewport at the same corner.</summary>
        public string Placement { get; set; } = "random";
        /// <summary>Connections per source address (loopback aliases 127.x.y.z), so the relay's per-address limit is exercised as in production.</summary>
        public int PerAddress { get; set; } = 8;
        /// <summary>How many of the group's clients check every message with the specification's subscriber model.</summary>
        public int Checked { get; set; }
    }

    public sealed class ScenarioEvent
    {
        public int AtSec { get; set; }
        /// <summary>addRegions, stopRegions, restartProducers, reconnectSubscribers, stopSubscribers, mark.</summary>
        public string Action { get; set; } = "";
        public int Count { get; set; }
        public double Fraction { get; set; } = 1.0;
        public int SpreadMs { get; set; } = 1000;
        public int Entities { get; set; }
        public string Group { get; set; } = "";
        /// <summary>restartProducers and stopRegions: "clean" (close 1001) or "abort" (connection dropped).</summary>
        public string Mode { get; set; } = "clean";
        public string Label { get; set; } = "";
    }

    public sealed class Scenario
    {
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public int Reps { get; set; } = 3;
        public int Seed { get; set; } = 1;
        public int WarmupSec { get; set; } = 8;
        public int DurationSec { get; set; } = 30;
        public RelayConfig Relay { get; set; } = new RelayConfig();
        public ProducerConfig Producers { get; set; } = new ProducerConfig();
        public List<SubscriberGroup> Subscribers { get; set; } = new List<SubscriberGroup>();
        public List<ScenarioEvent> Events { get; set; } = new List<ScenarioEvent>();
        /// <summary>Paths ("producers/regions", "subscribers/0/count", "relay/config/Control.StateMinIntervalMs") to the values to run; one run point each.</summary>
        public Dictionary<string, JsonElement> Sweep { get; set; } = new Dictionary<string, JsonElement>();
        /// <summary>"cartesian" (default) or "zip" (the lists advance together).</summary>
        public string SweepMode { get; set; } = "cartesian";
        /// <summary>Metric names to show in the readable summary (empty: the standard set).</summary>
        public List<string> Report { get; set; } = new List<string>();
        /// <summary>Set when the scenario's point label should be shown with these sweep values only (informational).</summary>
        public string Label { get; set; } = "";
    }

    public sealed class ScenarioFile
    {
        public List<Scenario> Scenarios { get; set; } = new List<Scenario>();
    }

    public static class ScenarioIo
    {
        public static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            WriteIndented = true,
            NumberHandling = JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.AllowNamedFloatingPointLiterals,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        };

        public static List<Scenario> Load(string path)
        {
            var file = JsonSerializer.Deserialize<ScenarioFile>(File.ReadAllText(path), Json) ?? new ScenarioFile();
            return file.Scenarios;
        }

        /// <summary>One concrete scenario per sweep point (a scenario without a sweep is its own single point). Names carry the swept values.</summary>
        public static List<(Scenario Scenario, string Point)> Expand(Scenario s)
        {
            if (s.Sweep.Count == 0) { return new List<(Scenario, string)> { (s, "") }; }
            var keys = s.Sweep.Keys.ToList();
            var lists = keys.Select(k => s.Sweep[k].EnumerateArray().Select(e => e.Clone()).ToList()).ToList();
            var combos = new List<int[]>();
            if (s.SweepMode.Equals("zip", StringComparison.OrdinalIgnoreCase))
            {
                int n = lists.Min(l => l.Count);
                for (int i = 0; i < n; i++) { combos.Add(Enumerable.Repeat(i, keys.Count).ToArray()); }
            }
            else
            {
                combos.Add(new int[0]);
                for (int k = 0; k < keys.Count; k++)
                {
                    // the first key varies slowest
                    combos = combos.SelectMany(c => Enumerable.Range(0, lists[k].Count).Select(i => c.Append(i).ToArray())).ToList();
                }
            }

            var result = new List<(Scenario, string)>();
            var baseNode = JsonSerializer.SerializeToNode(s, Json).AsObject();
            foreach (var c in combos)
            {
                var node = baseNode.DeepClone().AsObject();
                node.Remove("sweep");
                var parts = new List<string>();
                for (int k = 0; k < keys.Count; k++)
                {
                    SetPath(node, keys[k], lists[k][c[k]]);
                    var segs = keys[k].Split('/');
                    parts.Add((segs.Length >= 2 && int.TryParse(segs[^2], out _) ? segs[^2] + "." + segs[^1] : segs[^1]) + "=" + lists[k][c[k]].ToString().Trim('"'));
                }

                var point = node.Deserialize<Scenario>(Json);
                result.Add((point, string.Join(",", parts)));
            }

            return result;
        }

        public static void SetPath(JsonObject root, string path, JsonElement value)
        {
            var segs = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            JsonNode cur = root;
            for (int i = 0; i < segs.Length; i++)
            {
                bool last = i == segs.Length - 1;
                string seg = segs[i];
                if (cur is JsonArray arr)
                {
                    int idx = int.Parse(seg);
                    if (last) { arr[idx] = JsonNode.Parse(value.GetRawText()); }
                    else { cur = arr[idx]; }
                }
                else
                {
                    var obj = cur.AsObject();
                    if (last) { obj[seg] = JsonNode.Parse(value.GetRawText()); }
                    else
                    {
                        if (obj[seg] == null) { obj[seg] = new JsonObject(); }
                        cur = obj[seg];
                    }
                }
            }
        }
    }
}
