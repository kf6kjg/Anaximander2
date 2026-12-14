using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.LiveMap.StandIn;
using Anaximander.LiveMap.Visibility;

namespace Anaximander.LiveMap.Load
{
    public sealed class RunOptions
    {
        public string RelayDll { get; set; }
        public string OutDir { get; set; } = "artifacts/live-map-load/results";
        public string WorkRoot { get; set; } = Path.Combine(Path.GetTempPath(), "livemap-load");
        public int MaxRetries { get; set; } = 2;
        /// <summary>A run during which this many cores (user-space processes other than the relay and the load generator) were used by others is discarded and repeated.</summary>
        public double TaintOtherCores { get; set; } = 3.0;
        public double DurationScale { get; set; } = 1.0;
        public int? RepsOverride { get; set; }
        public bool Quiet { get; set; }
    }

    public sealed class RunResult
    {
        public string Scenario { get; set; } = "";
        public string Point { get; set; } = "";
        public int Rep { get; set; }
        public int Attempt { get; set; }
        public bool Tainted { get; set; }
        public string TaintReason { get; set; } = "";
        public string HostBefore { get; set; } = "";
        public string HostAfter { get; set; } = "";
        public int? RelayExitCode { get; set; }
        public int RelayPid { get; set; }
        public double RelayPinnedCores { get; set; }
        public Dictionary<string, double> Metrics { get; set; } = new Dictionary<string, double>();
        public List<string> Marks { get; set; } = new List<string>();
        public List<string> Notes { get; set; } = new List<string>();
        public string Series { get; set; } = "";
        public string RelayLog { get; set; } = "";
    }

    /// <summary>One stand-in producer (one region) as the runner holds it.</summary>
    internal sealed class ProducerSlot
    {
        public int Index;
        public Guid Region;
        public uint GX, GY;
        public int Entities;
        public StandInProducer Producer;
        public CancellationTokenSource Cts;
        public Task Task;
        public int LastStep = -1;
        public bool Running;
    }

    /// <summary>The script a producer's world follows: keeps entities inside the region, flickers colours, replaces entities, opts avatars out.</summary>
    internal sealed class WorldScript
    {
        private readonly ProducerConfig _pc;
        private readonly Random _rng;
        private readonly List<SyntheticObject> _flicker = new List<SyntheticObject>();
        private long _time, _nextFlicker;
        private int _flickerTick;
        private double _churnAcc, _optAcc;
        private readonly Queue<(long At, SyntheticObject Who)> _optBack = new Queue<(long, SyntheticObject)>();

        public WorldScript(SyntheticWorld world, ProducerConfig pc, int seed)
        {
            _pc = pc;
            _rng = new Random(seed ^ 0x5bd1e995);
            foreach (var o in world.Objects.Where(o => o.Kind == EntityKind.Physical).Concat(world.Objects.Where(o => o.Kind == EntityKind.Vehicle)).Take(pc.Flicker))
            {
                _flicker.Add(o);
            }

            _nextFlicker = pc.FlickerPeriodMs;
        }

        public void Step(SyntheticWorld w, int dtMs)
        {
            _time += dtMs;
            foreach (var o in w.Objects)
            {
                if (!o.Moving) { continue; }
                if (o.X < 1) { o.X = 1; o.Vx = Math.Abs(o.Vx); } else if (o.X > 254) { o.X = 254; o.Vx = -Math.Abs(o.Vx); }
                if (o.Y < 1) { o.Y = 1; o.Vy = Math.Abs(o.Vy); } else if (o.Y > 254) { o.Y = 254; o.Vy = -Math.Abs(o.Vy); }
            }

            if (_flicker.Count > 0 && _time >= _nextFlicker)
            {
                _nextFlicker += _pc.FlickerPeriodMs;
                _flickerTick++;
                for (int i = 0; i < _flicker.Count; i++)
                {
                    uint rgb = (uint)(((_flickerTick * 37 + i * 11) & 0xFF) << 16 | ((_flickerTick * 53 + i * 7) & 0xFF) << 8 | ((_flickerTick + i) & 0xFF));
                    w.Recolour(_flicker[i], 0x01000000u | rgb);
                }
            }

            if (_pc.ChurnPerSec > 0)
            {
                _churnAcc += _pc.ChurnPerSec * dtMs / 1000.0;
                while (_churnAcc >= 1)
                {
                    _churnAcc -= 1;
                    var victims = w.Objects.Where(o => o.ClockX == null && o.Kind != EntityKind.Emitter).ToList();
                    if (victims.Count == 0) { break; }
                    var v = victims[_rng.Next(victims.Count)];
                    w.Derez(v);
                    float x = (float)(_rng.NextDouble() * 250 + 3), y = (float)(_rng.NextDouble() * 250 + 3), z = 20 + _rng.Next(40);
                    var n = v.Kind == EntityKind.Avatar ? w.AddAvatar(x, y, z) : v.Kind == EntityKind.Vehicle ? w.AddVehicle(x, y, z) : w.AddPhysical(x, y, z);
                    n.Vx = (float)(_rng.NextDouble() * 8 - 4);
                    n.Vy = (float)(_rng.NextDouble() * 8 - 4);
                }
            }

            if (_pc.OptOutPerMin > 0)
            {
                _optAcc += _pc.OptOutPerMin / 60.0 * dtMs / 1000.0;
                while (_optAcc >= 1)
                {
                    _optAcc -= 1;
                    var avatars = w.Objects.Where(o => o.Kind == EntityKind.Avatar && o.ClockX == null && o.UserOptOut == UserFlag.Off).ToList();
                    if (avatars.Count == 0) { break; }
                    var a = avatars[_rng.Next(avatars.Count)];
                    a.UserOptOut = UserFlag.On;
                    _optBack.Enqueue((_time + 3000, a));
                }
            }

            while (_optBack.Count > 0 && _optBack.Peek().At <= _time) { _optBack.Dequeue().Who.UserOptOut = UserFlag.Off; }
        }
    }

