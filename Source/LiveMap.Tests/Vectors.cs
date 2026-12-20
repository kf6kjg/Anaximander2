using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Anaximander.LiveMap.Tests
{
    /// <summary>Loads the conformance vector files from docs/live-map/vectors at test time.</summary>
    public static class Vectors
    {
        public static readonly string[] KnownFiles = { "orientation.json", "producer.json", "relay.json", "sessions.json", "texture-entry.json", "wire.json" };

        private static readonly Dictionary<string, JsonElement> Cache = new Dictionary<string, JsonElement>();

        public static JsonElement Load(string file)
        {
            lock (Cache)
            {
                if (!Cache.TryGetValue(file, out var e))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot.Vectors, file)));
                    e = doc.RootElement.Clone();
                    Cache[file] = e;
                }

                return e;
            }
        }

        public static IEnumerable<JsonElement> Array(string file, params string[] path)
        {
            var e = Load(file);
            foreach (string p in path)
            {
                e = e.GetProperty(p);
            }

            return e.EnumerateArray().ToList();
        }

        public static string Id(JsonElement e) => e.GetProperty("id").GetString();

        public static byte[] Hex(string s) => Convert.FromHexString(s);

        public static bool Has(JsonElement e, string name) => e.TryGetProperty(name, out _);

        public static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }
}
