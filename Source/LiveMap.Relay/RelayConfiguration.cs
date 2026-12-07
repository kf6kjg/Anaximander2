using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Serialization;

namespace Anaximander.LiveMap.Relay
{
    public sealed class RelayConfigurationException : Exception
    {
        public RelayConfigurationException(string message) : base(message) { }
    }

    // ---------------------------------------------------------------------------------------------------------------------
    // The operator's settings, one class per TOML table. Every property is a string or an int; unknown keys fail loading.
    // Values marked provisional in docs/live-map/protocol.md are settings here with the specification's defaults. Normative
    // values (message sizes, hello and silence deadlines, message rates) are not settings: a different value would close
    // conforming peers or accept nonconforming ones (docs/live-map-relay.md, "What is not a setting").
    // ---------------------------------------------------------------------------------------------------------------------

    public sealed class RelaySettings
    {
        public ListenerSettings Listener { get; set; } = new ListenerSettings();
        public ProducerSettings Producers { get; set; } = new ProducerSettings();
        public ControlSettings Control { get; set; } = new ControlSettings();
        public FeedSettings Feed { get; set; } = new FeedSettings();
        public SubscriberSettings Subscribers { get; set; } = new SubscriberSettings();
        public QualityTomlSettings Quality { get; set; } = new QualityTomlSettings();
    }

    /// <summary>
    /// The quality policy (docs/live-map-relay.md, "Quality policy"). The CPU and inbound budgets are set from the stage E measurements
    /// (docs/live-map-load.md) for a relay on 4 cores; the other values are still the specification's. A budget of 0 disables that gauge.
    /// </summary>
    public sealed class QualityTomlSettings
    {
        public int EvaluateMilliseconds { get; set; } = 1000;
        public int CpuPercent { get; set; } = 60;
        public int InboundBytesPerSecond { get; set; } = 24 * 1024 * 1024;
        public int OutboundBytesPerSecond { get; set; } = 100 * 1024 * 1024;
        public int ClearPercent { get; set; } = 70;
        public int DownPercent { get; set; } = 10;
        public int DownIntervalMilliseconds { get; set; } = 2000;
        public int UpPercent { get; set; } = 10;
        public int UpClearSeconds { get; set; } = 30;
        public int UpIntervalSeconds { get; set; } = 30;
        /// <summary>Level (0 to 6) of a region nobody has watched for <see cref="UnwatchedDelaySeconds"/>.</summary>
        public int UnwatchedLevel { get; set; } = 3;
        public int UnwatchedDelaySeconds { get; set; } = 10;
        /// <summary>Added to the specification's control deadline (2 s plus one frame interval) before a producer is closed for it.</summary>
        public int DeadlineGraceMilliseconds { get; set; } = 3000;
        public int SubscriberDownPercent { get; set; } = 75;
        public int SubscriberUpPercent { get; set; } = 40;
        public int SlowSendMilliseconds { get; set; } = 2000;
        public int SubscriberDownIntervalMilliseconds { get; set; } = 2000;
        /// <summary>A region's need must hold this long before its producer is sent it (review 02, M-2).</summary>
        public int NeedDwellMilliseconds { get; set; } = 3000;
        /// <summary>Minimum time between two controls to one producer (review 02, M-2).</summary>
        public int ControlIntervalMilliseconds { get; set; } = 2000;
    }

    public sealed class ListenerSettings
    {
        /// <summary>An IP address or localhost. TLS is terminated by a reverse proxy.</summary>
        public string ListenAddress { get; set; } = "127.0.0.1";
        /// <summary>0 binds an ephemeral port (tests); the bound address is logged.</summary>
        public int Port { get; set; } = 6480;
        /// <summary>Prefix of the live endpoints, for example /anax (endpoints are then /anax/live/v1/...). Empty for none.</summary>
        public string PathBase { get; set; } = "";
        /// <summary>Comma-separated proxy addresses whose forwarding header names the client for per-address limits.</summary>
        public string TrustedProxies { get; set; } = "";
        /// <summary>The one forwarding header the trusted proxies set: X-Forwarded-For (default) or Forwarded (RFC 7239); the other is ignored.</summary>
        public string ForwardedHeader { get; set; } = "X-Forwarded-For";
    }

