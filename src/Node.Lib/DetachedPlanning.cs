using System.Collections.Immutable;

namespace Node.Lib.Processes;

/// <summary>What a Windows detached start met, step by step. A step not reached stays false, with the error of the step that stopped it.</summary>
internal sealed record DetachedFacts
{
    /// <summary>The first attempt, which asked to break away from the client's job, was refused, so the start went without.</summary>
    public bool BreakawayRefused { get; init; }

    /// <summary>The priority class read on the child while it was still suspended; null when it could not be read.</summary>
    public uint? ClassBefore { get; init; }

    public bool JobMade { get; init; }
    public string? JobError { get; init; }

    public bool Assigned { get; init; }
    public string? AssignError { get; init; }

    /// <summary>The job's priority-class limit was set.</summary>
    public bool LimitSet { get; init; }
    public string? LimitError { get; init; }

    /// <summary>The class read back from the child after the limit and SetPriorityClass; null when it could not be read.</summary>
    public uint? ClassReadBack { get; init; }

    /// <summary>The job's handle was copied into the child, so the name lives as long as the tree does.</summary>
    public bool Duplicated { get; init; }
    public string? DuplicateError { get; init; }

    public bool OutputOpened { get; init; }
    public string? OutputError { get; init; }
}

/// <summary>
/// The decisions of a detached start: which creation flags, which class to apply, what the report says. Pure and without a
/// platform attribute, so every fallback and its reason is tested on every OS, though only Windows starts a process by them.
/// </summary>
internal static class DetachedPlanning
{
    internal const uint CreateSuspended = 0x00000004;
    internal const uint CreateUnicodeEnvironment = 0x00000400;
    internal const uint CreateNewProcessGroup = 0x00000200;
    internal const uint ExtendedStartupInfoPresent = 0x00080000;
    internal const uint CreateBreakawayFromJob = 0x01000000;
    internal const uint CreateNoWindow = 0x08000000;

    /// <summary>A job is needed for a priority (its class limit holds the tree) or a group (the job is the group).</summary>
    internal static bool NeedsJob(DetachedOptions options) => options.Priority != DetachedPriority.Normal || options.GroupName is not null;

    /// <summary>
    /// The creation flags. The child is suspended when a job is needed, so it is bound before it runs. Never a priority class:
    /// one in the flags would be inherited unchecked and never read back, and the class is applied by the job and SetPriorityClass.
    /// </summary>
    internal static uint Flags(DetachedOptions options, bool breakaway)
    {
        var flags = CreateNoWindow | CreateUnicodeEnvironment | CreateNewProcessGroup;
        if (breakaway)
        {
            flags |= CreateBreakawayFromJob;
        }
        if (NeedsJob(options))
        {
            flags |= CreateSuspended;
        }
        if (options.OutputPath is not null)
        {
            flags |= ExtendedStartupInfoPresent;
        }
        return flags;
    }

    /// <summary>The Windows class a priority asks, or null for Normal (nothing asked).</summary>
    internal static uint? AskedClass(DetachedPriority priority) => priority switch
    {
        DetachedPriority.Idle => WindowsPriorityClass.Idle,
        DetachedPriority.BelowNormal => WindowsPriorityClass.BelowNormal,
        _ => null,
    };

    /// <summary>The class to apply: the lower of the child's current one and the asked one (never a raise), or null when none is asked.</summary>
    internal static uint? ClassToApply(DetachedOptions options, uint? current) =>
        AskedClass(options.Priority) is { } asked ? WindowsPriorityClass.Lower(current, asked) : null;

