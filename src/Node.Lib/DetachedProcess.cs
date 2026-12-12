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
    /// On Linux and macOS this is a stand-in for now: it starts as the 4-argument one does and reports each asked option not
    /// available.
    /// </summary>
    public static DetachedProcess Start(string path, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string?> environment, DetachedOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        if (OperatingSystem.IsWindows())
        {
            return StartOnWindows(path, arguments, workingDirectory, environment, options);
        }

        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            WorkingDirectory = workingDirectory,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        foreach (var (name, value) in environment)
        {
            if (value is null)
            {
                start.Environment.Remove(name);
            }
            else
            {
                start.Environment[name] = value;
            }
        }

        var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {path}");
        return new DetachedProcess(process.Id, outlivesClient: true, process,
            DetachedPlanning.NotAvailable(options, "this system's detached options are not implemented yet"));
    }

    /// <summary>
    /// Ends every process of the group <paramref name="name"/> (a <see cref="DetachedOptions.GroupName"/>) from any process,
    /// one that started after the client was gone included; false when there is no such group or it could not be ended.
    /// Windows: opens the job object by its name and terminates it. <paramref name="processId"/> is for Unix, where a group
    /// with no scope is the process's own process group; Windows ignores it. On Unix this is a stand-in that returns false.
    /// </summary>
    public static bool TryEndGroup(string name, int? processId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return OperatingSystem.IsWindows() && TryEndGroupOnWindows(name);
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
