using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2WelderGrinderCores;

// What the drones and status cores were set up to do when the world was saved, so a load picks up where they were.
// Kept in a file of its own beside the plugin's log, one per save and autosave slot - never in the game's save, so a
// world loaded without the plugin is untouched by it.

/// <summary>A point or direction as the missions file keeps it.</summary>
internal readonly record struct V3(double X, double Y, double Z)
{
    public static V3 Of(Vector3D v) => new(v.X, v.Y, v.Z);
    public Vector3D ToD() => new(X, Y, Z);
}

/// <summary>Which ship something belongs to. Ships get no id that survives a save, so it is found again by its name and
/// where it was when the world was saved: a loaded ship starts exactly there.</summary>
internal sealed class ShipRef
{
    public string Name { get; set; } = "";
    /// <summary>The grid's origin, world.</summary>
    public V3 Origin { get; set; }
    /// <summary>m/s, for how far it may have drifted by the time it is looked for.</summary>
    public double Speed { get; set; }
}

/// <summary>Where a drone docks: the dock's grid, and the drone's place and attitude on it in the dock's own frame.</summary>
internal sealed class DockSave
{
    public ShipRef Grid { get; set; } = new();
    public V3 Position { get; set; }
    public V3 Nose { get; set; }
    public V3 Up { get; set; }
    public V3 Out { get; set; }
}

/// <summary>One Welder Core or Grinder Core: its settings, its home, and what it was doing.</summary>
internal sealed class DroneSave
{
    public CoreKind Kind { get; set; }
    public ShipRef Ship { get; set; } = new();
    public Cell Core { get; set; }
    public double Range { get; set; } = WGBus.DefaultRange;
    /// <summary>Welder: have the dock's assemblers make missing parts.</summary>
    public bool Production { get; set; } = true;
    /// <summary>Welder: finish projections too.</summary>
    public bool Projections { get; set; } = true;
    /// <summary>Grinder: told to grind its target.</summary>
    public bool Grinding { get; set; }
    /// <summary>Grinder: the grid it grinds.</summary>
    public ShipRef? Target { get; set; }
    /// <summary>Told to come home and stay there (or never sent out yet).</summary>
    public bool HeldHome { get; set; }
    /// <summary>2 from when a new core stays home until it is sent out; before that (0) a core worked as soon as it was
    /// switched on, so <see cref="HeldHome"/> false didn't mean it had been sent.</summary>
    public int Version { get; set; }
    /// <summary>Not saved: kept from the drone's last run while its core was switched off, not read from a save.</summary>
    [JsonIgnore]
    public bool Kept { get; set; }

    public DronePhase Phase { get; set; }
    public string Reason { get; set; } = "";
    /// <summary>Where it docks, if it started docked.</summary>
    public DockSave? Dock { get; set; }
    /// <summary>Its connector that holds the dock, grid local.</summary>
    public V3? HomeConnector { get; set; }
    /// <summary>Its home when it has no dock: where it started, and how it was turned (middle of the hull, world).</summary>
    public V3? Start { get; set; }
    public V3? StartNose { get; set; }
    public V3? StartUp { get; set; }
    public int Done { get; set; }
    public int Trips { get; set; }
}

/// <summary>A Welder and Grinding Status Core that was set up to show on a display: its grid (found again by name and place),
/// the core's cell on it, and the display's.</summary>
internal sealed class StatusCoreSave
{
    public ShipRef Grid { get; set; } = new();
    public Cell Core { get; set; }
    public Cell Display { get; set; }
    public int Surface { get; set; }
    public StatusLook Look { get; set; } = new();
}

// ---------------------------------------------------------------------- the file

internal sealed class MissionFile
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;
    public string Save { get; set; } = "";
    /// <summary>The autosave slot, or null for the save itself.</summary>
    public string? Slot { get; set; }
    public DateTime SavedUtc { get; set; }
    public List<DroneSave>? Drones { get; set; }
    public List<StatusCoreSave>? StatusCores { get; set; }

    public int Count() => (Drones?.Count ?? 0) + (StatusCores?.Count ?? 0);

    public string Describe() => $"{Drones?.Count(d => d.Kind == CoreKind.Welder) ?? 0} welder drone(s), {Drones?.Count(d => d.Kind == CoreKind.Grinder) ?? 0} grinder drone(s)" +
                                (StatusCores is { Count: > 0 } cores ? $", {cores.Count} status core(s)" : "");
}

/// <summary>Reads and writes the missions files: %APPDATA%\SpaceEngineers2\WelderGrinderCores\Missions\&lt;save&gt;\main.json for a
/// save, &lt;slot&gt;.json for each of its autosaves.</summary>
internal static class MissionFiles
{
    private const int KeepPerSave = 30;

    private static readonly JsonSerializerOptions Json = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter() },
        AllowTrailingCommas = true,
    };

    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpaceEngineers2", "WelderGrinderCores", "Missions");

    public static string PathFor(string save, string? slot) => Path.Combine(Folder, Safe(save), slot == null ? "main.json" : Safe(slot) + ".json");

    /// <summary>Writes the file, or removes it if there is nothing to keep: then a load of that save has nothing to pick up.</summary>
    public static void Write(string path, MissionFile file)
    {
        if (file.Count() == 0)
        {
            if (File.Exists(path))
                File.Delete(path);
            return;
        }
        string dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(file, Json));
        File.Move(temp, path, overwrite: true);
        Prune(dir);
    }

    /// <returns>Null if there is none, or it can't be used (logged).</returns>
    public static MissionFile? Read(string path)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            var file = JsonSerializer.Deserialize<MissionFile>(File.ReadAllText(path), Json);
            if (file?.Version != MissionFile.CurrentVersion)
            {
                Log.Write($"{path}: version {file?.Version} - this plugin reads version {MissionFile.CurrentVersion}; not picking those missions up.");
                return null;
            }
            return file;
        }
        catch (Exception ex)
        {
            Log.Write($"{path} unreadable, not picking those missions up: {ex.Message}");
            return null;
        }
    }

    /// <summary>The game drops old autosave slots; the files for them go too, the save's own excepted.</summary>
    private static void Prune(string dir)
    {
        var old = new DirectoryInfo(dir).GetFiles("*.json")
            .Where(f => !f.Name.Equals("main.json", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Skip(KeepPerSave);
        foreach (var f in old)
        {
            try { f.Delete(); }
            catch (Exception ex) { Log.Write($"Couldn't remove old missions file {f.Name}: {ex.Message}"); }
        }
    }

    /// <summary>A folder or file name for a save's name: readable, and unique however the name is spelt.</summary>
    private static string Safe(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var clean = new StringBuilder(name.Length);
        foreach (char c in name.Trim())
            clean.Append(bad.Contains(c) ? '_' : c);
        string text = clean.Length > 60 ? clean.ToString(0, 60) : clean.ToString();
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)), 0, 4).ToLowerInvariant();
        return $"{text}-{hash}";
    }
}
