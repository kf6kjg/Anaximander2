using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Anaximander.LiveMap.Relay
{
    /// <summary>
    /// The relay without its listener: the upgrade checks of protocol.md ("Upgrade checks, in order"), the producer and subscriber
    /// connections, the region registry, the watchdog (deadlines, stale grace, slow subscribers) and the delay pump, and shutdown.
    /// </summary>
    internal sealed class RelayCore
    {
        private readonly ConcurrentDictionary<ProducerConnection, Task> _producers = new ConcurrentDictionary<ProducerConnection, Task>();
        private readonly ConcurrentDictionary<SubscriberConnection, Task> _subscribers = new ConcurrentDictionary<SubscriberConnection, Task>();
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly KeyCheck _keys;
        private readonly ConnectionCounter _subscriberCount;
        private readonly LogThrottle _rejectLog = new LogThrottle(10_000);
        private Task _watchdog = Task.CompletedTask;
        private Task _pump = Task.CompletedTask;
        private long _generation;
        private volatile bool _started;
        private volatile bool _stopping;

        public RelayCore(RelayOptions options, ILogger log)
        {
            Options = options;
            Log = log;
            _keys = new KeyCheck(options.KeyDigests);
            Attempts = new AttemptLimiter(options.AttemptIntervalMs, options.RejectedKeysPerMinute);
            _subscriberCount = new ConnectionCounter(options.MaxSubscriberConnections, options.MaxSubscribersPerAddress);
            Registry = new RegionRegistry(this);
        }

        public RelayOptions Options { get; }
        public ILogger Log { get; }
        public RegionRegistry Registry { get; }
        public AttemptLimiter Attempts { get; }
        public bool Ready => _started && !_stopping;
        public bool Alive => !_watchdog.IsCompleted || !_started;
        public int SubscriberCount => _subscribers.Count;
        public IEnumerable<SubscriberConnection> Subscribers => _subscribers.Keys;
        public IEnumerable<ProducerConnection> Producers => _producers.Keys;

        public static long Now => Environment.TickCount64;

        public long NextGeneration() => Interlocked.Increment(ref _generation);

        public void Start()
        {
            _watchdog = Task.Run(WatchdogAsync);
            if (Options.DelayMs > 0)
            {
                _pump = Task.Run(PumpAsync);
            }

            _started = true;
        }

        /// <summary>Marks the relay as shutting down: new upgrades get 503.</summary>
        public void BeginStopping() => _stopping = true;

        public static void Wake(List<SubRegion> subs)
        {
            if (subs == null)
            {
                return;
            }

            foreach (var s in subs)
            {
                s.Owner.MarkDirty(s);
            }
        }

        public void MembershipChanged()
        {
            foreach (var s in _subscribers.Keys)
            {
                s.MembershipChanged();
            }
        }

        // ---------------------------------------------------------------- upgrades

        public async Task HandleProducerAsync(HttpContext context, string id)
        {
            long now = Now;
            if (!Ready)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }

            string address = ClientAddress.Of(context, Options.TrustedProxies);
            // Rejected keys are rate-limited per address: once the limit is reached, attempts are refused before the key is even looked at.
            if (Attempts.RejectionsExhausted(address, now, out int wait))
            {
                Refuse429(context, wait);
                return;
            }

            if (!_keys.Accepts(context.Request))
            {
                Attempts.RecordRejection(address, now);
                if (_rejectLog.Allow(now))
                {
                    Log.LogInformation("Producer upgrade refused: missing or invalid key");
                }

                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            if (!Guid.TryParseExact(id, "D", out var region) || region == Guid.Empty)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            if (!context.WebSockets.IsWebSocketRequest || !context.WebSockets.WebSocketRequestedProtocols.Contains(Constants.Subprotocol))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            if (Options.AllowedRegions != null && !Options.AllowedRegions.Contains(region))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            var claim = Registry.TryClaim(region, address, now, gen => new ProducerConnection(this, region, gen, now), out var connection, out int retry);
            if (claim == ClaimResult.Held)
            {
                Log.LogInformation("Producer upgrade for region {Region} refused (409): held by a live session", region);
                context.Response.StatusCode = StatusCodes.Status409Conflict;
                return;
            }

            if (claim == ClaimResult.Limited)
            {
                Refuse429(context, retry);
                return;
            }

            try
            {
                var ws = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
                {
                    SubProtocol = Constants.Subprotocol,
                    DangerousEnableCompression = false,
                    KeepAliveInterval = TimeSpan.Zero,
                }).ConfigureAwait(false);
                connection.Attach(new RelaySocket(ws, Options.CloseGraceMs));
            }
            catch (Exception e) when (e is WebSocketException || e is System.IO.IOException || e is InvalidOperationException)
            {
                Registry.End(connection, false, Now);
                return;
            }

            var run = connection.RunAsync();
            _producers[connection] = run;
            try
            {
                await run.ConfigureAwait(false);
            }
            finally
            {
                _producers.TryRemove(connection, out _);
            }
        }

        public async Task HandleSubscriberAsync(HttpContext context)
        {
            if (!Ready)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }

            if (!context.WebSockets.IsWebSocketRequest || !context.WebSockets.WebSocketRequestedProtocols.Contains(Constants.Subprotocol))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            string address = ClientAddress.Of(context, Options.TrustedProxies);
            if (!_subscriberCount.TryAcquire(address))
            {
                Refuse429(context, 10);
                return;
            }

            try
            {
                WebSocket ws;
                try
                {
                    ws = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
                    {
                        SubProtocol = Constants.Subprotocol,
                        DangerousEnableCompression = false,
                        KeepAliveInterval = TimeSpan.FromMilliseconds(Options.PingIntervalMs),
                        KeepAliveTimeout = Options.PingIntervalMs > 0 ? TimeSpan.FromMilliseconds(Options.PongTimeoutMs) : System.Threading.Timeout.InfiniteTimeSpan,
                    }).ConfigureAwait(false);
                }
                catch (Exception e) when (e is WebSocketException || e is System.IO.IOException || e is InvalidOperationException)
                {
                    return;
                }

                var connection = new SubscriberConnection(this, new RelaySocket(ws, Options.CloseGraceMs), address, Now);
                var run = connection.RunAsync();
                _subscribers[connection] = run;
                try
                {
                    await run.ConfigureAwait(false);
                }
                finally
                {
                    _subscribers.TryRemove(connection, out _);
                }
            }
            finally
            {
                _subscriberCount.Release(address);
            }
        }

        private static void Refuse429(HttpContext context, int retryAfterSeconds)
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = Math.Max(1, retryAfterSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        // ---------------------------------------------------------------- background

        private async Task WatchdogAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            try
            {
                while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
                {
                    long now = Now;
                    try
                    {
                        Registry.Tick(now);
                        foreach (var p in _producers.Keys) { p.Check(now); }
                        foreach (var s in _subscribers.Keys) { s.Check(now); }
                    }
                    catch (Exception e)
                    {
                        Log.LogError("Relay watchdog failed: {Error}", e.GetType().Name);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // stopping
            }
        }

        private async Task PumpAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
            try
            {
                while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
                {
                    long now = Now;
                    foreach (var h in Registry.Published)
                    {
                        if (h.DelayedCount > 0)
                        {
                            Wake(h.ReleaseDue(now));
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // stopping
            }
        }

        // ---------------------------------------------------------------- shutdown

        /// <summary>Stops intake, closes every connection with 1001 and waits for them (aborting what does not close in time).</summary>
        public async Task StopAsync()
        {
            _stopping = true;
            foreach (var p in _producers.Keys) { p.Socket.Close(CloseCodes.GoingAway, "relay shutting down"); }
            foreach (var s in _subscribers.Keys) { s.Close(CloseCodes.GoingAway, "relay shutting down"); }
            var all = _producers.Values.Concat(_subscribers.Values).ToArray();
            await Task.WhenAny(Task.WhenAll(all), Task.Delay(Options.ShutdownDrainMs)).ConfigureAwait(false);
            foreach (var p in _producers.Keys) { p.Socket.Abort(); }
            foreach (var s in _subscribers.Keys) { s.Socket.Abort(); }
            try { await Task.WhenAll(all).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch (Exception) { /* aborted */ }
            _stop.Cancel();
            try { await Task.WhenAll(_watchdog, _pump).ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }

    /// <summary>At most one log line per period for a repeated event (refused keys), so that a flood cannot flood the log.</summary>
    internal sealed class LogThrottle
    {
        private readonly long _periodMs;
        private long _last = long.MinValue;

        public LogThrottle(long periodMs) => _periodMs = periodMs;

        public bool Allow(long now)
        {
            long last = Interlocked.Read(ref _last);
            return (last == long.MinValue || now - last >= _periodMs) && Interlocked.CompareExchange(ref _last, now, last) == last;
        }
    }
}
