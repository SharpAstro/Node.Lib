using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Node.Lib.Processes;

/// <summary>The job object this process sits in: whether its limits could be read, and whether it kills its processes when it closes.</summary>
/// <param name="LimitsRead">False when the process is in a job but its limits could not be read; <paramref name="KillsOnClose"/> is then false and unknown.</param>
/// <param name="KillsOnClose">True when the job has the kill-on-job-close limit, so a process that holds the job's last handle takes its members with it.</param>
public sealed record OwnJobObject(bool LimitsRead, bool KillsOnClose);

/// <summary>
/// Reads how this process is contained by whoever started it, so a program does not carry job object or cgroup code of its own:
/// <see cref="JobObject"/> on Windows (is the process in a job, and does it kill on close), <see cref="Cgroup"/> on Linux (the
/// text of <c>/proc/self/cgroup</c>). Both read only, both never throw, and each answers null where it does not apply.
/// </summary>
public static partial class OwnProcess
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x2000;
    private const uint BreakawayOk = 0x800;
    private const uint SilentBreakawayOk = 0x1000;

    // JOBOBJECT_EXTENDED_LIMIT_INFORMATION is 144 bytes on 64-bit (112 on 32-bit); LimitFlags is the uint at offset 16 of its basic part.
    private static readonly int ExtendedLimitInformationSize = nint.Size == 8 ? 144 : 112;
    private const int LimitFlagsOffset = 16;

    /// <summary>
    /// The job object this process sits in; null when it is in none, when this is not Windows, or when the process cannot be asked.
    /// When it is in a job whose limits cannot be read, <see cref="OwnJobObject.LimitsRead"/> is false.
    /// </summary>
    /// <remarks>
    /// Windows answers for the innermost job alone. A child that <see cref="ContainedProcess"/> started without a job of its own (no CPU cap or
    /// weight, no memory cap, not idle, not dies-with-parent) is in the job it was born in while suspended, as is a child of
    /// <see cref="DetachedProcess"/> whose priority or group job was refused. In such a child this says it is in a job that does not kill on
    /// close, whatever the jobs outside that one do, also when its starter was in no job at all.
    /// </remarks>
    public static OwnJobObject? JobObject()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }
        try
        {
            return ReadJobObject();
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    /// <summary>The text of <c>/proc/self/cgroup</c> on Linux; null elsewhere or when it cannot be read.</summary>
    public static string? Cgroup()
    {
        try
        {
            return OperatingSystem.IsLinux() ? File.ReadAllText("/proc/self/cgroup") : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a start of this process's that asks to break away would be let: it is in no job, or its job allows breakaway (asked or silent).
    /// False when that cannot be read.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static unsafe bool MayBreakAway()
    {
        using var self = Process.GetCurrentProcess();
        if (!IsProcessInJob(self.Handle, 0, out var inJob))
        {
            return false;
        }
        if (!inJob)
        {
            return true;
        }
        var buffer = new byte[256];
        fixed (byte* information = buffer)
        {
            return QueryInformationJobObject(0, JobObjectExtendedLimitInformation, information, ExtendedLimitInformationSize, out _)
                && AllowsBreakaway(buffer);
        }
    }

    /// <summary>The pure decode of a JOBOBJECT_EXTENDED_LIMIT_INFORMATION buffer: is the kill-on-job-close flag set in its basic part's LimitFlags.</summary>
    internal static bool KillsOnClose(ReadOnlySpan<byte> extendedLimitInformation) => HasLimitFlag(extendedLimitInformation, KillOnJobClose);

    /// <summary>The pure decode of the same buffer: is either breakaway flag set.</summary>
    internal static bool AllowsBreakaway(ReadOnlySpan<byte> extendedLimitInformation) => HasLimitFlag(extendedLimitInformation, BreakawayOk | SilentBreakawayOk);

    private static bool HasLimitFlag(ReadOnlySpan<byte> extendedLimitInformation, uint flags)
        => extendedLimitInformation.Length >= LimitFlagsOffset + sizeof(uint)
            && (BitConverter.ToUInt32(extendedLimitInformation.Slice(LimitFlagsOffset, sizeof(uint))) & flags) != 0;

    [SupportedOSPlatform("windows")]
    private static unsafe OwnJobObject? ReadJobObject()
    {
        using var self = Process.GetCurrentProcess();
        if (!IsProcessInJob(self.Handle, 0, out var inJob) || !inJob)
        {
            return null;
        }
        var buffer = new byte[256];
        fixed (byte* information = buffer)
        {
            if (!QueryInformationJobObject(0, JobObjectExtendedLimitInformation, information, ExtendedLimitInformationSize, out _))
            {
                return new OwnJobObject(false, false);
            }
        }
        return new OwnJobObject(true, KillsOnClose(buffer));
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsProcessInJob(nint process, nint job, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryInformationJobObject(nint job, int informationClass, byte* information, int size, out int returned);
}
