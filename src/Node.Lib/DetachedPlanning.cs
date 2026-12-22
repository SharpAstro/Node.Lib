using System.Collections.Immutable;
using System.Globalization;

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

/// <summary>What a Windows group read met: the job opened by name, its accounting and its list queried, what they gave. A step not reached stays false with the error of the step that stopped it.</summary>
internal sealed record DetachedGroupFacts
{
    public bool Opened { get; init; }
    public string? OpenError { get; init; }
    public bool Queried { get; init; }
    public string? QueryError { get; init; }
    public ImmutableArray<int> ProcessIds { get; init; } = [];

    /// <summary>The job accounting's user plus kernel time; null when the job was not opened or the query was refused.</summary>
    public TimeSpan? CpuTime { get; init; }
    public string? CpuTimeError { get; init; }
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

    // ---- Reading a group's members ----

    /// <summary>The offset of the id list in a JOBOBJECT_BASIC_PROCESS_ID_LIST: two DWORD counts, then ULONG_PTR ids (4 + 4 = 8 aligns for both pointer sizes).</summary>
    internal const int ProcessIdListOffset = 8;

    /// <summary>NumberOfAssignedProcesses, the first DWORD: how many processes the job holds, which may be more than the buffer listed. 0 for a buffer too short to hold it.</summary>
    internal static int AssignedProcessCount(ReadOnlySpan<byte> buffer) =>
        buffer.Length < 4 ? 0 : (int)Math.Min(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(buffer), int.MaxValue);

    /// <summary>True when a buffer lists as many ids as the job says it holds (a list shorter than NumberOfAssignedProcesses is partial).</summary>
    internal static bool IsCompleteIdList(ReadOnlySpan<byte> buffer, int pointerSize)
    {
        if (buffer.Length < ProcessIdListOffset)
        {
            return false;
        }
        var assigned = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        var listed = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(buffer[4..]);
        return listed >= assigned && (buffer.Length - ProcessIdListOffset) / pointerSize >= listed;
    }

    /// <summary>
    /// The ids in a JOBOBJECT_BASIC_PROCESS_ID_LIST buffer (NumberOfAssignedProcesses, NumberOfProcessIdsInList, then
    /// ULONG_PTR ids from offset 8), sorted and distinct, for the given pointer size (4 or 8). A buffer shorter than its
    /// own count says, or than the header, yields only the ids it really holds.
    /// </summary>
    internal static ImmutableArray<int> DecodeProcessIds(ReadOnlySpan<byte> buffer, int pointerSize)
    {
        if (pointerSize is not (4 or 8))
        {
            throw new ArgumentOutOfRangeException(nameof(pointerSize), pointerSize, "A pointer is 4 or 8 bytes.");
        }
        if (buffer.Length < ProcessIdListOffset)
        {
            return [];
        }

        var listed = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(buffer[4..]);
        var room = (buffer.Length - ProcessIdListOffset) / pointerSize;
        var count = (int)Math.Min(listed, room);
        var ids = new SortedSet<int>();
        for (var i = 0; i < count; i++)
        {
            var at = buffer[(ProcessIdListOffset + i * pointerSize)..];
            var id = pointerSize == 8 ? System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(at) : System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(at);
            if (id <= int.MaxValue)
            {
                ids.Add((int)id);
            }
        }
        return [.. ids];
    }

    /// <summary>What a Windows group read answers, from what the read met.</summary>
    internal static DetachedGroupMembers WindowsGroupMembers(DetachedGroupFacts facts)
    {
        if (!facts.Opened)
        {
            return new DetachedGroupMembers { Found = false, Reason = $"the job object could not be opened by that name ({facts.OpenError ?? "it does not exist, or its last handle is closed"})" };
        }
        // The accounting is its own query, so it is said and carried whatever became of the list.
        var noCpuTime = facts.CpuTime is null ? $"; its CPU time could not be read ({facts.CpuTimeError ?? "the query was refused"})" : "";
        if (!facts.Queried)
        {
            return new DetachedGroupMembers
            {
                Found = false,
                CpuTime = facts.CpuTime,
                Reason = $"the job object was opened but its process list could not be read ({facts.QueryError ?? "the query was refused"}){noCpuTime}",
            };
        }
        var read = facts.ProcessIds.IsEmpty ? "the job object's process list is empty" : $"read the job object's process list ({facts.ProcessIds.Length} process{(facts.ProcessIds.Length == 1 ? "" : "es")})";
        return new DetachedGroupMembers
        {
            Found = true,
            ProcessIds = facts.ProcessIds,
            CpuTime = facts.CpuTime,
            Reason = read + noCpuTime,
        };
    }
}

