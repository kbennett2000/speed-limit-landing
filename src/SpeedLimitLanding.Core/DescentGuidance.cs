using System;

namespace SpeedLimitLanding.Core
{
    public enum DescentPhase
    {
        /// <summary>A small burn against the orbital motion that drops the low point of the orbit into the atmosphere.</summary>
        Deorbit,

        /// <summary>Falling toward the top of the atmosphere, engines off, pointed ready for the slowdown.</summary>
        Coast,

        /// <summary>Burning against the surface velocity until the ship is down to its cruise speed (just under the limit).</summary>
        Slowdown,

        /// <summary>Flying to the target at no more than the cruise speed.</summary>
        Approach,

        /// <summary>The last metres: nearly upright, coming straight down onto the spot.</summary>
        Touchdown,

        Landed,
    }

    /// <summary>One moment of flight, as the guidance sees it. All vectors in one frame, centred on the body.</summary>
    public struct GuidanceInput
    {
        /// <summary>The ship's centre of mass, relative to the body's centre (m).</summary>
        public Vec3 Position;

        /// <summary>Velocity relative to the (rotating) surface: speed over the ground (m/s).</summary>
        public Vec3 SurfaceVelocity;

        /// <summary>Velocity in a frame that doesn't rotate with the body (m/s).</summary>
        public Vec3 OrbitalVelocity;

        /// <summary>The landing spot on the ground, relative to the body's centre (m).</summary>
        public Vec3 Target;

        /// <summary>Unit vector the engines push along now.</summary>
        public Vec3 Facing;

        /// <summary>Acceleration at full throttle now (m/s²).</summary>
        public double MaxThrustAccel;

        /// <summary>Local gravity (m/s²).</summary>
        public double Gravity;

        /// <summary>Height of the ship's lowest point above the ground below it (m).</summary>
        public double HeightAboveGround;

        public bool Landed;
    }

    public struct GuidanceCommand
    {
        /// <summary>Unit vector to point the engines along.</summary>
        public Vec3 Direction;

        /// <summary>0..1.</summary>
        public double Throttle;

        public DescentPhase Phase;

        /// <summary>Landing legs down.</summary>
        public bool Gear;

        /// <summary>The velocity the guidance is steering toward (m/s), for the log.</summary>
        public Vec3 DesiredVelocity;
    }

    /// <summary>
    /// The steering law: slow to just under the speed limit, then fly a path to the target whose speed never exceeds that,
    /// and touch down upright. The same object flies the ship in the game and in <see cref="DescentSimulator"/>, so what
    /// the planner predicts is what the autopilot does.
    /// </summary>
    /// <remarks>
    /// Speeds are all speed over the ground. The guidance steers toward a "cruise" speed a margin below the limit
    /// (8 %, at least 15 m/s), and anything above halfway into that margin makes it point straight against the motion at
    /// full throttle, so the limit itself is never reached as long as the engines can hold it.
    /// </remarks>
    public sealed class DescentGuidance
    {
        public const double TouchdownSpeed = 1.5;        // m/s, straight down, at the ground
        public const double TouchdownHeight = 60;        // m above the ground: the last part is near-vertical
        public const double GearHeight = 2500;           // m above the ground: legs down
        public const double UprightHeight = 150;         // below this the ship stays within MaxTiltNearGround of upright
        public const double MaxTiltNearGround = 15 * Math.PI / 180;
        public const double MaxBrakingAccel = 15;        // m/s²: the most braking any path plans on, whatever the engines
        public const double MaxAcceleration = 4 * 9.80665; // m/s²: the guidance never asks for more than 4 g, however strong the engines
                                                          // (Kris's electric ships can push 30 g, more than their parts' joints take)
        public const double AimHeightMax = 3000;         // m: far out, aim this far above the target, then come down to it
        public const double TerrainGuardHeight = 1500;   // m: far from the target and this low, stop descending
        private const double VelocityTimeConstant = 1.5; // s: how hard the throttle chases the wanted velocity
        private static readonly double CosFullThrottle = Math.Cos(5 * Math.PI / 180);
        private static readonly double CosNoThrottle = Math.Cos(30 * Math.PI / 180);

