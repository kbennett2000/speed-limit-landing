using System;
using System.Globalization;
using System.Linq;
using SpeedLimitLanding.Core;
using MuMech;
using UnityEngine;

namespace SpeedLimitLanding
{
    /// <summary>
    /// Flies the landing through MechJeb: waits (with time warp) for the moment the plan chose, then runs
    /// <see cref="DescentGuidance"/> every physics frame and hands its direction and throttle to MechJeb's attitude and
    /// throttle controllers, down to touchdown on the target.
    /// </summary>
    public class MechJebModuleSpeedLimitLandingAutopilot : ComputerModule
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public MechJebModuleSpeedLimitLandingAutopilot(MechJebCore core) : base(core) { }

        public bool Running { get; private set; }
        public LandingTarget Target { get; private set; }
        public double Limit { get; private set; }

        /// <summary>When the guidance takes over (UT): the deorbit burn on a body with air, the slowdown on one without.</summary>
        public double StartUT { get; private set; }

        public DescentGuidance Guidance { get; private set; }
        public GuidanceCommand Last { get; private set; }

        /// <summary>Fastest speed over the ground since the slowdown ended (m/s); NaN before.</summary>
        public double MaxSpeedAfterSlowdown { get; private set; } = double.NaN;

        public double SlowdownEndUT { get; private set; } = double.NaN;

        /// <summary>What happened at the end, for the window and the log (empty while flying).</summary>
        public string Outcome { get; private set; } = "";

        /// <summary>Distance along the ground from the target at touchdown (m); NaN until then.</summary>
        public double TouchdownDistance { get; private set; } = double.NaN;

        public double TouchdownSpeed { get; private set; } = double.NaN;

        public string Status { get; private set; } = "";

        /// <summary>Something the player must know while flying (the tanks ran dry, the batteries ran down); empty otherwise.</summary>
        public string Notice { get; private set; } = "";

        private bool fuelOutSeen, powerShortSeen;
        private double noThrustSince = double.NaN, nextResourceCheck;

        private bool gearDown, landedSeen;
        private double landedAt, lastAirborneSpeed, nextLog;

        public void Start(LandingTarget target, double limit, double startUT)
        {
            Target = target;
            Limit = limit;
            StartUT = startUT;
            Guidance = null;
            Last = default;
            MaxSpeedAfterSlowdown = double.NaN;
            SlowdownEndUT = double.NaN;
            TouchdownDistance = double.NaN;
            TouchdownSpeed = double.NaN;
            Outcome = "";
            Notice = "";
            fuelOutSeen = powerShortSeen = false;
            noThrustSince = double.NaN;
            nextResourceCheck = 0;
            gearDown = landedSeen = false;
            nextLog = 0;

            GameEvents.onVesselChange.Remove(OnVesselChange);
            GameEvents.onVesselChange.Add(OnVesselChange);
            Core.Thrust.ThrustOff();
            Core.Thrust.Tmode = MechJebModuleThrustController.TMode.OFF;
            Core.Thrust.Users.Add(this);
            Core.Attitude.Users.Add(this);
            Running = true;
            Enabled = true;
            Debug.Log($"[SpeedLimitLanding] Land: target {target.Describe()} ({target.Latitude.ToString("0.00000", Inv)}, " +
                      $"{target.Longitude.ToString("0.00000", Inv)}), limit {limit.ToString("0", Inv)} m/s, guidance takes over in " +
                      $"{(startUT - Planetarium.GetUniversalTime()).ToString("0", Inv)} s");
        }

