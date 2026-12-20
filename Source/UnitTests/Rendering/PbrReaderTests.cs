using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Geometry;
using Chattel.Stratus;
using LibreMetaverse;
using NUnit.Framework;
using UnitTests.Geometry;
using static UnitTests.Rendering.MaterialBlobTests;

namespace UnitTests.Rendering;

/// <summary>Independent writers of Halcyon's PBR wire forms (ADR 0083), built from the documented layouts and never by the readers.</summary>
internal static class PbrWire {
    internal static readonly Guid MaterialA = Guid.Parse("6d468b9c-41de-54ff-a8fc-1306e47c806e");
    internal static readonly Guid MaterialB = Guid.Parse("11111111-2222-3333-4444-555555555555");
    internal static readonly Guid TextureA = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    internal static readonly Guid TextureB = Guid.Parse("01234567-89ab-cdef-1032-547698badcfe");

    /// <summary>The value of a render-material parameter: a count byte and entries of a face byte and the id in network order.</summary>
    internal static byte[] RenderMaterialValue(params (byte Face, Guid Id)[] entries) {
        var bytes = new List<byte> { (byte)entries.Length };
        foreach (var (face, id) in entries) {
            bytes.Add(face);
            var network = new byte[16]; id.TryWriteBytes(network, bigEndian: true, out _);
            bytes.AddRange(network);
        }
        return bytes.ToArray();
    }

    internal static byte[] Fixed32(int field, float value) {
        var bytes = new byte[4]; BinaryPrimitives.WriteSingleLittleEndian(bytes, value);
        return Cat(Tag(field, 5), bytes);
    }
    internal static byte[] Packed(int field, params float[] values) {
        var bytes = new byte[values.Length * 4];
        for (int i = 0; i < values.Length; ++i) BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 4), values[i]);
        return Len(field, bytes);
    }
    internal static byte[] Unpacked(int field, params float[] values) => Cat(values.Select(v => Fixed32(field, v)).ToArray());
    internal static byte[] GuidField(int field, Guid id) => Len(field, GuidMessage(id));
    internal static byte[] Transform(float[] offset = null, float[] scale = null, float? rotation = null) =>
        Cat(offset == null ? [] : Unpacked(1, offset), scale == null ? [] : Unpacked(2, scale), rotation.HasValue ? Fixed32(3, rotation.Value) : []);

    /// <summary>One record: the face then whatever field bytes follow.</summary>
    internal static byte[] Record(int face, params byte[][] fields) => Cat(face == 0 ? [] : Vi(1, (ulong)face), Cat(fields));
    /// <summary>A materials blob: the legacy entries (member 1) then one record per override as member 2.</summary>
    internal static byte[] Materials(byte[] legacy, params byte[][] records) => Cat(legacy ?? [], Cat(records.Select(r => Len(2, r)).ToArray()));
    /// <summary>A terrain row's overrides blob: a list in field 1.</summary>
    internal static byte[] TerrainOverrides(params byte[][] records) => Cat(records.Select(r => Len(1, r)).ToArray());

    // ---- The document wrapper: Halcyon's canonical LLSD binary ----

    private static byte[] Int32(int value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];
    private static byte[] Text(char tag, string text) { var bytes = Encoding.UTF8.GetBytes(text); return Cat([(byte)tag], Int32(bytes.Length), bytes); }

    internal static byte[] Document(string json, bool header = true, bool nul = false, string version = "1.1", string type = "GLTF 2.0") =>
        Cat(header ? Encoding.ASCII.GetBytes("<? LLSD/Binary ?>\n") : [], [(byte)'{'], Int32(3),
            Text('k', "version"), Text('s', version), Text('k', "type"), Text('s', type), Text('k', "data"), Text('s', json),
            [(byte)'}'], nul ? [(byte)0] : []);

    /// <summary>The shape of Halcyon's blank material (<c>bin/assets/MaterialsAssetSet/blank-material.llsd</c>, SHA-256 0bb92cfd...afb6, Halcyon 8c4dd09): every glTF default, no texture.</summary>
    internal const string BlankJson = "{\"asset\":{\"version\":\"2.0\"},\"materials\":[{\"pbrMetallicRoughness\":{\"baseColorFactor\":[1,1,1,1],\"metallicFactor\":1,\"roughnessFactor\":1},\"alphaMode\":\"OPAQUE\",\"alphaCutoff\":0.5,\"doubleSided\":false}]}";

    /// <summary>A material with every field: the viewer's order of images, an occlusion texture written as the metallic-roughness one, and a transform per texture.</summary>
    internal static string FullJson(Guid baseColor, Guid normal, Guid metallicRoughness, Guid emissive) =>
        "{\"asset\":{\"version\":\"2.0\"},\"images\":[{\"uri\":\"" + baseColor + "\"},{\"uri\":\"" + normal + "\"},{\"uri\":\"" + metallicRoughness + "\"},{\"uri\":\"" + emissive + "\"},{\"uri\":\"" + metallicRoughness + "\"}],"
        + "\"textures\":[{\"source\":0},{\"source\":1},{\"source\":2},{\"source\":3},{\"source\":4}],\"materials\":[{\"pbrMetallicRoughness\":{\"baseColorFactor\":[0.25,0.5,0.75,0.5],"
        + "\"baseColorTexture\":{\"index\":0,\"extensions\":{\"KHR_texture_transform\":{\"offset\":[0.25,0.1],\"scale\":[2.0,3.0],\"rotation\":0.5}}},\"metallicFactor\":0.8,"
        + "\"metallicRoughnessTexture\":{\"index\":2},\"roughnessFactor\":0.3},\"normalTexture\":{\"index\":1,\"extensions\":{\"KHR_texture_transform\":{\"offset\":[1.0,0.0],\"scale\":[1.0,1.0],\"rotation\":0.0}}},"
        + "\"occlusionTexture\":{\"index\":4},\"emissiveTexture\":{\"index\":3},\"emissiveFactor\":[1,0.5,0],\"alphaMode\":\"MASK\",\"alphaCutoff\":0.4,\"doubleSided\":true,"
        + "\"extras\":{\"override_alpha_mode\":true}}]}";
}

/// <summary>
/// The PBR readers (ADR 0083): the render-material parameter, the per-face overrides, the material document, their merge and the
/// omission that moves to the real source. Every wire fixture is written by <see cref="PbrWire"/>, and the dev grid's own bytes are pinned where it has them.
/// </summary>
[TestFixture, Category("Rendering")]
public class PbrReaderTests {
    // ---- The 0x80 render-material parameter ----

    private static byte[] Param(params (byte Face, Guid Id)[] entries) => ExtraParamsLightTests.Blob((0x80, PbrWire.RenderMaterialValue(entries)));

    [Test]
    public void TheDevGridsExactBytesNameFaceFourOfTheBlueMetalPanel() {
        // primshapes.ExtraParams of "Render material (blue metal)": 01 | 8000 | 12000000 | 01 | 04 <the id's 16 network-order bytes>.
        var bytes = Convert.FromHexString("018000" + "12000000" + "01" + "04" + "6D468B9C41DE54FFA8FC1306E47C806E");
        Assert.That(ExtraParams.TryRead(bytes, out var sculpt, out var light, out var image, out var pbr), Is.True);
        Assert.That(sculpt, Is.Null); Assert.That(light, Is.Null); Assert.That(image, Is.Null);
        Assert.That(pbr.Faces, Is.EqualTo(new[] { 4 }));
        Assert.That(pbr.TryGet(4, out var material), Is.True);
        Assert.That(material, Is.EqualTo(PbrWire.MaterialA));
        Assert.That(pbr.Contains(0), Is.False);
    }

