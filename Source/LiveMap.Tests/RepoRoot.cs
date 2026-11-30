using System;
using System.IO;

namespace Anaximander.LiveMap.Tests
{
    /// <summary>Finds the repository root (the folder holding docs/live-map/vectors) from the test assembly's location, or from LIVEMAP_REPO_ROOT.</summary>
    public static class RepoRoot
    {
        private static readonly Lazy<string> Root = new Lazy<string>(Find);

        public static string Path => Root.Value;
        public static string Vectors => System.IO.Path.Combine(Path, "docs", "live-map", "vectors");

        private static string Find()
        {
            string env = Environment.GetEnvironmentVariable("LIVEMAP_REPO_ROOT");
            if (!string.IsNullOrEmpty(env) && Directory.Exists(System.IO.Path.Combine(env, "docs", "live-map", "vectors")))
            {
                return env;
            }

            foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
            {
                for (var d = new DirectoryInfo(start); d != null; d = d.Parent)
                {
                    if (Directory.Exists(System.IO.Path.Combine(d.FullName, "docs", "live-map", "vectors")))
                    {
                        return d.FullName;
                    }
                }
            }

            throw new InvalidOperationException("Cannot find docs/live-map/vectors above " + AppContext.BaseDirectory + "; set LIVEMAP_REPO_ROOT.");
        }
    }
}
