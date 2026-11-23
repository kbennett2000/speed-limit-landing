using System;
using System.Collections.Generic;
using System.Linq;
using SpeedLimitLanding.Core;
using UnityEngine;

namespace SpeedLimitLanding
{
    /// <summary>KSP's vectors to ours and back. Any fixed frame works for the guidance, so KSP's world axes are used as they are.</summary>
    public static class Frame
    {
        public static Vec3 ToVec(Vector3d v) => new Vec3(v.x, v.y, v.z);
        public static Vector3d ToWorld(Vec3 v) => new Vector3d(v.X, v.Y, v.Z);
    }

    /// <summary>A landing target: a body and a spot on it.</summary>
    public sealed class LandingTarget
    {
        public CelestialBody Body;
        public double Latitude, Longitude;
        public string Name = "";

        /// <summary>The spot on the ground now, relative to the body's centre, in KSP's world axes.</summary>
        public Vector3d Position()
        {
            double alt = Body.TerrainAltitude(Latitude, Longitude);
            if (Body.ocean && alt < 0) alt = 0;
            return Body.GetWorldSurfacePosition(Latitude, Longitude, alt) - Body.position;
        }

        public string Describe() => (string.IsNullOrEmpty(Name) ? $"{Latitude:0.0000}°, {Longitude:0.0000}°" : Name) + " on " + Body.bodyName;
    }

    public static class KspAdapters
    {
        /// <summary>The ship as one stage, from its running engines and the propellant they reach. Null with a reason when it can't be read.</summary>
        public static ShipModel ReadShip(Vessel vessel, out string problem)
        {
            problem = null;
            List<ModuleEngines> engines = vessel.FindPartModulesImplementing<ModuleEngines>()
                .Where(e => e.EngineIgnited && e.isEnabled && !e.flameout)
                .ToList();
            var ship = new ShipModel { Mass = vessel.totalMass * 1000.0 };
            if (engines.Count == 0)
            {
                problem = "No engine is running. Stage or activate the engine that will land the ship.";
                return ship;
            }

            double thrust = 0, flow = 0, seaLevelThrust = 0;
            var reach = new Dictionary<int, double>();          // resource id -> units the engines can reach
            Dictionary<int, double> mix = null;                 // resource id -> units per unit of mix (the first engine's)
            var density = new Dictionary<int, double>();        // resource id -> kg per unit
            foreach (ModuleEngines e in engines)
            {
                double t = e.maxThrust * (e.thrustPercentage / 100.0) * 1000.0;   // kN -> N
                double ispVac = e.atmosphereCurve.Evaluate(0f), ispSea = e.atmosphereCurve.Evaluate(1f);
                if (!(t > 0) || !(ispVac > 0)) continue;
                double f = t / (ispVac * ShipModel.G0);
                thrust += t;
                flow += f;
                seaLevelThrust += f * ispSea * ShipModel.G0;

                var engineMix = new Dictionary<int, double>();
                foreach (Propellant p in e.propellants)
                {
                    PartResourceDefinition def = PartResourceLibrary.Instance.GetDefinition(p.name);
                    if (def == null || p.ratio <= 0 || def.density <= 0 || p.ignoreForIsp) continue;
                    e.part.GetConnectedResourceTotals(def.id, p.GetFlowMode(), out double amount, out double _, true);
                    reach[def.id] = Math.Max(reach.TryGetValue(def.id, out double seen) ? seen : 0, amount);
                    engineMix[def.id] = p.ratio;
                    density[def.id] = def.density * 1000.0;   // t -> kg
                }

                mix ??= engineMix;
            }

            if (!(thrust > 0) || mix == null || mix.Count == 0)
            {
                problem = "The running engines report no thrust or burn nothing KSP can weigh.";
                return ship;
            }

            ship.VacuumThrust = thrust;
            ship.VacuumIsp = thrust / (flow * ShipModel.G0);
            ship.SeaLevelIsp = seaLevelThrust / (flow * ShipModel.G0);

            // Units of mix until the first propellant runs out, times the mix's mass per unit.
            double units = mix.Min(kv => (reach.TryGetValue(kv.Key, out double a) ? a : 0) / kv.Value);
            double kgPerUnit = mix.Sum(kv => kv.Value * density[kv.Key]);
            ship.Propellant = Math.Max(0, Math.Min(units * kgPerUnit, ship.Mass * 0.999));
            return ship;
        }

