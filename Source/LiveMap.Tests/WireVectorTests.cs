using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using NUnit.Framework;

namespace Anaximander.LiveMap.Tests
{
    /// <summary>Every vector of wire.json: single messages (README.md, "Conformance vectors").</summary>
    [TestFixture]
    public class WireVectorTests
    {
        // Vectors whose bytes are accepted but are not the canonical encoding (README.md): they decode to a message but are not re-encoded byte for byte.
        private static readonly HashSet<string> NonCanonical = new HashSet<string>
        {
            "unknown-fields-skipped", "duplicate-scalar-last-wins", "overlong-varint-accepted", "numeric-wire-type-accepted", "invalid-utf8-software",
        };

        // The rule each rejection vector exercises (our rule ids), so a rejection for the wrong reason fails.
        private static readonly Dictionary<string, string> RejectRule = new Dictionary<string, string>
        {
            ["truncated"] = "decode", ["varint-too-long"] = "decode", ["varint-over-64-bits"] = "decode", ["uint32-overflow"] = "decode",
            ["length-overflow"] = "decode", ["wrong-wire-type"] = "decode", ["motion-as-varint"] = "decode", ["string-as-varint"] = "decode",
            ["scalar-as-bytes"] = "decode", ["wire-type-6"] = "decode", ["field-number-zero"] = "decode",
            ["empty-message"] = "exactly-one-body", ["both-bodies"] = "exactly-one-body",
            ["hello-region-size"] = "hello-region-size", ["hello-zero-nonce"] = "hello-nonce", ["hello-long-software"] = "hello-software",
            ["params-out-of-range"] = "params-frame-interval", ["params-unknown-layout"] = "params-layout", ["params-bad-cell"] = "params-aggregate-cell",
            ["params-missing"] = "effective-missing", ["too-many-frames"] = "too-many-frames", ["motion-stride"] = "motion-stride",
            ["motion-index-zero"] = "index-zero", ["aggregate-length"] = "aggregate-length", ["paused-with-frames"] = "paused-with-frames",
            ["oversize-producer-message"] = "message-size", ["too-many-entities"] = "states-per-frame",
            ["control-out-of-range"] = "control-max-entities",
            ["orientation-stride"] = "orientation-stride", ["orientation-reserved-bit"] = "orientation-code", ["orientation-component-127"] = "orientation-code",
            ["orientation-index-zero"] = "index-zero", ["orientation-for-avatar"] = "snapshot-orientation-sets",
            ["snapshot-appearance-without-orientation"] = "snapshot-orientation-sets",
            ["subscribe-bad-zoom"] = "subscribe-zoom", ["subscribe-unaligned"] = "subscribe-aligned", ["subscribe-inverted"] = "subscribe-inverted",
            ["subscribe-too-many-tiles"] = "subscribe-tiles", ["subscriber-level-mismatch"] = "level-mismatch",
        };

        public static IEnumerable<TestCaseData> Cases() =>
            Vectors.Array("wire.json", "vectors").Select(v => new TestCaseData(Vectors.Id(v)).SetName("wire/" + Vectors.Id(v)));

        private static JsonElement Find(string id) => Vectors.Array("wire.json", "vectors").First(v => Vectors.Id(v) == id);

        [Test]
        public void FileMetadata()
        {
            var root = Vectors.Load("wire.json");
            Assert.That(root.GetProperty("spec_version").GetString(), Is.EqualTo("1.1"));
            Assert.That(root.GetProperty("generator").GetString(), Is.EqualTo("eng/live-map/generate_vectors.py"));
        }

