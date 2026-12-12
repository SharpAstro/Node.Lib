using System.Collections.Immutable;
using System.Diagnostics;

namespace Node.Lib.Processes;

// The seam between what ContainedProcess decides (pure code here, driven by a fake OS in tests) and what an OS layer
// does (the real layers come in the next legs: Windows job object, Linux wrappers, macOS taskpolicy).

internal enum ContainmentOsKind
{
    Windows,
    Linux,
    MacOS,
}

/// <summary>Whether the child is started under its limits, or an already running process is brought under them.</summary>
internal enum ContainmentMode
{
    Start,
    Contain,
}

/// <summary>What the OS was probed to be able to do. Every flag false is a system that can do none of it.</summary>
internal sealed record ContainmentCapabilities
{
    public required ContainmentOsKind Os { get; init; }

    /// <summary>The machine's logical processors; a Linux CPUQuota is a percent of ONE processor.</summary>
    public int ProcessorCount { get; init; } = 1;

    /// <summary>Windows: a job object can be created and the child assigned to it (a parent's job allows nesting).</summary>
    public bool JobObject { get; init; }

    /// <summary>Why <see cref="JobObject"/> is false, said to the app (for example a parent's job that refuses a nested one).</summary>
    public string? JobObjectReason { get; init; }

    /// <summary>Windows: the job's CPU rate control exists.</summary>
    public bool CpuRateControl { get; init; }

    /// <summary>Windows: process power throttling (EcoQoS) exists.</summary>
    public bool EcoQos { get; init; }

    /// <summary>Linux: <c>systemd-run --user --scope</c> works (a user manager is running).</summary>
    public bool SystemdRun { get; init; }

    /// <summary>Linux: <c>setpriv</c> is installed.</summary>
    public bool Setpriv { get; init; }

    /// <summary>Linux: <c>nice</c> is installed.</summary>
    public bool Nice { get; init; }

    /// <summary>Linux: <c>ionice</c> is installed.</summary>
    public bool Ionice { get; init; }

    /// <summary>macOS: <c>taskpolicy</c> is installed.</summary>
    public bool Taskpolicy { get; init; }

    /// <summary>
    /// Linux: the cgroup controllers delegated to the user's systemd manager (its <c>cgroup.controllers</c>), or null
    /// when they could not be read. systemd-run accepts a property whose controller is not delegated and ignores it.
    /// </summary>
    public ImmutableHashSet<string>? UserControllers { get; init; }
}

internal enum ContainmentStepKind
{
    // Windows job object and process calls, in order.
    CreateJob,
    KillOnClose,
    CpuHardCap,        // Value: hundredths of a percent of the machine (JobObjectCpuRateControlInformation)
    CpuWeight,         // Value: 1..9 (the job object's weight scale)
    JobMemoryLimit,    // Value: bytes
    PriorityBelowNormal,
    PriorityIdle,
    MemoryPriorityLow, // Value: 1 when Idle was asked (a failure is said on Idle), 0 when only Background was
    EcoQos,

    // A running process on Unix.
    SetNice,           // Value: the nice increment
    SetIoIdle,         // ionice -c3 on a running process
    SetDarwinBackground,
}

internal sealed record ContainmentStep(ContainmentStepKind Kind, long Value);

/// <summary>What an OS layer is told to do, and what it will report.</summary>
internal sealed record ContainmentPlan
{
    public required ContainmentOsKind Os { get; init; }
    public required ContainmentMode Mode { get; init; }

    /// <summary>Calls the OS layer makes, in order (Windows job calls; in-place calls on a running process).</summary>
    public ImmutableArray<ContainmentStep> Steps { get; init; } = [];

    /// <summary>
    /// The argv put before the command (Start only). Each wrapper execs in place, so the pid stays the child's:
    /// systemd-run --scope, then setpriv, then nice, then ionice, or taskpolicy on macOS. Empty when none is needed.
    /// </summary>
    public ImmutableArray<string> Wrapper { get; init; } = [];

    /// <summary>
    /// Linux <c>PR_SET_PDEATHSIG</c> fires when the forking THREAD ends, not the process. The plan deals with it by
    /// asking the OS layer to fork from one dedicated long-lived thread that lives as long as the child.
    /// </summary>
    public bool NeedsLongLivedLauncherThread { get; init; }