        public void Stop(string outcome)
        {
            if (!Running) return;
            Running = false;
            Outcome = outcome;
            Status = "";
            GameEvents.onVesselChange.Remove(OnVesselChange);
            try
            {
                Core.Thrust.TargetThrottle = 0;
                Core.Thrust.ThrustOff();
                Core.Thrust.Users.Remove(this);
                Core.Attitude.Users.Remove(this);
                if (Core.Attitude.Users.Count == 0) Core.Attitude.attitudeDeactivate();
                if (Vessel != null)
                {
                    Vessel.ctrlState.mainThrottle = 0;
                    // Hold the ship where it is (upright, once landed) when MechJeb lets go.
                    Vessel.ActionGroups.SetGroup(KSPActionGroup.SAS, true);
                }
                if (Core.Warp != null && TimeWarp.CurrentRateIndex > 0) Core.Warp.MinimumWarp(true);
            }
            catch (Exception e)
            {
                Debug.LogError("[SpeedLimitLanding] releasing the ship: " + e);
            }

            Enabled = false;
            Debug.Log("[SpeedLimitLanding] stopped: " + outcome);
        }

        private void OnVesselChange(Vessel v) => Stop("Stopped: you switched to another ship.");

        public override void OnDestroy()
        {
            GameEvents.onVesselChange.Remove(OnVesselChange);
            base.OnDestroy();
        }

