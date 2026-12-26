using System.Diagnostics;
using Node.Lib.Processes;
using Shouldly;
using Xunit;

namespace Node.Lib.Tests;

/// <summary>
/// On Windows a child is created suspended, so that it is under its limits before it runs. These cases are about that moment: a starter that
/// is killed in it takes the child along (it stayed suspended for ever before), and once the start is over nothing of it holds the child.
/// Real processes (Node.Lib.TestChild, which sleeps, never spins, and ends by itself), each wait under a deadline, each process ended in a finally.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SuspendedStartTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);
    private const string Seconds = "40";

    /// <summary>Every kind of start that suspends its child (see the test child's stall mode), just created and about to be resumed.</summary>
    public static TheoryData<string, int> Moments()
    {
        var moments = new TheoryData<string, int>();
        foreach (var how in (string[])["contained", "free", "idle", "group"])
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
        var start = RealChild.Child("stall", how, moment.ToString(), Seconds);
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
        }
        finally
        {
            RealChild.KillQuietly(starter);
            if (child is not null)
            {
                RealChild.KillQuietly(child);
                child.Dispose();
            }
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
    public async Task AStarterWhoseJobAllowsNoOtherInsideStillStartsItsChild()
    {
        RealChild.NeedWindows();
        var token = TestContext.Current.CancellationToken;
        var start = RealChild.Child("no-nesting", "hello");
        start.RedirectStandardOutput = true;
        using var starter = Process.Start(start).ShouldNotBeNull();
        try
        {
            var lines = (await starter.StandardOutput.ReadToEndAsync(token).WaitAsync(Deadline, token)).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            await starter.WaitForExitAsync(token).WaitAsync(Deadline, token);
            if (starter.ExitCode == 4)
            {
                Assert.Skip("This test run is in a job itself, so the test child cannot be put in one that allows no other inside.");
            }
            starter.ExitCode.ShouldBe(0);
            lines.Length.ShouldBe(2);
            lines[0].ShouldBe("hello", "the child ran all the same");
            lines[1].ShouldStartWith("NotApplied");
            lines[1].ShouldContain("AssignProcessToJobObject", customMessage: "and the report says that it does not die with its parent");
        }
        finally
        {
            RealChild.KillQuietly(starter);
        }
    }
}
