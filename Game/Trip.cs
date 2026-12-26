using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2WelderGrinderCores.Game;

/// <summary>
/// Gets a drone from where it is to a point among ships, stations and rock of any shape. It works out the whole way
/// before it moves, with <see cref="PathSearch"/>, its box kept turned one way along each part so the way found is the
/// way it flies. If it is to arrive turned some way it turns where there is room: where it is, or else at the first
/// place on the way with room (the way there worked out at the attitude it has, the rest at the one it turns to). A way
/// that can't be found is found out before it has moved or turned at all. It then flies it leg by leg, looking ahead;
/// something in the way that wasn't there: it stops, waits a moment and works out another way from where it is.
/// Server scene thread only.
/// </summary>
internal sealed class Trip
{
    public enum Result { Going, Arrived, Failed }

    private enum Stage { Plan, TurnFirst, FlyFirst, TurnMiddle, FlyRest, TurnAtEnd, There, Failed }

    private const double Step = 3;                 // m between the points the search tries
    private const double SearchMs = 2.5;           // per tick, per drone
    private const double SearchCapMs = 900;        // all the searching of one trip, on the game's thread
    private const double SnugSpeed = 2.5, BareSpeed = 1;
    private const double RoomySlack = 0.8;         // m off its line before it slows (a metre of room is kept)
    private const double LookSeconds = 0.2;
    private const double WaitSeconds = 2.5;        // held up: this long (a bit more for higher numbers), then another way
    private const int MaxPlans = 5;

    private readonly ShipProbe _probe;
    private readonly int _number;
    private readonly Attitude? _arrive;
    private readonly double _cruise;

    private Stage _stage = Stage.Plan;
    private Vector3D _holdAt;
    private Attitude _holdAttitude;

    // Working out the way.
    private bool _planning;
    private PathSearch? _first, _rest;
    private Quaternion _turned;                    // the ship turned as it is to arrive
    private bool _turnFirst;                       // room to turn where it is
    private Vector3D _turnAt;
    private List<Leg>? _firstLegs, _restLegs;
    private int _plans;
    private double _searchMs;

    // Flying a part.
    private List<Leg>? _legs;
    private Attitude _legAttitude;
    private int _leg;
    private Vector3D _legFrom;
    private double _nextLook, _blockedSince = -1;
    private double _off, _want;                    // for the log: metres off the line, speed asked for

    public Vector3D Goal { get; }
    /// <summary>What it is doing, for the status line ("" when just flying).</summary>
    public string Note { get; private set; } = "";
    /// <summary>Why it failed.</summary>
    public string? Why { get; private set; }
    /// <summary>It failed because it can't move at all where it is: not the destination's fault.</summary>
    public bool BoxedIn { get; private set; }
    public double DistanceLeft { get; private set; }
    /// <summary>Where it is heading now and how far, for other drones.</summary>
    public (Vector3D Dir, double Length) Lane { get; private set; }
    public string Debug => _stage switch
    {
        Stage.Plan => $"working out the way: {(_first?.PointsTried ?? 0) + (_rest?.PointsTried ?? 0)} places, try {_plans}",
        Stage.FlyFirst or Stage.FlyRest when _legs != null => $"{_stage} leg {_leg + 1}/{_legs.Count} ({_legs[_leg].Room}), {_off:0.0} m off the line, asks {_want:0.0} m/s, try {_plans}",
        _ => _stage.ToString(),
    };

    /// <param name="arrive">How it should be turned at the end.</param>
    public Trip(ShipProbe probe, int number, Vector3D goal, Attitude? arrive, double cruise)
    {
        _probe = probe;
        _number = number;
        Goal = goal;
        _arrive = arrive;
        _cruise = cruise;
    }

