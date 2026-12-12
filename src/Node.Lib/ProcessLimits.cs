using System.Collections.Immutable;
using System.Text;

namespace Node.Lib.Processes;

/// <summary>
/// What a contained child is held to. Every member is optional: a limit left unset is not asked for and is not in the
/// <see cref="ContainmentReport"/>. Init-only properties, so a later limit is an addition, not a binary break.
/// </summary>
public sealed record ProcessLimits
{
    /// <summary>A hard cap on CPU time, in percent of the whole machine, greater than 0 and at most 100.</summary>
    public double? CpuCapPercent { get; init; }

    /// <summary>
    /// A CPU share against other work, in the cgroup range 1 to 10000 (100 is the default share). It limits nothing
    /// on an idle machine.
    /// </summary>
    public int? CpuWeight { get; init; }

    /// <summary>
    /// A ceiling on the memory the child uses, in bytes. Never an address-space limit (<c>RLIMIT_AS</c>): the .NET
    /// GC reserves far more address space than it commits, so only a ceiling on used memory is applied. On Linux the
    /// scope's swap is capped at 0 as well (<c>MemorySwapMax=0</c>), so the child cannot use swap at all; without it
    /// the kernel would page the child out past the ceiling rather than stop it. A Linux cap is reported applied only
    /// where the user's systemd manager has the controller delegated; where it does not, it is said not available.
    /// </summary>
    public long? MemoryMaxBytes { get; init; }

    /// <summary>Lower CPU, I/O and memory-page priority.</summary>
    public bool Background { get; init; }

    /// <summary>
    /// The lowest priority the OS has. It only lowers: a process already lower is left where it is. Windows: the idle priority
    /// class through the job's priority-class limit (which holds under a parent job that limits the class, where a direct
    /// SetPriorityClass does not) and low memory priority; I/O priority is not lowered. Linux: nice 19 and the idle I/O class
    /// (ionice -c3). macOS: taskpolicy -b, its lowest policy, the same as <see cref="Background"/>. With Background asked too,
    /// Idle decides the class.
    /// </summary>
    public bool Idle { get; init; }

    /// <summary>Prefer efficiency cores where the OS can say so.</summary>
    public bool EfficiencyCores { get; init; }

    /// <summary>The child ends when its parent does. Default true.</summary>
    public bool DiesWithParent { get; init; } = true;

    /// <summary>Throws <see cref="ArgumentOutOfRangeException"/> for a limit outside its range.</summary>
    public void Validate()
    {
        if (CpuCapPercent is { } cap && !(cap > 0 && cap <= 100))
        {
            throw new ArgumentOutOfRangeException(nameof(CpuCapPercent), cap, "A CPU cap is a percentage greater than 0 and at most 100.");
        }
        if (CpuWeight is { } weight && (weight < 1 || weight > 10000))
        {
            throw new ArgumentOutOfRangeException(nameof(CpuWeight), weight, "A CPU weight is between 1 and 10000.");
        }
        if (MemoryMaxBytes is { } memory && memory <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MemoryMaxBytes), memory, "A memory ceiling is a positive number of bytes.");
        }
    }
}

/// <summary>The limits a <see cref="ProcessLimits"/> can ask for, as the report names them.</summary>
public enum ContainedLimit
{
    CpuCap,
    CpuWeight,
    MemoryMax,
    Background,
    EfficiencyCores,
    DiesWithParent,

    /// <summary>Appended last, so no earlier member's value moves (consumers compile the values).</summary>
    Idle,
}

/// <summary>What became of one asked limit.</summary>
public enum LimitStatus
{
    /// <summary>Held on this system.</summary>
    Applied,

    /// <summary>The system could do it, but it was not done (the reason says why).</summary>
    NotApplied,

    /// <summary>This system cannot do it.</summary>
    NotAvailable,
}

/// <summary>One asked limit and what became of it. An applied limit may still carry a reason that narrows it.</summary>
public sealed record LimitOutcome
{
    public required ContainedLimit Limit { get; init; }
    public required LimitStatus Status { get; init; }
    public string? Reason { get; init; }

    public static LimitOutcome Applied(ContainedLimit limit, string? reason = null) => new() { Limit = limit, Status = LimitStatus.Applied, Reason = reason };
    public static LimitOutcome NotApplied(ContainedLimit limit, string reason) => new() { Limit = limit, Status = LimitStatus.NotApplied, Reason = reason };
    public static LimitOutcome NotAvailable(ContainedLimit limit, string reason) => new() { Limit = limit, Status = LimitStatus.NotAvailable, Reason = reason };

    /// <summary>A line an app can show, such as "memory ceiling: not available (no systemd)".</summary>
    public override string ToString()
    {
        var name = Limit switch
        {
            ContainedLimit.CpuCap => "CPU cap",
            ContainedLimit.CpuWeight => "CPU weight",
            ContainedLimit.MemoryMax => "memory ceiling",
            ContainedLimit.Background => "background priority",
            ContainedLimit.EfficiencyCores => "efficiency cores",
            ContainedLimit.DiesWithParent => "dies with parent",
            ContainedLimit.Idle => "idle priority",
            _ => Limit.ToString(),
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

/// <summary>Which of the asked limits held, said and not guessed (as <c>DetachedProcess.OutlivesClient</c> is).</summary>
public sealed record ContainmentReport
{
    /// <summary>One outcome per asked limit.</summary>
    public required ImmutableArray<LimitOutcome> Outcomes { get; init; }

    /// <summary>True when the group the limits live in also takes the child's own children.</summary>
    public bool CoversChildTree { get; init; }

    /// <summary>
    /// True when the process was already running when it was contained (<see cref="ContainedProcess.Contain(System.Diagnostics.Process, ProcessLimits)"/>): what
    /// it did before then, and any child it started, is outside the limits.
    /// </summary>
    public bool HasEscapeWindow { get; init; }

    /// <summary>The outcome of one limit, or null when it was not asked for.</summary>
    public LimitOutcome? Of(ContainedLimit limit)
    {
        foreach (var outcome in Outcomes)
        {
            if (outcome.Limit == limit)
            {
                return outcome;
            }
        }
        return null;
    }

    /// <summary>True when every asked limit is applied.</summary>
    public bool AllApplied => Outcomes.All(o => o.Status == LimitStatus.Applied);

    /// <summary>A copy in which limits that failed when started (not when planned) are said as not applied.</summary>
    public ContainmentReport WithFailures(IReadOnlyDictionary<ContainedLimit, string> failures)
    {
        if (failures.Count == 0)
        {
            return this;
        }
        var outcomes = Outcomes.Select(o => failures.TryGetValue(o.Limit, out var why) ? LimitOutcome.NotApplied(o.Limit, why) : o).ToImmutableArray();
        return this with { Outcomes = outcomes, CoversChildTree = false };
    }

    /// <summary>The report as lines an app can show.</summary>
    public string Describe()
    {
        var text = new StringBuilder();
        foreach (var outcome in Outcomes)
        {
            text.AppendLine(outcome.ToString());
        }
        text.AppendLine(CoversChildTree ? "the limits cover the child's own children" : "the limits do not cover the child's own children");
        if (HasEscapeWindow)
        {
            text.AppendLine("the process was already running: what it did before it was contained is outside the limits");
        }
        return text.ToString().TrimEnd();
    }

    public override string ToString() => Describe();
}