    [Test]
    public void OneAndSeveralFacesAreReadAndTheParameterRidesLastAfterTheExtendedMeshParameter() {
        Assert.That(ExtraParams.TryRead(Param((2, PbrWire.MaterialA)), out _, out _, out _, out var one), Is.True);
        Assert.That(one.Faces, Is.EqualTo(new[] { 2 }));
        // Three faces, given out of order: the set is sorted, each face keeps its own id.
        var blob = ExtraParamsLightTests.Blob((0x70, new byte[4]), (0x80, PbrWire.RenderMaterialValue((5, PbrWire.MaterialB), (0, PbrWire.MaterialA), (3, PbrWire.MaterialA))));
        Assert.That(ExtraParams.TryRead(blob, out _, out _, out _, out var three), Is.True);
        Assert.That(three.Faces, Is.EqualTo(new[] { 0, 3, 5 }));
        three.TryGet(5, out var five);
        Assert.That(five, Is.EqualTo(PbrWire.MaterialB));
        // A prim with a sculpt, a light and a material reads all three.
        var all = ExtraParamsLightTests.Blob((0x20, ExtraParamsLightTests.LightValue(1, 2, 3, 4, 5, 0, 1)), (0x30, ExtraParamsLightTests.SculptValue(1)), (0x80, PbrWire.RenderMaterialValue((1, PbrWire.MaterialA))));
        Assert.That(ExtraParams.TryRead(all, out var sculpt, out var lamp, out _, out var set), Is.True);
        Assert.That(sculpt, Is.Not.Null); Assert.That(lamp, Is.Not.Null); Assert.That(set.Faces, Is.EqualTo(new[] { 1 }));
        // The four- and three-value readers are unchanged by it.
        Assert.That(ExtraParams.TryRead(all, out var only), Is.True); Assert.That(only, Is.Not.Null);
        Assert.That(ExtraParams.TryReadLight(all, out _, out var projector), Is.True); Assert.That(projector, Is.Null);
    }

    [Test]
    public void NoRenderMaterialParameterIsAnEmptySet() {
        Assert.That(ExtraParams.TryRead(ReadOnlySpan<byte>.Empty, out _, out _, out _, out var none), Is.True);
        Assert.That(none, Is.SameAs(PbrFaceSet.Empty));
        Assert.That(ExtraParams.TryRead(ExtraParamsLightTests.LightBlob(), out _, out _, out _, out var lightOnly), Is.True);
        Assert.That(lightOnly.Count, Is.Zero);
        Assert.That(PbrFaceSet.HasAny(null), Is.False); Assert.That(PbrFaceSet.HasAny(new byte[] { 0 }), Is.False);
        Assert.That(PbrFaceSet.HasAny(Param((0, PbrWire.MaterialA))), Is.True);
        Assert.That(PbrFaceSet.HasAny(Param((45, PbrWire.MaterialA))), Is.False, "a face that cannot exist is no PBR face");
    }

    [Test]
    public void HalcyonsRefusalsOfTheParameterAreIgnoredNotFatal() {
        byte[] Value(int count, int declared, byte face = 0, Guid? id = null) {
            var entries = Enumerable.Range(0, count).Select(i => (Face: (byte)(face + i), Id: id ?? PbrWire.MaterialA)).ToArray();
            var value = PbrWire.RenderMaterialValue(entries); value[0] = (byte)declared; return value;
        }
        var cases = new (string Name, byte[] Value)[] {
            ("count 0", [0]),
            ("count 0 with an entry", Value(1, 0)),
            ("count 15", Value(15, 15)),
            ("count 14 is fine but size says 13", Value(13, 14)),
            ("size larger than the count says", Value(2, 1)),
            ("a bare count byte", [1]),
            ("empty", []),
        };
        foreach (var (name, value) in cases) {
            Assert.That(ExtraParams.TryRead(ExtraParamsLightTests.Blob((0x80, value)), out _, out _, out _, out var pbr), Is.True, name + ": the blob stays valid");
            Assert.That(pbr.Count, Is.Zero, name);
        }
        // Fourteen entries is the largest accepted.
        Assert.That(ExtraParams.TryRead(ExtraParamsLightTests.Blob((0x80, Value(14, 14))), out _, out _, out _, out var fourteen), Is.True);
        Assert.That(fourteen.Count, Is.EqualTo(14));
        // The refused parameter does not spoil the sculpt after it.
        Assert.That(ExtraParams.TryRead(ExtraParamsLightTests.Blob((0x80, Value(15, 15)), (0x30, ExtraParamsLightTests.SculptValue(1))), out var sculpt, out _, out _, out _), Is.True);
        Assert.That(sculpt, Is.Not.Null);
    }

    [Test]
    public void EntriesAreDroppedByHalcyonsPerEntryRules() {
        // Face 45 and above, a null id and a repeated face (the first wins).
        var value = PbrWire.RenderMaterialValue((44, PbrWire.MaterialA), (45, PbrWire.MaterialA), (255, PbrWire.MaterialA), (7, Guid.Empty), (3, PbrWire.MaterialA), (3, PbrWire.MaterialB));
        Assert.That(ExtraParams.TryRead(ExtraParamsLightTests.Blob((0x80, value)), out _, out _, out _, out var pbr), Is.True);
        Assert.That(pbr.Faces, Is.EqualTo(new[] { 3, 44 }));
        pbr.TryGet(3, out var first);
        Assert.That(first, Is.EqualTo(PbrWire.MaterialA), "the first entry for a face wins");
        // Every entry dropped: a valid parameter, no faces.
        Assert.That(ExtraParams.TryRead(Param((60, PbrWire.MaterialA), (9, Guid.Empty)), out _, out _, out _, out var none), Is.True);
        Assert.That(none.Count, Is.Zero);
    }

    [Test]
    public void ALaterValidParameterReplacesAnEarlierOneAndALaterMalformedOneKeepsIt() {
        var blob = ExtraParamsLightTests.Blob((0x80, PbrWire.RenderMaterialValue((1, PbrWire.MaterialA))), (0x80, PbrWire.RenderMaterialValue((2, PbrWire.MaterialB))));
        Assert.That(ExtraParams.TryRead(blob, out _, out _, out _, out var replaced), Is.True);
        Assert.That(replaced.Faces, Is.EqualTo(new[] { 2 }));
        var spoiled = ExtraParamsLightTests.Blob((0x80, PbrWire.RenderMaterialValue((1, PbrWire.MaterialA))), (0x80, new byte[] { 0 }));
        Assert.That(ExtraParams.TryRead(spoiled, out _, out _, out _, out var kept), Is.True);
        Assert.That(kept.Faces, Is.EqualTo(new[] { 1 }));
    }

    [Test]
    public void ATruncatedBlobOrOneClaimingMoreThanIsLeftRefusesTheBlobAsEveryOtherParameterDoes() {
        var good = Param((1, PbrWire.MaterialA));
        Assert.That(ExtraParams.TryRead(good, out _, out _, out _, out _), Is.True);
        Assert.That(ExtraParams.TryRead(good.AsSpan(0, good.Length - 1), out _, out _, out _, out _), Is.False);
        var claims = (byte[])good.Clone(); claims[3] = 200; // the declared size
        Assert.That(ExtraParams.TryRead(claims, out _, out _, out _, out _), Is.False);
    }

    // ---- Overrides: member 2 of the materials blob ----

    private static PbrOverride OneOverride(byte[] blob, int face = 0) {
        var set = PbrOverrideBlob.Read(blob);
        Assert.That(set.Status, Is.EqualTo(PbrOverrideStatus.Ok), set.Reason);
        Assert.That(set.TryGet(face, out var over), Is.True);
        return over;
    }