    public sealed class ProducerSettings
    {
        /// <summary>Comma-separated raw keys, at least one; the same model as the tile server's /updateregion.</summary>
        public string APIKeys { get; set; } = "";
        /// <summary>Comma-separated region UUIDs allowed to publish; empty allows any region.</summary>
        public string AllowedRegions { get; set; } = "";
        public int MaxConnections { get; set; } = 4096;
        /// <summary>Provisional: one producer upgrade per region per address per this many seconds.</summary>
        public int AttemptIntervalSeconds { get; set; } = 5;
        /// <summary>Provisional: rejected keys per address per minute before further attempts get 429.</summary>
        public int RejectedKeysPerMinute { get; set; } = 10;
    }

    /// <summary>The fixed control every producer receives in this version (provisional defaults; quality policy is stage D).</summary>
    public sealed class ControlSettings
    {
        public int SnapshotIntervalFrames { get; set; } = 25;
        public int StateMinIntervalMs { get; set; } = 1000;
        public int MaxEntities { get; set; } = 1000;
        public int RotationIntervalSeconds { get; set; } = 900;
    }

    public sealed class FeedSettings
    {
        /// <summary>Operator delay: whole producer messages are held this long before they reach subscribers.</summary>
        public int DelayMilliseconds { get; set; } = 0;
        /// <summary>Provisional: how long a region whose producer dropped stays stale before it is gone.</summary>
        public int StaleGraceSeconds { get; set; } = 10;
        /// <summary>Provisional: dots one subscriber receives per tile of its subscription before that tile's regions become aggregates.</summary>
        public int TileDotCap { get; set; } = 2000;
        /// <summary>Bytes of delayed messages one region may hold; a producer beyond it is closed (1008).</summary>
        public int MaxDelayBufferBytes { get; set; } = 8 * 1024 * 1024;
    }

    public sealed class SubscriberSettings
    {
        public int MaxConnections { get; set; } = 10_000;
        public int MaxConnectionsPerAddress { get; set; } = 8;
        /// <summary>SubscriberWelcome.max_tiles.</summary>
        public int MaxTiles { get; set; } = 64;
        /// <summary>SubscriberWelcome.max_regions (provisional).</summary>
        public int MaxRegions { get; set; } = 4096;
        public int FirstSubscribeSeconds { get; set; } = 10;
        public int PingIntervalSeconds { get; set; } = 30;
        public int PongTimeoutSeconds { get; set; } = 30;
        /// <summary>Provisional output budget, averaged over 10 s.</summary>
        public int OutputBytesPerSecond { get; set; } = 262_144;
        /// <summary>Provisional: over budget this long, or a send that has not completed this long, closes (1008).</summary>
        public int SlowCloseSeconds { get; set; } = 30;
        /// <summary>Stream starts (joins, Resync, a new kinds filter) one connection may cost per second; more wait (review 02, M-4).</summary>
        public int StreamStartsPerSecond { get; set; } = 64;
        /// <summary>Messages (Subscribe and Resync) one connection may send per second, with a burst of four seconds; beyond it closes (4004).</summary>
        public int MessagesPerSecond { get; set; } = 100;
        /// <summary>Region streams across all connections; beyond it new regions are not added to subscriptions (review 02, L-4).</summary>
        public int MaxTotalRegions { get; set; } = 1_000_000;
    }

