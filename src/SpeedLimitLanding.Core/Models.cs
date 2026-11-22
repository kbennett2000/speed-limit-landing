using System;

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

    /// <summary>The ship as one stage: what it weighs, the propellant its running engines can reach, and those engines.</summary>
    public sealed class ShipModel
    {
        public const double G0 = 9.80665;

        /// <summary>The whole ship now (kg).</summary>
        public double Mass;

        /// <summary>Propellant the running engines can reach (kg).</summary>
        public double Propellant;

        /// <summary>Full-throttle thrust of the running engines in vacuum (N).</summary>
        public double VacuumThrust;

        /// <summary>Their combined specific impulse in vacuum and at 1 atm (s).</summary>
        public double VacuumIsp, SeaLevelIsp;

        /// <summary>Propellant flow at full throttle (kg/s). KSP engines burn at a fixed flow; thrust follows the Isp.</summary>
        public double FullFlow => VacuumIsp > 0 ? VacuumThrust / (VacuumIsp * G0) : 0;

        public double IspAt(double pressureAtm)
        {
            double p = Math.Max(0, Math.Min(pressureAtm, 1.5));
            return Math.Max(0, VacuumIsp + (SeaLevelIsp - VacuumIsp) * p);
        }

        public double ThrustAt(double pressureAtm) => FullFlow * IspAt(pressureAtm) * G0;

        /// <summary>Delta-v in vacuum with all the propellant (m/s).</summary>
        public double DeltaV => Propellant > 0 && Mass > Propellant ? VacuumIsp * G0 * Math.Log(Mass / (Mass - Propellant)) : 0;

        public ShipModel With(double mass, double propellant) => new ShipModel
        {
            Mass = mass, Propellant = propellant, VacuumThrust = VacuumThrust, VacuumIsp = VacuumIsp, SeaLevelIsp = SeaLevelIsp,
        };
    }
}
