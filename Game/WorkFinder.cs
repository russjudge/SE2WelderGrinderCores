using Keen.Game2.Simulation.GameSystems.BlockPlacement;
using Keen.Game2.Simulation.GameSystems.BlockPlacement.Projections;
using Keen.Game2.Simulation.GameSystems.Ownership;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.Items;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.ObjectBuilders;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Memory;
using SE2Core;

namespace SE2WelderGrinderCores.Game;

internal enum JobKind { Repair, Build, Grind }

/// <summary>One block to weld, build from a projection, or grind.</summary>
internal sealed class Job
{
    public required JobKind Kind { get; init; }
    /// <summary>The block's grid, or the projection's entity.</summary>
    public required Entity Owner { get; init; }
    public CubeBlockComponent? Block { get; init; }
    public GridProjectionAABBComponent? Projection { get; init; }
    public int SubGrid { get; init; }
    public Vector3I Cell { get; init; }
    public required CubeBlockDefinition Definition { get; init; }
    public required WorkSpot Spot { get; set; }
    /// <summary>How far in from the outside of its grid, metres: the welder builds deep ones first, the grinder takes
    /// shallow ones first.</summary>
    public double Depth { get; init; }
    public required string Name { get; init; }
    public required string GridName { get; init; }
    /// <summary>The parts it still needs (welder).</summary>
    public List<(ItemDefinition Item, double Amount)> Missing { get; init; } = new();
    public (Entity, int, Vector3I) Key => (Owner, SubGrid, Cell);
    public string Describe() => $"{Name} on \"{GridName}\"";
}

/// <summary>
/// Finds the work: damaged or unfinished blocks and unbuilt projected blocks within a drone's range (welder), and
/// the blocks of the grids it was told to grind (grinder). Server scene thread only.
/// </summary>
internal static class WorkFinder
{
    private static readonly Dictionary<Guid, string> Names = new();
    private static bool _creativeFailed;
    private static readonly Dictionary<(Entity, int), BoundingBox> ProjectionShapes = new();

    public static string NameOf(CubeBlockDefinition def)
    {
        if (!Names.TryGetValue(def.Guid, out var name))
        {
            try { name = def.UIData.Name.EvaluateText(); }
            catch { name = null; }
            Names[def.Guid] = name = string.IsNullOrWhiteSpace(name) ? "block" : name;
        }
        return name;
    }

    public static string NameOf(ItemDefinition item)
    {
        try
        {
            string n = item.DisplayName.EvaluateText();
            return string.IsNullOrWhiteSpace(n) ? item.Guid.ToString() : n;
        }
        catch
        {
            return item.Guid.ToString();
        }
    }

    public static string GridNameOf(Entity grid) => grid.TryGet<CubeGridComponent>()?.DisplayName.ToString() ?? "a grid";

    /// <summary>The grid's middle and the radius of the ball round it, world.</summary>
    public static (Vector3D Centre, double Radius) Sphere(Entity grid)
    {
        if (!grid.Data.TryGet<BoundingBoxData>(out var bb))
            return (grid.Data.GetWorldTransform().Position, 1);
        Vector3 half = (bb.BoundingBox.Max - bb.BoundingBox.Min) * 0.5f;
        return (WorldTransform.Transform((Vector3D)(bb.BoundingBox.Min + half), grid.Data.GetWorldTransform()), half.Length());
    }

    // ------------------------------------------------------------------ welder

