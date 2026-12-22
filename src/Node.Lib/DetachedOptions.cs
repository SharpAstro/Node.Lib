using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Node.Lib.Processes;

/// <summary>The priority a detached process's whole tree is held to. Normal asks nothing.</summary>
public enum DetachedPriority
{
    /// <summary>No priority is asked: the process keeps what it inherits.</summary>
    Normal,

    /// <summary>Below normal, held on the whole tree. It only lowers: a process already lower is left where it is.</summary>
    BelowNormal,

    /// <summary>The lowest priority the OS has, held on the whole tree. It only lowers.</summary>
    Idle,
}

/// <summary>
/// What a detached process is asked to have beyond outliving its starter. Every member is optional and init-only, so a later
/// option is an addition, not a binary break.
/// </summary>
public sealed record DetachedOptions
{
    /// <summary>
    /// A priority held on the process and everything it starts later, never raising one that is already lower. Windows: the
    /// job's priority-class limit, set while the process is still suspended.
    /// </summary>
    public DetachedPriority Priority { get; init; } = DetachedPriority.Normal;

    /// <summary>
    /// A name for the process and its tree, so <see cref="DetachedProcess.TryEndGroup"/> can end all of it from any process,
    /// including one that started after the client was gone. Windows: the name of a job object (no backslash), kept alive by a
    /// handle copied into the child. Make it unique per tree. A second start under a name in use joins that group on Windows (a named job object); on Linux a second
    /// <c>systemd-run --unit</c> of the same name fails and the command never runs, and the report cannot tell. On Windows the name
    /// lives only as long as the handle in the direct child: if that child exits while a grandchild lives, <see cref="DetachedProcess.TryEndGroup"/> is false though the tree runs.
    /// <see cref="DetachedProcess.ReadGroup"/> reads the members: on Windows the job's list (with the same limit), on Linux the scope and the process group of a process id given, on macOS none.
    /// </summary>
    public string? GroupName { get; init; }

    /// <summary>
    /// A file that receives stdout and stderr through one handle (so the two share one file position, and the file is
    /// created or truncated; on Linux and macOS the shell that opens it runs after Start returns, so the file may appear a moment later and a file that cannot be created ends the child at once while the report still says applied). Standard input is the null device and no other handle is inherited.
    /// </summary>
    public string? OutputPath { get; init; }

    /// <summary>True when any option beyond plain detaching is asked.</summary>
    internal bool AsksAnything => Priority != DetachedPriority.Normal || GroupName is not null || OutputPath is not null;

    /// <summary>Throws <see cref="ArgumentException"/> or <see cref="ArgumentOutOfRangeException"/> for an option outside its range.</summary>
    public void Validate()
    {
        if (!Enum.IsDefined(Priority))
        {
            throw new ArgumentOutOfRangeException(nameof(Priority), Priority, "Not a detached priority.");
        }
        if (GroupName is { } group)
        {
            if (group.Length == 0 || string.IsNullOrWhiteSpace(group))
            {
                throw new ArgumentException("A group name is not empty.", nameof(GroupName));
            }
            if (group.Length > 200)
            {
                throw new ArgumentException("A group name is at most 200 characters.", nameof(GroupName));
            }
            if (group.AsSpan().IndexOfAny('\\', '\0') >= 0)
            {
                throw new ArgumentException("A group name holds no backslash and no NUL.", nameof(GroupName));
            }
        }
        if (OutputPath is { } path && (path.Length == 0 || string.IsNullOrWhiteSpace(path) || path.Contains('\0')))
        {
            throw new ArgumentException("An output path is not empty and holds no NUL.", nameof(OutputPath));
        }
    }
}

/// <summary>The things a <see cref="DetachedOptions"/> (or plain detaching) can hold, as the report names them.</summary>
public enum DetachedHold
{
    /// <summary>The process broke away from the client's job, so it outlives it.</summary>
    Breakaway,

    /// <summary>The priority is held.</summary>
    Priority,

    /// <summary>The named group exists and takes the whole tree.</summary>
    Group,

    /// <summary>A service-manager scope of its own (Linux).</summary>
    Scope,

    /// <summary>Stdout and stderr go to the file.</summary>
    Output,
}