        /// <summary>
        /// The body: gravity, size, spin and atmosphere. The spin's sign is checked against KSP's own surface velocity at the
        /// ship (orbital minus surface velocity must equal Cross(spin, position)), so the planner turns the target the right way.
        /// </summary>
        public static BodyModel ReadBody(CelestialBody body, Vessel vessel)
        {
            var model = new BodyModel
            {
                Name = body.bodyName, Mu = body.gravParameter, Radius = body.Radius, Spin = Frame.ToVec(body.angularVelocity),
                AtmosphereHeight = body.atmosphere ? body.atmosphereDepth : 0,
            };
            if (vessel != null)
            {
                Vec3 r = Frame.ToVec(vessel.CoMD - body.position);
                Vec3 frame = Frame.ToVec(vessel.obt_velocity - vessel.srf_velocity);
                Vec3 spun = Vec3.Cross(model.Spin, r);
                if (spun.LengthSquared > 1e-6 && Vec3.Dot(spun, frame) < 0)
                {
                    model.Spin = -model.Spin;
                    Debug.Log("[SpeedLimitLanding] body spin sign flipped to match KSP's surface velocity");
                }
            }

            if (body.atmosphere && body.atmosphereDepth > 0)
            {
                model.TableStep = Math.Max(250, body.atmosphereDepth / 200);
                int n = (int)Math.Ceiling(body.atmosphereDepth / model.TableStep) + 1;
                model.PressureAtm = new double[n];
                model.Density = new double[n];
                for (int i = 0; i < n; i++)
                {
                    double alt = Math.Min(i * model.TableStep, body.atmosphereDepth);
                    double kpa = body.GetPressure(alt);
                    model.PressureAtm[i] = kpa * PhysicsGlobals.KpaToAtmospheres;
                    model.Density[i] = body.GetDensity(kpa, body.GetTemperature(alt));
                }
            }

            return model;
        }

        /// <summary>Every launch pad on <paramref name="body"/>: KSP's own launch sites built for the VAB (pads, not runways) and
        /// Kerbal Konstructs' VAB launch sites, found the way MechJeb's Landing Guidance finds them.</summary>
        public static List<LandingTarget> LaunchPads(CelestialBody body)
        {
            var pads = new List<LandingTarget>();
            // KSC's own pad is a Space Center facility, not one of the "launch sites" (those are the other pads).
            try
            {
                if (PSystemSetup.Instance != null && body == FlightGlobals.GetHomeBody())
                {
                    foreach (PSystemSetup.SpaceCenterFacility facility in PSystemSetup.Instance.SpaceCenterFacilities)
                    {
                        if (facility.name != "LaunchPad" || facility.spawnPoints == null || facility.spawnPoints.Length == 0) continue;
                        PSystemSetup.SpaceCenterFacility.SpawnPoint point = facility.spawnPoints[0];
                        double lat = point.latitude, lon = point.longitude;
                        Transform t = point.GetSpawnPointTransform();
                        if (t != null)
                        {
                            lat = body.GetLatitude(t.position);
                            lon = body.GetLongitude(t.position);
                        }

                        if (lat == 0 && lon == 0) continue;
                        pads.Add(new LandingTarget { Body = body, Latitude = lat, Longitude = lon, Name = "KSC Launch Pad" });
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SpeedLimitLanding] couldn't read the KSC launch pad: " + e.Message);
            }

            try
            {
                if (PSystemSetup.Instance != null)
                {
                    foreach (LaunchSite site in PSystemSetup.Instance.LaunchSites)
                    {
                        if (site.Body != body || site.spawnPoints == null || site.spawnPoints.Length == 0) continue;
                        if (site.editorFacility != EditorFacility.VAB) continue;
                        LaunchSite.SpawnPoint point = site.spawnPoints[0];
                        pads.Add(new LandingTarget
                        {
                            Body = body, Latitude = point.latitude, Longitude = point.longitude,
                            Name = PadName(site.launchSiteName, point.name),
                        });
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SpeedLimitLanding] couldn't read KSP's launch sites: " + e.Message);
            }

            try
            {
                foreach (UrlDir.UrlConfig config in GameDatabase.Instance.GetConfigs("STATIC"))
                foreach (ConfigNode instance in config.config.GetNodes("Instances"))
                {
                    string bodyName = instance.GetValue("CelestialBody");
                    string radial = instance.GetValue("RadialPosition");
                    string name = instance.GetValue("LaunchSiteName");
                    if (bodyName != body.bodyName || radial == null || name == null || instance.GetValue("LaunchSiteType") != "VAB") continue;
                    if (pads.Any(p => p.Name == name)) continue;
                    Vector3d pos = ConfigNode.ParseVector3D(radial).normalized;
                    double lat = Math.Asin(pos.y) * Mathf.Rad2Deg, lon = Math.Atan2(pos.z, pos.x) * Mathf.Rad2Deg;
                    if (double.IsNaN(lat) || double.IsNaN(lon)) continue;
                    pads.Add(new LandingTarget { Body = body, Latitude = lat, Longitude = lon, Name = name });
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SpeedLimitLanding] couldn't read Kerbal Konstructs' launch sites: " + e.Message);
            }

            return pads;
        }

        private static string PadName(string siteName, string pointName)
        {
            string n = string.IsNullOrEmpty(siteName) ? pointName : siteName;
            if (string.IsNullOrEmpty(n)) return "Launch pad";
            if (n.StartsWith("#")) n = KSP.Localization.Localizer.Format(n);   // stock names are localisation tags
            n = n.Replace("_", " ");
            return n == "LaunchPad" ? "KSC Launch Pad" : n;
        }

        /// <summary>Distance along the ground between two points on <paramref name="body"/>, by latitude and longitude (m).</summary>
        public static double GroundDistance(CelestialBody body, double lat1, double lon1, double lat2, double lon2)
        {
            Vector3d a = body.GetRelSurfaceNVector(lat1, lon1), b = body.GetRelSurfaceNVector(lat2, lon2);
            return Math.Acos(Math.Max(-1, Math.Min(1, Vector3d.Dot(a, b)))) * body.Radius;
        }
    }
}
