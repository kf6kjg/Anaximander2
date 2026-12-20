using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.LiveMap.StandIn;
using NUnit.Framework;

namespace Anaximander.LiveMap.Relay.Tests
{
    /// <summary>Public subscriber bounds and abuse, drop-stale fan-out, delay, shutdown and the absence of identities and keys.</summary>
    [TestFixture]
    public class SubscriberLegTests
    {
        private TestRelay _relay;
        private Producers _producers;
        private readonly List<TestSubscriber> _subs = new List<TestSubscriber>();

        private async Task Restart(Func<RelayOptions, RelayOptions> tweak)
        {
            await _relay.DisposeAsync();
            _relay = await TestRelay.StartAsync(TestRelay.Options(tweak));
        }

        [SetUp]
        public async Task SetUp()
        {
            _relay = await TestRelay.StartAsync();
            _producers = new Producers();
        }

        [TearDown]
        public async Task TearDown()
        {
            foreach (var s in _subs) { await s.DisposeAsync(); }
            _subs.Clear();
            await _producers.DisposeAsync();
            await _relay.DisposeAsync();
        }

        private async Task<TestSubscriber> Connect(int? receiveBuffer = null)
        {
            var s = await TestSubscriber.ConnectAsync(_relay.Base, receiveBuffer);
            _subs.Add(s);
            return s;
        }

        private Uri SubscriberUri => new Uri(_relay.Base, Constants.SubscriberPath);

        private async Task<RawClient> OpenSubscriber()
        {
            var raw = await RawClient.UpgradeAsync(_relay.Http, "/" + Constants.SubscriberPath, RawClient.WebSocketHeaders(authorization: null));
            Assert.That(raw.Status, Is.EqualTo(101));
            return raw;
        }

        [Test]
        public async Task ASubscriberIsRegisteredBeforeItRuns()
        {
            // A region's appearance notifies registered subscribers only, so one that ran before it was registered could handle its
            // first Subscribe, miss the region and never be told (the relay memory process test on PR #39's hosted runs).
            var registeredWhenStarting = new List<bool>();
            _relay.Core.SubscriberStarting = c => { lock (registeredWhenStarting) { registeredWhenStarting.Add(_relay.Core.Subscribers.Contains(c)); } };
            var sub = await Connect();
            await sub.SubscribeAsync(1, 100, 100, 100, 100);
            Assert.That(await Wait.For(() => { lock (registeredWhenStarting) { return registeredWhenStarting.Count == 1; } }), Is.True);
            Assert.That(registeredWhenStarting, Is.EqualTo(new[] { true }));
        }

        [Test]
        public async Task WelcomeComesFirstAlone()
        {
            var s = await Connect();
            Assert.That(await Wait.For(() => s.Count >= 1), Is.True);
            lock (s.Gate)
            {
                var w = s.Messages[0];
                Assert.That(w.Welcome, Is.Not.Null);
                Assert.That((w.Welcome.MaxTiles, w.Welcome.MaxRegions), Is.EqualTo((64u, 4096u)));
                Assert.That(w.Gone.Count + w.Regions.Count, Is.Zero);
            }

            Assert.That(s.Clean, Is.True, s.Problems);
        }

        [Test]
        public async Task SubscriberUpgradeChecks()
        {
            Assert.That((await Http.TryUpgradeAsync(SubscriberUri, key: null, subprotocol: null)).Status, Is.EqualTo(400));
            Assert.That((await Http.TryUpgradeAsync(SubscriberUri, key: null, subprotocol: "chat")).Status, Is.EqualTo(400));
            var ok = await Http.TryUpgradeAsync(SubscriberUri, key: null);
            Assert.That(ok.Status, Is.EqualTo(101), "no key, cookie or origin needed");
            ok.Socket.Abort();
        }