    [Test]
    public void EveryOverrideFieldAndTheTransformMessageAreRead() {
        var record = PbrWire.Record(3,
            PbrWire.GuidField(2, PbrWire.TextureA), PbrWire.GuidField(3, PbrWire.TextureB), PbrWire.GuidField(4, PbrMaterialValues.OverrideToNoTexture), PbrWire.GuidField(5, PbrWire.MaterialB),
            PbrWire.Unpacked(6, 0.1f, 0.2f, 0.3f, 0.4f), PbrWire.Packed(7, 0.5f, 0.6f, 0.7f),
            PbrWire.Fixed32(8, 0.25f), PbrWire.Fixed32(9, 0.75f), Vi(10, 2), PbrWire.Fixed32(11, 0.4f), Vi(12, 1),
            Len(13, PbrWire.Transform([0.25f, 0.5f], [2f, 3f], 0.5f)), Len(14, PbrWire.Transform(rotation: 1.5f)), Len(15, PbrWire.Transform(scale: [4f, 5f])), Len(16, PbrWire.Transform(offset: [-1f, 1f])));
        var over = OneOverride(PbrWire.Materials(null, record), 3);
        Assert.That(over.Textures, Is.EqualTo(new Guid?[] { PbrWire.TextureA, PbrWire.TextureB, PbrMaterialValues.OverrideToNoTexture, PbrWire.MaterialB }));
        Assert.That(over.BaseColor, Is.EqualTo(new[] { 0.1f, 0.2f, 0.3f, 0.4f }));
        Assert.That(over.Emissive, Is.EqualTo(new[] { 0.5f, 0.6f, 0.7f }));
        Assert.That(over.Metallic, Is.EqualTo(0.25f)); Assert.That(over.Roughness, Is.EqualTo(0.75f));
        Assert.That(over.AlphaMode, Is.EqualTo(2)); Assert.That(over.AlphaCutoff, Is.EqualTo(0.4f)); Assert.That(over.DoubleSided, Is.True);
        Assert.That(over.Transforms[0], Is.EqualTo(new PbrTransformOverride([0.25f, 0.5f], [2f, 3f], 0.5f)).Using<PbrTransformOverride>(SameTransform));
        Assert.That(over.Transforms[1].Rotation, Is.EqualTo(1.5f)); Assert.That(over.Transforms[1].Offset, Is.Null); Assert.That(over.Transforms[1].Scale, Is.Null);
        Assert.That(over.Transforms[2].Scale, Is.EqualTo(new[] { 4f, 5f }));
        Assert.That(over.Transforms[3].Offset, Is.EqualTo(new[] { -1f, 1f }));
    }

    private static bool SameTransform(PbrTransformOverride a, PbrTransformOverride b) =>
        (a.Offset ?? []).SequenceEqual(b.Offset ?? []) && (a.Scale ?? []).SequenceEqual(b.Scale ?? []) && a.Rotation == b.Rotation;

    [Test]
    public void PackedAndUnpackedFloatListsReadTheSameAndAnExplicitZeroIsPresent() {
        var unpacked = OneOverride(PbrWire.Materials(null, PbrWire.Record(0, PbrWire.Unpacked(6, 1, 0, 0, 1))));
        var packed = OneOverride(PbrWire.Materials(null, PbrWire.Record(0, PbrWire.Packed(6, 1, 0, 0, 1))));
        Assert.That(packed.BaseColor, Is.EqualTo(unpacked.BaseColor)); Assert.That(unpacked.BaseColor, Is.EqualTo(new[] { 1f, 0f, 0f, 1f }));
        // Explicit zero and false are present, not "not overridden".
        var zero = OneOverride(PbrWire.Materials(null, PbrWire.Record(0, PbrWire.Fixed32(8, 0f), PbrWire.Fixed32(9, 0f), Vi(12, 0), Vi(10, 0))));
        Assert.That(zero.Metallic, Is.EqualTo(0f)); Assert.That(zero.Roughness, Is.EqualTo(0f)); Assert.That(zero.DoubleSided, Is.False); Assert.That(zero.AlphaMode, Is.EqualTo(0));
        Assert.That(zero.BaseColor, Is.Null); Assert.That(zero.AlphaCutoff, Is.Null);
        // A zero rotation inside a transform is present too.
        var rotation = OneOverride(PbrWire.Materials(null, PbrWire.Record(0, Len(13, PbrWire.Transform(rotation: 0f)))));
        Assert.That(rotation.Transforms[0].Rotation, Is.EqualTo(0f));
    }

    [Test]
    public void TheDevGridsOverrideRecordsReadAsARedBaseColourAndRoughnessPointOneOnEveryFace() {
        // primshapes.Materials of the seeded "F9 override" panel (field 6: four floats, field 9: roughness), faces 0 to 5; face 0 writes no face field.
        var tail = "350000803f35000000003500000000350000803f4dcdcccc3d";
        // Member 1 (the legacy dictionary) is absent; each record is a length-delimited field 2.
        var blob = Cat(Enumerable.Range(0, 6).Select(f => Len(2, Cat(f == 0 ? [] : Vi(1, (ulong)f), Convert.FromHexString(tail)))).ToArray());
        var set = PbrOverrideBlob.Read(blob);
        Assert.That(set.Status, Is.EqualTo(PbrOverrideStatus.Ok), set.Reason);
        Assert.That(set.Faces.Keys, Is.EqualTo(new[] { 0, 1, 2, 3, 4, 5 }));
        foreach (var over in set.Faces.Values) {
            Assert.That(over.BaseColor, Is.EqualTo(new[] { 1f, 0f, 0f, 1f }));
            Assert.That(over.Roughness, Is.EqualTo(0.1f));
            Assert.That(over.Metallic, Is.Null);
        }
    }

    [Test]
    public void HostileRecordsAreNormalisedAsHalcyonDoes() {
        Assert.That(PbrOverrideBlob.Read(PbrWire.Materials(null, PbrWire.Record(60, PbrWire.Fixed32(8, 0.5f)))).Faces, Is.Empty, "face 60 drops the record");
        Assert.That(PbrOverrideBlob.Read(PbrWire.Materials(null, PbrWire.Record(45, PbrWire.Fixed32(8, 0.5f)))).Faces, Is.Empty, "face 45 drops the record");
        Assert.That(PbrOverrideBlob.Read(PbrWire.Materials(null, PbrWire.Record(44, PbrWire.Fixed32(8, 0.5f)))).Faces.Keys, Is.EqualTo(new[] { 44 }));
        Assert.That(OneOverride(PbrWire.Materials(null, PbrWire.Record(0, Vi(10, 9)))).AlphaMode, Is.EqualTo(2), "alpha mode 9 clamps to 2");
        // protobuf-net writes a negative int32 as a ten-byte varint.
        var minusFour = Cat(Tag(10, 0), [0xfc, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x01]);
        Assert.That(OneOverride(PbrWire.Materials(null, PbrWire.Record(0, minusFour))).AlphaMode, Is.EqualTo(0), "alpha mode -4 clamps to 0");
        var clamped = OneOverride(PbrWire.Materials(null, PbrWire.Record(0, PbrWire.Fixed32(8, 7f), PbrWire.Fixed32(9, -3f), PbrWire.Fixed32(11, 2f), PbrWire.Unpacked(6, 2, -1, 0.5f, 9), Len(13, PbrWire.Transform(offset: [1e9f, -1e9f], rotation: 5e8f)))));
        Assert.That(clamped.Metallic, Is.EqualTo(1f)); Assert.That(clamped.Roughness, Is.EqualTo(0f)); Assert.That(clamped.AlphaCutoff, Is.EqualTo(1f));
        Assert.That(clamped.BaseColor, Is.EqualTo(new[] { 1f, 0f, 0.5f, 1f }));
        Assert.That(clamped.Transforms[0].Offset, Is.EqualTo(new[] { 1e6f, -1e6f })); Assert.That(clamped.Transforms[0].Rotation, Is.EqualTo(1e6f));
        // A non-finite number drops the record, wherever it is.
        foreach (var bad in new[] { PbrWire.Fixed32(8, float.NaN), PbrWire.Fixed32(9, float.PositiveInfinity), PbrWire.Fixed32(11, float.NegativeInfinity), PbrWire.Unpacked(7, 0, float.NaN, 0), Len(14, PbrWire.Transform(scale: [1f, float.NaN])) })
            Assert.That(PbrOverrideBlob.Read(PbrWire.Materials(null, PbrWire.Record(2, bad, PbrWire.Fixed32(8, 0.5f)))).Faces, Is.Empty);
        // A list of the wrong length is absent (and its numbers are not looked at); a null id is absent; a record left empty is dropped.
        var wrong = OneOverride(PbrWire.Materials(null, PbrWire.Record(0, PbrWire.Unpacked(6, 1, 2, 3), PbrWire.Unpacked(7, float.NaN, 1, 1, 1), PbrWire.GuidField(2, Guid.Empty), PbrWire.Fixed32(8, 0.5f))));
        Assert.That(wrong.BaseColor, Is.Null); Assert.That(wrong.Emissive, Is.Null); Assert.That(wrong.Textures[0], Is.Null);
        Assert.That(PbrOverrideBlob.Read(PbrWire.Materials(null, PbrWire.Record(4, PbrWire.GuidField(2, Guid.Empty), PbrWire.Unpacked(6, 1, 2)))).Faces, Is.Empty, "empty after normalising");
        Assert.That(PbrOverrideBlob.Read(PbrWire.Materials(null, PbrWire.Record(4))).Faces, Is.Empty, "a face alone is no override");
        // Two records for a face: the first stays. A first record that does not normalise does not claim the face.
        var twice = OneOverride(PbrWire.Materials(null, PbrWire.Record(2, PbrWire.Fixed32(8, 0.25f)), PbrWire.Record(2, PbrWire.Fixed32(8, 0.75f))), 2);
        Assert.That(twice.Metallic, Is.EqualTo(0.25f));
        var recovered = OneOverride(PbrWire.Materials(null, PbrWire.Record(2, PbrWire.Fixed32(8, float.NaN)), PbrWire.Record(2, PbrWire.Fixed32(8, 0.75f))), 2);
        Assert.That(recovered.Metallic, Is.EqualTo(0.75f));
    }