    /// <summary>The validated runtime form of <see cref="RelaySettings"/>, plus the normative timings (fixed outside tests).</summary>
    public sealed class RelayOptions
    {
        /// <summary>
        /// Demonstration only (ADR 0056), never bound from settings: the private Anax sprite renderer, or null for none.
        /// Set it, with <see cref="SpriteRenderKey"/>, before constructing <see cref="RelayHost"/>; the host maps the sprite
        /// route and advertises the feature only when it is set.
        /// </summary>
        public Func<Uri> SpriteRenderUrl { get; set; }
        /// <summary>Demonstration only: the bearer credential for <see cref="SpriteRenderUrl"/>.</summary>
        public string SpriteRenderKey { get; set; }
        internal ulong Features => SpriteRenderUrl == null ? 0ul : 1ul;
        public IPAddress ListenAddress { get; init; } = IPAddress.Loopback;
        public int Port { get; init; } = 6480;
        public string PathBase { get; init; } = "";
        public IReadOnlyList<IPAddress> TrustedProxies { get; init; } = Array.Empty<IPAddress>();
        public string ForwardedHeader { get; init; } = ClientAddress.XForwardedFor;
        public IReadOnlyList<byte[]> KeyDigests { get; init; } = Array.Empty<byte[]>();
        public IReadOnlySet<Guid> AllowedRegions { get; init; }
        public int MaxProducerConnections { get; init; } = 4096;
        public int AttemptIntervalMs { get; init; } = 5000;
        public int RejectedKeysPerMinute { get; init; } = 10;
        public Control InitialControl { get; init; } = DefaultLadder.DefaultControl(1);
        public int DelayMs { get; init; }
        public int StaleGraceMs { get; init; } = 10_000;
        public int TileDotCap { get; init; } = 2000;
        public int MaxDelayBufferBytes { get; init; } = 8 * 1024 * 1024;
        public int MaxSubscriberConnections { get; init; } = 10_000;
        public int MaxSubscribersPerAddress { get; init; } = 8;
        public uint MaxTiles { get; init; } = 64;
        public uint MaxRegions { get; init; } = 4096;
        public int FirstSubscribeMs { get; init; } = 10_000;
        public int PingIntervalMs { get; init; } = 30_000;
        public int PongTimeoutMs { get; init; } = 30_000;
        public int OutputBytesPerSecond { get; init; } = 262_144;
        public int SlowCloseMs { get; init; } = 30_000;

        /// <summary>Whether the quality policy runs (in-process tests that drive controls themselves turn it off).</summary>
        public bool AdaptiveQuality { get; init; } = true;
        public QualitySettings Quality { get; init; } = new QualitySettings();
        public int EvaluateMs { get; init; } = 1000;
        public int DeadlineGraceMs { get; init; } = 3000;
        public double SubscriberDownFraction { get; init; } = 0.75;
        public double SubscriberUpFraction { get; init; } = 0.40;
        public int SlowSendMs { get; init; } = 2000;
        public int SubscriberDownIntervalMs { get; init; } = 2000;
        public int ControlIntervalMs { get; init; } = 2000;
        public int StreamStartsPerSecond { get; init; } = 64;
        public int SubscriberMessagesPerSecond { get; init; } = 100;
        public int MaxTotalRegions { get; init; } = 1_000_000;

        /// <summary>A fresh pressure state machine for one subscriber, from these options.</summary>
        public SubscriberPressure NewPressure() => new SubscriberPressure
        {
            BudgetBytesPerSecond = OutputBytesPerSecond, DownFraction = SubscriberDownFraction, UpFraction = SubscriberUpFraction,
            SlowSendMs = SlowSendMs, DownIntervalMs = SubscriberDownIntervalMs, UpClearMs = Quality.UpClearMs, UpIntervalMs = Quality.UpIntervalMs,
        };

        // Normative (protocol.md); settable only in process for fast tests.
        public int HelloTimeoutMs { get; init; } = Constants.HelloDeadlineMs;
        public int ProducerSilenceMs { get; init; } = Constants.ProducerSilenceCloseMs;
        public int TakeoverSilenceMs { get; init; } = Constants.ProducerSilenceCloseMs;
        /// <summary>How long a closing side waits for the peer's close frame before aborting.</summary>
        public int CloseGraceMs { get; init; } = 2000;
        /// <summary>Shutdown: how long sockets may take to close before they are aborted.</summary>
        public int ShutdownDrainMs { get; init; } = 5000;

