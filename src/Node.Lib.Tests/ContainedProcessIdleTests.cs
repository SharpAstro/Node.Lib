using System.Diagnostics;
using System.Runtime.Versioning;
using Node.Lib.Processes;
using Shouldly;
using Xunit;

namespace Node.Lib.Tests;

/// <summary>
/// The idle class on a real system, with a real short-lived child (Node.Lib.TestChild sleeps, never spins, and ends by itself):
/// the class is read back from the process, the job and the memory priority (Windows) or nice and ionice (Linux). Every child is
/// killed in a finally. There is no macOS case: no macOS runner exists, so taskpolicy -b is proved only through the fake.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ContainedProcessIdleTests
{
    private static void NeedApplied(ContainedProcess contained, ContainedLimit limit)
    {
        var outcome = contained.Report.Of(limit);
        if (outcome is not { Status: LimitStatus.Applied })
        {
            Assert.Skip($"This system could not apply {limit}: {outcome}");
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void StartWithIdleLeavesTheChildJobAndMemoryAtIdle()
    {
        RealChild.NeedWindows();
        using var contained = ContainedProcess.Start(RealChild.Child("sleep", "20"), new ProcessLimits { Idle = true });
        try
        {
            NeedApplied(contained, ContainedLimit.Idle);
            contained.Process.PriorityClass.ShouldBe(ProcessPriorityClass.Idle);
            contained.Group.ShouldBeOfType<WindowsJob>().QueryLimits().PriorityClass.ShouldBe(0x40u, "idle");
            WindowsContainmentOs.ReadMemoryPriority(contained.Process.SafeHandle.DangerousGetHandle()).ShouldBe(2u, "low memory priority");
            contained.Report.Of(ContainedLimit.Idle)!.Status.ShouldBe(LimitStatus.Applied);
        }
        finally
        {
            RealChild.KillQuietly(contained.Process);
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void ContainingARunningChildWithIdleLowersItAndHasAnEscapeWindow()
    {
        RealChild.NeedWindows();
        using var running = Process.Start(RealChild.Child("sleep", "20"))!;
        try
        {
            using var contained = ContainedProcess.Contain(running, new ProcessLimits { Idle = true });
            NeedApplied(contained, ContainedLimit.Idle);
            running.Refresh();
            running.PriorityClass.ShouldBe(ProcessPriorityClass.Idle);
            contained.Report.HasEscapeWindow.ShouldBeTrue();
            contained.Report.Of(ContainedLimit.Idle)!.Status.ShouldBe(LimitStatus.Applied);
        }
        finally
        {
            RealChild.KillQuietly(running);
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void BackgroundAskedOfAChildAlreadyAtIdleKeepsItAtIdle()
    {
        RealChild.NeedWindows();
        using var running = Process.Start(RealChild.Child("sleep", "20"))!;
        try
        {
            // At idle with no job of ours: Background's job would force below normal were the class not kept lower.
            running.PriorityClass = ProcessPriorityClass.Idle;
            running.Refresh();
            if (running.PriorityClass != ProcessPriorityClass.Idle)
            {
                // The child is in this test run's job too, and where that job limits the class (pilot runs its test jobs below
                // normal) Windows drops the request without an error: there is no child at idle to keep there (#27).
                Assert.Skip($"The job this test run is in holds its children at {running.PriorityClass}, so none can be at idle.");
            }
            using var contained = ContainedProcess.Contain(running, new ProcessLimits { Background = true });
            running.Refresh();
            running.PriorityClass.ShouldBe(ProcessPriorityClass.Idle, "a lower class is never raised to below normal");
            contained.Report.Of(ContainedLimit.Background)!.Status.ShouldBe(LimitStatus.Applied);
        }
        finally
        {
            RealChild.KillQuietly(running);
        }
    }

    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static ContainmentCapabilities UnixCapabilities() =>
        UnixProbe.Detect(new SystemUnixTools(), ContainmentOsKind.Linux, Environment.ProcessorCount);

    private static void NeedLinuxNice()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("This case needs Linux (nice from /proc, setpriv).");
        }
        var capabilities = UnixCapabilities();
        if (!capabilities.Setpriv || !capabilities.Nice)
        {
            Assert.Skip("setpriv and nice are not available here.");
        }
    }

    private static async Task<int?> WaitForNiceAsync(Process process, int expected)
    {
        var tools = new SystemUnixTools();
        var wait = Stopwatch.StartNew();
        int? nice = UnixContainmentOs.ReadNice(tools, process.Id);
        while (wait.Elapsed < Deadline && nice != expected)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
            nice = UnixContainmentOs.ReadNice(tools, process.Id);
        }
        return nice;
    }

    [Fact]
    public async Task OnLinuxStartWithIdleIsNiceNineteenAndIdleIo()
    {
        NeedLinuxNice();
        using var contained = ContainedProcess.Start(RealChild.Child("sleep", "20"), new ProcessLimits { Idle = true });
        try
        {
            // Process.Start returns once setpriv has exec'd; nice and ionice exec a moment later.
            (await WaitForNiceAsync(contained.Process, 19)).ShouldBe(19);
            contained.Report.Of(ContainedLimit.Idle)!.Status.ShouldBe(LimitStatus.Applied);
            if (UnixCapabilities().Ionice)
            {
                var pid = contained.Process.Id.ToString();
                var wait = Stopwatch.StartNew();
                while (wait.Elapsed < Deadline && !new SystemUnixTools().Run("ionice", "-p", pid).Output.Contains("idle", StringComparison.Ordinal))
                {
                    await Task.Delay(50, TestContext.Current.CancellationToken);
                }
                new SystemUnixTools().Run("ionice", "-p", pid).Output.ShouldContain("idle");
            }
        }
        finally
        {
            RealChild.KillQuietly(contained.Process);
        }
    }

    [Fact]
    public async Task OnLinuxContainingARunningChildWithIdleReadsNineteen()
    {
        NeedLinuxNice();
        using var running = Process.Start(RealChild.Child("sleep", "20"))!;
        try
        {
            using var contained = ContainedProcess.Contain(running, new ProcessLimits { Idle = true });
            (await WaitForNiceAsync(running, 19)).ShouldBe(19);
            contained.Report.Of(ContainedLimit.Idle)!.Status.ShouldBe(LimitStatus.Applied);
        }
        finally
        {
            RealChild.KillQuietly(running);
        }
    }

    [Fact]
    public async Task OnLinuxBackgroundAskedOfAChildAtNineteenKeepsItAndSaysApplied()
    {
        NeedLinuxNice();
        using var running = Process.Start(RealChild.Child("sleep", "20"))!;
        try
        {
            using var first = ContainedProcess.Contain(running, new ProcessLimits { Idle = true });
            (await WaitForNiceAsync(running, 19)).ShouldBe(19);

            using var again = Process.GetProcessById(running.Id);
            using var second = ContainedProcess.Contain(again, new ProcessLimits { Background = true });
            UnixContainmentOs.ReadNice(new SystemUnixTools(), running.Id).ShouldBe(19, "a nice is never raised to 10");
            second.Report.Of(ContainedLimit.Background)!.Status.ShouldBe(LimitStatus.Applied);
        }
        finally
        {
            RealChild.KillQuietly(running);
        }
    }
}
