using System;
using System.Collections;
using System.Linq;
using MuMech;
using SpeedLimitLanding.Core;
using UnityEngine;

namespace SpeedLimitLanding.TestHarness
{
    // Cycle 2 ("electric"): engines that burn only electric charge.
    //  1. Kris's own "Nuclear Deep Space Probe", the copy with landing legs (three Jibar Side Thruster GIANTs, a KSP
    //     Interstellar reactor, big batteries), from the test save's copy of North Kerbia (landed on the Mun there), put in
    //     low Kerbin orbit. The window's check at 500 m/s to the KSC pad; if it can land, it lands.
    //  2. Only if Kris's ship can't: the test lander with three GIANTs (thrust limit 10 %) and a Jibar Fusion Reactor.
    // Speed over the ground, electric charge and touchdown distance are logged; the window is screenshotted with the pad named.
    public partial class TestHarness
    {
        private const string KrisShip = "Nuclear Deep Space Probe";
        private const string ElectricCraft = "Ships/VAB/SLL Electric Lander.craft";
        private const string ElectricShipName = "SLL Electric Lander";
        private int flyIndex;

        private IEnumerator ProofElectric()
        {
            var ctx = new Context();
            yield return FlyExisting(ctx, KrisShip, pv => pv.situation == Vessel.Situations.LANDED &&
                                                         pv.protoPartSnapshots.Any(pp => pp.partName.StartsWith("LETleg")));
            if (failed) yield break;
            yield return InOrbit(ctx);
            if (failed) yield break;
            yield return PowerUp(ctx, double.NaN);
            if (failed) yield break;
            yield return OpenWindow(ctx);
            if (failed) yield break;
            yield return CheckAt(ctx, LandingLimit);
            if (failed) yield break;
            Log("step " + step + ": (e) Kris's ship at " + LandingLimit + " m/s: " + MechJebModuleSpeedLimitLanding.Describe(ctx.Window.Plan) +
                "; Land offered: " + ctx.Window.CanLand);
            yield return new WaitForSecondsRealtime(1.5f);
            yield return Shot("e-0-window-kris-ship.png");
            step++;
            if (!ctx.Window.CanLand && ctx.Window.Ship != null && ctx.Window.Ship.Power.SwitchedOff.Contains("reactor"))
            {
                // What the window tells the player: turn the reactor on and check again.
                int on = 0;
                foreach (PartModule m in ctx.Ship.parts.SelectMany(p => p.Modules.Cast<PartModule>()).Where(m => KspAdapters.IsKspiReactor(m) && !KspAdapters.KspiReactorOn(m)).ToList())
                {
                    BaseEvent ev = m.Events["ActivateReactor"];
                    if (ev != null) ev.Invoke();
                    else
                    {
                        for (Type t = m.GetType(); t != null && t != typeof(PartModule); t = t.BaseType)
                        {
                            var f = t.GetField("IsEnabled", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly);
                            if (f != null) { f.SetValue(m, true); break; }
                        }
                    }

                    on++;
                }

                Log("step " + step + ": (e) the window says the reactor is switched off: switched on " + on + " KSP Interstellar reactor(s), as the player would, and checking again");
                yield return new WaitForSecondsRealtime(20f);
                ctx.Window.SpeedLimit.Val = LandingLimit + 1;   // a different input forces a fresh check
                yield return CheckAt(ctx, LandingLimit + 1);
                if (failed) yield break;
                yield return CheckAt(ctx, LandingLimit);
                if (failed) yield break;
                Log("step " + step + ": (e) Kris's ship at " + LandingLimit + " m/s with the reactor on: " + MechJebModuleSpeedLimitLanding.Describe(ctx.Window.Plan) +
                    "; Land offered: " + ctx.Window.CanLand + "; " + MechJebModuleSpeedLimitLanding.DescribePower(ctx.Window.Ship.Power));
                yield return new WaitForSecondsRealtime(1.5f);
                yield return Shot("e-0b-window-reactor-on.png");
                step++;
            }

            if (ctx.Window.CanLand)
            {
                yield return ProofLand(ctx, LandingLimit, "e");
                yield break;
            }

            Log("step " + step + ": (e) Kris's ship can't land at " + LandingLimit + " m/s; falling back to the test lander with GIANTs and a Jibar Fusion Reactor");
            var lander = new Context();
            yield return Launch(lander, ElectricCraft, ElectricShipName);
            if (failed) yield break;
            yield return InOrbit(lander);
            if (failed) yield break;
            yield return PowerUp(lander, 10);
            if (failed) yield break;
            yield return OpenWindow(lander);
            if (failed) yield break;
            yield return ProofLand(lander, LandingLimit, "f");
        }