        /// <summary>Validates operator settings into options. Messages never quote values (keys could be among them).</summary>
        public static RelayOptions FromSettings(RelaySettings s)
        {
            var l = s.Listener;
            IPAddress listen = l.ListenAddress.Equals("localhost", StringComparison.OrdinalIgnoreCase) ? IPAddress.Loopback
                : IPAddress.TryParse(l.ListenAddress, out var ip) ? ip
                : throw new RelayConfigurationException("Listener.ListenAddress must be an IP address or localhost.");
            Range("Listener.Port", l.Port, 0, 65535);
            string pathBase = (l.PathBase ?? "").Trim();
            if (pathBase.Length > 0)
            {
                pathBase = "/" + pathBase.Trim('/');
                if (pathBase.Any(c => c == '?' || c == '#' || c == '{' || c == '}' || char.IsWhiteSpace(c) || char.IsControl(c)))
                {
                    throw new RelayConfigurationException("Listener.PathBase must be a plain path such as /anax.");
                }

                if (pathBase == "/") { pathBase = ""; }
            }

            var proxies = new List<IPAddress>();
            foreach (string p in Split(l.TrustedProxies))
            {
                proxies.Add(IPAddress.TryParse(p, out var pa) ? pa : throw new RelayConfigurationException("Listener.TrustedProxies must list IP addresses."));
            }

            string forwardedHeader = (l.ForwardedHeader ?? "").Trim();
            if (forwardedHeader.Equals(ClientAddress.XForwardedFor, StringComparison.OrdinalIgnoreCase)) { forwardedHeader = ClientAddress.XForwardedFor; }
            else if (forwardedHeader.Equals(ClientAddress.Forwarded, StringComparison.OrdinalIgnoreCase)) { forwardedHeader = ClientAddress.Forwarded; }
            else { throw new RelayConfigurationException("Listener.ForwardedHeader must be X-Forwarded-For or Forwarded."); }

            var keys = Split(s.Producers.APIKeys).Distinct(StringComparer.Ordinal).ToList();
            if (keys.Count == 0)
            {
                throw new RelayConfigurationException("Producers.APIKeys must list at least one nonblank key.");
            }

            HashSet<Guid> allowed = null;
            var regions = Split(s.Producers.AllowedRegions).ToList();
            if (regions.Count > 0)
            {
                allowed = new HashSet<Guid>();
                foreach (string r in regions)
                {
                    if (!Guid.TryParseExact(r, "D", out var g) || g == Guid.Empty)
                    {
                        throw new RelayConfigurationException("Producers.AllowedRegions must list hyphenated, non-nil region UUIDs.");
                    }

                    allowed.Add(g);
                }
            }

            Range("Producers.MaxConnections", s.Producers.MaxConnections, 1, 1_000_000);
            Range("Producers.AttemptIntervalSeconds", s.Producers.AttemptIntervalSeconds, 0, 3600);
            Range("Producers.RejectedKeysPerMinute", s.Producers.RejectedKeysPerMinute, 1, 100_000);

            var control = DefaultLadder.DefaultControl(1);
            control.SnapshotIntervalFrames = (uint)Math.Max(0, s.Control.SnapshotIntervalFrames);
            control.StateMinIntervalMs = (uint)Math.Max(0, s.Control.StateMinIntervalMs);
            control.MaxEntities = (uint)Math.Max(0, s.Control.MaxEntities);
            control.RotationIntervalS = (uint)Math.Max(0, s.Control.RotationIntervalSeconds);
            var cv = ParamsRules.ValidateControl(control);
            if (cv != null)
            {
                throw new RelayConfigurationException("Control settings are outside the protocol's ranges (" + cv.Rule + ").");
            }

            Range("Feed.DelayMilliseconds", s.Feed.DelayMilliseconds, 0, 600_000);
            Range("Feed.StaleGraceSeconds", s.Feed.StaleGraceSeconds, 0, 3600);
            Range("Feed.TileDotCap", s.Feed.TileDotCap, 1, 10_000_000);
            Range("Feed.MaxDelayBufferBytes", s.Feed.MaxDelayBufferBytes, Limits.ProducerMessageBytes, int.MaxValue);

            var sub = s.Subscribers;
            Range("Subscribers.MaxConnections", sub.MaxConnections, 1, 10_000_000);
            Range("Subscribers.MaxConnectionsPerAddress", sub.MaxConnectionsPerAddress, 1, 1_000_000);
            Range("Subscribers.MaxTiles", sub.MaxTiles, 1, 1_000_000);
            Range("Subscribers.MaxRegions", sub.MaxRegions, 1, 1_000_000);
            Range("Subscribers.FirstSubscribeSeconds", sub.FirstSubscribeSeconds, 1, 3600);
            Range("Subscribers.PingIntervalSeconds", sub.PingIntervalSeconds, 0, 3600);
            Range("Subscribers.PongTimeoutSeconds", sub.PongTimeoutSeconds, 1, 3600);
            Range("Subscribers.OutputBytesPerSecond", sub.OutputBytesPerSecond, 1024, int.MaxValue);
            Range("Subscribers.SlowCloseSeconds", sub.SlowCloseSeconds, 1, 3600);
            Range("Subscribers.StreamStartsPerSecond", sub.StreamStartsPerSecond, 1, 1_000_000);
            Range("Subscribers.MessagesPerSecond", sub.MessagesPerSecond, 5, 1_000_000);
            Range("Subscribers.MaxTotalRegions", sub.MaxTotalRegions, 1, 100_000_000);

            var q = s.Quality;
            Range("Quality.EvaluateMilliseconds", q.EvaluateMilliseconds, 100, 60_000);
            Range("Quality.CpuPercent", q.CpuPercent, 0, 100);
            Range("Quality.InboundBytesPerSecond", q.InboundBytesPerSecond, 0, int.MaxValue);
            Range("Quality.OutboundBytesPerSecond", q.OutboundBytesPerSecond, 0, int.MaxValue);
            Range("Quality.ClearPercent", q.ClearPercent, 1, 99);
            Range("Quality.DownPercent", q.DownPercent, 1, 100);
            Range("Quality.DownIntervalMilliseconds", q.DownIntervalMilliseconds, 100, 600_000);
            Range("Quality.UpPercent", q.UpPercent, 1, 100);
            Range("Quality.UpClearSeconds", q.UpClearSeconds, 1, 3600);
            Range("Quality.UpIntervalSeconds", q.UpIntervalSeconds, 1, 3600);
            Range("Quality.UnwatchedLevel", q.UnwatchedLevel, 0, 6);
            Range("Quality.UnwatchedDelaySeconds", q.UnwatchedDelaySeconds, 0, 3600);
            Range("Quality.DeadlineGraceMilliseconds", q.DeadlineGraceMilliseconds, 0, 600_000);
            Range("Quality.SubscriberDownPercent", q.SubscriberDownPercent, 1, 100);
            Range("Quality.SubscriberUpPercent", q.SubscriberUpPercent, 1, 99);
            if (q.SubscriberUpPercent >= q.SubscriberDownPercent)
            {
                throw new RelayConfigurationException("Quality.SubscriberUpPercent must be below Quality.SubscriberDownPercent.");
            }

            Range("Quality.SlowSendMilliseconds", q.SlowSendMilliseconds, 100, 600_000);
            Range("Quality.SubscriberDownIntervalMilliseconds", q.SubscriberDownIntervalMilliseconds, 100, 600_000);
            Range("Quality.NeedDwellMilliseconds", q.NeedDwellMilliseconds, 0, 600_000);
            Range("Quality.ControlIntervalMilliseconds", q.ControlIntervalMilliseconds, 0, 600_000);

            return new RelayOptions
            {
                Quality = new QualitySettings
                {
                    CpuFraction = q.CpuPercent / 100.0, InboundBytesPerSecond = q.InboundBytesPerSecond, OutboundBytesPerSecond = q.OutboundBytesPerSecond,
                    ClearFraction = q.ClearPercent / 100.0, DownFraction = q.DownPercent / 100.0, DownIntervalMs = q.DownIntervalMilliseconds,
                    UpFraction = q.UpPercent / 100.0, UpClearMs = q.UpClearSeconds * 1000L, UpIntervalMs = q.UpIntervalSeconds * 1000L,
                    UnwatchedStep = Ladder.StepOf(q.UnwatchedLevel), UnwatchedDelayMs = q.UnwatchedDelaySeconds * 1000L,
                    NeedDwellMs = q.NeedDwellMilliseconds,
                },
                ControlIntervalMs = q.ControlIntervalMilliseconds,
                StreamStartsPerSecond = sub.StreamStartsPerSecond,
                SubscriberMessagesPerSecond = sub.MessagesPerSecond,
                MaxTotalRegions = sub.MaxTotalRegions,
                EvaluateMs = q.EvaluateMilliseconds,
                DeadlineGraceMs = q.DeadlineGraceMilliseconds,
                SubscriberDownFraction = q.SubscriberDownPercent / 100.0,
                SubscriberUpFraction = q.SubscriberUpPercent / 100.0,
                SlowSendMs = q.SlowSendMilliseconds,
                SubscriberDownIntervalMs = q.SubscriberDownIntervalMilliseconds,
                ListenAddress = listen,
                Port = l.Port,
                PathBase = pathBase,
                TrustedProxies = proxies,
                ForwardedHeader = forwardedHeader,
                KeyDigests = keys.Select(Digest).ToList(),
                AllowedRegions = allowed,
                MaxProducerConnections = s.Producers.MaxConnections,
                AttemptIntervalMs = s.Producers.AttemptIntervalSeconds * 1000,
                RejectedKeysPerMinute = s.Producers.RejectedKeysPerMinute,
                InitialControl = control,
                DelayMs = s.Feed.DelayMilliseconds,
                StaleGraceMs = s.Feed.StaleGraceSeconds * 1000,
                TileDotCap = s.Feed.TileDotCap,
                MaxDelayBufferBytes = s.Feed.MaxDelayBufferBytes,
                MaxSubscriberConnections = sub.MaxConnections,
                MaxSubscribersPerAddress = sub.MaxConnectionsPerAddress,
                MaxTiles = (uint)sub.MaxTiles,
                MaxRegions = (uint)sub.MaxRegions,
                FirstSubscribeMs = sub.FirstSubscribeSeconds * 1000,
                PingIntervalMs = sub.PingIntervalSeconds * 1000,
                PongTimeoutMs = sub.PongTimeoutSeconds * 1000,
                OutputBytesPerSecond = sub.OutputBytesPerSecond,
                SlowCloseMs = sub.SlowCloseSeconds * 1000,
            };
        }

