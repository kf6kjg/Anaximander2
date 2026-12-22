using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using Anaximander.Eep;

namespace Anaximander.Geometry;

/// <summary>
/// A 3 x 3 matrix by its rows, acting on row vectors as the viewer's matrices do (<c>v * M</c>), so <c>a * b</c> is <c>a</c> first and then <c>b</c>.
/// </summary>
internal readonly record struct RowMatrix(Vec3 X, Vec3 Y, Vec3 Z) {
    internal static readonly RowMatrix Identity = new(new Vec3(1, 0, 0), new Vec3(0, 1, 0), new Vec3(0, 0, 1));

    internal Vec3 Apply(Vec3 v) => X * v.X + Y * v.Y + Z * v.Z;
    public static RowMatrix operator *(RowMatrix a, RowMatrix b) => new(b.Apply(a.X), b.Apply(a.Y), b.Apply(a.Z));
    /// <summary>A scale along the matrix's own axes, before it.</summary>
    internal RowMatrix ScaledFirst(Vec3 scale) => new(X * scale.X, Y * scale.Y, Z * scale.Z);

    /// <summary>The rotation of a unit quaternion.</summary>
    internal static RowMatrix From(Quat q) {
        double xx = q.X * q.X, yy = q.Y * q.Y, zz = q.Z * q.Z, xy = q.X * q.Y, xz = q.X * q.Z, yz = q.Y * q.Z, xw = q.X * q.W, yw = q.Y * q.W, zw = q.Z * q.W;
        return new(new Vec3(1 - 2 * (yy + zz), 2 * (xy + zw), 2 * (xz - yw)),
            new Vec3(2 * (xy - zw), 1 - 2 * (xx + zz), 2 * (yz + xw)),
            new Vec3(2 * (xz + yw), 2 * (yz - xw), 1 - 2 * (xx + yy)));
    }

    /// <summary>A turn about one axis (0 x, 1 y, 2 z) by an angle in degrees, as a quaternion.</summary>
    internal static Quat Turn(int axis, double degrees) {
        double half = degrees * Math.PI / 360, sin = Math.Sin(half), cos = Math.Cos(half);
        return new Quat(axis == 0 ? sin : 0, axis == 1 ? sin : 0, axis == 2 ? sin : 0, cos);
    }

    /// <summary>The rotation <paramref name="first"/> and then <paramref name="second"/>.</summary>
    internal static Quat Then(Quat first, Quat second) {
        var (a, b) = (second, first);
        return new Quat(a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y, a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
            a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W, a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);
    }
}

/// <summary>
/// The viewers' standard skeleton (<c>avatar_skeleton.xml</c>: 133 bones and 26 collision volumes), which every animated object is posed on (ADR 0092). It is read from the
/// file the LibreMetaverse package puts beside the application (<c>linden/character</c>), not copied into the source. Joints are in document order, parents first, as the
/// viewer numbers them.
/// </summary>
internal sealed class AvatarSkeleton {
    /// <param name="Parent">The parent's index, or -1 for the skeleton's root (the viewer's <c>mRoot</c>, which is not in the file).</param>
    /// <param name="Position">Rest position relative to the parent, metres.</param>
    /// <param name="IsBone">False for a collision volume, which a fitted mesh may also be rigged to.</param>
    internal sealed record Joint(string Name, int Parent, Vec3 Position, RowMatrix Rotation, Vec3 Scale, bool IsBone);

    internal const string PelvisName = "mPelvis";
    /// <summary>Where the package's file lies under the application's folder; the release check (eng/release.py) names the same path.</summary>
    internal static readonly string RelativePath = Path.Combine("linden", "character", "avatar_skeleton.xml");

    private readonly Dictionary<string, int> _byName = new(StringComparer.Ordinal);

    internal ImmutableArray<Joint> Joints { get; }
    internal int Pelvis { get; }

    private static readonly Lazy<AvatarSkeleton> Loaded = new(() => {
        using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, RelativePath));
        return Load(stream);
    });
    /// <summary>The application's own copy, read once. Throws when the file is missing or unusable, which is a broken installation.</summary>
    internal static AvatarSkeleton Standard => Loaded.Value;

    private AvatarSkeleton(ImmutableArray<Joint> joints, IEnumerable<(string Alias, int Joint)> aliases) {
        Joints = joints;
        for (int i = 0; i < joints.Length; ++i) _byName.TryAdd(joints[i].Name, i);
        foreach (var (alias, joint) in aliases) _byName.TryAdd(alias, joint);
        Pelvis = _byName.TryGetValue(PelvisName, out int pelvis) && joints[pelvis].Parent == -1 ? pelvis
            : throw new InvalidDataException("The skeleton has no " + PelvisName + " at its root.");
    }

    /// <summary>The index of a joint by its name or one of its aliases, or -1.</summary>
    internal int Find(string name) => _byName.GetValueOrDefault(name, -1);

    internal static AvatarSkeleton Load(Stream stream) {
        using var xml = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 << 20 });
        var root = XDocument.Load(xml).Root;
        if (root?.Name.LocalName != "linden_skeleton") throw new InvalidDataException("Not a skeleton file.");
        var joints = ImmutableArray.CreateBuilder<Joint>();
        var aliases = new List<(string, int)>();
        void Add(XElement element, int parent) {
            bool bone = element.Name.LocalName == "bone";
            if (!bone && element.Name.LocalName != "collision_volume") return;
            var turn = Triple(element, "rot");
            int index = joints.Count;
            // The viewer turns a rest rotation about x, then y, then z (LLAvatarAppearance::setupBone).
            joints.Add(new Joint((string)element.Attribute("name") ?? throw new InvalidDataException("A joint has no name."), parent, Triple(element, "pos"),
                RowMatrix.From(RowMatrix.Turn(0, turn.X)) * RowMatrix.From(RowMatrix.Turn(1, turn.Y)) * RowMatrix.From(RowMatrix.Turn(2, turn.Z)), Triple(element, "scale"), bone));
            foreach (string alias in ((string)element.Attribute("aliases") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)) aliases.Add((alias, index));
            foreach (var child in element.Elements()) Add(child, index);
        }
        foreach (var element in root.Elements()) Add(element, -1);
        return new AvatarSkeleton(joints.ToImmutable(), aliases);
    }

    private static Vec3 Triple(XElement element, string attribute) {
        var numbers = ((string)element.Attribute(attribute) ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(text => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : double.NaN).ToArray();
        return numbers.Length == 3 && numbers.All(double.IsFinite) ? new Vec3(numbers[0], numbers[1], numbers[2])
            : throw new InvalidDataException($"A joint has no usable {attribute}.");
    }
}
