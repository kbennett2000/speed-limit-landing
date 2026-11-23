using System;
using System.Collections;
using System.Globalization;
using System.IO;
using System.Linq;
using MuMech;
using SpeedLimitLanding.Core;
using UnityEngine;

namespace SpeedLimitLanding.TestHarness
{
    // Dev-only. With -speedlimitlanding-test on KSP's command line it loads the mod's own test save, puts the test lander
    // in low Kerbin orbit, and proves the Speed Limit Landing window in flight:
    //   (b) "refuse": a limit the ship can't hold (200 m/s) is refused, with the reason and the lowest limit it could hold;
    //   (a) "land":   at 500 m/s it lands on the KSC launch pad, logging speed over the ground the whole way.
    // Each step is logged to KSP.log as "[SpeedLimitLanding.Test] ...", then KSP quits. Without the flag it does nothing.
    [KSPAddon(KSPAddon.Startup.MainMenu, true)]
    public partial class TestHarness : MonoBehaviour
    {
        public const string Flag = "-speedlimitlanding-test";

        private const string SaveFolder = "SpeedLimitLanding-Test";
        private const string StartSave = "quicksave";
        private const string CraftFile = "Ships/VAB/SLL Test Lander.craft";   // inside the test save
        private const string ShipName = "SLL Test Lander";
        private const string Pad = "KSC Launch Pad";
        private const string ScreenshotFolder = "SpeedLimitLandingTest";
        private const double OrbitAltitude = 90000;
        private const double RefusedLimit = 200, LandingLimit = 500;
        private const float MinBrightness = 2f;

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static void Log(string message) => Debug.Log("[SpeedLimitLanding.Test] " + message);

        private int step = 2;
        private bool failed;

        private void Awake()
        {
            if (!Environment.GetCommandLineArgs().Contains(Flag))
            {
                Destroy(gameObject);   // normal play: gone without a trace
                return;
            }

            DontDestroyOnLoad(gameObject);
        }

        private void Start() => StartCoroutine(Run());

        private IEnumerator Run()
        {
            Log("step 1: harness active (" + Flag + " given)");
            yield return new WaitForSecondsRealtime(3f);
            string wanted = Environment.GetEnvironmentVariable("SPEEDLIMITLANDING_PROOFS");
            bool Want(string name) => string.IsNullOrEmpty(wanted) ? name != "electric" : wanted.Split(',').Contains(name);
            Log("proofs: " + (string.IsNullOrEmpty(wanted) ? "refuse, land" : wanted));

            if (Want("refuse") || Want("land"))
            {
                var ctx = new Context();
                yield return Launch(ctx, CraftFile, ShipName);
                if (failed) yield break;
                yield return InOrbit(ctx);
                if (failed) yield break;
                yield return OpenWindow(ctx);
                if (failed) yield break;

                if (Want("refuse"))
                {
                    yield return ProofRefuse(ctx);
                    if (failed) yield break;
                }

                if (Want("land"))
                {
                    yield return ProofLand(ctx, LandingLimit, "a");
                    if (failed) yield break;
                }
            }

            if (Want("electric"))
            {
                yield return ProofElectric();
                if (failed) yield break;
            }

            Log("step " + step + ": done, quitting KSP");
            Application.Quit();
        }

        private class Context
        {
            public MechJebCore Core;
            public MechJebModuleSpeedLimitLanding Window;
            public Vessel Ship;
            public int Parts;
        }

        // ------------------------------------------------------------------ setup

