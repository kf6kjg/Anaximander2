using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Anaximander.LiveMap.Relay
{
    /// <summary>
    /// One public subscriber connection. The receive loop validates Subscribe and Resync and hands them to the sender; the sender owns every
    /// stream of the connection and sends one message at a time. While a send is in progress nothing is queued: regions only mark themselves
    /// changed, and the next message is built from the state at that moment (drop stale, never queue). A slow socket therefore delays only
    /// itself, and its memory is one message in flight plus a few numbers per region.
    /// </summary>
    internal sealed class SubscriberConnection
    {
        private readonly RelayCore _core;
        private readonly RelaySocket _socket;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly Channel<byte> _wake = Channel.CreateBounded<byte>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        private readonly object _gate = new object();
        private readonly SubscriberRateLimiter _rate = new SubscriberRateLimiter();
        private readonly ConcurrentDictionary<(uint, uint), byte> _keys = new ConcurrentDictionary<(uint, uint), byte>();
        private readonly Queue<(long T, int Bytes)> _sent = new Queue<(long, int)>();

        // Commands from the receive loop and the regions (guarded by _gate).
        private Subscribe _pendingSubscribe;
        private readonly HashSet<(uint, uint)> _pendingResync = new HashSet<(uint, uint)>();
        private readonly HashSet<SubRegion> _dirty = new HashSet<SubRegion>();
        private bool _membershipDirty;

        // Sender-owned.
        private Subscribe _subscription;
        private DeliveryContext _context;
        private readonly Dictionary<(uint, uint), SubRegion> _regions = new Dictionary<(uint, uint), SubRegion>();
        private long _lastCapCheck;

        private long _sentBytesWindow;
        private readonly SubscriberPressure _pressure;
        private volatile int _pressureStep;
        private int _appliedPressureStep;
        private volatile int _floorStep = -1;
        private volatile int _addressStep;
        private double _startTokens;
        private long _startTokensAt;
        private double _messageTokens;
        private long _messageTokensAt;
        private readonly HashSet<SubRegion> _deferred = new HashSet<SubRegion>();
        private readonly HashSet<SubRegion> _held = new HashSet<SubRegion>();
        private long _round;
        private readonly Queue<(long T, int Bytes)> _pressureSent = new Queue<(long, int)>();
        private static readonly LogThrottle CloseLog = new LogThrottle(10_000);
        private long _overBudgetSince;
        private volatile bool _subscribed;

        public SubscriberConnection(RelayCore core, RelaySocket socket, string address, long now)
        {
            _core = core;
            _socket = socket;
            Address = address;
            OpenedAt = now;
            _pressure = core.Options.NewPressure();
            _startTokens = core.Options.StreamStartsPerSecond * 4.0;
            _messageTokens = core.Options.SubscriberMessagesPerSecond * 4.0;
            _startTokensAt = _messageTokensAt = now;
        }

        /// <summary>The step the relay's address shares give this subscriber's address (M-5); the subscriber uses the coarser of it and its own.</summary>
        public void SetAddressStep(int step)
        {
            if (_addressStep == step)
            {
                return;
            }

            _addressStep = step;
            _pressureStep = Math.Max(_pressure.Step, step);
            Wake();
        }

        /// <summary>The richest producer step this subscriber can use (its zoom ceiling and its own pressure), or -1 before a Subscribe.</summary>
        public int NeedStep => _floorStep < 0 ? -1 : Math.Max(_floorStep, _pressureStep);

        /// <summary>The subscriber's own raised step (0 when it keeps up).</summary>
        public int PressureStep => _pressureStep;

        public string Address { get; }
        public long OpenedAt { get; }
        public RelaySocket Socket => _socket;
        public int RegionCount => _keys.Count;
        public long MessagesSent;
        public long BytesSent;

        public async Task RunAsync()
        {
            var sender = Task.Run(SendLoopAsync);
            try
            {
                await ReceiveLoopAsync().ConfigureAwait(false);
            }
            finally
            {
                await _socket.ReceiveEndedAsync().ConfigureAwait(false);
                _stop.Cancel();
                try { await sender.ConfigureAwait(false); } catch (Exception) { /* the connection is over */ }
                foreach (var s in _regions.Values.ToList())
                {
                    Detach(s);
                }

                _regions.Clear();
                _stop.Dispose();
            }
        }

        private async Task ReceiveLoopAsync()
        {
            while (true)
            {
                // Not cancelled: a pending receive that is cancelled aborts the socket before its close frame is out.
                var m = await _socket.ReceiveAsync(Limits.SubscriberMessageBytes, CancellationToken.None).ConfigureAwait(false);
                try
                {
                    switch (m.Kind)
                    {
                        case ReceivedKind.Close:
                        case ReceivedKind.Failed:
                            return;
                        case ReceivedKind.Text:
                            Close(CloseCodes.Text, "text message");
                            return;
                        case ReceivedKind.TooBig:
                            Close(CloseCodes.TooBig, "message too big");
                            return;
                    }

                    if (!Wire.TryDecode<SubscriberMessage>(m.Data, out var msg, out var v))
                    {
                        Close(v.CloseCode ?? CloseCodes.Violation, v.Rule);
                        return;
                    }

                    long now = RelayCore.Now;
                    // A cost bound on cheap anonymous messages (M-4): MessagesPerSecond with a four-second burst.
                    double rate = _core.Options.SubscriberMessagesPerSecond;
                    _messageTokens = Math.Min(rate * 4, _messageTokens + (now - _messageTokensAt) * rate / 1000.0);
                    _messageTokensAt = now;
                    if (_messageTokens < 1)
                    {
                        Close(CloseCodes.RateLimit, "subscriber-message-rate");
                        return;
                    }

                    _messageTokens -= 1;
                    if (msg.Subscribe != null)
                    {
                        v = _rate.OnSubscribe(now) ?? SubscribeRules.Validate(msg.Subscribe, _core.Options.MaxTiles);
                        if (v != null)
                        {
                            Close(v.CloseCode ?? CloseCodes.Violation, v.Rule);
                            return;
                        }

                        _subscribed = true;
                        lock (_gate) { _pendingSubscribe = msg.Subscribe; }
                        Wake();
                    }
                    else
                    {
                        var r = msg.Resync;
                        bool inSubscription = _keys.ContainsKey((r.GridX, r.GridY));
                        v = _rate.OnResync(now, r.GridX, r.GridY, inSubscription);
                        if (v != null)
                        {
                            Close(v.CloseCode ?? CloseCodes.RateLimit, v.Rule);
                            return;
                        }

                        if (inSubscription)
                        {
                            lock (_gate) { _pendingResync.Add((r.GridX, r.GridY)); }
                            Wake();
                        }
                    }
                }
                finally
                {
                    m.Dispose();
                }
            }
        }

        /// <summary>Starts the closing handshake; the receive loop ends when the peer answers or the socket is aborted after the grace period.</summary>
        public void Close(int code, string reason) => _socket.Close(code, reason);

        private void Wake() => _wake.Writer.TryWrite(0);

        /// <summary>A region this connection streams has something new.</summary>
        public void MarkDirty(SubRegion s)
        {
            lock (_gate) { _dirty.Add(s); }
            Wake();
        }

        /// <summary>A region appeared or went away somewhere: recheck which regions the subscription covers.</summary>
        public void MembershipChanged()
        {
            lock (_gate) { _membershipDirty = true; }
            Wake();
        }

        // ---------------- sender ----------------

        private async Task SendLoopAsync()
        {
            var ct = _stop.Token;
            var welcome = new RelayToSubscriber
            {
                Welcome = new SubscriberWelcome { MinorVersion = Constants.MinorVersion, Features = _core.Options.Features, MaxTiles = _core.Options.MaxTiles, MaxRegions = _core.Options.MaxRegions },
            };
            if (!await SendAsync(Wire.Encode(welcome), ct).ConfigureAwait(false))
            {
                return;
            }

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await _wake.Reader.WaitToReadAsync(ct).ConfigureAwait(false);
                    _wake.Reader.TryRead(out _);
                    bool more = true;
                    while (more && !ct.IsCancellationRequested)
                    {
                        more = await SendOnceAsync(ct).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // closing
            }
            catch (ChannelClosedException)
            {
                // closing
            }
            catch (Exception e)
            {
                // A relay bug must not leave a connection open without a sender.
                _core.Log.LogError(e, "Subscriber sender failed ({Error})", e.GetType().Name);
                Close(1011, "relay error"); // internal error (RFC 6455)
            }
        }

        /// <summary>Builds and sends one round of updates. True when some region still has frames waiting (another round follows at once).</summary>
        private async Task<bool> SendOnceAsync(CancellationToken ct)
        {
            Subscribe subscribe;
            List<(uint, uint)> resync;
            List<SubRegion> dirty;
            bool membership;
            lock (_gate)
            {
                subscribe = _pendingSubscribe;
                _pendingSubscribe = null;
                resync = _pendingResync.ToList();
                _pendingResync.Clear();
                dirty = _dirty.ToList();
                _dirty.Clear();
                membership = _membershipDirty;
                _membershipDirty = false;
            }

            var gone = new List<RegionGone>();
            var work = new HashSet<SubRegion>(dirty);
            int pressure = _pressureStep;
            if (_subscription != null && subscribe == null && pressure != _appliedPressureStep)
            {
                // The subscriber's own level changed: every stream takes the new parameters with its next frame.
                _appliedPressureStep = pressure;
                _context = new DeliveryContext(_context.Floor, _subscription.Kinds, pressure == 0 ? null : Ladder.ParamsOf(pressure));
                foreach (var s in _regions.Values) { work.Add(s); }
            }

            if (subscribe != null)
            {
                uint oldKinds = _subscription == null ? uint.MaxValue : _context.OwnKinds;
                bool sameArea = _subscription != null && _subscription.Zoom == subscribe.Zoom && _subscription.TileXMin == subscribe.TileXMin
                    && _subscription.TileXMax == subscribe.TileXMax && _subscription.TileYMin == subscribe.TileYMin && _subscription.TileYMax == subscribe.TileYMax;
                bool featureChanged = _subscription?.Features != subscribe.Features;
                _subscription = subscribe;
                _appliedPressureStep = pressure;
                _context = new DeliveryContext(StreamBuilder.FloorForZoom(subscribe.Zoom), subscribe.Kinds, pressure == 0 ? null : Ladder.ParamsOf(pressure));
                _floorStep = Ladder.FloorStep(subscribe.Zoom);
                membership |= !sameArea; // a kinds-only change keeps the same regions: no rescan (M-4)
                foreach (var s in _regions.Values)
                {
                    if (featureChanged || oldKinds != _context.OwnKinds)
                    {
                        s.NeedNewStream = true; // a new kinds filter starts every stream again
                    }

                    work.Add(s);
                }
            }

            if (_subscription == null)
            {
                return false;
            }

            if (membership)
            {
                Rescan(gone, work);
            }

            foreach (var key in resync)
            {
                if (_regions.TryGetValue(key, out var s))
                {
                    s.NeedNewStream = true;
                    work.Add(s);
                }
            }

            long now = RelayCore.Now;
            if (_core.Options.TileDotCap > 0 && now - _lastCapCheck >= 1000)
            {
                _lastCapCheck = now;
                CheckTileCaps(work);
            }

            var updates = new List<RegionUpdate>();
            var again = new List<SubRegion>();
            long burstBytes = 0;
            double startRate = _core.Options.StreamStartsPerSecond;
            _startTokens = Math.Min(startRate * 4, _startTokens + (now - _startTokensAt) * startRate / 1000.0);
            _startTokensAt = now;
            // Rotated each round so that, under the start budget, the same regions are not always served last (R3 N-1).
            var ordered = work.OrderBy(x => x.Key.Y).ThenBy(x => x.Key.X).ToList();
            int rotate = ordered.Count == 0 ? 0 : (int)(unchecked((uint)_round++) % (uint)ordered.Count);
            foreach (var s in ordered.Skip(rotate).Concat(ordered.Take(rotate)))
            {
                if (!_regions.TryGetValue(s.Key, out var current) || current != s)
                {
                    continue; // left the subscription in this round
                }

                // A stream start (join, Resync, new kinds filter) costs a snapshot: budgeted per connection, the rest wait (M-4). While a
                // restart waits, the stream the subscriber still shows keeps getting its frames under its own kinds, so hides and
                // removals are never delayed by the budget (R3 M-2).
                bool start = (!s.Started || s.NeedNewStream || s.OwnKinds != _context.OwnKinds) && s.Hub.View.StreamAvailable && !s.Hub.View.Stale;
                RegionUpdate u;
                if (start && _startTokens < 1)
                {
                    lock (_gate) { _deferred.Add(s); }
                    u = s.Started ? StreamBuilder.Build(s, s.Hub, new DeliveryContext(_context.Floor, s.OwnKinds, _context.Pressure), continueOld: true, now: now) : null;
                }
                else
                {
                    // Built from the region's immutable view, without its lock; the region trims its window once per tick (H-2).
                    u = StreamBuilder.Build(s, s.Hub, _context, now: now);
                    if (start && u != null)
                    {
                        _startTokens -= 1; // a retry because the view moved on (CopyLive) spends nothing (R3 N-3)
                        burstBytes += Estimate(u); // the relay's own snapshot bursts do not count as slowness (L-5)
                    }
                }

                if (s.HoldUntil > 0)
                {
                    lock (_gate) { _held.Add(s); } // a batch waits for its release time on the relay's clock (R3 M-1)
                }

                if (u != null)
                {
                    if ((_subscription.Features & _core.Options.Features) == 0 || s.Hub.View.Stale)
                    {
                        foreach (var frame in u.Frames)
                        {
                            // Orientation belongs to an appearance: without the feature (or while stale) there is none to send.
                            frame.Orientation = null;
                            if (!frame.States.Any(state => state.HasSpriteFields)) continue;
                            frame.States = frame.States.Select(state =>
                            {
                                var copy = state.Clone();
                                copy.ClearSpriteFields();
                                return copy;
                            }).ToList();
                        }
                    }
                    updates.Add(u);
                }

                if (s.MorePending)
                {
                    again.Add(s);
                }
            }

            if (gone.Count > 0 || updates.Count > 0)
            {
                var oversize = new List<(uint, uint)>();
                var messages = Split(gone, updates, oversize);
                foreach (var key in oversize)
                {
                    if (CloseLog.Allow(now)) { _core.Log.LogError("Region update over the subscriber message limit; the stream restarts"); }
                    if (_regions.TryGetValue(key, out var big))
                    {
                        big.NeedNewStream = true;
                        again.Add(big);
                    }
                }

                foreach (var message in messages)
                {
                    int excluded = (int)Math.Min(burstBytes, message.Length);
                    burstBytes -= excluded;
                    if (!await SendAsync(message, ct, message.Length - excluded).ConfigureAwait(false))
                    {
                        _stop.Cancel();
                        return false;
                    }
                }
            }

            if (again.Count > 0)
            {
                lock (_gate)
                {
                    foreach (var s in again) { _dirty.Add(s); }
                }

                return true;
            }

            return false;
        }

        /// <summary>
        /// Encodes the round as one or more messages within the relay-to-subscriber limit; one region's update is never split. An update
        /// that alone exceeds the limit cannot be built (see StreamBuilder) and is not sent: its region is listed in <paramref name="oversize"/>
        /// and starts a new stream, so nothing is skipped silently.
        /// </summary>
        private static List<byte[]> Split(List<RegionGone> gone, List<RegionUpdate> updates, List<(uint, uint)> oversize)
        {
            var result = new List<byte[]>();
            var parts = new List<(List<RegionGone> Gone, List<RegionUpdate> Updates)> { (gone, updates) };
            while (parts.Count > 0)
            {
                var (g, u) = parts[0];
                parts.RemoveAt(0);
                byte[] bytes = Wire.Encode(new RelayToSubscriber { Gone = g, Regions = u });
                if (bytes.Length <= Limits.RelayToSubscriberBytes)
                {
                    result.Add(bytes);
                    continue;
                }

                if (u.Count <= 1)
                {
                    foreach (var x in u) { oversize.Add((x.GridX, x.GridY)); }
                    if (g.Count > 0) { parts.Insert(0, (g, new List<RegionUpdate>())); }
                    continue;
                }

                int half = u.Count / 2;
                parts.Insert(0, (new List<RegionGone>(), u.Skip(half).ToList()));
                parts.Insert(0, (g, u.Take(half).ToList()));
            }

            return result;
        }

        private static long Estimate(RegionUpdate u)
        {
            long n = 32;
            foreach (var f in u.Frames) { n += 16 + f.States.Count * 12L + (f.Motion?.Length ?? 0) + (f.Aggregate?.Length ?? 0); }
            return n;
        }

        private async Task<bool> SendAsync(byte[] bytes, CancellationToken ct, int pressureBytes = -1)
        {
            bool ok = await _socket.SendAsync(bytes, ct).ConfigureAwait(false);
            if (ok)
            {
                long now = RelayCore.Now;
                lock (_sent)
                {
                    _sent.Enqueue((now, bytes.Length));
                    _sentBytesWindow += bytes.Length;
                    _pressureSent.Enqueue((now, pressureBytes < 0 ? bytes.Length : pressureBytes));
                }

                Interlocked.Increment(ref MessagesSent);
                Interlocked.Add(ref BytesSent, bytes.Length);
                _core.CountOutbound(bytes.Length);
            }

            return ok;
        }

        /// <summary>Which published regions the subscription covers: at most max_regions, chosen south to north, west to east.</summary>
        private void Rescan(List<RegionGone> gone, HashSet<SubRegion> work)
        {
            var s = _subscription;
            long step = 1L << (int)(s.Zoom - 1);
            long x0 = s.TileXMin, x1 = s.TileXMax + step - 1, y0 = s.TileYMin, y1 = s.TileYMax + step - 1;
            // The registry keeps its regions sorted south to north, west to east: no sort per Subscribe (M-4).
            var wanted = _core.Registry.Published
                .Where(h => !h.Gone && h.GridX >= x0 && h.GridX <= x1 && h.GridY >= y0 && h.GridY <= y1)
                .Take((int)Math.Min(_core.Options.MaxRegions, int.MaxValue))
                .ToHashSet();

            foreach (var sub in _regions.Values.ToList())
            {
                if (!wanted.Contains(sub.Hub) || sub.Hub.Gone)
                {
                    if (sub.Started)
                    {
                        bool producerGone = sub.Hub.Gone;
                        gone.Add(new RegionGone { GridX = sub.Hub.GridX, GridY = sub.Hub.GridY, Reason = producerGone ? 1u : 0u });
                    }

                    Detach(sub);
                    _regions.Remove(sub.Key);
                    work.Remove(sub);
                }
            }

            foreach (var h in wanted)
            {
                if (_regions.ContainsKey((h.GridX, h.GridY)))
                {
                    continue;
                }

                var sub = new SubRegion(h, this);
                _regions[sub.Key] = sub;
                _keys[sub.Key] = 0;
                if (h.Gone || !_core.TryReserveStream())
                {
                    _regions.Remove(sub.Key);
                    _keys.TryRemove(sub.Key, out _);
                    continue; // gone, or the relay-wide stream cap is reached (L-4)
                }

                h.AddSub(sub);

                work.Add(sub);
            }
        }

        private void Detach(SubRegion s)
        {
            s.Hub.RemoveSub(s);
            _core.ReleaseStream();

            if (_regions.TryGetValue(s.Key, out var current) && current == s)
            {
                _keys.TryRemove(s.Key, out _);
            }
        }

        /// <summary>
        /// The per-tile dot cap (protocol.md, "Dot caps"): beyond it, that tile's regions are sent to this subscriber as aggregates. A tile
        /// leaves the cap when its dots fall to 90% of it, so that a count at the cap does not switch every second.
        /// </summary>
        private void CheckTileCaps(HashSet<SubRegion> work)
        {
            // Nothing to cap when this subscriber is already sent aggregates (a zoom 5-8 floor or its own raised step): skip the scan (M-4).
            if (_context.Floor.AggregateCellM != 0 || (_context.Pressure?.AggregateCellM ?? 0) != 0 || (_context.Pressure?.Paused ?? false))
            {
                return;
            }

            long step = 1L << (int)(_subscription.Zoom - 1);
            int cap = _core.Options.TileDotCap;
            foreach (var tile in _regions.Values.GroupBy(s => (s.Key.X / step, s.Key.Y / step)))
            {
                int dots = 0;
                foreach (var s in tile)
                {
                    dots += s.Hub.View.LiveCount(_context.OwnKinds); // per-kind counts kept at publish: O(1)
                }

                foreach (var s in tile)
                {
                    bool capped = s.Capped ? dots * 10L > cap * 9L : dots > cap;
                    if (capped != s.Capped)
                    {
                        s.Capped = capped;
                        work.Add(s);
                    }
                }
            }
        }

        /// <summary>Watchdog: first Subscribe deadline, a send that does not complete, and the output budget (all close; levels are the quality policy's).</summary>
        public void Check(long now)
        {
            var o = _core.Options;
            if (_socket.Closing)
            {
                return;
            }

            if (!_subscribed && now - OpenedAt >= o.FirstSubscribeMs)
            {
                Close(CloseCodes.Timeout, "no subscribe");
                return;
            }

            long started = _socket.SendStartedAt;
            if (started != 0 && now - started >= o.SlowCloseMs)
            {
                if (CloseLog.Allow(now)) { _core.Log.LogInformation("Subscriber closed: socket not drained for {Seconds} s", o.SlowCloseMs / 1000); }
                Close(CloseCodes.CountLimit, "slow subscriber");
                _socket.Abort();
                return;
            }

            long window, recent;
            lock (_sent)
            {
                while (_sent.Count > 0 && now - _sent.Peek().T >= 10_000)
                {
                    _sentBytesWindow -= _sent.Dequeue().Bytes;
                }

                window = _sentBytesWindow;
                while (_pressureSent.Count > 0 && now - _pressureSent.Peek().T >= 2000) { _pressureSent.Dequeue(); }
                recent = 0;
                foreach (var (_, b) in _pressureSent) { recent += b; }
            }

            // Raise this subscriber's levels before the budget closes it: coarser while it is over most of its budget or its
            // sends stall, richer again slowly once it keeps up. The rate is the last 2 s (the close rule keeps the 10 s average), so one
            // step's effect is seen before the next 2 s step.
            if (_subscribed && o.AdaptiveQuality && _pressure.Evaluate(now, recent / 2.0, started == 0 ? 0 : now - started))
            {
                _pressureStep = Math.Max(_pressure.Step, _addressStep);
                Wake();
            }

            // Deferred stream starts go again once the budget has refilled.
            bool deferred;
            lock (_gate)
            {
                deferred = _deferred.Count > 0;
                foreach (var d in _deferred) { _dirty.Add(d); }
                _deferred.Clear();
                foreach (var h in _held.Where(x => x.HoldUntil <= now).ToList())
                {
                    _held.Remove(h);
                    _dirty.Add(h);
                    deferred = true;
                }
            }

            if (deferred)
            {
                Wake();
            }

            if (window > (long)o.OutputBytesPerSecond * 10)
            {
                if (_overBudgetSince == 0)
                {
                    _overBudgetSince = now;
                }
                else if (now - _overBudgetSince >= o.SlowCloseMs)
                {
                    if (CloseLog.Allow(now)) { _core.Log.LogInformation("Subscriber closed: over the output budget for {Seconds} s", o.SlowCloseMs / 1000); }
                    Close(CloseCodes.CountLimit, "output budget");
                }
            }
            else
            {
                _overBudgetSince = 0;
            }
        }
    }
}