        [Test]
        public async Task ConnectionCapsPerAddressAnswer429()
        {
            await Restart(o => new RelayOptions { KeyDigests = o.KeyDigests, Port = 0, MaxSubscribersPerAddress = 8 });
            var held = new List<ClientWebSocket>();
            for (int i = 0; i < 8; i++)
            {
                var r = await Http.TryUpgradeAsync(SubscriberUri, key: null);
                Assert.That(r.Status, Is.EqualTo(101));
                held.Add(r.Socket);
            }

            var refused = await Http.TryUpgradeAsync(SubscriberUri, key: null);
            Assert.That(refused.Status, Is.EqualTo(429));
            Assert.That(refused.RetryAfter, Is.Not.Null);
            held[0].Abort();
            Assert.That(await Wait.For(() => _relay.Core.SubscriberCount == 7), Is.True);
            var again = await Http.TryUpgradeAsync(SubscriberUri, key: null);
            Assert.That(again.Status, Is.EqualTo(101), "a slot frees when a connection ends");
            again.Socket.Abort();
            foreach (var h in held) { h.Abort(); }
        }

        [Test]
        public async Task FloodOfPlainConnectionsDoesNotStopTheRelay()
        {
            var tcp = new List<System.Net.Sockets.TcpClient>();
            for (int i = 0; i < 200; i++)
            {
                var c = new System.Net.Sockets.TcpClient();
                await c.ConnectAsync(_relay.Http.Host, _relay.Http.Port);
                tcp.Add(c);
            }

            var s = await Connect();
            Assert.That(await Wait.For(() => s.Count >= 1), Is.True, "a real subscriber still gets its welcome");
            foreach (var c in tcp) { c.Dispose(); }
        }

        [Test]
        public async Task NoSubscribeInTimeCloses4003()
        {
            await Restart(o => new RelayOptions { KeyDigests = o.KeyDigests, Port = 0, FirstSubscribeMs = 500, MaxSubscribersPerAddress = 100 });
            using var raw = await OpenSubscriber();
            Assert.That(await raw.ReadCloseAsync(3000), Is.EqualTo(4003));
        }

        private static IEnumerable<TestCaseData> BadSubscriber()
        {
            yield return new TestCaseData(new byte[] { 0x0f }, 1007).SetName("SubscriberWireType7Closes1007");
            yield return new TestCaseData(new byte[] { 0x0a, 0x09, 0x10 }, 1007).SetName("SubscriberTruncatedCloses1007");
            yield return new TestCaseData(new byte[] { 0x08, 0x01 }, 1007).SetName("SubscriberMessageFieldAsVarintCloses1007");
            yield return new TestCaseData(Array.Empty<byte>(), 4000).SetName("SubscriberEmptyCloses4000");
            yield return new TestCaseData(Wire.Encode(new SubscriberMessage { Subscribe = new Subscribe { Zoom = 9 } }), 4000).SetName("ZoomNineCloses4000");
            yield return new TestCaseData(Wire.Encode(new SubscriberMessage { Subscribe = new Subscribe { Zoom = 5, TileXMin = 1000, TileXMax = 1000, TileYMin = 992, TileYMax = 992 } }), 4000).SetName("UnalignedCloses4000");
            yield return new TestCaseData(Wire.Encode(new SubscriberMessage { Subscribe = new Subscribe { Zoom = 1, TileXMin = 10, TileXMax = 5 } }), 4000).SetName("InvertedCloses4000");
            yield return new TestCaseData(Wire.Encode(new SubscriberMessage { Subscribe = new Subscribe { Zoom = 1, TileXMin = 0, TileXMax = 8, TileYMin = 0, TileYMax = 7 } }), 1008).SetName("TooManyTilesCloses1008");
            yield return new TestCaseData(Wire.Encode(new SubscriberMessage { Subscribe = new Subscribe { Zoom = 1, Kinds = 16 } }), 4000).SetName("KindsOutOfRangeCloses4000");
            yield return new TestCaseData(Wire.Encode(new SubscriberMessage { Subscribe = new Subscribe { Zoom = 1 }, Resync = new Resync() }), 4000).SetName("SubscriberBothOneofMembersClose4000");
        }

