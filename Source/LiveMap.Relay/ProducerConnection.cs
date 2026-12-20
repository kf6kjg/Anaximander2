using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Anaximander.LiveMap.Relay
{
    /// <summary>
    /// One producer session (protocol.md, "Sessions and handshake"): every message is size-checked while it arrives, decoded, rate-limited
    /// and validated with <see cref="ProducerSessionModel"/>; any violation closes the session with the specified code, and a failing
    /// message changes nothing. Accepted data goes to the region as a whole message.
    /// </summary>
    internal sealed class ProducerConnection
    {
        private readonly RelayCore _core;
        private readonly object _modelGate = new object();
        private readonly ProducerSessionModel _model = new ProducerSessionModel();
        private readonly ProducerRateBudget _rate = new ProducerRateBudget();
        private ulong _features;
        private long _helloAt;
        private long _lastMessageAt;

        public ProducerConnection(RelayCore core, Guid regionId, long generation, long now)
        {
            _core = core;
            RegionId = regionId;
            Generation = generation;
            OpenedAt = now;
            _lastMessageAt = now;
        }

        /// <summary>Set once the upgrade completes; a claim exists before its socket does.</summary>
        public RelaySocket Socket { get; private set; }

        public void Attach(RelaySocket socket) => Socket = socket;
        public Guid RegionId { get; }
        public long Generation { get; }
        public long OpenedAt { get; }
        public RegionHub Hub { get; set; }
        public volatile bool HelloReceived;
        public volatile bool Active;
        public long LastMessageAt => Interlocked.Read(ref _lastMessageAt);
        public long MessagesAccepted;
        /// <summary>Bytes of producer messages received (the policy's inbound gauge).</summary>
        public long BytesReceived;

        private uint _newestSentSeq;
        private uint _lastNamedSeq;
        private int _currentStep = -1;

        /// <summary>The ladder step of the newest control sent (-1 before the hello).</summary>
        public int CurrentStep => Volatile.Read(ref _currentStep);

        /// <summary>A control is in flight until a data message names it (the acknowledgement); the relay sends at most one at a time.</summary>
        public bool ControlInFlight => Volatile.Read(ref _lastNamedSeq) < Volatile.Read(ref _newestSentSeq);

        /// <summary>A live session holds its region against a takeover: open, and a message within the takeover silence.</summary>
        public bool IsLive(long now) => Socket != null && !Socket.Closing && Socket.State == System.Net.WebSockets.WebSocketState.Open
            && now - LastMessageAt < _core.Options.TakeoverSilenceMs;

        public async Task RunAsync()
        {
            bool clean = false;
            try
            {
                while (true)
                {
                    // Not cancelled: closing happens through the WebSocket closing handshake (RelaySocket.Close).
                    var m = await Socket.ReceiveAsync(Limits.ProducerMessageBytes, CancellationToken.None).ConfigureAwait(false);
                    try
                    {
                        if (m.Kind == ReceivedKind.Close)
                        {
                            // A clean close by the producer itself (1000 or 1001) ends the region at once; anything else leaves it stale.
                            clean = Socket.CloseCodeSent == null && (m.CloseStatus == CloseCodes.Normal || m.CloseStatus == CloseCodes.GoingAway);
                            return;
                        }

                        if (m.Kind == ReceivedKind.Failed)
                        {
                            return;
                        }

                        if (m.Kind == ReceivedKind.Text)
                        {
                            Fail(CloseCodes.Text, "text message");
                            return;
                        }

                        if (m.Kind == ReceivedKind.TooBig)
                        {
                            Fail(CloseCodes.TooBig, "message too big");
                            return;
                        }

                        long now = RelayCore.Now;
                        Interlocked.Exchange(ref _lastMessageAt, now);
                        Interlocked.Add(ref BytesReceived, m.Length);
                        _core.CountInbound(m.Length);
                        if (!Wire.TryDecode<ProducerMessage>(m.Data, out var msg, out var v))
                        {
                            Fail(v.CloseCode ?? CloseCodes.Violation, v.Rule);
                            return;
                        }

                        // Limits, then the session model.
                        if (msg.Data != null)
                        {
                            foreach (var frame in msg.Data.Frames)
                            foreach (var state in frame.States)
                            {
                                if (state.SpriteReference != null || (_features == 0 && state.HasSpriteFields))
                                {
                                    Fail(CloseCodes.Violation, "unnegotiated or public sprite fields");
                                    return;
                                }
                            }
                            long pause = Interlocked.Exchange(ref _pendingPause, 0);
                            if (pause > 0) { _rate.Forgive(pause); }
                            v = _rate.OnDataMessage(now, _helloAt == 0 ? now : _helloAt, msg.Data);
                            if (v != null)
                            {
                                Fail(v.CloseCode ?? CloseCodes.RateLimit, v.Rule);
                                return;
                            }
                        }

                        lock (_modelGate)
                        {
                            // The control deadline (2 s plus one frame interval of the older control) runs with the configured grace on top:
                            // the model only uses this clock for that deadline.
                            v = _model.OnProducerMessage(msg, now - _core.Options.DeadlineGraceMs);
                        }

                        if (v != null)
                        {
                            Fail(v.CloseCode ?? CloseCodes.Violation, v.Rule);
                            return;
                        }

                        if (msg.Hello != null)
                        {
                            _features = msg.Hello.Features & _core.Options.Features;
                            HelloReceived = true;
                            _helloAt = now;
                            if (!_core.Registry.Activate(this, msg.Hello))
                            {
                                _core.Log.LogInformation("Producer for region {Region} refused: grid ({X},{Y}) is held by another region", RegionId, msg.Hello.GridX, msg.Hello.GridY);
                                Fail(CloseCodes.GridConflict, "grid coordinates held by another region");
                                return;
                            }

                            // The first control is the region's current step under the policy (what its subscribers need now). The session is
                            // Active only once its hello is registered and sent, so no policy control can race it (L-2).
                            int step = _core.InitialStep(RegionId);
                            var hello = new RelayMessage
                            {
                                Hello = new RelayHello { MinorVersion = Constants.MinorVersion, Features = _features, Control = Ladder.ControlFor(step, 1, _core.Options.InitialControl) },
                            };
                            if (!await SendRelayMessageAsync(hello).ConfigureAwait(false))
                            {
                                return;
                            }

                            Volatile.Write(ref _currentStep, step);
                            Interlocked.Exchange(ref _lastControlAt, RelayCore.Now);
                            Active = true;

                            _core.Log.LogInformation("Producer session for region {Region} at grid ({X},{Y}), software {Software}",
                                RegionId, msg.Hello.GridX, msg.Hello.GridY, LogText.Untrusted(msg.Hello.Software));
                        }
                        else
                        {
                            Interlocked.Increment(ref MessagesAccepted);
                            Volatile.Write(ref _lastNamedSeq, Math.Max(Volatile.Read(ref _lastNamedSeq), msg.Data.ControlSeq));
                            if (!Hub.Accept(Generation, msg.Data, m.Length, now, out var notify))
                            {
                                Fail(CloseCodes.CountLimit, "delay buffer full");
                                return;
                            }

                            RelayCore.Wake(notify);
                        }
                    }
                    finally
                    {
                        m.Dispose();
                    }
                }
            }
            finally
            {
                await Socket.ReceiveEndedAsync().ConfigureAwait(false);
                if (Active)
                {
                    _core.Log.LogInformation("Producer session for region {Region} ended ({How})", RegionId,
                        clean ? "clean close" : Socket.CloseCodeSent is int code ? "closed by the relay with " + code : "connection lost");
                }

                _core.Registry.End(this, clean, RelayCore.Now);
            }
        }

        private void Fail(int code, string rule)
        {
            _core.Log.LogInformation("Producer for region {Region} closed {Code} ({Rule})", RegionId, code, rule);
            Socket.Close(code, rule);
        }

        /// <summary>
        /// Sends a control (the plumbing the quality decisions use). The session model checks it first (strictly increasing, in range),
        /// so later producer messages are checked against exactly what was sent. False when it was not sent.
        /// </summary>
        public Task<bool> SendControlAsync(Control control)
        {
            if (!Active)
            {
                return Task.FromResult(false);
            }

            var c = control.Clone();
            lock (_modelGate)
            {
                c.ControlSeq = Math.Max(c.ControlSeq, _newestSentSeq + 1);
            }

            return SendRelayMessageAsync(new RelayMessage { Control = c });
        }

        /// <summary>Sends the control of a ladder step (the policy's output).</summary>
        public async Task<bool> SendStepAsync(int step)
        {
            if (!Active)
            {
                return false;
            }

            bool sent = await SendControlAsync(Ladder.ControlFor(step, 0, _core.Options.InitialControl)).ConfigureAwait(false);
            if (sent)
            {
                // Only a control the session model accepted and the socket took counts as the producer's step (L-2).
                Volatile.Write(ref _currentStep, step);
                Interlocked.Exchange(ref _lastControlAt, RelayCore.Now);
            }

            return sent;
        }

        private long _lastControlAt;
        private long _pendingPause;

        /// <summary>The relay did not run for this long (suspend or stall): credited to this session's rate budget at its next message (R3 M-5).</summary>
        public void ReportPause(long pauseMs) => Interlocked.Add(ref _pendingPause, pauseMs);

        /// <summary>When the newest control (or the hello) was sent, on the relay's clock.</summary>
        public long LastControlAt => Interlocked.Read(ref _lastControlAt);

        /// <summary>Controls the session model still keeps (bounded by the controls in flight, M-2).</summary>
        public int RetainedControls { get { lock (_modelGate) { return _model.RetainedControls; } } }

        private async Task<bool> SendRelayMessageAsync(RelayMessage message)
        {
            byte[] bytes = Wire.Encode(message);
            if (bytes.Length > Limits.RelayToProducerBytes)
            {
                _core.Log.LogError("Relay message to region {Region} over the 4,096-byte limit; not sent", RegionId);
                return false;
            }

            Violation v;
            lock (_modelGate)
            {
                v = _model.OnRelayMessage(message, RelayCore.Now);
                if (v == null)
                {
                    _newestSentSeq = message.Hello?.Control.ControlSeq ?? message.Control.ControlSeq;
                    if (message.Hello != null) { _lastNamedSeq = _newestSentSeq; } // the hello's control needs no acknowledgement
                }
            }

            if (v != null)
            {
                _core.Log.LogError("Relay message to region {Region} refused by the session model ({Rule}); not sent", RegionId, v.Rule);
                return false;
            }

            return await Socket.SendAsync(bytes, CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>Watchdog: hello deadline and producer silence (4003).</summary>
        public void Check(long now)
        {
            if (Socket.Closing)
            {
                return;
            }

            if (!HelloReceived && now - OpenedAt >= _core.Options.HelloTimeoutMs)
            {
                Fail(CloseCodes.Timeout, "hello deadline");
            }
            else if (HelloReceived && now - LastMessageAt >= _core.Options.ProducerSilenceMs)
            {
                Fail(CloseCodes.Timeout, "producer silent");
            }
        }

        /// <summary>The newest control sent in this session (for tests and the quality policy).</summary>
        public Control NewestControl
        {
            get { lock (_modelGate) { return _model.NewestControl?.Clone(); } }
        }
    }
}
