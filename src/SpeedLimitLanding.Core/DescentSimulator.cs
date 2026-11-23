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

        /// <summary>Count the solar panels (in sunlight). The planner flies again without them when any of the descent is in
        /// the planet's shadow, so they count only at their weakest.</summary>
        public bool Solar = true;
    }

    public struct TracePoint
    {
        public double Time, Altitude, Speed, VerticalSpeed, Distance, Throttle, Propellant, Charge, Accel;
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

        /// <summary>The batteries ran down to their floor while the electric engines needed more than the ship makes.</summary>
        public bool PowerShort;

        /// <summary>Where that first happened.</summary>
        public double PowerShortAltitude = double.NaN, PowerShortDistance = double.NaN;

        /// <summary>Charge taken from the batteries over the flight (net of what the ship made), and the least left in them.</summary>
        public double ChargeUsed, LowestCharge = double.NaN;

        /// <summary>Some of the descent was in the planet's shadow (solar panels make nothing there).</summary>
        public bool EnteredShadow;

        /// <summary>Where the ship was when the slowdown ended, its surface velocity and the target then (for the planner).</summary>
        public Vec3 SlowdownEndPosition, SlowdownEndVelocity, SlowdownEndTarget;

        public readonly List<TracePoint> Trace = new List<TracePoint>();

        /// <summary>Landed on the target in one piece, never over the limit after the slowdown. (A mixed ship can run its
        /// tanks dry and finish on its electric engines, or the other way round: that still counts.)</summary>
        public bool Landed(double limit) => TouchedDown && Safe && !OverLimit && Miss < LandingPlanner.MaxMiss &&
                                            MaxSpeedAfterSlowdown <= limit;
    }

    /// <summary>
    /// Flies <see cref="DescentGuidance"/> from a moment in orbit to the ground: point mass, inverse-square gravity, the
    /// body's spin carrying the target round, propellant burnt at the fuel engines' fixed flow, thrust following the Isp at
    /// the local pressure, electric engines drawing charge from what the ship makes and then its batteries (down to their
    /// floor; past that they get only what the ship makes), a limited turn rate, optional drag over a flat ground at the
    /// target's height.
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
            PowerModel power = ship.Power ?? new PowerModel();
            double charge = power.Stored, floor = power.Floor, capacity = Math.Max(power.Capacity, power.Stored);
            bool electric = ship.HasElectricEngines;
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

                bool shadow = body.InShadow(r);
                if (shadow) result.EnteredShadow = true;
                double supply = power.SupplyAt(t, settings.Solar && !shadow);
                double pressure = body.PressureAt(altitude);
                double fuelThrust = propellant > 0 ? ship.FuelThrustAt(pressure) : 0;
                // What the electric engines can have at full throttle: everything while the batteries are above their floor,
                // otherwise only what the ship makes.
                double electricAvailable = !electric ? 0 : charge > floor + 1e-6 ? 1 : Math.Min(1, supply / ship.ChargeAtFull);
                double electricThrust = ship.ElectricThrustAt(pressure);
                double maxAccel = (fuelThrust + electricThrust * electricAvailable) / mass;
                if (!(maxAccel > 0) && !electric && propellant <= 0) break;   // nothing left to push with: the rest is a fall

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
                        Distance = GroundDistance(r, tgt, targetRadius), Throttle = cmd.Throttle, Propellant = propellant, Charge = charge,
                        Phase = cmd.Phase,
                    });
                    nextTrace = t + settings.TraceEvery;
                }

                // The guidance's throttle was worked out against maxAccel; turn it into each kind of engine's share.
                double throttle = cmd.Throttle;

                // Electric engines: they ask for charge at the throttle; the ship's supply goes first, then the batteries
                // down to their floor. Short of that they make only the share of thrust the charge they get allows (KSP
                // starves an engine in proportion), and none below a tenth (it flames out).
                double electricShareNow = 0;
                if (electric && throttle > 0)
                {
                    double want = ship.ChargeAtFull * throttle;
                    double fromBattery = Math.Max(0, charge - floor) / dt;
                    double got = Math.Min(want, supply + fromBattery);
                    electricShareNow = want > 0 ? got / want : 0;
                    if (electricShareNow < 0.1) electricShareNow = 0;
                    if (electricShareNow < 0.999 && !result.PowerShort)
                    {
                        result.PowerShort = true;
                        result.PowerShortAltitude = altitude;
                        result.PowerShortDistance = GroundDistance(r, tgt, targetRadius);
                    }

                    charge += (supply - want * electricShareNow) * dt;
                }
                else if (electric)
                {
                    charge += supply * dt;
                }

                charge = Math.Min(Math.Max(charge, 0), capacity);
                if (double.IsNaN(result.LowestCharge) || charge < result.LowestCharge) result.LowestCharge = charge;

                double fuelShare = fuelThrust > 0 ? throttle : 0;
                double thrustApplied = fuelThrust * fuelShare + electricThrust * throttle * electricShareNow;
                if (settings.TraceEvery > 0 && result.Trace.Count > 0 && result.Trace[result.Trace.Count - 1].Time == t)
                {
                    TracePoint last = result.Trace[result.Trace.Count - 1];
                    last.Accel = thrustApplied / mass;
                    result.Trace[result.Trace.Count - 1] = last;
                }
                Vec3 accel = r * (-gravity / radius) + facing * (thrustApplied / mass);
                if (settings.DragArea > 0)
                {
                    double rho = body.DensityAt(altitude);
                    accel -= surfaceVelocity * (0.5 * rho * speed * settings.DragArea / mass);
                }

                v += accel * dt;
                r += v * dt;
                double burnt = flow * fuelShare * dt;
                if (burnt > propellant) burnt = propellant;
                propellant -= burnt;
                mass -= burnt;
                result.PropellantUsed += burnt;
                if (propellant <= 0 && !result.OutOfFuel && burnt > 0)
                {
                    result.OutOfFuel = true;
                    result.DryAltitude = altitude;
                    result.DryDistance = GroundDistance(r, tgt, targetRadius);
                    // With no electric engines to carry on, the rest is a fall; no need to fly it.
                    if (!electric) break;
                }

                t += dt;
            }

            result.ChargeUsed = power.Stored - charge;
            result.Duration = t;
            return result;
        }

        /// <summary>Distance along the ground between the points below <paramref name="a"/> and <paramref name="b"/>.</summary>
        public static double GroundDistance(Vec3 a, Vec3 b, double radius) => Vec3.Angle(a, b) * radius;
    }
}
