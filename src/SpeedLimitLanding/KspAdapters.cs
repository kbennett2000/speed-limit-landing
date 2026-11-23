using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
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
        public const string ElectricCharge = "ElectricCharge";

        /// <summary>
        /// The ship as one stage: its running fuel engines and the propellant they reach, its running engines that burn only
        /// electric charge (Kris's Jibar Side Thrusters), and its power. The problem says why it can't be read, or is null.
        /// </summary>
        /// <remarks>
        /// An engine whose propellants have no mass and include ElectricCharge burns only electric charge: KSP draws a massless
        /// propellant at "mass flow (t/s) × ratio", so it asks for thrust / (Isp g0) / 1000 × ratio charge a second at full
        /// throttle (Flip and Burn's cycle 13 rule; the GIANT: 191,194 a second). A fuel engine that also burns some charge
        /// has that draw left out.
        /// </remarks>
        public static ShipModel ReadShip(Vessel vessel, out string problem)
        {
            problem = null;
            List<ModuleEngines> engines = vessel.FindPartModulesImplementing<ModuleEngines>()
                .Where(e => e.EngineIgnited && e.isEnabled && !e.flameout)
                .ToList();
            var ship = new ShipModel { Mass = vessel.totalMass * 1000.0, Power = ReadPower(vessel) };
            if (engines.Count == 0)
            {
                problem = "No engine is running. Stage or activate the engine that will land the ship.";
                return ship;
            }

            double thrust = 0, flow = 0, seaLevelThrust = 0;                // fuel engines
            double eThrust = 0, eFlow = 0, eSeaLevelThrust = 0, charge = 0;  // electric engines
            var reach = new Dictionary<int, double>();          // resource id -> units the fuel engines can reach
            Dictionary<int, double> mix = null;                 // resource id -> units per unit of mix (the first fuel engine's)
            var density = new Dictionary<int, double>();        // resource id -> kg per unit
            foreach (ModuleEngines e in engines)
            {
                double t = e.maxThrust * (e.thrustPercentage / 100.0) * 1000.0;   // kN -> N
                double ispVac = e.atmosphereCurve.Evaluate(0f), ispSea = e.atmosphereCurve.Evaluate(1f);
                if (!(t > 0) || !(ispVac > 0)) continue;
                double f = t / (ispVac * ShipModel.G0);   // kg/s
                if (e.propellants.Any(p => p.name == ElectricCharge) &&
                    e.propellants.All(p => (PartResourceLibrary.Instance.GetDefinition(p.name)?.density ?? 0) <= 0))
                {
                    eThrust += t;
                    eFlow += f;
                    eSeaLevelThrust += f * ispSea * ShipModel.G0;
                    charge += f / 1000.0 * e.propellants.Where(p => p.name == ElectricCharge).Sum(p => (double)p.ratio);
                    continue;
                }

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

                if (engineMix.Count == 0) continue;   // burns nothing with mass and no charge: nothing to model
                thrust += t;
                flow += f;
                seaLevelThrust += f * ispSea * ShipModel.G0;
                mix ??= engineMix;
            }

            if (eThrust > 0)
            {
                ship.ElectricThrust = eThrust;
                ship.ElectricVacuumIsp = eThrust / (eFlow * ShipModel.G0);
                ship.ElectricSeaLevelIsp = eSeaLevelThrust / (eFlow * ShipModel.G0);
                ship.ChargeAtFull = charge;
            }

            if (thrust > 0 && mix != null)
            {
                ship.VacuumThrust = thrust;
                ship.VacuumIsp = thrust / (flow * ShipModel.G0);
                ship.SeaLevelIsp = seaLevelThrust / (flow * ShipModel.G0);
                // Units of mix until the first propellant runs out, times the mix's mass per unit.
                double units = mix.Min(kv => (reach.TryGetValue(kv.Key, out double a) ? a : 0) / kv.Value);
                double kgPerUnit = mix.Sum(kv => kv.Value * density[kv.Key]);
                ship.Propellant = Math.Max(0, Math.Min(units * kgPerUnit, ship.Mass * 0.999));
            }

            if (!ship.HasFuelEngines && !ship.HasElectricEngines)
                problem = "The running engines report no thrust.";
            return ship;
        }

        /// <summary>
        /// The ship's power (adapted from Flip and Burn's cycle 13 reader): charge stored and the batteries' capacity; parts
        /// that make charge, each for as long as its fuel lasts (stock ModuleGenerator; ModuleResourceConverter, which Kris's
        /// Jibar Fusion Reactors and fuel cells use; KSP Interstellar's generators); solar panels' output in full sunlight here.
        /// Parts that are switched off (or folded) are named, not counted.
        /// </summary>
        public static PowerModel ReadPower(Vessel vessel)
        {
            var power = new PowerModel();
            bool kspiReactorOn = vessel.parts.SelectMany(p => p.Modules.Cast<PartModule>()).Any(m => IsKspiReactor(m) && KspiReactorOn(m));
            double home = FlightGlobals.GetHomeBody()?.orbit?.semiMajorAxis ?? double.NaN;
            double sun = Planetarium.fetch?.Sun != null ? (vessel.GetWorldPos3D() - Planetarium.fetch.Sun.position).magnitude : double.NaN;
            double solarScale = home > 0 && sun > 0 ? (home / sun) * (home / sun) : 1;
            foreach (Part part in vessel.parts)
            {
                PartResource ec = part.Resources.Get(ElectricCharge);
                if (ec != null)
                {
                    power.Stored += ec.amount;
                    power.Capacity += ec.maxAmount;
                }

                foreach (PartModule m in part.Modules)
                {
                    try
                    {
                        switch (m)
                        {
                            case ModuleDeployableSolarPanel panel when panel.resourceName == ElectricCharge:
                                double rated = panel.chargeRate * Math.Max(0, panel.efficiencyMult) * solarScale;
                                if (panel.deployState == ModuleDeployablePart.DeployState.EXTENDED || !panel.useAnimation) power.Solar += rated;
                                else if (panel.deployState == ModuleDeployablePart.DeployState.RETRACTED && rated > 0) power.SwitchedOff.Add("solar panel");
                                break;
                            case ModuleGenerator gen:
                            {
                                double rate = gen.resHandler.outputResources.Where(r => r.name == ElectricCharge).Sum(r => r.rate);
                                if (!(rate > 0)) break;
                                double lasts = FuelSeconds(part, gen.resHandler.inputResources.Select(r => (r.name, r.rate)));
                                string kind = Kind(part, lasts);
                                if (gen.generatorIsActive || gen.isAlwaysActive) power.Sources.Add(new PowerSource(kind, rate, lasts));
                                else power.SwitchedOff.Add(kind);
                                break;
                            }
                            case BaseConverter conv:
                            {
                                // ModuleResourceConverter: Kris's Jibar Fusion Reactors (which burn pellets) and fuel cells alike.
                                // Each makes its output for as long as its inputs with mass last.
                                double make = conv.outputList.Where(r => r.ResourceName == ElectricCharge).Sum(r => r.Ratio);
                                if (!(make > 0)) break;
                                double lasts = FuelSeconds(part, conv.inputList.Select(r => (r.ResourceName, r.Ratio)));
                                string kind = Kind(part, lasts);
                                if (conv.IsActivated || conv.AlwaysActive) power.Sources.Add(new PowerSource(kind, make, lasts));
                                else power.SwitchedOff.Add(kind);
                                break;
                            }
                            default:
                            {
                                // A KSP Interstellar generator makes power only while a reactor feeds it: its maximumElectricPower
                                // reads the same with the reactor off (601,484 a second on Kris's probe with its reactor off).
                                double kspi = KspiGeneratorOutput(m);
                                if (kspi > 0 && kspiReactorOn) power.Sources.Add(new PowerSource("reactor", kspi, double.PositiveInfinity));
                                // Named as switched off only when no KSP Interstellar reactor on the ship is on: Kris's probe has
                                // one module reading off while its power plant ran (run 2 of cycle 2), and "power isn't a limit"
                                // beside "your reactor is switched off" contradicted itself.
                                if (IsKspiReactor(m) && !KspiReactorOn(m) && !kspiReactorOn) power.SwitchedOff.Add("reactor");
                                break;
                            }
                        }
                    }
                    catch (Exception)
                    {
                        // A module in an odd state: leave it out.
                    }
                }
            }

            return power;
        }

        /// <summary>
        /// Deployed parts that KSP breaks off in a fast airflow (radiators, antennas, solar panels marked breakable), counted
        /// by kind, e.g. "8 radiators and 2 antennas". Empty when there are none. Kris's probe lost its 8 deployed folding
        /// radiators at about 450 m/s low in Kerbin's air.
        /// </summary>
        public static string BreakableInAir(Vessel vessel)
        {
            var kinds = new List<string>();
            foreach (Part part in vessel.parts)
            foreach (ModuleDeployablePart d in part.Modules.OfType<ModuleDeployablePart>())
            {
                if (!d.isBreakable || d.deployState != ModuleDeployablePart.DeployState.EXTENDED) continue;
                kinds.Add(d is ModuleDeployableRadiator ? "radiator" : d is ModuleDeployableAntenna ? "antenna" : d is ModuleDeployableSolarPanel ? "solar panel" : "deployed part");
                break;
            }

            var groups = kinds.GroupBy(k => k).Select(g => g.Count() == 1 ? "1 " + g.Key : g.Count() + " " + g.Key + "s").ToList();
            if (groups.Count == 0) return "";
            return groups.Count == 1 ? groups[0] : string.Join(", ", groups.Take(groups.Count - 1)) + " and " + groups[groups.Count - 1];
        }

        private static string Kind(Part part, double lasts) =>
            part.partInfo.title.IndexOf("reactor", StringComparison.OrdinalIgnoreCase) >= 0 ? "reactor" :
            double.IsPositiveInfinity(lasts) ? "generator" : "fuel cell";

        // How long the inputs with mass of a part that makes charge last (s); infinite if it burns nothing.
        private static double FuelSeconds(Part part, IEnumerable<(string name, double rate)> inputs)
        {
            double seconds = double.PositiveInfinity;
            foreach ((string name, double rate) in inputs)
            {
                PartResourceDefinition def = PartResourceLibrary.Instance.GetDefinition(name);
                if (def == null || !(def.density > 0) || !(rate > 0)) continue;
                part.GetConnectedResourceTotals(def.id, out double amount, out double _, true);
                seconds = Math.Min(seconds, amount / rate);
            }

            return seconds;
        }

        // KSP Interstellar (by reflection, as Flip and Burn reads it): a generator's maximumElectricPower in megawatts
        // (1 MW = 1,000 charge a second); a reactor's own IsEnabled.
        private static double KspiGeneratorOutput(PartModule m)
        {
            for (Type t = m.GetType(); t != null && t != typeof(PartModule); t = t.BaseType)
            {
                if (t.Name != "FNGenerator") continue;
                FieldInfo f = t.GetField("maximumElectricPower", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f == null) return 0;
                double mw = Convert.ToDouble(f.GetValue(m));
                return mw > 0 ? mw * 1000 : 0;
            }

            return 0;
        }

        public static bool KspiReactorOn(PartModule m)
        {
            for (Type t = m.GetType(); t != null && t != typeof(PartModule); t = t.BaseType)
            {
                FieldInfo f = t.GetField("IsEnabled", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                if (f != null) return f.GetValue(m) is true;
            }

            return true;
        }

        public static bool IsKspiReactor(PartModule m)
        {
            for (Type t = m.GetType(); t != null && t != typeof(PartModule); t = t.BaseType)
                if (t.Name == "InterstellarReactor") return true;
            return false;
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
            CelestialBody star = Planetarium.fetch?.Sun;
            if (star != null && star != body) model.SunDirection = Frame.ToVec((star.position - body.position).normalized);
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
                        kscPad = (lat, lon);
                        pads.Add(new LandingTarget { Body = body, Latitude = lat, Longitude = lon, Name = "KSC Launch Pad" });
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SpeedLimitLanding] couldn't read the KSC launch pad: " + e.Message);
            }

            // Its spawn point only exists once the Space Center scene has loaded: a flight resumed straight from the main
            // menu has none. Then use where it was last found, or MechJeb's own "KSC Pad" landing site.
            if (body == FlightGlobals.GetHomeBody() && !pads.Any(p => p.Name == "KSC Launch Pad"))
            {
                (double lat, double lon)? known = kscPad ?? MechJebSite("KSC Pad");
                if (known.HasValue)
                    pads.Add(new LandingTarget { Body = body, Latitude = known.Value.lat, Longitude = known.Value.lon, Name = "KSC Launch Pad" });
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

        private static (double lat, double lon)? kscPad;

        /// <summary>A landing site from MechJeb's own list (its LandingSites.cfg), by name.</summary>
        private static (double lat, double lon)? MechJebSite(string name)
        {
            try
            {
                foreach (UrlDir.UrlConfig config in GameDatabase.Instance.GetConfigs("MechJeb2Landing"))
                foreach (ConfigNode sites in config.config.GetNodes("LandingSites"))
                foreach (ConfigNode site in sites.GetNodes("Site"))
                {
                    if (site.GetValue("name") != name) continue;
                    if (double.TryParse(site.GetValue("latitude"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double lat) &&
                        double.TryParse(site.GetValue("longitude"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double lon))
                        return (lat, lon);
                }
            }
            catch (Exception)
            {
                // No MechJeb list then.
            }

            return null;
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
