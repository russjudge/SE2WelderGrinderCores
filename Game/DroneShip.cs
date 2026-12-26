using Keen.Game2.Simulation.GameSystems.BlockPlacement;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Production.ItemConverters;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.Items;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2WelderGrinderCores.Game;

/// <summary>A place and the way the ship is turned there.</summary>
internal readonly record struct Pose(Vector3D Position, Attitude Attitude);

/// <summary>
/// One welder or grinder drone at work, from its core being switched on until it is switched off again (and home).
/// Flies the ship through <see cref="ShipControl"/>, works its tools, connector and cargo through <see cref="WorkGear"/>,
/// finds its work with <see cref="WorkFinder"/> and where to hold still for each block with <see cref="WorkPlanner"/>.
/// Server scene thread only.
/// </summary>
internal sealed class DroneShip : IDrone
{
    private const double CruiseSpeed = 30, ApproachSpeed = 2.5, LeaveSpeed = 2.5, DockSpeed = 0.5, HoldSpeed = 0.6;
    private const double ScanSeconds = 4;
    private const double WeldStall = 10, GrindStall = 14;
    private const double FuelReturn = 15, FuelToLeave = 25, FullPercent = 90;
    private const double HopDistance = 8;
    /// <summary>At the dock: it leaves only once no parts have come aboard for this long (more may be on the way).</summary>
    private const double LoadSettleSeconds = 3;
    /// <summary>Not docked, but within this of its place on the dock's way out and turned that way: it docks straight away.</summary>
    private const double CorridorWidth = 3;
    /// <summary>Its core off or unpowered for this long before it takes it as switched off.</summary>
    private const double CoreDownSeconds = 2.5;
    /// <summary>Working: no progress for this long and it moves a little closer, up to <see cref="MaxCreep"/> in all.</summary>
    private const double CreepAfter = 1.5, CreepStep = 0.4, MaxCreep = 3, CreepMargin = 0.05;
    /// <summary>A grinder grinds its way in: it may go this far past where it first stopped, while blocks keep going.</summary>
    private const double MaxGrindCreep = 8;
    /// <summary>Approaching: no nearer for this long, close to where it means to stop, and it works from where it is.</summary>
    private const double ApproachStall = 5;
    /// <summary>Loading: the dock's assemblers have sent nothing for this long since it asked: it stops waiting for them.</summary>
    private const double FactoryStallSeconds = 60;
    /// <summary>Loading: the longest it waits at the dock for parts being made while it could go out with some.</summary>
    private const double MaxLoadWait = 600;
    /// <summary>Boxed in where it is: back along the way it came, to at most this many earlier places, looking again from each.</summary>
    private const int MaxRetraces = 12;
    /// <summary>The longest straight step back it trusts (it keeps a place every 2.5 m of the way it flies).</summary>
    private const double MaxRetraceLeg = 6;
    private const int DockTries = 3, PlanBudget = 6, MaxBuildChecks = 150;
    private const int MaxWayFails = 3;     // sides of one block it found no way to before it moves on

    private readonly Session _server;
    private readonly Drone _drone;
    private readonly ShipProbe _probe;
    private readonly ShipControl _control;
    private readonly WorkGear _gear;
    private Trip? _trip;              // the way it is flying now (to a block, or home)
    private readonly Vector3 _middle;
    private ToolShape _tool;

    private DronePhase _phase = DronePhase.Home;
    private double _phaseStart, _nextSlow, _nextScan, _nextLog, _nextCargo, _nextGuard, _nextLoad, _toolsDownSince;
    private DronePhase _loggedPhase = DronePhase.Off;
    private bool _wasDocked, _pulling, _ended, _coreOff, _goHome, _finishing, _damaged, _outOfParts;
    private string _reason = "";
    private double _cargo, _speed;
    private Vector3D _position, _here;
    private DateTime _phaseSince = DateTime.UtcNow;

    // Home: the dock (in its own frame, it may be a ship) or where it started.
    private Entity? _dock;
    private Vector3D _dockPosition, _dockNose, _dockUp, _dockOut;
    private Pose _start;
    private double _backOff = 8;
    private bool _backOffKnown;
    private int _dockStep, _dockTries;
    private double _stepStart;
    private readonly HashSet<Entity> _ownGrids = new();

    // Work.
    private List<Job> _jobs = new();
    private double _jobsAt = double.MinValue;
    private Job? _job;
    private List<Vector3D> _ways = new();
    private bool _planning;
    private WorkPose? _pose;          // where it is going to work next
    private WorkPose? _at;            // where it is holding now (it backs out from here)
    private Vector3D _lineFrom;
    private double _best, _progressAt;
    // Blocks it couldn't do, in the order it gave up on them. A block given up on this round waits until everything
    // else is done; then it is tried again, first one first. A round in which nothing got done ends the cycling: it
    // goes home and waits for new work.
    private readonly Dictionary<(Entity, int, Vector3I), Skip> _skipped = new();
    private long _skipOrder;
    private int _round, _wayFails;
    private bool _workedThisRound;
    private readonly List<(Vector3D Gate, Vector3D From, string Why)> _noWay = new();   // where no way was found, from where
    private readonly Dictionary<ItemDefinition, double> _making = new();   // what it had the dock make, until when

    // Grinder: what it takes apart and what it must not touch.
    private readonly HashSet<Entity> _targets = new();
    private readonly HashSet<Entity> _bystanders = new();
    private readonly HashSet<Entity> _known = new();   // every grid there was when it started, and every one seen since outside the target
    private Entity? _targetFor;
    private BoundingBoxD _targetBox;
    private Vector3D _targetPosition;

    public int Number => _drone.Number;
    public Entity Entity => _drone.Entity;
    public CubeGridComponent Grid => _drone.Grid;
    public string Name { get; private set; }
    public ScoutTrack Track { get; private set; }
    public IReadOnlyCollection<Entity> Grids => _probe.Own;
    /// <summary>Away from home (or leaving, or coming back).</summary>
    public bool Flying => _phase is DronePhase.Undocking or DronePhase.Travelling or DronePhase.Approaching or DronePhase.Working
        or DronePhase.Leaving or DronePhase.Returning or DronePhase.Docking;
    public bool Ended => _ended;
    public DronePhase Phase => _phase;
    public string Headline { get; private set; } = "Starting";
    public string Detail { get; private set; } = "";
    public string? Problem { get; private set; }
    public IReadOnlySet<Entity> Targets => _targets;
    private CoreKind Kind => _drone.Kind;
    private string Tag => $"{(Kind == CoreKind.Welder ? "Welder" : "Grinder")} drone {Number} \"{Name}\"";
    private bool Docked => _gear.Holding != null;

    private DroneShip(Session server, Drone drone, ShipProbe probe, WorkGear gear, ToolShape tool, Vector3 middle)
    {
        _server = server;
        _drone = drone;
        _probe = probe;
        _gear = gear;
        _tool = tool;
        _middle = middle;
        Name = drone.Grid.DisplayName.ToString();
        _control = new ShipControl(drone.Entity, drone.Grid, () => Tag);
    }

    /// <summary>Puts a ship to work, or says why it can't.</summary>
    public static DroneShip? Launch(Session server, Drone drone, IReadOnlyCollection<IDrone> others, double now, out string? why, DroneSave? resume = null)
    {
        string tag = $"{drone.Kind} drone {drone.Number}";
        var gear = new WorkGear(drone.Entity, drone.Grid, drone.Kind, () => tag);
        gear.Read();
        Vector3 middle = ShipControl.Middle(drone.Entity);
        ToolShape? tool = null;
        why = gear.CoreProblem ?? gear.Problem;
        bool read = ShipControl.TryRead(drone.Entity, middle, out var ship);
        if (why == null && !read)
            why = "couldn't read the ship's physics";
        else if (why == null)
        {
            why = ShipControl.MissingThrust(ship);
            if (why == null && (tool = gear.Shape(middle)) == null)
                why = $"couldn't measure where its {(drone.Kind == CoreKind.Welder ? "welder" : "grinder")} reaches";
        }
        if (why != null || tool == null)
            return null;
        var probe = new ShipProbe(server, drone.Entity, drone.Grid, middle);
        try
        {
            var holding = gear.Holding;
            probe.Refresh(others, shipOnly: holding != null);
            why = holding == null && probe.AttachedToStation ? "it is attached to a station, but not by a connector of its own - undock it, or dock it connector to connector"
                : others.Any(o => o.Flying && o.Grids.Any(probe.Own.Contains)) ? "it is attached to a drone that is out" : null;
            if (why != null)
            {
                probe.Dispose();
                return null;
            }
            var d = new DroneShip(server, drone, probe, gear, tool.Value, middle) { _nextSlow = now + 1 + drone.Number % 10 * 0.1 };
            try { d.Begin(holding, now, resume); }
            catch
            {
                d.End("it couldn't start");
                throw;
            }
            return d;
        }
        catch
        {
            probe.Dispose();
            throw;
        }
    }

    private void Begin(ConnectorComponent? holding, double now, DroneSave? resume)
    {
        ShipControl.TryRead(Entity, _middle, out var ship);
        ship.Nose = _tool.Axis;
        _control.Setup();
        _control.BaselineDamage();
        _control.ReadFuel();
        _cargo = _gear.CargoPercent();
        _wasDocked = holding != null;
        foreach (var g in _probe.Own)
            _ownGrids.Add(g);
        _start = new Pose(ship.Position, ship.Attitude);
        string how;
        if (resume != null)
            how = Restore(resume, holding, ship);
        else
        {
            if (holding != null)
                RememberDock(holding, ship);
            how = holding != null ? "docked" : _gear.HasConnector ? "not docked: it works from this spot and comes back to it (dock it before switching it on and it loads and unloads by itself)" : "not docked, and it has no connector";
        }
        Enter(DronePhase.Home, now);
        if (_resumeOut)
        {
            _finishing = true;
            Enter(DronePhase.Returning, now);
        }
        Remember();
        Log.Write($"{Tag} switched on at {Asteroids.Fmt(ship.Position)}, {how}: mass {ship.Mass:0} kg, fuel {_control.FuelPercent:0}%, {_control.Blocks} blocks, " +
                  $"{_gear.Describe()}, cargo {_cargo:0}%. Tool reaches {_tool.Radius:0.0} m round a point {_tool.Centre.Length():0.0} m from the middle, along ({_tool.Axis.X:0.00},{_tool.Axis.Y:0.00},{_tool.Axis.Z:0.00}). " +
                  $"Range {_drone.Range:0} m. Around it: {_probe.Summary}." + Lift(ship));
    }

    /// <summary>For the log: gravity, and how much thrust is left over against it and the other ways.</summary>
    private static string Lift(in ShipState ship)
    {
        double g = ship.Gravity.Length();
        Vector3D up = g > 0.01 ? -(Vector3D)ship.Gravity / g : (Vector3D)Vector3.Transform(new Vector3(0, 1, 0), ship.Orientation);
        Vector3D side = Vector3D.Cross(up, ship.NoseWorld);
        side = side.Length() > 0.1 ? side / side.Length() : (Vector3D)Vector3.Transform(new Vector3(1, 0, 0), ship.Orientation);
        string accel = $"climb {FlightController.PushAccel(ship, up):0.0}, sink {FlightController.PushAccel(ship, -up):0.0}, " +
                       $"ahead {FlightController.PushAccel(ship, ship.NoseWorld):0.0}, back {FlightController.PushAccel(ship, -ship.NoseWorld):0.0}, sideways {FlightController.PushAccel(ship, side):0.0} m/s²";
        return g > 0.01 ? $" Gravity {g:0.00} m/s²; thrust left over: {accel}." : $" No gravity; thrust: {accel}.";
    }

    // ------------------------------------------------------------------ home