        /// <summary>Load the test save and roll the test lander out onto the KSC pad (KSP's own new-launch path).</summary>
        private IEnumerator Launch(Context ctx, string craftFile, string shipName)
        {
            try
            {
                ConfigNode node = GamePersistence.LoadSFSFile(StartSave, SaveFolder);
                Game game = node == null ? null : GamePersistence.LoadGameCfg(node, SaveFolder, true, false);
                if (game == null)
                {
                    Fail("step " + step, "could not load saves/" + SaveFolder + "/" + StartSave + ".sfs");
                    yield break;
                }

                HighLogic.CurrentGame = game;
                GamePersistence.UpdateScenarioModules(game);
                GameEvents.onGameStatePostLoad.Fire(node);
                HighLogic.SaveFolder = SaveFolder;
                string craft = Path.Combine(KSPUtil.ApplicationRootPath, "saves", SaveFolder, craftFile);
                if (!File.Exists(craft))
                {
                    Fail("step " + step, "test craft missing: " + craft);
                    yield break;
                }

                Log("step " + step + ": loaded save '" + SaveFolder + "/" + StartSave + "' (mode " + game.Mode + "); going to the Space Center first " +
                    "(launching straight from the main menu finds no launch pad spawn point)");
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
                string craft = Path.Combine(KSPUtil.ApplicationRootPath, "saves", SaveFolder, craftFile);
                Log("step " + step + ": at the Space Center; launching '" + craft + "' from LaunchPad");
                FlightDriver.StartWithNewLaunch(craft, "Squad/Flags/default", "LaunchPad", new VesselCrewManifest());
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
                    Fail("step " + step, "timed out waiting for the flight scene with MechJeb on '" + shipName + "'");
                    yield break;
                }

                if (Time.realtimeSinceStartup > nextBeat)
                {
                    // Keeps KSP.log growing so build.sh doesn't take a long scene load for a stall.
                    nextBeat = Time.realtimeSinceStartup + 30f;
                    Log("step " + step + ": waiting for the flight scene (" + HighLogic.LoadedScene + ", active vessel " +
                        (FlightGlobals.ActiveVessel == null ? "none" : FlightGlobals.ActiveVessel.vesselName) + ")");
                }

                Vessel active = HighLogic.LoadedSceneIsFlight && FlightGlobals.ready ? FlightGlobals.ActiveVessel : null;
                if (active != null && !active.packed && active.vesselName == shipName)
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
            Log("step " + step + ": on the pad: '" + ctx.Ship.vesselName + "', " + ctx.Ship.situation + ", " + ctx.Parts + " parts, " +
                ctx.Ship.totalMass.ToString("0.000", Inv) + " t");
            bool listed = ctx.Core.GetDisplayModules(MechJebModuleMenu.DisplayOrder.instance)
                .Any(m => m == ctx.Window && !m.Hidden && m.ShowInCurrentScene);
            Log("step " + step + ": MechJeb menu lists '" + ctx.Window.GetName() + "': " + listed);
            if (!listed)
            {
                Fail("step " + step, "Speed Limit Landing is not listed in MechJeb's menu");
                yield break;
            }

            step++;
        }

        /// <summary>
        /// Test setup only: KSP's own "Set Orbit" cheat (the debug menu's) puts the lander in a circular equatorial orbit
        /// 90 km up; then the engine is activated at zero throttle.
        /// </summary>
        private IEnumerator InOrbit(Context ctx)
        {
            yield return new WaitForSecondsRealtime(3f);
            try
            {
                CelestialBody kerbin = FlightGlobals.GetHomeBody();
                FlightInputHandler.state.mainThrottle = 0;
                ctx.Ship.ctrlState.mainThrottle = 0;
                Log("step " + step + ": cheat (test only): Set Orbit, " + kerbin.bodyName + " " + (OrbitAltitude / 1000).ToString("0", Inv) + " km circular, equatorial");
                FlightGlobals.fetch.SetShipOrbit(kerbin.flightGlobalsIndex, 0, kerbin.Radius + OrbitAltitude, 0, 0, 0, 0, Planetarium.GetUniversalTime());
            }
            catch (Exception e)
            {
                Fail("step " + step, e.ToString());
                yield break;
            }

            float deadline = Time.realtimeSinceStartup + 120f;
            while (ctx.Ship.packed || ctx.Ship.LandedOrSplashed || ctx.Ship.situation != Vessel.Situations.ORBITING)
            {
                if (Time.realtimeSinceStartup > deadline)
                {
                    Fail("step " + step, "the lander didn't reach orbit (situation " + ctx.Ship.situation + ", packed " + ctx.Ship.packed + ")");
                    yield break;
                }

                yield return new WaitForSecondsRealtime(0.5f);
            }

            yield return new WaitForSecondsRealtime(3f);
            int lit = 0;
            foreach (ModuleEngines e in ctx.Ship.FindPartModulesImplementing<ModuleEngines>())
            {
                e.Activate();
                lit++;
            }

            yield return new WaitForSecondsRealtime(2f);
            Log("step " + step + ": in orbit: " + ctx.Ship.situation + ", altitude " + ctx.Ship.altitude.ToString("0", Inv) + " m, periapsis " +
                ctx.Ship.orbit.PeA.ToString("0", Inv) + " m, apoapsis " + ctx.Ship.orbit.ApA.ToString("0", Inv) + " m, speed over the ground " +
                ctx.Ship.srf_velocity.magnitude.ToString("0.0", Inv) + " m/s; " + lit + " engine(s) activated; parts " + ctx.Ship.parts.Count);
            if (ctx.Ship.parts.Count != ctx.Parts)
            {
                Fail("step " + step, "parts lost while setting up the orbit");
                yield break;
            }

            // The spin sign check the planner relies on (orbital minus surface velocity against Cross(spin, position)).
            CelestialBody b = ctx.Ship.mainBody;
            Vector3d r = ctx.Ship.CoMD - b.position;
            Vector3d diff = ctx.Ship.obt_velocity - ctx.Ship.srf_velocity;
            Log("step " + step + ": frame check: |obt - srf| " + diff.magnitude.ToString("0.00", Inv) + " m/s, |spin x r| " +
                Vector3d.Cross(b.angularVelocity, r).magnitude.ToString("0.00", Inv) + " m/s, angle between " +
                Vector3d.Angle(diff, Vector3d.Cross(b.angularVelocity, r)).ToString("0.0", Inv) + " deg");
            step++;
        }