        /// <param name="limit">The speed limit over the ground (m/s).</param>
        /// <param name="mu">The body's gravitational parameter (m³/s²).</param>
        /// <param name="radius">Its sea-level radius (m).</param>
        /// <param name="atmosphereHeight">The top of its atmosphere (m), 0 for none.</param>
        /// <param name="position">Where the ship is when the guidance takes over (m, from the body's centre).</param>
        /// <param name="orbitalVelocity">Its velocity then, in a frame that doesn't rotate (m/s).</param>
        public DescentGuidance(double limit, double mu, double radius, double atmosphereHeight, Vec3 position, Vec3 orbitalVelocity)
        {
            Limit = limit;
            Margin = Math.Max(15, 0.08 * limit);
            this.mu = mu;
            this.radius = radius;
            this.atmosphereHeight = atmosphereHeight;
            Phase = StartPhase(position, orbitalVelocity);
        }

        private readonly double mu, radius, atmosphereHeight;

        /// <summary>
        /// With an atmosphere, the slowdown is done just above it, where there's no heating yet: first a small burn lowers the
        /// orbit's low point to half the atmosphere's height, then the ship falls to the top and slows down there. That saves
        /// the long, fuel-hungry descent at the limit from orbit to the top of the air. Without one, it slows down at once.
        /// </summary>
        private DescentPhase StartPhase(Vec3 r, Vec3 v)
        {
            if (atmosphereHeight <= 0) return DescentPhase.Slowdown;
            if (r.Length - radius <= SlowdownTop) return DescentPhase.Slowdown;
            return Periapsis(r, v) - radius > DeorbitPeriapsis * 1.2 ? DescentPhase.Deorbit : DescentPhase.Coast;
        }

        /// <summary>The low point the deorbit burn aims for (m above sea level).</summary>
        public double DeorbitPeriapsis => 0.5 * atmosphereHeight;

        /// <summary>The slowdown is finished above this (m above sea level): the top of the atmosphere plus 2 km.</summary>
        public double SlowdownTop => atmosphereHeight + 2000;

        private double Periapsis(Vec3 r, Vec3 v)
        {
            double h = Vec3.Cross(r, v).Length;
            double energy = 0.5 * v.LengthSquared - mu / r.Length;
            double e = Math.Sqrt(Math.Max(0, 1 + 2 * energy * h * h / (mu * mu)));
            return h * h / (mu * (1 + e));
        }

        /// <summary>
        /// The altitude to start the slowdown at so that it's over by <see cref="SlowdownTop"/>: how far the ship falls during a
        /// slowdown of (speed - cruise) / acceleration seconds, at a little over half its present rate of descent.
        /// </summary>
        public double SlowdownStartAltitude(double speed, double descentRate, double maxAccel)
        {
            double seconds = Math.Max(0, speed - SlowdownEndSpeed) / (0.9 * Math.Max(maxAccel, 1e-6));
            return SlowdownTop + Math.Max(0, descentRate) * seconds * 0.6;
        }

        /// <summary>The player's speed limit (m/s over the ground).</summary>
        public double Limit { get; }

        public double Margin { get; }

        /// <summary>The speed the guidance flies at most, a margin under the limit.</summary>
        public double Cruise => Limit - Margin;

        /// <summary>Above this, everything else gives way to braking straight against the motion.</summary>
        public double GovernorSpeed => Limit - 0.5 * Margin;

        /// <summary>The slowdown goes this far below the limit (half a margin under the cruise speed), so the ship has room to
        /// turn from braking to steering before gravity can bring it back up to the limit.</summary>
        public double SlowdownEndSpeed => Limit - 1.5 * Margin;

        public DescentPhase Phase { get; private set; }

        /// <summary>True once the ship has first come down to the cruise speed (the limit holds from then on).</summary>
        public bool SlowdownDone => Phase >= DescentPhase.Approach;

        private Vec3 lastDirection;

