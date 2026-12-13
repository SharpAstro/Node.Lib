using System.Diagnostics;
using Node.Lib.Processes;
using Shouldly;
using Xunit;

namespace Node.Lib.Tests;

public sealed class ProcessIoAccountingTests
{
    [Fact]
    public void ANotStartedProcessIsUnavailableWithAReasonAndNeverThrows()
    {
        // A Process that was never started has no handle: on Windows this fails before any job is made, so the test host is never put in one.
        using var process = new Process();
        using var watch = ProcessIoAccounting.Watch(process);

        watch.IsAvailable.ShouldBeFalse();
        watch.Reason.ShouldNotBeNullOrWhiteSpace();
        watch.OtherTransferBytes.ShouldBeNull();
    }

    [Trait("Category", "Integration")]
    [Fact]
    public async Task ABytesSendingChildReadsBackMoreThanZero()
    {
        RealChild.NeedWindows();
        var token = TestContext.Current.CancellationToken;
        var start = RealChild.Child("loopback", "65536");
        start.UseShellExecute = false;
        start.RedirectStandardInput = true;
        using var process = Process.Start(start)!;
        try
        {
            using var watch = ProcessIoAccounting.Watch(process);
            watch.IsAvailable.ShouldBeTrue(watch.Reason);
            watch.Reason.ShouldBeNull();

            await process.StandardInput.WriteLineAsync("go".AsMemory(), token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(30), token);

            process.ExitCode.ShouldBe(0);
            watch.OtherTransferBytes.ShouldNotBeNull().ShouldBeGreaterThan(0);
        }
        finally
        {
            RealChild.KillQuietly(process);
        }
    }
}