        /// <summary>SHA-256 of the key's UTF-8 bytes, as the tile server stores /updateregion keys.</summary>
        public static byte[] Digest(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key));

        private static IEnumerable<string> Split(string list) =>
            (list ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(x => x.Length > 0);

        private static void Range(string name, int value, int min, int max)
        {
            if (value < min || value > max)
            {
                throw new RelayConfigurationException($"{name} must be between {min} and {max}.");
            }
        }
    }

    /// <summary>
    /// Loads <see cref="RelaySettings"/>: defaults, then the TOML file, then ANAX_RELAY__Section__Key environment variables, then
    /// --Section.Key command-line options (the tile server's precedence, ADR 0019, with the relay's own prefix and file name).
    /// </summary>
    public static class RelayConfigLoader
    {
        public const string DefaultFileName = "LiveMapRelay.toml";
        public const string EnvironmentPrefix = "ANAX_RELAY__";
        public const string ConfigEnvironmentVariable = "ANAX_RELAY_CONFIG";

        public static RelaySettings Load(string[] args, IDictionary environment = null)
        {
            environment ??= Environment.GetEnvironmentVariables();
            var cli = ParseArguments(args);
            cli.TryGetValue("config", out string path);
            path ??= environment[ConfigEnvironmentVariable] as string;
            if (string.IsNullOrEmpty(path))
            {
                path = new[] { DefaultFileName, Path.Combine(AppContext.BaseDirectory, DefaultFileName) }.FirstOrDefault(File.Exists)
                    ?? throw new RelayConfigurationException("No configuration file found; use --config PATH (see LiveMapRelay.sample.toml).");
            }

            var settings = ReadFile(path);
            foreach (DictionaryEntry entry in environment)
            {
                string key = (string)entry.Key;
                if (key.StartsWith(EnvironmentPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    Set(settings, key.Substring(EnvironmentPrefix.Length).Replace("__", "."), entry.Value?.ToString(), "environment " + key, strict: false);
                }
            }

            foreach (var entry in cli.Where(p => p.Key != "config"))
            {
                // Keys never on the command line (review 02, L-8): the process list shows it. Use the file or the environment.
                if (entry.Key.Equals("Producers.APIKeys", StringComparison.OrdinalIgnoreCase))
                {
                    throw new RelayConfigurationException("Producers.APIKeys is not accepted on the command line; set it in the file or in ANAX_RELAY__Producers__APIKeys.");
                }

                Set(settings, entry.Key, entry.Value, "command line", strict: false);
            }

            return settings;
        }

        public static RelaySettings ReadFile(string path)
        {
            if (!File.Exists(path))
            {
                throw new RelayConfigurationException($"{path}: configuration file not found.");
            }

            string text;
            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                throw new RelayConfigurationException($"{path}: configuration file cannot be read ({error.GetType().Name}).");
            }

            try
            {
                var metadata = new TomlMetadataStore();
                var table = TomlSerializer.Deserialize<TomlTable>(text, new TomlSerializerOptions { MetadataStore = metadata });
                string Location(TomlTable owner, string key) => metadata.TryGetProperties(owner, out var properties) && properties.TryGetProperty(key, out var property)
                    ? $"{path}:{property.Span.Start.Line + 1}:{property.Span.Start.Column + 1}" : path;
                var settings = new RelaySettings();
                foreach (var section in table)
                {
                    if (section.Value is not TomlTable values)
                    {
                        throw new RelayConfigurationException($"{Location(table, section.Key)}: expected a [Section] table.");
                    }

                    foreach (var value in values)
                    {
                        Set(settings, section.Key + "." + value.Key, value.Value, Location(values, value.Key), strict: true);
                    }
                }

                return settings;
            }
            catch (TomlException error)
            {
                // Parser diagnostics can quote credentials: keep only the location.
                throw new RelayConfigurationException($"{path}: invalid TOML at line {error.Line}, column {error.Column}.");
            }
        }

