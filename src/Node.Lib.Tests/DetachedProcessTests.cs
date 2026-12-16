using Node.Lib.Processes;
using System.Collections;
using System.Diagnostics;
using Shouldly;
using Xunit;

namespace Node.Lib.Tests;

/// <summary>A detached process runs, reports its id, and (on Windows) goes on without its handle.</summary>
public sealed class DetachedProcessTests
{
    private static (string Path, string[] Arguments) ShortLived(int exitCode) =>
        OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe", ["/c", $"exit {exitCode}"])
            : ("/bin/sh", ["-c", $"exit {exitCode}"]);

    private static async Task<int> WaitForExitCode(DetachedProcess process)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(30))
        {
            if (process.TryGetExitCode(out var code))
            {
                return code.Value;
            }
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        throw new TimeoutException("The child did not exit");
    }

    [Fact]
    public async Task AChildRunsAndReportsItsIdAndExitCode()
    {
        var (path, arguments) = ShortLived(7);

        using var process = DetachedProcess.Start(path, arguments, Environment.CurrentDirectory, new Dictionary<string, string?>());

        process.Id.ShouldBeGreaterThan(0);
        (await WaitForExitCode(process)).ShouldBe(7);
    }

    [Fact]
    public void AChildOutlivesADisposedHandle()
    {
        // A child that stays alive a moment, started and let go of at once.
        var (path, arguments) = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe", new[] { "/c", "ping -n 3 127.0.0.1 >nul" })
            : ("/bin/sh", ["-c", "sleep 2"]);

        int id;
        using (var process = DetachedProcess.Start(path, arguments, Environment.CurrentDirectory, new Dictionary<string, string?>()))
        {
            id = process.Id;
        }

        using var survivor = Process.GetProcessById(id);
        survivor.HasExited.ShouldBeFalse();
        survivor.Kill(entireProcessTree: true);
    }

    [Fact]
    public void ACommandLineQuotesWhatTheCRuntimeWouldSplit()
    {
        DetachedProcess.CommandLine(@"C:\a b\x.exe", ["plain", "with space", "q\"uote", @"trail\", ""])
            .ShouldBe(@"""C:\a b\x.exe"" plain ""with space"" ""q\""uote"" trail\ """"");
    }

    [Theory]
    // A quoted argument: backslashes are literal unless a quote follows them, so a trailing one is doubled before the closing quote.
    [InlineData(@"C:\a dir\", @"""C:\a dir\\""")]
    [InlineData(@"C:\no-space\", @"C:\no-space\")]
    // Backslashes before an escaped quote are doubled, then the quote escaped.
    [InlineData(@"a\""b c", @"""a\\\""b c""")]
    public void AnArgumentIsQuotedAsTheCRuntimeSplitsItBack(string argument, string quoted)
        => DetachedProcess.CommandLine("x", [argument]).ShouldBe("x " + quoted);

    [Fact]
    public void TheEnvironmentBlockIsThisProcesssChangedSortedAndDoublyTerminated()
    {
        Environment.GetEnvironmentVariable("PATH").ShouldNotBeNull("the test reads a variable every process has");

        // One inherited variable other than PATH (which the test removes), to show the block starts from this process's environment.
        // The pick must be stable: skip any name containing _TEST_ (NODE_LIB_TEST_* and NODELIB_CONTAINED_TEST_*: other tests in this process set and
        // clear those while xunit runs classes in parallel) and any name that collides with another ignoring case (the block's dictionary keeps the first spelling, the last value).
        var all = Environment.GetEnvironmentVariables()
            .Cast<DictionaryEntry>()
            .Select(static entry => (Name: entry.Key as string, Value: entry.Value as string))
            .ToArray();
        var inherited = all.FirstOrDefault(v => v.Name is { Length: > 0 } name
                && name[0] != '='
                && !name.Equals("PATH", StringComparison.OrdinalIgnoreCase)
                && !name.Contains("_TEST_", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(v.Value)
                && all.Count(o => string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase)) == 1);
        inherited.Name.ShouldNotBeNull("the test reads a variable of this process other than PATH");

        var block = DetachedProcess.EnvironmentBlock(new Dictionary<string, string?>
        {
            ["NODE_LIB_TEST_ADDED"] = "yes",
            ["PATH"] = null,
        });

        block.ShouldEndWith("\0\0");
        var entries = block[..^2].Split('\0');
        entries.ShouldContain("NODE_LIB_TEST_ADDED=yes");
        entries.ShouldContain($"{inherited.Name}={inherited.Value}", "the rest of this process's environment is carried into the block");
        entries.ShouldNotContain(entry => entry.StartsWith("PATH=", StringComparison.OrdinalIgnoreCase), "a null value removes the variable");
        var names = entries.Select(static entry => entry[..entry.IndexOf('=', 1)]).ToArray();
        names.ShouldBe(names.OrderBy(static name => name, StringComparer.OrdinalIgnoreCase).ToArray(), "sorted, as Windows expects");
    }
}
