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
/// Windows only for now: the Unix side is a stand-in until its own leg.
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
            var lines = ReadShared(path).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (lines.Length >= 2 && int.TryParse(lines[0], out var child) && int.TryParse(lines[1], out var grandchild))
            {
                return (child, grandchild);
            }
            await Task.Delay(50, limit.Token);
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
}
