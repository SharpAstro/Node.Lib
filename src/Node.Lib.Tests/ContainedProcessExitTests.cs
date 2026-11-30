using System.Diagnostics;
using Node.Lib.Processes;
using Shouldly;
using Xunit;

namespace Node.Lib.Tests;

/// <summary>
/// Many concurrent waiters on one contained child's exit all complete (issue #11: Process.WaitForExitAsync waiters
/// racing each other for Process.Exited could lose one for good). The child blocks reading its stdin, never spins.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ContainedProcessExitTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static string TestChild => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Node.Lib.TestChild.exe" : "Node.Lib.TestChild");

    [Fact]
    public async Task ManyConcurrentWaitersAllSeeTheExit()
    {
        var start = new ProcessStartInfo(TestChild) { RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true };
        start.ArgumentList.Add("cat");
        using var contained = ContainedProcess.Start(start, new ProcessLimits());
        try
        {
            var token = TestContext.Current.CancellationToken;
            var waiters = Enumerable.Range(0, 32)
                .Select(i => i % 2 == 0 ? contained.Exited : contained.WaitForExitAsync(token))
                .ToArray();

            contained.StandardInput!.Close();

            await Task.WhenAll(waiters).WaitAsync(Deadline, token);
            waiters.ShouldAllBe(w => w.IsCompletedSuccessfully);
            contained.Exited.IsCompletedSuccessfully.ShouldBeTrue();
            contained.Process.HasExited.ShouldBeTrue();
        }
        finally
        {
            try
            {
                if (!contained.Process.HasExited)
                {
                    contained.Process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
                // already gone
            }
        }
    }
}
