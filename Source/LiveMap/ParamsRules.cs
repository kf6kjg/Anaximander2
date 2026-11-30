using System;

namespace Anaximander.LiveMap
{
    /// <summary>Parameter ranges, the quality level and the comparison rules of the control channel (protocol.md, "Control channel and quality ladder").</summary>
    public static class ParamsRules
    {
        public const uint DefaultFrameIntervalMs = 200;

        /// <summary>Validates the ranges of <see cref="Params"/> ("outside them is 4000"). Kinds 0 is allowed only when paused.</summary>
        public static Violation ValidateRanges(Params p)
        {
            if (p == null)
            {
                return Violation.Semantic("params-missing", "params are required");
            }

            if (p.FrameIntervalMs < 100 || p.FrameIntervalMs > 10_000)
            {
                return Violation.Semantic("params-frame-interval", "frame_interval_ms out of range");
            }

            if (p.FramesPerMessage < 1 || p.FramesPerMessage > 10)
            {
                return Violation.Semantic("params-frames-per-message", "frames_per_message out of range");
            }

            if (p.Layout != Layout.Full && p.Layout != Layout.Coarse)
            {
                return Violation.Semantic("params-layout", "unknown layout");
            }

            if (p.Kinds > 15 || (p.Kinds == 0 && !p.Paused))
            {
                return Violation.Semantic("params-kinds", "kinds out of range");
            }

            if (p.AggregateCellM != 0 && p.AggregateCellM != 16 && p.AggregateCellM != 32 && p.AggregateCellM != 64)
            {
                return Violation.Semantic("params-aggregate-cell", "aggregate_cell_m not 0/16/32/64");
            }

            return null;
        }

        /// <summary>Validates a control: params and the four scalar ranges, and control_seq at least 1.</summary>
        public static Violation ValidateControl(Control c)
        {
            if (c == null)
            {
                return Violation.Semantic("control-missing", "control is required");
            }

            if (c.ControlSeq < 1)
            {
                return Violation.Semantic("control-seq", "control_seq must be at least 1");
            }

            var v = ValidateRanges(c.Params);
            if (v != null)
            {
                return v;
            }

            if (c.SnapshotIntervalFrames < 1 || c.SnapshotIntervalFrames > 600)
            {
                return Violation.Semantic("control-snapshot-interval", "snapshot_interval_frames out of range");
            }

            if (c.StateMinIntervalMs < 250 || c.StateMinIntervalMs > 10_000)
            {
                return Violation.Semantic("control-state-min-interval", "state_min_interval_ms out of range");
            }

            if (c.MaxEntities < 1 || c.MaxEntities > 4096)
            {
                return Violation.Semantic("control-max-entities", "max_entities above 4096 (or zero); the producer closes the connection");
            }

            if (c.RotationIntervalS < 60 || c.RotationIntervalS > 3600)
            {
                return Violation.Semantic("control-rotation-interval", "rotation_interval_s out of range");
            }

            return null;
        }

        public enum Mode { None, Dots, Aggregate, Paused }

        public static Mode ModeOf(Params p) => p.Paused ? Mode.Paused : p.AggregateCellM != 0 ? Mode.Aggregate : Mode.Dots;

        /// <summary>The level is a function of the parameters (first match from the top).</summary>
        public static uint Level(Params p)
        {
            if (p.Paused) { return 6; }
            if (p.AggregateCellM != 0) { return 5; }
            if (p.Kinds != 15) { return 4; }
            if (p.FrameIntervalMs > 200) { return 3; }
            if (p.Layout == Layout.Coarse) { return 2; }
            if (p.FramesPerMessage > 1) { return 1; }
            return 0;
        }

