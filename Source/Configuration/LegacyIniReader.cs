namespace Anaximander.Configuration;

// One-release compatibility boundary. No INI types escape this reader.
internal static class LegacyIniReader {
    internal sealed record Result(AppConfiguration Config, List<string> Comments);
    /// <param name="onRemoved">When supplied (the converter), a setting that was removed on purpose is dropped and reported
    /// instead of failing; when null (loading), it fails with its replacement advice.</param>
    public static Result Read(string path, Action<string> onRemoved = null) {
        var config = new AppConfiguration();
        var comments = new List<string>();
        string section = null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int lineNumber = 0;
        foreach (string raw in File.ReadLines(path)) {
            ++lineNumber;
            string line = raw.Trim();
            string location = $"{path}:{lineNumber}";
            if (line.Length == 0) continue;
            if (line[0] is ';' or '#') { comments.Add(line[1..].Trim()); continue; }
            if (line[0] == '[') {
                int close = line.IndexOf(']');
                if (close < 2 || !OnlyComment(line[(close + 1)..])) throw new ConfigurationException($"{location}: malformed INI section.");
                section = line[1..close].Trim(); continue;
            }
            int equal = line.IndexOf('=');
            if (equal < 1 || section == null) throw new ConfigurationException($"{location}: expected key=value in an INI section.");
            string key = line[..equal].Trim(), value = line[(equal + 1)..].Trim();
            if (!seen.Add(section + "." + key)) throw new ConfigurationException($"{location}: duplicate INI setting.");
            if (value.StartsWith('"')) {
                int end = value.IndexOf('"', 1);
                if (end < 0 || !OnlyComment(value[(end + 1)..])) throw new ConfigurationException($"{location}: unterminated quoted value or trailing INI content.");
                if (value[(end + 1)..].Trim() is { Length: > 0 } comment) comments.Add(comment[1..].Trim());
                value = value[1..end]; // Backslashes in legacy paths are literal, not TOML escapes.
            } else {
                int comment = value.IndexOf(';');
                if (comment >= 0) { comments.Add(value[(comment + 1)..].Trim()); value = value[..comment].TrimEnd(); }
            }
            bool known = typeof(AppConfiguration).GetProperties().Any(p => p.Name.Equals(section, StringComparison.OrdinalIgnoreCase) && p.Name != "Upstreams");
            string full = known ? $"{section}.{key}" : $"Upstreams.{section}.{key}";
            if (onRemoved != null && ConfigurationLoader.IsRemoved(full, out string advice)) {
                onRemoved($"{location}: dropped {full}, which was removed; {advice}");
                continue;
            }
            ConfigurationLoader.Set(config, full, value, location);
        }
        return new(config, comments);
    }
    private static bool OnlyComment(string value) => value.Trim() is "" || value.TrimStart()[0] is ';' or '#';
}
