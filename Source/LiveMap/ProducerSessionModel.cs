using System;
using System.Collections.Generic;

namespace Anaximander.LiveMap
{
    /// <summary>
    /// The relay's model of one producer session (protocol.md, "Sessions and handshake", "Processing a frame", "Mode changes",
    /// "Control channel"): validates every producer message and relay-to-producer message in order and keeps the current live set.
    /// A message that violates a rule changes nothing (the relay keeps no partial state from the failing message).
    /// </summary>
    public sealed class ProducerSessionModel
    {
        private enum Stage { AwaitHello, AwaitRelayHello, Active }

        private Stage _stage = Stage.AwaitHello;
        private readonly Dictionary<uint, Control> _controls = new Dictionary<uint, Control>();
        private readonly Dictionary<uint, long> _controlSentAt = new Dictionary<uint, long>();
        private uint _newestControlSeq;
        private uint _lastNamedControlSeq;
        private Params _previousEffective;

        public ProducerHello Hello { get; private set; }
        public ulong LastMessageSeq { get; private set; }
        public StreamModel Stream { get; private set; } = new StreamModel();
        public bool Active => _stage == Stage.Active;

        /// <summary>The control with the given sequence number, if the relay sent it in this session.</summary>
        public Control ControlBySeq(uint seq) => _controls.TryGetValue(seq, out var c) ? c : null;
        public Control NewestControl => ControlBySeq(_newestControlSeq);

        /// <summary>How many sent controls the session still keeps (only those that can still be named).</summary>
        public int RetainedControls => _controls.Count;

        /// <summary>Validates a producer hello (handshake rules).</summary>
        public static Violation ValidateHello(ProducerHello h)
        {
            if (h.RegionSizeM != Constants.RegionSizeM)
            {
                return Violation.Semantic("hello-region-size", "region_size_m must be 256");
            }

            if (h.SessionNonce == 0)
            {
                return Violation.Semantic("hello-nonce", "session_nonce must be nonzero");
            }

            if ((h.SoftwareBytes?.Length ?? 0) > Limits.SoftwareBytes)
            {
                return Violation.Semantic("hello-software", "software over 64 bytes");
            }

            return null;
        }

        /// <summary>A message from the producer.</summary>
        /// <param name="nowMs">The relay's monotonic clock, used only for the control deadline when given.</param>
        public Violation OnProducerMessage(ProducerMessage m, long? nowMs = null)
        {
            var v = Wire.CheckBody(m);
            if (v != null)
            {
                return v;
            }

            return m.Hello != null ? OnHello(m.Hello) : OnData(m.Data, nowMs);
        }

        public Violation OnHello(ProducerHello h)
        {
            if (_stage != Stage.AwaitHello)
            {
                return Violation.Semantic("second-hello", "second hello");
            }

            var v = ValidateHello(h);
            if (v != null)
            {
                return v;
            }

            Hello = h;
            _stage = Stage.AwaitRelayHello;
            return null;
        }

        /// <summary>A message the relay sends to the producer (its hello with the initial control, later controls). Returns a violation when the relay itself would break a rule.</summary>
        public Violation OnRelayMessage(RelayMessage m, long nowMs = 0)
        {
            var v = Wire.CheckBody(m);
            if (v != null)
            {
                return v;
            }

            if (m.Hello != null)
            {
                if (_stage != Stage.AwaitRelayHello)
                {
                    return Violation.Semantic("relay-hello-order", "the relay's hello answers the producer's hello exactly once");
                }

                v = RegisterControl(m.Hello.Control, nowMs);
                if (v != null)
                {
                    return v;
                }

                _stage = Stage.Active;
                return null;
            }

            if (_stage != Stage.Active)
            {
                return Violation.Semantic("control-before-hello", "a control before the relay's hello");
            }

            return RegisterControl(m.Control, nowMs);
        }

        private Violation RegisterControl(Control c, long nowMs)
        {
            var v = ParamsRules.ValidateControl(c);
            if (v != null)
            {
                return v;
            }

            if (c.ControlSeq <= _newestControlSeq)
            {
                return Violation.Semantic("control-goes-back", "control_seq must strictly increase");
            }

            _controls[c.ControlSeq] = c.Clone();
            _controlSentAt[c.ControlSeq] = nowMs;
            _newestControlSeq = c.ControlSeq;
            return null;
        }

