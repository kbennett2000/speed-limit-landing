using System;
using System.Collections.Generic;
using System.Linq;

namespace SpeedLimitLanding.Core
{
    /// <summary>What the planner and the simulator need to know about a planet or moon.</summary>
    public sealed class BodyModel
    {
        public string Name = "";

        /// <summary>Gravitational parameter (m³/s²).</summary>
        public double Mu;

        /// <summary>Sea-level radius (m).</summary>
        public double Radius;

        /// <summary>Angular velocity of the body's spin, in the same frame as the positions given with it (rad/s).
        /// A surface point at r moves at Cross(Spin, r).</summary>
        public Vec3 Spin;

        /// <summary>Unit vector from the body toward the Sun, in the same frame; zero when it has none (the Sun itself).
        /// Over a landing the Sun barely moves, so it's held fixed.</summary>
        public Vec3 SunDirection;

        /// <summary>Top of the atmosphere (m above sea level); 0 for none.</summary>
        public double AtmosphereHeight;

        /// <summary>Spacing of the two tables below (m).</summary>
        public double TableStep = 1000;

        /// <summary>Pressure in atmospheres at 0, TableStep, 2·TableStep, ... m (empty: no atmosphere).</summary>
        public double[] PressureAtm = Array.Empty<double>();

        /// <summary>Air density in kg/m³ at the same altitudes.</summary>
        public double[] Density = Array.Empty<double>();

        public double SurfaceGravity => Mu / (Radius * Radius);

        public double PressureAt(double altitude) => Lookup(PressureAtm, altitude);
        public double DensityAt(double altitude) => Lookup(Density, altitude);

        /// <summary>True when <paramref name="position"/> (from the body's centre) is in the body's shadow.</summary>
        public bool InShadow(Vec3 position)
        {
            if (SunDirection.LengthSquared == 0) return false;
            double along = Vec3.Dot(position, SunDirection);
            if (along >= 0) return false;
            return (position - SunDirection * along).Length < Radius;
        }

        private double Lookup(double[] table, double altitude)
        {
            if (table == null || table.Length == 0 || altitude >= AtmosphereHeight) return 0;
            double i = Math.Max(0, altitude) / TableStep;
            int lo = (int)Math.Floor(i);
            if (lo >= table.Length - 1) return table[table.Length - 1];
            double f = i - lo;
            return table[lo] * (1 - f) + table[lo + 1] * f;
        }
    }

    /// <summary>
    /// The ship as one stage: what it weighs, its fuel-burning engines and the propellant they reach, its engines that burn
    /// only electric charge, and its power.
    /// </summary>
    /// <remarks>
    /// All engines share the one throttle. KSP engines burn at a fixed flow at full throttle and their thrust follows the
    /// Isp at the local pressure. An electric engine draws charge at "mass flow × ratio" (KSP's rule for a massless
    /// propellant), so its draw is fixed at a given throttle whatever the pressure; nothing leaves the ship.
    /// </remarks>
    public sealed class ShipModel
    {
        public const double G0 = 9.80665;

        /// <summary>The whole ship now (kg).</summary>
        public double Mass;

        /// <summary>Propellant the fuel engines can reach (kg).</summary>
        public double Propellant;

        /// <summary>Full-throttle thrust of the running fuel engines in vacuum (N).</summary>
        public double VacuumThrust;

        /// <summary>Their combined specific impulse in vacuum and at 1 atm (s).</summary>
        public double VacuumIsp, SeaLevelIsp;

        /// <summary>Full-throttle thrust in vacuum of the running engines that burn only electric charge (N).</summary>
        public double ElectricThrust;

        /// <summary>Their combined specific impulse in vacuum and at 1 atm (s): it sets their thrust in air.</summary>
        public double ElectricVacuumIsp, ElectricSeaLevelIsp;

        /// <summary>Electric charge a second they draw at full throttle.</summary>
        public double ChargeAtFull;

        public PowerModel Power = new PowerModel();

