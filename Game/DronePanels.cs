using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Keen.Game2.Client.GameSystems.PlayerControl;
using Keen.Game2.Simulation.GameSystems.GPS;
using Keen.Game2.Simulation.GameSystems.Player;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils;
using Keen.VRage.Multiplayer.NetworkStories;
using SE2Core;
using Vector3D = Keen.VRage.Library.Mathematics.Vector3D;

namespace SE2WelderGrinderCores.Game;

/// <summary>
/// What the Welder Core's and the Grinder Core's settings have in common: finding their drone among the server's,
/// the range, the status, and the list of blocks it couldn't get to. UI thread.
/// </summary>
internal abstract class DronePanel : UserControl
{
    private readonly string _gridName;
    private readonly Cell _core;
    private int _number;
    private readonly DispatcherTimer _timer;
    private readonly TextBlock _rangeLabel = Ui.Text("", 14);
    private readonly TextBlock _notice = Ui.Text("", 14, FontWeight.SemiBold, wrap: true);
    private readonly TextBlock _headline = Ui.Text("", 18, FontWeight.SemiBold, wrap: true);
    private readonly TextBlock _detail = Ui.Text("", 14, wrap: true);
    private readonly TextBlock _problem = Ui.Text("", 14, FontWeight.SemiBold, wrap: true);
    private readonly TextBlock _numbers = Ui.Text("", 14, wrap: true);
    private readonly TextBlock _unreachable = Ui.Text("", 13, wrap: true);
    private readonly Slider _range;
    private DateTime _rangeDirty = DateTime.MaxValue;
    protected bool Loading = true;
    protected bool Shown;

    protected DronePanel(string gridName, Cell core, string title, string about)
    {
        _gridName = gridName;
        _core = core;
        _problem.Foreground = new SolidColorBrush(Color.FromRgb(255, 176, 64));
        _range = Ui.Slider(WGBus.MinRange, WGBus.MaxRange, WGBus.DefaultRange);
        _range.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty || Loading)
                return;
            _rangeDirty = DateTime.UtcNow;
            UpdateRange();
        };
        Page = Ui.Page(title);
        Page.Children.Add(Ui.Text(about, 14, wrap: true));
        Page.Children.Add(Ui.Section("Range"));
        Page.Children.Add(Ui.Row(_range, _rangeLabel));
        Page.Children.Add(Ui.Text("How far from home (its place on the dock, or where it was switched on) it may work.", 13, wrap: true));
        Content = Page;
        UpdateRange();

        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, _) => Hooks.Panel.Run(Tick));
        _timer.Stop();   // that constructor starts it
        AttachedToVisualTree += (_, _) =>
        {
            _timer.Start();
            Hooks.Panel.Run(Tick);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            SendRange(force: true);
            _timer.Stop();
        };
    }

    protected StackPanel Page { get; }

    /// <summary>The status part, at the end of the page.</summary>
    protected void AddStatus()
    {
        Page.Children.Add(Ui.Section("Now"));
        Page.Children.Add(_notice);
        Page.Children.Add(_headline);
        Page.Children.Add(_detail);
        Page.Children.Add(_problem);
        Page.Children.Add(_numbers);
        Page.Children.Add(_unreachable);
    }

    /// <summary>This core's drone, as the server last published it.</summary>
    protected DroneStatus? Me()
    {
        var fleet = WGBus.Fleet;
        if (_number > 0 && fleet.Drones.FirstOrDefault(d => d.Number == _number) is { } known && known.Core == _core)
            return known;
        var mine = fleet.Drones.Where(d => d.GridName == _gridName && d.Core == _core).ToList();
        if (mine.Count == 0)
            return null;
        var where = WGBus.CoreWhere;
        var pick = mine.Count == 1 || where == null ? mine[0] : mine.MinBy(d => Vector3D.Distance(d.Position, where.Position))!;
        _number = pick.Number;
        return pick;
    }

    protected void Send(CommandKind kind, double value = 0, int target = 0)
    {
        if (_number > 0)
            WGBus.Commands.Enqueue(new DroneCommand(kind, _number, value, target));
        else
            WGBus.Tell("This core's drone isn't known yet - try again in a moment.");
    }

    private void UpdateRange() => _rangeLabel.Text = $"{Ui.Snap(_range.Value, 10):0} m";

    private void SendRange(bool force)
    {
        if (_rangeDirty == DateTime.MaxValue || (!force && (DateTime.UtcNow - _rangeDirty).TotalSeconds < 0.6))
            return;
        _rangeDirty = DateTime.MaxValue;
        Send(CommandKind.SetRange, Ui.Snap(_range.Value, 10));
    }

    private void Tick()
    {
        SendRange(force: false);
        var me = Me();
        if (me != null && !Shown)
        {
            Loading = true;
            try
            {
                _range.Value = me.Range;
                Load(me);
            }
            finally
            {
                Loading = false;
            }
            Shown = true;
            UpdateRange();
        }
        var notice = WGBus.Notice;
        _notice.Text = notice.Text;
        _notice.IsVisible = notice.Text.Length > 0 && (DateTime.UtcNow - notice.At).TotalSeconds < 30;
        if (me == null)
        {
            _headline.Text = "Looking for this core's drone...";
            _detail.Text = "";
            _problem.IsVisible = false;
            _numbers.Text = "";
            _unreachable.Text = "";
            Refresh(null);
            return;
        }
        _headline.Text = me.Headline;
        _detail.Text = me.Detail;
        _problem.Text = me.Problem ?? "";
        _problem.IsVisible = me.Problem != null;
        _numbers.Text = Numbers(me) + (double.IsNaN(me.FuelPercent) ? "" : $", fuel {me.FuelPercent:0}%") + $", cargo {me.CargoPercent:0}% full";
        _unreachable.Text = me.Unreachable.Count == 0 ? ""
            : $"Put off ({me.Unreachable.Count}; tried again, first one first, once everything else is done - or press the button):\n  " + string.Join("\n  ", me.Unreachable.Take(12));
        Refresh(me);
    }

    /// <summary>The settings as the server has them, once, when the drone is first seen.</summary>
    protected abstract void Load(DroneStatus me);

    protected abstract string Numbers(DroneStatus me);

    /// <summary>Every 0.4 s: the parts of the page that depend on the drone.</summary>
    protected abstract void Refresh(DroneStatus? me);
}

