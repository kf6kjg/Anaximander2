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
using Nini.Config;

namespace Anaximander {
	class Application {
		private static readonly log4net.ILog LOG = log4net.LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

		private static readonly string EXECUTABLE_DIRECTORY = AppContext.BaseDirectory;

		private static readonly string DEFAULT_INI_FILE = "Anaximander.ini";

		private static readonly string COMPILED_BY = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;

		private static readonly string DEFAULT_DB_FOLDER_PATH = "localStorage";

		private static IConfigSource _configSource;

		private static readonly Dictionary<string, IAssetServer> _assetServersByName = new Dictionary<string, IAssetServer>();

		private static RDBMap _rdbMap;

		private static TileGenerator _tileGenerator;
		private static TextureCache _textures;
		private static readonly CancellationTokenSource _renderStop = new();
		private static RestApi.RestAPI _api;
		private static FileStream _instanceLease;

		private static TileImageWriter _tileWriter;

		public static async Task<int> Main(string[] args) {
			ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; _renderStop.Cancel(); };
			Console.CancelKeyPress += cancel;
			try { return await RunAsync(args).ConfigureAwait(false); }
			catch (OperationCanceledException) when (_renderStop.IsCancellationRequested) { return 130; }
			catch (Exception error) { LOG.Error("Map generation failed; existing complete tiles are retained.", error); return 1; }
			finally {
				_renderStop.Cancel();
				try { if (_api != null) await _api.DisposeAsync().ConfigureAwait(false); }
				finally {
					try { if (_textures != null) await _textures.DisposeAsync().ConfigureAwait(false); }
					finally {
						_tileGenerator?.Dispose(); _instanceLease?.Dispose();
						Console.CancelKeyPress -= cancel;
					}
				}
				// Legacy WHIP transport reads can outlive cancellation; SkipWrite removes their write authority.
			}
		}

