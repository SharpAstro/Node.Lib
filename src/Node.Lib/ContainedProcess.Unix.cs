using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;

namespace Node.Lib.Processes;

// The Linux and macOS half of ContainedProcess. There is no handle to put a child in, so the limits are a wrapper argv
// the leg-1 planner chose (systemd-run --scope, setpriv --pdeathsig, nice, ionice, or taskpolicy), each of which execs
// in place so the Process id is the child's. The tools are probed once per process, through a seam a test fakes.

/// <summary>The result of running a probe tool: whether it could be started at all, its exit code and what it printed.</summary>
internal readonly record struct ToolResult(bool Started, int ExitCode, string Output);

/// <summary>What the probe needs from the machine, so the parsing of what it finds is tested without one.</summary>
internal interface IUnixTools
{
    /// <summary>True when an executable of this name is in a PATH directory.</summary>
    bool OnPath(string tool);

    bool FileExists(string path);

    /// <summary>The text of a file, or null when it does not exist or cannot be read.</summary>
    string? ReadText(string path);

    /// <summary>The names (not paths) of the entries under a directory, empty when it does not exist or cannot be read.</summary>
    IReadOnlyList<string> ListDirectory(string path);

    /// <summary>Runs the tool to its end under a deadline and returns what it said; never waits on the clock in a loop.</summary>
    ToolResult Run(string tool, params string[] arguments);
}

/// <summary>Turns what the tools say into <see cref="ContainmentCapabilities"/>. Pure: a fake <see cref="IUnixTools"/> drives it.</summary>
internal static class UnixProbe
{
    public static ContainmentCapabilities Detect(IUnixTools tools, ContainmentOsKind os, int processorCount)
    {
        if (os == ContainmentOsKind.MacOS)
        {
            return new ContainmentCapabilities
            {
                Os = os,
                ProcessorCount = processorCount,
                Taskpolicy = tools.FileExists("/usr/sbin/taskpolicy") || tools.OnPath("taskpolicy"),
            };
        }

        // A transient scope needs a reachable user manager (a user bus); only running one shows it.
        var scopeWorks = ScopeProbe(tools).Works;
        return new ContainmentCapabilities
        {
            Os = os,
            ProcessorCount = processorCount,
            SystemdRun = scopeWorks,
            ScopeNoExpand = scopeWorks && ScopeTakesNoExpand(tools),
            Setpriv = tools.OnPath("setpriv") && SetprivKnowsPdeathsig(tools.Run("setpriv", "--help")),
            Nice = tools.OnPath("nice"),
            Ionice = tools.OnPath("ionice"),
            UserControllers = UserControllers(tools),
        };
    }