/// <summary>What a Linux or macOS machine has for a detached start, found once per process through <see cref="IUnixTools"/>.</summary>
internal sealed record DetachedUnixTools
{
    public required ContainmentOsKind Os { get; init; }

    /// <summary><c>setsid</c> is installed (Linux).</summary>
    public bool Setsid { get; init; }

    public bool Nice { get; init; }
    public bool Ionice { get; init; }

    /// <summary><c>taskpolicy</c> is installed (macOS).</summary>
    public bool Taskpolicy { get; init; }

    /// <summary>The bash that closes any descriptor number, or null for a plain <c>/bin/sh</c> (descriptors 3 to 9 only).</summary>
    public string? Bash { get; init; }

    /// <summary><c>systemd-run --user --scope</c> made a scope when asked.</summary>
    public bool ScopeWorks { get; init; }

    /// <summary>
    /// <c>systemd-run --scope</c> takes <c>--expand-environment=no</c> (systemd 254 or newer). Without it systemd-run expands
    /// <c>${NAME}</c> in the command's argv itself (from 258 on), so the flag is passed whenever it is known; an older systemd does
    /// not expand for scopes and does not know the flag.
    /// </summary>
    public bool ScopeNoExpand { get; init; }

    /// <summary>Why <see cref="ScopeWorks"/> is false: the probe's own output.</summary>
    public string? ScopeReason { get; init; }
}

/// <summary>What a Linux or macOS detached start runs and says it held. Pure: the argv is the whole decision.</summary>
internal sealed record DetachedUnixPlan
{
    public required string Program { get; init; }
    public required ImmutableArray<string> Arguments { get; init; }
    public required DetachedReport Report { get; init; }

    /// <summary>The systemd scope unit (without its <c>.scope</c> suffix) the command runs in, or null.</summary>
    public string? Unit { get; init; }
}

/// <summary>
/// The Linux and macOS half of a detached start, decided from what the machine has. Nothing here starts a process, so every
/// case (a scope or not, setsid or not, nice and ionice present or not, output or not) is tested on any OS by its argv.
/// </summary>
internal static class DetachedUnixPlanner
{
    /// <summary>Everything a plan can ask of the machine, probed once: the cheap lookups, and the scope only when <paramref name="probeScope"/>.</summary>
    internal static DetachedUnixTools Probe(IUnixTools tools, ContainmentOsKind os, bool probeScope)
    {
        if (os == ContainmentOsKind.MacOS)
        {
            return new DetachedUnixTools
            {
                Os = os,
                Taskpolicy = tools.FileExists("/usr/sbin/taskpolicy") || tools.OnPath("taskpolicy"),
                Bash = Bash(tools),
            };
        }
        var (works, reason) = probeScope ? UnixProbe.ScopeProbe(tools) : (false, null);
        var noExpand = works && UnixProbe.ScopeTakesNoExpand(tools);
        return new DetachedUnixTools
        {
            Os = os,
            Setsid = tools.OnPath("setsid"),
            Nice = tools.OnPath("nice"),
            Ionice = tools.OnPath("ionice"),
            Bash = Bash(tools),
            ScopeWorks = works,
            ScopeNoExpand = noExpand,
            ScopeReason = reason,
        };
    }

    private static string? Bash(IUnixTools tools) => new[] { "/bin/bash", "/usr/bin/bash" }.FirstOrDefault(tools.FileExists);

