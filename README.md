# Speed Limit Landing

A Kerbal Space Program mod: land at a target without ever going faster than a speed limit you choose. Set 500 m/s and
reentry heating stops mattering.

It's a window in MechJeb's menu, and it flies the ship through MechJeb.

1. Pick a target: a spot on the map, or any of the launch pads on the planet or moon you're orbiting.
2. Type a speed limit in m/s. It's speed over the ground (surface speed), not orbital speed.
3. Press **Land**. The ship slows to the limit, then never goes faster all the way down to the target, and touches down
   on it.

Before it offers Land, the window works out whether the ship has the fuel and the thrust to hold that limit all the way
down. If it doesn't, it won't start: it says why and shows the lowest limit the ship could hold.

On a planet or moon with an atmosphere, it first makes a small burn that lowers the orbit into the atmosphere. It then
does the slowdown just above the top of the air, where there's no heating yet. Without an atmosphere it slows down right
away.

Status: in development (private until 1.0). What's built and how it's tested: [docs/DEVELOPING.md](docs/DEVELOPING.md).
The decisions it's built to: [docs/requirements.md](docs/requirements.md).

Needs KSP 1.12.x and MechJeb2 2.15 or later.

Public domain (the Unlicense): anyone can use it for anything.
