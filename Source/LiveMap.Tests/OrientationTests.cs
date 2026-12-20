using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using NUnit.Framework;

namespace Anaximander.LiveMap.Tests
{
    /// <summary>The orientation codec (protocol.md, "Orientation records"): orientation.json, the canonical sign, precision, and the record blob.</summary>
    [TestFixture]
    public class OrientationTests
    {
        public static IEnumerable<TestCaseData> Cases() =>
            Vectors.Array("orientation.json", "cases").Select(c => new TestCaseData(Vectors.Id(c)).SetName("orientation/" + Vectors.Id(c)));

        private static float Parse(string s) => s switch
        {
            "nan" => float.NaN,
            "inf" => float.PositiveInfinity,
            _ => float.Parse(s, CultureInfo.InvariantCulture),
        };

        [TestCaseSource(nameof(Cases))]
        public void Vector(string id)
        {
            var c = Vectors.Array("orientation.json", "cases").First(x => Vectors.Id(x) == id);
            var q = c.GetProperty("input").EnumerateArray().Select(x => Parse(x.GetString())).ToArray();
            uint code = Orientation.Encode(q[0], q[1], q[2], q[3]);
            Assert.That(code, Is.EqualTo(c.GetProperty("code").GetUInt32()));
            Assert.That(code.ToString("x6"), Is.EqualTo(c.GetProperty("code_hex").GetString()));
            var d = Orientation.Decode(code);
            var want = c.GetProperty("decoded").EnumerateArray().Select(x => x.GetDouble()).ToArray();
            Assert.That(new[] { d.X, d.Y, d.Z, d.W }, Is.EqualTo(want).Within(1e-9));
            Assert.That(Orientation.HeadingTurns(d), Is.EqualTo(c.GetProperty("heading_turns").GetDouble()).Within(1e-8));
            if (c.TryGetProperty("error_deg", out var err))
            {
                double n = Math.Sqrt(q.Sum(v => (double)v * v));
                var input = (q[0] / n, q[1] / n, q[2] / n, q[3] / n);
                Assert.That(Orientation.AngleBetween(input, d) * 180 / Math.PI, Is.EqualTo(err.GetDouble()).Within(1e-3));
            }
        }

        [Test]
        public void InvalidCodesAreRejectedAndEveryEncodedCodeIsValid()
        {
            foreach (var c in Vectors.Array("orientation.json", "invalid"))
            {
                Assert.That(Orientation.IsValid(c.GetProperty("code").GetUInt32()), Is.False, c.GetProperty("reason").GetString());
            }

            var random = new Random(7);
            for (int i = 0; i < 20000; i++)
            {
                uint code = Orientation.Encode((float)random.NextDouble() * 2 - 1, (float)random.NextDouble() * 2 - 1, (float)random.NextDouble() * 2 - 1, (float)random.NextDouble() * 2 - 1);
                Assert.That(Orientation.IsValid(code), Is.True);
            }
        }

        [Test]
        public void TheMeasuredPrecisionHolds()
        {
            // The vector file records the error over a deterministic sample; random rotations here must stay within the same bound.
            double bound = Vectors.Load("orientation.json").GetProperty("measured").GetProperty("max_error_deg").GetDouble() + 0.15;
            var random = new Random(11);
            double worst = 0;
            for (int i = 0; i < 50000; i++)
            {
                double[] v;
                double n;
                do
                {
                    v = new[] { random.NextDouble() * 2 - 1, random.NextDouble() * 2 - 1, random.NextDouble() * 2 - 1, random.NextDouble() * 2 - 1 };
                    n = Math.Sqrt(v.Sum(x => x * x));
                }
                while (n > 1 || n < 0.1);
                var q = (v[0] / n, v[1] / n, v[2] / n, v[3] / n);
                var back = Orientation.Decode(Orientation.Encode((float)q.Item1, (float)q.Item2, (float)q.Item3, (float)q.Item4));
                worst = Math.Max(worst, Orientation.AngleBetween(q, back) * 180 / Math.PI);
            }

            Assert.That(worst, Is.LessThan(bound), $"worst {worst:F3} degrees");
        }

        [Test]
        public void TheCanonicalSignGivesOneCodeToBothSignsAndTheShortWayToBlend()
        {
            var random = new Random(3);
            for (int i = 0; i < 2000; i++)
            {
                float x = (float)random.NextDouble() - .5f, y = (float)random.NextDouble() - .5f, z = (float)random.NextDouble() - .5f, w = (float)random.NextDouble() - .5f;
                Assert.That(Orientation.Encode(-x, -y, -z, -w), Is.EqualTo(Orientation.Encode(x, y, z, w)));
            }

            // Decoded, the dropped component is never negative: the largest component of every received orientation is on one side.
            var d = Orientation.Decode(Orientation.Encode(0, 0, -1, 0));
            Assert.That(d.Z, Is.GreaterThan(0.99));
        }

        [Test]
        public void ARotationAboutUpHasItsHeadingClockwiseFromNorth()
        {
            foreach (double degrees in new[] { 0, 10, 45, 90, 135, 180, 225, 270, 359 })
            {
                // A counterclockwise turn of d degrees is a heading of (360 - d) mod 360.
                double half = degrees * Math.PI / 360;
                var d = Orientation.Decode(Orientation.Encode(0, 0, (float)Math.Sin(half), (float)Math.Cos(half)));
                double want = (360 - degrees) % 360 / 360;
                double got = Orientation.HeadingTurns(d);
                double diff = Math.Abs(got - want);
                Assert.That(Math.Min(diff, 1 - diff), Is.LessThan(0.004), $"{degrees} degrees: {got}");
            }
        }

        [Test]
        public void PitchAndRollDoNotTurnTheHeading()
        {
            var yaw = StandIn.SyntheticWorld.FromEuler(-Math.PI / 2, 0, 0);
            var tilted = StandIn.SyntheticWorld.FromEuler(-Math.PI / 2, 0.5, -0.6);
            double a = Orientation.HeadingTurns(Orientation.Decode(Orientation.Encode(yaw.X, yaw.Y, yaw.Z, yaw.W)));
            double b = Orientation.HeadingTurns(Orientation.Decode(Orientation.Encode(tilted.X, tilted.Y, tilted.Z, tilted.W)));
            Assert.That(a, Is.EqualTo(0.25).Within(0.004));
            Assert.That(b, Is.EqualTo(0.25).Within(0.006));
        }

        [Test]
        public void TheBlobRoundTripsAndRefusesAStrayByte()
        {
            var records = new List<OrientationRecord> { new OrientationRecord(1, 0x7FFFFF), new OrientationRecord(65535, 0x0A0B0C) };
            var blob = OrientationBlob.Write(records);
            Assert.That(blob, Has.Length.EqualTo(10));
            Assert.That(blob, Is.EqualTo(new byte[] { 1, 0, 0xFF, 0xFF, 0x7F, 0xFF, 0xFF, 0x0C, 0x0B, 0x0A }));
            Assert.That(OrientationBlob.Read(blob), Is.EqualTo(records));
            Assert.That(OrientationBlob.Count(new byte[6]), Is.EqualTo(-1));
            Assert.That(OrientationBlob.Write(new List<OrientationRecord>()), Is.Null);
        }
    }
}
