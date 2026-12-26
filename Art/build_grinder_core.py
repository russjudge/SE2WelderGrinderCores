"""Builds the Grinder Core block (one 25 cm cell) in Blender, with the shared core tools in build_scout_core.py.

Run inside Blender:
    ns = {"__name__": "grinder_core", "ART": r"<this folder>"}
    exec(compile(open(path).read(), path, "exec"), ns); ns["build"]()
Makes its own scene, "Grinder Core", and replaces only that scene when run again; nothing else in the file is touched.

The same shell as the other cores, so they read as a family. Its front tells it apart: a toothed grinding disc in a
metal ring with red sparks flying off it, and red light bars.
"""
import os

exec(compile(open(os.path.join(ART, "build_scout_core.py"), encoding="utf-8").read(), os.path.join(ART, "build_scout_core.py"), "exec"), globals())

SCENE = "Grinder Core"
NAME = "GrinderCore25"
RED = "EmissiveRed"
MATERIALS[RED] = ((1.0, 0.07, 0.04), 0.0, 0.5, 5.0, 5.0)

R = 0.094     # window radius
DISC = 0.060  # disc radius, teeth reach past it
TEETH = 20


def tooth(p, k, r0, r1, y, mat):
    a = 2 * math.pi * k / TEETH
    half = math.pi / TEETH
    pts = [(r0 * math.cos(a - half * 0.9), r0 * math.sin(a - half * 0.9)),
           (r1 * math.cos(a + half * 0.2), r1 * math.sin(a + half * 0.2)),
           (r1 * math.cos(a + half * 0.6), r1 * math.sin(a + half * 0.6)),
           (r0 * math.cos(a + half * 0.9), r0 * math.sin(a + half * 0.9))]
    p.flat(pts, y, mat)


def streak(p, degrees, r0, r1, w, y, mat):
    t = math.radians(degrees)
    d, s = Vector((math.cos(t), math.sin(t))), Vector((-math.sin(t), math.cos(t)))
    p.flat([tuple(d * r0 - s * w / 2), tuple(d * r1), tuple(d * r0 + s * w / 2)], y, mat)


def shell(scene, detail):
    p = Part()
    p.box((-H, -H, -H), (H, H, H), PAINT, bevel=0.011, segments=2 if detail else 1)
    body = scratch(scene, "shell", p.mesh("shell", True))
    cutters = [cutter_round(scene, R, -H - 0.01, FLOOR, 40 if detail else 16)]
    for s in (-1, 1):
        inner, outer = sorted((s * (H - 0.008), s * (H + 0.01)))
        cutters.append(cutter_box(scene, (inner, -0.046, -0.078), (outer, 0.1, 0.078)))
        cutters.append(cutter_box(scene, (-0.078, -0.046, inner), (0.078, 0.1, outer)))
    if detail:
        cutters.append(cutter_belt(scene, -0.076, -0.066, 0.006))
        cutters.append(cutter_box(scene, (-0.075, H - 0.006, -0.075), (0.075, H + 0.01, 0.075)))
        cutters += [cutter_round(scene, 0.0095, -H - 0.01, -H + 0.004, 10, b) for b in BOLTS]
    return cut(scene, body, cutters)


