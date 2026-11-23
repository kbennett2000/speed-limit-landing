using System;
using System.Collections.Generic;
using System.Globalization;

namespace SpeedLimitLanding.Core
{
    public sealed class LandingRequest
    {
        public BodyModel Body;
        public ShipModel Ship;

        /// <summary>Ship relative to the body's centre now (m), in a frame that doesn't rotate.</summary>
        public Vec3 Position;

        /// <summary>Its velocity in that frame now (m/s): the orbital velocity, not the surface one.</summary>
        public Vec3 Velocity;

        /// <summary>The landing spot now, relative to the body's centre (m).</summary>
        public Vec3 Target;

        /// <summary>Speed limit over the ground (m/s).</summary>
        public double Limit;

        /// <summary>The slowdown starts no sooner than this (s), so there's time to turn and stop time warp.</summary>
        public double MinLead = 45;
    }

    public enum Refusal
    {
        None,
        NoEngine,
        NoPropellant,
        AlreadyLanded,
        WeakEngines,
        Fuel,
        Power,
        Thrust,
        HardTouchdown,
        NoPath,
    }

    public sealed class LandingPlan
    {
        public bool CanLand;

        /// <summary>When to start the slowdown, seconds from the moment the request describes.</summary>
        public double SlowdownStart;

        public SimResult Predicted;
        public Refusal Refusal;

        /// <summary>Why not, in a sentence for the player (empty when it can land).</summary>
        public string Reason = "";

        /// <summary>The lowest limit this ship could hold to this target (m/s): NaN when it can land at the limit asked
        /// for (not searched), +infinity when no limit works.</summary>
        public double LowestLimit = double.NaN;

        public string LowestLimitText => double.IsNaN(LowestLimit) ? "" :
            double.IsPositiveInfinity(LowestLimit) ? "This ship can't land at this target at any speed limit." :
            "Lowest limit this ship could hold: " + LandingPlanner.Speed(LowestLimit) + ".";

        /// <summary>Simulated flights it took (for the log).</summary>
        public int Flights;
    }

    /// <summary>
    /// Can this ship land at the target holding the limit, and when should the slowdown start? Tries slowdown start times
    /// over the next orbit, flies each in <see cref="DescentSimulator"/> with the guidance the autopilot uses, and keeps the
    /// one that lands on the target with the least propellant (keeping <see cref="Reserve"/> of it spare). When none
    /// works it says why and searches for the lowest limit that would.
    /// </summary>
    public static class LandingPlanner
    {
        public const double Reserve = 0.05;   // share of the propellant the plan keeps spare
        public const double MaxMiss = 100;    // m from the target, in the simulator
        private const double CoastStep = 2;   // s
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static LandingPlan Plan(LandingRequest req, bool findLowestLimit = true, SimSettings settings = null)
        {
            settings ??= new SimSettings();
            var plan = new LandingPlan();
            ShipModel ship = req.Ship;
            BodyModel body = req.Body;

            if (!ship.HasFuelEngines && !ship.HasElectricEngines)
                return Refuse(plan, Refusal.NoEngine, "No engine is running. Stage or activate the engine that will land the ship.");
            if (!(ship.Propellant > 0) && !ship.HasElectricEngines)
                return Refuse(plan, Refusal.NoPropellant, "The running engines can't reach any propellant.");
            if (!ship.HasFuelEngines && !(ship.Power.Stored - ship.Power.Floor > 0) && !(ship.Power.SupplyAt(0, true) > 0))
                return Refuse(plan, Refusal.Power, "The electric engines have no power: the batteries are flat and nothing on the ship makes electric charge." +
                                                   SwitchedOffNote(ship.Power));

            double targetRadius = req.Target.Length;
            if (req.Position.Length - targetRadius < 50 && (req.Velocity - Vec3.Cross(body.Spin, req.Position)).Length < 5)
                return Refuse(plan, Refusal.AlreadyLanded, "The ship is already on the ground.");

            double emptyTwr = ship.ThrustAt(body.PressureAt(0)) / ((ship.Mass - ship.Propellant) * body.SurfaceGravity);
            if (emptyTwr < 1.05)
            {
                Refuse(plan, Refusal.WeakEngines,
                    $"Not enough thrust: even with empty tanks the engines lift only {emptyTwr.ToString("0.00", Inv)} times the ship's weight " +
                    $"at {body.Name}'s surface, and holding a speed limit near the ground needs more than that.");
                if (findLowestLimit) plan.LowestLimit = double.PositiveInfinity;
                return plan;
            }

            Coast coast = Coast.Build(body, req.Position, req.Velocity, targetRadius);
            Attempt best = Evaluate(req, req.Limit, coast, settings, plan);
            if (best.Result != null && best.Result.Landed(req.Limit))
            {
                plan.CanLand = true;
                plan.SlowdownStart = best.Start;
                plan.Predicted = best.Result;
                return plan;
            }

            plan.Predicted = best.Result;
            plan.SlowdownStart = best.Start;
            Explain(plan, best, req);

            if (findLowestLimit && plan.Refusal != Refusal.NoPath)
            {
                double surfaceSpeed = (req.Velocity - Vec3.Cross(body.Spin, req.Position)).Length;
                double hi = Math.Max(req.Limit * 2, surfaceSpeed + 100);
                if (!Lands(req, hi, coast, settings, plan))
                {
                    hi = Math.Max(hi, surfaceSpeed * 2);
                    if (!Lands(req, hi, coast, settings, plan)) hi = double.PositiveInfinity;
                }

                if (!double.IsPositiveInfinity(hi))
                {
                    double lo = req.Limit;
                    while (hi - lo > 10)
                    {
                        double mid = 0.5 * (lo + hi);
                        if (Lands(req, mid, coast, settings, plan)) hi = mid;
                        else lo = mid;
                    }

                    hi = Math.Ceiling(hi / 10) * 10;
                }

                plan.LowestLimit = hi;
            }

            return plan;
        }