/// <summary>A Welder Core's settings on the Control page. UI thread.</summary>
internal sealed class WelderPanel : DronePanel
{
    private readonly CheckBox _projections = Ui.Check("Finish projections too (build what a projector shows)", true);
    private readonly CheckBox _production = Ui.Check("Have the dock's assemblers make the parts that are missing", true);
    private readonly Button _look, _home;

    public WelderPanel(string gridName, Cell core) : base(gridName, core, "Welder Core",
        "Press \"Look for work now\" and the ship flies out by itself to weld up damaged and unfinished blocks within its range, and to " +
        "build projected blocks - from the inside out, so nothing gets walled in. Where it is when you press it becomes its home: the dock " +
        "it is on, or that spot. It takes the parts from its dock before it leaves, and goes out only for blocks it has every part for; " +
        "what the dock hasn't got, its assemblers are asked to make, and it waits docked until the parts are there. When nothing is left " +
        "it can get to, it comes home and waits. A new core stays put until it is sent; switched off and on, it carries on with its " +
        "last order. The ship needs this core, a ship welder, a gyroscope, power and thrusters in all six directions; dock it with a " +
        "connector to load parts. For a status display it needs an antenna. Switch the core off to call it home.")
    {
        foreach (var box in new[] { _projections, _production })
            box.PropertyChanged += (_, e) =>
            {
                if (e.Property != ToggleButton.IsCheckedProperty || Loading)
                    return;
                Send(box == _projections ? CommandKind.SetProjections : CommandKind.SetProduction, box.IsChecked == true ? 1 : 0);
            };
        _look = Ui.Button("Look for work now", Hooks.Panel, () => Send(CommandKind.LookAgain));
        _home = Ui.Button("Return home and stay", Hooks.Panel, () => Send(CommandKind.ReturnHome));
        Page.Children.Add(Ui.Section("Work"));
        Page.Children.Add(_projections);
        Page.Children.Add(_production);
        Page.Children.Add(Ui.Buttons(_look, _home));
        Page.Children.Add(Ui.Text("\"Look for work now\" makes where the ship is its home (unless it is out at work), tries again the blocks it couldn't get to, and sends it out again after \"Return home and stay\".", 13, wrap: true));
        AddStatus();
    }

    protected override void Load(DroneStatus me)
    {
        _projections.IsChecked = me.Projections;
        _production.IsChecked = me.Production;
    }

    protected override string Numbers(DroneStatus me) => $"{me.Done} block(s) welded or built, {me.Left} known to need work, {me.Trips} load(s) of parts fetched";

    protected override void Refresh(DroneStatus? me)
    {
        _home.IsEnabled = me is { Enabled: true };
    }
}

/// <summary>A Grinder Core's settings on the Control page: the grid to take apart, picked from those in range. UI thread.</summary>
internal sealed class GrinderPanel : DronePanel
{
    private readonly string _gridName;
    private readonly Cell _core;
    private readonly string _group = Guid.NewGuid().ToString("N");
    private readonly StackPanel _choices = new() { Spacing = 4 };
    private readonly TextBlock _target = Ui.Text("", 15, FontWeight.SemiBold, wrap: true);
    private readonly TextBlock _listNote = Ui.Text("", 13, wrap: true);
    private readonly Button _start, _stop, _mark;
    private string _listKey = "";
    private int _picked;

