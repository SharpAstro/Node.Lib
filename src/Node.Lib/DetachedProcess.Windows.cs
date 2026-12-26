// Lifted out of tianwen (TianWen.RemoteClient) and pilot (Pilot.Gui), which each carried a copy.
using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Node.Lib.Processes;

public sealed partial class DetachedProcess
{
    // The Windows half: CreateProcessW (WindowsStart), since Process.Start exposes no creation flags.
    private SafeProcessHandle? _handle;
    private Process? _windowsProcess;

    private const int ErrorAccessDenied = 5;
    private const uint StillActive = 259;
    private const uint DuplicateSameAccess = 2;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint ShareAll = 7;
    private const uint ShareReadWrite = 3;
    private const uint CreateAlways = 2;
    private const uint OpenExisting = 3;
    private const uint FileAttributeNormal = 0x80;

    private Process? ProcessOnWindows => _windowsProcess;

    [SupportedOSPlatform("windows")]
    private static bool TryEndGroupOnWindows(string name) => WindowsJob.TryTerminateByName(name);

    [SupportedOSPlatform("windows")]
    private static DetachedGroupMembers ReadGroupOnWindows(string name) => DetachedPlanning.WindowsGroupMembers(WindowsJob.ReadMembers(name));

    /// <summary>
    /// Breaks away from the client's job, so a launcher or a terminal that kills its job on exit does not take the
    /// node with it; has no window; and starts a process group of its own, so a Ctrl+C in the client's console does
    /// not reach it. Inherits no handle, except the output file's when one is asked. A job that forbids breaking away
    /// refuses the first attempt, and the process is then started plainly, to end with that job
    /// (<see cref="OutlivesClient"/> false), rather than not at all.
    /// With a priority or a group asked, the child is created suspended in a job (named for the group), has the job's
    /// priority-class limit set and read back, and is resumed only then; any failure before the resume ends it, and so does the
    /// end of this process.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static DetachedProcess StartOnWindows(string path, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string?> environment, DetachedOptions options)
    {
        var commandLine = CommandLine(path, arguments);
        var block = EnvironmentBlock(environment);

        nint nul = 0, file = 0;
        string? outputError = null;
        if (options.OutputPath is { } outputPath)
        {
            outputError = OpenOutput(outputPath, out nul, out file);
        }

        try
        {
            // The guard ends a suspended child with this process, however this process ends. It is the inner of the two jobs: a group's job may
            // hold another tree already, and one that holds processes goes under no new job.
            var needsJob = DetachedPlanning.NeedsJob(options);
            string? jobError = null;
            using var job = needsJob ? WindowsJob.Create(out jobError, options.GroupName) : null;
            // Under the group's or priority's job the guard allows no breakaway, as that job allows none: the guard is the innermost job and would
            // otherwise say yes for it. With no such job (none could be made) it answers for this process's own.
            using var guard = needsJob ? WindowsJob.CreateStartGuard(breakaway: job is null && OwnProcess.MayBreakAway()) : null;
            nint jobHandle = job?.Handle ?? 0, guardHandle = guard?.Handle ?? 0;
            StandardHandles? standard = file != 0 ? new StandardHandles(nul, file, file) : null;
            nint[] inheritable = file != 0 ? [nul, file] : [];

            var breakawayRefused = false;
            if (!WindowsStart.TryCreate(commandLine, block, workingDirectory, DetachedPlanning.Flags(options, breakaway: true), standard, inheritable, jobHandle, guardHandle, out var child, out var error))
            {
                if (error == ErrorAccessDenied && WindowsStart.TryCreate(commandLine, block, workingDirectory, DetachedPlanning.Flags(options, breakaway: false), standard, inheritable, jobHandle, guardHandle, out child, out error))
                {
                    breakawayRefused = true;
                }
                else
                {
                    throw new Win32Exception(error, $"Could not start {path}");
                }
            }

            var facts = new DetachedFacts
            {
                BreakawayRefused = breakawayRefused,
                OutputOpened = file != 0,
                OutputError = outputError,
            };
            return needsJob
                ? Hold(child, options, facts with { JobMade = job is not null, JobError = jobError }, breakawayRefused, job, guard)
                : Wrap(child, !breakawayRefused, OpenProcess(child, ends: false), DetachedPlanning.Report(options, facts));
        }
        finally
        {
            // The parent's copies; the child has its own.
            if (file != 0)
            {
                CloseHandle(file);
            }
            if (nul != 0)
            {
                CloseHandle(nul);
            }
        }
    }

