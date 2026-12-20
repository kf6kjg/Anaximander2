using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace Anaximander;

/// <summary>
/// Reader of a PBR material asset (asset type 57), accepting only Halcyon's canonical form (ADR 0083). Halcyon rewrites every material it
/// stores into one shape, so this reader takes that shape and nothing else; anything it does not take (an older or foreign asset, notation or
/// XML, scene data, an embedded image) is refused, and the face that names it is omitted, never drawn from its legacy entry (ADR 0024).
/// <list type="bullet">
/// <item><b>Wrapper.</b> At most <see cref="MaxAssetBytes"/>. An optional <c>&lt;? LLSD/Binary ?&gt;</c> header line, then an LLSD binary map
/// of one to eight keys, each a <c>k</c> key and an <c>s</c> string value (nothing nested, no repeated key, strict UTF-8), then the end, which may
/// be one NUL byte. Keys <c>version</c> (<c>1.0</c> or <c>1.1</c>), <c>type</c> (<c>GLTF 2.0</c>) and <c>data</c>.</item>
/// <item><b>Document.</b> The <c>data</c> string is a glTF JSON of at most <see cref="MaxJsonBytes"/> bytes and depth <see cref="MaxDepth"/>,
/// with no repeated key. Refused: scene data, an image that is not exactly <c>{"uri":"&lt;uuid&gt;"}</c>, an <c>extensionsRequired</c> other than
/// <c>KHR_texture_transform</c>, more than one material, more than eight images or textures, a texture source or index out of range, a number that
/// is not a finite single, and a field of the wrong type or length.</item>
/// <item><b>Kept and clamped.</b> The base colour, metallic-roughness, normal and emissive textures and factors, the alpha mode and cutoff,
/// double sidedness, each texture's transform and the two <c>extras</c> flags. Metallic, roughness, the cutoff, the base colour and the emissive
/// factor are clamped to 0..1, transform components to 1e6, and an alpha mode other than <c>MASK</c> and <c>BLEND</c> is opaque. The occlusion
/// texture is not read: Halcyon writes the metallic-roughness texture there. Everything else is dropped.</item>
/// </list>
/// A reason is a fixed phrase naming the failure; it never holds any of the input.
/// </summary>
internal static class PbrMaterialDocument {
    internal const int MaxAssetBytes = 16 * 1024, MaxJsonBytes = 8 * 1024, MaxDepth = 16, MaxImages = 8, MaxWrapperKeys = 8;
    /// <summary>The asset type of a PBR material (the viewers' <c>AT_MATERIAL</c>, LibreMetaverse <c>AssetType.Material</c>).</summary>
    internal const int AssetType = 57;
    private const string Header = "LLSD/Binary", TransformExtension = "KHR_texture_transform";
    private static readonly string[] RefusedKeys = ["buffers", "bufferViews", "accessors", "meshes", "nodes", "scenes", "scene", "skins", "animations", "cameras"];

    /// <summary>Reads a material asset's bytes. False with a reason for anything that is not Halcyon's canonical form.</summary>
    internal static bool TryRead(ReadOnlySpan<byte> asset, out PbrMaterialValues values, out string reason) {
        values = null; reason = null;
        if (asset.IsEmpty) { reason = "the asset is empty"; return false; }
        if (asset.Length > MaxAssetBytes) { reason = "the asset is larger than 16 KiB"; return false; }
        if (!TryReadWrapper(asset, out var map)) { reason = "the wrapper is not the LLSD binary map of a material"; return false; }
        if (!map.TryGetValue("version", out var version) || (version != "1.0" && version != "1.1")) { reason = "the version is not accepted"; return false; }
        if (!map.TryGetValue("type", out var type) || type != "GLTF 2.0") { reason = "the type is not GLTF 2.0"; return false; }
        if (!map.TryGetValue("data", out var json)) { reason = "the wrapper has no data"; return false; }
        return TryReadJson(json, out values, out reason);
    }