    public GrinderPanel(string gridName, Cell core) : base(gridName, core, "Grinder Core",
        "Pick a grid below and press Start grinding: the ship undocks, flies to it and grinds it down block by block, from the outside in. " +
        "Where it is when you press it becomes its home (the dock it is on, or that spot); a new core stays put until then. " +
        "When its cargo is 90% full it comes home, unloads into its dock, and goes back - until the grid and every piece that breaks off it " +
        "are gone. It never grinds anything else: grids attached to the target or close to it when it starts are left alone, and it backs off " +
        "a block its grinder would reach another grid from. The ship needs this core, a ship grinder, a gyroscope, power and thrusters in all " +
        "six directions; dock it with a connector to unload. For a status display it needs an antenna. Switch the core off to call it home.")
    {
        _gridName = gridName;
        _core = core;
        _start = Ui.Button("Start grinding", Hooks.Panel, () => Send(CommandKind.StartGrinding));
        _stop = Ui.Button("Stop grinding", Hooks.Panel, () => Send(CommandKind.StopGrinding));
        _mark = Ui.Button("Mark it on GPS", Hooks.Panel, Mark);
        Page.Children.Add(Ui.Section("Grid to grind"));
        Page.Children.Add(_target);
        Page.Children.Add(_choices);
        Page.Children.Add(_listNote);
        Page.Children.Add(Ui.Buttons(_start, _stop, _mark));
        AddStatus();
    }

    protected override void Load(DroneStatus me)
    {
    }

    protected override string Numbers(DroneStatus me) => $"{me.Done} block(s) ground down, {me.Left} left to grind, {me.Trips} load(s) brought home";

    protected override void Refresh(DroneStatus? me)
    {
        _target.Text = me == null ? "" : me.Target.Length == 0 ? "No grid picked yet." : $"Target: \"{me.Target}\"{(me.Grinding ? " - grinding" : " - press Start grinding")}";
        _start.IsEnabled = me is { Enabled: true, Grinding: false } && me.Target.Length > 0;
        _stop.IsEnabled = me is { Grinding: true };
        _mark.IsEnabled = me != null && me.Target.Length > 0 && me.TargetPosition != default;

        var list = WGBus.GrindList;
        if (list == null || list.GridName != _gridName || list.Core != _core)
        {
            _listNote.Text = "Looking for grids in range...";
            return;
        }
        string key = string.Join("|", list.Choices.Select(c => $"{c.Id}:{c.Name}:{c.Note}:{Math.Round(c.Size)}"));
        if (key != _listKey)
        {
            _listKey = key;
            bool was = Loading;
            Loading = true;
            try
            {
                _choices.Children.Clear();
                foreach (var c in list.Choices.Take(30))
                {
                    string label = $"{c.Name} - {c.Distance:0} m away, {c.Size:0} m across{(c.Note.Length > 0 ? $" ({c.Note})" : "")}";
                    bool on = c.Id == _picked || (_picked == 0 && me != null && me.Target == c.Name && Vector3D.Distance(me.TargetPosition, c.Position) < 50);
                    var rb = Ui.Radio(_group, label, on);
                    int id = c.Id;
                    rb.PropertyChanged += (_, e) =>
                    {
                        if (e.Property != ToggleButton.IsCheckedProperty || Loading || rb.IsChecked != true)
                            return;
                        _picked = id;
                        Send(CommandKind.SetTarget, target: id);
                    };
                    _choices.Children.Add(Ui.Highlighted(rb));
                }
            }
            finally
            {
                Loading = was;
            }
        }
        _listNote.Text = list.Choices.Count == 0 ? "No other grid within range of its home. Raise the range, or move it closer."
            : list.Choices.Count > 30 ? $"The nearest 30 of {list.Choices.Count} grids in range." : "";
    }

    private void Mark()
    {
        if (Me() is not { } me || me.TargetPosition == default || Sessions.Client is not { } client)
            return;
        var cfg = Singleton<DefinitionManager>.Instance.GetConfiguration<GPSMarkersConfiguration>();
        var p = new GPSMarkerParams(cfg.PlayerMadeMarkerType, $"Grind: {me.Target}", me.TargetPosition, cfg.PlayerCreatedMarkerIcon,
            new ColorSRGB(255, 80, 64, 255), $"Grinder Core target of \"{me.GridName}\"");
        GPSMarkersData.AddMarker(client, p).SkipWait();
        WGBus.Tell($"GPS marker \"Grind: {me.Target}\" added.");
    }
}
