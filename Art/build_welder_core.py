"""Builds the Welder Core block (one 25 cm cell) in Blender, with the shared core tools in build_scout_core.py.

Run inside Blender:
    ns = {"__name__": "welder_core", "ART": r"<this folder>"}
    exec(compile(open(path).read(), path, "exec"), ns); ns["build"]()
Makes its own scene, "Welder Core", and replaces only that scene when run again; nothing else in the file is touched.

The same shell as the other cores, so they read as a family. Its front tells it apart: a yellow ring round a window
with a welding torch and a white spark star.
"""
import os

exec(compile(open(os.path.join(ART, "build_scout_core.py"), encoding="utf-8").read(), os.path.join(ART, "build_scout_core.py"), "exec"), globals())

SCENE = "Welder Core"
NAME = "WelderCore25"
YELLOW = "PaintedMetalYellow"
MATERIALS[YELLOW] = ((0.86, 0.58, 0.04), 0.3, 0.5, 0, 0.4)

R = 0.094            # window radius
SPARK = (0.012, -0.014)  # where the torch meets the work, seen from the front (x, z)
TORCH = ((-0.072, 0.056), (-0.006, -0.004))  # from the hose end to the tip


def taper(p, a, b, w0, w1, y, mat):
    """A flat bar from a to b, w0 wide at a and w1 wide at b."""
    a, b = Vector(a), Vector(b)
    d = (b - a).normalized()
    s = Vector((-d.y, d.x))
    p.flat([tuple(a - s * w0 / 2), tuple(b - s * w1 / 2), tuple(b + s * w1 / 2), tuple(a + s * w0 / 2)], y, mat)


def spike(p, centre, degrees, r0, r1, w, y, mat):
    t = math.radians(degrees)
    c = Vector(centre)
    d, s = Vector((math.cos(t), math.sin(t))), Vector((-math.sin(t), math.cos(t)))
    p.flat([tuple(c + d * r0 - s * w / 2), tuple(c + d * r1), tuple(c + d * r0 + s * w / 2)], y, mat)


def shell(scene, detail):
    p = Part()
    p.box((-H, -H, -H), (H, H, H), PAINT, bevel=0.011, segments=2 if detail else 1)
    body = scratch(scene, "shell", p.mesh("shell", True))
    cutters = [cutter_round(scene, R, -H - 0.01, FLOOR, 40 if detail else 16)]
    for s in (-1, 1):  # recessed panels: left, right, top, bottom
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
    y = FLOOR - 0.0012  # drawn just off the dark glass
    # yellow ring round the window
    profile = [(R + 0.0005, FLOOR), (R + 0.0005, -0.1215), (R - 0.0015, -0.1238), (R - 0.0085, -0.1238), (R - 0.0115, -0.1215), (R - 0.013, FLOOR)]
    p.lathe(profile if detail else [profile[1], profile[4], profile[5]], YELLOW, n)
    # the torch: a hose end, a body and a nozzle, in metal
    (hx, hz), (tx, tz) = TORCH
    mid = (hx + (tx - hx) * 0.62, hz + (tz - hz) * 0.62)
    taper(p, (hx, hz), mid, 0.026, 0.020, y, METAL)
    taper(p, mid, (tx, tz), 0.013, 0.006, y - 0.0003, METAL)
    if detail:
        taper(p, (hx + 0.004, hz - 0.003), (hx + (tx - hx) * 0.3, hz + (tz - hz) * 0.3), 0.006, 0.006, y - 0.0006, DARK)
    # the spark: a white star, long and short points
    points = 8 if detail else 4
    for k in range(points):
        long = k % 2 == 0
        spike(p, SPARK, 22.5 + 360 * k / points, 0.0, 0.046 if long else 0.024, 0.009 if long else 0.007, y - 0.0006, WHITE)
    p.lathe([(0.008, y - 0.0006), (0.006, y - 0.0018), (0, y - 0.0026)], WHITE, 12 if detail else 6, SPARK)
    if detail:
        # flying sparks
        for (bx, bz), r in (((0.052, 0.030), 0.0034), ((0.040, -0.058), 0.0028), ((-0.030, -0.050), 0.0030), ((0.066, -0.010), 0.0024)):
            p.lathe([(r, y), (r * 0.75, y - 0.0016), (0, y - 0.0024)], WHITE, 8, (bx, bz))
        for b in BOLTS:
            p.lathe([(0.0068, -H + 0.004), (0.0068, -H + 0.0016), (0.0054, -H + 0.0004), (0, -H + 0.0004)], METAL, 6, b)
    # heat-sink fins in the left and right panels
    floor, top = H - 0.0085, H - 0.0012
    count = 8 if detail else 4
    for s in (-1, 1):
        a, b = sorted((s * floor, s * top))
        for k in range(count):
            z = -0.063 + 0.126 * k / (count - 1)
            fw = 0.0032 if detail else 0.005
            p.box((a, -0.038, z - fw), (b, 0.092, z + fw), METAL)
    # yellow plates with a light bar in the top and bottom panels
    for s in (-1, 1):
        a, b = sorted((s * floor, s * (H - 0.0022)))
        p.box((-0.066, -0.008, a), (0.066, 0.09, b), YELLOW, bevel=0.003 if detail else 0)
        a, b = sorted((s * floor, s * (H - 0.0045)))
        p.box((-0.045, -0.034, a), (0.045, -0.024, b), WHITE)
    if detail:
        g0, g1 = H - 0.0065, H - 0.0035
        for s in (-1, 1):
            a, b = sorted((s * g0, s * g1))
            p.box((a, -0.0735, -0.022), (b, -0.0685, 0.022), WHITE)
            p.box((-0.022, -0.0735, a), (0.022, -0.0685, b), WHITE)
        p.lathe([(0.045, H - 0.0065), (0.045, H - 0.002), (0.042, H - 0.0008), (0.03, H - 0.0008), (0.028, H - 0.004), (0, H - 0.004)], METAL, 24)
        for bx in (-0.06, 0.06):
            for bz in (-0.06, 0.06):
                p.lathe([(0.006, H - 0.0065), (0.006, H - 0.0025), (0, H - 0.0018)], METAL, 6, (bx, bz))
    return p.mesh("fittings")


def far_model():
    """Seen from several metres away: a box, a dark window in a yellow ring and the spark as one glowing star."""
    p = Part()
    p.box((-H, -H, -H), (H, H, H), PAINT, bevel=0.011)
    p.flat([(R * math.cos(math.pi * k / 6), R * math.sin(math.pi * k / 6)) for k in range(12)], -H - 0.0006, DARK)
    p.ring(R - 0.013, R, -H - 0.0012, YELLOW, 12)
    for k in range(4):
        spike(p, SPARK, 22.5 + 90 * k, 0.0, 0.046, 0.012, -H - 0.0012, WHITE)
    return p.mesh("far", False)
