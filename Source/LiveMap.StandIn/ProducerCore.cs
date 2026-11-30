using System;
using System.Collections.Generic;
using System.Linq;
using Anaximander.LiveMap.Visibility;

namespace Anaximander.LiveMap.StandIn
{
    /// <summary>A message built but not yet handed to the socket. Its numbers are assigned at hand-over.</summary>
    public sealed class Draft
    {
        public Params Effective { get; set; }
        public uint ControlSeq { get; set; }
        public List<BuiltFrame> Frames { get; } = new List<BuiltFrame>();
        /// <summary>The message that enters pause: not droppable like a heartbeat, the relay has to learn of it.</summary>
        public bool IsPause { get; set; }
    }

    public sealed class ProducerCoreOptions
    {
        public IIndexSource Indices { get; set; }
        /// <summary>The producer's own further restrictions (its frame budget): the effective parameters are the less rich of these and the control's.</summary>
        public Params SelfLimit { get; set; }
        /// <summary>A message at least this often, a heartbeat when no frames are due (the protocol's bound is 5 s).</summary>
        public int HeartbeatPeriodMs { get; set; } = 4000;
    }

    /// <summary>
    /// The producer's logic without a socket or a clock: feed it the relay's messages and samples with explicit times, take messages out.
    /// Applies controls at the next frame, batches frames, ends batches early where the protocol lets it, keeps at most one message waiting
    /// (older ones are discarded and healed by a snapshot), sends heartbeats, switches itself to aggregate over the dot cap and back.
    /// </summary>
    public sealed class ProducerCore
    {
        private readonly ProducerCoreOptions _options;
        private Control _control;
        private Control _pendingControl;
        private long _pendingControlAt;
        private readonly List<BuiltFrame> _batch = new List<BuiltFrame>();
        private Params _batchEffective;
        private uint _batchControlSeq;
        private Draft _waiting;
        private long? _lastFrameT;
        private long _lastHandoverT;
        private ulong _messageSeq;
        private ulong _frameSeq;
        private bool _capAggregate;
        private long? _belowSince;
        private Params _lastFrameEffective;
        private Params _lastNamedEffective;
        private uint _lastNamedControlSeq;
        private bool _paused;
        private long _controlReceivedAt;
        private uint _lastDraftControlSeq;

        public ProducerCore(ProducerCoreOptions options = null)
        {
            _options = options ?? new ProducerCoreOptions();
            Engine = new ProducerEngine(_options.Indices);
        }

        public ProducerEngine Engine { get; }
        public Params SelfLimit { get => _options.SelfLimit; set => _options.SelfLimit = value; }
        public Control Control => _control;
        public bool HasWaiting => _waiting != null;
        public bool CapAggregate => _capAggregate;
        public int DiscardedMessages { get; private set; }
        public ulong MessagesTaken => _messageSeq;
        public Params LastEffective => _lastFrameEffective;

        // ---- the relay's messages ----

        public Violation OnRelayHello(RelayHello h, long nowMs)
        {
            var v = ParamsRules.ValidateControl(h.Control);
            if (v != null)
            {
                return v;
            }

            _control = h.Control.Clone();
            _lastDraftControlSeq = _control.ControlSeq; // the initial control has no older control to be late against
            _lastHandoverT = nowMs;
            return null;
        }

        /// <summary>A control: strictly increasing, in range (otherwise the producer closes with 4000). It applies at the next frame.</summary>
        public Violation OnControl(Control c, long nowMs)
        {
            var v = ParamsRules.ValidateControl(c);
            if (v != null)
            {
                return v;
            }

            if (_control == null || c.ControlSeq <= Math.Max(_control.ControlSeq, _pendingControl?.ControlSeq ?? 0))
            {
                return Violation.Semantic("control-goes-back", "control_seq must strictly increase");
            }

            _pendingControl = c.Clone();
            _pendingControlAt = nowMs;
            return null;
        }

        // ---- time ----