    /// <summary>
    /// The cgroup controllers delegated to this user's systemd manager, under which a user scope is made. A property
    /// whose controller is missing there is accepted by systemd-run and not enforced, so it must not be called applied.
    /// Empty on a cgroup v1 host (no v2 root), where nothing is enforced. Null when the uid cannot be read, or the user manager's file cannot on a v2 host: then nothing is known either way.
    /// </summary>
    internal static ImmutableHashSet<string>? UserControllers(IUnixTools tools)
    {
        var uid = tools.ReadText("/proc/self/status")?
            .Split('\n')
            .FirstOrDefault(l => l.StartsWith("Uid:", StringComparison.Ordinal))?
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .ElementAtOrDefault(1);
        if (uid is null)
        {
            return null;
        }
        var controllers = tools.ReadText($"/sys/fs/cgroup/user.slice/user-{uid}.slice/user@{uid}.service/cgroup.controllers");
        if (controllers is null && tools.ReadText("/sys/fs/cgroup/cgroup.controllers") is null)
        {
            // No cgroup v2 root: a v1 host, where a scope's cpu and memory properties are not enforced. Nothing is delegated.
            return [];
        }
        return controllers?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToImmutableHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Whether <c>systemd-run --user --scope</c> can make a scope here (it needs a reachable user manager, which only running one
    /// shows), and when it cannot, why: the probe's own output, so a report can say it.
    /// </summary>
    internal static (bool Works, string? Reason) ScopeProbe(IUnixTools tools)
    {
        if (!tools.OnPath("systemd-run"))
        {
            return (false, "systemd-run is not installed");
        }
        var result = tools.Run("systemd-run", "--user", "--scope", "--quiet", "true");
        if (result is { Started: true, ExitCode: 0 })
        {
            return (true, null);
        }
        var said = result.Output.Trim();
        return (false, result.Started
            ? $"systemd-run --user --scope failed (exit code {result.ExitCode}){(said.Length == 0 ? "" : ": " + said)}"
            : $"systemd-run could not be started: {said}");
    }

    /// <summary>
    /// What tells systemd-run to hand a command's arguments on as they are. Systemd 258 and newer otherwise expands
    /// <c>${NAME}</c>, a <c>$NAME</c> that is a whole argument, and <c>$$</c> in them, for a scope as it always did for a service.
    /// </summary>
    internal const string NoExpand = "--expand-environment=no";

    /// <summary>
    /// Whether systemd-run knows <see cref="NoExpand"/> (systemd 254 and newer). One that does not never expands for a scope, so it is
    /// right without it. Asked only where <see cref="ScopeProbe"/> works. Only an "unrecognized/unknown option" answer means it does
    /// not know the flag; any other failure (a timeout on a loaded host gives exit code -1, a passing bus error) is asked once more,
    /// and one that persists is taken as "no" (a launch without the flag always works) rather than as a flag to pass blind: an older
    /// systemd-run's error text may be localised (glibc translates "unrecognized option"), so passing it blind could break the launch.
    /// The one gap is deliberate: a probe that fails twice for another reason leaves the flag out, and nothing reports it.
    /// </summary>
    internal static bool ScopeTakesNoExpand(IUnixTools tools)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var result = tools.Run("systemd-run", "--user", "--scope", "--quiet", NoExpand, "true");
            if (result is { Started: true, ExitCode: 0 })
            {
                return true;
            }
            if (result.Started
                && (result.Output.Contains("unrecognized option", StringComparison.OrdinalIgnoreCase)
                    || result.Output.Contains("unknown option", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }
        return false;
    }

    /// <summary>An old setpriv has no --pdeathsig; its help is where that shows.</summary>
    internal static bool SetprivKnowsPdeathsig(ToolResult help) => help.Started && help.Output.Contains("--pdeathsig", StringComparison.Ordinal);
}

/// <summary>The real tools: PATH lookup, and short deadlined runs.</summary>
internal sealed class SystemUnixTools : IUnixTools
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    public bool OnPath(string tool)
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (File.Exists(Path.Combine(directory, tool)))
            {
                return true;
            }
        }
        return false;
    }

    public bool FileExists(string path) => File.Exists(path);

    public string? ReadText(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public IReadOnlyList<string> ListDirectory(string path)
    {
        try
        {
            return [.. Directory.EnumerateFileSystemEntries(path).Select(Path.GetFileName).OfType<string>()];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public ToolResult Run(string tool, params string[] arguments)
    {
        var start = new ProcessStartInfo(tool) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        try
        {
            using var process = Process.Start(start)!;
            // Both streams are drained so a chatty tool cannot block on a full pipe; the wait is an event with a deadline.
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(Deadline))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(Deadline);
                return new ToolResult(true, -1, string.Empty);
            }
            Task.WaitAll([output, error], Deadline);
            return new ToolResult(true, process.ExitCode, output.IsCompletedSuccessfully ? output.Result + (error.IsCompletedSuccessfully ? error.Result : string.Empty) : string.Empty);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return new ToolResult(false, -1, ex.Message);
        }
    }
}

/// <summary>What ties a Unix child to this process: Linux's pdeathsig is the child's own, macOS's is this parent's kill on exit.</summary>
internal sealed class UnixGroup : IDisposable
{
    private readonly Process? _watch;
    private readonly Action<UnixGroup>? _forget;
    private bool _killOnExit;

    public UnixGroup(Process? watch, bool killOnExit, bool pdeathsig, Action<UnixGroup>? forget = null)
    {
        _watch = watch;
        _killOnExit = killOnExit;
        _forget = forget;
        HasPdeathsig = pdeathsig;
    }

    /// <summary>The child was started under <c>setpriv --pdeathsig</c>, which only the child itself can undo.</summary>
    public bool HasPdeathsig { get; }

    public bool KillsOnExit => Volatile.Read(ref _killOnExit);

    internal Process? Watch => _watch;

    public void StopKilling() => Volatile.Write(ref _killOnExit, false);