    private string Restore(DroneSave s, ConnectorComponent? holding, in ShipState ship)
    {
        if (s.Start is V3 at && s.StartNose is V3 nose && s.StartUp is V3 up)
            _start = new Pose(at.ToD(), new Attitude(nose.ToD(), up.ToD()));
        string dock = "no dock";
        if (s.Dock is { } saved)
        {
            Entity? found = null;
            if (holding?.GetConnectedRoot() is Entity root && root.TryGet<CubeGridComponent>()?.DisplayName.ToString() == saved.Grid.Name)
                found = root;
            found ??= SavedShips.Find(_server, saved.Grid, new HashSet<Entity> { Entity })?.Entity;
            if (found != null)
            {
                _dock = found;
                _dockPosition = saved.Position.ToD();
                _dockNose = saved.Nose.ToD();
                _dockUp = saved.Up.ToD();
                _dockOut = saved.Out.ToD();
                _gear.HomeConnector = holding ?? (s.HomeConnector is V3 c ? _gear.ConnectorAt(c.ToD()) : null);
                dock = $"its dock \"{saved.Grid.Name}\" found";
            }
            else
                dock = $"its dock \"{saved.Grid.Name}\" wasn't found";
        }
        else if (holding != null)
            RememberDock(holding, ship);
        // Out when the world was saved: it comes home first, and goes on from there.
        if (s.Phase is DronePhase.Undocking or DronePhase.Travelling or DronePhase.Approaching or DronePhase.Working or DronePhase.Leaving or DronePhase.Returning or DronePhase.Docking
            && holding == null)
        {
            _goHome = true;
            _reason = s.Kept ? "switched back on away from home" : "picking up after the world was loaded";
            _resumeOut = true;
        }
        return s.Kept ? $"its home kept from when it was last on, {dock}" : $"picked up from the save ({s.Phase}), {dock}";
    }

    private bool _resumeOut;

    private void RememberDock(ConnectorComponent holding, in ShipState ship)
    {
        Entity dock = holding.GetConnectedRoot();
        WorldTransform at = dock.Data.GetWorldTransform();
        Vector3D outward = -(Vector3D)Vector3.Transform(holding.GridSpaceUnitPivot.Forward, ship.Orientation);
        if (holding.ConnectedEntity is Entity theirs)
        {
            Vector3D between = holding.Entity.Data.GetWorldTransform().Position - theirs.Data.GetWorldTransform().Position;
            if (between.Length() > 0.05 && Vector3D.Dot(between, outward) < 0)
                outward = -outward;
        }
        var attitude = ship.Attitude;
        _dock = dock;
        _dockPosition = WorldTransform.TransformInv(ship.Position, at);
        _dockNose = WorldTransform.TransformDirectionInv(attitude.Nose, at);
        _dockUp = WorldTransform.TransformDirectionInv(attitude.Up, at);
        _dockOut = WorldTransform.TransformDirectionInv(outward / outward.Length(), at);
        _gear.HomeConnector = holding;
        Log.Write($"{Tag}: docked to \"{WorkFinder.GridNameOf(dock)}\"; it leaves along ({outward.X:0.00},{outward.Y:0.00},{outward.Z:0.00}).");
    }

    private Pose? DockNow(out Vector3D outward)
    {
        outward = default;
        if (_dock == null)
            return null;
        if (!WorkFinder.Alive(_dock))
        {
            _dock = null;
            return null;
        }
        WorldTransform at = _dock.Data.GetWorldTransform();
        outward = WorldTransform.TransformDirection(_dockOut, at);
        return new Pose(WorldTransform.Transform(_dockPosition, at),
            new Attitude(WorldTransform.TransformDirection(_dockNose, at), WorldTransform.TransformDirection(_dockUp, at)));
    }

    /// <summary>Where it starts from and comes back to: its place on the dock, or where it was switched on.</summary>
    public Vector3D HomePosition => DockNow(out _) is Pose p ? p.Position : _start.Position;

    private Vector3D HomePoint() => DockNow(out var o) is Pose p ? p.Position + o * _backOff : _start.Position;

    private Attitude HomeAttitude() => DockNow(out _) is Pose p ? p.Attitude : _start.Attitude;

    public Entity? Dock => _dock;

    // ------------------------------------------------------------------ the tick

    public void Tick(double now, IReadOnlyCollection<IDrone> drones)
    {
        if (!ShipControl.TryRead(Entity, _middle, out var ship))
        {
            End("ship lost");
            return;
        }
        ship.Nose = _tool.Axis;
        _here = ship.Position;
        _probe.Here = ship.Position;
        Remember();
        if (_backTo == null)
        {
            if (_phase == DronePhase.Leaving && _at is { } leaving)
                Unwind(ship.Position, leaving.Dir);
            else if (_phase is DronePhase.Undocking or DronePhase.Travelling or DronePhase.Approaching or DronePhase.Working or DronePhase.Returning)
                Mark(ship);
        }
        bool docked = Docked;
        var others = drones.Where(d => d != this && d.Flying).ToList();
        if (now >= _nextSlow || docked != _wasDocked)
        {
            _nextSlow = now + 1;
            _wasDocked = docked;
            if (!SlowCheck(now, others))
                return;
            docked = Docked;
            if (!docked)
            {
                _ownGrids.Clear();
                foreach (var g in _probe.Own)
                    _ownGrids.Add(g);
            }
        }
        if (now >= _nextCargo)
        {
            _nextCargo = now + 0.25;
            _cargo = _gear.CargoPercent();
        }
        CheckAway(now);

        _wantUndock = _wantDock = _tools = false;
        var around = new Surroundings(_probe.ShipRadius, _probe.Others, _probe, others.Select(d => d.Track).ToList());
        var cmd = Decide(ship, now, docked, around);
        if (_ended)
            return;

        _gear.SetTools(_tools, now);
        if (_wantUndock)
            _gear.Undock(now);
        if (_wantDock)
            _gear.TryDock(now);
        else if (_pulling)
            _gear.StopDocking();
        _pulling = _wantDock;
        _control.Write(cmd);
        Report(ship, around.ShipRadius);

        if (now >= _nextLog || _phase != _loggedPhase)
        {
            _loggedPhase = _phase;
            _nextLog = now + (Flying ? 5 : 30);
            Log.Write($"{Tag} [{_phase}] {Headline} - {Detail}{(Problem != null ? $" | problem: {Problem}" : "")} | turn err {cmd.AlignmentDeg:0} deg, " +
                      $"tools {(_tools ? "on" : "off")}{(_gear.ToolsWorking ? " working" : "")}, cargo {_cargo:0}%, fuel {_control.FuelPercent:0}%, jobs {_jobs.Count}, put off {_skipped.Count}" +
                      (_trip != null && _phase is DronePhase.Travelling or DronePhase.Returning ? $" | {_trip.Debug}" : ""));
        }
    }

    private bool _wantUndock, _wantDock, _tools, _stockLogged, _produceLogged;
    private double _loadedAt = double.MinValue, _coreDownSince = double.NaN, _askedAt = double.MinValue;
    /// <summary>Welder: blocks it ran out of parts for while out; it does the others it has parts for first.</summary>
    private readonly HashSet<(Entity, int, Vector3I)> _waitParts = new();
    private bool _factoryLogged;

    /// <summary>Once a second: the ship and the core.</summary>
    /// <returns>False if it ended.</returns>
    private bool SlowCheck(double now, List<IDrone> others)
    {
        Name = Grid.DisplayName.ToString();
        _gear.Read();
        if (_gear.Core == PartState.Missing)
        {
            End("its core is gone");
            return false;
        }
        // Off or unpowered for a moment (the power drops for a second as the connector lets go of the dock) isn't
        // switched off: only once it lasts.
        if (_gear.CoreProblem == null || _coreOff)
            _coreDownSince = double.NaN;
        else if (double.IsNaN(_coreDownSince))
            _coreDownSince = now;
        if (_gear.CoreProblem != null && !_coreOff && now - _coreDownSince >= CoreDownSeconds)
        {
            _coreOff = true;
            Log.Write($"{Tag}: {_gear.CoreProblem}.");
            if (!Flying)
            {
                End(null);
                return false;
            }
            GoHome("its core was switched off", true, now);
        }
        else if (_gear.CoreProblem == null && _coreOff && Flying)
            _coreOff = false;   // switched on again on the way home: it goes on working
        if (_gear.Shape(_middle) is { } tool)
            _tool = tool;
        _control.ReadFuel();
        _control.ReadDamage();
        _probe.Refresh(others, shipOnly: Docked);
        if (Flying)
            _control.SetSpeedLimiter(off: true);
        return true;
    }

    /// <summary>Things that send it home from wherever it is.</summary>
    private void CheckAway(double now)
    {
        if (!Flying || _goHome)
            return;
        if (_control.Damage != null && !_damaged)
        {
            _damaged = true;
            GoHome($"it was damaged ({_control.Damage})", true, now);
        }
        else if (!double.IsNaN(_control.FuelPercent) && _control.FuelPercent < FuelReturn)
            GoHome($"fuel low, {_control.FuelPercent:0}%", false, now);
        else if (Kind == CoreKind.Grinder && _cargo >= FullPercent)
            GoHome($"cargo {_cargo:0}% full", false, now);
        else if (_gear.Problem is { } p && now - _toolsDownSince > 5)
            GoHome(p, true, now);
        if (_gear.Problem == null)
            _toolsDownSince = now;
    }

    private FlightCommand Decide(in ShipState ship, double now, bool docked, Surroundings around)
    {
        switch (_phase)
        {
            case DronePhase.Home:
            case DronePhase.Waiting:
                return AtHome(ship, now, docked);
            case DronePhase.Loading:
                return Loading(ship, now, docked);
            case DronePhase.Unloading:
                return Unloading(ship, now, docked);
            case DronePhase.Undocking:
                return Undock(ship, now, docked, around);
            case DronePhase.Travelling:
                return _planning ? Plan(ship, now) : Travel(ship, now, around);
            case DronePhase.Approaching:
                return Approach(ship, now);
            case DronePhase.Working:
                return Work(ship, now);
            case DronePhase.Leaving:
                return Leave(ship, now);
            case DronePhase.Returning:
                return Return(ship, now, around);
            case DronePhase.Docking:
                return DockIn(ship, now, docked);
            default:
                return FlightController.Hold(ship);
        }
    }

    private void Enter(DronePhase phase, double now)
    {
        if (phase != _phase)
        {
            _phaseSince = DateTime.UtcNow;
            _phase = phase;
        }
        _phaseStart = now;
        _trip = null;
        _backTo = null;   // a retrace belongs to the trip it was for
        _nearTarget = false;
        _approachLeft = double.MaxValue;
        _approachLeftAt = now;
        if (phase == DronePhase.Loading)
            _stockLogged = _produceLogged = _tooBigLogged = false;
        if (phase != DronePhase.Waiting)
            Problem = null;
    }

    private void Wait(string problem, double now)
    {
        if (_phase != DronePhase.Waiting)
            Enter(DronePhase.Waiting, now);
        Problem = problem;
    }

    // ------------------------------------------------------------------ at home

    private FlightCommand HoldHome(in ShipState ship, bool docked)
    {
        if (docked || _dock != null)
            return default;   // on the dock (or waiting beside a dock it couldn't take hold of): the dampeners hold it
        double d = Vector3D.Distance(ship.Position, _start.Position);
        if (d < 1.5)
            return FlightController.Hold(ship);
        return FlightController.Fly(ship, _start.Position, ship.Position + _start.Attitude.Nose * 1000, 2, 0.3, 0);
    }

    /// <summary>Where it is if that isn't home (in the player's words), or null at home. With a dock, home is being
    /// docked to it; without one, within a few metres of its spot.</summary>
    private string? AwayFromHome(in ShipState ship, bool docked)
    {
        if (DockNow(out _) is Pose home)
        {
            if (!docked)
                return "not on its dock";
            // (Docked where it docks is home, even if the dock was found again as another entity of that ship.)
            return _gear.Holding?.GetConnectedRoot() is Entity on && on != _dock && Vector3D.Distance(ship.Position, home.Position) > 3
                ? $"docked to \"{WorkFinder.GridNameOf(on)}\", not to its home" : null;
        }
        // (Home is a spot and it is docked: the player docked it there; it stays.)
        return !docked && Vector3D.Distance(ship.Position, _start.Position) > 5 ? $"{Vector3D.Distance(ship.Position, _start.Position):0} m from its home" : null;
    }

    /// <summary>Makes where it is now its home: the dock it is on, else this spot ("Look for work now" while at home).</summary>
    public void HomeHere(double now)
    {
        if (!ShipControl.TryRead(Entity, _middle, out var ship))
            return;
        ship.Nose = _tool.Axis;
        _start = new Pose(ship.Position, ship.Attitude);
        _backOffKnown = false;
        if (_gear.Holding is { } holding)
            RememberDock(holding, ship);
        else
        {
            _dock = null;
            _gear.HomeConnector = null;
            Log.Write($"{Tag}: its home is now where it is, {Asteroids.Fmt(ship.Position)}: not docked, so it works from this spot and comes back to it.");
        }
        if (_phase == DronePhase.Waiting)
            Enter(DronePhase.Home, now);
    }

