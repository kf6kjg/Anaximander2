using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Serialization;

namespace Anaximander.Configuration;

public sealed class ConfigurationException(string message) : Exception(message);

public static class ConfigurationLoader {
    public static AppConfiguration Load(string[] args, IDictionary environment = null, Action<string> notice = null) {
        environment ??= Environment.GetEnvironmentVariables();
        var cli = ParseArguments(args);
        string path = cli.GetValueOrDefault("config") ?? environment["ANAX_CONFIG"] as string;
        if (path == null) {
            path = new[] { "Anaximander.toml", "Anaximander.ini", Path.Combine(AppContext.BaseDirectory, "Anaximander.toml"), Path.Combine(AppContext.BaseDirectory, "Anaximander.ini") }
                .FirstOrDefault(File.Exists) ?? throw new ConfigurationException("No configuration file found; use --config PATH.");
        }
        var config = ReadFile(path, notice);
        foreach (DictionaryEntry entry in environment) {
            string key = (string)entry.Key;
            if (key.StartsWith("ANAX__", StringComparison.OrdinalIgnoreCase)) Set(config, key[6..].Replace("__", "."), entry.Value?.ToString(), key);
        }
        foreach (var entry in cli.Where(p => p.Key != "config")) Set(config, entry.Key, entry.Value, "command line");
        return config;
    }

