using System;
using System.Linq;
using SpeedLimitLanding.Core;
using Xunit;
using Xunit.Abstractions;

namespace SpeedLimitLanding.Core.Tests
{
    public class ElectricTests
    {
        private readonly ITestOutputHelper output;
        public ElectricTests(ITestOutputHelper output) => this.output = output;

        // Kris's Jibar Side Thruster GIANT: 3,000 kN, Isp 320 (270 at 1 atm), ElectricCharge ratio 200,000. KSP draws a
        // massless propellant at mass flow (t/s) x ratio: 3000 / (320 x 9.80665) x 200000 = 191,194 a second at full.
        private const double GiantThrust = 3000e3, GiantVacIsp = 320, GiantSeaIsp = 270;
        private static readonly double GiantCharge = 3000 / (320 * ShipModel.G0) * 200000;

        private static ShipModel Electric(double mass, int giants, double limiter, PowerModel power) => new ShipModel
        {
            Mass = mass, ElectricThrust = giants * GiantThrust * limiter, ElectricVacuumIsp = GiantVacIsp, ElectricSeaLevelIsp = GiantSeaIsp,
            ChargeAtFull = giants * GiantCharge * limiter, Power = power,
        };

        // The fallback test lander: probe, battery, wheel, Jibar Fusion Reactor (Large, 200,000 charge a second, 40,000
        // stored), an empty Jumbo-64 to carry the legs, three GIANTs at a 10 % thrust limit.
        public static ShipModel ReactorLander()
        {
            var p = new PowerModel { Stored = 44000, Capacity = 44000 };
            p.Sources.Add(new PowerSource("reactor", 200000, 9.2e6));
            return Electric(14000, 3, 0.10, p);
        }

        // Roughly Kris's Nuclear Deep Space Probe: three GIANTs at full, 7.7 million charge in batteries, a KSP Interstellar
        // reactor making a few thousand a second.
        private static ShipModel BatteryProbe(double stored = 7.72e6)
        {
            var p = new PowerModel { Stored = stored, Capacity = 7.72e6 };
            p.Sources.Add(new PowerSource("reactor", 3000, double.PositiveInfinity));
            return Electric(30000, 3, 1.0, p);
        }

        [Fact]
        public void AReactorPoweredElectricLanderLandsAndPowerIsNoLimit()
        {
            LandingPlan plan = LandingPlanner.Plan(PlannerTests.Request(PlannerTests.Kerbin(), ReactorLander(), 90000, 60, 500));
            SimResult p = plan.Predicted;
            output.WriteLine($"can land {plan.CanLand} ({plan.Reason}) max {p.MaxSpeedAfterSlowdown:0.0} miss {p.Miss:0.0} touchdown {p.TouchdownSpeed:0.0} " +
                             $"power short {p.PowerShort} lowest charge {p.LowestCharge:0} used {p.ChargeUsed:0}");
            Assert.True(plan.CanLand, plan.Reason);
            Assert.False(p.PowerShort);
            Assert.True(p.MaxSpeedAfterSlowdown <= 500);
            Assert.True(p.Miss < 50);
        }

        [Fact]
        public void ABatteryShipThatRunsDownIsRefusedForPowerAndTheLowestLimitWorks()
        {
            LandingPlan plan = LandingPlanner.Plan(PlannerTests.Request(PlannerTests.Kerbin(), BatteryProbe(6.4e6), 90000, 60, 500));
            output.WriteLine($"can land {plan.CanLand}: {plan.Reason} {plan.LowestLimitText} ({plan.Flights} flights)");
            Assert.False(plan.CanLand);
            Assert.Equal(Refusal.Power, plan.Refusal);
            Assert.Contains("batteries would run down", plan.Reason);
            Assert.False(double.IsNaN(plan.LowestLimit));
            if (!double.IsPositiveInfinity(plan.LowestLimit))
            {
                LandingPlan again = LandingPlanner.Plan(PlannerTests.Request(PlannerTests.Kerbin(), BatteryProbe(6.4e6), 90000, 60, plan.LowestLimit), false);
                Assert.True(again.CanLand, again.Reason);
            }
        }

