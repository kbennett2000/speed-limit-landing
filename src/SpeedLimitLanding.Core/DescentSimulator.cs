using System;
using System.Collections.Generic;

namespace SpeedLimitLanding.Core
{
    public sealed class SimSettings
    {
        /// <summary>How fast the ship can turn (degrees a second).</summary>
        public double TurnRateDeg = 15;

        /// <summary>Drag coefficient times area (m²). 0 leaves the air out: the planner does, which only ever costs fuel it
        /// would have saved, never the other way round.</summary>
        public double DragArea;

        /// <summary>Give up after this long from the start of the slowdown (s).</summary>
        public double MaxTime = 4000;

        /// <summary>Record a trace point this often (s); 0 for none.</summary>
        public double TraceEvery;
    }

    public struct TracePoint
    {
        public double Time, Altitude, Speed, VerticalSpeed, Distance, Throttle, Propellant;
        public DescentPhase Phase;
    }

    public sealed class SimResult
    {
        public bool TouchedDown;

        /// <summary>Touched down slowly enough to stay in one piece (under 6 m/s).</summary>
        public bool Safe;

        public bool OutOfFuel;

        /// <summary>Went over the limit after the slowdown.</summary>
        public bool OverLimit;

        public bool TimedOut;

        /// <summary>Fastest speed over the ground after the slowdown (m/s).</summary>
        public double MaxSpeedAfterSlowdown;

        public double PropellantUsed;
        public double TouchdownSpeed;

        /// <summary>Distance along the ground from the target at touchdown (m).</summary>
        public double Miss;

        public double Duration;
        public double SlowdownEndAltitude = double.NaN;

        /// <summary>Where the tanks ran dry, if they did.</summary>
        public double DryAltitude = double.NaN, DryDistance = double.NaN;

        /// <summary>Where the ship was when the slowdown ended, its surface velocity and the target then (for the planner).</summary>
        public Vec3 SlowdownEndPosition, SlowdownEndVelocity, SlowdownEndTarget;

        public readonly List<TracePoint> Trace = new List<TracePoint>();

        public bool Landed(double limit) => TouchedDown && Safe && !OutOfFuel && !OverLimit && Miss < LandingPlanner.MaxMiss &&
                                            MaxSpeedAfterSlowdown <= limit;
    }