    public sealed class ScenarioRunner
    {
        private readonly RunOptions _o;
        public ScenarioRunner(RunOptions options) => _o = options;

        public static int StepOf(Params p) =>
            p.Paused ? 8 : p.AggregateCellM > 0 ? 7 : p.Kinds == 1 ? 6 : p.Kinds == 5 ? 5 : p.Kinds == 7 ? 4 : p.FrameIntervalMs >= 1000 ? 3 : p.Layout == Layout.Coarse ? 2 : p.FramesPerMessage > 1 ? 1 : 0;

        public static string Safe(string s) => string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '.' ? c : '_'));

        public static string Toml(Scenario s, string apiKey)
        {
            var sb = new StringBuilder();
            sb.AppendLine("[Listener]\nListenAddress = \"127.0.0.1\"\nPort = 0\n");
            sb.AppendLine($"[Producers]\nAPIKeys = \"{apiKey}\"\nAttemptIntervalSeconds = 0\n");
            var bySection = new SortedDictionary<string, List<string>>();
            foreach (var kv in s.Relay.Config)
            {
                int dot = kv.Key.IndexOf('.');
                string section = kv.Key.Substring(0, dot), key = kv.Key.Substring(dot + 1);
                if (section == "Listener" || (section == "Producers" && key == "APIKeys")) { continue; }
                string val = kv.Value.ValueKind == JsonValueKind.String ? "\"" + kv.Value.GetString() + "\"" : kv.Value.ValueKind == JsonValueKind.True ? "true" : kv.Value.ValueKind == JsonValueKind.False ? "false" : kv.Value.GetRawText();
                if (!bySection.TryGetValue(section, out var list)) { bySection[section] = list = new List<string>(); }
                list.Add($"{key} = {val}");
            }

            foreach (var kv in bySection)
            {
                if (kv.Key == "Producers")
                {
                    // already written above: merge extra Producers keys in a second table is invalid TOML, so write them into the first
                    sb.Replace("AttemptIntervalSeconds = 0\n", "AttemptIntervalSeconds = 0\n" + string.Join("\n", kv.Value.Where(l => !l.StartsWith("AttemptIntervalSeconds", StringComparison.Ordinal))) + "\n");
                    continue;
                }

                sb.AppendLine($"[{kv.Key}]");
                foreach (string l in kv.Value) { sb.AppendLine(l); }
                sb.AppendLine();
            }

            return sb.ToString();
        }

        private static Guid RegionGuid(int seed, int index)
        {
            byte[] h = SHA256.HashData(Encoding.ASCII.GetBytes($"load-{seed}-{index}"));
            var b = new byte[16];
            Array.Copy(h, b, 16);
            b[7] = (byte)((b[7] & 0x0F) | 0x40); b[8] = (byte)((b[8] & 0x3F) | 0x80);
            return new Guid(b);
        }

        public async Task<List<RunResult>> RunScenarioAsync(Scenario scenario, Action<string> log)
        {
            var results = new List<RunResult>();
            foreach (var (point, label) in ScenarioIo.Expand(scenario))
            {
                int reps = _o.RepsOverride ?? point.Reps;
                for (int rep = 1; rep <= reps; rep++)
                {
                    RunResult r = null;
                    for (int attempt = 1; attempt <= 1 + _o.MaxRetries; attempt++)
                    {
                        string dir = Path.Combine(_o.OutDir, Safe(scenario.Name), Safe(label.Length == 0 ? "run" : label));
                        r = await RunOnceAsync(point, label, rep, attempt, dir, log);
                        if (!r.Tainted) { break; }
                        log($"  run discarded ({r.TaintReason}); repeating");
                    }

                    results.Add(r);
                }
            }

            return results;
        }

        public async Task<RunResult> RunOnceAsync(Scenario s, string label, int rep, int attempt, string dir, Action<string> log)
        {
            Directory.CreateDirectory(dir);
            string name = $"{s.Name}{(label.Length > 0 ? "[" + label + "]" : "")} rep {rep}";
            var res = new RunResult { Scenario = s.Name, Point = label, Rep = rep, Attempt = attempt };
            string work = Path.Combine(_o.WorkRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            string apiKey = "load-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            string config = Path.Combine(work, "LiveMapRelay.toml");
            File.WriteAllText(config, Toml(s, apiKey));
            log($"- {name}: host before: " + (res.HostBefore = await Host.SnapshotAsync()));
            double warmup = s.WarmupSec * _o.DurationScale, duration = s.DurationSec * _o.DurationScale;
            var relay = RelayProcess.Start(_o.RelayDll, config, work, s.Relay.Cpus, s.Relay.Gc);
            int pinned = ParseCpuCount(s.Relay.Cpus);
            res.RelayPinnedCores = pinned > 0 ? pinned : Environment.ProcessorCount;
            var slots = new List<ProducerSlot>();
            var groups = new List<List<LoadSubscriber>>();
            try
            {
                await relay.WaitForListenAsync();
                res.RelayPid = relay.Pid;
                int totalRegions = s.Producers.Regions + s.Events.Where(e => e.Action == "addRegions").Sum(e => e.Count);
                int width = s.Producers.Width > 0 ? s.Producers.Width : Math.Max(1, (int)Math.Ceiling(Math.Sqrt(Math.Max(1, totalRegions)))), rowsOfRegions = (totalRegions + width - 1) / width;
                var ctx = new RunContext { RelayBase = relay.BaseUri, Seed = s.Seed * 1000 + rep };
                ctx.LiveRegionsIn = rect => { int n = 0; lock (slots) { foreach (var sl in slots) { if (sl.Running && sl.Producer.ActiveSessions > 0 && sl.GX >= rect.X0 && sl.GX <= rect.X1 && sl.GY >= rect.Y0 && sl.GY <= rect.Y1) { n++; } } } return n; };
                var m = ctx.Metrics;
                const uint Origin = 1024;

                ProducerSlot Start(int index, int entities, int spreadDelayMs)
                {
                    var slot = new ProducerSlot { Index = index, Region = RegionGuid(s.Seed, index), GX = Origin + (uint)(index % width), GY = Origin + (uint)(index / width), Entities = entities };
                    BeginProducer(slot, ctx, s, apiKey, spreadDelayMs, rep);
                    return slot;
                }

                for (int i = 0; i < s.Producers.Regions; i++)
                {
                    var sl = Start(i, s.Producers.Entities, i * s.Producers.StartupSpreadMs / Math.Max(1, s.Producers.Regions));
                    lock (slots) { slots.Add(sl); }
                }

                for (int g = 0; g < s.Subscribers.Count; g++)
                {
                    var list = new List<LoadSubscriber>();
                    for (int i = 0; i < s.Subscribers[g].Count; i++) { list.Add(new LoadSubscriber(ctx, s.Subscribers[g], g, i, width, rowsOfRegions, Origin, Origin)); }
                    groups.Add(list);
                }

                // The timeline: group starts and events by second.
                var timeline = new List<(double At, Func<Task> Do, string Label)>();
                for (int g = 0; g < groups.Count; g++)
                {
                    int gi = g;
                    var grp = s.Subscribers[g];
                    timeline.Add((grp.StartAtSec, () =>
                    {
                        for (int i = 0; i < groups[gi].Count; i++) { groups[gi][i].Start(i * grp.SpreadMs / Math.Max(1, groups[gi].Count)); }
                        return Task.CompletedTask;
                    }, $"group {(grp.Name.Length > 0 ? grp.Name : gi.ToString())} starts ({grp.Count})"));
                }

                int nextIndex = s.Producers.Regions;
                var eventStats = new Dictionary<string, double>();
                foreach (var ev in s.Events)
                {
                    var e = ev;
                    timeline.Add((e.AtSec, async () => await Fire(e), $"{e.Action} {e.Label} {(e.Count > 0 ? e.Count.ToString() : e.Fraction.ToString("0.##", CultureInfo.InvariantCulture))}".Trim()));
                }

                void RecordEvent(ScenarioEvent e, string kind, long[] diff, int clients, long failures)
                {
                    string key = $"ev_{kind}_at{e.AtSec}";
                    lock (eventStats)
                    {
                        eventStats[key + "_clients"] = clients; eventStats[key + "_n"] = Histogram.Count(diff); eventStats[key + "_fail"] = failures;
                        if (Histogram.Count(diff) > 0) { eventStats[key + "_p50"] = Histogram.Percentile(diff, 50); eventStats[key + "_p95"] = Histogram.Percentile(diff, 95); eventStats[key + "_max"] = Histogram.Max(diff); }
                    }
                }

                async Task Fire(ScenarioEvent e)
                {
                    switch (e.Action)
                    {
                        case "addRegions":
                            for (int i = 0; i < e.Count; i++)
                            {
                                var sl = Start(nextIndex++, e.Entities > 0 ? e.Entities : s.Producers.Entities, i * e.SpreadMs / Math.Max(1, e.Count));
                                lock (slots) { slots.Add(sl); }
                            }

                            break;
                        case "stopRegions":
                            {
                                List<ProducerSlot> victims;
                                lock (slots) { victims = slots.Where(x => x.Running).Reverse().Take(e.Count > 0 ? e.Count : (int)(slots.Count * e.Fraction)).ToList(); }
                                foreach (var v in victims) { await StopProducer(v, e.Mode == "abort"); }
                                break;
                            }

                        case "restartProducers":
                            {
                                List<ProducerSlot> running;
                                lock (slots) { running = slots.Where(x => x.Running).ToList(); }
                                int n = e.Count > 0 ? e.Count : (int)Math.Round(running.Count * e.Fraction);
                                var pick = running.OrderBy(x => x.Index * 2654435761u % 1000003).Take(n).ToList();
                                var tasks = new List<Task>();
                                var healBefore = m.Heal.Snapshot();
                                for (int i = 0; i < pick.Count; i++)
                                {
                                    var old = pick[i];
                                    int delay = i * e.SpreadMs / Math.Max(1, pick.Count);
                                    tasks.Add(Task.Run(async () =>
                                    {
                                        await Task.Delay(delay);
                                        await StopProducer(old, e.Mode == "abort");
                                        await Task.Delay(300);
                                        ctx.RestartAt[(old.GX, old.GY)] = Clock.NowMs;
                                        var fresh = new ProducerSlot { Index = old.Index, Region = old.Region, GX = old.GX, GY = old.GY, Entities = old.Entities };
                                        BeginProducer(fresh, ctx, s, apiKey, 0, 7000 + rep);
                                        lock (slots) { slots.Add(fresh); } // the old slot stays listed (stopped) so its counters keep counting
                                    }));
                                }

                                await Task.WhenAll(tasks);
                                await Task.Delay(12000);
                                RecordEvent(e, "heal", Histogram.Diff(m.Heal.Snapshot(), healBefore), pick.Count, 0);
                                break;
                            }

                        case "reconnectSubscribers":
                        case "stopSubscribers":
                            {
                                var chosen = new List<LoadSubscriber>();
                                for (int g = 0; g < groups.Count; g++)
                                {
                                    if (e.Group.Length > 0 && s.Subscribers[g].Name != e.Group) { continue; }
                                    var live = groups[g];
                                    int n = e.Count > 0 ? Math.Min(e.Count, live.Count) : (int)Math.Round(live.Count * e.Fraction);
                                    chosen.AddRange(live.Take(n));
                                }

                                if (e.Action == "stopSubscribers") { await Task.WhenAll(chosen.Select(c => c.StopAsync())); }
                                else
                                {
                                    int k = chosen.Count;
                                    var before = m.Ready.Snapshot();
                                    long failsBefore = Interlocked.Read(ref m.ConnectFailures), closedBefore = Interlocked.Read(ref m.Closed);
                                    await Task.WhenAll(chosen.Select((c, i) => c.RestartAsync(i * e.SpreadMs / Math.Max(1, k))).ToList());
                                    await Task.Delay(e.SpreadMs + 12000);
                                    RecordEvent(e, "reconnect", Histogram.Diff(m.Ready.Snapshot(), before), k, Interlocked.Read(ref m.ConnectFailures) - failsBefore);
                                }

                                break;
                            }

                        case "markReady":
                            RecordEvent(e, "initial", Histogram.Diff(m.Ready.Snapshot(), null), groups.Sum(g => g.Count), Interlocked.Read(ref m.ConnectFailures));
                            break;
                        case "mark":
                            break;
                        default:
                            throw new InvalidOperationException("unknown event action " + e.Action);
                    }
                }

                timeline.Sort((a, b) => a.At.CompareTo(b.At));
                int nextEvent = 0;
                var eventTasks = new List<Task>();

                // ---- the sampler and the clock ----
                long t0 = Clock.NowMs;
                ctx.RunStartedMs = t0;
                var rows = new List<Dictionary<string, double>>();
                var latSnaps = new List<long[]>();
                var latLevelSnaps = new List<long[][]>();
                long prevRelay = Host.ProcessTicks(relay.Pid), prevSelf = Host.ProcessTicks(Environment.ProcessId), prevBusy = Host.SystemBusyTicks();
                var ignorePids = new[] { relay.Pid, Environment.ProcessId };
                var (otherTable, _) = Host.OtherUserTicks(null, ignorePids);
                long prevBytes = 0, prevMsgs = 0, prevFrames = 0, prevSubMsgs = 0, prevSubBytes = 0;
                var prevLevelUpdates = new long[7];
                long prevT = t0;
                double total = warmup + duration;
                int step = 0;
                var marks = new List<string>();
                while (true)
                {
                    step++;
                    long due = t0 + (long)(step * 1000);
                    while (Clock.NowMs < due)
                    {
                        double nowSec = (Clock.NowMs - t0) / 1000.0;
                        while (nextEvent < timeline.Count && timeline[nextEvent].At <= nowSec)
                        {
                            var item = timeline[nextEvent++];
                            marks.Add($"{nowSec:0.0}s {item.Label}");
                            eventTasks.Add(Task.Run(item.Do));
                        }

                        await Task.Delay(20);
                    }

                    long now = Clock.NowMs;
                    double dt = (now - prevT) / 1000.0;
                    prevT = now;
                    var row = new Dictionary<string, double> { ["t"] = (now - t0) / 1000.0 };
                    long relayTicks = Host.ProcessTicks(relay.Pid), selfTicks = Host.ProcessTicks(Environment.ProcessId), busy = Host.SystemBusyTicks();
                    double relayCores = (relayTicks - prevRelay) / Host.ClockTicksPerSecond / dt, selfCores = (selfTicks - prevSelf) / Host.ClockTicksPerSecond / dt, busyCores = (busy - prevBusy) / Host.ClockTicksPerSecond / dt;
                    prevRelay = relayTicks; prevSelf = selfTicks; prevBusy = busy;
                    var mem = Host.ProcessMemory(relay.Pid);
                    row["relay_cpu"] = relayCores; row["relay_rss_mb"] = mem.Rss / 1048576.0; row["relay_threads"] = Host.ProcessThreads(relay.Pid); row["relay_fds"] = Host.ProcessFds(relay.Pid);
                    row["load_cpu"] = selfCores; 
                    var (nextTable, otherDelta) = Host.OtherUserTicks(otherTable, ignorePids);
                    otherTable = nextTable;
                    row["other_cores"] = otherDelta / Host.ClockTicksPerSecond / dt; row["kernel_cores"] = Math.Max(0, busyCores - relayCores - selfCores - row["other_cores"]);

                    long bytes = 0, msgs = 0, frames = 0;
                    int active = 0, changes = 0, downs = 0, ups = 0;
                    var stepCounts = new int[9];
                    lock (slots)
                    {
                        foreach (var sl in slots)
                        {
                            bytes += sl.Producer.BytesSent; msgs += sl.Producer.MessagesSent; frames += sl.Producer.FramesSent;
                            if (sl.Running && sl.Producer.ActiveSessions > 0)
                            {
                                active++;
                                var p = sl.Producer.Core?.Control?.Params;
                                if (p != null)
                                {
                                    int st = StepOf(p);
                                    stepCounts[st]++;
                                    if (sl.LastStep >= 0 && sl.LastStep != st) { changes++; if (st > sl.LastStep) { downs++; } else { ups++; } }
                                    sl.LastStep = st;
                                }
                            }
                        }

                    }

                    row["prod_active"] = active; row["prod_bps"] = (bytes - prevBytes) / dt; row["prod_msgs_ps"] = (msgs - prevMsgs) / dt; row["prod_frames_ps"] = (frames - prevFrames) / dt;
                    prevBytes = bytes; prevMsgs = msgs; prevFrames = frames;
                    row["step_changes"] = changes; row["step_down"] = downs; row["step_up"] = ups;
                    for (int i = 0; i < 9; i++) { row["step" + i] = stepCounts[i]; }
                    long sm = Interlocked.Read(ref m.Messages), sb = Interlocked.Read(ref m.Bytes);
                    row["sub_connected"] = Interlocked.Read(ref m.Connected); row["sub_msgs_ps"] = (sm - prevSubMsgs) / dt; row["sub_bps"] = (sb - prevSubBytes) / dt;
                    prevSubMsgs = sm; prevSubBytes = sb;
                    for (int i = 0; i < 7; i++) { long v = Interlocked.Read(ref m.LevelUpdates[i]); row["lvlupd" + i] = (v - prevLevelUpdates[i]) / dt; prevLevelUpdates[i] = v; }
                    var snap = m.Latency.Snapshot();
                    var diff = Histogram.Diff(snap, latSnaps.Count > 0 ? latSnaps[^1] : null);
                    latSnaps.Add(snap);
                    latLevelSnaps.Add(m.LatencyByLevel.Select(h => h.Snapshot()).ToArray());
                    row["lat_n"] = Histogram.Count(diff); row["lat_p50"] = Histogram.Percentile(diff, 50); row["lat_p99"] = Histogram.Percentile(diff, 99);
                    row["closed"] = Interlocked.Read(ref m.Closed); row["connect_fail"] = Interlocked.Read(ref m.ConnectFailures);
                    row["resync"] = Interlocked.Read(ref m.ResyncsSent);
                    rows.Add(row);
                    if (relay.HasExited) { res.Notes.Add("the relay exited during the run"); break; }
                    if (row["t"] >= total) { break; }
                }

                await Task.WhenAll(eventTasks.Select(async t => { try { await t.WaitAsync(TimeSpan.FromSeconds(40)); } catch (Exception e) { res.Notes.Add("event: " + e.GetType().Name + " " + e.Message); } }));
                res.Marks = marks;
                lock (eventStats) { foreach (var kv in eventStats) { res.Metrics[kv.Key] = kv.Value; } }
                Summarize(res, s, rows, latSnaps, latLevelSnaps, ctx, warmup, slots, groups);

                // ---- shut down: clients first, then producers, then the relay ----
                await Task.WhenAll(groups.SelectMany(g => g).Select(c => c.StopAsync()));
                foreach (var sl in slots.ToList()) { if (sl.Running) { await StopProducer(sl, abort: true); } }
                res.RelayExitCode = await relay.StopAsync();
                ctx.DisposeHandlers();
                res.HostAfter = await Host.SnapshotAsync();
                log($"  host after: {res.HostAfter}");
                WriteSeries(res, rows, dir, rep, attempt);
            }
            catch (Exception e)
            {
                res.Tainted = true;
                res.TaintReason = "run failed: " + e.GetType().Name + ": " + e.Message;
                res.Notes.Add(e.ToString());
                foreach (var g in groups) { foreach (var c in g) { try { await c.StopAsync(); } catch (Exception) { } } }
                relay.Kill();
            }
            finally
            {
                var lines = relay.Lines;
                string logPath = Path.Combine(dir, $"rep{rep}.relay.log");
                var keep = lines.Take(10).Concat(lines.Where(l => l.StartsWith("warn", StringComparison.Ordinal) || l.StartsWith("fail", StringComparison.Ordinal) || l.StartsWith("crit", StringComparison.Ordinal)).Take(100)).Concat(lines.Where(l => l.Contains(" closed ", StringComparison.Ordinal) || l.Contains("refused", StringComparison.Ordinal) || l.Contains("superseded", StringComparison.Ordinal)).Take(150)).Concat(lines.TakeLast(30)).Distinct();
                File.WriteAllLines(logPath, keep);
                res.RelayLog = logPath;
                res.Metrics["relay_log_lines"] = lines.Count;
                res.Metrics["relay_warn_lines"] = lines.Count(l => l.StartsWith("warn", StringComparison.Ordinal) || l.StartsWith("fail", StringComparison.Ordinal) || l.StartsWith("crit", StringComparison.Ordinal));
                try { Directory.Delete(work, recursive: true); } catch (Exception) { }
            }

            if (!res.Tainted && res.Metrics.TryGetValue("other_cores_mean", out double other) && other > _o.TaintOtherCores)
            {
                res.Tainted = true;
                res.TaintReason = $"other processes used {other:0.0} cores";
            }

            if (!res.Tainted && res.RelayExitCode != 130) { res.Tainted = true; res.TaintReason = "the relay exited with " + res.RelayExitCode; }
            string json = Path.Combine(dir, $"rep{rep}{(attempt > 1 || res.Tainted ? ".attempt" + attempt : "")}.json");
            File.WriteAllText(json, JsonSerializer.Serialize(res, ScenarioIo.Json));
            return res;
        }

        private static int ParseCpuCount(string cpus)
        {
            int n = 0;
            foreach (string part in (cpus ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var ab = part.Split('-');
                n += ab.Length == 2 ? int.Parse(ab[1]) - int.Parse(ab[0]) + 1 : 1;
            }

            return n;
        }

        private void BeginProducer(ProducerSlot slot, RunContext ctx, Scenario s, string apiKey, int delayMs, int seedSalt)
        {
            var pc = s.Producers;
            int seed = s.Seed * 7919 + slot.Index + seedSalt * 31;
            var world = new SyntheticWorld(seed);
            int others = Math.Max(0, slot.Entities - 1);
            int mixSum = Math.Max(1, pc.Mix.Sum());
            int a = others * pc.Mix[0] / mixSum, p = others * pc.Mix[1] / mixSum, v = others * pc.Mix[2] / mixSum;
            world.Populate(a, p, v, others - a - p - v);
            if (pc.MovingFraction < 1)
            {
                var movable = world.Objects.Where(o => o.Moving).ToList();
                for (int i = 0; i < movable.Count; i++)
                {
                    if ((i + 0.5) / movable.Count > pc.MovingFraction) { movable[i].Moving = false; movable[i].Vx = 0; movable[i].Vy = 0; }
                }
            }

            world.AddClockProbe(() => Clock.NowMs);
            var script = new WorldScript(world, pc, seed);
            world.AfterStep = script.Step;
            slot.Producer = new StandInProducer(new StandInOptions
            {
                RelayBaseUri = ctx.RelayBase, ApiKey = apiKey, RegionUuid = slot.Region, GridX = slot.GX, GridY = slot.GY, Software = "load/1",
                World = world, TickMs = pc.TickMs, AlignToTick = true, BackoffJitter = 0.2,
            });
            slot.Cts = new CancellationTokenSource();
            slot.Running = true;
            var ct = slot.Cts.Token;
            var producer = slot.Producer;
            slot.Task = Task.Run(async () =>
            {
                if (delayMs > 0) { try { await Task.Delay(delayMs, ct); } catch (OperationCanceledException) { return; } }
                await producer.RunAsync(ct);
            });
        }

        private async Task StopProducer(ProducerSlot slot, bool abort)
        {
            if (!slot.Running) { return; }
            if (abort) { slot.Cts.Cancel(); } else { slot.Producer.RequestStop(); }
            try { await slot.Task.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { slot.Cts.Cancel(); }
            slot.Running = false;
        }

        private static void WriteSeries(RunResult res, List<Dictionary<string, double>> rows, string dir, int rep, int attempt)
        {
            if (rows.Count == 0) { return; }
            var cols = rows[0].Keys.ToList();
            string path = Path.Combine(dir, $"rep{rep}{(attempt > 1 ? ".attempt" + attempt : "")}.csv");
            using var w = new StreamWriter(path);
            w.WriteLine(string.Join(",", cols));
            foreach (var r in rows) { w.WriteLine(string.Join(",", cols.Select(c => (r.TryGetValue(c, out double v) ? v : double.NaN).ToString("0.###", CultureInfo.InvariantCulture)))); }
            res.Series = path;
        }

        private void Summarize(RunResult res, Scenario s, List<Dictionary<string, double>> rows, List<long[]> latSnaps, List<long[][]> latLevelSnaps, RunContext ctx, double warmup, List<ProducerSlot> slots, List<List<LoadSubscriber>> groups)
        {
            var mt = res.Metrics;
            var win = rows.Where(r => r["t"] > warmup).ToList();
            if (win.Count == 0) { res.Notes.Add("no samples after the warm-up"); win = rows; }
            double Mean(string k) => Stats.Mean(win.Select(r => r[k]).ToList());
            double Max(string k) => win.Max(r => r[k]);
            mt["window_s"] = win.Count;
            mt["relay_cpu_cores_mean"] = Mean("relay_cpu"); mt["relay_cpu_cores_max"] = Max("relay_cpu");
            mt["relay_cpu_cores_p95"] = Stats.Percentile(win.Select(r => r["relay_cpu"]).ToList(), 95);
            mt["relay_cpu_pct_of_pinned"] = 100 * Mean("relay_cpu") / res.RelayPinnedCores;
            mt["relay_rss_mb_start"] = win[0]["relay_rss_mb"]; mt["relay_rss_mb_end"] = win[^1]["relay_rss_mb"]; mt["relay_rss_mb_max"] = Max("relay_rss_mb");
            mt["relay_rss_slope_mb_min"] = 60 * Stats.Slope(win.Select(r => r["t"]).ToList(), win.Select(r => r["relay_rss_mb"]).ToList());
            mt["relay_threads_max"] = Max("relay_threads"); mt["relay_fds_max"] = Max("relay_fds");
            mt["load_cpu_cores_mean"] = Mean("load_cpu"); mt["other_cores_mean"] = Mean("other_cores"); mt["kernel_cores_mean"] = Mean("kernel_cores");
            mt["loadgen_saturated"] = Mean("load_cpu") > 0.75 * Environment.ProcessorCount ? 1 : 0;
            mt["prod_active_mean"] = Mean("prod_active"); mt["prod_in_bps"] = Mean("prod_bps"); mt["prod_msgs_ps"] = Mean("prod_msgs_ps"); mt["prod_frames_ps"] = Mean("prod_frames_ps");
            double act = Math.Max(1, mt["prod_active_mean"]);
            mt["prod_in_bps_per_region"] = mt["prod_in_bps"] / act;
            mt["prod_fps_per_region"] = mt["prod_frames_ps"] / act;
            mt["prod_bytes_per_message"] = mt["prod_msgs_ps"] > 0 ? mt["prod_in_bps"] / mt["prod_msgs_ps"] : double.NaN;
            mt["prod_bytes_per_entity_frame"] = mt["prod_frames_ps"] > 0 && s.Producers.Entities > 0 ? mt["prod_in_bps"] / mt["prod_frames_ps"] / s.Producers.Entities : double.NaN;
            mt["sub_connected_mean"] = Mean("sub_connected"); mt["sub_out_bps"] = Mean("sub_bps"); mt["sub_msgs_ps"] = Mean("sub_msgs_ps");
            double con = Math.Max(1, mt["sub_connected_mean"]);
            mt["sub_bps_per_sub"] = mt["sub_out_bps"] / con; mt["sub_msgs_ps_per_sub"] = mt["sub_msgs_ps"] / con;
            mt["relay_cpu_us_per_msg_out"] = mt["sub_msgs_ps"] > 0 ? 1e6 * mt["relay_cpu_cores_mean"] / mt["sub_msgs_ps"] : double.NaN;
            mt["relay_cpu_us_per_kB_out"] = mt["sub_out_bps"] > 0 ? 1e6 * mt["relay_cpu_cores_mean"] / (mt["sub_out_bps"] / 1024) : double.NaN;
            mt["relay_cpu_us_per_kB_in"] = mt["prod_in_bps"] > 0 ? 1e6 * mt["relay_cpu_cores_mean"] / (mt["prod_in_bps"] / 1024) : double.NaN;

            int i0 = rows.IndexOf(win[0]), i1 = rows.IndexOf(win[^1]);
            var dl = Histogram.Diff(latSnaps[i1], i0 > 0 ? latSnaps[i0 - 1] : null);
            mt["lat_n"] = Histogram.Count(dl);
            foreach (var (p, k) in new[] { (50.0, "lat_p50"), (90.0, "lat_p90"), (99.0, "lat_p99"), (99.9, "lat_p999") }) { mt[k] = Histogram.Percentile(dl, p); }
            mt["lat_max"] = Histogram.Max(dl);
            var slowSnap = ctx.Metrics.LatencySlow.Snapshot();
            mt["lat_slow_n"] = Histogram.Count(slowSnap);
            if (Histogram.Count(slowSnap) > 0) { mt["lat_slow_p50"] = Histogram.Percentile(slowSnap, 50); mt["lat_slow_p99"] = Histogram.Percentile(slowSnap, 99); }
            for (int lv = 0; lv < 7; lv++)
            {
                var d = Histogram.Diff(latLevelSnaps[i1][lv], i0 > 0 ? latLevelSnaps[i0 - 1][lv] : null);
                if (Histogram.Count(d) >= 20) { mt[$"lat_p50_lvl{lv}"] = Histogram.Percentile(d, 50); mt[$"lat_p99_lvl{lv}"] = Histogram.Percentile(d, 99); mt[$"lat_n_lvl{lv}"] = Histogram.Count(d); }
            }

            double steps = Math.Max(1, win.Average(r => Enumerable.Range(0, 9).Sum(i => r["step" + i])));
            mt["step0_frac"] = win.Average(r => r["step0"]) / steps;
            for (int i = 0; i < 9; i++) { mt["step" + i + "_mean"] = win.Average(r => r["step" + i]); }
            mt["step_changes"] = win.Sum(r => r["step_changes"]); mt["step_down"] = win.Sum(r => r["step_down"]); mt["step_up"] = win.Sum(r => r["step_up"]);
            for (int i = 0; i < 7; i++) { mt["lvlupd" + i + "_ps"] = Mean("lvlupd" + i); }
            var mm = ctx.Metrics;
            mt["stream_restarts"] = mm.StreamRestarts; mt["epoch_changes"] = mm.EpochChanges; mt["snapshots"] = mm.Snapshots; mt["violations"] = mm.Violations; mt["region_discards"] = mm.RegionDiscards;
            mt["decode_failures"] = mm.DecodeFailures; mt["gone_regions"] = mm.GoneRegions; mt["connect_failures"] = mm.ConnectFailures; mt["sub_closed"] = mm.Closed;
            foreach (var kv in mm.CloseCodes) { mt["close_" + kv.Key.Split(' ')[0]] = kv.Value; }
            foreach (var kv in mm.ConnectFailureReasons) { res.Notes.Add($"connect failure {kv.Key}: {kv.Value}"); }
            foreach (string pr in mm.Problems) { res.Notes.Add("problem: " + pr); }
            foreach (var (h, k) in new[] { (mm.Ttfs, "ttfs"), (mm.Ready, "ready"), (mm.Heal, "heal") })
            {
                var snap = h.Snapshot();
                mt[k + "_n"] = Histogram.Count(snap);
                if (Histogram.Count(snap) > 0)
                {
                    mt[k + "_p50"] = Histogram.Percentile(snap, 50); mt[k + "_p95"] = Histogram.Percentile(snap, 95); mt[k + "_max"] = Histogram.Max(snap);
                }
            }

            for (int gi = 0; gi < groups.Count; gi++)
            {
                var g = groups[gi];
                if (g.Count == 0) { continue; }
                string n = "grp_" + (s.Subscribers[gi].Name.Length > 0 ? s.Subscribers[gi].Name : gi.ToString());
                var secs = g.Select(c => Math.Max(1.0, (Clock.NowMs - c.ConnectedAtMs) / 1000.0)).ToList();
                mt[n + "_bps_per_client"] = g.Select((c, i) => c.Bytes / secs[i]).Average();
                mt[n + "_msgs_ps_per_client"] = g.Select((c, i) => c.Messages / secs[i]).Average();
                mt[n + "_coarsened_clients"] = g.Count(c => c.MaxLevel > 0);
                mt[n + "_closed_clients"] = g.Count(c => c.CloseCode != -1 && c.CloseCode != -3); // a close frame (its code) or a dropped connection (-2)
                mt[n + "_dropped_clients"] = g.Count(c => c.CloseCode == -2);
                mt[n + "_clients"] = g.Count;
            }

            mt["clients_stalled_closed"] = groups.SelectMany((g, gi) => g.Select(c => (c, gi))).Count(x => s.Subscribers[x.gi].Stalled && x.c.CloseCode != -1 && x.c.CloseCode != -3);
            mt["producer_connections_max"] = slots.Count == 0 ? 0 : slots.Max(x => x.Producer.Connections);
            mt["producer_reconnects"] = slots.Sum(x => Math.Max(0, x.Producer.Connections - 1));
        }
    }
}