    private FlightCommand AtHome(in ShipState ship, double now, bool docked)
    {
        var cmd = HoldHome(ship, docked);
        if (_coreOff)
        {
            End(null);
            return cmd;
        }
        if (_damaged)
        {
            Headline = "Home, damaged";
            Wait($"It was damaged out there ({_control.Damage ?? "a block"}): repair it, then switch its core off and on", now);
            return cmd;
        }
        if (AwayFromHome(ship, docked) is { } away)
        {
            if (docked)
            {
                // Docked somewhere else by the player: it doesn't pull itself off.
                Headline = "Away from home";
                Wait($"It is {away}: undock it and it flies home, or press \"Look for work now\" to make this its home", now);
                return cmd;
            }
            // Switched on away from home (or let go of its dock): home first, then on with its last order.
            Log.Write($"{Tag}: {away}: going home first.");
            _goHome = _finishing = _resumeOut = true;
            _reason = "it wasn't at home";
            Enter(DronePhase.Returning, now);
            return cmd;
        }
        if (_drone.HeldHome)
        {
            Headline = "Staying home";
            Detail = Kind == CoreKind.Welder ? "press \"Look for work now\" to send it out" : "told to stop grinding";
            Problem = null;
            if (_phase == DronePhase.Waiting)
                Enter(DronePhase.Home, now);
            return cmd;
        }
        if (_gear.Problem is { } p)
        {
            Headline = "Can't go out";
            Wait(p, now);
            return cmd;
        }
        if (!double.IsNaN(_control.FuelPercent) && _control.FuelPercent < FuelToLeave)
        {
            Headline = "Waiting for fuel";
            Wait($"Fuel {_control.FuelPercent:0}%: it goes out again at {FuelToLeave:0}%", now);
            return cmd;
        }
        if (Kind == CoreKind.Grinder && _cargo >= 2 && docked)
        {
            Enter(DronePhase.Unloading, now);
            return cmd;
        }
        if (now < _nextScan)
            return cmd;
        _nextScan = now + (_phase == DronePhase.Home && Problem == null ? ScanSeconds * 2 : ScanSeconds);
        Scan(ship, now);

        if (Kind == CoreKind.Grinder)
        {
            if (!_drone.Grinding || _drone.Target == null)
            {
                Headline = "Home";
                Detail = _drone.Target == null ? "pick a grid to grind on its Control page" : "press Start grinding to send it";
                Problem = null;
                if (_phase == DronePhase.Waiting)
                    Enter(DronePhase.Home, now);
                return cmd;
            }
            if (_cargo >= FullPercent)
            {
                Headline = "Full";
                Wait(_dock == null ? "Its cargo is full and it has no dock to unload into: empty it by hand" : "Its cargo is full: it unloads once docked", now);
                return cmd;
            }
            if (Pick(ship, needParts: false) == null)
            {
                Headline = "Home";
                Detail = _targets.Count == 0 ? "the target is gone" : "it can't get at what is left of the target - press Start grinding to try again";
                return cmd;
            }
            StartOut(now, docked);
            return cmd;
        }

        var open = Open();
        if (Pick(ship, needParts: false) == null)
        {
            Headline = "Home";
            Detail = open.Count > 0 ? $"{open.Count} projected block(s) can't be built yet (nothing to attach them to)"
                : _skipped.Count > 0 ? $"nothing else to weld; {_skipped.Count} block(s) it couldn't get to - it tries them again after its next job, or press \"Look for work now\""
                : "nothing to repair or build in range";
            Problem = null;
            if (_phase == DronePhase.Waiting)
                Enter(DronePhase.Home, now);
            return cmd;
        }
        if (docked)
        {
            Enter(DronePhase.Loading, now);
            _nextLoad = 0;
            return cmd;
        }
        if (Choose(ship, needParts: true) != null)
        {
            StartOut(now, docked);
            return cmd;
        }
        Headline = "Needs parts";
        Wait($"It has none of the parts for the {open.Count} block(s) to weld ({Shortlist(open)}). Dock it at a base with them, or put them in its cargo", now);
        return cmd;
    }

    private FlightCommand Undock(in ShipState ship, double now, bool docked, Surroundings around)
    {
        Headline = "Undocking";
        if (docked)
        {
            _wantUndock = true;
            Detail = "Letting go of the dock";
            if (now - _phaseStart > 15)
                Stop("the connector won't let go of the dock - is it switched off?", now);
            return default;
        }
        if (DockNow(out Vector3D outward) is not Pose dock)
        {
            NextJob(now);
            return FlightController.Hold(ship);
        }
        if (!_backOffKnown)
        {
            // Straight out, as far as there is room, to where it can turn.
            _backOffKnown = true;
            _phaseStart = now;
            double want = Math.Max(8, around.ShipRadius * 1.5 + 4);
            _backOff = Math.Clamp(_probe.ClearOut(ship.Position, outward, want + 2) - 1, 3, want);
            Log.Write($"{Tag}: backing {_backOff:0.0} m away from the dock before turning (it wants {want:0.0} m).");
        }
        var cmd = FlightController.FlyLine(ship, dock.Position, outward, _backOff, 1.5, dock.Attitude);
        Detail = $"Backing away, {cmd.Distance:0.0} m to go";
        if (cmd.Distance < 0.75 || now - _phaseStart > 30)
            NextJob(now);
        return cmd;
    }

    private void StartOut(double now, bool docked)
    {
        _goHome = _finishing = _outOfParts = false;
        _trail.Clear();
        _retraces = 0;
        _reason = "";
        _control.BaselineDamage();
        if (docked)
        {
            _backOffKnown = false;
            Enter(DronePhase.Undocking, now);
        }
        else
            NextJob(now);
    }

    // ------------------------------------------------------------------ the work list

    private void Scan(in ShipState ship, double now)
    {
        _jobsAt = now;
        var jobs = new List<Job>();
        Vector3D home = HomePosition;
        if (Kind == CoreKind.Welder)
        {
            var grinding = ServerDrones.GrindTargets();
            WorkFinder.Repairs(_server, home, _drone.Range, e => _ownGrids.Contains(e) || _probe.Own.Contains(e) || ServerDrones.IsOut(e) || grinding.Contains(e), jobs);
            if (_drone.Projections)
                WorkFinder.Builds(_server, home, _drone.Range, jobs);
        }
        else
        {
            UpdateTargets();
            WorkFinder.Grinds(_targets, jobs);
        }
        _jobs = jobs;
        // Blocks put off that are gone or done: forget them.
        var still = jobs.Where(j => !WorkFinder.Done(j)).Select(j => j.Key).ToHashSet();
        foreach (var k in _skipped.Keys.Where(k => !still.Contains(k)).ToList())
            _skipped.Remove(k);
    }

    /// <summary>The grinder's target grid and the pieces it breaks into.</summary>
    private void UpdateTargets()
    {
        var target = _drone.Target;
        if (target != _targetFor)
        {
            _targetFor = target;
            _targets.Clear();
            _bystanders.Clear();
            _known.Clear();
            if (target == null)
                return;
            foreach (var (e, _) in ServerDrones.Ships(_server))
                _known.Add(e);
            _targets.Add(target);
            var (c, r) = WorkFinder.Sphere(target);
            _targetBox = new BoundingBoxD(c - new Vector3D(r, r, r), c + new Vector3D(r, r, r));
            // Whatever is attached to it or close to it now is not to be touched, then or later.
            foreach (var g in WorkFinder.Attached(target))
                if (g != target)
                    _bystanders.Add(g);
            foreach (var (e, _) in ServerDrones.Ships(_server))
            {
                if (e == target || _targets.Contains(e))
                    continue;
                var (ec, er) = WorkFinder.Sphere(e);
                if (Vector3D.Distance(ec, c) < r + er + 10)
                    _bystanders.Add(e);
            }
            Log.Write($"{Tag}: grinding \"{WorkFinder.GridNameOf(target)}\"; leaving alone {_bystanders.Count} grid(s) attached to it or near it.");
        }
        if (target == null)
            return;
        _targets.RemoveWhere(e => !WorkFinder.Alive(e) || e.TryGet<CubeGridComponent>() == null);
        // New grids where the target was: pieces it broke into.
        var box = _targetBox;
        foreach (var t in _targets)
        {
            var (tc, tr) = WorkFinder.Sphere(t);
            box = box.Include(new BoundingBoxD(tc - new Vector3D(tr, tr, tr), tc + new Vector3D(tr, tr, tr)));
        }
        foreach (var (e, _) in ServerDrones.Ships(_server))
        {
            if (!_known.Add(e))
                continue;   // there before, or seen already: a ship that comes by later is never taken for a piece
            if (_targets.Contains(e) || _bystanders.Contains(e) || _ownGrids.Contains(e) || _probe.Own.Contains(e) || e == _dock || ServerDrones.IsDrone(e))
                continue;
            var (ec, _) = WorkFinder.Sphere(e);
            if (box.Contains(ec))
            {
                _targets.Add(e);
                Log.Write($"{Tag}: \"{WorkFinder.GridNameOf(e)}\" broke off the target: grinding it too.");
            }
        }
        if (_targets.Count > 0)
        {
            var (pc, _) = WorkFinder.Sphere(_targets.First());
            _targetPosition = pc;
        }
        _targetBox = box;
        if (_targets.Count == 0 && _drone.Grinding)
        {
            Log.Write($"{Tag}: \"{_drone.TargetName}\" is gone: finished grinding.");
            _drone.FinishedGrinding();
            GoHome($"finished: \"{_drone.LastTargetName}\" is ground down", true, _jobsAt);
        }
    }

    private readonly record struct Skip(string Text, long Order, int Round);

    /// <summary>Given up on this round: it waits until everything else is done.</summary>
    private bool PutOff(Job j) => _skipped.TryGetValue(j.Key, out var s) && s.Round >= _round;

    /// <summary>Can't do this block now: on to the others, and back to this one when they are done.</summary>
    private void GiveUp(Job job, string why, double now)
    {
        _skipped[job.Key] = new Skip($"{job.Describe()}: {why}", ++_skipOrder, _round);
        Log.Write($"{Tag}: can't do {job.Describe()} at {Asteroids.Fmt(job.Spot.Centre)}: {why}. It tries again once the rest is done.");
    }

    /// <summary>The jobs still to do that it hasn't put off this round.</summary>
    private List<Job> Open() => _jobs.Where(j => !PutOff(j) && !WorkFinder.Done(j)).ToList();

    /// <summary>Every part the block still needs is aboard, all of it (none needed: creative, or a block only lightly
    /// damaged - the game's welder takes a part only when the block's build passes the point where that part goes in).</summary>
    private bool Supplied(Job j) => Creative || Short(j.Missing).Count == 0;

    /// <summary>What isn't aboard of what a block needs: (item, how many short).</summary>
    private List<(ItemDefinition Item, double Amount)> Short(List<(ItemDefinition Item, double Amount)> missing)
    {
        var shortOf = new List<(ItemDefinition, double)>();
        if (missing.Count == 0)
            return shortOf;
        foreach (var g in missing.GroupBy(m => m.Item))
        {
            double lack = g.Sum(m => m.Amount) - _gear.Count(g.Key);
            if (lack > 0.001)
                shortOf.Add((g.Key, lack));
        }
        return shortOf;
    }

    /// <summary>What a block needs now (the scan's figure for a projected block).</summary>
    private static List<(ItemDefinition Item, double Amount)> MissingNow(Job job)
    {
        if (job.Kind != JobKind.Repair || job.Block is not { IsDestroyed: false } b || b.Definition == null)
            return job.Missing;
        try { return WorkFinder.RepairOf(job.Owner, b).Missing; }
        catch { return job.Missing; }
    }

    private bool _creative, _counted;   // _counted: the job now is a placed block, already counted done
    private double _creativeAt = double.MinValue;

    /// <summary>The world is in creative mode: welding takes no parts (the game checks the same setting).</summary>
    private bool Creative
    {
        get
        {
            double now = ServerDrones.Now;
            if (now - _creativeAt < 5)
                return _creative;
            bool first = _creativeAt == double.MinValue, was = _creative;
            _creativeAt = now;
            _creative = WorkFinder.CreativeWorld(_server);
            if (first ? _creative : _creative != was)
                Log.Write($"{Tag}: {(_creative ? "creative mode: welding takes no parts, so it loads none" : "creative mode is off: it loads parts again")}.");
            return _creative;
        }
    }

