using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Anaximander.Configuration;

namespace Anaximander;

internal static class ConfigurationValidation {
    public static void Validate(AppConfiguration c) {
        void Require(bool valid, string message) { if (!valid) throw new ConfigurationException(message); }
        Require(c.Startup.MaxParallelism == -1 || c.Startup.MaxParallelism > 0, "Startup.MaxParallelism must be -1 or positive.");
        Require(c.Startup.Update?.ToLowerInvariant() is "partial" or "full", "Startup.Update must be partial or full.");
        Require(c.Startup.ScriptedRedrawThreshold is >= 0 and <= 100, "Startup.ScriptedRedrawThreshold must be 0..100 (percent).");
        Require(c.MapTileInfo.PixelScale >= 2 && c.MapTileInfo.PixelScale <= 4096 && c.MapTileInfo.PixelScale % 2 == 0, "MapTileInfo.PixelScale must be even, 2..4096.");
        Require(c.TileZooming.HighestZoomLevel >= 1 && c.TileZooming.HighestZoomLevel <= 24, "TileZooming.HighestZoomLevel must be 1..24.");
        Require(c.Database.CommandTimeoutSeconds is >= 1 and <= 3600, "Database.CommandTimeoutSeconds must be 1..3600.");
        Require(!string.IsNullOrWhiteSpace(c.Database.MasterDatabaseConnectionString), "Database.MasterDatabaseConnectionString is required.");
        try {
            DataReader.DBHelpers.Normalize(c.Database.MasterDatabaseConnectionString);
            if (!string.IsNullOrWhiteSpace(c.Database.RDBConnectionStringPartial)) DataReader.DBHelpers.Normalize(c.Database.RDBConnectionStringPartial);
        } catch (DataReader.DatabaseException error) { throw new ConfigurationException(error.Message); }
        Require(Enum.TryParse<ImageFormats>(c.MapTileInfo.ImageFormat, true, out var format) && Enum.IsDefined(format), "ImageFormat must be JPEG or PNG.");
        foreach (string mode in new[] { c.DefaultTiles.OfflineRegion, c.DefaultTiles.CrashedRegion })
            Require(new[] { "ignore", "image", "color" }.Contains(mode.ToLowerInvariant()), "DefaultTiles mode must be ignore, image or color.");
        foreach (object section in new object[] { c.MapTileInfo, c.DefaultTiles })
            foreach (var property in section.GetType().GetProperties().Where(p => p.Name.EndsWith("Red") || p.Name.EndsWith("Green") || p.Name.EndsWith("Blue")))
                Require((int)property.GetValue(section) is >= 0 and <= 255, property.Name + " must be 0..255.");
        foreach (int timeout in new[] { c.MapTileInfo.RenderTimeoutSeconds, c.AssetsRead.ReadTimeoutSeconds, c.AssetsRead.ReadGroupTimeoutSeconds })
            Require(timeout is >= 1 and <= 3600, "Render and asset timeouts must be 1..3600 seconds.");
        Require(DetailCell.TryParse(c.MapTileInfo.DetailCellSize, out _), $"{DetailCell.Key} must be {DetailCell.Allowed}.");
        Require(c.AssetsRead.DecodedColorCacheEntries > 0 && c.AssetsRead.MaxConcurrentTextureDecodes > 0, "Asset cache capacity and decode concurrency must be positive.");
        Require(c.Server.Port is >= 0 and <= 65535, "Server.Port must be 0..65535 (0 selects an ephemeral port).");
        Require(c.Server.UpdateQueueCapacity > 0 && c.Server.MaxRequestBodyBytes > 0, "Server queue capacity and request body limit must be positive.");
        Require(c.Server.EnvironmentRenderDelaySeconds is >= 0 and <= 86400, "Server.EnvironmentRenderDelaySeconds must be 0..86400.");
        Require(c.Tiles3D.RetainHours is >= 1 and <= 720, "Tiles3D.RetainHours must be 1..720.");
        if (c.Startup.ServerMode) {
            Require(c.Server.APIKeys.Split(',').Any(k => !string.IsNullOrWhiteSpace(k)), "Server mode requires at least one nonblank API key.");
            Require(!string.IsNullOrWhiteSpace(c.Server.Domain), "Server.Domain is required.");
            string listen = string.IsNullOrWhiteSpace(c.Server.ListenAddress) ? c.Server.Domain : c.Server.ListenAddress;
            Require(listen.Equals("localhost", StringComparison.OrdinalIgnoreCase) || System.Net.IPAddress.TryParse(listen, out _), "Server.ListenAddress must be an IP address or localhost.");
            Require(string.IsNullOrWhiteSpace(c.Server.AdvertisedBaseUri) || Uri.TryCreate(c.Server.AdvertisedBaseUri, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https") && string.IsNullOrEmpty(uri.UserInfo), "Server.AdvertisedBaseUri must be an absolute HTTP(S) URI without credentials.");
            Require(!c.Server.UseSSL || File.Exists(c.Server.CertificatePath), "UseSSL requires an existing PFX CertificatePath.");
        }
        string name = c.MapTileInfo.TileNameFormat;
        Require(!string.IsNullOrWhiteSpace(name) && name.IndexOfAny(new[] { '/', '\\' }) < 0, "TileNameFormat must be a filename without directories.");
        foreach (string token in new[] { "{X}", "{Y}", "{Z}" }) {
            Require(Regex.Matches(name, Regex.Escape(token)).Count == 1, "TileNameFormat requires exactly one each of {X}, {Y}, {Z}.");
            name = name.Replace(token, "");
        }
        Require(!name.Contains('{') && !name.Contains('}'), "TileNameFormat has an unknown placeholder.");
        Require(!string.IsNullOrWhiteSpace(c.MapTileInfo.OceanTileName) && c.MapTileInfo.OceanTileName.IndexOfAny(new[] { '/', '\\', '{', '}' }) < 0 && c.MapTileInfo.OceanTileName != "..", "OceanTileName must be a plain filename.");
        foreach (var group in c.AssetsRead.GetServerGroups()) {
            foreach (var item in group) {
                Require(c.Upstreams.TryGetValue(item.Trim(), out var source), "AssetsRead.Servers references an undefined upstream.");
                if (source.Type.Equals("cf", StringComparison.OrdinalIgnoreCase)) throw new NotSupportedException("Cloud Files (Type=cf) was removed. Configure a WHIP source (Type=whip) instead.");
                Require(source.Type.Equals("whip", StringComparison.OrdinalIgnoreCase), "Upstream Type must be WHIP.");
                Require(!string.IsNullOrWhiteSpace(source.Host) && source.Port is >= 1 and <= 65535, "WHIP requires a host and port 1..65535.");
            }
        }
        Require(string.IsNullOrWhiteSpace(c.AssetsRead.DatabaseFolderPath) || Directory.Exists(c.AssetsRead.DatabaseFolderPath), "AssetsRead.DatabaseFolderPath must exist; create it explicitly, or leave blank to disable storage.");
        foreach (string image in new[] { c.MapTileInfo.OceanOverlay, c.MapTileInfo.WaterOverlay,
            c.DefaultTiles.OfflineRegion.Equals("image", StringComparison.OrdinalIgnoreCase) ? c.DefaultTiles.OfflineRegionImage : "",
            c.DefaultTiles.CrashedRegion.Equals("image", StringComparison.OrdinalIgnoreCase) ? c.DefaultTiles.CrashedRegionImage : "" })
            Require(string.IsNullOrWhiteSpace(image) || File.Exists(image), "A configured overlay or default image does not exist.");
        Require(!string.IsNullOrWhiteSpace(c.Folders.MapTilePath), "Folders.MapTilePath cannot be blank.");
        if (!string.IsNullOrWhiteSpace(c.Folders.ProcessedDataPath)) {
            Require(!PathsOverlap(c.Folders.ProcessedDataPath, c.Folders.MapTilePath),
                "Folders.ProcessedDataPath and Folders.MapTilePath must be separate directories, neither containing the other.");
            Require(string.IsNullOrWhiteSpace(c.AssetsRead.DatabaseFolderPath) || !PathsOverlap(c.Folders.ProcessedDataPath, c.AssetsRead.DatabaseFolderPath),
                "Folders.ProcessedDataPath must be separate from the raw asset storage directory.");
        }
        Directory.CreateDirectory(c.Folders.MapTilePath);
        string probe = Path.Combine(c.Folders.MapTilePath, ".anax-write-probe-" + Guid.NewGuid().ToString("N"));
        using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
    }

    // Resolve existing symlink components before checking containment, including aliases
    // of a parent whose final directory has not been created yet.
    internal static bool PathsOverlap(string first, string second) {
        int links = 0;
        string Resolve(string input) {
            string full = Path.GetFullPath(input);
            string current = Path.GetPathRoot(full);
            foreach (string component in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)) {
                current = Path.Combine(current, component);
                var info = new DirectoryInfo(current);
                if (info.LinkTarget != null) {
                    if (++links > 40) throw new ConfigurationException("Configured directory links are cyclic or too deep.");
                    var target = info.ResolveLinkTarget(returnFinalTarget: false)
                        ?? throw new ConfigurationException("Cannot resolve a configured directory link.");
                    current = Resolve(target.FullName);
                }
            }
            return Path.TrimEndingDirectorySeparator(current);
        }
        string a = Resolve(first);
        links = 0;
        string b = Resolve(second);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        bool Contains(string parent, string child) => child.Equals(parent, comparison) ||
            child.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, comparison);
        return Contains(a, b) || Contains(b, a);
    }
}