    private static bool TryReadWrapper(ReadOnlySpan<byte> bytes, out Dictionary<string, string> map) {
        map = null;
        int pos = 0;
        while (pos < bytes.Length && bytes[pos] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') ++pos;
        if (pos + 1 < bytes.Length && bytes[pos] == '<' && bytes[pos + 1] == '?') {
            int close = -1;
            for (int i = pos + 2; i + 1 < bytes.Length && i < pos + 2 + 64; ++i)
                if (bytes[i] == '?' && bytes[i + 1] == '>') { close = i; break; }
            if (close < 0) return false;
            if (!Encoding.ASCII.GetString(bytes[(pos + 2)..close]).Trim().Equals(Header, StringComparison.OrdinalIgnoreCase)) return false;
            pos = close + 2;
            if (pos < bytes.Length && bytes[pos] == '\r') ++pos;
            if (pos < bytes.Length && bytes[pos] == '\n') ++pos;
        }
        if (pos >= bytes.Length || bytes[pos] != (byte)'{') return false;
        ++pos;
        if (!TryInt32(bytes, ref pos, out int count) || count < 1 || count > MaxWrapperKeys) return false;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var strict = new UTF8Encoding(false, true);
        for (int i = 0; i < count; ++i) {
            if (!TryText(bytes, ref pos, (byte)'k', 64, strict, out var key) || !TryText(bytes, ref pos, (byte)'s', MaxJsonBytes, strict, out var value)) return false;
            if (!result.TryAdd(key, value)) return false;
        }
        if (pos >= bytes.Length || bytes[pos] != (byte)'}') return false;
        ++pos;
        // A 7.2.5 viewer posts the string's terminating NUL after the map; exactly one at the very end is accepted, nothing else may follow.
        if (pos == bytes.Length - 1 && bytes[pos] == 0) ++pos;
        if (pos != bytes.Length) return false;
        map = result;
        return true;
    }

    private static bool TryInt32(ReadOnlySpan<byte> bytes, ref int pos, out int value) {
        value = 0;
        if (pos + 4 > bytes.Length) return false;
        value = (bytes[pos] << 24) | (bytes[pos + 1] << 16) | (bytes[pos + 2] << 8) | bytes[pos + 3];
        pos += 4;
        return true;
    }

    private static bool TryText(ReadOnlySpan<byte> bytes, ref int pos, byte tag, int maxLength, UTF8Encoding strict, out string text) {
        text = null;
        if (pos >= bytes.Length || bytes[pos] != tag) return false;
        int at = pos + 1;
        if (!TryInt32(bytes, ref at, out int length) || length < 0 || length > maxLength || length > bytes.Length - at) return false;
        try { text = strict.GetString(bytes.Slice(at, length)); }
        catch (ArgumentException) { return false; }
        pos = at + length;
        return true;
    }

    /// <summary>Reads the glTF JSON text of a material (the wrapper's <c>data</c>).</summary>
    internal static bool TryReadJson(string json, out PbrMaterialValues values, out string reason) {
        values = null; reason = null;
        if (string.IsNullOrWhiteSpace(json)) { reason = "the document is empty"; return false; }
        if (json.Length > MaxJsonBytes || Encoding.UTF8.GetByteCount(json) > MaxJsonBytes) { reason = "the document is larger than 8 KiB"; return false; }
        JsonDocument document;
        try { document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = MaxDepth, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false }); }
        catch (JsonException error) {
            reason = error.Message.Contains("depth", StringComparison.OrdinalIgnoreCase) ? "the document nests too deeply" : "the document is not valid JSON";
            return false;
        }
        catch (ArgumentException) { reason = "the document is not valid JSON"; return false; }
        using (document) {
            var read = new PbrMaterialValues();
            if (!TryReadDocument(document.RootElement, read, out reason)) return false;
            values = read;
            return true;
        }
    }

    private static bool TryReadDocument(JsonElement root, PbrMaterialValues values, out string reason) {
        if (!TryObject(root, out var top, out reason)) return false;
        foreach (var key in RefusedKeys)
            if (top.ContainsKey(key)) { reason = "the document holds scene data"; return false; }
        if (top.TryGetValue("extensionsRequired", out var required)) {
            if (required.ValueKind != JsonValueKind.Array) { reason = "a value has the wrong type"; return false; }
            foreach (var entry in required.EnumerateArray())
                if (entry.ValueKind != JsonValueKind.String || entry.GetString() != TransformExtension) { reason = "the document requires an extension that is not accepted"; return false; }
        }
        var images = new List<Guid>();
        if (top.TryGetValue("images", out var imageArray)) {
            if (imageArray.ValueKind != JsonValueKind.Array) { reason = "a value has the wrong type"; return false; }
            if (imageArray.GetArrayLength() > MaxImages) { reason = "the document has more than eight images"; return false; }
            foreach (var image in imageArray.EnumerateArray()) {
                if (!TryObject(image, out var fields, out _) || fields.Count != 1 || !fields.TryGetValue("uri", out var uri)
                    || uri.ValueKind != JsonValueKind.String || !TryTextureId(uri.GetString(), out var id)) { reason = "an image is not a texture id"; return false; }
                images.Add(id);
            }
        }
        var sources = new List<int>();
        if (top.TryGetValue("textures", out var textureArray)) {
            if (textureArray.ValueKind != JsonValueKind.Array) { reason = "a value has the wrong type"; return false; }
            if (textureArray.GetArrayLength() > MaxImages) { reason = "the document has more than eight textures"; return false; }
            foreach (var texture in textureArray.EnumerateArray()) {
                if (!TryObject(texture, out var fields, out _) || !fields.TryGetValue("source", out var source) || source.ValueKind != JsonValueKind.Number
                    || !source.TryGetInt32(out int index) || index < 0 || index >= images.Count) { reason = "a texture source is out of range"; return false; }
                sources.Add(index);
            }
        }
        if (!top.TryGetValue("materials", out var materials)) return true; // No material: the viewer's defaults.
        if (materials.ValueKind != JsonValueKind.Array) { reason = "a value has the wrong type"; return false; }
        if (materials.GetArrayLength() > 1) { reason = "the document has more than one material"; return false; }
        if (materials.GetArrayLength() == 0) return true;
        return TryReadMaterial(materials[0], images, sources, values, out reason);
    }

    private static bool TryReadMaterial(JsonElement element, List<Guid> images, List<int> sources, PbrMaterialValues values, out string reason) {
        if (!TryObject(element, out var material, out reason)) return false;
        if (material.TryGetValue("pbrMetallicRoughness", out var pbrElement)) {
            if (!TryObject(pbrElement, out var pbr, out reason)) return false;
            if (pbr.TryGetValue("baseColorFactor", out var color) && !TryFloats(color, 4, values.BaseColor, 0f, 1f, out reason)) return false;
            if (pbr.TryGetValue("metallicFactor", out var metallic)) {
                if (!TryFloat(metallic, out float m, out reason)) return false;
                values.Metallic = Math.Clamp(m, 0f, 1f);
            }
            if (pbr.TryGetValue("roughnessFactor", out var roughness)) {
                if (!TryFloat(roughness, out float r, out reason)) return false;
                values.Roughness = Math.Clamp(r, 0f, 1f);
            }
            if (pbr.TryGetValue("baseColorTexture", out var baseTexture) && !TryReadTexture(baseTexture, images, sources, values, PbrMaterialValues.BaseColorSlot, out reason)) return false;
            if (pbr.TryGetValue("metallicRoughnessTexture", out var mrTexture) && !TryReadTexture(mrTexture, images, sources, values, PbrMaterialValues.MetallicRoughnessSlot, out reason)) return false;
        }
        if (material.TryGetValue("normalTexture", out var normal) && !TryReadTexture(normal, images, sources, values, PbrMaterialValues.NormalSlot, out reason)) return false;
        if (material.TryGetValue("emissiveTexture", out var emissiveTexture) && !TryReadTexture(emissiveTexture, images, sources, values, PbrMaterialValues.EmissiveSlot, out reason)) return false;
        // occlusionTexture is not read: Halcyon writes the metallic-roughness texture there, and the viewer takes that one for occlusion.
        if (material.TryGetValue("emissiveFactor", out var emissive) && !TryFloats(emissive, 3, values.Emissive, 0f, 1f, out reason)) return false;
        if (material.TryGetValue("alphaMode", out var alphaMode)) {
            if (alphaMode.ValueKind != JsonValueKind.String) { reason = "a value has the wrong type"; return false; }
            string mode = alphaMode.GetString();
            values.AlphaMode = mode == "MASK" ? PbrMaterialValues.AlphaMask : mode == "BLEND" ? PbrMaterialValues.AlphaBlend : PbrMaterialValues.AlphaOpaque;
        }
        if (material.TryGetValue("alphaCutoff", out var cutoff)) {
            if (!TryFloat(cutoff, out float c, out reason)) return false;
            values.AlphaCutoff = Math.Clamp(c, 0f, 1f);
        }
        if (material.TryGetValue("doubleSided", out var doubleSided)) {
            if (doubleSided.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) { reason = "a value has the wrong type"; return false; }
            values.DoubleSided = doubleSided.GetBoolean();
        }
        if (material.TryGetValue("extras", out var extrasElement) && extrasElement.ValueKind == JsonValueKind.Object) {
            if (!TryObject(extrasElement, out var extras, out reason)) return false;
            if (extras.TryGetValue("override_alpha_mode", out var a) && a.ValueKind is JsonValueKind.True or JsonValueKind.False) values.OverrideAlphaMode = a.GetBoolean();
            if (extras.TryGetValue("override_double_sided", out var d) && d.ValueKind is JsonValueKind.True or JsonValueKind.False) values.OverrideDoubleSided = d.GetBoolean();
        }
        reason = null;
        return true;
    }

    private static bool TryReadTexture(JsonElement element, List<Guid> images, List<int> sources, PbrMaterialValues values, int slot, out string reason) {
        if (!TryObject(element, out var info, out reason)) return false;
        if (!info.TryGetValue("index", out var indexElement) || indexElement.ValueKind != JsonValueKind.Number || !indexElement.TryGetInt32(out int index)
            || index < 0 || index >= sources.Count) { reason = "a texture index is out of range"; return false; }
        values.TextureIds[slot] = images[sources[index]];
        // KHR_texture_transform as the viewer reads it: a value of the wrong shape is the default, not an error; a number that is not finite is refused.
        if (info.TryGetValue("extensions", out var extensions) && extensions.ValueKind == JsonValueKind.Object
            && TryObject(extensions, out var extensionMap, out reason)
            && extensionMap.TryGetValue(TransformExtension, out var transformElement) && transformElement.ValueKind == JsonValueKind.Object) {
            if (!TryObject(transformElement, out var transform, out reason)) return false;
            var t = values.Transforms[slot];
            float ox = t.OffsetX, oy = t.OffsetY, sx = t.ScaleX, sy = t.ScaleY, rot = t.Rotation;
            if (transform.TryGetValue("offset", out var offset) && TryPair(offset, out float x, out float y, out reason)) { ox = ClampTransform(x); oy = ClampTransform(y); }
            else if (reason != null) return false;
            if (transform.TryGetValue("scale", out var scale) && TryPair(scale, out x, out y, out reason)) { sx = ClampTransform(x); sy = ClampTransform(y); }
            else if (reason != null) return false;
            if (transform.TryGetValue("rotation", out var rotation) && rotation.ValueKind == JsonValueKind.Number) {
                if (!TryFloat(rotation, out float r, out reason)) return false;
                if (IsReal(rotation)) rot = ClampTransform(r);
            }
            values.Transforms[slot] = new PbrTransform(ox, oy, sx, sy, rot);
        }
        reason = null;
        return true;
    }

    private static bool TryObject(JsonElement element, out Dictionary<string, JsonElement> fields, out string reason) {
        fields = null; reason = null;
        if (element.ValueKind != JsonValueKind.Object) { reason = "a value has the wrong type"; return false; }
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!result.TryAdd(property.Name, property.Value)) { reason = "the document repeats a key"; return false; }
        fields = result;
        return true;
    }

    /// <summary>A canonical 36-character UUID in either case, and nothing around it (the viewer's <c>LLUUID::set</c>).</summary>
    private static bool TryTextureId(string text, out Guid id) {
        id = Guid.Empty;
        return text != null && text.Length == 36 && Guid.TryParseExact(text, "D", out id);
    }

    /// <summary>A number the viewer reads as a single: finite and within the range of a single.</summary>
    private static bool TryFloat(JsonElement element, out float value, out string reason) {
        value = 0f; reason = null;
        if (element.ValueKind != JsonValueKind.Number) { reason = "a value has the wrong type"; return false; }
        if (!element.TryGetDouble(out double d) || !double.IsFinite(d) || !float.IsFinite((float)d)) { reason = "a number is not a finite single-precision value"; return false; }
        value = (float)d;
        return true;
    }

    private static bool TryFloats(JsonElement element, int length, float[] into, float min, float max, out string reason) {
        reason = null;
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() != length) { reason = "a value has the wrong type"; return false; }
        var read = new float[length];
        int i = 0;
        foreach (var item in element.EnumerateArray())
            if (!TryFloat(item, out read[i++], out reason)) return false;
        for (i = 0; i < length; ++i) into[i] = Math.Clamp(read[i], min, max);
        return true;
    }

    /// <summary>Two numbers of a transform. Anything but an array of two numbers is "no value" (reason stays null); two numbers where one is not finite fail with a reason.</summary>
    private static bool TryPair(JsonElement element, out float x, out float y, out string reason) {
        x = 0f; y = 0f; reason = null;
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() < 2) return false;
        var first = element[0]; var second = element[1];
        if (first.ValueKind != JsonValueKind.Number || second.ValueKind != JsonValueKind.Number) return false;
        // A number too large for a single refuses the document whichever way it is typed; only then does an integer-typed one mean "no value".
        if (!TryFloat(first, out x, out reason) || !TryFloat(second, out y, out reason)) return false;
        if (!IsReal(first) || !IsReal(second)) { x = 0f; y = 0f; return false; }
        return true;
    }

    /// <summary>
    /// A JSON number the viewer's parser types as a real: one written with a fraction or an exponent (<c>2.0</c>, <c>2e0</c>). The viewer reads a
    /// <c>KHR_texture_transform</c> offset, scale or rotation only when it is real (<c>LLGLTFMaterial::vec2FromJson</c> and <c>floatFromJson</c>
    /// test <c>IsReal()</c>, and tinygltf types <c>2</c> as an integer), so an integer-typed value, or a pair holding one, is the default.
    /// Halcyon's canonical writer always writes <c>.0</c>.
    /// </summary>
    private static bool IsReal(JsonElement number) => number.GetRawText().AsSpan().IndexOfAny('.', 'e', 'E') >= 0;

    private static float ClampTransform(float value) => Math.Clamp(value, -PbrOverrideBlob.MaxTransformMagnitude, PbrOverrideBlob.MaxTransformMagnitude);
}
