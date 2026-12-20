using System;
using System.Collections.Generic;
using System.Text;
using ProtoBuf;

namespace Anaximander.LiveMap
{
    // Protobuf-net contracts for docs/live-map/live-map.proto (package anaximander.live.v1).
    // Every integer is a varint; enumerations are plain uint32 values. Empty byte arrays are
    // normalised to null so that the canonical encoding (proto3 defaults omitted) is what protobuf-net writes.

    [ProtoContract]
    public sealed class Params
    {
        [ProtoMember(1, Name = "frame_interval_ms")] public uint FrameIntervalMs { get; set; }
        [ProtoMember(2, Name = "frames_per_message")] public uint FramesPerMessage { get; set; }
        [ProtoMember(3, Name = "layout")] public uint Layout { get; set; }
        [ProtoMember(4, Name = "kinds")] public uint Kinds { get; set; }
        [ProtoMember(5, Name = "aggregate_cell_m")] public uint AggregateCellM { get; set; }
        [ProtoMember(6, Name = "paused")] public bool Paused { get; set; }

        public Params Clone() => (Params)MemberwiseClone();

        public bool ValueEquals(Params o) => o != null && FrameIntervalMs == o.FrameIntervalMs && FramesPerMessage == o.FramesPerMessage
            && Layout == o.Layout && Kinds == o.Kinds && AggregateCellM == o.AggregateCellM && Paused == o.Paused;
    }

    [ProtoContract]
    public sealed class ParticleSummary
    {
        [ProtoMember(1, Name = "count")] public uint Count { get; set; }
        [ProtoMember(2, Name = "color")] public uint Color { get; set; }
        [ProtoMember(3, Name = "alpha")] public uint Alpha { get; set; }
        [ProtoMember(4, Name = "size_cm")] public uint SizeCm { get; set; }

        public ParticleSummary Clone() => (ParticleSummary)MemberwiseClone();

        public bool ValueEquals(ParticleSummary o) => o != null && Count == o.Count && Color == o.Color && Alpha == o.Alpha && SizeCm == o.SizeCm;
    }

    [ProtoContract]
    public sealed class EntityState
    {
        [ProtoMember(1, Name = "index")] public uint Index { get; set; }
        [ProtoMember(2, Name = "op")] public uint Op { get; set; }
        [ProtoMember(3, Name = "kind")] public uint Kind { get; set; }
        [ProtoMember(4, Name = "size_class")] public uint SizeClass { get; set; }
        [ProtoMember(5, Name = "color")] public uint Color { get; set; }
        [ProtoMember(6, Name = "particles")] public ParticleSummary Particles { get; set; }
        [ProtoMember(7, Name = "avatar_role")] public uint AvatarRole { get; set; }

        [ProtoMember(8, Name = "sprite_reference")] public string SpriteReference { get; set; }
        [ProtoMember(10, Name = "linkset")] public string Linkset { get; set; }
        [ProtoMember(11, Name = "revision")] public string Revision { get; set; }
        [ProtoMember(12, Name = "footprint_width_cm")] public uint FootprintWidthCm { get; set; }
        [ProtoMember(13, Name = "footprint_height_cm")] public uint FootprintHeightCm { get; set; }

        /// <summary>Field 9 was the quantized yaw of version 1.0's sprite demonstration; it is reserved. Orientation travels in <see cref="Frame.Orientation"/>.</summary>
        public bool HasSpriteFields => SpriteReference != null || Linkset != null || Revision != null
            || FootprintWidthCm != 0 || FootprintHeightCm != 0;

        /// <summary>Whether the state names an appearance (a linkset on the producer leg, a sprite reference on the public leg): such an entity carries orientation.</summary>
        public bool HasAppearance => SpriteReference != null || Linkset != null;

        public void ClearSpriteFields()
        {
            SpriteReference = Linkset = Revision = null;
            FootprintWidthCm = FootprintHeightCm = 0;
        }

        public EntityState Clone()
        {
            var c = (EntityState)MemberwiseClone();
            c.Particles = Particles?.Clone();
            return c;
        }

