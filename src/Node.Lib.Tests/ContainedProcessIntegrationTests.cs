using System.Diagnostics;
using System.Runtime.Versioning;
using Node.Lib.Processes;
using Shouldly;
using Xunit;

namespace Node.Lib.Tests;

/// <summary>
/// ContainedProcess on a real system, with real short-lived children (Node.Lib.TestChild, which sleeps, never spins,
/// and ends by itself). Windows only for now; Linux and macOS cases come with their layers. Limits are proved by
/// reading them back from the job and the process, never by measuring a busy child under load.
/// </summary>
[Trait("Category", "Integration")]
[SupportedOSPlatform("windows")]
public sealed class ContainedProcessIntegrationTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static string TestChild => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Node.Lib.TestChild.exe" : "Node.Lib.TestChild");

    private static void NeedWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("The Linux and macOS layers of ContainedProcess are tested in their own leg; this case needs the Windows job object.");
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

    private static void KillQuietly(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    [Fact]
    public async Task TheChildDiesWithItsParent()
    {
        NeedWindows();
        var parentStart = new ProcessStartInfo(TestChild) { RedirectStandardOutput = true, CreateNoWindow = true };
        parentStart.ArgumentList.Add("parent");
        parentStart.ArgumentList.Add("60");

        using var parent = Process.Start(parentStart)!;
        var childId = 0;
        try
        {
            var line = await parent.StandardOutput.ReadLineAsync(TestContext.Current.CancellationToken);
            childId = int.Parse(line!);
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
            if (childId != 0)
            {
                KillQuietly(childId);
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
            KillQuietly(small.Process.Id);
            KillQuietly(large.Process.Id);
        }
    }

    [Fact]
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
            KillQuietly(contained.Process.Id);
        }
    }

    [Fact]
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
            KillQuietly(contained.Process.Id);
        }
    }

    [Fact]
    public async Task ReleaseClearsKillOnCloseAndKeepsTheOtherLimits()
    {
        NeedWindows();
        var contained = ContainedProcess.Start(Child("sleep", "20"), new ProcessLimits { MemoryMaxBytes = 128L << 20 });
        var id = contained.Process.Id;
        try
        {
            var job = contained.Group.ShouldBeOfType<WindowsJob>();
            job.KillsOnClose.ShouldBeTrue();

            contained.Release();
            job.KillsOnClose.ShouldBeFalse();
            job.QueryLimits().JobMemory.ShouldBe(128UL << 20);

            contained.Dispose();
            await Task.Delay(300, TestContext.Current.CancellationToken);
            IsGone(id).ShouldBeFalse("a released child outlives the closed job handle");
        }
        finally
        {
            KillQuietly(id);
        }
    }

    [Fact]
    public void ARunningProcessIsContainedWithAnEscapeWindowReported()
    {
        NeedWindows();
        using var running = Process.Start(Child("sleep", "20"))!;
        var id = running.Id; // ContainedProcess disposes the process it was given
        try
        {
            using var contained = ContainedProcess.Contain(running, new ProcessLimits { MemoryMaxBytes = 128L << 20, Background = true });

            contained.Report.HasEscapeWindow.ShouldBeTrue();
            contained.Report.Of(ContainedLimit.MemoryMax)!.Status.ShouldBe(LimitStatus.Applied);
            contained.Group.ShouldBeOfType<WindowsJob>().QueryLimits().JobMemory.ShouldBe(128UL << 20);
        }
        finally
        {
            KillQuietly(id);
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
        string? line = null;
        try
        {
            contained.StandardInput.ShouldNotBeNull();
            contained.StandardOutput.ShouldNotBeNull();
            contained.StandardError.ShouldNotBeNull();
            using var reader = new StreamReader(contained.StandardOutput);
            line = await reader.ReadLineAsync(TestContext.Current.CancellationToken);
            (await ExitCodeOf(contained)).ShouldBe(0);
            int.Parse(line!).ShouldBeGreaterThan(0);
        }
        finally
        {
            KillQuietly(contained.Process.Id);
            if (int.TryParse(line, out var grandchild))
            {
                KillQuietly(grandchild);
            }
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
}
