using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using NUnit.Framework;

namespace Anaximander.LiveMap.Tests
{
    /// <summary>Every session of sessions.json: the relay's model of the producer leg and the subscriber's model of its leg.</summary>
    [TestFixture]
    public class SessionVectorTests
    {
        // The rule each rejected step exercises.
        private static readonly Dictionary<string, string> ProducerRule = new Dictionary<string, string>
        {
            ["hidden-with-fields"] = "end-fields", ["hide-with-motion-same-frame"] = "motion-for-ended", ["motion-after-remove"] = "motion-not-live",
            ["second-hello"] = "second-hello", ["data-before-relay-hello"] = "data-before-relay-hello", ["delta-first"] = "first-frame-delta",
            ["frame-gap"] = "frame-seq", ["frame-duplicate"] = "frame-seq", ["time-not-increasing"] = "t-ms-not-increasing", ["frames-too-close"] = "frames-too-close",
            ["message-seq-gap"] = "message-seq", ["snapshot-too-soon"] = "snapshot-too-soon", ["update-after-rotation"] = "update-rate",
            ["epoch-skip"] = "snapshot-epoch", ["stale-epoch-delta"] = "delta-epoch", ["layout-change-without-snapshot"] = "layout-change-needs-snapshot",
            ["delta-after-aggregate"] = "delta-after-aggregate", ["finer-aggregate-than-control"] = "richer-aggregate", ["kinds-drop-without-remove"] = "kind-not-allowed",
            ["control-richer"] = "richer-interval", ["control-unknown"] = "control-unknown", ["control-goes-back"] = "control-goes-back",
            ["fewer-frames-per-message-than-control"] = "richer-frames-per-message", ["update-rate-limit"] = "update-rate", ["added-without-motion"] = "added-without-motion",
            ["added-twice"] = "added-live", ["states-unordered"] = "states-order", ["motion-duplicate-index"] = "motion-order", ["avatar-appearance"] = "avatar-appearance",
            ["emitter-without-particles"] = "emitter-particles", ["over-dot-cap"] = "max-entities",
            ["orientation-missing-on-add"] = "appearance-without-orientation", ["orientation-without-appearance"] = "orientation-without-appearance",
            ["orientation-for-ended"] = "orientation-for-ended", ["orientation-after-dropping-appearance"] = "orientation-without-appearance",
            ["update-gains-appearance-without-orientation"] = "appearance-without-orientation", ["snapshot-orientation-set"] = "snapshot-orientation-sets",
        };

        private static readonly Dictionary<string, string> SubscriberRule = new Dictionary<string, string>
        {
            ["gap-then-resync"] = "frame-seq", ["hidden-on-subscriber-leg"] = "hidden-on-subscriber-leg", ["stream-start-wrong-epoch"] = "snapshot-epoch",
            ["kinds-filter"] = "kind-not-allowed", ["relay-layout-change"] = "layout-change-needs-snapshot", ["region-twice"] = "region-twice", ["no-welcome"] = "welcome-first",
            ["sprite-without-orientation"] = "snapshot-orientation-sets",
        };

        public static IEnumerable<TestCaseData> ProducerCases() =>
            Vectors.Array("sessions.json", "producer_sessions").Select(s => new TestCaseData(Vectors.Id(s)).SetName("producer-session/" + Vectors.Id(s)));

        public static IEnumerable<TestCaseData> SubscriberCases() =>
            Vectors.Array("sessions.json", "subscriber_sessions").Select(s => new TestCaseData(Vectors.Id(s)).SetName("subscriber-session/" + Vectors.Id(s)));

        [Test]
        public void DefaultControlIsTheCodecDefault()
        {
            var c = MessageJson.FromJson<Control>(Vectors.Load("sessions.json").GetProperty("control"));
            Assert.That(MessageJson.Equal(MessageJson.ToJson(DefaultLadder.DefaultControl()), Vectors.Load("sessions.json").GetProperty("control"), out string diff), Is.True, diff);
            Assert.That(c.ControlSeq, Is.EqualTo(1u));
        }

        [TestCaseSource(nameof(ProducerCases))]
        public void ProducerSession(string id)
        {
            var session = Vectors.Array("sessions.json", "producer_sessions").First(s => Vectors.Id(s) == id);
            var model = new ProducerSessionModel();
            var steps = session.GetProperty("steps").EnumerateArray().ToList();
            for (int i = 0; i < steps.Count; i++)
            {
                var step = steps[i];
                string dir = step.GetProperty("direction").GetString();
                byte[] bytes = Vectors.Hex(step.GetProperty("hex").GetString());
                var expect = step.GetProperty("expect");
                var expected = step.GetProperty("message");
                string where = $"{id} step {i}";
                Violation v;
                if (dir == "producer-to-relay")
                {
                    Assert.That(Wire.TryDecode<ProducerMessage>(bytes, out var m, out v), Is.True, where + ": " + v);
                    Check(m, bytes, expected, where);
                    v = model.OnProducerMessage(m);
                }
                else
                {
                    Assert.That(Wire.TryDecode<RelayMessage>(bytes, out var m, out v), Is.True, where + ": " + v);
                    Check(m, bytes, expected, where);
                    v = model.OnRelayMessage(m);
                }

                if (expect.GetProperty("result").GetString() == "accept")
                {
                    Assert.That(v, Is.Null, where + ": " + v);
                    if (expect.TryGetProperty("state", out var state))
                    {
                        Assert.That(MessageJson.Equal(StateJson.Stream(model.Stream), state, out string diff), Is.True, where + ": state differs: " + diff);
                    }
                }
                else
                {
                    Assert.That(v, Is.Not.Null, where + ": must be rejected");
                    Assert.That(v.Class.ToString().ToLowerInvariant(), Is.EqualTo(expect.GetProperty("error").GetString()), where + ": " + v);
                    Assert.That(v.CloseCode, Is.EqualTo(expect.GetProperty("close_code").GetInt32()), where + ": " + v);
                    Assert.That(ProducerRule.TryGetValue(id, out string rule), Is.True, "no expected rule for " + id);
                    Assert.That(v.Rule, Is.EqualTo(rule), where + ": " + v);
                    Assert.That(i, Is.EqualTo(steps.Count - 1), "a session ends at its first close");
                }
            }
        }

