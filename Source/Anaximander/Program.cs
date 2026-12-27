// Program.cs
//
// Author:
//       Ricky Curtice <ricky@rwcproductions.com>
//
// Copyright (c) 2016 Richard Curtice
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
// THE SOFTWARE.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Chattel;
using DataReader;
using log4net.Config;
using Anaximander.Configuration;
using System.Runtime.InteropServices;

namespace Anaximander {
    class Application {
        private static readonly log4net.ILog LOG = log4net.LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        private static AppConfiguration _configSource;
        private static readonly Dictionary<string, IAssetServer> _assetServersByName = new(StringComparer.OrdinalIgnoreCase);
        private static RDBMap _rdbMap;

        private static TileGenerator _tileGenerator;
        private static TextureCache _textures;
        private static ProcessedRegionStore _processedStore;
        private static readonly CancellationTokenSource _renderStop = new();
        private static RestApi.RestAPI _api;
        private static FileStream _instanceLease;
        private static Sprites.SpriteHost _sprites;

        private static TileImageWriter _tileWriter;
        private static OceanRingOutput _oceanRing;
        // The 3D tileset (ADR 0058); null when [Tiles3D] Enabled is false.
        private static RegionTilesetOutput _tileset;
        private static Reuse.RegionUpdater _regions;
        private static MapUpdateCoordinator _updates;
        private static EnvironmentRenderScheduler _environmentRenders;
        // The one resolved [Environment] Enabled (ADR 0048): the renderer and the scheduler read it, only this process resolves it.
        private static EnvironmentSwitch _environment;