    /// <summary>After a block is done: the block a projected one became, if it isn't finished, else the next unfinished
    /// block in the welder's reach that it can do. Null: nothing more here.</summary>
    /// <param name="placed">It is the block a projected one became.</param>
    private Job? NextHere(Job done, out bool placed)
    {
        placed = false;
        if (Kind == CoreKind.Grinder)
        {
            // Another block of the target its grinder reaches from here.
            foreach (var e in _gear.InReach())
                if (_jobs.FirstOrDefault(j => j.Block is { } b && b.Entity == e) is { } j && !WorkFinder.Done(j) && !_skipped.ContainsKey(j.Key))
                    return j;
            return null;
        }
        if (done.Kind == JobKind.Build && WorkFinder.Placed(_server, done, _probe.GridsTouching(done.Spot.Centre, 0.3)) is { } block && !WorkFinder.Done(block))
        {
            placed = true;
            return block;
        }
        var grinding = ServerDrones.GrindTargets();
        bool partsWorkLeft = _jobs.Any(o => !PartsFree(o) && !PutOff(o) && !WorkFinder.Done(o));   // blocks that need no parts wait for those
        foreach (var e in _gear.InReach())
        {
            if (e.TryGet<Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent>() is not { IsDestroyed: false, Definition: not null } b
                || b.EffectiveBuildProgress >= 0.9999f || b.Grid?.Entity is not { } g)
                continue;
            if (_ownGrids.Contains(g) || _probe.Own.Contains(g) || ServerDrones.IsOut(g) || grinding.Contains(g))
                continue;
            var j = WorkFinder.RepairOf(g, b);
            if (PartsFree(j) && partsWorkLeft)
                continue;
            if (!_skipped.ContainsKey(j.Key) && Supplied(j))   // (one it gave up on before waits for its round)
                return j;
        }
        return null;
    }

    private string Shortlist(List<Job> jobs)
    {
        var names = jobs.SelectMany(j => Short(j.Missing)).Select(m => WorkFinder.NameOf(m.Item)).Distinct().Take(4).ToList();
        return names.Count == 0 ? "nothing" : string.Join(", ", names);
    }

    /// <summary>The next block, like <see cref="Choose"/>; when nothing is left but blocks put off, and something got done
    /// since it last went back to them, it goes back to them now (a new round).</summary>
    private Job? Pick(in ShipState ship, bool needParts = true)
    {
        var job = Choose(ship, needParts);
        if (job != null || !_workedThisRound)
            return job;
        if (needParts && ChooseFrom(Open().Where(j => !_skipped.ContainsKey(j.Key)).ToList(), ship, false) != null)
            return null;   // the rest isn't done: it needs parts for it first
        int waiting = _skipped.Count(s => s.Value.Round >= _round);
        if (waiting == 0)
            return null;
        _round++;
        _workedThisRound = false;
        _noWay.Clear();
        Log.Write($"{Tag}: everything else done: going back to the {waiting} block(s) it put off, first one first.");
        return Choose(ship, needParts);
    }

    /// <summary>The next block: first those it hasn't put off before (welder: damaged and unfinished blocks nearest first,
    /// then projected ones from the inside out; grinder: from the outside in), then those it put off, in the order it did.</summary>
    /// <param name="needParts">Only blocks it has the parts for aboard.</param>
    private Job? Choose(in ShipState ship, bool needParts = true)
    {
        var open = Open();
        if (open.Count == 0)
            return null;
        if (Kind == CoreKind.Welder)
        {
            // Blocks that take parts first. Blocks that need none (only lightly damaged) come last: only once no block
            // that takes parts is left to do - not instead of fetching the parts for those.
            // (Not one whose parts don't fit in its cargo: it can never do that one, so it holds nothing up.)
            var withParts = open.Where(j => !PartsFree(j) && !_cannotCarry.Contains(j.Key)).ToList();
            // (One it ran out of parts for while out: the others it has the parts for first.)
            var ready = needParts && _waitParts.Count > 0 ? withParts.Where(j => !_waitParts.Contains(j.Key)).ToList() : withParts;
            if (ChooseAmong(ready, ship, needParts) is { } job)
                return job;
            if (needParts && ChooseAmong(withParts, ship, false) != null)
                return null;   // there is work it needs parts for: it fetches them first
            return ChooseAmong(open.Where(PartsFree).ToList(), ship, needParts);
        }
        return ChooseAmong(open, ship, needParts);
    }

    /// <summary>A block it can weld up without a single part: only lightly damaged (the game takes a part only when the
    /// build passes the point where that part goes in).</summary>
    private static bool PartsFree(Job j) => j.Kind == JobKind.Repair && j.Missing.Count == 0;

    /// <summary>Blocks whose missing parts weigh more than its cargo takes, as last seen at the dock.</summary>
    private readonly HashSet<(Entity, int, Vector3I)> _cannotCarry = new();
    private bool _tooBigLogged;

    private Job? ChooseAmong(List<Job> open, in ShipState ship, bool needParts)
    {
        if (open.Count == 0)
            return null;
        var fresh = open.Where(j => !_skipped.ContainsKey(j.Key)).ToList();
        if (ChooseFrom(fresh, ship, needParts) is { } job)
            return job;
        var owner = _gear.Owner();
        foreach (var j in open.Where(j => _skipped.ContainsKey(j.Key)).OrderBy(j => _skipped[j.Key].Order))
        {
            if (Kind == CoreKind.Grinder)
                return j;
            if (needParts && !Supplied(j))
                continue;
            if (j.Kind == JobKind.Repair || owner == null || Buildable(CanBuildCached(j, owner.Value)))
                return j;
        }
        return null;
    }

    private Job? ChooseFrom(List<Job> open, in ShipState ship, bool needParts)
    {
        if (open.Count == 0)
            return null;
        Vector3D at = ship.Position;
        if (Kind == CoreKind.Grinder)
            return open.OrderBy(j => Math.Round(j.Depth / 1.25)).ThenBy(j => Vector3D.Distance(j.Spot.Centre, at)).First();
        var repair = open.Where(j => j.Kind == JobKind.Repair && (!needParts || Supplied(j))).MinBy(j => Vector3D.Distance(j.Spot.Centre, at));
        if (repair != null)
            return repair;
        var owner = _gear.Owner();
        int checks = 0;
        foreach (var j in open.Where(j => j.Kind == JobKind.Build && (!needParts || Supplied(j))).OrderByDescending(j => Math.Round(j.Depth / 0.5)).ThenBy(j => Vector3D.Distance(j.Spot.Centre, at)))
        {
            if (owner == null || ++checks > MaxBuildChecks)
                return j;
            if (Buildable(CanBuildCached(j, owner.Value)))
                return j;
        }
        return null;
    }

    /// <summary>It can be built once the drone is out of its way.</summary>
    private static bool Buildable(BuildResultEnum r) =>
        r == BuildResultEnum.Success || (r & BuildResultEnum.FailedOccupiedCollision) != 0 && (r & ~BuildResultEnum.FailedOccupiedCollision) == 0;

    private readonly Dictionary<(Entity, int, Vector3I), (BuildResultEnum Result, double Until)> _canBuild = new();

    private BuildResultEnum CanBuildCached(Job j, Keen.Game2.Simulation.GameSystems.Ownership.IdentityId owner)
    {
        double now = ServerDrones.Now;
        if (_canBuild.TryGetValue(j.Key, out var c) && c.Until > now)
            return c.Result;
        if (_canBuild.Count > 5000)
            _canBuild.Clear();
        var r = WorkFinder.CanBuild(_server, j, owner);
        _canBuild[j.Key] = (r, now + 3);
        return r;
    }

    private static string BuildWhy(BuildResultEnum r) =>
        (r & BuildResultEnum.FailedMissingMountPoint) != 0 ? "nothing to attach it to yet"
        : (r & BuildResultEnum.FailedOccupiedGridCells) != 0 ? "another block is in its place"
        : (r & BuildResultEnum.FailedOccupiedVoxel) != 0 ? "rock is in its place"
        : (r & BuildResultEnum.FailedOccupiedCollision) != 0 ? "something is in its room"
        : (r & BuildResultEnum.FailedOwnership) != 0 ? "it isn't yours to build"
        : (r & BuildResultEnum.FailedPCU) != 0 ? "the block limit (PCU) is reached"
        : (r & BuildResultEnum.FailedGameplayRules) != 0 ? "the world's rules don't allow it"
        : r.ToString();

    /// <summary>On to the next block, or home if there is none (or it has to go home anyway).</summary>
    private void NextJob(double now)
    {
        _job = null;
        _counted = false;
        _pose = null;
        _planning = false;
        if (_goHome)
        {
            BackOutThen(DronePhase.Returning, now);
            return;
        }
        if (now - _jobsAt > ScanSeconds && ShipControl.TryRead(Entity, _middle, out var s))
        {
            s.Nose = _tool.Axis;
            Scan(s, now);
            if (_goHome)
            {
                BackOutThen(DronePhase.Returning, now);
                return;
            }
        }
        ShipControl.TryRead(Entity, _middle, out var ship);
        ship.Nose = _tool.Axis;
        var job = Pick(ship);
        if (job == null)
        {
            var open = Open();
            // Work left that it could do with the parts: it goes home for them (and doesn't do the blocks that need none
            // meanwhile: those come last).
            bool needsParts = Kind == CoreKind.Welder && Choose(ship, needParts: false) != null;
            string why = Kind == CoreKind.Grinder ? (_targets.Count == 0 ? "the target is gone" : $"it can't get at the rest of the target ({_skipped.Count} block(s))")
                : needsParts ? $"it needs parts: {Shortlist(open.Where(j => !Supplied(j)).ToList())}"
                : open.Count > 0 ? $"the {open.Count} block(s) left can't be built yet"
                : _skipped.Count > 0 ? $"all done that it can get to; {_skipped.Count} block(s) it couldn't"
                : "all done";
            _outOfParts = needsParts;
            GoHome(why, true, now);
            BackOutThen(DronePhase.Returning, now);
            return;
        }
        _job = job;
        _wayFails = 0;
        _ways = WorkPlanner.Ways(job.Spot);
        _planning = true;
        _best = WorkFinder.Progress(job);
        Enter(DronePhase.Travelling, now);
    }

    // ------------------------------------------------------------------ out there

    private FlightCommand HoldAt(in ShipState ship, WorkPose? at)
    {
        if (at is not { } p)
            return FlightController.Hold(ship);
        Vector3D dir = p.Position - _lineFrom;
        double len = dir.Length();
        if (len < 0.01)
            return FlightController.FlyLine(ship, p.Position, p.Dir, 0, HoldSpeed, p.Attitude);
        return FlightController.FlyLine(ship, _lineFrom, dir / len, len, HoldSpeed, p.Attitude);
    }

    /// <summary>Works out where to hold for the chosen block, a few looks a tick.</summary>
    private FlightCommand Plan(in ShipState ship, double now)
    {
        var job = _job!;
        Headline = Kind == CoreKind.Welder ? $"Working out how to get to {job.Describe()}" : $"Working out how to get at {job.Describe()}";
        Detail = $"{_ways.Count} way(s) in left to try";
        var hold = HoldAt(ship, _at);
        if (Kind == CoreKind.Grinder && _at != null)
            _tools = false;
        var pose = WorkPlanner.Plan(_probe, ship, _tool, job.Spot, _ways, PlanBudget, out string? why, out bool finished, Kind == CoreKind.Grinder ? _targets : null);
        if (pose is { } p)
        {
            _planning = false;
            _pose = p;
            if (Kind == CoreKind.Grinder)
            {
                Vector3D ball = p.Position + (Vector3D)Vector3.Transform(_tool.Centre, Turns.Turned(ship.Orientation, ship.Attitude, p.Attitude));
                Log.Write($"{Tag}: way in to {job.Describe()} worked out: where it stops, its grinder's ball (radius {_tool.Radius:0.00} m) is {WorkPlanner.DistanceTo(job.Spot, ball):0.00} m from the block.");
            }
            // Close by on the same side: slide straight over.
            if (_at is { } at && Vector3D.Dot(at.Dir, p.Dir) > 0.99)
            {
                Vector3D to = p.Position - ship.Position;
                double dist = to.Length();
                if (dist < 0.2 || (dist < HopDistance && _probe.Clear(ship.Position, to / dist, dist + 0.3, 0, out _) >= dist))
                {
                    _lineFrom = ship.Position;
                    _at = null;
                    Enter(DronePhase.Approaching, now);
                    return hold;
                }
            }
            if (_at != null)
                BackOutThen(DronePhase.Travelling, now);
            else
                Enter(DronePhase.Travelling, now);
            return hold;
        }
        if (finished)
        {
            GiveUp(job, why ?? "no way in", now);
            NextJob(now);
        }
        return hold;
    }

