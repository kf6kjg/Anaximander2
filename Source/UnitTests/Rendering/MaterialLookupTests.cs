using System;
using System.Linq;
using Anaximander;
using Anaximander.Geometry;
using LibreMetaverse;
using UnitTests.Geometry;
using NUnit.Framework;

namespace UnitTests.Rendering;

/// <summary>
/// Legacy-material identity and mode resolution per texture-entry face, using texture entries whose material ids go through
/// LibreMetaverse's own wire format (the same bytes the renderer reads).
/// </summary>
[TestFixture, Category("Rendering")]
public class MaterialLookupTests {
    private static readonly Guid Texture = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid Legacy = MaterialBlobTests.Asymmetric;
    private static readonly Guid Other = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private static readonly Guid Pbr = Guid.Parse("fedcba98-7654-3210-0123-456789abcdef");

    private static Primitive.TextureEntry RoundTrip(Primitive.TextureEntry entry) {
        var bytes = entry.GetBytes();
        return new Primitive.TextureEntry(bytes, 0, bytes.Length);
    }

    private static Primitive.TextureEntry Entry(Action<Primitive.TextureEntry> change = null) {
        var entry = new Primitive.TextureEntry(new UUID(Texture));
        entry.DefaultTexture.RGBA = Color4.White;
        change?.Invoke(entry);
        return RoundTrip(entry);
    }

    private static PrimMaterials Materials(byte mode, byte cutoff = 0, Guid? id = null) =>
        new(MaterialBlobTests.Blob((id ?? Legacy, mode, cutoff)));

    [Test]
    public void LegacyIdentityIsInheritedFromTheDefaultFaceOverriddenPerFaceAndZeroMeansNone() {
        var entry = Entry(e => {
            e.DefaultTexture.MaterialID = new UUID(Legacy);          // inherited by faces 0, 3...
            e.CreateFace(1).MaterialID = UUID.Zero;                  // explicit zero: no material
            e.CreateFace(2).MaterialID = new UUID(Other);            // override with another id
        });
        var materials = new PrimMaterials(MaterialBlobTests.Blob((Legacy, MaterialAlphaMode.Mask, 128), (Other, MaterialAlphaMode.Blend, 0)));
        Assert.That(materials.Resolve(entry.GetFace(0)), Is.EqualTo(new FaceMaterial(FaceMaterialKind.Mask, 128, MaterialOmission.None)), "inherited");
        Assert.That(materials.Resolve(entry.GetFace(3)), Is.EqualTo(new FaceMaterial(FaceMaterialKind.Mask, 128, MaterialOmission.None)), "inherited by an undefined face");
        Assert.That(materials.Resolve(entry.GetFace(1)), Is.EqualTo(FaceMaterial.Plain), "explicit zero");
        Assert.That(materials.Resolve(entry.GetFace(2)), Is.EqualTo(FaceMaterial.Plain), "override: blend");
        Assert.That(materials.ParseCount, Is.EqualTo(1), "the blob is parsed once for all faces");
    }

    [Test]
    public void AFaceInTheRenderMaterialParameterIsAPbrFaceWhateverItsTextureEntryAndNeverSelectsTheDictionary() {
        // The real source (ADR 0083): Halcyon lists PBR faces in the 0x80 extra parameter and never writes a texture-entry render-material id. The
        // texture entry here carries a legacy mask material on every face, as a face drawn before the viewer applied its PBR material would. Since
        // ADR 0083 a certain PBR face resolves to the PBR kind, drawn from its material document; the legacy material is never consulted.
        var entry = Entry(e => e.DefaultTexture.MaterialID = new UUID(Legacy));
        Assert.That(ExtraParams.TryRead(ExtraParamsLightTests.Blob((0x80, PbrWire.RenderMaterialValue((1, Pbr), (3, Pbr)))), out _, out _, out _, out var faces), Is.True);
        var materials = new PrimMaterials(MaterialBlobTests.Blob((Legacy, MaterialAlphaMode.Mask, 128)), pbr: faces);
        foreach (int face in new[] { 1, 3 })
            Assert.That(materials.Resolve(entry.GetFace((uint)face), face), Is.EqualTo(FaceMaterial.DrawnPbr), "face " + face);
        foreach (int face in new[] { 0, 2, 4 })
            Assert.That(materials.Resolve(entry.GetFace((uint)face), face).Kind, Is.EqualTo(FaceMaterialKind.Mask), "face " + face + " is not a PBR face");
        // A PBR face needs no blob at all, and the parameter's faces are the only ones it names.
        var none = new PrimMaterials(null, pbr: faces);
        Assert.That(none.Resolve(entry.GetFace(1), 1), Is.EqualTo(FaceMaterial.DrawnPbr));
        Assert.That(none.ParseCount, Is.Zero);
        Assert.That(none.Resolve(entry.GetFace(2), 2).Reason, Is.EqualTo(MaterialOmission.UnknownMaterial), "face 2 is a legacy face with no blob to find its material in");
    }