    public FlightCommand Fly(in ShipState ship, double now, out Result result)
    {
        result = Result.Going;
        switch (_stage)
        {
            case Stage.Plan:
                return Plan(ship, ref result);
            case Stage.TurnFirst:
            case Stage.TurnMiddle:
            case Stage.TurnAtEnd:
                return Turn(ship, ref result);
            case Stage.FlyFirst:
            case Stage.FlyRest:
                return Follow(ship, now, ref result);
            case Stage.There:
                result = Result.Arrived;
                return FlightController.FlyLine(ship, _holdAt, ship.NoseWorld, 0, 1, _holdAttitude);
            default:
                result = Result.Failed;
                return FlightController.FlyLine(ship, _holdAt, ship.NoseWorld, 0, 1, _holdAttitude);
        }
    }

    // ------------------------------------------------------------------ working out the way

    private FlightCommand Plan(in ShipState ship, ref Result result)
    {
        if (!_planning)
        {
            if (++_plans > MaxPlans || _searchMs > SearchCapMs)
            {
                _holdAt = ship.Position;
                _holdAttitude = ship.Attitude;
                return Fail(ship, _plans > MaxPlans ? "something kept getting in the way" : "it took too long working out a way", false, ref result);
            }
            _planning = true;
            _holdAt = ship.Position;
            _holdAttitude = ship.Attitude;
            _first = _rest = null;
            _firstLegs = _restLegs = null;
            bool turn = _arrive is { } want && Angle(ship.Attitude, want) > 5;
            _turned = turn ? Turns.Turned(ship.Orientation, ship.Attitude, _arrive!.Value) : ship.Orientation;
            _turnFirst = turn && _probe.RoomToTurn(ship.Position);
            if (!turn || _turnFirst)
                _rest = Search(_holdAt, _turned, null);                            // turned as it arrives, from here
            else
                _first = Search(_holdAt, ship.Orientation, _probe.RoomToTurn);     // as it is, to a place it can turn
        }
        var hold = FlightController.FlyLine(ship, _holdAt, ship.NoseWorld, 0, 1, _holdAttitude);
        Note = "working out the way";

        if (_first != null && _firstLegs == null)
        {
            if (!Run(_first))
                return hold;
            if (_first.State == PathSearch.Outcome.Failed)
                return Failed(ship, _first, ref result);
            _firstLegs = _first.Legs;
            if (_first.ReachesGoal)
                return Go(ship);                                      // no room to turn on the way: it turns at the end if it can
            _turnAt = _firstLegs[^1].To;
            _rest = Search(_turnAt, _turned, null);
        }
        if (_rest != null && _restLegs == null)
        {
            if (!Run(_rest))
                return hold;
            if (_rest.State == PathSearch.Outcome.Failed)
                return Failed(ship, _rest, ref result);
            _restLegs = _rest.Legs;
        }
        return Go(ship);
    }

    private PathSearch Search(Vector3D from, Quaternion o, Func<Vector3D, bool>? stopAt)
    {
        Vector3D x = (Vector3D)Vector3.Transform(new Vector3(1, 0, 0), o);
        Vector3D y = (Vector3D)Vector3.Transform(new Vector3(0, 1, 0), o);
        Vector3D z = (Vector3D)Vector3.Transform(new Vector3(0, 0, 1), o);
        return new PathSearch(from, Goal, x, y, z, Step, (f, d, l, r) => _probe.PathSweep(o, f, d, l, r), stopAt: stopAt);
    }

    /// <returns>Done (found or failed).</returns>
    private bool Run(PathSearch s)
    {
        double before = s.Milliseconds;
        s.Run(SearchMs);
        _searchMs += s.Milliseconds - before;
        return s.State != PathSearch.Outcome.Searching;
    }

