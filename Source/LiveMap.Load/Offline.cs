using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Anaximander.LiveMap.StandIn;

namespace Anaximander.LiveMap.Load
{
    /// <summary>One cell of the offline matrix: a region of N entities at a ladder step, simulated without a relay.</summary>
    public sealed class OfflineCell
    {
        public int Entities { get; set; }
        public int Step { get; set; }
        public string StepLabel { get; set; } = "";
        public int Rep { get; set; }
        public double SimSeconds { get; set; }
        public double Frames { get; set; }
        public double Messages { get; set; }
        public double Bytes { get; set; }
        public double LiveEntities { get; set; }
        public double BytesPerSecond { get; set; }
        public double BytesPerEntityFrame { get; set; }
        public double BytesPerMessage { get; set; }
        /// <summary>Milliseconds of the stand-in's synthetic sampling per frame (the stand-in's own cost: NOT Halcyon's sampling).</summary>
        public double SampleMsPerFrame { get; set; }
        /// <summary>Milliseconds per frame in the protocol engine (visibility rules, quantization, indices, diffs, batching).</summary>
        public double EngineMsPerFrame { get; set; }
        /// <summary>Milliseconds per frame to hand over and protobuf-encode messages.</summary>
        public double EncodeMsPerFrame { get; set; }
        public double ProtocolMsPerFrame => EngineMsPerFrame + EncodeMsPerFrame;
        public double Fps { get; set; }
        /// <summary>Protocol cost as a share of one core at this step's frame rate.</summary>
        public double ProtocolPercentOfCore => ProtocolMsPerFrame * Fps / 10.0;
    }

    /// <summary>
    /// The producer side without a relay: bytes on the wire and the protocol's CPU cost per frame, for N entities at each ladder step,
    /// from the stand-in's frame generation and encoding. This is the protocol cost only; the simulator's cost of reading its own objects
    /// is not here and cannot be measured by the stand-in.
    /// </summary>
    public static class OfflineBench
    {
        public static readonly string[] StepLabels =
        {
            "L0 5 fps full", "L1 5 fps x5 batch", "L2 batch coarse", "L3 1 fps coarse", "L4 kinds 7", "L4 kinds 5", "L4 kinds 1", "L5 aggregate 32 m", "L6 paused",
        };

        public static Params ParamsOfStep(int step) => step >= 4 && step <= 6 ? DefaultLadder.Level(4, new uint[] { 7, 5, 1 }[step - 4]) : DefaultLadder.Level(step <= 3 ? step : step == 7 ? 5 : 6);

        public static OfflineCell RunCell(int entities, int step, int rep, int simSeconds, double movingFraction, int stateMinMs = 1000, int flicker = 0)
        {
            var pc = new ProducerConfig { Entities = entities, MovingFraction = movingFraction, Flicker = flicker };
            long simClock = 0;
            var world = new SyntheticWorld(1000 + rep);
            int others = entities - 1, a = others * 40 / 100, p = others * 30 / 100, v = others * 20 / 100;
            world.Populate(a, p, v, others - a - p - v);
            if (movingFraction < 1)
            {
                var movable = world.Objects.Where(o => o.Moving).ToList();
                for (int i = 0; i < movable.Count; i++) { if ((i + 0.5) / movable.Count > movingFraction) { movable[i].Moving = false; movable[i].Vx = 0; movable[i].Vy = 0; } }
            }

            world.AddClockProbe(() => simClock);
            world.AfterStep = new WorldScript(world, pc, 1000 + rep).Step;
            var core = new ProducerCore(new ProducerCoreOptions());
            var control = new Control { ControlSeq = 1, Params = ParamsOfStep(step), SnapshotIntervalFrames = 25, StateMinIntervalMs = (uint)stateMinMs, MaxEntities = (uint)Math.Min(4096, Math.Max(1000, entities)), RotationIntervalS = 900 };
            core.OnRelayHello(new RelayHello { Control = control }, 0);
            var cell = new OfflineCell { Entities = entities, Step = step, StepLabel = StepLabels[step], Rep = rep, SimSeconds = simSeconds };
            long sampleTicks = 0, tickTicks = 0, encodeTicks = 0, bytes = 0;
            long frames = 0, messages = 0;
            double liveSum = 0;
            long liveSamples = 0;
            for (long t = 0; t <= simSeconds * 1000L; t += 20)
            {
                simClock = t;
                world.Step(20);
                long s0 = Stopwatch.GetTimestamp();
                long sampleHere = 0;
                core.Tick(t, () => { long a0 = Stopwatch.GetTimestamp(); var smp = world.TakeSample(); sampleHere = Stopwatch.GetTimestamp() - a0; return smp; });
                tickTicks += Stopwatch.GetTimestamp() - s0;
                sampleTicks += sampleHere;
                long e0 = Stopwatch.GetTimestamp();
                var data = core.TakeMessage(t);
                if (data != null)
                {
                    byte[] enc = Wire.Encode(new ProducerMessage { Data = data });
                    bytes += enc.Length; messages++; frames += data.Frames.Count;
                }

                encodeTicks += Stopwatch.GetTimestamp() - e0;
                if (t % 1000 == 0) { liveSum += core.Engine.LiveCount; liveSamples++; }
            }

            double ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
            double f = Math.Max(1, frames);
            cell.Frames = frames; cell.Messages = messages; cell.Bytes = bytes;
            cell.LiveEntities = liveSamples == 0 ? 0 : liveSum / liveSamples;
            cell.BytesPerSecond = bytes / (double)simSeconds;
            cell.BytesPerEntityFrame = frames > 0 && cell.LiveEntities > 0 ? bytes / (double)frames / cell.LiveEntities : 0;
            cell.BytesPerMessage = messages > 0 ? bytes / (double)messages : 0;
            // Cost is per frame built. Frames at step 7 are aggregates; at step 8 there are none (heartbeats only).
            double builtFrames = Math.Max(1, simSeconds * (step == 8 ? 0 : step <= 2 ? 5 : step <= 6 ? 1 : 0.5));
            cell.SampleMsPerFrame = ms(sampleTicks) / builtFrames;
            cell.EngineMsPerFrame = (ms(tickTicks) - ms(sampleTicks)) / builtFrames;
            cell.EncodeMsPerFrame = ms(encodeTicks) / builtFrames;
            cell.Fps = step == 8 ? 0 : step <= 2 ? 5 : step <= 6 ? 1 : 0.5;
            if (step == 8) { cell.SampleMsPerFrame = cell.EngineMsPerFrame = cell.EncodeMsPerFrame = 0; } // paused: heartbeats only, no frames are built
            _ = f;
            return cell;
        }

