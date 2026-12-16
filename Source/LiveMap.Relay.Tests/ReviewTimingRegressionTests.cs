using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Anaximander.LiveMap.Relay.Tests
{
    /// <summary>
    /// Regression test H-2 (see <see cref="ReviewRegressionTests"/>), in a fixture of its own because it asserts a per-frame time
    /// bound while four builder threads run: any other test using the CPU at the same time would be measured with it, so the fixture runs alone.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class ReviewTimingRegressionTests
    {
        [Test]
        public void H2_PerFrameCostAtTenThousandSubscribersIsSmallAndAcceptIsNotBlockedByBuilds()
        {
            var options = new RelayOptions();
            var hub = new RegionHub(Guid.NewGuid(), 1, 1, options);
            hub.BeginSession(1);
            var e = DefaultLadder.Level(0);
            var states = Enumerable.Range(1, 200).Select(i => new EntityState { Index = (uint)i, Op = Op.Added, Kind = EntityKind.Avatar }).ToList();
            var motion = MotionBlob.Write(Enumerable.Range(1, 200).Select(i => new MotionRecord((uint)i, i * 100, i * 100, 100, 0, 0, 0)).ToList(), Layout.Full);
            hub.Accept(1, new RegionData { MessageSeq = 1, ControlSeq = 1, Effective = e, Frames = { new Frame { FrameSeq = 1, TMs = 0, Kind = FrameKind.Snapshot, Epoch = 1, States = states, Motion = motion } } }, 100, 0, out _);
            var subs = new List<SubRegion>();
            for (int i = 0; i < 10_000; i++)
            {
                var s = new SubRegion(hub, null);
                hub.AddSub(s);
                subs.Add(s);
            }

            var ctx = new DeliveryContext(StreamBuilder.FloorForZoom(1), 0);
            foreach (var s in subs) { StreamBuilder.Build(s, hub, ctx); }

            // Builders run on other threads the whole time; Accept must not wait behind them.
            using var stop = new CancellationTokenSource();
            var builders = Enumerable.Range(0, 4).Select(w => Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    for (int i = w; i < subs.Count && !stop.IsCancellationRequested; i += 4) { StreamBuilder.Build(subs[i], hub, ctx); }
                }
            })).ToArray();
            double worst = 0, total = 0;
            for (int f = 2; f < 52; f++)
            {
                var recs = MotionBlob.Write(Enumerable.Range(1, 200).Select(i => new MotionRecord((uint)i, i * 100 + f, i * 100, 100, 0, 0, 0)).ToList(), Layout.Full);
                var sw = Stopwatch.StartNew();
                hub.Accept(1, new RegionData { MessageSeq = (ulong)f, ControlSeq = 1, Effective = e, Frames = { new Frame { FrameSeq = (ulong)f, TMs = (ulong)f * 200, Kind = FrameKind.Delta, Epoch = 1, Motion = recs } } }, 2300, f * 200, out _);
                hub.TrimByCursors();
                double ms = sw.Elapsed.TotalMilliseconds;
                worst = Math.Max(worst, ms);
                total += ms;
                Thread.Sleep(5);
            }

            stop.Cancel();
            Task.WaitAll(builders);
            TestContext.Out.WriteLine($"10,000 subscribers: Accept + trim per frame worst {worst:F2} ms, mean {total / 50:F2} ms (frame interval 200 ms)");
            Assert.That(worst, Is.LessThan(40), "well under the 200 ms frame interval, with builders running");
            Assert.That(total / 50, Is.LessThan(5));
        }
    }
}