        private IEnumerator OpenWindow(Context ctx)
        {
            try
            {
                var menu = ctx.Core.GetComputerModule<MechJebModuleMenu>();
                if (menu != null && menu.windowStat == MechJebModuleMenu.WindowStat.HIDDEN) menu.ShowHideWindow();
                // MechJeb opens every window at the same top-left spot; put ours in an empty area for the screenshots.
                float scale = GuiUtils.Scale > 0 ? GuiUtils.Scale : 1f;
                ctx.Window.WindowVector = new Vector4(Screen.width / scale * 0.36f, Screen.height / scale * 0.14f, 0, 0);
                ctx.Window.Enabled = true;
                var pads = ctx.Window.PadsHere();
                Log("step " + step + ": opened the '" + ctx.Window.GetName() + "' window; launch pads on Kerbin: " +
                    string.Join(", ", pads.Select(p => $"{p.Name} ({p.Latitude.ToString("0.0000", Inv)}, {p.Longitude.ToString("0.0000", Inv)})")));
                if (!ctx.Window.SetPad(Pad))
                {
                    Fail("step " + step, "no launch pad called '" + Pad + "'");
                    yield break;
                }

                LandingTarget set = ctx.Window.CurrentTarget();
                Log("step " + step + ": target set: " + set.Describe() + " (the window's Target line)");
                if (set.Name != Pad)
                {
                    Fail("step " + step, "the window names the target '" + set.Describe() + "', not '" + Pad + "'");
                    yield break;
                }
            }
            catch (Exception e)
            {
                Fail("step " + step, e.ToString());
                yield break;
            }

            step++;
            yield return new WaitForSecondsRealtime(2f);
        }

        /// <summary>Set the limit and wait for the window's check of exactly that to finish.</summary>
        private IEnumerator CheckAt(Context ctx, double limit)
        {
            ctx.Window.SpeedLimit.Val = limit;
            float deadline = Time.realtimeSinceStartup + 120f;
            string key = null;
            while (Time.realtimeSinceStartup < deadline)
            {
                LandingTarget t = ctx.Window.CurrentTarget();
                key = t == null ? null : $"{t.Body.bodyName}|{t.Latitude:R}|{t.Longitude:R}|{limit:R}";
                if (ctx.Window.Plan != null && ctx.Window.PlanKey == key && !ctx.Window.Checking) yield break;
                yield return new WaitForSecondsRealtime(0.5f);
            }

            Fail("step " + step, "no check result for " + limit + " m/s within 2 minutes");
        }

        // ------------------------------------------------------------------ (b) refused

        private IEnumerator ProofRefuse(Context ctx)
        {
            yield return CheckAt(ctx, RefusedLimit);
            if (failed) yield break;
            LandingPlan plan = ctx.Window.Plan;
            Log("step " + step + ": (b) limit " + RefusedLimit + " m/s: " + MechJebModuleSpeedLimitLanding.Describe(plan) + "; Land offered: " + ctx.Window.CanLand);
            if (plan.CanLand || ctx.Window.CanLand)
            {
                Fail("step " + step, "(b) expected a refusal at " + RefusedLimit + " m/s");
                yield break;
            }

            if (string.IsNullOrEmpty(plan.Reason) || string.IsNullOrEmpty(plan.LowestLimitText))
            {
                Fail("step " + step, "(b) the refusal must give a reason and the lowest limit");
                yield break;
            }

            yield return new WaitForSecondsRealtime(1.5f);
            yield return Shot("b-refused.png");
            step++;
        }

        // ------------------------------------------------------------------ (a) land on the pad

        private double maxAfterSlowdown = double.NaN, slowdownUT = double.NaN;
        private bool sampling;
        private Vessel sampled;
        private MechJebModuleSpeedLimitLandingAutopilot pilot;

