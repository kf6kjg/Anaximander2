using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using Anaximander.Configuration;
using Anaximander.Tiles3D.Structures;

namespace Anaximander.Reuse;

/// <summary>
/// The settings a region's tiles depend on (ADR 0100). Every setting is either written here or named in <see cref="NotDrawn"/> with the reason it changes no kept tile; a test
/// walks the options classes, so a new setting has to be put in one of the two.
/// </summary>
internal static class ConfigurationKey {
    /// <summary>The settings <see cref="Write"/> writes, as Section.Key.</summary>
    internal static readonly IReadOnlySet<string> Drawn = new HashSet<string> {
        "MapTileInfo.PixelScale", "MapTileInfo.ImageFormat", "MapTileInfo.TileNameFormat", "MapTileInfo.DetailCellSize", "MapTileInfo.WaterOverlay",
        "MapTileInfo.OceanColorRed", "MapTileInfo.OceanColorGreen", "MapTileInfo.OceanColorBlue", "MapTileInfo.BeachColorRed", "MapTileInfo.BeachColorGreen", "MapTileInfo.BeachColorBlue",
        "Environment.Enabled", "Tiles3D.Enabled",
    };

    /// <summary>The settings that change no region tile that is kept, and why.</summary>
    internal static readonly IReadOnlyDictionary<string, string> NotDrawn = new Dictionary<string, string> {
        ["Startup.ServerMode"] = "both modes draw alike", ["Startup.MaxParallelism"] = "how many are drawn at once", ["Startup.LogConfig"] = "logging",
        ["Startup.Update"] = "whether tiles are kept at all", ["Startup.ScriptedRedrawThreshold"] = "read when a change is weighed, not when a tile is drawn",
        ["Database.MasterDatabaseConnectionString"] = "the records are sealed with it", ["Database.RDBConnectionStringPartial"] = "the records are sealed with it",
        ["Database.CommandTimeoutSeconds"] = "a read that times out draws nothing",
        ["Folders.MapTilePath"] = "the records lie in it", ["Folders.ProcessedDataPath"] = "a cache of what the assets say",
        ["MapTileInfo.OceanTileName"] = "the ocean tile is drawn at every start", ["MapTileInfo.OceanOverlay"] = "the ocean tile is drawn at every start",
        ["MapTileInfo.RenderTimeoutSeconds"] = "a render that times out draws nothing",
        ["TileZooming.HighestZoomLevel"] = "part of the grid record's key",
        ["DefaultTiles.*"] = "placeholders have no record and are written whenever they differ",
        ["AssetsRead.*"] = "where assets are read from and how long that may take; an asset never changes", ["Upstreams.*"] = "where assets are read from; an asset never changes",
        ["Server.*"] = "the notification service", ["Tiles3D.RetainHours"] = "how long replaced files stay",
    };

    /// <param name="environmentEnabled">The resolved <c>[Environment] Enabled</c>.</param>
    /// <param name="tilePictures">The kind of picture the 3D tiles hold (ADR 0096).</param>
    internal static void Write(StructureInputKey.Writer w, AppConfiguration config, bool environmentEnabled, string tilePictures) {
        var tile = config.MapTileInfo;
        w.Text("configuration");
        w.Int(tile.PixelScale); w.Text(tile.ImageFormat.ToUpperInvariant()); w.Text(tile.TileNameFormat); w.Text(DetailCell.Of(config).Name);
        w.Int(tile.OceanColorRed); w.Int(tile.OceanColorGreen); w.Int(tile.OceanColorBlue);
        w.Int(tile.BeachColorRed); w.Int(tile.BeachColorGreen); w.Int(tile.BeachColorBlue);
        w.Bytes(OverlayHash(tile.WaterOverlay));
        w.Int(environmentEnabled ? 1 : 0); w.Int(config.Tiles3D.Enabled ? 1 : 0); w.Text(tilePictures);
    }

    /// <summary>The overlay's content, never its path: null for none, and empty for one that cannot be read, which the renderer leaves out with a warning.</summary>
    private static byte[] OverlayHash(string path) {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return SHA256.HashData(File.ReadAllBytes(path)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }
}
