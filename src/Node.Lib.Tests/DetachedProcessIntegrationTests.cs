using System.Diagnostics;
using System.Runtime.Versioning;
using Node.Lib.Processes;
using Shouldly;
using Xunit;

namespace Node.Lib.Tests;

/// <summary>
/// The detached options on a real system, with a real short-lived child (Node.Lib.TestChild sleeps, never spins, and ends by itself
/// within its seconds): a priority read back on the child and its grandchild, a group ended by name from a second process, and
/// the output file. Every wait has a deadline; every child and grandchild is ended in a finally, through handles taken early.
/// The Windows cases skip elsewhere and the Linux cases (setsid, nice, ionice, a systemd scope) skip off Linux, each saying why.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DetachedProcessIntegrationTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);
    private const string Seconds = "40";

    private static DetachedProcess Start(DetachedOptions options, params string[] arguments) =>
        DetachedProcess.Start(RealChild.TestChild, arguments, AppContext.BaseDirectory, new Dictionary<string, string?>(), options);

    private static string TempFile() => Path.Combine(Path.GetTempPath(), $"node-lib-detached-{Guid.NewGuid():N}.log");

    private static void NeedApplied(DetachedProcess process, DetachedHold hold)
    {
        var outcome = process.Report.Of(hold);
        if (outcome is not { Status: LimitStatus.Applied })
        {
            Assert.Skip($"This system could not apply {hold}: {outcome}");
        }
    }

    /// <summary>The file's text, read while the child still holds it open for writing.</summary>
    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>The child's pid and its child's, from the first two lines of the file, under a deadline.</summary>
    private static async Task<(int Child, int Grandchild)> ReadPids(string path)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(Deadline);
        while (true)
        {
            // On Unix the shell prelude creates the file after Start returns, so a missing file is not yet written.
            string text;
            try
            {
                text = ReadShared(path);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                text = string.Empty;
            }
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (lines.Length >= 2 && int.TryParse(lines[0], out var child) && int.TryParse(lines[1], out var grandchild))
            {
                return (child, grandchild);
            }
            await Task.Delay(50, limit.Token);
        }
    }

    /// <summary>
    /// Waits under a deadline until the process's cgroup names the group's scope: a kill sent while systemd-run is still
    /// making the unit can succeed and signal nothing.
    /// </summary>
    private static async Task WaitUntilInScope(int pid, string group)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(Deadline);
        var unit = DetachedUnixPlanner.ScopeUnit(group) + ".scope";
        while (true)
        {
            try
            {
                if (File.ReadAllText($"/proc/{pid}/cgroup").Contains(unit, StringComparison.Ordinal))
                {
                    return;
                }
            }
            catch (IOException)
            {
            }
            await Task.Delay(50, limit.Token);
        }
    }

    /// <summary>Waits under a deadline until the process shows some CPU time of its own.</summary>
    private static async Task WaitForCpuTime(Process process)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(Deadline);
        while (process.TotalProcessorTime == TimeSpan.Zero)
        {
            await Task.Delay(50, limit.Token);
            process.Refresh();
        }
    }

    private static async Task WaitForExit(Process process)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(Deadline);
        await process.WaitForExitAsync(limit.Token);
    }

    [Theory]
    [InlineData(DetachedPriority.Idle, ProcessPriorityClass.Idle)]
    [InlineData(DetachedPriority.BelowNormal, ProcessPriorityClass.BelowNormal)]
    [SupportedOSPlatform("windows")]
    public async Task APriorityReadsBackOnTheChildAndOnItsChild(DetachedPriority priority, ProcessPriorityClass expected)
    {
        RealChild.NeedWindows();
        var file = TempFile();
        Process? grandchild = null;
        using var detached = Start(new DetachedOptions { Priority = priority, OutputPath = file }, "spawn", Seconds);
        var child = detached.Process.ShouldNotBeNull();
        try
        {
            NeedApplied(detached, DetachedHold.Priority);
            NeedApplied(detached, DetachedHold.Output);

            var (childId, grandchildId) = await ReadPids(file);
            childId.ShouldBe(detached.Id);
            grandchild = Process.GetProcessById(grandchildId);
            _ = grandchild.SafeHandle;

            child.Refresh();
            child.PriorityClass.ShouldBe(expected);
            grandchild.PriorityClass.ShouldBe(expected);
        }
        finally
        {
            RealChild.KillQuietly(child);
            if (grandchild is not null)
            {
                RealChild.KillQuietly(grandchild);
                grandchild.Dispose();
            }
            File.Delete(file);
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task AGroupEndedByNameFromASecondProcessTakesTheGrandchildWithIt()
    {
        RealChild.NeedWindows();
        var file = TempFile();
        var group = $"node-lib-test-{Guid.NewGuid():N}";
        Process? grandchild = null;
        using var detached = Start(new DetachedOptions { GroupName = group, OutputPath = file }, "spawn", Seconds);
        var child = detached.Process.ShouldNotBeNull();
        try
        {
            NeedApplied(detached, DetachedHold.Group);
            NeedApplied(detached, DetachedHold.Output);

            var (_, grandchildId) = await ReadPids(file);
            grandchild = Process.GetProcessById(grandchildId);
            _ = grandchild.SafeHandle;
            child.HasExited.ShouldBeFalse();
            grandchild.HasExited.ShouldBeFalse();

            using var ender = Process.Start(RealChild.Child("end-group", group))!;
            await WaitForExit(ender);
            ender.ExitCode.ShouldBe(0, "end-group reports the group ended");

            await WaitForExit(child);
            await WaitForExit(grandchild);
            child.HasExited.ShouldBeTrue();
            grandchild.HasExited.ShouldBeTrue();
        }
        finally
        {
            DetachedProcess.TryEndGroup(group);
            RealChild.KillQuietly(child);
            if (grandchild is not null)
            {
                RealChild.KillQuietly(grandchild);
                grandchild.Dispose();
            }
            File.Delete(file);
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task ASecondStartUnderANameInUseJoinsTheGroup()
    {
        RealChild.NeedWindows();
        var group = $"node-lib-test-{Guid.NewGuid():N}";
        using var first = Start(new DetachedOptions { GroupName = group }, "sleep", Seconds);
        using var second = Start(new DetachedOptions { GroupName = group }, "sleep", Seconds);
        var one = first.Process.ShouldNotBeNull();
        var other = second.Process.ShouldNotBeNull();
        try
        {
            NeedApplied(first, DetachedHold.Group);
            second.Report.Of(DetachedHold.Group).ShouldNotBeNull().Status.ShouldBe(LimitStatus.Applied, second.Report.ToString());

            var members = DetachedProcess.ReadGroup(group).ProcessIds;
            members.ShouldContain(first.Id);
            members.ShouldContain(second.Id);

            DetachedProcess.TryEndGroup(group).ShouldBeTrue();
            await WaitForExit(one);
            await WaitForExit(other);
        }
        finally
        {
            RealChild.KillQuietly(one);
            RealChild.KillQuietly(other);
        }
    }

    /// <summary>Runs the test child and returns its exit code and the lines it wrote, under a deadline.</summary>
    private static async Task<(int ExitCode, int[] Ids)> RunReadGroup(string group, int? processId = null)
    {
        var start = processId is { } pid ? RealChild.Child("read-group", group, pid.ToString()) : RealChild.Child("read-group", group);
        start.RedirectStandardOutput = true;
        start.UseShellExecute = false;
        using var reader = Process.Start(start)!;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            limit.CancelAfter(Deadline);
            var text = await reader.StandardOutput.ReadToEndAsync(limit.Token);
            await reader.WaitForExitAsync(limit.Token);
            var ids = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToArray();
            return (reader.ExitCode, ids);
        }
        finally
        {
            RealChild.KillQuietly(reader);
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task AGroupReadFromASecondProcessHoldsTheChildAndTheGrandchild()
    {
        RealChild.NeedWindows();
        var file = TempFile();
        var group = $"node-lib-test-{Guid.NewGuid():N}";
        Process? grandchild = null;
        using var detached = Start(new DetachedOptions { GroupName = group, OutputPath = file }, "spawn", Seconds);
        var child = detached.Process.ShouldNotBeNull();
        try
        {
            NeedApplied(detached, DetachedHold.Group);
            NeedApplied(detached, DetachedHold.Output);

            var (childId, grandchildId) = await ReadPids(file);
            grandchild = Process.GetProcessById(grandchildId);
            _ = grandchild.SafeHandle;

            var (exit, ids) = await RunReadGroup(group);
            exit.ShouldBe(0, "read-group reports the group found");
            ids.ShouldContain(childId);
            ids.ShouldContain(grandchildId);

            var here = DetachedProcess.ReadGroup(group);
            here.Found.ShouldBeTrue(here.ToString());
            here.Contains(childId).ShouldBeTrue();
            here.Contains(grandchildId).ShouldBeTrue();
            here.Contains(Environment.ProcessId).ShouldBeFalse();
        }
        finally
        {
            DetachedProcess.TryEndGroup(group);
            RealChild.KillQuietly(child);
            if (grandchild is not null)
            {
                RealChild.KillQuietly(grandchild);
                grandchild.Dispose();
            }
            File.Delete(file);
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task AGroupsCpuTimeKeepsWhatAnEndedProcessUsed()
    {
        RealChild.NeedWindows();
        var file = TempFile();
        var group = $"node-lib-test-{Guid.NewGuid():N}";
        Process? grandchild = null;
        using var detached = Start(new DetachedOptions { GroupName = group, OutputPath = file }, "spawn", Seconds);
        var child = detached.Process.ShouldNotBeNull();
        try
        {
            NeedApplied(detached, DetachedHold.Group);
            NeedApplied(detached, DetachedHold.Output);

            var (_, grandchildId) = await ReadPids(file);
            grandchild = Process.GetProcessById(grandchildId);
            _ = grandchild.SafeHandle;
            // A new process can show no CPU time until its first timer tick. Reading before that, the live members' sum
            // alone would pass the check after the kill.
            await WaitForCpuTime(grandchild);

            var both = DetachedProcess.ReadGroup(group);
            var used = both.CpuTime.ShouldNotBeNull(both.ToString());
            used.ShouldBeGreaterThan(TimeSpan.Zero);

            grandchild.Kill();
            await WaitForExit(grandchild);
            child.HasExited.ShouldBeFalse("the direct child holds the job's name");

            var one = DetachedProcess.ReadGroup(group);
            one.CpuTime.ShouldNotBeNull(one.ToString()).ShouldBeGreaterThanOrEqualTo(used);
        }
        finally
        {
            DetachedProcess.TryEndGroup(group);
            RealChild.KillQuietly(child);
            if (grandchild is not null)
            {
                RealChild.KillQuietly(grandchild);
                grandchild.Dispose();
            }
            File.Delete(file);
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task ALeafWhoseParentExitedIsStillAMemberOfTheGroup()
    {
        RealChild.NeedWindows();
        var file = TempFile();
        var group = $"node-lib-test-{Guid.NewGuid():N}";
        Process? leaf = null;
        using var detached = Start(new DetachedOptions { GroupName = group, OutputPath = file }, "orphan", Seconds);
        var child = detached.Process.ShouldNotBeNull();
        try
        {
            NeedApplied(detached, DetachedHold.Group);
            NeedApplied(detached, DetachedHold.Output);

            var (childId, leafId) = await ReadPids(file);
            leaf = Process.GetProcessById(leafId);
            _ = leaf.SafeHandle;
            leaf.HasExited.ShouldBeFalse();

            var members = DetachedProcess.ReadGroup(group);
            members.Found.ShouldBeTrue(members.ToString());
            members.Contains(childId).ShouldBeTrue();
            members.Contains(leafId).ShouldBeTrue("the leaf's parent exited, and it still counts");
        }
        finally
        {
            DetachedProcess.TryEndGroup(group);
            RealChild.KillQuietly(child);
            if (leaf is not null)
            {
                RealChild.KillQuietly(leaf);
                leaf.Dispose();
            }
            File.Delete(file);
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void AGroupThatDoesNotExistIsNotFoundAndSaysWhy()
    {
        RealChild.NeedWindows();
        var members = DetachedProcess.ReadGroup($"node-lib-test-{Guid.NewGuid():N}");
        members.Found.ShouldBeFalse();
        members.ProcessIds.ShouldBeEmpty();
        members.Reason.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void EndingAGroupThatDoesNotExistIsFalse()
    {
        RealChild.NeedWindows();
        DetachedProcess.TryEndGroup($"node-lib-test-{Guid.NewGuid():N}").ShouldBeFalse();
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task BothStdoutAndStderrReachTheFile()
    {
        RealChild.NeedWindows();
        var file = TempFile();
        using var detached = Start(new DetachedOptions { OutputPath = file }, "both", "to-stdout", "to-stderr");
        var child = detached.Process.ShouldNotBeNull();
        try
        {
            NeedApplied(detached, DetachedHold.Output);
            await WaitForExit(child);
            child.ExitCode.ShouldBe(0);

            var lines = ReadShared(file).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            lines.ShouldContain("to-stdout");
            lines.ShouldContain("to-stderr");
        }
        finally
        {
            RealChild.KillQuietly(child);
            File.Delete(file);
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task AChildThatEndsAtOnceStillHasAProcessWithAnExitCode()
    {
        RealChild.NeedWindows();
        var file = TempFile();
        using var detached = Start(new DetachedOptions { Priority = DetachedPriority.BelowNormal, OutputPath = file }, "echo", "x");
        var child = detached.Process.ShouldNotBeNull();
        try
        {
            await WaitForExit(child);
            child.ExitCode.ShouldBe(0);
            child.StartTime.ShouldBeLessThanOrEqualTo(DateTime.Now);
        }
        finally
        {
            RealChild.KillQuietly(child);
            File.Delete(file);
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void AnOutputThatCannotBeOpenedIsReportedNotApplied()
    {
        RealChild.NeedWindows();
        var missing = Path.Combine(Path.GetTempPath(), $"node-lib-missing-{Guid.NewGuid():N}", "out.log");
        using var detached = Start(new DetachedOptions { OutputPath = missing }, "echo", "x");
        try
        {
            detached.Report.Of(DetachedHold.Output)!.Status.ShouldBe(LimitStatus.NotApplied);
            detached.Report.Of(DetachedHold.Breakaway).ShouldNotBeNull();
        }
        finally
        {
            RealChild.KillQuietly(detached.Process!);
        }
    }

    // ---- Linux ----

    private static string Read(string tool, params string[] arguments)
    {
        var start = new ProcessStartInfo(tool) { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        using var process = Process.Start(start)!;
        var text = process.StandardOutput.ReadToEndAsync();
        process.WaitForExit(Deadline).ShouldBeTrue();
        return text.GetAwaiter().GetResult().Trim();
    }

    [Theory]
    [InlineData(DetachedPriority.Idle, 19)]
    [InlineData(DetachedPriority.BelowNormal, 10)]
    public async Task OnLinuxANiceReadsBackOnTheChildAndItsChildAndIdleHasTheIdleIoClass(DetachedPriority priority, int nice)
    {
        RealChild.NeedLinux();
        var file = TempFile();
        Process? grandchild = null;
        using var detached = Start(new DetachedOptions { Priority = priority, OutputPath = file }, "spawn", Seconds);
        var child = detached.Process.ShouldNotBeNull();
        try
        {
            NeedApplied(detached, DetachedHold.Priority);
            NeedApplied(detached, DetachedHold.Output);

            var (childId, grandchildId) = await ReadPids(file);
            childId.ShouldBe(detached.Id, "every wrapper execs in place, so the started pid is the command's");
            grandchild = Process.GetProcessById(grandchildId);

            var tools = new SystemUnixTools();
            UnixContainmentOs.ReadNice(tools, childId).ShouldBe(nice);
            UnixContainmentOs.ReadNice(tools, grandchildId).ShouldBe(nice);
            if (priority == DetachedPriority.Idle)
            {
                if (!tools.OnPath("ionice"))
                {
                    Assert.Skip("ionice is not installed here.");
                }
                Read("ionice", "-p", childId.ToString()).ShouldStartWith("idle");
                Read("ionice", "-p", grandchildId.ToString()).ShouldStartWith("idle");
            }
        }
        finally
        {
            RealChild.KillQuietly(child);
            if (grandchild is not null)
            {
                RealChild.KillQuietly(grandchild);
                grandchild.Dispose();
            }
            File.Delete(file);
        }
    }

    [Fact]
    public async Task OnLinuxAGroupEndedByNameFromASecondProcessTakesTheGrandchildWithIt()
    {
        RealChild.NeedLinux();
        var file = TempFile();
        var group = $"node-lib-test-{Guid.NewGuid():N}";
        Process? grandchild = null;
        using var detached = Start(new DetachedOptions { GroupName = group, OutputPath = file }, "spawn", Seconds);
        var child = detached.Process.ShouldNotBeNull();
        try
        {
            NeedApplied(detached, DetachedHold.Group);
            NeedApplied(detached, DetachedHold.Output);

            var (_, grandchildId) = await ReadPids(file);
            grandchild = Process.GetProcessById(grandchildId);
            child.HasExited.ShouldBeFalse();

            using var ender = Process.Start(RealChild.Child("end-group", group, detached.Id.ToString()))!;
            await WaitForExit(ender);
            ender.ExitCode.ShouldBe(0, "end-group reports the group ended");

            await WaitForExit(child);
            await WaitForExit(grandchild);
        }
        finally
        {
            DetachedProcess.TryEndGroup(group, detached.Id);
            RealChild.KillQuietly(child);
            if (grandchild is not null)
            {
                RealChild.KillQuietly(grandchild);
                grandchild.Dispose();
            }
            File.Delete(file);
        }
    }

    [Fact]
    public async Task OnLinuxAScopeEndsByNameAloneWhenTheSystemCanMakeOne()
    {
        RealChild.NeedLinux();
        var group = $"node-lib-test-{Guid.NewGuid():N}";
        using var detached = Start(new DetachedOptions { GroupName = group }, "sleep", Seconds);
        var child = detached.Process.ShouldNotBeNull();
        try
        {
            NeedApplied(detached, DetachedHold.Scope);
            await WaitUntilInScope(child.Id, group);
            DetachedProcess.TryEndGroup(group).ShouldBeTrue("the unit is found by its name, with no process id");
            await WaitForExit(child);
        }
        finally
        {
            DetachedProcess.TryEndGroup(group, detached.Id);
            RealChild.KillQuietly(child);
        }
    }

    [Fact]
    public void OnLinuxEndingAGroupThatDoesNotExistIsFalse()
    {
        RealChild.NeedLinux();
        DetachedProcess.TryEndGroup($"node-lib-test-{Guid.NewGuid():N}").ShouldBeFalse();
    }

    [Fact]
    public async Task OnLinuxALeafWhoseParentExitedIsStillAMemberOfTheProcessGroup()
    {
        RealChild.NeedLinux();
        var file = TempFile();
        var group = $"node-lib-test-{Guid.NewGuid():N}";
        Process? leaf = null;
        using var detached = Start(new DetachedOptions { GroupName = group, OutputPath = file }, "orphan", Seconds);
        var child = detached.Process.ShouldNotBeNull();
        try
        {
            NeedApplied(detached, DetachedHold.Group);
            NeedApplied(detached, DetachedHold.Output);

            var (childId, leafId) = await ReadPids(file);
            leaf = Process.GetProcessById(leafId);
            leaf.HasExited.ShouldBeFalse();

            var members = DetachedProcess.ReadGroup(group, detached.Id);
            members.Found.ShouldBeTrue(members.ToString());
            members.Contains(childId).ShouldBeTrue();
            members.Contains(leafId).ShouldBeTrue("the leaf's parent exited, and it is still in the process group");

            // Under a name no scope has, only the process group can answer: the path this test is named for.
            var byGroupOnly = DetachedProcess.ReadGroup($"node-lib-test-{Guid.NewGuid():N}", detached.Id);
            byGroupOnly.Found.ShouldBeTrue(byGroupOnly.ToString());
            byGroupOnly.Contains(leafId).ShouldBeTrue("the process group alone holds the orphaned leaf");

            var (exit, ids) = await RunReadGroup(group, detached.Id);
            exit.ShouldBe(0, "read-group reports the group found");
            ids.ShouldContain(leafId);
        }
        finally
        {
            DetachedProcess.TryEndGroup(group, detached.Id);
            RealChild.KillQuietly(child);
            if (leaf is not null)
            {
                RealChild.KillQuietly(leaf);
                leaf.Dispose();
            }
            File.Delete(file);
        }
    }

    [Fact]
    public async Task OnLinuxAScopeIsReadByNameAloneWhenTheSystemCanMakeOne()
    {
        RealChild.NeedLinux();
        var group = $"node-lib-test-{Guid.NewGuid():N}";
        using var detached = Start(new DetachedOptions { GroupName = group }, "sleep", Seconds);
        var child = detached.Process.ShouldNotBeNull();
        try
        {
            NeedApplied(detached, DetachedHold.Scope);
            await WaitUntilInScope(child.Id, group);
            var members = DetachedProcess.ReadGroup(group);
            members.Found.ShouldBeTrue(members.ToString());
            members.Contains(child.Id).ShouldBeTrue();

            // Only a cgroup v2 host has the usage in cpu.stat.
            if (File.Exists("/sys/fs/cgroup/cgroup.controllers"))
            {
                var used = members.CpuTime.ShouldNotBeNull(members.ToString());
                var again = DetachedProcess.ReadGroup(group);
                again.CpuTime.ShouldNotBeNull(again.ToString()).ShouldBeGreaterThanOrEqualTo(used);
            }
        }
        finally
        {
            DetachedProcess.TryEndGroup(group, detached.Id);
            RealChild.KillQuietly(child);
        }
    }

    [Fact]
    public void OnLinuxAGroupThatDoesNotExistIsNotFound()
    {
        RealChild.NeedLinux();
        var members = DetachedProcess.ReadGroup($"node-lib-test-{Guid.NewGuid():N}");
        members.Found.ShouldBeFalse();
        members.ProcessIds.ShouldBeEmpty();
        members.Reason.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task OnLinuxBothStdoutAndStderrReachTheFile()
    {
        RealChild.NeedLinux();
        var file = TempFile();
        using var detached = Start(new DetachedOptions { OutputPath = file }, "both", "to-stdout", "to-stderr");
        var child = detached.Process.ShouldNotBeNull();
        try
        {
            NeedApplied(detached, DetachedHold.Output);
            await WaitForExit(child);
            child.ExitCode.ShouldBe(0);

            var lines = ReadShared(file).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            lines.ShouldContain("to-stdout");
            lines.ShouldContain("to-stderr");
        }
        finally
        {
            RealChild.KillQuietly(child);
            File.Delete(file);
        }
    }
}
