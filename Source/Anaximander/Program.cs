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
using System.Drawing;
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
        private static Tiles3D.Structures.RegionStructureBaker _structures;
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
                try { _instanceLease = AcquireOutputLease(configSource); }
                catch (IOException) { LOG.Error("Cannot acquire an exclusive lease on the map output directory."); return 2; }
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
                if (configSource.Tiles3D.Enabled) {
                    // ADR 0069: the secret salt of the look values' jitter: the random one beside the processed store (ADR 0025) when there is a store,
                    // else derived from the private database connection strings. Only this process holds it; it is never logged or published.
                    var lookSalt = Eep.LookSalt.Resolve(_processedStore?.PrivateFolder, message => LOG.Warn(message),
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
                    _structures = new Tiles3D.Structures.RegionStructureBaker(_tileGenerator.RegionRenderer, _processedStore,
                        TimeSpan.FromSeconds(configSource.MapTileInfo.RenderTimeoutSeconds)) { LookSalt = lookSalt, PlantPixelScale = configSource.MapTileInfo.PixelScale, Memory = memory,
                            Textures = Tiles3D.BasisTextures.Shared != null };
                }

                LOG.Debug("Writing ocean tile.");
                // Generate & replace ocean tile
                using (var ocean_tile = await _tileGenerator.GenerateOceanTileAsync(_renderStop.Token).ConfigureAwait(false)) {
                    _tileWriter.WriteOceanTile(ocean_tile.Bitmap, _renderStop.Token, fastPng: _environment.Enabled);
                }

                LOG.Debug("Generating a full batch of region tiles.");
                // Generate region tiles - all existing are nearly guaranteed to be out of date.
                var options = new ParallelOptions { MaxDegreeOfParallelism = startupConfig.MaxParallelism, CancellationToken = _renderStop.Token }; // -1 means full parallel.  1 means non-parallel.
                await Parallel.ForEachAsync(_rdbMap.GetRegionUUIDs(), options,
                    async (regionId, ct) => await UpdateRegionTileAsync(regionId, ct).ConfigureAwait(false)).ConfigureAwait(false);

                watch.Stop();
                LOG.Info($"Created full res map tiles in {watch.ElapsedMilliseconds} ms all regions with known locations, resulting in an average of {(float)watch.ElapsedMilliseconds / Math.Max(1, _rdbMap.GetRegionCount())} ms / region.");
                watch.Restart();

                // Generate zoom level tiles.
                // Just quickly build the tile tree so that lookups of the super tiles can be done.

                bool zoomEnabled = _environment.Enabled;
                // The ocean ring (ADR 0051): with environments enabled, the empty positions next to a region; the whole ring at startup.
                var regionPositions = _rdbMap.GetRegionUUIDs().Select(id => _rdbMap.GetRegionByUUID(id)?.Location).Where(l => l.HasValue)
                    .Select(l => ((int)l.Value.X, (int)l.Value.Y)).ToHashSet();
                var ring = await _oceanRing.UpdateAsync(zoomEnabled, regionPositions, _renderStop.Token, cleanup: unlocated.Count == 0).ConfigureAwait(false);
                watch.Stop();
                LOG.Info($"Ocean ring: {ring.Ring.Count} position(s), {ring.Drawn} tile(s) drawn, {ring.Changed.Count} written or removed, in {watch.ElapsedMilliseconds} ms.");
                watch.Restart();
                SkiaSharp.SKColor? zoomOcean = zoomEnabled ? await _tileGenerator.VoidOceanColorAsync(_renderStop.Token).ConfigureAwait(false) : null;
                using var farOcean = zoomEnabled ? await _tileGenerator.GenerateOceanTileAsync(true, _renderStop.Token).ConfigureAwait(false) : null;
                _tileGenerator.RegionRenderer.SummarizeWaterFallbacks(); // The startup batch: which regions, if any, lost their wavelets.
                using var superGen = new SuperTileGenerator(configSource, _rdbMap, zoomEnabled, zoomOcean, farOcean?.Bitmap, ring.Live);

                superGen.PreloadTileTrees(_rdbMap.GetRegionUUIDs(), rebuildAll: true);

                watch.Stop();
                LOG.Info($"Preloaded tile tree in {watch.ElapsedMilliseconds} ms.");
                watch.Restart();

                // Keep the live set before generation disposes the temporary tree.
                var liveNodes = superGen.AllNodesById.ToArray();
                superGen.GeneratePreloadedTree(_renderStop.Token);
                CleanupTiles(liveNodes, ring.Ring);
                if (_tileset != null) {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    // Every 3D ancestor is recomposed at startup, as the 2D zoom tree is; unchanged content keeps its name and file.
                    // A failure is a warning, not a failed startup; the first update retries it, as a full rebuild.
                    var tiles = _tileset.CommitOrDefer(regionPositions, _rdbMap.CanAuthorizeCleanup, rebuildAll: true, _rdbMap.AcquireCleanupLease, _renderStop.Token);
                    if (!tiles.Failed) LOG.Info(tiles.Skipped ? "3D tiles skipped." : $"3D tiles: {tiles.Nodes} node(s), {tiles.Written} region tile(s) written, " +
                        $"{tiles.Composed} ancestor(s) composed, {tiles.Removed} superseded file(s) removed, {tiles.Retained} kept for {configSource.Tiles3D.RetainHours} h, " +
                        $"in {clock.ElapsedMilliseconds} ms.");
                }
                _updates = new MapUpdateCoordinator(configSource, _rdbMap, _tileWriter, UpdateRegionTileAsync, CleanupProcessedData, _environment.ResolveAsync,
                    _environment, async (enabled, ct) => {
                        // The resolved value flipped since the void ocean was drawn (ADR 0049): redraw the ocean tile with it.
                        LOG.Info($"[Environment] Enabled is now {(enabled ? "true" : "false")}: redrawing the ocean tile and every zoom tile.");
                        if (TileGenerator.ClassicWaterKeysIgnoredMessage(configSource.MapTileInfo, enabled) is string ignored) LOG.Info(ignored);
                        using var ocean = await _tileGenerator.GenerateOceanTileAsync(enabled, ct).ConfigureAwait(false);
                        _tileWriter.WriteOceanTile(ocean.Bitmap, ct, fastPng: enabled);
                    }, ct => _tileGenerator.VoidOceanColorAsync(ct), _oceanRing, ct => _tileGenerator.GenerateOceanTileAsync(true, ct), _tileset,
                    rendersDone: () => _tileGenerator.RegionRenderer.SummarizeWaterFallbacks());
                _environmentRenders = new EnvironmentRenderScheduler(
                    TimeSpan.FromSeconds(configSource.Server.EnvironmentRenderDelaySeconds), () => _environment.Enabled,
                    _updates.IsKnown, _updates.UpdateAsync, _renderStop.Token);

                watch.Stop();
                LOG.Info($"Created all super tiles and cleaned owned stale output in {watch.ElapsedMilliseconds} ms.");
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
            await _environmentRenders.NotifyAsync(id, changes.Changes, ct).ConfigureAwait(false);
        }

        private static void CleanupTiles(IEnumerable<string> nodes, IReadOnlySet<(int X, int Y)> ring) {
            if (!_rdbMap.CanAuthorizeCleanup) {
                // Members of unknown position were named in the startup warning (ADR 0061).
                if (_rdbMap.GetUnlocatedRegionIds().Count == 0) LOG.Warn("Tile cleanup withheld: the database snapshot is incomplete.");
                return;
            }
            _tileWriter.RemoveDeadTiles(_rdbMap, nodes, _renderStop.Token, ring);
            CleanupProcessedData(_renderStop.Token);
        }

        private static void CleanupProcessedData(CancellationToken ct) {
            if (_processedStore == null) return;
            using var authoritative = _rdbMap.AcquireCleanupLease();
            _processedStore.RemoveExcept(_rdbMap.GetRegionUUIDs().ToHashSet(), ct);
        }

        private static async Task UpdateRegionTileAsync(Guid regionId, CancellationToken ct) {
            ct.ThrowIfCancellationRequested();
            var region = _rdbMap.GetRegionByUUID(regionId);
            if (region?.Location == null) return; // Unknown position (ADR 0061): skipped; membership is retained and cleanup withheld.
            // ADR 0085: the regions rendering at once share the bound; the last ones split their passes over every core.
            using var share = RenderParallelism.Share();
            var defaults = _configSource.DefaultTiles;
            bool online = region.IsListedAsOnline();
            string mode = online ? defaults.CrashedRegion : defaults.OfflineRegion;
            if (online && (mode.Equals("ignore", StringComparison.OrdinalIgnoreCase) || await region.IsCurrentlyAccessibleAsync(ct))) {
                // The processed-data scope covers the 2D render only; it ends before the 3D stage so the bake neither retains values for a
                // commit that already ran nor keeps the loaded scope while it waits for a bake slot (ADR 0060).
                using (var processed = _textures.BeginRegion(_processedStore, regionId, ct)) {
                    using var tile = await _tileGenerator.RenderRegionTileAsync(region, ct).ConfigureAwait(false);
                    _tileWriter.WriteTile((int)region.Location.Value.X, (int)region.Location.Value.Y, 1, regionId, tile.Bitmap, ct);
                    processed.Commit(ct);
                }
                // ADR 0058: the region's 3D tile; written now, published when the update commits. Isolated from the 2D update: a failure other
                // than cancellation is a warning and keeps the published 3D tile; nothing is drawn when the 3D folder or index belongs to the operator.
                // ADR 0060, 0063: the structures and the drape with their traced shadows are one bake, reused whole when its inputs are unchanged;
                // structures are clipped only along edges with a member region (online, or offline with a known position).
                if (_tileset != null) {
                    int rx = (int)region.Location.Value.X, ry = (int)region.Location.Value.Y;
                    int neighbours = Tiles3D.Structures.StructureBake.NeighbourMask((dx, dy) => _rdbMap.GetRegionByLocation(rx + dx, ry + dy) != null);
                    await _tileset.StageRegionAsync(rx, ry, regionId.ToString(), async token => {
                        var bake = await _structures.BakeRegionAsync(region, rx, ry, neighbours, _tileset.IsPublishedStructure, _tileset.IsPublishedTerrain, token,
                            _tileset.IsPublishedPlants, () => _tileset.HasStructures(rx, ry)).ConfigureAwait(false);
                        return (bake.Drape, bake.Terrain, bake.Structure, bake.Environment);
                    }, ct).ConfigureAwait(false);
                }
                return;
            }
            int x = (int)region.Location.Value.X, y = (int)region.Location.Value.Y;
            if (mode.Equals("image", StringComparison.OrdinalIgnoreCase))
                _tileWriter.WriteTile(x, y, 1, regionId, online ? defaults.CrashedRegionImage : defaults.OfflineRegionImage, ct);
            else if (mode.Equals("color", StringComparison.OrdinalIgnoreCase)) {
                var color = online ? Color.FromArgb(defaults.CrashedRegionRed, defaults.CrashedRegionGreen, defaults.CrashedRegionBlue)
                    : Color.FromArgb(defaults.OfflineRegionRed, defaults.OfflineRegionGreen, defaults.OfflineRegionBlue);
                using var tile = _tileGenerator.GenerateConstantColorTile(color);
                _tileWriter.WriteTile(x, y, 1, regionId, tile.Bitmap, ct);
            } else if (_tileWriter.GetTileModDate(x, y, 1) == null || _oceanRing.IsOwnedTile(x, y)) {
                // No previous image exists for this offline member (an ocean ring tile of ours is not one, ADR 0051): keep its coordinate with an
                // ocean placeholder.
                bool enabled = _environment.Enabled;
                using var tile = await _tileGenerator.GenerateOceanTileAsync(enabled, ct).ConfigureAwait(false);
                _tileWriter.WriteTile(x, y, 1, regionId, tile.Bitmap, ct, fastPng: enabled);
            }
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
