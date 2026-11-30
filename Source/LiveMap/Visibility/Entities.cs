using System;
using System.Collections.Generic;
using System.Linq;

namespace Anaximander.LiveMap.Visibility
{
    public sealed class PrimInput
    {
        public int Link { get; set; }
        public List<FaceInput> Faces { get; set; } = new List<FaceInput>();
        public ParticleSystem Particles { get; set; }
        /// <summary>False when the prim's texture entry fails framing: it has no visible face.</summary>
        public bool TextureEntryValid { get; set; } = true;
        /// <summary>False for a mesh or sculpt whose geometry has not decoded: no face exists yet (omit while uncertain).</summary>
        public bool GeometryKnown { get; set; } = true;
    }

    public sealed class EntityInput
    {
        public bool IsAvatar { get; set; }
        public bool Attachment { get; set; }
        public bool Physical { get; set; }
        public bool Vehicle { get; set; }
        public double ExtentM { get; set; }
        public List<PrimInput> Prims { get; set; } = new List<PrimInput>();
    }

    public sealed class EntityDecision
    {
        public EntityState State { get; set; }
        /// <summary>The link number whose world position the motion records carry (1 = root).</summary>
        public int PositionLink { get; set; }
    }

    /// <summary>Candidate and state rules of producer.md, "Entities" and "State fields".</summary>
    public static class EntityRules
    {
        public static uint SizeClass(double largestEdgeM) =>
            largestEdgeM < 0.5 ? 0u : largestEdgeM < 1 ? 1u : largestEdgeM < 2 ? 2u : largestEdgeM < 4 ? 3u
            : largestEdgeM < 8 ? 4u : largestEdgeM < 16 ? 5u : largestEdgeM < 32 ? 6u : 7u;

        /// <summary>Returns the added state (index and op left to the caller) of a live entity, or null when the candidate is not a live entity.</summary>
        public static EntityDecision Decide(EntityInput e, Func<Guid, TextureSummary> summaryOf)
        {
            if (e.IsAvatar)
            {
                return new EntityDecision { State = new EntityState { Kind = EntityKind.Avatar }, PositionLink = 1 };
            }

            if (e.Attachment)
            {
                return null;
            }

            var counted = new List<int[]>();
            var particles = new List<(int Link, ParticleSummary Summary)>();
            foreach (var prim in e.Prims)
            {
                if (prim.TextureEntryValid && prim.GeometryKnown)
                {
                    foreach (var f in prim.Faces)
                    {
                        var r = FaceRules.Evaluate(f, summaryOf);
                        if (r.Counts)
                        {
                            counted.Add(r.Rgb);
                        }
                    }
                }

                if (prim.Particles != null)
                {
                    var pr = ParticleRules.Evaluate(prim.Particles, summaryOf);
                    if (pr.Visible)
                    {
                        particles.Add((prim.Link, pr.Summary));
                    }
                }
            }

            uint kind;
            int positionLink;
            if (e.Physical)
            {
                kind = e.Vehicle ? EntityKind.Vehicle : EntityKind.Physical;
                positionLink = 1;
                if (counted.Count == 0 && particles.Count == 0)
                {
                    return null;
                }
            }
            else
            {
                // A non-physical linkset is a live entity only for its visible particles.
                if (particles.Count == 0)
                {
                    return null;
                }

                kind = EntityKind.Emitter;
                positionLink = particles.Min(p => p.Link);
            }

            return new EntityDecision
            {
                PositionLink = positionLink,
                State = new EntityState
                {
                    Kind = kind,
                    SizeClass = SizeClass(e.ExtentM),
                    Color = FaceRules.ObjectColour(counted),
                    Particles = ParticleRules.Combine(particles.Select(p => p.Summary).ToList()),
                },
            };
        }
    }
}