		private static async Task<int> RunAsync(string[] args) {
			// First line, hook the appdomain to the crash reporter
#pragma warning disable RECS0164 // Explicit delegate creation expression is redundant
			// Analysis disable once RedundantDelegateCreation // The "new" is required.
			AppDomain.CurrentDomain.UnhandledException += new UnhandledExceptionEventHandler(CurrentDomain_UnhandledException);
#pragma warning restore RECS0164 // Explicit delegate creation expression is redundant

			var watch = System.Diagnostics.Stopwatch.StartNew();

			// Add the arguments supplied when running the application to the configuration
			var configSource = new ArgvConfigSource(args);
			_configSource = configSource;

			// Commandline switches
			configSource.AddSwitch("Startup", "inifile");
			configSource.AddSwitch("Startup", "logconfig");
			configSource.AddSwitch("Startup", "MaxParallelism", "p");
			configSource.AddSwitch("Startup", "ServerMode");

			var startupConfig = _configSource.Configs["Startup"];

			// TODO: var pidFileManager = new PIDFileManager(startupConfig.GetString("pidfile", string.Empty));

			// Configure Log4Net
			{
				var logConfigFile = startupConfig.GetString("logconfig", string.Empty);
				if (string.IsNullOrEmpty(logConfigFile)) {
					XmlConfigurator.Configure();
					LogBootMessage();
					LOG.Info("Configured log4net using ./Anaximander.exe.config as the default.");
				}
				else {
					XmlConfigurator.Configure(new FileInfo(logConfigFile));
					LogBootMessage();
					LOG.Info($"Configured log4net using \"{logConfigFile}\" as configuration file.");
				}
			}

			// Configure nIni aliases and localles
			Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("en-US", true);

			configSource.Alias.AddAlias("On", true);
			configSource.Alias.AddAlias("Off", false);
			configSource.Alias.AddAlias("True", true);
			configSource.Alias.AddAlias("False", false);
			configSource.Alias.AddAlias("Yes", true);
			configSource.Alias.AddAlias("No", false);

			// Read in the ini file
			ReadConfigurationFromINI(configSource);

			var configRead = configSource.Configs["AssetsRead"];
			var serversRead = GetServers(configSource, configRead, _assetServersByName);
			var chattelConfigRead = GetConfig(configRead, serversRead);

			var serverMode = startupConfig.GetBoolean("ServerMode", Constants.KeepRunningDefault);
			if (serverMode) {
				_api = new RestApi.RestAPI(ReadServerOptions(configSource), new RestApi.Handlers {
					GetMapRules = (id, ct) => Task.FromResult(MapRulesDelegate(id)),
					UpdateRegion = UpdateRegionAsync
				});
				try { _instanceLease = AcquireOutputLease(configSource); }
				catch (IOException) { LOG.Error("Cannot acquire an exclusive lease on the map output directory."); return 2; }
			}

			LOG.Info($"Configured for max degree of parallelism of {startupConfig.GetInt("MaxParallelism", Constants.MaxDegreeParallism)}");

			var readerLocalStorage = new AssetStorageSimpleFolderTree(chattelConfigRead);

			var chattelReader = new ChattelReader(chattelConfigRead, readerLocalStorage); // TODO: add purge flag to CLI
			_textures = new TextureCache(chattelReader, readerLocalStorage,
				configRead?.GetInt("DecodedColorCacheEntries", 4096) ?? 4096,
				TimeSpan.FromSeconds(configRead?.GetInt("ReadTimeoutSeconds", 60) ?? 60),
				configRead?.GetInt("MaxConcurrentTextureDecodes", 4) ?? 4);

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

			watch.Stop();
			LOG.Info($"Loaded region DB in {watch.ElapsedMilliseconds} ms for a total of {_rdbMap.GetRegionCount()} regions, resulting in an average of {(float)watch.ElapsedMilliseconds / _rdbMap.GetRegionCount()} ms / region.");
			watch.Restart();

			{
				LOG.Debug("Initializing writer and generator.");
				_tileWriter = new TileImageWriter(configSource);
				_tileGenerator = new TileGenerator(configSource, _textures);

				LOG.Debug("Writing ocean tile.");
				// Generate & replace ocean tile
				using (var ocean_tile = _tileGenerator.GenerateOceanTile()) {
					_tileWriter.WriteOceanTile(ocean_tile.Bitmap, _renderStop.Token);
				}

				LOG.Debug("Generating a full batch of region tiles.");
				// Generate region tiles - all existing are nearly guaranteed to be out of date.
				var options = new ParallelOptions { MaxDegreeOfParallelism = startupConfig.GetInt("MaxParallelism", Constants.MaxDegreeParallism), CancellationToken = _renderStop.Token }; // -1 means full parallel.  1 means non-parallel.
				await Parallel.ForEachAsync(_rdbMap.GetRegionUUIDs(), options,
					async (regionId, ct) => await UpdateRegionTileAsync(regionId, ct).ConfigureAwait(false)).ConfigureAwait(false);

				watch.Stop();
				LOG.Info($"Created full res map tiles in {watch.ElapsedMilliseconds} ms all regions with known locations, resulting in an average of {(float)watch.ElapsedMilliseconds / _rdbMap.GetRegionCount()} ms / region.");
				watch.Restart();


				// Generate zoom level tiles.
				// Just quickly build the tile tree so that lookups of the super tiles can be done.

				using var superGen = new SuperTileGenerator(configSource, _rdbMap);

				superGen.PreloadTileTrees(_rdbMap.GetRegionUUIDs());

				watch.Stop();
				LOG.Info($"Preloaded tile tree in {watch.ElapsedMilliseconds} ms.");
				watch.Restart();


				// Remove all tiles that do not have a corresponding entry in the map.
				CleanupTiles(superGen.AllNodesById);

				watch.Stop();
				LOG.Info($"Removed all old tiles in {watch.ElapsedMilliseconds} ms.");
				watch.Restart();


				// Actually generate the zoom level tiles.
				superGen.GeneratePreloadedTree(_renderStop.Token);

				watch.Stop();
				LOG.Info($"Created all super tiles in {watch.ElapsedMilliseconds} ms.");
			}

			if (serverMode) {
				await _api.StartAsync(_renderStop.Token).ConfigureAwait(false);
				LOG.Info($"Notification API listening on {_api.BoundUri}; advertised URI {_api.AdvertisedUri}");
				using var hostStop = _api.ApplicationStopping.Register(() => _renderStop.Cancel());
				await Task.Delay(Timeout.Infinite, _renderStop.Token).ConfigureAwait(false);
			}
			return 0;
		}

