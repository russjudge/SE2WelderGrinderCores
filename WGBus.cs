using System.Collections.Concurrent;
using Keen.VRage.Library.Mathematics;

namespace SE2WelderGrinderCores;

/// <summary>An asteroid as the look-ahead sees it: a stable key, and the sphere the rock fits in (world centre, radius in
/// metres). Until it is <paramref name="Measured"/> that sphere is only a generous guess.</summary>
internal readonly record struct AsteroidInfo(string Key, Vector3D Center, double Radius, bool Measured = true);

/// <summary>Which of the plugin's blocks something is.</summary>
internal enum CoreKind { Welder, Grinder, Status }

/// <summary>What a drone is doing.</summary>
internal enum DronePhase
{
    /// <summary>Its core is switched off (or it has never been switched on).</summary>
    Off,
    /// <summary>At home with nothing to do: waiting for damage or a projection to work on (welder), or a target (grinder).</summary>
    Home,
    /// <summary>At home, can't go out: missing parts, a part of the ship, power...</summary>
    Waiting,
    Undocking,
    Travelling,
    Approaching,
    Working,
    Leaving,
    Returning,
    Docking,
    Loading,
    Unloading,
    /// <summary>Gave up where it is: the player has to fly it.</summary>
    Stopped,
}

/// <summary>Colours as the player types them.</summary>
internal static class Colors
{
    /// <summary>Parses "#RRGGBB" or "RRGGBB".</summary>
    public static bool TryParse(string? hex, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (hex == null)
            return false;
        string s = hex.Trim().TrimStart('#');
        if (s.Length != 6 || !int.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out int v))
            return false;
        r = (byte)(v >> 16);
        g = (byte)(v >> 8);
        b = (byte)v;
        return true;
    }
}

/// <summary>What one welder or grinder drone is doing, for its Control page and the status cores. Immutable snapshot.</summary>
/// <param name="Number">The server's number for it while the world is loaded: 1, 2...</param>
/// <param name="GridName">The ship's name; with <paramref name="Position"/> and <paramref name="Core"/>, how the client finds it.</param>
/// <param name="Position">Where its grid's origin is.</param>
/// <param name="Core">Its core block's cell.</param>
/// <param name="Since">When it got into this phase.</param>
/// <param name="Problem">Why it can't work or go on, in the player's words; null if nothing is wrong.</param>
/// <param name="Done">Blocks repaired or built (welder) / ground down (grinder) since it was switched on.</param>
/// <param name="Left">Blocks it knows still need work.</param>
/// <param name="Unreachable">Blocks it couldn't get to or work on, with why: "Light Armor Block on Base (3, 1, -2): no way in".</param>
/// <param name="Target">The grinder's target grid, or "".</param>
/// <param name="TargetPosition">Where that grid is, for a GPS marker.</param>
/// <param name="Enabled">Its core is switched on.</param>
/// <param name="Grinding">A grinder has been told to grind its target (and keeps at it until the grid is gone).</param>
/// <param name="Trips">Loads it brought home (grinder) or fetched (welder).</param>
/// <param name="Production">Welder: it may have the dock's assemblers make missing parts.</param>
/// <param name="Projections">Welder: it finishes projections too.</param>
internal sealed record DroneStatus(
    int Number,
    CoreKind Kind,
    string GridName,
    Vector3D Position,
    double Speed,
    Cell Core,
    DronePhase Phase,
    DateTime Since,
    string Headline,
    string Detail,
    string? Problem,
    double CargoPercent,
    double FuelPercent,
    int Done,
    int Left,
    IReadOnlyList<string> Unreachable,
    string Target,
    Vector3D TargetPosition,
    double Range,
    bool Enabled,
    bool Grinding,
    int Trips,
    bool Production,
    bool Projections)
{
    /// <summary>Away from home.</summary>
    public bool Out => Phase is DronePhase.Undocking or DronePhase.Travelling or DronePhase.Approaching or DronePhase.Working
        or DronePhase.Leaving or DronePhase.Returning or DronePhase.Docking;

    public string Line => Detail.Length == 0 ? Headline : $"{Headline} - {Detail}";
}

/// <summary>All welder and grinder drones the server knows. Immutable snapshot.</summary>
internal sealed record DroneFleet(IReadOnlyList<DroneStatus> Drones)
{
    public static readonly DroneFleet None = new(Array.Empty<DroneStatus>());