    /// <summary>The whole way is known: off it goes.</summary>
    private FlightCommand Go(in ShipState ship)
    {
        _planning = false;
        static string Describe(List<Leg>? legs, Vector3D from) => legs == null ? "" :
            $"{legs.Count} leg(s), {Length(legs, from):0} m{(legs.Any(l => l.Room != Room.Roomy) ? $" ({legs.Count(l => l.Room != Room.Roomy)} tight)" : "")}";
        Log.Write($"Drone {_number}: way worked out over {Vector3D.Distance(_holdAt, Goal):0} m: " +
                  (_firstLegs != null && _restLegs != null ? $"{Describe(_firstLegs, _holdAt)} to a place it can turn, then {Describe(_restLegs, _turnAt)}"
                   : _firstLegs != null ? $"{Describe(_firstLegs, _holdAt)} (no room to turn on the way)"
                   : $"{(_turnFirst ? "turning first, then " : "")}{Describe(_restLegs, _holdAt)}") +
                  $"; {(_first?.PointsTried ?? 0) + (_rest?.PointsTried ?? 0)} places, {(_first?.Sweeps ?? 0) + (_rest?.Sweeps ?? 0)} looks, {(_first?.Milliseconds ?? 0) + (_rest?.Milliseconds ?? 0):0} ms.");
        var hold = FlightController.FlyLine(ship, _holdAt, ship.NoseWorld, 0, 1, _holdAttitude);
        if (_firstLegs != null)
            StartLegs(Stage.FlyFirst, _firstLegs, _holdAttitude, _holdAt);
        else if (_turnFirst)
            StartTurn(Stage.TurnFirst, _holdAt);
        else
            StartLegs(Stage.FlyRest, _restLegs!, _holdAttitude, _holdAt);
        return hold;
    }

    private FlightCommand Failed(in ShipState ship, PathSearch s, ref Result result)
    {
        bool fromTurn = s == _rest && _first != null;
        Log.Write($"Drone {_number}: no way over {Vector3D.Distance(_holdAt, Goal):0} m{(fromTurn ? " from the place it would turn" : "")}: {s.Why} ({s.PointsTried} places, {s.Sweeps} looks, {s.Milliseconds:0} ms).");
        // Boxed in only counts where it is now (not at a place it would have turned).
        return Fail(ship, s.Why ?? "no way found", s.BoxedIn && !fromTurn, ref result);
    }

    private FlightCommand Fail(in ShipState ship, string why, bool boxedIn, ref Result result)
    {
        Why = why;
        BoxedIn = boxedIn;
        _planning = false;
        _stage = Stage.Failed;
        result = Result.Failed;
        return FlightController.FlyLine(ship, _holdAt, ship.NoseWorld, 0, 1, _holdAttitude);
    }

    // ------------------------------------------------------------------ turning

    private void StartTurn(Stage stage, Vector3D at)
    {
        Lane = default;   // turning on the spot: no lane for others to keep out of
        _stage = stage;
        _holdAt = at;
        _holdAttitude = _arrive!.Value;
    }

    private FlightCommand Turn(in ShipState ship, ref Result result)
    {
        Note = "turning";
        var cmd = FlightController.FlyLine(ship, _holdAt, ship.NoseWorld, 0, 1, _holdAttitude);
        if (cmd.AlignmentDeg < 2 && ship.Velocity.Length() < 0.3)
        {
            if (_stage == Stage.TurnAtEnd)
            {
                _stage = Stage.There;
                result = Result.Arrived;
            }
            else
                StartLegs(Stage.FlyRest, _restLegs!, _holdAttitude, _holdAt);
        }
        return cmd;
    }

    // ------------------------------------------------------------------ flying

    private void StartLegs(Stage stage, List<Leg> legs, Attitude attitude, Vector3D from)
    {
        _stage = stage;
        _legs = legs;
        _legAttitude = attitude;
        _leg = 0;
        _legFrom = from;
        _nextLook = 0;
        _blockedSince = -1;
    }

