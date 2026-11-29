using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;

// The folder is Environment/, but the namespace cannot be Anaximander.Environment: inside namespace Anaximander that name
// would hide System.Environment for every existing file. EEP is the settings format these types read.
namespace Anaximander.Eep;

/// <summary>Bounds applied to one untrusted LLSD notation document before and while it is parsed.</summary>
internal sealed record LlsdLimits {
    /// <summary>Halcyon's settings limits (<c>SettingsAsset.MaxBytes</c>, <c>LlsdGuard</c>), mirrored for its stored columns.</summary>
    internal static readonly LlsdLimits Settings = new();

    /// <summary>UTF-8 bytes of the whole document.</summary>
    internal int MaxBytes { get; init; } = 512 * 1024;
    /// <summary>Nesting of maps and arrays; the outermost container is depth 1.</summary>
    internal int MaxDepth { get; init; } = 16;
    /// <summary>Every value counts, containers included (map keys do not).</summary>
    internal int MaxNodes { get; init; } = 152_000;
    /// <summary>Characters of one string value or map key.</summary>
    internal int MaxStringLength { get; init; } = 1024;
    /// <summary>Elements of one array, or entries of one map.</summary>
    internal int MaxContainerLength { get; init; } = 8192;
}

/// <summary>An untrusted document was refused. The message names the reason and character offset, never document content.</summary>
internal sealed class LlsdFormatException(string message) : Exception(message);

internal abstract class LlsdValue { }

internal sealed class LlsdUndefined : LlsdValue { internal static readonly LlsdUndefined Instance = new(); private LlsdUndefined() { } }
internal sealed class LlsdBoolean(bool value) : LlsdValue { internal bool Value { get; } = value; }
internal sealed class LlsdInteger(int value) : LlsdValue { internal int Value { get; } = value; }
internal sealed class LlsdReal(double value) : LlsdValue { internal double Value { get; } = value; }
internal sealed class LlsdString(string value) : LlsdValue { internal string Value { get; } = value; }
internal sealed class LlsdUuid(Guid value) : LlsdValue { internal Guid Value { get; } = value; }
internal sealed class LlsdArray(IReadOnlyList<LlsdValue> items) : LlsdValue { internal IReadOnlyList<LlsdValue> Items { get; } = items; }
internal sealed class LlsdMap(IReadOnlyDictionary<string, LlsdValue> entries) : LlsdValue {
    internal IReadOnlyDictionary<string, LlsdValue> Entries { get; } = entries;
    internal LlsdValue this[string key] => Entries.TryGetValue(key, out var value) ? value : null;
}

/// <summary>
/// Bounded reader for LLSD notation, the text form Halcyon stores in <c>region_environment.day_cycle</c> and
/// <c>script_overrides</c> (no header, no whitespace) and settings assets carry (with the <c>&lt;? llsd/notation ?&gt;</c>
/// header). Written from the LLSD notation grammar; it shares no code with viewers or LibreMetaverse.
/// <list type="bullet">
/// <item>Accepted: maps with quoted or <c>s(n)</c> keys, arrays, <c>!</c>, booleans (<c>1 0 t f T F true false TRUE FALSE</c>),
/// <c>i</c> 32-bit integers, <c>r</c> reals (exponents allowed), <c>u</c> hyphenated UUIDs, single- and double-quoted strings with
/// backslash escapes, and <c>s(n)"..."</c> raw strings (n counts UTF-8 bytes). Whitespace between tokens is skipped.</item>
/// <item>Refused: binary (<c>b</c>), dates (<c>d</c>), URIs (<c>l</c>), non-finite reals (<c>rnan</c>, overflow), integers outside
/// 32 bits, duplicate map keys (an ambiguous document is not guessed at, as for mesh assets), trailing content, invalid UTF-16,
/// and anything over <see cref="LlsdLimits"/>.</item>
/// </list>
/// Cancellation is observed per value. Recursion is bounded by <see cref="LlsdLimits.MaxDepth"/>.
/// </summary>
internal sealed class LlsdNotation {
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private const string Header = "llsd/notation";

    private readonly string _text;
    private readonly LlsdLimits _limits;
    private readonly CancellationToken _cancellationToken;
    private int _pos, _depth, _nodes;

    private LlsdNotation(string text, LlsdLimits limits, CancellationToken cancellationToken) {
        _text = text; _limits = limits; _cancellationToken = cancellationToken;
    }

    /// <summary>Parses one document. Throws <see cref="LlsdFormatException"/> for refused input and
    /// <see cref="OperationCanceledException"/> on cancellation; never anything else for any input string.</summary>
    internal static LlsdValue Parse(string text, LlsdLimits limits = null, CancellationToken cancellationToken = default) {
        limits ??= LlsdLimits.Settings;
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(text)) throw new LlsdFormatException("Empty LLSD document.");
        // Every UTF-16 unit is at least one UTF-8 byte, so this bounds the count below without scanning a huge string.
        if (text.Length > limits.MaxBytes) throw new LlsdFormatException($"LLSD document exceeds {limits.MaxBytes} bytes.");
        int bytes;
        try { bytes = StrictUtf8.GetByteCount(text); }
        catch (EncoderFallbackException) { throw new LlsdFormatException("LLSD document is not valid Unicode text."); }
        if (bytes > limits.MaxBytes) throw new LlsdFormatException($"LLSD document exceeds {limits.MaxBytes} bytes.");