        public void Tick(long nowMs, Func<Sample> sampler)
        {
            if (_control == null)
            {
                return;
            }

            ApplyPendingControl(nowMs);
            var baseEffective = Compose(_control.Params, capAggregate: false);
            if (baseEffective.Paused)
            {
                EnterPauseIfNeeded(nowMs, baseEffective);
                Heartbeat(nowMs);
                return;
            }

            if (_paused)
            {
                _paused = false;
                if (_waiting != null && _waiting.IsPause)
                {
                    _waiting = null; // the relay never learnt of the pause: nothing to undo
                }
            }

            // Frames are spaced by the smaller of the interval the last frame was produced with and the one now in force, so the first frame under a
            // slower control follows within the old interval (the relay checks 0.9 x that smaller interval; gap B-13).
            long interval = _lastFrameEffective == null ? baseEffective.FrameIntervalMs : Math.Min(_lastFrameEffective.FrameIntervalMs, baseEffective.FrameIntervalMs);
            long due = _lastFrameT == null ? 0 : _lastFrameT.Value + interval;
            if (nowMs >= due)
            {
                Sample sample = sampler();
                Params e = DecideEffective(nowMs, sample);
                if (_batchEffective != null && (!_batchEffective.ValueEquals(e) || _batchControlSeq != _control.ControlSeq))
                {
                    FlushBatch(early: true);
                }

                // A message still waiting is stale: replace, do not queue. The frame after a discard is a snapshot.
                if (_waiting != null)
                {
                    DiscardUnsent();
                }

                var saved = Engine.Save();
                var built = Engine.Build(nowMs, sample, e, _control);
                if (built != null && built.UrgentHide && (_waiting != null || _batch.Count > 0)
                    && Engine.SnapshotAllowedAfterDiscard(nowMs, _control.StateMinIntervalMs, e.Layout))
                {
                    // The hide must go out at once: drop what is unsent and send the authoritative snapshot, which no longer holds the entity.
                    Engine.Restore(saved);
                    DiscardUnsent();
                    built = Engine.Build(nowMs, sample, e, _control);
                }

                if (built != null)
                {
                    _lastFrameT = nowMs;
                    _lastFrameEffective = e;
                    _batchEffective = e;
                    _batchControlSeq = _control.ControlSeq;
                    _batch.Add(built);
                    if (_batch.Count >= e.FramesPerMessage)
                    {
                        FlushBatch();
                    }
                    else if (built.UrgentHide)
                    {
                        FlushBatch(early: true); // a hide caused by an opt-out goes out at once
                    }
                    else if (BatchBytes() >= MaxBatchBytes)
                    {
                        FlushBatch(early: true); // stay within the producer message limit
                    }
                }
            }

            // A control is named within a second of its arrival: a batch still filling under it ends early.
            if (_batch.Count > 0 && _batchControlSeq == _control.ControlSeq && _lastDraftControlSeq < _control.ControlSeq && nowMs - _controlReceivedAt >= 1000)
            {
                FlushBatch(early: true);
            }

            Heartbeat(nowMs);
        }

        /// <summary>Ends the current batch now (shutdown, or the host wants everything out).</summary>
        public void Flush() => FlushBatch(early: true);

        /// <summary>A conservative size, in bytes, of the frames of the batch being filled (states, motion, aggregate and per-frame overhead).</summary>
        private int BatchBytes()
        {
            int n = 64;
            foreach (var b in _batch)
            {
                n += 24 + b.Frame.States.Count * 24 + (b.Frame.Motion?.Length ?? 0) + (b.Frame.Aggregate?.Length ?? 0);
            }

            return n;
        }

        /// <summary>A batch ends early before it can pass the 262,144-byte producer message limit.</summary>
        private const int MaxBatchBytes = 200_000;

        private void ApplyPendingControl(long nowMs)
        {
            if (_pendingControl == null)
            {
                return;
            }

            FlushBatch(early: true); // a control ends the current batch; the next frame names it
            if (_waiting != null && _waiting.Frames.Count == 0 && !_waiting.IsPause)
            {
                _waiting = null; // a heartbeat still waiting names the previous control: drop it, a fresh one follows
            }

            _control = _pendingControl;
            _controlReceivedAt = _pendingControlAt;
            _pendingControl = null;
        }

        private Params Compose(Params control, bool capAggregate)
        {
            var e = _options.SelfLimit == null ? control.Clone() : ParamsRules.Combine(control, _options.SelfLimit);
            if (capAggregate && e.AggregateCellM == 0)
            {
                e.AggregateCellM = 32;
            }

            return e;
        }

        private Params DecideEffective(long nowMs, Sample sample)
        {
            var e0 = Compose(_control.Params, false);
            if (e0.AggregateCellM == 0)
            {
                int shown = ProducerEngine.CountShown(sample, e0.Kinds);
                if (!_capAggregate && shown > _control.MaxEntities)
                {
                    _capAggregate = true;
                    _belowSince = null;
                }
                else if (_capAggregate)
                {
                    if (shown <= 0.9 * _control.MaxEntities)
                    {
                        _belowSince ??= nowMs;
                        if (nowMs - _belowSince.Value >= 10_000)
                        {
                            _capAggregate = false;
                            _belowSince = null;
                        }
                    }
                    else
                    {
                        _belowSince = null;
                    }
                }
            }
            else
            {
                _capAggregate = false;
            }

            return Compose(_control.Params, _capAggregate);
        }

