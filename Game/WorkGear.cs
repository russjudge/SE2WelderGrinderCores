using System.Reflection;
using Keen.Game2.Simulation.GameSystems.EntityDetection;
using Keen.Game2.Simulation.GameSystems.Ownership;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Movement;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Production.ItemConverters;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.ResourceDistribution.Conveyors;
using Keen.Game2.Simulation.WorldObjects.Items;
using Keen.Game2.Simulation.WorldObjects.Tools;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Mathematics;
using SE2Core;
using AlignStatus = Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.MechanicalBlockCounterpartAlignmentComponent.Status;

namespace SE2WelderGrinderCores.Game;

/// <summary>One ship welder or grinder on the drone.</summary>
internal sealed record ToolPart(IntegrityToolComponent Tool, CubeBlockComponent Block, AreaIntegrityToolEntityDetectorComponent? Area, SphereShapeEntityDetectorComponent? Sphere);

/// <summary>
/// A welder or grinder drone's working parts: its core, its ship welders or grinders, its connectors and cargo.
/// Finds them on the ship and works them through the same calls the game's own controls make. Server scene thread only.
/// </summary>
internal sealed class WorkGear
{
    private const double RetrySeconds = 0.25;

    /// <summary>The area tool's ball (AreaIntegrityToolEntityDetectorComponent._areaDetector), set by the Drones feature.</summary>
    public static FieldInfo? AreaSphereField;

    private readonly Entity _ship;
    private readonly CubeGridComponent _grid;
    private readonly CoreKind _kind;
    private readonly Func<string> _tag;
    private readonly List<ToolPart> _tools = new();
    private readonly List<IntegrityToolComponent> _everyTool = new();
    private readonly List<(ConnectorComponent Connector, MechanicalBlockCounterpartAlignmentComponent? Align, PartState State)> _connectors = new();
    private readonly List<InventoryComponent> _holds = new();       // cargo the conveyors reach, the tools' own too
    private readonly List<InventoryComponent> _toolHolds = new();
    private PartState _toolState, _core = PartState.Missing, _gyros = PartState.Missing, _thrusters = PartState.Missing;
    private bool _toolsUnfed, _noPower;
    private bool? _asked;
    private double _nextToolTry, _nextDockTry;
    private bool _unloadLogged;

    public WorkGear(Entity ship, CubeGridComponent grid, CoreKind kind, Func<string> tag)
    {
        _ship = ship;
        _grid = grid;
        _kind = kind;
        _tag = tag;
    }

    public PartState Core => _core;
    public IReadOnlyList<ToolPart> Tools => _tools;
    public bool HasConnector => _connectors.Count > 0;
    public ConnectorComponent? HomeConnector { get; set; }
    private string ToolName => _kind == CoreKind.Welder ? "ship welder" : "ship grinder";

    /// <summary>Why the core doesn't run, or null when it is on and working.</summary>
    public string? CoreProblem => _core switch
    {
        PartState.Missing => $"The {Kind} Core is gone",
        PartState.Unfinished => $"The {Kind} Core isn't finished or is too damaged - weld it up",
        PartState.Off => $"The {Kind} Core is switched off or has no power",
        _ => null,
    };

    /// <summary>What the ship is missing to fly and work, in the player's words, or null when it can.</summary>
    public string? Problem =>
        (_noPower ? "This ship has no power - charge its batteries, or give it a reactor or solar panels" : null)
        ?? (_gyros switch
        {
            PartState.Missing => "This ship needs a gyroscope",
            PartState.Unfinished => "The gyroscope isn't finished or is too damaged - weld it up",
            PartState.Off => "The gyroscope is switched off or has no power",
            _ => null,
        })
        ?? (_thrusters switch
        {
            PartState.Missing => "This ship needs thrusters",
            PartState.Unfinished => "The thrusters aren't finished or are too damaged - weld them up",
            PartState.Off => "The thrusters are switched off or have no power",
            _ => null,
        })
        ?? (_tools.Count > 0 ? null : _toolState switch
        {
            PartState.Missing => $"This ship needs a {ToolName}",
            PartState.Unfinished => $"The {ToolName} isn't finished or is too damaged - weld it up",
            _ => _toolsUnfed ? $"The {ToolName} gets no power" : $"The {ToolName} is switched off",
        });

