using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using JetBrains.Annotations;
using SpeedLimitLanding.Core;
using MuMech;
using UnityEngine;

namespace SpeedLimitLanding
{
    /// <summary>
    /// The "Speed Limit Landing" window in MechJeb's menu: pick a target (on the map, or one of the launch pads), type a
    /// speed limit, and Land. The window checks in the background whether the ship can hold that limit all the way down;
    /// Land is only offered when it can, and otherwise it says why and shows the lowest limit the ship could hold.
    /// </summary>
    /// <remarks>
    /// MechJeb finds this class on its own (MechJebCore.LoadComputerModules scans every loaded assembly, as Flip and Burn
    /// relies on too). The target is MechJeb's own position target, so a spot picked here shows in Landing Guidance too and
    /// the other way round.
    /// </remarks>
    public class MechJebModuleSpeedLimitLanding : DisplayModule
    {
        public const string Title = "Speed Limit Landing";
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>Remembered across ships and sessions, like MechJeb's own settings.</summary>
        [UsedImplicitly]
        [Persistent(pass = (int)Pass.GLOBAL)]
        public readonly EditableDouble SpeedLimit = new EditableDouble(500);

        private int padIndex;
        private List<LandingTarget> pads = new List<LandingTarget>();
        private CelestialBody padsFor;

        private Task<LandingPlan> checking;
        private string checkingKey;
        private double checkingUT;
        private float lastCheckRealtime = -100;

        /// <summary>The latest finished check, the inputs it was for, and the game time it described.</summary>
        public LandingPlan Plan { get; private set; }

        public string PlanKey { get; private set; }
        public double PlanUT { get; private set; }

        /// <summary>Why no check can run (no target, already landed, ...), or null.</summary>
        public string Situation { get; private set; }

        /// <summary>The ship as the latest check read it (engines, propellant, power).</summary>
        public ShipModel Ship { get; private set; }

        private string breakable = "";

        private GUIStyle wrap, bad, good;

        public MechJebModuleSpeedLimitLanding(MechJebCore core) : base(core) { }

        public override string GetName() => Title;
        public override string IconName() => Title;
        protected override GUILayoutOption[] WindowOptions() => new[] { GUILayout.Width(330) };

        public MechJebModuleSpeedLimitLandingAutopilot Autopilot => Core.GetComputerModule<MechJebModuleSpeedLimitLandingAutopilot>();

        public LandingTarget CurrentTarget()
        {
            MechJebModuleTargetController t = Core.Target;
            if (t == null || !t.PositionTargetExists || t.targetBody == null) return null;
            double lat = t.targetLatitude, lon = t.targetLongitude;
            // A pad by where it is, not by its exact angles: MechJeb's target keeps them rounded (to about 10 m), so an exact
            // match missed the KSC pad in Kris's game. Within 50 m of a pad is that pad.
            LandingTarget pad = t.targetBody == null ? null : PadsFor(t.targetBody)
                .Select(p => (p, d: KspAdapters.GroundDistance(t.targetBody, p.Latitude, p.Longitude, lat, lon)))
                .Where(x => x.d < 50).OrderBy(x => x.d).Select(x => x.p).FirstOrDefault();
            return new LandingTarget { Body = t.targetBody, Latitude = lat, Longitude = lon, Name = pad?.Name ?? "" };
        }

        private List<LandingTarget> PadsFor(CelestialBody body) => body == MainBody ? PadsHere() : KspAdapters.LaunchPads(body);

        public List<LandingTarget> PadsHere()
        {
            if (Vessel == null) return pads;
            if (padsFor != MainBody)
            {
                padsFor = MainBody;
                pads = KspAdapters.LaunchPads(MainBody);
                padIndex = 0;
            }

            return pads;
        }

        /// <summary>Make one of the launch pads the target (by name, for the test harness and the drop-down).</summary>
        public bool SetPad(string name)
        {
            LandingTarget pad = PadsHere().FirstOrDefault(p => p.Name == name);
            if (pad == null) return false;
            Core.Target.SetPositionTarget(pad.Body, pad.Latitude, pad.Longitude);
            return true;
        }

        private string InputKey(LandingTarget target) =>
            target == null ? "" : $"{target.Body.bodyName}|{target.Latitude:R}|{target.Longitude:R}|{SpeedLimit.Val:R}";

