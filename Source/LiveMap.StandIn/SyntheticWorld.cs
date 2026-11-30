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
        }

        public Sample TakeSample()
        {
            var s = new Sample { OptOuts = OptOuts };
            foreach (var o in Objects)
            {
                var c = new Candidate
                {
                    Id = o.Id, X = o.X, Y = o.Y, Z = o.Z, Vx = o.Vx, Vy = o.Vy, Vz = o.Vz,
                    Visible = o.Visible, Appearance = o.Appearance,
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
