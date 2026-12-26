using System.Diagnostics;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Physicss;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Physics.Data;
using SE2Core;

namespace SE2WelderGrinderCores.Game;

/// <summary>One Welder Core or Grinder Core on a ship: its settings, and its drone while it is switched on.</summary>
internal sealed class Drone
{
    public required int Number { get; init; }
    public required CoreKind Kind { get; init; }
    public required Entity Entity { get; set; }
    public required CubeGridComponent Grid { get; set; }
    public required Cell Core { get; init; }
    public CubeBlockComponent? CoreBlock { get; set; }

    public double Range { get; set; } = WGBus.DefaultRange;
    public bool Production { get; set; } = true;
    public bool Projections { get; set; } = true;
    public bool Grinding { get; set; }
    /// <summary>Its last order was "Return home and stay" - or it hasn't had one yet: a new core stays put until it is
    /// sent out ("Look for work now", "Start grinding"). Switching the core off and on keeps it.</summary>
    public bool HeldHome { get; set; } = true;
    public Entity? Target { get; set; }
    public string TargetName { get; set; } = "";
    public string LastTargetName { get; private set; } = "";

    public DroneShip? Ship { get; set; }
    /// <summary>Its home and what it was doing, for the next start: from the save, or kept when its drone last ended
    /// (while one runs, the home it started with). Null: it has no home yet - where it is when it is sent out becomes
    /// its home.</summary>
    public DroneSave? Resume { get; set; }
    /// <summary>It gave up (couldn't dock, its way home was blocked): it waits for the player.</summary>
    public bool Stopped { get; set; }
    public double NextTry { get; set; }
    public int Done { get; set; }
    public int Trips { get; set; }
    public bool Seen { get; set; }

    // Its status while no drone is running.
    public DronePhase Phase { get; set; } = DronePhase.Off;
    public DateTime Since { get; set; } = DateTime.UtcNow;
    public string Headline { get; set; } = "Switched off";
    public string Detail { get; set; } = "";
    public string? Problem { get; set; }

    public void FinishedGrinding()
    {
        LastTargetName = TargetName;
        Grinding = false;
        Target = null;
        TargetName = "";
    }

    public void Set(DronePhase phase, string headline, string detail, string? problem)
    {
        if (phase != Phase)
            Since = DateTime.UtcNow;
        Phase = phase;
        Headline = headline;
        Detail = detail;
        Problem = problem;
    }
}

/// <summary>
/// Every Welder Core and Grinder Core in the world: finds them on the ships, keeps their settings, starts a drone for
/// each one that is switched on, takes the players' commands, and publishes what they are doing. Server scene thread only.
/// </summary>
internal static class ServerDrones
{
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private const double FindSeconds = 2, RetrySeconds = 5, ResumeSeconds = 60, FindBudgetMs = 1.5;
    /// <summary>After a world starts, so the missions kept with its save are in before a drone starts afresh.</summary>
    private const double LaunchDelaySeconds = 6;
    private static readonly object Gate = new();

    private static readonly List<Drone> All = new();
    private static readonly Dictionary<Entity, int> TargetIds = new();
    private static int _nextNumber = 1, _nextTargetId = 1;
    private static object? _scene;
    private static double _enteredAt, _nextPublish, _nextList, _resumeUntil, _nextResumeLook;
    private static bool _resumeLate;   // the missions from the save weren't all picked up at once: kept, looked for less often
    private static List<DroneSave>? _toResume;
    private static List<Entity> _gridQueue = new();
    private static int _gridCursor;
    private static readonly HashSet<(Entity, Cell)> Found = new();
    private static bool _passDone;
    private static double _nextPass;

    /// <summary>Seconds, for every timer of the drones.</summary>
    public static double Now => Clock.Elapsed.TotalSeconds;

    public static bool Busy => All.Count > 0 || _toResume is { Count: > 0 };

    public static IEnumerable<(Entity Entity, CubeGridComponent Grid)> Ships(Session server)
    {
        foreach (var e in server.GetEntitiesOfType<CubeGridComponent>())
            if (e.TryGet<CubeGridComponent>() is { } grid)
                yield return (e, grid);
    }