    private FlightCommand Follow(in ShipState ship, double now, ref Result result)
    {
        var legs = _legs!;
        var leg = legs[_leg];
        bool last = _leg == legs.Count - 1;
        Vector3D line = leg.To - _legFrom;
        double len = line.Length();
        Vector3D dir = len > 0.01 ? line / len : ship.NoseWorld;
        double speed = leg.Room switch { Room.Roomy => _cruise, Room.Snug => SnugSpeed, _ => BareSpeed };
        var cmd = FlightController.FlyLine(ship, _legFrom, dir, len, speed, _legAttitude, leg.Room == Room.Roomy ? RoomySlack : 0.5);
        double left = len - Vector3D.Dot(ship.Position - _legFrom, dir);
        _off = (ship.Position - _legFrom - dir * (len - left)).Length();
        _want = cmd.Want;
        DistanceLeft = Math.Max(0, left) + Length(legs.Skip(_leg + 1).ToList(), leg.To)
                       + (_stage == Stage.FlyFirst && _restLegs != null ? Length(_restLegs, _turnAt) : 0);
        Lane = (dir, Math.Clamp(left, 0, 60));

        if (now >= _nextLook && left > 0.3 && cmd.AlignmentDeg < 10)
        {
            _nextLook = now + LookSeconds;
            double v = ship.Velocity.Length();
            double need = Math.Min(left, Navigator.StopLength(ship) + 2);
            if (!Clear(ship, dir, need, leg.Room))
            {
                if (_blockedSince < 0)
                {
                    _blockedSince = now;
                    _holdAt = ship.Position + (Vector3D)ship.Velocity * Math.Min(1, v / 4);
                }
            }
            else
                _blockedSince = -1;
        }
        if (_blockedSince >= 0)
        {
            Note = "something in the way, waiting";
            if (now - _blockedSince > WaitSeconds + _number % 4 * 0.7)
            {
                Log.Write($"Drone {_number}: something in the way {DistanceLeft:0} m short of where it is going: working out another way.");
                Lane = default;
                _stage = Stage.Plan;
                _planning = false;
            }
            return FlightController.FlyLine(ship, _holdAt, dir, 0, 1, _legAttitude);
        }

        Note = leg.Room == Room.Roomy ? "" : "through a tight spot, slowly";
        if (!last)
        {
            if (left < 0.75)
            {
                _legFrom = leg.To;
                _leg++;
                _nextLook = 0;
            }
            return cmd;
        }
        if (left < 0.4 && cmd.Speed < 0.3)
        {
            _plans = Math.Min(_plans, 1);   // got somewhere: hold-ups later on start the count again
            if (_stage == Stage.FlyFirst && _restLegs != null)
                StartTurn(Stage.TurnMiddle, ship.Position);
            else if (_arrive is { } want && Angle(ship.Attitude, want) > 5 && _probe.RoomToTurn(ship.Position))
                StartTurn(Stage.TurnAtEnd, ship.Position);   // still to turn, and there is room here
            else
            {
                Lane = default;
                _stage = Stage.There;
                _holdAt = ship.Position;
                _holdAttitude = _legAttitude;
                result = Result.Arrived;
            }
        }
        return cmd;
    }

    /// <summary>Room ahead for <paramref name="need"/> m. Just off the line, the box with room round it can already touch
    /// what the leg goes past; then the next smaller box decides.</summary>
    private bool Clear(in ShipState ship, Vector3D dir, double need, Room room)
    {
        double clear = _probe.PathSweep(ship.Orientation, ship.Position, dir, need, room);
        if (clear >= need - 0.05)
            return true;
        if (clear < 0.05 && room != Room.Bare)
            return _probe.PathSweep(ship.Orientation, ship.Position, dir, need, room + 1) >= need - 0.05;
        return room == Room.Bare && clear < 0.05;   // starts against something on a bare leg: it was planned that way
    }

    private static double Length(List<Leg> legs, Vector3D from)
    {
        double total = 0;
        foreach (var l in legs)
        {
            total += Vector3D.Distance(from, l.To);
            from = l.To;
        }
        return total;
    }

    private static double Angle(Attitude a, Attitude b)
    {
        double n = Math.Clamp(Vector3D.Dot(a.Nose, b.Nose), -1, 1), u = Math.Clamp(Vector3D.Dot(a.Up, b.Up), -1, 1);
        return Math.Max(Math.Acos(n), Math.Acos(u)) * 180 / Math.PI;
    }
}