        // Every physics frame, independently of the autopilot's own bookkeeping: the fastest speed over the ground once the
        // slowdown is done.
        private void FixedUpdate()
        {
            if (!sampling || sampled == null || pilot == null || pilot.Guidance == null) return;
            if (!pilot.Guidance.SlowdownDone || sampled.LandedOrSplashed) return;
            if (double.IsNaN(slowdownUT)) slowdownUT = Planetarium.GetUniversalTime();
            double v = sampled.srf_velocity.magnitude;
            if (double.IsNaN(maxAfterSlowdown) || v > maxAfterSlowdown) maxAfterSlowdown = v;
        }

        private IEnumerator ProofLand(Context ctx, double LandingLimit, string prefix)
        {
            yield return CheckAt(ctx, LandingLimit);
            if (failed) yield break;
            LandingPlan plan = ctx.Window.Plan;
            Log("step " + step + ": (" + prefix + ") limit " + LandingLimit + " m/s: " + MechJebModuleSpeedLimitLanding.Describe(plan) + "; Land offered: " + ctx.Window.CanLand);
            if (!ctx.Window.CanLand)
            {
                Fail("step " + step, "(" + prefix + ") expected Land to be offered at " + LandingLimit + " m/s");
                yield break;
            }

            yield return new WaitForSecondsRealtime(1f);
            yield return Shot(prefix + "-1-can-land.png");
            step++;

            string why = ctx.Window.PressLand();
            if (why != null)
            {
                Fail("step " + step, "(" + prefix + ") Land refused: " + why);
                yield break;
            }

            pilot = ctx.Window.Autopilot;
            sampled = ctx.Ship;
            sampling = true;
            Log("step " + step + ": (" + prefix + ") pressed Land");
            step++;

            bool shotSlowdown = false, shotApproach = false;
            double start = Planetarium.GetUniversalTime();
            float realStart = Time.realtimeSinceStartup;
            float nextReport = 0;
            while (pilot.Running)
            {
                if (Time.realtimeSinceStartup - realStart > 3000f)
                {
                    pilot.Stop("Test timed out");
                    Fail("step " + step, "(" + prefix + ") the landing took more than 50 real minutes");
                    yield break;
                }

                DescentPhase phase = pilot.Last.Phase;
                if (pilot.Guidance != null && phase == DescentPhase.Slowdown && !shotSlowdown && ctx.Ship.srf_velocity.magnitude < 1500)
                {
                    shotSlowdown = true;
                    yield return Shot(prefix + "-2-slowing-down.png");
                }

                if (pilot.Guidance != null && phase == DescentPhase.Approach && !shotApproach && ctx.Ship.altitude < 30000)
                {
                    shotApproach = true;
                    yield return Shot(prefix + "-3-at-the-limit.png");
                }

                if (Time.realtimeSinceStartup > nextReport)
                {
                    nextReport = Time.realtimeSinceStartup + 30f;
                    double ec = ctx.Ship.parts.Sum(pp => pp.Resources.Get("ElectricCharge")?.amount ?? 0);
                    Log("step " + step + ": (" + prefix + ") " + pilot.Status + "; electric charge " + ec.ToString("0", Inv) + "; harness max after slowdown " +
                        (double.IsNaN(maxAfterSlowdown) ? "-" : maxAfterSlowdown.ToString("0.0", Inv)) + " m/s; game time since Land " +
                        (Planetarium.GetUniversalTime() - start).ToString("0", Inv) + " s");
                }

                yield return new WaitForSecondsRealtime(0.25f);
            }

            sampling = false;
            yield return new WaitForSecondsRealtime(3f);
            LandingTarget pad = ctx.Window.CurrentTarget();
            double distance = KspAdapters.GroundDistance(ctx.Ship.mainBody, ctx.Ship.latitude, ctx.Ship.longitude, pad.Latitude, pad.Longitude);
            int parts = ctx.Ship.parts.Count;
            Log("step " + step + ": (" + prefix + ") result: " + pilot.Outcome);
            Log("step " + step + ": (" + prefix + ") situation " + ctx.Ship.situation + ", landed at " + ctx.Ship.landedAt + ", " + distance.ToString("0.0", Inv) +
                " m from the pad (harness's own reading), parts " + parts + " of " + ctx.Parts + ", touchdown speed " +
                pilot.TouchdownSpeed.ToString("0.0", Inv) + " m/s");
            Log("step " + step + ": (" + prefix + ") fastest speed over the ground after the slowdown: harness " + maxAfterSlowdown.ToString("0.00", Inv) +
                " m/s, autopilot " + pilot.MaxSpeedAfterSlowdown.ToString("0.00", Inv) + " m/s, limit " + LandingLimit + " m/s");
            yield return Shot(prefix + "-4-landed.png");

            string problem = null;
            if (!ctx.Ship.Landed) problem = "not landed (" + ctx.Ship.situation + ")";
            else if (parts != ctx.Parts) problem = "parts lost: " + parts + " of " + ctx.Parts;
            else if (double.IsNaN(maxAfterSlowdown) || maxAfterSlowdown > LandingLimit) problem = "went over the limit after the slowdown: " + maxAfterSlowdown;
            else if (distance > 100) problem = "landed " + distance.ToString("0", Inv) + " m from the pad";
            if (problem != null)
            {
                Fail("step " + step, "(" + prefix + ") " + problem);
                yield break;
            }

            Log("step " + step + ": (" + prefix + ") PASSED");
            step++;
        }