    /// <summary>macOS has no pdeathsig: the parent kills the child itself on its own orderly exit.</summary>
    public bool ParentKillsOnExit { get; init; }

    public required ContainmentReport Report { get; init; }

    /// <summary>The command put behind <see cref="Wrapper"/>; the original when there is no wrapper.</summary>
    public (string FileName, ImmutableArray<string> Arguments) Wrap(ProcessStartInfo start)
    {
        if (Wrapper.IsEmpty)
        {
            return (start.FileName, [.. start.ArgumentList]);
        }
        if (!string.IsNullOrEmpty(start.Arguments))
        {
            throw new ArgumentException("A contained start takes its arguments in ArgumentList, not in the Arguments string, so a wrapper can go in front of them.", nameof(start));
        }
        var arguments = Wrapper.Skip(1).Append(start.FileName).Concat(start.ArgumentList).ToImmutableArray();
        return (Wrapper[0], arguments);
    }
}

/// <summary>What an OS layer returns once it has started or adopted a process.</summary>
internal sealed record ContainmentLaunch
{
    public required Process Process { get; init; }

    /// <summary>
    /// Completes once, when the child exits, and never faults. One per launch, made before the Process is handed out and
    /// without Process.Exited on it, so no other waiter on that Process can make this launch miss the exit.
    /// </summary>
    public required Task Exit { get; init; }

    /// <summary>The group (a job handle) that Release and Dispose act on; null when there is none.</summary>
    public IDisposable? Group { get; init; }

    /// <summary>Limits that were planned but failed when made (a nested job refused, a call denied), with the reason.</summary>
    public IReadOnlyDictionary<ContainedLimit, string> Failures { get; init; } = new Dictionary<ContainedLimit, string>();

    /// <summary>The parent ends of redirected standard streams (Windows pipes); null for a stream that was not redirected.</summary>
    public Stream? StandardInput { get; init; }
    public Stream? StandardOutput { get; init; }
    public Stream? StandardError { get; init; }
}

/// <summary>What the OS can do and is asked. The real layers are the next legs'; tests use a fake.</summary>
internal interface IContainmentOs
{
    ContainmentOsKind Kind { get; }

    ContainmentCapabilities Probe();

    /// <summary>Starts the command (already wrapped by the plan) and applies the plan's steps before it runs.</summary>
    ContainmentLaunch Launch(ProcessStartInfo start, ContainmentPlan plan);

    /// <summary>Applies the plan's steps to a process that is already running.</summary>
    ContainmentLaunch Adopt(Process process, ContainmentPlan plan);

    /// <summary>Clears dies-with-parent for a graceful stop (Windows: kill-on-close off on the job); says whether it held.</summary>
    LimitOutcome Release(IDisposable? group);
}

internal interface IContainmentPlanner
{
    ContainmentPlan Plan(ProcessLimits limits, ContainmentCapabilities capabilities, ContainmentMode mode);
}

internal static class ContainmentPlanner
{
    public static IContainmentPlanner For(ContainmentOsKind os) => os switch
    {
        ContainmentOsKind.Windows => new WindowsContainmentPlanner(),
        ContainmentOsKind.Linux => new LinuxContainmentPlanner(),
        _ => new MacContainmentPlanner(),
    };

    /// <summary>
    /// The limits a failed job step leaves unapplied. PriorityBelowNormal is left out: Background is decided only by the direct
    /// SetPriorityClass and memory-priority calls, which hold even when the job (or a nested one) is refused.
    /// </summary>
    internal static IReadOnlyList<(ContainedLimit Limit, string Reason)> JobFailures(IEnumerable<ContainmentStepKind> steps, string reason) =>
        [.. steps.Where(k => k is not (ContainmentStepKind.PriorityBelowNormal or ContainmentStepKind.PriorityIdle)).Select(k => (LimitOf(k), reason)).DistinctBy(f => f.Item1)];

    /// <summary>As the kinds overload, but a MemoryPriorityLow step is attributed by its Value (Idle when 1), so Windows and Unix say the same.</summary>
    internal static IReadOnlyList<(ContainedLimit Limit, string Reason)> JobFailures(IEnumerable<ContainmentStep> steps, string reason) =>
        [.. steps.Where(s => s.Kind is not (ContainmentStepKind.PriorityBelowNormal or ContainmentStepKind.PriorityIdle)).Select(s => (LimitOf(s), reason)).DistinctBy(f => f.Item1)];

