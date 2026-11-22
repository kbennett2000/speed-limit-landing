using System;
using System.Diagnostics;
using System.Linq;
using SpeedLimitLanding.Core;
using Xunit;
using Xunit.Abstractions;

namespace SpeedLimitLanding.Core.Tests
{
    public class PlannerTests
    {
        private readonly ITestOutputHelper output;
        public PlannerTests(ITestOutputHelper output) => this.output = output;

        // Kerbin: KSP's numbers. The atmosphere is an approximation (scale height 7 km, top at 70 km): close enough for
        // the planner, which only uses pressure for the engines' Isp.
        public static BodyModel Kerbin()
        {
            var b = new BodyModel
            {
                Name = "Kerbin", Mu = 3.5316e12, Radius = 600000, Spin = new Vec3(0, 0, 2 * Math.PI / 21549.425),
                AtmosphereHeight = 70000, TableStep = 1000,
            };
            b.PressureAtm = Enumerable.Range(0, 71).Select(i => Math.Exp(-i * 1000 / 7000.0)).ToArray();
            b.Density = b.PressureAtm.Select(p => 1.225 * p).ToArray();
            return b;
        }

        public static BodyModel Mun() => new BodyModel
        {
            Name = "Mun", Mu = 6.5138398e10, Radius = 200000, Spin = new Vec3(0, 0, 2 * Math.PI / 138984.38),
        };

        // The test lander: probe core, battery, reaction wheel, two Jumbo-64 tanks, Mainsail, four LT-2 legs.
        public static ShipModel TestLander() => new ShipModel
        {
            Mass = 79300, Propellant = 64000, VacuumThrust = 1500e3, VacuumIsp = 310, SeaLevelIsp = 285,
        };

        // Roughly the Leader Moon Lander: a Skipper on 26 t of propellant.
        public static ShipModel SkipperLander() => new ShipModel
        {
            Mass = 46000, Propellant = 25700, VacuumThrust = 650e3, VacuumIsp = 320, SeaLevelIsp = 280,
        };

        /// <summary>Circular equatorial orbit going east, the target <paramref name="targetAheadDeg"/> ahead of the ship.</summary>
        public static LandingRequest Request(BodyModel body, ShipModel ship, double altitude, double targetAheadDeg, double limit)
        {
            double r = body.Radius + altitude;
            double speed = Math.Sqrt(body.Mu / r);
            double a = targetAheadDeg * Math.PI / 180;
            return new LandingRequest
            {
                Body = body, Ship = ship, Limit = limit,
                Position = new Vec3(r, 0, 0), Velocity = new Vec3(0, speed, 0),
                Target = new Vec3(Math.Cos(a), Math.Sin(a), 0) * (body.Radius + 70),
            };
        }

        [Fact]
        public void TestLanderCanLandFromLowKerbinOrbitAt500()
        {
            var sw = Stopwatch.StartNew();
            LandingPlan plan = LandingPlanner.Plan(Request(Kerbin(), TestLander(), 90000, 60, 500));
            SimResult p = plan.Predicted;
            output.WriteLine($"can land {plan.CanLand} ({plan.Reason}); slowdown in {plan.SlowdownStart:0} s; flights {plan.Flights} in {sw.ElapsedMilliseconds} ms");
            output.WriteLine($"max after slowdown {p.MaxSpeedAfterSlowdown:0.0}, slowdown ended at {p.SlowdownEndAltitude:0} m, propellant {p.PropellantUsed:0} kg, miss {p.Miss:0.0} m, touchdown {p.TouchdownSpeed:0.0} m/s, {p.Duration:0} s");
            foreach (TracePoint t in FlyPlan(Request(Kerbin(), TestLander(), 90000, 60, 500), plan, new SimSettings { TraceEvery = 10 }).Trace)
                output.WriteLine($"  t {t.Time,6:0} {t.Phase,-9} alt {t.Altitude,7:0} v {t.Speed,6:0.0} vz {t.VerticalSpeed,7:0.0} dist {t.Distance,8:0} thr {t.Throttle:0.00} prop {t.Propellant:0}");
            Assert.True(plan.CanLand, plan.Reason);
            Assert.True(p.MaxSpeedAfterSlowdown <= 500);
            Assert.True(p.Miss < 50, $"miss {p.Miss}");
            Assert.True(p.TouchdownSpeed < 4);
        }

        [Fact]
        public void TheGuidanceStillLandsWithDragAndSlowerTurning()
        {
            // Plan without air (as the plugin does), then fly that plan with drag and a ship that turns at 8°/s.
            LandingRequest req = Request(Kerbin(), TestLander(), 90000, 60, 500);
            LandingPlan plan = LandingPlanner.Plan(req, false);
            Assert.True(plan.CanLand, plan.Reason);
            foreach ((double dragArea, double turn) in new[] { (0.0, 8.0), (2.0, 8.0), (6.0, 8.0), (0.0, 4.0), (6.0, 4.0) })
            {
                var settings = new SimSettings { DragArea = dragArea, TurnRateDeg = turn, TraceEvery = 2 };
                SimResult r = FlyPlan(req, plan, settings);
                output.WriteLine($"drag {dragArea} turn {turn}: landed {r.Landed(500)} max {r.MaxSpeedAfterSlowdown:0.0} miss {r.Miss:0.0} touchdown {r.TouchdownSpeed:0.0} propellant {r.PropellantUsed:0} of {req.Ship.Propellant:0}");
                if (dragArea == 0.0 && turn == 4.0)
                    foreach (TracePoint t in r.Trace)
                        output.WriteLine($"  t {t.Time,6:0} {t.Phase,-9} alt {t.Altitude,7:0} v {t.Speed,6:0.0} vz {t.VerticalSpeed,7:0.0} dist {t.Distance,8:0} thr {t.Throttle:0.00} prop {t.Propellant:0}");
                Assert.True(r.Landed(500), $"drag {dragArea} turn {turn}: miss {r.Miss} max {r.MaxSpeedAfterSlowdown} touchdown {r.TouchdownSpeed} dry {r.OutOfFuel}");
            }
        }

