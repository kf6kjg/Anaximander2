using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Anaximander;
using NUnit.Framework;

namespace UnitTests.Rendering;

/// <summary>
/// The bounded Materials protobuf reader against the committed Halcyon-shape fixtures and hand-built hostile inputs. Wire
/// bytes are written by an independent helper (never by the reader) from the documented protobuf layout.
/// </summary>
[TestFixture, Category("Rendering")]
public class MaterialBlobTests {
    internal static readonly Guid Asymmetric = Guid.Parse("01234567-89ab-cdef-1032-547698badcfe");

    // ---- Independent protobuf writer ---------------------------------------------------------------------------------

    internal static byte[] Varint(ulong value) {
        var bytes = new List<byte>();
        while (value >= 0x80) { bytes.Add((byte)(value | 0x80)); value >>= 7; }
        bytes.Add((byte)value);
        return bytes.ToArray();
    }
    internal static byte[] Tag(int field, int wire) => Varint((ulong)(field << 3 | wire));
    internal static byte[] Cat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
    internal static byte[] Len(int field, byte[] body) => Cat(Tag(field, 2), Varint((ulong)body.Length), body);
    internal static byte[] Vi(int field, ulong value) => Cat(Tag(field, 0), Varint(value));

    /// <summary>bcl.Guid message: fixed64 field 1 and 2 hold the two halves of Guid.ToByteArray().</summary>
    internal static byte[] GuidMessage(Guid guid, bool low = true, bool high = true) {
        var bytes = guid.ToByteArray();
        return Cat(low ? Cat(Tag(1, 1), bytes[..8]) : [], high ? Cat(Tag(2, 1), bytes[8..]) : []);
    }
    internal static byte[] Material(byte? mode, byte? cutoff) => Cat(mode.HasValue ? Vi(19, mode.Value) : [], cutoff.HasValue ? Vi(20, cutoff.Value) : []);
    internal static byte[] Entry(Guid key, byte? mode, byte? cutoff) => Len(1, Cat(Len(1, GuidMessage(key)), Len(2, Material(mode, cutoff))));
    internal static byte[] Blob(params (Guid Key, byte Mode, byte Cutoff)[] materials) =>
        Cat(materials.Select(m => Entry(m.Key, m.Mode, m.Cutoff)).ToArray());

    private static bool Read(byte[] blob, out Dictionary<Guid, MaterialAlpha> materials, out string error, MaterialLimits limits = null, CancellationToken ct = default) {
        bool ok = MaterialBlob.TryRead(blob, limits ?? MaterialLimits.Default, ct, out var result, out error);
        materials = result.ToDictionary(p => p.Key, p => p.Value);
        return ok;
    }
    private static void AssertRejected(byte[] blob, string why, MaterialLimits limits = null) {
        Assert.That(Read(blob, out var materials, out var error, limits), Is.False, why);
        Assert.That(materials, Is.Empty, "a rejected blob yields no partial dictionary: " + why);
        Assert.That(error, Is.Not.Null.And.Not.Empty, why);
    }

