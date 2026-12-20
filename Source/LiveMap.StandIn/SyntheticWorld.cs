using System;
using System.Collections.Generic;
using System.Linq;
using Anaximander.LiveMap.Visibility;

namespace Anaximander.LiveMap.StandIn
{
    /// <summary>A synthetic simulator object: an avatar, a physical object, a vehicle or a particle emitter.</summary>
    public sealed class SyntheticObject
    {
        public long Id { get; set; }
        public uint Kind { get; set; }
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public float Vx { get; set; }
        public float Vy { get; set; }
        public float Vz { get; set; }
        public bool Visible { get; set; } = true;
        public bool Moving { get; set; } = true;
        /// <summary>Load hook: when set, the object's x position at each sample is this clock (milliseconds, low 16 bits) in 1/256 m: see <see cref="ClockProbe"/>.</summary>
        public Func<long> ClockX { get; set; }
        /// <summary>The root's orientation; a moving vehicle with <see cref="Tumbles"/> set has it driven by <see cref="SyntheticWorld.Step"/>.</summary>
        public System.Numerics.Quaternion Rotation { get; set; } = System.Numerics.Quaternion.Identity;
        /// <summary>A vehicle that heads along its velocity and pitches and rolls as it goes (a deterministic wobble).</summary>
        public bool Tumbles { get; set; }
        public double Age { get; set; }
        public EntityState Appearance { get; set; }
        public UserFlag UserOptOut { get; set; } = UserFlag.Off;
        public List<SyntheticObject> Seated { get; } = new List<SyntheticObject>();
    }

    /// <summary>
    /// A small synthetic region: entities of every kind that move, change appearance, hide, are derezzed, enter opted-out parcels or opt out themselves.
    /// Deterministic for a seed. It knows nothing about the protocol: it only produces <see cref="Sample"/>s.
    /// </summary>
    public sealed class SyntheticWorld
    {
        private readonly Random _random;
        private long _nextId = 1;

        public SyntheticWorld(int seed = 1) => _random = new Random(seed);

        public List<SyntheticObject> Objects { get; } = new List<SyntheticObject>();
        public OptOutWorld OptOuts { get; set; } = Sample.OpenWorld();

        /// <summary>Load hook: called at the end of every <see cref="Step"/> with the step in milliseconds, on the producer's thread, so a script may change the world.</summary>
        public Action<SyntheticWorld, int> AfterStep { get; set; }

        /// <summary>Load hook: an avatar that carries the producer's clock in its position (see <see cref="ClockProbe"/>), so a subscriber can measure age.</summary>
        public SyntheticObject AddClockProbe(Func<long> clockMs)
        {
            var o = AddAvatar(0, 128, ClockProbe.AltitudeM);
            o.Moving = false;
            o.ClockX = clockMs;
            return o;
        }

        public SyntheticObject AddAvatar(float x, float y, float z = 25f)
        {
            var o = New(EntityKind.Avatar, x, y, z);
            o.Appearance = new EntityState { Kind = EntityKind.Avatar };
            return o;
        }

        public SyntheticObject AddPhysical(float x, float y, float z, uint sizeClass = 2, uint color = 0x01C04020)
        {
            var o = New(EntityKind.Physical, x, y, z);
            o.Appearance = new EntityState { Kind = EntityKind.Physical, SizeClass = sizeClass, Color = color };
            return o;
        }

        public SyntheticObject AddVehicle(float x, float y, float z, uint sizeClass = 4, uint color = 0x01202020)
        {
            var o = New(EntityKind.Vehicle, x, y, z);
            o.Tumbles = true;
            o.Appearance = new EntityState { Kind = EntityKind.Vehicle, SizeClass = sizeClass, Color = color };
            return o;
        }

        public SyntheticObject AddEmitter(float x, float y, float z, uint count = 300)
        {
            var o = New(EntityKind.Emitter, x, y, z);
            o.Moving = false;
            o.Appearance = new EntityState
            {
                Kind = EntityKind.Emitter, SizeClass = 3,
                Particles = new ParticleSummary { Count = count, Color = 0x0180C0FF, Alpha = 200, SizeCm = 50 },
            };
            return o;
        }

        private SyntheticObject New(uint kind, float x, float y, float z)
        {
            var o = new SyntheticObject { Id = _nextId++, Kind = kind, X = x, Y = y, Z = z };
            Objects.Add(o);
            return o;
        }

        /// <summary>Fills a region with a mix of entities.</summary>
        public void Populate(int avatars, int physical, int vehicles, int emitters)
        {
            for (int i = 0; i < avatars; i++) { AddAvatar(Next(256), Next(256), 20 + Next(40)); }
            for (int i = 0; i < physical; i++) { AddPhysical(Next(256), Next(256), 20 + Next(40)); }
            for (int i = 0; i < vehicles; i++) { AddVehicle(Next(256), Next(256), 20 + Next(40)); }
            for (int i = 0; i < emitters; i++) { AddEmitter(Next(256), Next(256), 20 + Next(40)); }
            foreach (var o in Objects.Where(o => o.Moving))
            {
                o.Vx = (float)(_random.NextDouble() * 8 - 4);
                o.Vy = (float)(_random.NextDouble() * 8 - 4);
            }
        }

