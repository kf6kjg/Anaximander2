using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using NUnit.Framework;

namespace Anaximander.LiveMap.Relay.Tests
{
    /// <summary>
    /// Regression tests for review 03 (docs/execution/brief-03-review-03-findings.md), converted from its probes P1 to P8
    /// (artifacts/brief-03-review/Probe3). Each failed before its fix; dispositions in docs/live-map/stage-cd-review-dispositions.md.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class Review03RegressionTests
    {
        private static ulong _seq;

        private static RegionData Msg(Params e, params Frame[] f)
        {
            ulong fs = 0;
            foreach (var x in f) { x.FrameSeq = ++fs + _seq * 100; }
            return new RegionData { MessageSeq = ++_seq, ControlSeq = 1, Effective = e, Frames = f.ToList() };
        }

        /// <summary>A minimal subscriber view: live set per stream, status, last aggregate.</summary>
        private sealed class View
        {
            public uint Stream;
            public uint Status;
            public HashSet<uint> Live = new HashSet<uint>();
            public byte[] Aggregate;
            public List<string> Log = new List<string>();

            public void Apply(RegionUpdate u)
            {
                if (u == null) { Log.Add("null"); return; }
                if (u.Stream != Stream) { Live.Clear(); Aggregate = null; Stream = u.Stream; }
                Status = u.Status;
                foreach (var f in u.Frames)
                {
                    if (f.Kind == FrameKind.Snapshot) { Live = new HashSet<uint>(f.States.Select(s => s.Index)); }
                    else if (f.Kind == FrameKind.Aggregate) { Aggregate = f.Aggregate; }
                    else
                    {
                        foreach (var s in f.States)
                        {
                            if (s.Op == Op.Added) { Live.Add(s.Index); }
                            else if (s.Op == Op.Removed) { Live.Remove(s.Index); }
                        }
                    }
                }

                Log.Add($"stream {u.Stream} status {u.Status} frames {u.Frames.Count} live [{string.Join(",", Live)}] agg {(Aggregate == null ? "-" : Aggregate.Sum(b => (int)b).ToString())}");
            }
        }

        // ------------------------------------------------------------------ H-1 residue: NeedNewStream + heartbeat-only takeover

        [Test]
        public void P1_PendingRestartDuringHeartbeatOnlyTakeoverKeepsAHiddenEntityLive()
        {
            var hub = new RegionHub(Guid.NewGuid(), 1, 1, new RelayOptions());
            hub.BeginSession(1);
            var e = DefaultLadder.Level(0);
            hub.Accept(1, Msg(e, HandProducer.Snapshot(0, 1, 7, 8)), 100, 0, out _);
            var s = new SubRegion(hub, null);
            hub.AddSub(s);
            var ctx = new DeliveryContext(StreamBuilder.FloorForZoom(1), 0);
            var v = new View();
            v.Apply(StreamBuilder.Build(s, hub, ctx));
            Assert.That(v.Live, Does.Contain(7u));

            // The sender is busy (a slow send) while: the producer hides 7, falls silent, is superseded by a session that sends a heartbeat.
            hub.Accept(1, Msg(e, HandProducer.Hide(200, 1, 7)), 50, 200, out _);
            s.NeedNewStream = true; // a Resync or a kinds change the sender picks up in the same round
            hub.BeginSession(2);
            hub.Accept(2, new RegionData { MessageSeq = 1, ControlSeq = 1, Effective = e }, 30, 1000, out _);
            for (int i = 0; i < 3; i++) { v.Apply(StreamBuilder.Build(s, hub, ctx)); }
            TestContext.Out.WriteLine(string.Join("\n", v.Log));
            Assert.That(v.Live.Contains(7) == false || v.Status == 1, Is.True, "the hide or the stale status reaches the stream (R2-1)");
        }

        // ------------------------------------------------------------------ H-1 residue: aggregate streams

        [Test]
        public void P2_AggregateStreamGoesStaleStillCountingAHiddenAvatar()
        {
            var hub = new RegionHub(Guid.NewGuid(), 1, 1, new RelayOptions());
            hub.BeginSession(1);
            var e = DefaultLadder.Level(0);
            hub.Accept(1, Msg(e, HandProducer.Snapshot(0, 1, 7)), 100, 0, out _);
            var s = new SubRegion(hub, null);
            hub.AddSub(s);
            var ctx = new DeliveryContext(StreamBuilder.FloorForZoom(5), 0); // 32 m aggregates every 2 s
            var v = new View();
            v.Apply(StreamBuilder.Build(s, hub, ctx));
            hub.Accept(1, Msg(e, HandProducer.Hide(200, 1, 7)), 50, 200, out _); // opt-out at t=200, next 2 s multiple at 2000
            v.Apply(StreamBuilder.Build(s, hub, ctx));
            hub.EndSession(1, false, 400, out _); // connection lost
            for (int i = 0; i < 3; i++) { v.Apply(StreamBuilder.Build(s, hub, ctx)); }
            TestContext.Out.WriteLine(string.Join("\n", v.Log));
            Assert.That(v.Status, Is.EqualTo(1));
            Assert.That(v.Aggregate.Sum(b => (int)b), Is.EqualTo(0), "the stale aggregate no longer counts the hidden avatar (R2-1 'every zoom')");
        }

        // ------------------------------------------------------------------ H-2: shared templates not counted

        [Test]
        public void P3_SharedDeltaTemplatesMultiplyTheWindowsMemory()
        {
            var hub = new RegionHub(Guid.NewGuid(), 1, 1, new RelayOptions());
            hub.BeginSession(1);
            var e = DefaultLadder.Level(0);
            const int n = 1000;
            var states = Enumerable.Range(1, n).Select(i => new EntityState { Index = (uint)i, Op = Op.Added, Kind = (uint)(1 + i % 4) }).ToList();
            var motion = MotionBlob.Write(Enumerable.Range(1, n).Select(i => new MotionRecord((uint)i, i * 50, i * 50, 100, 0, 0, 0)).ToList(), Layout.Full);
            hub.Accept(1, Msg(e, new Frame { TMs = 0, Kind = FrameKind.Snapshot, Epoch = 1, States = states, Motion = motion }), 1, 0, out _);
            var subs = new List<(SubRegion S, DeliveryContext C)>();
            var coarse = DefaultLadder.Level(2);
            coarse.FramesPerMessage = 1;
            foreach (var floor in new[] { DefaultLadder.Level(0), coarse })
            {
                for (uint k = 1; k <= 15; k++)
                {
                    var s = new SubRegion(hub, null);
                    hub.AddSub(s);
                    subs.Add((s, new DeliveryContext(floor, k)));
                }
            }

            foreach (var (s, c) in subs) { StreamBuilder.Build(s, hub, c); }
            for (int f = 1; f <= 20; f++)
            {
                var recs = MotionBlob.Write(Enumerable.Range(1, n).Select(i => new MotionRecord((uint)i, i * 50 + f, i * 50, 100, 0, 0, 0)).ToList(), Layout.Full);
                hub.Accept(1, Msg(e, new Frame { TMs = (ulong)f * 200, Kind = FrameKind.Delta, Epoch = 1, Motion = recs }), 1, f * 200, out _);
                foreach (var (s, c) in subs) { StreamBuilder.Build(s, hub, c); }
            }

            long counted = 0, merged = 0, variants = 0;
            foreach (var ev in hub.Events)
            {
                counted += ev.Bytes;
                foreach (var t in ev.Merged.Values)
                {
                    variants++;
                    merged += (t.Motion?.Length ?? 0) + t.States.Count * 72L + 96;
                }
            }

            TestContext.Out.WriteLine($"{hub.Events.Count} events, counted {counted} B, shared templates {variants} ({merged} B, {(double)merged / counted:F1}x of the counted window)");
            Assert.That(merged, Is.LessThan(2 * counted), "the window byte cap bounds what the window holds");
        }

        // ------------------------------------------------------------------ L-7 regression: Forwarded spoofing behind an XFF proxy

        [Test]
        public void P4_ClientSuppliedForwardedHeaderOverridesTheTrustedProxysXForwardedFor()
        {
            var ctx = new DefaultHttpContext();
            ctx.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.1"); // the trusted proxy (nginx: proxy_add_x_forwarded_for)
            ctx.Request.Headers["X-Forwarded-For"] = "203.0.113.9";        // appended by the proxy: the real client
            ctx.Request.Headers["Forwarded"] = "for=198.51.100.66";         // sent by the client, passed through untouched
            string key = ClientAddress.Of(ctx, new[] { IPAddress.Parse("10.0.0.1") });
            TestContext.Out.WriteLine("resolved " + key);
            Assert.That(key, Is.EqualTo("203.0.113.9"), "a client cannot choose its own address key");
        }

        // ------------------------------------------------------------------ M-5: CPU without inbound evidence

        [Test]
        public void P5_CpuOverloadWithoutInboundEvidenceIsAnsweredByNothing()
        {
            var q = new QualitySettings();
            var policy = new QualityPolicy(q);
            var shares = new AddressShares(q);
            var g = new Gauges(0.97, 1_000_000, 20 * 1024 * 1024); // CPU 97%, inbound 1 MB/s, outbound 20 MiB/s
            var perAddress = Enumerable.Range(0, 200).ToDictionary(i => "198.51.100." + i, i => 20.0 * 1024 * 1024 / 200);
            var regions = Enumerable.Range(0, 50).Select(i => new RegionDemand(new Guid(i, 0, 0, new byte[8]), 4, 0, 20_000)).ToList();
            long now = 1_000_000;
            IReadOnlyDictionary<string, int> s = null;
            IReadOnlyDictionary<Guid, int> p = null;
            for (int r = 0; r < 120; r++, now += 1000)
            {
                var (over, clear) = policy.ClassifySubscribers(g);
                s = shares.Evaluate(now, over, clear, perAddress);
                p = policy.Evaluate(now, g, regions);
            }

            TestContext.Out.WriteLine($"subscriber over {policy.ClassifySubscribers(g).Over}; after 120 s: max address step {s.Values.Max()}, max producer step {p.Values.Max()}");
            Assert.That(s.Values.Max() > 0 || p.Values.Max() > 0, Is.True, "something answers a CPU overload");
        }

        // ------------------------------------------------------------------ R2-2: clock rate difference

        [Test]
        public void P6_ACompliantProducerWithA50PpmFastClockIsClosedAfterAboutADay()
        {
            var b = new ProducerRateBudget();
            var e = DefaultLadder.Level(1); // 5 frames per message, one message per second
            double relayMs = 0;
            for (ulong i = 0; i < 4 * 86_400; i++)
            {
                ulong t = i * 1000; // producer time
                relayMs = t / 1.00005; // the relay's clock runs 50 ppm slower than the producer's
                var frames = Enumerable.Range(0, 5).Select(k => new Frame { TMs = t + (ulong)k * 200, Kind = FrameKind.Delta, Epoch = 1 }).ToList();
                // the message carrying frames up to t+800 arrives at t+800 producer time
                var v = b.OnDataMessage((long)((t + 800) / 1.00005), 0, new RegionData { MessageSeq = i + 1, ControlSeq = 1, Effective = e, Frames = frames });
                if (v != null)
                {
                    TestContext.Out.WriteLine($"closed {v.Rule} after {relayMs / 3_600_000:F1} h of session");
                    Assert.Fail($"a compliant producer was closed ({v.Rule}) after {relayMs / 3_600_000:F1} h");
                }
            }
        }

        // ------------------------------------------------------------------ M-7: timing after an early-ended batch

        private static async Task<List<(long Lag, int Frames, bool Removal)>> Timing(bool optOut)
        {
            var c = DefaultLadder.DefaultControl(1);
            c.Params = DefaultLadder.Level(1);
            await using var relay = await TestRelay.StartAsync(TestRelay.Options(o => new RelayOptions
            {
                KeyDigests = o.KeyDigests, Port = 0, AttemptIntervalMs = 0, MaxSubscribersPerAddress = 1000, AdaptiveQuality = false, InitialControl = c,
            }));
            var e = DefaultLadder.Level(1);
            var p = await HandProducer.Open(relay.Base, Guid.NewGuid(), 130, 130);
            await using var sub = await TestSubscriber.ConnectAsync(relay.Base);
            await sub.SubscribeAsync(1, 130, 130, 130, 130);
            await Task.Delay(300);
            var clock = Stopwatch.StartNew();
            var arrivals = new List<long>();
            using var stop = new CancellationTokenSource();
            var poll = Task.Run(() =>
            {
                int seen = 0;
                while (!stop.IsCancellationRequested)
                {
                    int n = sub.Count;
                    while (seen < n) { arrivals.Add(clock.ElapsedMilliseconds); seen++; }
                    Thread.SpinWait(200);
                }
            });

            // Producer batches by count, as the stand-in does: after an early end the next batch starts at the next sample.
            var batches = new List<List<Frame>>();
            batches.Add(new List<Frame> { HandProducer.Snapshot(0, 1, 7, 8), HandProducer.Move(200, 1, 7, 1), HandProducer.Move(400, 1, 7, 2), HandProducer.Move(600, 1, 7, 3), HandProducer.Move(800, 1, 7, 4) });
            ulong t = 1000;
            int x = 5;
            for (int b = 0; b < 2; b++)
            {
                batches.Add(Enumerable.Range(0, 5).Select(k => HandProducer.Move(t + (ulong)k * 200, 1, 7, x++)).ToList());
                t += 1000;
            }

            if (optOut)
            {
                batches.Add(new List<Frame> { HandProducer.Move(t, 1, 7, x++), HandProducer.Hide(t + 200, 1, 8) }); // ends early
                t += 400;
            }
            else
            {
                batches.Add(new List<Frame> { HandProducer.Move(t, 1, 7, x++), HandProducer.Remove(t + 200, 1, 8), HandProducer.Move(t + 400, 1, 7, x++), HandProducer.Move(t + 600, 1, 7, x++), HandProducer.Move(t + 800, 1, 7, x++) });
                t += 1000;
            }

            for (int b = 0; b < 4; b++)
            {
                batches.Add(Enumerable.Range(0, 5).Select(k => HandProducer.Move(t + (ulong)k * 200, 1, 7, x++)).ToList());
                t += 1000;
            }

            var start = Stopwatch.StartNew();
            long origin = clock.ElapsedMilliseconds;
            foreach (var batch in batches)
            {
                long due = (long)batch[^1].TMs; // a batch is handed over when its last frame has been sampled
                long wait = due - start.ElapsedMilliseconds;
                if (wait > 0) { await Task.Delay((int)wait); }
                await p.Data(e, batch.ToArray());
            }

            await Task.Delay(1500);
            stop.Cancel();
            await poll;
            var result = new List<(long, int, bool)>();
            lock (sub.Gate)
            {
                for (int i = 0; i < sub.Messages.Count && i < arrivals.Count; i++)
                {
                    foreach (var u in sub.Messages[i].Regions.Where(r => r.Frames.Count > 0))
                    {
                        ulong lastRel = u.Frames[^1].TMs; // relative to the stream base (producer t 800, the first published message's last frame)
                        long lag = arrivals[i] - origin - (long)(lastRel + 800);
                        result.Add((lag, u.Frames.Count, u.Frames.Any(f => f.States.Any(st => st.Op == Op.Removed))));
                    }
                }
            }

            await p.DisposeAsync();
            return result.Skip(1).ToList(); // the stream start
        }

        [Test]
        public async Task P7_AfterAnOptOutEarlyEndEveryUpdateArrivesLaterThanItsFrames()
        {
            var hide = await Timing(optOut: true);
            var plain = await Timing(optOut: false);
            string Show(List<(long Lag, int Frames, bool Removal)> l) => string.Join(" ", l.Select(z => $"{z.Frames}{(z.Removal ? "R" : "")}@{z.Lag}ms"));
            TestContext.Out.WriteLine("opt-out: " + Show(hide));
            TestContext.Out.WriteLine("plain  : " + Show(plain));
            long hideAfter = hide.SkipWhile(z => !z.Removal).Select(z => z.Lag).Max();
            long plainAfter = plain.SkipWhile(z => !z.Removal).Select(z => z.Lag).Max();
            Assert.That(hideAfter - plainAfter, Is.LessThan(150), "updates after an opt-out arrive with the same lag as after a plain removal (R2-4 'timing of any other batch')");
        }

        // ------------------------------------------------------------------ M-4 regression: a deferred restart withholds published hides

        [Test]
        public async Task P8_ADeferredStreamRestartWithholdsAPublishedHide()
        {
            await using var relay = await TestRelay.StartAsync(TestRelay.Options(o => new RelayOptions
            {
                KeyDigests = o.KeyDigests, Port = 0, AttemptIntervalMs = 0, MaxSubscribersPerAddress = 1000, AdaptiveQuality = false, StreamStartsPerSecond = 1,
            }));
            var e = DefaultLadder.Level(0);
            var producers = new List<HandProducer>();
            for (uint i = 0; i < 8; i++)
            {
                var p = await HandProducer.Open(relay.Base, Guid.NewGuid(), 500 + i, 500);
                await p.Data(e, HandProducer.Snapshot(0, 1, 7));
                producers.Add(p);
            }

            await using var sub = await TestSubscriber.ConnectAsync(relay.Base);
            await sub.SubscribeAsync(1, 500, 500, 507, 500);
            Assert.That(await Wait.For(() => Enumerable.Range(0, 8).All(i => sub.Region(500 + (uint)i, 500)?.Stream.Live.ContainsKey(7) == true), 20000), Is.True);
            await Task.Delay(4500); // the start budget refills (burst four seconds at 1/s)
            await sub.SubscribeAsync(1, 500, 500, 507, 500, EntityKind.Bit(EntityKind.Avatar)); // a filter toggle: every stream restarts
            await Task.Delay(100);
            var last = producers[7];
            await last.Data(e, HandProducer.Hide(5000, 1, 7)); // opt-out in the last region (restart deferred)
            var sw = Stopwatch.StartNew();
            bool gone = await Wait.For(() => sub.Region(507, 500)?.Stream.Live.ContainsKey(7) == false, 15000);
            TestContext.Out.WriteLine($"hide reached the subscriber after {sw.ElapsedMilliseconds} ms (gone={gone})");
            Assert.That(sw.ElapsedMilliseconds, Is.LessThan(500), "a published hide is not withheld while a stream restart waits for its budget");
            foreach (var p in producers) { await p.DisposeAsync(); }
        }

        // ------------------------------------------------------------------ additions beyond the probes

        [Test]
        public void P4b_ProxyThatSetsForwardedIgnoresAClientsXForwardedFor()
        {
            var ctx = new DefaultHttpContext();
            ctx.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.1");
            ctx.Request.Headers["Forwarded"] = "for=203.0.113.9";       // set by the proxy
            ctx.Request.Headers["X-Forwarded-For"] = "198.51.100.66";    // sent by the client, passed through
            Assert.That(ClientAddress.Of(ctx, new[] { IPAddress.Parse("10.0.0.1") }, ClientAddress.Forwarded), Is.EqualTo("203.0.113.9"));
            Assert.That(ClientAddress.Of(ctx, new[] { IPAddress.Parse("10.0.0.1") }, ClientAddress.XForwardedFor), Is.EqualTo("198.51.100.66"),
                "the configured header alone is read");
        }

        [Test]
        public void P4c_TheForwardedHeaderSettingIsValidated()
        {
            var s = new RelaySettings();
            s.Producers.APIKeys = "k";
            s.Listener.ForwardedHeader = "forwarded";
            Assert.That(RelayOptions.FromSettings(s).ForwardedHeader, Is.EqualTo(ClientAddress.Forwarded));
            s.Listener.ForwardedHeader = "X-Real-IP";
            Assert.That(() => RelayOptions.FromSettings(s), Throws.TypeOf<RelayConfigurationException>().With.Message.Contains("ForwardedHeader"));
        }

        [Test]
        public async Task M6b_BehindAProxyOneClientsBadKeysNeverLimitAnother()
        {
            await using var relay = await TestRelay.StartAsync(TestRelay.Options(o => new RelayOptions
            {
                KeyDigests = o.KeyDigests, Port = 0, AttemptIntervalMs = 0, RejectedKeysPerMinute = 3, MaxSubscribersPerAddress = 1000,
                TrustedProxies = new[] { IPAddress.Loopback },
            }));
            string path = "/" + Constants.ProducerPathPrefix + Guid.NewGuid();
            for (int i = 0; i < 5; i++)
            {
                using var bad = await RawClient.UpgradeAsync(relay.Http, path, RawClient.WebSocketHeaders(authorization: "guess-" + i, extra: "X-Forwarded-For: 198.51.100.7"));
                Assert.That(bad.Status, Is.EqualTo(i < 3 ? 403 : 429), "the attacker behind the proxy is limited by its own address");
            }

            using (var other = await RawClient.UpgradeAsync(relay.Http, path, RawClient.WebSocketHeaders(authorization: "wrong", extra: "X-Forwarded-For: 203.0.113.9")))
            {
                Assert.That(other.Status, Is.EqualTo(403), "another client behind the same proxy still gets its own count");
            }

            using var spoof = await RawClient.UpgradeAsync(relay.Http, path, RawClient.WebSocketHeaders(authorization: "guess-x", extra: new[] { "X-Forwarded-For: 198.51.100.7", "Forwarded: for=192.0.2.1" }));
            Assert.That(spoof.Status, Is.EqualTo(429), "a client's own Forwarded header does not choose a fresh address");
        }

        [Test]
        public void P5b_ACpuSqueezeIsBoundedAndRecovers()
        {
            var q = new QualitySettings();
            var policy = new QualityPolicy(q);
            var shares = new AddressShares(q);
            var hot = new Gauges(0.97, 1_000_000, 20 * 1024 * 1024);
            var perAddress = Enumerable.Range(0, 200).ToDictionary(i => "198.51.100." + i, i => (i < 20 ? 400.0 : 50.0) * 1024);
            long now = 0;
            for (int r = 0; r < 120; r++, now += 1000)
            {
                var (over, clear) = policy.ClassifySubscribers(hot);
                shares.Evaluate(now, over, clear, perAddress);
            }

            Assert.That(Enumerable.Range(0, 20).All(i => shares.StepOf("198.51.100." + i) > 0), Is.True, "the heaviest addresses are squeezed first");
            Assert.That(Enumerable.Range(0, 200).Max(i => shares.StepOf("198.51.100." + i)), Is.LessThanOrEqualTo(Ladder.MaxStep));
            var cool = new Gauges(0.10, 1_000_000, 1024 * 1024);
            for (int r = 0; r < 400; r++, now += 1000)
            {
                var (over, clear) = policy.ClassifySubscribers(cool);
                shares.Evaluate(now, over, clear, perAddress);
            }

            Assert.That(Enumerable.Range(0, 200).All(i => shares.StepOf("198.51.100." + i) == 0), Is.True, "recovered once clear");
        }

        [Test]
        public void P6b_DriftAndRelayPausesDoNotCloseCompliantProducers()
        {
            foreach (double ppm in new[] { 50.0, 200.0 })
            {
                var b = new ProducerRateBudget();
                var e = DefaultLadder.Level(1);
                for (ulong i = 0; i < 30 * 86_400 / 10; i++) // one message every 10 s of producer time for 30 days (the rule is about time, not volume)
                {
                    ulong t = i * 10_000;
                    var frames = new List<Frame> { new Frame { TMs = t, Kind = FrameKind.Delta, Epoch = 1 } };
                    var v = b.OnDataMessage((long)(t / (1 + ppm / 1e6)), 0, new RegionData { MessageSeq = i + 1, ControlSeq = 1, Effective = e, Frames = frames });
                    Assert.That(v, Is.Null, $"{ppm} ppm after {t / 3_600_000.0:F1} h");
                }
            }

            // A relay paused for 60 s: its clock stood still while the producer's ran; the queued messages then arrive together.
            var p = new ProducerRateBudget();
            var lvl0 = DefaultLadder.Level(0);
            ulong seq = 0;
            for (long t = 0; t < 10_000; t += 200) { Assert.That(p.OnDataMessage(t, 0, new RegionData { MessageSeq = ++seq, ControlSeq = 1, Effective = lvl0, Frames = { new Frame { TMs = (ulong)t, Epoch = 1 } } }), Is.Null); }
            p.Forgive(RelayCore.DetectPause(100, 60_100)); // what the watchdog reports
            for (long t = 10_000; t < 70_000; t += 200) // 300 queued messages delivered at relay time 10,100
            {
                Assert.That(p.OnDataMessage(10_100, 0, new RegionData { MessageSeq = ++seq, ControlSeq = 1, Effective = lvl0, Frames = { new Frame { TMs = (ulong)t, Epoch = 1 } } }), Is.Null, "t " + t);
            }

            Assert.That(RelayCore.DetectPause(100, 140), Is.EqualTo(0), "a normal tick");
            Assert.That(RelayCore.DetectPause(4_000, 4_050), Is.GreaterThan(2_000), "a stalled tick");
        }

        [Test]
        public void L4_AnAddressKeepsItsSqueezeAcrossAReconnectAndIpv6CountsBy56()
        {
            var q = new QualitySettings { OutboundBytesPerSecond = 1000, DownIntervalMs = 2000 };
            var shares = new AddressShares(q);
            var rates = new Dictionary<string, double> { ["198.51.100.7"] = 900, ["198.51.100.8"] = 100 };
            shares.Evaluate(0, true, false, rates);
            shares.Evaluate(2000, true, false, rates);
            Assert.That(shares.StepOf("198.51.100.7"), Is.EqualTo(2));
            shares.Evaluate(3000, false, false, new Dictionary<string, double> { ["198.51.100.8"] = 100 }); // the heavy address disconnects
            shares.Evaluate(4000, true, false, rates); // and reconnects
            Assert.That(shares.StepOf("198.51.100.7"), Is.GreaterThanOrEqualTo(2), "not reset by reconnecting");
            Assert.That(ClientAddress.ShareKey("2001:db8:1:ab00::/64"), Is.EqualTo(ClientAddress.ShareKey("2001:db8:1:abff::/64")), "one /56");
            Assert.That(ClientAddress.ShareKey("2001:db8:1:ab00::/64"), Is.Not.EqualTo(ClientAddress.ShareKey("2001:db8:1:ac00::/64")));
            Assert.That(ClientAddress.ShareKey("198.51.100.7"), Is.EqualTo("198.51.100.7"));
        }

        [Test]
        public async Task P8b_AHideDuringADeferredResyncArrivesPromptly()
        {
            await using var relay = await TestRelay.StartAsync(TestRelay.Options(o => new RelayOptions
            {
                KeyDigests = o.KeyDigests, Port = 0, AttemptIntervalMs = 0, MaxSubscribersPerAddress = 1000, AdaptiveQuality = false, StreamStartsPerSecond = 1,
            }));
            var e = DefaultLadder.Level(0);
            var producers = new List<HandProducer>();
            for (uint i = 0; i < 8; i++)
            {
                var p = await HandProducer.Open(relay.Base, Guid.NewGuid(), 600 + i, 600);
                await p.Data(e, HandProducer.Snapshot(0, 1, 7));
                producers.Add(p);
            }

            await using var sub = await TestSubscriber.ConnectAsync(relay.Base);
            await sub.SubscribeAsync(1, 600, 600, 607, 600);
            Assert.That(await Wait.For(() => Enumerable.Range(0, 8).All(i => sub.Region(600 + (uint)i, 600)?.Stream.Live.ContainsKey(7) == true), 20000), Is.True);
            await Task.Delay(4500);
            for (uint i = 0; i < 8; i++) { await sub.ResyncAsync(600 + i, 600); } // 8 restarts against a budget of 4 now and 1 per second
            await Task.Delay(100);
            await producers[7].Data(e, HandProducer.Hide(5000, 1, 7));
            await producers[6].Data(e, HandProducer.Hide(5000, 1, 7));
            var sw = Stopwatch.StartNew();
            Assert.That(await Wait.For(() => sub.Region(607, 600)?.Stream.Live.ContainsKey(7) == false && sub.Region(606, 600)?.Stream.Live.ContainsKey(7) == false, 15000), Is.True);
            Assert.That(sw.ElapsedMilliseconds, Is.LessThan(1000), "hides are never delayed by the start budget");
            foreach (var p in producers) { await p.DisposeAsync(); }
        }
    }
}
