# Speed Limit Landing: requirements

Kris's decisions (kbennett2000). Every later choice must fit these.

## What it is

1. **Its own mod.** Speed Limit Landing is separate from Flip and Burn: its own repo, its own DLL, its own
   `GameData/SpeedLimitLanding` folder. It shares no code with Flip and Burn at run time.
2. **A MechJeb window.** It adds its own window, "Speed Limit Landing", to MechJeb's menu, and it flies the ship through
   MechJeb (MechJeb's attitude and throttle control), the same way Flip and Burn hooks into MechJeb. It never changes
   MechJeb's files.
3. **Works like MechJeb's Landing Guidance.** The player picks a target:
   - a spot picked on the map, or
   - any of the launch pads (KSC's pad and every other launch pad the game knows on that planet or moon).
4. **A speed limit in m/s.** The player types a speed limit.
5. **Land.** Pressing Land slows the ship to the speed limit. From then on the ship never goes faster than the limit,
   all the way down to the target, and it touches down on the target.
6. **The point:** reentry heating stops mattering, for example with a limit of 500 m/s.
7. **Speed over the ground.** The limit is the ship's speed relative to the surface (surface speed), not its orbital
   speed.
8. **Refuses what it can't do.** If the ship doesn't have the fuel or the thrust to hold the limit all the way down, it
   doesn't start. It says why, and it shows the lowest limit the ship could hold.
9. **Any planet or moon.** Nothing is specific to Kerbin.

## Licence and repository

- Same open licence as Flip and Burn: the Unlicense. Anyone can use it for anything.
- GitHub: `kbennett2000/speed-limit-landing`, private while it's being built, made public at the 1.0 release and not
  before.

## Rules for testing

- KSP lives on the drive labelled "2TB 02", at `SteamLibrary/steamapps/common/Kerbal Space Program`.
- KSP must not be running before any install or launch. Kris may be playing, and another session (Flip and Burn) may be
  testing; check every time and wait if it is.
- Only this mod's own folder is added to GameData. Flip and Burn's files and every other mod's files are left alone.
- Tests use this mod's own test save, `saves/SpeedLimitLanding-Test`. It's never Flip and Burn's test save and never
  one of Kris's saves. Kris's saves stay untouched.
- Cheats only in tests.
- MechJeb's settings, BetterTimeWarp's settings and KSP's `settings.cfg` are restored after every test launch.
  Graphics settings are never changed.
