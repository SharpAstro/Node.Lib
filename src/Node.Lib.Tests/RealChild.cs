using System.Diagnostics;
using Xunit;

namespace Node.Lib.Tests;

/// <summary>What the integration tests share to start, find and end a real short-lived child (Node.Lib.TestChild).</summary>
internal static class RealChild
{
    internal static string TestChild => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Node.Lib.TestChild.exe" : "Node.Lib.TestChild");

    internal static void NeedWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("This case needs the Windows job object.");
        }
    }

    internal static void NeedLinux()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("This case needs Linux (setsid, nice, ionice and /proc).");
        }
    }

    internal static ProcessStartInfo Child(params string[] arguments)
    {
        var start = new ProcessStartInfo(TestChild) { CreateNoWindow = true };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        return start;
    }

    /// <summary>Kills the child through its own handle, and only while it is still running: by id after it ended, the id may belong to another process.</summary>
    internal static void KillQuietly(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone, or disposed by ContainedProcess.
        }
    }
}
