using System;

namespace SpeedLimitLanding.Core
{
    /// <summary>A 3D vector of doubles (metres, m/s, m/s², whatever the caller uses).</summary>
    public readonly struct Vec3
    {
        public readonly double X, Y, Z;

        public Vec3(double x, double y, double z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public static readonly Vec3 Zero = new Vec3(0, 0, 0);

        public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
        public double LengthSquared => X * X + Y * Y + Z * Z;

        public bool IsFinite => !(double.IsNaN(X) || double.IsNaN(Y) || double.IsNaN(Z) ||
                                  double.IsInfinity(X) || double.IsInfinity(Y) || double.IsInfinity(Z));

        /// <summary>Unit vector in this direction, or zero for the zero vector.</summary>
        public Vec3 Normalized()
        {
            double len = Length;
            return len > 0 ? this / len : Zero;
        }

        public static double Dot(Vec3 a, Vec3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

        public static Vec3 Cross(Vec3 a, Vec3 b) =>
            new Vec3(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

        /// <summary>Angle between two vectors in radians (0 if either is zero).</summary>
        public static double Angle(Vec3 a, Vec3 b)
        {
            double la = a.Length, lb = b.Length;
            if (la == 0 || lb == 0) return 0;
            return Math.Acos(Math.Max(-1, Math.Min(1, Dot(a, b) / (la * lb))));
        }

        /// <summary>
        /// <paramref name="v"/> turned about <paramref name="axis"/> by <paramref name="angle"/> radians, in the sense
        /// that makes d/dt of the result equal Cross(axis * rate, v) for a positive rate (so a body spinning with angular
        /// velocity w carries a surface point r along Cross(w, r)).
        /// </summary>
        public static Vec3 Rotate(Vec3 v, Vec3 axis, double angle)
        {
            Vec3 k = axis.Normalized();
            if (k.LengthSquared == 0 || angle == 0) return v;
            double c = Math.Cos(angle), s = Math.Sin(angle);
            return v * c + Cross(k, v) * s + k * (Dot(k, v) * (1 - c));
        }

        /// <summary>Turn unit vector <paramref name="from"/> toward unit vector <paramref name="to"/> by at most <paramref name="maxAngle"/> radians.</summary>
        public static Vec3 TurnToward(Vec3 from, Vec3 to, double maxAngle)
        {
            double angle = Angle(from, to);
            if (angle <= maxAngle || angle < 1e-9) return to.Normalized();
            Vec3 axis = Cross(from, to);
            if (axis.LengthSquared < 1e-18)
            {
                // Opposite directions: turn about any axis at right angles to 'from'.
                axis = Cross(from, Math.Abs(from.X) < 0.9 ? new Vec3(1, 0, 0) : new Vec3(0, 1, 0));
            }

            return Rotate(from, axis, maxAngle).Normalized();
        }

        public static Vec3 operator +(Vec3 a, Vec3 b) => new Vec3(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static Vec3 operator -(Vec3 a, Vec3 b) => new Vec3(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static Vec3 operator -(Vec3 a) => new Vec3(-a.X, -a.Y, -a.Z);
        public static Vec3 operator *(Vec3 a, double s) => new Vec3(a.X * s, a.Y * s, a.Z * s);
        public static Vec3 operator *(double s, Vec3 a) => a * s;
        public static Vec3 operator /(Vec3 a, double s) => new Vec3(a.X / s, a.Y / s, a.Z / s);

        public override string ToString() => $"({X:G6}, {Y:G6}, {Z:G6})";
    }
}
