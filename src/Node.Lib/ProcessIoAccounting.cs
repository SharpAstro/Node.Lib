using System.Diagnostics;
using System.Runtime.Versioning;

namespace Node.Lib.Processes;

/// <summary>
/// Reads the I/O a running process (and what it starts later) has done. On Windows it puts the process in an anonymous nested job
/// (no kill-on-close, no limits) and reads the job's OtherTransferCount, which carries socket traffic; the count stays readable
/// after the process ends. Elsewhere, or when the job cannot be made or joined, it is unavailable: <see cref="Reason"/> says why,
/// <see cref="OtherTransferBytes"/> is null, and nothing throws. Disposing closes the job and never ends the process.
/// </summary>
public sealed class ProcessIoAccounting : IDisposable
{
    private readonly object? _job;

    private ProcessIoAccounting(object? job, string? reason)
    {
        _job = job;
        Reason = reason;
    }

    /// <summary>True when the counters are being read.</summary>
    public bool IsAvailable => _job is not null;

    /// <summary>Why the counters are unavailable; null when they are available.</summary>
    public string? Reason { get; }

    /// <summary>The bytes of every non-read, non-write I/O the process and its descendants did since it was watched; null when unavailable or unreadable.</summary>
    public long? OtherTransferBytes => OperatingSystem.IsWindows() && _job is WindowsJob job ? job.QueryOtherTransferBytes() : null;

    /// <summary>Starts watching <paramref name="process"/>, which must be running. Never throws; check <see cref="IsAvailable"/>.</summary>
    public static ProcessIoAccounting Watch(Process process)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new ProcessIoAccounting(null, "I/O accounting by process is read through a Windows job object; it is not available on this operating system.");
        }
        return WatchOnWindows(process);
    }

    [SupportedOSPlatform("windows")]
    private static ProcessIoAccounting WatchOnWindows(Process? process)
    {
        WindowsJob? job = null;
        try
        {
            if (process is null)
            {
                return new ProcessIoAccounting(null, "No process was given.");
            }
            job = WindowsJob.Create(out var error);
            if (job is null)
            {
                return new ProcessIoAccounting(null, error);
            }
            if (!job.Assign(process.Handle, out error))
            {
                job.Dispose();
                return new ProcessIoAccounting(null, error);
            }
            var watching = new ProcessIoAccounting(job, null);
            job = null;
            return watching;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            job?.Dispose();
            return new ProcessIoAccounting(null, $"The process could not be watched: {ex.Message}");
        }
    }

    public void Dispose() => (_job as IDisposable)?.Dispose();
}