        private static bool Lands(LandingRequest req, double limit, Coast coast, SimSettings settings, LandingPlan plan)
        {
            Attempt a = Evaluate(req, limit, coast, settings, plan);
            return a.Result != null && a.Result.Landed(limit);
        }

        private struct Attempt
        {
            public double Start;
            public SimResult Result;
        }

        private static Attempt Evaluate(LandingRequest req, double limit, Coast coast, SimSettings settings, LandingPlan plan)
        {
            ShipModel ship = req.Ship.With(req.Ship.Mass, req.Ship.Propellant * (1 - Reserve));
            double first = req.MinLead, last = Math.Max(first, coast.Horizon - 30);

            // Quick look: for start times every few seconds, where does the slowdown end, and is the target still ahead of the
            // ship then or already behind it? Landing works near where that flips, so the full flights are flown there.
            var starts = new List<double>();
            var ahead = new List<double>();
            for (double t0 = first; t0 <= last + 1e-6; t0 += QuickStep)
            {
                SimResult quick = Fly(req, ship, limit, coast, t0, settings, plan, true);
                if (quick == null || double.IsNaN(quick.SlowdownEndAltitude)) continue;
                starts.Add(t0);
                ahead.Add(AlongTrack(quick));
            }

            var centres = new List<double>();
            for (int i = 1; i < starts.Count; i++)
            {
                if (ahead[i - 1] >= 0 && ahead[i] < 0 && starts[i] - starts[i - 1] <= QuickStep * 1.5)
                {
                    double f = ahead[i - 1] / (ahead[i - 1] - ahead[i]);
                    centres.Add(starts[i - 1] + f * (starts[i] - starts[i - 1]));
                }
            }

            Attempt winner = default;
            if (centres.Count == 0)
            {
                // The target never passes under where a slowdown ends (the batteries or tanks give out before the slowdown
                // is over near it): fly a coarse spread in full anyway, so the refusal can say what runs out and where.
                for (double t0 = first; t0 <= last + 1e-6; t0 += Math.Max(QuickStep, (last - first) / 24))
                    Consider(ref winner, Fly(req, ship, limit, coast, t0, settings, plan, false), t0, limit);
            }

            if (centres.Count == 0 && starts.Count > 0)
            {
                // Never passes over (too far off the ground track, or the orbit ends first): try nearest approach.
                int best = 0;
                for (int i = 1; i < starts.Count; i++)
                    if (Math.Abs(ahead[i]) < Math.Abs(ahead[best])) best = i;
                centres.Add(starts[best]);
            }

            foreach (double c in centres)
            {
                for (int k = -FineSteps; k <= FineSteps; k++)
                {
                    double t0 = c + k * FineStep;
                    if (t0 < first || t0 > last) continue;
                    Consider(ref winner, Fly(req, ship, limit, coast, t0, settings, plan, false), t0, limit);
                }
            }

            return winner;
        }

        private const double QuickStep = 4;     // s between start times in the quick look
        private const double FineStep = 2;      // s between start times flown in full
        private const int FineSteps = 20;       // flown in full either side of each place the target passes under

        /// <summary>How far ahead of the ship, along its motion over the ground, the target is when the slowdown ends (m).</summary>
        private static double AlongTrack(SimResult quick)
        {
            Vec3 up = quick.SlowdownEndPosition.Normalized();
            Vec3 v = quick.SlowdownEndVelocity;
            Vec3 forward = v - up * Vec3.Dot(v, up);
            if (forward.LengthSquared < 1e-6) return 0;
            Vec3 toTarget = quick.SlowdownEndTarget - quick.SlowdownEndPosition;
            return Vec3.Dot(toTarget, forward.Normalized());
        }