    private FlightCommand Travel(in ShipState ship, double now, Surroundings around)
    {
        if (_pose is not { } pose || _job == null)
        {
            NextJob(now);
            return FlightController.Hold(ship);
        }
        if (_backTo != null)
            return Retracing(ship, now);
        if (_trip == null || Vector3D.Distance(_trip.Goal, pose.Gate) > 0.5)
        {
            // Close to where no way was found a moment ago, from about here: that is no way either.
            foreach (var n in _noWay)
                if (Vector3D.Distance(n.Gate, pose.Gate) < 6 && Vector3D.Distance(n.From, ship.Position) < 20)
                {
                    NoWay(n.Why, now);
                    return FlightController.Hold(ship);
                }
            _trip = new Trip(_probe, Number, pose.Gate, pose.Attitude, CruiseSpeed);
        }
        var trip = _trip;
        var cmd = trip.Fly(ship, now, out var result);
        double dist = Vector3D.Distance(ship.Position, pose.Gate);
        Headline = Kind == CoreKind.Welder ? $"Flying to {_job.Describe()}" : $"Flying to grind {_job.Describe()}";
        Detail = WithNote($"{Math.Max(dist, trip.DistanceLeft):0} m, {cmd.Speed:0} m/s");
        switch (result)
        {
            case Trip.Result.Arrived:
                _retraces = 0;
                _lineFrom = pose.Gate;
                Enter(DronePhase.Approaching, now);
                break;
            case Trip.Result.Failed when trip.BoxedIn && Retrace(ship, now):
                break;   // back the way it came a little, then it looks again
            case Trip.Result.Failed when trip.BoxedIn:
                // Not the block's fault: it can't move at all where it is.
                Stop($"it can't move from where it is ({trip.Why}) - fly it clear, then switch its core off and on", now);
                break;
            case Trip.Result.Failed:
                if (_noWay.Count > 200)
                    _noWay.RemoveAt(0);
                _noWay.Add((pose.Gate, ship.Position, trip.Why ?? "no way found"));
                NoWay(trip.Why ?? "no way found", now);
                break;
            default:
                if (now - _phaseStart > 240 + dist / 2)
                {
                    GiveUp(_job, "it took too long to get there", now);
                    NextJob(now);
                }
                break;
        }
        return cmd;
    }

    // ------------------------------------------------------------------ the way it came

    private readonly List<(Vector3D At, Attitude Attitude)> _trail = new();   // where it flew since it left home, every few metres
    private Vector3D? _backTo;
    private Vector3D _backFrom;
    private Attitude _backAttitude;
    private double _backStart;
    private int _retraces;

    /// <summary>Backing out the way it went in: the places on the way in that it has backed past are no way back now.</summary>
    private void Unwind(Vector3D here, Vector3D outward)
    {
        while (_trail.Count > 0 && Vector3D.Dot(_trail[^1].At - here, outward) < -0.5)
            _trail.RemoveAt(_trail.Count - 1);
    }

    private void Mark(in ShipState ship)
    {
        if (_trail.Count > 0 && Vector3D.Distance(_trail[^1].At, ship.Position) < 2.5)
            return;
        _trail.Add((ship.Position, ship.Attitude));
        if (_trail.Count > 80)
            _trail.RemoveAt(0);
    }

    /// <summary>Boxed in where it is (no room for a step of the search, though it got here): back to an earlier place on
    /// the way it came, turned as it is now, to look again from there.</summary>
    /// <returns>False if there is no such place left.</returns>
    private bool Retrace(in ShipState ship, double now)
    {
        Log.Write($"{Tag}: boxed in at ({ship.Position.X:0.0}, {ship.Position.Y:0.0}, {ship.Position.Z:0.0}); room for its hull: {Touching(ship)}.");
        if (_retraces >= MaxRetraces)
        {
            Log.Write($"{Tag}: backed out the way it came {MaxRetraces} times on this trip already.");
            return false;
        }
        if (_trail.Count == 0)
            Log.Write($"{Tag}: no way it came to back out along (it has turned, or come from home, since).");
        while (_trail.Count > 0)
        {
            var (at, attitude) = _trail[^1];
            _trail.RemoveAt(_trail.Count - 1);
            if (Vector3D.Dot(attitude.Nose, ship.Attitude.Nose) < 0.995 || Vector3D.Dot(attitude.Up, ship.Attitude.Up) < 0.995)
            {
                Log.Write($"{Tag}: the way it came was flown turned another way: no way back that way.");
                _trail.Clear();   // flown turned another way: not the way back for it turned as it is
                return false;
            }
            double away = Vector3D.Distance(at, ship.Position);
            if (away < 1.5)
                continue;
            if (away > MaxRetraceLeg)
            {
                Log.Write($"{Tag}: the last place it flew through is {away:0.0} m away (more than {MaxRetraceLeg:0} m): no straight way back there.");
                _trail.Clear();   // a gap in the way it came: a straight line there isn't the way it flew
                return false;
            }
            _retraces++;
            _backTo = at;
            _backFrom = ship.Position;
            _backAttitude = attitude;
            _backStart = now;
            _trip = null;
            Log.Write($"{Tag}: no room to move from where it is: backing {Vector3D.Distance(at, ship.Position):0.0} m the way it came, to look again from there ({_retraces} of {MaxRetraces}).");
            return true;
        }
        return false;
    }

    /// <summary>How far its hull can move each way (nose, tail, up, down, either side) and what stops it, for the log.</summary>
    private string Touching(in ShipState ship)
    {
        var a = ship.Attitude;
        var parts = new List<string>();
        foreach (var (name, dir) in new[] { ("ahead", a.Nose), ("back", -a.Nose), ("up", a.Up), ("down", -a.Up), ("right", a.Side), ("left", -a.Side) })
        {
            double d = _probe.Clear(ship.Position, dir, 1, 0, out string? what);
            parts.Add(d >= 1 ? $"{name} 1 m+" : $"{name} {d:0.00} m ({what ?? "?"})");
        }
        return string.Join(", ", parts);
    }

    private FlightCommand Retracing(in ShipState ship, double now)
    {
        Vector3D to = _backTo!.Value - _backFrom;
        double len = to.Length();
        var cmd = FlightController.FlyLine(ship, _backFrom, len > 0.01 ? to / len : ship.Attitude.Nose, len, LeaveSpeed, _backAttitude);
        Headline = "Backing out the way it came";
        Detail = $"{cmd.Distance:0.0} m to go";
        if (cmd.Distance < 0.5 && cmd.Speed < 0.3 || now - _backStart > 30 + len * 2)
        {
            _backTo = null;
            _trip = null;   // looks again from here
        }
        return cmd;
    }

    /// <summary>No way to where it would hold for this block on this side: another side, or else the next block.</summary>
    private void NoWay(string why, double now)
    {
        _trip = null;
        if (_ways.Count > 0 && ++_wayFails < MaxWayFails)
        {
            _pose = null;
            _planning = true;
            return;
        }
        GiveUp(_job!, $"no way there ({why})", now);
        NextJob(now);
    }

    private bool Reaches(Job job)
    {
        if (_gear.Ball() is not { } ball)
            return false;
        return WorkPlanner.DistanceTo(job.Spot, ball.Centre) <= ball.Radius * 0.9;
    }

    private FlightCommand Approach(in ShipState ship, double now)
    {
        if (_pose is not { } pose || _job is not { } job)
        {
            NextJob(now);
            return FlightController.Hold(ship);
        }
        Vector3D line = pose.Position - _lineFrom;
        double len = line.Length();
        Vector3D dir = len > 0.01 ? line / len : -pose.Dir;
        var cmd = FlightController.FlyLine(ship, _lineFrom, dir, len, _nearTarget ? HoldSpeed : ApproachSpeed, pose.Attitude);
        double along = Vector3D.Dot(ship.Position - _lineFrom, dir), left = Math.Max(0, len - along);
        Headline = Kind == CoreKind.Welder ? $"Moving in to {job.Describe()}" : $"Moving in to grind {job.Describe()}";
        Detail = $"{left:0.0} m to go";
        if (WorkFinder.Done(job))
        {
            _at = pose with { Position = ship.Position };
            NextJob(now);
            return cmd;
        }
        if (cmd.Distance < 0.3 && cmd.Speed < 0.2 && cmd.AlignmentDeg < 3)
        {
            StartWork(now);
            return cmd;
        }
        if (left < _approachLeft - 0.1 || cmd.AlignmentDeg > 5 || ship.Velocity.Length() > 0.3)
        {
            // (Getting nearer, or still turning or moving: not held up.)
            _approachLeft = Math.Min(_approachLeft, left);
            _approachLeftAt = now;
        }
        if (now >= _nextGuard && cmd.AlignmentDeg < 10)
        {
            _nextGuard = now + 0.2;
            var soft = Kind == CoreKind.Grinder ? _targets : null;
            double clear = _probe.Clear(ship.Position, dir, left + 0.5, 0, out string? what, soft);
            if (soft != null && (what == null || clear > 0.3))
            {
                // Nothing else close ahead. The grid it grinds isn't in its way: it slows when it is near, and grinds
                // from where it touches it.
                double toTarget = _probe.Clear(ship.Position, dir, Math.Min(left + 0.5, 3), 0, out _) - FrontShrink(ship, dir);
                _nearTarget = toTarget < 1.5;
                if (toTarget < 0.08 && left < WorkPlanner.PushInto + 1.5)
                {
                    Log.Write($"{Tag}: touching \"{job.GridName}\" {left:0.0} m short of where it meant to stop: grinding from here, pressing in gently.");
                    // It holds a little beyond where it touches, so it keeps pressing in as the blocks go - not for the
                    // planned place, which may be further in than it can push.
                    _pose = pose with { Position = ship.Position + dir * WorkPlanner.PushInto };
                    StartWork(now);
                    return cmd;
                }
            }
            if (what != null && clear < Math.Min(left, 0.6) - 0.1 && clear < 1)
            {
                // Held up short of where it meant to stop.
                if (Reaches(job))
                {
                    pose = pose with { Position = ship.Position };
                    _pose = pose;
                    StartWork(now);
                    return FlightController.Hold(ship);
                }
                Log.Write($"{Tag}: {what} in the way {left:0.0} m short of where it meant to stop for {job.Describe()}; trying another way in.");
                _at = pose with { Position = ship.Position };
                _lineFrom = pose.Gate;
                if (_ways.Count == 0)
                {
                    GiveUp(job, $"{what} is in the way", now);
                    NextJob(now);
                }
                else
                {
                    _planning = true;
                    _pose = null;
                    BackOutThen(DronePhase.Travelling, now);
                }
                return FlightController.Hold(ship);
            }
        }
        if (now - _approachLeftAt > ApproachStall && left < 3)
        {
            // Lined up, still, and no nearer, close to where it meant to stop: held up by something the probe doesn't see
            // (the hull is a little bigger than its box) - for a grinder most likely the target itself. Work from here;
            // Work moves it closer if need be. (Anything else in the way the guard above has dealt with.)
            Log.Write($"{Tag}: held up {left:0.0} m short of where it meant to stop for {job.Describe()}: working from here{BallNote(job)}.");
            _pose = pose with { Position = Kind == CoreKind.Grinder ? ship.Position + dir * WorkPlanner.PushInto : ship.Position };
            StartWork(now);
            return cmd;
        }
        if (now - _phaseStart > 60 + len / 0.5)
        {
            GiveUp(job, "couldn't get into place", now);
            _at = pose with { Position = ship.Position };
            _lineFrom = pose.Gate;
            NextJob(now);
        }
        return cmd;
    }

    private bool _nearTarget;
    private double _approachLeft = double.MaxValue, _approachLeftAt;

    private void StartWork(double now)
    {
        _nearTarget = false;
        _at = _pose;
        _best = WorkFinder.Progress(_job!);
        _progressAt = now;
        ResetCreep(now);
        Enter(DronePhase.Working, now);
    }

