using System.Reflection;
using HarmonyLib;
using Keen.Game2.Simulation.StreamedUI.Categories;
using Keen.VRage.Core.EngineComponents;
using Keen.VRage.DCS.Definitions;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Filesystem;
using Keen.VRage.Library.Filesystem.StorageManagers;
using Keen.VRage.Library.Utils;
using SE2Core;

namespace SE2WelderGrinderCores.Game;

/// <summary>
/// The Welder Core, the Grinder Core and the Welder and Grinding Status Core: real 25 cm blocks, added while the game
/// runs. No game file is touched. Their definitions, models and icons sit in Content\ beside this DLL and are merged
/// into the list of world definitions when the game asks for it. A bad entry in that list would stop every world from
/// loading, so if a stock definition the blocks build on is gone they are left out and the log says why. Saves refer
/// to these GUIDs: never change them.
/// </summary>
internal static class CoreBlocks
{
    private const string WorldSet = "World", Mount = "se2weldergrindercores";

    /// <summary>One of the blocks: its folder in Content\, its files' prefix and the stem of its GUIDs.</summary>
    private sealed record Block(string Name, string Folder, string Prefix, string Stem)
    {
        public Guid Ours(int id) => new($"{Stem}{id:x3}");
    }

    private static readonly Block Welder = new("Welder Core", "WelderCore", "WelderCore25", "7a3e91c4-5d28-4f6b-8e17-2b9c4d01e");
    private static readonly Block Grinder = new("Grinder Core", "GrinderCore", "GrinderCore25", "7a3e91c4-5d28-4f6b-8e17-2b9c4d02e");
    private static readonly Block Status = new("Welder and Grinding Status Core", "WGStatusCore", "WGStatusCore25", "7a3e91c4-5d28-4f6b-8e17-2b9c4d03e");
    private static readonly Block[] All = { Welder, Grinder, Status };

    /// <summary>What a placed block's Definition.Guid is.</summary>
    public static readonly Guid WelderCoreId = Welder.Ours(0x006), GrinderCoreId = Grinder.Ours(0x006), StatusCoreId = Status.Ours(0x006);

    private const int ServerComposition = 0x004, ClientComposition = 0x005;

    private static string Content => Path.Combine(Path.GetDirectoryName(typeof(CoreBlocks).Assembly.Location) ?? AppContext.BaseDirectory, "Content");

    /// <summary>One definition: its file (after the prefix) and the stock template it extends.</summary>
    private readonly record struct Entry(int Id, string Suffix, string? Parent);

    private static readonly Entry[] Definitions =
    {
        new(0x001, ".def", "e90997d9-6c5d-4493-ba8b-8bda08151bed"),
        new(0x002, "_Server.def", "1fa87190-7256-4125-9fda-29ce92b98f86"),
        new(0x003, "_Client.def", "57ffe0a6-678c-4090-afc8-b344b970f474"),
        new(ServerComposition, "_ServerComposition.def", "d6b1a072-ef93-47fe-836d-165b00dac2dc"),
        new(ClientComposition, "_ClientComposition.def", "5931874e-15e7-4b21-aee9-68a125b76778"),
        new(0x006, "_PowerableBlockDefinition.def", "794c5233-6a1c-4932-b37c-03a0e539d069"),
        new(0x007, "_BlockModelDefinition.def", "f104e970-bdcc-4a09-892d-8cc96e039998"),
        new(0x008, "_CubeBlockRecipeDefinition.def", "eef8dd23-6600-4fc8-bebb-3c50d3d34e37"),
        new(0x009, "_BlockKindDefinition.def", null),
        new(0x00a, "_BlockGroupDefinition.def", null),
    };

    private static readonly (int Id, string File)[] Resources =
    {
        (0x010, "Models/{0}.vrm"),
        (0x011, "Models/{0}_Fractured.vrm"),
        (0x012, "Models/{0}_Deformed.vrm"),
        (0x013, "{0}_Icon.png"),
    };