        [TestCaseSource(nameof(BadSubscriber))]
        public async Task MalformedSubscriberMessage(byte[] payload, int code)
        {
            using var raw = await OpenSubscriber();
            await raw.SendBinaryAsync(payload);
            Assert.That(await raw.ReadCloseAsync(), Is.EqualTo(code));
        }

        [Test]
        public async Task SubscriberTextCloses1003AndOversizeCloses1009()
        {
            using (var raw = await OpenSubscriber())
            {
                await raw.SendFrameAsync(1, new byte[] { 0x41 });
                Assert.That(await raw.ReadCloseAsync(), Is.EqualTo(1003));
            }

            using (var raw = await OpenSubscriber())
            {
                await raw.SendBinaryAsync(new byte[Limits.SubscriberMessageBytes + 1]);
                Assert.That(await raw.ReadCloseAsync(), Is.EqualTo(1009));
            }
        }

        [Test]
        public async Task SubscribeFloodCloses4004()
        {
            using var raw = await OpenSubscriber();
            var sub = Wire.Encode(new SubscriberMessage { Subscribe = new Subscribe { Zoom = 1, TileXMin = 1, TileXMax = 1, TileYMin = 1, TileYMax = 1 } });
            for (int i = 0; i < 5; i++) { await raw.SendBinaryAsync(sub); }
            Assert.That(await raw.ReadCloseAsync(), Is.EqualTo(4004));
        }