        public GuidanceCommand Step(in GuidanceInput s)
        {
            Vec3 up = s.Position.Normalized();
            Vec3 v = s.SurfaceVelocity;
            double speed = v.Length;
            // The most the guidance ever asks for (MaxAcceleration), and what full throttle gives: throttle = asked / full.
            double full = Math.Max(s.MaxThrustAccel, 1e-6);
            double aMax = Math.Min(full, MaxAcceleration);

            if (s.Landed || Phase == DescentPhase.Landed)
            {
                Phase = DescentPhase.Landed;
                return new GuidanceCommand { Direction = up, Throttle = 0, Phase = Phase, Gear = true };
            }

            if (Phase == DescentPhase.Deorbit || Phase == DescentPhase.Coast)
            {
                double altitude = s.Position.Length - radius;
                double periapsis = Periapsis(s.Position, s.OrbitalVelocity) - radius;
                Vec3 retroSurface = speed > 0.1 ? -v / speed : up;
                if (Phase == DescentPhase.Coast && periapsis > atmosphereHeight) Phase = DescentPhase.Deorbit;
                if (Phase == DescentPhase.Deorbit)
                {
                    if (periapsis > DeorbitPeriapsis && altitude > SlowdownTop)
                    {
                        Vec3 retro = -s.OrbitalVelocity.Normalized();
                        // Ease off over the last few km of periapsis change so it isn't overshot much.
                        double throttle = Math.Min(Clamp((periapsis - DeorbitPeriapsis) / 5000, 0.05, 1), aMax / full) * PointingGate(s.Facing, retro);
                        lastDirection = retro;
                        return new GuidanceCommand { Direction = retro, Throttle = throttle, Phase = Phase, DesiredVelocity = v };
                    }

                    Phase = DescentPhase.Coast;
                }

                double descent = -Vec3.Dot(v, up);
                if (altitude > SlowdownStartAltitude(speed, descent, aMax))
                {
                    lastDirection = retroSurface;
                    return new GuidanceCommand { Direction = retroSurface, Throttle = 0, Phase = Phase, DesiredVelocity = v };
                }

                Phase = DescentPhase.Slowdown;
            }

            if (Phase == DescentPhase.Slowdown)
            {
                if (speed > SlowdownEndSpeed)
                {
                    Vec3 retro = speed > 0.1 ? -v / speed : up;
                    // Full throttle until within about a second of the cruise speed, then ease off so it isn't undershot much,
                    // always with enough to beat the part of gravity that's speeding the ship up.
                    double gravityAlong = Math.Max(0, Vec3.Dot(retro, up)) * s.Gravity;
                    double accel = Math.Min(speed - SlowdownEndSpeed + gravityAlong + 0.05 * aMax, aMax);
                    double throttle = Clamp(accel / full, 0, 1) * PointingGate(s.Facing, retro);
                    lastDirection = retro;
                    return new GuidanceCommand
                    {
                        Direction = retro, Throttle = throttle, Phase = Phase, Gear = s.HeightAboveGround < GearHeight,
                        DesiredVelocity = retro * -Cruise,
                    };
                }

                Phase = DescentPhase.Approach;
            }

            if (Phase == DescentPhase.Approach && s.HeightAboveGround < TouchdownHeight) Phase = DescentPhase.Touchdown;

            double g = s.Gravity;
            double brake = Clamp(0.5 * (aMax - g), 0.3, MaxBrakingAccel);
            double hr = Math.Max(0, s.HeightAboveGround);

            Vec3 toTarget = s.Target - s.Position;
            Vec3 horizontal = toTarget - up * Vec3.Dot(toTarget, up);
            double distance = horizontal.Length;
            Vec3 across = distance > 1e-6 ? horizontal / distance : Vec3.Zero;

            Vec3 desired, feedForward = Vec3.Zero;
            if (Phase == DescentPhase.Touchdown)
            {
                double sideways = Math.Min(distance / 4, 4);
                double profile = Math.Sqrt(2 * brake * Math.Max(hr - 1, 0)), linear = 0.35 * hr;
                double down = TouchdownSpeed + Math.Min(profile, linear);
                desired = across * sideways - up * down;
                // Following the profile down means slowing at its rate: push that much on top (the feedback alone lags).
                // (Fading out over the last metres, where the profile itself goes to zero.)
                feedForward = up * (profile < linear ? brake * Clamp(profile / 3, 0, 1) : 0.35 * Clamp(-Vec3.Dot(v, up), 0, down));
            }
            else
            {
                // Aim at a point above the target (as high as the ship is far away, up to AimHeightMax), so the path ends
                // coming down steeply onto the spot; the speed along it is what the ship can still brake from.
                Vec3 targetUp = s.Target.Normalized();
                Vec3 aim = s.Target + targetUp * Math.Min(distance, AimHeightMax);
                Vec3 toAim = aim - s.Position;
                double remaining = toTarget.Length;
                double profile = Math.Sqrt(2 * brake * remaining), linear = 0.35 * remaining + TouchdownSpeed;
                double pathSpeed = Math.Min(Cruise, Math.Min(profile, linear));
                desired = toAim.Normalized() * pathSpeed;
                if (pathSpeed < Cruise)
                {
                    // On the braking part of the path: slow at the profile's own rate, against the motion.
                    double rate = profile < linear ? brake : 0.35 * Math.Min(pathSpeed, speed);
                    feedForward = speed > 0.1 ? -v / speed * rate : Vec3.Zero;
                }

                // Far from the target and low: don't descend into hills on the way.
                if (hr < TerrainGuardHeight && distance > 2 * hr)
                {
                    double climb = Vec3.Dot(desired, up);
                    double floor = (300 - hr) / 10;   // descend no faster than this; below 300 m, climb back up
                    if (climb < floor) desired += up * (floor - climb);
                }
            }

            if (desired.Length > Cruise) desired = desired.Normalized() * Cruise;

            // Thrust that turns the velocity into the wanted one, plus what holds the ship up against gravity. Never push
            // downward: gravity does that for free.
            Vec3 thrust = (desired - v) / VelocityTimeConstant + feedForward + up * g;
            double vertical = Vec3.Dot(thrust, up);
            Vec3 lateral = thrust - up * vertical;
            thrust = lateral + up * Math.Max(vertical, 0);

            // Where to point: along that thrust, but always with at least half of gravity's worth of "up" in it. While the
            // guidance lets the ship fall it still points roughly where holding it back will be needed, so the engines are
            // ready when they are (a slow-turning ship otherwise ends up side-on and can't brake in time).
            Vec3 pointing = lateral + up * Math.Max(vertical, 0.5 * g);

            if (hr < UprightHeight)
            {
                thrust = LimitTilt(thrust, up, MaxTiltNearGround);
                pointing = LimitTilt(pointing, up, MaxTiltNearGround);
            }

            Vec3 direction;
            double wanted;
            if (speed > GovernorSpeed)
            {
                direction = -v / speed;
                wanted = aMax / full;
            }
            else
            {
                wanted = Math.Min(thrust.Length, aMax) / full;
                direction = pointing.Normalized();
            }

            lastDirection = direction;
            return new GuidanceCommand
            {
                Direction = direction,
                Throttle = Clamp(wanted, 0, 1) * PointingGate(s.Facing, direction),
                Phase = Phase,
                Gear = hr < GearHeight,
                DesiredVelocity = desired,
            };
        }

        /// <summary>1 when the engines point within 5° of where they should, falling to 0 at 30°.</summary>
        private static double PointingGate(Vec3 facing, Vec3 wanted)
        {
            if (facing.LengthSquared == 0) return 1;
            double c = Vec3.Dot(facing.Normalized(), wanted);
            return Clamp((c - CosNoThrottle) / (CosFullThrottle - CosNoThrottle), 0, 1);
        }

        private static Vec3 LimitTilt(Vec3 thrust, Vec3 up, double maxTilt)
        {
            double vertical = Vec3.Dot(thrust, up);
            Vec3 side = thrust - up * vertical;
            double maxSide = Math.Max(vertical, 0) * Math.Tan(maxTilt);
            double sideLength = side.Length;
            if (sideLength > maxSide && sideLength > 0) side = side * (maxSide / sideLength);
            return up * Math.Max(vertical, 0) + side;
        }

        private static double Clamp(double x, double lo, double hi) => x < lo ? lo : x > hi ? hi : x;
    }
}