    private FlightCommand Work(in ShipState ship, double now)
    {
        if (_job is not { } job || _at is not { } at)
        {
            NextJob(now);
            return FlightController.Hold(ship);
        }
        var cmd = HoldAt(ship, at);
        if (Kind == CoreKind.Grinder && !Safe(job, now))
            return cmd;
        _tools = true;
        double p = WorkFinder.Progress(job);
        if (p > _best + 1e-4)
        {
            _best = p;
            _progressAt = now;
            _workedThisRound = true;
            if (_crept > 0 && !_creepReported)
            {
                _creepReported = true;
                Log.Write($"{Tag}: {job.Describe()} got going once it moved {_crept:0.0} m closer.");
            }
        }
        else if (Kind == CoreKind.Grinder && GrindingNear(now))
        {
            // Grinding the target's blocks in front of this one (they keep the hull from getting closer): that is work done too.
            _progressAt = now;
            _workedThisRound = true;
        }
        Headline = Kind == CoreKind.Welder
            ? (job.Kind == JobKind.Build ? $"Building {job.Describe()}" : $"Welding {job.Describe()}")
            : $"Grinding {job.Describe()}";
        Detail = job.Kind == JobKind.Build ? (_gear.ToolsWorking ? "placing it" : "starting")
            : Kind == CoreKind.Grinder ? $"{100 * WorkFinder.TakenApart(job):0}% taken apart" : $"{100 * _best:0}%";
        if (WorkFinder.Done(job))
        {
            _workedThisRound = true;
            // A projected block is placed barely built: weld it up before moving on. Then anything else in the welder's
            // reach it started on (it welds all it touches, projected blocks beside the one it came for too).
            if (NextHere(job, out bool placed) is { } next)
            {
                if (!_counted)
                    _drone.Done++;     // a placed block counts once, when it is placed
                _counted = placed;
                Log.Write(placed ? $"{Tag}: placed {job.Describe()} ({100 * WorkFinder.Progress(next):0}% built): welding it up before moving on."
                    : Kind == CoreKind.Grinder ? $"{Tag}: {job.Describe()} ground down; grinding {next.Describe()} from here too (its grinder reaches it)."
                    : $"{Tag}: {job.Describe()} done; welding {next.Describe()} beside it first ({100 * WorkFinder.Progress(next):0}% built, the welder reached it too).");
                _job = next;
                _best = WorkFinder.Progress(next);
                _progressAt = now;
                ResetCreep(now);
                return cmd;
            }
            if (!_counted)
                _drone.Done++;
            _counted = false;
            NextJob(now);
            return cmd;
        }
        // Nothing happening where it holds: a little closer, while its hull has room. (A thin block - a half block, a slab,
        // a window - fills only part of its cell, so from some sides the tool falls short of it.)
        if (now - Math.Max(_progressAt, _creptAt) > CreepAfter && now - _creepLookAt > CreepAfter)
        {
            _creepLookAt = now;
            if (!ToolReaches(job) && Creep(ship, job, at, now) is { } closer)
            {
                _at = at = closer;
                cmd = HoldAt(ship, at);
            }
        }
        if (now - Math.Max(_progressAt, _creptAt) > (Kind == CoreKind.Welder ? WeldStall : GrindStall))
        {
            if (Kind == CoreKind.Welder && !Creative && Short(MissingNow(job)) is { Count: > 0 } shortOf)
            {
                // (Its welder works on every block it touches, so the parts can run out before this one is done.)
                var lacking = shortOf.Select(m => WorkFinder.NameOf(m.Item)).Distinct().Take(3);
                _waitParts.Add(job.Key);
                if (Choose(ship, needParts: true) is { } other)
                {
                    Log.Write($"{Tag}: out of {string.Join(", ", lacking)} for {job.Describe()}: first the blocks it has the parts for (next {other.Describe()}), then home for more.");
                    NextJob(now);
                    return cmd;
                }
                _outOfParts = true;
                GoHome($"out of {string.Join(", ", lacking)}", true, now);
                BackOutThen(DronePhase.Returning, now);
                return cmd;
            }
            string? refused = Kind == CoreKind.Welder && job.Kind == JobKind.Build && _gear.Owner() is { } owner
                              && WorkFinder.CanBuild(_server, job, owner) is var r && r != BuildResultEnum.Success ? BuildWhy(r) : null;
            string why = Kind == CoreKind.Grinder ? "grinding made no progress (a safe zone, or it is out of reach)"
                : refused ?? "welding made no progress";
            // Not refused by the game, so out of reach from here: another side may reach it (the other face of a slab).
            if (refused == null && !ToolReaches(job) && _ways.Count > 0 && ++_wayFails < MaxWayFails)
            {
                Log.Write($"{Tag}: {why} on {job.Describe()} from this side{(_crept > 0 ? $", even {_crept:0.0} m closer" : "")}{BallNote(job)}: trying another side.");
                _pose = null;
                _planning = true;
                Enter(DronePhase.Travelling, now);
                return cmd;
            }
            GiveUp(job, why, now);
            NextJob(now);
        }
        return cmd;
    }

    private double _creptAt = double.MinValue, _creepLookAt = double.MinValue, _crept;

    private void ResetCreep(double now)
    {
        _crept = 0;
        _creptAt = double.MinValue;
        _creepLookAt = now;
        _creepReported = _creepStuckLogged = false;
        _seen.Clear();
        _freeSeen = double.NaN;
    }
    private double _freeSeen = double.NaN, _nextReachLook;
    private readonly Dictionary<Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent, double> _seen = new();

    /// <summary>The block is in its tool's work area, as the game's tool sees it (a projected block isn't a block yet:
    /// taken as reached).</summary>
    private bool ToolReaches(Job job)
    {
        // (A grinder's block is gone once taken apart; a welder's new block starts at nothing built.)
        if (Kind == CoreKind.Grinder ? WorkFinder.Gone(job.Block) : job.Block is not { IsDestroyed: false })
            return true;
        var block = job.Block!;
        foreach (var e in _gear.InReach())
            if (e == block.Entity)
                return true;
        return false;
    }

    /// <summary>Grinder: the target's blocks in its grinder's reach are being ground (a little less of them than a moment ago).</summary>
    private bool GrindingNear(double now)
    {
        if (now < _nextReachLook)
            return false;
        _nextReachLook = now + 0.5;
        // Block by block, against the least it has seen of each here: only grinding brings one down, so a block rocking in
        // and out of reach (the hull pressed on the target) changes nothing.
        bool less = false;
        foreach (var e in _gear.InReach())
            if (e.TryGet<Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent>() is { } b && !WorkFinder.Gone(b) && b.Grid?.Entity is { } g && _targets.Contains(g))
            {
                double v = b.BuildProgress + Math.Clamp(b.HealthIntegrity, 0f, 1f);
                if (!_seen.TryGetValue(b, out double was))
                {
                    if (_seen.Count < 300)
                        _seen[b] = v;
                }
                else if (v < was - 1e-4)
                {
                    _seen[b] = v;
                    less = true;
                }
            }
        // One taken apart is gone at once (a wreck's blocks often have little left): that is grinding too.
        List<Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent>? gone = null;
        foreach (var b in _seen.Keys)
            if (WorkFinder.Gone(b))
                (gone ??= new()).Add(b);
        if (gone != null)
        {
            less = true;
            foreach (var b in gone)
                _seen.Remove(b);
        }
        // And its cargo filling: parts coming off (not in creative mode).
        double free = _gear.FreeKg();
        if (!double.IsNaN(_freeSeen) && free < _freeSeen - 0.05)
            less = true;
        _freeSeen = free;
        return less;
    }
    private bool _creepReported, _creepStuckLogged;

    /// <summary>How much the probe's box (a little smaller than the ship, so it can rest against things) falls short of
    /// the hull's front going this way.</summary>
    private double FrontShrink(in ShipState ship, Vector3D dir)
    {
        Vector3 local = Vector3.Transform((Vector3)dir, Quaternion.Inverse(ship.Orientation));
        Vector3 half = (_probe.Hull.Max - _probe.Hull.Min) * 0.5f;
        return 0.08 * (Math.Abs(half.X * local.X) + Math.Abs(half.Y * local.Y) + Math.Abs(half.Z * local.Z));
    }

    /// <summary>For the log: how far its tool's ball is from the block's shape.</summary>
    private string BallNote(Job job) =>
        _gear.Ball() is { } ball ? $"; its tool's ball (radius {ball.Radius:0.00} m) is {WorkPlanner.DistanceTo(job.Spot, ball.Centre):0.00} m from the block" : "";

    /// <summary>Where it holds, a step closer along the way it came in; null if its hull has no room for that, it has
    /// come as close as it may, or closer wouldn't help.</summary>
    private WorkPose? Creep(in ShipState ship, Job job, WorkPose at, double now)
    {
        double maxCreep = Kind == CoreKind.Grinder ? MaxGrindCreep : MaxCreep;
        if (_crept >= maxCreep - 0.01)
            return null;
        if (job.Kind == JobKind.Build && WorkFinder.StillProjected(job))
            return null;   // a projected block's room must stay clear, or it can't be built
        if (Kind == CoreKind.Welder && !Creative && Short(MissingNow(job)).Count > 0)
            return null;   // out of parts, not out of reach
        Vector3D dir = -at.Dir;
        var soft = Kind == CoreKind.Grinder ? _targets : null;
        if (soft != null && Vector3D.Dot(at.Position - ship.Position, dir) > WorkPlanner.PushInto)
        {
            // Pressing on the grid it grinds already: more would only push harder.
            if (!_creepStuckLogged)
                Log.Write($"{Tag}: pressing on \"{job.GridName}\" for {job.Describe()}: {Vector3D.Dot(at.Position - ship.Position, dir):0.0} m short of where it holds{BallNote(job)}.");
            _creepStuckLogged = true;
            return null;
        }
        // The probe's box is a little smaller than the ship: what the ship's own box has of the room ahead.
        double shrink = FrontShrink(ship, dir);
        double clear = _probe.Clear(ship.Position, dir, CreepStep + shrink + CreepMargin + 0.3, 0, out string? what, soft) - shrink;
        double step = Math.Min(Math.Min(CreepStep, maxCreep - _crept), clear - CreepMargin);
        if (step < 0.05)
        {
            if (!_creepStuckLogged)
                Log.Write(_crept >= maxCreep - 0.06
                    ? $"{Tag}: no progress on {job.Describe()}, though it moved {_crept:0.0} m closer (as far as it goes){BallNote(job)}."
                    : $"{Tag}: no progress on {job.Describe()}, and it can't get closer: {what ?? "something"} is {Math.Max(0, clear):0.00} m ahead of its hull{(_crept > 0 ? $" ({_crept:0.0} m closer than it first stopped)" : "")}{BallNote(job)}.");
            _creepStuckLogged = true;
            return null;
        }
        if (_crept == 0)
        {
            Log.Write($"{Tag}: no progress on {job.Describe()} where it holds: moving closer, {CreepStep:0.0} m at a time while its hull has room (up to {maxCreep:0} m){BallNote(job)}.");
        }
        _crept += step;
        _creptAt = now;
        return at with { Position = at.Position + dir * step };
    }

    /// <summary>Grinder: nothing in the tool's reach that isn't the target. A ship grinder grinds whatever it touches.</summary>
    private bool Safe(Job job, double now)
    {
        bool ok = true;
        string? victim = null;
        foreach (var e in _gear.InReach())
        {
            var grid = e.TryGet<Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent>()?.Grid?.Entity;
            if (grid != null && !_targets.Contains(grid) && !_ownGrids.Contains(grid) && !_probe.Own.Contains(grid))
            {
                ok = false;
                victim = WorkFinder.GridNameOf(grid);
                break;
            }
        }
        if (ok && _gear.Ball() is { } ball)
        {
            foreach (var g in _probe.GridsTouching(ball.Centre, ball.Radius + 0.3))
                if (!_targets.Contains(g))
                {
                    ok = false;
                    victim = WorkFinder.GridNameOf(g);
                    break;
                }
        }
        if (ok)
            return true;
        _gear.SetTools(false, double.MaxValue);
        GiveUp(job, $"it would grind \"{victim}\" too", now);
        NextJob(now);
        return false;
    }

    /// <summary>Straight back out the way it came in, then on.</summary>
    private void BackOutThen(DronePhase next, double now)
    {
        _after = next;
        if (_at is { } at && _phase is DronePhase.Working or DronePhase.Approaching or DronePhase.Travelling && Vector3D.Distance(_here, at.Stage) > 1)
        {
            Enter(DronePhase.Leaving, now);
            return;
        }
        _at = null;
        Enter(next, now);
    }

    private DronePhase _after = DronePhase.Returning;

    private FlightCommand Leave(in ShipState ship, double now)
    {
        if (_at is not { } at)
        {
            Enter(_after, now);
            return FlightController.Hold(ship);
        }
        double len = Vector3D.Distance(at.Position, at.Stage);
        var cmd = FlightController.FlyLine(ship, at.Position, at.Dir, len, LeaveSpeed, at.Attitude);
        Headline = "Backing out";
        Detail = $"{cmd.Distance:0.0} m to go";
        if (cmd.Distance < 0.75 || now - _phaseStart > 40 + len)
        {
            _at = null;
            Enter(_after, now);
        }
        return cmd;
    }

    // ------------------------------------------------------------------ going home