        public static async Task<int> Main(string[] args) {
            // Standalone probe: no config, DB, rendering, output lease or logging initialization.
            if (args.Length is 1 or 2 && args[0] == "--health-check")
                return await ContainerHealthCheck.RunAsync(args.Length == 2 ? args[1] :
                    Environment.GetEnvironmentVariable("ANAX_HEALTHCHECK_URL") ?? "http://127.0.0.1:8080/health/ready").ConfigureAwait(false);
            ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; _renderStop.Cancel(); };
            Console.CancelKeyPress += cancel;
            using var sigterm = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; _renderStop.Cancel(); });
            using var sigint = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGINT, context => { context.Cancel = true; _renderStop.Cancel(); });
            try { return await RunAsync(args).ConfigureAwait(false); }
            catch (OperationCanceledException) when (_renderStop.IsCancellationRequested) { return 130; }
            catch (ConfigurationException error) { Console.Error.WriteLine(error.Message); return 2; }
            catch (Exception error) { Console.Error.WriteLine($"Application failed ({error.GetType().Name}); existing complete tiles are retained."); LOG.Error("Map generation failed; existing complete tiles are retained.", error); return 1; }
            finally {
                _renderStop.Cancel();
                try { await StopUpdatesAsync().ConfigureAwait(false); }
                finally {
                    try { if (_textures != null) await _textures.DisposeAsync().ConfigureAwait(false); }
                    finally {
                        try {
                            _tileGenerator?.Dispose();
                            foreach (var server in _assetServersByName.Values) server.Dispose();
                            _assetServersByName.Clear();
                        } finally {
                            _processedStore?.Dispose();
                            _instanceLease?.Dispose(); log4net.LogManager.Shutdown();
                        }
                        Console.CancelKeyPress -= cancel;
                    }
                }
                // Legacy WHIP transport reads can outlive cancellation; SkipWrite removes their write authority.
            }
        }

        // Close admission and drain accepted updates, then drain delayed environment renders (ADR 0037, ADR 0018).
        // Both must finish before the renderer, caches and output lease are released.
        private static async Task StopUpdatesAsync() {
            try { if (_sprites != null) await _sprites.DisposeAsync().ConfigureAwait(false); }
            finally {
                try { if (_api != null) await _api.DisposeAsync().ConfigureAwait(false); }
                finally { if (_environmentRenders != null) await _environmentRenders.DisposeAsync().ConfigureAwait(false); }
            }
        }

        private static async Task<int> RunAsync(string[] args) {
            if (args is ["--sprite-demo"]) {
                int pixels = int.Parse(Environment.GetEnvironmentVariable("ANAX_DEMO_TILE_PIXELS") ?? "256",
                    System.Globalization.CultureInfo.InvariantCulture);
                // Simulator-free demonstration: no asset source, so only parametric prims with the built-in blank texture are drawn.
                var renderer = new OBBRenderer(new AppConfiguration(), null);
                // The sample tiles are not Anax renders, so the demonstration lights sprites with the default environment's sun (ADR 0057).
                _sprites = await Sprites.SpriteHost.StartAsync(pixels, renderer, (_, _, _) => Task.FromResult(Eep.EnvironmentFrame.Default), null,
                    _renderStop.Token);
                await Task.Delay(Timeout.Infinite, _renderStop.Token);
            }
            if (args.Length == 4 && args[0] == "--convert-ini" && args[2] == "--output") {
                ConfigurationLoader.ConvertIni(args[1], args[3], notice: Console.Error.WriteLine);
                Console.WriteLine("INI conversion completed; review the TOML before use.");
                return 0;
            }
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var configSource = ConfigurationLoader.Load(args, notice: Console.Error.WriteLine);
            _configSource = configSource;
            try { ConfigurationValidation.Validate(configSource); }
            catch (NotSupportedException error) { throw new ConfigurationException(error.Message); }
            string logPath = string.IsNullOrWhiteSpace(configSource.Startup.LogConfig)
                ? Path.Combine(AppContext.BaseDirectory, "log4net.config") : Path.GetFullPath(configSource.Startup.LogConfig);
            if (!File.Exists(logPath)) throw new ConfigurationException("Log configuration does not exist; use --log-config PATH.");
            log4net.GlobalContext.Properties["AnaximanderWorkingDirectory"] = Environment.CurrentDirectory;
            XmlConfigurator.Configure(new FileInfo(logPath));
            LOG.Info($"Anaximander2 {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
            var startupConfig = configSource.Startup;
            var configRead = configSource.AssetsRead;

            var serverMode = startupConfig.ServerMode;
            if (serverMode) {
                _api = new RestApi.RestAPI(ReadServerOptions(configSource), new RestApi.Handlers {
                    GetMapRules = (id, ct) => Task.FromResult(MapRulesDelegate(id)),
                    UpdateRegion = UpdateRegionAsync
                });
            }
            // Batch runs too (ADR 0100): what is kept is only right while nobody else writes to the folder.
            try { _instanceLease = AcquireOutputLease(configSource); }
            catch (IOException) {
                LOG.Error("Cannot acquire an exclusive lease on the map output directory.");
                Console.Error.WriteLine("Another Anaximander is using the map output directory; nothing was drawn.");
                return 2;
            }
            if (serverMode) {
                await _api.StartAsync(_renderStop.Token, ready: false).ConfigureAwait(false);
            }

            LOG.Info($"Configured for max degree of parallelism of {startupConfig.MaxParallelism}");
            // ADR 0085: the same bound limits the rows of one render's passes and the 3D ancestors composed at once.
            RenderParallelism.Configure(startupConfig.MaxParallelism);
            // ADR 0091: with a cell size asked for, renders and bakes wait for memory at one gate instead of keeping to fixed budgets.
            var detail = DetailCell.Of(configSource);
            LOG.Info(detail.Describe());
            bool unlimited = detail.IsExact;
            var memory = unlimited ? new MemoryGate(info: message => LOG.Info(message), warn: message => LOG.Warn(message)) : null;

            _processedStore = ProcessedRegionStore.TryOpen(configSource.Folders.ProcessedDataPath, message => LOG.Warn(message));

            var serversRead = GetServers(configSource);
            var chattelConfigRead = new ChattelConfiguration(string.IsNullOrWhiteSpace(configRead.DatabaseFolderPath) ? null : Path.GetFullPath(configRead.DatabaseFolderPath), serversRead) { ReadGroupTimeout = TimeSpan.FromSeconds(configRead.ReadGroupTimeoutSeconds) };
            var readerLocalStorage = new AssetStorageSimpleFolderTree(chattelConfigRead);

            var chattelReader = new ChattelReader(chattelConfigRead, readerLocalStorage); // TODO: add purge flag to CLI
            _textures = new TextureCache(chattelReader, readerLocalStorage,
                configRead.DecodedColorCacheEntries,
                TimeSpan.FromSeconds(configRead.ReadTimeoutSeconds),
                configRead.MaxConcurrentTextureDecodes) { MeshLimits = unlimited ? Geometry.MeshLimits.Unlimited : Geometry.MeshLimits.Default };

            watch.Stop();
            LOG.Info($"Read configuration in {watch.ElapsedMilliseconds} ms.");
            watch.Restart();

            // Load the RDB map
            try {
                _rdbMap = new RDBMap(configSource, _renderStop.Token);
            }
            catch (DatabaseException e) {
                LOG.Error($"Unable to continue without database connection. Aborting.", e);

                return 1;
            }

            // A member with no known position (offline and never drawn, no by_uuid file) is skipped, not a reason to stop (ADR 0061): one warning
            // names it, every other region is drawn, and every removal stays withheld while it exists.
            var unlocated = _rdbMap.GetUnlocatedRegionIds();
            if (unlocated.Count > 0) LOG.Warn(MapUpdateCoordinator.UnlocatedWarning(unlocated, _rdbMap.GetRegionCount()));
            watch.Stop();
            LOG.Info($"Loaded region DB in {watch.ElapsedMilliseconds} ms for a total of {_rdbMap.GetRegionCount()} regions, resulting in an average of {(float)watch.ElapsedMilliseconds / Math.Max(1, _rdbMap.GetRegionCount())} ms / region.");
            watch.Restart();

            {
                // Decide [Environment] Enabled once, from the region databases just discovered, before anything renders. An explicit
                // true or false is only logged. A database that cannot be asked leaves auto false for now and is asked again at the
                // next membership refresh in server mode (MapUpdateCoordinator); a batch run resolves once.
                var schemaProbe = new EnvironmentSchema(configSource.Database.CommandTimeoutSeconds);
                _environment = new EnvironmentSwitch(configSource.Environment.Enabled,
                    ct => _rdbMap.ProbeEnvironmentSchemaAsync(schemaProbe, ct), message => LOG.Info(message), message => LOG.Warn(message));
                await _environment.ResolveAsync(_renderStop.Token).ConfigureAwait(false);
                // ADR 0049: with environments on, the classic water keys (ocean/beach colours, ocean and water overlays) do not apply.
                if (TileGenerator.ClassicWaterKeysIgnoredMessage(configSource.MapTileInfo, _environment.Enabled) is string ignoredWaterKeys)
                    LOG.Info(ignoredWaterKeys);

                LOG.Debug("Initializing writer and generator.");
                _tileWriter = new TileImageWriter(configSource);
                _tileGenerator = new TileGenerator(configSource, _textures, _environment);
                _tileGenerator.RegionRenderer.Memory = memory;
                // ADR 0051: the ocean ring's files and manifest, read before the renders (an offline region must not take a ring tile for its own).
                _oceanRing = new OceanRingOutput(_tileWriter, (tile, near, ct) => _tileGenerator.RenderRingTileAsync(tile, near, ct),
                    ct => _tileGenerator.RingKeyAsync(ct), configSource.MapTileInfo.PixelScale, startupConfig.MaxParallelism);
                // ADR 0058: the 3D tileset's folder and published index, read before the renders stage their region tiles.
                Eep.LookSalt lookSalt = null;
                Tiles3D.Structures.RegionStructureBaker structures = null;
                if (configSource.Tiles3D.Enabled) {
                    // ADR 0069: the secret salt of the look values' jitter: the random one beside the processed store (ADR 0025) when there is a store,
                    // else derived from the private database connection strings. Only this process holds it; it is never logged or published.
                    lookSalt = Eep.LookSalt.Resolve(_processedStore?.PrivateFolder, message => LOG.Warn(message),
                        configSource.Database.MasterDatabaseConnectionString, configSource.Database.RDBConnectionStringPartial);
                    // ADR 0060: parent structure bakes run under the same render deadline as region bakes.
                    _tileset = new RegionTilesetOutput(configSource.Folders.MapTilePath, configSource.TileZooming.HighestZoomLevel, configSource.MapTileInfo.PixelScale,
                        TimeSpan.FromHours(configSource.Tiles3D.RetainHours)) {
                        StructureDeadline = unlimited ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(configSource.MapTileInfo.RenderTimeoutSeconds),
                        ParentLimits = unlimited ? Tiles3D.Structures.StructureLimits.Unlimited : Tiles3D.Structures.StructureLimits.Production,
                        Detail = detail, Memory = memory, Textures = Tiles3D.BasisTextures.Shared,
                        // The look file's void look is the grid's default (ADR 0066), as most recently resolved by a render.
                        GridDefault = () => _tileGenerator.RegionRenderer.CurrentDefaultFrame,
                        LookSalt = lookSalt,
                        // ADR 0070: the 3D ocean shows the 2D ocean ring and far tile, with environments enabled.
                        Ocean = () => _environment.Enabled ? _oceanRing.ThreeDInput() : null,
                    };
                    // ADR 0060: the region's structures, baked from the tile renderer's own per-prim path under the render deadline.
                    structures = new Tiles3D.Structures.RegionStructureBaker(_tileGenerator.RegionRenderer, _processedStore,
                        TimeSpan.FromSeconds(configSource.MapTileInfo.RenderTimeoutSeconds)) { LookSalt = lookSalt, PlantPixelScale = configSource.MapTileInfo.PixelScale, Memory = memory,
                            Textures = Tiles3D.BasisTextures.Shared != null };
                }

                bool full = startupConfig.Update.Equals("full", StringComparison.OrdinalIgnoreCase);
                var records = new Reuse.ReuseRecords(configSource.Folders.MapTilePath, message => LOG.Warn(message),
                    configSource.Database.MasterDatabaseConnectionString, configSource.Database.RDBConnectionStringPartial);
                _regions = new Reuse.RegionUpdater(configSource, _rdbMap, _tileWriter, _tileGenerator, _textures, _processedStore, () => _environment.Enabled, _oceanRing,
                    _tileset, structures, records, lookSalt);

                await new Reuse.MapPass(configSource, _rdbMap, _tileWriter, _tileGenerator, _oceanRing, _tileset, _regions, () => _environment.Enabled, CleanupRecords)
                    .RunAsync(full, _renderStop.Token).ConfigureAwait(false);
                _updates = new MapUpdateCoordinator(configSource, _rdbMap, _tileWriter, _regions.UpdateAsync, CleanupRecords, _environment.ResolveAsync,
                    _environment, async (enabled, ct) => {
                        // The resolved value flipped since the void ocean was drawn (ADR 0049): redraw the ocean tile with it.
                        LOG.Info($"[Environment] Enabled is now {(enabled ? "true" : "false")}: redrawing the ocean tile and every zoom tile.");
                        if (TileGenerator.ClassicWaterKeysIgnoredMessage(configSource.MapTileInfo, enabled) is string ignored) LOG.Info(ignored);
                        using var ocean = await _tileGenerator.GenerateOceanTileAsync(enabled, ct).ConfigureAwait(false);
                        _tileWriter.WriteOceanTile(ocean.Bitmap, ct, fastPng: enabled);
                    }, ct => _tileGenerator.VoidOceanColorAsync(ct), _oceanRing, ct => _tileGenerator.GenerateOceanTileAsync(true, ct), _tileset,
                    rendersDone: () => _tileGenerator.RegionRenderer.SummarizeWaterFallbacks(),
                    beginUpdate: _regions.BeginRun, beginOutput: _regions.BeginOutput, committed: _regions.Commit);
                _environmentRenders = new EnvironmentRenderScheduler(
                    TimeSpan.FromSeconds(configSource.Server.EnvironmentRenderDelaySeconds), () => _environment.Enabled,
                    _updates.IsKnown, _updates.UpdateAsync, _renderStop.Token);

                watch.Stop();
                LOG.Info($"Brought the map up to date in {watch.ElapsedMilliseconds} ms.");
            }

            if (serverMode) {
                if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANAX_DEMO_SPRITE_SNAPSHOT_URL"))) {
                    // Sprites use the tile renderer and the environment that lit the region's tile (ADR 0056, ADR 0057).
                    var spriteRenderer = _tileGenerator.RegionRenderer;
                    _sprites = await Sprites.SpriteHost.StartAsync(configSource.MapTileInfo.PixelScale, spriteRenderer,
                        (x, y, ct) => _rdbMap.GetRegionByLocation((int)x, (int)y) is { } region
                            ? spriteRenderer.ResolveEnvironmentAsync(region, ct) : Task.FromResult<Eep.EnvironmentFrame>(null),
                        () => _api.PendingUpdates > 0 || _updates.HasTileWork, _renderStop.Token);
                }
                _api.MarkReady();
                LOG.Info($"Notification API listening on {_api.BoundUri}; advertised URI {_api.AdvertisedUri}");
                using var hostStop = _api.ApplicationStopping.Register(() => _renderStop.Cancel());
                await Task.Delay(Timeout.Infinite, _renderStop.Token).ConfigureAwait(false);
            }
            return 0;
        }

        internal static FileStream AcquireOutputLease(AppConfiguration config) {
            string folder = config.Folders.MapTilePath;
            Directory.CreateDirectory(folder);
            // Retain the empty lock file on release; unlinking would permit two inode owners.
            return new FileStream(Path.Combine(folder, ".anaximander.server.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }

        internal static RestApi.HostOptions ReadServerOptions(AppConfiguration config) {
            var s = config.Server;
            return new RestApi.HostOptions {
                Domain = s.Domain, ListenAddress = string.IsNullOrWhiteSpace(s.ListenAddress) ? null : s.ListenAddress,
                Port = s.Port, UseSsl = s.UseSSL, CertificatePath = s.CertificatePath, CertificatePassword = s.CertificatePassword,
                AdvertisedBaseUri = string.IsNullOrWhiteSpace(s.AdvertisedBaseUri) ? null : new Uri(s.AdvertisedBaseUri, UriKind.Absolute),
                ApiKeys = s.APIKeys.Split(',').Select(k => k.Trim()).Where(k => k.Length > 0).ToArray(),
                UpdateQueueCapacity = s.UpdateQueueCapacity, MaxRequestBodyBytes = s.MaxRequestBodyBytes
            };
        }

        private static RestApi.RulesModel MapRulesDelegate(Guid uuid = new Guid()) => BuildMapRules(_api.AdvertisedUri);

        internal static RestApi.RulesModel BuildMapRules(Uri pushNotifyUri) {
            var rules = new RestApi.RulesModel {
                Info = new RestApi.GeneralRulesModel {
                    PushNotifyUri = pushNotifyUri,
                    PushNotifyEvents = new List<RestApi.PushNotifyOn> {
                        RestApi.PushNotifyOn.ValidatedPrimDBUpdate,
                        RestApi.PushNotifyOn.TerrainUpdate,
                        RestApi.PushNotifyOn.EnvironmentUpdate,
                    },
                },
            };

            // TODO: hook up the filters.  Takes config entries.

            return rules;
        }

        // An Environment-only notification returns once it is scheduled; anything else returns after its render (ADR 0037).
        private static async Task UpdateRegionAsync(Guid id, RestApi.ChangeInfo changes, CancellationToken ct) {
            // An Environment notification from a grid not yet recognized as EEP (auto, schema absent or unreachable at the last look) is itself
            // a reason to look again before the scheduler decides that nothing can change (ADR 0048).
            if (!_environment.Enabled && changes.Changes.Contains(RestApi.ChangeCategory.Environment)) await _environment.ResolveAsync(ct).ConfigureAwait(false);
            if (changes.Force) await _environmentRenders.RenderNowAsync(id, (region, token) => _updates.UpdateAsync(region, force: true, token), ct).ConfigureAwait(false);
            else await _environmentRenders.NotifyAsync(id, changes.Changes, ct).ConfigureAwait(false);
        }

        // The private data of regions that left: their change records and their processed data.
        private static void CleanupRecords(CancellationToken ct) {
            using var authoritative = _rdbMap.AcquireCleanupLease();
            var members = _rdbMap.GetRegionUUIDs().ToHashSet();
            _regions.RemoveStale(MapUpdateCoordinator.RegionPositions(members.Select(id => _rdbMap.GetRegionByUUID(id)?.Location)), ct);
            _processedStore?.RemoveExcept(members, ct);
        }

        private static IEnumerable<IEnumerable<IAssetServer>> GetServers(AppConfiguration config) {
            foreach (var group in config.AssetsRead.GetServerGroups()) {
                var servers = new List<IAssetServer>();
                foreach (string item in group) {
                    string name = item.Trim();
                    var source = config.Upstreams[name];
                    if (!_assetServersByName.TryGetValue(name, out var server)) {
                        server = new AssetServerWHIP(name, source.Host, source.Port, source.Password);
                        _assetServersByName.Add(name, server);
                    }
                    servers.Add(server);
                }
                yield return servers;
            }
        }
    }
}