    /// <summary>Damaged and unfinished blocks on grids within <paramref name="range"/> of <paramref name="home"/>.</summary>
    /// <param name="skip">Grids not to touch: the drone itself, other drones, what the grinders are taking apart.</param>
    public static void Repairs(Session server, Vector3D home, double range, Func<Entity, bool> skip, List<Job> into)
    {
        foreach (var (entity, grid) in ServerDrones.Ships(server))
        {
            if (skip(entity))
                continue;
            var (centre, radius) = Sphere(entity);
            if (Vector3D.Distance(centre, home) > range + radius)
                continue;
            WorldTransform wt = entity.Data.GetWorldTransform();
            string gridName = grid.DisplayName.ToString();
            BoundingBoxI cells = default;
            bool haveCells = false;
            grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
            {
                if (b.Definition == null || b.IsDestroyed || b.Grid != grid)
                    return;
                if (!haveCells)
                {
                    cells = b.AABB;
                    haveCells = true;
                }
                else
                    cells.Include(b.AABB);
                if (b.EffectiveBuildProgress >= 0.9999f)
                    return;
                BoundingBox local = CubeGridCoords.GridToLocal(b.AABB);
                Vector3D at = CubeGridCoords.LocalToWorld((local.Min + local.Max) * 0.5f, wt);
                if (Vector3D.Distance(at, home) > range)
                    return;
                into.Add(RepairOf(entity, b, wt, centre, radius, gridName));
            }, false);
        }
    }

    /// <summary>The world is in creative mode for everyone: welding takes no parts (what the game's welders check).</summary>
    public static bool CreativeWorld(Session server)
    {
        try { return server.Get<Keen.Game2.Simulation.GameSystems.Player.GameModeSessionComponent>()?.CreativeGlobal == true; }
        catch (Exception ex)
        {
            if (!_creativeFailed)
                SE2Core.Log.Write($"Can't tell whether the world is in creative mode ({ex.GetType().Name}: {ex.Message}): drones load parts as in survival.");
            _creativeFailed = true;
            return false;
        }
    }

    private static readonly HashSet<string> ShapesLogged = new();
    // A block's shape about its middle depends only on what it is and which way it is turned.
    private static readonly Dictionary<(CubeBlockDefinition, IntegerOrientation), (Vector3 Centre, Vector3 Half)[]> Shapes = new();

    /// <summary>What the block's model fills (the game's occupied cell groups), as boxes about the middle of its
    /// <paramref name="local"/> box, grid axes, metres; its whole box if that can't be read or has many pieces.</summary>
    internal static (Vector3 Centre, Vector3 Half)[] ShapeOf(CubeBlockComponent b, BoundingBox local)
    {
        var key = (b.Definition, b.BlockOrientation);
        if (Shapes.TryGetValue(key, out var known))
            return known;
        var shape = ReadShape(b, local);
        if (Shapes.Count > 2000)
            Shapes.Clear();
        Shapes[key] = shape;
        return shape;
    }

    private static (Vector3 Centre, Vector3 Half)[] ReadShape(CubeBlockComponent b, BoundingBox local)
    {
        Vector3 mid = (local.Min + local.Max) * 0.5f;
        var whole = new[] { (Vector3.Zero, (local.Max - local.Min) * 0.5f) };
        try
        {
            var boxes = new List<(Vector3, Vector3)>();
            foreach (BoundingBoxI cells in b.GetTransformedOccupiedCellGroups())
            {
                BoundingBox box = CubeGridCoords.GridToLocal(cells);
                boxes.Add(((box.Min + box.Max) * 0.5f - mid, (box.Max - box.Min) * 0.5f));
                if (boxes.Count > 24)
                    return whole;
            }
            if (boxes.Count == 0)
                return whole;
            // Once per kind of block that doesn't fill its box, the shape it was taken as (so it can be checked).
            string name = NameOf(b.Definition);
            float filled = boxes.Sum(x => 8 * x.Item2.X * x.Item2.Y * x.Item2.Z), all = 8 * whole[0].Item2.X * whole[0].Item2.Y * whole[0].Item2.Z;
            Vector3 size = local.Max - local.Min;
            if ((filled < all * 0.9f || Math.Min(size.X, Math.Min(size.Y, size.Z)) < 1) && ShapesLogged.Count < 40 && ShapesLogged.Add(name))
                Log.Write($"Block shape: {name} is {size.X:0.00} x {size.Y:0.00} x {size.Z:0.00} m and fills {100 * filled / Math.Max(all, 1e-6f):0}% of that in {boxes.Count} piece(s): " +
                          string.Join("; ", boxes.Take(4).Select(x => $"{2 * x.Item2.X:0.00} x {2 * x.Item2.Y:0.00} x {2 * x.Item2.Z:0.00} at ({x.Item1.X:0.00}, {x.Item1.Y:0.00}, {x.Item1.Z:0.00})")) + ".");
            return boxes.ToArray();
        }
        catch (Exception ex)
        {
            if (ShapesLogged.Add("!failed"))
                Log.Write($"Block shape: couldn't read the cells of {NameOf(b.Definition)}, so blocks are taken as filling their box: {ex.Message}");
            return whole;
        }
    }

    /// <summary>A job to weld up one block (unfinished or damaged).</summary>
    public static Job RepairOf(Entity entity, CubeBlockComponent b)
    {
        var (centre, radius) = Sphere(entity);
        return RepairOf(entity, b, entity.Data.GetWorldTransform(), centre, radius, GridNameOf(entity));
    }

    private static Job RepairOf(Entity entity, CubeBlockComponent b, WorldTransform wt, Vector3D centre, double radius, string gridName)
    {
        BoundingBox local = CubeGridCoords.GridToLocal(b.AABB);
        Vector3D at = CubeGridCoords.LocalToWorld((local.Min + local.Max) * 0.5f, wt);
        // What the rest of the build takes (as the game's welder works it out), less the parts already put into the block.
        var need = new Dictionary<ItemDefinition, double>();
        using (Buffer<ItemAmount> buf = default)
        {
            b.Definition.GetItemsForProgress(buf, b.EffectiveBuildProgress, 1f, false, false);
            for (int i = 0; i < buf.Count; i++)
                need[buf[i].Item] = need.GetValueOrDefault(buf[i].Item) + (double)buf[i].Amount;
        }
        var missing = new List<(ItemDefinition, double)>();
        foreach (var (item, amount) in need)
        {
            double left = amount - (double)b.CountPrepaidItem(item);
            if (left > 0.001)
                missing.Add((item, left));
        }
        Vector3 size = local.Max - local.Min;
        return new Job
        {
            Kind = JobKind.Repair,
            Owner = entity,
            Block = b,
            Cell = b.GetFirstOccupiedCell(),
            Definition = b.Definition,
            Spot = new WorkSpot(at, Math.Max(size.X, Math.Max(size.Y, size.Z)) * 0.5, wt.Orientation, centre, radius, false) { Shape = ShapeOf(b, local) },
            Name = NameOf(b.Definition),
            GridName = gridName,
            Missing = missing,
        };
    }

    /// <summary>The real block a projected one became when the welder placed it (it starts barely built), as a job to
    /// weld it up; null if it can't be found. Looked for on the projection's grid, then on <paramref name="near"/>.</summary>
    public static Job? Placed(Session server, Job job, IEnumerable<Entity> near)
    {
        if (job.Kind != JobKind.Build)
            return null;
        try
        {
            var grids = new List<Entity>();
            if (server.Get<GridProjectionsSessionComponent>() is { } projections && job.Projection is { } p && Parent(projections, p) is { } parent)
                grids.Add(parent.Entity);
            grids.AddRange(near);
            foreach (var e in grids.Distinct())
            {
                if (!Alive(e) || e.TryGet<CubeGridComponent>() is not { } grid)
                    continue;
                Vector3I cell = CubeGridCoords.WorldToGrid(job.Spot.Centre, e.Data.GetWorldTransform());
                if (grid.GetBlock(cell)?.TryGet<CubeBlockComponent>() is { IsDestroyed: false, Definition: { } def } b && def.Guid == job.Definition.Guid)
                    return RepairOf(e, b);
            }
        }
        catch
        {
            // a projection or grid that went away meanwhile
        }
        return null;
    }

    /// <summary>Unbuilt blocks of projections within <paramref name="range"/> of <paramref name="home"/>.</summary>
    public static void Builds(Session server, Vector3D home, double range, List<Job> into)
    {
        var projections = server.Get<GridProjectionsSessionComponent>();
        if (projections == null)
            return;
        var alive = new HashSet<(Entity, int)>();
        foreach (var p in projections.Projections)
        {
            var bundle = p.CurrentProjection;
            if (bundle == null || bundle.Roots == 0)
                continue;
            BoundingBoxD box = p.AggregatedWorldBoundingBox;
            Vector3D centre = box.Center;
            double radius = (box.Max - box.Min).Length() * 0.5;
            if (Vector3D.Distance(centre, home) > range + radius)
                continue;
            Entity owner = p.Entity;
            WorldTransform root = owner.Data.GetWorldTransform();
            string gridName = Parent(projections, p) is { } parent ? GridNameOf(parent.Entity) : "a projection";
            for (int gi = 0; gi < bundle.Roots; gi++)
            {
                WorldTransform gridWorld = bundle.GetWorldTransform(gi, root);
                Span<EntityObjectBuilder> blocks = bundle.RootBuilders[gi].TryGetDirectChilds();
                var key = (owner, gi);
                alive.Add(key);
                var parts = new List<(CubeBlockDefinition Def, BoundingBox Local, Vector3I Cell)>(blocks.Length);
                for (int i = 0; i < blocks.Length; i++)
                {
                    var eob = blocks[i];
                    CubeBlockDefinition def;
                    RelativeTransform transform;
                    try
                    {
                        def = eob.Definition<CubeBlockComponent, CubeBlockDefinition>();
                        transform = eob.GetChildTransform();
                    }
                    catch
                    {
                        continue;
                    }
                    if (def == null)
                        continue;
                    BoundingBox local = BoundingBox.CreateInvalid();
                    Vector3I first = default;
                    bool any = false;
                    foreach (BoundingBoxI cells in def.GetTransformedOccupiedCellGroups(transform))
                    {
                        if (!any)
                            first = cells.Min;
                        any = true;
                        local = local.Include(CubeGridCoords.GridToLocal(cells));
                    }
                    if (any)
                        parts.Add((def, local, first));
                }
                // The whole shape as first seen, so blocks inside stay "inside" while the outside isn't built yet.
                var shape = ProjectionShapes.TryGetValue(key, out var known) ? known : BoundingBox.CreateInvalid();
                foreach (var part in parts)
                    shape = shape.Include(part.Local);
                ProjectionShapes[key] = shape;
                foreach (var (def, local, cell) in parts)
                {
                    Vector3 mid = (local.Min + local.Max) * 0.5f;
                    Vector3D at = CubeGridCoords.LocalToWorld(mid, gridWorld);
                    if (Vector3D.Distance(at, home) > range)
                        continue;
                    var missing = new List<(ItemDefinition, double)>();
                    foreach (var item in def.Items)
                        missing.Add((item.Item, (double)item.Amount));
                    Vector3 size = local.Max - local.Min;
                    into.Add(new Job
                    {
                        Kind = JobKind.Build,
                        Owner = owner,
                        Projection = p,
                        SubGrid = gi,
                        Cell = cell,
                        Definition = def,
                        Spot = new WorkSpot(at, Math.Max(size.X, Math.Max(size.Y, size.Z)) * 0.5, gridWorld.Orientation, centre, radius, true) { Shape = [(Vector3.Zero, size * 0.5f)] },
                        Depth = Inside(shape, mid),
                        Name = NameOf(def),
                        GridName = gridName,
                        Missing = missing,
                    });
                }
            }
        }
        foreach (var gone in ProjectionShapes.Keys.Where(k => !alive.Contains(k)).ToList())
            ProjectionShapes.Remove(gone);
    }

    private static CubeGridComponent? Parent(GridProjectionsSessionComponent projections, GridProjectionAABBComponent p)
    {
        try { return projections.TryGetParentGrid(p.Source); }
        catch { return null; }
    }

    /// <summary>How far a point is inside a box: to its nearest face.</summary>
    private static double Inside(BoundingBox box, Vector3 p) =>
        Math.Max(0, Math.Min(Math.Min(Math.Min(p.X - box.Min.X, box.Max.X - p.X), Math.Min(p.Y - box.Min.Y, box.Max.Y - p.Y)), Math.Min(p.Z - box.Min.Z, box.Max.Z - p.Z)));

    /// <summary>Whether the projection still has an unbuilt block there.</summary>
    public static bool StillProjected(Job job)
    {
        try
        {
            var p = job.Projection;
            if (p == null || !p.Entity.Scene.IsEntityAlive(p.Entity.Data))
                return false;
            var bundle = p.CurrentProjection;
            if (bundle == null || job.SubGrid >= bundle.Roots)
                return false;
            return p.TryGetBlockAt(job.SubGrid, job.Cell).HasValue;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Whether the welder's owner could build that projected block now (it is attached to something, and the
    /// room is free).</summary>
    public static BuildResultEnum CanBuild(Session server, Job job, IdentityId owner)
    {
        try
        {
            var projections = server.Get<GridProjectionsSessionComponent>();
            var p = job.Projection;
            if (projections == null || p == null || p.TryGetBlockAt(job.SubGrid, job.Cell) is not { } child)
                return BuildResultEnum.FailedUnsupported;
            return projections.CanMaterializeBlock(p.Source, child, owner);
        }
        catch
        {
            return BuildResultEnum.FailedUnsupported;
        }
    }

    /// <summary>Whether a repair is finished (or its block is gone).</summary>
    /// <summary>The block is no longer there. Destroyed by damage sets IsDestroyed; taken apart doesn't: the game removes a
    /// block whose build progress reaches 0 and leaves the component behind with IsDestroyed false.</summary>
    public static bool Gone(CubeBlockComponent? b)
    {
        if (b is null || b.IsDestroyed || b.BuildProgress <= 0)
            return true;
        return !Alive(b.Entity);
    }

    public static bool Repaired(Job job) => job.Block is not { } b || b.IsDestroyed || b.EffectiveBuildProgress >= 0.9999f;

    /// <summary>How far along a job is, 0..1, to see whether the welder gets anywhere.</summary>
    public static double Progress(Job job) => job.Kind switch
    {
        JobKind.Build => StillProjected(job) ? 0 : 1,
        // Grinding takes a block apart (its build progress, which is where its parts come off) and wears its health. Not
        // EffectiveBuildProgress: that is 0 as soon as the health is down to where the block would break, and a wreck's
        // blocks are often there already - ground for a minute, it showed no change at all.
        JobKind.Grind => Gone(job.Block) ? 1 : 1 - 0.5 * (job.Block!.BuildProgress + Math.Clamp(job.Block.HealthIntegrity, 0, 1)),
        _ => job.Block is { IsDestroyed: false } r ? r.EffectiveBuildProgress : 1,
    };

    /// <summary>Grinding: how much of the block is taken apart (for the status).</summary>
    public static double TakenApart(Job job) => Gone(job.Block) ? 1 : 1 - job.Block!.BuildProgress;

    public static bool Done(Job job) => job.Kind switch
    {
        JobKind.Build => !StillProjected(job),
        JobKind.Grind => Gone(job.Block) || !Alive(job.Owner),
        _ => Repaired(job),
    };

    public static bool Alive(Entity e)
    {
        try { return e.Scene.IsEntityAlive(e.Data); }
        catch { return false; }
    }

    // ------------------------------------------------------------------ grinder

    /// <summary>Every block of the grids being ground.</summary>
    public static void Grinds(IEnumerable<Entity> targets, List<Job> into)
    {
        foreach (var entity in targets)
        {
            if (!Alive(entity) || entity.TryGet<CubeGridComponent>() is not { } grid)
                continue;
            var (centre, radius) = Sphere(entity);
            WorldTransform wt = entity.Data.GetWorldTransform();
            string gridName = grid.DisplayName.ToString();
            var blocks = new List<CubeBlockComponent>();
            BoundingBoxI cells = default;
            grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
            {
                if (b.Definition == null || b.IsDestroyed || b.Grid != grid)
                    return;
                if (blocks.Count == 0)
                    cells = b.AABB;
                else
                    cells.Include(b.AABB);
                blocks.Add(b);
            }, false);
            BoundingBox shape = CubeGridCoords.GridToLocal(cells);
            foreach (var b in blocks)
            {
                BoundingBox local = CubeGridCoords.GridToLocal(b.AABB);
                Vector3 mid = (local.Min + local.Max) * 0.5f;
                Vector3 size = local.Max - local.Min;
                into.Add(new Job
                {
                    Kind = JobKind.Grind,
                    Owner = entity,
                    Block = b,
                    Cell = b.GetFirstOccupiedCell(),
                    Definition = b.Definition,
                    Spot = new WorkSpot(CubeGridCoords.LocalToWorld(mid, wt), Math.Max(size.X, Math.Max(size.Y, size.Z)) * 0.5, wt.Orientation, centre, radius, false) { Shape = ShapeOf(b, local) },
                    Depth = Inside(shape, mid),
                    Name = NameOf(b.Definition),
                    GridName = gridName,
                });
            }
        }
    }

    /// <summary>The grids that touch a grid, and those docked to it (they come with it when it moves).</summary>
    public static HashSet<Entity> Attached(Entity grid)
    {
        var set = new HashSet<Entity> { grid };
        try
        {
            if (grid.TryGet<CubeGridComponent>() is { } g)
                foreach (var e in g.GetAllGridsInShip())
                    set.Add(e);
        }
        catch { }
        return set;
    }
}