    /// <summary>Stock world definitions our files point at.</summary>
    private static readonly string[] Needs =
    {
        "3dca2cf9-e9b5-4df4-99ed-f7d12f2fce7b", // density: hollow
        "30e09afc-4437-49fe-aff5-54553d05d3c4", // recipe efficiency
        "bcded093-f5c0-4997-af3a-a6fbd853ad66", // resource: electricity
        "3df97616-e714-4ddc-baa6-d8fa2df800ce", // item: electronic parts
        "824e331b-a798-479e-9276-5d35dc02df35", // item: construction component
        "ea688c5e-3d20-4a08-a688-0d726a3554e4", // the Control Panel's sparks and sounds
        "2b1fbba1-2cf7-46b4-b1fa-4270eee6be44", // build menu: Automation > Controllers
        "b15d441f-88d0-4722-a377-7adfd75579e7", // dummy type: terminal
        "e9f28118-a0cf-4c6c-b6ad-2e0719e6cf5a", // dummy type: particles
        "4050183d-1340-4643-b8b9-124981f2121d", // construction stage materials
        "03a61f23-40d5-48bf-9fed-f9df6540fdf3",
    };

    private static readonly object Gate = new();
    private static MethodBase? _fileHandle;
    private static PropertyInfo? _nativeFiles;
    private static FieldInfo? _mountedLists, _locatorList;

    /// <summary>Every file of every block: its GUID and its path under Content\.</summary>
    private static IEnumerable<(Guid Id, string File)> Files => All.SelectMany(b =>
        Definitions.Select(d => (b.Ours(d.Id), Path.Combine(b.Folder, b.Prefix + d.Suffix)))
            .Concat(Resources.Select(r => (b.Ours(r.Id), Path.Combine(b.Folder, string.Format(r.File, b.Prefix))))));

