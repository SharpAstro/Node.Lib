namespace Node.Lib.Processes;

/// <summary>
/// The Windows priority classes as a rank, and the two decisions made on it. Pure and without a platform attribute, so the
/// never-raise and read-back rules are tested on every OS even though only Windows calls them.
/// </summary>
internal static class WindowsPriorityClass
{
    internal const uint Idle = 0x00000040;
    internal const uint BelowNormal = 0x00004000;
    internal const uint Normal = 0x00000020;
    internal const uint AboveNormal = 0x00008000;
    internal const uint High = 0x00000080;
    internal const uint Realtime = 0x00000100;

    /// <summary>Lowest to highest; an unknown value has no rank.</summary>
    internal static int Rank(uint priorityClass) => priorityClass switch
    {
        Idle => 0,
        BelowNormal => 1,
        Normal => 2,
        AboveNormal => 3,
        High => 4,
        Realtime => 5,
        _ => -1,
    };

    /// <summary>
    /// The class to apply: the lower of the process's current one and the asked one, so a limit never raises. A current class
    /// that is unknown (or unread, null) is treated as the asked one's superior, so the asked class is applied; an unknown
    /// asked class applies nothing higher than the current one.
    /// </summary>
    internal static uint Lower(uint? current, uint asked)
    {
        if (current is not { } now || Rank(now) < 0)
        {
            return asked;
        }
        return Rank(asked) < 0 || Rank(now) <= Rank(asked) ? now : asked;
    }

    /// <summary>True when the class read back is the asked one or lower. An unknown read-back, or none, did not hold.</summary>
    internal static bool Held(uint? readBack, uint asked) =>
        readBack is { } read && Rank(read) >= 0 && Rank(asked) >= 0 && Rank(read) <= Rank(asked);

    internal static string Name(uint priorityClass) => priorityClass switch
    {
        Idle => "idle",
        BelowNormal => "below normal",
        Normal => "normal",
        AboveNormal => "above normal",
        High => "high",
        Realtime => "realtime",
        _ => $"0x{priorityClass:X}",
    };
}
