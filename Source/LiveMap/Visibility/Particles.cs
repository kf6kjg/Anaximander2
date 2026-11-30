using System;
using System.Collections.Generic;

namespace Anaximander.LiveMap.Visibility
{
    /// <summary>A prim's particle system as the viewer unpacks it (visibility.md, "Particles"): fixed-point values as stored.</summary>
    public sealed class ParticleSystem
    {
        public int BurstPartCount { get; set; }
        /// <summary>Burst rate in 1/256 s.</summary>
        public int BurstRateQ { get; set; }
        /// <summary>Particle maximum age in 1/256 s.</summary>
        public int PartMaxAgeQ { get; set; }
        /// <summary>Source maximum age in 1/256 s; 0 means never expires.</summary>
        public int SrcMaxAgeQ { get; set; }
        public int Flags { get; set; }
        public int[] StartRgba { get; set; } = { 255, 255, 255, 255 };
        public int[] EndRgba { get; set; } = { 255, 255, 255, 255 };
        /// <summary>Scales in 1/32 m (3.5 fixed point).</summary>
        public int[] StartScale { get; set; } = { 16, 16 };
        public int[] EndScale { get; set; } = { 16, 16 };
        public Guid Texture { get; set; }
        public int BlendSrc { get; set; } = 7;
        public int BlendDst { get; set; } = 9;
        /// <summary>How long the producer has observed this system set, in ms (only matters with a source maximum age).</summary>
        public long ObservedAgeMs { get; set; }
    }

    public sealed class ParticleResult
    {
        public bool Visible { get; set; }
        public string Reason { get; set; }
        public ParticleSummary Summary { get; set; }
    }

    public static class ParticleRules
    {
        private static readonly int[] KnownBlend = { 0, 1, 2, 3, 4, 5, 7, 9 };

        public static ParticleResult Evaluate(ParticleSystem p, Func<Guid, TextureSummary> summaryOf)
        {
            // 1. Not expired: the observed age is less than the source maximum age.
            if (p.SrcMaxAgeQ != 0 && p.ObservedAgeMs * 256 >= (long)p.SrcMaxAgeQ * 1000)
            {
                return Fail("expired");
            }

            // 2.
            if (p.BurstPartCount < 1 || p.PartMaxAgeQ < 1) { return Fail("no-particles"); }
            // 3.
            int a = (p.Flags & 0x01) != 0 ? Math.Max(p.StartRgba[3], p.EndRgba[3]) : p.StartRgba[3];
            if (a < Constants.LiveAlphaThreshold) { return Fail("transparent-particles"); }
            // 4.
            int s = Math.Max(p.StartScale[0], p.StartScale[1]);
            if ((p.Flags & 0x02) != 0)
            {
                s = Math.Max(s, Math.Max(p.EndScale[0], p.EndScale[1]));
            }

            if (s < 1) { return Fail("zero-size"); }
            // 5.
            if (Array.IndexOf(KnownBlend, p.BlendSrc) < 0 || Array.IndexOf(KnownBlend, p.BlendDst) < 0) { return Fail("unknown-blend"); }
            if (p.BlendSrc == 1 && p.BlendDst == 0) { return Fail("no-contribution-blend"); }
            // 6.
            if (p.Texture != Guid.Empty)
            {
                if (InvisibleTextures.IsInvisible(p.Texture)) { return Fail("invisible-texture"); }
                var t = p.Texture == InvisibleTextures.Blank ? TextureSummary.OpaqueWhite : summaryOf(p.Texture);
                if (t == null) { return Fail("texture-uncertain"); }
                if (a * t.MaxAlpha < Constants.LiveAlphaProduct) { return Fail("transparent-texture"); }
            }

            // 7. Count estimate with the viewer's rate floor of 0.01 s (2/256 s is below it).
            long c = p.BurstRateQ <= 2
                ? (long)p.BurstPartCount * p.PartMaxAgeQ * 100 / 256
                : (long)p.BurstPartCount * p.PartMaxAgeQ / p.BurstRateQ;
            if (c < 1) { return Fail("no-particles"); }
            c = Math.Min(c, 65535);

            return new ParticleResult
            {
                Visible = true,
                Reason = "visible",
                Summary = new ParticleSummary
                {
                    Count = (uint)c,
                    Color = 0x01000000u | ((uint)p.StartRgba[0] << 16) | ((uint)p.StartRgba[1] << 8) | (uint)p.StartRgba[2],
                    Alpha = (uint)a,
                    SizeCm = (uint)Math.Min(400, (s * 100 + 16) / 32),
                },
            };
        }

        private static ParticleResult Fail(string reason) => new ParticleResult { Visible = false, Reason = reason };

        /// <summary>Several visible systems in one linkset: count sum (saturating), count-weighted mean colour, largest alpha, largest size.</summary>
        public static ParticleSummary Combine(IReadOnlyList<ParticleSummary> parts)
        {
            if (parts.Count == 0)
            {
                return null;
            }

            long total = 0;
            foreach (var p in parts) { total += p.Count; }
            long cap = Math.Min(total, 65535);
            uint color = 0x01000000;
            for (int shift = 16; shift >= 0; shift -= 8)
            {
                long sum = 0;
                foreach (var p in parts) { sum += (long)((p.Color >> shift) & 0xff) * p.Count; }
                color |= (uint)((sum + total / 2) / total) << shift;
            }

            uint alpha = 0, size = 0;
            foreach (var p in parts)
            {
                alpha = Math.Max(alpha, p.Alpha);
                size = Math.Max(size, p.SizeCm);
            }

            return new ParticleSummary { Count = (uint)cap, Color = color, Alpha = alpha, SizeCm = size };
        }
    }
}