        [Fact]
        public void ASkipperLanderIsRefusedForFuel()
        {
            var sw = Stopwatch.StartNew();
            LandingPlan plan = LandingPlanner.Plan(Request(Kerbin(), SkipperLander(), 90000, 60, 500));
            output.WriteLine($"can land {plan.CanLand}: {plan.Reason} {plan.LowestLimitText} ({plan.Flights} flights, {sw.ElapsedMilliseconds} ms)");
            Assert.False(plan.CanLand);
            Assert.Equal(Refusal.Fuel, plan.Refusal);
            Assert.False(double.IsNaN(plan.LowestLimit));
        }

        [Fact]
        public void TooLowALimitIsRefusedForFuelAndTheLowestLimitNamedWorks()
        {
            var sw = Stopwatch.StartNew();
            LandingPlan plan = LandingPlanner.Plan(Request(Kerbin(), TestLander(), 90000, 60, 200));
            output.WriteLine($"can land {plan.CanLand}: {plan.Reason} {plan.LowestLimitText} ({plan.Flights} flights, {sw.ElapsedMilliseconds} ms)");
            Assert.False(plan.CanLand);
            Assert.Equal(Refusal.Fuel, plan.Refusal);
            Assert.True(plan.LowestLimit > 200 && plan.LowestLimit <= 500, plan.LowestLimitText);

            LandingPlan again = LandingPlanner.Plan(Request(Kerbin(), TestLander(), 90000, 60, plan.LowestLimit), false);
            Assert.True(again.CanLand, again.Reason);
            LandingPlan under = LandingPlanner.Plan(Request(Kerbin(), TestLander(), 90000, 60, plan.LowestLimit - 20), false);
            Assert.False(under.CanLand);
        }

        [Fact]
        public void EnginesTooWeakToHoverAreRefused()
        {
            ShipModel weak = TestLander();
            weak.VacuumThrust = 100e3;
            LandingPlan plan = LandingPlanner.Plan(Request(Kerbin(), weak, 90000, 60, 500));
            output.WriteLine(plan.Reason + " " + plan.LowestLimitText);
            Assert.Equal(Refusal.WeakEngines, plan.Refusal);
            Assert.True(double.IsPositiveInfinity(plan.LowestLimit));
        }

        [Fact]
        public void LandsOnTheMunToo()
        {
            ShipModel ship = new ShipModel { Mass = 8000, Propellant = 4000, VacuumThrust = 60e3, VacuumIsp = 345, SeaLevelIsp = 85 };
            LandingRequest req = Request(Mun(), ship, 20000, 40, 200);
            req.Target = req.Target.Normalized() * (200000 + 1500);
            LandingPlan plan = LandingPlanner.Plan(req);
            SimResult p = plan.Predicted;
            output.WriteLine($"can land {plan.CanLand} ({plan.Reason} {plan.LowestLimitText}) max {p?.MaxSpeedAfterSlowdown:0.0} miss {p?.Miss:0.0} propellant {p?.PropellantUsed:0}");
            foreach (TracePoint t in FlyPlan(req, plan, new SimSettings { TraceEvery = 5 }).Trace)
                output.WriteLine($"  t {t.Time,6:0} {t.Phase,-9} alt {t.Altitude,7:0} v {t.Speed,6:0.0} vz {t.VerticalSpeed,7:0.0} dist {t.Distance,8:0} thr {t.Throttle:0.00} prop {t.Propellant:0}");
            Assert.True(plan.CanLand, plan.Reason);
            Assert.True(p.MaxSpeedAfterSlowdown <= 200);
        }

        private static SimResult FlyPlan(LandingRequest req, LandingPlan plan, SimSettings settings)
        {
            // Coast to the slowdown start the plan chose, then fly.
            Vec3 r = req.Position, v = req.Velocity;
            double t = 0, dt = 0.5;
            while (t < plan.SlowdownStart - 1e-9)
            {
                double h = Math.Min(dt, plan.SlowdownStart - t);
                double len = r.Length;
                v += r * (-req.Body.Mu / (len * len * len)) * h;
                r += v * h;
                t += h;
            }

            double spin = req.Body.Spin.Length;
            Vec3 target = Vec3.Rotate(req.Target, req.Body.Spin, spin * plan.SlowdownStart);
            return DescentSimulator.Run(req.Body, req.Ship, r, v, target, req.Limit, settings);
        }
    }
}