    /// <summary>The drone whose core is at this cell of this ship. Its name and place are all the two sides of the game
    /// have in common: the client sees a moving ship a little later than the server.</summary>
    public DroneStatus? Find(string gridName, Vector3D position, Cell core) => Drones
        .Where(d => d.GridName == gridName && d.Core == core && Vector3D.Distance(d.Position, position) < 5 + d.Speed * 0.5)
        .MinBy(d => Vector3D.Distance(d.Position, position));
}

/// <summary>A grid a grinder could be set on, for its Control page.</summary>
/// <param name="Id">The server's number for it, for the command that picks it.</param>
/// <param name="Distance">From the grinder's home, metres.</param>
/// <param name="Size">Across, metres.</param>
/// <param name="Note">"its dock", "a station", "another drone"... or "".</param>
internal sealed record GrindChoice(int Id, string Name, double Distance, double Size, string Note, Vector3D Position);

/// <summary>The grids in reach of one grinder drone. Published by the server tick while that grinder's page is open.</summary>
internal sealed record GrindList(string GridName, Cell Core, double Range, IReadOnlyList<GrindChoice> Choices, DateTime At);

internal enum CommandKind
{
    /// <summary>How far from home it may work: <see cref="DroneCommand.Value"/> metres.</summary>
    SetRange,
    /// <summary>Grinder: grind the grid <see cref="DroneCommand.Target"/> (an id from <see cref="GrindList"/>).</summary>
    SetTarget,
    /// <summary>Grinder: go and grind the target until it is gone.</summary>
    StartGrinding,
    /// <summary>Grinder: stop grinding, go home.</summary>
    StopGrinding,
    /// <summary>Come home now and stay there until the core is switched off and on again.</summary>
    ReturnHome,
    /// <summary>Welder: look for work now, and try the blocks it gave up on again.</summary>
    LookAgain,
    /// <summary>Welder: whether it may have the dock's assemblers make the parts it lacks (<see cref="DroneCommand.Value"/> 1 or 0).</summary>
    SetProduction,
    /// <summary>Welder: whether it finishes projections (<see cref="DroneCommand.Value"/> 1 or 0).</summary>
    SetProjections,
}

/// <summary>UI -> server tick: something for drone number <paramref name="Drone"/> (as <see cref="DroneStatus.Number"/>).</summary>
internal readonly record struct DroneCommand(CommandKind Kind, int Drone, double Value = 0, int Target = 0);

/// <summary>Something to tell the player that isn't about one drone.</summary>
internal sealed record Notice(string Text, DateTime At)
{
    public static readonly Notice None = new("", DateTime.MinValue);
}

/// <summary>
/// Hand-off points between the three threads involved:
///  - UI thread (the Control page panels) posts commands and reads <see cref="Fleet"/> and <see cref="GrindList"/>;
///  - client scene tick finds the client's grids for the panels;
///  - server scene tick flies the drones and runs the status cores.
/// Everything here is either a concurrent queue or an immutable snapshot swapped atomically.
/// </summary>
internal static class WGBus
{
    public const double MaxRange = 300, MinRange = 20, DefaultRange = 150;

    public static readonly ConcurrentQueue<DroneCommand> Commands = new();

    private static volatile DroneFleet _fleet = DroneFleet.None;
    private static volatile Notice _notice = Notice.None;
    private static volatile GrindList? _grindList;

    /// <summary>Published by the server tick.</summary>
    public static DroneFleet Fleet { get => _fleet; set => _fleet = value; }

    /// <summary>The grids the grinder whose page is open could grind. Published by the server tick.</summary>
    public static GrindList? GrindList { get => _grindList; set => _grindList = value; }

    /// <summary>The last thing to tell the player (client or server tick).</summary>
    public static Notice Notice => _notice;
    public static void Tell(string text) => _notice = new Notice(text, DateTime.UtcNow);

    // ------------------------------------------------------------------ the terminal's Control page

    private static volatile SelectedCore? _selectedCore;
    private static volatile CoreWhere? _coreWhere;
    private static volatile CoreFound? _coreFound;

    /// <summary>UI -> server tick: the block selected on the terminal's Control page, when it is one of ours.</summary>
    public static SelectedCore? SelectedCore { get => _selectedCore; set => _selectedCore = value; }

    /// <summary>Server tick -> client tick: where that block is. Null to have the server look again.</summary>
    public static CoreWhere? CoreWhere { get => _coreWhere; set => _coreWhere = value; }