    /// <summary>
    /// Flies <see cref="DescentGuidance"/> from a moment in orbit to the ground: point mass, inverse-square gravity, the
    /// body's spin carrying the target round, propellant burnt at the engines' fixed flow, thrust following the Isp at the
    /// local pressure, a limited turn rate, optional drag over a flat ground at the target's height.
    /// </summary>
    public static class DescentSimulator
    {
        /// <param name="position">Ship relative to the body's centre at the start of the slowdown (m), in a frame that doesn't rotate.</param>
        /// <param name="velocity">Its velocity in that frame (m/s).</param>
        /// <param name="target">The landing spot at that moment, relative to the body's centre (m).</param>
        /// <param name="stopAtSlowdownEnd">Stop as soon as the slowdown is over (the planner's quick look).</param>
        public static SimResult Run(BodyModel body, ShipModel ship, Vec3 position, Vec3 velocity, Vec3 target, double limit,
            SimSettings settings = null, bool stopAtSlowdownEnd = false)
        {
            settings ??= new SimSettings();
            var result = new SimResult();
            var guidance = new DescentGuidance(limit, body.Mu, body.Radius, body.AtmosphereHeight, position, velocity);
            double spinRate = body.Spin.Length;
            double targetRadius = target.Length;
            double flow = ship.FullFlow;
            double mass = ship.Mass, propellant = ship.Propellant;
            Vec3 r = position, v = velocity;
            Vec3 facing = (-(v - Vec3.Cross(body.Spin, r))).Normalized();
            double turn = settings.TurnRateDeg * Math.PI / 180;
            double t = 0, nextTrace = 0;

            while (true)
            {
                Vec3 tgt = spinRate > 0 ? Vec3.Rotate(target, body.Spin, spinRate * t) : target;
                Vec3 surfaceVelocity = v - Vec3.Cross(body.Spin, r);
                double radius = r.Length;
                double altitude = radius - body.Radius;
                double height = radius - targetRadius;
                double speed = surfaceVelocity.Length;

                if (guidance.SlowdownDone)
                {
                    if (double.IsNaN(result.SlowdownEndAltitude))
                    {
                        result.SlowdownEndAltitude = altitude;
                        result.SlowdownEndPosition = r;
                        result.SlowdownEndVelocity = surfaceVelocity;
                        result.SlowdownEndTarget = tgt;
                        if (stopAtSlowdownEnd) break;
                    }

                    if (speed > result.MaxSpeedAfterSlowdown) result.MaxSpeedAfterSlowdown = speed;
                    if (speed > limit) result.OverLimit = true;
                }

                if (height <= 0)
                {
                    result.TouchedDown = true;
                    result.TouchdownSpeed = speed;
                    result.Safe = speed < 6;
                    result.Miss = GroundDistance(r, tgt, targetRadius);
                    break;
                }

                if (t > settings.MaxTime)
                {
                    result.TimedOut = true;
                    break;
                }

                double pressure = body.PressureAt(altitude);
                double maxAccel = propellant > 0 ? ship.ThrustAt(pressure) / mass : 0;
                double gravity = body.Mu / (radius * radius);
                GuidanceCommand cmd = guidance.Step(new GuidanceInput
                {
                    Position = r, SurfaceVelocity = surfaceVelocity, OrbitalVelocity = v, Target = tgt, Facing = facing, MaxThrustAccel = maxAccel,
                    Gravity = gravity, HeightAboveGround = height,
                });

                double dt = guidance.Phase == DescentPhase.Coast ? 1 : guidance.Phase <= DescentPhase.Slowdown ? 0.5 : height > 5000 ? 0.5 : height > 300 ? 0.2 : 0.1;
                facing = Vec3.TurnToward(facing, cmd.Direction, turn * dt);

                if (settings.TraceEvery > 0 && t >= nextTrace)
                {
                    result.Trace.Add(new TracePoint
                    {
                        Time = t, Altitude = altitude, Speed = speed, VerticalSpeed = Vec3.Dot(surfaceVelocity, r / radius),
                        Distance = GroundDistance(r, tgt, targetRadius), Throttle = cmd.Throttle, Propellant = propellant, Phase = cmd.Phase,
                    });
                    nextTrace = t + settings.TraceEvery;
                }

                double throttle = propellant > 0 ? cmd.Throttle : 0;
                Vec3 accel = r * (-gravity / radius) + facing * (maxAccel * throttle);
                if (settings.DragArea > 0)
                {
                    double rho = body.DensityAt(altitude);
                    accel -= surfaceVelocity * (0.5 * rho * speed * settings.DragArea / mass);
                }

                v += accel * dt;
                r += v * dt;
                double burnt = flow * throttle * dt;
                if (burnt > propellant) burnt = propellant;
                propellant -= burnt;
                mass -= burnt;
                result.PropellantUsed += burnt;
                if (propellant <= 0 && !result.OutOfFuel && throttle > 0)
                {
                    result.OutOfFuel = true;
                    result.DryAltitude = altitude;
                    result.DryDistance = GroundDistance(r, tgt, targetRadius);
                    // With nothing left the rest is a fall; no need to fly it.
                    break;
                }

                t += dt;
            }

            result.Duration = t;
            return result;
        }

        /// <summary>Distance along the ground between the points below <paramref name="a"/> and <paramref name="b"/>.</summary>
        public static double GroundDistance(Vec3 a, Vec3 b, double radius) => Vec3.Angle(a, b) * radius;
    }
}