        /// <summary>Equality of the entity's state fields apart from index and op.</summary>
        public bool SameAppearance(EntityState o) => o != null && Kind == o.Kind && SizeClass == o.SizeClass && Color == o.Color
            && AvatarRole == o.AvatarRole && SpriteReference == o.SpriteReference
            && Linkset == o.Linkset && Revision == o.Revision && FootprintWidthCm == o.FootprintWidthCm && FootprintHeightCm == o.FootprintHeightCm
            && (Particles == null ? o.Particles == null : Particles.ValueEquals(o.Particles));
    }

    [ProtoContract]
    public sealed class Frame
    {
        private byte[] _motion;
        private byte[] _aggregate;
        private byte[] _orientation;

        [ProtoMember(1, Name = "frame_seq")] public ulong FrameSeq { get; set; }
        [ProtoMember(2, Name = "t_ms")] public ulong TMs { get; set; }
        [ProtoMember(3, Name = "kind")] public uint Kind { get; set; }
        [ProtoMember(4, Name = "epoch")] public uint Epoch { get; set; }
        [ProtoMember(5, Name = "states")] public List<EntityState> States { get; set; } = new List<EntityState>();
        [ProtoMember(6, Name = "motion")] public byte[] Motion { get => _motion; set => _motion = Norm(value); }
        [ProtoMember(7, Name = "aggregate")] public byte[] Aggregate { get => _aggregate; set => _aggregate = Norm(value); }
        [ProtoMember(8, Name = "orientation")] public byte[] Orientation { get => _orientation; set => _orientation = Norm(value); }

        internal static byte[] Norm(byte[] v) => v == null || v.Length == 0 ? null : v;
    }

    [ProtoContract]
    public sealed class ProducerHello
    {
        private byte[] _software;

        [ProtoMember(1, Name = "minor_version")] public uint MinorVersion { get; set; }
        [ProtoMember(2, Name = "features")] public ulong Features { get; set; }
        [ProtoMember(3, Name = "grid_x")] public uint GridX { get; set; }
        [ProtoMember(4, Name = "grid_y")] public uint GridY { get; set; }
        [ProtoMember(5, Name = "region_size_m")] public uint RegionSizeM { get; set; }
        [ProtoMember(6, Name = "session_nonce")] public ulong SessionNonce { get; set; }
        [ProtoMember(7, Name = "start_unix_ms")] public ulong StartUnixMs { get; set; }

        /// <summary>The software string exactly as it is on the wire (a string is a length-delimited field; invalid UTF-8 is accepted).</summary>
        [ProtoMember(8, Name = "software")] public byte[] SoftwareBytes { get => _software; set => _software = Frame.Norm(value); }

        /// <summary>Lossy text view of <see cref="SoftwareBytes"/> for logs; setting it stores its UTF-8 bytes.</summary>
        [ProtoIgnore]
        public string Software
        {
            get => _software == null ? string.Empty : Encoding.UTF8.GetString(_software);
            set => _software = string.IsNullOrEmpty(value) ? null : Encoding.UTF8.GetBytes(value);
        }
    }

    [ProtoContract]
    public sealed class RegionData
    {
        [ProtoMember(1, Name = "message_seq")] public ulong MessageSeq { get; set; }
        [ProtoMember(2, Name = "control_seq")] public uint ControlSeq { get; set; }
        [ProtoMember(3, Name = "effective")] public Params Effective { get; set; }
        [ProtoMember(4, Name = "frames")] public List<Frame> Frames { get; set; } = new List<Frame>();
    }

    /// <summary>oneof body { hello = 1; data = 2; }. Libraries may keep both members; <see cref="Wire"/> rejects both and neither.</summary>
    [ProtoContract]
    public sealed class ProducerMessage
    {
        [ProtoMember(1, Name = "hello")] public ProducerHello Hello { get; set; }
        [ProtoMember(2, Name = "data")] public RegionData Data { get; set; }
    }

    [ProtoContract]
    public sealed class Control
    {
        [ProtoMember(1, Name = "control_seq")] public uint ControlSeq { get; set; }
        [ProtoMember(2, Name = "params")] public Params Params { get; set; }
        [ProtoMember(3, Name = "snapshot_interval_frames")] public uint SnapshotIntervalFrames { get; set; }
        [ProtoMember(4, Name = "state_min_interval_ms")] public uint StateMinIntervalMs { get; set; }
        [ProtoMember(5, Name = "max_entities")] public uint MaxEntities { get; set; }
        [ProtoMember(6, Name = "rotation_interval_s")] public uint RotationIntervalS { get; set; }