    public static void Declare(Feature f)
    {
        f.Postfix(typeof(ProjectBasedDefinitionSetManagerComponent), "GetDefinitionLocator", typeof(CoreBlocks), nameof(LocatorPostfix));
        f.Postfix("Keen.Game2.Simulation.GameSystems.Progression.ProgressionSessionComponent", "IsBlockUnlocked", typeof(CoreBlocks), nameof(UnlockedPostfix));
        _mountedLists = f.NeedField(typeof(ProjectBasedDefinitionSetManagerComponent), "_mountedLists");
        _fileHandle = f.NeedMethod(typeof(FileHandle), "CreateNormalizedFileHandle", new[] { typeof(RootPath), typeof(string) });
        _nativeFiles = f.NeedProperty("Keen.VRage.Library.Filesystem.NativeFileSystem", "Instance");
        _locatorList = typeof(DefinitionListLocator).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).FirstOrDefault(x => x.FieldType == typeof(DefinitionList));
        f.Need("the list inside DefinitionListLocator", () => _locatorList != null);
        foreach (var (_, file) in Files)
            f.Need($"file Content\\{file}", () => File.Exists(Path.Combine(Content, file)));
    }

    /// <summary>Runs after every other plugin's patch and adds to their result: some (SE2MiningScout) start again
    /// from the stock list, which would drop these blocks if they came later.</summary>
    [HarmonyPriority(Priority.Last)]
    private static void LocatorPostfix(string setName, ProjectBasedDefinitionSetManagerComponent __instance, ref IDefinitionObjectBuilderLocator __result)
    {
        if (setName != WorldSet)
            return;
        var before = __result;
        __result = Hooks.Block.Run(() => { lock (Gate) return WithOurs(__instance, before) ?? before; }, before);
    }

    /// <summary>In survival the blocks need no research, like the Control Panel.</summary>
    private static void UnlockedPostfix(EntityCompositeDefinition block, ref bool __result)
    {
        if (__result || block == null)
            return;
        foreach (var b in All)
            if (block.Guid == b.Ours(ServerComposition) || block.Guid == b.Ours(ClientComposition))
                __result = true;
    }

    private static IDefinitionObjectBuilderLocator? WithOurs(ProjectBasedDefinitionSetManagerComponent manager, IDefinitionObjectBuilderLocator before)
    {
        var world = before is DefinitionListLocator l
            ? (DefinitionList)_locatorList!.GetValue(l)!
            : ((Dictionary<string, DefinitionList>)_mountedLists!.GetValue(manager)!)[WorldSet];
        var known = world.Definitions;
        var missing = Needs.Concat(Definitions.Where(d => d.Parent != null).Select(d => d.Parent!)).Where(g => !known.ContainsKey(Guid.Parse(g))).Distinct().ToList();
        if (missing.Count > 0)
        {
            Log.Write($"Welder, Grinder and Status Cores left out: this game build no longer has {string.Join(", ", missing)}.");
            return null;
        }
        if (known.ContainsKey(WelderCoreId))
            return null; // already in the list

        RegisterFiles();
        var entries = new List<DefinitionLoadingData>();
        foreach (var d in Definitions)
        {
            if (d.Parent == null)
            {
                foreach (var b in All)
                    entries.Add(new DefinitionLoadingData(b.Ours(d.Id), d.Suffix.Contains("Kind") ? typeof(BlockKindDefinition) : typeof(BlockGroupDefinition)));
                continue;
            }
            // Ours are more copies of the stock template, and the template has to list them as such: once, with all three.
            var parent = known[Guid.Parse(d.Parent)];
            var copies = All.Select(b => b.Ours(d.Id)).ToArray();
            foreach (var copy in copies)
                entries.Add(new DefinitionLoadingData(copy, parent.Type, PartialDefinitionKind.Copy, parent.Guid));
            entries.Add(new DefinitionLoadingData(parent.Guid, parent.Type, [], System.Collections.Immutable.ImmutableArray.Create(copies), parent.PartialKind, parent.BaseGuid, parent.Flags));
        }
        var merged = world.MergeWith(new DefinitionList(entries.ToArray()), out _);
        Log.Write($"Welder Core, Grinder Core and Welder and Grinding Status Core added to the world's blocks ({known.Count} -> {merged.Definitions.Count} definitions).");
        return new DefinitionListLocator(merged);
    }

    /// <summary>Makes the blocks' folder readable through the game's own file system and names each file's GUID.</summary>
    private static void RegisterFiles()
    {
        var content = ContentStorageManager.Instance;
        var cache = Singleton<FileSystem>.Instance.ContentCache;
        if (!content.FileExists(Path.Combine(Mount, Welder.Folder, Welder.Prefix + ".def")))
            content.MountPath(Mount, new LocalFileReader(Content, (IFileReader)_nativeFiles!.GetValue(null)!), ignoreCaches: true);
        foreach (var (guid, file) in Files)
        {
            Guid id = guid;
            var handle = new ResourceHandle(in id);
            if (!cache.TryTranslateResourceHandle(handle, out _))
                cache.SetMapping(handle, (FileHandle)_fileHandle!.Invoke(null, new object[] { RootPath.Content, Path.Combine(Mount, file) })!);
        }
    }

    public static bool InWorld(Guid id) => Singleton<DefinitionManager>.Instance.TryGetDefinition(id, out Definition? _);

    /// <summary>Which of ours a block definition is.</summary>
    public static CoreKind? KindOf(Guid definition) =>
        definition == WelderCoreId ? CoreKind.Welder
        : definition == GrinderCoreId ? CoreKind.Grinder
        : definition == StatusCoreId ? CoreKind.Status
        : null;

    public static Guid IdOf(CoreKind kind) => kind switch
    {
        CoreKind.Welder => WelderCoreId,
        CoreKind.Grinder => GrinderCoreId,
        _ => StatusCoreId,
    };
}
