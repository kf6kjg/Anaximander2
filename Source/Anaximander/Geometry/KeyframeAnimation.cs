using System;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;
using Anaximander.Eep;

namespace Anaximander.Geometry;

/// <summary>What an animation gives one joint of the skeleton at the frame the map shows; null leaves the joint as it is at rest.</summary>
internal readonly record struct JointFrame(int Joint, Quat? Rotation, Vec3? Position);

/// <summary>The one frame of an animation the map shows (ADR 0092), or why there is none.</summary>
internal sealed record AnimationFrame(string Failure, ImmutableArray<JointFrame> Joints) {
    internal static AnimationFrame Unusable(string failure) => new(failure, []);
}

/// <summary>
/// Bounded reader for the viewers' binary keyframe animation (asset type 20, Firestorm <c>LLKeyframeMotion::deserialize</c>, <c>llkeyframemotion.cpp</c>; versions 1.0 and
/// 0.1), with the checks for which the viewer refuses an animation. It keeps no keys: it works out the pose at the start of the loop while it reads, so the memory it takes
/// does not follow the asset's counts. A count is compared with the bytes left before it is used, and cancellation is observed in every loop.
/// </summary>
internal static class KeyframeAnimation {
    /// <summary>Longest animation (<c>MAX_ANIM_DURATION</c>, <c>llbvhconsts.h</c>), the span of a position key (<c>LL_MAX_PELVIS_OFFSET</c>, <c>lljoint.h</c>), and the last
    /// hand pose, priority and constraint count that are not refused or ignored.</summary>
    private const float MaxDuration = 60, MaxOffset = 5;
    private const int HandPoses = 14, LowestPriority = -1, MaxConstraints = 10, ConstraintTypes = 2, ConstraintBytes = 86;

    /// <summary>
    /// The pose at the start of the loop: the loop-in time, or time 0 for an animation that does not loop, between keys as the viewer interpolates them, at full weight (no
    /// ease-in), without its constraints. A joint the skeleton does not have is passed over, as in the viewer. Never throws for the asset's content.
    /// </summary>
    internal static AnimationFrame ReadLoopStart(byte[] asset, AvatarSkeleton skeleton, MeshLimits limits, System.Threading.CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        var work = new MeshWork(cancellationToken, limits.Checkpoint);
        work.Check(MeshStage.Animation, 0);
        if (asset == null || asset.Length == 0) return AnimationFrame.Unusable("it is empty");
        if (asset.Length > limits.MaxAnimationBytes) return AnimationFrame.Unusable("it exceeds the size limit");
        try { return new AnimationFrame(null, new Reader(asset, limits, work).Frame(skeleton)); }
        catch (MeshRejectedException rejected) { return AnimationFrame.Unusable(rejected.Message); }
    }

    private static MeshRejectedException Reject(string message) => new(MeshStatus.Invalid, message);

    /// <summary>A stored 16-bit sample over a range, in the viewer's single precision, with its snap to zero (<c>U16_to_F32</c>, <c>llquantize.h</c>).</summary>
    internal static float Dequantize(ushort sample, float lower, float upper) {
        const float step = 1f / 65535f;
        float delta = upper - lower, value = sample * step * delta + lower;
        return Math.Abs(value) < delta * step ? 0 : value;
    }

    /// <summary>
    /// The two keys round one time, kept while a track is read: the viewer sorts a track by time in a map, so of two keys at one time the later in the file counts, before
    /// the first key the first holds and after the last the last.
    /// </summary>
    private struct Around<T> {
        private float _before, _after;
        private T _left, _right;
        private bool _hasLeft, _hasRight;

        internal void Add(float time, T value, float at) {
            if (time < at) { if (!_hasLeft || time >= _before) { _before = time; _left = value; _hasLeft = true; } }
            else if (!_hasRight || time <= _after) { _after = time; _right = value; _hasRight = true; }
        }

        internal readonly T At(float time, Func<T, T, double, T> interpolate) =>
            !_hasRight ? _left : !_hasLeft || _after == time ? _right : interpolate(_left, _right, (time - _before) / (_after - _before));
    }

    /// <summary>The viewer's <c>nlerp</c>: spherical when the two are more than a quarter turn apart in quaternion space, else linear; unit length again either way.</summary>
    internal static Quat Interpolate(Quat a, Quat b, double t) {
        double dot = a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;
        var q = dot < 0 ? Quat.Slerp(a, b, t) : new Quat(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t, a.W + (b.W - a.W) * t);
        return Quat.TryNormalize(q.X, q.Y, q.Z, q.W) ?? Quat.Identity;
    }

    private sealed class Reader(byte[] data, MeshLimits limits, MeshWork work) {
        private int _at;

        private ReadOnlySpan<byte> Take(int count) {
            if (count > data.Length - _at) throw Reject("it is cut short");
            _at += count;
            return data.AsSpan(_at - count, count);
        }
        private ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        private int S32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        private float F32(string what) {
            float value = BinaryPrimitives.ReadSingleLittleEndian(Take(4));
            return float.IsFinite(value) ? value : throw Reject($"its {what} is not a number");
        }
        private Vec3 Vector(string what) => new(F32(what), F32(what), F32(what));

        private string Text() {
            var rest = data.AsSpan(_at);
            int length = rest[..Math.Min(rest.Length, limits.MaxAnimationStringBytes + 1)].IndexOf((byte)0);
            if (length < 0) throw Reject(rest.Length > limits.MaxAnimationStringBytes ? "a name in it exceeds the limit" : "it is cut short");
            _at += length + 1;
            return Encoding.Latin1.GetString(rest[..length]);
        }