        public Control Clone()
        {
            var c = (Control)MemberwiseClone();
            c.Params = Params?.Clone();
            return c;
        }
    }

    [ProtoContract]
    public sealed class RelayHello
    {
        [ProtoMember(1, Name = "minor_version")] public uint MinorVersion { get; set; }
        [ProtoMember(2, Name = "features")] public ulong Features { get; set; }
        [ProtoMember(3, Name = "control")] public Control Control { get; set; }
    }

    [ProtoContract]
    public sealed class RelayMessage
    {
        [ProtoMember(1, Name = "hello")] public RelayHello Hello { get; set; }
        [ProtoMember(2, Name = "control")] public Control Control { get; set; }
    }

    [ProtoContract]
    public sealed class Subscribe
    {
        [ProtoMember(1, Name = "minor_version")] public uint MinorVersion { get; set; }
        [ProtoMember(2, Name = "zoom")] public uint Zoom { get; set; }
        [ProtoMember(3, Name = "tile_x_min")] public uint TileXMin { get; set; }
        [ProtoMember(4, Name = "tile_y_min")] public uint TileYMin { get; set; }
        [ProtoMember(5, Name = "tile_x_max")] public uint TileXMax { get; set; }
        [ProtoMember(6, Name = "tile_y_max")] public uint TileYMax { get; set; }
        [ProtoMember(7, Name = "kinds")] public uint Kinds { get; set; }
        [ProtoMember(8, Name = "features")] public ulong Features { get; set; }
    }

    [ProtoContract]
    public sealed class Resync
    {
        [ProtoMember(1, Name = "grid_x")] public uint GridX { get; set; }
        [ProtoMember(2, Name = "grid_y")] public uint GridY { get; set; }
    }

    [ProtoContract]
    public sealed class SubscriberMessage
    {
        [ProtoMember(1, Name = "subscribe")] public Subscribe Subscribe { get; set; }
        [ProtoMember(2, Name = "resync")] public Resync Resync { get; set; }
    }

    [ProtoContract]
    public sealed class SubscriberWelcome
    {
        [ProtoMember(1, Name = "minor_version")] public uint MinorVersion { get; set; }
        [ProtoMember(2, Name = "features")] public ulong Features { get; set; }
        [ProtoMember(3, Name = "max_tiles")] public uint MaxTiles { get; set; }
        [ProtoMember(4, Name = "max_regions")] public uint MaxRegions { get; set; }
    }

    [ProtoContract]
    public sealed class RegionUpdate
    {
        [ProtoMember(1, Name = "grid_x")] public uint GridX { get; set; }
        [ProtoMember(2, Name = "grid_y")] public uint GridY { get; set; }
        [ProtoMember(3, Name = "stream")] public uint Stream { get; set; }
        [ProtoMember(4, Name = "status")] public uint Status { get; set; }
        [ProtoMember(5, Name = "level")] public uint Level { get; set; }
        [ProtoMember(6, Name = "params")] public Params Params { get; set; }
        [ProtoMember(7, Name = "frames")] public List<Frame> Frames { get; set; } = new List<Frame>();
    }

    [ProtoContract]
    public sealed class RegionGone
    {
        [ProtoMember(1, Name = "grid_x")] public uint GridX { get; set; }
        [ProtoMember(2, Name = "grid_y")] public uint GridY { get; set; }
        [ProtoMember(3, Name = "reason")] public uint Reason { get; set; }
    }

    [ProtoContract]
    public sealed class RelayToSubscriber
    {
        [ProtoMember(1, Name = "welcome")] public SubscriberWelcome Welcome { get; set; }
        [ProtoMember(2, Name = "gone")] public List<RegionGone> Gone { get; set; } = new List<RegionGone>();
        [ProtoMember(3, Name = "regions")] public List<RegionUpdate> Regions { get; set; } = new List<RegionUpdate>();
    }
}