        private static SimResult Fly(LandingRequest req, ShipModel ship, double limit, Coast coast, double t0, SimSettings settings,
            LandingPlan plan, bool quick)
        {
            if (!coast.StateAt(t0, out Vec3 r, out Vec3 v)) return null;
            double spin = req.Body.Spin.Length;
            Vec3 target = spin > 0 ? Vec3.Rotate(req.Target, req.Body.Spin, spin * t0) : req.Target;
            plan.Flights++;
            SimResult result = DescentSimulator.Run(req.Body, ship, r, v, target, limit, settings, quick);
            if (!quick && result.EnteredShadow && ship.HasElectricEngines && ship.Power.Solar > 0 && settings.Solar)
            {
                // Part of it is in the planet's shadow: solar panels count at their weakest, which is nothing.
                var dark = new SimSettings { TurnRateDeg = settings.TurnRateDeg, DragArea = settings.DragArea, MaxTime = settings.MaxTime, TraceEvery = settings.TraceEvery, Solar = false };
                plan.Flights++;
                result = DescentSimulator.Run(req.Body, ship, r, v, target, limit, dark, quick);
                result.EnteredShadow = true;
            }

            return result;
        }

        private static void Consider(ref Attempt best, SimResult r, double t0, double limit)
        {
            if (r == null) return;
            if (best.Result == null || Score(r, limit) > Score(best.Result, limit))
                best = new Attempt { Start = t0, Result = r };
        }

        // Landed beats everything (then less propellant, then less battery charge, is better); then a safe touchdown off
        // target; then the attempt that got furthest before the tanks ran dry or the batteries ran down; then the rest.
        private static double Score(SimResult r, double limit)
        {
            if (r.Landed(limit)) return 3e9 - r.PropellantUsed - Math.Max(0, r.ChargeUsed) * 1e-3;
            if (r.TouchedDown && r.Safe && !r.OutOfFuel && !r.PowerShort && !r.OverLimit) return 2e9 - r.Miss;
            if (r.OutOfFuel || r.PowerShort)
            {
                double alt = r.PowerShort && !(r.OutOfFuel && r.DryAltitude < r.PowerShortAltitude) ? r.PowerShortAltitude : r.DryAltitude;
                double dist = r.PowerShort && !(r.OutOfFuel && r.DryAltitude < r.PowerShortAltitude) ? r.PowerShortDistance : r.DryDistance;
                return 1e9 - alt - dist;
            }

            return -r.MaxSpeedAfterSlowdown - (r.TouchedDown ? r.Miss : 1e7);
        }

        private static void Explain(LandingPlan plan, Attempt best, LandingRequest req)
        {
            SimResult r = best.Result;
            string limit = Speed(req.Limit);
            if (r == null)
            {
                Refuse(plan, Refusal.NoPath, "No slowdown in the next orbit leads to the target.");
                return;
            }

            if (r.PowerShort && (!req.Ship.HasFuelEngines || !r.OutOfFuel || r.PowerShortAltitude >= r.DryAltitude))
            {
                PowerModel pw = req.Ship.Power;
                double supply = pw.SupplyAt(0, !r.EnteredShadow);
                string makes = supply > 0
                    ? $"the ship makes {Rate(supply)}" + (r.EnteredShadow && pw.Solar > 0 ? " (its solar panels not counted: part of the descent is in the planet's shadow)" : "")
                    : "the ship makes no charge of its own" + (r.EnteredShadow && pw.Solar > 0 ? " in the planet's shadow, where part of the descent is" : "");
                Refuse(plan, Refusal.Power,
                    $"Not enough power to hold {limit} all the way down: the batteries would run down {Km(r.PowerShortAltitude)} up and " +
                    $"{Km(r.PowerShortDistance)} from the target. The engines need {Rate(req.Ship.ChargeAtFull)} at full throttle, {makes}, and " +
                    $"the batteries hold {Charge(Math.Max(0, pw.Stored - pw.Floor))} above the {PowerModel.FloorShare * 100:0} % kept for the probe core." +
                    SwitchedOffNote(pw));
            }
            else if (r.OutOfFuel)
            {
                Refuse(plan, Refusal.Fuel,
                    $"Not enough fuel to hold {limit} all the way down: the tanks would run dry {Km(r.DryAltitude)} up and {Km(r.DryDistance)} " +
                    $"from the target. This ship has {Speed(req.Ship.DeltaV)} of delta-v; the plan keeps {Reserve * 100:0} % of the fuel spare.");
            }
            else if (r.OverLimit)
            {
                Refuse(plan, Refusal.Thrust,
                    $"Not enough thrust to hold {limit}: on the way down the ship would reach {Speed(r.MaxSpeedAfterSlowdown)}.");
            }
            else if (r.TouchedDown && !r.Safe)
            {
                Refuse(plan, Refusal.HardTouchdown,
                    $"Not enough thrust to touch down gently: the ship would hit the ground at {Speed(r.TouchdownSpeed)}.");
            }
            else
            {
                Refuse(plan, Refusal.NoPath,
                    r.TouchedDown
                        ? $"No slowdown in the next orbit reaches the target: the closest touchdown is {Km(r.Miss)} away."
                        : "No slowdown in the next orbit reaches the target.");
            }
        }

