namespace Anaximander.Configuration;

public sealed class AppConfiguration {
    public StartupOptions Startup { get; set; } = new();
    public DatabaseOptions Database { get; set; } = new();
    public ServerOptions Server { get; set; } = new();
    public FoldersOptions Folders { get; set; } = new();
    public MapTileInfoOptions MapTileInfo { get; set; } = new();
    public TileZoomingOptions TileZooming { get; set; } = new();
    public DefaultTilesOptions DefaultTiles { get; set; } = new();
    public AssetsReadOptions AssetsRead { get; set; } = new();
    public EnvironmentOptions Environment { get; set; } = new();
    public Tiles3DOptions Tiles3D { get; set; } = new();
    public Dictionary<string, UpstreamOptions> Upstreams { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class StartupOptions {
    public bool ServerMode { get; set; } = false;
    public int MaxParallelism { get; set; } = -1;
    public string LogConfig { get; set; } = "";
    /// <summary>"partial" draws only the regions that changed since they were drawn; "full" draws every one. The first render of a process only (ADR 0100).</summary>
    public string Update { get; set; } = "partial";
    /// <summary>The smallest change, in percent of a region's area, at which what scripts did to their objects is drawn by itself; 0 draws any (ADR 0100).</summary>
    public double ScriptedRedrawThreshold { get; set; } = 0.1;
}

public sealed class DatabaseOptions {
    public string MasterDatabaseConnectionString { get; set; } = "";
    public string RDBConnectionStringPartial { get; set; } = "";
    public int CommandTimeoutSeconds { get; set; } = 30;
}

public sealed class ServerOptions {
    public string Domain { get; set; } = "localhost";
    public string ListenAddress { get; set; } = "";
    public int Port { get; set; } = 6473;
    public bool UseSSL { get; set; } = false;
    public string CertificatePath { get; set; } = "";
    public string CertificatePassword { get; set; } = "";
    public string AdvertisedBaseUri { get; set; } = "";
    public string APIKeys { get; set; } = "";
    public int UpdateQueueCapacity { get; set; } = 32;
    public int MaxRequestBodyBytes { get; set; } = 16384;
    /// <summary>Seconds an Environment-only notification waits before its region is re-rendered; 0 renders at once. Server mode only.</summary>
    public int EnvironmentRenderDelaySeconds { get; set; } = 600;
}

public sealed class FoldersOptions {
    public string MapTilePath { get; set; } = "./maptiles";
    public string ProcessedDataPath { get; set; } = "";
}

/// <summary>Marks a text setting that a TOML file may also give as a number; it is kept as the number's culture-independent text.</summary>
[AttributeUsage(AttributeTargets.Property)]
internal sealed class NumberOrTextAttribute : Attribute;

public sealed class MapTileInfoOptions {
    public int PixelScale { get; set; } = 256;
    public string ImageFormat { get; set; } = "JPEG";
    public string TileNameFormat { get; set; } = "map-{Z}-{X}-{Y}-objects";
    public string OceanTileName { get; set; } = "ocean";
    public int OceanColorRed { get; set; } = 0;
    public int OceanColorGreen { get; set; } = 0;
    public int OceanColorBlue { get; set; } = 255;
    public int BeachColorRed { get; set; } = 0;
    public int BeachColorGreen { get; set; } = 255;
    public int BeachColorBlue { get; set; } = 255;
    public string OceanOverlay { get; set; } = "";
    public string WaterOverlay { get; set; } = "";
    public int RenderTimeoutSeconds { get; set; } = 120;
    /// <summary>
    /// <c>auto</c> (the default) bakes 3D structures at 0.25 m and keeps the fixed detail budgets, which coarsen or thin out a crowded region. A cell
    /// size in metres (0.25, 0.5, 1, 2, 4 or 8) bakes every region at exactly that size and lifts the budgets, in 2D too (ADR 0093). A TOML file may
    /// give it as text or as a number.
    /// </summary>
    [NumberOrText]
    public string DetailCellSize { get; set; } = "auto";
}

public sealed class TileZoomingOptions {
    public int HighestZoomLevel { get; set; } = 8;
}

public sealed class DefaultTilesOptions {
    public string OfflineRegion { get; set; } = "ignore";
    public string OfflineRegionImage { get; set; } = "./images/offline.jpg";
    public int OfflineRegionRed { get; set; } = 0;
    public int OfflineRegionGreen { get; set; } = 0;
    public int OfflineRegionBlue { get; set; } = 0;
    public string CrashedRegion { get; set; } = "ignore";
    public string CrashedRegionImage { get; set; } = "./images/crashed.jpg";
    public int CrashedRegionRed { get; set; } = 0;
    public int CrashedRegionGreen { get; set; } = 0;
    public int CrashedRegionBlue { get; set; } = 0;
}

public sealed class AssetsReadOptions {
    public IEnumerable<string[]> GetServerGroups() => Servers
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(group => group.Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        .Where(group => group.Length > 0);
    public string DatabaseFolderPath { get; set; } = "";
    public string Servers { get; set; } = "";
    public int DecodedColorCacheEntries { get; set; } = 4096;
    public int ReadTimeoutSeconds { get; set; } = 60;
    public int ReadGroupTimeoutSeconds { get; set; } = 30;
    public int MaxConcurrentTextureDecodes { get; set; } = 4;
}

public sealed class EnvironmentOptions {
    /// <summary>
    /// Environment-driven rendering. <c>false</c> keeps rendering exactly as the MapTileInfo tuning describes, <c>true</c> turns it on,
    /// and <c>"auto"</c> (the default, also an absent key) turns it on when the grid is set up for EEP, that is when a region database has the
    /// <c>region_environment</c> table (ADR 0048). Consumers use the resolved value (<c>DataReader.EnvironmentSwitch</c>), never this one.
    /// </summary>
    public AutoBool Enabled { get; set; } = AutoBool.Auto;
}

public sealed class Tiles3DOptions {
    /// <summary>
    /// Writes a 3D Tiles 1.1 tileset of terrain and water under MapTilePath's <c>3d/</c> folder alongside the 2D tiles (ADR 0058). <c>false</c>
    /// does no 3D work and leaves an existing <c>3d/</c> folder as it is.
    /// </summary>
    public bool Enabled { get; set; } = true;
    /// <summary>
    /// How long, in hours, a superseded 3D content file stays on disk after the published index stopped naming it (1..720). A viewer that
    /// reloads <c>3d/tileset.json</c> at least this often never meets a missing file. The clock restarts when the process starts.
    /// </summary>
    public int RetainHours { get; set; } = 24;
}

public sealed class UpstreamOptions {
    public string Type { get; set; } = "WHIP";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 32700;
    public string Password { get; set; } = "changeme";
    public string Username { get; set; } = "";
    public string APIKey { get; set; } = "";
    public bool UseInternalURL { get; set; } = true;
    public string DefaultRegion { get; set; } = "";
    public string ContainerPrefix { get; set; } = "";
}