    /// <summary>What a Windows start says it held, from the options and what the start met.</summary>
    internal static DetachedReport Report(DetachedOptions options, DetachedFacts facts)
    {
        var outcomes = ImmutableArray.CreateBuilder<DetachedOutcome>();
        outcomes.Add(Breakaway(facts.BreakawayRefused));

        if (AskedClass(options.Priority) is { } asked)
        {
            outcomes.Add(Priority(asked, facts));
        }
        if (options.GroupName is { } name)
        {
            outcomes.Add(Group(name, facts));
        }
        if (options.OutputPath is { } path)
        {
            outcomes.Add(facts.OutputOpened
                ? DetachedOutcome.Applied(DetachedHold.Output, $"stdout and stderr share one handle to {path}; stdin is the null device")
                : DetachedOutcome.NotApplied(DetachedHold.Output, facts.OutputError ?? "the output file could not be opened"));
        }
        return new DetachedReport { Outcomes = outcomes.ToImmutable() };
    }

    /// <summary>A plain start (no option asked): breakaway alone.</summary>
    internal static DetachedReport PlainReport(bool breakawayRefused) =>
        new() { Outcomes = [Breakaway(breakawayRefused)] };

    /// <summary>The report of a system that cannot hold any asked option: each one said not available for <paramref name="reason"/>.</summary>
    internal static DetachedReport NotAvailable(DetachedOptions options, string reason)
    {
        var outcomes = ImmutableArray.CreateBuilder<DetachedOutcome>();
        if (options.Priority != DetachedPriority.Normal)
        {
            outcomes.Add(DetachedOutcome.NotAvailable(DetachedHold.Priority, reason));
        }
        if (options.GroupName is not null)
        {
            outcomes.Add(DetachedOutcome.NotAvailable(DetachedHold.Group, reason));
        }
        if (options.OutputPath is not null)
        {
            outcomes.Add(DetachedOutcome.NotAvailable(DetachedHold.Output, reason));
        }
        return new DetachedReport { Outcomes = outcomes.ToImmutable() };
    }

    private static DetachedOutcome Breakaway(bool refused) => refused
        ? DetachedOutcome.NotApplied(DetachedHold.Breakaway, "the client's job forbids breaking away, so the process was started inside it and ends with it")
        : DetachedOutcome.Applied(DetachedHold.Breakaway);

    private static DetachedOutcome Priority(uint asked, DetachedFacts facts)
    {
        var held = WindowsPriorityClass.Held(facts.ClassReadBack, asked);
        var treeReason = !facts.JobMade ? facts.JobError ?? "the job could not be made"
            : !facts.Assigned ? facts.AssignError ?? "the process could not join the job"
            : !facts.LimitSet ? facts.LimitError ?? "the job's priority-class limit could not be set"
            : null;

        if (held)
        {
            return treeReason is null
                ? DetachedOutcome.Applied(DetachedHold.Priority, $"{WindowsPriorityClass.Name(asked)} or lower, held on the whole tree by the job")
                : DetachedOutcome.Applied(DetachedHold.Priority, $"held on the process alone, not on what it starts: {treeReason}");
        }

        var seen = facts.ClassReadBack is { } read ? WindowsPriorityClass.Name(read) : "unreadable";
        var reason = $"the process is at the {seen} priority class, above the {WindowsPriorityClass.Name(asked)} one asked; a job above this one probably holds the class";
        return DetachedOutcome.NotApplied(DetachedHold.Priority, treeReason is null ? reason : $"{reason}; {treeReason}");
    }

    private static DetachedOutcome Group(string name, DetachedFacts facts)
    {
        if (!facts.JobMade)
        {
            return DetachedOutcome.NotApplied(DetachedHold.Group, facts.JobError ?? "the job could not be made");
        }
        if (!facts.Assigned)
        {
            return DetachedOutcome.NotApplied(DetachedHold.Group, facts.AssignError ?? "the process could not join the job");
        }
        if (!facts.Duplicated)
        {
            return DetachedOutcome.NotApplied(DetachedHold.Group,
                $"the job's handle could not be copied into the child, so the name would end with this process: {facts.DuplicateError ?? "DuplicateHandle failed"}");
        }
        return DetachedOutcome.Applied(DetachedHold.Group, $"job \"{name}\" takes the whole tree, kept by a handle in the child");
    }
}