        [Test]
        public async Task ResyncFloodForOneRegionCloses4004()
        {
            _producers.Start(_relay.Base, Guid.NewGuid(), 1000, 1000, Producers.World(40, 2, 0, 0, 0));
            var s = await Connect();
            await s.SubscribeAsync(1, 1000, 1000, 1000, 1000);
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.Stream.HasFrame == true), Is.True);
            await s.ResyncAsync(1000, 1000);
            await s.ResyncAsync(1000, 1000);
            Assert.That(await Wait.For(() => s.CloseStatus == 4004), Is.True);
        }

        [Test]
        public async Task ResyncOutsideTheSubscriptionIsIgnoredEvenInAFlood()
        {
            using var raw = await OpenSubscriber();
            await raw.SendBinaryAsync(Wire.Encode(new SubscriberMessage { Subscribe = new Subscribe { Zoom = 1, TileXMin = 1, TileXMax = 1, TileYMin = 1, TileYMax = 1 } }));
            var resync = Wire.Encode(new SubscriberMessage { Resync = new Resync { GridX = 77, GridY = 77 } });
            for (int i = 0; i < 50; i++) { await raw.SendBinaryAsync(resync); }
            Assert.That(await raw.ReadCloseAsync(700), Is.Null, "still open");
        }

        [Test]
        public async Task MaxRegionsBoundsWhatOneSubscriptionReceives()
        {
            await Restart(o => new RelayOptions { KeyDigests = o.KeyDigests, Port = 0, MaxRegions = 2, MaxSubscribersPerAddress = 100 });
            for (uint i = 0; i < 4; i++)
            {
                _producers.Start(_relay.Base, Guid.NewGuid(), 1000 + i % 2, 1000 + i / 2, Producers.World(41 + (int)i, 1, 0, 0, 0));
            }

            var s = await Connect();
            await s.SubscribeAsync(2, 1000, 1000, 1000, 1000);
            Assert.That(await Wait.For(() => { lock (s.Gate) { return s.Model.Regions.Count == 2 && s.Model.Regions.Values.All(r => r.Stream.HasFrame); } }), Is.True);
            await Task.Delay(500);
            lock (s.Gate)
            {
                Assert.That(s.Model.Regions.Keys.OrderBy(k => k.Y).ThenBy(k => k.X), Is.EqualTo(new[] { (1000u, 1000u), (1001u, 1000u) }), "south to north, west to east");
            }

            Assert.That(s.Clean, Is.True, s.Problems);
        }

        [Test]
        public async Task ASlowSubscriberNeverHoldsUpOthersAndHealsWhenItReadsAgain()
        {
            var c = DefaultLadder.DefaultControl(1);
            c.MaxEntities = 4096;
            c.Params.FrameIntervalMs = 100;
            await Restart(o => new RelayOptions { KeyDigests = o.KeyDigests, Port = 0, InitialControl = c, MaxSubscribersPerAddress = 100, TileDotCap = 100_000 });
            var world = Producers.World(42, 0, 2500, 0, 0); // a lot of moving data
            var p = _producers.Start(_relay.Base, Guid.NewGuid(), 1000, 1000, world);
            var slow = await Connect(receiveBuffer: 4096);
            var fast = await Connect();
            await slow.SubscribeAsync(1, 1000, 1000, 1000, 1000);
            await fast.SubscribeAsync(1, 1000, 1000, 1000, 1000);
            Assert.That(await Wait.For(() => slow.Region(1000, 1000)?.Stream.Live.Count > 2000 && fast.Region(1000, 1000)?.Stream.Live.Count > 2000, 10000), Is.True);
            slow.Pause();
            // The relay's send to the slow socket stops completing (backpressure reached).
            SubscriberConnection Stuck() => _relay.Core.Subscribers.FirstOrDefault(x => x.Socket.SendStartedAt != 0 && RelayCore.Now - x.Socket.SendStartedAt > 500);
            Assert.That(await Wait.For(() => Stuck() != null, 30000), Is.True,
                "backpressure: " + string.Join(", ", _relay.Core.Subscribers.Select(x => $"{x.MessagesSent} msgs {x.BytesSent} bytes")) + " | " + string.Join(" / ", _relay.Logs.Lines.Where(l => !l.StartsWith("Debug")).TakeLast(8)) + $" | relay accepted {string.Join(",", _relay.Core.Producers.Select(x => x.MessagesAccepted))} hub seq {_relay.Core.Registry.HubAt(1000, 1000)?.Seq} events {_relay.Core.Registry.HubAt(1000, 1000)?.Events.Count} cursors {string.Join(",", _relay.Core.Registry.HubAt(1000, 1000)?.Subs.Select(x => x.Cursor + "/" + x.NextKeepT + "/" + x.LastProducerT + "/" + x.TBase))} lastT {_relay.Core.Registry.HubAt(1000, 1000)?.LastT}" + $" | producer conns {p.Connections} discarded {p.Core?.DiscardedMessages} taken {p.Core?.MessagesTaken} log {string.Join(";", p.Log.TakeLast(3))}");
            var slowConnection = Stuck();
            int fastBefore = fast.Count;
            await Task.Delay(2000);
            Assert.That(fast.Count - fastBefore, Is.GreaterThanOrEqualTo(7), "the fast subscriber keeps receiving at its delivered rate (5 per second at zoom 1)");
            var hub = _relay.Core.Registry.HubAt(1000, 1000);
            lock (hub.Gate)
            {
                Assert.That(hub.Events.Count, Is.LessThanOrEqualTo(RegionHub.MaxEvents), "bounded window of recent frames");
                Assert.That(hub.EventBytes, Is.LessThanOrEqualTo(RegionHub.MaxEventBytes + 512 * 1024));
            }

            long sentWhilePaused = slowConnection.MessagesSent;
            await Task.Delay(1000);
            Assert.That(slowConnection.MessagesSent - sentWhilePaused, Is.LessThanOrEqualTo(1), "nothing queued for the slow socket");
            slow.Resume();
            // It heals: a jump to the current state (snapshot with the next epoch), then deltas, all valid for the subscriber model.
            Assert.That(await Wait.For(() => slow.Region(1000, 1000)?.Stream.Epoch >= 2, 15000), Is.True, "healed with the next epoch");
            Assert.That(await Wait.For(() => slow.Region(1000, 1000).Stream.Live.Keys.ToHashSet().SetEquals(fast.Region(1000, 1000).Stream.Live.Keys), 10000), Is.True, "same live set as the fast subscriber");
            Assert.That(slow.Clean, Is.True, slow.Problems);
            Assert.That(fast.Clean, Is.True, fast.Problems);
            _ = p;
        }

        [Test]
        public async Task OverTheOutputBudgetCloses1008()
        {
            await Restart(o => new RelayOptions { KeyDigests = o.KeyDigests, Port = 0, OutputBytesPerSecond = 1024, SlowCloseMs = 1000, MaxSubscribersPerAddress = 100, AdaptiveQuality = false });
            _producers.Start(_relay.Base, Guid.NewGuid(), 1000, 1000, Producers.World(47, 30, 30, 0, 0));
            var s = await Connect();
            await s.SubscribeAsync(1, 1000, 1000, 1000, 1000);
            Assert.That(await Wait.For(() => s.CloseStatus != null, 20000), Is.True);
            Assert.That(s.CloseStatus, Is.EqualTo(1008));
            Assert.That(s.Clean, Is.True, s.Problems);
        }

        [Test]
        public async Task ASocketThatDoesNotDrainIsDropped()
        {
            var c = DefaultLadder.DefaultControl(1);
            c.MaxEntities = 4096;
            await Restart(o => new RelayOptions { KeyDigests = o.KeyDigests, Port = 0, InitialControl = c, SlowCloseMs = 1500, TileDotCap = 100_000, MaxSubscribersPerAddress = 100 });
            _producers.Start(_relay.Base, Guid.NewGuid(), 1000, 1000, Producers.World(48, 0, 3000, 0, 0));
            using var raw = await RawClient.UpgradeAsync(_relay.Http, "/" + Constants.SubscriberPath, RawClient.WebSocketHeaders(authorization: null), receiveBuffer: 4096);
            await raw.SendBinaryAsync(Wire.Encode(new SubscriberMessage { Subscribe = new Subscribe { Zoom = 1, TileXMin = 1000, TileXMax = 1000, TileYMin = 1000, TileYMax = 1000 } }));
            Assert.That(await Wait.For(() => _relay.Core.SubscriberCount == 1), Is.True);
            Assert.That(await Wait.For(() => _relay.Core.SubscriberCount == 0, 40000), Is.True, "dropped after its sends stopped completing");
        }

        [Test]
        public async Task PingsWithoutPongsDropTheConnection()
        {
            await Restart(o => new RelayOptions { KeyDigests = o.KeyDigests, Port = 0, PingIntervalMs = 300, PongTimeoutMs = 300, FirstSubscribeMs = 60_000, MaxSubscribersPerAddress = 100 });
            using var raw = await OpenSubscriber(); // never reads, so never answers a ping
            Assert.That(await Wait.For(() => _relay.Core.SubscriberCount == 1), Is.True);
            Assert.That(await Wait.For(() => _relay.Core.SubscriberCount == 0, 5000), Is.True);
            var s = await Connect(); // a client that answers pings stays
            await s.SubscribeAsync(1, 1, 1, 1, 1);
            await Task.Delay(1500);
            Assert.That(s.Ended, Is.False);
        }

        [Test]
        public async Task TileDotCapSendsAggregates()
        {
            await Restart(o => new RelayOptions { KeyDigests = o.KeyDigests, Port = 0, TileDotCap = 10, MaxSubscribersPerAddress = 100 });
            _producers.Start(_relay.Base, Guid.NewGuid(), 1000, 1000, Producers.World(49, 4, 4, 0, 0, moving: false));
            _producers.Start(_relay.Base, Guid.NewGuid(), 1001, 1000, Producers.World(50, 4, 4, 0, 0, moving: false));
            var s = await Connect();
            await s.SubscribeAsync(2, 1000, 1000, 1000, 1000); // one tile, 16 dots > 10
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.Stream.Mode == ParamsRules.Mode.Aggregate && s.Region(1001, 1000)?.Stream.Mode == ParamsRules.Mode.Aggregate, 10000), Is.True);
            Assert.That(s.Region(1000, 1000).Level, Is.EqualTo(5u));
            var single = await Connect();
            await single.SubscribeAsync(1, 1000, 1000, 1000, 1000); // its own tile: 8 dots
            Assert.That(await Wait.For(() => single.Region(1000, 1000)?.Stream.Live.Count == 8), Is.True);
            await Task.Delay(1500);
            Assert.That(single.Region(1000, 1000).Stream.Mode, Is.EqualTo(ParamsRules.Mode.Dots));
            Assert.That(s.Clean && single.Clean, Is.True, s.Problems + single.Problems);
        }

        [Test]
        public async Task ManySubscribersShareTheRegionWithBoundedState()
        {
            _producers.Start(_relay.Base, Guid.NewGuid(), 1000, 1000, Producers.World(43, 20, 20, 5, 5));
            var subs = new List<TestSubscriber>();
            for (int i = 0; i < 100; i++)
            {
                var s = await Connect();
                await s.SubscribeAsync(1, 1000, 1000, 1000, 1000);
                subs.Add(s);
            }

            Assert.That(await Wait.For(() => subs.All(s => s.Region(1000, 1000)?.Stream.Live.Count == 50), 15000), Is.True);
            await Task.Delay(1000);
            var hub = _relay.Core.Registry.HubAt(1000, 1000);
            lock (hub.Gate)
            {
                Assert.That(hub.Subs.Count, Is.EqualTo(100));
                Assert.That(hub.Events.Count, Is.LessThan(RegionHub.MaxEvents), "frames every stream has are dropped");
            }

            Assert.That(subs.All(s => s.Clean), Is.True, string.Join(" | ", subs.Select(s => s.Problems).Where(p => p.Length > 0)));
            foreach (var s in subs) { await s.CloseAsync(); }
            Assert.That(await Wait.For(() => { lock (hub.Gate) { return hub.Subs.Count == 0 && hub.Events.Count == 0; } }), Is.True, "nothing kept once nobody watches");
        }

        [Test]
        public async Task DelayHoldsDataAndDropsItWhenTheSessionEnds()
        {
            await Restart(o => new RelayOptions { KeyDigests = o.KeyDigests, Port = 0, DelayMs = 1500, MaxSubscribersPerAddress = 100 });
            var world = Producers.World(44, 2, 1, 0, 0);
            var region = Guid.NewGuid();
            var s = await Connect();
            await s.SubscribeAsync(1, 1000, 1000, 1000, 1000);
            long start = Environment.TickCount64;
            var p = _producers.Start(_relay.Base, region, 1000, 1000, world);
            Assert.That(await Wait.For(() => p.ActiveSessions == 1), Is.True);
            long active = Environment.TickCount64;
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.Stream.HasFrame == true, 5000), Is.True);
            Assert.That(Environment.TickCount64 - active, Is.GreaterThanOrEqualTo(1300), "nothing before the delay");
            // A clean close: the region is gone at once (from the disconnect), and the buffered messages are never published.
            var hub = _relay.Core.Registry.HubAt(1000, 1000);
            p.RequestStop();
            Assert.That(await Wait.For(() => s.Region(1000, 1000) == null, 1000), Is.True, "gone from the disconnect, not from the end of the buffer");
            lock (hub.Gate) { Assert.That(hub.DelayedCount, Is.Zero); }
            int after = s.Count;
            await Task.Delay(2000);
            Assert.That(s.Count, Is.EqualTo(after), "no buffered data after the session ended");
            Assert.That(s.Clean, Is.True, s.Problems);
            _ = start;
        }

        [Test]
        public async Task ShutdownClosesEverySocketWithGoingAway()
        {
            var p = _producers.Start(_relay.Base, Guid.NewGuid(), 1000, 1000, Producers.World(45, 2, 0, 0, 0), o => o.BackoffInitialMs = 60_000);
            var s = await Connect();
            await s.SubscribeAsync(1, 1000, 1000, 1000, 1000);
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.Stream.HasFrame == true), Is.True);
            var stop = _relay.Host.StopAsync();
            Assert.That((await Http.TryUpgradeAsync(SubscriberUri, key: null)).Status, Is.EqualTo(503).Or.EqualTo(0), "no new connections while draining");
            await stop.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.That(await Wait.For(() => s.CloseStatus != null), Is.True);
            Assert.That(s.CloseStatus, Is.EqualTo(1001));
            Assert.That(await Wait.For(() => p.LastCloseCode != null), Is.True);
            Assert.That(p.LastCloseCode, Is.EqualTo(1001));
        }

        [Test]
        public async Task NoRegionIdentityNonceOrKeyReachesSubscribersOrLogs()
        {
            var region = Guid.NewGuid();
            var p = _producers.Start(_relay.Base, region, 1000, 1000, Producers.World(46, 5, 5, 0, 0), o => o.Software = "leak-test/9");
            var s = await Connect();
            await s.SubscribeAsync(1, 1000, 1000, 1000, 1000);
            Assert.That(await Wait.For(() => s.Updates(1000, 1000).Sum(u => u.Frames.Count) > 10), Is.True);
            byte[] uuid = region.ToByteArray();
            byte[] uuidText = System.Text.Encoding.ASCII.GetBytes(region.ToString("D"));
            List<byte[]> raw;
            lock (s.Gate) { raw = s.Raw.ToList(); }
            var all = raw.SelectMany(b => b).ToArray();
            Assert.That(IndexOf(all, uuid), Is.EqualTo(-1), "region UUID bytes");
            Assert.That(IndexOf(all, uuidText), Is.EqualTo(-1), "region UUID text");
            Assert.That(IndexOf(all, System.Text.Encoding.ASCII.GetBytes("leak-test")), Is.EqualTo(-1), "software");
            Assert.That(s.Updates(1000, 1000).SelectMany(u => u.Frames).All(f => f.Epoch < 10 && f.TMs < 60_000), Is.True, "relay-owned numbers");
            string logs = _relay.Logs.All;
            Assert.That(logs, Does.Not.Contain(TestRelay.Key));
            Assert.That(logs, Does.Not.Contain("second-key"));
            // Subscribers are anonymous: no address of theirs is logged.
            var local = s.GetType();
            _ = local;
            Assert.That(_relay.Logs.Lines.Where(l => l.Contains("LiveMap.Relay")).Any(l => l.Contains("127.0.0.1") && !l.Contains("listening")), Is.False);
            _ = p;
        }

        private static int IndexOf(byte[] haystack, byte[] needle)
        {
            for (int i = 0; i + needle.Length <= haystack.Length; i++)
            {
                if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle)) { return i; }
            }

            return -1;
        }

        [Test]
        public async Task HealthEndpoints()
        {
            using var http = new System.Net.Http.HttpClient();
            Assert.That((int)(await http.GetAsync(new Uri(_relay.Http, "health/live"))).StatusCode, Is.EqualTo(200));
            var ready = await http.GetAsync(new Uri(_relay.Http, "health/ready"));
            Assert.That((int)ready.StatusCode, Is.EqualTo(200));
            Assert.That(await ready.Content.ReadAsStringAsync(), Does.Contain("Healthy"));
            _relay.Core.BeginStopping();
            Assert.That((int)(await http.GetAsync(new Uri(_relay.Http, "health/ready"))).StatusCode, Is.EqualTo(503));
            Assert.That((await Http.TryUpgradeAsync(Http.Producer(_relay.Base, Guid.NewGuid()))).Status, Is.EqualTo(503));
        }
    }
}
