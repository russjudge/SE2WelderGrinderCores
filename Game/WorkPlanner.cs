using Keen.VRage.Core;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Mathematics;

namespace SE2WelderGrinderCores.Game;

/// <summary>Rotations put together, whichever way round this maths library multiplies them (checked once).</summary>
internal static class Turns
{
    private static bool? _thenFirst;

    /// <summary>The rotation that turns by <paramref name="first"/> and then by <paramref name="then"/>.</summary>
    public static Quaternion Then(Quaternion first, Quaternion then)
    {
        if (_thenFirst == null)
        {
            var a = Quaternion.CreateFromAxisAngle(new Vector3(0, 0, 1), MathF.PI / 2);   // x -> y
            var b = Quaternion.CreateFromAxisAngle(new Vector3(1, 0, 0), MathF.PI / 2);   // y -> z
            var v = Vector3.Transform(new Vector3(1, 0, 0), b * a);
            _thenFirst = (v - new Vector3(0, 0, 1)).Length() < 1e-3f;
        }
        return _thenFirst.Value ? then * first : first * then;
    }

    /// <summary>The ship's orientation (grid local to world) once it is turned from <paramref name="now"/> (its attitude
    /// <paramref name="from"/>) to the attitude <paramref name="to"/>.</summary>
    public static Quaternion Turned(Quaternion now, Attitude from, Attitude to)
    {
        var q0 = Quaternion.CreateFromForwardUp((Vector3)from.Nose, (Vector3)from.Up);
        var q1 = Quaternion.CreateFromForwardUp((Vector3)to.Nose, (Vector3)to.Up);
        var delta = Then(Quaternion.Inverse(q0), q1);
        return Quaternion.Normalize(Then(now, delta));
    }
}

/// <summary>A ship tool's work area as measured on the drone: the ball it works in, grid local and measured from the
/// drone's middle (<see cref="ShipControl.Middle"/>), and which way the tool points.</summary>
internal readonly record struct ToolShape(Vector3 Centre, float Radius, Vector3 Axis);

/// <summary>Where to hold the drone so its tool reaches a block, and the straight way in to there.</summary>
/// <param name="Position">The drone's middle, world.</param>
/// <param name="Dir">Unit vector from the block out the way the drone comes in from (its tool points the other way).</param>
/// <param name="Stage">On the straight line out from the pose, clear of everything: where the straight approach starts.</param>
/// <param name="Gate">Further out on that line, in the open: the navigator's way in.</param>
internal readonly record struct WorkPose(Vector3D Position, Attitude Attitude, Vector3D Dir, Vector3D Stage, Vector3D Gate);

/// <summary>A block to work on, as the planner needs it.</summary>
/// <param name="Centre">The block's middle, world.</param>
/// <param name="Half">Half its size (the largest), metres.</param>
/// <param name="Axes">The block's grid's axes, world: the faces it can be reached from.</param>
/// <param name="GridCentre">The middle of its grid and the radius round it, to know where outside is.</param>
/// <param name="Projected">Not built yet: it has no collider, and the drone must stay out of its room.</param>
internal readonly record struct WorkSpot(Vector3D Centre, double Half, Quaternion Axes, Vector3D GridCentre, double GridRadius, bool Projected)
{
    /// <summary>What the block fills: boxes (middle, half size) about <see cref="Centre"/> in its grid's axes, metres. The
    /// game keeps a block's shape as such boxes, 25 cm at the finest: a half wall fills a thin slab of its space, a
    /// slope a few steps. Null: a box of <see cref="Half"/> each way.</summary>
    public (Vector3 Centre, Vector3 Half)[]? Shape { get; init; }
}

/// <summary>
/// Finds where a drone can hold still with its tool on a block. For each way in (the block grid's six faces, and the
/// twelve edges between them), the drone, turned with its tool pointing in, is swept in from well outside the grid
/// toward the block: where its hull first touches something is as close as it can get that way. If the tool's ball
/// still reaches the block from there, that is the place; otherwise the block is covered on that side. A block that
/// can't be reached from any side is reported, not attempted.
/// </summary>
internal static class WorkPlanner
{
    private const double Gap = 0.35;            // m kept between the hull and what it stops against
    /// <summary>A grinder may touch the grid it grinds, and press this far on into it (it grinds its way in).</summary>
    internal const double PushInto = 0.5;
    private const double MaxApproach = 90;      // m: the longest straight way in