    /// <summary>The suspended child's job, class and group, then its resume. A step that fails is in the facts; one that cannot go on ends the child.</summary>
    [SupportedOSPlatform("windows")]
    private static DetachedProcess Hold(CreatedProcess child, DetachedOptions options, DetachedFacts facts, bool breakawayRefused, WindowsJob? job, WindowsJob? guard)
    {
        // On every failure path before the child runs, it is ended and its handles closed: a suspended child nobody owns must not stay.
        void EndChild()
        {
            TerminateProcess(child.Process, 1);
            CloseHandle(child.Thread);
            CloseHandle(child.Process);
        }

        Process? opened = null;
        try
        {
            // While the child is suspended and this handle is held, so the id cannot be reused.
            opened = OpenProcess(child, ends: true);

            var before = GetPriorityClass(child.Process) is var c and not 0 ? c : (uint?)null;
            var apply = DetachedPlanning.ClassToApply(options, before);
            static string Why(string call) => $"{call} failed: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}";

            bool limitSet = false, assigned = false, duplicated = false;
            string? limitError = null, assignError = null, duplicateError = null;
            if (job is not null)
            {
                // The child is suspended, so the limit binds it before it runs.
                if (apply is { } cls)
                {
                    limitSet = job.SetLimits(killOnClose: false, memoryBytes: null, priorityClass: cls, out limitError);
                }
                assigned = child.InJobs || job.Assign(child.Process, out assignError);
                if (!assigned)
                {
                    assignError += " (a job this process already belongs to may forbid a nested one)";
                }
                else if (options.GroupName is not null)
                {
                    // The name lives as long as a handle to the job does: one in the child lasts as long as the tree.
                    duplicated = DuplicateHandle(GetCurrentProcess(), job.Handle, child.Process, out _, 0, false, DuplicateSameAccess);
                    if (!duplicated)
                    {
                        duplicateError = Why("DuplicateHandle");
                    }
                }
            }

            uint? readBack = null;
            if (apply is { } direct)
            {
                // Beside the job's limit, as ContainedProcess does; a refusal shows in the read-back.
                SetPriorityClass(child.Process, direct);
                readBack = GetPriorityClass(child.Process) is var r and not 0 ? r : (uint?)null;
            }

            facts = facts with
            {
                ClassBefore = before,
                Assigned = assigned,
                AssignError = assignError,
                LimitSet = limitSet,
                LimitError = limitError,
                ClassReadBack = readBack,
                Duplicated = duplicated,
                DuplicateError = duplicateError,
            };
        }
        catch
        {
            EndChild();
            opened?.Dispose();
            throw;
        }

        if (WindowsStart.Resume(child, guard) is { } resumeError)
        {
            EndChild();
            opened?.Dispose();
            throw new InvalidOperationException($"The detached child could not be resumed and was ended: {resumeError}");
        }

        // The caller closes this process's handles to both jobs; the tree's own (the child's copy, or the processes' membership) outlives them.
        return Wrap(child, !breakawayRefused, opened, DetachedPlanning.Report(options, facts));
    }

    /// <summary>The child opened by id, with its handle taken so ExitCode and StartTime read later; null (plain start) or a throw (<paramref name="ends"/>) when it cannot be.</summary>
    [SupportedOSPlatform("windows")]
    private static Process? OpenProcess(CreatedProcess child, bool ends)
    {
        try
        {
            var process = Process.GetProcessById(child.ProcessId);
            _ = process.SafeHandle;
            return process;
        }
        catch when (!ends)
        {
            return null;
        }
    }

