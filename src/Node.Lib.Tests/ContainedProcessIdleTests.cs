using System.Diagnostics;
using System.Runtime.Versioning;
using Node.Lib.Processes;
using Shouldly;
using Xunit;

namespace Node.Lib.Tests;

/// <summary>
/// The idle class on a real system, with a real short-lived child (Node.Lib.TestChild sleeps, never spins, and ends by itself):
/// the class is read back from the process, the job and the memory priority. Every child is killed in a finally.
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
            using var first = ContainedProcess.Contain(running, new ProcessLimits { Idle = true });
            NeedApplied(first, ContainedLimit.Idle);

            using var again = Process.GetProcessById(running.Id);
            using var second = ContainedProcess.Contain(again, new ProcessLimits { Background = true });
            again.Refresh();
            again.PriorityClass.ShouldBe(ProcessPriorityClass.Idle, "a lower class is never raised to below normal");
            second.Report.Of(ContainedLimit.Background)!.Status.ShouldBe(LimitStatus.Applied);
        }
        finally
        {
            RealChild.KillQuietly(running);
        }
    }
}