        /// <summary>A track's key count, after comparing it with the bytes left.</summary>
        private int Keys(int keyBytes) {
            int count = S32();
            if (count < 0) throw Reject("a key count is negative");
            return (long)count * keyBytes <= data.Length - _at ? count : throw Reject("it is cut short");
        }

        internal ImmutableArray<JointFrame> Frame(AvatarSkeleton skeleton) {
            int version = U16(), subVersion = U16();
            bool old = (version, subVersion) == (0, 1);
            if (!old && (version, subVersion) != (1, 0)) throw Reject("its version is not known");
            if (S32() < LowestPriority) throw Reject("its priority is out of range");
            float duration = F32("duration");
            if (duration > MaxDuration) throw Reject("it is too long");
            Text(); // An emote moves an avatar's face; an animated object has none.
            float loopIn = F32("loop"); F32("loop");
            bool loops = S32() != 0;
            F32("ease"); F32("ease");
            if ((uint)S32() > HandPoses) throw Reject("its hand pose is out of range");
            int joints = S32();
            if (joints == 0) throw Reject("it moves no joint");
            if ((uint)joints > (uint)limits.MaxAnimationJoints) throw Reject("it has too many joints");
            float time = loops && duration != 0 ? Math.Max(0, loopIn) : 0;

            var frames = ImmutableArray.CreateBuilder<JointFrame>();
            var seen = new bool[skeleton.Joints.Length];
            for (int j = 0; j < joints; ++j) {
                work.Check(MeshStage.Animation, j);
                string name = Text();
                if (name is "mScreen" or "mRoot") throw Reject("it moves the skeleton's root");
                if (S32() < LowestPriority) throw Reject("a joint's priority is out of range");
                var rotation = Rotation(old, duration, time);
                var position = Position(old, duration, time);
                int joint = skeleton.Find(name);
                // A joint named twice keeps its first track (LLPose::addJointState).
                if (joint < 0 || seen[joint]) continue;
                seen[joint] = true;
                frames.Add(new JointFrame(joint, rotation, position));
            }
            Constraints(skeleton, joints);
            return frames.ToImmutable();
        }

        private Quat? Rotation(bool old, float duration, float at) {
            int count = Keys(old ? 16 : 8);
            var keys = new Around<Quat>();
            for (int k = 0; k < count; ++k) {
                if ((k & 1023) == 0) work.Check(MeshStage.Animation, k);
                float time;
                Quat value;
                if (old) {
                    time = F32("key time");
                    var angles = Vector("rotation");
                    // The viewer's "ZYX": about z, then y, then x, in degrees.
                    value = RowMatrix.Then(RowMatrix.Then(RowMatrix.Turn(2, angles.Z), RowMatrix.Turn(1, angles.Y)), RowMatrix.Turn(0, angles.X));
                }
                else {
                    time = Dequantize(U16(), 0, duration);
                    if (time < 0 || time > duration) throw Reject("a key lies outside it");
                    double x = Dequantize(U16(), -1, 1), y = Dequantize(U16(), -1, 1), z = Dequantize(U16(), -1, 1), rest = 1 - (x * x + y * y + z * z);
                    // Three components of a unit quaternion whose fourth is not negative (LLQuaternion::unpackFromVector3).
                    value = Quat.TryNormalize(x, y, z, rest > 0 ? Math.Sqrt(rest) : 0) ?? Quat.Identity;
                }
                keys.Add(time, value, at);
            }
            return count == 0 ? null : keys.At(at, Interpolate);
        }

        private Vec3? Position(bool old, float duration, float at) {
            int count = Keys(old ? 16 : 8);
            var keys = new Around<Vec3>();
            for (int k = 0; k < count; ++k) {
                if ((k & 1023) == 0) work.Check(MeshStage.Animation, k);
                float time = old ? F32("key time") : Dequantize(U16(), 0, duration);
                var value = old ? Vector("position").Clamp(-MaxOffset, MaxOffset)
                    : new Vec3(Dequantize(U16(), -MaxOffset, MaxOffset), Dequantize(U16(), -MaxOffset, MaxOffset), Dequantize(U16(), -MaxOffset, MaxOffset));
                keys.Add(time, value, at);
            }
            return count == 0 ? null : keys.At(at, Vec3.Lerp);
        }

        /// <summary>
        /// The constraints are not applied, but the viewer refuses the whole animation over one it cannot read, so they are read. A count it does not take is ignored.
        /// </summary>
        private void Constraints(AvatarSkeleton skeleton, int joints) {
            int count = S32();
            if (count is < 0 or > MaxConstraints) return;
            if ((long)count * ConstraintBytes > data.Length - _at) throw Reject("it is cut short");
            for (int i = 0; i < count; ++i) {
                int chain = Take(1)[0], type = Take(1)[0];
                if (chain > joints || type >= ConstraintTypes) throw Reject("a constraint in it is out of range");
                Volume(ground: false);
                Vector("constraint");
                Volume(ground: true);
                for (int k = 0; k < 2; ++k) Vector("constraint");
                for (int k = 0; k < 4; ++k) F32("constraint");
            }
            void Volume(bool ground) {
                var bytes = Take(16);
                int length = bytes.IndexOf((byte)0);
                string name = Encoding.Latin1.GetString(length < 0 ? bytes : bytes[..length]);
                int volume = skeleton.Find(name);
                if (!(ground && name == "GROUND") && (volume < 0 || skeleton.Joints[volume].IsBone)) throw Reject("a constraint in it names no body part");
            }
        }
    }
}
