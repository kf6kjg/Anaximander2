using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Anaximander.LiveMap.Visibility;
using NUnit.Framework;

namespace Anaximander.LiveMap.Tests
{
    /// <summary>producer.json: the reference results of the producer rules (quantization, levels, faces, particles, entities, opt-outs, emission).</summary>
    [TestFixture]
    public class ProducerVectorTests
    {
        private static IEnumerable<TestCaseData> Section(string section) =>
            Vectors.Array("producer.json", section, "cases").Select(c => new TestCaseData(Vectors.Id(c)).SetName(section + "/" + Vectors.Id(c)));

        private static JsonElement Case(string section, string id) => Vectors.Array("producer.json", section, "cases").First(c => Vectors.Id(c) == id);

        public static IEnumerable<TestCaseData> QuantizationCases() => Section("quantization");
        public static IEnumerable<TestCaseData> LevelCases() => Vectors.Array("producer.json", "levels", "cases").Select((c, i) => new TestCaseData(i).SetName("levels/" + i));
        public static IEnumerable<TestCaseData> FaceCases() => Section("faces");
        public static IEnumerable<TestCaseData> ParticleCases() => Section("particles");
        public static IEnumerable<TestCaseData> EntityCases() => Section("entities");
        public static IEnumerable<TestCaseData> OptOutCases() => Section("optouts");
        public static IEnumerable<TestCaseData> EmissionCases() => Section("emission");

        // ---- quantization ----

        private static float F(string s)
        {
            switch (s.ToLowerInvariant())
            {
                case "nan": return float.NaN;
                case "inf": return float.PositiveInfinity;
                case "-inf": return float.NegativeInfinity;
                default: return float.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
            }
        }

        [TestCaseSource(nameof(QuantizationCases))]
        public void Quantization(string id)
        {
            var c = Case("quantization", id);
            uint layout = c.GetProperty("layout").GetUInt32();
            uint kind = c.GetProperty("kind").GetString() == "avatar" ? EntityKind.Avatar : EntityKind.Physical;
            var p = c.GetProperty("position_m").EnumerateArray().Select(x => F(x.GetString())).ToArray();
            var v = c.GetProperty("velocity_mps").EnumerateArray().Select(x => F(x.GetString())).ToArray();
            bool ok = Quantizer.TryQuantize(layout, kind, p[0], p[1], p[2], v[0], v[1], v[2], 1, out var rec);
            var expect = c.GetProperty("expect");
            if (expect.ValueKind == JsonValueKind.Null)
            {
                Assert.That(ok, Is.False, "the entity is not reported in this region");
                return;
            }

            Assert.That(ok, Is.True);
            Assert.That(rec.Fields(layout), Is.EqualTo(expect.GetProperty("record_fields").EnumerateArray().Select(x => x.GetInt32()).ToArray()));
            Assert.That(Quantizer.Dequantize(layout, rec), Is.EqualTo(expect.GetProperty("decoded").EnumerateArray().Select(x => x.GetDouble()).ToArray()));
        }

        // ---- levels ----

        [TestCaseSource(nameof(LevelCases))]
        public void Levels(int i)
        {
            var c = Vectors.Array("producer.json", "levels", "cases").ElementAt(i);
            var p = MessageJson.FromJson<Params>(c.GetProperty("params"));
            Assert.That(ParamsRules.ValidateRanges(p), Is.Null);
            Assert.That(ParamsRules.Level(p), Is.EqualTo(c.GetProperty("level").GetUInt32()));
        }

        // ---- faces ----

        private static TextureSummary Summary(JsonElement face)
        {
            if (!face.TryGetProperty("texels", out var t) || t.ValueKind == JsonValueKind.String) { return null; }
            return TextureSummary.FromTexels(t.EnumerateArray().Select(x => (x[0].GetInt32(), x[1].GetInt32(), x[2].GetInt32(), x[3].GetInt32())).ToList());
        }

        private static FaceMaterial Material(JsonElement face)
        {
            if (!face.TryGetProperty("material", out var m)) { return new FaceMaterial(); }
            switch (m.GetProperty("kind").GetString())
            {
                case "pbr": return new FaceMaterial { Kind = MaterialKind.Pbr };
                case "missing": return new FaceMaterial { Kind = MaterialKind.Missing };
                case "malformed": return new FaceMaterial { Kind = MaterialKind.Malformed };
                default: return new FaceMaterial { Kind = MaterialKind.Legacy, Mode = m.GetProperty("mode").GetInt32(), Cutoff = m.GetProperty("cutoff").GetInt32() };
            }
        }