    /// <summary>The scope unit's name: the group's with every character systemd does not allow in one made an underscore.</summary>
    internal static string ScopeUnit(string group) =>
        string.Concat(group.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' ? c : '_'));

    /// <summary>
    /// Closes every descriptor above 2 (a started process keeps its stdio and nothing else the node held open without
    /// close-on-exec). dash takes only single-digit descriptors in a redirection, so any number needs bash; without bash 3 to 9 go.
    /// </summary>
    internal const string CloseAllDescriptors =
        "for f in /proc/self/fd/* /dev/fd/*; do n=${f##*/}; case $n in ''|*[!0-9]*) continue;; esac; [ \"$n\" -gt 2 ] && eval \"exec $n>&-\"; done 2>/dev/null";

    internal const string CloseLowDescriptors = "for n in 3 4 5 6 7 8 9; do eval \"exec $n>&-\"; done";

    /// <summary>
    /// The prelude's script. The output path and the command arrive as positional parameters ($1, then the command and its
    /// arguments), never inside this text, so nothing a caller passes is ever read as shell.
    /// </summary>
    internal static string Prelude(bool bash) =>
        $"out=$1; shift; {(bash ? CloseAllDescriptors : CloseLowDescriptors)}; exec </dev/null >\"$out\" 2>&1; exec \"$@\"";

    internal static DetachedUnixPlan Plan(DetachedOptions options, DetachedUnixTools tools, string path, IReadOnlyList<string> arguments)
    {
        if (!options.AsksAnything)
        {
            return new DetachedUnixPlan { Program = path, Arguments = [.. arguments], Report = new DetachedReport { Outcomes = [] } };
        }
        return tools.Os == ContainmentOsKind.MacOS ? PlanMac(options, tools, path, arguments) : PlanLinux(options, tools, path, arguments);
    }

    private static DetachedUnixPlan PlanLinux(DetachedOptions options, DetachedUnixTools tools, string path, IReadOnlyList<string> arguments)
    {
        var outcomes = ImmutableArray.CreateBuilder<DetachedOutcome>();
        var argv = ImmutableArray.CreateBuilder<string>();
        string? unit = null;
        var scoped = options.GroupName is not null && tools.ScopeWorks;
        if (scoped)
        {
            unit = ScopeUnit(options.GroupName!);
            argv.AddRange("systemd-run", "--user", "--scope", "--quiet", "--collect", $"--unit={unit}");
            if (tools.ScopeNoExpand)
            {
                // systemd-run would otherwise expand ${NAME} in the prelude, the command and the output path itself.
                argv.Add(UnixProbe.NoExpand);
            }
        }
        if (tools.Setsid)
        {
            argv.Add("setsid");
            outcomes.Add(DetachedOutcome.Applied(DetachedHold.Breakaway, "started in a session of its own"));
        }
        else
        {
            outcomes.Add(DetachedOutcome.NotApplied(DetachedHold.Breakaway, "setsid is not installed, so the process shares the client's session"));
        }

        if (options.Priority != DetachedPriority.Normal)
        {
            var idle = options.Priority == DetachedPriority.Idle;
            if (tools.Nice)
            {
                argv.AddRange("nice", "-n", idle ? "19" : "10");
                if (idle && tools.Ionice)
                {
                    argv.AddRange("ionice", "-c3");
                }
                outcomes.Add(DetachedOutcome.Applied(DetachedHold.Priority, (idle, tools.Ionice) switch
                {
                    (true, true) => "nice 19 and the idle I/O class, inherited by everything it starts; a nice only ever lowers",
                    (true, false) => "nice 19, inherited by everything it starts; ionice is not installed, so the I/O class is unchanged",
                    _ => "nice 10, inherited by everything it starts; a nice only ever lowers",
                }));
            }
            else
            {
                outcomes.Add(DetachedOutcome.NotAvailable(DetachedHold.Priority, "nice is not installed"));
            }
        }

        if (options.GroupName is { } group)
        {
            if (scoped)
            {
                outcomes.Add(DetachedOutcome.Applied(DetachedHold.Scope, $"scope \"{unit}.scope\" in the user's systemd manager"));
                outcomes.Add(DetachedOutcome.Applied(DetachedHold.Group, $"scope unit \"{unit}.scope\" takes the whole tree"));
            }
            else
            {
                var reason = tools.ScopeReason ?? "no systemd scope could be made";
                outcomes.Add(DetachedOutcome.NotAvailable(DetachedHold.Scope, reason));
                outcomes.Add(tools.Setsid
                    ? DetachedOutcome.Applied(DetachedHold.Group, $"\"{group}\" is the session's process group, ended by the started process id; there is no scope")
                    : DetachedOutcome.NotAvailable(DetachedHold.Group, $"neither a scope ({reason}) nor setsid is here, so nothing can end the tree as one"));
            }
        }

        AddCommand(options, tools, path, arguments, argv, outcomes);
        return new DetachedUnixPlan { Program = argv[0], Arguments = [.. argv.Skip(1)], Report = new DetachedReport { Outcomes = outcomes.ToImmutable() }, Unit = unit };
    }

    private static DetachedUnixPlan PlanMac(DetachedOptions options, DetachedUnixTools tools, string path, IReadOnlyList<string> arguments)
    {
        var outcomes = ImmutableArray.CreateBuilder<DetachedOutcome>();
        var argv = ImmutableArray.CreateBuilder<string>();
        outcomes.Add(DetachedOutcome.Applied(DetachedHold.Breakaway, "a Unix child outlives its parent; there is no job to break away from"));
        if (options.Priority != DetachedPriority.Normal)
        {
            if (tools.Taskpolicy)
            {
                argv.AddRange("taskpolicy", "-b");
                outcomes.Add(DetachedOutcome.Applied(DetachedHold.Priority, "taskpolicy -b (background), inherited by everything it starts; macOS has one background level for Idle and BelowNormal"));
            }
            else
            {
                outcomes.Add(DetachedOutcome.NotAvailable(DetachedHold.Priority, "taskpolicy is not installed"));
            }
        }
        if (options.GroupName is not null)
        {
            outcomes.Add(DetachedOutcome.NotAvailable(DetachedHold.Group, "macOS has no setsid tool and no scope, so there is no group to end by name"));
        }

        AddCommand(options, tools, path, arguments, argv, outcomes);
        return new DetachedUnixPlan { Program = argv[0], Arguments = [.. argv.Skip(1)], Report = new DetachedReport { Outcomes = outcomes.ToImmutable() } };
    }

    /// <summary>The output prelude when output is asked, then the command, each passed as an argument of the one before it.</summary>
    private static void AddCommand(DetachedOptions options, DetachedUnixTools tools, string path, IReadOnlyList<string> arguments,
        ImmutableArray<string>.Builder argv, ImmutableArray<DetachedOutcome>.Builder outcomes)
    {
        if (options.OutputPath is { } output)
        {
            var bash = tools.Bash is not null;
            argv.AddRange(tools.Bash ?? "/bin/sh", "-c", Prelude(bash), "sh", output);
            outcomes.Add(DetachedOutcome.Applied(DetachedHold.Output,
                $"stdout and stderr go to {output}; stdin is /dev/null; descriptors {(bash ? "above 2" : "3 to 9")} are closed"));
        }
        argv.Add(path);
        argv.AddRange(arguments);
    }

    private static readonly string[] CgroupRoots = ["/sys/fs/cgroup", "/sys/fs/cgroup/unified", "/sys/fs/cgroup/systemd"];

    /// <summary>
    /// Reads a group's members through the tools. Linux: the scope's cgroup.procs (the scope unit's ControlGroup, under the v2
    /// root, then the v1 and hybrid ones) and, for a process id above 1, the members of its process group (the session setsid
    /// made), as their union, sorted and distinct. The CPU time is the scope's alone, from the cpu.stat beside the cgroup.procs
    /// read (cgroup v2), since a process group has no accounting. A process id alone finds a group whatever the name (a host with no systemd
    /// has no scope to check the name against), and the reason says so. macOS has no group, so it runs nothing and is not found.
    /// </summary>
    internal static DetachedGroupMembers ReadGroup(IUnixTools tools, ContainmentOsKind os, string name, int? processId)
    {
        if (os == ContainmentOsKind.MacOS)
        {
            return new DetachedGroupMembers { Found = false, Reason = "macOS has no group to read: no scope and no setsid" };
        }

        var ids = new SortedSet<int>();
        var scopeRead = false;
        TimeSpan? cpuTime = null;
        var noCpuTime = "";
        var unit = $"{ScopeUnit(name)}.scope";
        string scopeSaid;
        var shown = tools.Run("systemctl", "--user", "show", "--property=ControlGroup", "--value", unit);
        var cgroup = shown is { Started: true, ExitCode: 0 } ? shown.Output.Trim() : "";
        if (!shown.Started)
        {
            scopeSaid = $"no scope read: systemctl could not be started ({shown.Output.Trim()})";
        }
        else if (shown.ExitCode != 0)
        {
            scopeSaid = $"no scope read: systemctl failed for {unit} (exit code {shown.ExitCode})";
        }
        else if (cgroup.Length == 0)
        {
            scopeSaid = $"no scope read: systemd has no scope unit {unit}";
        }
        else
        {
            string? procs = null;
            string? readFrom = null;
            string? cgroupFolder = null;
            foreach (var root in CgroupRoots)
            {
                var path = $"{root}{cgroup}/cgroup.procs";
                if (tools.ReadText(path) is { } text)
                {
                    procs = text;
                    readFrom = path;
                    cgroupFolder = $"{root}{cgroup}";
                    break;
                }
            }
            if (procs is null)
            {
                scopeSaid = $"no scope read: {unit} is in cgroup {cgroup}, whose cgroup.procs could not be read";
            }
            else
            {
                scopeRead = true;
                foreach (var line in procs.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (int.TryParse(line, out var id) && id > 0)
                    {
                        ids.Add(id);
                    }
                }
                scopeSaid = $"read {readFrom} of {unit}";

                var statPath = $"{cgroupFolder}/cpu.stat";
                var stat = tools.ReadText(statPath);
                cpuTime = stat is null ? null : CpuUsage(stat);
                noCpuTime = stat is null ? $"; no CPU time: {statPath} could not be read"
                    : cpuTime is null ? $"; no CPU time: {statPath} has no readable usage_usec"
                    : "";
            }
        }

        // Process ids 0 and 1 would name this process's own group and every process: never read as a group.
        var groupSaid = processId is null ? "no process id was given, so no process group was read"
            : processId <= 1 ? "process ids 0 and 1 are never read as a process group"
            : null;
        if (processId is > 1 and var pid)
        {
            foreach (var entry in tools.ListDirectory("/proc"))
            {
                if (!int.TryParse(entry, out var id) || id <= 0 || tools.ReadText($"/proc/{id}/stat") is not { } stat)
                {
                    continue;
                }
                if (ProcessGroupOf(stat) == pid)
                {
                    ids.Add(id);
                }
            }
            groupSaid = $"read the members of process group {pid} from /proc";
        }

        var found = scopeRead || ids.Count > 0;
        return new DetachedGroupMembers
        {
            Found = found,
            ProcessIds = [.. ids],
            CpuTime = cpuTime,
            Reason = $"{scopeSaid}; {groupSaid}" + (found && ids.Count == 0 ? "; the scope holds no process" : "")
                + (!scopeRead && ids.Count > 0 ? "; found by process group alone, so the name was not checked; no CPU time: a process group has no accounting" : "")
                + noCpuTime,
        };

        static int? ProcessGroupOf(string stat)
        {
            // pgrp is the third field after the last ')' (state, ppid, pgrp), since comm may hold spaces and parentheses.
            var close = stat.LastIndexOf(')');
            if (close < 0)
            {
                return null;
            }
            var fields = stat[(close + 1)..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return fields.Length > 2 && int.TryParse(fields[2], out var pgrp) ? pgrp : null;
        }
    }

    /// <summary>
    /// The CPU time a cgroup v2 cpu.stat says its processes have used, ended ones included: the line whose key is exactly
    /// usage_usec, in microseconds. Null when there is no such line (cgroup v1) or its value is not a number a
    /// <see cref="TimeSpan"/> holds.
    /// </summary>
    internal static TimeSpan? CpuUsage(string cpuStat)
    {
        foreach (var line in cpuStat.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.Split(' ', StringSplitOptions.RemoveEmptyEntries) is ["usage_usec", var value])
            {
                return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var microseconds)
                    && microseconds <= TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerMicrosecond
                    ? TimeSpan.FromTicks(microseconds * TimeSpan.TicksPerMicrosecond)
                    : null;
            }
        }
        return null;
    }

    /// <summary>
    /// Ends a group from any process, through the tools: the scope unit first, then (when a process id was given) the process
    /// group the session's leader made. False when neither found anything. macOS has neither, so it is false.
    /// </summary>
    internal static bool EndGroup(IUnixTools tools, ContainmentOsKind os, string name, int? processId)
    {
        if (os == ContainmentOsKind.MacOS)
        {
            return false;
        }
        if (tools.Run("systemctl", "--user", "kill", "--signal=KILL", $"{ScopeUnit(name)}.scope") is { Started: true, ExitCode: 0 })
        {
            return true;
        }
        // Process ids 0 and 1 would name this process's own group and every process (kill -1): never sent.
        return processId is > 1 and var pid
            && tools.Run("kill", "-KILL", "--", $"-{pid}") is { Started: true, ExitCode: 0 };
    }
}