/// <summary>One hold and what became of it. An applied hold may still carry a reason that narrows it.</summary>
public sealed record DetachedOutcome
{
    public required DetachedHold Hold { get; init; }
    public required LimitStatus Status { get; init; }
    public string? Reason { get; init; }

    public static DetachedOutcome Applied(DetachedHold hold, string? reason = null) => new() { Hold = hold, Status = LimitStatus.Applied, Reason = reason };
    public static DetachedOutcome NotApplied(DetachedHold hold, string reason) => new() { Hold = hold, Status = LimitStatus.NotApplied, Reason = reason };
    public static DetachedOutcome NotAvailable(DetachedHold hold, string reason) => new() { Hold = hold, Status = LimitStatus.NotAvailable, Reason = reason };

    /// <summary>A line an app can show, such as "priority: applied (the whole tree)".</summary>
    public override string ToString()
    {
        var name = Hold switch
        {
            DetachedHold.Breakaway => "breakaway",
            DetachedHold.Priority => "priority",
            DetachedHold.Group => "group",
            DetachedHold.Scope => "scope",
            DetachedHold.Output => "output",
            _ => Hold.ToString(),
        };
        var status = Status switch
        {
            LimitStatus.Applied => "applied",
            LimitStatus.NotApplied => "not applied",
            _ => "not available",
        };
        return Reason is null ? $"{name}: {status}" : $"{name}: {status} ({Reason})";
    }
}

/// <summary>Which holds were applied to a detached process, said and not guessed.</summary>
public sealed record DetachedReport
{
    /// <summary>One outcome per hold that applies to this start.</summary>
    public required ImmutableArray<DetachedOutcome> Outcomes { get; init; }

    /// <summary>The outcome of one hold, or null when it was not asked for (and is not always reported).</summary>
    public DetachedOutcome? Of(DetachedHold hold)
    {
        foreach (var outcome in Outcomes)
        {
            if (outcome.Hold == hold)
            {
                return outcome;
            }
        }
        return null;
    }

    /// <summary>The report as lines an app can show.</summary>
    public string Describe()
    {
        var text = new StringBuilder();
        foreach (var outcome in Outcomes)
        {
            text.AppendLine(outcome.ToString());
        }
        return text.ToString().TrimEnd();
    }

    public override string ToString() => Describe();
}

/// <summary>
/// The member process ids of a named group and the CPU time it has used, as <see cref="DetachedProcess.ReadGroup"/> read them.
/// Every member is init-only, so a later one is an addition, not a binary break.
/// </summary>
public sealed record DetachedGroupMembers
{
    /// <summary>True when the group was found and its members read; false when there is no such group or it could not be read (see <see cref="Reason"/>).</summary>
    public bool Found { get; init; }

    /// <summary>The member process ids, sorted and distinct; empty when the group was not found.</summary>
    public ImmutableArray<int> ProcessIds { get; init; } = [];

    /// <summary>What was read, or why nothing could be.</summary>
    public string? Reason { get; init; }

    /// <summary>
    /// The user plus kernel CPU time of every process that was ever in the group, ended ones included; null when it could not
    /// be read, with <see cref="Reason"/> saying why. It can be set while <see cref="Found"/> is false (Windows, when only the
    /// process id list was refused). Null on macOS, on cgroup v1 and on a read by process group alone. On Linux it is the
    /// scope's alone, so a <see cref="ContainedProcess"/> under the tree that moved to a scope of its own is not counted.
    /// </summary>
    public TimeSpan? CpuTime { get; init; }

    /// <summary>True when <paramref name="processId"/> is one of the members.</summary>
    public bool Contains(int processId) => ProcessIds.Contains(processId);

    /// <summary>A line an app can show, such as "group found: 3 processes (12, 40, 77), 0.42 s of CPU time".</summary>
    public override string ToString()
    {
        var state = Found ? $"group found: {ProcessIds.Length} process{(ProcessIds.Length == 1 ? "" : "es")} ({string.Join(", ", ProcessIds)})" : "group not found";
        if (CpuTime is { } cpu)
        {
            state = string.Create(CultureInfo.InvariantCulture, $"{state}, {cpu.TotalSeconds:0.00} s of CPU time");
        }
        return Reason is null ? state : $"{state}; {Reason}";
    }
}