    [Test]
    public void MoreThanNineFacesWithAnOverrideIsUncertainAndNineIsFine() {
        byte[] Faces(int count) => PbrWire.Materials(null, Enumerable.Range(0, count).Select(f => PbrWire.Record(f, PbrWire.Fixed32(8, 0.5f))).ToArray());
        Assert.That(PbrOverrideBlob.Read(Faces(9)).Status, Is.EqualTo(PbrOverrideStatus.Ok));
        Assert.That(PbrOverrideBlob.Read(Faces(9)).Faces, Has.Count.EqualTo(9));
        var ten = PbrOverrideBlob.Read(Faces(10));
        Assert.That(ten.Status, Is.EqualTo(PbrOverrideStatus.TooManyFaces)); Assert.That(ten.IsUsable, Is.False);
        // Records that are dropped do not count: ten records, one a face 60.
        Assert.That(PbrOverrideBlob.Read(PbrWire.Materials(null, Enumerable.Range(0, 9).Select(f => PbrWire.Record(f, PbrWire.Fixed32(8, 0.5f))).Append(PbrWire.Record(60, PbrWire.Fixed32(8, 0.5f))).ToArray())).Status,
            Is.EqualTo(PbrOverrideStatus.Ok));
    }

    [Test]
    public void ALegacyOnlyBlobHasNoOverridesAndALegacyMemberIsSkippedNotRead() {
        Assert.That(PbrOverrideBlob.Read(null), Is.SameAs(PbrOverrideSet.None));
        Assert.That(PbrOverrideBlob.Read(Blob((Asymmetric, MaterialAlphaMode.Mask, 128))), Is.SameAs(PbrOverrideSet.None));
        var both = PbrWire.Materials(Blob((Asymmetric, MaterialAlphaMode.Mask, 128)), PbrWire.Record(1, PbrWire.Fixed32(8, 0.5f)));
        Assert.That(PbrOverrideBlob.Read(both).Faces.Keys, Is.EqualTo(new[] { 1 }));
        // The legacy reader sees the same blob as before: member 2 is an unknown field to it.
        Assert.That(MaterialBlob.TryRead(both, MaterialLimits.Default, default, out var legacy, out _), Is.True);
        Assert.That(legacy, Has.Count.EqualTo(1));
    }