    private static readonly Vector3[] Faces =
    {
        new(1, 0, 0), new(-1, 0, 0), new(0, 1, 0), new(0, -1, 0), new(0, 0, 1), new(0, 0, -1),
        new(1, 1, 0), new(1, -1, 0), new(-1, 1, 0), new(-1, -1, 0),
        new(1, 0, 1), new(1, 0, -1), new(-1, 0, 1), new(-1, 0, -1),
        new(0, 1, 1), new(0, 1, -1), new(0, -1, 1), new(0, -1, -1),
    };

    /// <summary>The ways in to try, the most promising first: out from the middle of the grid, then the rest.</summary>
    public static List<Vector3D> Ways(in WorkSpot spot)
    {
        var list = new List<Vector3D>(Faces.Length);
        Vector3D outward = spot.Centre - spot.GridCentre;
        double len = outward.Length();
        outward = len > 0.01 ? outward / len : Vector3D.Zero;
        foreach (var f in Faces)
        {
            Vector3D d = (Vector3D)Vector3.Transform(Vector3.Normalize(f), spot.Axes);
            list.Add(d / d.Length());
        }
        // Straight faces before edges when equally good; the way out from the middle wins.
        return list.Select((d, i) => (d, score: Vector3D.Dot(d, outward) - (i >= 6 ? 0.15 : 0)))
            .OrderByDescending(x => x.score).Select(x => x.d).ToList();
    }

    /// <param name="ways">From <see cref="Ways"/>; the ones tried are taken off the front, at most <paramref name="budget"/>.</param>
    /// <param name="ignore">Grids the hull may pass through (none so far).</param>
    /// <returns>The pose, or null with <paramref name="why"/> once every way has been tried and none works.</returns>
    /// <param name="pushInto">Grids the hull may touch and press into (what a grinder is grinding); null: none.</param>
    public static WorkPose? Plan(ShipProbe probe, in ShipState ship, ToolShape tool, in WorkSpot spot, List<Vector3D> ways, int budget, out string? why, out bool finished,
                                 IReadOnlyCollection<Entity>? pushInto = null)
    {
        why = null;
        finished = false;
        var hull = probe.Hull;
        double hullRadius = probe.ShipRadius;
        int blocked = 0, tooFar = 0;
        while (ways.Count > 0 && budget-- > 0)
        {
            Vector3D d = ways[0];
            ways.RemoveAt(0);
            var attitude = ship.Attitude.Facing(-d);
            Quaternion turned = Turns.Turned(ship.Orientation, ship.Attitude, attitude);
            Vector3D sphere = (Vector3D)Vector3.Transform(tool.Centre, turned);   // middle -> ball, world

            // Far enough out to be clear of the block's grid; and if something is in the way out there, from nearer in
            // as well (a block inside a hangar is reached from inside it).
            Vector3D c = spot.GridCentre - spot.Centre;
            double along = Vector3D.Dot(c, d), across2 = c.LengthSquared() - along * along;
            double exit = along + Math.Sqrt(Math.Max(0, spot.GridRadius * spot.GridRadius - across2));
            double far = Math.Clamp(exit + hullRadius + 3, spot.Half + hullRadius + 4, MaxApproach);
            double nearest = spot.Half + tool.Radius + 2.5;
            bool sideBlocked = false, sideTooFar = false;
            // Where, on the line in, the ball's middle meets the block's own shape (not its whole cell: a half wall or a
            // window is thin), and the furthest out it may be with the ball still well into the block.
            var (surface, reach) = Along(spot, d, tool.Radius * 0.8);
            foreach (double start in Starts(far, nearest))
            {
                Vector3D from = spot.Centre + d * start - sphere;
                double clear = probe.SweepTurned(turned, from, -d, start + 1, out Entity? hit, out _);
                if (clear < 0.3)
                {
                    sideBlocked = true;
                    continue;   // no room out there, or it starts inside something
                }
                // How close the ball's middle gets to the block's.
                // (Clear all the way: nothing stops it short of the block, so the block's shape decides how close.)
                double k = clear >= start + 1 - 1e-3 ? 0 : start - (clear - Gap);
                if (pushInto != null && hit != null && pushInto.Contains(hit))
                {
                    // What stops it is the grid being ground: it may touch that and press a little into it. Anything
                    // else still keeps its gap.
                    double hard = probe.SweepTurned(turned, from, -d, start + 1, out _, out _, pushInto);
                    k = start - Math.Min(clear + PushInto, hard >= start + 1 - 1e-3 ? double.MaxValue : hard - Gap);
                }
                if (spot.Projected)
                {
                    // The block isn't there yet: the hull must stay out of its room, or the block can't be built.
                    double ahead = Ahead(hull, tool);
                    k = Math.Max(k, Support(spot, d) + 0.25 - ahead);
                }
                if (reach < 0 || k > reach)
                {
                    sideTooFar = true;
                    continue;   // something is in the way on this side, from this far out
                }
                // As close as needed for the ball to be well into the block, no closer.
                k = Math.Max(k, Math.Min(reach, Math.Max(0, surface - tool.Radius * 0.4)));
                Vector3D pose = spot.Centre + d * k - sphere;
                // Where the slow straight approach starts: up to 15 m out, where the sweep showed it clear.
                double room = Math.Max(0, start - k - 0.5);
                Vector3D stage = pose + d * Math.Min(15, room);
                Vector3D gate = pose + d * room;
                return new WorkPose(pose, attitude, d, stage, gate);
            }
            if (sideTooFar)
                tooFar++;
            else if (sideBlocked)
                blocked++;
        }
        if (ways.Count == 0)
        {
            finished = true;
            why = tooFar > 0 ? "something is in the way on every side the drone could come from"
                : blocked > 0 ? "no room for the drone anywhere round it"
                : "no way in";
        }
        return null;
    }