        /// <summary>True when the latest check is for these inputs, says the ship can land, and is recent enough to fly.</summary>
        public bool CanLand
        {
            get
            {
                LandingTarget target = CurrentTarget();
                double now = Planetarium.GetUniversalTime();
                return Plan != null && Plan.CanLand && PlanKey == InputKey(target) && now - PlanUT < 60 &&
                       PlanUT + Plan.SlowdownStart > now + 15 && !(Autopilot?.Running ?? false);
            }
        }

        /// <summary>Start a check now (if none is running).</summary>
        public void CheckNow()
        {
            if (checking != null || Vessel == null) return;
            lastCheckRealtime = Time.realtimeSinceStartup;
            LandingTarget target = CurrentTarget();
            if (target == null)
            {
                Situation = "Pick a target: a spot on the map, or one of the launch pads.";
                return;
            }

            if (target.Body != MainBody)
            {
                Situation = $"The target is on {target.Body.bodyName}; the ship is at {MainBody.bodyName}.";
                return;
            }

            if (Vessel.LandedOrSplashed)
            {
                Situation = "The ship is already on the ground.";
                return;
            }

            if (!(SpeedLimit.Val > 0))
            {
                Situation = "Type a speed limit above 0 m/s.";
                return;
            }

            Situation = null;
            ShipModel ship = KspAdapters.ReadShip(Vessel, out string problem);
            Ship = ship;
            breakable = KspAdapters.BreakableInAir(Vessel);
            string key = InputKey(target);
            double ut = Planetarium.GetUniversalTime();
            if (problem != null)
            {
                Plan = new LandingPlan { Refusal = Refusal.NoEngine, Reason = problem };
                PlanKey = key;
                PlanUT = ut;
                return;
            }

            var request = new LandingRequest
            {
                Body = KspAdapters.ReadBody(MainBody, Vessel),
                Ship = ship,
                Position = Frame.ToVec(Vessel.CoMD - MainBody.position),
                Velocity = Frame.ToVec(Vessel.obt_velocity),
                Target = Frame.ToVec(target.Position()),
                Limit = SpeedLimit.Val,
            };
            checkingKey = key;
            checkingUT = ut;
            Debug.Log($"[SpeedLimitLanding] check: {target.Describe()}, limit {request.Limit.ToString("0", Inv)} m/s, ship {(ship.Mass / 1000).ToString("0.000", Inv)} t; " +
                      $"fuel engines {(ship.VacuumThrust / 1000).ToString("0", Inv)} kN, Isp {ship.VacuumIsp.ToString("0", Inv)}/{ship.SeaLevelIsp.ToString("0", Inv)} s, " +
                      $"{(ship.Propellant / 1000).ToString("0.000", Inv)} t of propellant, delta-v {ship.DeltaV.ToString("0", Inv)} m/s; " +
                      $"electric engines {(ship.ElectricThrust / 1000).ToString("0", Inv)} kN, Isp {ship.ElectricVacuumIsp.ToString("0", Inv)}/{ship.ElectricSeaLevelIsp.ToString("0", Inv)} s, " +
                      $"{ship.ChargeAtFull.ToString("0", Inv)} charge/s at full; " + DescribePower(ship.Power) +
                      (string.IsNullOrEmpty(breakable) ? "" : "; deployed, breakable in air: " + breakable));
            checking = Task.Run(() => LandingPlanner.Plan(request));
        }

        /// <summary>True while a check is running.</summary>
        public bool Checking => checking != null;

        public override void OnUpdate()
        {
            if (!Enabled || Vessel == null) return;
            if (checking != null && checking.IsCompleted)
            {
                if (checking.IsFaulted)
                {
                    Debug.LogError("[SpeedLimitLanding] the check failed: " + checking.Exception);
                    Plan = new LandingPlan { Refusal = Refusal.NoPath, Reason = "The check failed (see KSP.log)." };
                }
                else
                {
                    Plan = checking.Result;
                    Debug.Log("[SpeedLimitLanding] check result: " + Describe(Plan) + $" ({Plan.Flights} simulated flights, " +
                              $"{(Time.realtimeSinceStartup - lastCheckRealtime).ToString("0.0", Inv)} s)");
                }

                PlanKey = checkingKey;
                PlanUT = checkingUT;
                checking = null;
            }

            if (Autopilot != null && Autopilot.Running) return;
            bool stale = PlanKey != InputKey(CurrentTarget());
            if (checking == null && (stale || Time.realtimeSinceStartup - lastCheckRealtime > 8)) CheckNow();
        }

