"""Writes tests/craft/SLL Test Lander.craft: the stock-parts lander the in-game test flies.

Top to bottom: RC-L01 probe core, Z-4K battery, advanced reaction wheel, two Rockomax Jumbo-64 tanks, a Mainsail, four
LT-2 legs round the bottom tank (placed the way the stock Kerbal X places its LT-2s) and MechJeb's AR202 case on the top
tank. About 79 t, 64 t of propellant, 5,000 m/s; thrust-to-weight about 1.9 full and 10 empty.

Also writes tests/craft/SLL Electric Lander.craft: the same frame with no Mainsail and an empty bottom tank, a Jibar Fusion
Reactor (Large, 200,000 charge a second) in the stack and three of Kris's Jibar Side Thruster GIANTs round the bottom of
the tank, placed as on his Nuclear Deep Space Probe (rotation 90 degrees plus their angle round the stack, about y). The
test harness sets their thrust limit to 10 % (900 kN in all) and starts the reactor.

Usage: python3 tools/make_test_craft.py   (standard library only)
"""
import math
import os

# Names as KSP writes them in craft files: underscores in a config name become dots.
PARTS = [  # name, half heights to its top and bottom stack nodes (from the part configs)
    ("probeStackLarge", 0.19, 0.19),
    ("batteryBankLarge", 0.11, 0.142),
    ("asasmodule1-2", 0.25, 0.25),
    ("Rockomax64.BW", 3.73, 3.73),
    ("Rockomax64.BW", 3.73, 3.73),
    ("liquidEngineMainsail.v2", 1.01359, 1.95705),
]
LEG_RADIUS = 1.4731971            # Kerbal X's LT-2 legs on a 2.5 m tank
LEG_TILT_SIN, LEG_TILT_COS = -0.30070594, 0.953716934   # their rotation about x
LEG_ABOVE_TANK_BOTTOM = 0.79


def fmt(*v):
    return ",".join(repr(round(x, 7)) if isinstance(x, float) else str(x) for x in v)


def part_block(pid, persistent, pos, rot, parent_pos, links, attn=None, srfn=None, stage=(0, 0, -1, -1), attm=0, sym=None, resources=None):
    rel = tuple(p - q for p, q in zip(pos, parent_pos)) if parent_pos else pos
    lines = [
        "PART", "{",
        f"\tpart = {pid}",
        "\tpartName = Part",
        f"\tpersistentId = {persistent}",
        f"\tpos = {fmt(*pos)}",
        "\tattPos = 0,0,0",
        f"\tattPos0 = {fmt(*rel)}",
        f"\trot = {fmt(*rot)}",
        "\tattRot = 0,0,0,1",
        f"\tattRot0 = {fmt(*rot)}",
        "\tmir = 1,1,1",
        "\tsymMethod = Radial",
        "\tautostrutMode = Off",
        "\trigidAttachment = False",
        f"\tistg = {stage[0]}",
        "\tresPri = 0",
        f"\tdstg = {stage[1]}",
        f"\tsidx = {stage[2]}",
        f"\tsqor = {stage[3]}",
        "\tsepI = 0",
        f"\tattm = {attm}",
        "\tsameVesselCollision = False",
        "\tmodCost = 0",
        "\tmodMass = 0",
        "\tmodSize = 0,0,0",
    ]
    for s in sym or []:
        lines.append(f"\tsym = {s}")
    for l in links:
        lines.append(f"\tlink = {l}")
    for a in attn or []:
        lines.append(f"\tattN = {a}")
    if srfn:
        lines.append(f"\tsrfN = {srfn}")
    lines += ["\tEVENTS", "\t{", "\t}", "\tACTIONS", "\t{", "\t}", "\tPARTDATA", "\t{", "\t}"]
    for name, amount, maximum in resources or []:
        lines += ["\tRESOURCE", "\t{", f"\t\tname = {name}", f"\t\tamount = {amount}", f"\t\tmaxAmount = {maximum}",
                  "\t\tflowState = True", "\t\tisTweakable = True", "\t\thideFlow = False", "\t\tisVisible = True", "\t\tflowMode = Both", "\t}"]
    lines.append("}")
    return "\n".join(lines)


def main():
    write(PARTS, "SLL Test Lander", "SLL Test Lander.craft", electric=False)
    write(ELECTRIC_PARTS, "SLL Electric Lander", "SLL Electric Lander.craft", electric=True)


ELECTRIC_PARTS = [
    ("probeStackLarge", 0.19, 0.19),
    ("batteryBankLarge", 0.11, 0.142),
    ("asasmodule1-2", 0.25, 0.25),
    ("Jibar.FusionReactor.Large", 1.30721, 1.30721),   # node 0.3268025 x rescaleFactor 4
    ("Rockomax64.BW", 3.73, 3.73),
]
GIANT_RADIUS = 1.25