    private string Kind => _kind == CoreKind.Welder ? "Welder" : "Grinder";

    public string Describe() =>
        $"{_tools.Count} {ToolName}(s), {(_connectors.Count == 0 ? "no connector" : $"{_connectors.Count} connector(s)")}, {_holds.Count} inventory(ies)";

    /// <summary>Once a second: the blocks may have changed.</summary>
    public void Read()
    {
        _tools.Clear();
        _everyTool.Clear();
        _connectors.Clear();
        _holds.Clear();
        _toolHolds.Clear();
        PartState core = PartState.Missing, tools = PartState.Missing, gyros = PartState.Missing, thrusters = PartState.Missing;
        int wantPower = 0, getPower = 0;
        bool unfed = false, shipOn = _grid.GridIsTurnedOn;
        Guid coreId = CoreBlocks.IdOf(_kind);
        _grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
        {
            if (b.Definition == null || b.IsDestroyed)
                return;
            var state = Parts.State(b);
            if (b.Definition.Guid == coreId)
                core = Parts.Best(core, b);
            var powered = b as PowerableBlockComponent;
            bool wants = shipOn && powered is { Functional: true, Enabled: true };
            if (wants)
            {
                wantPower++;
                if (powered!.Supplied)
                    getPower++;
            }

            IntegrityToolComponent? tool = null;
            AreaIntegrityToolEntityDetectorComponent? area = null;
            ConnectorComponent? connector = null;
            MechanicalBlockCounterpartAlignmentComponent? align = null;
            InventoryComponent? hold = null;
            bool gyro = false, thrust = false;
            foreach (var c in b.Entity.Components)
            {
                switch (c)
                {
                    case IntegrityToolComponent t: tool = t; break;
                    case AreaIntegrityToolEntityDetectorComponent a: area = a; break;
                    case ConnectorComponent k: connector = k; break;
                    case MechanicalBlockCounterpartAlignmentComponent a: align = a; break;
                    case InventoryComponent inv when IsCargo(inv): hold = inv; break;
                    case GyroscopeComponent: gyro = true; break;
                    case ThrusterComponent: thrust = true; break;
                }
            }
            if (gyro)
                gyros = Max(gyros, state);
            if (thrust)
                thrusters = Max(thrusters, state);
            if (tool != null && IsOurKind(tool))
            {
                _everyTool.Add(tool);
                tools = Max(tools, state);
                unfed |= wants && !powered!.Supplied;
                if (state == PartState.Ready)
                    _tools.Add(new ToolPart(tool, b, area, area != null ? AreaSphereField?.GetValue(area) as SphereShapeEntityDetectorComponent : null));
            }
            if (connector != null)
                _connectors.Add((connector, align, state));
            if (hold != null)
            {
                _holds.Add(hold);
                if (tool != null)
                    _toolHolds.Add(hold);
            }
        }, false);
        _core = core;
        _toolState = tools;
        _toolsUnfed = unfed;
        _gyros = gyros;
        _thrusters = thrusters;
        _noPower = wantPower > 0 && getPower == 0;
        // Several tools: the one with the largest reach first, it is the one the drone is placed for.
        _tools.Sort((a, b) => Radius(b).CompareTo(Radius(a)));
        if (HomeConnector != null && !_connectors.Any(c => c.Connector == HomeConnector))
            HomeConnector = null;
    }

    private static PartState Max(PartState a, PartState b) => b > a ? b : a;

    private bool IsOurKind(IntegrityToolComponent tool)
    {
        try
        {
            float change = tool.Definition.IntegrityChange;
            return _kind == CoreKind.Welder ? change > 0 : change < 0;
        }
        catch
        {
            return false;
        }
    }

    private static double Radius(ToolPart t) => t.Sphere?.Definition.QueryRadius ?? 0;

    private static bool IsCargo(InventoryComponent inv)
    {
        var def = inv.Definition;
        return def != null && !def.ExcludeFromCapacityStats && def.WhitelistedItems.Count == 0;
    }

    // ------------------------------------------------------------------ the tools

    /// <summary>The main tool's work ball, measured from the drone's middle, grid local; null if it can't be read.</summary>
    public ToolShape? Shape(Vector3 middle)
    {
        if (_tools.Count == 0 || _tools[0].Sphere is not { } sphere)
            return null;
        WorldTransform ship = _ship.Data.GetWorldTransform();
        Vector3D ball = sphere.GetTransform().Position;
        Vector3 centre = (Vector3)(WorldTransform.TransformInv(ball, ship) - (Vector3D)middle);
        Vector3 block = (Vector3)(WorldTransform.TransformInv(_tools[0].Block.Entity.Data.GetWorldTransform().Position, ship) - (Vector3D)middle);
        Vector3 axis = centre - block;
        if (axis.Length() < 0.2f)
        {
            // The ball sits in the block: go by the way the block faces.
            var forward = _tools[0].Block.Entity.Data.GetWorldTransform().Orientation;
            axis = Vector3.Transform(Vector3.Transform(new Vector3(0, 0, -1), forward), Quaternion.Inverse(ship.Orientation));
        }
        axis = Vector3.Normalize(axis);
        return new ToolShape(centre, sphere.Definition.QueryRadius, axis);
    }

    public bool ToolsOn => _tools.Any(t => t.Tool.IsActive);

    /// <summary>Some tool did something in its last cycle.</summary>
    public bool ToolsWorking => _tools.Any(t => t.Tool.IsWorking);

    /// <summary>Tools on or off; asks again a few times a second until they are.</summary>
    public void SetTools(bool on, double now)
    {
        if (_asked == on && now < _nextToolTry)
            return;
        _asked = on;
        _nextToolTry = now + RetrySeconds;
        foreach (var t in _tools)
            if (t.Tool.IsActive != on)
                t.Tool.TrySetActivation(on);
        if (!on)
            foreach (var t in _everyTool)
                if (t.IsActive)
                    t.TrySetActivation(false);
    }

    /// <summary>Switches off every welder and grinder of a ship nobody is flying.</summary>
    public static bool StopTools(CubeGridComponent grid)
    {
        bool any = false;
        grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
        {
            foreach (var c in b.Entity.Components)
                if (c is IntegrityToolComponent t && t.IsActive)
                {
                    any = true;
                    t.TrySetActivation(false);
                }
        }, false);
        return any;
    }

    /// <summary>The blocks the tools have in reach now, whatever grid they are on.</summary>
    public IEnumerable<Entity> InReach()
    {
        foreach (var t in _tools)
            if (t.Area != null)
                foreach (var e in t.Area.AreaBlocks)
                    yield return e;
    }

    /// <summary>Where the main tool's ball is now, world, and its radius.</summary>
    public (Vector3D Centre, double Radius)? Ball()
    {
        if (_tools.Count == 0 || _tools[0].Sphere is not { } s)
            return null;
        return (s.GetTransform().Position, s.Definition.QueryRadius);
    }

    /// <summary>Who the drone's welder builds for.</summary>
    public IdentityId? Owner()
    {
        if (_tools.Count == 0)
            return null;
        foreach (var c in _tools[0].Tool.Entity.Components)
            if (c is IOwnerProvider o)
                return o.Owner;
        return null;
    }

    // ------------------------------------------------------------------ cargo

    /// <summary>How full it is, percent (by mass); a full tool counts as a full ship.</summary>
    public double CargoPercent()
    {
        double mass = 0, max = 0, fullest = 0;
        foreach (var hold in _holds)
        {
            if (MassOf(hold) is not var (holdMax, holdNow))
                continue;
            mass += holdNow;
            max += holdMax;
        }
        foreach (var hold in _toolHolds)
        {
            if (MassOf(hold) is var (holdMax, holdNow) && holdMax > 0)
                fullest = Math.Max(fullest, holdNow / holdMax);
        }
        return max > 0 ? 100 * Math.Max(mass / max, fullest) : 100;
    }

    /// <summary>A hold's capacity and load, kg; null if its block was removed since the last <see cref="Read"/> (the
    /// game throws on a removed one; the next Read drops it).</summary>
    private static (double Max, double Now)? MassOf(InventoryComponent hold)
    {
        try
        {
            var (max, now) = hold.Mass;
            return ((double)max, (double)now);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>What the cargo takes in all, kg (the holds the parts go in).</summary>
    public double CapacityKg()
    {
        double total = 0;
        foreach (var hold in _holds)
        {
            if (_toolHolds.Contains(hold) && _holds.Count > _toolHolds.Count)
                continue;
            if (MassOf(hold) is var (max, _))
                total += max;
        }
        return total;
    }

    /// <summary>Room left in the cargo, kg.</summary>
    public double FreeKg()
    {
        double free = 0;
        foreach (var hold in _holds)
        {
            if (_toolHolds.Contains(hold) && _holds.Count > _toolHolds.Count)
                continue;
            if (MassOf(hold) is var (max, now))
                free += Math.Max(0, max - now);
        }
        return free;
    }

    /// <summary>How many of an item the drone has aboard.</summary>
    public double Count(ItemDefinition item)
    {
        double n = 0;
        foreach (var hold in _holds)
        {
            try
            {
                foreach (var stack in hold.Items)
                    if (stack.Definition == item)
                        n += (double)stack.Amount;
            }
            catch
            {
                // its block was just removed
            }
        }
        return n;
    }

    public bool Empty => _holds.All(h =>
    {
        try { return h.Items.Length == 0; }
        catch { return true; }
    });

    /// <summary>Everything aboard, to the other side of the connector.</summary>
    /// <param name="ours">This drone's grids and other drones: nothing goes there.</param>
    /// <returns>Why nothing could be moved, or null.</returns>
    public string? Unload(Func<Entity, bool> ours)
    {
        bool any = false, linked = false, moved = false;
        var kinds = new List<ItemDefinition>();
        foreach (var hold in _holds)
        {
            try
            {
                kinds.Clear();
                foreach (var item in hold.Items)
                    if (!kinds.Contains(item.Definition))
                        kinds.Add(item.Definition);
                if (kinds.Count == 0)
                    continue;
                any = true;
                var conveyors = hold.ConveyorSystem;
                if (conveyors == null || !conveyors.IsInventoryRegistered(hold))
                    continue;
                foreach (var kind in kinds)
                {
                    foreach (var target in ConveyorSystemComponent.IterateReachableInventories(hold, kind))
                    {
                        if (ReferenceEquals(target, hold) || GridOf(target) is not Entity grid || ours(grid))
                            continue;
                        linked = true;
                        moved |= (double)hold.TransferByDef(target, kind, null, null, allowPartial: true) > 0;
                        if (!hold.HasItem(kind))
                            break;
                    }
                }
            }
            catch
            {
                // its block (or one on the dock) was just removed: the next pass goes on
            }
        }
        string? problem = !any || moved ? null
            : linked ? "Everything on the dock is full. It goes out again when there is room"
            : "No conveyor leads from its cargo to the dock's (connector - conveyors - containers on both sides). Empty it by hand, or connect them";
        if (problem != null && !_unloadLogged)
            Log.Write($"{_tag()}: can't unload: {problem}");
        _unloadLogged = problem != null;
        return problem;
    }

    /// <summary>Takes up to <paramref name="want"/> of an item from the dock, through the conveyors.</summary>
    /// <returns>How many came aboard.</returns>
    public double Load(ItemDefinition item, double want, Func<Entity, bool> ours)
    {
        double got = 0;
        foreach (var hold in _holds)
        {
            if (_toolHolds.Contains(hold) && _holds.Count > _toolHolds.Count)
                continue;   // into the cargo; the welder takes from there
            try
            {
                var conveyors = hold.ConveyorSystem;
                if (conveyors == null || !conveyors.IsInventoryRegistered(hold))
                    continue;
                // Where the item can come from: against the conveyors' direction, holding some (as the game pulls).
                foreach (var source in ConveyorSystemComponent.IterateReachableInventories(hold, item, followEdgeDirection: false, mustContainTheItem: true))
                {
                    if (want - got < 0.5)
                        return got;
                    if (ReferenceEquals(source, hold) || GridOf(source) is not Entity grid || ours(grid) || !source.HasItem(item))
                        continue;
                    int n = (int)Math.Floor(want - got);
                    if (n <= 0)
                        return got;
                    got += (double)source.TransferByDef(hold, item, null, (FixedPoint)n, allowPartial: true);
                }
            }
            catch
            {
                // its block (or one on the dock) was just removed: the next pass goes on
            }
        }
        return got;
    }

    /// <summary>For the log: how many inventories on other grids its cargo reaches through the conveyors, and how much
    /// of each item they hold.</summary>
    public (int Inventories, Dictionary<ItemDefinition, double> Holding) DockStock(IEnumerable<ItemDefinition> items, Func<Entity, bool> ours)
    {
        var seen = new HashSet<InventoryComponent>();
        var holding = new Dictionary<ItemDefinition, double>();
        foreach (var item in items)
        {
            double total = 0;
            var counted = new HashSet<InventoryComponent>();
            foreach (var hold in _holds)
            {
                try
                {
                    var conveyors = hold.ConveyorSystem;
                    if (conveyors == null || !conveyors.IsInventoryRegistered(hold))
                        continue;
                    foreach (var source in ConveyorSystemComponent.IterateReachableInventories(hold, item, followEdgeDirection: false))
                    {
                        if (ReferenceEquals(source, hold) || GridOf(source) is not Entity grid || ours(grid) || !counted.Add(source))
                            continue;
                        seen.Add(source);
                        total += (double)source.CountItem(item);
                    }
                }
                catch
                {
                    // a block just removed
                }
            }
            holding[item] = total;
        }
        return (seen.Count, holding);
    }

    /// <summary>The dock's production blocks the drone reaches through the connector.</summary>
    public List<ItemConverterComponent> DockFactories(Func<Entity, bool> ours)
    {
        var found = new List<ItemConverterComponent>();
        var seen = new HashSet<Entity>();
        foreach (var c in _connectors)
        {
            if (!c.Connector.IsConnected || c.Connector.GetConnectedRoot() is not Entity root)
                continue;
            if (root.TryGet<CubeGridComponent>() is not { } dock)
                continue;
            foreach (var g in dock.GetAllGridsInShip().Append(root).Distinct())
            {
                if (!seen.Add(g) || ours(g) || g.TryGet<CubeGridComponent>() is not { } grid)
                    continue;
                grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
                {
                    if (b.IsDestroyed || Parts.State(b) != PartState.Ready)
                        return;
                    foreach (var comp in b.Entity.Components)
                        if (comp is ItemConverterComponent conv)
                            found.Add(conv);
                }, false);
            }
        }
        return found;
    }

    public static Entity? GridOf(InventoryComponent inventory)
    {
        foreach (var c in inventory.Entity.Components)
            if (c is CubeBlockComponent block)
                return block.Grid?.Entity;
        return null;
    }

    // ------------------------------------------------------------------ dock

    public ConnectorComponent? Holding
    {
        get
        {
            foreach (var c in _connectors)
                if (c.Connector.IsConnected)
                    return c.Connector;
            return null;
        }
    }

    public Vector3D LocalOf(ConnectorComponent connector) =>
        WorldTransform.TransformInv(connector.Entity.Data.GetWorldTransform().Position, _ship.Data.GetWorldTransform());

    public ConnectorComponent? ConnectorAt(Vector3D local)
    {
        ConnectorComponent? best = null;
        double bestDist = 0.3;
        foreach (var c in _connectors)
        {
            double d = Vector3D.Distance(LocalOf(c.Connector), local);
            if (d < bestDist)
                (bestDist, best) = (d, c.Connector);
        }
        return best;
    }

    public void Undock(double now)
    {
        if (now < _nextDockTry)
            return;
        _nextDockTry = now + RetrySeconds;
        foreach (var c in _connectors)
            if (c.Connector.IsConnected)
                c.Connector.RequestDisconnect();
    }

    public void TryDock(double now)
    {
        if (now < _nextDockTry)
            return;
        _nextDockTry = now + RetrySeconds;
        foreach (var (connector, align, state) in _connectors)
        {
            if (state != PartState.Ready || connector.IsConnected || (HomeConnector != null && connector != HomeConnector))
                continue;
            if (align != null && (align.CurrentStatus & AlignStatus.Aligning) == 0)
                align.RequestStartAligning();
            connector.RequestConnect();
        }
    }

    public void StopDocking()
    {
        foreach (var (connector, align, _) in _connectors)
            if (align != null && !connector.IsConnected && (align.CurrentStatus & AlignStatus.Aligning) != 0)
                align.RequestStopAligning();
    }
}