    [Test]
    public void ANonzeroPbrIdentityInTheTextureEntryStillOmitsTheFaceAsASecondTriggerWhateverTheLegacyIdentityAndNeverSelectsTheDictionary() {
        var entry = Entry(e => {
            e.DefaultTexture.MaterialID = new UUID(Legacy);
            e.CreateFace(1).RenderMaterialID = new UUID(Pbr);                // legacy inherited AND pbr set
            var plain = e.CreateFace(2); plain.MaterialID = UUID.Zero; plain.RenderMaterialID = new UUID(Pbr); // pbr only
            e.CreateFace(3).RenderMaterialID = new UUID(Legacy);            // PBR id equal to a legacy key is still PBR
        });
        var materials = Materials(MaterialAlphaMode.Mask, 128);
        foreach (uint face in new uint[] { 1, 2, 3 })
            Assert.That(materials.Resolve(entry.GetFace(face)), Is.EqualTo(FaceMaterial.Omitted(MaterialOmission.Pbr)), "face " + face);
        Assert.That(materials.Resolve(entry.GetFace(0)).Kind, Is.EqualTo(FaceMaterialKind.Mask), "face 0 has no PBR identity");
        // A PBR face needs no blob at all.
        var none = new PrimMaterials(null);
        Assert.That(none.Resolve(entry.GetFace(2)).Reason, Is.EqualTo(MaterialOmission.Pbr));
        Assert.That(none.ParseCount, Is.Zero);
        // A legacy dictionary entry whose key equals only the PBR id does not make a legacy material.
        var onlyPbrKeyed = new PrimMaterials(MaterialBlobTests.Blob((Pbr, MaterialAlphaMode.Mask, 128)));
        Assert.That(onlyPbrKeyed.Resolve(Entry(e => e.DefaultTexture.RenderMaterialID = new UUID(Pbr)).GetFace(0)).Kind, Is.EqualTo(FaceMaterialKind.Omit));
    }

    [TestCase(MaterialAlphaMode.None, FaceMaterialKind.Ordinary, MaterialOmission.None)]
    [TestCase(MaterialAlphaMode.Blend, FaceMaterialKind.Ordinary, MaterialOmission.None)]
    [TestCase(MaterialAlphaMode.Mask, FaceMaterialKind.Mask, MaterialOmission.None)]
    [TestCase(MaterialAlphaMode.Emissive, FaceMaterialKind.Ordinary, MaterialOmission.None)]
    [TestCase(MaterialAlphaMode.Default, FaceMaterialKind.Omit, MaterialOmission.DefaultMode)]
    [TestCase((byte)5, FaceMaterialKind.Omit, MaterialOmission.UnknownMode)]
    [TestCase((byte)255, FaceMaterialKind.Omit, MaterialOmission.UnknownMode)]
    public void EveryDiffuseAlphaModeHasAnExplicitRule(byte mode, object expectedKind, object expectedReason) {
        var (kind, reason) = ((FaceMaterialKind)expectedKind, (MaterialOmission)expectedReason);
        var entry = Entry(e => e.DefaultTexture.MaterialID = new UUID(Legacy));
        var result = Materials(mode, 77).Resolve(entry.GetFace(0));
        Assert.That(result.Kind, Is.EqualTo(kind)); Assert.That(result.Reason, Is.EqualTo(reason));
        if (kind == FaceMaterialKind.Mask) Assert.That(result.Cutoff, Is.EqualTo(77));
    }

    [Test]
    public void UnknownIdMalformedBlobAndMissingBlobOmitOnlyFacesThatReferenceAMaterial() {
        var entry = Entry(e => {
            e.DefaultTexture.MaterialID = UUID.Zero;
            e.CreateFace(1).MaterialID = new UUID(Other);
        });
        // Id not in the dictionary.
        var materials = Materials(MaterialAlphaMode.Mask, 128);
        Assert.That(materials.Resolve(entry.GetFace(0)), Is.EqualTo(FaceMaterial.Plain), "zero id needs no entry");
        Assert.That(materials.Resolve(entry.GetFace(1)), Is.EqualTo(FaceMaterial.Omitted(MaterialOmission.UnknownMaterial)));
        // Missing blob and empty blob: a referenced id is unknown.
        foreach (var blob in new[] { null, Array.Empty<byte>() }) {
            var absent = new PrimMaterials(blob);
            Assert.That(absent.Resolve(entry.GetFace(0)), Is.EqualTo(FaceMaterial.Plain));
            Assert.That(absent.Resolve(entry.GetFace(1)).Reason, Is.EqualTo(MaterialOmission.UnknownMaterial));
        }
        // Malformed blobs: the zero-id face is unaffected and never triggers a parse; the referencing face is omitted.
        foreach (var bad in new[] { new byte[] { 0x0a, 0x05, 1 }, MaterialBlobTests.Blob((Other, 2, 5), (Other, 2, 5)), new byte[] { 0x80 } }) {
            var malformed = new PrimMaterials(bad);
            Assert.That(malformed.Resolve(entry.GetFace(0)), Is.EqualTo(FaceMaterial.Plain));
            Assert.That(malformed.ParseCount, Is.Zero, "no face has referenced a material yet");
            Assert.That(malformed.Resolve(entry.GetFace(1)), Is.EqualTo(FaceMaterial.Omitted(MaterialOmission.MalformedBlob)));
            Assert.That(malformed.Malformed, Is.True); Assert.That(malformed.MalformedReason, Is.Not.Empty);
            Assert.That(malformed.Resolve(entry.GetFace(1)).Reason, Is.EqualTo(MaterialOmission.MalformedBlob));
            Assert.That(malformed.ParseCount, Is.EqualTo(1), "a failed parse is not repeated per face");
        }
    }

