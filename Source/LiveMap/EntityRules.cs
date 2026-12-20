using System.Collections.Generic;

namespace Anaximander.LiveMap
{
    /// <summary>Per-state field rules of protocol.md, "Entity states".</summary>
    public static class StateRules
    {
        public static bool IsColour(uint c) => c == 0 || (c >> 24) == 1;
        public static bool IsMarkedColour(uint c) => (c >> 24) == 1;

        /// <summary>Validates an added or updated state: complete, in range, avatars without appearance, emitters with particles.</summary>
        public static Violation ValidateComplete(EntityState s)
        {
            if (s.Index < 1 || s.Index > 65535)
            {
                return Violation.Semantic("index-range", "index must be 1 to 65535");
            }

            if (s.Kind < 1 || s.Kind > 4)
            {
                return Violation.Semantic("state-kind", "kind must be 1 to 4");
            }

            if (s.SizeClass > 7)
            {
                return Violation.Semantic("state-size-class", "size_class must be 0 to 7");
            }

            if (!IsColour(s.Color))
            {
                return Violation.Semantic("state-colour", "colour must be 0 or 0x01RRGGBB");
            }

            var p = s.Particles;
            if (p != null)
            {
                if (p.Count < 1 || p.Count > 65535 || !IsMarkedColour(p.Color) || p.Alpha < 64 || p.Alpha > 255 || p.SizeCm < 1 || p.SizeCm > 400)
                {
                    return Violation.Semantic("state-particles", "particle summary out of range");
                }
            }

            if (s.Kind == EntityKind.Avatar && (s.SizeClass != 0 || s.Color != 0 || p != null))
            {
                return Violation.Semantic("avatar-appearance", "avatars have size_class 0, no colour, no particles");
            }

            if (s.AvatarRole > AvatarRole.Bot || (s.Kind != EntityKind.Avatar && s.AvatarRole != AvatarRole.Unknown))
            {
                return Violation.Semantic("avatar-role", "avatar_role must be 0 to 2 and may only classify an avatar");
            }

            if (s.HasSpriteFields && (s.Kind is not (EntityKind.Physical or EntityKind.Vehicle)
                || s.Linkset?.Length > 128 || s.Revision?.Length > 128 || s.SpriteReference?.Length > 64
                || (s.Linkset == null) != (s.Revision == null) || s.Linkset == "" || s.Revision == "" || s.SpriteReference == ""
                || (s.SpriteReference != null && s.Linkset != null)
                || (s.SpriteReference != null || s.Linkset != null) != (s.FootprintWidthCm > 0 && s.FootprintHeightCm > 0)
                || (s.FootprintWidthCm == 0) != (s.FootprintHeightCm == 0)))
            {
                return Violation.Semantic("sprite-fields", "invalid object sprite metadata");
            }

            if (s.Kind == EntityKind.Emitter && p == null)
            {
                return Violation.Semantic("emitter-particles", "an emitter needs particles");
            }

            return null;
        }

        /// <summary>Validates a hidden or removed state: index and op only.</summary>
        public static Violation ValidateEnd(EntityState s)
        {
            if (s.Index < 1 || s.Index > 65535)
            {
                return Violation.Semantic("index-range", "index must be 1 to 65535");
            }

            if (s.Kind != 0 || s.SizeClass != 0 || s.Color != 0 || s.Particles != null || s.AvatarRole != AvatarRole.Unknown || s.HasSpriteFields)
            {
                return Violation.Semantic("end-fields", "hidden and removed carry index and op only");
            }

            return null;
        }

        /// <summary>An updated state may change the kind among 2, 3 and 4, never to or from 1.</summary>
        public static Violation ValidateKindChange(uint oldKind, uint newKind) =>
            (oldKind == EntityKind.Avatar) != (newKind == EntityKind.Avatar)
                ? Violation.Semantic("kind-change-avatar", "kind may not change to or from avatar")
                : null;
    }

    /// <summary>One live entity as a receiver keeps it: the latest complete state, the latest record and when the state was last added or updated.</summary>
    public sealed class LiveEntity
    {
        public EntityState State { get; set; }
        public MotionRecord Record { get; set; }
        public bool HasRecord { get; set; }
        public ulong StateT { get; set; }
        /// <summary>The 24-bit orientation code (<see cref="LiveMap.Orientation"/>); meaningful only while <see cref="HasOrientation"/>, which holds exactly for an entity whose state names an appearance.</summary>
        public uint Orientation { get; set; }
        public bool HasOrientation { get; set; }

        public LiveEntity Clone() => new LiveEntity { State = State.Clone(), Record = Record, HasRecord = HasRecord, StateT = StateT, Orientation = Orientation, HasOrientation = HasOrientation };
    }

    internal static class ListExtensions
    {
        public static bool StrictlyAscending(this IReadOnlyList<uint> l)
        {
            for (int i = 1; i < l.Count; i++)
            {
                if (l[i] <= l[i - 1])
                {
                    return false;
                }
            }

            return true;
        }
    }
}
