using System.Diagnostics;
using Keen.VRage.Library.Mathematics;

namespace SE2WelderGrinderCores;

/// <summary>How much room a sweep keeps round the ship's hull.</summary>
internal enum Room
{
    /// <summary>A metre to spare all round: the normal way to fly.</summary>
    Roomy,
    /// <summary>A hand's width: through gaps, slowly.</summary>
    Snug,
    /// <summary>The bare hull, a little smaller than the ship: only for the first or last few metres, beside its
    /// dock or where it already rests against something.</summary>
    Bare,
}

/// <summary>How far the ship's box, kept turned the way it will fly, can move from <paramref name="from"/> along the
/// unit vector <paramref name="dir"/> before it touches something; <paramref name="length"/> if nothing is in the way,
/// 0 if it is in something already.</summary>
internal delegate double HullSweep(Vector3D from, Vector3D dir, double length, Room room);

/// <summary>One straight stretch of a way: where it ends and how much room it has.</summary>
internal readonly record struct Leg(Vector3D To, Room Room);

/// <summary>
/// A way for the ship, kept turned one way, from where it is to a point, among things of any shape: an A* search over
/// points a few metres apart along the ship's own axes, where each step is tried with a real sweep of the ship's box only
/// when the search gets to it; then straightened. Before searching outward it looks round the destination for a moment
/// from the other end, so a destination that is shut in is known at once instead of after a long search. Pure maths: the
/// sweeps are handed in. It works a slice at a time (<see cref="Run"/>), so a long search never holds up the game.
/// </summary>
internal sealed class PathSearch
{
    public enum Outcome { Searching, Found, Failed }

    private const double Weight = 1.5;          // greedier than A*: a little longer ways, far fewer looks
    private const double BareLength = 8;         // m: the longest stretch flown with the bare hull
    private const double SnugCost = 2.5, BareCost = 4;
    private const int TriesPerPoint = 3;         // a point with no way in after this many is taken as solid
    private const int PocketPoints = 200;        // the look round the destination from its end

    private static readonly (int I, int J, int K, double Length)[] Steps = MakeSteps();

    private readonly Vector3D _start, _goal;
    private readonly Vector3D _x, _y, _z;
    private readonly double _step, _bound;
    private readonly int _maxPoints;
    private readonly HullSweep _sweep;
    private readonly Func<Vector3D, bool>? _stopAt;
    private readonly bool _lookRoundGoal;

    private readonly List<Point> _points = new();
    private readonly Dictionary<long, int> _index = new();
    private readonly PriorityQueue<Entry, double> _open = new();
    private int _closed, _phase;
    private double _nearest = double.MaxValue;
    private List<Leg>? _raw;
    private int _smoothAt;
    private PathSearch? _pocket;

    public Outcome State { get; private set; } = Outcome.Searching;
    /// <summary>The way, start not included: to the goal, or to the first place <c>stopAt</c> liked.</summary>
    public List<Leg> Legs { get; } = new();
    /// <summary>The way ends at the goal (not at a place <c>stopAt</c> liked on the way).</summary>
    public bool ReachesGoal { get; private set; }
    /// <summary>Why it failed.</summary>
    public string? Why { get; private set; }
    /// <summary>It failed because there is no room to move at all where it is: not the goal's fault.</summary>
    public bool BoxedIn { get; private set; }
    /// <summary>It failed having tried every place it could get to (not for want of time).</summary>
    public bool Exhausted { get; private set; }
    public int Sweeps { get; private set; }
    public double Milliseconds { get; private set; }
    public int PointsTried => _closed + (_pocket?.PointsTried ?? 0);

    /// <param name="x">The ship's own axes (unit, at right angles): the lattice is laid along them.</param>
    /// <param name="step">Metres between lattice points.</param>
    /// <param name="maxPoints">The most points it may reach before it says there is no way.</param>
    /// <param name="stopAt">A place worth stopping at on the way (to turn round, say): the way ends at the first one it gets to.</param>
    public PathSearch(Vector3D start, Vector3D goal, Vector3D x, Vector3D y, Vector3D z, double step, HullSweep sweep,
                      int maxPoints = 5000, Func<Vector3D, bool>? stopAt = null)
        : this(start, goal, x, y, z, step, sweep, maxPoints, stopAt, stopAt == null)
    {
    }

    private PathSearch(Vector3D start, Vector3D goal, Vector3D x, Vector3D y, Vector3D z, double step, HullSweep sweep,
                       int maxPoints, Func<Vector3D, bool>? stopAt, bool lookRoundGoal)
    {
        _start = start;
        _goal = goal;
        _x = x;
        _y = y;
        _z = z;
        _step = step;
        _sweep = sweep;
        _maxPoints = maxPoints;
        _stopAt = stopAt;
        _lookRoundGoal = lookRoundGoal;
        _bound = Vector3D.Distance(start, goal) * 1.5 + 150;   // no wandering further than this (sum of distances to both ends)
    }