def write(parts_list, ship_name, file_name, electric):
    PARTS = parts_list
    ids = [f"{name}_{4294100001 + i}" for i, (name, _, _) in enumerate(PARTS)]
    y = 20.0
    ys = []
    for i, (name, top, bottom) in enumerate(PARTS):
        if i > 0:
            y = ys[-1] - PARTS[i - 1][2] - top
        ys.append(y)
    tank_b = len(PARTS) - 1 if electric else 4
    leg_y = ys[tank_b] - PARTS[tank_b][2] + LEG_ABOVE_TANK_BOTTOM
    legs = []
    for k in range(4):
        theta = math.radians(90 * k)
        pos = (LEG_RADIUS * math.sin(theta), leg_y, LEG_RADIUS * math.cos(theta))
        rot = (math.cos(theta / 2) * LEG_TILT_SIN, math.sin(theta / 2) * LEG_TILT_COS,
               -math.sin(theta / 2) * LEG_TILT_SIN, math.cos(theta / 2) * LEG_TILT_COS)
        legs.append((f"landingLeg1-2_{4294200001 + k}", pos, rot))
    tank_a = len(PARTS) - 1 if electric else 3
    mj = ("mumech.MJ2.AR202_4294300001", (1.25, ys[tank_a] + (1.0 if electric else 3.0), 0.0), (0.0, 0.0, 0.0, 1.0))
    giants = []
    if electric:
        gy = ys[tank_b] - PARTS[tank_b][2] + 0.3
        for k in range(3):
            theta = math.radians(120 * k + 60)          # between the legs' 0/90/180/270
            pos = (GIANT_RADIUS * math.sin(theta), gy, GIANT_RADIUS * math.cos(theta))
            half = math.radians(90) / 2 + theta / 2      # rotation 90 deg + theta about y
            rot = (0.0, math.sin(half), 0.0, math.cos(half))
            giants.append((f"Jibar.Lynx.AttachableThruster.Giant_{4294400001 + k}", pos, rot))

    blocks = []
    for i, (name, top, bottom) in enumerate(PARTS):
        links, attn = [], []
        # attN = <this part's node>,<the part on it>_0|<that node's height on this part>|0, as KSP 1.12 writes it.
        if i + 1 < len(PARTS):
            links.append(ids[i + 1])
            attn.append(f"bottom,{ids[i + 1]}_0|{-bottom!r}|0")
        if i > 0:
            attn.append(f"top,{ids[i - 1]}_0|{top!r}|0")
        if i == tank_b:
            links += [l[0] for l in legs] + [g[0] for g in giants]
        if i == tank_a:
            links.append(mj[0])
        stage = (0, 0, 0, 0) if name.startswith("liquidEngine") else (0, 0, -1, -1)
        parent = (0.0, ys[i - 1], 0.0) if i > 0 else None
        res = [("LiquidFuel", 0, 2880), ("Oxidizer", 0, 3520)] if electric and name == "Rockomax64.BW" else None
        blocks.append(part_block(ids[i], 1000001 + i, (0.0, ys[i], 0.0), (0.0, 0.0, 0.0, 1.0), parent, links, attn, stage=stage, resources=res))
    for k, (pid, pos, rot) in enumerate(legs):
        others = [l[0] for j, l in enumerate(legs) if j != k]
        blocks.append(part_block(pid, 1000101 + k, pos, rot, (0.0, ys[tank_b], 0.0), [], srfn=f"srfAttach,{ids[tank_b]}",
                                 attm=1, sym=others))
    blocks.append(part_block(mj[0], 1000201, mj[1], mj[2], (0.0, ys[tank_a], 0.0), [], srfn=f"srfAttach,{ids[tank_a]}", attm=1))
    for k, (pid, pos, rot) in enumerate(giants):
        others = [g[0] for j, g in enumerate(giants) if j != k]
        blocks.append(part_block(pid, 1000301 + k, pos, rot, (0.0, ys[tank_b], 0.0), [], srfn=f"srfAttach,{ids[tank_b]}",
                                 attm=1, sym=others, stage=(0, 0, 0, 0)))

    header = "\n".join([
        f"ship = {ship_name}",
        "version = 1.12.5",
        "description = Speed Limit Landing's test lander (generated by tools/make_test_craft.py).",
        "type = VAB",
        "size = 3.5,19.5,3.5",
        "steamPublishedFileId = 0",
        "persistentId = 3735928559",
        "rot = 0,0,0,1",
        "missionFlag = Squad/Flags/default",
        "vesselType = Lander",
    ])
    out = os.path.join(os.path.dirname(__file__), "..", "tests", "craft", file_name)
    with open(out, "w", newline="\n") as f:
        f.write(header + "\n" + "\n".join(blocks) + "\n")
    print("wrote", os.path.normpath(out))


if __name__ == "__main__":
    main()