    public static Entity? ShipOf(int number) => All.FirstOrDefault(d => d.Number == number)?.Entity;

    /// <summary>A drone that is out flying (it moves: not something to repair).</summary>
    public static bool IsOut(Entity e) => All.Any(d => d.Ship is { Flying: true } s && (d.Entity == e || s.Grids.Contains(e)));

    /// <summary>A ship with a Welder Core or Grinder Core.</summary>
    public static bool IsDrone(Entity e) => All.Any(d => d.Entity == e);

    /// <summary>What the grinders are taking apart: the welders keep off it.</summary>
    public static HashSet<Entity> GrindTargets()
    {
        var set = new HashSet<Entity>();
        foreach (var d in All)
        {
            if (d.Kind != CoreKind.Grinder || !d.Grinding)
                continue;
            if (d.Target != null)
                set.Add(d.Target);
            if (d.Ship != null)
                set.UnionWith(d.Ship.Targets);
        }
        return set;
    }

    public static void Tick(Session server)
    {
        lock (Gate)
            TickLocked(server);
    }

    private static void TickLocked(Session server)
    {
        double now = Now;
        if (!ReferenceEquals(server.Scene, _scene))
        {
            // Another world: what was known about the last one is gone with it.
            Forget();
            _scene = server.Scene;
            _enteredAt = now;
            _passDone = false;
        }
        if (_toResume == null && MissionSaves.TakeDrones(_enteredAt) is { Count: > 0 } saved)
        {
            _toResume = saved;
            _resumeUntil = now + ResumeSeconds;
            _resumeLate = false;
            Log.Write($"{saved.Count} drone mission(s) from the save to pick up.");
            foreach (var d in All.Where(d => d.Ship == null).ToList())
                Resume(server, d);
        }
        if (_toResume != null && now > _resumeUntil && !_resumeLate)
        {
            // Not there yet (a grid far from the player can come in later): kept until it is, for this world.
            foreach (var s in _toResume)
                Log.Write($"The {s.Kind} drone \"{s.Ship.Name}\" from the save isn't here yet: it picks up its mission when it is.");
            _resumeLate = true;
        }

        Find(server, now);
        while (WGBus.Commands.TryDequeue(out var c))
            Command(c, now);

        var running = All.Where(d => d.Ship != null).Select(d => (IDrone)d.Ship!).ToList();
        foreach (var d in All.ToList())
            Run(server, d, running, now);

        if (now >= _nextPublish)
        {
            _nextPublish = now + 0.25;
            Publish();
        }
        if (now >= _nextList)
        {
            _nextList = now + 1;
            PublishGrindList(server);
        }
    }

    // ------------------------------------------------------------------ finding the cores

    /// <summary>Looks through the grids for cores, a few at a time.</summary>
    private static void Find(Session server, double now)
    {
        if (_gridCursor >= _gridQueue.Count)
        {
            if (now < _nextPass)
                return;
            _nextPass = now + FindSeconds;
            if (_gridQueue.Count > 0 || !_passDone)
                EndPass();
            _gridQueue = Ships(server).Select(s => s.Entity).ToList();
            _gridCursor = 0;
        }
        var watch = Stopwatch.StartNew();
        // A drone from the save: its grid first, not when the pass over every grid in the world gets to it.
        if (_toResume != null && now >= _nextResumeLook)
        {
            // Every 2 s for the first minutes, then every 30 s (a ship that is gone for good costs little).
            _nextResumeLook = now + (_resumeLate ? 30 : FindSeconds);
            foreach (var s in _toResume.ToList())   // (a drone found takes its mission off the list)
                if (SavedShips.Find(server, s.Ship, new HashSet<Entity>()) is { } hit && !All.Any(d => d.Entity == hit.Entity))
                    Visit(server, hit.Entity, now);
        }
        while (_gridCursor < _gridQueue.Count && watch.Elapsed.TotalMilliseconds < FindBudgetMs)
            Visit(server, _gridQueue[_gridCursor++], now);
    }