    /// <param name="finishing">It stays home once there (else it goes out again: fuel, cargo).</param>
    public void GoHome(string reason, bool finishing, double now)
    {
        _finishing |= finishing;
        if (_goHome && !finishing)
            return;
        _reason = reason;
        _goHome = true;
        switch (_phase)
        {
            case DronePhase.Working:
            case DronePhase.Approaching:
                _job = null;
                _planning = false;
                _at ??= _pose;
                BackOutThen(DronePhase.Returning, now);
                break;
            case DronePhase.Travelling:
                _job = null;
                _planning = false;
                if (_at != null)
                    BackOutThen(DronePhase.Returning, now);
                else
                    Enter(DronePhase.Returning, now);
                break;
            case DronePhase.Undocking:
                Enter(DronePhase.Returning, now);
                break;
            case DronePhase.Leaving:
                _after = DronePhase.Returning;
                break;
        }
    }

    private FlightCommand Return(in ShipState ship, double now, Surroundings around)
    {
        _job = null;
        if (_backTo != null)
            return Retracing(ship, now);
        if (_trip == null && InDockLane(ship, out bool lined))
        {
            // Still on the straight way out of its dock (stopped while undocking): back in the way it came.
            Log.Write($"{Tag}: still in front of its dock: docking straight away{(lined ? "" : ", lining up first where it turns")}.");
            _dockTries = 0;
            _dockStep = lined ? 1 : 0;   // lined up already: straight in, without first backing out to where it would turn
            _stepStart = now;
            Enter(DronePhase.Docking, now);
            return FlightController.Hold(ship);
        }
        Vector3D home = HomePoint();
        double homeDist = Vector3D.Distance(ship.Position, home);
        // (A dock on a ship that drifts a little doesn't start the trip over: docking goes by the dock itself.)
        if (_trip == null || Vector3D.Distance(_trip.Goal, home) > 5)
            _trip = new Trip(_probe, Number, home, HomeAttitude(), CruiseSpeed);
        var trip = _trip;
        var cmd = trip.Fly(ship, now, out var result);
        Headline = "Returning home";
        Detail = WithNote($"{_reason} - {Math.Max(homeDist, trip.DistanceLeft):0} m, {cmd.Speed:0} m/s");
        if (result == Trip.Result.Arrived || homeDist < 0.5 && ship.Velocity.Length() < 0.3)
        {
            if (DockNow(out _) != null)
            {
                _dockTries = 0;
                _dockStep = 0;
                _stepStart = now;
                Enter(DronePhase.Docking, now);
            }
            else
                Arrived(now);
            return cmd;
        }
        if (result == Trip.Result.Failed && trip.BoxedIn && Retrace(ship, now))
            return FlightController.Hold(ship);
        if (result == Trip.Result.Failed)
        {
            Stop(trip.BoxedIn ? $"it can't move from where it is ({trip.Why}) - fly it clear, then switch its core off and on"
                : $"it found no way home ({trip.Why}); holding {homeDist:0} m from home - fly it home, then switch its core off and on", now);
            return FlightController.Hold(ship);
        }
        if (now - _phaseStart > 300 + homeDist)
        {
            Stop($"it took too long getting home; holding {homeDist:0} m from home - fly it home, then switch its core off and on", now);
            return FlightController.Hold(ship);
        }
        return cmd;
    }

    /// <summary>On the straight way out of its dock, turned as it is docked.</summary>
    /// <param name="lined">Straight in front of the dock and turned its way: it can go straight in.</param>
    private bool InDockLane(in ShipState ship, out bool lined)
    {
        lined = false;
        if (DockNow(out Vector3D outward) is not Pose dock)
            return false;
        Vector3D off = ship.Position - dock.Position;
        double along = Vector3D.Dot(off, outward);
        double side = (off - outward * along).Length();
        var a = ship.Attitude;
        double nose = Vector3D.Dot(a.Nose, dock.Attitude.Nose), up = Vector3D.Dot(a.Up, dock.Attitude.Up);
        bool lane = along > -1 && along < _backOff + 3 && side < CorridorWidth && nose > 0.96 && up > 0.96;
        lined = lane && side < 1 && nose > 0.985 && up > 0.985;
        if (!lane && off.Length() < _backOff + 10)
            Log.Write($"{Tag}: near its dock but not lined up with it: {along:0.0} m out, {side:0.0} m to the side, " +
                      $"turned {Math.Acos(Math.Clamp(nose, -1, 1)) * 180 / Math.PI:0} deg / rolled {Math.Acos(Math.Clamp(up, -1, 1)) * 180 / Math.PI:0} deg; finding a way round.");
        return lane;
    }

    private FlightCommand DockIn(in ShipState ship, double now, bool docked)
    {
        Headline = "Docking";
        if (docked)
        {
            Arrived(now);
            return default;
        }
        if (DockNow(out Vector3D outward) is not Pose dock)
        {
            Stop("its dock is gone - holding beside where it was", now);
            return FlightController.Hold(ship);
        }
        Vector3D front = dock.Position + outward * _backOff, inward = -outward;
        double z = Vector3D.Dot(ship.Position - front, inward);
        FlightCommand cmd;
        switch (_dockStep)
        {
            case 0:
                cmd = FlightController.FlyLine(ship, front, inward, 0, 1.5, dock.Attitude);
                Detail = $"Turning the way it left, {cmd.AlignmentDeg:0} deg to go";
                if (cmd.Distance < 0.4 && cmd.AlignmentDeg < 2 && cmd.Speed < 0.2)
                    NextDockStep(1, now);
                else if (now - _stepStart > 90)
                    DockFailed(now);
                return cmd;
            case 1:
                cmd = FlightController.FlyLine(ship, front, inward, _backOff - 1, DockSpeed, dock.Attitude);
                _wantDock = z > _backOff - 2.5;
                Detail = $"Going in, {Math.Max(0, _backOff - z):0.0} m to go";
                if (z > _backOff - 1.15 && cmd.Speed < 0.15)
                    NextDockStep(2, now);
                else if (now - _stepStart > 60 + _backOff * 4)
                    DockFailed(now);
                return cmd;
            case 2:
                _wantDock = true;
                Detail = "Connecting";
                if (now - _stepStart > 12)
                    NextDockStep(3, now);
                return default;
            default:
                cmd = FlightController.FlyLine(ship, front, inward, _backOff, 0.2, dock.Attitude);
                _wantDock = true;
                Detail = "Connecting";
                if (now - _stepStart > 15)
                    DockFailed(now);
                return cmd;
        }
    }

    private void NextDockStep(int step, double now)
    {
        _dockStep = step;
        _stepStart = now;
    }

    private void DockFailed(double now)
    {
        if (++_dockTries >= DockTries)
        {
            Stop("it couldn't dock - is the dock's connector free and switched on?", now);
            return;
        }
        Log.Write($"{Tag}: docking didn't work, trying again ({_dockTries} of {DockTries}).");
        NextDockStep(0, now);
    }

    /// <summary>Home again (on the dock, or at its start).</summary>
    private void Arrived(double now)
    {
        _trail.Clear();
        _retraces = 0;
        _backTo = null;
        bool finishing = _finishing;
        _goHome = _finishing = false;
        _at = null;
        _job = null;
        _jobsAt = double.MinValue;
        _nextScan = now + (finishing && !_outOfParts && !_resumeOut ? 20 : 1);
        _resumeOut = false;
        Headline = "Home";
        Detail = _reason;
        if (Kind == CoreKind.Grinder && _cargo >= 2 && Docked)
            Enter(DronePhase.Unloading, now);
        else
            Enter(DronePhase.Home, now);
        if (_coreOff)
            End(null);
    }

    private void Stop(string reason, double now)
    {
        Problem = reason;
        Headline = "Stopped";
        Detail = reason;
        Log.Write($"{Tag} stopped: {reason}.");
        Enter(DronePhase.Stopped, now);
        Problem = reason;
        End(reason);
    }

    // ------------------------------------------------------------------ loading and unloading

    private bool Ours(Entity grid) => grid == Entity || _ownGrids.Contains(grid) || ServerDrones.IsDrone(grid);

    private FlightCommand Loading(in ShipState ship, double now, bool docked)
    {
        var cmd = HoldHome(ship, docked);
        if (_coreOff)
        {
            End(null);
            return cmd;
        }
        if (!docked)
        {
            Enter(DronePhase.Home, now);
            return cmd;
        }
        if (_drone.HeldHome || _goHome)
        {
            // Told to stay home while loading: it stays docked.
            _goHome = _finishing = false;
            Enter(DronePhase.Home, now);
            return cmd;
        }
        Headline = "Loading parts";
        _waitParts.Clear();   // (at the dock: they all get their parts again)
        if (now < _nextLoad)
            return cmd;
        _nextLoad = now + 1;
        if (now - _jobsAt > ScanSeconds * 2)
            Scan(ship, now);
        var open = Open();
        if (open.Count == 0)
        {
            Enter(DronePhase.Home, now);
            return cmd;
        }
        if (Creative)
        {
            _cannotCarry.Clear();
            Detail = "creative mode: no parts needed";
            Problem = null;
            _drone.Trips++;
            StartOut(now, docked);
            return cmd;
        }
        // What the blocks need, nearest first, as much as the cargo takes.
        var want = new Dictionary<ItemDefinition, double>();
        var aboard = new Dictionary<ItemDefinition, double>();
        double room = _gear.FreeKg() * 0.9, planned = 0, capacity = _gear.CapacityKg() * 0.9;
        Vector3D at = ship.Position;
        Job? tooBig = null;   // a block whose parts don't fit in its cargo: it can never go out for it
        _cannotCarry.Clear();
        foreach (var j in open.OrderBy(j => j.Kind == JobKind.Build ? 1 : 0).ThenBy(j => Vector3D.Distance(j.Spot.Centre, at)))
        {
            double mass = j.Missing.Sum(m => m.Amount * Mass(m.Item)), shortMass = Short(j.Missing).Sum(m => m.Amount * Mass(m.Item));
            if (shortMass > capacity)
                _cannotCarry.Add(j.Key);   // more than its whole cargo: never
            if (shortMass > room)
            {
                tooBig ??= j;
                continue;
            }
            // What taking this block on adds to the load: parts already aboard or already planned count once.
            double adds = 0;
            foreach (var (item, amount) in j.Missing)
            {
                if (!aboard.TryGetValue(item, out double has))
                    aboard[item] = has = _gear.Count(item);
                double planned0 = want.GetValueOrDefault(item);
                adds += (Math.Max(0, planned0 + amount - has) - Math.Max(0, planned0 - has)) * Mass(item);
            }
            if (planned + adds > room && planned > 0)
                continue;   // not this one; a smaller one further on may still fit
            planned += adds;
            foreach (var (item, amount) in j.Missing)
                want[item] = want.GetValueOrDefault(item) + amount;
        }
        var shortOf = new Dictionary<ItemDefinition, double>();
        foreach (var (item, amount) in want)
        {
            double need = Math.Ceiling(amount - _gear.Count(item));
            if (need < 1)
                continue;
            double got = _gear.Load(item, need, Ours);
            if (got > 0)
                _loadedAt = now;   // parts are coming in: it waits until they stop
            need -= got;
            if (need >= 1)
                shortOf[item] = need;
        }
        if (shortOf.Count > 0 && !_stockLogged)
        {
            // Once per stop at the dock: what it could see there, so a shortage can be checked.
            _stockLogged = true;
            var (inventories, holding) = _gear.DockStock(shortOf.Keys, Ours);
            int factories = _gear.DockFactories(Ours).Count;
            Log.Write($"{Tag}: at the dock its cargo reaches {inventories} inventory(ies) on other grids through the conveyors, and {factories} production block(s). " +
                      $"Short of {string.Join(", ", shortOf.Select(s => $"{s.Value:0} {WorkFinder.NameOf(s.Key)} (they hold {holding.GetValueOrDefault(s.Key):0})"))}; " +
                      $"{open.Count(j => !PartsFree(j) && Supplied(j))} of {open.Count(j => !PartsFree(j))} block(s) that take parts can be done with what it has; " +
                      $"{open.Count(PartsFree)} more need no new parts (only lightly damaged: done last).");
        }
        if (_cannotCarry.Count > 0 && !_tooBigLogged)
        {
            _tooBigLogged = true;
            Log.Write($"{Tag}: the parts for {_cannotCarry.Count} block(s) weigh more than its whole cargo takes ({capacity / 0.9:0} kg): it leaves those, and they don't hold up the rest.");
        }
        string making = _drone.Production ? Produce(shortOf, now) : "";
        bool anySupplied = Choose(ship, needParts: true) != null;
        bool waitingForFactory = _making.Any(m => m.Value > now && shortOf.ContainsKey(m.Key));
        bool arriving = now - _loadedAt < LoadSettleSeconds;
        Detail = shortOf.Count == 0 ? "all parts aboard"
            : $"short of {string.Join(", ", shortOf.Take(4).Select(s => $"{s.Value:0} {WorkFinder.NameOf(s.Key)}"))}{(making.Length > 0 ? $"; {making}" : "")}" +
              (anySupplied ? $"; {open.Count(j => !PartsFree(j) && Supplied(j))} block(s) can be done with what it has" : "");
        if (!anySupplied && want.Count == 0 && tooBig != null)
            Problem = $"Its cargo is too small for the parts of {tooBig.Describe()} ({tooBig.Missing.Sum(m => m.Amount * Mass(m.Item)):0} kg): give it more cargo room";
        else if (shortOf.Count == 0 || _cargo >= FullPercent && anySupplied)
        {
            _drone.Trips++;
            StartOut(now, docked);
        }
        else if (_cargo >= FullPercent)
            Problem = $"Its cargo is full of other things: no room for the {string.Join(", ", shortOf.Keys.Take(4).Select(WorkFinder.NameOf))} it needs. Empty it into the dock";
        else if (anySupplied && !arriving && (!waitingForFactory || now - LastSupply() > FactoryStallSeconds || now - _phaseStart > MaxLoadWait))
        {
            // Out with what it has; back for the rest when that is done. While the dock is making what it is short of
            // and parts keep coming, it waits for a full load instead of a few trips with a few.
            string why = !waitingForFactory ? "the dock has no more of them"
                : now - _phaseStart > MaxLoadWait ? $"it has waited {MaxLoadWait / 60:0} min for the dock's assemblers"
                : $"nothing has come from the dock's assemblers for {FactoryStallSeconds:0} s{FactoryState()}";
            Log.Write($"{Tag}: going out with what it has ({why}): {Detail}.");
            _drone.Trips++;
            StartOut(now, docked);
        }
        else if (waitingForFactory && now - LastSupply() > FactoryStallSeconds && !_factoryLogged)
        {
            _factoryLogged = true;
            Log.Write($"{Tag}: nothing has come from the dock's assemblers for {FactoryStallSeconds:0} s{FactoryState()}.");
        }
        else if (!anySupplied && !waitingForFactory)
            Problem = $"Needs {string.Join(", ", shortOf.Keys.Take(4).Select(WorkFinder.NameOf))}: none on the dock{(_drone.Production ? ", and nothing there makes them (assemblers with the materials, connected by conveyors)" : " (making parts is switched off)")}. " +
                      "It stays docked and takes them as soon as they are there";
        else
            Problem = null;
        return cmd;
    }