        public override void OnFixedUpdate()
        {
            if (!Running || Vessel == null) return;
            if (Target == null || Target.Body != Vessel.mainBody)
            {
                Stop("Stopped: the ship is no longer at the target's planet or moon.");
                return;
            }

            double now = Planetarium.GetUniversalTime();
            Vector3d world = Vessel.CoMD - MainBody.position;
            Vec3 position = Frame.ToVec(world);
            Vec3 surfaceVelocity = Frame.ToVec(Vessel.srf_velocity);
            Vec3 orbitalVelocity = Frame.ToVec(Vessel.obt_velocity);

            if (Guidance == null)
            {
                // Waiting for the moment the plan chose: point against the orbital motion, warp most of the way.
                double wait = StartUT - now;
                Core.Attitude.attitudeTo(-Vessel.obt_velocity.normalized, AttitudeReference.INERTIAL, this);
                Core.Thrust.TargetThrottle = 0;
                if (wait > 60) Core.Warp.WarpToUT(StartUT - 45);
                else if (TimeWarp.CurrentRateIndex > 0) Core.Warp.MinimumWarp(true);
                Status = "Waiting " + Clock(wait) + " for the " + (MainBody.atmosphere ? "deorbit burn" : "slowdown");
                if (wait > 0) return;
                if (TimeWarp.CurrentRateIndex > 0)
                {
                    Core.Warp.MinimumWarp(true);
                    return;
                }

                Guidance = new DescentGuidance(Limit, MainBody.gravParameter, MainBody.Radius,
                    MainBody.atmosphere ? MainBody.atmosphereDepth : 0, position, orbitalVelocity);
                Debug.Log($"[SpeedLimitLanding] guidance takes over at {Clock(now - StartUT)} after the planned moment, phase {Guidance.Phase}, " +
                          $"cruise {Guidance.Cruise.ToString("0", Inv)} m/s, slowdown ends at {Guidance.SlowdownEndSpeed.ToString("0", Inv)} m/s");
            }

            bool landed = Vessel.LandedOrSplashed;
            double speed = Vessel.srf_velocity.magnitude;
            if (!landed) lastAirborneSpeed = speed;
            var input = new GuidanceInput
            {
                Position = position,
                SurfaceVelocity = surfaceVelocity,
                OrbitalVelocity = orbitalVelocity,
                Target = Frame.ToVec(Target.Position()),
                Facing = Frame.ToVec(ThrustDirection()),
                MaxThrustAccel = VesselState.maxThrustAccel,
                Gravity = VesselState.localg,
                HeightAboveGround = HeightAboveGround(),
                Landed = landed,
            };

            DescentPhase before = Guidance.Phase;
            GuidanceCommand cmd = Guidance.Step(input);
            Last = cmd;
            if (Guidance.SlowdownDone)
            {
                if (double.IsNaN(SlowdownEndUT))
                {
                    SlowdownEndUT = now;
                    MaxSpeedAfterSlowdown = speed;
                    Debug.Log($"[SpeedLimitLanding] slowdown done at {Vessel.altitude.ToString("0", Inv)} m, speed {speed.ToString("0.0", Inv)} m/s; " +
                              $"the limit of {Limit.ToString("0", Inv)} m/s holds from here");
                }

                if (!landed && speed > MaxSpeedAfterSlowdown) MaxSpeedAfterSlowdown = speed;
            }

            if (cmd.Phase != before)
                Debug.Log($"[SpeedLimitLanding] phase {before} -> {cmd.Phase} at {Vessel.altitude.ToString("0", Inv)} m, speed {speed.ToString("0.0", Inv)} m/s");

            Core.Attitude.attitudeTo(ForwardFor(Frame.ToWorld(cmd.Direction)), AttitudeReference.INERTIAL, this);
            Core.Thrust.TargetThrottle = (float)cmd.Throttle;
            if (cmd.Gear && !gearDown)
            {
                Vessel.ActionGroups.SetGroup(KSPActionGroup.Gear, true);
                gearDown = true;
                Debug.Log("[SpeedLimitLanding] landing legs down at " + VesselState.altitudeBottom.ToString("0", Inv) + " m above the ground");
            }

            // While falling engines-off toward the top of the atmosphere, warp to just before the slowdown.
            if (cmd.Phase == DescentPhase.Coast) WarpToSlowdown(now, speed);

            double distance = KspAdapters.GroundDistance(MainBody, Vessel.latitude, Vessel.longitude, Target.Latitude, Target.Longitude);
            if (!landed && WatchFuelAndPower(now, distance)) return;
            Status = $"{PhaseName(cmd.Phase)}: {speed.ToString("0", Inv)} m/s over the ground, {Km(distance)} to go";
            if (now >= nextLog)
            {
                nextLog = now + 1;
                Debug.Log("[SpeedLimitLanding] flight " + string.Join(" ",
                    "phase=" + cmd.Phase,
                    "alt=" + Vessel.altitude.ToString("0", Inv),
                    "agl=" + input.HeightAboveGround.ToString("0.0", Inv),
                    "speed=" + speed.ToString("0.0", Inv),
                    "vspeed=" + Vessel.verticalSpeed.ToString("0.0", Inv),
                    "dist=" + distance.ToString("0", Inv),
                    "throttle=" + cmd.Throttle.ToString("0.00", Inv),
                    "aim=" + Vector3d.Angle(VesselState.forward, Frame.ToWorld(cmd.Direction)).ToString("0.0", Inv),
                    "maxAfterSlowdown=" + (double.IsNaN(MaxSpeedAfterSlowdown) ? "-" : MaxSpeedAfterSlowdown.ToString("0.0", Inv)),
                    "mass=" + Vessel.totalMass.ToString("0.000", Inv),
                    "ec=" + ChargeStored(out double capacity).ToString("0", Inv),
                    "ecMax=" + capacity.ToString("0", Inv),
                    "accelMax=" + VesselState.maxThrustAccel.ToString("0.0", Inv)));
            }

            if (landed)
            {
                if (!landedSeen)
                {
                    landedSeen = true;
                    landedAt = now;
                    TouchdownSpeed = lastAirborneSpeed;
                }

                if (now - landedAt > 3 || speed < 0.5)
                {
                    TouchdownDistance = distance;
                    string situation = Vessel.situation.ToString().ToLowerInvariant();
                    Debug.Log($"[SpeedLimitLanding] touchdown: {situation}, {distance.ToString("0.0", Inv)} m from the target, touchdown speed " +
                              $"{TouchdownSpeed.ToString("0.0", Inv)} m/s, fastest after the slowdown {MaxSpeedAfterSlowdown.ToString("0.0", Inv)} m/s " +
                              $"(limit {Limit.ToString("0", Inv)})");
                    Stop($"Landed {Km(distance)} from the target. Fastest after the slowdown: {MaxSpeedAfterSlowdown.ToString("0", Inv)} m/s.");
                }
            }
        }