    /// <summary>Looks for Welder and Grinder Cores on one grid.</summary>
    private static void Visit(Session server, Entity e, double now)
    {
        if (!WorkFinder.Alive(e) || e.TryGet<CubeGridComponent>() is not { } grid)
            return;
        grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
        {
            if (b.Definition == null || b.IsDestroyed || b.Grid != grid)
                return;
            var kind = CoreBlocks.KindOf(b.Definition.Guid);
            if (kind is not (CoreKind.Welder or CoreKind.Grinder))
                return;
            var cell = StatusCores.CellOf(b);
            Found.Add((e, cell));
            var d = All.FirstOrDefault(x => x.Entity == e && x.Core == cell)
                    ?? All.FirstOrDefault(x => x.Kind == kind && x.Core == cell && x.CoreBlock == b);
            if (d == null)
            {
                d = new Drone { Number = _nextNumber++, Kind = kind.Value, Entity = e, Grid = grid, Core = cell };
                All.Add(d);
                Picked(server, d, now);
            }
            d.Entity = e;
            d.Grid = grid;
            d.CoreBlock = b;
        }, false);
    }

    /// <summary>A whole pass over the grids is done: cores not seen in it are gone.</summary>
    private static void EndPass()
    {
        _passDone = true;
        foreach (var d in All.ToList())
        {
            if (Found.Contains((d.Entity, d.Core)) && d.CoreBlock is { IsDestroyed: false })
                continue;
            if (d.Ship != null && !d.Ship.Ended)
                continue;   // it ends itself when it sees its core is gone
            Log.Write($"The {d.Kind} Core on \"{d.Grid.DisplayName}\" is gone.");
            All.Remove(d);
        }
        Found.Clear();
    }

    /// <summary>A core seen for the first time: a ship from the save may have been out, still pushing.</summary>
    private static void Picked(Session server, Drone d, double now)
    {
        Log.Write($"Found a {d.Kind} Core on \"{d.Grid.DisplayName}\" (drone {d.Number}).");
        try
        {
            if (ShipControl.ReleaseLeftover(d.Entity))
                Log.Write($"\"{d.Grid.DisplayName}\" was saved with its controls held; let go of them.");
            WorkGear.StopTools(d.Grid);
        }
        catch (Exception ex)
        {
            Log.Write($"Couldn't let go of \"{d.Grid.DisplayName}\": {ex.Message}");
        }
        Resume(server, d);
    }

    /// <summary>Gives a core its mission from the save just loaded, if there is one for it.</summary>
    private static void Resume(Session server, Drone d)
    {
        if (_toResume == null)
            return;
        foreach (var s in _toResume)
        {
            if (s.Kind != d.Kind || s.Core != d.Core)
                continue;
            if (SavedShips.Find(server, s.Ship, new HashSet<Entity>())?.Entity != d.Entity)
                continue;
            _toResume.Remove(s);
            d.Range = Math.Clamp(s.Range, WGBus.MinRange, WGBus.MaxRange);
            d.Production = s.Production;
            d.Projections = s.Projections;
            // (Saved before a new core waited for its first order: one not told to come home was simply switched on.
            // It goes home and stays, as a new core does, until it is sent out.)
            d.HeldHome = s.Version >= 2 ? s.HeldHome : !(s.Kind == CoreKind.Grinder && s.Grinding);
            d.Done = s.Done;
            d.Trips = s.Trips;
            d.Resume = s.Start != null || s.Dock != null ? s : null;   // (none: it had no home yet)
            if (s.Target != null && SavedShips.Find(server, s.Target, new HashSet<Entity> { d.Entity }) is { } t)
            {
                d.Target = t.Entity;
                d.TargetName = t.Grid.DisplayName.ToString();
                d.Grinding = s.Grinding;
            }
            Log.Write($"Drone {d.Number} \"{d.Grid.DisplayName}\" picks up its mission from the save ({s.Phase}{(d.Target != null ? $", grinding \"{d.TargetName}\"" : "")}).");
            break;
        }
        if (_toResume.Count == 0)
            _toResume = null;
    }

    // ------------------------------------------------------------------ running them

    private static void Run(Session server, Drone d, List<IDrone> running, double now)
    {
        if (d.Ship is { } ship)
        {
            bool failed = false;
            if (!ship.Ended)
            {
                try { ship.Tick(now, running); }
                catch (Exception ex)
                {
                    failed = true;
                    Log.Write($"Drone {d.Number} \"{d.Grid.DisplayName}\" failed: {ex}");
                    try { ship.End($"it stopped after an error: {ex.Message}"); }
                    catch (Exception ex2) { Log.Write($"... and couldn't let go of the ship: {ex2.Message}"); }
                }
            }
            if (ship.Ended)
            {
                bool stopped = failed || ship.Phase == DronePhase.Stopped;
                d.Stopped = stopped;
                // Its home and last order wait for the core to be switched on again.
                try
                {
                    var kept = new DroneSave { Kind = d.Kind, Core = d.Core, HeldHome = d.HeldHome, Version = 2, Kept = true };
                    ship.SaveInto(kept);
                    d.Resume = kept;
                }
                catch (Exception ex)
                {
                    Log.Write($"Drone {d.Number} \"{d.Grid.DisplayName}\": couldn't keep its home ({ex.Message}); it starts from where it is next time.");
                }
                d.Set(stopped ? DronePhase.Stopped : DronePhase.Off, stopped ? "Stopped" : "Switched off", stopped ? "" : "switch its core on to start it", ship.Problem);
                d.Ship = null;
                d.NextTry = now + RetrySeconds;
            }
            return;
        }
        var state = d.CoreBlock is { } core ? Parts.State(core) : PartState.Missing;
        if (state != PartState.Ready)
        {
            d.Stopped = false;   // (its last order stays: switched on again, it carries on with it)
            if (d.Phase != DronePhase.Off || d.Problem != null)
                d.Set(DronePhase.Off, "Switched off", state == PartState.Unfinished ? "" : "switch its core on to start it",
                    state == PartState.Unfinished ? "The core isn't finished or is too damaged - weld it up" : null);
            return;
        }
        if (d.HeldHome && d.Resume == null && !d.Stopped)
        {
            // Never sent out: no home yet, and nothing to do. It leaves the ship alone until it is sent.
            if (d.Phase != DronePhase.Home || d.Problem != null)
                d.Set(DronePhase.Home, "Waiting for orders", d.Kind == CoreKind.Welder
                    ? "press \"Look for work now\" to send it out: where it is then becomes its home"
                    : "pick a grid and press Start grinding: where it is then becomes its home", null);
            return;
        }
        if (d.Stopped || now < d.NextTry || now - _enteredAt < LaunchDelaySeconds)
            return;
        d.NextTry = now + RetrySeconds;
        if (All.FirstOrDefault(o => o != d && o.Entity == d.Entity && o.Ship != null) is { } other)
        {
            d.Set(DronePhase.Waiting, "Can't start", "", $"The {other.Kind} Core on this ship is already flying it: one core at work per ship - switch one off");
            return;
        }
        DroneShip? started = null;
        string? why;
        try
        {
            started = DroneShip.Launch(server, d, running, now, out why, d.Resume);
        }
        catch (Exception ex)
        {
            why = $"it couldn't start: {ex.Message}";
            Log.Write($"Drone {d.Number} \"{d.Grid.DisplayName}\" couldn't start: {ex}");
        }
        if (started != null)
        {
            // (Resume stays: the home it ends with replaces it, and if that can't be read, this one is still there.)
            d.Ship = started;
            running.Add(started);
            return;
        }
        if (d.Problem != why)
            Log.Write($"Drone {d.Number} \"{d.Grid.DisplayName}\" can't start: {why}.");
        d.Set(DronePhase.Waiting, "Can't start", "", why);
    }

    // ------------------------------------------------------------------ commands

    private static Drone? Find(string gridName, Vector3D position, double speed, Cell core) => All
        .Where(d => d.Core == core && d.Grid.DisplayName.ToString() == gridName)
        .Select(d => (d, dist: Vector3D.Distance(d.Entity.Data.GetWorldTransform().Position, position)))
        .Where(x => x.dist < 10 + speed * 2)
        .OrderBy(x => x.dist).Select(x => x.d).FirstOrDefault();

    private static void Command(DroneCommand c, double now)
    {
        var d = All.FirstOrDefault(x => x.Number == c.Drone);
        if (d == null)
        {
            WGBus.Tell("That drone isn't there any more.");
            return;
        }
        switch (c.Kind)
        {
            case CommandKind.SetRange:
                d.Range = Math.Clamp(c.Value, WGBus.MinRange, WGBus.MaxRange);
                break;
            case CommandKind.SetProduction:
                d.Production = c.Value > 0.5;
                break;
            case CommandKind.SetProjections:
                d.Projections = c.Value > 0.5;
                break;
            case CommandKind.SetTarget:
            {
                var target = TargetIds.FirstOrDefault(t => t.Value == c.Target).Key;
                if (target == null || !WorkFinder.Alive(target))
                {
                    WGBus.Tell("That grid isn't there any more.");
                    break;
                }
                d.Target = target;
                d.TargetName = WorkFinder.GridNameOf(target);
                Log.Write($"Drone {d.Number} \"{d.Grid.DisplayName}\": target set to \"{d.TargetName}\".");
                break;
            }
            case CommandKind.StartGrinding:
                if (d.Target == null)
                {
                    WGBus.Tell("Pick a grid to grind first.");
                    break;
                }
                d.Grinding = true;
                SendOut(d, now);   // the blocks it put off too
                Log.Write($"Drone {d.Number} \"{d.Grid.DisplayName}\": start grinding \"{d.TargetName}\".");
                break;
            case CommandKind.StopGrinding:
                d.Grinding = false;
                d.Ship?.GoHome("told to stop grinding", true, now);
                break;
            case CommandKind.ReturnHome:
                d.HeldHome = true;
                d.Ship?.GoHome("told to come home", true, now);
                Log.Write($"Drone {d.Number} \"{d.Grid.DisplayName}\": told to come home and stay.");
                break;
            case CommandKind.LookAgain:
                SendOut(d, now);
                Log.Write($"Drone {d.Number} \"{d.Grid.DisplayName}\": told to look for work.");
                break;
        }
    }

    /// <summary>"Look for work now" / "Start grinding": it goes to work, and where it is now becomes its home - unless it
    /// is out at work, or stopped away from home (then it keeps its home and tries again to get there).</summary>
    private static void SendOut(Drone d, double now)
    {
        d.HeldHome = false;
        if (d.Ship is { Ended: false } ship)
        {
            if (!ship.Flying)
                ship.HomeHere(now);
            ship.LookAgain(now);
        }
        else if (!d.Stopped)
            d.Resume = null;   // not running: its home is where it is when it starts
        d.Stopped = false;
        d.NextTry = 0;
    }

    // ------------------------------------------------------------------ for the pages and the status cores

    private static void Publish()
    {
        var list = new List<DroneStatus>(All.Count);
        foreach (var d in All)
        {
            try
            {
                if (d.Ship is { Ended: false } s)
                {
                    list.Add(s.Status(d));
                    continue;
                }
                ShipControl.Origin(d.Entity, out var at, out double speed);
                Vector3D targetAt = d.Target != null && WorkFinder.Alive(d.Target) ? WorkFinder.Sphere(d.Target).Centre : default;
                bool on = d.CoreBlock is { } core && Parts.State(core) == PartState.Ready;
                list.Add(new DroneStatus(d.Number, d.Kind, d.Grid.DisplayName.ToString(), at, speed, d.Core, d.Phase, d.Since, d.Headline, d.Detail, d.Problem,
                    0, double.NaN, d.Done, 0, Array.Empty<string>(), d.TargetName, targetAt, d.Range, on, d.Grinding, d.Trips, d.Production, d.Projections));
            }
            catch
            {
                // its grid is being unloaded
            }
        }
        WGBus.Fleet = new DroneFleet(list);
    }

    /// <summary>The grids the grinder whose Control page is open could grind.</summary>
    private static void PublishGrindList(Session server)
    {
        if (WGBus.SelectedCore is not { Kind: CoreKind.Grinder } || WGBus.CoreWhere is not { } where)
        {
            WGBus.GrindList = null;
            return;
        }
        var d = Find(where.GridName, where.Position, where.Speed, where.Cell);
        if (d == null)
            return;
        Vector3D home = d.Ship?.HomePosition ?? d.Entity.Data.GetWorldTransform().Position;
        var choices = new List<GrindChoice>();
        foreach (var (e, grid) in Ships(server))
        {
            if (e == d.Entity)
                continue;
            var (centre, radius) = WorkFinder.Sphere(e);
            double dist = Math.Max(0, Vector3D.Distance(centre, home) - radius);
            if (dist > d.Range)
                continue;
            string note = e == d.Ship?.Dock ? "its dock" : IsDrone(e) ? "a drone" : IsStatic(e) ? "a station" : "";
            if (!TargetIds.TryGetValue(e, out int id))
                TargetIds[e] = id = _nextTargetId++;
            choices.Add(new GrindChoice(id, grid.DisplayName.ToString(), dist, Math.Max(0.25, radius * 2 / Math.Sqrt(3)), note, centre));
        }
        foreach (var gone in TargetIds.Keys.Where(k => !WorkFinder.Alive(k)).ToList())
            TargetIds.Remove(gone);
        WGBus.GrindList = new GrindList(d.Grid.DisplayName.ToString(), d.Core, d.Range, choices.OrderBy(c => c.Distance).ToList(), DateTime.UtcNow);
    }

    private static bool IsStatic(Entity e)
    {
        foreach (var c in e.Components)
            if (c is GridPhysicsComponent p && p.GridMotionType == BodyArgs.Motion.Static)
                return true;
        return false;
    }

    // ------------------------------------------------------------------ saves

    public static List<DroneSave> Save()
    {
        lock (Gate)
            return SaveLocked();
    }

    private static List<DroneSave> SaveLocked()
    {
        var list = new List<DroneSave>();
        foreach (var d in All)
        {
            if (!WorkFinder.Alive(d.Entity))
                continue;   // its grid is gone (ground down, merged...): the next pass forgets it
            try
            {
                ShipControl.Origin(d.Entity, out var at, out double speed);
                var s = new DroneSave
                {
                    Version = 2,
                    Kind = d.Kind,
                    Ship = new ShipRef { Name = d.Grid.DisplayName.ToString(), Origin = V3.Of(at), Speed = speed },
                    Core = d.Core,
                    Range = d.Range,
                    Production = d.Production,
                    Projections = d.Projections,
                    Grinding = d.Grinding,
                    HeldHome = d.HeldHome,
                    Phase = d.Ship?.Phase ?? d.Phase,
                    Done = d.Done,
                    Trips = d.Trips,
                };
                if (d.Target != null && WorkFinder.Alive(d.Target))
                {
                    ShipControl.Origin(d.Target, out var tat, out double tspeed);
                    s.Target = new ShipRef { Name = WorkFinder.GridNameOf(d.Target), Origin = V3.Of(tat), Speed = tspeed };
                }
                if (d.Ship != null)
                    d.Ship.SaveInto(s);
                else if (d.Resume is { } kept)
                {
                    // Switched off (or not started yet): the home it had.
                    s.Dock = kept.Dock;
                    s.HomeConnector = kept.HomeConnector;
                    s.Start = kept.Start;
                    s.StartNose = kept.StartNose;
                    s.StartUp = kept.StartUp;
                    s.Reason = kept.Reason;
                    if (kept.Phase != DronePhase.Off)
                        s.Phase = kept.Phase;
                }
                list.Add(s);
            }
            catch (Exception ex)
            {
                Log.Write($"Couldn't save drone {d.Number}: {ex.Message}");
            }
        }
        // Drones from the save the game hasn't loaded yet (far away): their missions are kept for the next load.
        if (_toResume != null)
            list.AddRange(_toResume);
        return list;
    }

    /// <summary>The game is quitting: free the physics shapes. The drones are kept: a save on the way out still needs them.</summary>
    public static void DropProbes()
    {
        lock (Gate)
            foreach (var d in All)
                d.Ship?.End(null, worldGone: true);
    }

    /// <summary>The world is gone: forget its drones.</summary>
    public static void Forget()
    {
        lock (Gate)
            ForgetLocked();
    }

    private static void ForgetLocked()
    {
        DropProbes();
        All.Clear();
        TargetIds.Clear();
        Found.Clear();
        _gridQueue.Clear();
        _gridCursor = 0;
        _scene = null;
        _toResume = null;
    }
}