        /// <summary>Fly a ship that is already in the test save (the first one called <paramref name="name"/> that <paramref name="which"/> picks).</summary>
        private IEnumerator FlyExisting(Context ctx, string name, Func<ProtoVessel, bool> which)
        {
            try
            {
                ConfigNode node = GamePersistence.LoadSFSFile(StartSave, SaveFolder);
                Game game = node == null ? null : GamePersistence.LoadGameCfg(node, SaveFolder, true, false);
                if (game == null || game.flightState == null)
                {
                    Fail("step " + step, "could not load saves/" + SaveFolder + "/" + StartSave + ".sfs");
                    yield break;
                }

                HighLogic.CurrentGame = game;
                GamePersistence.UpdateScenarioModules(game);
                GameEvents.onGameStatePostLoad.Fire(node);
                HighLogic.SaveFolder = SaveFolder;
                int index = game.flightState.protoVessels.FindIndex(pv => pv.vesselName == name && which(pv));
                if (index < 0)
                {
                    Fail("step " + step, "no '" + name + "' of the kind wanted in the test save");
                    yield break;
                }

                ProtoVessel picked = game.flightState.protoVessels[index];
                flyIndex = index;
                Log("step " + step + ": loaded save '" + SaveFolder + "/" + StartSave + "'; will fly '" + name + "' (vessel index " + index + ", " +
                    picked.situation + " at " + FlightGlobals.Bodies[picked.orbitSnapShot.ReferenceBodyIndex].bodyName + ", " + picked.protoPartSnapshots.Count +
                    " parts); going to the Space Center first, as in normal play");
                HighLogic.LoadScene(GameScenes.SPACECENTER);
            }
            catch (Exception e)
            {
                Fail("step " + step, e.ToString());
                yield break;
            }

            float kscDeadline = Time.realtimeSinceStartup + 300f;
            while (HighLogic.LoadedScene != GameScenes.SPACECENTER)
            {
                if (Time.realtimeSinceStartup > kscDeadline)
                {
                    Fail("step " + step, "timed out waiting for the Space Center scene");
                    yield break;
                }

                yield return new WaitForSecondsRealtime(0.5f);
            }

            yield return new WaitForSecondsRealtime(8f);
            try
            {
                Log("step " + step + ": at the Space Center; flying vessel " + flyIndex + " (the Tracking Station's Fly)");
                FlightDriver.StartAndFocusVessel(StartSave, flyIndex);
            }
            catch (Exception e)
            {
                Fail("step " + step, e.ToString());
                yield break;
            }

            step++;
            float deadline = Time.realtimeSinceStartup + 300f, nextBeat = Time.realtimeSinceStartup + 30f;
            while (true)
            {
                if (Time.realtimeSinceStartup > deadline)
                {
                    Fail("step " + step, "timed out waiting for the flight scene with MechJeb on '" + name + "'");
                    yield break;
                }

                if (Time.realtimeSinceStartup > nextBeat)
                {
                    nextBeat = Time.realtimeSinceStartup + 30f;
                    Log("step " + step + ": waiting for the flight scene (" + HighLogic.LoadedScene + ")");
                }

                Vessel active = HighLogic.LoadedSceneIsFlight && FlightGlobals.ready ? FlightGlobals.ActiveVessel : null;
                if (active != null && !active.packed && active.vesselName == name)
                {
                    MechJebCore core = active.GetMasterMechJeb();
                    if (core != null && core.GetComputerModule<MechJebModuleSpeedLimitLanding>() != null)
                    {
                        ctx.Core = core;
                        ctx.Ship = active;
                        break;
                    }
                }

                yield return new WaitForSecondsRealtime(0.5f);
            }

            ctx.Window = ctx.Core.GetComputerModule<MechJebModuleSpeedLimitLanding>();
            ctx.Parts = ctx.Ship.parts.Count;
            Log("step " + step + ": flying '" + ctx.Ship.vesselName + "', " + ctx.Ship.situation + " at " + ctx.Ship.mainBody.bodyName + ", " + ctx.Parts +
                " parts, " + ctx.Ship.totalMass.ToString("0.000", Inv) + " t, legs: " + ctx.Ship.parts.Count(p => p.partInfo.name.StartsWith("LETleg")));
            step++;
        }