        [TestCaseSource(nameof(Cases))]
        public void Vector(string id)
        {
            var v = Find(id);
            string type = v.GetProperty("type").GetString();
            var direction = v.GetProperty("direction").GetString() switch
            {
                "producer-to-relay" => Direction.ProducerToRelay,
                "relay-to-producer" => Direction.RelayToProducer,
                "subscriber-to-relay" => Direction.SubscriberToRelay,
                _ => Direction.RelayToSubscriber,
            };
            var expect = v.GetProperty("expect");
            bool accept = expect.GetProperty("result").GetString() == "accept";
            byte[] bytes = Vectors.Hex(v.GetProperty("hex").GetString());

            if (expect.TryGetProperty("synthetic_length", out var syn))
            {
                RunSynthetic(id, v, expect, syn.GetInt64(), bytes, direction);
                return;
            }

            Violation violation = null;
            object message = null;
            switch (type)
            {
                case "ProducerMessage": message = Decode<ProducerMessage>(bytes, out violation); break;
                case "RelayMessage": message = Decode<RelayMessage>(bytes, out violation); break;
                case "SubscriberMessage": message = Decode<SubscriberMessage>(bytes, out violation); break;
                case "RelayToSubscriber": message = Decode<RelayToSubscriber>(bytes, out violation); break;
                default: Assert.Fail("unknown type " + type); break;
            }

            if (violation == null)
            {
                if (v.TryGetProperty("message", out var expected))
                {
                    Assert.That(MessageJson.Equal(MessageJson.ToJson(message), expected, out string diff), Is.True, "decoded message differs: " + diff);
                    if (!NonCanonical.Contains(id))
                    {
                        // The encoder is canonical: the message built from the vector's JSON encodes to exactly the vector's bytes ...
                        object built = type switch
                        {
                            "ProducerMessage" => MessageJson.FromJson<ProducerMessage>(expected),
                            "RelayMessage" => MessageJson.FromJson<RelayMessage>(expected),
                            "SubscriberMessage" => MessageJson.FromJson<SubscriberMessage>(expected),
                            _ => (object)MessageJson.FromJson<RelayToSubscriber>(expected),
                        };
                        Assert.That(Encode(built), Is.EqualTo(bytes), "encoding the vector's message differs from its bytes");
                    }
                }
                else if (id == "invalid-utf8-software")
                {
                    Assert.That(((ProducerMessage)message).Hello.SoftwareBytes, Is.EqualTo(new byte[] { 0xff, 0xfe }));
                }

                if (!NonCanonical.Contains(id))
                {
                    // ... and so does the decoded message (re-encoding).
                    Assert.That(Encode(message), Is.EqualTo(bytes), "re-encoding the decoded message differs from the vector's bytes");
                }

                violation = Semantic(id, v, message, direction);
            }

            if (accept)
            {
                Assert.That(violation, Is.Null, violation?.ToString());
                return;
            }

            Assert.That(violation, Is.Not.Null, "the vector must be rejected");
            AssertRejection(id, expect, violation);
        }

        private static void AssertRejection(string id, JsonElement expect, Violation violation)
        {
            string cls = expect.GetProperty("error").GetString();
            Assert.That(violation.Class.ToString().ToLowerInvariant(), Is.EqualTo(cls), violation.ToString());
            var cc = expect.GetProperty("close_code");
            if (cc.ValueKind == JsonValueKind.Null)
            {
                Assert.That(violation.CloseCode, Is.Null);
            }
            else
            {
                Assert.That(violation.CloseCode, Is.EqualTo(cc.GetInt32()), violation.ToString());
            }

            Assert.That(RejectRule.TryGetValue(id, out string rule), Is.True, "no expected rule recorded for " + id);
            Assert.That(violation.Rule, Is.EqualTo(rule), violation.ToString());
        }

        private static T Decode<T>(byte[] bytes, out Violation violation) where T : class
        {
            Wire.TryDecode<T>(bytes, out var m, out violation);
            return m;
        }

        private static byte[] Encode(object m) => m switch
        {
            ProducerMessage x => Wire.Encode(x),
            RelayMessage x => Wire.Encode(x),
            SubscriberMessage x => Wire.Encode(x),
            RelayToSubscriber x => Wire.Encode(x),
            _ => throw new ArgumentException(),
        };

        // ------------------------------------------------------------------------------------------------------------------------

        private static Violation Semantic(string id, JsonElement v, object message, Direction direction)
        {
            switch (message)
            {
                case ProducerMessage pm:
                    return pm.Hello != null ? Session.Fresh().OnProducerMessage(pm) : Session.MidSession(id, pm.Data).OnProducerMessage(pm);
                case RelayMessage rm:
                {
                    if (rm.Hello != null)
                    {
                        var s = Session.Fresh();
                        Assert.That(s.OnHello(Session.Hello()), Is.Null);
                        return s.OnRelayMessage(rm);
                    }

                    return Session.Active().OnRelayMessage(rm);
                }

                case SubscriberMessage sm:
                    return sm.Subscribe != null ? SubscribeRules.Validate(sm.Subscribe, 64) : null;
                case RelayToSubscriber rs:
                {
                    var model = new SubscriberModel();
                    if (rs.Welcome == null)
                    {
                        var vw = model.OnRelayMessage(new RelayToSubscriber { Welcome = new SubscriberWelcome { MaxTiles = 64, MaxRegions = 4096 } }, out _);
                        Assert.That(vw, Is.Null);
                    }

                    var v2 = model.OnRelayMessage(rs, out var resync);
                    if (v2 != null)
                    {
                        return v2;
                    }

                    return model.LastRegionViolations.Count > 0 ? model.LastRegionViolations[0].Violation : null;
                }
            }

            return null;
        }

