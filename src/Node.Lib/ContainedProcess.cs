using System.Diagnostics;

namespace Node.Lib.Processes;

/// <summary>
/// A child held down and never outliving its parent: started under stated <see cref="ProcessLimits"/>, with a
/// <see cref="ContainmentReport"/> that says which limits held on this system (the opposite of
/// <see cref="DetachedProcess"/>, which outlives its client).
/// </summary>
public sealed class ContainedProcess : IDisposable
{
    private readonly IContainmentOs _os;
    private IDisposable? _group;
    private LimitOutcome? _released;

    private ContainedProcess(ContainmentLaunch launch, ContainmentReport report, IContainmentOs os)
    {
        Process = launch.Process;
        Exited = launch.Exit;
        Report = report;
        _os = os;
        _group = launch.Group;
        StandardInput = launch.StandardInput;
        StandardOutput = launch.StandardOutput;
        StandardError = launch.StandardError;
    }

    /// <summary>The write end of the child's stdin when <see cref="ProcessStartInfo.RedirectStandardInput"/> was set; otherwise null.</summary>
    public Stream? StandardInput { get; }

    /// <summary>
    /// The read end of the child's stdout when redirected; otherwise null. (<see cref="Process"/> has no streams of its own here.)
    /// On Windows the stream ends a grace period (a couple of seconds) after the child exits even when another process holds
    /// the write end, so a read never blocks for as long as that process lives; data still in the pipe is read first.
    /// </summary>
    // Unix needs no such grace: its Process.Start runs inside the BCL's process-creation lock, so no unrelated process can inherit the pipe.
    public Stream? StandardOutput { get; }

    /// <summary>
    /// The read end of the child's stderr when redirected; otherwise null. On Windows it ends a grace period after the
    /// child exits even when another process holds the write end, as <see cref="StandardOutput"/> does.
    /// </summary>
    public Stream? StandardError { get; }

    /// <summary>The group (a Windows job) the limits live in; for tests that read the limits back.</summary>
    internal IDisposable? Group => _group;

    /// <summary>
    /// The started process. Do not call <see cref="Process.WaitForExitAsync(CancellationToken)"/> on it, or add
    /// <see cref="Process.Exited"/> handlers, concurrently with other waiters: the BCL adds Exited handlers without a
    /// lock, so one can be lost and its wait never ends. Use <see cref="Exited"/> or <see cref="WaitForExitAsync(CancellationToken)"/>,
    /// which come from the launch's one exit wait.
    /// </summary>
    public Process Process { get; }

    /// <summary>
    /// Completes once, when the child exits; never faults. It is the launch's one exit task, shared by
    /// every caller and by the stdout and stderr end decisions, so any number of waiters can await it safely.
    /// On Windows it never completes if the process handle cannot be duplicated (a rare failure), so pair it with a
    /// deadline or a token (<see cref="WaitForExitAsync(CancellationToken)"/>) rather than awaiting it unbounded.
    /// </summary>
    public Task Exited { get; }

    /// <summary>
    /// Completes when the child has exited, or throws <see cref="OperationCanceledException"/> when
    /// <paramref name="cancellationToken"/> is cancelled first. Built on <see cref="Exited"/>, so it is safe with any
    /// number of other waiters (unlike <see cref="Process.WaitForExitAsync(CancellationToken)"/> on <see cref="Process"/>).
    /// </summary>
    public Task WaitForExitAsync(CancellationToken cancellationToken) => Exited.WaitAsync(cancellationToken);

    /// <summary>Each asked limit and what became of it.</summary>
    public ContainmentReport Report { get; }

    /// <summary>
    /// Starts <paramref name="start"/> under <paramref name="limits"/>. The limits are in force before the child runs
    /// where the OS allows it (on Windows it is created suspended, and a starter that ends in that moment takes it along), and cover its own
    /// children where the group does.
    /// Arguments go in <see cref="ProcessStartInfo.ArgumentList"/>, so a wrapper can go in front of them.
    /// </summary>
    public static ContainedProcess Start(ProcessStartInfo start, ProcessLimits limits) => Start(start, limits, ContainmentHost.Current());

    /// <summary>
    /// Brings a process that is already running under <paramref name="limits"/>. Its report has
    /// <see cref="ContainmentReport.HasEscapeWindow"/> set: what the process did before this call, and any child it
    /// started, is outside the limits, a window <see cref="Start(ProcessStartInfo, ProcessLimits)"/> does not have.
    /// The returned object takes <paramref name="process"/> over: its <see cref="Dispose"/> disposes it, so keep the id
    /// (not the <see cref="System.Diagnostics.Process"/>) to refer to the process after that.
    /// </summary>
    public static ContainedProcess Contain(Process process, ProcessLimits limits) => Contain(process, limits, ContainmentHost.Current());

    internal static ContainedProcess Start(ProcessStartInfo start, ProcessLimits limits, IContainmentOs os)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();

        var plan = ContainmentPlanner.For(os.Kind).Plan(limits, os.Probe(), ContainmentMode.Start);
        var launch = os.Launch(start, plan);
        return new ContainedProcess(launch, plan.Report.WithFailures(launch.Failures), os);
    }

    internal static ContainedProcess Contain(Process process, ProcessLimits limits, IContainmentOs os)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();

        var plan = ContainmentPlanner.For(os.Kind).Plan(limits, os.Probe(), ContainmentMode.Contain);
        var launch = os.Adopt(process, plan);
        return new ContainedProcess(launch, plan.Report.WithFailures(launch.Failures), os);
    }

    /// <summary>
    /// Clears dies-with-parent, so a graceful stop of the parent leaves the child to finish (pilot's graceful node
    /// stop). Dispose after a release no longer ends the child. Does nothing twice and says the same the second time.
    /// The result is the dies-with-parent limit after the call: <see cref="LimitStatus.Applied"/> when it was cleared,
    /// <see cref="LimitStatus.NotApplied"/> when it could not be (Linux <c>PR_SET_PDEATHSIG</c> cannot be cleared from
    /// outside the child, so the child still dies with its parent).
    /// </summary>
    public LimitOutcome Release() => _released ??= _os.Release(_group);

    /// <summary>
    /// Closes the group, the redirected streams and <see cref="Process"/>. Unless <see cref="Release"/> was called,
    /// closing the group ends the child on Windows (the job's kill-on-close) and on macOS; on Linux the child is left
    /// to its parent's death (pdeathsig), which has no handle to close.
    /// </summary>
    public void Dispose()
    {
        _group?.Dispose();
        _group = null;
        StandardInput?.Dispose();
        StandardOutput?.Dispose();
        StandardError?.Dispose();
        Process.Dispose();
    }
}

/// <summary>The OS layer of this system: the Windows job object layer, or the Unix wrappers (systemd-run, setpriv, nice, ionice, taskpolicy).</summary>
internal static class ContainmentHost
{
    public static IContainmentOs Current() =>
        OperatingSystem.IsWindows()
            ? new WindowsContainmentOs()
            : OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()
                ? Unix.Value
                : throw new PlatformNotSupportedException("ContainedProcess runs on Windows, Linux and macOS.");

    // One Unix layer per process, so the tools are probed once.
    private static readonly Lazy<UnixContainmentOs> Unix = new(() => new UnixContainmentOs());
}