        private static LandingPlan Refuse(LandingPlan plan, Refusal why, string reason)
        {
            plan.CanLand = false;
            plan.Refusal = why;
            plan.Reason = reason;
            return plan;
        }

        public static string Speed(double v) => v.ToString("#,0", Inv) + " m/s";

        public static string Rate(double chargePerSecond) => chargePerSecond.ToString("#,0", Inv) + " electric charge a second";

        public static string Charge(double charge) => charge.ToString("#,0", Inv) + " electric charge";

        /// <summary>" Your reactor is switched off: switch it on and check again." for power parts that are off, or "".</summary>
        public static string SwitchedOffNote(PowerModel power)
        {
            if (power == null || power.SwitchedOff.Count == 0) return "";
            var groups = new List<string>();
            foreach (var g in System.Linq.Enumerable.GroupBy(power.SwitchedOff, x => x))
            {
                int n = System.Linq.Enumerable.Count(g);
                string state = g.Key == "solar panel" ? "folded" : "switched off";
                groups.Add(n == 1 ? $"your {g.Key} is {state}" : $"your {n} {g.Key}s are {state}");
            }

            string text = groups.Count == 1 ? groups[0] : string.Join(", ", groups.GetRange(0, groups.Count - 1)) + " and " + groups[groups.Count - 1];
            return " " + char.ToUpperInvariant(text[0]) + text.Substring(1) + ": turn " + (power.SwitchedOff.Count == 1 ? "it" : "them") + " on and check again.";
        }

        public static string Km(double m) => m >= 10000 ? (m / 1000).ToString("#,0", Inv) + " km" :
            m >= 1000 ? (m / 1000).ToString("0.0", Inv) + " km" : m.ToString("0", Inv) + " m";

        /// <summary>The coasting path from now, sampled every <see cref="CoastStep"/> seconds, up to an orbit and a half ahead.</summary>
        private sealed class Coast
        {
            private readonly List<Vec3> positions = new List<Vec3>();
            private readonly List<Vec3> velocities = new List<Vec3>();
            private double mu;
            public double Horizon;

            public static Coast Build(BodyModel body, Vec3 r, Vec3 v, double groundRadius)
            {
                var c = new Coast { mu = body.Mu };
                double energy = 0.5 * v.LengthSquared - body.Mu / r.Length;
                double horizon = 3600;
                if (energy < 0)
                {
                    double a = -body.Mu / (2 * energy);
                    horizon = Math.Min(1.5 * 2 * Math.PI * Math.Sqrt(a * a * a / body.Mu) + 300, 6 * 3600);
                }

                double t = 0;
                c.positions.Add(r);
                c.velocities.Add(v);
                while (t < horizon)
                {
                    c.Rk4(ref r, ref v, CoastStep);
                    t += CoastStep;
                    if (r.Length <= groundRadius) break;
                    c.positions.Add(r);
                    c.velocities.Add(v);
                }

                c.Horizon = (c.positions.Count - 1) * CoastStep;
                return c;
            }

            public bool StateAt(double t, out Vec3 r, out Vec3 v)
            {
                int i = (int)Math.Floor(t / CoastStep);
                if (t < 0 || i >= positions.Count) { r = v = Vec3.Zero; return false; }
                r = positions[i];
                v = velocities[i];
                double rest = t - i * CoastStep;
                if (rest > 1e-9) Rk4(ref r, ref v, rest);
                return true;
            }

            private Vec3 Gravity(Vec3 r)
            {
                double len = r.Length;
                return r * (-mu / (len * len * len));
            }

            private void Rk4(ref Vec3 r, ref Vec3 v, double dt)
            {
                Vec3 k1v = Gravity(r), k1r = v;
                Vec3 k2v = Gravity(r + k1r * (dt / 2)), k2r = v + k1v * (dt / 2);
                Vec3 k3v = Gravity(r + k2r * (dt / 2)), k3r = v + k2v * (dt / 2);
                Vec3 k4v = Gravity(r + k3r * dt), k4r = v + k3v * dt;
                r += (k1r + 2 * k2r + 2 * k3r + k4r) * (dt / 6);
                v += (k1v + 2 * k2v + 2 * k3v + k4v) * (dt / 6);
            }
        }
    }
}