    /// <summary>Client tick -> UI: the client's grid that block is on.</summary>
    public static CoreFound? CoreFound { get => _coreFound; set => _coreFound = value; }

    // ------------------------------------------------------------------ Welder and Grinding Status Cores

    /// <summary>UI -> server tick: set up a status core, or stop it.</summary>
    public static readonly ConcurrentQueue<StatusCommand> StatusCommands = new();

    private static volatile IReadOnlyList<StatusCoreView> _statusCores = Array.Empty<StatusCoreView>();
    private static volatile object? _statusGrid, _statusViewer;
    private static volatile StatusGrid? _statusViewed;
    private static volatile bool _statusResuming;

    /// <summary>Every status core that is set up, as the server sees it. Published by the server tick.</summary>
    public static IReadOnlyList<StatusCoreView> StatusCores { get => _statusCores; set => _statusCores = value; }

    /// <summary>Status cores from a save are still to be set up again: one that isn't listed yet may be among them.</summary>
    public static bool StatusResuming { get => _statusResuming; set => _statusResuming = value; }

    /// <summary>The client grid whose status core page is open, for the client tick to describe.</summary>
    public static object? StatusGridOpen => _statusGrid;

    /// <summary>Client tick's description of <see cref="StatusGridOpen"/>.</summary>
    public static StatusGrid? StatusViewed { get => _statusViewed; set => _statusViewed = value; }

    /// <summary>A status core page came up (UI thread).</summary>
    public static void ViewStatus(object page, object grid)
    {
        _statusViewer = page;
        _statusGrid = grid;
    }

    /// <summary>... and went away: only the page that is up may clear it.</summary>
    public static void UnviewStatus(object page)
    {
        if (!ReferenceEquals(_statusViewer, page))
            return;
        _statusViewer = null;
        _statusGrid = null;
        _statusViewed = null;
    }
}

/// <summary>UI -> server tick: set up the status core at <paramref name="Core"/> on this grid, or with no setup, stop it.
/// The grid is known by its name and where it is, as the client saw it a moment ago.</summary>
internal sealed record StatusCommand(string GridName, Vector3D Position, double Speed, Cell Core, StatusSetup? Setup);

/// <summary>A status core that is set up, as the server sees it. Immutable.</summary>
/// <param name="Showing">It is writing to its display right now.</param>
/// <param name="Info">What is on the display, or why nothing is.</param>
/// <param name="Hearing">Which drones it is in contact with.</param>
/// <param name="Antenna">Its grid's antenna.</param>
internal sealed record StatusCoreView(string GridName, Vector3D Position, Cell Core, StatusSetup Setup, bool Showing, string Info, string Hearing, string Antenna);

/// <summary>The grid a status core page is open on, as the client sees it: its status cores and its screens.</summary>
/// <param name="Grid">The client grid (opaque here).</param>
internal sealed record StatusGrid(object Grid, string Name, Vector3D Position, double Speed, IReadOnlyList<StatusCoreBlock> Cores, IReadOnlyList<StatusScreen> Screens);

/// <summary>A Welder and Grinding Status Core on the grid: where, its name, and whether it is ready ("ready", "off or no power").</summary>
internal sealed record StatusCoreBlock(Cell Cell, string Name, string State);

/// <summary>One screen on the grid: an LCD panel has one, a cockpit several.</summary>
internal sealed record StatusScreen(Cell Block, int Surface, int SurfaceCount, string BlockName, string SurfaceName, int Width, int Height)
{
    /// <summary>As the player knows it: the block's name in the terminal, and for a block with several screens the
    /// screen's name in the game's own LCD settings and its number.</summary>
    public string Label => SurfaceCount > 1 ? $"{BlockName} - {SurfaceName} (screen {Surface + 1} of {SurfaceCount})" : BlockName;
}

/// <summary>The block selected on the terminal's Control page. <paramref name="Key"/> is the id the terminal gave it,
/// which only the server can turn into the block.</summary>
internal sealed record SelectedCore(object Key, CoreKind Kind);

/// <summary>Where the server found that block: its grid's name and place, and the block's cell on it.</summary>
internal sealed record CoreWhere(object Key, string GridName, Vector3D Position, double Speed, Cell Cell);

/// <summary>The client's grid that block is on (an Entity), for the settings panel.</summary>
internal sealed record CoreFound(object Key, object Grid, string GridName, Cell Cell);