        [Fact]
        public void KrisProbeAsSaved()
        {
            // Not an assertion about the answer (the mass is a guess): it shows what the check says for a ship like it.
            LandingPlan plan = LandingPlanner.Plan(PlannerTests.Request(PlannerTests.Kerbin(), BatteryProbe(), 90000, 60, 500));
            SimResult p = plan.Predicted;
            output.WriteLine($"can land {plan.CanLand}: {plan.Reason} {plan.LowestLimitText}; used {p?.ChargeUsed:0} charge, lowest {p?.LowestCharge:0}");
        }

        [Fact]
        public void AMixedShipUsesBoth()
        {
            ShipModel ship = PlannerTests.TestLander();
            ship.ElectricThrust = GiantThrust * 0.2;
            ship.ElectricVacuumIsp = GiantVacIsp;
            ship.ElectricSeaLevelIsp = GiantSeaIsp;
            ship.ChargeAtFull = GiantCharge * 0.2;
            ship.Power = new PowerModel { Stored = 2e5, Capacity = 2e5 };
            ship.Power.Sources.Add(new PowerSource("reactor", 50000, double.PositiveInfinity));
            LandingPlan plan = LandingPlanner.Plan(PlannerTests.Request(PlannerTests.Kerbin(), ship, 90000, 60, 500));
            SimResult p = plan.Predicted;
            output.WriteLine($"can land {plan.CanLand} ({plan.Reason}) propellant {p.PropellantUsed:0} charge used {p.ChargeUsed:0} power short {p.PowerShort}");
            Assert.True(plan.CanLand, plan.Reason);
            // The electric engines share the work, so less propellant than the fuel-only lander needs.
            LandingPlan fuelOnly = LandingPlanner.Plan(PlannerTests.Request(PlannerTests.Kerbin(), PlannerTests.TestLander(), 90000, 60, 500), false);
            Assert.True(p.PropellantUsed < fuelOnly.Predicted.PropellantUsed);
        }

        [Fact]
        public void SolarCountsOnlyInSunlight()
        {
            var power = new PowerModel { Stored = 1000, Capacity = 1000, Solar = 1e6 };
            ShipModel ship = Electric(14000, 3, 0.10, power);
            BodyModel kerbin = PlannerTests.Kerbin();
            LandingRequest req = PlannerTests.Request(kerbin, ship, 90000, 60, 500);
            // The Sun straight behind the target: the whole descent is on the night side.
            kerbin.SunDirection = -req.Target.Normalized();
            LandingPlan night = LandingPlanner.Plan(req, false);
            output.WriteLine($"night: {night.CanLand} {night.Reason}");
            Assert.False(night.CanLand);
            Assert.Equal(Refusal.Power, night.Refusal);
            Assert.Contains("shadow", night.Reason);
            // The Sun over the target, and the whole way down in daylight: the panels carry it.
            kerbin.SunDirection = req.Target.Normalized();
            LandingPlan day = LandingPlanner.Plan(req, false);
            output.WriteLine($"day: {day.CanLand} {day.Reason} shadow {day.Predicted?.EnteredShadow}");
            Assert.True(day.CanLand || day.Predicted.EnteredShadow, day.Reason);
        }

        [Fact]
        public void TheGuidanceNeverAsksForMoreThanFourG()
        {
            // Full power: 9,000 kN on 30 t is about 30 g.
            ShipModel ship = BatteryProbe();
            LandingRequest req = PlannerTests.Request(PlannerTests.Kerbin(), ship, 90000, 60, 800);
            LandingPlan plan = LandingPlanner.Plan(req, false);
            SimResult r = DescentSimulator.Run(req.Body, ship, req.Position, req.Velocity, req.Target, 800, new SimSettings { TraceEvery = 0.5 });
            double full = ship.ElectricThrust / ship.Mass;
            double worst = r.Trace.Max(t => t.Accel);
            output.WriteLine($"plan {plan.CanLand} {plan.Reason}; most applied {worst:0.0} m/s² of {full:0.0} available");
            Assert.True(worst <= DescentGuidance.MaxAcceleration * 1.0001, $"{worst}");
        }
    }
}