    [Test]
    public void MalformedOverridesAreMalformedAndNeverSpoilTheLegacyMember() {
        var legacy = Blob((Asymmetric, MaterialAlphaMode.Mask, 128));
        var cases = new (string Name, byte[] Record)[] {
            ("wrong wire type for the face", Cat(Tag(1, 2), Varint(0))),
            ("repeated face", Cat(Vi(1, 1), Vi(1, 2))),
            ("repeated scalar", Cat(PbrWire.Fixed32(8, 0.5f), PbrWire.Fixed32(8, 0.6f))),
            ("boolean 2", Vi(12, 2)),
            ("truncated float", Cat(Tag(8, 5), [1, 2])),
            ("float with a varint wire", Vi(8, 1)),
            ("packed list not whole floats", Len(6, [1, 2, 3])),
            ("transform with the wrong wire", Vi(13, 1)),
            ("guid with the wrong wire", Vi(2, 1)),
            ("group wire type", Cat(Tag(3, 3))),
            ("field zero", Cat([0], [1])),
            ("truncated length", Cat(Tag(14, 2), [0x7f, 1])),
            // A varint outside the declared field type fails Halcyon's whole deserialization, so the blob is malformed here too.
            ("a face above a uint", Cat(Vi(1, 1UL << 32), PbrWire.Fixed32(8, 0.5f))),
            ("a face of the largest varint", Cat(Vi(1, ulong.MaxValue), PbrWire.Fixed32(8, 0.5f))),
            ("an alpha mode above an int32", Cat(Vi(1, 1), Vi(10, 1UL << 31))),
            ("an alpha mode of 2^32", Cat(Vi(1, 1), Vi(10, 1UL << 32))),
            ("an alpha mode just below the negative int32 range", Cat(Vi(1, 1), Vi(10, 0xFFFFFFFF7FFFFFFFUL))),
        };
        foreach (var (name, record) in cases) {
            var blob = Cat(legacy, Len(2, record));
            var set = PbrOverrideBlob.Read(blob);
            Assert.That(set.Status, Is.EqualTo(PbrOverrideStatus.Malformed), name);
            Assert.That(set.Reason, Is.Not.Null.And.Not.Empty, name);
            Assert.That(set.Faces, Is.Empty, name);
            Assert.That(MaterialBlob.TryRead(blob, MaterialLimits.Default, default, out var materials, out var error), Is.True, name + ": the legacy member still reads: " + error);
            Assert.That(materials.ContainsKey(Asymmetric), Is.True, name);
        }
        // The edges of the ranges are fine: the largest uint face (it is above 44, so the record is dropped, not malformed), the int32 extremes.
        foreach (var (name, record) in new (string, byte[])[] {
            ("the largest uint face", Cat(Vi(1, uint.MaxValue), PbrWire.Fixed32(8, 0.5f))),
            ("the largest int32 alpha mode", Cat(Vi(1, 1), Vi(10, int.MaxValue))),
            ("the smallest int32 alpha mode", Cat(Vi(1, 1), Vi(10, unchecked((ulong)(long)int.MinValue)))),
            ("a negative alpha mode", Cat(Vi(1, 1), Vi(10, ulong.MaxValue))),
        }) Assert.That(PbrOverrideBlob.Read(Cat(legacy, Len(2, record))).Status, Is.Not.EqualTo(PbrOverrideStatus.Malformed), name);
        // A record whose own length runs past the blob.
        Assert.That(PbrOverrideBlob.Read(Cat(Tag(2, 2), Varint(50), [1, 2, 3])).Status, Is.EqualTo(PbrOverrideStatus.Malformed));
        // Over a limit: size, records and fields.
        Assert.That(PbrOverrideBlob.Read(new byte[70_000]).Status, Is.EqualTo(PbrOverrideStatus.Malformed));
        var many = PbrWire.Materials(null, Enumerable.Range(0, 300).Select(_ => PbrWire.Record(60, PbrWire.Fixed32(8, 0.5f))).ToArray());
        Assert.That(PbrOverrideBlob.Read(many).Status, Is.EqualTo(PbrOverrideStatus.Malformed), "more than 256 records");
        Assert.That(PbrOverrideBlob.Read(PbrWire.Materials(null, PbrWire.Record(1, PbrWire.Fixed32(8, 0.5f))), MaterialLimits.Default with { MaxFields = 2 }).Status, Is.EqualTo(PbrOverrideStatus.Malformed));
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => PbrOverrideBlob.Read(legacy, ct: cancelled.Token));
    }

    [Test]
    public void TheTerrainOverridesBlobOfTheDevGridReadsAsSlotTwosTransforms() {
        // region_terrain_materials.overrides of "Map Lab PBR Terrain": one record, slot 1, each of the four transforms scale (2, 2) and rotation 0.5236 (30 degrees).
        var blob = Convert.FromHexString("0A47" + "0801" + "6A0F150000004015000000401D920A063F" + "720F150000004015000000401D920A063F" + "7A0F150000004015000000401D920A063F"
            + "82010F150000004015000000401D920A063F");
        Assert.That(blob, Has.Length.EqualTo(73));
        var set = PbrOverrideBlob.ReadTerrain(blob);
        Assert.That(set.Status, Is.EqualTo(PbrOverrideStatus.Ok), set.Reason);
        Assert.That(set.Faces.Keys, Is.EqualTo(new[] { 1 }));
        set.TryGet(1, out var slotTwo);
        foreach (var transform in slotTwo.Transforms) {
            Assert.That(transform.Scale, Is.EqualTo(new[] { 2f, 2f }));
            Assert.That(transform.Rotation, Is.EqualTo(0.5236f).Within(1e-4f));
            Assert.That(transform.Offset, Is.Null);
        }
        // The same bytes are not a prim's overrides (member 1 there is the legacy dictionary, which is skipped).
        Assert.That(PbrOverrideBlob.Read(blob), Is.SameAs(PbrOverrideSet.None));
    }

    [Test]
    public void TerrainSlotsAreBelowFourAndTheNineFaceRuleDoesNotApply() {
        var set = PbrOverrideBlob.ReadTerrain(PbrWire.TerrainOverrides(PbrWire.Record(0, PbrWire.Fixed32(8, 0.1f)), PbrWire.Record(3, PbrWire.Fixed32(8, 0.2f)),
            PbrWire.Record(4, PbrWire.Fixed32(8, 0.3f)), PbrWire.Record(2, PbrWire.Fixed32(8, 0.4f)), PbrWire.Record(2, PbrWire.Fixed32(8, 0.5f))));
        Assert.That(set.Faces.Keys, Is.EqualTo(new[] { 0, 2, 3 }), "slot 4 is dropped, the second record for slot 2 is dropped, and the order is by slot");
        Assert.That(PbrOverrideBlob.ReadTerrain([]), Is.SameAs(PbrOverrideSet.None));
        Assert.That(PbrOverrideBlob.ReadTerrain([0xff]).Status, Is.EqualTo(PbrOverrideStatus.Malformed));
    }

    // ---- The material document ----

    private static PbrMaterialValues Document(byte[] asset) {
        Assert.That(PbrMaterialDocument.TryRead(asset, out var values, out var reason), Is.True, reason);
        return values;
    }

    [Test]
    public void HalcyonsBlankMaterialShapeReadsAsEveryGltfDefaultWithAndWithoutTheHeaderAndTheTrailingNul() {
        foreach (bool header in new[] { true, false })
            foreach (bool nul in new[] { true, false })
                foreach (var version in new[] { "1.0", "1.1" }) {
                    var values = Document(PbrWire.Document(PbrWire.BlankJson, header, nul, version));
                    Assert.That(values.ValueEquals(new PbrMaterialValues()), Is.True, $"header {header}, NUL {nul}, version {version}");
                    Assert.That(values.TextureIds, Is.All.EqualTo(Guid.Empty));
                    Assert.That(values.AlphaMode, Is.Zero); Assert.That(values.AlphaCutoff, Is.EqualTo(0.5f)); Assert.That(values.DoubleSided, Is.False);
                }
    }

    [Test]
    public void AFullMaterialReadsEveryFieldTheViewerReads() {
        var json = PbrWire.FullJson(PbrWire.TextureA, PbrWire.TextureB, PbrWire.MaterialA, PbrWire.MaterialB);
        var v = Document(PbrWire.Document(json));
        Assert.That(v.TextureIds, Is.EqualTo(new[] { PbrWire.TextureA, PbrWire.TextureB, PbrWire.MaterialA, PbrWire.MaterialB }));
        Assert.That(v.BaseColor, Is.EqualTo(new[] { 0.25f, 0.5f, 0.75f, 0.5f }));
        Assert.That(v.Emissive, Is.EqualTo(new[] { 1f, 0.5f, 0f }));
        Assert.That(v.Metallic, Is.EqualTo(0.8f)); Assert.That(v.Roughness, Is.EqualTo(0.3f));
        Assert.That(v.AlphaMode, Is.EqualTo(PbrMaterialValues.AlphaMask)); Assert.That(v.AlphaCutoff, Is.EqualTo(0.4f)); Assert.That(v.DoubleSided, Is.True);
        Assert.That(v.OverrideAlphaMode, Is.True); Assert.That(v.OverrideDoubleSided, Is.False);
        Assert.That(v.Transforms[PbrMaterialValues.BaseColorSlot], Is.EqualTo(new PbrTransform(0.25f, 0.1f, 2f, 3f, 0.5f)));
        Assert.That(v.Transforms[PbrMaterialValues.NormalSlot], Is.EqualTo(new PbrTransform(1f, 0f, 1f, 1f, 0f)));
        Assert.That(v.Transforms[PbrMaterialValues.MetallicRoughnessSlot].IsDefault, Is.True);
        Assert.That(v.Transforms[PbrMaterialValues.EmissiveSlot].IsDefault, Is.True);
    }

    [Test]
    public void ValuesAreClampedAsHalcyonClampsThem() {
        var json = "{\"materials\":[{\"pbrMetallicRoughness\":{\"baseColorFactor\":[2,-1,0.5,9],\"metallicFactor\":5,\"roughnessFactor\":-2},\"emissiveFactor\":[3,3,-3],\"alphaMode\":\"WEIRD\",\"alphaCutoff\":7}]}";
        var v = Document(PbrWire.Document(json));
        Assert.That(v.BaseColor, Is.EqualTo(new[] { 1f, 0f, 0.5f, 1f })); Assert.That(v.Emissive, Is.EqualTo(new[] { 1f, 1f, 0f }));
        Assert.That(v.Metallic, Is.EqualTo(1f)); Assert.That(v.Roughness, Is.EqualTo(0f)); Assert.That(v.AlphaMode, Is.Zero, "an unknown alpha mode is opaque"); Assert.That(v.AlphaCutoff, Is.EqualTo(1f));
        var blend = Document(PbrWire.Document("{\"materials\":[{\"alphaMode\":\"BLEND\"}]}"));
        Assert.That(blend.AlphaMode, Is.EqualTo(PbrMaterialValues.AlphaBlend));
        // Transform components clamp to 1e6; a transform of the wrong shape is the default, not an error; a value must be typed real (2.0, 1e9), as
        // the viewer's IsReal() requires: an integer-typed one is ignored.
        var transform = "{\"images\":[{\"uri\":\"" + PbrWire.TextureA + "\"}],\"textures\":[{\"source\":0}],\"materials\":[{\"pbrMetallicRoughness\":{\"baseColorTexture\":{\"index\":0,\"extensions\":{\"KHR_texture_transform\":{\"offset\":[1e9,-1e9],\"scale\":[2.0,3.0],\"rotation\":4.0}}}}}]}";
        Assert.That(Document(PbrWire.Document(transform)).Transforms[0], Is.EqualTo(new PbrTransform(1e6f, -1e6f, 2f, 3f, 4f)));
        var shape = transform.Replace("\"offset\":[1e9,-1e9]", "\"offset\":\"x\"").Replace("\"scale\":[2.0,3.0]", "\"scale\":[1.0]");
        Assert.That(Document(PbrWire.Document(shape)).Transforms[0], Is.EqualTo(new PbrTransform(0f, 0f, 1f, 1f, 4f)));
        // R3: integer-typed values are the viewer's "no value": a whole offset, scale or rotation is the default, one at a time and in a pair.
        var integers = transform.Replace("[1e9,-1e9]", "[3,4]").Replace("[2.0,3.0]", "[2,3]").Replace("4.0", "4");
        Assert.That(Document(PbrWire.Document(integers)).Transforms[0].IsDefault, Is.True, "integer-typed offset, scale and rotation are ignored");
        var onlyRotation = transform.Replace("[1e9,-1e9]", "[3,4]").Replace("[2.0,3.0]", "[2,3]");
        Assert.That(Document(PbrWire.Document(onlyRotation)).Transforms[0], Is.EqualTo(new PbrTransform(0f, 0f, 1f, 1f, 4f)), "each value is judged on its own");
        var mixedPair = transform.Replace("[2.0,3.0]", "[2.0,3]");
        Assert.That(Document(PbrWire.Document(mixedPair)).Transforms[0], Is.EqualTo(new PbrTransform(1e6f, -1e6f, 1f, 1f, 4f)), "a pair with one integer is ignored");
        // No material at all is the viewer's defaults.
        Assert.That(Document(PbrWire.Document("{\"asset\":{\"version\":\"2.0\"}}")).ValueEquals(new PbrMaterialValues()), Is.True);
        Assert.That(Document(PbrWire.Document("{\"materials\":[]}")).ValueEquals(new PbrMaterialValues()), Is.True);
    }

    [Test]
    public void EachRefusalOfHalcyonsCheckerIsARefusalHere() {
        string Image(string uri) => "{\"images\":[{\"uri\":\"" + uri + "\"}],\"textures\":[{\"source\":0}],\"materials\":[{\"pbrMetallicRoughness\":{\"baseColorTexture\":{\"index\":0}}}]}";
        string Nine(string noun) => "{\"" + noun + "\":[" + string.Join(",", Enumerable.Repeat(noun == "images" ? "{\"uri\":\"" + PbrWire.TextureA + "\"}" : "{\"source\":0}", 9)) + "]}";
        var cases = new (string Name, string Json)[] {
            ("scene data: buffers", "{\"buffers\":[],\"materials\":[{}]}"),
            ("scene data: nodes", "{\"nodes\":[{}]}"), ("scene data: scene", "{\"scene\":0}"), ("scene data: meshes", "{\"meshes\":[]}"),
            ("a data: URI", Image("data:image/png;base64,AAAA")),
            ("a path", Image("textures/a.png")),
            ("a URL", Image("http://example.invalid/a.png")),
            ("a uuid with text around it", Image(" " + PbrWire.TextureA)),
            ("an image with a mimeType", "{\"images\":[{\"uri\":\"" + PbrWire.TextureA + "\",\"mimeType\":\"image/png\"}]}"),
            ("an image with a bufferView", "{\"images\":[{\"bufferView\":0}]}"),
            ("two materials", "{\"materials\":[{},{}]}"),
            ("nine images", Nine("images")),
            ("nine textures", "{\"images\":[{\"uri\":\"" + PbrWire.TextureA + "\"}],\"textures\":[" + string.Join(",", Enumerable.Repeat("{\"source\":0}", 9)) + "]}"),
            ("a texture source out of range", "{\"images\":[],\"textures\":[{\"source\":0}]}"),
            ("a texture index out of range", "{\"materials\":[{\"normalTexture\":{\"index\":3}}]}"),
            ("a required extension", "{\"extensionsRequired\":[\"KHR_materials_clearcoat\"]}"),
            ("a number above a single", "{\"materials\":[{\"pbrMetallicRoughness\":{\"metallicFactor\":1e39}}]}"),
            ("a number beyond a double", "{\"materials\":[{\"pbrMetallicRoughness\":{\"metallicFactor\":1e999}}]}"),
            ("a factor of the wrong length", "{\"materials\":[{\"pbrMetallicRoughness\":{\"baseColorFactor\":[1,1,1]}}]}"),
            ("an emissive factor of four", "{\"materials\":[{\"emissiveFactor\":[1,1,1,1]}]}"),
            ("a factor of the wrong type", "{\"materials\":[{\"pbrMetallicRoughness\":{\"roughnessFactor\":\"1\"}}]}"),
            ("an alpha mode that is not a string", "{\"materials\":[{\"alphaMode\":2}]}"),
            ("doubleSided as a number", "{\"materials\":[{\"doubleSided\":1}]}"),
            ("a repeated key", "{\"materials\":[{\"alphaMode\":\"MASK\",\"alphaMode\":\"BLEND\"}]}"),
            ("the root is an array", "[]"),
            ("a non-finite transform number", "{\"images\":[{\"uri\":\"" + PbrWire.TextureA + "\"}],\"textures\":[{\"source\":0}],\"materials\":[{\"normalTexture\":{\"index\":0,\"extensions\":{\"KHR_texture_transform\":{\"scale\":[1e39,1]}}}}]}"),
            ("depth beyond 16", string.Concat(Enumerable.Repeat("{\"a\":", 20)) + "1" + new string('}', 20)),
            ("invalid JSON", "{"), ("empty", ""),
            ("trailing comma", "{\"materials\":[{},]}"),
        };
        foreach (var (name, json) in cases) {
            Assert.That(PbrMaterialDocument.TryRead(PbrWire.Document(json), out var values, out var reason), Is.False, name);
            Assert.That(values, Is.Null, name); Assert.That(reason, Is.Not.Null.And.Not.Empty, name);
            Assert.That(reason, Does.Not.Contain(PbrWire.TextureA.ToString()), name + ": a reason never holds the input");
        }
        // Eight images and textures are the most.
        var eight = "{\"images\":[" + string.Join(",", Enumerable.Repeat("{\"uri\":\"" + PbrWire.TextureA + "\"}", 8)) + "],\"textures\":[" + string.Join(",", Enumerable.Repeat("{\"source\":0}", 8)) + "]}";
        Assert.That(PbrMaterialDocument.TryRead(PbrWire.Document(eight), out _, out _), Is.True);
        // The size is measured on the bytes before anything is parsed: 8 KiB of JSON, 16 KiB of asset.
        Assert.That(PbrMaterialDocument.TryRead(PbrWire.Document("{\"x\":\"" + new string('a', 8200) + "\"}"), out _, out _), Is.False);
        Assert.That(PbrMaterialDocument.TryRead(new byte[16 * 1024 + 1], out _, out var big), Is.False); Assert.That(big, Does.Contain("16 KiB"));
        Assert.That(PbrMaterialDocument.TryRead(ReadOnlySpan<byte>.Empty, out _, out _), Is.False);
    }

    [Test]
    public void OnlyTheCanonicalLlsdBinaryWrapperIsTaken() {
        var good = PbrWire.Document(PbrWire.BlankJson);
        Assert.That(PbrMaterialDocument.TryRead(good, out _, out _), Is.True);
        // Notation and XML (which Halcyon's checker also takes for an older asset) are refused here: the face is omitted.
        var notation = Encoding.UTF8.GetBytes("{'version':'1.1','type':'GLTF 2.0','data':'" + PbrWire.BlankJson + "'}");
        Assert.That(PbrMaterialDocument.TryRead(notation, out _, out _), Is.False);
        var xml = Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?><llsd><map><key>version</key><string>1.1</string><key>type</key><string>GLTF 2.0</string><key>data</key><string>{}</string></map></llsd>");
        Assert.That(PbrMaterialDocument.TryRead(xml, out _, out _), Is.False);
        // The bare glTF JSON (what LibreMetaverse writes) is not an asset.
        Assert.That(PbrMaterialDocument.TryRead(Encoding.UTF8.GetBytes(PbrWire.BlankJson), out _, out _), Is.False);
        Assert.That(PbrMaterialDocument.TryRead(PbrWire.Document(PbrWire.BlankJson, version: "2.0"), out _, out _), Is.False, "a version it does not accept");
        Assert.That(PbrMaterialDocument.TryRead(PbrWire.Document(PbrWire.BlankJson, type: "GLTF 3.0"), out _, out _), Is.False);
        // A second NUL, anything after the brace, a truncated map, a bad count, a repeated key, a nested value and bad UTF-8 are all refused.
        Assert.That(PbrMaterialDocument.TryRead(Cat(PbrWire.Document(PbrWire.BlankJson, nul: true), [0]), out _, out _), Is.False);
        Assert.That(PbrMaterialDocument.TryRead(Cat(good, [(byte)'x']), out _, out _), Is.False);
        Assert.That(PbrMaterialDocument.TryRead(good.AsSpan(0, good.Length - 1), out _, out _), Is.False);
        Assert.That(PbrMaterialDocument.TryRead(good.AsSpan(0, 40), out _, out _), Is.False);
        var count = (byte[])good.Clone(); count[18 + 4] = 0; // header is 18 bytes, then '{' and a four-byte count
        Assert.That(PbrMaterialDocument.TryRead(count, out _, out _), Is.False, "count 0");
        count[18 + 4] = 9; Assert.That(PbrMaterialDocument.TryRead(count, out _, out _), Is.False, "count 9");
        var repeated = Cat(Encoding.ASCII.GetBytes("<? LLSD/Binary ?>\n"), [(byte)'{', 0, 0, 0, 2], Cat([(byte)'k', 0, 0, 0, 4], "type"u8.ToArray(), [(byte)'s', 0, 0, 0, 1], "a"u8.ToArray()),
            Cat([(byte)'k', 0, 0, 0, 4], "type"u8.ToArray(), [(byte)'s', 0, 0, 0, 1], "b"u8.ToArray()), [(byte)'}']);
        Assert.That(PbrMaterialDocument.TryRead(repeated, out _, out _), Is.False);
        var nested = Cat(Encoding.ASCII.GetBytes("<? LLSD/Binary ?>\n"), [(byte)'{', 0, 0, 0, 1, (byte)'k', 0, 0, 0, 4], "data"u8.ToArray(), [(byte)'[', 0, 0, 0, 0, (byte)']', (byte)'}']);
        Assert.That(PbrMaterialDocument.TryRead(nested, out _, out _), Is.False);
        var badUtf8 = PbrWire.Document("{}"); badUtf8[^3] = 0xff; badUtf8[^2] = 0xfe;
        Assert.That(PbrMaterialDocument.TryRead(badUtf8, out _, out _), Is.False);
        // A header that is not LLSD binary is no wrapper.
        Assert.That(PbrMaterialDocument.TryRead(Cat(Encoding.ASCII.GetBytes("<? LLSD/XML ?>\n"), good.AsSpan(18).ToArray()), out _, out _), Is.False);
    }

    // ---- The effective material ----

    private static PbrMaterialValues Reference() {
        var values = new PbrMaterialValues { Metallic = 0.5f, Roughness = 0.5f, AlphaMode = PbrMaterialValues.AlphaMask, AlphaCutoff = 0.3f, DoubleSided = true };
        values.TextureIds[0] = PbrWire.TextureA; values.TextureIds[1] = PbrWire.TextureB; values.TextureIds[3] = PbrWire.MaterialB;
        values.BaseColor[0] = 0.2f; values.Emissive[1] = 0.4f;
        values.Transforms[0] = new PbrTransform(0.1f, 0.2f, 2f, 2f, 0.3f);
        return values;
    }

    [Test]
    public void TheMergeFollowsTheViewersApplyOverrideRules() {
        var material = Reference();
        Assert.That(PbrMaterialMerge.Apply(material, null).ValueEquals(material), Is.True, "no override changes nothing");
        // Textures: an id replaces, the override-to-none id removes, an absent id leaves.
        var textures = PbrMaterialMerge.Apply(material, new PbrOverride { Textures = [PbrWire.MaterialA, PbrMaterialValues.OverrideToNoTexture, PbrWire.TextureA, null] });
        Assert.That(textures.TextureIds, Is.EqualTo(new[] { PbrWire.MaterialA, Guid.Empty, PbrWire.TextureA, PbrWire.MaterialB }));
        // Factors replace when present, even when the override equals the glTF default (the viewer nudges those so they still apply).
        var factors = PbrMaterialMerge.Apply(material, new PbrOverride { BaseColor = [1, 1, 1, 1], Emissive = [0, 0, 0], Metallic = 1f, Roughness = 1f, AlphaCutoff = 0.5f, AlphaMode = 0, DoubleSided = false });
        Assert.That(factors.BaseColor, Is.EqualTo(new[] { 1f, 1f, 1f, 1f })); Assert.That(factors.Emissive, Is.EqualTo(new[] { 0f, 0f, 0f }));
        Assert.That(factors.Metallic, Is.EqualTo(1f)); Assert.That(factors.Roughness, Is.EqualTo(1f)); Assert.That(factors.AlphaCutoff, Is.EqualTo(0.5f));
        Assert.That(factors.AlphaMode, Is.Zero, "the alpha mode is always an override of its own"); Assert.That(factors.DoubleSided, Is.False);
        // Absent fields leave the material alone.
        var kept = PbrMaterialMerge.Apply(material, new PbrOverride { Roughness = 0.1f });
        Assert.That(kept.Roughness, Is.EqualTo(0.1f)); Assert.That(kept.Metallic, Is.EqualTo(0.5f)); Assert.That(kept.AlphaMode, Is.EqualTo(PbrMaterialValues.AlphaMask)); Assert.That(kept.DoubleSided, Is.True);
        Assert.That(kept.TextureIds, Is.EqualTo(material.TextureIds));
        // Transforms replace per component and only when the override value differs from the glTF default.
        var transforms = PbrMaterialMerge.Apply(material, new PbrOverride { Transforms = [new PbrTransformOverride([0f, 0f], [3f, 4f], 0f), new PbrTransformOverride([0.5f, 0.5f], null, 1f), null, null] });
        Assert.That(transforms.Transforms[0], Is.EqualTo(new PbrTransform(0.1f, 0.2f, 3f, 4f, 0.3f)), "an offset and a rotation at the default change nothing");
        Assert.That(transforms.Transforms[1], Is.EqualTo(new PbrTransform(0.5f, 0.5f, 1f, 1f, 1f)));
        Assert.That(transforms.Transforms[2], Is.EqualTo(PbrTransform.Default));
        // The result is a copy, and describes an effective material, not an override.
        material.OverrideAlphaMode = true;
        var merged = PbrMaterialMerge.Apply(material, new PbrOverride());
        Assert.That(merged.OverrideAlphaMode, Is.False); Assert.That(material.OverrideAlphaMode, Is.True);
        merged.BaseColor[0] = 0.9f; Assert.That(material.BaseColor[0], Is.EqualTo(0.2f));
    }

    [Test]
    public void AnOverrideReadFromTheWireMergesWithADocumentReadFromTheWire() {
        var material = Document(PbrWire.Document(PbrWire.FullJson(PbrWire.TextureA, PbrWire.TextureB, PbrWire.MaterialA, PbrWire.MaterialB)));
        var over = OneOverride(PbrWire.Materials(null, PbrWire.Record(0, PbrWire.Unpacked(6, 1, 0, 0, 1), PbrWire.Fixed32(9, 0.1f), PbrWire.GuidField(3, PbrMaterialValues.OverrideToNoTexture))));
        var effective = PbrMaterialMerge.Apply(material, over);
        Assert.That(effective.BaseColor, Is.EqualTo(new[] { 1f, 0f, 0f, 1f })); Assert.That(effective.Roughness, Is.EqualTo(0.1f)); Assert.That(effective.Metallic, Is.EqualTo(0.8f));
        Assert.That(effective.TextureIds[PbrMaterialValues.NormalSlot], Is.EqualTo(Guid.Empty)); Assert.That(effective.TextureIds[PbrMaterialValues.BaseColorSlot], Is.EqualTo(PbrWire.TextureA));
    }

    // ---- The omission source and the faces ----

    private static Primitive.TextureEntry PlainEntry() {
        var entry = new Primitive.TextureEntry(new LibreMetaverse.UUID(PbrWire.TextureA));
        var bytes = entry.GetBytes();
        return new Primitive.TextureEntry(bytes, 0, bytes.Length);
    }

    [Test]
    public void AFaceTheRenderMaterialParameterListsIsAPbrFaceWhateverItsTextureEntrySays() {
        _ = ExtraParams.TryRead(Param((0, PbrWire.MaterialA), (4, PbrWire.MaterialA)), out _, out _, out _, out var pbr);
        var materials = new PrimMaterials(null, pbr: pbr);
        var entry = PlainEntry();
        foreach (int face in new[] { 0, 4 }) {
            var resolved = materials.Resolve(entry.GetFace((uint)face), face);
            Assert.That(resolved, Is.EqualTo(FaceMaterial.DrawnPbr), "face " + face + ": drawn from its material since ADR 0083");
        }
        foreach (int face in new[] { 1, 2, 3, 5 }) Assert.That(materials.Resolve(entry.GetFace((uint)face), face), Is.EqualTo(FaceMaterial.Plain), "face " + face);
        Assert.That(materials.Resolve(entry.GetFace(0)), Is.EqualTo(FaceMaterial.Plain), "without an ordinal only the texture-entry trigger can fire");
        Assert.That(materials.ParseCount, Is.Zero, "a PBR face never parses the legacy blob");
    }

    [Test]
    public void AMalformedOrOversizedOverrideSetOmitsOnlyThePbrFacesNeverTheLegacyOnes() {
        _ = ExtraParams.TryRead(Param((0, PbrWire.MaterialA), (1, PbrWire.MaterialA)), out _, out _, out _, out var pbr);
        var legacy = Blob((Asymmetric, MaterialAlphaMode.Mask, 128));
        var entry = PlainEntry();
        // Usable overrides: face 0 has one, face 1 none.
        var usable = new PrimMaterials(PbrWire.Materials(legacy, PbrWire.Record(0, PbrWire.Fixed32(9, 0.1f))), pbr: pbr);
        Assert.That(usable.PbrFaceAt(0) is { Certain: true, Override.Roughness: 0.1f }, Is.True);
        Assert.That(usable.PbrFaceAt(1) is { Certain: true, Override: null }, Is.True);
        Assert.That(usable.PbrFaceAt(2), Is.Null);
        Assert.That(usable.PbrFaceAt(0).Value.Material, Is.EqualTo(PbrWire.MaterialA));
        // Malformed member 2, then ten override faces: both leave the prim's PBR faces uncertain.
        foreach (var blob in new[] { Cat(legacy, Len(2, Vi(12, 2))), PbrWire.Materials(legacy, Enumerable.Range(0, 10).Select(f => PbrWire.Record(f, PbrWire.Fixed32(8, 0.5f))).ToArray()) }) {
            var uncertain = new PrimMaterials(blob, pbr: pbr);
            Assert.That(uncertain.PbrFaceAt(0) is { Certain: false, UncertainReason: not null }, Is.True);
            Assert.That(uncertain.PbrFaceAt(1) is { Certain: false }, Is.True);
            Assert.That(uncertain.Resolve(entry.GetFace(0), 0), Is.EqualTo(FaceMaterial.Omitted(MaterialOmission.Pbr)));
            // A legacy face of the same prim still resolves from member 1.
            var legacyEntry = new Primitive.TextureEntry(new LibreMetaverse.UUID(PbrWire.TextureA));
            legacyEntry.CreateFace(3).MaterialID = new LibreMetaverse.UUID(Asymmetric);
            var bytes = legacyEntry.GetBytes(); var read = new Primitive.TextureEntry(bytes, 0, bytes.Length);
            Assert.That(uncertain.Resolve(read.GetFace(3), 3), Is.EqualTo(new FaceMaterial(FaceMaterialKind.Mask, 128, MaterialOmission.None)));
            Assert.That(uncertain.Malformed, Is.False, "the legacy blob is not what failed");
        }
    }

    // ---- The material asset through the asset path ----

    private static TextureCache CacheOf(Dictionary<Guid, StratusAsset> assets) =>
        new((id, ct) => Task.FromResult(assets.GetValueOrDefault(id)));

    [Test]
    public async Task AMaterialAssetComesBackThroughTheCacheOrIsMissingOrMalformed() {
        var good = Guid.NewGuid(); var wrongType = Guid.NewGuid(); var notCanonical = Guid.NewGuid(); var missing = Guid.NewGuid();
        var assets = new Dictionary<Guid, StratusAsset> {
            [good] = new() { Id = good, Type = 57, Data = PbrWire.Document(PbrWire.FullJson(PbrWire.TextureA, PbrWire.TextureB, PbrWire.MaterialA, PbrWire.MaterialB)) },
            [wrongType] = new() { Id = wrongType, Type = 0, Data = PbrWire.Document(PbrWire.BlankJson) },
            [notCanonical] = new() { Id = notCanonical, Type = 57, Data = Encoding.UTF8.GetBytes(PbrWire.BlankJson) },
        };
        await using var cache = CacheOf(assets);
        var ok = await cache.GetMaterialAsync(good);
        Assert.That(ok.Status, Is.EqualTo(PbrMaterialStatus.Ok)); Assert.That(ok.Values.AlphaMode, Is.EqualTo(PbrMaterialValues.AlphaMask));
        Assert.That(ok.Values.TextureIds[0], Is.EqualTo(PbrWire.TextureA));
        var other = await cache.GetMaterialAsync(wrongType);
        Assert.That(other.Status, Is.EqualTo(PbrMaterialStatus.Malformed)); Assert.That(other.Reason, Does.Contain("not a material"));
        Assert.That((await cache.GetMaterialAsync(notCanonical)).Status, Is.EqualTo(PbrMaterialStatus.Malformed));
        Assert.That((await cache.GetMaterialAsync(missing)).Status, Is.EqualTo(PbrMaterialStatus.Missing));
        Assert.That((await cache.GetMaterialAsync(Guid.Empty)).Status, Is.EqualTo(PbrMaterialStatus.Missing));
        // A transport failure is not an omission: it fails the render (ADR 0024).
        await using var failing = new TextureCache((_, _) => throw new System.IO.IOException("transport"));
        await Assert.ThrowsAsync<System.IO.IOException>(async () => await failing.GetMaterialAsync(good));
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await cache.GetMaterialAsync(good, cancelled.Token));
    }
}