        private static void RunSynthetic(string id, JsonElement v, JsonElement expect, long length, byte[] firstBytes, Direction direction)
        {
            Violation violation;
            if (id == "oversize-producer-message")
            {
                violation = Wire.CheckSize(direction, length);
            }
            else if (id == "too-many-entities")
            {
                // The recipe in the vector's description.
                var frame = new Frame { FrameSeq = 1, TMs = 0, Kind = FrameKind.Snapshot, Epoch = 1 };
                var records = new List<MotionRecord>();
                for (uint i = 1; i <= 4097; i++)
                {
                    frame.States.Add(new EntityState { Index = i, Op = Op.Added, Kind = EntityKind.Avatar });
                    records.Add(new MotionRecord(i, 100, 100, 100, 0, 0, 0));
                }

                frame.Motion = MotionBlob.Write(records, Layout.Full);
                var data = new RegionData
                {
                    MessageSeq = 1, ControlSeq = 1,
                    Effective = new Params { FrameIntervalMs = 200, FramesPerMessage = 1, Layout = 1, Kinds = 15 },
                };
                data.Frames.Add(frame);
                byte[] full = Wire.Encode(new ProducerMessage { Data = data });
                Assert.That(full.Length, Is.EqualTo(length), "canonical length of the synthetic message");
                Assert.That(Convert.ToHexString(SHA256.HashData(full)).ToLowerInvariant(), Is.EqualTo(expect.GetProperty("synthetic_sha256").GetString()));
                Assert.That(full.Take(firstBytes.Length).ToArray(), Is.EqualTo(firstBytes), "the vector's hex is the start of the encoding");
                Assert.That(Wire.TryDecode<ProducerMessage>(full, out var decoded, out violation), Is.True, violation?.ToString());
                violation = Session.Active().OnProducerMessage(decoded);
            }
            else
            {
                throw new InvalidOperationException("unknown synthetic vector " + id);
            }

            Assert.That(violation, Is.Not.Null);
            AssertRejection(id, expect, violation);
        }
    }

    /// <summary>Session presets for the wire vectors, which describe their context in prose ("mid-session").</summary>
    internal static class Session
    {
        public static ProducerHello Hello() => new ProducerHello
        {
            GridX = 1000, GridY = 1001, RegionSizeM = 256, SessionNonce = 9962459161288902424UL, StartUnixMs = 1795000000000UL, Software = "stand-in/1",
        };

        /// <summary>A session after the producer's hello (the relay's hello not yet sent).</summary>
        public static ProducerSessionModel Fresh() => new ProducerSessionModel();

        /// <summary>A session after both hellos with the default control (control_seq 1).</summary>
        public static ProducerSessionModel Active(Control control = null)
        {
            var s = new ProducerSessionModel();
            Assert.That(s.OnHello(Hello()), Is.Null);
            Assert.That(s.OnRelayMessage(new RelayMessage { Hello = new RelayHello { Control = control ?? DefaultLadder.DefaultControl() } }), Is.Null);
            return s;
        }

        /// <summary>
        /// A session in the middle: the vector's context says only "mid-session", so the preset is derived from the message: dots live in the
        /// message's epoch and layout, the previous frame one interval before the first frame, message_seq one less. Some accepted vectors
        /// need a live entity or a prior mode, which are listed here.
        /// </summary>
        public static ProducerSessionModel MidSession(string vectorId, RegionData d)
        {
            var control = DefaultLadder.DefaultControl();
            var s = Active(control);
            var first = d.Frames.FirstOrDefault();
            if (d.MessageSeq <= 1 && (first == null || first.FrameSeq <= 1))
            {
                return s; // a session's first message
            }

            var e = d.Effective ?? control.Params;
            var live = new List<(EntityState, MotionRecord, ulong)>();
            if (vectorId == "region-data-coarse-multi-frame")
            {
                live.Add((new EntityState { Index = 3, Kind = EntityKind.Avatar }, new MotionRecord(3, 9, 20, 2, 1, -1, 0), 0));
            }

            if (vectorId == "region-data-orientation-delta")
            {
                live.Add((new EntityState { Index = 3, Kind = EntityKind.Vehicle, Linkset = "6f2c1a9d03b84e57a1d2c3e4f5061728", Revision = "1", FootprintWidthCm = 800, FootprintHeightCm = 1200 },
                    new MotionRecord(3, 9, 20, 2, 1, -1, 0), 0));
            }

            uint epoch = first?.Epoch ?? 1;
            ulong lastSeq = first != null ? first.FrameSeq - 1 : 1;
            ulong lastT = first != null && first.TMs >= e.FrameIntervalMs ? first.TMs - e.FrameIntervalMs : 0;
            if (vectorId == "region-data-aggregate")
            {
                lastT = first.TMs - 1000;
            }

            var stream = StreamModel.MidSession(epoch, e.Layout, lastSeq, lastT, ParamsRules.Mode.Dots, live);
            var prev = new Params { FrameIntervalMs = 200, FramesPerMessage = e.FramesPerMessage, Layout = e.Layout, Kinds = 15 };
            return ProducerSessionModel.ActiveWith(control, d.MessageSeq - 1, stream, prev);
        }
    }
}