        public static FaceInput ToFace(JsonElement f)
        {
            var face = new FaceInput { Texture = Guid.Parse(f.GetProperty("texture").GetString()), Material = Material(f) };
            if (f.TryGetProperty("rgba_float", out var rf))
            {
                face.RgbaFloat = rf.EnumerateArray().Select(x => (float)x.GetDouble()).ToArray();
            }
            else
            {
                face.Alpha = f.GetProperty("alpha").GetInt32();
                face.Color = f.GetProperty("color").EnumerateArray().Select(x => x.GetInt32()).ToArray();
            }

            if (f.TryGetProperty("mapping", out var mp)) { face.Mapping = mp.GetInt32(); }
            if (f.TryGetProperty("finite", out var fin)) { face.Finite = fin.GetBoolean(); }
            return face;
        }

        [TestCaseSource(nameof(FaceCases))]
        public void Faces(string id)
        {
            var c = Case("faces", id);
            var f = c.GetProperty("face");
            var summary = Summary(f);
            var r = FaceRules.Evaluate(ToFace(f), _ => summary);
            var e = c.GetProperty("expect");
            Assert.That(r.Reason, Is.EqualTo(e.GetProperty("reason").GetString()));
            Assert.That(r.Counts, Is.EqualTo(e.GetProperty("counts").GetBoolean()));
            Assert.That(r.RendererMayDraw, Is.EqualTo(e.GetProperty("renderer_may_draw").GetBoolean()));
            if (r.Counts)
            {
                Assert.That(r.Rgb, Is.EqualTo(e.GetProperty("rgb").EnumerateArray().Select(x => x.GetInt32()).ToArray()));
            }
            else
            {
                Assert.That(e.GetProperty("rgb").ValueKind, Is.EqualTo(JsonValueKind.Null));
            }

            if (r.Counts) { Assert.That(r.RendererMayDraw, Is.True, "counts implies renderer_may_draw"); }
        }

        // ---- particles ----

        public static ParticleSystem ToParticles(JsonElement p, JsonElement owner)
        {
            var s = new ParticleSystem
            {
                BurstPartCount = p.GetProperty("burst_part_count").GetInt32(),
                BurstRateQ = p.GetProperty("burst_rate_q").GetInt32(),
                PartMaxAgeQ = p.GetProperty("part_max_age_q").GetInt32(),
                Flags = p.GetProperty("flags").GetInt32(),
                StartRgba = p.GetProperty("start_rgba").EnumerateArray().Select(x => x.GetInt32()).ToArray(),
                EndRgba = p.GetProperty("end_rgba").EnumerateArray().Select(x => x.GetInt32()).ToArray(),
                StartScale = p.GetProperty("start_scale").EnumerateArray().Select(x => x.GetInt32()).ToArray(),
                EndScale = p.GetProperty("end_scale").EnumerateArray().Select(x => x.GetInt32()).ToArray(),
                Texture = Guid.Parse(p.GetProperty("texture").GetString()),
            };
            if (p.TryGetProperty("src_max_age_q", out var sm)) { s.SrcMaxAgeQ = sm.GetInt32(); }
            if (p.TryGetProperty("observed_age_ms", out var oa)) { s.ObservedAgeMs = oa.GetInt64(); }
            if (p.TryGetProperty("blend_src", out var bs)) { s.BlendSrc = bs.GetInt32(); }
            if (p.TryGetProperty("blend_dst", out var bd)) { s.BlendDst = bd.GetInt32(); }
            return s;
        }

        [TestCaseSource(nameof(ParticleCases))]
        public void Particles(string id)
        {
            var c = Case("particles", id);
            var p = c.GetProperty("particles");
            var summary = Summary(p);
            var r = ParticleRules.Evaluate(ToParticles(p, c), _ => summary);
            var e = c.GetProperty("expect");
            Assert.That(r.Reason, Is.EqualTo(e.GetProperty("reason").GetString()));
            Assert.That(r.Visible, Is.EqualTo(e.GetProperty("visible").GetBoolean()));
            if (r.Visible)
            {
                Assert.That(MessageJson.Equal(MessageJson.ToJson(r.Summary), e.GetProperty("summary"), out string diff), Is.True, diff);
            }
            else
            {
                Assert.That(e.GetProperty("summary").ValueKind, Is.EqualTo(JsonValueKind.Null));
            }
        }

        // ---- entities ----