    [Test]
    public void AMaskMaterialOnAPartiallyTransparentFaceIsDrawnAsOrdinaryBlendingBecauseTheViewerNeverMasksIt() {
        // Pinned viewer: below 0.999 the deferred path registers PASS_ALPHA and the forward path forces mode BLEND first;
        // PASS_ALPHA uses the blend shader variant. So texture alpha x face alpha, with no cutoff, which is Plain.
        foreach (float alpha in new[] { 254f / 255, .5f, 1f / 255 }) {
            var entry = Entry(e => { e.DefaultTexture.MaterialID = new UUID(Legacy); e.DefaultTexture.RGBA = new Color4(1f, 1f, 1f, alpha); });
            Assert.That(Materials(MaterialAlphaMode.Mask, 100).Resolve(entry.GetFace(0)), Is.EqualTo(FaceMaterial.Plain), "face alpha " + alpha);
        }
        // Only a fully opaque face reaches the mask.
        var opaque = Entry(e => { e.DefaultTexture.MaterialID = new UUID(Legacy); e.DefaultTexture.RGBA = Color4.White; });
        Assert.That(Materials(MaterialAlphaMode.Mask, 100).Resolve(opaque.GetFace(0)), Is.EqualTo(new FaceMaterial(FaceMaterialKind.Mask, 100, MaterialOmission.None)));
        // Blend, none and emissive stay ordinary combined alpha at any face alpha.
        foreach (byte mode in new byte[] { 0, 1, 3 }) {
            var entry = Entry(e => { e.DefaultTexture.MaterialID = new UUID(Legacy); e.DefaultTexture.RGBA = new Color4(1f, 1f, 1f, .5f); });
            Assert.That(Materials(mode).Resolve(entry.GetFace(0)), Is.EqualTo(FaceMaterial.Plain));
        }
    }

    [Test]
    public void MalformedBlobNoticeIsTakenOncePerPrimAndOnlyForAFaceThatReferencedAMaterial() {
        var entry = Entry(e => {
            e.DefaultTexture.RenderMaterialID = new UUID(Pbr);                  // pbr faces never parse the blob
            e.CreateFace(1).RenderMaterialID = UUID.Zero; e.CreateFace(1).MaterialID = new UUID(Other);
            e.CreateFace(2).RenderMaterialID = UUID.Zero; e.CreateFace(2).MaterialID = new UUID(Other);
        });
        var materials = new PrimMaterials(new byte[] { 0x0a, 0x05, 1 });
        Assert.That(materials.Resolve(entry.GetFace(0)).Reason, Is.EqualTo(MaterialOmission.Pbr));
        Assert.That(materials.TryTakeMalformedNotice(), Is.False, "a PBR omission is not a parse failure and must not be reported as one");
        Assert.That(materials.Resolve(entry.GetFace(1)).Reason, Is.EqualTo(MaterialOmission.MalformedBlob));
        Assert.That(materials.Resolve(entry.GetFace(2)).Reason, Is.EqualTo(MaterialOmission.MalformedBlob));
        Assert.That(materials.TryTakeMalformedNotice(), Is.True, "one notice for the prim");
        Assert.That(materials.TryTakeMalformedNotice(), Is.False, "not one per omitted face");
        Assert.That(new PrimMaterials(null).TryTakeMalformedNotice(), Is.False);
    }

    // ---- Effective cutoff on an opaque face -------------------------------------------------------------------------------------

    [Test]
    public void EffectiveThresholdIsTheCutoffWithAlphaZeroNeverPassing() {
        Assert.That(PrimMaterials.EffectiveThreshold(0), Is.EqualTo(1), "alpha 0 never passes, even at cutoff 0");
        for (int cutoff = 1; cutoff < 256; ++cutoff) Assert.That(PrimMaterials.EffectiveThreshold((byte)cutoff), Is.EqualTo(cutoff), "equality passes: the cutoff itself is the smallest passing alpha");
    }
}
