using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Node.Lib.Processes;

// The Windows half of ContainedProcess: a job object holds the limits, and the child is created suspended, put in the
// job, given its priorities and only then resumed, so it never runs outside its limits. Every step that fails is said
// in the report (the Win32 error), never skipped silently.

/// <summary>The Windows OS layer behind <see cref="IContainmentOs"/>.</summary>
[SupportedOSPlatform("windows")]
internal sealed partial class WindowsContainmentOs : IContainmentOs
{
    private const uint CreateSuspendedFlag = 0x00000004;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateNoWindowFlag = 0x08000000;
    private const int StartfUseStdHandles = 0x00000100;
    private const nint ProcThreadAttributeHandleList = 0x00020002;
    private const int StdInputHandle = -10;
    private const int StdOutputHandle = -11;
    private const int StdErrorHandle = -12;
    private const uint HandleFlagInherit = 1;
    private const uint DuplicateSameAccess = 2;
    private const uint FileShareReadWrite = 3;
    private const uint OpenExisting = 3;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;

    public ContainmentOsKind Kind => ContainmentOsKind.Windows;

    private readonly TimeProvider _time;

    public WindowsContainmentOs(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    public ContainmentCapabilities Probe()
    {
        // A job can almost always be created; whether the child can join (a parent's job may refuse a nested one) is only
        // known at assignment, and is reported then. Rate control is Windows 8, EcoQoS Windows 10 1709 (build 16299).
        var job = CreateJobObject(0, null);
        var created = job != 0;
        string? reason = null;
        if (created)
        {
            CloseHandle(job);
        }
        else
        {
            reason = $"CreateJobObjectW failed: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}";
        }

        var version = Environment.OSVersion.Version;
        return new ContainmentCapabilities
        {
            Os = ContainmentOsKind.Windows,
            ProcessorCount = Environment.ProcessorCount,
            JobObject = created,
            JobObjectReason = reason,
            CpuRateControl = version >= new Version(6, 2),
            EcoQos = version.Build >= 16299,
        };
    }

    public ContainmentLaunch Launch(ProcessStartInfo start, ContainmentPlan plan)
    {
        RefuseUnsupported(start);
        var (path, arguments) = plan.Wrap(start);
        var commandLine = BuildCommandLine(start, path, arguments);
        var block = DetachedProcess.EnvironmentBlock(EnvironmentChanges(start));

        using var pipes = new StdioPipes(start);
        var info = CreateSuspended(commandLine, block, string.IsNullOrEmpty(start.WorkingDirectory) ? null : start.WorkingDirectory, start.CreateNoWindow, pipes);
        pipes.CloseChildEnds();

        // On every failure path before the child runs, it is ended and the handles closed: a suspended child nobody owns must not stay.
        void EndChild()
        {
            TerminateProcess(info.Process, 1);
            CloseHandle(info.Thread);
            CloseHandle(info.Process);
        }

        // Opened by id while the child is still suspended, and while this handle is held, so the id cannot be reused.
        Process process;
        try
        {
            process = Process.GetProcessById(info.ProcessId);
            // Taking the handle now lets Process read the exit code later; without it ExitCode refuses on a process found by id.
            _ = process.SafeHandle;
        }
        catch
        {
            EndChild();
            throw;
        }
        var failures = new Dictionary<ContainedLimit, string>();
        WindowsJob? job;
        try
        {
            job = Apply(info.Process, plan, failures);
        }
        catch
        {
            EndChild();
            process.Dispose();
            throw;
        }

        if (ResumeThread(info.Thread) == uint.MaxValue)
        {
            var resumeError = new Win32Exception(Marshal.GetLastPInvokeError()).Message;
            EndChild();
            job?.Dispose();
            process.Dispose();
            throw new InvalidOperationException($"The contained child could not be resumed and was ended: ResumeThread failed: {resumeError}");
        }
        // The one exit task of this launch, from its own duplicate of the handle (info.Process is closed next).
        var exit = ExitTask(info.Process);
        CloseHandle(info.Thread);
        CloseHandle(info.Process);

        return new ContainmentLaunch
        {
            Process = process,
            Exit = exit,
            Group = job,
            Failures = failures,
            StandardInput = pipes.TakeInput(),
            StandardOutput = Ending(pipes.TakeOutput(), exit),
            StandardError = Ending(pipes.TakeError(), exit),
        };
    }

    /// <summary>
    /// Wraps a read end so it ends a grace period after the child exits even when an unrelated process inherited the write
    /// end (native CreateProcess with inheritance outside the BCL's lock, or a runtime without the lock field): the pending read is cancelled with CancelIoEx on the pipe handle.
    /// </summary>
    private Stream? Ending(Stream? stream, Task exit)
    {
        if (stream is not AnonymousPipeClientStream pipe)
        {
            return stream;
        }
        var handle = pipe.SafePipeHandle.DangerousGetHandle();
        var decision = new StreamEndDecision(_time, StreamEndDecision.DefaultGrace, () => CancelIoEx(handle, 0));
        decision.WatchExit(exit);
        return new EndingReadStream(pipe, decision);
    }

    public ContainmentLaunch Adopt(Process process, ContainmentPlan plan)
    {
        var failures = new Dictionary<ContainedLimit, string>();
        var job = Apply(process.SafeHandle.DangerousGetHandle(), plan, failures);
        return new ContainmentLaunch { Process = process, Exit = ExitTask(process.SafeHandle.DangerousGetHandle()), Group = job, Failures = failures };
    }

    /// <summary>
    /// A task that completes once when the process exits, never faults. It waits on its own duplicate of the handle with one
    /// registered thread-pool wait (no thread blocked, no polling, no Process.Exited), then unregisters and closes the duplicate.
    /// If the handle cannot be duplicated the task never completes: no exit is learned, and no stream is ended by it.
    /// </summary>
    private static Task ExitTask(nint process)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DuplicateHandle(GetCurrentProcess(), process, GetCurrentProcess(), out var copy, 0, false, DuplicateSameAccess))
        {
            return done.Task;
        }
        var wait = new ManualResetEvent(false) { SafeWaitHandle = new SafeWaitHandle(copy, ownsHandle: true) };
        var registered = ThreadPool.RegisterWaitForSingleObject(wait, static (state, _) => ((TaskCompletionSource)state!).TrySetResult(), done, Timeout.Infinite, executeOnlyOnce: true);
        // Set up after the registration is assigned, so it is always the one unregistered; closes the duplicate with the wait handle.
        _ = done.Task.ContinueWith(_ =>
        {
            registered.Unregister(null);
            wait.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return done.Task;
    }

    public LimitOutcome Release(IDisposable? group)
    {
        if (group is WindowsJob job)
        {
            if (!job.ClearKillOnClose(out var clearError))
            {
                return LimitOutcome.NotApplied(ContainedLimit.DiesWithParent, "the job still kills the child when its handle closes: " + clearError);
            }
            return LimitOutcome.Applied(ContainedLimit.DiesWithParent, "the job no longer kills the child when its handle closes");
        }
        return LimitOutcome.Applied(ContainedLimit.DiesWithParent, "nothing tied the child to its parent");
    }

    /// <summary>Applies the plan's steps to a process (suspended or running) and returns the job that holds it, if any.</summary>
    private static WindowsJob? Apply(nint process, ContainmentPlan plan, Dictionary<ContainedLimit, string> failures)
    {
        // A throw part way through would leave the job it made with no owner: it is closed here before the throw goes on.
        WindowsJob? job = null;
        try
        {
            ApplyTo(process, plan, failures, ref job);
            return job;
        }
        catch
        {
            job?.Dispose();
            throw;
        }
    }

    private static void ApplyTo(nint process, ContainmentPlan plan, Dictionary<ContainedLimit, string> failures, ref WindowsJob? job)
    {
        static string Why(string call) => $"{call} failed: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}";
        void Fail(ContainedLimit limit, string reason) => failures.TryAdd(limit, reason);

        var jobLimits = plan.Steps.Where(s => s.Kind is ContainmentStepKind.KillOnClose or ContainmentStepKind.CpuHardCap or ContainmentStepKind.CpuWeight
            or ContainmentStepKind.JobMemoryLimit or ContainmentStepKind.PriorityBelowNormal or ContainmentStepKind.PriorityIdle).ToList();

        // The class asked: idle when Idle was (it decides when both were), below normal for Background alone. Never raised: the
        // lower of the process's own class and the asked one is applied, so a child that inherited idle stays at idle.
        var wantsIdle = plan.Steps.Any(s => s.Kind == ContainmentStepKind.PriorityIdle);
        var wantsBelowNormal = plan.Steps.Any(s => s.Kind == ContainmentStepKind.PriorityBelowNormal);
        uint? asked = wantsIdle ? WindowsPriorityClass.Idle : wantsBelowNormal ? WindowsPriorityClass.BelowNormal : null;
        var priorityLimit = wantsIdle ? ContainedLimit.Idle : ContainedLimit.Background;
        uint? applied = asked is { } want ? WindowsPriorityClass.Lower(GetPriorityClassOrNull(process), want) : null;

        if (plan.Steps.Any(s => s.Kind == ContainmentStepKind.CreateJob))
        {
            job = WindowsJob.Create(out var createError);
            if (job is null)
            {
                foreach (var (limit, why) in ContainmentPlanner.JobFailures(jobLimits.Select(s => s.Kind), createError!))
                {
                    Fail(limit, why);
                }
                jobLimits.Clear();
            }
            else
            {
                // The job's limits first, so the child is bound before it joins.
                var extended = jobLimits.Where(s => s.Kind is ContainmentStepKind.KillOnClose or ContainmentStepKind.JobMemoryLimit or ContainmentStepKind.PriorityBelowNormal or ContainmentStepKind.PriorityIdle).ToList();
                if (extended.Count > 0 && !job.SetLimits(
                        killOnClose: extended.Any(s => s.Kind == ContainmentStepKind.KillOnClose),
                        memoryBytes: extended.FirstOrDefault(s => s.Kind == ContainmentStepKind.JobMemoryLimit)?.Value,
                        priorityClass: applied,
                        out var limitError))
                {
                    foreach (var (limit, why) in ContainmentPlanner.JobFailures(extended.Select(s => s.Kind), limitError))
                    {
                        Fail(limit, why);
                    }
                }

                foreach (var step in jobLimits.Where(s => s.Kind is ContainmentStepKind.CpuHardCap or ContainmentStepKind.CpuWeight))
                {
                    if (!job.SetCpuRate(step.Kind == ContainmentStepKind.CpuHardCap, (uint)step.Value, out var rateError))
                    {
                        Fail(ContainmentPlanner.LimitOf(step.Kind), rateError);
                    }
                }

                if (!AssignProcessToJobObject(job.Handle, process))
                {
                    // A parent's job that refuses a nested one: every job limit is reported, none thrown.
                    var reason = Why("AssignProcessToJobObject") + " (a job this process already belongs to may forbid a nested one)";
                    foreach (var (limit, why) in ContainmentPlanner.JobFailures(jobLimits.Select(s => s.Kind), reason))
                    {
                        Fail(limit, why);
                    }
                }
            }
        }

        foreach (var step in plan.Steps)
        {
            switch (step.Kind)
            {
                case ContainmentStepKind.PriorityBelowNormal:
                case ContainmentStepKind.PriorityIdle:
                    if (applied is { } direct && !SetPriorityClass(process, direct))
                    {
                        Fail(ContainmentPlanner.LimitOf(step), Why("SetPriorityClass"));
                    }
                    break;
                case ContainmentStepKind.MemoryPriorityLow:
                    // Never raised: low is set only when the process is above it.
                    if (ReadMemoryPriority(process) is { } currentMemory && currentMemory <= MemoryPriorityLow)
                    {
                        break;
                    }
                    var memory = new MemoryPriorityInformation { MemoryPriority = MemoryPriorityLow };
                    if (!SetProcessInformation(process, ProcessMemoryPriority, ref memory, sizeof(uint)))
                    {
                        Fail(ContainmentPlanner.LimitOf(step), Why("SetProcessInformation(ProcessMemoryPriority)"));
                    }
                    break;
                case ContainmentStepKind.EcoQos:
                    var state = new PowerThrottlingState { Version = 1, ControlMask = ExecutionSpeed, StateMask = ExecutionSpeed };
                    if (!SetProcessInformation(process, ProcessPowerThrottling, ref state, 12))
                    {
                        Fail(ContainedLimit.EfficiencyCores, Why("SetProcessInformation(ProcessPowerThrottling)"));
                    }
                    break;
            }
        }

        // Read back, so Applied is said only when the class held: a job above this one may hold it higher.
        if (asked is { } target)
        {
            var read = GetPriorityClassOrNull(process);
            if (wantsIdle && !WindowsPriorityClass.Held(read, WindowsPriorityClass.BelowNormal))
            {
                // Background asked beside Idle rides on the idle class, so it fails too when the class is above below normal.
                Fail(ContainedLimit.Background, $"the process is at the {(read is { } b ? WindowsPriorityClass.Name(b) : "unreadable")} priority class, above the below normal one asked; a job above this one probably holds the class");
            }
            if (!WindowsPriorityClass.Held(read, target))
            {
                var seen = read is { } r ? WindowsPriorityClass.Name(r) : "unreadable";
                Fail(priorityLimit, $"the process is at the {seen} priority class, above the {WindowsPriorityClass.Name(target)} one asked; a job above this one probably holds the class");
            }
        }
    }

    private static uint? GetPriorityClassOrNull(nint process) => GetPriorityClass(process) is var c and not 0 ? c : null;

    private static void RefuseUnsupported(ProcessStartInfo start)
    {
        if (start.UseShellExecute)
        {
            throw new ArgumentException("A contained start does not honour UseShellExecute: it starts the file itself, with CreateProcess.", nameof(start));
        }
        if (!string.IsNullOrEmpty(start.UserName))
        {
            throw new ArgumentException("A contained start does not honour UserName: it starts the child as the current user.", nameof(start));
        }
        if (start.Password is not null || !string.IsNullOrEmpty(start.PasswordInClearText))
        {
            throw new ArgumentException("A contained start does not honour Password: it starts the child as the current user.", nameof(start));
        }
        if (!string.IsNullOrEmpty(start.Domain))
        {
            throw new ArgumentException("A contained start does not honour Domain: it starts the child as the current user.", nameof(start));
        }
        if (start.LoadUserProfile)
        {
            throw new ArgumentException("A contained start does not honour LoadUserProfile: it starts the child as the current user.", nameof(start));
        }
        if (!string.IsNullOrEmpty(start.Verb))
        {
            throw new ArgumentException("A contained start does not honour Verb: it starts the file itself, with CreateProcess.", nameof(start));
        }
        if (string.IsNullOrEmpty(start.FileName))
        {
            throw new ArgumentException("A contained start needs a FileName.", nameof(start));
        }
    }

    private static string BuildCommandLine(ProcessStartInfo start, string path, IReadOnlyList<string> arguments)
    {
        if (string.IsNullOrEmpty(start.Arguments))
        {
            return DetachedProcess.CommandLine(path, arguments);
        }
        if (arguments.Count > 0)
        {
            throw new ArgumentException("A contained start takes its arguments in ArgumentList or in Arguments, not both.", nameof(start));
        }
        return DetachedProcess.CommandLine(path, []) + " " + start.Arguments;
    }

    /// <summary>The differences between this process's environment and the start's, as <c>EnvironmentBlock</c> takes them (a removed variable is null).</summary>
    private static Dictionary<string, string?> EnvironmentChanges(ProcessStartInfo start)
    {
        var wanted = start.Environment;
        var changes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string name && !wanted.ContainsKey(name))
            {
                changes[name] = null;
            }
        }
        foreach (var (name, value) in wanted)
        {
            changes[name] = value;
        }
        return changes;
    }

    // Reads the BCL's process-creation lock (Process.s_createProcessLock) without reflection.
    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "s_createProcessLock")]
    private static extern ref object? CreateProcessLockField(Process? unused);

    private static readonly Lazy<object?> CachedCreateProcessLock = new(FindCreateProcessLock);

    /// <summary>The BCL's process-creation lock object, or null when this runtime has no such field.</summary>
    internal static object? CreateProcessLock() => CachedCreateProcessLock.Value;

    /// <summary>Reads Process.s_createProcessLock without reflection; any failure (a renamed field) gives null.</summary>
    internal static object? FindCreateProcessLock()
    {
        try
        {
            return CreateProcessLockField(null);
        }
        catch (Exception)
        {
            return null;
        }
    }

    // The child ends are inheritable only from the last step before CreateProcess, and only inside the BCL's own
    // process-creation lock (Process.s_createProcessLock, found by CreateProcessLock), so no Process.Start on another
    // thread of this process can pick them up: WithInheritableEnds sets inherit, creates and clears inherit under it.
    // When the field is missing (a later runtime renamed it) the lock is null and the window is the CreateProcess call
    // alone. Native code that calls CreateProcess with inheritance outside the BCL can still inherit during that call, so
    // EndingReadStream and StreamEndDecision keep bounding the effect on a reader: the stream ends a grace period after the child exits.
    /// <summary>
    /// Makes the handles inheritable, runs <paramref name="create"/> (the CreateProcess call) and makes them
    /// non-inheritable again in a finally, all under <paramref name="gate"/> when it is not null.
    /// </summary>
    internal static T WithInheritableEnds<T>(object? gate, nint[] handles, Func<T> create)
    {
        var entered = false;
        try
        {
            if (gate is not null)
            {
                Monitor.Enter(gate, ref entered);
            }
            try
            {
                foreach (var handle in handles)
                {
                    if (!SetHandleInformation(handle, HandleFlagInherit, HandleFlagInherit))
                    {
                        throw new Win32Exception(Marshal.GetLastPInvokeError(), "SetHandleInformation could not make a child end inheritable");
                    }
                }
                return create();
            }
            finally
            {
                foreach (var handle in handles)
                {
                    SetHandleInformation(handle, HandleFlagInherit, 0);
                }
            }
        }
        finally
        {
            if (entered)
            {
                Monitor.Exit(gate!);
            }
        }
    }

    private static unsafe ProcessInformation CreateSuspended(string commandLine, string environmentBlock, string? workingDirectory, bool noWindow, StdioPipes pipes)
    {
        var startup = new StartupInfoEx { StartupInfo = { Size = sizeof(StartupInfoEx) } };
        var flags = CreateSuspendedFlag | CreateUnicodeEnvironment | (noWindow ? CreateNoWindowFlag : 0);
        var inherit = false;
        nint attributes = 0;
        var inheritable = pipes.ChildHandles();
        var list = stackalloc nint[3];

        try
        {
            if (inheritable.Length > 0)
            {
                for (var i = 0; i < inheritable.Length; i++)
                {
                    list[i] = inheritable[i];
                }
                nuint size = 0;
                InitializeProcThreadAttributeList(0, 1, 0, ref size);
                attributes = (nint)NativeMemory.Alloc(size);
                if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size)
                    || !UpdateProcThreadAttribute(attributes, 0, ProcThreadAttributeHandleList, (nint)list, (nuint)(inheritable.Length * sizeof(nint)), 0, 0))
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not prepare the child's inherited handles");
                }
                startup.AttributeList = attributes;
                startup.StartupInfo.Flags = StartfUseStdHandles;
                startup.StartupInfo.StdInput = pipes.ChildInput;
                startup.StartupInfo.StdOutput = pipes.ChildOutput;
                startup.StartupInfo.StdError = pipes.ChildError;
                flags |= ExtendedStartupInfoPresent;
                inherit = true;
            }

            var line = (commandLine + '\0').ToCharArray();
            fixed (char* linePointer = line)
            fixed (char* environmentPointer = environmentBlock)
            {
                var lineAddress = (nint)linePointer;
                var environmentAddress = (nint)environmentPointer;
                // Last step before CreateProcess: the ends are inheritable for the CreateProcess call alone, under the BCL's lock.
                return WithInheritableEnds(CreateProcessLock(), inheritable, () =>
                {
                    if (!CreateProcess(null, (char*)lineAddress, 0, 0, inherit, flags, (char*)environmentAddress, workingDirectory, ref startup, out var info))
                    {
                        throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Could not start {commandLine}");
                    }
                    return info;
                });
            }
        }
        finally
        {
            if (attributes != 0)
            {
                DeleteProcThreadAttributeList(attributes);
                NativeMemory.Free((void*)attributes);
            }
        }
    }

    /// <summary>
    /// The anonymous pipes of the redirected streams, and stand-ins for the others. Every end is created
    /// non-inheritable; only the child's ends go in the handle list, and <see cref="CreateSuspended"/> makes just those
    /// inheritable right before CreateProcess, under the BCL's process-creation lock, and non-inheritable again right after.
    /// That closes the window against a concurrent Process.Start; native code that calls CreateProcess with inheritance outside
    /// the BCL can still inherit during the call, and so can anything when the lock field is missing on a later runtime.
    /// </summary>
    internal sealed class StdioPipes : IDisposable
    {
        private readonly List<nint> _childEnds = [];
        private nint _parentInput, _parentOutput, _parentError;

        public StdioPipes(ProcessStartInfo start)
        {
            if (!start.RedirectStandardInput && !start.RedirectStandardOutput && !start.RedirectStandardError)
            {
                return;
            }

            try
            {
                // A stream that is not redirected is the parent's own (duplicated, non-inheritable until the launch), or NUL when it has none.
                if (start.RedirectStandardInput)
                {
                    Pipe(out ChildInput, out _parentInput, childReads: true);
                }
                else
                {
                    ChildInput = Stand(StdInputHandle, read: true);
                }
                if (start.RedirectStandardOutput)
                {
                    Pipe(out ChildOutput, out _parentOutput, childReads: false);
                }
                else
                {
                    ChildOutput = Stand(StdOutputHandle, read: false);
                }
                if (start.RedirectStandardError)
                {
                    Pipe(out ChildError, out _parentError, childReads: false);
                }
                else
                {
                    ChildError = Stand(StdErrorHandle, read: false);
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public nint ChildInput;
        public nint ChildOutput;
        public nint ChildError;

        /// <summary>Whether the handle is inheritable now; false when it cannot be read.</summary>
        internal static bool IsInheritable(nint handle) => GetHandleInformation(handle, out var flags) && (flags & HandleFlagInherit) != 0;

        /// <summary>The parent's ends of the redirected streams (0 when not redirected), for a test to inspect.</summary>
        internal nint[] ParentHandles() => [.. new[] { _parentInput, _parentOutput, _parentError }.Where(h => h != 0)];

        public nint[] ChildHandles() => [.. _childEnds.Distinct()];

        private unsafe void Pipe(out nint child, out nint parent, bool childReads)
        {
            var security = new SecurityAttributes { Length = sizeof(SecurityAttributes), InheritHandle = 0 };
            if (!CreatePipe(out var read, out var write, ref security, 0))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not create a pipe for the child's standard stream");
            }
            child = childReads ? read : write;
            parent = childReads ? write : read;
            _childEnds.Add(child);
        }

        private unsafe nint Stand(int which, bool read)
        {
            var own = GetStdHandle(which);
            if (own != 0 && own != -1)
            {
                if (DuplicateHandle(GetCurrentProcess(), own, GetCurrentProcess(), out var copy, 0, false, DuplicateSameAccess))
                {
                    _childEnds.Add(copy);
                    return copy;
                }
            }

            var security = new SecurityAttributes { Length = sizeof(SecurityAttributes), InheritHandle = 0 };
            var nul = CreateFile("NUL", read ? GenericRead : GenericWrite, FileShareReadWrite, ref security, OpenExisting, 0, 0);
            if (nul == -1)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not open NUL for the child's standard stream");
            }
            _childEnds.Add(nul);
            return nul;
        }

        public void CloseChildEnds()
        {
            foreach (var handle in _childEnds)
            {
                CloseHandle(handle);
            }
            _childEnds.Clear();
        }

        public Stream? TakeInput() => Take(ref _parentInput, PipeDirection.Out);
        public Stream? TakeOutput() => Take(ref _parentOutput, PipeDirection.In);
        public Stream? TakeError() => Take(ref _parentError, PipeDirection.In);

        private static AnonymousPipeClientStream? Take(ref nint handle, PipeDirection direction)
        {
            if (handle == 0)
            {
                return null;
            }
            var stream = new AnonymousPipeClientStream(direction, new SafePipeHandle(handle, ownsHandle: true));
            handle = 0;
            return stream;
        }

        /// <summary>Closes whatever was not handed over (a start that failed).</summary>
        public void Dispose()
        {
            CloseChildEnds();
            foreach (var handle in new[] { _parentInput, _parentOutput, _parentError })
            {
                if (handle != 0)
                {
                    CloseHandle(handle);
                }
            }
            _parentInput = _parentOutput = _parentError = 0;
        }
    }

    private const uint MemoryPriorityLow = 2;
    private const int ProcessMemoryPriority = 0;
    private const int ProcessPowerThrottling = 4;
    private const uint ExecutionSpeed = 1;

    [StructLayout(LayoutKind.Sequential)]
    internal struct MemoryPriorityInformation
    {
        public uint MemoryPriority;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    /// <summary>The process's EcoQoS state (its execution-speed throttling), read back.</summary>
    internal static bool IsEcoQosOn(nint process) => ReadPowerThrottling(process) is { Control: var control, State: var state }
        && (control & ExecutionSpeed) != 0 && (state & ExecutionSpeed) != 0;

    /// <summary>The raw throttling masks, read back; null when the call fails.</summary>
    internal static (uint Control, uint State)? ReadPowerThrottling(nint process) =>
        ReadThrottling(process) is { } state ? (state.ControlMask, state.StateMask) : null;

    // The query takes the structure's Version as input; a zeroed one is refused as an invalid parameter.
    private static PowerThrottlingState? ReadThrottling(nint process)
    {
        var state = new PowerThrottlingState { Version = 1 };
        return GetProcessInformation(process, ProcessPowerThrottling, ref state, 12) ? state : null;
    }

    /// <summary>The process's memory priority, read back; null when the call fails.</summary>
    internal static uint? ReadMemoryPriority(nint process) =>
        GetProcessInformation(process, ProcessMemoryPriority, out MemoryPriorityInformation memory, sizeof(uint)) ? memory.MemoryPriority : null;

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public nint SecurityDescriptor;
        public int InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoNative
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
        public StartupInfoNative StartupInfo;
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
    private static unsafe partial bool CreateProcess(string? applicationName, char* commandLine, nint processAttributes, nint threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, char* environment, string? currentDirectory,
        ref StartupInfoEx startupInfo, out ProcessInformation processInformation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CancelIoEx(nint file, nint overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(nint process, uint exitCode);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    internal static partial nint CreateJobObject(nint attributes, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool AssignProcessToJobObject(nint job, nint process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial uint ResumeThread(nint thread);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetPriorityClass(nint process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetPriorityClass(nint process, uint priorityClass);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessInformation(nint process, int informationClass, ref MemoryPriorityInformation information, int size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessInformation(nint process, int informationClass, ref PowerThrottlingState information, int size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessInformation(nint process, int informationClass, out MemoryPriorityInformation information, int size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessInformation(nint process, int informationClass, ref PowerThrottlingState information, int size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreatePipe(out nint read, out nint write, ref SecurityAttributes attributes, int size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetHandleInformation(nint handle, uint mask, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetHandleInformation(nint handle, out uint flags);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetStdHandle(int which);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateHandle(nint sourceProcess, nint source, nint targetProcess, out nint target, uint access,
        [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateFile(string name, uint access, uint share, ref SecurityAttributes attributes, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateProcThreadAttribute(nint list, uint flags, nint attribute, nint value, nuint size, nint previous, nint returnSize);

    [LibraryImport("kernel32.dll")]
    private static partial void DeleteProcThreadAttributeList(nint list);
}

/// <summary>The job object a contained child lives in. Disposing closes the handle, which kills the tree while kill-on-close stands.</summary>
[SupportedOSPlatform("windows")]
internal sealed partial class WindowsJob : IDisposable
{
    private const uint LimitProcessMemory = 0x00000100;
    private const uint LimitJobMemory = 0x00000200;
    private const uint LimitPriorityClass = 0x00000020;
    private const uint LimitKillOnJobClose = 0x00002000;
    private const int ExtendedLimitInformation = 9;
    private const int CpuRateControlInformation = 15;
    private const int BasicAndIoAccountingInformation = 8;
    private const uint CpuRateEnable = 1;
    private const uint CpuRateWeightBased = 2;
    private const uint CpuRateHardCap = 4;
    private const uint BelowNormal = 0x00004000;
    private const uint JobObjectTerminate = 0x0008;
    private const uint JobObjectQuery = 0x0004;
    private const int BasicProcessIdListInformation = 3;
    private const int ErrorMoreData = 234;

    private nint _handle;
    private ExtendedLimits _limits;

    private WindowsJob(nint handle) => _handle = handle;

    public nint Handle => _handle;

    /// <param name="name">A name other processes can open the job by (see <see cref="TryTerminateByName"/>), or null for an anonymous job.</param>
    public static WindowsJob? Create(out string? error, string? name = null)
    {
        var handle = WindowsContainmentOs.CreateJobObject(0, name);
        if (handle == 0)
        {
            error = $"CreateJobObjectW failed: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}";
            return null;
        }
        error = null;
        return new WindowsJob(handle);
    }

    public bool SetLimits(bool killOnClose, long? memoryBytes, uint? priorityClass, out string error)
    {
        var limits = new ExtendedLimits();
        if (killOnClose)
        {
            limits.Basic.LimitFlags |= LimitKillOnJobClose;
        }
        if (memoryBytes is { } bytes)
        {
            // A per-process ceiling as well as the job's, so a single allocation past it fails in the child itself.
            limits.Basic.LimitFlags |= LimitJobMemory | LimitProcessMemory;
            limits.JobMemoryLimit = (nuint)bytes;
            limits.ProcessMemoryLimit = (nuint)bytes;
        }
        if (priorityClass is { } wantedClass)
        {
            limits.Basic.LimitFlags |= LimitPriorityClass;
            limits.Basic.PriorityClass = wantedClass;
        }
        return Set(limits, out error);
    }

    private bool Set(ExtendedLimits limits, out string error)
    {
        if (!SetInformationJobObject(_handle, ExtendedLimitInformation, ref limits, Marshal.SizeOf<ExtendedLimits>()))
        {
            error = $"SetInformationJobObject(extended limits) failed: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}";
            return false;
        }
        _limits = limits;
        error = "";
        return true;
    }

    /// <param name="hardCap">A hard cap of <paramref name="value"/> hundredths of a percent, or a weight of 1 to 9.</param>
    public bool SetCpuRate(bool hardCap, uint value, out string error)
    {
        var rate = hardCap
            ? new CpuRate { ControlFlags = CpuRateEnable | CpuRateHardCap, Value = Math.Clamp(value, 1, 10000) }
            : new CpuRate { ControlFlags = CpuRateEnable | CpuRateWeightBased, Value = value };
        if (!SetInformationJobObject(_handle, CpuRateControlInformation, ref rate, Marshal.SizeOf<CpuRate>()))
        {
            error = $"SetInformationJobObject(CPU rate control) failed: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}";
            return false;
        }
        error = "";
        return true;
    }

    /// <summary>Clears kill-on-close and keeps every other limit.</summary>
    public bool ClearKillOnClose(out string error)
    {
        error = "";
        if (_handle == 0)
        {
            return true;
        }
        var limits = _limits;
        limits.Basic.LimitFlags &= ~LimitKillOnJobClose;
        return Set(limits, out error);
    }

    /// <summary>The limit flags and memory ceilings, read back from the job.</summary>
    public (uint Flags, ulong JobMemory, ulong ProcessMemory, uint PriorityClass) QueryLimits()
    {
        QueryInformationJobObject(_handle, ExtendedLimitInformation, out ExtendedLimits limits, Marshal.SizeOf<ExtendedLimits>(), out _);
        return (limits.Basic.LimitFlags, limits.JobMemoryLimit, limits.ProcessMemoryLimit, limits.Basic.PriorityClass);
    }

    /// <summary>Ends every process in the job that <paramref name="name"/> names, from any process; false when there is no such job or it refuses.</summary>
    public static bool TryTerminateByName(string name)
    {
        var handle = OpenJobObject(JobObjectTerminate, false, name);
        if (handle == 0)
        {
            return false;
        }
        try
        {
            return TerminateJobObject(handle, 1);
        }
        finally
        {
            WindowsContainmentOs.CloseHandle(handle);
        }
    }

    /// <summary>
    /// Reads the CPU time and the process ids of the job that <paramref name="name"/> names, from any process, on one handle.
    /// The id buffer grows on ERROR_MORE_DATA, a few times at most (the list can grow between two calls).
    /// </summary>
    public static unsafe DetachedGroupFacts ReadMembers(string name)
    {
        var handle = OpenJobObject(JobObjectQuery, false, name);
        if (handle == 0)
        {
            return new DetachedGroupFacts { OpenError = new Win32Exception(Marshal.GetLastPInvokeError()).Message };
        }
        try
        {
            // The accounting counts every process that was ever in the job, ended ones included, in 100 ns units.
            TimeSpan? cpuTime = null;
            string? cpuTimeError = null;
            if (QueryInformationJobObject(handle, BasicAndIoAccountingInformation, out BasicAndIoAccounting accounting, Marshal.SizeOf<BasicAndIoAccounting>(), out _))
            {
                cpuTime = TimeSpan.FromTicks(accounting.TotalUserTime + accounting.TotalKernelTime);
            }
            else
            {
                cpuTimeError = new Win32Exception(Marshal.GetLastPInvokeError()).Message;
            }

            var buffer = new byte[DetachedPlanning.ProcessIdListOffset + nint.Size * 64];
            string? error = null;
            for (var attempt = 0; attempt < 4; attempt++)
            {
                bool ok;
                int code = 0;
                fixed (byte* pointer = buffer)
                {
                    ok = QueryInformationJobObject(handle, BasicProcessIdListInformation, pointer, buffer.Length, out _);
                    if (!ok)
                    {
                        code = Marshal.GetLastPInvokeError();
                    }
                }
                if (ok && DetachedPlanning.IsCompleteIdList(buffer, nint.Size))
                {
                    return new DetachedGroupFacts
                    {
                        Opened = true,
                        Queried = true,
                        ProcessIds = DetachedPlanning.DecodeProcessIds(buffer, nint.Size),
                        CpuTime = cpuTime,
                        CpuTimeError = cpuTimeError,
                    };
                }
                if (ok)
                {
                    // A success that lists fewer ids than the job holds is partial, not the answer: grow and ask again.
                    error = "the job object's process list came back shorter than the job holds";
                }
                else
                {
                    error = new Win32Exception(code).Message;
                    if (code != ErrorMoreData)
                    {
                        break;
                    }
                }
                var assigned = DetachedPlanning.AssignedProcessCount(buffer);
                buffer = new byte[DetachedPlanning.ProcessIdListOffset + nint.Size * (assigned + 16)];
            }
            return new DetachedGroupFacts { Opened = true, QueryError = error, CpuTime = cpuTime, CpuTimeError = cpuTimeError };
        }
        finally
        {
            WindowsContainmentOs.CloseHandle(handle);
        }
    }

    /// <summary>Puts a process (and so what it starts later) in this job; false with the Win32 error when it cannot (it may already be in a job that forbids nesting).</summary>
    public bool Assign(nint process, out string error)
    {
        if (!WindowsContainmentOs.AssignProcessToJobObject(_handle, process))
        {
            error = $"AssignProcessToJobObject failed: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}";
            return false;
        }
        error = "";
        return true;
    }

    /// <summary>The job's OtherTransferCount (bytes of every non-read, non-write I/O of its processes, which carries socket traffic), or null when it cannot be read.</summary>
    public long? QueryOtherTransferBytes()
    {
        var handle = _handle;
        if (handle == 0 || !QueryInformationJobObject(handle, BasicAndIoAccountingInformation, out BasicAndIoAccounting info, Marshal.SizeOf<BasicAndIoAccounting>(), out _))
        {
            return null;
        }
        return (long)info.Io.OtherTransferCount;
    }

    public bool KillsOnClose => (QueryLimits().Flags & LimitKillOnJobClose) != 0;

    /// <summary>The CPU rate control, read back: its flags (enable, weight, hard cap) and value.</summary>
    public (uint Flags, uint Value) QueryCpuRate()
    {
        QueryInformationJobObject(_handle, CpuRateControlInformation, out CpuRate rate, Marshal.SizeOf<CpuRate>(), out _);
        return (rate.ControlFlags, rate.Value);
    }

    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref _handle, 0);
        if (handle != 0)
        {
            WindowsContainmentOs.CloseHandle(handle);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    // JOBOBJECT_BASIC_ACCOUNTING_INFORMATION then IO_COUNTERS
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicAndIoAccounting
    {
        public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
        public IoCounters Io;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CpuRate
    {
        public uint ControlFlags;
        public uint Value;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "OpenJobObjectW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint OpenJobObject(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, string name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateJobObject(nint job, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(nint job, int informationClass, ref ExtendedLimits information, int size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(nint job, int informationClass, ref CpuRate information, int size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryInformationJobObject(nint job, int informationClass, out ExtendedLimits information, int size, out int returned);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryInformationJobObject(nint job, int informationClass, byte* information, int size, out int returned);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryInformationJobObject(nint job, int informationClass, out CpuRate information, int size, out int returned);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryInformationJobObject(nint job, int informationClass, out BasicAndIoAccounting information, int size, out int returned);
}
