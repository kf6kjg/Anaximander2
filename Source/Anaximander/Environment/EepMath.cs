using System;

namespace Anaximander.Eep;

/// <summary>A double-precision vector or linear RGB colour. Region axes: x east, y north, z up.</summary>
internal readonly record struct Vec3(double X, double Y, double Z) {
    internal static Vec3 Lerp(Vec3 a, Vec3 b, double t) => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t);
    internal double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
    internal double Dot(Vec3 other) => X * other.X + Y * other.Y + Z * other.Z;
    public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Vec3 operator -(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Vec3 operator *(Vec3 a, double scale) => new(a.X * scale, a.Y * scale, a.Z * scale);
    /// <summary>Per-channel product.</summary>
    public static Vec3 operator *(Vec3 a, Vec3 b) => new(a.X * b.X, a.Y * b.Y, a.Z * b.Z);
    internal Vec3 Map(Func<double, double> f) => new(f(X), f(Y), f(Z));
    internal bool IsFinite => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z);
    internal Vec3 Normalized() { double length = Length; return new(X / length, Y / length, Z / length); }
    internal Vec3 Clamp(double min, double max) => new(Math.Clamp(X, min, max), Math.Clamp(Y, min, max), Math.Clamp(Z, min, max));
    internal bool Near(Vec3 other, double tolerance) =>
        Math.Abs(X - other.X) <= tolerance && Math.Abs(Y - other.Y) <= tolerance && Math.Abs(Z - other.Z) <= tolerance;
}

/// <summary>A rotation quaternion in the viewer's component order [x, y, z, w].</summary>
internal readonly record struct Quat(double X, double Y, double Z, double W) {
    internal static readonly Quat Identity = new(0, 0, 0, 1);
    /// <summary>Below this squared length a quaternion has no usable direction and is refused, not normalised.</summary>
    internal const double MinLengthSquared = 1e-12;

    internal double LengthSquared => X * X + Y * Y + Z * Z + W * W;

    /// <summary>The unit quaternion, or null when the input is not finite or (near) zero.</summary>
    internal static Quat? TryNormalize(double x, double y, double z, double w) {
        double lengthSquared = x * x + y * y + z * z + w * w;
        if (!double.IsFinite(lengthSquared) || lengthSquared < MinLengthSquared) return null;
        double inverse = 1 / Math.Sqrt(lengthSquared);
        return new Quat(x * inverse, y * inverse, z * inverse, w * inverse);
    }

    /// <summary>
    /// Spherical linear interpolation with the viewer's semantics (shortest arc: the first operand's weight is negated when the
    /// dot product is negative; nearly equal operands, 1 - |dot| below 1e-5, interpolate linearly; the result is not renormalised).
    /// Written from the formula, in double precision; the viewer computes in single precision.
    /// </summary>
    internal static Quat Slerp(Quat a, Quat b, double t) {
        double cos = a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;
        bool flip = cos < 0;
        if (flip) cos = -cos;
        double alpha, beta;
        if (1 - cos < 1e-5) { beta = 1 - t; alpha = t; }
        else {
            double theta = Math.Acos(Math.Min(cos, 1));
            double sin = Math.Sin(theta);
            beta = Math.Sin(theta - t * theta) / sin;
            alpha = Math.Sin(t * theta) / sin;
        }
        if (flip) beta = -beta;
        return new Quat(beta * a.X + alpha * b.X, beta * a.Y + alpha * b.Y, beta * a.Z + alpha * b.Z, beta * a.W + alpha * b.W);
    }

    /// <summary>The x axis rotated by this (not necessarily unit) quaternion, normalised: the viewer's sun/moon direction.</summary>
    internal Vec3 RotatedXAxis() {
        // q * (1,0,0) * conj(q) = |q|^2-scaled rotation; the scale cancels in the normalisation.
        var v = new Vec3(W * W + X * X - Y * Y - Z * Z, 2 * (X * Y + W * Z), 2 * (X * Z - W * Y));
        double length = v.Length;
        return length > 0 && double.IsFinite(length) ? new Vec3(v.X / length, v.Y / length, v.Z / length) : new Vec3(1, 0, 0);
    }
}
