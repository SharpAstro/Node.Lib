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
    private bool _released;

    private ContainedProcess(Process process, ContainmentReport report, IContainmentOs os, IDisposable? group)
    {
        Process = process;
        Report = report;
        _os = os;
        _group = group;
    }

    /// <summary>The started process.</summary>
    public Process Process { get; }

    /// <summary>Each asked limit and what became of it.</summary>
    public ContainmentReport Report { get; }

    /// <summary>
    /// Starts <paramref name="start"/> under <paramref name="limits"/>. The limits are in force before the child runs
    /// where the OS allows it (a Windows job assigns a suspended child), and cover its own children where the group does.
    /// Arguments go in <see cref="ProcessStartInfo.ArgumentList"/>, so a wrapper can go in front of them.
    /// </summary>
    public static ContainedProcess Start(ProcessStartInfo start, ProcessLimits limits) => Start(start, limits, ContainmentHost.Current());

    /// <summary>
    /// Brings a process that is already running under <paramref name="limits"/>. Its report has
    /// <see cref="ContainmentReport.HasEscapeWindow"/> set: what the process did before this call, and any child it
    /// started, is outside the limits, a window <see cref="Start(ProcessStartInfo, ProcessLimits)"/> does not have.
    /// </summary>
    public static ContainedProcess Contain(Process process, ProcessLimits limits) => Contain(process, limits, ContainmentHost.Current());

    internal static ContainedProcess Start(ProcessStartInfo start, ProcessLimits limits, IContainmentOs os)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();

        var plan = ContainmentPlanner.For(os.Kind).Plan(limits, os.Probe(), ContainmentMode.Start);
        var launch = os.Launch(start, plan);
        return new ContainedProcess(launch.Process, plan.Report.WithFailures(launch.Failures), os, launch.Group);
    }

    internal static ContainedProcess Contain(Process process, ProcessLimits limits, IContainmentOs os)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();

        var plan = ContainmentPlanner.For(os.Kind).Plan(limits, os.Probe(), ContainmentMode.Contain);
        var launch = os.Adopt(process, plan);
        return new ContainedProcess(launch.Process, plan.Report.WithFailures(launch.Failures), os, launch.Group);
    }

    /// <summary>
    /// Clears dies-with-parent, so a graceful stop of the parent leaves the child to finish (pilot's graceful node
    /// stop). Dispose after a release no longer ends the child. Does nothing twice.
    /// </summary>
    public void Release()
    {
        if (_released)
        {
            return;
        }
        _released = true;
        _os.Release(_group);
    }

    public void Dispose()
    {
        _group?.Dispose();
        _group = null;
        Process.Dispose();
    }
}

/// <summary>The OS layer of this system. The real layers (job object, systemd and setpriv wrappers, taskpolicy) are the next legs'.</summary>
internal static class ContainmentHost
{
    public static IContainmentOs Current() =>
        // Leg windows-layer, leg unix-layer: the real IContainmentOs per OS replaces this throw.
        throw new PlatformNotSupportedException("ContainedProcess has no OS layer yet; the Windows, Linux and macOS layers are later legs of flight NOD4.");
}
