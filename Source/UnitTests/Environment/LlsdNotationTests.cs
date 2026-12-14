using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Anaximander.Eep;
using NUnit.Framework;

namespace UnitTests.Eep;

[TestFixture]
public class LlsdNotationTests {
    internal static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "environment-fixtures", name));

    [Test]
    public void ReadsEveryAcceptedKind() {
        var value = (LlsdMap)LlsdNotation.Parse(
            "{'u':!,'t':t,'T':true,'F':FALSE,'one':1,'zero':0,'i':i-42,'r':r-6.666666666666667e-05,'neg':r-0,'id':u44928d3b-c6de-5c5f-8d76-7c349e8cf782," +
            "'s':'it\\'s \\x41\\n','d':\"double\",'raw':s(5)\"ab'cd\",'a':[r1,i2,[]],'m':{}}");
        Assert.That(value["u"], Is.SameAs(LlsdUndefined.Instance));
        Assert.That(((LlsdBoolean)value["t"]).Value && ((LlsdBoolean)value["T"]).Value && ((LlsdBoolean)value["one"]).Value);
        Assert.That(((LlsdBoolean)value["F"]).Value || ((LlsdBoolean)value["zero"]).Value, Is.False);
        Assert.That(((LlsdInteger)value["i"]).Value, Is.EqualTo(-42));
        Assert.That(((LlsdReal)value["r"]).Value, Is.EqualTo(-6.666666666666667e-05));
        Assert.That(double.IsNegative(((LlsdReal)value["neg"]).Value));
        Assert.That(((LlsdUuid)value["id"]).Value, Is.EqualTo(Guid.Parse("44928d3b-c6de-5c5f-8d76-7c349e8cf782")));
        Assert.That(((LlsdString)value["s"]).Value, Is.EqualTo("it's A\n"));
        Assert.That(((LlsdString)value["d"]).Value, Is.EqualTo("double"));
        Assert.That(((LlsdString)value["raw"]).Value, Is.EqualTo("ab'cd"));
        var array = (LlsdArray)value["a"];
        Assert.That(array.Items, Has.Count.EqualTo(3));
        Assert.That(((LlsdArray)array.Items[2]).Items, Is.Empty);
        Assert.That(((LlsdMap)value["m"]).Entries, Is.Empty);
    }

    [Test]
    public void AcceptsTheAssetHeaderAndWhitespaceBetweenTokens() {
        var value = (LlsdMap)LlsdNotation.Parse("<? llsd/notation ?>\n{ 'a' : [ r1 , r2 ] ,\n 'b':'x' }\n");
        Assert.That(((LlsdArray)value["a"]).Items, Has.Count.EqualTo(2));
        Assert.Throws<LlsdFormatException>(() => LlsdNotation.Parse("<? llsd/binary ?>\n{}"));
    }

    [Test]
    public void ReadsTheSynthesizedFixtures() {
        foreach (string name in new[] { "murky-water.llsd", "clear-water.llsd", "night-only.llsd", "overrides-red-water.llsd", "overrides-fixed-sun.llsd" })
            Assert.That(LlsdNotation.Parse(Fixture(name)), Is.InstanceOf<LlsdMap>(), name);
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase("{")]
    [TestCase("{'a'")]
    [TestCase("{'a':}")]
    [TestCase("{'a':r1,}")]
    [TestCase("{a:r1}")]
    [TestCase("[r1 r2]")]
    [TestCase("[r1,]")]
    [TestCase("'unterminated")]
    [TestCase("{}{}")]
    [TestCase("{} x")]
    [TestCase("r")]
    [TestCase("rx")]
    [TestCase("r1.2.3")]
    [TestCase("r0x10")]
    [TestCase("i1.5")]
    [TestCase("i99999999999")]
    [TestCase("u1234")]
    [TestCase("u44928d3b-c6de-5c5f-8d76-7c349e8cf78z")]
    [TestCase("'bad \\x4'")]
    [TestCase("'non ascii \\xff'")]
    [TestCase("s(3)\"ab\"")]
    [TestCase("s(x)\"ab\"")]
    [TestCase("s(99999999999)\"\"")]
    [TestCase("b64\"AAAA\"")]
    [TestCase("b(1)\"x\"")]
    [TestCase("d\"2026-01-01T00:00:00Z\"")]
    [TestCase("l\"http://example.invalid\"")]
    [TestCase("?")]
    [TestCase("<? llsd/notation")]
    public void RefusesMalformedInput(string text) {
        Assert.Throws<LlsdFormatException>(() => LlsdNotation.Parse(text));
    }

    [TestCase("rnan")]
    [TestCase("rNaN")]
    [TestCase("rinf")]
    [TestCase("r-inf")]
    [TestCase("rInfinity")]
    [TestCase("r1e999")]
    [TestCase("r-1e400")]
    public void RefusesNonFiniteReals(string text) {
        var error = Assert.Throws<LlsdFormatException>(() => LlsdNotation.Parse("[" + text + "]"));
        Assert.That(error.Message, Does.Not.Contain(text));
    }

    [Test]
    public void RefusesDuplicateKeys() {
        Assert.Throws<LlsdFormatException>(() => LlsdNotation.Parse("{'a':r1,'a':r2}"));
        Assert.Throws<LlsdFormatException>(() => LlsdNotation.Parse("{'a':r1,\"a\":r1}"));
        Assert.That(LlsdNotation.Parse("{'a':r1,'A':r2}"), Is.InstanceOf<LlsdMap>()); // Keys are case-sensitive.
    }

    [Test]
    public void EveryTruncationOfAFixtureIsRefusedWithoutAnotherExceptionType() {
        string text = Fixture("murky-water.llsd");
        for (int length = 0; length < text.Length; ++length)
            Assert.Throws<LlsdFormatException>(() => LlsdNotation.Parse(text[..length]), $"prefix {length}");
    }

    [Test]
    public void EverySingleCharacterCorruptionEitherParsesOrIsRefused() {
        string text = Fixture("overrides-fixed-sun.llsd");
        foreach (char replacement in "{}[]'\":,!rius0x\\")
            for (int i = 0; i < text.Length; ++i) {
                string corrupted = text[..i] + replacement + text[(i + 1)..];
                try { LlsdNotation.Parse(corrupted); }
                catch (LlsdFormatException) { }
            }
    }

    [Test]
    public void EnforcesTheByteLimitInUtf8() {
        var limits = new LlsdLimits { MaxBytes = 16 };
        Assert.That(LlsdNotation.Parse("'0123456789abcd'", limits), Is.InstanceOf<LlsdString>()); // Exactly 16 bytes.
        Assert.Throws<LlsdFormatException>(() => LlsdNotation.Parse("'0123456789abcde'", limits)); // 17 bytes.
        // 10 characters but 18 UTF-8 bytes: the limit counts bytes, as Halcyon's does.
        Assert.Throws<LlsdFormatException>(() => LlsdNotation.Parse("'éééééééé'", limits));
        string big = "'" + new string('a', LlsdLimits.Settings.MaxBytes - 1) + "'";
        Assert.Throws<LlsdFormatException>(() => LlsdNotation.Parse(big)); // 512 KiB + 1 byte.
    }

    [Test]
    public void RefusesInvalidUnicode() {
        Assert.Throws<LlsdFormatException>(() => LlsdNotation.Parse("'\ud800'"));
        Assert.That(((LlsdString)LlsdNotation.Parse("s(4)'😀'")).Value, Is.EqualTo("😀"));
        Assert.Throws<LlsdFormatException>(() => LlsdNotation.Parse("s(2)'😀'"));
    }

    [Test]
    public void EnforcesNestingDepth() {
        string Nested(int depth) => new string('[', depth) + new string(']', depth);
        Assert.That(LlsdNotation.Parse(Nested(16)), Is.InstanceOf<LlsdArray>());
        Assert.Throws<LlsdFormatException>(() => LlsdNotation.Parse(Nested(17)));
        // A hostile depth far beyond the limit is refused without recursing that deep.
        Assert.Throws<LlsdFormatException>(() => LlsdNotation.Parse(new string('[', 400_000)));
        Assert.Throws<LlsdFormatException>(() => LlsdNotation.Parse(string.Concat(Enumerable.Repeat("{'a':", 17)) + "r1" + new string('}', 17)));
    }

    [Test]
    public void EnforcesNodeStringAndContainerCounts() {
        var limits = new LlsdLimits { MaxNodes = 10, MaxStringLength = 4, MaxContainerLength = 3 };
        Assert.That(LlsdNotation.Parse("[r1,r2,r3]", limits), Is.InstanceOf<LlsdArray>());
        Assert.Throws<LlsdFormatException>(() => LlsdNotation.Parse("[r1,r2,r3,r4]", limits));
        Assert.Throws<LlsdFormatException>(() => LlsdNotation.Parse("{'a':r1,'b':r1,'c':r1,'d':r1}", limits));
        Assert.Throws<LlsdFormatException>(() => LlsdNotation.Parse("[[r1,r2],[r1,r2],[r1,r2],[r1]]", new LlsdLimits { MaxNodes = 10 }));
        Assert.That(LlsdNotation.Parse("'abcd'", limits), Is.InstanceOf<LlsdString>());
        Assert.Throws<LlsdFormatException>(() => LlsdNotation.Parse("'abcde'", limits));
        Assert.Throws<LlsdFormatException>(() => LlsdNotation.Parse("{'abcde':r1}", limits));
        Assert.Throws<LlsdFormatException>(() => LlsdNotation.Parse("s(5)'abcde'", limits));
        // Default limits: 152,000 values.
        string huge = "[" + string.Join(",", Enumerable.Repeat("[!,!,!,!,!,!,!,!,!,!]", 15_000)) + "]";
        Assert.Throws<LlsdFormatException>(() => LlsdNotation.Parse(huge, new LlsdLimits { MaxContainerLength = 100_000 }));
        string fits = "[" + string.Join(",", Enumerable.Repeat("[!,!,!,!,!,!,!,!,!,!]", 13_000)) + "]";
        Assert.That(LlsdNotation.Parse(fits, new LlsdLimits { MaxContainerLength = 100_000 }), Is.InstanceOf<LlsdArray>());
    }

    [Test]
    public void ObservesCancellation() {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => LlsdNotation.Parse("{}", cancellationToken: cancelled.Token));
        // Cancellation is an OperationCanceledException, never converted to a format refusal.
        var text = new StringBuilder("[");
        for (int i = 0; i < 100_000; ++i) text.Append(i == 0 ? "" : ",").Append("r1");
        text.Append(']');
        Assert.Throws<OperationCanceledException>(() => LlsdNotation.Parse(text.ToString(), new LlsdLimits { MaxContainerLength = 200_000 }, cancelled.Token));
        Assert.That(LlsdNotation.Parse(text.ToString(), new LlsdLimits { MaxContainerLength = 200_000 }), Is.InstanceOf<LlsdArray>());
    }

    [Test]
    public void ErrorMessagesDoNotEchoDocumentText() {
        var error = Assert.Throws<LlsdFormatException>(() => LlsdNotation.Parse("{'secret-key-material':?}"));
        Assert.That(error.Message, Does.Not.Contain("secret"));
        Assert.That(error.Message, Does.Contain("offset"));
    }
}