    /// <summary>
    /// The limit a step belongs to. The kind alone says Background for MemoryPriorityLow; a step carries Idle in its Value
    /// (1), which is how a failure of the one memory-priority call is said on Idle when Idle was asked and on Background
    /// when only Background was.
    /// </summary>
    internal static ContainedLimit LimitOf(ContainmentStep step) =>
        step.Kind == ContainmentStepKind.MemoryPriorityLow && step.Value == 1 ? ContainedLimit.Idle : LimitOf(step.Kind);

    internal static ContainedLimit LimitOf(ContainmentStepKind kind) => kind switch
    {
        ContainmentStepKind.KillOnClose => ContainedLimit.DiesWithParent,
        ContainmentStepKind.CpuHardCap => ContainedLimit.CpuCap,
        ContainmentStepKind.CpuWeight => ContainedLimit.CpuWeight,
        ContainmentStepKind.JobMemoryLimit => ContainedLimit.MemoryMax,
        ContainmentStepKind.PriorityBelowNormal or ContainmentStepKind.MemoryPriorityLow => ContainedLimit.Background,
        ContainmentStepKind.PriorityIdle => ContainedLimit.Idle,
        _ => ContainedLimit.EfficiencyCores,
    };

    internal static ContainmentReport Report(IEnumerable<LimitOutcome> outcomes, bool coversChildTree, ContainmentMode mode) => new()
    {
        Outcomes = [.. outcomes],
        CoversChildTree = coversChildTree,
        HasEscapeWindow = mode == ContainmentMode.Contain,
    };
}