        /// <summary>Press Land. Null when the landing started, otherwise why not.</summary>
        public string PressLand()
        {
            if (!CanLand) return Plan == null ? "Still checking." : Plan.CanLand ? "The check is out of date; checking again." : Plan.Reason;
            LandingTarget target = CurrentTarget();
            Autopilot.Start(target, SpeedLimit.Val, PlanUT + Plan.SlowdownStart);
            return null;
        }

        public static string DescribePower(PowerModel p) =>
            $"power: stored {p.Stored.ToString("0", Inv)} of {p.Capacity.ToString("0", Inv)} (floor {p.Floor.ToString("0", Inv)}), makes " +
            $"{p.SupplyAt(0, false).ToString("0", Inv)}/s" + (p.Sources.Count > 0 ? " from " + string.Join(", ", p.Sources.Select(x =>
                $"{x.Kind} {x.Rate.ToString("0", Inv)}/s for {(double.IsPositiveInfinity(x.Seconds) ? "ever" : x.Seconds.ToString("0", Inv) + " s")}")) : "") +
            $", solar {p.Solar.ToString("0", Inv)}/s in sunlight" + (p.SwitchedOff.Count > 0 ? ", switched off: " + string.Join(", ", p.SwitchedOff) : "");

        public static string Describe(LandingPlan p)
        {
            if (p == null) return "no check yet";
            if (!p.CanLand) return "refused: " + p.Reason + (string.IsNullOrEmpty(p.LowestLimitText) ? "" : " " + p.LowestLimitText);
            SimResult r = p.Predicted;
            return $"can land; guidance takes over in {p.SlowdownStart.ToString("0", Inv)} s, predicted fastest after the slowdown " +
                   $"{r.MaxSpeedAfterSlowdown.ToString("0.0", Inv)} m/s, propellant used {(r.PropellantUsed / 1000).ToString("0.0", Inv)} t, " +
                   $"battery charge used {r.ChargeUsed.ToString("0", Inv)} (lowest {(double.IsNaN(r.LowestCharge) ? "-" : r.LowestCharge.ToString("0", Inv))}), " +
                   $"miss {r.Miss.ToString("0.0", Inv)} m, touchdown {r.TouchdownSpeed.ToString("0.0", Inv)} m/s";
        }

        protected override void WindowGUI(int windowID)
        {
            wrap ??= new GUIStyle(GUI.skin.label) { wordWrap = true };
            bad ??= new GUIStyle(GUI.skin.label) { wordWrap = true, normal = { textColor = new Color(1f, 0.55f, 0.45f) } };
            good ??= new GUIStyle(GUI.skin.label) { wordWrap = true, normal = { textColor = new Color(0.6f, 1f, 0.6f) } };
            MechJebModuleSpeedLimitLandingAutopilot pilot = Autopilot;

            GUILayout.BeginVertical();
            if (pilot != null && pilot.Running) DrawFlying(pilot);
            else DrawSetup(pilot);
            GUILayout.EndVertical();
            base.WindowGUI(windowID);
        }