        public Violation OnData(RegionData d, long? nowMs = null)
        {
            if (_stage != Stage.Active)
            {
                return Violation.Semantic("data-before-relay-hello", "data before the relay's hello");
            }

            if (d.MessageSeq != LastMessageSeq + 1)
            {
                return Violation.Semantic("message-seq", "message_seq not consecutive");
            }

            var e = d.Effective;
            if (e == null)
            {
                return Violation.Semantic("effective-missing", "effective is required");
            }

            var v = ParamsRules.ValidateRanges(e);
            if (v != null)
            {
                return v;
            }

            // Going back is checked first: controls older than the last named one are forgotten (review 02, M-2), so a lookup would
            // call them unknown.
            if (d.ControlSeq < _lastNamedControlSeq)
            {
                return Violation.Semantic("control-goes-back", "control_seq must not decrease");
            }

            if (!_controls.TryGetValue(d.ControlSeq, out var control))
            {
                return Violation.Semantic("control-unknown", "control_seq names no control the relay sent");
            }

            if (nowMs.HasValue)
            {
                // Deadline: a message still naming an older control 2 s plus one frame interval of the older control after the newer one was sent.
                foreach (var kv in _controlSentAt)
                {
                    if (kv.Key > d.ControlSeq && nowMs.Value - kv.Value > 2000 + _controls[d.ControlSeq].Params.FrameIntervalMs)
                    {
                        return Violation.Semantic("control-deadline", "message still names an older control after the deadline");
                    }
                }
            }

            v = ParamsRules.CheckAgainstControl(e, control.Params);
            if (v != null)
            {
                return v;
            }

            if (d.Frames.Count > e.FramesPerMessage)
            {
                return Violation.Semantic("too-many-frames", "more frames than frames_per_message");
            }

            var mode = ParamsRules.ModeOf(e);
            if (mode == ParamsRules.Mode.Paused && d.Frames.Count > 0)
            {
                return Violation.Semantic("paused-with-frames", "a paused message has no frames");
            }

            if (d.Frames.Count == 0 && mode != ParamsRules.Mode.Paused)
            {
                // A message whose mode, kinds or layout differ from the previous message's carries at least one frame, unless it enters pause.
                // The first message of a session has nothing to differ from: a heartbeat may open a session whose first batch is still filling (gap B-04).
                bool changed = _previousEffective != null
                    && (ParamsRules.ModeOf(_previousEffective) != mode
                        || _previousEffective.Kinds != e.Kinds
                        || _previousEffective.Layout != e.Layout);
                if (changed)
                {
                    return Violation.Semantic("mode-change-needs-frame", "a message whose mode, kinds or layout changed must carry at least one frame");
                }
            }

            var next = Stream.Clone();
            if (mode == ParamsRules.Mode.Paused)
            {
                next.EnterPause();
            }

            var ctx = new FrameContext
            {
                Leg = Leg.Producer,
                AllowedKinds = e.Kinds,
                StateMinIntervalMs = control.StateMinIntervalMs,
                MaxEntities = control.MaxEntities,
            };
            foreach (var f in d.Frames)
            {
                v = next.ApplyFrame(f, e, ctx);
                if (v != null)
                {
                    return v;
                }
            }

            Stream = next;
            LastMessageSeq = d.MessageSeq;
            _lastNamedControlSeq = d.ControlSeq;
            // Naming never goes back, so a control older than the one just named can never be named again: forget it, keeping the history
            // bounded by the controls in flight (review 02, M-2).
            if (_controls.Count > 1)
            {
                foreach (uint old in new List<uint>(_controls.Keys))
                {
                    if (old < d.ControlSeq)
                    {
                        _controls.Remove(old);
                        _controlSentAt.Remove(old);
                    }
                }
            }
            _previousEffective = e.Clone();
            return null;
        }

        /// <summary>Test and tooling hook: starts a session in the middle, as the vectors' "mid-session" context describes.</summary>
        public static ProducerSessionModel ActiveWith(Control control, ulong lastMessageSeq, StreamModel stream, Params previousEffective)
        {
            var m = new ProducerSessionModel { _stage = Stage.Active, LastMessageSeq = lastMessageSeq, Stream = stream, _previousEffective = previousEffective };
            m._controls[control.ControlSeq] = control.Clone();
            m._controlSentAt[control.ControlSeq] = 0;
            m._newestControlSeq = control.ControlSeq;
            m._lastNamedControlSeq = control.ControlSeq;
            return m;
        }
    }
}
