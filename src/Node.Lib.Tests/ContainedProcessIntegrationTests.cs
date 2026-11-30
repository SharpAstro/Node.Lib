using System.Diagnostics;
using System.Runtime.Versioning;
using Node.Lib.Processes;
using Shouldly;
using Xunit;

namespace Node.Lib.Tests;

/// <summary>
/// ContainedProcess on a real system, with real short-lived children (Node.Lib.TestChild, which sleeps, never spins,
/// and ends by itself). Windows, Linux and macOS cases; each skips, naming the missing tool or OS, where it cannot run.
/// Limits are proved by reading them back (the job, the process, the scope's cgroup files), never by measuring a busy
/// child under load.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ContainedProcessIntegrationTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static string TestChild => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Node.Lib.TestChild.exe" : "Node.Lib.TestChild");

    private static ContainmentCapabilities UnixCapabilities() =>
        UnixProbe.Detect(new SystemUnixTools(), OperatingSystem.IsMacOS() ? ContainmentOsKind.MacOS : ContainmentOsKind.Linux, Environment.ProcessorCount);

    private static void NeedLinux()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("This case needs Linux (systemd scopes and setpriv).");
        }
    }

    private static void NeedLinuxTool(Func<ContainmentCapabilities, bool> has, string tool)
    {
        NeedLinux();
        if (!has(UnixCapabilities()))
        {
            Assert.Skip($"{tool} is not available here.");
        }
    }

    /// <summary>The child must die with its parent: a Windows job, Linux setpriv, or macOS's own kill on orderly exit.</summary>
    private static void NeedDiesWithParent()
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            return;
        }
        NeedLinuxTool(c => c.Setpriv, "setpriv with --pdeathsig (util-linux)");
    }

    /// <summary>The cgroup v2 directory of a process, once it is in its own scope (systemd-run moves itself in before it execs).</summary>
    private static async Task<string> ScopeDirectory(int pid)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < Deadline)
        {
            var line = File.ReadLines($"/proc/{pid}/cgroup").FirstOrDefault(l => l.StartsWith("0::", StringComparison.Ordinal));
            if (line is not null && line.EndsWith(".scope", StringComparison.Ordinal))
            {
                return "/sys/fs/cgroup" + line[3..];
            }
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        throw new TimeoutException($"Process {pid} never joined a scope");
    }

    private static string ReadCgroup(string directory, string file, string? whyMissing = null)
    {
        var path = Path.Combine(directory, file);
        if (!File.Exists(path))
        {
            Assert.Skip($"{path} does not exist: {whyMissing ?? $"the {file.Split('.')[0]} controller is not delegated to this user's scopes"}.");
        }
        return File.ReadAllText(path).Trim();
    }

    /// <summary>Starts a child that writes and exits, writes <paramref name="input"/> to its stdin first, and returns its stdout lines.</summary>
    private static async Task<string[]> OutputOf(ProcessStartInfo start, string? input = null)
    {
        start.RedirectStandardOutput = true;
        start.RedirectStandardInput = input is not null;
        using var contained = ContainedProcess.Start(start, new ProcessLimits());
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(Deadline);
            var output = new StreamReader(contained.StandardOutput!).ReadToEndAsync(timeout.Token);
            if (input is not null)
            {
                await contained.StandardInput!.WriteAsync(System.Text.Encoding.UTF8.GetBytes(input), timeout.Token);
                contained.StandardInput.Dispose(); // the end of input is what lets "cat" finish
            }
            var text = await output;
            (await ExitCodeOf(contained)).ShouldBe(0);
            return text.Split('\n').Select(l => l.TrimEnd('\r')).SkipLast(1).ToArray();
        }
        finally
        {
            // Only a child still running is killed: by id after it was awaited, the id may belong to another process.
            if (!contained.Process.HasExited)
            {
                KillQuietly(contained.Process);
            }
        }
    }

    private static void NeedWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("This case needs the Windows job object.");
        }
    }

    private static ProcessStartInfo Child(params string[] arguments)
    {
        var start = new ProcessStartInfo(TestChild) { CreateNoWindow = true };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        return start;
    }

    private static void NeedApplied(ContainedProcess contained, ContainedLimit limit)
    {
        var outcome = contained.Report.Of(limit);
        if (outcome is not { Status: LimitStatus.Applied })
        {
            Assert.Skip($"This system could not apply {limit}: {outcome}");
        }
    }

    private static bool IsGone(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private static async Task WaitUntilGone(int id)
    {
        var deadline = Stopwatch.StartNew();
        while (!IsGone(id))
        {
            if (deadline.Elapsed > Deadline)
            {
                throw new TimeoutException($"Process {id} was still running");
            }
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    private static async Task<int> ExitCodeOf(ContainedProcess contained)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(Deadline);
        await contained.Process.WaitForExitAsync(timeout.Token);
        return contained.Process.ExitCode;
    }

    /// <summary>Kills the child through its own handle, and only while it is still running: by id after it ended, the id may belong to another process.</summary>
    private static void KillQuietly(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone, or disposed by ContainedProcess.
        }
    }

    [Fact]
    public async Task TheChildDiesWithItsParent()
    {
        NeedDiesWithParent();
        var parentStart = new ProcessStartInfo(TestChild) { RedirectStandardOutput = true, CreateNoWindow = true };
        parentStart.ArgumentList.Add("parent");
        parentStart.ArgumentList.Add("60");

        using var parent = Process.Start(parentStart)!;
        Process? child = null;
        try
        {
            var line = await parent.StandardOutput.ReadLineAsync(TestContext.Current.CancellationToken);
            var childId = int.Parse(line!);
            try
            {
                child = Process.GetProcessById(childId); // our own handle keeps the id from being reused
            }
            catch (ArgumentException)
            {
                // The child is already gone (the parent died and the job closed first), which is what the test wants.
            }
            await parent.WaitForExitAsync(TestContext.Current.CancellationToken);

            // The child sleeps 60 s; it is gone far sooner because the parent's job handle closed.
            await WaitUntilGone(childId);
        }
        finally
        {
            if (!parent.HasExited)
            {
                parent.Kill(entireProcessTree: true);
            }
            if (child is not null)
            {
                KillQuietly(child);
                child.Dispose();
            }
        }
    }

    [Fact]
    public async Task TheMemoryCapStopsAnAllocationPastItAndLetsASmallOneThrough()
    {
        NeedWindows();
        var limits = new ProcessLimits { MemoryMaxBytes = 64L << 20 };
        using var small = ContainedProcess.Start(Child("alloc", "16"), limits);
        using var large = ContainedProcess.Start(Child("alloc", "256"), limits);
        try
        {
            NeedApplied(small, ContainedLimit.MemoryMax);

            (await ExitCodeOf(small)).ShouldBe(0, "16 MB fits under a 64 MB ceiling");
            (await ExitCodeOf(large)).ShouldNotBe(0, "256 MB does not fit under a 64 MB ceiling");
        }
        finally
        {
            KillQuietly(small.Process);
            KillQuietly(large.Process);
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void TheCpuCapAndEcoQosAreInForceOnTheJobAndTheProcess()
    {
        NeedWindows();
        using var contained = ContainedProcess.Start(Child("sleep", "20"), new ProcessLimits { CpuCapPercent = 25, Background = true, EfficiencyCores = true });
        try
        {
            NeedApplied(contained, ContainedLimit.CpuCap);
            var job = contained.Group.ShouldBeOfType<WindowsJob>();

            var (flags, value) = job.QueryCpuRate();
            (flags & 1).ShouldBe(1u, "rate control enabled");
            (flags & 4).ShouldBe(4u, "a hard cap");
            value.ShouldBe(2500u, "25 percent, in hundredths of a percent");
            job.KillsOnClose.ShouldBeTrue();
            job.QueryLimits().PriorityClass.ShouldBe(0x4000u, "below normal");

            contained.Process.PriorityClass.ShouldBe(ProcessPriorityClass.BelowNormal);
            var handle = contained.Process.SafeHandle.DangerousGetHandle();
            WindowsContainmentOs.ReadMemoryPriority(handle).ShouldBe(2u, "low memory priority");
            if (contained.Report.Of(ContainedLimit.EfficiencyCores) is { Status: LimitStatus.Applied })
            {
                WindowsContainmentOs.IsEcoQosOn(handle).ShouldBeTrue($"masks read back: {WindowsContainmentOs.ReadPowerThrottling(handle)}");
            }
            contained.Report.Of(ContainedLimit.Background)!.Status.ShouldBe(LimitStatus.Applied);
        }
        finally
        {
            KillQuietly(contained.Process);
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void AMemoryCeilingAndAWeightAreReadBackFromTheJob()
    {
        NeedWindows();
        using var contained = ContainedProcess.Start(Child("sleep", "20"), new ProcessLimits { CpuWeight = 5000, MemoryMaxBytes = 128L << 20 });
        try
        {
            NeedApplied(contained, ContainedLimit.MemoryMax);
            var job = contained.Group.ShouldBeOfType<WindowsJob>();

            var (flags, value) = job.QueryCpuRate();
            (flags & 2).ShouldBe(2u, "weight based");
            value.ShouldBe(5u, "5000 of 10000 on the job's 1 to 9 scale");
            job.QueryLimits().JobMemory.ShouldBe(128UL << 20);
        }
        finally
        {
            KillQuietly(contained.Process);
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task ReleaseClearsKillOnCloseAndKeepsTheOtherLimits()
    {
        NeedWindows();
        var contained = ContainedProcess.Start(Child("sleep", "20"), new ProcessLimits { MemoryMaxBytes = 128L << 20 });
        using var own = Process.GetProcessById(contained.Process.Id); // survives contained.Dispose and holds the id
        try
        {
            var job = contained.Group.ShouldBeOfType<WindowsJob>();
            job.KillsOnClose.ShouldBeTrue();

            contained.Release();
            job.KillsOnClose.ShouldBeFalse();
            job.QueryLimits().JobMemory.ShouldBe(128UL << 20);

            contained.Dispose();
            await Task.Delay(300, TestContext.Current.CancellationToken);
            own.HasExited.ShouldBeFalse("a released child outlives the closed job handle");
        }
        finally
        {
            KillQuietly(own);
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void ARunningProcessIsContainedWithAnEscapeWindowReported()
    {
        NeedWindows();
        using var running = Process.Start(Child("sleep", "20"))!;
        using var own = Process.GetProcessById(running.Id); // ContainedProcess disposes the process it was given
        try
        {
            using var contained = ContainedProcess.Contain(running, new ProcessLimits { MemoryMaxBytes = 128L << 20, Background = true });

            contained.Report.HasEscapeWindow.ShouldBeTrue();
            contained.Report.Of(ContainedLimit.MemoryMax)!.Status.ShouldBe(LimitStatus.Applied);
            contained.Group.ShouldBeOfType<WindowsJob>().QueryLimits().JobMemory.ShouldBe(128UL << 20);
        }
        finally
        {
            KillQuietly(own);
        }
    }

    [Fact]
    public async Task RedirectedOutputComesBackAsAStream()
    {
        NeedWindows();
        // The test child's "parent" mode writes one line (its contained child's pid) and exits.
        var start = Child("parent", "5");
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.RedirectStandardInput = true;
        using var contained = ContainedProcess.Start(start, new ProcessLimits { DiesWithParent = false });
        Process? grandchild = null;
        try
        {
            contained.StandardInput.ShouldNotBeNull();
            contained.StandardOutput.ShouldNotBeNull();
            contained.StandardError.ShouldNotBeNull();
            using var reader = new StreamReader(contained.StandardOutput);
            var line = await reader.ReadLineAsync(TestContext.Current.CancellationToken);
            var grandchildId = int.Parse(line!);
            grandchildId.ShouldBeGreaterThan(0);
            try
            {
                grandchild = Process.GetProcessById(grandchildId); // may already be gone
            }
            catch (ArgumentException)
            {
            }
            (await ExitCodeOf(contained)).ShouldBe(0);
        }
        finally
        {
            KillQuietly(contained.Process);
            if (grandchild is not null)
            {
                KillQuietly(grandchild);
                grandchild.Dispose();
            }
        }
    }

    [Fact]
    public async Task WorkingDirectoryEnvironmentArgumentsAndStdinReachTheChild()
    {
        // Every OS: on Windows these go through CreateProcessW by hand (command line, environment block, pipes), the
        // part most likely to drop one; on Linux through the wrapper's ProcessStartInfo.
        var directory = Directory.CreateTempSubdirectory("nodelib-contained-").FullName;
        const string Removed = "NODELIB_CONTAINED_TEST_REMOVED";
        Environment.SetEnvironmentVariable(Removed, "inherited");
        try
        {
            var cwd = Child("cwd");
            cwd.WorkingDirectory = directory;
            var reported = (await OutputOf(cwd)).ShouldHaveSingleItem();
            // The temp folder's own name is random, so it proves the directory; the prefix may differ (macOS's /private/var for /var).
            reported.TrimEnd(Path.DirectorySeparatorChar).ShouldEndWith(Path.GetFileName(directory), Case.Insensitive);

            var added = Child("env", "NODELIB_CONTAINED_TEST_ADDED");
            added.Environment["NODELIB_CONTAINED_TEST_ADDED"] = "a value with spaces";
            (await OutputOf(added)).ShouldBe(["a value with spaces"]);

            var inherited = Child("env", Removed);
            (await OutputOf(inherited)).ShouldBe(["inherited"], "the parent's variable is inherited when nothing removes it");
            var removed = Child("env", Removed);
            removed.Environment.Remove(Removed);
            (await OutputOf(removed)).ShouldBe(["<unset>"]);

            string[] arguments = ["has space", "a \"quoted\" word", "trailing backslash\\", "back\\\\slashes \\\"and quote", ""];
            (await OutputOf(Child(["echo", .. arguments]))).ShouldBe(arguments);

            (await OutputOf(Child("cat"), "a line through stdin\nand a second\n")).ShouldBe(["a line through stdin", "and a second"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(Removed, null);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void FieldsTheWindowsRouteDoesNotHonourAreRefusedByName()
    {
        NeedWindows();
        var shell = Child("sleep", "1");
        shell.UseShellExecute = true;
        Should.Throw<ArgumentException>(() => ContainedProcess.Start(shell, new ProcessLimits())).Message.ShouldContain("UseShellExecute");

        var user = Child("sleep", "1");
        user.UserName = "someone";
        Should.Throw<ArgumentException>(() => ContainedProcess.Start(user, new ProcessLimits())).Message.ShouldContain("UserName");

        var verb = Child("sleep", "1");
        verb.Verb = "runas";
        Should.Throw<ArgumentException>(() => ContainedProcess.Start(verb, new ProcessLimits())).Message.ShouldContain("Verb");
    }

    [Fact]
    public async Task OnLinuxTheMemoryCeilingAndCpuLimitsAreReadBackFromTheScopesCgroup()
    {
        NeedLinuxTool(c => c.SystemdRun, "systemd-run --user --scope (a user manager with a reachable bus)");
        using var contained = ContainedProcess.Start(Child("sleep", "20"), new ProcessLimits { MemoryMaxBytes = 128L << 20, CpuCapPercent = 25, CpuWeight = 200, DiesWithParent = false });
        try
        {
            NeedApplied(contained, ContainedLimit.MemoryMax);
            var directory = await ScopeDirectory(contained.Process.Id);

            ReadCgroup(directory, "memory.max").ShouldBe((128L << 20).ToString());
            ReadCgroup(directory, "cpu.weight").ShouldBe("200");
            var cpuMax = ReadCgroup(directory, "cpu.max").Split(' ');
            // CPUQuota is a percent of one processor, the cap a percent of the machine: 25 percent of N processors.
            var expectedPercent = Math.Ceiling(25.0 * Environment.ProcessorCount);
            (long.Parse(cpuMax[0]) * 100.0 / long.Parse(cpuMax[1])).ShouldBe(expectedPercent, 1.0);
            // Last: a kernel with swap accounting off has memory.max and no memory.swap.max, and only this check skips.
            ReadCgroup(directory, "memory.swap.max", "swap accounting is off in this kernel").ShouldBe("0", "MemoryMax alone is reclaimed into swap, not a ceiling");
        }
        finally
        {
            KillQuietly(contained.Process);
        }
    }

    [Fact]
    public async Task OnLinuxTheMemoryCeilingThroughAScopeStopsAnAllocationPastIt()
    {
        NeedLinuxTool(c => c.SystemdRun, "systemd-run --user --scope (a user manager with a reachable bus)");
        var limits = new ProcessLimits { MemoryMaxBytes = 64L << 20, DiesWithParent = false };
        using var probe = ContainedProcess.Start(Child("sleep", "20"), limits);
        try
        {
            ReadCgroup(await ScopeDirectory(probe.Process.Id), "memory.max").ShouldBe((64L << 20).ToString());
        }
        finally
        {
            KillQuietly(probe.Process);
        }

        using var small = ContainedProcess.Start(Child("alloc", "16"), limits);
        using var large = ContainedProcess.Start(Child("alloc", "256"), limits);
        try
        {
            (await ExitCodeOf(small)).ShouldBe(0, "16 MB fits under a 64 MB ceiling");
            (await ExitCodeOf(large)).ShouldNotBe(0, "256 MB does not fit under a 64 MB ceiling (the cgroup OOM kill)");
        }
        finally
        {
            KillQuietly(small.Process);
            KillQuietly(large.Process);
        }
    }

    [Fact]
    public async Task OnLinuxBackgroundIsNiceTenAndIdleIoAndReleaseSaysPdeathsigStays()
    {
        NeedLinuxTool(c => c.Setpriv && c.Nice, "setpriv and nice");
        using var contained = ContainedProcess.Start(Child("sleep", "20"), new ProcessLimits { Background = true, EfficiencyCores = true });
        try
        {
            // Process.Start returns once setpriv has exec'd; nice and ionice exec a moment later, so wait (with a deadline) for them.
            var wait = Stopwatch.StartNew();
            while (wait.Elapsed < Deadline && ReadPriority(contained.Process) != ProcessPriorityClass.BelowNormal)
            {
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }
            ReadPriority(contained.Process).ShouldBe(ProcessPriorityClass.BelowNormal, "nice 10");
            contained.Report.Of(ContainedLimit.Background)!.Status.ShouldBe(LimitStatus.Applied);
            contained.Report.Of(ContainedLimit.EfficiencyCores)!.Status.ShouldBe(LimitStatus.NotAvailable);
            contained.Report.Of(ContainedLimit.EfficiencyCores)!.Reason.ShouldNotBeNullOrWhiteSpace();

            if (UnixCapabilities().Ionice)
            {
                var pid = contained.Process.Id.ToString();
                while (wait.Elapsed < Deadline && !new SystemUnixTools().Run("ionice", "-p", pid).Output.Contains("idle", StringComparison.Ordinal))
                {
                    await Task.Delay(50, TestContext.Current.CancellationToken);
                }
                new SystemUnixTools().Run("ionice", "-p", pid).Output.ShouldContain("idle");
            }

            contained.Release().Status.ShouldBe(LimitStatus.NotApplied);
        }
        finally
        {
            KillQuietly(contained.Process);
        }
    }

    private static ProcessPriorityClass ReadPriority(Process process)
    {
        process.Refresh();
        return process.PriorityClass;
    }

    [Fact]
    public void OnLinuxWithoutSystemdTheCapsAreSaidNotAvailable()
    {
        NeedLinux();
        if (UnixCapabilities().SystemdRun)
        {
            Assert.Skip("systemd-run --user works here, so the no-systemd fallback cannot be seen on this machine (it is tested through the fake).");
        }
        using var contained = ContainedProcess.Start(Child("sleep", "20"), new ProcessLimits { MemoryMaxBytes = 128L << 20, DiesWithParent = false });
        try
        {
            contained.Report.Of(ContainedLimit.MemoryMax)!.Status.ShouldBe(LimitStatus.NotAvailable);
            contained.Report.Of(ContainedLimit.MemoryMax)!.Reason!.ShouldContain("systemd-run");
        }
        finally
        {
            KillQuietly(contained.Process);
        }
    }

    [Fact]
    public void OnMacBackgroundGoesThroughTaskpolicyAndTheCapsAreNotAvailable()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Skip("This case needs macOS (taskpolicy).");
        }
        if (!UnixCapabilities().Taskpolicy)
        {
            Assert.Skip("/usr/sbin/taskpolicy is not available here.");
        }
        using var contained = ContainedProcess.Start(Child("sleep", "20"), new ProcessLimits { Background = true, MemoryMaxBytes = 128L << 20 });
        try
        {
            contained.Report.Of(ContainedLimit.Background)!.Status.ShouldBe(LimitStatus.Applied);
            contained.Report.Of(ContainedLimit.MemoryMax)!.Status.ShouldBe(LimitStatus.NotAvailable);
            contained.Report.Of(ContainedLimit.DiesWithParent)!.Reason!.ShouldContain("crashes");
            contained.Process.HasExited.ShouldBeFalse();
            contained.Release().Status.ShouldBe(LimitStatus.Applied);
        }
        finally
        {
            KillQuietly(contained.Process);
        }
    }

    [Fact]
    public async Task StandardErrorEndsAfterTheChildExitsEvenWhenAnotherProcessHoldsTheWriteEnd()
    {
        NeedWindows();
        // "hold" starts a plain grandchild that inherits the child's stdio (so holds the stderr write end for its 20 s life),
        // then sleeps. Killing the child leaves the grandchild holding the pipe: without the grace, ReadToEnd waits 20 s.
        var start = Child("hold", "20");
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using var contained = ContainedProcess.Start(start, new ProcessLimits { DiesWithParent = false });
        Process? holder = null;
        try
        {
            using var output = new StreamReader(contained.StandardOutput!);
            var holderId = int.Parse((await output.ReadLineAsync(TestContext.Current.CancellationToken))!);
            holder = Process.GetProcessById(holderId);
            contained.Process.Kill();

            using var error = new StreamReader(contained.StandardError!);
            var read = error.ReadToEndAsync(TestContext.Current.CancellationToken);
            (await read.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken)).ShouldBe("", "the read must end a grace period after the child exits, far below the holder's 20 s life");
            holder.HasExited.ShouldBeFalse("the holder was still holding the write end when the read ended");
        }
        finally
        {
            if (holder is not null)
            {
                KillQuietly(holder);
                holder.Dispose();
            }
            KillQuietly(contained.Process);
        }
    }

    [Fact]
    public async Task StandardErrorReadToEndEndsAfterTheChildExitsEvenWhenAnotherProcessHoldsTheWriteEnd()
    {
        NeedWindows();
        // "hold" starts a plain grandchild that inherits the child's stdio (so holds the stderr write end for its 20 s life),
        // then sleeps. Killing the child leaves the grandchild holding the pipe: without the grace, ReadToEnd waits 20 s.
        var start = Child("hold", "20");
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using var contained = ContainedProcess.Start(start, new ProcessLimits { DiesWithParent = false });
        Process? holder = null;
        try
        {
            using var output = new StreamReader(contained.StandardOutput!);
            var holderId = int.Parse((await output.ReadLineAsync(TestContext.Current.CancellationToken))!);
            holder = Process.GetProcessById(holderId);
            contained.Process.Kill();

            using var error = new StreamReader(contained.StandardError!);
            var read = Task.Run(() => error.ReadToEnd(), TestContext.Current.CancellationToken);
            (await read.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken)).ShouldBe("", "the synchronous read must end a grace period after the child exits, far below the holder's 20 s life");
            holder.HasExited.ShouldBeFalse("the holder was still holding the write end when the read ended");
        }
        finally
        {
            if (holder is not null)
            {
                KillQuietly(holder);
                holder.Dispose();
            }
            KillQuietly(contained.Process);
        }
    }

    [Fact]
    public async Task ConcurrentStartsLeaveNoStdioEndOfTheContainedChildInAPlainProcess()
    {
        NeedWindows();
        // A contained start races a plain Process.Start in this process. Were the contained child's stdio ends inheritable
        // while the plain start runs, the sleeper would hold the stderr write end and the read would end only by NOD6's 2 s
        // grace. With the ends inheritable only inside the BCL's creation lock, the child's exit is a real EOF, far below it.
        var limit = StreamEndDecision.DefaultGrace / 2;
        for (var round = 0; round < 10; round++)
        {
            using var barrier = new Barrier(2);
            var contained = Task.Run(() =>
            {
                barrier.SignalAndWait(Deadline);
                var start = Child("echo", "x");
                start.RedirectStandardOutput = true;
                start.RedirectStandardError = true;
                return ContainedProcess.Start(start, new ProcessLimits { DiesWithParent = false });
            }, TestContext.Current.CancellationToken);
            var plain = Task.Run(() =>
            {
                barrier.SignalAndWait(Deadline);
                return Process.Start(Child("sleep", "20"))!;
            }, TestContext.Current.CancellationToken);

            try
            {
                await Task.WhenAll(contained, plain).WaitAsync(Deadline, TestContext.Current.CancellationToken);
                var child = await contained;
                var sleeper = await plain;

                using var error = new StreamReader(child.StandardError!);
                using var output = new StreamReader(child.StandardOutput!);
                var outputRead = output.ReadToEndAsync(TestContext.Current.CancellationToken);
                var read = error.ReadToEndAsync(TestContext.Current.CancellationToken);
                // The clock starts at the child's exit, so the limit measures the EOF, not the child's start-up and run time.
                var exited = await Task.Run(() => child.Process.WaitForExit(Deadline), TestContext.Current.CancellationToken);
                exited.ShouldBeTrue($"round {round}: the contained child never exited");
                var clock = Stopwatch.StartNew();
                var finished = await Task.WhenAny(read, Task.Delay(Deadline, TestContext.Current.CancellationToken));
                finished.ShouldBe(read, $"round {round}: the read never ended");
                clock.Elapsed.ShouldBeLessThan(limit, $"round {round}: stderr ended only after the grace, so the sleeper held a write end");
                (await read).ShouldBe("");
                (await outputRead).Trim().ShouldBe("x");
                sleeper.HasExited.ShouldBeFalse($"round {round}: the sleeper must still be running when the read ends");
            }
            finally
            {
                // Each start may have succeeded even when the other failed or the wait timed out.
                if (plain.IsCompletedSuccessfully)
                {
                    using var sleeper = await plain;
                    KillQuietly(sleeper);
                }
                if (contained.IsCompletedSuccessfully)
                {
                    using var child = await contained;
                    KillQuietly(child.Process);
                }
            }
        }
    }
}
