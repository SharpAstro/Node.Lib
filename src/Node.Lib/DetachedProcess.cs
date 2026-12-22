// Lifted out of tianwen (TianWen.RemoteClient) and pilot (Pilot.Gui), which each carried a copy.
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

namespace Node.Lib.Processes;

/// <summary>
/// A process started so it outlives the one that started it: a node's keeper, which a client starts. On Windows it
/// breaks away from the client's job, has no window and its own process group; on Unix it is started plainly, and the
/// keeper leaves the client's session and terminal itself, since a child of <c>Process.Start</c> can.
/// </summary>
public sealed partial class DetachedProcess : IDisposable
{
    private readonly Process? _process;

    private DetachedProcess(int id, bool outlivesClient, Process? process, DetachedReport report)
    {
        Id = id;
        OutlivesClient = outlivesClient;
        _process = process;
        Report = report;
    }

    /// <summary>The started process's id.</summary>
    public int Id { get; }

    /// <summary>
    /// False when the process could not be broken away from the client's job (a launcher or a debugger whose job
    /// forbids it), so it ends when the job does.
    /// </summary>
    public bool OutlivesClient { get; }

    /// <summary>
    /// What held, said and not guessed: on Windows whether the process broke away from the client's job, and for each
    /// option asked of <see cref="Start(string, IReadOnlyList{string}, string, IReadOnlyDictionary{string, string?}, DetachedOptions)"/>
    /// whether it was applied. The 4-argument start reports breakaway alone on Windows, and nothing on Unix.
    /// </summary>
    public DetachedReport Report { get; }

    /// <summary>
    /// The started process, for its start time, its exit and its kill. On Windows it is opened by id while the child is still
    /// suspended (or, with no job asked, while this start still holds the child's handle, so the id cannot be reused) and
    /// its handle is taken at once, so a child that ends at once still has one. Null only when a plain Windows start
    /// could not open it. It is disposed with this object.
    /// </summary>
    public Process? Process => _process ?? ProcessOnWindows;

    /// <summary>
    /// Starts <paramref name="path"/> in <paramref name="workingDirectory"/>, with this process's environment as
    /// <paramref name="environment"/> changes it (a null value removes a variable).
    /// </summary>
    public static DetachedProcess Start(string path, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string?> environment) =>
        Start(path, arguments, workingDirectory, environment, new DetachedOptions());

    /// <summary>
    /// As the 4-argument start, holding <paramref name="options"/> as well (a priority on the whole tree, a named group, an
    /// output file). A step that fails is said in <see cref="Report"/>, not thrown; an option that is invalid is thrown.
    /// On Linux the command runs under setsid, in a systemd user scope named after the group when one works, under nice (and
    /// ionice for Idle) and with its output in the file; on macOS a priority is taskpolicy -b and there is no group.
    /// </summary>
    public static DetachedProcess Start(string path, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string?> environment, DetachedOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        if (OperatingSystem.IsWindows())
        {
            return StartOnWindows(path, arguments, workingDirectory, environment, options);
        }

        return StartOnUnix(path, arguments, workingDirectory, environment, options);
    }

    /// <summary>
    /// Ends every process of the group <paramref name="name"/> (a <see cref="DetachedOptions.GroupName"/>) from any process,
    /// one that started after the client was gone included; false when there is no such group or it could not be ended.
    /// Windows: opens the job object by its name and terminates it. <paramref name="processId"/> is for Unix, where a group
    /// with no scope is the process's own process group; Windows ignores it. Linux ends the group's scope, else the process group of <paramref name="processId"/> (the session setsid made); macOS has neither and returns false.
    /// </summary>
    public static bool TryEndGroup(string name, int? processId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return OperatingSystem.IsWindows() ? TryEndGroupOnWindows(name) : TryEndGroupOnUnix(name, processId);
    }

    /// <summary>
    /// Reads the member process ids of the group <paramref name="name"/> (a <see cref="DetachedOptions.GroupName"/>) from any
    /// process, so a consumer can tell a process belongs to a detached tree without walking its parent chain. It never throws
    /// for a missing or unreadable group: <see cref="DetachedGroupMembers.Found"/> is false and
    /// <see cref="DetachedGroupMembers.Reason"/> says why.
    /// Windows: opens the job object by its name and reads its process id list, so a process whose parent has exited still
    /// counts. The name lives only as long as a handle to the job does (the one copied into the direct child), so once that
    /// child exits the group is not found though a grandchild may still run, exactly as with <see cref="TryEndGroup"/>. The
    /// list is what Windows returns for the job, which lists the processes assigned to it; a process in a job nested under it
    /// (a <see cref="ContainedProcess"/> started by the tree) is, by Windows' nesting rules, also a member of this one and is
    /// expected to be listed, but that case is not exercised by this library's tests. <paramref name="processId"/> is ignored on Windows.
    /// Linux: the union of the group's systemd scope (its cgroup.procs; a v2 scope's nested cgroups are not walked) and, when
    /// <paramref name="processId"/> is above 1, the members of that process's process group (the session setsid made), which a
    /// <see cref="ContainedProcess"/> under the tree keeps though it moves to a scope of its own. Found when either was read.
    /// macOS has no group, so it is never found.
    /// <see cref="DetachedGroupMembers.CpuTime"/> is the CPU time of every process ever in the group, ended ones included.
    /// Windows: the job's accounting, on the same handle, so it goes with the job's name when the direct child exits.
    /// Linux: the scope's cpu.stat (usage_usec), so it is the scope's alone: a <see cref="ContainedProcess"/> under the tree
    /// that moved to a scope of its own is not counted, and it is null on cgroup v1 or with only a process group. macOS has none.
    /// </summary>
    public static DetachedGroupMembers ReadGroup(string name, int? processId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return OperatingSystem.IsWindows() ? ReadGroupOnWindows(name) : ReadGroupOnUnix(name, processId);
    }

    /// <summary>The process's exit code, once it has exited.</summary>
    public bool TryGetExitCode([NotNullWhen(true)] out int? exitCode)
    {
        if (_process is { } process)
        {
            exitCode = process.HasExited ? process.ExitCode : null;
            return exitCode is not null;
        }

        return TryGetExitCodeOnWindows(out exitCode);
    }

    public void Dispose()
    {
        _process?.Dispose();
        DisposeOnWindows();
    }
}