internal sealed class WindowsContainmentPlanner : IContainmentPlanner
{
    public ContainmentPlan Plan(ProcessLimits limits, ContainmentCapabilities caps, ContainmentMode mode)
    {
        var steps = new List<ContainmentStep>();
        var outcomes = new List<LimitOutcome>();
        var wantsJob = limits.CpuCapPercent is not null || limits.CpuWeight is not null || limits.MemoryMaxBytes is not null || limits.DiesWithParent || limits.Idle;
        var job = wantsJob && caps.JobObject;
        var noJob = caps.JobObjectReason ?? "a job object could not be created or joined here";

        if (job)
        {
            steps.Add(new ContainmentStep(ContainmentStepKind.CreateJob, 0));
        }

        if (limits.CpuCapPercent is { } cap)
        {
            if (!job)
            {
                outcomes.Add(LimitOutcome.NotAvailable(ContainedLimit.CpuCap, noJob));
            }
            else if (!caps.CpuRateControl)
            {
                outcomes.Add(LimitOutcome.NotAvailable(ContainedLimit.CpuCap, "this Windows has no job CPU rate control"));
            }
            else
            {
                steps.Add(new ContainmentStep(ContainmentStepKind.CpuHardCap, (long)Math.Ceiling(cap * 100)));
                outcomes.Add(LimitOutcome.Applied(ContainedLimit.CpuCap));
            }
        }

        if (limits.CpuWeight is { } weight)
        {
            if (!job)
            {
                outcomes.Add(LimitOutcome.NotAvailable(ContainedLimit.CpuWeight, noJob));
            }
            else if (!caps.CpuRateControl)
            {
                outcomes.Add(LimitOutcome.NotAvailable(ContainedLimit.CpuWeight, "this Windows has no job CPU rate control"));
            }
            else if (limits.CpuCapPercent is not null)
            {
                // A job's CPU rate control is a hard cap or a weight, never both.
                outcomes.Add(LimitOutcome.NotApplied(ContainedLimit.CpuWeight, "a Windows job takes a hard cap or a weight, not both; the cap was used"));
            }
            else
            {
                var scaled = Math.Clamp((long)Math.Ceiling(weight * 9.0 / 10000.0), 1, 9);
                steps.Add(new ContainmentStep(ContainmentStepKind.CpuWeight, scaled));
                outcomes.Add(LimitOutcome.Applied(ContainedLimit.CpuWeight, $"weight {weight} on the job's scale of 1 to 9 is {scaled}"));
            }
        }

        if (limits.MemoryMaxBytes is { } memory)
        {
            if (job)
            {
                steps.Add(new ContainmentStep(ContainmentStepKind.JobMemoryLimit, memory));
                outcomes.Add(LimitOutcome.Applied(ContainedLimit.MemoryMax));
            }
            else
            {
                outcomes.Add(LimitOutcome.NotAvailable(ContainedLimit.MemoryMax, noJob));
            }
        }

        // Idle decides the class when both are asked: one priority step and one memory-priority step.
        if (limits.Idle)
        {
            steps.Add(new ContainmentStep(ContainmentStepKind.PriorityIdle, 0));
            steps.Add(new ContainmentStep(ContainmentStepKind.MemoryPriorityLow, 1));
            outcomes.Add(LimitOutcome.Applied(ContainedLimit.Idle, job
                ? "idle priority class through the job's priority limit, and low memory priority; I/O priority is not lowered"
                : "idle priority class by a direct call, and low memory priority; there is no job, so a parent job holding the class may keep it higher; I/O priority is not lowered"));
        }
        if (limits.Background)
        {
            if (limits.Idle)
            {
                outcomes.Add(LimitOutcome.Applied(ContainedLimit.Background, "Idle was asked too, and its lower class holds"));
            }
            else
            {
                steps.Add(new ContainmentStep(ContainmentStepKind.PriorityBelowNormal, 0));
                steps.Add(new ContainmentStep(ContainmentStepKind.MemoryPriorityLow, 0));
                outcomes.Add(LimitOutcome.Applied(ContainedLimit.Background, "below normal priority class and low memory priority; I/O priority is not lowered"));
            }
        }

        if (limits.EfficiencyCores)
        {
            if (caps.EcoQos)
            {
                steps.Add(new ContainmentStep(ContainmentStepKind.EcoQos, 0));
                outcomes.Add(LimitOutcome.Applied(ContainedLimit.EfficiencyCores, "through EcoQoS, which schedules onto efficiency cores where the machine has them"));
            }
            else
            {
                outcomes.Add(LimitOutcome.NotAvailable(ContainedLimit.EfficiencyCores, "this Windows has no EcoQoS"));
            }
        }

        if (limits.DiesWithParent)
        {
            if (job)
            {
                steps.Add(new ContainmentStep(ContainmentStepKind.KillOnClose, 0));
                outcomes.Add(LimitOutcome.Applied(ContainedLimit.DiesWithParent, "the job kills the tree when its handle closes, also when the parent crashes"));
            }
            else
            {
                outcomes.Add(LimitOutcome.NotAvailable(ContainedLimit.DiesWithParent, noJob));
            }
        }

        return new ContainmentPlan
        {
            Os = ContainmentOsKind.Windows,
            Mode = mode,
            Steps = [.. steps],
            Report = ContainmentPlanner.Report(Order(outcomes), job, mode),
        };
    }

    private static IEnumerable<LimitOutcome> Order(List<LimitOutcome> outcomes) => outcomes.OrderBy(o => o.Limit);
}

