using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DataReader;
using LibreMetaverse;

namespace Anaximander.Sprites;

/// <summary>
/// One prim row of a linkset (ADR 0056), with the database's meaning, in the root's frame: the root (link number 1) sits at the origin
/// and no rotation (the live feed's orientation carries the whole root rotation, ADR 0088); a child's position is its offset from
/// the root in the root's frame, and its rotation is relative to the root.
/// </summary>
internal sealed record SpritePart(int LinkNumber, float[] Position, float[] Rotation, float[] Scale, PrimShape Shape,
    byte[] TextureEntry, byte[] ExtraParams = null, byte[] Materials = null);

internal sealed record SpriteSnapshot(SpritePart[] Parts) {
    /// <summary>The parts as prims, or <see cref="InvalidDataException"/> for a snapshot that is not one well-formed linkset.</summary>
    internal IReadOnlyList<Prim> ToPrims() {
        if (Parts is not { Length: > 0 and <= OBBRenderer.SpriteMaxPrims } || Parts.Any(p => p == null)) throw new InvalidDataException();
        static float[] Values(float[] values, int length) => values?.Length == length ? values : throw new InvalidDataException();
        static Quaternion Rotation(float[] q) { q = Values(q, 4); return new Quaternion(q[0], q[1], q[2], q[3]); }
        var roots = Parts.Where(p => p.LinkNumber == 1).ToArray();
        if (roots.Length != 1 || Parts.Select(p => p.LinkNumber).Distinct().Count() != Parts.Length
            || Parts.Any(p => p.LinkNumber < 1 || p.LinkNumber > OBBRenderer.SpriteMaxPrims)) throw new InvalidDataException();
        var root = roots[0];
        if (!Values(root.Position, 3).All(v => v == 0)) throw new InvalidDataException();
        var rootRotation = Rotation(root.Rotation);
        // The orientation the producer streams is the root's whole rotation, so the snapshot's root is unrotated (either sign of identity).
        if (Math.Abs(rootRotation.X) > 1e-4f || Math.Abs(rootRotation.Y) > 1e-4f || Math.Abs(rootRotation.Z) > 1e-4f || Math.Abs(Math.Abs(rootRotation.W) - 1) > 1e-4f)
            throw new InvalidDataException();
        return Parts.OrderBy(p => p.LinkNumber).Select(p => {
            var position = Values(p.Position, 3);
            var scale = Values(p.Scale, 3);
            if (p.Shape == null || p.TextureEntry is not { Length: > 0 }) throw new InvalidDataException();
            return Prim.FromSnapshot(Guid.Empty, Vector3.Zero, new Vector3(position[0], position[1], position[2]), Rotation(p.Rotation),
                p.LinkNumber == 1 ? null : Quaternion.Identity, new Vector3(scale[0], scale[1], scale[2]), p.Shape, p.TextureEntry, p.ExtraParams, p.Materials,
                root.ExtraParams);
        }).ToArray();
    }
}

internal sealed record SpriteImage(byte[] Png, double WidthM, double HeightM, double PivotX, double PivotY);