    /// <summary>Goes on with the search for up to <paramref name="milliseconds"/>.</summary>
    public void Run(double milliseconds)
    {
        long started = Stopwatch.GetTimestamp();
        long until = started + (long)(milliseconds / 1000 * Stopwatch.Frequency);
        try
        {
            while (State == Outcome.Searching && Stopwatch.GetTimestamp() < until)
                StepOnce();
        }
        finally
        {
            Milliseconds += (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
        }
    }

    private void StepOnce()
    {
        switch (_phase)
        {
            case 0: Straight(); break;
            case 1: Pocket(); break;
            case 2: Expand(); break;
            default: Smooth(); break;
        }
    }

    // ------------------------------------------------------------------ steps

    /// <summary>First the straight line: in the open that is all there is to it.</summary>
    private void Straight()
    {
        double dist = Vector3D.Distance(_start, _goal);
        if (dist < 0.05)
        {
            Legs.Add(new Leg(_goal, Room.Roomy));
            Found(true);
            return;
        }
        if (_stopAt == null && Solid(_goal))
        {
            Fail("there is no room for it where it is going", false, true);
            return;
        }
        // (Looking for a place to stop on the way first: the straight shot would skip it.)
        if (_stopAt == null && Sweep(_start, _goal, Room.Roomy))
        {
            Legs.Add(new Leg(_goal, Room.Roomy));
            Found(true);
            return;
        }
        if (_lookRoundGoal)
        {
            _pocket = new PathSearch(_goal, _start, _x, _y, _z, _step, _sweep, PocketPoints, null, false);
            _pocket._phase = 2;
            _pocket.Begin();
            _phase = 1;
            return;
        }
        Begin();
    }

    private void Begin()
    {
        _points.Add(new Point(0, 0, 0, _start));
        _index[Key(0, 0, 0)] = 0;
        _open.Enqueue(new Entry(0, -1, 0, true, Room.Roomy), Weight * Vector3D.Distance(_start, _goal));
        _phase = 2;
    }

    /// <summary>From the destination back a little way: a way found is the way (turned round); a destination shut in is
    /// known for one.</summary>
    private void Pocket()
    {
        var p = _pocket!;
        p.StepOnce();
        Sweeps += p.Sweeps - _pocketSweeps;
        _pocketSweeps = p.Sweeps;
        if (p.State == Outcome.Searching)
            return;
        if (p.State == Outcome.Found)
        {
            // Its legs run destination -> start: the same points backwards, each stretch with its own room.
            var back = new List<Vector3D> { _goal };
            back.AddRange(p.Legs.Select(l => l.To));
            for (int i = back.Count - 2; i >= 0; i--)
                Legs.Add(new Leg(back[i], p.Legs[i].Room));
            Found(true);
            return;
        }
        if (p.Exhausted)
        {
            Fail(p.BoxedIn ? "the place it is going is shut in" : "the place it is going is closed off", false, true);
            return;
        }
        Begin();   // nothing settled near the destination: search from this end
    }

    private int _pocketSweeps;

    private void Expand()
    {
        if (Sweeps > _maxPoints * 12)
        {
            Fail($"no way through found ({Sweeps} looks)", false, false);
            return;
        }
        if (!_open.TryDequeue(out var e, out _))
        {
            Fail(_closed <= 1 ? "no room to move from where it is" : "it is closed off from there", _closed <= 1, true);
            return;
        }
        var p = _points[e.Point];
        if (p.Closed)
            return;
        if (!e.Checked)
        {
            // Lazy: the step is only tried now that it is the best one going.
            var from = _points[e.Parent];
            if (!TryStep(from.Position, p.Position, e.Parent == 0, false, out Room room))
            {
                if (++p.Refused >= TriesPerPoint || (!p.Tested && (p.Tested = true) && Solid(p.Position)))
                    p.Closed = true;   // solid, or as good as: don't keep trying it
                return;
            }
            if (room != Room.Roomy)
            {
                double g = from.G + Vector3D.Distance(from.Position, p.Position) * (room == Room.Snug ? SnugCost : BareCost);
                _open.Enqueue(e with { G = g, Checked = true, Room = room }, g + Weight * Vector3D.Distance(p.Position, _goal));
                return;
            }
        }
        p.Closed = true;
        p.Parent = e.Parent;
        p.G = e.G;
        p.Room = e.Room;
        if (++_closed > _maxPoints)
        {
            Fail($"no way through found ({_maxPoints} places tried)", false, false);
            return;
        }

        if (_stopAt != null && e.Point != 0 && _stopAt(p.Position))
        {
            _raw = Trace(e.Point, null);
            _phase = 3;
            return;
        }
        // Close enough, or the nearest yet: is the goal in sight from here?
        double h = Vector3D.Distance(p.Position, _goal);
        if ((_stopAt == null || e.Point != 0) && (h <= _step * 1.8 || (h < _nearest - _step && h < 80)))
        {
            if (TryStep(p.Position, _goal, e.Point == 0, true, out Room last))
            {
                _raw = Trace(e.Point, last);
                ReachesGoal = true;
                _phase = 3;
                return;
            }
        }
        _nearest = Math.Min(_nearest, h);

        foreach (var s in Steps)
        {
            int i = p.I + s.I, j = p.J + s.J, k = p.K + s.K;
            long key = Key(i, j, k);
            if (!_index.TryGetValue(key, out int n))
            {
                Vector3D at = _start + (_x * i + _y * j + _z * k) * _step;
                if (Vector3D.Distance(at, _start) + Vector3D.Distance(at, _goal) > _bound)
                    continue;
                n = _points.Count;
                _points.Add(new Point(i, j, k, at));
                _index[key] = n;
            }
            var q = _points[n];
            if (q.Closed)
                continue;
            double g = p.G + s.Length * _step;
            if (g >= q.Queued + _step)
                continue;   // as good a way to it is waiting already
            q.Queued = Math.Min(q.Queued, g);
            _open.Enqueue(new Entry(n, e.Point, g, false, Room.Roomy), g + Weight * Vector3D.Distance(q.Position, _goal));
        }
    }

    /// <summary>The points from the start to point <paramref name="end"/>, then the goal if it got there.</summary>
    private List<Leg> Trace(int end, Room? goal)
    {
        var back = new List<Leg>();
        if (goal is Room last)
            back.Add(new Leg(_goal, last));
        for (int n = end; n > 0; n = _points[n].Parent)
            back.Add(new Leg(_points[n].Position, _points[n].Room));
        back.Reverse();
        return back;
    }

    /// <summary>Cuts corners where the straight way is roomy, a few looks at a time.</summary>
    private void Smooth()
    {
        var raw = _raw!;
        if (_smoothAt >= raw.Count)
        {
            Found(ReachesGoal);
            return;
        }
        Vector3D from = _smoothAt == 0 ? _start : raw[_smoothAt - 1].To;
        int last = raw.Count - 1;
        int take = _smoothAt;   // the next point as found, already known good
        foreach (int j in new[] { last, _smoothAt + 16, _smoothAt + 8, _smoothAt + 4, _smoothAt + 2, _smoothAt + 1 }.Where(j => j > _smoothAt && j <= last).Distinct())
        {
            if (Sweep(from, raw[j].To, Room.Roomy))
            {
                take = j;
                break;
            }
        }
        Legs.Add(take == _smoothAt ? raw[take] : raw[take] with { Room = Room.Roomy });
        _smoothAt = take + 1;
    }

    private void Found(bool reachesGoal)
    {
        ReachesGoal = reachesGoal;
        State = Outcome.Found;
    }

    private void Fail(string why, bool boxedIn, bool exhausted)
    {
        Why = why;
        BoxedIn = boxedIn;
        Exhausted = exhausted;
        State = Outcome.Failed;
    }

    // ------------------------------------------------------------------ sweeps

    /// <summary>Can it go from <paramref name="a"/> to <paramref name="b"/>, and with how much room?</summary>
    private bool TryStep(Vector3D a, Vector3D b, bool fromStart, bool toGoal, out Room room)
    {
        room = Room.Roomy;
        if (Sweep(a, b, Room.Roomy))
            return true;
        room = Room.Snug;
        if (Sweep(a, b, Room.Snug))
            return true;
        room = Room.Bare;
        return (fromStart || toGoal) && Vector3D.Distance(a, b) <= BareLength && Sweep(a, b, Room.Bare);
    }

    /// <summary>The ship can't be at <paramref name="p"/> at all, not even with the bare hull.</summary>
    private bool Solid(Vector3D p)
    {
        Sweeps++;
        return _sweep(p, _x, 0.05, Room.Bare) < 0.04;
    }

    private bool Sweep(Vector3D a, Vector3D b, Room room)
    {
        Vector3D d = b - a;
        double len = d.Length();
        if (len < 0.01)
            return true;
        Sweeps++;
        return _sweep(a, d / len, len, room) >= len - 0.01;
    }

    private static long Key(int i, int j, int k) => ((long)(i & 0x1FFFFF) << 42) | ((long)(j & 0x1FFFFF) << 21) | (uint)(k & 0x1FFFFF);

    private static (int, int, int, double)[] MakeSteps()
    {
        var list = new List<(int, int, int, double)>();
        for (int i = -1; i <= 1; i++)
            for (int j = -1; j <= 1; j++)
                for (int k = -1; k <= 1; k++)
                    if (i != 0 || j != 0 || k != 0)
                        list.Add((i, j, k, Math.Sqrt(i * i + j * j + k * k)));
        return list.ToArray();
    }

    private sealed class Point
    {
        public readonly int I, J, K;
        public readonly Vector3D Position;
        public bool Closed, Tested;
        public int Parent = -1, Refused;
        public double G, Queued = double.MaxValue;
        public Room Room;

        public Point(int i, int j, int k, Vector3D position)
        {
            I = i;
            J = j;
            K = k;
            Position = position;
        }
    }

    /// <param name="Checked">The step from the parent has been swept already (and <paramref name="G"/> is its real cost).</param>
    private readonly record struct Entry(int Point, int Parent, double G, bool Checked, Room Room);
}
