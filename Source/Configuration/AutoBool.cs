using System.Text.Json;
using System.Text.Json.Serialization;
using Tomlyn.Serialization;

namespace Anaximander.Configuration;

/// <summary>
/// A boolean setting that may also be left to the program: <c>true</c>, <c>false</c> or <c>"auto"</c> (ADR 0048). The default value is
/// <see cref="Auto"/>, so an absent key is auto. An implicit conversion from <see cref="bool"/> keeps explicit assignments terse.
/// </summary>
[JsonConverter(typeof(AutoBoolJsonConverter))]
[TomlConverter(typeof(AutoBoolTomlConverter))]
public readonly struct AutoBool : IEquatable<AutoBool> {
    // 0 is auto so that default(AutoBool) is auto.
    private readonly byte _state;
    private AutoBool(byte state) => _state = state;

    public static AutoBool Auto => default;
    public static AutoBool True => new(1);
    public static AutoBool False => new(2);

    public bool IsAuto => _state == 0;
    /// <summary>The explicit value, or null for <see cref="Auto"/>.</summary>
    public bool? Explicit => _state == 0 ? null : _state == 1;

    public static implicit operator AutoBool(bool value) => value ? True : False;

    /// <summary>Accepts <c>auto</c> in any case, then the INI boolean aliases (true/false, yes/no, on/off, 1/0). Anything else is false.</summary>
    public static bool TryParse(string text, out AutoBool value) {
        value = default;
        if (text == null) return false;
        string key = text.Trim().ToLowerInvariant();
        if (key == "auto") return true;
        switch (key) {
            case "true" or "yes" or "on" or "1": value = True; return true;
            case "false" or "no" or "off" or "0": value = False; return true;
            default: return false;
        }
    }

    public bool Equals(AutoBool other) => _state == other._state;
    public override bool Equals(object obj) => obj is AutoBool other && Equals(other);
    public override int GetHashCode() => _state;
    public static bool operator ==(AutoBool left, AutoBool right) => left.Equals(right);
    public static bool operator !=(AutoBool left, AutoBool right) => !left.Equals(right);
    public override string ToString() => _state switch { 1 => "true", 2 => "false", _ => "auto" };
}

internal sealed class AutoBoolJsonConverter : JsonConverter<AutoBool> {
    public override AutoBool Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch {
        JsonTokenType.True => true,
        JsonTokenType.False => false,
        JsonTokenType.String when AutoBool.TryParse(reader.GetString(), out var value) => value,
        _ => throw new JsonException()
    };
    public override void Write(Utf8JsonWriter writer, AutoBool value, JsonSerializerOptions options) {
        if (value.Explicit is bool explicitValue) writer.WriteBooleanValue(explicitValue); else writer.WriteStringValue("auto");
    }
}

internal sealed class AutoBoolTomlConverter : TomlConverter<AutoBool> {
    public override AutoBool Read(TomlReader reader) => reader.TokenType switch {
        TomlTokenType.Boolean => reader.GetBoolean(),
        TomlTokenType.String when AutoBool.TryParse(reader.GetString(), out var value) => value,
        _ => throw new FormatException()
    };
    public override void Write(TomlWriter writer, AutoBool value) {
        if (value.Explicit is bool explicitValue) writer.WriteBooleanValue(explicitValue); else writer.WriteStringValue("auto");
    }
}