    /// <summary>Loading: when parts last came in, or it last asked for some - this stop at the dock at the earliest.</summary>
    private double LastSupply() => Math.Max(_phaseStart, Math.Max(_loadedAt, _askedAt));

    /// <summary>For the log: what the dock's assemblers are doing.</summary>
    private string FactoryState()
    {
        var says = new List<string>();
        try
        {
            foreach (var f in _gear.DockFactories(Ours).Take(4))
            {
                string name = f.Entity.TryGet<Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent>() is { Definition: { } d } ? WorkFinder.NameOf(d) : "?";
                string state = f.Crafting ? "making something" : "idle";
                if (!f.Crafting && f.Entity.Data.TryGet<ItemConverterComponent.RecipeFailureReasonData>(out var r) && r.FailureReason != ItemConverterComponent.FailureReasons.None)
                {
                    var reasons = new List<string>();
                    var fr = r.FailureReason;
                    if ((fr & ItemConverterComponent.FailureReasons.Disabled) != 0) reasons.Add("switched off");
                    if ((fr & ItemConverterComponent.FailureReasons.Unfunctional) != 0) reasons.Add("damaged or not finished");
                    if ((fr & ItemConverterComponent.FailureReasons.InventoryFull) != 0) reasons.Add("its output is full");
                    if ((fr & ItemConverterComponent.FailureReasons.MissingItems) != 0) reasons.Add("missing materials (ingots)");
                    if ((fr & ItemConverterComponent.FailureReasons.MissingResource) != 0) reasons.Add("no power");
                    state = $"stopped: {string.Join(", ", reasons)}";
                }
                says.Add($"{name} {state}");
            }
        }
        catch (Exception e)
        {
            says.Add($"couldn't read them ({e.GetType().Name})");
        }
        return says.Count == 0 ? "" : $" ({string.Join("; ", says)})";
    }

    private static double Mass(ItemDefinition item)
    {
        try { return (double)item.MassPerUnit; }
        catch { return 1; }
    }

    /// <summary>Has the dock's assemblers make what is missing, once for each shortage.</summary>
    /// <returns>What is being made, for the status.</returns>
    private string Produce(Dictionary<ItemDefinition, double> shortOf, double now)
    {
        var started = new List<string>();
        List<ItemConverterComponent>? factories = null;
        foreach (var (item, amount) in shortOf)
        {
            if (_making.TryGetValue(item, out double until) && until > now)
            {
                started.Add(WorkFinder.NameOf(item));
                continue;
            }
            factories ??= _gear.DockFactories(Ours);
            bool queued = false;
            foreach (var f in factories)
            {
                foreach (var recipe in Recipes(f))
                {
                    double per = 0;
                    foreach (var o in recipe.Outputs)
                        if (o.Item == item)
                            per += (double)o.Amount;
                    if (per <= 0 || recipe.Inputs.Length == 0)
                        continue;
                    int times = (int)Math.Ceiling(amount / per);
                    bool ok;
                    try { ok = f.TryEnqueueRecipe(recipe, times); }
                    catch { ok = false; }
                    if (!ok)
                        continue;
                    double seconds = recipe.TimeToConvert.TotalSeconds * times;
                    _making[item] = now + Math.Max(120, seconds * 2 + 60);
                    _askedAt = now;
                    _factoryLogged = false;
                    Log.Write($"{Tag}: asked the dock to make {times * per:0} {WorkFinder.NameOf(item)} ({times} x recipe, about {seconds:0} s).");
                    started.Add(WorkFinder.NameOf(item));
                    queued = true;
                    break;
                }
                if (queued)
                    break;
            }
        }
        if (started.Count == 0 && factories != null && !_produceLogged)
        {
            // Once per stop at the dock: why nothing is being made.
            _produceLogged = true;
            var makes = factories.SelectMany(f => Recipes(f).SelectMany(r => r.Outputs.Select(o => o.Item))).ToHashSet();
            Log.Write($"{Tag}: nothing on the dock makes what it is short of: {factories.Count} production block(s) reached " +
                      $"({string.Join(", ", factories.Take(4).Select(f => f.Entity.TryGet<Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent>() is { Definition: { } d } ? WorkFinder.NameOf(d) : "?"))}), " +
                      $"none with a recipe for {string.Join(", ", shortOf.Keys.Where(k => !makes.Contains(k)).Take(4).Select(WorkFinder.NameOf))}.");
        }
        return started.Count == 0 ? "" : $"the dock is making {string.Join(", ", started.Take(4))}";
    }

    private static IEnumerable<ItemRecipeDefinition> Recipes(ItemConverterComponent f)
    {
        var list = new List<ItemRecipeDefinition>();
        try
        {
            foreach (var pair in (IEnumerable<KeyValuePair<ItemConverterRecipeCategoryDefinition, Keen.VRage.Library.Collections.Readers.ListReader<ItemRecipesDefinition>>>)f.Definition.RecipeDefinitions)
                foreach (var recipes in pair.Value)
                    foreach (var r in recipes.Recipes)
                        list.Add(r);
        }
        catch
        {
            // a converter with no recipes we can read
        }
        return list;
    }

    private FlightCommand Unloading(in ShipState ship, double now, bool docked)
    {
        var cmd = HoldHome(ship, docked);
        Headline = "Unloading";
        if (!docked)
        {
            Enter(DronePhase.Home, now);
            return cmd;
        }
        if (now < _nextLoad)
            return cmd;
        _nextLoad = now + 1;
        string? problem = _gear.Unload(Ours);
        _cargo = _gear.CargoPercent();
        Detail = problem ?? $"cargo {_cargo:0}%";
        Problem = problem;
        if (_gear.Empty || _cargo < 2)
        {
            _drone.Trips++;
            Problem = null;
            Enter(DronePhase.Home, now);
            _nextScan = now;
            if (_coreOff)
                End(null);
        }
        return cmd;
    }

    // ------------------------------------------------------------------ the others

    private List<Obstacle> Solid(Surroundings around)
    {
        var solid = new List<Obstacle>(around.Others.Count + 2 * around.Scouts.Count);
        solid.AddRange(around.Others);
        foreach (var t in around.Scouts)
        {
            solid.Add(new Obstacle($"home{t.Number}", t.Home, t.Radius));
            if (t.Parked && Vector3D.Distance(t.Position, t.Home) > 1)
                solid.Add(new Obstacle($"drone{t.Number}", t.Position, t.Radius));
        }
        return solid;
    }

    private string WithNote(string text) => _trip is { Note.Length: > 0 } t ? $"{text}, {t.Note}" : text;

    private void Report(in ShipState ship, double radius)
    {
        double speed = ship.Velocity.Length();
        bool parked = speed < 1.5;
        var lane = _trip != null && _phase is DronePhase.Travelling or DronePhase.Returning ? _trip.Lane : default;
        Track = new ScoutTrack(Number, ship.Position, radius, parked ? Vector3D.Zero : (Vector3D)ship.Velocity / speed,
            parked ? 0 : Navigator.StopLength(ship), lane.Dir, lane.Length, HomePoint());
    }

    private void Remember() => ShipControl.Origin(Entity, out _position, out _speed);

    public void LookAgain(double now)
    {
        _skipped.Clear();
        _noWay.Clear();
        _round = 0;
        _workedThisRound = false;
        _nextScan = now;
        _jobsAt = double.MinValue;
        _damaged = false;
        _control.BaselineDamage();
    }

    // ------------------------------------------------------------------ the end

    /// <summary>It stops working: tools off, stick released, the ship let go of.</summary>
    /// <param name="reason">Why, if it didn't just finish.</param>
    /// <param name="worldGone">Its world is no longer loaded: let go of everything without touching it.</param>
    public void End(string? reason, bool worldGone = false)
    {
        if (_ended)
            return;
        _ended = true;
        if (reason != null)
            Problem ??= reason;
        Log.Write($"{Tag} {(reason == null ? "switched off" : $"stopped: {reason}")}.");
        if (worldGone)
        {
            DropProbe();
            return;
        }
        _control.Release("the tools", () => _gear.SetTools(false, double.MaxValue));
        _control.Release("the tools", () => WorkGear.StopTools(Grid));
        _control.Release("the connector", _gear.StopDocking);
        _control.Release(_probe);
    }

    public void DropProbe() => _control.Release("the probe", _probe.Dispose);

    // ------------------------------------------------------------------ for the status and the save

    public DroneStatus Status(Drone d) => new(Number, Kind, Name, _position, _speed, d.Core, _phase, _phaseSince, Headline, Detail, Problem,
        _cargo, _control.FuelPercent, d.Done, _jobs.Count(j => !PutOff(j)), _skipped.Values.OrderBy(u => u.Order).Select(u => u.Text).Take(20).ToList(),
        Kind == CoreKind.Grinder ? d.TargetName : "", Kind == CoreKind.Grinder ? _targetPosition : default, d.Range, true, d.Grinding, d.Trips, d.Production, d.Projections);

    public void SaveInto(DroneSave s)
    {
        s.Phase = _phase;
        s.Reason = _reason;
        if (DockNow(out _) != null && _dock is { } dock)
        {
            ShipControl.Origin(dock, out var at, out double speed);
            s.Dock = new DockSave
            {
                Grid = new ShipRef { Name = WorkFinder.GridNameOf(dock), Origin = V3.Of(at), Speed = speed },
                Position = V3.Of(_dockPosition),
                Nose = V3.Of(_dockNose),
                Up = V3.Of(_dockUp),
                Out = V3.Of(_dockOut),
            };
        }
        if (_gear.HomeConnector is { } connector)
            s.HomeConnector = V3.Of(_gear.LocalOf(connector));
        s.Start = V3.Of(_start.Position);
        s.StartNose = V3.Of(_start.Attitude.Nose);
        s.StartUp = V3.Of(_start.Attitude.Up);
    }
}