        private void EnterPauseIfNeeded(long nowMs, Params paused)
        {
            if (_paused)
            {
                if (_waiting != null && _waiting.IsPause && _waiting.ControlSeq != _control.ControlSeq)
                {
                    _waiting = new Draft { Effective = paused.Clone(), ControlSeq = _control.ControlSeq, IsPause = true }; // name the newest control
                }

                return;
            }

            FlushBatch(early: true);
            if (_waiting != null)
            {
                DiscardUnsent();
            }

            Engine.EnterPause();
            _paused = true;
            _lastFrameEffective = paused;
            _waiting = new Draft { Effective = paused.Clone(), ControlSeq = _control.ControlSeq, IsPause = true };
        }

        private void Heartbeat(long nowMs)
        {
            if (_waiting != null || nowMs - _lastHandoverT < _options.HeartbeatPeriodMs)
            {
                return;
            }

            if (_lastNamedEffective == null)
            {
                // Nothing handed over yet and the first batch is still filling: open the session with a heartbeat that names what the frames will use.
                _waiting = new Draft { Effective = (_batchEffective ?? Compose(_control.Params, _capAggregate)).Clone(), ControlSeq = _batchEffective != null ? _batchControlSeq : _control.ControlSeq };
                return;
            }

            // Name the newest control when that changes no mode, kinds or layout (those need a frame); otherwise keep the previous one.
            var e = Compose(_control.Params, _capAggregate);
            bool same = ParamsRules.ModeOf(e) == ParamsRules.ModeOf(_lastNamedEffective) && e.Kinds == _lastNamedEffective.Kinds && e.Layout == _lastNamedEffective.Layout;
            if (!same && _batch.Count > 0 && _batchControlSeq == _control.ControlSeq)
            {
                FlushBatch(early: true); // frames under the newest control are ready: send them rather than a heartbeat that names an older control
                if (_waiting != null) { return; }
            }

            _waiting = same
                ? new Draft { Effective = e, ControlSeq = _control.ControlSeq }
                : new Draft { Effective = _lastNamedEffective.Clone(), ControlSeq = _lastNamedControlSeq };
        }

        private void FlushBatch(bool early = false)
        {
            if (_batch.Count == 0)
            {
                return;
            }

            if (_waiting != null && _waiting.Frames.Count == 0)
            {
                _waiting = null; // a waiting heartbeat (or pause message: the frames are about to resume dots) is simply replaced
            }

            if (_waiting != null)
            {
                DiscardUnsent(); // a message with frames is still waiting: replace, do not queue; this batch is relative to it, so it goes too
                return;
            }

            var d = new Draft { Effective = _batchEffective.Clone(), ControlSeq = _batchControlSeq };
            _lastDraftControlSeq = Math.Max(_lastDraftControlSeq, _batchControlSeq);
            d.Frames.AddRange(_batch);
            _batch.Clear();
            _waiting = d;
        }

        /// <summary>Drops every unsent message and frame; the next frame will be a snapshot.</summary>
        public void DiscardUnsent()
        {
            bool lost = _batch.Count > 0 || (_waiting != null && _waiting.Frames.Count > 0);
            bool lostNewEpoch = _batch.Any(b => b.NewEpoch) || (_waiting?.Frames.Any(b => b.NewEpoch) ?? false);
            if (_waiting != null)
            {
                DiscardedMessages++;
            }

            _waiting = null;
            _batch.Clear();
            Engine.OnDiscarded(lost, lostNewEpoch);
        }

        // ---- output ----

        /// <summary>Hands the waiting message to the socket: assigns message_seq and frame_seq now, so a discarded message leaves no gap.</summary>
        public RegionData TakeMessage(long nowMs)
        {
            if (_waiting == null)
            {
                return null;
            }

            var d = _waiting;
            _waiting = null;
            var data = new RegionData { MessageSeq = ++_messageSeq, ControlSeq = d.ControlSeq, Effective = d.Effective };
            var mode = ParamsRules.ModeOf(d.Effective);
            foreach (var b in d.Frames)
            {
                b.Frame.FrameSeq = ++_frameSeq;
                data.Frames.Add(b.Frame);
                Engine.OnHandedOver(b.Frame, mode, d.Effective.Layout);
            }

            if (d.Frames.Count == 0 && mode == ParamsRules.Mode.Paused)
            {
                Engine.OnPauseHandedOver();
            }

            _lastHandoverT = nowMs;
            _lastNamedEffective = d.Effective;
            _lastNamedControlSeq = d.ControlSeq;
            return data;
        }
    }
}