    /// <summary>Opens the output file (created or truncated, shared read, write and delete) and the null device for stdin; null on success, else why not.</summary>
    [SupportedOSPlatform("windows")]
    private static string? OpenOutput(string path, out nint nul, out nint file)
    {
        nul = 0;
        file = CreateFile(path, GenericWrite, ShareAll, 0, CreateAlways, FileAttributeNormal, 0);
        if (file == -1)
        {
            file = 0;
            return $"CreateFileW({path}) failed: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}";
        }
        nul = CreateFile("NUL", GenericRead, ShareReadWrite, 0, OpenExisting, 0, 0);
        if (nul == -1)
        {
            nul = 0;
            CloseHandle(file);
            file = 0;
            return $"CreateFileW(NUL) failed: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}";
        }
        return null;
    }

    [SupportedOSPlatform("windows")]
    private static DetachedProcess Wrap(CreatedProcess child, bool outlivesClient, Process? opened, DetachedReport report)
    {
        CloseHandle(child.Thread);
        return new DetachedProcess(child.ProcessId, outlivesClient, process: null, report) { _handle = new SafeProcessHandle(child.Process, ownsHandle: true), _windowsProcess = opened };
    }

    private bool TryGetExitCodeOnWindows([NotNullWhen(true)] out int? exitCode)
    {
        if (OperatingSystem.IsWindows() && _handle is { } handle && GetExitCodeProcess(handle, out var code) && code != StillActive)
        {
            exitCode = unchecked((int)code);
            return true;
        }

        exitCode = null;
        return false;
    }

    private void DisposeOnWindows()
    {
        _windowsProcess?.Dispose();
        _handle?.Dispose();
    }

    /// <summary>
    /// One command line from an executable and its arguments, quoted as the C runtime splits it back: an argument
    /// with a space, a tab or a quote in it is quoted, a quote inside is escaped, and the backslashes before a quote
    /// or the closing quote are doubled.
    /// </summary>
    internal static string CommandLine(string path, IReadOnlyList<string> arguments)
    {
        var line = new StringBuilder();
        Append(line, path);
        foreach (var argument in arguments)
        {
            line.Append(' ');
            Append(line, argument);
        }
        return line.ToString();

        static void Append(StringBuilder line, string argument)
        {
            if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
            {
                line.Append(argument);
                return;
            }

            line.Append('"');
            for (var i = 0; ; i++)
            {
                var backslashes = 0;
                while (i < argument.Length && argument[i] == '\\')
                {
                    i++;
                    backslashes++;
                }

                if (i == argument.Length)
                {
                    line.Append('\\', backslashes * 2);
                    break;
                }

                if (argument[i] == '"')
                {
                    line.Append('\\', backslashes * 2 + 1).Append('"');
                }
                else
                {
                    line.Append('\\', backslashes).Append(argument[i]);
                }
            }
            line.Append('"');
        }
    }

    /// <summary>
    /// This process's environment as <paramref name="changes"/> changes it, as the block CreateProcessW takes:
    /// <c>name=value</c> entries, each ended by a NUL, sorted by name without regard to case as Windows expects,
    /// and the block ended by one more NUL.
    /// </summary>
    internal static string EnvironmentBlock(IReadOnlyDictionary<string, string?> changes)
    {
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string name && entry.Value is string value)
            {
                variables[name] = value;
            }
        }
        foreach (var (name, value) in changes)
        {
            if (value is null)
            {
                variables.Remove(name);
            }
            else
            {
                variables[name] = value;
            }
        }

        var block = new StringBuilder();
        foreach (var (name, value) in variables.OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            block.Append(name).Append('=').Append(value).Append('\0');
        }
        return block.Append('\0').ToString();
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(nint process, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetPriorityClass(nint process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetPriorityClass(nint process, uint priorityClass);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateHandle(nint sourceProcess, nint source, nint targetProcess, out nint target, uint access,
        [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateFile(string name, uint access, uint share, nint attributes, uint disposition, uint flags, nint template);
}