		internal static FileStream AcquireOutputLease(IConfigSource config) {
			string folder = config.Configs["Folders"]?.GetString("MapTilePath", Constants.MapTilePath) ?? Constants.MapTilePath;
			Directory.CreateDirectory(folder);
			// Retain the empty lock file on release; unlinking would permit two inode owners.
			return new FileStream(Path.Combine(folder, ".anaximander.server.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
		}

		internal static RestApi.HostOptions ReadServerOptions(IConfigSource config) {
			var server = config.Configs["Server"];
			string advertised = server?.GetString("AdvertisedBaseUri", "") ?? "";
			return new RestApi.HostOptions {
				Domain = server?.GetString("Domain", Constants.ServerDomain) ?? Constants.ServerDomain,
				ListenAddress = server?.GetString("ListenAddress", null),
				Port = server?.GetInt("Port", Constants.ServerPort) ?? Constants.ServerPort,
				UseSsl = server?.GetBoolean("UseSSL", Constants.ServerUseSSL) ?? Constants.ServerUseSSL,
				CertificatePath = server?.GetString("CertificatePath", null),
				CertificatePassword = server?.GetString("CertificatePassword", null),
				AdvertisedBaseUri = string.IsNullOrWhiteSpace(advertised) ? null : new Uri(advertised, UriKind.Absolute),
				ApiKeys = (server?.GetString("APIKeys", "") ?? "").Split(',').Select(key => key.Trim()).Where(key => key.Length > 0).ToArray(),
				UpdateQueueCapacity = server?.GetInt("UpdateQueueCapacity", 32) ?? 32,
				MaxRequestBodyBytes = server?.GetInt("MaxRequestBodyBytes", 16384) ?? 16384
			};
		}

		#region Server Mode handlers

		private static RestApi.RulesModel MapRulesDelegate(Guid uuid = new Guid()) {
			var rules = new RestApi.RulesModel {
				Info = new RestApi.GeneralRulesModel {
					PushNotifyUri = _api.AdvertisedUri,
					PushNotifyEvents = new List<RestApi.PushNotifyOn> {
						RestApi.PushNotifyOn.ValidatedPrimDBUpdate,
						RestApi.PushNotifyOn.TerrainUpdate,
					},
				},
			};

			// TODO: hook up the filters.  Takes config entries.

			return rules;
		}

		private static async Task UpdateRegionAsync(Guid uuid, RestApi.ChangeInfo changes, CancellationToken cancellationToken) {
			// One scheduler worker owns refresh/render/zoom/cleanup as a complete update.
			await _rdbMap.UpdateMapAsync(cancellationToken).ConfigureAwait(false);
			if (_rdbMap.GetRegionByUUID(uuid) == null) throw new InvalidOperationException("Region is not an estate member.");
			await UpdateRegionTileAsync(uuid, cancellationToken).ConfigureAwait(false);
			using var zoom = new SuperTileGenerator(_configSource, _rdbMap);
			zoom.PreloadTileTrees(new[] { uuid });
			zoom.GeneratePreloadedTree(cancellationToken);
			cancellationToken.ThrowIfCancellationRequested();
			zoom.PreloadTileTrees(_rdbMap.GetRegionUUIDs());
			CleanupTiles(zoom.AllNodesById);
		}

		private static void CleanupTiles(IEnumerable<string> nodes) {
			if (!_rdbMap.CanAuthorizeCleanup) {
				LOG.Warn("Tile cleanup withheld: the database snapshot or member coordinates are incomplete.");
				return;
			}
			_tileWriter.RemoveDeadTiles(_rdbMap, nodes);
		}


		private static async Task UpdateRegionTileAsync(Guid region_id, CancellationToken cancellationToken) {
			cancellationToken.ThrowIfCancellationRequested();
			var defaultTiles = _configSource.Configs["DefaultTiles"];
			var techniqueConfig = defaultTiles?.GetString("OfflineRegion", Constants.OfflineRegion.ToString()) ?? Constants.OfflineRegion.ToString();
			if (!Enum.TryParse(techniqueConfig.ToUpperInvariant(), out RegionErrorDisplayTechnique offlineTechnique)) {
				LOG.Error($"Invalid offline region technique '{techniqueConfig}' in configuration.");
			}
			techniqueConfig = defaultTiles?.GetString("CrashedRegion", Constants.CrashedRegion.ToString()) ?? Constants.CrashedRegion.ToString();
			if (!Enum.TryParse(techniqueConfig.ToUpperInvariant(), out RegionErrorDisplayTechnique crashedTechnique)) {
				LOG.Error($"Invalid crashed region technique '{techniqueConfig}' in configuration.");
			}

			var region = _rdbMap.GetRegionByUUID(region_id);

			try {
				if (region.IsListedAsOnline()) {
					// Assume that during bootup the tile is out of date and rebuild everything.

					if (crashedTechnique == RegionErrorDisplayTechnique.IGNORE || region.IsCurrentlyAccessable()) {
						LOG.Info($"Generating a full region tile for {region_id}.");
						using (var tile_image = await _tileGenerator.RenderRegionTileAsync(region, cancellationToken).ConfigureAwait(false)) {
							_tileWriter.WriteTile((int)region.Location?.X, (int)region.Location?.Y, 1, region_id, tile_image.Bitmap, cancellationToken);
						}
						LOG.Debug($"Completed full region tile for {region_id}.");
					}
					else {
						if (crashedTechnique == RegionErrorDisplayTechnique.IMAGE) {
							LOG.Info($"Generating a crashed-style imaged based region tile for {region_id} as the DB reports it as online, but the region itself is not responding.");
							var filename = defaultTiles?.GetString("CrashedRegionImage", Constants.CrashedRegionImage) ?? Constants.CrashedRegionImage;

							_tileWriter.WriteTile((int)region.Location?.X, (int)region.Location?.Y, 1, region_id, filename, cancellationToken);
						}
						else if (crashedTechnique == RegionErrorDisplayTechnique.COLOR) {
							LOG.Info($"Generating a crashed-style color based region tile for {region_id} as the DB reports it as online, but the region itself is not responding.");
							var colorR = defaultTiles?.GetInt("CrashedRegionRed", Constants.CrashedRegionColor.R) ?? Constants.CrashedRegionColor.R;
							var colorG = defaultTiles?.GetInt("CrashedRegionGreen", Constants.CrashedRegionColor.G) ?? Constants.CrashedRegionColor.G;
							var colorB = defaultTiles?.GetInt("CrashedRegionBlue", Constants.CrashedRegionColor.B) ?? Constants.CrashedRegionColor.B;

							using (var tile_image = _tileGenerator.GenerateConstantColorTile(Color.FromArgb(colorR, colorG, colorB))) {
								_tileWriter.WriteTile((int)region.Location?.X, (int)region.Location?.Y, 1, region_id, tile_image.Bitmap, cancellationToken);
							}
						}
						else {
							LOG.Debug($"No render of crashed regions enabled. {region_id} is reported by the DB as online, but the region itself is not responding.");
						}
					}
				}
				else if (offlineTechnique != RegionErrorDisplayTechnique.IGNORE) {
					LOG.Debug($"Region {region_id} was reported by the DB to be offline.");
					// Go looking for the backup technique to find the coordinates of a region that has gone offline.
					var folderinfo = _configSource.Configs["Folders"];
					var tilepath = folderinfo?.GetString("MapTilePath", Constants.MapTilePath) ?? Constants.MapTilePath;

					var coords = string.Empty;
					try {
						coords = File.ReadAllText(Path.Combine(tilepath, Constants.ReverseLookupPath, region_id.ToString()));
					}
					catch (SystemException) { // All IO errors just mean skippage.
						LOG.Info($"Offline region {region_id} has not been seen before so the coordinates cannot be found and no tile will be rendered.");
					}

					if (!string.IsNullOrWhiteSpace(coords)) { // Backup technique has succeeded, do as specified in config.
						var coordsList = coords.Split(',').Select(coord => int.Parse(coord)).ToArray();

						_rdbMap.UpdateRegionLocation(region_id, coordsList[0], coordsList[1]);
						region = _rdbMap.GetRegionByUUID(region_id);

						if (offlineTechnique == RegionErrorDisplayTechnique.IMAGE) {
							LOG.Info($"Generating an offline-style imaged based region tile for {region_id} as the DB reports it as offline.");
							var filename = defaultTiles?.GetString("OfflineRegionImage", Constants.OfflineRegionImage) ?? Constants.OfflineRegionImage;

							_tileWriter.WriteTile((int)region.Location?.X, (int)region.Location?.Y, 1, region_id, filename, cancellationToken);
						}
						else if (offlineTechnique == RegionErrorDisplayTechnique.COLOR) {
							LOG.Info($"Generating an offline-style color based region tile for {region_id} as the DB reports it as offline.");
							var colorR = defaultTiles?.GetInt("OfflineRegionRed", Constants.OfflineRegionColor.R) ?? Constants.OfflineRegionColor.R;
							var colorG = defaultTiles?.GetInt("OfflineRegionGreen", Constants.OfflineRegionColor.G) ?? Constants.OfflineRegionColor.G;
							var colorB = defaultTiles?.GetInt("OfflineRegionBlue", Constants.OfflineRegionColor.B) ?? Constants.OfflineRegionColor.B;

							using (var tile_image = _tileGenerator.GenerateConstantColorTile(Color.FromArgb(colorR, colorG, colorB))) {
								_tileWriter.WriteTile((int)region.Location?.X, (int)region.Location?.Y, 1, region_id, tile_image.Bitmap, cancellationToken);
							}
						}
					}
				}
				else {
					LOG.Debug($"No render of offline regions enabled. {region_id} is reported by the DB as offline.");
				}
			}
			catch (Exception e) {
				LOG.Error($"Exception processing region {region_id} with name '{region.Name}'", e);
				throw;
			}
		}

		#endregion

		#region Bootup utils

		private static void ReadConfigurationFromINI(IConfigSource configSource) {
			var startupConfig = configSource.Configs["Startup"];
			var iniFileName = startupConfig.GetString("inifile", DEFAULT_INI_FILE);

			var found_at_given_path = false;

			try {
				LOG.Info($"Attempting to read configuration file {Path.GetFullPath(iniFileName)}");
				startupConfig.ConfigSource.Merge(new IniConfigSource(iniFileName));
				LOG.Info($"Success reading configuration file.");
				found_at_given_path = true;
			}
			catch {
				LOG.Warn($"Failure reading configuration file at {Path.GetFullPath(iniFileName)}");
			}

			if (!found_at_given_path) {
				// Combine with true path to binary and try again.
				iniFileName = Path.Combine(EXECUTABLE_DIRECTORY, iniFileName);

				try {
					LOG.Info($"Attempting to read configuration file from installation path {Path.GetFullPath(iniFileName)}");
					startupConfig.ConfigSource.Merge(new IniConfigSource(iniFileName));
					LOG.Info($"Success reading configuration file.");
				}
				catch {
					LOG.Fatal($"Failure reading configuration file at {Path.GetFullPath(iniFileName)}");
					throw;
				}
			}
		}

		private static void LogBootMessage() {
			LOG.Info("* * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * *");
			LOG.Info($"Anaximander2 v{Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>().InformationalVersion} {COMPILED_BY}");
			var bitdepth = Environment.Is64BitOperatingSystem ? "64bit" : "unknown or 32bit";
			LOG.Info($"OS: {Environment.OSVersion.VersionString} {bitdepth}");
			LOG.Info($"Commandline: {Environment.CommandLine}");
			LOG.Info($"CWD: {Environment.CurrentDirectory}");
			LOG.Info($"Machine: {Environment.MachineName}");
			LOG.Info($"Processors: {Environment.ProcessorCount}");
			LOG.Info($"User: {Environment.UserDomainName}/{Environment.UserName}");
			var isMono = Type.GetType("Mono.Runtime") != null;
			LOG.Info("Interactive shell: " + (Environment.UserInteractive ? "yes" : isMono ? "indeterminate" : "no"));
			LOG.Info("* * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * * *");
		}

		private static IEnumerable<IEnumerable<IAssetServer>> GetServers(IConfigSource configSource, IConfig assetConfig, Dictionary<string, IAssetServer> serverList) {
			var serialParallelServerSources = assetConfig?
				.GetString("Servers", string.Empty)
				.Split(',')
				.Where(parallelSources => !string.IsNullOrWhiteSpace(parallelSources))
				.Select(parallelSources => parallelSources
					.Split('&')
					.Where(source => !string.IsNullOrWhiteSpace(source))
					.Select(source => source.Trim())
				)
				.Where(parallelSources => parallelSources.Any())
			;

			var serialParallelAssetServers = new List<List<IAssetServer>>();

			if (serialParallelServerSources != null && serialParallelServerSources.Any()) {
				foreach (var parallelSources in serialParallelServerSources) {
					var parallelServerConnectors = new List<IAssetServer>();
					foreach (var sourceName in parallelSources) {
						var sourceConfig = configSource.Configs[sourceName];
						var type = sourceConfig?.GetString("Type", string.Empty)?.ToLower(System.Globalization.CultureInfo.InvariantCulture);

						if (!serverList.TryGetValue(sourceName, out var serverConnector)) {
							try {
								switch (type) {
									case "whip":
										serverConnector = new AssetServerWHIP(
											sourceName,
											sourceConfig.GetString("Host", string.Empty),
											sourceConfig.GetInt("Port", 32700),
											sourceConfig.GetString("Password", "changeme") // Yes, that's the default password for WHIP.
										);
										break;
									case "cf":
										throw new NotSupportedException($"Asset server [{sourceName}] uses removed Type=cf (Cloud Files). Configure a WHIP source (Type=whip) instead.");
									default:
										LOG.Warn($"Unknown asset server type in section [{sourceName}].");
										break;
								}

								serverList.Add(sourceName, serverConnector);
							}
							catch (System.Net.Sockets.SocketException e) {
								LOG.Error($"Asset server of type '{type}' defined in section [{sourceName}] failed setup. Skipping server.", e);
							}
						}

						if (serverConnector != null) {
							parallelServerConnectors.Add(serverConnector);
						}
					}

					if (parallelServerConnectors.Any()) {
						serialParallelAssetServers.Add(parallelServerConnectors);
					}
				}
			}
			else {
				LOG.Warn("Servers empty or not specified. No asset server sections configured.");
			}

			return serialParallelAssetServers;
		}

		private static ChattelConfiguration GetConfig(IConfig assetConfig, IEnumerable<IEnumerable<IAssetServer>> serialParallelAssetServers) {
			// Set up local storage
			var localStoragePath = assetConfig?.GetString("DatabaseFolderPath", DEFAULT_DB_FOLDER_PATH) ?? DEFAULT_DB_FOLDER_PATH;

			DirectoryInfo localStorageFolder = null;

			if (string.IsNullOrWhiteSpace(localStoragePath)) {
				LOG.Info($"DatabaseFolderPath is empty, local storage of assets disabled.");
			}
			else if (!Directory.Exists(localStoragePath)) {
				LOG.Info($"DatabaseFolderPath folder does not exist, local storage of assets disabled.");
			}
			else {
				localStorageFolder = new DirectoryInfo(localStoragePath);
				LOG.Info($"Local storage of assets enabled at {localStorageFolder.FullName}");
			}
			return new ChattelConfiguration(localStorageFolder?.FullName, serialParallelAssetServers) {
				ReadGroupTimeout = TimeSpan.FromSeconds(assetConfig?.GetInt("ReadGroupTimeoutSeconds", 30) ?? 30)
			};
		}

		#endregion

		#region Crash Handler

		private static bool _isHandlingException;

		/// <summary>
		/// Global exception handler -- all unhandled exceptions end up here :)
		/// </summary>
		/// <param name="sender"></param>
		/// <param name="e"></param>
		private static void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e) {
			if (_isHandlingException) {
				return;
			}

			try {
				_isHandlingException = true;

				var msg = string.Empty;

				var ex = (Exception)e.ExceptionObject;
				if (ex.InnerException != null) {
					msg = $"InnerException: {ex.InnerException}\n";
				}

				msg = $"APPLICATION EXCEPTION DETECTED: {e}\n" +
					"\n" +
					$"Exception: {e.ExceptionObject}\n" +
					msg +
					$"\nApplication is terminating: {e.IsTerminating}\n";

				LOG.Fatal(msg);

				if (e.IsTerminating) {
					// Since we are crashing, there's no way that log4net.RollbarNET will be able to send the message to Rollbar directly.
					// So have a separate program go do that work while this one finishes dying.

					var raw_msg = System.Text.Encoding.Default.GetBytes(msg);

					var err_reporter = new System.Diagnostics.Process();
					err_reporter.EnableRaisingEvents = false;
					err_reporter.StartInfo.FileName = Path.Combine(EXECUTABLE_DIRECTORY, "RollbarCrashReporter.exe");
					err_reporter.StartInfo.WorkingDirectory = EXECUTABLE_DIRECTORY;
					err_reporter.StartInfo.Arguments = raw_msg.Length.ToString(); // Let it know ahead of time how many characters are expected.
					err_reporter.StartInfo.RedirectStandardInput = true;
					err_reporter.StartInfo.RedirectStandardOutput = false;
					err_reporter.StartInfo.RedirectStandardError = false;
					err_reporter.StartInfo.UseShellExecute = false;
					if (err_reporter.Start()) {
						err_reporter.StandardInput.BaseStream.Write(raw_msg, 0, raw_msg.Length);
					}
				}
			}
			catch (Exception ex) {
				LOG.Error("Exception launching CrashReporter.", ex);
			}
			finally {
				_isHandlingException = false;

				if (e.IsTerminating) {
					// Preempt to not show a pile of puke if console was disabled.
					Environment.Exit(1);
				}
			}
		}

		#endregion

	}
}
