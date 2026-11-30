using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Anaximander.LiveMap.Visibility;
using NUnit.Framework;

namespace Anaximander.LiveMap.Tests
{
    /// <summary>relay.json (derivations) and texture-entry.json (framing).</summary>
    [TestFixture]
    public class RelayAndTextureVectorTests
    {
        public static IEnumerable<TestCaseData> LayoutCases() =>
            Vectors.Array("relay.json", "layout_conversion", "cases").Select(c => new TestCaseData(Vectors.Id(c)).SetName("layout_conversion/" + Vectors.Id(c)));

        public static IEnumerable<TestCaseData> FloorCases() =>
            Vectors.Array("relay.json", "floor_params", "cases").Select(c => new TestCaseData(Vectors.Id(c)).SetName("floor_params/" + Vectors.Id(c)));

        public static IEnumerable<TestCaseData> TextureCases() =>
            Vectors.Array("texture-entry.json", "cases").Select(c => new TestCaseData(Vectors.Id(c)).SetName("texture-entry/" + Vectors.Id(c)));

        [TestCaseSource(nameof(LayoutCases))]
        public void LayoutConversion(string id)
        {
            var c = Vectors.Array("relay.json", "layout_conversion", "cases").First(x => Vectors.Id(x) == id);
            var full = c.GetProperty("full").EnumerateArray().Select(x => x.GetInt32()).ToList();
            var rec = MotionRecord.FromFields(1, full, Layout.Full);
            Assert.That(Quantizer.Coarsen(rec).Fields(Layout.Coarse), Is.EqualTo(c.GetProperty("derived_coarse").EnumerateArray().Select(x => x.GetInt32()).ToArray()));

            // The vector's full record is what the producer quantizes from the same inputs, and the producer's own coarse record is within one unit.
            var p = c.GetProperty("position_m").EnumerateArray().Select(x => float.Parse(x.GetString(), System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            var v = c.GetProperty("velocity_mps").EnumerateArray().Select(x => float.Parse(x.GetString(), System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            Assert.That(Quantizer.TryQuantize(Layout.Full, EntityKind.Physical, p[0], p[1], p[2], v[0], v[1], v[2], 1, out var f), Is.True);
            Assert.That(f.Fields(Layout.Full), Is.EqualTo(full.ToArray()));
            Assert.That(Quantizer.TryQuantize(Layout.Coarse, EntityKind.Physical, p[0], p[1], p[2], v[0], v[1], v[2], 1, out var co), Is.True);
            Assert.That(co.Fields(Layout.Coarse), Is.EqualTo(c.GetProperty("producer_coarse").EnumerateArray().Select(x => x.GetInt32()).ToArray()));
            var derived = Quantizer.Coarsen(f).Fields(Layout.Coarse);
            var own = co.Fields(Layout.Coarse);
            for (int i = 0; i < derived.Length; i++)
            {
                Assert.That(System.Math.Abs(derived[i] - own[i]), Is.LessThanOrEqualTo(1));
            }
        }

        [TestCaseSource(nameof(FloorCases))]
        public void FloorParams(string id)
        {
            var root = Vectors.Load("relay.json").GetProperty("floor_params");
            var c = root.GetProperty("cases").EnumerateArray().First(x => Vectors.Id(x) == id);
            var levels = root.GetProperty("levels");
            // The floor rows of the file are the default ladder rows.
            foreach (var l in levels.EnumerateObject())
            {
                Assert.That(MessageJson.Equal(MessageJson.ToJson(DefaultLadder.Level(int.Parse(l.Name))), l.Value, out string diff), Is.True, "ladder row " + l.Name + ": " + diff);
            }

            var producer = MessageJson.FromJson<Params>(c.GetProperty("producer"));
            var floor = MessageJson.FromJson<Params>(c.GetProperty("floor_params"));
            Assert.That(MessageJson.Equal(MessageJson.ToJson(floor), levels.GetProperty(c.GetProperty("floor_level").GetUInt32().ToString()), out string d2), Is.True, d2);
            var delivered = ParamsRules.Combine(producer, floor);
            Assert.That(MessageJson.Equal(MessageJson.ToJson(delivered), c.GetProperty("delivered"), out string d3), Is.True, d3);
            Assert.That(ParamsRules.Level(delivered), Is.EqualTo(c.GetProperty("level").GetUInt32()));
        }

        [TestCaseSource(nameof(TextureCases))]
        public void TextureEntryFramingVector(string id)
        {
            var c = Vectors.Array("texture-entry.json", "cases").First(x => Vectors.Id(x) == id);
            byte[] te = Vectors.Hex(c.GetProperty("hex").GetString());
            Assert.That(TextureEntryFraming.Check(te) == null, Is.EqualTo(c.GetProperty("valid").GetBoolean()), TextureEntryFraming.Check(te));
        }
    }

    [TestFixture]
    public class VectorFileTests
    {
        [Test]
        public void EveryVectorFileIsKnown()
        {
            var onDisk = System.IO.Directory.GetFiles(RepoRoot.Vectors, "*.json").Select(System.IO.Path.GetFileName).OrderBy(x => x).ToArray();
            Assert.That(onDisk, Is.EqualTo(Vectors.KnownFiles), "a new vector file needs tests");
        }

        [TestCase("producer.json")]
        [TestCase("relay.json")]
        [TestCase("sessions.json")]
        [TestCase("texture-entry.json")]
        [TestCase("wire.json")]
        public void FileHeader(string file)
        {
            var root = Vectors.Load(file);
            Assert.That(root.GetProperty("spec_version").GetString(), Is.EqualTo("1.0"));
            Assert.That(root.GetProperty("generator").GetString(), Is.EqualTo("eng/live-map/generate_vectors.py"));
        }
    }
}
