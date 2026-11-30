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
    /// <summary>The producer leg: upgrade checks in order, takeover, the handshake, and malformed or abusive input (each closes with its code).</summary>
    [TestFixture]
    public class ProducerLegTests
    {
        private TestRelay _relay;
        private Producers _producers;

        [SetUp]
        public async Task SetUp()
        {
            _relay = await TestRelay.StartAsync(TestRelay.Options(o => new RelayOptions
            {
                KeyDigests = o.KeyDigests, Port = 0, AttemptIntervalMs = 0, MaxSubscribersPerAddress = 100,
                HelloTimeoutMs = 600, ProducerSilenceMs = 1500, TakeoverSilenceMs = 1000, RejectedKeysPerMinute = 10,
            }));
            _producers = new Producers();
        }

        [TearDown]
        public async Task TearDown()
        {
            await _producers.DisposeAsync();
            await _relay.DisposeAsync();
        }

        private Uri Producer(Guid g) => Http.Producer(_relay.Base, g);

        // ---------------- upgrade checks ----------------

        [Test]
        public async Task KeysAreCheckedBeforeAnythingElse()
        {
            var g = Guid.NewGuid();
            Assert.That((await Http.TryUpgradeAsync(Producer(g), key: null)).Status, Is.EqualTo(403), "missing");
            Assert.That((await Http.TryUpgradeAsync(Producer(g), key: "wrong")).Status, Is.EqualTo(403), "wrong");
            Assert.That((await Http.TryUpgradeAsync(Producer(g), key: "Bearer " + TestRelay.Key)).Status, Is.EqualTo(403), "a prefix is not the raw key");
            Assert.That((await Http.TryUpgradeAsync(new Uri(_relay.Base, Constants.ProducerPathPrefix + "not-a-uuid"), key: "wrong")).Status, Is.EqualTo(403), "403 comes before 400");
            using (var raw = await RawClient.UpgradeAsync(_relay.Http, "/" + Constants.ProducerPathPrefix + g, RawClient.WebSocketHeaders(authorization: "   ")))
            {
                Assert.That(raw.Status, Is.EqualTo(403), "blank");
            }

            using (var raw = await RawClient.UpgradeAsync(_relay.Http, "/" + Constants.ProducerPathPrefix + g,
                RawClient.WebSocketHeaders(extra: "Authorization: " + TestRelay.Key)))
            {
                Assert.That(raw.Status, Is.EqualTo(403), "two Authorization headers");
            }

            var ok = await Http.TryUpgradeAsync(Producer(g), key: "second-key");
            Assert.That(ok.Status, Is.EqualTo(101), "any configured key");
            ok.Socket.Abort();
            ok.Socket.Dispose();
        }

        [Test]
        public async Task RejectedKeysAreRateLimitedPerAddress()
        {
            var g = Guid.NewGuid();
            for (int i = 0; i < 10; i++)
            {
                Assert.That((await Http.TryUpgradeAsync(Producer(g), key: "guess-" + i)).Status, Is.EqualTo(403));
            }

            var limited = await Http.TryUpgradeAsync(Producer(g), key: "guess-10");
            Assert.That(limited.Status, Is.EqualTo(429), "further failures from the address, until the minute passes");
            Assert.That(int.Parse(limited.RetryAfter), Is.InRange(1, 60));
            var valid = await Http.TryUpgradeAsync(Producer(g), key: TestRelay.Key);
            Assert.That(valid.Status, Is.EqualTo(101), "a valid key is never refused by the failure limiter (R2-3)");
            valid.Socket.Abort();
            Assert.That(_relay.Logs.All, Does.Not.Contain("guess-"), "keys are never logged");
            Assert.That(_relay.Logs.Lines.Count(l => l.Contains("invalid key")), Is.LessThanOrEqualTo(1), "refusals are logged at most once per period");
        }

        [Test]
        public async Task PathAndSubprotocolChecks()
        {
            Assert.That((await Http.TryUpgradeAsync(new Uri(_relay.Base, Constants.ProducerPathPrefix + "not-a-uuid"))).Status, Is.EqualTo(400));
            Assert.That((await Http.TryUpgradeAsync(Producer(Guid.Empty))).Status, Is.EqualTo(400), "nil UUID");
            Assert.That((await Http.TryUpgradeAsync(new Uri(_relay.Base, Constants.ProducerPathPrefix + Guid.NewGuid().ToString("N")))).Status, Is.EqualTo(400), "not hyphenated");
            Assert.That((await Http.TryUpgradeAsync(new Uri(_relay.Base, Constants.ProducerPathPrefix + "{" + Guid.NewGuid() + "}"))).Status, Is.EqualTo(400), "braces");
            Assert.That((await Http.TryUpgradeAsync(new Uri(_relay.Base, "live/v1/nothing"))).Status, Is.EqualTo(404));
            Assert.That((await Http.TryUpgradeAsync(new Uri(_relay.Base, "live/v2/subscriber"))).Status, Is.EqualTo(404), "another major version");
            Assert.That((await Http.TryUpgradeAsync(Producer(Guid.NewGuid()), subprotocol: null)).Status, Is.EqualTo(400), "no subprotocol");
            Assert.That((await Http.TryUpgradeAsync(Producer(Guid.NewGuid()), subprotocol: "anax-live.v2")).Status, Is.EqualTo(400), "wrong subprotocol");
            var upper = await Http.TryUpgradeAsync(new Uri(_relay.Base, Constants.ProducerPathPrefix + Guid.NewGuid().ToString("D").ToUpperInvariant()));
            Assert.That(upper.Status, Is.EqualTo(101), "UUID case-insensitive");
            Assert.That(upper.Socket.SubProtocol, Is.EqualTo(Constants.Subprotocol), "echoed");
            upper.Socket.Abort();
            using var http = new System.Net.Http.HttpClient();
            var plain = await http.GetAsync(new Uri(_relay.Http, Constants.ProducerPathPrefix + Guid.NewGuid()));
            Assert.That((int)plain.StatusCode, Is.EqualTo(403), "a plain request without a key");
            var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, new Uri(_relay.Http, Constants.ProducerPathPrefix + Guid.NewGuid()));
            req.Headers.TryAddWithoutValidation("Authorization", TestRelay.Key);
            Assert.That((int)(await http.SendAsync(req)).StatusCode, Is.EqualTo(400), "not a WebSocket request");
        }

        [Test]
        public async Task CompressionIsNeverNegotiatedAndReservedBitsClose1002()
        {
            var g = Guid.NewGuid();
            using var raw = await RawClient.UpgradeAsync(_relay.Http, "/" + Constants.ProducerPathPrefix + g,
                RawClient.WebSocketHeaders(extra: "Sec-WebSocket-Extensions: permessage-deflate; client_max_window_bits"));
            Assert.That(raw.Status, Is.EqualTo(101));
            Assert.That(raw.ResponseHead, Does.Not.Contain("Sec-WebSocket-Extensions").IgnoreCase, "no extension accepted");
            Assert.That(raw.ResponseHead, Does.Contain("Sec-WebSocket-Protocol: " + Constants.Subprotocol));
            await raw.SendFrameAsync(2, Wire.Encode(new ProducerMessage { Hello = Hello(1000, 1000) }), rsv: 4); // RSV1: a compressed frame
            Assert.That(await raw.ReadCloseAsync(), Is.EqualTo(1002));
        }

        [Test]
        public async Task LiveSessionIsNotTakenOver()
        {
            var g = Guid.NewGuid();
            var a = _producers.Start(_relay.Base, g, 1000, 1000, Producers.World(30, 2, 0, 0, 0));
            Assert.That(await Wait.For(() => a.ActiveSessions == 1), Is.True);
            var aSession = _relay.Core.Registry.CurrentSession(g);
            // A second producer for the same region is refused with 409 and keeps retrying; the live session keeps the region.
            var b = _producers.Start(_relay.Base, g, 1000, 1000, Producers.World(31, 1, 0, 0, 0));
            Assert.That(await Wait.For(() => b.LastHttpStatus == 409 && b.Connections >= 3), Is.True, "409 and retries");
            Assert.That(_relay.Core.Registry.CurrentSession(g), Is.SameAs(aSession));
            Assert.That(b.ActiveSessions, Is.EqualTo(0));
            Assert.That(_relay.Logs.All, Does.Contain("refused (409)"), "the conflict is logged");
            Assert.That(_relay.Logs.All, Does.Not.Contain(TestRelay.Key));
        }

        [Test]
        public async Task SupersedeAfterSilenceCloses4001()
        {
            var g = Guid.NewGuid();
            var stalled = false;
            var gate = new SemaphoreSlim(0);
            var a = _producers.Start(_relay.Base, g, 1000, 1000, Producers.World(32, 2, 0, 0, 0), o => o.BeforeSend = async ct =>
            {
                if (stalled) { await gate.WaitAsync(ct); }
            });
            Assert.That(await Wait.For(() => a.ActiveSessions == 1 && _relay.Core.Registry.CurrentSession(g)?.MessagesAccepted > 2), Is.True);
            var aSession = _relay.Core.Registry.CurrentSession(g);
            stalled = true; // A stops sending (its socket stays open)
            var b = _producers.Start(_relay.Base, g, 1000, 1000, Producers.World(33, 1, 0, 0, 0));
            Assert.That(await Wait.For(() => b.ActiveSessions == 1, 5000), Is.True, "B took the region after the silence");
            Assert.That(aSession.Socket.CloseCodeSent, Is.EqualTo(CloseCodes.Superseded).Or.EqualTo(CloseCodes.Timeout));
            Assert.That(_relay.Core.Registry.CurrentSession(g), Is.Not.SameAs(aSession));
            gate.Release(100);
        }

        [Test]
        public async Task GridCoordinatesHeldByAnotherRegionClose4005()
        {
            var a = _producers.Start(_relay.Base, Guid.NewGuid(), 1000, 1000, Producers.World(34, 1, 0, 0, 0));
            Assert.That(await Wait.For(() => a.ActiveSessions == 1), Is.True);
            var b = _producers.Start(_relay.Base, Guid.NewGuid(), 1000, 1000, Producers.World(35, 1, 0, 0, 0));
            Assert.That(await Wait.For(() => b.LastCloseCode == 4005), Is.True);
            Assert.That(a.ActiveSessions, Is.EqualTo(1), "the earlier session keeps them");
        }

        // ---------------- handshake and decoding, over a raw socket ----------------

        private static ProducerHello Hello(uint x, uint y) => new ProducerHello { GridX = x, GridY = y, RegionSizeM = 256, SessionNonce = 0x1234567890abcdef, Software = "raw/1" };

        private async Task<RawClient> Open(Guid? region = null)
        {
            var raw = await RawClient.UpgradeAsync(_relay.Http, "/" + Constants.ProducerPathPrefix + (region ?? Guid.NewGuid()), RawClient.WebSocketHeaders());
            Assert.That(raw.Status, Is.EqualTo(101));
            return raw;
        }

        private async Task<RawClient> OpenActive(uint x = 1200, uint y = 1200)
        {
            var raw = await Open();
            await raw.SendBinaryAsync(Wire.Encode(new ProducerMessage { Hello = Hello(x, y) }));
            return raw;
        }

        private static IEnumerable<TestCaseData> Bad()
        {
            yield return new TestCaseData(new byte[] { 0x0f, 0x00 }, 1007).SetName("WireType7Closes1007");
            yield return new TestCaseData(new byte[] { 0x0a, 0x05, 0x08 }, 1007).SetName("LengthPastTheEndCloses1007");
            yield return new TestCaseData(new byte[] { 0x08, 0x01 }, 1007).SetName("MessageFieldAsVarintCloses1007");
            yield return new TestCaseData(new byte[] { 0x0a, 0x0b, 0x08, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff }, 1007).SetName("OverlongVarintCloses1007");
            yield return new TestCaseData(new byte[] { 0x00 }, 1007).SetName("FieldZeroCloses1007");
            yield return new TestCaseData(Array.Empty<byte>(), 4000).SetName("EmptyMessageHasNoBodyCloses4000");
            yield return new TestCaseData(Enumerable.Repeat((byte)0x7b, 50_000).Concat(Enumerable.Repeat((byte)0x7c, 50_000)).ToArray(), 1007).SetName("DeeplyNestedGroupsClose1007");
            yield return new TestCaseData(Wire.Encode(new ProducerMessage { Hello = Hello(1, 1), Data = new RegionData() }), 4000).SetName("BothOneofMembersClose4000");
            yield return new TestCaseData(Wire.Encode(new ProducerMessage { Data = new RegionData { MessageSeq = 1, ControlSeq = 1, Effective = DefaultLadder.Level(0) } }), 4000).SetName("DataBeforeHelloCloses4000");
            yield return new TestCaseData(Wire.Encode(new ProducerMessage { Hello = new ProducerHello { GridX = 1, GridY = 1, RegionSizeM = 512, SessionNonce = 5 } }), 4000).SetName("RegionSize512Closes4000");
            yield return new TestCaseData(Wire.Encode(new ProducerMessage { Hello = new ProducerHello { GridX = 1, GridY = 1, RegionSizeM = 256 } }), 4000).SetName("ZeroNonceCloses4000");
            yield return new TestCaseData(Wire.Encode(new ProducerMessage { Hello = new ProducerHello { GridX = 1, GridY = 1, RegionSizeM = 256, SessionNonce = 5, SoftwareBytes = new byte[65] } }), 4000).SetName("SoftwareOver64BytesCloses4000");
        }

        [TestCaseSource(nameof(Bad))]
        public async Task MalformedFirstMessage(byte[] payload, int code)
        {
            using var raw = await Open();
            await raw.SendBinaryAsync(payload);
            Assert.That(await raw.ReadCloseAsync(), Is.EqualTo(code));
        }

        [Test]
        public async Task UnknownFieldsAreSkipped()
        {
            using var raw = await Open();
            var hello = Wire.Encode(new ProducerMessage { Hello = Hello(1300, 1300) });
            // An unknown field 15 (varint) and an unknown group inside the hello: skipped.
            var inner = Wire.Encode(Hello(1300, 1300)).Concat(new byte[] { 0x78, 0x2a, 0x7b, 0x08, 0x01, 0x7c }).ToArray();
            var outer = new List<byte> { 0x0a, (byte)inner.Length };
            outer.AddRange(inner);
            await raw.SendBinaryAsync(outer.ToArray());
            var got = new List<byte[]>();
            var close = raw.ReadCloseAsync(1500, got);
            Assert.That(await close, Is.Null.Or.EqualTo(4003), "accepted: the relay answers and then waits");
            Assert.That(got.Count, Is.GreaterThanOrEqualTo(1));
            var reply = Wire.Decode<RelayMessage>(got[0]);
            Assert.That(reply.Hello, Is.Not.Null);
            Assert.That(reply.Hello.Control.ControlSeq, Is.EqualTo(1u));
            Assert.That(reply.Hello.Features, Is.EqualTo(0ul));
            Assert.That(ParamsRules.ValidateControl(reply.Hello.Control), Is.Null);
            _ = hello;
        }

        [Test]
        public async Task SecondHelloCloses4000()
        {
            using var raw = await OpenActive();
            await raw.SendBinaryAsync(Wire.Encode(new ProducerMessage { Hello = Hello(1200, 1200) }));
            Assert.That(await raw.ReadCloseAsync(), Is.EqualTo(4000));
        }

        [Test]
        public async Task TextMessageCloses1003()
        {
            using var raw = await Open();
            await raw.SendFrameAsync(1, System.Text.Encoding.UTF8.GetBytes("hello"));
            Assert.That(await raw.ReadCloseAsync(), Is.EqualTo(1003));
        }

        [Test]
        public async Task OversizeMessageCloses1009WithoutReadingItAll()
        {
            using var raw = await Open();
            // A frame header announcing 300,000 bytes, then 262,145 of them: refused once past the limit.
            var payload = new byte[Limits.ProducerMessageBytes + 1];
            payload[0] = 0x0a;
            await raw.SendBinaryAsync(payload);
            Assert.That(await raw.ReadCloseAsync(), Is.EqualTo(1009));
        }

        [Test]
        public async Task FragmentedOversizeMessageCloses1009()
        {
            using var raw = await Open();
            var chunk = new byte[65536];
            await raw.SendFrameAsync(2, chunk, fin: false);
            for (int i = 0; i < 3; i++) { await raw.SendFrameAsync(0, chunk, fin: false); }
            await raw.SendFrameAsync(0, new byte[] { 1 }, fin: false);
            Assert.That(await raw.ReadCloseAsync(), Is.EqualTo(1009));
        }

        [Test]
        public async Task HelloDeadlineCloses4003()
        {
            using var raw = await Open();
            Assert.That(await raw.ReadCloseAsync(3000), Is.EqualTo(4003));
        }

        [Test]
        public async Task SilenceCloses4003()
        {
            using var raw = await OpenActive(1210, 1210);
            Assert.That(await raw.ReadCloseAsync(4000), Is.EqualTo(4003));
        }

        [Test]
        public async Task UnknownFrameKindIsAViolation()
        {
            using var raw = await OpenActive(1220, 1220);
            var data = new RegionData
            {
                MessageSeq = 1, ControlSeq = 1, Effective = DefaultLadder.Level(0),
                Frames = { new Frame { FrameSeq = 1, TMs = 5, Kind = 9, Epoch = 1 } },
            };
            await raw.SendBinaryAsync(Wire.Encode(new ProducerMessage { Data = data }));
            Assert.That(await raw.ReadCloseAsync(), Is.EqualTo(4000));
        }

        [Test]
        public async Task TooManyStatesInAFrameCloses1008()
        {
            using var raw = await OpenActive(1240, 1240);
            var frame = new Frame { FrameSeq = 1, TMs = 5, Kind = FrameKind.Snapshot, Epoch = 1 };
            for (uint i = 1; i <= 5000; i++) { frame.States.Add(new EntityState { Index = i, Op = Op.Added, Kind = EntityKind.Avatar }); }
            var data = new RegionData { MessageSeq = 1, ControlSeq = 1, Effective = DefaultLadder.Level(0), Frames = { frame } };
            await raw.SendBinaryAsync(Wire.Encode(new ProducerMessage { Data = data }));
            Assert.That(await raw.ReadCloseAsync(), Is.EqualTo(1008));
        }

        [Test]
        public async Task ProducerDiscardsHealWithAuthoritativeSnapshots()
        {
            var gate = new SemaphoreSlim(1, 1);
            bool stall = false;
            var world = Producers.World(36, 6, 3, 2, 1);
            var p = _producers.Start(_relay.Base, Guid.NewGuid(), 1250, 1250, world, o => o.BeforeSend = async ct =>
            {
                if (stall) { await gate.WaitAsync(ct); gate.Release(); }
            });
            await using var s = await TestSubscriber.ConnectAsync(_relay.Base);
            await s.SubscribeAsync(1, 1250, 1250, 1250, 1250);
            Assert.That(await Wait.For(() => s.Region(1250, 1250)?.Stream.HasFrame == true), Is.True);
            for (int round = 0; round < 3; round++)
            {
                await gate.WaitAsync();
                stall = true;
                await Task.Delay(700); // shorter than the silence timeout
                stall = false;
                gate.Release();
                await Task.Delay(600);
            }

            Assert.That(p.Core.DiscardedMessages, Is.GreaterThan(0), "the producer replaced stale messages");
            Assert.That(p.Connections, Is.EqualTo(1), "the relay accepted every healing snapshot");
            Assert.That(await Wait.For(() => s.Region(1250, 1250).Stream.Live.Keys.ToHashSet().SetEquals(p.Core.Engine.LiveIndices)), Is.True);
            Assert.That(s.Clean, Is.True, s.Problems);
        }

        [Test]
        public async Task FloodOfMessagesCloses4004()
        {
            // Beyond the 10 s burst allowance of 20 messages per second (R2-2).
            using var raw = await OpenActive(1230, 1230);
            for (ulong i = 1; i <= 260; i++)
            {
                await raw.SendBinaryAsync(Wire.Encode(new ProducerMessage { Data = new RegionData { MessageSeq = i, ControlSeq = 1, Effective = DefaultLadder.Level(0) } }));
            }

            Assert.That(await raw.ReadCloseAsync(), Is.EqualTo(4004));
        }

        [Test]
        public async Task WireVectorsForTheProducerLegCloseWithTheirCodes()
        {
            // Every rejected producer-to-relay vector that needs no session context, sent as the first message.
            var root = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(System.IO.Path.Combine(RepoRoot(), "docs", "live-map", "vectors", "wire.json"))).RootElement;
            int n = 0;
            foreach (var v in root.GetProperty("vectors").EnumerateArray())
            {
                if (v.GetProperty("direction").GetString() != "producer-to-relay" || v.TryGetProperty("context", out _)
                    || v.GetProperty("expect").GetProperty("result").GetString() != "reject" || v.GetProperty("expect").TryGetProperty("synthetic_length", out _))
                {
                    continue;
                }

                int code = v.GetProperty("expect").GetProperty("close_code").GetInt32();
                byte[] bytes = Convert.FromHexString(v.GetProperty("hex").GetString());
                using var raw = await Open();
                await raw.SendBinaryAsync(bytes);
                int? got = await raw.ReadCloseAsync();
                // A valid hello-free data message is a handshake violation (4000) before anything else is checked.
                bool isData = Wire.TryDecode<ProducerMessage>(bytes, out var m, out _) && m.Data != null;
                Assert.That(got, Is.EqualTo(isData ? 4000 : code), v.GetProperty("id").GetString());
                n++;
            }

            Assert.That(n, Is.GreaterThan(5));
        }

        internal static string RepoRoot()
        {
            for (var d = new System.IO.DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            {
                if (System.IO.Directory.Exists(System.IO.Path.Combine(d.FullName, "docs", "live-map", "vectors"))) { return d.FullName; }
            }

            throw new InvalidOperationException("repository root not found");
        }
    }
}