    /// <summary>Kills the child if it is still there; for the parent's own exit.</summary>
    internal void KillNow()
    {
        if (!KillsOnExit || _watch is null)
        {
            return;
        }
        try
        {
            if (!_watch.HasExited)
            {
                _watch.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone.
        }
    }

    /// <summary>
    /// macOS: ends the child unless it was released (as closing a Windows job with kill-on-close does), drops the group
    /// from the exit list and disposes the watch. Linux (pdeathsig only): there is no handle to close, so the child is
    /// left to its parent's death, as the limit says.
    /// </summary>
    public void Dispose()
    {
        // Each step runs even when an earlier one throws, so a failure cannot leave the group on the exit list or the watch undisposed.
        try
        {
            KillNow();
        }
        finally
        {
            StopKilling();
            try
            {
                _forget?.Invoke(this);
            }
            finally
            {
                _watch?.Dispose();
            }
        }
    }
}

/// <summary>The Linux and macOS OS layer behind <see cref="IContainmentOs"/>.</summary>
internal sealed class UnixContainmentOs : IContainmentOs
{
    // PR_SET_PDEATHSIG fires when the THREAD that forked the child exits, not the process. A thread-pool thread retires
    // when it is idle, which would kill a healthy child. So every Unix child that needs it is forked from this one
    // dedicated thread, which lives as long as the process. The queue is read by a blocking take: it never spins.
    private static readonly Lazy<StartQueue> Launcher = new(() => new StartQueue());

    // macOS has no pdeathsig and no kqueue launcher is built here: the parent kills its children itself when the process
    // exits in order (a crash or a kill -9 of the parent leaves them running, and the report says so).
    private static readonly object KillLock = new();
    private static readonly HashSet<UnixGroup> KillOnExit = [];
    private static bool _exitHooked;

    private readonly Lazy<ContainmentCapabilities> _capabilities;
    private readonly IUnixTools _tools;

    public UnixContainmentOs() : this(new SystemUnixTools(), OperatingSystem.IsMacOS() ? ContainmentOsKind.MacOS : ContainmentOsKind.Linux)
    {
    }

    internal UnixContainmentOs(IUnixTools tools, ContainmentOsKind kind)
    {
        _tools = tools;
        Kind = kind;
        // The tools are probed once per OS layer, and the layer is one per process (ContainmentHost keeps it).
        _capabilities = new Lazy<ContainmentCapabilities>(() => UnixProbe.Detect(tools, kind, Environment.ProcessorCount));
    }

    public ContainmentOsKind Kind { get; }

    public ContainmentCapabilities Probe() => _capabilities.Value;

    /// <summary>The start info that runs the plan's wrapper then the original command, keeping environment, working directory and redirection.</summary>
    internal static ProcessStartInfo BuildStartInfo(ProcessStartInfo start, ContainmentPlan plan)
    {
        if (start.UseShellExecute)
        {
            throw new ArgumentException("UseShellExecute is not honoured by a contained start.", nameof(start));
        }
        if (!string.IsNullOrEmpty(start.UserName) || !string.IsNullOrEmpty(start.Verb))
        {
            throw new ArgumentException("UserName and Verb are not honoured by a contained start.", nameof(start));
        }

        // Windows takes Arguments through BuildCommandLine; here only ArgumentList survives, so a non-empty Arguments would be dropped silently.
        if (!string.IsNullOrEmpty(start.Arguments))
        {
            throw new ArgumentException("Arguments is not honoured by a contained start on Linux and macOS; use ArgumentList.", nameof(start));
        }

        var (file, arguments) = plan.Wrap(start);
        var wrapped = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            CreateNoWindow = start.CreateNoWindow,
            WorkingDirectory = start.WorkingDirectory,
            RedirectStandardInput = start.RedirectStandardInput,
            RedirectStandardOutput = start.RedirectStandardOutput,
            RedirectStandardError = start.RedirectStandardError,
            StandardInputEncoding = start.StandardInputEncoding,
            StandardOutputEncoding = start.StandardOutputEncoding,
            StandardErrorEncoding = start.StandardErrorEncoding,
        };
        foreach (var argument in arguments)
        {
            wrapped.ArgumentList.Add(argument);
        }
        wrapped.Environment.Clear();
        foreach (var (key, value) in start.Environment)
        {
            wrapped.Environment[key] = value;
        }
        return wrapped;
    }

    public ContainmentLaunch Launch(ProcessStartInfo start, ContainmentPlan plan)
    {
        var wrapped = BuildStartInfo(start, plan);
        var process = plan.NeedsLongLivedLauncherThread ? Launcher.Value.Run(() => Process.Start(wrapped)!) : Process.Start(wrapped)!;
        var group = Group(process, plan);
        return new ContainmentLaunch
        {
            Process = process,
            Exit = ExitTask(process),
            Group = group,
            StandardInput = wrapped.RedirectStandardInput ? process.StandardInput.BaseStream : null,
            StandardOutput = wrapped.RedirectStandardOutput ? process.StandardOutput.BaseStream : null,
            StandardError = wrapped.RedirectStandardError ? process.StandardError.BaseStream : null,
        };
    }