        internal static Dictionary<string, string> ParseArguments(string[] args)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < args.Length; i++)
            {
                if (!args[i].StartsWith("--", StringComparison.Ordinal))
                {
                    throw new RelayConfigurationException("Expected a --option.");
                }

                var parts = args[i].Substring(2).Split('=', 2);
                string key = parts[0];
                string value = parts.Length == 2 ? parts[1]
                    : i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i]
                    : throw new RelayConfigurationException("--" + key + " requires a value.");
                result[key.Equals("config", StringComparison.OrdinalIgnoreCase) ? "config" : key] = value;
            }

            return result;
        }

        internal static void Set(RelaySettings settings, string key, object value, string location, bool strict)
        {
            var parts = key.Split('.');
            object section = parts.Length == 2
                ? typeof(RelaySettings).GetProperty(parts[0], BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)?.GetValue(settings)
                : null;
            var target = section?.GetType().GetProperty(parts[^1], BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (target == null || (target.PropertyType != typeof(string) && target.PropertyType != typeof(int)))
            {
                throw new RelayConfigurationException($"{location}: unknown setting (expected Section.Key, see LiveMapRelay.sample.toml).");
            }

            try
            {
                object converted = target.PropertyType == typeof(string)
                    ? value as string ?? throw new FormatException()
                    : value is long number ? checked((int)number)
                    : !strict && value is string text ? int.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture)
                    : throw new FormatException();
                target.SetValue(section, converted);
            }
            catch (Exception error) when (error is FormatException || error is OverflowException || error is InvalidCastException)
            {
                throw new RelayConfigurationException($"{location}: invalid value for {parts[0]}.{target.Name}; expected {(target.PropertyType == typeof(int) ? "an integer" : "a string")}.");
            }
        }
    }
}