    /// <summary>How far <paramref name="p"/> is from the block's shape, metres (0 in it).</summary>
    internal static double DistanceTo(in WorkSpot spot, Vector3D p)
    {
        Vector3 rel = Vector3.Transform((Vector3)(p - spot.Centre), Quaternion.Inverse(spot.Axes));
        if (spot.Shape is not { Length: > 0 } shape)
            return BoxDistance(rel, new Vector3((float)spot.Half));
        double best = double.MaxValue;
        foreach (var (c, h) in shape)
            best = Math.Min(best, BoxDistance(rel - c, h));
        return best;
    }

    private static double BoxDistance(Vector3 q, Vector3 half)
    {
        double x = Math.Max(Math.Abs(q.X) - half.X, 0), y = Math.Max(Math.Abs(q.Y) - half.Y, 0), z = Math.Max(Math.Abs(q.Z) - half.Z, 0);
        return Math.Sqrt(x * x + y * y + z * z);
    }

    /// <summary>On the line out from the block's middle along <paramref name="d"/>: where it leaves the block's shape (its
    /// nearest point to the shape, if it misses it), and the furthest out a point is within <paramref name="ball"/> of
    /// the shape (-1: nowhere).</summary>
    private static (double Surface, double Reach) Along(in WorkSpot spot, Vector3D d, double ball)
    {
        double surface = -1, reach = -1, best = double.MaxValue, bestK = 0, end = spot.Half * 2 + ball + 1;
        for (double k = 0; k <= end; k += 0.05)
        {
            double dist = DistanceTo(spot, spot.Centre + d * k);
            if (dist <= 0.02)
                surface = k;
            if (dist <= ball)
                reach = k;
            if (dist < best)
            {
                best = dist;
                bestK = k;
            }
        }
        return (surface >= 0 ? surface : bestK, reach);
    }

    /// <summary>How far the block's shape reaches from its middle along <paramref name="d"/>.</summary>
    private static double Support(in WorkSpot spot, Vector3D d)
    {
        Vector3 l = Vector3.Transform((Vector3)d, Quaternion.Inverse(spot.Axes));
        double Of(Vector3 c, Vector3 h) => Vector3.Dot(c, l) + Math.Abs(l.X) * h.X + Math.Abs(l.Y) * h.Y + Math.Abs(l.Z) * h.Z;
        if (spot.Shape is not { Length: > 0 } shape)
            return Of(Vector3.Zero, new Vector3((float)spot.Half));
        double most = double.MinValue;
        foreach (var (c, h) in shape)
            most = Math.Max(most, Of(c, h));
        return most;
    }

    /// <summary>Where the straight way in may start, metres from the block: far out first, then nearer in.</summary>
    private static IEnumerable<double> Starts(double far, double nearest)
    {
        yield return far;
        foreach (double d in new[] { 30.0, 18, 10 })
            if (d < far - 2 && d >= nearest)
                yield return d;
        if (nearest < far - 2 && nearest < 10)
            yield return nearest;
    }

    /// <summary>How far the tool's ball reaches out in front of the hull, along the tool's axis (negative: it is inside
    /// the hull's box).</summary>
    private static double Ahead(BoundingBox hull, ToolShape tool)
    {
        Vector3 a = tool.Axis;
        // The hull's furthest point along the axis.
        double front = Math.Max(hull.Min.X * a.X, hull.Max.X * a.X) + Math.Max(hull.Min.Y * a.Y, hull.Max.Y * a.Y) + Math.Max(hull.Min.Z * a.Z, hull.Max.Z * a.Z);
        return Vector3.Dot(tool.Centre, a) - front;
    }
}