    public ContainmentLaunch Adopt(Process process, ContainmentPlan plan)
    {
        var failures = new Dictionary<ContainedLimit, string>();
        var served = ServedLimit(plan);
        foreach (var step in plan.Steps)
        {
            switch (step.Kind)
            {
                case ContainmentStepKind.SetNice:
                    SetNice(process, (int)step.Value, NiceLimit(step), failures);
                    break;
                case ContainmentStepKind.SetIoIdle:
                    RunTool(failures, served, "ionice", "-c3", "-p", process.Id.ToString());
                    break;
                case ContainmentStepKind.SetDarwinBackground:
                    RunTool(failures, served, "taskpolicy", "-b", "-p", process.Id.ToString());
                    break;
            }
        }
        return new ContainmentLaunch { Process = process, Exit = ExitTask(process), Group = Group(process, plan), Failures = failures };
    }

    public LimitOutcome Release(IDisposable? group)
    {
        if (group is not UnixGroup unix)
        {
            return LimitOutcome.Applied(ContainedLimit.DiesWithParent, "nothing tied the child to its parent");
        }
        if (unix.HasPdeathsig)
        {
            return LimitOutcome.NotApplied(ContainedLimit.DiesWithParent, "PR_SET_PDEATHSIG cannot be cleared from outside the child: it still dies with the thread that started it");
        }
        unix.StopKilling();
        lock (KillLock)
        {
            KillOnExit.Remove(unix);
        }
        return LimitOutcome.Applied(ContainedLimit.DiesWithParent, "the parent no longer kills the child when it exits");
    }

    /// <summary>
    /// A task that completes once when the child exits, never faults. It uses a Process of its own (not the caller's), with
    /// one Exited subscription made here before anyone else has it; HasExited is checked after subscribing, so an exit before
    /// the subscription is not missed.
    /// </summary>
    private static Task ExitTask(Process process)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Process watch;
        try
        {
            watch = Process.GetProcessById(process.Id);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            done.TrySetResult(); // already gone
            return done.Task;
        }
        watch.Exited += (_, _) =>
        {
            done.TrySetResult();
            watch.Dispose();
        };
        try
        {
            watch.EnableRaisingEvents = true;
            if (watch.HasExited)
            {
                done.TrySetResult();
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            done.TrySetResult(); // gone under us
        }
        return done.Task;
    }

    private UnixGroup? Group(Process process, ContainmentPlan plan)
    {
        if (!plan.ParentKillsOnExit && !plan.NeedsLongLivedLauncherThread)
        {
            return null;
        }
        if (!plan.ParentKillsOnExit)
        {
            return new UnixGroup(null, killOnExit: false, pdeathsig: true);
        }

        // The group holds its own Process, because ContainedProcess.Dispose disposes the caller's and a disposed Process
        // cannot be killed. It is dropped from the exit list when the child ends (an event, not a poll).
        Process watch;
        try
        {
            watch = Process.GetProcessById(process.Id);
        }
        catch (ArgumentException)
        {
            return null; // already gone
        }
        var group = new UnixGroup(watch, killOnExit: true, pdeathsig: false, forget: Forget);
        lock (KillLock)
        {
            KillOnExit.Add(group);
            if (!_exitHooked)
            {
                _exitHooked = true;
                AppDomain.CurrentDomain.ProcessExit += (_, _) => KillAllOnExit();
            }
        }
        try
        {
            watch.EnableRaisingEvents = true;
            watch.Exited += (_, _) =>
            {
                lock (KillLock)
                {
                    KillOnExit.Remove(group);
                }
            };
        }
        catch (InvalidOperationException)
        {
            lock (KillLock)
            {
                KillOnExit.Remove(group);
            }
        }
        return group;
    }

    private static void Forget(UnixGroup group)
    {
        lock (KillLock)
        {
            KillOnExit.Remove(group);
        }
    }

    private static void KillAllOnExit()
    {
        UnixGroup[] groups;
        lock (KillLock)
        {
            groups = [.. KillOnExit];
        }
        KillEach(groups, group => group.KillNow());
    }

