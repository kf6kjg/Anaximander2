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
        private long _inbound;
        private long _outbound;
        private readonly object _policyGate = new object();
        private long _lastEvaluate;
        private long _lastInbound, _lastOutbound;
        private TimeSpan _lastCpu;
        private double _cpuRate, _inRate, _outRate;
        private readonly Dictionary<ProducerConnection, long> _lastRegionBytes = new Dictionary<ProducerConnection, long>();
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
            Policy = new QualityPolicy(options.Quality);
        }

        /// <summary>The producer quality policy (pure; evaluated by the watchdog).</summary>
        public QualityPolicy Policy { get; }

        /// <summary>The last gauges the policy saw (smoothed): CPU fraction of all cores, inbound and outbound bytes per second.</summary>
        public Gauges LastGauges { get; private set; }

        public void CountInbound(int bytes) => Interlocked.Add(ref _inbound, bytes);
        public void CountOutbound(int bytes) => Interlocked.Add(ref _outbound, bytes);

        /// <summary>The step a new session's first control uses: the region's current policy step (its subscribers' need).</summary>
        public int InitialStep(Guid region)
        {
            if (!Options.AdaptiveQuality)
            {
                return 0;
            }

            lock (_policyGate)
            {
                var hub = Registry.Published.FirstOrDefault(h => h.RegionId == region);
                int need = hub == null ? -1 : NeedOf(hub, out _);
                return need >= 0 ? Math.Max(need, Policy.LoadStepOf(region)) : Policy.StepOf(region);
            }
        }

        /// <summary>The richest step any subscriber of the region can use (-1 without subscribers).</summary>
        private static int NeedOf(RegionHub hub, out int subscribers)
        {
            List<SubRegion> subs;
            lock (hub.Gate) { subs = hub.Subs.ToList(); }
            subscribers = 0;
            int need = int.MaxValue;
            foreach (var s in subs)
            {
                int n = s.Owner.NeedStep;
                if (n < 0) { continue; }
                subscribers++;
                need = Math.Min(need, n);
            }

            return subscribers == 0 ? -1 : need;
        }

        /// <summary>
        /// One policy round: measure the gauges, give the policy every region with a live session, and send each producer whose step
        /// changed its new control, never while its previous control is unacknowledged (so the relay never has two controls in flight
        /// and never sends one the producer could not apply before the deadline).
        /// </summary>
        public void EvaluateQuality(long now)
        {
            if (!Options.AdaptiveQuality || now - _lastEvaluate < Options.EvaluateMs)
            {
                return;
            }

            lock (_policyGate)
            {
                double seconds = Math.Max(0.001, (now - _lastEvaluate) / 1000.0);
                bool first = _lastEvaluate == 0;
                _lastEvaluate = now;
                var cpu = System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime;
                long inbound = Interlocked.Read(ref _inbound), outbound = Interlocked.Read(ref _outbound);
                if (!first)
                {
                    double cpuNow = (cpu - _lastCpu).TotalSeconds / seconds / Environment.ProcessorCount;
                    _cpuRate = 0.5 * _cpuRate + 0.5 * cpuNow;
                    _inRate = 0.5 * _inRate + 0.5 * ((inbound - _lastInbound) / seconds);
                    _outRate = 0.5 * _outRate + 0.5 * ((outbound - _lastOutbound) / seconds);
                }

                _lastCpu = cpu;
                _lastInbound = inbound;
                _lastOutbound = outbound;
                LastGauges = new Gauges(_cpuRate, _inRate, _outRate);

                var demands = new List<RegionDemand>();
                var sessions = new Dictionary<Guid, ProducerConnection>();
                var seen = new HashSet<ProducerConnection>();
                foreach (var hub in Registry.Published)
                {
                    // Stale regions stay in the policy (a reconnecting producer keeps its load step); only live sessions get controls.
                    var conn = Registry.CurrentSession(hub.RegionId);
                    int need = NeedOf(hub, out int subscribers);
                    double rate = 0;
                    if (conn != null && conn.Active)
                    {
                        long bytes = Interlocked.Read(ref conn.BytesReceived);
                        _lastRegionBytes.TryGetValue(conn, out long before);
                        _lastRegionBytes[conn] = bytes;
                        seen.Add(conn);
                        rate = (bytes - before) / seconds;
                        sessions[hub.RegionId] = conn;
                    }

                    demands.Add(new RegionDemand(hub.RegionId, subscribers, need < 0 ? 0 : need, rate));
                }

                foreach (var old in _lastRegionBytes.Keys.Where(k => !seen.Contains(k)).ToList())
                {
                    _lastRegionBytes.Remove(old);
                }

                var steps = Policy.Evaluate(now, LastGauges, demands);
                foreach (var kv in steps)
                {
                    if (!sessions.TryGetValue(kv.Key, out var conn))
                    {
                        continue;
                    }

                    if (conn.CurrentStep != kv.Value && !conn.ControlInFlight)
                    {
                        _ = conn.SendStepAsync(kv.Value);
                    }
                }
            }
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
                        EvaluateQuality(now);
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
