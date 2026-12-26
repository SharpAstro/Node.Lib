using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Node.Lib.Processes;

/// <summary>A child that was just created. The caller closes both handles.</summary>
/// <param name="InJobs">Whether it was born in all the jobs it was given; false when the system refused that and it was created in the guard alone, or in none.</param>
internal readonly record struct CreatedProcess(nint Process, nint Thread, int ProcessId, bool InJobs);

/// <summary>The three standard streams a child gets.</summary>
internal readonly record struct StandardHandles(nint Input, nint Output, nint Error);

/// <summary>
/// The one CreateProcessW call behind <see cref="ContainedProcess"/> and <see cref="DetachedProcess"/>, and the end of a suspended start.
/// A child is created suspended, so it is under its limits before it runs. A starter that was killed in that moment left it suspended for
/// ever: in no job yet, held by nobody, and using nothing that would show it. A status line that is ended when it is late left eight git
/// processes that way in six days. So a suspended child is born in a job that ends it with its starter
/// (<see cref="WindowsJob.CreateStartGuard"/>), and <see cref="Resume"/> lets go of it once it runs.
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class WindowsStart
{
    private const uint CreateSuspended = 0x00000004;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const int StartfUseStdHandles = 0x00000100;

    /// <summary>
    /// Called with a child's id twice while it is suspended: when it was just created, and right before it is resumed. For Node.Lib.TestChild
    /// alone, which stops there, in a process of its own, to be killed.
    /// </summary>
    internal static Action<int>? WhileSuspended;

    /// <summary>
    /// Creates a child, born in <paramref name="job"/> and inside it in <paramref name="guard"/> (0 for either one that is not wanted). Where that
    /// is refused (a Windows before 10 knows no such list, and a job may not go inside the one this process is in) it is created in the guard
    /// alone, so it still ends with this process while suspended, and where that is refused too, in none; when something else was wrong, the last
    /// try says what.
    /// Only <paramref name="inheritable"/> is inherited, made inheritable inside the BCL's process-creation lock for the call alone.
    /// </summary>
    public static bool TryCreate(string commandLine, string environmentBlock, string? workingDirectory, uint flags, StandardHandles? standard, nint[] inheritable,
        nint job, nint guard, out CreatedProcess child, out int error)
    {
        child = default;
        error = 0;
        nint[] jobs = [.. new[] { job, guard }.Where(handle => handle != 0)];
        var created = jobs.Length > 0 && TryCreateIn(jobs, commandLine, environmentBlock, workingDirectory, flags, standard, inheritable, out child, out error);
        if (!created && job != 0 && guard != 0
            && TryCreateIn([guard], commandLine, environmentBlock, workingDirectory, flags, standard, inheritable, out child, out error))
        {
            child = child with { InJobs = false };
            created = true;
        }
        if (!created)
        {
            created = TryCreateIn([], commandLine, environmentBlock, workingDirectory, flags, standard, inheritable, out child, out error);
        }
        if (created && (flags & CreateSuspended) != 0)
        {
            WhileSuspended?.Invoke(child.ProcessId);
        }
        return created;
    }

    /// <summary>
    /// Lets a suspended child run, and then lets go of it: <paramref name="guard"/> no longer ends it with this process. In this order, since a
    /// starter that is killed between the two would otherwise leave it suspended. Null, or why one of them failed; the caller then ends the child.
    /// </summary>
    public static string? Resume(CreatedProcess child, WindowsJob? guard)
    {
        WhileSuspended?.Invoke(child.ProcessId);
        if (ResumeThread(child.Thread) == uint.MaxValue)
        {
            return $"ResumeThread failed: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}";
        }
        return guard is null || guard.ClearKillOnClose(out var error) ? null : error;
    }

    private static bool TryCreateIn(nint[] jobs, string commandLine, string environmentBlock, string? workingDirectory, uint flags, StandardHandles? standard, nint[] inheritable,
        out CreatedProcess child, out int error)
    {
        child = default;
        using var attributes = StartAttributes.TryCreate(inheritable, jobs, out error);
        if (attributes is null)
        {
            return false;
        }

        var extended = attributes.List != 0;
        var startup = new StartupInfoEx { Info = { Size = extended ? sizeof(StartupInfoEx) : sizeof(StartupInfo) }, AttributeList = attributes.List };
        if (standard is { } streams)
        {
            startup.Info.Flags = StartfUseStdHandles;
            startup.Info.StdInput = streams.Input;
            startup.Info.StdOutput = streams.Output;
            startup.Info.StdError = streams.Error;
        }
        var creationFlags = extended ? flags | ExtendedStartupInfoPresent : flags & ~ExtendedStartupInfoPresent;

        // CreateProcessW may write to the command line, so it gets a copy of its own.
        var line = (commandLine + '\0').ToCharArray();
        fixed (char* linePointer = line)
        fixed (char* environmentPointer = environmentBlock)
        {
            var lineAddress = (nint)linePointer;
            var environmentAddress = (nint)environmentPointer;
            var created = false;
            var lastError = 0;
            ProcessInformation made;
            try
            {
                // Last step before CreateProcess: the ends are inheritable for the CreateProcess call alone, under the BCL's lock.
                made = WindowsContainmentOs.WithInheritableEnds(WindowsContainmentOs.CreateProcessLock(), inheritable, () =>
                {
                    created = CreateProcess(null, (char*)lineAddress, 0, 0, inheritable.Length > 0, creationFlags, (char*)environmentAddress, workingDirectory, ref startup, out var result);
                    lastError = created ? 0 : Marshal.GetLastPInvokeError();
                    return result;
                });
            }
            catch (Win32Exception ex)
            {
                error = ex.NativeErrorCode;
                return false;
            }

            child = new CreatedProcess(made.Process, made.Thread, made.ProcessId, InJobs: jobs.Length > 0);
            error = lastError;
            return created;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public nint Reserved;
        public nint Desktop;
        public nint Title;
        public int X;
        public int Y;
        public int XSize;
        public int YSize;
        public int XCountChars;
        public int YCountChars;
        public int FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short Reserved2Size;
        public nint Reserved2;
        public nint StdInput;
        public nint StdOutput;
        public nint StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo Info;
        public nint AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint Process;
        public nint Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcess(string? applicationName, char* commandLine, nint processAttributes, nint threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, char* environment, string? currentDirectory,
        ref StartupInfoEx startupInfo, out ProcessInformation processInformation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint ResumeThread(nint thread);
}

/// <summary>
/// What a CreateProcess call is told beyond its startup information: the handles the child may inherit, and the jobs it is born in. The list points
/// to its values, so both are kept until the call has returned. With neither asked there is no list, and <see cref="List"/> is 0.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class StartAttributes : IDisposable
{
    private const nint HandleList = 0x00020002; // PROC_THREAD_ATTRIBUTE_HANDLE_LIST
    private const nint JobList = 0x0002000D;    // PROC_THREAD_ATTRIBUTE_JOB_LIST, Windows 10 and Server 2016 on

    private nint* _values;
    private void* _memory;

    private StartAttributes()
    {
    }

    public nint List { get; private set; }

    /// <summary>Null with the Win32 error when the list cannot be made.</summary>
    public static StartAttributes? TryCreate(ReadOnlySpan<nint> handles, ReadOnlySpan<nint> jobs, out int error)
    {
        var attributes = new StartAttributes();
        if (attributes.TryFill(handles, jobs))
        {
            error = 0;
            return attributes;
        }
        error = Marshal.GetLastPInvokeError();
        attributes.Dispose();
        return null;
    }

    private bool TryFill(ReadOnlySpan<nint> handles, ReadOnlySpan<nint> jobs)
    {
        var count = (handles.IsEmpty ? 0 : 1) + (jobs.IsEmpty ? 0 : 1);
        if (count == 0)
        {
            return true;
        }

        _values = (nint*)NativeMemory.Alloc((nuint)(handles.Length + jobs.Length), (nuint)sizeof(nint));
        handles.CopyTo(new Span<nint>(_values, handles.Length));
        jobs.CopyTo(new Span<nint>(_values + handles.Length, jobs.Length));

        nuint size = 0;
        InitializeProcThreadAttributeList(0, count, 0, ref size);
        _memory = NativeMemory.Alloc(size);
        if (!InitializeProcThreadAttributeList((nint)_memory, count, 0, ref size))
        {
            return false;
        }
        List = (nint)_memory;
        return (handles.IsEmpty || UpdateProcThreadAttribute(List, 0, HandleList, (nint)_values, (nuint)(handles.Length * sizeof(nint)), 0, 0))
            && (jobs.IsEmpty || UpdateProcThreadAttribute(List, 0, JobList, (nint)(_values + handles.Length), (nuint)(jobs.Length * sizeof(nint)), 0, 0));
    }

    public void Dispose()
    {
        if (List != 0)
        {
            DeleteProcThreadAttributeList(List);
            List = 0;
        }
        NativeMemory.Free(_memory);
        NativeMemory.Free(_values);
        _memory = null;
        _values = null;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateProcThreadAttribute(nint list, uint flags, nint attribute, nint value, nuint size, nint previous, nint returnSize);

    [LibraryImport("kernel32.dll")]
    private static partial void DeleteProcThreadAttributeList(nint list);
}