        [TestCaseSource(nameof(EntityCases))]
        public void Entities(string id)
        {
            var c = Case("entities", id);
            var en = c.GetProperty("entity");
            var input = new EntityInput { IsAvatar = en.GetProperty("type").GetString() == "avatar" };
            if (!input.IsAvatar)
            {
                input.ExtentM = en.GetProperty("extent_m").GetDouble();
                input.Physical = en.GetProperty("physical").GetBoolean();
                input.Vehicle = en.TryGetProperty("vehicle", out var veh) && veh.GetBoolean();
                input.Attachment = en.TryGetProperty("attachment", out var att) && att.GetBoolean();
                foreach (var pr in en.GetProperty("prims").EnumerateArray())
                {
                    var prim = new PrimInput { Link = pr.GetProperty("link").GetInt32() };
                    foreach (var f in pr.GetProperty("faces").EnumerateArray()) { prim.Faces.Add(ToFace(f)); }
                    if (pr.TryGetProperty("particles", out var pp)) { prim.Particles = ToParticles(pp, pr); }
                    if (pr.TryGetProperty("te_valid", out var tv)) { prim.TextureEntryValid = tv.GetBoolean(); }
                    if (pr.TryGetProperty("geometry_known", out var gk)) { prim.GeometryKnown = gk.GetBoolean(); }
                    input.Prims.Add(prim);
                }
            }

            var d = EntityRules.Decide(input, _ => null);
            var e = c.GetProperty("expect");
            if (e.ValueKind == JsonValueKind.Null)
            {
                Assert.That(d, Is.Null, "not a live entity");
                return;
            }

            Assert.That(d, Is.Not.Null);
            var json = MessageJson.ToJson(d.State);
            var expectState = System.Text.Json.Nodes.JsonNode.Parse(e.GetRawText()).AsObject();
            expectState.Remove("position_link");
            using var expectDoc = JsonDocument.Parse(expectState.ToJsonString());
            Assert.That(MessageJson.Equal(json, expectDoc.RootElement, out string diff), Is.True, diff + " in " + json.ToJsonString());
            if (e.TryGetProperty("position_link", out var pl))
            {
                Assert.That(d.PositionLink, Is.EqualTo(pl.GetInt32()));
            }
        }

        // ---- opt-outs ----

        private static OptOut Flag(string s) => s switch { "none" => OptOut.None, "avatars" => OptOut.Avatars, "all" => OptOut.All, _ => OptOut.Unknown };

        private static UserFlag User(JsonElement e, string name)
        {
            if (!e.TryGetProperty(name, out var u)) { return UserFlag.Off; }
            return u.ValueKind == JsonValueKind.String ? UserFlag.Unknown : u.GetBoolean() ? UserFlag.On : UserFlag.Off;
        }

        [TestCaseSource(nameof(OptOutCases))]
        public void OptOuts(string id)
        {
            var c = Case("optouts", id);
            var w = c.GetProperty("world");
            var world = new OptOutWorld { Region = Flag(w.GetProperty("region_optout").GetString()) };
            foreach (var p in w.GetProperty("parcels").EnumerateArray())
            {
                var cells = p.GetProperty("cells").EnumerateArray().Select(x => x.GetInt32()).ToArray();
                world.Parcels.Add(new ParcelInfo { Id = p.GetProperty("id").GetString(), X0 = cells[0], Y0 = cells[1], X1 = cells[2], Y1 = cells[3], OptOut = Flag(p.GetProperty("optout").GetString()) });
            }

            var en = c.GetProperty("entity");
            var entity = new OptOutEntity { IsAvatar = en.GetProperty("type").GetString() == "avatar", User = User(en, "user_optout") };
            if (en.TryGetProperty("seated", out var seated))
            {
                foreach (var s in seated.EnumerateArray()) { entity.Seated.Add(new SeatedAvatar { User = User(s, "user_optout") }); }
            }

            var pos = c.GetProperty("position_m").EnumerateArray().Select(x => x.GetDouble()).ToArray();
            var r = OptOutRules.Evaluate(world, entity, pos[0], pos[1]);
            var e = c.GetProperty("expect");
            Assert.That(r.Suppressed, Is.EqualTo(e.GetProperty("suppressed").GetBoolean()));
            Assert.That(r.Reason, Is.EqualTo(e.GetProperty("reason").ValueKind == JsonValueKind.Null ? null : e.GetProperty("reason").GetString()));
        }

        // ---- emission ----

        [TestCaseSource(nameof(EmissionCases))]
        public void Emission(string id)
        {
            var c = Case("emission", id);
            var lim = new EmissionLimiter<string>(1000);
            var input = c.GetProperty("input").EnumerateArray().ToList();
            var expect = c.GetProperty("expect").EnumerateArray().ToList();
            Assert.That(expect.Count, Is.EqualTo(input.Count));
            for (int i = 0; i < input.Count; i++)
            {
                long t = input[i][0].GetInt64();
                var op = lim.Sample(t, input[i][1].GetBoolean(), input[i][2].GetString(), out string state);
                var e = expect[i];
                Assert.That(e.GetProperty("t_ms").GetInt64(), Is.EqualTo(t));
                string want = e.GetProperty("op").ValueKind == JsonValueKind.Null ? null : e.GetProperty("op").GetString();
                string got = op == EmittedOp.None ? null : op.ToString().ToLowerInvariant();
                Assert.That(got, Is.EqualTo(want), $"{id} at t={t}");
                if (want == "added" || want == "updated")
                {
                    Assert.That(state, Is.EqualTo(e.GetProperty("state").GetString()), $"{id} at t={t}");
                }
            }
        }
    }
}