        /// <summary>
        /// Height of the ship's lowest point above whatever is below it. MechJeb's figure measures to the terrain only (not
        /// to buildings such as the launch pad's deck) and treats each part as a ball; near the ground a ray cast straight
        /// down from the ship, against terrain and buildings, measures from the true lowest point, and the smaller wins.
        /// </summary>
        public double HeightAboveGround()
        {
            double mechJeb = Math.Max(0, VesselState.altitudeBottom);
            if (mechJeb > 3000) return mechJeb;
            try
            {
                Vector3d up = (Vessel.CoMD - MainBody.position).normalized;
                Vector3 com = Vessel.CoM;
                float below = 0;   // how far the lowest point of any part is below the centre of mass
                foreach (Part p in Vessel.parts)
                {
                    if (p.collider == null) continue;
                    Bounds b = p.collider.bounds;
                    for (int i = 0; i < 8; i++)
                    {
                        Vector3 corner = b.center + Vector3.Scale(b.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
                        below = Mathf.Max(below, -Vector3.Dot(corner - com, (Vector3)up));
                    }
                }

                const int scenery = 1 << 15, terrain = 1 << 28;
                if (Physics.Raycast(com, -(Vector3)up, out RaycastHit hit, 5000f, scenery | terrain, QueryTriggerInteraction.Ignore))
                    return Math.Max(0, Math.Min(mechJeb, hit.distance - below));
            }
            catch (Exception)
            {
                // MechJeb's figure then.
            }

            return mechJeb;
        }

        /// <summary>Where the running engines push, in the world (the ship's forward when it can't tell).</summary>
        private Vector3d ThrustDirection()
        {
            Vector3d thrust = VesselState.thrustVectorMaxThrottle;
            return thrust.magnitude > 1e-3 ? thrust.normalized : VesselState.forward.normalized;
        }

        /// <summary>
        /// The forward direction to ask MechJeb for so the engines push along <paramref name="wanted"/>. MechJeb points the
        /// ship's forward; when the engines push off that axis (side thrusters on some of Kris's ships), the ship is turned by
        /// the same offset.
        /// </summary>
        private Vector3d ForwardFor(Vector3d wanted)
        {
            Vector3d forward = VesselState.forward.normalized, thrust = ThrustDirection();
            if (Vector3d.Angle(forward, thrust) < 1) return wanted;
            return (Vector3d)(Quaternion.FromToRotation((Vector3)thrust, (Vector3)forward) * (Vector3)wanted);
        }

        private double ChargeStored(out double capacity)
        {
            double stored = 0;
            capacity = 0;
            foreach (Part p in Vessel.parts)
            {
                PartResource r = p.Resources.Get(KspAdapters.ElectricCharge);
                if (r == null) continue;
                stored += r.amount;
                capacity += r.maxAmount;
            }

            return stored;
        }

        /// <summary>
        /// Running out of fuel and running out of power are handled the same way: the player is told at once (screen message,
        /// the window, the log) and the landing carries on with what's left; once nothing can push at all for a few seconds,
        /// the landing stops and the ship is handed back. True when it stopped.
        /// </summary>
        private bool WatchFuelAndPower(double now, double distance)
        {
            if (now >= nextResourceCheck)
            {
                nextResourceCheck = now + 0.5;
                var engines = Vessel.FindPartModulesImplementing<ModuleEngines>().Where(e => e.EngineIgnited && e.isEnabled).ToList();
                bool IsElectric(ModuleEngines e) => e.propellants.Any(p => p.name == KspAdapters.ElectricCharge) &&
                                                    e.propellants.All(p => (PartResourceLibrary.Instance.GetDefinition(p.name)?.density ?? 0) <= 0);
                var fuel = engines.Where(e => !IsElectric(e)).ToList();
                var electric = engines.Where(IsElectric).ToList();
                double stored = ChargeStored(out double capacity);
                bool fuelOut = fuel.Count > 0 && fuel.All(e => e.flameout || e.getFlameoutState);
                bool powerShort = electric.Count > 0 && (electric.All(e => e.flameout || e.getFlameoutState) || stored <= 0.01 * capacity);
                string where = $"{Km(Vessel.altitude)} up and {Km(distance)} from the target";
                if (fuelOut && !fuelOutSeen)
                {
                    fuelOutSeen = true;
                    Announce($"Out of fuel {where}." + (electric.Count > 0 && !powerShort ? " Carrying on with the electric engines." : ""));
                }

                if (powerShort && !powerShortSeen)
                {
                    powerShortSeen = true;
                    Announce($"Out of power {where}: the batteries are flat and the ship makes less charge than the electric engines need." +
                             (fuel.Count > 0 && !fuelOut ? " Carrying on with the fuel engines." : ""));
                }
            }

            if ((fuelOutSeen || powerShortSeen) && VesselState.maxThrustAccel < 0.05)
            {
                if (double.IsNaN(noThrustSince)) noThrustSince = now;
                if (now - noThrustSince > 3)
                {
                    string what = fuelOutSeen && powerShortSeen ? "out of fuel and power" : fuelOutSeen ? "out of fuel" : "out of power";
                    Stop($"Stopped: {what} {Km(Vessel.altitude)} up and {Km(distance)} from the target, with nothing left to slow the ship. The ship is yours.");
                    return true;
                }
            }
            else
            {
                noThrustSince = double.NaN;
            }

            return false;
        }

        private void Announce(string text)
        {
            Notice = text;
            ScreenMessages.PostScreenMessage("Speed Limit Landing: " + text, 8f, ScreenMessageStyle.UPPER_CENTER);
            Debug.Log("[SpeedLimitLanding] " + text);
        }

        private void WarpToSlowdown(double now, double speed)
        {
            try
            {
                Orbit o = Vessel.orbit;
                double descent = -Vessel.verticalSpeed;
                double startAlt = Guidance.SlowdownStartAltitude(speed, descent, VesselState.maxThrustAccel);
                double r = MainBody.Radius + startAlt + 3000;   // aim to be out of warp a little above it
                if (o.PeR >= r || o.ApR <= r || Vessel.altitude <= startAlt + 3000) return;
                double ta = o.TrueAnomalyAtRadius(r);
                double ut = o.GetUTforTrueAnomaly(-Math.Abs(ta), o.period);
                if (ut < now || ut > now + o.period) return;
                if (Math.Abs(o.getRelativePositionAtUT(ut).magnitude - r) > 2000) return;   // not the answer expected: don't warp
                if (ut - now > 40) Core.Warp.WarpToUT(ut - 20);
                else if (TimeWarp.CurrentRateIndex > 0) Core.Warp.MinimumWarp(true);
            }
            catch (Exception)
            {
                // No warp then; the coast is just slower.
            }
        }

        public static string PhaseName(DescentPhase p) => p switch
        {
            DescentPhase.Deorbit => "Deorbit burn",
            DescentPhase.Coast => "Falling to the top of the atmosphere",
            DescentPhase.Slowdown => "Slowing to the limit",
            DescentPhase.Approach => "Flying to the target",
            DescentPhase.Touchdown => "Touching down",
            _ => "Landed",
        };

        public static string Clock(double seconds)
        {
            if (double.IsNaN(seconds)) return "-";
            bool neg = seconds < 0;
            seconds = Math.Abs(seconds);
            var ts = TimeSpan.FromSeconds(Math.Round(seconds));
            string s = ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}" : $"{ts.Minutes}:{ts.Seconds:00}";
            return neg ? "-" + s : s;
        }

        public static string Km(double m) => LandingPlanner.Km(m);
    }
}