        public bool HasFuelEngines => VacuumThrust > 0 && VacuumIsp > 0;
        public bool HasElectricEngines => ElectricThrust > 0 && ChargeAtFull > 0;

        /// <summary>Propellant flow of the fuel engines at full throttle (kg/s).</summary>
        public double FullFlow => VacuumIsp > 0 ? VacuumThrust / (VacuumIsp * G0) : 0;

        public double IspAt(double pressureAtm) => Lerp(VacuumIsp, SeaLevelIsp, pressureAtm);

        public double FuelThrustAt(double pressureAtm) => FullFlow * IspAt(pressureAtm) * G0;

        public double ElectricThrustAt(double pressureAtm) =>
            ElectricVacuumIsp > 0 ? ElectricThrust * Lerp(ElectricVacuumIsp, ElectricSeaLevelIsp, pressureAtm) / ElectricVacuumIsp : 0;

        /// <summary>Every engine at full throttle, with fuel and power for all of them (N).</summary>
        public double ThrustAt(double pressureAtm) => FuelThrustAt(pressureAtm) + ElectricThrustAt(pressureAtm);

        /// <summary>Delta-v of the fuel engines in vacuum with all their propellant (m/s).</summary>
        public double DeltaV => Propellant > 0 && Mass > Propellant ? VacuumIsp * G0 * Math.Log(Mass / (Mass - Propellant)) : 0;

        public ShipModel With(double mass, double propellant)
        {
            var c = (ShipModel)MemberwiseClone();
            c.Mass = mass;
            c.Propellant = propellant;
            return c;
        }

        private static double Lerp(double vac, double sea, double pressureAtm)
        {
            double p = Math.Max(0, Math.Min(pressureAtm, 1.5));
            return Math.Max(0, vac + (sea - vac) * p);
        }
    }

    /// <summary>A part that makes electric charge: how fast, and for how long its fuel lasts.</summary>
    public struct PowerSource
    {
        public string Kind;      // "reactor", "generator", "fuel cell"
        public double Rate;      // charge a second
        public double Seconds;   // infinite for a part that burns nothing

        public PowerSource(string kind, double rate, double seconds)
        {
            Kind = kind;
            Rate = rate;
            Seconds = seconds;
        }
    }

    /// <summary>
    /// The ship's electric power for a landing: the charge stored, and what it makes. Generators, RTGs, reactors (stock
    /// ModuleGenerator and ModuleResourceConverter ones such as Kris's Jibar Fusion Reactors, and KSP Interstellar's) and fuel
    /// cells each make their rate for as long as their fuel lasts. Solar panels count at their weakest along the descent: in
    /// full sunlight they make their rated output, in the planet's shadow nothing.
    /// </summary>
    public sealed class PowerModel
    {
        /// <summary>Share of the battery capacity a landing never uses: the probe core and steering need it.</summary>
        public const double FloorShare = 0.10;

        public double Stored;
        public double Capacity;
        public readonly List<PowerSource> Sources = new List<PowerSource>();

        /// <summary>Solar panels' output in full sunlight where the ship is (charge a second).</summary>
        public double Solar;

        /// <summary>Power parts that are switched off (or folded), named for the window: "reactor", "solar panel", ...</summary>
        public readonly List<string> SwitchedOff = new List<string>();

        public double Floor => FloorShare * Math.Max(0, Capacity);

        /// <summary>Charge made a second <paramref name="t"/> seconds from now, with or without the solar panels.</summary>
        public double SupplyAt(double t, bool solar)
        {
            double s = solar ? Math.Max(0, Solar) : 0;
            foreach (PowerSource p in Sources)
                if (t < p.Seconds) s += Math.Max(0, p.Rate);
            return s;
        }

        /// <summary>Charge made a second by parts that keep going whatever happens (no solar, no fuel limit beyond an hour).</summary>
        public double Steady => Sources.Where(p => p.Seconds > 3600).Sum(p => Math.Max(0, p.Rate));
    }
}