        /// <summary>
        /// Electric engines on (InOrbit already activated every engine), parts that make charge from a converter started if
        /// they're off (Kris's Jibar reactor on the test lander), and optionally the GIANTs' thrust limit; then the reading.
        /// </summary>
        private IEnumerator PowerUp(Context ctx, double limiterPercent)
        {
            int started = 0, limited = 0;
            try
            {
                foreach (BaseConverter c in ctx.Ship.FindPartModulesImplementing<BaseConverter>())
                {
                    if (c.IsActivated || !c.outputList.Any(o => o.ResourceName == "ElectricCharge")) continue;
                    c.StartResourceConverter();
                    started++;
                }

                if (!double.IsNaN(limiterPercent))
                    foreach (ModuleEngines e in ctx.Ship.FindPartModulesImplementing<ModuleEngines>().Where(e => e.propellants.Any(p => p.name == "ElectricCharge")))
                    {
                        e.thrustPercentage = (float)limiterPercent;
                        limited++;
                    }
            }
            catch (Exception e)
            {
                Fail("step " + step, e.ToString());
                yield break;
            }

            // KSP Interstellar takes a few seconds to bring a reactor up after a load.
            yield return new WaitForSecondsRealtime(15f);
            ShipModel ship = KspAdapters.ReadShip(ctx.Ship, out string problem);
            Vector3d thrust = ctx.Core.VesselState.thrustVectorMaxThrottle;
            Log("step " + step + ": power up: " + started + " converter(s) started, " + limited + " electric engine(s) limited to " + limiterPercent + " %; " +
                "electric engines " + string.Join(", ", ctx.Ship.FindPartModulesImplementing<ModuleEngines>().Select(e => $"{e.part.partInfo.title} ({(e.EngineIgnited ? "on" : "off")}, {e.maxThrust * e.thrustPercentage / 100:0} kN)")));
            Log("step " + step + ": the reading: " + (problem ?? "ok") + "; mass " + (ship.Mass / 1000).ToString("0.000", Inv) + " t; electric " +
                (ship.ElectricThrust / 1000).ToString("0", Inv) + " kN, " + ship.ChargeAtFull.ToString("0", Inv) + " charge/s at full; fuel " +
                (ship.VacuumThrust / 1000).ToString("0", Inv) + " kN with " + (ship.Propellant / 1000).ToString("0.000", Inv) + " t; " +
                MechJebModuleSpeedLimitLanding.DescribePower(ship.Power));
            Log("step " + step + ": thrust " + (thrust.magnitude / 1).ToString("0", Inv) + " kN at full, " +
                Vector3d.Angle(thrust, ctx.Core.VesselState.forward).ToString("0.0", Inv) + " deg off the ship's forward axis");
            step++;
        }
    }
}
