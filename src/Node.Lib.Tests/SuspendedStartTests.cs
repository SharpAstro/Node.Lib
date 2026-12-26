using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Node.Lib.Processes;
using Shouldly;
using Xunit;

namespace Node.Lib.Tests;

/// <summary>
/// On Windows a child is created suspended, so that it is under its limits before it runs. These cases are about that moment: a starter that
/// is killed in it takes the child along (it stayed suspended for ever before). Once the start is over nothing of it ends the child, and a
/// start from inside the child is answered about breakaway as it would be without it.
/// Real processes (Node.Lib.TestChild, which sleeps, never spins, and ends by itself), each wait under a deadline, each process ended in a finally.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SuspendedStartTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);
    private const string Seconds = "40";

    /// <summary>
    /// Every kind of start that suspends its child (see the test child's stall mode; joined is a group that another tree is in already), each with
    /// its child just created (1) and about to be resumed (2).
    /// </summary>
    public static TheoryData<string, int> Moments()
    {
        var moments = new TheoryData<string, int>();
        foreach (var how in (string[])["contained", "free", "low", "group", "joined"])
        {
            moments.Add(how, 1);
            moments.Add(how, 2);
        }
        return moments;
    }

    [Theory]
    [MemberData(nameof(Moments))]
    public async Task AStarterKilledWhileItsChildIsSuspendedTakesTheChildAlong(string how, int moment)
    {
        RealChild.NeedWindows();
        var token = TestContext.Current.CancellationToken;
        var group = $"node-lib-test-{Guid.NewGuid():N}";
        using var member = how == "joined"
            ? DetachedProcess.Start(RealChild.TestChild, ["sleep", Seconds], AppContext.BaseDirectory, new Dictionary<string, string?>(), new DetachedOptions { GroupName = group })
            : null;
        var start = RealChild.Child("stall", how is "group" or "joined" ? $"group:{group}" : how, moment.ToString(), Seconds);
        start.RedirectStandardOutput = true;
        using var starter = Process.Start(start).ShouldNotBeNull();
        Process? child = null;
        try
        {
            var line = await starter.StandardOutput.ReadLineAsync(token).AsTask().WaitAsync(Deadline, token);
            // The starter holds the child open, so the id is the child's; from here on this handle keeps it so.
            child = Process.GetProcessById(int.Parse(line.ShouldNotBeNull()));
            _ = child.SafeHandle;
            child.HasExited.ShouldBeFalse("the starter stopped while the child was suspended");

            starter.Kill(); // the starter alone, as a program ends a status line that is late

            await child.WaitForExitAsync(token).WaitAsync(Deadline, token);
            member?.Process.ShouldNotBeNull().HasExited.ShouldBeFalse("the tree that was in the group before runs on");
        }
        finally
        {
            RealChild.KillQuietly(starter);
            if (child is not null)
            {
                RealChild.KillQuietly(child);
                child.Dispose();
            }
            if (member?.Process is { } other)
            {
                RealChild.KillQuietly(other);
            }
        }
    }

    [Fact]
    public async Task AStarterKilledWhileItsChildIsRefusedByTheGroupsJobTakesTheChildAlong()
    {
        RealChild.NeedWindows();
        var token = TestContext.Current.CancellationToken;
        var group = $"node-lib-test-{Guid.NewGuid():N}";
        using var member = DetachedProcess.Start(RealChild.TestChild, ["sleep", Seconds], AppContext.BaseDirectory, new Dictionary<string, string?>(), new DetachedOptions { GroupName = group });
        var start = RealChild.Child("stall", $"group:{group}", "1", Seconds);
        start.RedirectStandardOutput = true;
        // The starter is in a job that the group's job is not inside, so the system refuses to create its child in the group.
        using var starter = ContainedProcess.Start(start, new ProcessLimits());
        Process? child = null;
        try
        {
            using var output = new StreamReader(starter.StandardOutput.ShouldNotBeNull());
            var line = await output.ReadLineAsync(token).AsTask().WaitAsync(Deadline, token);
            child = Process.GetProcessById(int.Parse(line.ShouldNotBeNull()));
            _ = child.SafeHandle;
            child.HasExited.ShouldBeFalse("the starter stopped while the child was suspended");
            DetachedProcess.ReadGroup(group).ProcessIds.ShouldNotContain(child.Id, "the group's job refused it");

            starter.Process.Kill(); // the starter alone; its job stays open, so it is not what ends the child

            await child.WaitForExitAsync(token).WaitAsync(Deadline, token);
        }
        finally
        {
            RealChild.KillQuietly(starter.Process);
            if (child is not null)
            {
                RealChild.KillQuietly(child);
                child.Dispose();
            }
            if (member.Process is { } other)
            {
                RealChild.KillQuietly(other);
            }
        }
    }

    [Theory]
    [InlineData("free")]
    [InlineData("low")]
    public async Task ADetachedStartFromAChildUnderAJobThatForbidsBreakawaySaysItDidNotBreakAway(string how)
    {
        RealChild.NeedWindows();
        var token = TestContext.Current.CancellationToken;
        var file = Path.Combine(Path.GetTempPath(), $"node-lib-nest-{Guid.NewGuid():N}.txt");
        try
        {
            // A kill-on-close job that allows no breakaway, around the whole tree: closing it ends what the innermost start left.
            using var outer = ContainedProcess.Start(RealChild.Child("nest", how, file), new ProcessLimits());
            await outer.WaitForExitAsync(token).WaitAsync(Deadline + Deadline, token);
            outer.Process.ExitCode.ShouldBe(0);

            (await File.ReadAllTextAsync(file, token)).ShouldBe("False");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task AChildThatNeedNotDieWithItsParentRunsOnOnceItIsStarted()
    {
        RealChild.NeedWindows();
        var token = TestContext.Current.CancellationToken;
        var start = RealChild.Child("cat");
        start.RedirectStandardInput = true;
        start.RedirectStandardOutput = true;
        using var contained = ContainedProcess.Start(start, new ProcessLimits { DiesWithParent = false });
        try
        {
            // What ended it with its starter was closed before Start returned: a child still held by it would be gone, and answer nothing.
            await contained.StandardInput.ShouldNotBeNull().WriteAsync("still here"u8.ToArray(), token);
            contained.StandardInput.Dispose();
            using var output = new StreamReader(contained.StandardOutput.ShouldNotBeNull());
            (await output.ReadToEndAsync(token).WaitAsync(Deadline, token)).ShouldBe("still here");
        }
        finally
        {
            RealChild.KillQuietly(contained.Process);
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task AChildWhoseJobsAreRefusedIsCreatedWithoutThem()
    {
        RealChild.NeedWindows();
        var token = TestContext.Current.CancellationToken;
        // An event in place of a job, which the creation refuses as a Windows before 10 refuses every job.
        using var notAJob = new ManualResetEvent(false);
        // Suspended, so it has not exited by the time it is opened by id: an exited process is not found, whatever handles hold it.
        WindowsStart.TryCreate(DetachedProcess.CommandLine(RealChild.TestChild, ["echo", "hello"]), DetachedProcess.EnvironmentBlock(new Dictionary<string, string?>()), null,
            DetachedPlanning.CreateSuspended | DetachedPlanning.CreateNoWindow | DetachedPlanning.CreateUnicodeEnvironment, null, [],
            notAJob.SafeWaitHandle.DangerousGetHandle(), guard: 0, out var child, out var error).ShouldBeTrue();
        using var process = new SafeProcessHandle(child.Process, ownsHandle: true);
        using var thread = new SafeFileHandle(child.Thread, ownsHandle: true);
        // Opened before anything that can fail: nothing of its own ends it, so it would stay suspended.
        using var opened = Process.GetProcessById(child.ProcessId); // the handle above keeps the id the child's
        try
        {
            _ = opened.SafeHandle;
            error.ShouldBe(0);
            child.InJobs.ShouldBeFalse();

            WindowsStart.Resume(child, guard: null).ShouldBeNull();
            await opened.WaitForExitAsync(token).WaitAsync(Deadline, token);
            opened.ExitCode.ShouldBe(0, "it ran all the same");
        }
        finally
        {
            RealChild.KillQuietly(opened);
        }
    }
}
