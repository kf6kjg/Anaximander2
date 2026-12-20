using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using Anaximander.LiveMap.Visibility;

namespace Anaximander.LiveMap.StandIn
{
    /// <summary>One thing the simulator could report in a sample (producer.md, "Entities"): its position and velocity, how it looks, and whether it is visible.</summary>
    public sealed class Candidate
    {
        /// <summary>A simulator-side identifier. It never leaves the producer and never derives an index.</summary>
        public long Id { get; set; }
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public float Vx { get; set; }
        public float Vy { get; set; }
        public float Vz { get; set; }
        /// <summary>The root's orientation (x, y, z, w), sent for an entity whose appearance names a linkset; identity when unknown.</summary>
        public System.Numerics.Quaternion Rotation { get; set; } = System.Numerics.Quaternion.Identity;
        /// <summary>Visible by visibility.md (avatars always). An invisible candidate is hidden.</summary>
        public bool Visible { get; set; } = true;
        /// <summary>Kind, size class, colour and particles (index and op are ignored).</summary>
        public EntityState Appearance { get; set; }
        /// <summary>What the opt-out rules need: avatar or object, the user flag, seated avatars.</summary>
        public OptOutEntity OptOut { get; set; }
    }

    /// <summary>The producer's one-pass read of the region at an instant.</summary>
    public sealed class Sample
    {
        public List<Candidate> Candidates { get; } = new List<Candidate>();
        public OptOutWorld OptOuts { get; set; } = OpenWorld();

        /// <summary>A region and a parcel layout that opt nothing out.</summary>
        public static OptOutWorld OpenWorld() => new OptOutWorld
        {
            Region = OptOut.None,
            Parcels = { new ParcelInfo { Id = "all", X0 = 0, Y0 = 0, X1 = 63, Y1 = 63, OptOut = OptOut.None } },
        };
    }

    /// <summary>Source of entity indices: uniformly random among the indices not in use, never derived from simulator identity.</summary>
    public interface IIndexSource
    {
        uint Next(Func<uint, bool> inUse);
    }

    public sealed class CryptoIndexSource : IIndexSource
    {
        public uint Next(Func<uint, bool> inUse)
        {
            while (true)
            {
                uint i = (uint)RandomNumberGenerator.GetInt32(1, 65536);
                if (!inUse(i))
                {
                    return i;
                }
            }
        }
    }

    /// <summary>A seeded source for reproducible tests (not for production use).</summary>
    public sealed class SeededIndexSource : IIndexSource
    {
        private readonly Random _random;
        public SeededIndexSource(int seed) => _random = new Random(seed);

        public uint Next(Func<uint, bool> inUse)
        {
            while (true)
            {
                uint i = (uint)_random.Next(1, 65536);
                if (!inUse(i))
                {
                    return i;
                }
            }
        }
    }
}
