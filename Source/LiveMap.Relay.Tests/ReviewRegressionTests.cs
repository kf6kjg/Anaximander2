using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Anaximander.LiveMap.Relay.Tests
{
    /// <summary>
    /// Regression tests for review 02 (docs/execution/brief-03-review-02-findings.md), converted from its probes
    /// (artifacts/brief-03-review/Probe). Each failed before its fix; dispositions in docs/live-map/stage-cd-review-dispositions.md.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class ReviewRegressionTests
    {
        private static RelayOptions Opts(bool adaptive = false, int staleMs = 4000, int delayMs = 0) => TestRelay.Options(o => new RelayOptions
        {
            KeyDigests = o.KeyDigests, Port = 0, AttemptIntervalMs = 0, MaxSubscribersPerAddress = 1000, AdaptiveQuality = adaptive,
            StaleGraceMs = staleMs, TileDotCap = 2000, DelayMs = delayMs, TakeoverSilenceMs = 500, ProducerSilenceMs = 15_000,
        });

        private static async Task HideAfterTwoMoves(HandProducer p, Params e)
        {
            await p.Data(e, HandProducer.Move(200, 1, 7, 129 * 256));
            await Task.Delay(220);
            await p.Data(e, HandProducer.Move(400, 1, 7, 130 * 256));
            await Task.Delay(220);
            await p.Data(e, HandProducer.Hide(600, 1, 7)); // hidden at t=600, before the zoom-3 subscriber's 1 s multiple
        }

        private static async Task<(TestSubscriber Far, TestSubscriber Near)> Watch(TestRelay relay, uint x, uint y)
        {
            var far = await TestSubscriber.ConnectAsync(relay.Base);   // zoom 3: resampled to 1 s
            await far.SubscribeAsync(3, x / 4 * 4, y / 4 * 4, x / 4 * 4, y / 4 * 4);
            var near = await TestSubscriber.ConnectAsync(relay.Base);  // zoom 1: the producer's interval
            await near.SubscribeAsync(1, x, y, x, y);
            Assert.That(await Wait.For(() => far.Region(x, y)?.Stream.Live.ContainsKey(7) == true && near.Region(x, y)?.Stream.Live.ContainsKey(7) == true), Is.True);
            return (far, near);
        }

        // ---------------------------------------------------------------- H-1

        [Test]
        public async Task H1_AHideHeldByResamplingReachesEverySubscriberBeforeTheStaleStatus()
        {
            await using var relay = await TestRelay.StartAsync(Opts());
            var e = DefaultLadder.Level(0);
            var p = await HandProducer.Open(relay.Base, Guid.NewGuid(), 100, 100);
            await p.Data(e, HandProducer.Snapshot(0, 1, 7));
            var (far, near) = await Watch(relay, 100, 100);
            await using var f = far;
            await using var n = near;
            await HideAfterTwoMoves(p, e);
            Assert.That(await Wait.For(() => near.Region(100, 100)?.Stream.Live.ContainsKey(7) == false), Is.True);
            await Task.Delay(300);
            p.Ws.Abort(); // connection lost: the region goes stale
            Assert.That(await Wait.For(() => far.Region(100, 100)?.Status == 1, 3000), Is.True);
            Assert.That(far.Region(100, 100).Stream.Live.ContainsKey(7), Is.False, "the hidden avatar is gone before or with the stale status");
            Assert.That(far.Clean && near.Clean, Is.True, far.Problems + near.Problems);
            await p.DisposeAsync();
        }

        [Test]
        public async Task H1_AHideHeldByResamplingSurvivesATakeoverByAHeartbeatOnlySession()
        {
            await using var relay = await TestRelay.StartAsync(Opts());
            var e = DefaultLadder.Level(0);
            var region = Guid.NewGuid();
            var p = await HandProducer.Open(relay.Base, region, 104, 104);
            await p.Data(e, HandProducer.Snapshot(0, 1, 7));
            var (far, near) = await Watch(relay, 104, 104);
            await using var f = far;
            await using var n = near;
            await HideAfterTwoMoves(p, e);
            await Task.Delay(700); // the old session falls silent past the (test) takeover silence
            var q = await HandProducer.Open(relay.Base, region, 104, 104); // supersedes it, then sends only a heartbeat
            await q.Send(new ProducerMessage { Data = new RegionData { MessageSeq = 1, ControlSeq = 1, Effective = e } });
            q.Seq = 1;
            Assert.That(await Wait.For(() => far.Region(104, 104)?.Status == 1, 3000), Is.True, "stale until the new session's first frame");
            await Task.Delay(500);
            Assert.That(far.Region(104, 104).Stream.Live.ContainsKey(7), Is.False);
            Assert.That(far.Clean && near.Clean, Is.True, far.Problems + near.Problems);
            await p.DisposeAsync();
            await q.DisposeAsync();
        }

        [Test]
        public async Task H1_ADelayedHideIsAppliedAtOnceWhenTheSessionEnds()
        {
            await using var relay = await TestRelay.StartAsync(Opts(delayMs: 1500));
            var e = DefaultLadder.Level(0);
            var p = await HandProducer.Open(relay.Base, Guid.NewGuid(), 108, 108);
            await p.Data(e, HandProducer.Snapshot(0, 1, 7, 8));
            var (far, near) = await Watch(relay, 108, 108);
            await using var f = far;
            await using var n = near;
            await p.Data(e, HandProducer.Move(200, 1, 8, 140 * 256));
            await Task.Delay(220);
            await p.Data(e, HandProducer.Hide(400, 1, 7)); // still in the delay buffer
            await Task.Delay(100);
            p.Ws.Abort(); // the buffered data is dropped, its hide is not
            Assert.That(await Wait.For(() => far.Region(108, 108)?.Status == 1 && near.Region(108, 108)?.Status == 1, 3000), Is.True);
            foreach (var s in new[] { far, near })
            {
                Assert.That(s.Region(108, 108).Stream.Live.ContainsKey(7), Is.False, "never lost");
                Assert.That(s.Region(108, 108).Stream.Live.ContainsKey(8), Is.True, "only ends are applied; other buffered data is dropped");
                Assert.That(s.Clean, Is.True, s.Problems);
            }

            await p.DisposeAsync();
        }

        // ---------------------------------------------------------------- H-2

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

        // ---------------------------------------------------------------- M-1

        [Test]
        public async Task M1_ABacklogBurstOfACompliantProducerIsNotARateViolation()
        {
            await using var relay = await TestRelay.StartAsync(Opts());
            var e = DefaultLadder.Level(0);
            var p = await HandProducer.Open(relay.Base, Guid.NewGuid(), 110, 110);
            await Task.Delay(5000); // five seconds of frames held in the kernel during a network stall, delivered at once
            await p.Data(e, HandProducer.Snapshot(0, 1, 7));
            for (int i = 1; i < 25; i++) { await p.Data(e, HandProducer.Move((ulong)i * 200, 1, 7, (128 + i) * 256)); }
            await Task.Delay(1000);
            Assert.That(p.CloseStatus, Is.Null, "still open");
            await p.DisposeAsync();
        }

        [Test]
        public async Task M1_ProducerTimeCannotRunAheadOfTheRelaysClock()
        {
            await using var relay = await TestRelay.StartAsync(Opts());
            var e = DefaultLadder.Level(0);
            var p = await HandProducer.Open(relay.Base, Guid.NewGuid(), 112, 112);
            // 15 s of producer time sent within a second (keeps 20 messages per second): frames from the future.
            await p.Data(e, HandProducer.Snapshot(0, 1, 7, 8));
            for (int i = 1; i < 18; i++)
            {
                var f = i % 2 == 0 ? HandProducer.Move((ulong)i * 1000, 1, 7, 128 * 256 + i) : HandProducer.Move((ulong)i * 1000, 1, 8, 128 * 256 + i);
                await p.Data(e, f);
                await Task.Delay(55);
            }

            Assert.That(await Wait.For(() => p.CloseStatus != null, 3000), Is.True);
            Assert.That(p.CloseStatus, Is.EqualTo(4004));
            await p.DisposeAsync();
        }

        // ---------------------------------------------------------------- M-2

        [Test]
        public async Task M2_AZoomFlippingSubscriberCannotFlipTheProducer()
        {
            await using var relay = await TestRelay.StartAsync(TestRelay.Options(o => new RelayOptions
            {
                KeyDigests = o.KeyDigests, Port = 0, AttemptIntervalMs = 0, MaxSubscribersPerAddress = 1000, AdaptiveQuality = true, EvaluateMs = 200,
            }));
            await using var producers = new Producers();
            var g = Guid.NewGuid();
            var sp = producers.Start(relay.Base, g, 120, 120, Producers.World(5, 3, 3, 0, 0));
            await using var sub = await TestSubscriber.ConnectAsync(relay.Base);
            Assert.That(await Wait.For(() => relay.Core.Registry.CurrentSession(g)?.Active == true), Is.True);
            var start = Environment.TickCount64;
            int i = 0;
            while (Environment.TickCount64 - start < 20_000)
            {
                uint zoom = (i++ % 2 == 0) ? 1u : 5u;
                uint step = 1u << (int)(zoom - 1);
                uint x = 120 / step * step;
                await sub.SubscribeAsync(zoom, x, x, x, x);
                await Task.Delay(260);
            }

            var conn = relay.Core.Registry.CurrentSession(g);
            var model = (ProducerSessionModel)typeof(ProducerConnection).GetField("_model", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(conn);
            var controls = (System.Collections.IDictionary)typeof(ProducerSessionModel).GetField("_controls", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(model);
            TestContext.Out.WriteLine($"20 s of zoom flipping: newest control {conn.NewestControl.ControlSeq}, retained {controls.Count}");
            Assert.That(controls.Count, Is.LessThan(5), "the session keeps only controls that can still be named");
            Assert.That(conn.NewestControl.ControlSeq, Is.LessThanOrEqualTo(3u), "a need that never holds still does not reach the producer");
            Assert.That(sp.Connections, Is.EqualTo(1));
        }

        // ---------------------------------------------------------------- M-3

        [Test]
        public void M3_RecoveryOf200RegionsTakesAboutTheDocumentedTime()
        {
            var policy = new QualityPolicy(new QualitySettings());
            var regions = Enumerable.Range(0, 200).Select(i => new RegionDemand(new Guid(i, 0, 0, new byte[8]), 1, 0, 1000)).ToList();
            long now = 1_000_000;
            var over = new Gauges(0.99, 1e12, 0); // inbound evidence: producers are stepped down
            IReadOnlyDictionary<Guid, int> steps = null;
            int rounds = 0;
            while ((steps == null || steps.Values.Any(v => v < Ladder.MaxStep)) && rounds < 10_000)
            {
                steps = policy.Evaluate(now, over, regions);
                now += 1000;
                rounds++;
            }

            var clear = new Gauges(0.1, 0, 0);
            long t0 = now;
            rounds = 0;
            while (steps.Values.Any(v => v > 0) && rounds < 100_000)
            {
                steps = policy.Evaluate(now, clear, regions);
                now += 1000;
                rounds++;
            }

            long seconds = (now - t0) / 1000;
            TestContext.Out.WriteLine($"200 regions back to level 0 after {seconds} s clear");
            Assert.That(seconds, Is.LessThan(8 * 30 + 30 + 60), "one step per 30 s per region, after 30 s clear");
        }

        // ---------------------------------------------------------------- M-4

        [Test]
        public async Task M4_KindsFlipsAndResyncFloodsAreBoundedPerConnection()
        {
            await using var relay = await TestRelay.StartAsync(TestRelay.Options(o => new RelayOptions
            {
                KeyDigests = o.KeyDigests, Port = 0, AttemptIntervalMs = 0, MaxSubscribersPerAddress = 1000, AdaptiveQuality = false, StreamStartsPerSecond = 10,
            }));
            await using var producers = new Producers();
            for (uint i = 0; i < 16; i++)
            {
                producers.Start(relay.Base, Guid.NewGuid(), 200 + i % 4, 200 + i / 4, Producers.World(80 + (int)i, 2, 1, 1, 0, moving: false));
            }

            await using var sub = await TestSubscriber.ConnectAsync(relay.Base);
            await sub.SubscribeAsync(3, 200, 200, 200, 200); // one zoom-3 tile: 4 x 4 regions
            Assert.That(await Wait.For(() => { lock (sub.Gate) { return sub.Model.Regions.Count == 16 && sub.Model.Regions.Values.All(r => r.Stream.HasFrame); } }, 15000), Is.True);
            int Starts() { lock (sub.Gate) { return sub.Messages.SelectMany(m => m.Regions).Count(u => u.Frames.Count > 0 && u.Frames[0].FrameSeq == 1); } }
            int before = Starts();
            var start = Environment.TickCount64;
            for (int i = 0; i < 8; i++)
            {
                // A kinds flip restarts every stream, and a Resync per region (the most the protocol allows: one per region per second).
                await sub.SubscribeAsync(3, 200, 200, 200, 200, (uint)(i % 2 == 0 ? 1 : 2));
                for (uint r = 0; r < 16; r++) { await sub.ResyncAsync(200 + r % 4, 200 + r / 4); }
                await Task.Delay(1100);
            }

            double seconds = (Environment.TickCount64 - start) / 1000.0;
            int starts = Starts() - before;
            TestContext.Out.WriteLine($"{starts} stream starts in {seconds:F1} s (budget 10/s, burst 40)");
            Assert.That(starts, Is.LessThanOrEqualTo(10 * seconds + 40 + 10), "stream starts stay within the per-connection budget");
            Assert.That(sub.Ended, Is.False);
            // A flood of cheap messages beyond MessagesPerSecond closes (4004).
            try
            {
                for (int i = 0; i < 600 && !sub.Ended; i++) { await sub.ResyncAsync(9999, 9999); }
            }
            catch (System.Net.WebSockets.WebSocketException)
            {
                // the relay closed the connection mid-flood
            }

            Assert.That(await Wait.For(() => sub.CloseStatus != null, 3000), Is.True);
            Assert.That(sub.CloseStatus, Is.EqualTo(4004));
        }

        // ---------------------------------------------------------------- M-5

        [Test]
        public async Task M5_OutboundPressureMakesSubscribersCoarserNotProducers()
        {
            var q = new QualitySettings
            {
                CpuFraction = 0, InboundBytesPerSecond = 50 * 1024 * 1024, OutboundBytesPerSecond = 30_000, ClearFraction = 0.7,
                DownIntervalMs = 600, UpClearMs = 60_000, UpIntervalMs = 60_000, NeedDwellMs = 0,
            };
            await using var relay = await TestRelay.StartAsync(TestRelay.Options(o => new RelayOptions
            {
                KeyDigests = o.KeyDigests, Port = 0, AttemptIntervalMs = 0, MaxSubscribersPerAddress = 1000, Quality = q, EvaluateMs = 250, TileDotCap = 1_000_000,
            }));
            await using var producers = new Producers();
            var g = Guid.NewGuid();
            producers.Start(relay.Base, g, 300, 300, Producers.World(90, 0, 120, 0, 0)); // ~7 KB/s per subscriber at level 0
            var subs = new List<TestSubscriber>();
            for (int i = 0; i < 12; i++)
            {
                var s = await TestSubscriber.ConnectAsync(relay.Base);
                await s.SubscribeAsync(1, 300, 300, 300, 300);
                subs.Add(s);
            }

            try
            {
                Assert.That(await Wait.For(() => relay.Core.Subscribers.Any(x => x.PressureStep > 0), 15000), Is.True, "subscribers are made coarser: " + relay.Core.LastGauges.OutboundBytesPerSecond);
                await Task.Delay(3000);
                Assert.That(relay.Core.Policy.LoadStepOf(g), Is.EqualTo(0), "the producer is not stepped down for subscriber load");
                Assert.That(relay.Core.Registry.CurrentSession(g).CurrentStep, Is.LessThan(Ladder.MaxStep), "never paused");
                Assert.That(subs.All(x => x.Clean), Is.True, string.Join("", subs.Select(x => x.Problems)));
            }
            finally
            {
                foreach (var s in subs) { await s.DisposeAsync(); }
            }
        }

        // ---------------------------------------------------------------- M-6

        [Test]
        public async Task M6_BadKeysThroughAProxyNeverLockOutAValidKey()
        {
            await using var relay = await TestRelay.StartAsync(TestRelay.Options(o => new RelayOptions
            {
                KeyDigests = o.KeyDigests, Port = 0, AttemptIntervalMs = 0, RejectedKeysPerMinute = 10, MaxSubscribersPerAddress = 1000,
            }));
            for (int i = 0; i < 15; i++)
            {
                var r = await Http.TryUpgradeAsync(Http.Producer(relay.Base, Guid.NewGuid()), key: "guess-" + i);
                Assert.That(r.Status, Is.EqualTo(i < 10 ? 403 : 429), "failures are limited per address");
            }

            var ok = await Http.TryUpgradeAsync(Http.Producer(relay.Base, Guid.NewGuid()), key: TestRelay.Key);
            Assert.That(ok.Status, Is.EqualTo(101), "a valid key from the same address is never refused by the failure limiter");
            ok.Socket.Abort();
            ok.Socket.Dispose();
            using var raw = await RawClient.UpgradeAsync(relay.Http, "/" + Constants.SubscriberPath, RawClient.WebSocketHeaders(authorization: null, extra: "X-Forwarded-For: 198.51.100.7"));
            Assert.That(await Wait.For(() => relay.Logs.All.Contains("Listener.TrustedProxies")), Is.True, "a warning once forwarding headers come from an untrusted peer");
        }

        // ---------------------------------------------------------------- L-1, L-3, L-7

        [Test]
        public async Task L1_AFailedUpgradeReleasesItsClaim()
        {
            await using var relay = await TestRelay.StartAsync(Opts());
            var region = Guid.NewGuid();
            relay.Core.AcceptHook = () => throw new OperationCanceledException("test");
            var first = await Http.TryUpgradeAsync(Http.Producer(relay.Base, region));
            first.Socket?.Abort();
            relay.Core.AcceptHook = null;
            Assert.That(await Wait.For(() => relay.Core.Registry.ProducerConnections == 0), Is.True, "the claim was released");
            var p = await HandProducer.Open(relay.Base, region, 140, 140);
            Assert.That(relay.Core.Registry.CurrentSession(region), Is.Not.Null, "the region can be claimed again (no permanent 409)");
            await p.DisposeAsync();
        }

        [Test]
        public void L3_TheDelayBufferCountsDecodedObjects()
        {
            var states = Enumerable.Range(1, 1000).Select(i => new EntityState { Index = (uint)i, Op = Op.Removed }).ToList();
            var d = new RegionData { MessageSeq = 1, ControlSeq = 1, Effective = DefaultLadder.Level(0), Frames = { new Frame { FrameSeq = 1, TMs = 1, Epoch = 1, States = states } } };
            int wire = Wire.Encode(new ProducerMessage { Data = d }).Length;
            int held = RegionHub.DecodedEstimate(d, wire);
            TestContext.Out.WriteLine($"wire {wire} B, counted {held} B ({(double)held / wire:F1}x)");
            Assert.That(held, Is.GreaterThan(4 * wire), "the review measured about 4.6x for state churn");
        }

        [TestCase("203.0.113.9", new[] { "10.0.0.1" }, "198.51.100.7, 203.0.113.9", "203.0.113.9")] // an untrusted peer's header is ignored
        [TestCase("10.0.0.1", new[] { "10.0.0.1" }, "198.51.100.7, 203.0.113.9", "203.0.113.9")] // the rightmost untrusted hop, not the leftmost
        [TestCase("10.0.0.1", new[] { "10.0.0.1", "10.0.0.2" }, "198.51.100.7, 10.0.0.2", "198.51.100.7")]
        [TestCase("10.0.0.1", new[] { "10.0.0.1" }, "198.51.100.7:4711", "198.51.100.7")]
        [TestCase("10.0.0.1", new[] { "10.0.0.1" }, "[2001:db8::1]:443", "2001:db8::/64")]
        [TestCase("10.0.0.1", new[] { "10.0.0.1" }, "unknown", "10.0.0.1")]
        [TestCase("10.0.0.1", new string[0], "198.51.100.7", "10.0.0.1")]
        public void L7_ForwardedChainsAreWalkedFromTheRight(string peer, string[] trusted, string xff, string expected)
        {
            var chain = ClientAddress.ParseXForwardedFor(xff);
            var t = trusted.Select(System.Net.IPAddress.Parse).ToList();
            var client = ClientAddress.Resolve(System.Net.IPAddress.Parse(peer), chain, t);
            Assert.That(ClientAddress.Key(client), Is.EqualTo(expected));
        }

        [Test]
        public void L7_Rfc7239ForwardedIsParsed()
        {
            var chain = ClientAddress.ParseForwarded("for=192.0.2.60;proto=http, for=\"[2001:db8:cafe::17]:4711\", for=_hidden");
            Assert.That(chain[0].ToString(), Is.EqualTo("192.0.2.60"));
            Assert.That(chain[1].ToString(), Is.EqualTo("2001:db8:cafe::17"));
            Assert.That(chain[2], Is.Null);
        }

        // ---------------------------------------------------------------- L-5

        [Test]
        public async Task L5_JoiningManyRegionsIsNotSlowness()
        {
            await using var relay = await TestRelay.StartAsync(TestRelay.Options(o => new RelayOptions
            {
                KeyDigests = o.KeyDigests, Port = 0, AttemptIntervalMs = 0, MaxSubscribersPerAddress = 1000, OutputBytesPerSecond = 20_000, TileDotCap = 1_000_000,
                Quality = new QualitySettings { CpuFraction = 0, InboundBytesPerSecond = 0, OutboundBytesPerSecond = 0 },
            }));
            await using var producers = new Producers();
            for (uint i = 0; i < 16; i++)
            {
                producers.Start(relay.Base, Guid.NewGuid(), 400 + i % 4, 400 + i / 4, Producers.World(100 + (int)i, 0, 150, 0, 0, moving: false));
            }

            await Task.Delay(1500);
            await using var sub = await TestSubscriber.ConnectAsync(relay.Base);
            await sub.SubscribeAsync(3, 400, 400, 400, 400); // 16 regions of 150 static entities: about 50 KB of snapshots at once
            Assert.That(await Wait.For(() => { lock (sub.Gate) { return sub.Model.Regions.Count == 16 && sub.Model.Regions.Values.All(r => r.Stream.HasFrame); } }, 15000), Is.True);
            await Task.Delay(3000);
            Assert.That(relay.Core.Subscribers.Single().PressureStep, Is.EqualTo(0), "the relay's own join burst does not make the subscriber coarser");
        }

        // ---------------------------------------------------------------- M-7

        [Test]
        public async Task M7_AnOptOutHideHasTheShapeOfAPlainRemoval()
        {
            static async Task<List<string>> Shapes(bool optOut)
            {
                var c = DefaultLadder.DefaultControl(1);
                c.Params = DefaultLadder.Level(1);
                await using var relay = await TestRelay.StartAsync(TestRelay.Options(o => new RelayOptions
                {
                    KeyDigests = o.KeyDigests, Port = 0, AttemptIntervalMs = 0, MaxSubscribersPerAddress = 1000, AdaptiveQuality = false, InitialControl = c,
                }));
                var e = DefaultLadder.Level(1); // 200 ms, 5 frames per message
                var p = await HandProducer.Open(relay.Base, Guid.NewGuid(), 130, 130);
                await using var sub = await TestSubscriber.ConnectAsync(relay.Base);
                await sub.SubscribeAsync(1, 130, 130, 130, 130);
                await p.Data(e, HandProducer.Snapshot(0, 1, 7, 8), HandProducer.Move(200, 1, 7, 1), HandProducer.Move(400, 1, 7, 2), HandProducer.Move(600, 1, 7, 3), HandProducer.Move(800, 1, 7, 4));
                await Task.Delay(1000);
                await p.Data(e, HandProducer.Move(1000, 1, 7, 5), HandProducer.Move(1200, 1, 7, 6), HandProducer.Move(1400, 1, 7, 7), HandProducer.Move(1600, 1, 7, 8), HandProducer.Move(1800, 1, 7, 9));
                await Task.Delay(400);
                if (optOut)
                {
                    // An opt-out hide ends the batch early: two frames, the second hides entity 8. The next batch follows on time.
                    await p.Data(e, HandProducer.Move(2000, 1, 7, 10), HandProducer.Hide(2200, 1, 8));
                    await Task.Delay(1200);
                    await p.Data(e, HandProducer.Move(2400, 1, 7, 11), HandProducer.Move(2600, 1, 7, 12), HandProducer.Move(2800, 1, 7, 13), HandProducer.Move(3000, 1, 7, 14), HandProducer.Move(3200, 1, 7, 15));
                }
                else
                {
                    // A derez: the removal waits for the batch.
                    await Task.Delay(600);
                    await p.Data(e, HandProducer.Move(2000, 1, 7, 10), HandProducer.Remove(2200, 1, 8), HandProducer.Move(2400, 1, 7, 11), HandProducer.Move(2600, 1, 7, 12), HandProducer.Move(2800, 1, 7, 13));
                    await Task.Delay(600);
                    await p.Data(e, HandProducer.Move(3000, 1, 7, 14), HandProducer.Move(3200, 1, 7, 15), HandProducer.Move(3400, 1, 7, 16), HandProducer.Move(3600, 1, 7, 17), HandProducer.Move(3800, 1, 7, 18));
                }

                await Task.Delay(1200);
                Assert.That(sub.Clean, Is.True, sub.Problems);
                Assert.That(sub.Region(130, 130).Stream.Live.ContainsKey(8), Is.False);
                // Shapes while the session is live (its end flushes whatever is pending, H-1, which is not about hides).
                var shapes = sub.Updates(130, 130).Where(u => u.Frames.Count > 0).Skip(1)
                    .Select(u => u.Frames.Count + (u.Frames.Any(f => f.States.Any(s => s.Op == Op.Removed)) ? "R" : "")).ToList();
                await p.DisposeAsync();
                return shapes;
            }

            var hide = await Shapes(optOut: true);
            var plain = await Shapes(optOut: false);
            TestContext.Out.WriteLine($"opt-out hide: {string.Join(" ", hide)}; plain removal: {string.Join(" ", plain)}");
            Assert.That(hide.Single(x => x.EndsWith("R")), Is.EqualTo(plain.Single(x => x.EndsWith("R"))), "the update carrying the removal has the same shape");
            Assert.That(hide.All(x => x.StartsWith("5")), Is.True, "every update is a whole batch on the delivered cadence");
        }
    }
}