    private static byte[] FixtureBytes(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "geometry-fixtures", "materials", name));

    // ---- Every committed fixture through the production reader ---------------------------------------------------------

    [TestCase("mask128.pb")]
    [TestCase("omitted-scalars.pb")]
    [TestCase("blend.pb")]
    public void CommittedFixturesReadExactlyTheModeAndCutoffRecordedInExpectedJson(string name) {
        using var expected = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "geometry-fixtures", "expected.json")));
        var record = expected.RootElement.GetProperty("materials/" + name);
        Assert.That(Read(FixtureBytes(name), out var materials, out var error), Is.True, error);
        // The asymmetric key distinguishes the .NET Guid byte layout from canonical network-order UUID bytes.
        Assert.That(materials.Keys, Is.EqualTo(new[] { Guid.Parse(record.GetProperty("material_id").GetString()) }));
        Assert.That(materials[Asymmetric], Is.EqualTo(new MaterialAlpha((byte)record.GetProperty("alpha_mode").GetInt32(), (byte)record.GetProperty("cutoff").GetInt32())));
    }

    [Test]
    public void FixtureValuesAreTheDocumentedOnesAndOmittedScalarsAreProtobufZeroNotBlend() {
        Read(FixtureBytes("mask128.pb"), out var mask, out _);
        Assert.That(mask[Asymmetric], Is.EqualTo(new MaterialAlpha(MaterialAlphaMode.Mask, 128)));
        Read(FixtureBytes("blend.pb"), out var blend, out _);
        Assert.That(blend[Asymmetric], Is.EqualTo(new MaterialAlpha(MaterialAlphaMode.Blend, 0)));
        Read(FixtureBytes("omitted-scalars.pb"), out var omitted, out _);
        Assert.That(omitted[Asymmetric], Is.EqualTo(new MaterialAlpha(MaterialAlphaMode.None, 0)), "an empty value message is mode none, cutoff 0, not the application's blend default");
    }

    [Test]
    public void TheGuidKeyIsTheDotNetByteLayoutNotCanonicalUuidBytes() {
        var wire = FixtureBytes("mask128.pb");
        // Entry framing: 0a len | 0a len | 09 <8 bytes> | 11 <8 bytes> | 12 ... The fixed64 payloads are the Guid.ToByteArray() halves.
        Assert.That(Convert.ToHexString(wire[5..13]).ToLowerInvariant() + Convert.ToHexString(wire[14..22]).ToLowerInvariant(), Is.EqualTo("67452301ab89efcd1032547698badcfe"));
        Read(wire, out var materials, out _);
        Assert.That(materials.ContainsKey(Guid.Parse("01234567-89ab-cdef-1032-547698badcfe")), Is.True);
        // Reading the same 16 wire bytes as canonical network order would name a different UUID.
        Assert.That(materials.ContainsKey(new Guid(Convert.FromHexString("67452301ab89efcd1032547698badcfe"), bigEndian: true)), Is.False);
    }

    [Test]
    public void TheCommittedTruncatedFixtureAndEveryProperPrefixOfAnEntryAreRejected() {
        AssertRejected(FixtureBytes("truncated.pb"), "truncated.pb");
        var whole = FixtureBytes("mask128.pb");
        for (int length = 1; length < whole.Length; ++length) AssertRejected(whole[..length], $"prefix {length}/{whole.Length}");
        Assert.That(Read(whole[..0], out var empty, out _), Is.True, "no bytes at all is an empty dictionary");
        Assert.That(empty, Is.Empty);
    }

    [Test]
    public void NullAndEmptyBlobsAreEmptyDictionaries() {
        Assert.That(MaterialBlob.TryRead(null, MaterialLimits.Default, default, out var materials, out var error), Is.True, error);
        Assert.That(materials, Is.Empty);
        Assert.That(MaterialBlob.TryRead([], MaterialLimits.Default, default, out materials, out _), Is.True);
    }

    [Test]
    public void SeveralEntriesAndEveryModeAreRead() {
        var guids = Enumerable.Range(1, 5).Select(i => Guid.Parse($"{i:x8}-0000-0000-0000-00000000000{i}")).ToArray();
        var blob = Blob(guids.Select((g, i) => (g, (byte)i, (byte)(i * 50))).ToArray());
        Assert.That(Read(blob, out var materials, out var error), Is.True, error);
        for (int i = 0; i < 5; ++i) Assert.That(materials[guids[i]], Is.EqualTo(new MaterialAlpha((byte)i, (byte)(i * 50))));
    }

    // ---- Duplicates, missing parts, unknown tokens ------------------------------------------------------------------

    [Test]
    public void DuplicateKnownFieldsAndDuplicateMaterialKeysAreRejectedNotLastWins() {
        var key = GuidMessage(Asymmetric); var value = Material(2, 128);
        AssertRejected(Blob((Asymmetric, 2, 128), (Asymmetric, 1, 0)), "same material key twice");
        AssertRejected(Len(1, Cat(Len(1, key), Len(1, key), Len(2, value))), "key field twice in one entry");
        AssertRejected(Len(1, Cat(Len(1, key), Len(2, value), Len(2, value))), "value field twice in one entry");
        AssertRejected(Len(1, Cat(Len(1, Cat(GuidMessage(Asymmetric), GuidMessage(Asymmetric))), Len(2, value))), "both Guid halves twice");
        AssertRejected(Len(1, Cat(Len(1, key), Len(2, Cat(Vi(19, 2), Vi(19, 1), Vi(20, 5))))), "alpha mode twice");
        AssertRejected(Len(1, Cat(Len(1, key), Len(2, Cat(Vi(19, 2), Vi(20, 128), Vi(20, 129))))), "cutoff twice");
    }

    [Test]
    public void AnEntryNeedsAKeyAndAValueAndTheKeyCannotBeEmpty() {
        AssertRejected(Len(1, Len(2, Material(2, 128))), "no key");
        AssertRejected(Len(1, Len(1, GuidMessage(Asymmetric))), "no value");
        AssertRejected(Len(1, []), "empty entry");
        AssertRejected(Entry(Guid.Empty, 2, 128), "Guid.Empty is never a material reference");
        AssertRejected(Len(1, Cat(Len(1, []), Len(2, Material(2, 128)))), "a key message with both halves omitted is Guid.Empty");
        // One omitted half is a protobuf zero, so it is a valid (different) key.
        Assert.That(Read(Len(1, Cat(Len(1, GuidMessage(Asymmetric, high: false)), Len(2, Material(2, 128)))), out var materials, out var error), Is.True, error);
        var lowOnly = new Guid(Cat(Asymmetric.ToByteArray()[..8], new byte[8]));
        Assert.That(materials.Keys, Is.EqualTo(new[] { lowOnly }));
    }

    [Test]
    public void WrongWireTypesGroupsInvalidFieldsAndUnknownTokensAreRejected() {
        var key = GuidMessage(Asymmetric); var value = Material(2, 128);
        AssertRejected(Cat(Tag(1, 0), Varint(5)), "entry as varint");
        AssertRejected(Len(1, Cat(Tag(1, 0), Varint(5), Len(2, value))), "key as varint");
        AssertRejected(Len(1, Cat(Len(1, key), Tag(2, 1), new byte[8])), "value as fixed64");
        AssertRejected(Len(1, Cat(Len(1, Cat(Tag(1, 2), Varint(8), new byte[8])), Len(2, value))), "Guid half as length-delimited");
        AssertRejected(Len(1, Cat(Len(1, key), Len(2, Cat(Tag(19, 2), Varint(1), new byte[1])))), "mode as length-delimited");
        foreach (int wire in new[] { 3, 4, 6, 7 }) {
            AssertRejected(Tag(9, wire), $"root wire type {wire}");
            AssertRejected(Len(1, Cat(Len(1, key), Len(2, value), Tag(9, wire))), $"entry wire type {wire}");
            AssertRejected(Len(1, Cat(Len(1, key), Len(2, Cat(value, Tag(9, wire))))), $"material wire type {wire}");
            AssertRejected(Len(1, Cat(Len(1, Cat(key, Tag(9, wire))), Len(2, value))), $"Guid wire type {wire}");
        }
        AssertRejected(Cat(Tag(0, 0), Varint(1)), "field number zero at the root");
        AssertRejected(Len(1, Cat(Len(1, key), Len(2, Cat(Tag(0, 0), Varint(1))))), "field number zero in a material");
        AssertRejected(Varint(ulong.MaxValue), "a tag wider than 32 bits");
        AssertRejected([0x80], "a tag that never terminates");
    }

    [Test]
    public void UnknownFieldsOfWireTypes0125AreSkippedAtEveryLevelWithoutChangingTheResult() {
        var key = GuidMessage(Asymmetric);
        byte[] Noise(int field) => Cat(Vi(field, 123456789), Cat(Tag(field + 1, 1), new byte[8]), Len(field + 2, [1, 2, 3]), Cat(Tag(field + 3, 5), new byte[4]));
        var noisy = Cat(Noise(40),
            Len(1, Cat(Noise(50), Len(1, Cat(Noise(60), key)), Len(2, Cat(Vi(19, 2), Noise(70), Vi(20, 128))))));
        Assert.That(Read(noisy, out var materials, out var error), Is.True, error);
        Assert.That(materials.Keys, Is.EqualTo(new[] { Asymmetric }));
        Assert.That(materials[Asymmetric], Is.EqualTo(new MaterialAlpha(2, 128)));
        // Truncated unknown values of each wire type reject.
        AssertRejected(Cat(Tag(40, 1), new byte[7]), "short fixed64");
        AssertRejected(Cat(Tag(40, 5), new byte[3]), "short fixed32");
        AssertRejected(Cat(Tag(40, 2), Varint(5), new byte[4]), "short length-delimited");
        AssertRejected(Cat(Tag(40, 0), [0x80]), "unterminated varint");
    }

    // ---- Scalars: bounded to an unsigned byte ---------------------------------------------------------------------------

    [TestCase(0ul, true)]
    [TestCase(255ul, true)]
    [TestCase(256ul, false)]
    [TestCase(ulong.MaxValue, false)]
    public void ModeAndCutoffAboveAnUnsignedByteAreRejected(ulong value, bool accepted) {
        var key = GuidMessage(Asymmetric);
        Assert.That(Read(Len(1, Cat(Len(1, key), Len(2, Vi(19, value)))), out _, out _), Is.EqualTo(accepted), "mode " + value);
        Assert.That(Read(Len(1, Cat(Len(1, key), Len(2, Vi(20, value)))), out _, out _), Is.EqualTo(accepted), "cutoff " + value);
    }

    // ---- Length and count boundaries -----------------------------------------------------------------------------------

    [Test]
    public void BlobSizeBoundaryIs64KiBExactly() {
        byte[] Padded(int total) {
            var entry = Blob((Asymmetric, 2, 128));
            // Unknown length-delimited field 99: tag (2 bytes) + length varint (3 bytes for 16K..2M) + body.
            int overhead = Tag(99, 2).Length + 3;
            var padding = Len(99, new byte[total - entry.Length - overhead]);
            Assert.That(padding.Length, Is.EqualTo(total - entry.Length));
            return Cat(entry, padding);
        }
        Assert.That(MaterialLimits.Default.MaxBlobBytes, Is.EqualTo(64 * 1024));
        Assert.That(Read(Padded(65536), out _, out var error), Is.True, error);
        AssertRejected(Cat(Padded(65536), [0]), "one byte over");
        // A lowered limit is honored at its own boundary.
        var small = Blob((Asymmetric, 2, 128));
        Assert.That(Read(small, out _, out _, MaterialLimits.Default with { MaxBlobBytes = small.Length }), Is.True);
        AssertRejected(small, "limit one below the blob", MaterialLimits.Default with { MaxBlobBytes = small.Length - 1 });
    }

    [Test]
    public void EntryCountBoundaryIs256() {
        Guid Id(int i) => new(i, 0, 0, [1, 0, 0, 0, 0, 0, 0, 0]);
        byte[] Many(int count) => Cat(Enumerable.Range(0, count).Select(i => Entry(Id(i), 1, 0)).ToArray());
        Assert.That(Read(Many(256), out var materials, out var error), Is.True, error);
        Assert.That(materials, Has.Count.EqualTo(256));
        AssertRejected(Many(257), "257 entries");
        AssertRejected(Many(3), "limit of two", MaterialLimits.Default with { MaxEntries = 2 });
        Assert.That(Read(Many(2), out _, out _, MaterialLimits.Default with { MaxEntries = 2 }), Is.True);
    }

    [Test]
    public void TotalFieldBoundaryIs8192AcrossAllLevelsAndSkippedFieldsCount() {
        // Each unknown varint field is 2 bytes and one field.
        byte[] Fields(int count) => Cat(Enumerable.Range(0, count).Select(_ => Vi(5, 0)).ToArray());
        Assert.That(Read(Fields(8192), out _, out var error), Is.True, error);
        AssertRejected(Fields(8193), "8193 fields");
        // A real entry is 1 (entry) + 2 (key, value) + 2 (Guid halves) + 2 (mode, cutoff) = 7 fields.
        var one = Blob((Asymmetric, 2, 128));
        Assert.That(Read(one, out _, out _, MaterialLimits.Default with { MaxFields = 7 }), Is.True);
        AssertRejected(one, "six fields allowed", MaterialLimits.Default with { MaxFields = 6 });
    }

    [Test]
    public void NestingLimitCountsRootEntryAndItsMessages() {
        var one = Blob((Asymmetric, 2, 128));
        Assert.That(MaterialLimits.Default.MaxNesting, Is.EqualTo(4));
        Assert.That(Read(one, out _, out _, MaterialLimits.Default with { MaxNesting = 3 }), Is.True, "entry 2 -> key/value 3");
        AssertRejected(one, "key and value would be depth 3", MaterialLimits.Default with { MaxNesting = 2 });
        AssertRejected(one, "even the entry is too deep", MaterialLimits.Default with { MaxNesting = 1 });
    }

    [Test]
    public void VarintLengthBoundaryIs10BytesAndTheTenthMayOnlyCarryOneBit() {
        byte[] Padded(ulong value, int bytes) { // value encoded in exactly `bytes` bytes with continuation padding
            var result = new byte[bytes];
            for (int i = 0; i < bytes; ++i) result[i] = (byte)(((value >> (7 * i)) & 0x7f) | (i < bytes - 1 ? 0x80UL : 0UL));
            return result;
        }
        var key = GuidMessage(Asymmetric);
        byte[] WithMode(byte[] varint) => Len(1, Cat(Len(1, key), Len(2, Cat(Tag(19, 0), varint))));
        Assert.That(Read(WithMode(Padded(2, 10)), out var materials, out var error), Is.True, error + " (ten-byte noncanonical varint)");
        Assert.That(materials[Asymmetric].Mode, Is.EqualTo(2));
        AssertRejected(WithMode(Padded(2, 11)), "eleven bytes");
        var overflow = Padded(2, 10); overflow[9] = 2; // 65th bit set
        AssertRejected(WithMode(overflow), "tenth byte above 1");
        AssertRejected(WithMode(Padded(2, 6)), "six bytes with a five byte limit", MaterialLimits.Default with { MaxVarintBytes = 5 });
        Assert.That(Read(WithMode(Padded(2, 5)), out _, out _, MaterialLimits.Default with { MaxVarintBytes = 5 }), Is.True);
        // The same limit bounds length prefixes: an enormous claimed length is rejected without allocating or slicing.
        AssertRejected(Cat(Tag(1, 2), Varint(ulong.MaxValue)), "length 2^64-1");
        AssertRejected(Cat(Tag(1, 2), Varint(int.MaxValue), new byte[10]), "length 2^31-1 over a tiny blob");
        AssertRejected(Cat(Tag(1, 2), Varint(11), new byte[10]), "one byte over the remainder");
        Assert.That(Read(Cat(Tag(40, 2), Varint(10), new byte[10]), out _, out _), Is.True, "exactly the remainder");
    }

    [Test]
    public void LimitsRejectNonPositiveAndAboveContractValues() {
        Assert.That(MaterialLimits.Default.Validate(), Is.Not.Null);
        foreach (var bad in new[] {
            MaterialLimits.Default with { MaxBlobBytes = 0 }, MaterialLimits.Default with { MaxBlobBytes = 64 * 1024 + 1 },
            MaterialLimits.Default with { MaxEntries = 257 }, MaterialLimits.Default with { MaxFields = 8193 },
            MaterialLimits.Default with { MaxNesting = 5 }, MaterialLimits.Default with { MaxVarintBytes = 11 } })
            Assert.Throws<ArgumentOutOfRangeException>(() => bad.Validate());
        Assert.That((MaterialLimits.Default with { MaxEntries = 1 }).Validate().MaxEntries, Is.EqualTo(1));
    }

    // ---- Cancellation inside the read ------------------------------------------------------------------------------------

    [Test]
    public void CancellationIsObservedInsideTheProtobufReadAtEveryFieldAndNeverReturnsAResult() {
        var blob = Cat(Enumerable.Range(0, 100).Select(_ => Vi(5, 0)).ToArray());
        using var source = new CancellationTokenSource();
        int checks = 0;
        var limits = MaterialLimits.Default with { Checkpoint = field => { checks = field; if (field == 50) source.Cancel(); } };
        Assert.Throws<OperationCanceledException>(() => MaterialBlob.TryRead(blob, limits, source.Token, out _, out _));
        Assert.That(checks, Is.EqualTo(50), "stopped at the next field after the cancel, not after the whole blob");
        using var already = new CancellationTokenSource(); already.Cancel();
        Assert.Throws<OperationCanceledException>(() => MaterialBlob.TryRead(blob, MaterialLimits.Default, already.Token, out _, out _));
        // Inside nested messages too: cancel while reading the material of the second entry.
        var two = Blob((Asymmetric, 2, 128), (Guid.Parse("11111111-2222-3333-4444-555555555555"), 1, 0));
        using var nested = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => MaterialBlob.TryRead(two, MaterialLimits.Default with { Checkpoint = f => { if (f == 9) nested.Cancel(); } }, nested.Token, out _, out _));
    }

    // ---- Seeded mutation sweep: the reader is total ---------------------------------------------------------------------------

    [Test]
    public void SeededMutationsOfAValidBlobNeverThrowAndEveryAcceptedResultIsWellFormed() {
        var original = Blob((Asymmetric, 2, 128), (Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"), 1, 7));
        var random = new Random(1234);
        int accepted = 0, rejected = 0;
        for (int round = 0; round < 3000; ++round) {
            var bytes = (byte[])original.Clone();
            for (int edits = random.Next(1, 4); edits > 0; --edits) {
                switch (random.Next(3)) {
                    case 0: bytes[random.Next(bytes.Length)] = (byte)random.Next(256); break;
                    case 1: bytes = bytes[..random.Next(bytes.Length + 1)]; break;
                    default: bytes = Cat(bytes, [(byte)random.Next(256), (byte)random.Next(256)]); break;
                }
                if (bytes.Length == 0) break;
            }
            Assert.That(MaterialBlob.TryRead(bytes, MaterialLimits.Default, default, out var materials, out var error), Is.TypeOf<bool>());
            if (error == null) { ++accepted; Assert.That(materials.Keys, Does.Not.Contain(Guid.Empty)); } else { ++rejected; Assert.That(materials, Is.Empty); }
        }
        Assert.That(accepted, Is.GreaterThan(0)); Assert.That(rejected, Is.GreaterThan(0));
    }
}