    /// <summary>Runs the kill on every group, so one that throws cannot leave the others running when the parent exits.</summary>
    internal static void KillEach(IEnumerable<UnixGroup> groups, Action<UnixGroup> kill)
    {
        foreach (var group in groups)
        {
            try
            {
                kill(group);
            }
            catch (Exception)
            {
                // The process is exiting: nothing can be reported, and the next group still has to be killed.
            }
        }
    }

    /// <summary>
    /// Sets the nice the step asks (19 for Idle, 10 for Background) only when the current one is lower: a nice is never raised
    /// (an unprivileged raise fails with EACCES). When the current nice cannot be read, it is set as before. .NET's Unix
    /// mapping makes Idle nice 19 and BelowNormal nice 10.
    /// </summary>
    private void SetNice(Process process, int target, ContainedLimit limit, Dictionary<ContainedLimit, string> failures)
    {
        if (!NiceNeedsSetting(ReadNice(_tools, process.Id), target))
        {
            return;
        }
        Try(failures, limit, "setpriority", () => process.PriorityClass = target >= 19 ? ProcessPriorityClass.Idle : ProcessPriorityClass.BelowNormal);
    }

    /// <summary>The limit the ionice and taskpolicy steps serve: Idle when Idle was asked (it decides when both were), else Background.</summary>
    internal static ContainedLimit ServedLimit(ContainmentPlan plan) =>
        plan.Report.Of(ContainedLimit.Idle) is not null ? ContainedLimit.Idle : ContainedLimit.Background;

    /// <summary>The limit a SetNice step serves: Idle for nice 19, Background for the lighter nice 10.</summary>
    internal static ContainedLimit NiceLimit(ContainmentStep step) => step.Value >= 19 ? ContainedLimit.Idle : ContainedLimit.Background;

    /// <summary>True unless the process is already at or above the asked nice; an unreadable nice is set, as before.</summary>
    internal static bool NiceNeedsSetting(int? current, int target) => current is null || current < target;

    /// <summary>
    /// The exact nice of a process from /proc/pid/stat (field 19), or null when it cannot be read or parsed. The command
    /// name (field 2) may hold spaces and parentheses, so the fields are split after the LAST ')'.
    /// </summary>
    internal static int? ReadNice(IUnixTools tools, int pid)
    {
        var stat = tools.ReadText($"/proc/{pid}/stat");
        var close = stat?.LastIndexOf(')') ?? -1;
        if (stat is null || close < 0)
        {
            return null;
        }
        // After ')' the fields start at field 3 (state), so field 19 (nice) is index 16.
        var fields = stat[(close + 1)..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return fields.Length > 16 && int.TryParse(fields[16], out var nice) ? nice : null;
    }

    private static void Try(Dictionary<ContainedLimit, string> failures, ContainedLimit limit, string call, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            failures.TryAdd(limit, $"{call} failed: {ex.Message}");
        }
    }

    private void RunTool(Dictionary<ContainedLimit, string> failures, ContainedLimit limit, string tool, params string[] arguments)
    {
        var result = _tools.Run(tool, arguments);
        if (result is not { Started: true, ExitCode: 0 })
        {
            failures.TryAdd(limit, $"{tool} failed: {(result.Started ? $"exit code {result.ExitCode} {result.Output}".Trim() : result.Output)}");
        }
    }

    /// <summary>One long-lived thread that forks the children, fed through a blocking queue.</summary>
    private sealed class StartQueue
    {
        private readonly BlockingCollection<(Func<Process> Work, TaskCompletionSource<Process> Done)> _queue = [];

        public StartQueue() => new Thread(Loop) { IsBackground = true, Name = "ContainedProcess launcher" }.Start();

        private void Loop()
        {
            foreach (var (work, done) in _queue.GetConsumingEnumerable())
            {
                try
                {
                    done.SetResult(work());
                }
                catch (Exception ex)
                {
                    done.SetException(ex);
                }
            }
        }

        public Process Run(Func<Process> work)
        {
            var done = new TaskCompletionSource<Process>(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Add((work, done));
            if (!done.Task.Wait(TimeSpan.FromSeconds(60)))
            {
                // The queued start may still finish, and nobody would own that child, so it is ended when it does. A
                // continuation on a task that has already finished runs at once, so there is no gap to lose it in.
                done.Task.ContinueWith(static started => EndOrphan(started.Result), CancellationToken.None,
                    TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
                throw new TimeoutException("The launcher thread did not start the process within 60 seconds; if it starts later, it is ended.");
            }
            return done.Task.Result;
        }

        private static void EndOrphan(Process orphan)
        {
            using (orphan)
            {
                try
                {
                    orphan.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Already gone.
                }
            }
        }
    }
}