        /// <summary>
        /// Whether effective parameters may be sent against a control: they may be the same or less rich, never richer
        /// (the table in protocol.md). Returns the first rule broken, or null.
        /// </summary>
        public static Violation CheckAgainstControl(Params effective, Params control)
        {
            if (effective.FrameIntervalMs < control.FrameIntervalMs)
            {
                return Violation.Semantic("richer-interval", "richer than the named control (frame interval)");
            }

            if (effective.FramesPerMessage < control.FramesPerMessage)
            {
                return Violation.Semantic("richer-frames-per-message", "frames_per_message below the control's (more messages than allowed)");
            }

            if (effective.Layout < control.Layout)
            {
                return Violation.Semantic("richer-layout", "richer than the named control (layout)");
            }

            if ((effective.Kinds & ~control.Kinds) != 0)
            {
                return Violation.Semantic("richer-kinds", "richer than the named control (kinds not a subset)");
            }

            if (control.AggregateCellM != 0)
            {
                if (effective.AggregateCellM < control.AggregateCellM)
                {
                    return Violation.Semantic("richer-aggregate", "richer than the named control (finer cells)");
                }
            }
            else if (effective.AggregateCellM == 16)
            {
                return Violation.Semantic("producer-aggregate-16", "a producer's own aggregation never uses 16 m cells");
            }

            if (control.Paused && !effective.Paused)
            {
                return Violation.Semantic("richer-paused", "richer than the named control (control says paused)");
            }

            return null;
        }

        /// <summary>The parameters a subscriber receives: per field the less rich of the producer's effective value and the zoom floor's.</summary>
        public static Params Combine(Params producer, Params floor)
        {
            uint cell = producer.AggregateCellM == 0 ? floor.AggregateCellM
                : floor.AggregateCellM == 0 ? producer.AggregateCellM
                : Math.Max(producer.AggregateCellM, floor.AggregateCellM);
            return new Params
            {
                FrameIntervalMs = Math.Max(producer.FrameIntervalMs, floor.FrameIntervalMs),
                FramesPerMessage = Math.Max(producer.FramesPerMessage, floor.FramesPerMessage),
                Layout = Math.Max(producer.Layout, floor.Layout),
                Kinds = producer.Kinds & floor.Kinds,
                AggregateCellM = cell,
                Paused = producer.Paused || floor.Paused,
            };
        }
    }

    /// <summary>The default relay ladder (provisional) and zoom floor (protocol.md): relay policy, here for the stand-in and tests.</summary>
    public static class DefaultLadder
    {
        public static Params Level(int level, uint kinds = 15) => level switch
        {
            0 => new Params { FrameIntervalMs = 200, FramesPerMessage = 1, Layout = 1, Kinds = 15 },
            1 => new Params { FrameIntervalMs = 200, FramesPerMessage = 5, Layout = 1, Kinds = 15 },
            2 => new Params { FrameIntervalMs = 200, FramesPerMessage = 5, Layout = 2, Kinds = 15 },
            3 => new Params { FrameIntervalMs = 1000, FramesPerMessage = 1, Layout = 2, Kinds = 15 },
            4 => new Params { FrameIntervalMs = 1000, FramesPerMessage = 1, Layout = 2, Kinds = kinds },
            5 => new Params { FrameIntervalMs = 2000, FramesPerMessage = 1, Layout = 2, Kinds = 15, AggregateCellM = 32 },
            6 => new Params { FrameIntervalMs = 200, FramesPerMessage = 1, Layout = 1, Kinds = 15, Paused = true },
            _ => throw new ArgumentOutOfRangeException(nameof(level)),
        };

        /// <summary>Default zoom floor level: zoom 1 and 2 level 0, zoom 3 and 4 level 3, zoom 5 to 8 level 5.</summary>
        public static int FloorLevelForZoom(uint zoom) => zoom <= 2 ? 0 : zoom <= 4 ? 3 : 5;

        public static Control DefaultControl(uint controlSeq = 1) => new Control
        {
            ControlSeq = controlSeq,
            Params = Level(0),
            SnapshotIntervalFrames = 25,
            StateMinIntervalMs = 1000,
            MaxEntities = 1000,
            RotationIntervalS = 900,
        };
    }
}
