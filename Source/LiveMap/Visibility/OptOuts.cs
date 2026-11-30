using System;
using System.Collections.Generic;

namespace Anaximander.LiveMap.Visibility
{
    public enum OptOut { None, Avatars, All, Unknown }

    /// <summary>A parcel: an inclusive rectangle of 4 m land cells [x0, y0, x1, y1] and its opt-out.</summary>
    public sealed class ParcelInfo
    {
        public string Id { get; set; }
        public int X0 { get; set; }
        public int Y0 { get; set; }
        public int X1 { get; set; }
        public int Y1 { get; set; }
        public OptOut OptOut { get; set; }
    }

    public sealed class OptOutWorld
    {
        public OptOut Region { get; set; } = OptOut.None;
        public List<ParcelInfo> Parcels { get; set; } = new List<ParcelInfo>();
    }

    public enum UserFlag { Off, On, Unknown }

    public sealed class SeatedAvatar
    {
        public UserFlag User { get; set; }
    }

    public sealed class OptOutEntity
    {
        public bool IsAvatar { get; set; }
        public UserFlag User { get; set; }
        public List<SeatedAvatar> Seated { get; set; } = new List<SeatedAvatar>();
    }

    public sealed class OptOutDecision
    {
        public bool Suppressed { get; set; }
        public string Reason { get; set; }
    }

    /// <summary>The opt-out rules of producer.md, "Opt-outs": unknown means opted out; avatars also covers anything an opted-out avatar sits on.</summary>
    public static class OptOutRules
    {
        public static OptOutDecision Evaluate(OptOutWorld world, OptOutEntity entity, double x, double y)
        {
            // Region and parcel, for the entity itself.
            var self = Cover(world, entity.IsAvatar, x, y);
            if (self != null)
            {
                return Suppress(self);
            }

            if (entity.IsAvatar)
            {
                if (entity.User == UserFlag.On) { return Suppress("user"); }
                if (entity.User == UserFlag.Unknown) { return Suppress("user-unknown"); }
                return new OptOutDecision();
            }

            // An object carrying avatars is as suppressed as any of them (a vehicle's track is its driver's track).
            foreach (var seat in entity.Seated)
            {
                var r = Cover(world, true, x, y);
                if (r == null && seat.User == UserFlag.On) { r = "user"; }
                if (r == null && seat.User == UserFlag.Unknown) { r = "user-unknown"; }
                if (r != null)
                {
                    return Suppress("seated-" + r);
                }
            }

            return new OptOutDecision();
        }

        private static OptOutDecision Suppress(string reason) => new OptOutDecision { Suppressed = true, Reason = reason };

        /// <summary>The region and parcel opt-outs that cover an entity of the given type at a position; null when none.</summary>
        private static string Cover(OptOutWorld world, bool avatar, double x, double y)
        {
            string r = Check("region", world.Region, avatar);
            if (r != null)
            {
                return r;
            }

            int cx = (int)Math.Floor(x / 4), cy = (int)Math.Floor(y / 4);
            ParcelInfo parcel = null;
            foreach (var p in world.Parcels)
            {
                if (cx >= p.X0 && cx <= p.X1 && cy >= p.Y0 && cy <= p.Y1)
                {
                    parcel = p;
                    break;
                }
            }

            return Check("parcel", parcel?.OptOut ?? OptOut.Unknown, avatar);
        }

        private static string Check(string scope, OptOut flag, bool avatar) => flag switch
        {
            OptOut.All => scope + "-all",
            OptOut.Unknown => scope + "-unknown",
            OptOut.Avatars when avatar => scope + "-avatars",
            _ => null,
        };
    }
}
