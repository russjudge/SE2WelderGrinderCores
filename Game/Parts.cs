using Keen.Game2.Simulation.WorldObjects.CubeBlocks;

namespace SE2WelderGrinderCores.Game;

/// <summary>A block a drone can't do without, as found on a ship.</summary>
internal enum PartState { Missing, Unfinished, Off, Ready }

/// <summary>Block states in the player's words.</summary>
internal static class Parts
{
    internal static string? Say(string name, PartState s) => s switch
    {
        PartState.Missing => $"This ship needs {(name[0] is 'A' or 'E' or 'I' or 'O' or 'U' ? "an" : "a")} {name}",
        PartState.Unfinished => $"The {name} isn't finished or is too damaged - weld it up",
        PartState.Off => $"The {name} is switched off or has no power",
        _ => null,
    };

    internal static string Word(PartState s) => s switch
    {
        PartState.Missing => "none - fit one",
        PartState.Unfinished => "needs welding",
        PartState.Off => "off or no power",
        _ => "ready",
    };

    /// <summary>Built, switched on and powered.</summary>
    internal static PartState State(CubeBlockComponent b) =>
        b is not FunctionalBlockComponent f ? PartState.Ready
        : !f.Functional ? PartState.Unfinished
        : !f.Working ? PartState.Off
        : PartState.Ready;

    internal static PartState Best(PartState sofar, CubeBlockComponent b)
    {
        var s = State(b);
        return s > sofar ? s : sofar;
    }
}
