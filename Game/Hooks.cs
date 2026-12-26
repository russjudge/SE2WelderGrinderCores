using HarmonyLib;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel.Views;
using Keen.Game2.Game.SessionComponents;
using Keen.Game2.Simulation.RuntimeSystems.Saves;
using Keen.VRage.Core;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Filesystem.StorageManagers;
using Keen.VRage.Library.Utils;
using SE2Core;

namespace SE2WelderGrinderCores.Game;

/// <summary>
/// The plugin's features and every game hook/member each one needs. SE2Core checks everything exists before patching
/// anything, then patches only the features that are complete; a game update that removes something switches off just
/// the feature that needed it, with a log line naming what's gone.
///
///   Blocks     - the three blocks, added to the world's definitions (CoreBlocks).
///   Drones     - Scene.Tick postfix: the server tick finds the Welder and Grinder Cores and flies their ships.
///   Panel      - BlockControlsScreen ctor postfix: each core's settings on the terminal's Control page.
///   Saves      - the drones' settings and work kept with each save, picked up on load.
///   Status     - the Welder and Grinding Status Cores write the drones' status on a display (server tick).
///   StatusPage - their settings on the Control page.
/// </summary>
[FeatureDeclarations]
internal static class Hooks
{
    public static Feature Block = null!, Drones = null!, Panel = null!, Saves = null!, Status = null!, StatusPage = null!;

    public static void Declare()
    {
        Block = Feature.Define("Welder, Grinder and Status Core blocks", CoreBlocks.Declare);

        Drones = Feature.Define("Welder and grinder drones", f =>
        {
            f.Postfix(typeof(Scene), "Tick", typeof(Hooks), nameof(SceneTickPostfix));
            // The ball a ship welder or grinder works in.
            WorkGear.AreaSphereField = f.NeedField(typeof(Keen.Game2.Simulation.WorldObjects.Tools.AreaIntegrityToolEntityDetectorComponent), "_areaDetector");
        }, Block);

        Panel = Feature.Define("Core settings on the Control page",
            f => f.Postfix(typeof(BlockControlsScreen), ".ctor", typeof(Hooks), nameof(BlockControlsPostfix)), Drones);

        Saves = Feature.Define("Drone settings and work kept with saves", f =>
        {
            // Every save (by hand, autosave, on the way out) captures the world on the server's thread in
            // SaveSessionStateToContainerAsync; this private method of it runs before its first await. Not that method
            // itself: its small async stub is inlined into its callers in the shipped (ReadyToRun) DLLs.
            f.Prefix(typeof(WorldSessionComponent), "CaptureSessionComponentsSnapshot", typeof(Hooks), nameof(SavingPrefix));
            // ... and is done here, with its name and autosave slot.
            f.Prefix(typeof(SaveSessionComponent), "NotifyClientSaveCompletedAsync", typeof(Hooks), nameof(SavedPrefix));
            // A save has been loaded: which one.
            f.Prefix(typeof(SaveSessionComponent), "NotifySessionStartedAsync", typeof(Hooks), nameof(LoadedPrefix));
        }, Drones);

        Status = Feature.Define("Welder and Grinding Status Core", _ => { }, Drones);
        StatusPage = Feature.Define("Welder and Grinding Status Core settings on the Control page", _ => { }, Panel, Status);
    }

    /// <summary>Engine thread, 1 Hz (called by the plugin's pump).</summary>
    public static void Tick()
    {
        if (!_watchingExit)
        {
            _watchingExit = true;
            Singleton<VRageCore>.Instance.OnApplicationExiting += () => _quitting = true;
        }
        if (Sessions.Server == null)
        {
            Drones.Run(ServerDrones.Forget);
            WGBus.Fleet = DroneFleet.None;   // back in the menu: the drones are gone with their world
            WGBus.GrindList = null;
            WGBus.StatusCores = Array.Empty<StatusCoreView>();
        }
    }

    private static bool _watchingExit;
    /// <summary>The game is quitting. The world goes on for a moment, but the drones make nothing new in it.</summary>
    private static volatile bool _quitting;

    private static void Drop() => Drones.Run(ServerDrones.DropProbes);

    /// <summary>Every scene tick (client, server and others). Must stay cheap for scenes that aren't ours.</summary>
    private static void SceneTickPostfix(Scene __instance)
    {
        var server = Sessions.Server;
        if (server != null && ReferenceEquals(__instance, server.Scene))
        {
            if (_quitting)
            {
                Drop();   // on this thread, which is the one that uses the physics shapes
                return;
            }
            Drones.Run(() => ServerDrones.Tick(server));
            Status.Run(() => StatusCores.Tick(server));
            Saves.Run(() => MissionSaves.Tick(ServerDrones.Now));
            Panel.Run(() => ControlPage.ServerTick(server));
            return;
        }
        var client = Sessions.Client;
        if (client != null && ReferenceEquals(__instance, client.Scene))
        {
            Panel.Run(() => ControlPage.ClientTick(client));
            StatusPage.Run(StatusPanel.DescribeTick);
        }
    }

    // Each catches what goes wrong itself: a save must never fail because of the plugin.
    private static void SavingPrefix() => MissionSaves.Capturing();

    private static void SavedPrefix(ContainerId containerId, BackupId? backupId) => MissionSaves.Saved(containerId, backupId);

    private static void LoadedPrefix(ContainerId containerId, BackupId? backupId) => MissionSaves.Loaded(containerId, backupId);

    /// <summary>UI thread: the game builds its Control page (where the selected block's settings are).</summary>
    private static void BlockControlsPostfix(BlockControlsScreen __instance) => Panel.Run(() => ControlPage.AddTo(__instance));
}