        private float Next(int max) => (float)(_random.NextDouble() * max);

        /// <summary>The object leaves the simulator (derezzed, logged out).</summary>
        public void Derez(SyntheticObject o) => Objects.Remove(o);

        public void Recolour(SyntheticObject o, uint color)
        {
            var a = o.Appearance.Clone();
            a.Color = color;
            o.Appearance = a;
        }

        /// <summary>Advances the objects by dtMs: moving ones drift (and may leave the region), with occasional velocity changes.</summary>
        public void Step(int dtMs)
        {
            float dt = dtMs / 1000f;
            foreach (var o in Objects.Where(o => o.Tumbles && o.Moving))
            {
                // Heads along its velocity (x is forward) and rocks: pitch up to 0.2 rad over 7 s, roll up to 0.3 rad over 5 s (per vehicle phase).
                o.Age += dt;
                double yaw = o.Vx == 0 && o.Vy == 0 ? 0 : Math.Atan2(o.Vy, o.Vx);
                o.Rotation = FromEuler(yaw, 0.2 * Math.Sin(o.Age * Math.Tau / 7 + o.Id), 0.3 * Math.Sin(o.Age * Math.Tau / 5 + 2 * o.Id));
            }

            foreach (var o in Objects.Where(o => o.Moving))
            {
                o.X += o.Vx * dt;
                o.Y += o.Vy * dt;
                if (_random.Next(40) == 0)
                {
                    o.Vx = (float)(_random.NextDouble() * 8 - 4);
                    o.Vy = (float)(_random.NextDouble() * 8 - 4);
                }
            }

            AfterStep?.Invoke(this, dtMs);
        }

        /// <summary>
        /// The rotation of yaw about +Z (counterclockwise seen from above), then pitch about the turned Y, then roll about the turned X (the
        /// vehicle's own front): R = Rz(yaw) Ry(pitch) Rx(roll), as a unit quaternion.
        /// </summary>
        public static System.Numerics.Quaternion FromEuler(double yaw, double pitch, double roll)
        {
            double cy = Math.Cos(yaw / 2), sy = Math.Sin(yaw / 2), cp = Math.Cos(pitch / 2), sp = Math.Sin(pitch / 2), cr = Math.Cos(roll / 2), sr = Math.Sin(roll / 2);
            return new System.Numerics.Quaternion(
                (float)(sr * cp * cy - cr * sp * sy), (float)(cr * sp * cy + sr * cp * sy),
                (float)(cr * cp * sy - sr * sp * cy), (float)(cr * cp * cy + sr * sp * sy));
        }

        public Sample TakeSample()
        {
            var s = new Sample { OptOuts = OptOuts };
            foreach (var o in Objects)
            {
                if (o.ClockX != null) { o.X = (o.ClockX() & 0xFFFF) / 256f; }
                var c = new Candidate
                {
                    Id = o.Id, X = o.X, Y = o.Y, Z = o.Z, Vx = o.Vx, Vy = o.Vy, Vz = o.Vz,
                    Visible = o.Visible, Appearance = o.Appearance, Rotation = o.Rotation,
                    OptOut = new OptOutEntity { IsAvatar = o.Kind == EntityKind.Avatar, User = o.UserOptOut },
                };
                foreach (var seat in o.Seated)
                {
                    c.OptOut.Seated.Add(new SeatedAvatar { User = seat.UserOptOut });
                }

                s.Candidates.Add(c);
            }

            return s;
        }
    }
}

namespace Anaximander.LiveMap.StandIn
{
    /// <summary>
    /// The load harness's age probe: one avatar at 250 m altitude whose x position is the producer's clock in milliseconds (low 16 bits, 1/256 m
    /// per millisecond), so any subscriber that decodes the motion record can tell how old the frame it holds is. Layout 1 keeps every millisecond;
    /// layout 2 (x in whole metres) keeps the clock in 256 ms steps. No other synthetic entity is at that altitude (the world places them below 62 m).
    /// </summary>
    public static class ClockProbe
    {
        public const float AltitudeM = 250f;
        public const int FullZ = 4000;   // floor(250 * 16)
        public const int CoarseZ = 15;   // floor(250 / 16)

        public static bool IsProbe(uint layout, int z) => layout == Layout.Full ? z == FullZ : layout == Layout.Coarse && z == CoarseZ;

        /// <summary>The age in milliseconds of a probe record seen at <paramref name="nowMs"/> (layout 2: the middle of its 256 ms step).</summary>
        public static long AgeMs(uint layout, int x, long nowMs) => layout == Layout.Full
            ? ((nowMs & 0xFFFF) - x) & 0xFFFF
            : ((((nowMs >> 8) & 0xFF) - x) & 0xFF) * 256 + 128;
    }
}