        private void DrawSetup(MechJebModuleSpeedLimitLandingAutopilot pilot)
        {
            LandingTarget target = CurrentTarget();
            GUILayout.Label("Target: " + (target == null ? "none" : target.Describe()), wrap);
            if (GUILayout.Button("Pick target on map")) Core.Target.PickPositionTargetOnMap();

            List<LandingTarget> here = PadsHere();
            if (here.Count > 0)
            {
                GUILayout.BeginHorizontal();
                padIndex = Mathf.Clamp(padIndex, 0, here.Count - 1);
                padIndex = GuiUtils.ComboBox.Box(padIndex, here.Select(p => p.Name).ToArray(), this);
                if (GUILayout.Button("Set", GUILayout.ExpandWidth(false))) SetPad(here[padIndex].Name);
                GUILayout.EndHorizontal();
            }
            else
            {
                GUILayout.Label("No launch pads on " + MainBody.bodyName + ".", wrap);
            }

            GuiUtils.SimpleTextBox("Speed limit", SpeedLimit, "m/s", 70);
            GUILayout.Label("Speed over the ground. The ship slows to this, then never goes faster all the way down.", wrap);
            GUILayout.Space(4);

            if (Ship != null && Ship.HasElectricEngines && Situation == null) DrawPower(Ship);
            if (MainBody.atmosphere && !string.IsNullOrEmpty(breakable))
                GUILayout.Label($"Deployed: {breakable}. These break off in the air at landing speeds: retract them before you land " +
                                "(a reactor cooled by deployed radiators makes less power with them in).", bad);

            if (Situation != null) GUILayout.Label(Situation, wrap);
            else if (Plan == null || PlanKey != InputKey(target)) GUILayout.Label("Checking...", wrap);
            else if (Plan.CanLand)
            {
                SimResult r = Plan.Predicted;
                double wait = PlanUT + Plan.SlowdownStart - Planetarium.GetUniversalTime();
                GUILayout.Label($"This ship can hold {SpeedLimit.Val.ToString("0", Inv)} m/s all the way down.", good);
                var uses = new List<string>();
                if (Ship != null && Ship.HasFuelEngines)
                    uses.Add($"about {(r.PropellantUsed / 1000).ToString("0.0", Inv)} t of propellant, keeping {(LandingPlanner.Reserve * 100).ToString("0", Inv)} % spare");
                if (Ship != null && Ship.HasElectricEngines && r.ChargeUsed > 1)
                    uses.Add($"about {LandingPlanner.Charge(r.ChargeUsed)} from the batteries, keeping {(PowerModel.FloorShare * 100).ToString("0", Inv)} % of them");
                GUILayout.Label($"{(MainBody.atmosphere ? "Deorbit burn" : "Slowdown")} in {MechJebModuleSpeedLimitLandingAutopilot.Clock(wait)}." +
                                (uses.Count > 0 ? " Uses " + string.Join(" and ", uses) + "." : ""), wrap);
            }
            else
            {
                GUILayout.Label("Can't land: " + Plan.Reason, bad);
                if (!string.IsNullOrEmpty(Plan.LowestLimitText)) GUILayout.Label(Plan.LowestLimitText, bad);
            }

            bool was = GUI.enabled;
            GUI.enabled = CanLand;
            if (GUILayout.Button("Land"))
            {
                string why = PressLand();
                if (why != null) ScreenMessages.PostScreenMessage("Speed Limit Landing: " + why, 5f);
            }

            GUI.enabled = was;
            if (pilot != null && !string.IsNullOrEmpty(pilot.Outcome)) GUILayout.Label(pilot.Outcome, wrap);
        }

        // For a ship with electric engines: what they need, what the ship makes, what the batteries hold.
        private void DrawPower(ShipModel ship)
        {
            PowerModel p = ship.Power;
            double makes = p.SupplyAt(0, false);
            string line = $"Power: the electric engines need {LandingPlanner.Rate(ship.ChargeAtFull)} at full throttle. The ship makes " +
                          $"{LandingPlanner.Rate(makes)}" + (p.Solar > 0 ? $", plus {LandingPlanner.Rate(p.Solar)} from solar panels in sunlight" : "") +
                          $"; its batteries hold {LandingPlanner.Charge(p.Stored)}.";
            GUILayout.Label(line, wrap);
            if (makes >= ship.ChargeAtFull) GUILayout.Label("Power isn't a limit: the ship makes enough for full throttle.", good);
            else GUILayout.Label("The batteries make up the rest, so they limit the landing.", wrap);
            string off = LandingPlanner.SwitchedOffNote(p);
            if (off.Length > 0) GUILayout.Label(off.Trim(), bad);
        }

        private void DrawFlying(MechJebModuleSpeedLimitLandingAutopilot pilot)
        {
            GUILayout.Label("Landing at " + pilot.Target.Describe(), wrap);
            GUILayout.Label($"Speed limit {pilot.Limit.ToString("0", Inv)} m/s over the ground", wrap);
            GUILayout.Label(pilot.Status, wrap);
            if (!string.IsNullOrEmpty(pilot.Notice)) GUILayout.Label(pilot.Notice, bad);
            if (!double.IsNaN(pilot.MaxSpeedAfterSlowdown))
                GUILayout.Label($"Fastest since the slowdown: {pilot.MaxSpeedAfterSlowdown.ToString("0", Inv)} m/s", wrap);
            GUILayout.Label($"Height above the ground: {LandingPlanner.Km(Math.Max(0, VesselState.altitudeBottom))}", wrap);
            if (GUILayout.Button("Abort")) pilot.Stop("Aborted. The ship is yours.");
        }
    }
}
