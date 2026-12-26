using System.Diagnostics;
using Node.Lib.Processes;
using Shouldly;
using Xunit;

namespace Node.Lib.Tests;

public sealed class OwnProcessTests
{
    // JOBOBJECT_EXTENDED_LIMIT_INFORMATION is 144 bytes on 64-bit; LimitFlags is the uint at offset 16.
    private static byte[] Information(uint limitFlags)
    {
        var buffer = new byte[256];
        BitConverter.TryWriteBytes(buffer.AsSpan(16, sizeof(uint)), limitFlags);
        return buffer;
    }

    [Fact]
    public void KillOnJobCloseSetInTheLimitFlagsIsRead()
    {
        OwnProcess.KillsOnClose(Information(0x2000)).ShouldBeTrue();
        OwnProcess.KillsOnClose(Information(0x2000 | 0x8 | 0x100)).ShouldBeTrue("other limits beside it do not hide it");
    }

    [Fact]
    public void KillOnJobCloseUnsetIsNotRead()
    {
        OwnProcess.KillsOnClose(Information(0)).ShouldBeFalse();
        OwnProcess.KillsOnClose(Information(0x8 | 0x100 | 0x4000)).ShouldBeFalse("only the one bit counts");
    }

    [Fact]
    public void AFlagOutsideTheLimitFlagsFieldIsNotTheFlag()
    {
        var buffer = new byte[256];
        BitConverter.TryWriteBytes(buffer.AsSpan(20, sizeof(uint)), 0x2000u);
        OwnProcess.KillsOnClose(buffer).ShouldBeFalse();
    }

    [Fact]
    public void ABufferTooShortToHoldTheFlagsIsNotKillOnClose()
    {
        OwnProcess.KillsOnClose([]).ShouldBeFalse();
        OwnProcess.KillsOnClose(new byte[19]).ShouldBeFalse();
    }

    [Fact]
    public void EitherBreakawayFlagAllowsBreakaway()
    {
        OwnProcess.AllowsBreakaway(Information(0x800)).ShouldBeTrue("asked breakaway");
        OwnProcess.AllowsBreakaway(Information(0x1000 | 0x2000)).ShouldBeTrue("silent breakaway");
        OwnProcess.AllowsBreakaway(Information(0x2000 | 0x8 | 0x100)).ShouldBeFalse("kill-on-close and other limits allow none");
        OwnProcess.AllowsBreakaway([]).ShouldBeFalse();
    }

    [Fact]
    public void TheRealReadsNeverThrowOnAnyOperatingSystem()
    {
        // Whatever the test host sits in (a job on a CI runner, a cgroup on Linux, nothing on macOS), the answers are values, not exceptions.
        var job = Record.Exception(() => OwnProcess.JobObject());
        job.ShouldBeNull();
        var cgroup = Record.Exception(() => OwnProcess.Cgroup());
        cgroup.ShouldBeNull();
    }

    [Fact]
    public void WhereTheReadDoesNotApplyItAnswersNull()
    {
        if (!OperatingSystem.IsWindows())
        {
            OwnProcess.JobObject().ShouldBeNull();
        }
        if (!OperatingSystem.IsLinux())
        {
            OwnProcess.Cgroup().ShouldBeNull();
        }
    }

    [Trait("Category", "Integration")]
    [Fact]
    public async Task AChildStartedContainedReadsItsOwnKillOnCloseJob()
    {
        RealChild.NeedWindows();
        var token = TestContext.Current.CancellationToken;
        var start = RealChild.Child("own-process");
        start.RedirectStandardOutput = true;
        using var child = ContainedProcess.Start(start, new ProcessLimits());
        using var output = new StreamReader(child.StandardOutput!);
        var read = output.ReadToEndAsync(token);
        await child.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(30), token);
        var lines = (await read.WaitAsync(TimeSpan.FromSeconds(30), token)).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        lines.ShouldBe(["job:True:True", "cgroup:no"]);
    }
}