        [TestCaseSource(nameof(SubscriberCases))]
        public void SubscriberSession(string id)
        {
            var session = Vectors.Array("sessions.json", "subscriber_sessions").First(s => Vectors.Id(s) == id);
            var model = new SubscriberModel();
            var steps = session.GetProperty("steps").EnumerateArray().ToList();
            for (int i = 0; i < steps.Count; i++)
            {
                var step = steps[i];
                string dir = step.GetProperty("direction").GetString();
                byte[] bytes = Vectors.Hex(step.GetProperty("hex").GetString());
                var expect = step.GetProperty("expect");
                var expected = step.GetProperty("message");
                string where = $"{id} step {i}";
                if (dir == "subscriber-to-relay")
                {
                    Assert.That(Wire.TryDecode<SubscriberMessage>(bytes, out var sm, out var sv), Is.True, where + ": " + sv);
                    Check(sm, bytes, expected, where);
                    if (sm.Subscribe != null)
                    {
                        Assert.That(SubscribeRules.Validate(sm.Subscribe, model.Welcome?.MaxTiles ?? 64), Is.Null, where);
                        model.OnSubscribeSent(sm.Subscribe);
                    }

                    continue;
                }

                Assert.That(Wire.TryDecode<RelayToSubscriber>(bytes, out var rm, out var dv), Is.True, where + ": " + dv);
                Check(rm, bytes, expected, where);
                var v = model.OnRelayMessage(rm, out var resync);
                if (expect.GetProperty("result").GetString() == "accept")
                {
                    Assert.That(v, Is.Null, where + ": " + v);
                    Assert.That(MessageJson.Equal(StateJson.Regions(model), expect.GetProperty("regions"), out string diff), Is.True, where + ": regions differ: " + diff);
                    var want = expect.GetProperty("resync").EnumerateArray().Select(p => (X: p[0].GetUInt32(), Y: p[1].GetUInt32())).ToList();
                    Assert.That(resync.Select(r => (r.X, r.Y)).ToList(), Is.EqualTo(want), where + ": resync");
                    if (want.Count > 0)
                    {
                        Assert.That(SubscriberRule.TryGetValue(id, out string rule), Is.True, "no expected rule for " + id);
                        Assert.That(model.LastRegionViolations.All(x => x.Violation.Rule == rule && x.Violation.Class == ErrorClass.Region), Is.True,
                            where + ": " + string.Join("; ", model.LastRegionViolations.Select(x => x.Violation)));
                    }
                }
                else
                {
                    Assert.That(v, Is.Not.Null, where + ": must be rejected");
                    Assert.That(v.Class.ToString().ToLowerInvariant(), Is.EqualTo(expect.GetProperty("error").GetString()), where + ": " + v);
                    Assert.That(v.CloseCode, Is.EqualTo(expect.GetProperty("close_code").GetInt32()), where + ": " + v);
                    Assert.That(SubscriberRule.TryGetValue(id, out string rule), Is.True);
                    Assert.That(v.Rule, Is.EqualTo(rule), where + ": " + v);
                    Assert.That(i, Is.EqualTo(steps.Count - 1));
                }
            }
        }

        // The step's hex equals its message (decoded and, canonical, re-encoded both ways).
        private static void Check(object decoded, byte[] bytes, JsonElement expected, string where)
        {
            Assert.That(MessageJson.Equal(MessageJson.ToJson(decoded), expected, out string diff), Is.True, where + ": decoded message differs: " + diff);
            object built = decoded switch
            {
                ProducerMessage => MessageJson.FromJson<ProducerMessage>(expected),
                RelayMessage => MessageJson.FromJson<RelayMessage>(expected),
                SubscriberMessage => MessageJson.FromJson<SubscriberMessage>(expected),
                _ => (object)MessageJson.FromJson<RelayToSubscriber>(expected),
            };
            Assert.That(Enc(built), Is.EqualTo(bytes), where + ": the message's encoding differs from the step's bytes");
            Assert.That(Enc(decoded), Is.EqualTo(bytes), where + ": re-encoding differs");
        }

        private static byte[] Enc(object m) => m switch
        {
            ProducerMessage x => Wire.Encode(x),
            RelayMessage x => Wire.Encode(x),
            SubscriberMessage x => Wire.Encode(x),
            RelayToSubscriber x => Wire.Encode(x),
            _ => throw new ArgumentException(),
        };
    }
}