    public static AppConfiguration ReadFile(string path, Action<string> notice = null) {
        if (!File.Exists(path)) throw new ConfigurationException($"{path}: configuration file not found; use --config PATH.");
        if (Path.GetExtension(path).Equals(".ini", StringComparison.OrdinalIgnoreCase)) {
            notice?.Invoke("Legacy INI configuration: migrate with --convert-ini INPUT --output OUTPUT.toml before the next release.");
            return LegacyIniReader.Read(path).Config;
        }
        try {
            var metadata = new TomlMetadataStore();
            var table = TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(path), new TomlSerializerOptions { MetadataStore = metadata });
            string Location(TomlTable owner, string key) => metadata.TryGetProperties(owner, out var properties) && properties.TryGetProperty(key, out var property)
                ? $"{path}:{property.Span.Start.Line + 1}:{property.Span.Start.Column + 1}" : path;
            var config = new AppConfiguration();
            foreach (var section in table) {
                if (section.Value is not TomlTable values) throw new ConfigurationException($"{path}: expected a configuration table.");
                if (section.Key == "Upstreams") {
                    foreach (var upstream in values) {
                        if (upstream.Value is not TomlTable settings) throw new ConfigurationException($"{path}: expected an upstream table.");
                        foreach (var setting in settings) Set(config, $"Upstreams.{upstream.Key}.{setting.Key}", setting.Value, Location(settings, setting.Key), strict: true);
                    }
                } else foreach (var value in values) Set(config, $"{section.Key}.{value.Key}", value.Value, Location(values, value.Key), strict: true);
            }
            return config;
        } catch (TomlException error) {
            // Parser diagnostics can quote credentials. Retain only location, never input or inner exception.
            throw new ConfigurationException($"{path}: invalid TOML at line {error.Line}, column {error.Column}.");
        }
    }

    /// <summary>
    /// Converts a legacy INI to TOML. Unlike loading, a converter can move on: settings that were removed on purpose are
    /// dropped, reported through <paramref name="notice"/> and recorded in the TOML header. Any other unknown setting still fails.
    /// </summary>
    public static void ConvertIni(string input, string output, Action<string> notice = null) {
        var dropped = new List<string>();
        var legacy = LegacyIniReader.Read(input, message => { dropped.Add(message); notice?.Invoke(message); });
        var header = new List<string> { "# Converted from legacy INI; relative paths remain relative to the working directory." };
        header.AddRange(dropped.Select(d => "# " + d));
        header.AddRange(legacy.Comments.Select(c => ("# " + c).TrimEnd()));
        string text = string.Join("\n", header) + "\n\n" + PrettyPrint(TomlSerializer.Serialize(legacy.Config));
        // Exclusive creation also protects against aliases/symlinks referring to the input.
        var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(output, fileOptions);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(text);
    }

    /// <summary>
    /// Lays serialized TOML out for people: one blank line before each table header, nested tables indented two spaces per
    /// level below their parent, and keys indented one level below their own table. TOML ignores blank lines and the
    /// whitespace around keys, so the parsed result is identical. Multi-line strings are the exception (whitespace is part
    /// of their value), so text containing one is returned unchanged.
    /// </summary>
    public static string PrettyPrint(string toml) {
        if (toml.Contains("\"\"\"") || toml.Contains("\'\'\'")) return toml;
        var result = new List<string>();
        int depth = 0; // dotted-path depth of the current table; 0 before the first table
        foreach (string raw in toml.ReplaceLineEndings("\n").Split('\n')) {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            bool comment = line[0] == '#', header = line[0] == '[';
            bool previousIsComment = result.Count > 0 && result[^1].TrimStart().StartsWith('#');
            if (result.Count > 0 && (header || previousIsComment && !comment)) result.Add("");
            if (header) { depth = HeaderDepth(line); result.Add(new string(' ', 2 * (depth - 1)) + line); }
            else result.Add(comment && depth == 0 ? line : new string(' ', 2 * depth) + line);
        }
        return string.Join("\n", result) + "\n";
    }

    // Number of keys in a table header's dotted path, ignoring dots inside quoted keys: [A] is 1, [A."b.c"] is 2.
    private static int HeaderDepth(string header) {
        int start = header.StartsWith("[[") ? 2 : 1, depth = 1;
        char quote = '\0';
        for (int i = start; i < header.Length; i++) {
            char c = header[i];
            if (quote != '\0') {
                if (c == '\\' && quote == '"') i++; // an escaped character inside a basic string
                else if (c == quote) quote = '\0';
            }
            else if (c is '"' or '\'') quote = c;
            else if (c == '.') depth++;
            else if (c == ']') break;
        }
        return depth;
    }

    private static Dictionary<string, string> ParseArguments(string[] args) {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++) {
            if (!args[i].StartsWith('-')) throw new ConfigurationException("Expected a command-line option.");
            var parts = args[i].TrimStart('-').Split('=', 2);
            string key = parts[0].ToLowerInvariant() switch {
                "config" or "inifile" => "config", "log-config" or "logconfig" => "Startup.LogConfig",
                "p" or "parallelism" or "maxparallelism" => "Startup.MaxParallelism",
                "server-mode" or "servermode" => "Startup.ServerMode", _ => parts[0]
            };
            string value = parts.Length == 2 ? parts[1] : i + 1 < args.Length && (!args[i + 1].StartsWith('-') || args[i + 1] == "-1") ? args[++i]
                : key == "Startup.ServerMode" ? "true" : throw new ConfigurationException("Command-line option requires a value.");
            result[key] = value;
        }
        return result;
    }

    // Settings that once existed and now fail validation on purpose. They keep failing (nothing is silently ignored),
    // but name the change so an operator knows what to do instead of guessing.
    private static readonly Dictionary<string, string> RemovedSettings = new(StringComparer.OrdinalIgnoreCase) {
        ["MapTileInfo.RenderTechnique"] =
            "there is now a single renderer (ADR 0026), so delete this setting from the configuration. Software3dRenderer and the selector no longer exist."
    };

    /// <summary>Whether the key is a setting that was removed on purpose, with what to do instead.</summary>
    internal static bool IsRemoved(string key, out string advice) => RemovedSettings.TryGetValue(key, out advice);

    internal static void Set(AppConfiguration config, string key, object value, string location, bool strict = false) {
        var parts = key.Split('.');
        object section;
        if (parts.Length >= 3 && parts[0].Equals("Upstreams", StringComparison.OrdinalIgnoreCase)) {
            string upstreamName = string.Join(".", parts[1..^1]);
            if (!config.Upstreams.TryGetValue(upstreamName, out var upstream)) config.Upstreams[upstreamName] = upstream = new();
            section = upstream;
        } else if (parts.Length == 2) {
            var property = typeof(AppConfiguration).GetProperty(parts[0], BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            section = property?.GetValue(config);
        } else section = null;
        var target = section?.GetType().GetProperty(parts[^1], BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        if (target == null || target.PropertyType != typeof(string) && target.PropertyType != typeof(int) && target.PropertyType != typeof(double) && target.PropertyType != typeof(bool) && target.PropertyType != typeof(AutoBool)) {
            if (IsRemoved(key, out string advice))
                throw new ConfigurationException($"{location}: {key} was removed; {advice}");
            throw new ConfigurationException($"{location}: unknown configuration setting (expected Section.Key or Upstreams.Name.Key).");
        }
        try {
            object converted;
            if (target.PropertyType == typeof(string)) converted = value switch {
                string s => s,
                long or double when target.IsDefined(typeof(NumberOrTextAttribute)) => ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture),
                _ => throw new FormatException()
            };
            else if (target.PropertyType == typeof(bool)) converted = value is bool b ? b : !strict ? ParseBoolean((string)value) : throw new FormatException();
            else if (target.PropertyType == typeof(AutoBool)) {
                // A TOML file takes the native booleans or the string "auto" in any case; the environment and the command line take
                // text, so they also accept the INI boolean aliases. Any other string is rejected.
                if (value is bool flag) converted = (AutoBool)flag;
                else if (value is string text && (!strict || text.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase)) && AutoBool.TryParse(text, out var parsed)) converted = parsed;
                else throw new FormatException();
            }
            else if (target.PropertyType == typeof(double)) converted = value switch {
                long whole => (double)whole, double real => real,
                string text when !strict => double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture),
                _ => throw new FormatException()
            };
            else converted = value is long number ? checked((int)number) : !strict ? int.Parse((string)value, CultureInfo.InvariantCulture) : throw new FormatException();
            target.SetValue(section, converted);
        } catch (Exception error) when (error is FormatException or OverflowException or InvalidCastException) {
            throw new ConfigurationException($"{location}: invalid value for {target.Name}; expected " +
                (target.PropertyType == typeof(AutoBool) ? "true, false or \"auto\"." : target.PropertyType == typeof(double) ? "a number." : $"{target.PropertyType.Name}."));
        }
    }

    internal static bool ParseBoolean(string value) => value.ToLowerInvariant() switch {
        "true" or "yes" or "on" or "1" => true,
        "false" or "no" or "off" or "0" => false,
        _ => throw new FormatException()
    };
}