        // ------------------------------------------------------------------ screenshots

        private IEnumerator Shot(string file)
        {
            var result = new bool[1];
            yield return Capture(file, result);
            if (!result[0]) Log("step " + step + ": WARNING: screenshot " + file + " came out blank");
        }

        /// <summary>Saves the finished frame (3D view plus MechJeb's windows) to SpeedLimitLandingTest/<paramref name="file"/>;
        /// if every in-game read is blank, asks build.sh to grab the KSP window from outside.</summary>
        private IEnumerator Capture(string file, bool[] ok)
        {
            string folder = Path.Combine(KSPUtil.ApplicationRootPath, ScreenshotFolder);
            string path = Path.GetFullPath(Path.Combine(folder, file));
            Directory.CreateDirectory(folder);
            if (File.Exists(path)) File.Delete(path);
            foreach (string method in new[] { "readpixels", "screen-to-rendertexture" })
            {
                yield return new WaitForEndOfFrame();
                Texture2D tex = null;
                float brightness = -1f;
                try
                {
                    tex = method == "readpixels" ? ViaReadPixels() : ViaRenderTexture();
                    brightness = Brightness(tex);
                    if (brightness >= MinBrightness) File.WriteAllBytes(path, tex.EncodeToPNG());
                }
                catch (Exception e)
                {
                    Log("step " + step + ": " + method + " threw " + e.GetType().Name + ": " + e.Message);
                }
                finally
                {
                    if (tex != null) Destroy(tex);
                }

                if (brightness >= MinBrightness)
                {
                    Log("step " + step + ": screenshot saved to " + path + " (" + method + ", brightness " + brightness.ToString("0.0", Inv) + ")");
                    ok[0] = true;
                    yield break;
                }
            }

            Log("step " + step + ": in-game capture blank; external capture requested: " + path);
            float deadline = Time.realtimeSinceStartup + 60f;
            while (Time.realtimeSinceStartup < deadline)
            {
                yield return new WaitForSecondsRealtime(1f);
                if (!File.Exists(path)) continue;
                Log("step " + step + ": screenshot saved to " + path + " (external-x11grab)");
                ok[0] = true;
                yield break;
            }
        }

        private static Texture2D ViaReadPixels()
        {
            var tex = new Texture2D(Screen.width, Screen.height, TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, Screen.width, Screen.height), 0, 0);
            tex.Apply();
            return tex;
        }

        private static Texture2D ViaRenderTexture()
        {
            var rt = new RenderTexture(Screen.width, Screen.height, 0, RenderTextureFormat.ARGB32);
            RenderTexture previous = RenderTexture.active;
            try
            {
                ScreenCapture.CaptureScreenshotIntoRenderTexture(rt);
                RenderTexture.active = rt;
                var tex = new Texture2D(Screen.width, Screen.height, TextureFormat.RGB24, false);
                tex.ReadPixels(new Rect(0, 0, Screen.width, Screen.height), 0, 0);
                tex.Apply();
                return tex;
            }
            finally
            {
                RenderTexture.active = previous;
                rt.Release();
                Destroy(rt);
            }
        }

        private static float Brightness(Texture2D tex)
        {
            Color32[] pixels = tex.GetPixels32();
            long sum = 0;
            int count = 0;
            for (int i = 0; i < pixels.Length; i += 101)
            {
                sum += pixels[i].r + pixels[i].g + pixels[i].b;
                count++;
            }

            return count == 0 ? 0f : sum / (3f * count);
        }

        private void Fail(string where, string why)
        {
            failed = true;
            sampling = false;
            Debug.LogError("[SpeedLimitLanding.Test] FAILED at " + where + ": " + why);
            Log("step 99: done (failed), quitting KSP");
            Application.Quit();
        }
    }
}