internal sealed class LinuxContainmentPlanner : IContainmentPlanner
{
    public ContainmentPlan Plan(ProcessLimits limits, ContainmentCapabilities caps, ContainmentMode mode)
    {
        var outcomes = new List<LimitOutcome>();
        var steps = new List<ContainmentStep>();
        var wrapper = new List<string>();
        var start = mode == ContainmentMode.Start;
        const string NoSystemd = "systemd-run --user is not available (a container, or WSL without systemd)";
        const string Running = "a running process cannot be moved into a cgroup scope";

        // Scope first: cgroup v2 through a transient systemd user scope. Never RLIMIT_AS (the .NET GC reserves far
        // more address space than it commits); MemoryMax limits what is used.
        var wantsScope = limits.CpuCapPercent is not null || limits.CpuWeight is not null || limits.MemoryMaxBytes is not null;
        var scope = wantsScope && start && caps.SystemdRun;
        if (scope)
        {
            wrapper.AddRange(["systemd-run", "--user", "--scope", "--quiet"]);
            if (limits.CpuCapPercent is { } cap)
            {
                // CPUQuota is a percent of one processor; the cap is a percent of the machine.
                var quota = Math.Max(1, (long)Math.Ceiling(cap * Math.Max(1, caps.ProcessorCount)));
                wrapper.Add("-p");
                wrapper.Add($"CPUQuota={quota}%");
            }
            if (limits.CpuWeight is { } weight)
            {
                wrapper.Add("-p");
                wrapper.Add($"CPUWeight={weight}");
            }
            if (limits.MemoryMaxBytes is { } memory)
            {
                wrapper.Add("-p");
                wrapper.Add($"MemoryMax={memory}");
                // MemoryMax alone makes the kernel reclaim into swap; with swap this is slowed, not stopped. Swap capped at 0 makes it a ceiling.
                wrapper.Add("-p");
                wrapper.Add("MemorySwapMax=0");
            }
            wrapper.Add("--");
        }

        void Group(ContainedLimit limit, bool asked, string controller, string? detail = null)
        {
            if (!asked)
            {
                return;
            }
            if (!scope)
            {
                outcomes.Add(LimitOutcome.NotAvailable(limit, start ? NoSystemd : Running));
            }
            else if (caps.UserControllers is { } delegated && !delegated.Contains(controller))
            {
                // systemd-run takes the property and the kernel does not enforce it: said, not reported as applied.
                outcomes.Add(LimitOutcome.NotAvailable(limit, $"the {controller} controller is not delegated to this user's systemd manager, so the scope's limit would not be enforced"));
            }
            else
            {
                var unknown = caps.UserControllers is null ? "the user manager's delegated controllers could not be read, so this is what was asked, not read back" : null;
                outcomes.Add(LimitOutcome.Applied(limit, string.Join("; ", new[] { detail, unknown }.Where(s => s is not null)) is { Length: > 0 } why ? why : null));
            }
        }
        Group(ContainedLimit.CpuCap, limits.CpuCapPercent is not null, "cpu");
        Group(ContainedLimit.CpuWeight, limits.CpuWeight is not null, "cpu");
        Group(ContainedLimit.MemoryMax, limits.MemoryMaxBytes is not null, "memory", "swap is capped at 0 too, so the child cannot page out past the ceiling");
        // The scope covers the child tree only where one of its limits is enforced.
        var scopeHolds = scope && outcomes.Any(o => o.Status == LimitStatus.Applied);

        var needsThread = false;
        if (limits.DiesWithParent)
        {
            if (!start)
            {
                outcomes.Add(LimitOutcome.NotAvailable(ContainedLimit.DiesWithParent, "PR_SET_PDEATHSIG cannot be set on a running process"));
            }
            else if (!caps.Setpriv)
            {
                outcomes.Add(LimitOutcome.NotAvailable(ContainedLimit.DiesWithParent, "setpriv (util-linux) is not installed"));
            }
            else
            {
                wrapper.AddRange(["setpriv", "--pdeathsig", "KILL"]);
                needsThread = true;
                outcomes.Add(LimitOutcome.Applied(ContainedLimit.DiesWithParent, "ends with the thread that started it, which stays alive as long as the child; only the child itself, not its own children"));
            }
        }

        // Idle is nice 19 and the idle I/O class; Background is nice 10 and the same I/O class. Asked together: one nice (19), one ionice.
        // SCHED_IDLE (chrt --idle) is not used; it may be a later addition.
        if (limits.Background || limits.Idle)
        {
            var niceValue = limits.Idle ? 19 : 10;
            var detail = caps.Ionice ? $"nice {niceValue} and idle I/O class" : $"nice {niceValue} only; ionice is not installed, so I/O priority is unchanged";
            var detailed = start ? detail : detail + " (set on a running process: its main thread only, other threads keep their priority)";
            if (!caps.Nice)
            {
                if (limits.Idle)
                {
                    outcomes.Add(LimitOutcome.NotAvailable(ContainedLimit.Idle, "nice is not installed"));
                }
                if (limits.Background)
                {
                    outcomes.Add(LimitOutcome.NotAvailable(ContainedLimit.Background, "nice is not installed"));
                }
            }
            else
            {
                if (start)
                {
                    wrapper.AddRange(["nice", "-n", niceValue.ToString()]);
                    if (caps.Ionice)
                    {
                        wrapper.AddRange(["ionice", "-c3"]);
                    }
                }
                else
                {
                    steps.Add(new ContainmentStep(ContainmentStepKind.SetNice, niceValue));
                    if (caps.Ionice)
                    {
                        steps.Add(new ContainmentStep(ContainmentStepKind.SetIoIdle, 0));
                    }
                }
                if (limits.Idle)
                {
                    outcomes.Add(LimitOutcome.Applied(ContainedLimit.Idle, detailed));
                }
                if (limits.Background)
                {
                    outcomes.Add(LimitOutcome.Applied(ContainedLimit.Background, limits.Idle ? "Idle was asked too, and its lower class holds: " + detailed : detailed));
                }
            }
        }

        if (limits.EfficiencyCores)
        {
            outcomes.Add(LimitOutcome.NotAvailable(ContainedLimit.EfficiencyCores, "Linux has no portable way to ask for efficiency cores"));
        }

        return new ContainmentPlan
        {
            Os = ContainmentOsKind.Linux,
            Mode = mode,
            Steps = [.. steps],
            Wrapper = [.. wrapper],
            NeedsLongLivedLauncherThread = needsThread,
            Report = ContainmentPlanner.Report(outcomes.OrderBy(o => o.Limit), scopeHolds, mode),
        };
    }
}

