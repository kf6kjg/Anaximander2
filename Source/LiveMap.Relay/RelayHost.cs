using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Anaximander.LiveMap.Relay
{
    /// <summary>
    /// The relay's Kestrel host (the tile server's conventions, ADR 0012 and 0022): an isolated slim host with no configuration sources,
    /// one plain-HTTP listener (TLS at a reverse proxy), anonymous /health/live and /health/ready, and the two live endpoints.
    /// </summary>
    public sealed class RelayHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly SpriteEndpoint _sprites;
        private readonly object _lifetime = new object();
        private Task _stop;

        public RelayHost(RelayOptions options, Action<ILoggingBuilder> logging = null)
        {
            Options = options ?? throw new ArgumentNullException(nameof(options));
            if (options.SpriteRenderUrl != null && string.IsNullOrWhiteSpace(options.SpriteRenderKey))
            {
                throw new ArgumentException("A sprite renderer requires its own credential.", nameof(options));
            }
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = Array.Empty<string>(), ApplicationName = typeof(RelayHost).Assembly.FullName });
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders();
            builder.Logging.SetMinimumLevel(LogLevel.Information);
            builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
            if (logging != null)
            {
                logging(builder.Logging);
            }
            else
            {
                builder.Logging.AddSimpleConsole(o =>
                {
                    o.SingleLine = true;
                    o.UseUtcTimestamp = true;
                    o.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ ";
                });
            }

            builder.WebHost.ConfigureKestrel(server =>
            {
                server.AddServerHeader = false;
                server.Limits.MaxRequestBodySize = 0;
                server.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
                server.Limits.MaxConcurrentUpgradedConnections = options.MaxProducerConnections + options.MaxSubscriberConnections;
                server.Listen(options.ListenAddress, options.Port, endpoint => endpoint.Protocols = HttpProtocols.Http1);
            });
            _app = builder.Build();
            Core = new RelayCore(options, _app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("LiveMap.Relay"));

            _app.UseWebSockets();
            _app.MapGet("/health/live", () => Health(Core.Alive));
            _app.MapGet("/health/ready", () => Health(Core.Ready));
            string prefix = options.PathBase;
            // The sprite route exists only for the loopback demonstration (ADR 0056); a relay without a renderer serves no such path.
            if (options.SpriteRenderUrl != null)
            {
                _sprites = new SpriteEndpoint(Core);
                _app.MapGet(prefix + "/live/v1/sprites/{reference}", (HttpContext context, string reference) => _sprites.ServeAsync(context, reference));
            }
            _app.Map(prefix + "/" + Constants.ProducerPathPrefix + "{id}", (HttpContext context, string id) => Core.HandleProducerAsync(context, id));
            _app.Map(prefix + "/" + Constants.SubscriberPath, (HttpContext context) => Core.HandleSubscriberAsync(context));
        }

        public RelayOptions Options { get; }
        internal RelayCore Core { get; }

        /// <summary>The bound listener, for example http://127.0.0.1:6480/ (the actual port when 0 was configured).</summary>
        public Uri BoundUri => new Uri(_app.Urls.First().TrimEnd('/') + "/");

        /// <summary>The base URI producers and subscribers use, including the path base.</summary>
        public Uri LiveBaseUri => new Uri(BoundUri.ToString().Replace("http://", "ws://", StringComparison.Ordinal).TrimEnd('/') + Options.PathBase + "/");

        private static IResult Health(bool healthy) =>
            Results.Json(new { status = healthy ? "Healthy" : "Unhealthy" }, statusCode: healthy ? 200 : 503);

        public async Task StartAsync(CancellationToken cancellationToken = default)
        {
            await _app.StartAsync(cancellationToken).ConfigureAwait(false);
            Core.Start();
            Core.Log.LogInformation("Live map relay listening on {Uri} (endpoints under {Base})", BoundUri, string.IsNullOrEmpty(Options.PathBase) ? "/" : Options.PathBase);
        }

        /// <summary>Stops intake (503), closes every connection with 1001, drains, then stops the listener.</summary>
        public Task StopAsync()
        {
            lock (_lifetime)
            {
                return _stop ??= StopCoreAsync();
            }
        }

        private async Task StopCoreAsync()
        {
            Core.BeginStopping();
            await Core.StopAsync().ConfigureAwait(false);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await _app.StopAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Core.Log.LogWarning("Listener shutdown exceeded 10 seconds after connections drained");
            }

            Core.Log.LogInformation("Live map relay stopped");
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync().ConfigureAwait(false);
            await _app.DisposeAsync().ConfigureAwait(false);
            _sprites?.Dispose();
        }
    }
}