        var reader = new LlsdNotation(text, limits, cancellationToken);
        reader.SkipHeader();
        var value = reader.ReadValue();
        reader.SkipWhitespace();
        if (reader._pos != text.Length) throw reader.Error("Unexpected content after the LLSD value.");
        return value;
    }

    private LlsdFormatException Error(string reason) => new($"{reason} (offset {_pos}).");

    private void SkipWhitespace() {
        while (_pos < _text.Length && _text[_pos] is ' ' or '\t' or '\r' or '\n') ++_pos;
    }

    private void SkipHeader() {
        SkipWhitespace();
        if (!At("<?")) return;
        _pos += 2;
        SkipWhitespace();
        if (!At(Header)) throw Error("Unsupported LLSD header.");
        _pos += Header.Length;
        SkipWhitespace();
        if (!At("?>")) throw Error("Unterminated LLSD header.");
        _pos += 2;
    }

    private bool At(string token) => _text.AsSpan(_pos).StartsWith(token, StringComparison.Ordinal);

    private char Next() {
        if (_pos >= _text.Length) throw Error("Truncated LLSD document.");
        return _text[_pos++];
    }

    private void Expect(char expected) {
        if (Next() != expected) { --_pos; throw Error($"Expected '{expected}'."); }
    }

    private void Count() {
        if (++_nodes > _limits.MaxNodes) throw Error($"LLSD document has more than {_limits.MaxNodes} values.");
        if ((_nodes & 0xff) == 0) _cancellationToken.ThrowIfCancellationRequested();
    }

    private LlsdValue ReadValue() {
        SkipWhitespace();
        Count();
        char c = Next();
        switch (c) {
            case '{': return ReadMap();
            case '[': return ReadArray();
            case '!': return LlsdUndefined.Instance;
            case '1': return new LlsdBoolean(true);
            case '0': return new LlsdBoolean(false);
            case 't': case 'T': ReadOptionalWord(c == 't' ? "rue" : "RUE"); return new LlsdBoolean(true);
            case 'f': case 'F': ReadOptionalWord(c == 'f' ? "alse" : "ALSE"); return new LlsdBoolean(false);
            case 'i': return new LlsdInteger(ReadInteger());
            case 'r': return new LlsdReal(ReadReal());
            case 'u': return new LlsdUuid(ReadUuid());
            case '\'': case '"': return new LlsdString(ReadQuoted(c));
            case 's': return new LlsdString(ReadSized());
            case 'b': throw Error("Binary LLSD values are refused.");
            case 'd': throw Error("LLSD dates are refused.");
            case 'l': throw Error("LLSD URIs are refused.");
            default: --_pos; throw Error("Unknown LLSD token.");
        }
    }

    private void ReadOptionalWord(string rest) {
        if (At(rest)) _pos += rest.Length;
    }

    private LlsdMap ReadMap() {
        if (++_depth > _limits.MaxDepth) throw Error($"LLSD nesting exceeds {_limits.MaxDepth}.");
        var entries = new Dictionary<string, LlsdValue>(StringComparer.Ordinal);
        SkipWhitespace();
        if (_pos < _text.Length && _text[_pos] == '}') { ++_pos; --_depth; return new LlsdMap(entries); }
        while (true) {
            _cancellationToken.ThrowIfCancellationRequested();
            SkipWhitespace();
            char quote = Next();
            string key = quote switch {
                '\'' or '"' => ReadQuoted(quote),
                's' => ReadSized(),
                _ => throw Error("Expected a quoted LLSD map key.")
            };
            SkipWhitespace();
            Expect(':');
            var value = ReadValue();
            if (!entries.TryAdd(key, value)) throw Error("Duplicate LLSD map key.");
            if (entries.Count > _limits.MaxContainerLength) throw Error($"LLSD map has more than {_limits.MaxContainerLength} entries.");
            SkipWhitespace();
            char separator = Next();
            if (separator == '}') break;
            if (separator != ',') { --_pos; throw Error("Expected ',' or '}' in an LLSD map."); }
        }
        --_depth;
        return new LlsdMap(entries);
    }

    private LlsdArray ReadArray() {
        if (++_depth > _limits.MaxDepth) throw Error($"LLSD nesting exceeds {_limits.MaxDepth}.");
        var items = new List<LlsdValue>();
        SkipWhitespace();
        if (_pos < _text.Length && _text[_pos] == ']') { ++_pos; --_depth; return new LlsdArray(items); }
        while (true) {
            items.Add(ReadValue());
            if (items.Count > _limits.MaxContainerLength) throw Error($"LLSD array has more than {_limits.MaxContainerLength} elements.");
            SkipWhitespace();
            char separator = Next();
            if (separator == ']') break;
            if (separator != ',') { --_pos; throw Error("Expected ',' or ']' in an LLSD array."); }
        }
        --_depth;
        return new LlsdArray(items);
    }

    private ReadOnlySpan<char> NumberToken() {
        int start = _pos;
        while (_pos < _text.Length && (char.IsAsciiLetterOrDigit(_text[_pos]) || _text[_pos] is '+' or '-' or '.')) {
            if (_pos - start > 64) throw Error("LLSD number is too long.");
            ++_pos;
        }
        if (_pos == start) throw Error("Missing LLSD number.");
        return _text.AsSpan(start, _pos - start);
    }

    private int ReadInteger() {
        var token = NumberToken();
        foreach (char digit in token)
            if (!char.IsAsciiDigit(digit) && digit is not ('+' or '-')) throw Error("Invalid LLSD integer.");
        if (!int.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int value))
            throw Error("LLSD integer is outside 32 bits.");
        return value;
    }

    private double ReadReal() {
        var token = NumberToken();
        // Only decimal digits, a sign, a point and an exponent: "nan", "inf" and hexadecimal are refused here, overflow below.
        foreach (char c in token)
            if (!char.IsAsciiDigit(c) && c is not ('+' or '-' or '.' or 'e' or 'E')) throw Error("Invalid LLSD real.");
        if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value))
            throw Error("LLSD real is invalid or not finite.");
        return value;
    }

    private Guid ReadUuid() {
        if (_text.Length - _pos < 36) throw Error("Truncated LLSD UUID.");
        if (!Guid.TryParseExact(_text.AsSpan(_pos, 36), "D", out var value)) throw Error("Invalid LLSD UUID.");
        _pos += 36;
        return value;
    }

    private string ReadQuoted(char quote) {
        var builder = new StringBuilder();
        while (true) {
            char c = Next();
            if (c == quote) return builder.ToString();
            if (c == '\\') {
                char escaped = Next();
                switch (escaped) {
                    case 'a': c = '\a'; break;
                    case 'b': c = '\b'; break;
                    case 'f': c = '\f'; break;
                    case 'n': c = '\n'; break;
                    case 'r': c = '\r'; break;
                    case 't': c = '\t'; break;
                    case 'v': c = '\v'; break;
                    case 'x': {
                        if (_text.Length - _pos < 2 || !byte.TryParse(_text.AsSpan(_pos, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte code))
                            throw Error("Invalid LLSD string escape.");
                        _pos += 2;
                        // A byte escape above 0x7f would be one byte of a UTF-8 sequence; settings never need one.
                        if (code > 0x7f) throw Error("Non-ASCII LLSD byte escape.");
                        c = (char)code;
                        break;
                    }
                    default: c = escaped; break;
                }
            }
            builder.Append(c);
            if (builder.Length > _limits.MaxStringLength) throw Error($"LLSD string exceeds {_limits.MaxStringLength} characters.");
        }
    }

    private string ReadSized() {
        Expect('(');
        int start = _pos;
        while (_pos < _text.Length && char.IsAsciiDigit(_text[_pos])) {
            if (_pos - start > 9) throw Error("LLSD string length is too long.");
            ++_pos;
        }
        if (_pos == start || !int.TryParse(_text.AsSpan(start, _pos - start), NumberStyles.None, CultureInfo.InvariantCulture, out int byteLength))
            throw Error("Invalid LLSD string length.");
        Expect(')');
        // Each character is at least one UTF-8 byte and at most four; refuse a declared length no string within the limits can have.
        if (byteLength > 4L * _limits.MaxStringLength) throw Error($"LLSD string exceeds {_limits.MaxStringLength} characters.");
        char quote = Next();
        if (quote is not ('"' or '\'')) { --_pos; throw Error("Expected a quote after an LLSD string length."); }
        int contentStart = _pos, counted = 0;
        while (counted < byteLength) {
            if (_pos >= _text.Length) throw Error("Truncated LLSD sized string.");
            char c = _text[_pos];
            if (char.IsHighSurrogate(c)) {
                if (_pos + 1 >= _text.Length) throw Error("Truncated LLSD sized string.");
                counted += 4; _pos += 2;
            }
            else { counted += c < 0x80 ? 1 : c < 0x800 ? 2 : 3; ++_pos; }
        }
        if (counted != byteLength || _pos > _text.Length) throw Error("LLSD sized string length splits a character.");
        string value = _text.Substring(contentStart, _pos - contentStart);
        if (value.Length > _limits.MaxStringLength) throw Error($"LLSD string exceeds {_limits.MaxStringLength} characters.");
        Expect(quote);
        return value;
    }
}