        public static List<OfflineCell> Run(IEnumerable<int> entities, IEnumerable<int> steps, int simSeconds, int reps, double movingFraction, Action<string> log)
        {
            RunCell(100, 0, 0, 10, 1.0); // warm up the JIT
            var cells = new List<OfflineCell>();
            foreach (int n in entities)
            {
                foreach (int st in steps)
                {
                    RunCell(n, st, 0, 15, movingFraction); // tiered JIT warm-up for this size and step, not recorded
                    for (int r = 1; r <= reps; r++) { cells.Add(RunCell(n, st, r, simSeconds, movingFraction)); }
                    var last = cells.Where(c => c.Entities == n && c.Step == st).ToList();
                    log($"  N={n} {OfflineBench.StepLabels[st]}: {Stats.Median(last.Select(c => c.BytesPerSecond).ToList()):0} B/s, protocol {Stats.Median(last.Select(c => c.ProtocolMsPerFrame).ToList()):0.000} ms/frame");
                }
            }

            return cells;
        }

        public static string Markdown(List<OfflineCell> cells)
        {
            var sb = new StringBuilder();
            sb.AppendLine("| Entities | Step | Live | B/s per region | B per live entity-frame | B per message | Sample ms/frame (stand-in) | Engine ms/frame | Encode ms/frame | Protocol ms/frame | Protocol % of a core | Reps |");
            sb.AppendLine("| ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
            foreach (var g in cells.GroupBy(c => (c.Entities, c.Step)).OrderBy(g => g.Key.Entities).ThenBy(g => g.Key.Step))
            {
                string Med(Func<OfflineCell, double> f, string fmt) { var v = g.Select(f).ToList(); return $"{Stats.Median(v).ToString(fmt, CultureInfo.InvariantCulture)}"; }
                string Spread(Func<OfflineCell, double> f, string fmt) { var v = g.Select(f).ToList(); return $"{Stats.Median(v).ToString(fmt, CultureInfo.InvariantCulture)} ({v.Min().ToString(fmt, CultureInfo.InvariantCulture)}-{v.Max().ToString(fmt, CultureInfo.InvariantCulture)})"; }
                sb.AppendLine($"| {g.Key.Entities} | {g.First().StepLabel} | {Med(c => c.LiveEntities, "0")} | {Med(c => c.BytesPerSecond, "0")} | {Med(c => c.BytesPerEntityFrame, "0.0")} | {Med(c => c.BytesPerMessage, "0")} | {Spread(c => c.SampleMsPerFrame, "0.000")} | {Spread(c => c.EngineMsPerFrame, "0.000")} | {Spread(c => c.EncodeMsPerFrame, "0.000")} | {Spread(c => c.ProtocolMsPerFrame, "0.000")} | {Spread(c => c.ProtocolPercentOfCore, "0.00")} | {g.Count()} |");
            }

            return sb.ToString();
        }

        public static string Csv(List<OfflineCell> cells)
        {
            var sb = new StringBuilder("entities,step,label,rep,sim_s,frames,messages,bytes,live,bytes_per_s,bytes_per_entity_frame,bytes_per_message,sample_ms,engine_ms,encode_ms,fps\n");
            foreach (var c in cells)
            {
                sb.AppendLine(string.Join(",", c.Entities, c.Step, "\"" + c.StepLabel + "\"", c.Rep, c.SimSeconds, c.Frames, c.Messages, c.Bytes,
                    c.LiveEntities.ToString("0.#", CultureInfo.InvariantCulture), c.BytesPerSecond.ToString("0.#", CultureInfo.InvariantCulture), c.BytesPerEntityFrame.ToString("0.###", CultureInfo.InvariantCulture),
                    c.BytesPerMessage.ToString("0.#", CultureInfo.InvariantCulture), c.SampleMsPerFrame.ToString("0.0000", CultureInfo.InvariantCulture), c.EngineMsPerFrame.ToString("0.0000", CultureInfo.InvariantCulture),
                    c.EncodeMsPerFrame.ToString("0.0000", CultureInfo.InvariantCulture), c.Fps));
            }

            return sb.ToString();
        }
    }
}