def fittings(detail):
    p = Part()
    n = 40 if detail else 16
    y = FLOOR - 0.0012
    profile = [(R + 0.0005, FLOOR), (R + 0.0005, -0.1215), (R - 0.0015, -0.1238), (R - 0.0085, -0.1238), (R - 0.0115, -0.1215), (R - 0.013, FLOOR)]
    p.lathe(profile if detail else [profile[1], profile[4], profile[5]], METAL, n)
    # the disc: a metal face, teeth round its edge, a dark ring and a hub
    p.lathe([(DISC, y), (DISC * 0.5, y - 0.0004), (0, y - 0.0006)], METAL, TEETH * 2 if detail else 12)
    for k in range(TEETH if detail else TEETH // 2):
        tooth(p, k * (1 if detail else 2), DISC - 0.004, DISC + 0.012, y, METAL)
    p.ring(0.024, 0.029, y - 0.0009, DARK, 24 if detail else 10)
    p.lathe([(0.016, y - 0.0009), (0.012, y - 0.0030), (0, y - 0.0036)], METAL, 16 if detail else 8)
    if detail:
        for k in range(3):  # cooling slots in the disc
            a0 = 120 * k + 20
            for j in range(4):
                t0, t1 = math.radians(a0 + 15 * j), math.radians(a0 + 15 * (j + 1))
                r0, r1 = 0.036, 0.046
                p.flat([(r0 * math.cos(t0), r0 * math.sin(t0)), (r1 * math.cos(t0), r1 * math.sin(t0)), (r1 * math.cos(t1), r1 * math.sin(t1)), (r0 * math.cos(t1), r0 * math.sin(t1))], y - 0.0009, DARK)
    # red sparks flying off the lower right of the rim
    for k, a in enumerate((-20, -32, -45, -58, -70) if detail else (-30, -55)):
        r0 = DISC + 0.010
        streak(p, a, r0, r0 + (0.024 if k % 2 == 0 else 0.017), 0.008 if detail else 0.011, y - 0.0012, RED)
    if detail:
        for b in BOLTS:
            p.lathe([(0.0068, -H + 0.004), (0.0068, -H + 0.0016), (0.0054, -H + 0.0004), (0, -H + 0.0004)], METAL, 6, b)
    floor, top = H - 0.0085, H - 0.0012
    count = 8 if detail else 4
    for s in (-1, 1):
        a, b = sorted((s * floor, s * top))
        for k in range(count):
            z = -0.063 + 0.126 * k / (count - 1)
            fw = 0.0032 if detail else 0.005
            p.box((a, -0.038, z - fw), (b, 0.092, z + fw), METAL)
    # plates with a red light bar in the top and bottom panels
    for s in (-1, 1):
        a, b = sorted((s * floor, s * (H - 0.0022)))
        p.box((-0.066, -0.008, a), (0.066, 0.09, b), PAINT, bevel=0.003 if detail else 0)
        a, b = sorted((s * floor, s * (H - 0.0045)))
        p.box((-0.045, -0.034, a), (0.045, -0.024, b), RED)
    if detail:
        g0, g1 = H - 0.0065, H - 0.0035
        for s in (-1, 1):
            a, b = sorted((s * g0, s * g1))
            p.box((a, -0.0735, -0.022), (b, -0.0685, 0.022), RED)
            p.box((-0.022, -0.0735, a), (0.022, -0.0685, b), RED)
        p.lathe([(0.045, H - 0.0065), (0.045, H - 0.002), (0.042, H - 0.0008), (0.03, H - 0.0008), (0.028, H - 0.004), (0, H - 0.004)], METAL, 24)
        for bx in (-0.06, 0.06):
            for bz in (-0.06, 0.06):
                p.lathe([(0.006, H - 0.0065), (0.006, H - 0.0025), (0, H - 0.0018)], METAL, 6, (bx, bz))
    return p.mesh("fittings")


def far_model():
    """Seen from several metres away: a box, a dark window, a metal disc and a red glow at its rim."""
    p = Part()
    p.box((-H, -H, -H), (H, H, H), PAINT, bevel=0.011)
    p.flat([(R * math.cos(math.pi * k / 6), R * math.sin(math.pi * k / 6)) for k in range(12)], -H - 0.0006, DARK)
    p.flat([((DISC + 0.008) * math.cos(math.pi * k / 6), (DISC + 0.008) * math.sin(math.pi * k / 6)) for k in range(12)], -H - 0.0012, METAL)
    streak(p, -45, DISC + 0.009, DISC + 0.030, 0.016, -H - 0.0016, RED)
    return p.mesh("far", False)