internal sealed class MacContainmentPlanner : IContainmentPlanner
{
    public ContainmentPlan Plan(ProcessLimits limits, ContainmentCapabilities caps, ContainmentMode mode)
    {
        var outcomes = new List<LimitOutcome>();
        var steps = new List<ContainmentStep>();
        var wrapper = new List<string>();
        const string NoCaps = "macOS has no CPU or memory limit for a process";

        if (limits.CpuCapPercent is not null)
        {
            outcomes.Add(LimitOutcome.NotAvailable(ContainedLimit.CpuCap, NoCaps));
        }
        if (limits.CpuWeight is not null)
        {
            outcomes.Add(LimitOutcome.NotAvailable(ContainedLimit.CpuWeight, NoCaps));
        }
        if (limits.MemoryMaxBytes is not null)
        {
            outcomes.Add(LimitOutcome.NotAvailable(ContainedLimit.MemoryMax, NoCaps));
        }

        // taskpolicy -b is the lowest policy macOS has, so Idle and Background are the same call, planned once.
        if (limits.Background || limits.Idle)
        {
            LimitOutcome Outcome(ContainedLimit limit, string reason, bool ok) =>
                ok ? LimitOutcome.Applied(limit, reason) : LimitOutcome.NotAvailable(limit, reason);
            var start = mode == ContainmentMode.Start;
            var ok = !start || caps.Taskpolicy;
            if (ok)
            {
                if (start)
                {
                    wrapper.AddRange(["taskpolicy", "-b"]);
                }
                else
                {
                    steps.Add(new ContainmentStep(ContainmentStepKind.SetDarwinBackground, 0));
                }
            }
            if (limits.Idle)
            {
                outcomes.Add(Outcome(ContainedLimit.Idle, ok ? "taskpolicy -b, macOS's lowest policy (the same as Background)" : "taskpolicy is not installed", ok));
            }
            if (limits.Background)
            {
                var reason = !ok ? "taskpolicy is not installed"
                    : limits.Idle ? "taskpolicy -b, once, for Idle too"
                    : start ? "taskpolicy -b: lower CPU, I/O and memory priority" : "taskpolicy -b on the running process";
                outcomes.Add(Outcome(ContainedLimit.Background, reason, ok));
            }
        }

        if (limits.EfficiencyCores)
        {
            outcomes.Add(LimitOutcome.NotAvailable(ContainedLimit.EfficiencyCores, "macOS cannot be told to use efficiency cores; background priority lets its scheduler prefer them"));
        }

        var parentKills = false;
        if (limits.DiesWithParent)
        {
            parentKills = true;
            outcomes.Add(LimitOutcome.Applied(ContainedLimit.DiesWithParent, "the parent kills the child when it exits in order; a parent that crashes or is killed leaves it running"));
        }

        return new ContainmentPlan
        {
            Os = ContainmentOsKind.MacOS,
            Mode = mode,
            Steps = [.. steps],
            Wrapper = [.. wrapper],
            ParentKillsOnExit = parentKills,
            Report = ContainmentPlanner.Report(outcomes.OrderBy(o => o.Limit), false, mode),
        };
    }
}
