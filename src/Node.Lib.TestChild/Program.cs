using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Node.Lib.Processes;

// A helper for ContainedProcessIntegrationTests. Every mode ends by itself within its stated seconds; nothing spins.
//   sleep <seconds>   sleeps, then exits 0
//   alloc <MB>        commits and touches every page of N MB, sleeps a moment, exits 0 (a failed allocation exits 3)
//   parent <seconds>  starts a contained child in sleep mode, writes its pid to stdout, exits
//   hold <seconds>    starts a plain (not contained) child that sleeps <seconds> and so inherits this process's stdio, writes its pid,
//                     then sleeps too (a blocking sleep, not a poll); the inheritor keeps a redirected pipe's write end open
//   cwd               writes its working directory, exits
//   env <NAME>        writes the variable's value, or <unset> when it is not set, exits
//   echo <args...>    writes each argument on its own line, exits
//   cat               copies stdin to stdout until stdin ends (a blocking read, not a poll), exits
//   spawn <seconds>   starts a plain child in sleep mode (it inherits this process's job and priority), writes its own pid and the
//                     child's on two lines, flushes, then sleeps <seconds> too
//   both <out> <err>  writes <out> on one line to stdout and <err> on one line to stderr, exits
//   launch <seconds>  starts a plain child in sleep mode, writes its pid, exits at once
//   orphan <seconds>  starts a middle in launch mode with stdout redirected, reads its one line (never to the end: the leaf holds the pipe),
//                     waits for the middle's exit under a deadline, writes its own pid and the leaf's on two lines, flushes, sleeps <seconds>
//   read-group <name> [pid]  writes each member pid of DetachedProcess.ReadGroup on its own line; exits 0 when found, 1 when not
//   end-group <name> [pid]  calls DetachedProcess.TryEndGroup(name, pid); exits 0 when it ended a group, 1 when it did not
//   own-process      writes what OwnProcess.JobObject() and OwnProcess.Cgroup() answer: "job:none" or "job:<limits read>:<kills on close>", then
//                     "cgroup:yes" or "cgroup:no"; exits 0
//   stall <how> <moment> <seconds>  (Windows) starts a child in sleep mode and stops while that child is suspended, for a test to kill this process
//                     there: at moment 1 the child was just created, at moment 2 it is about to be resumed. Writes the child's pid, flushes, sleeps
//                     <seconds>, lets the start go on and exits. how: contained (dies with its parent), free (contained, without that),
//                     idle (detached, with a priority) or group (detached, with a group name)
//   no-nesting <line>  (Windows) puts itself in a job that allows no other inside, starts a contained child in echo mode and writes the child's
//                     <line> and what became of dies-with-parent, each on its own line; exits 4 when it cannot be put in such a job
//   loopback <bytes>  waits for one line on stdin (a blocking read), then listens on 127.0.0.1 port 0, connects to itself, sends <bytes>
//                     and reads them back, with socket timeouts as its deadline; exits 0 (1 when the bytes did not come back)
return args switch
{
    ["sleep", var seconds] => Sleep(int.Parse(seconds)),
    ["alloc", var megabytes] => Allocate(int.Parse(megabytes)),
    ["parent", var seconds] => Parent(int.Parse(seconds)),
    ["hold", var seconds] => Hold(int.Parse(seconds)),
    ["cwd"] => Write(Environment.CurrentDirectory),
    ["env", var name] => Write(Environment.GetEnvironmentVariable(name) ?? "<unset>"),
    ["echo", .. var rest] => Write(rest),
    ["cat"] => Cat(),
    ["spawn", var seconds] => Spawn(int.Parse(seconds)),
    ["both", var output, var error] => Both(output, error),
    ["own-process"] => OwnProcessReport(),
    ["stall", var how, var moment, var seconds] when OperatingSystem.IsWindows() => Stall(how, int.Parse(moment), int.Parse(seconds)),
    ["no-nesting", var line] when OperatingSystem.IsWindows() => NoNesting(line),
    ["loopback", var bytes] => Loopback(int.Parse(bytes)),
    ["launch", var seconds] => Launch(int.Parse(seconds)),
    ["orphan", var seconds] => Orphan(int.Parse(seconds)),
    ["read-group", var name] => ReadGroup(name, null),
    ["read-group", var name, var pid] => ReadGroup(name, int.Parse(pid)),
    ["end-group", var name] => EndGroup(name, null),
    ["end-group", var name, var pid] => EndGroup(name, int.Parse(pid)),
    _ => Usage(),
};

static int Sleep(int seconds)
{
    Thread.Sleep(TimeSpan.FromSeconds(seconds));
    return 0;
}

static int Allocate(int megabytes)
{
    try
    {
        var blocks = new List<byte[]>();
        for (var i = 0; i < megabytes; i++)
        {
            var block = GC.AllocateUninitializedArray<byte>(1 << 20, pinned: true);
            for (var offset = 0; offset < block.Length; offset += 4096)
            {
                block[offset] = 1;
            }
            blocks.Add(block);
        }
        Thread.Sleep(TimeSpan.FromMilliseconds(200));
        GC.KeepAlive(blocks);
        return 0;
    }
    catch (OutOfMemoryException)
    {
        return 3;
    }
}

static int Parent(int seconds)
{
    var start = new ProcessStartInfo(Environment.ProcessPath!) { CreateNoWindow = true };
    start.ArgumentList.Add("sleep");
    start.ArgumentList.Add(seconds.ToString());
    var child = ContainedProcess.Start(start, new ProcessLimits());
    Console.Out.WriteLine(child.Process.Id);
    Console.Out.Flush();
    return 0; // the child is not disposed: it ends with this process, through the job
}

static int Hold(int seconds)
{
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
    start.ArgumentList.Add("sleep");
    start.ArgumentList.Add(seconds.ToString());
    using var holder = Process.Start(start)!;
    Console.Out.WriteLine(holder.Id);
    Console.Out.Flush();
    Thread.Sleep(TimeSpan.FromSeconds(seconds));
    return 0;
}

static int Spawn(int seconds)
{
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
    start.ArgumentList.Add("sleep");
    start.ArgumentList.Add(seconds.ToString());
    using var grandchild = Process.Start(start)!;
    Console.Out.WriteLine(Environment.ProcessId);
    Console.Out.WriteLine(grandchild.Id);
    Console.Out.Flush();
    Thread.Sleep(TimeSpan.FromSeconds(seconds));
    return 0;
}

static int Both(string output, string error)
{
    Console.Out.WriteLine(output);
    Console.Out.Flush();
    Console.Error.WriteLine(error);
    Console.Error.Flush();
    return 0;
}

static int OwnProcessReport()
{
    var job = OwnProcess.JobObject();
    Console.Out.WriteLine(job is null ? "job:none" : $"job:{job.LimitsRead}:{job.KillsOnClose}");
    Console.Out.WriteLine(OwnProcess.Cgroup() is null ? "cgroup:no" : "cgroup:yes");
    Console.Out.Flush();
    return 0;
}

[SupportedOSPlatform("windows")]
static int Stall(string how, int moment, int seconds)
{
    var calls = 0;
    WindowsStart.WhileSuspended = child =>
    {
        if (++calls == moment)
        {
            Console.Out.WriteLine(child);
            Console.Out.Flush();
            Thread.Sleep(TimeSpan.FromSeconds(seconds));
        }
    };

    if (how is "contained" or "free")
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { CreateNoWindow = true };
        start.ArgumentList.Add("sleep");
        start.ArgumentList.Add(seconds.ToString());
        using var contained = ContainedProcess.Start(start, new ProcessLimits { DiesWithParent = how == "contained" });
        return 0;
    }
    var options = how == "idle" ? new DetachedOptions { Priority = DetachedPriority.Idle } : new DetachedOptions { GroupName = $"node-lib-test-{Guid.NewGuid():N}" };
    using var detached = DetachedProcess.Start(Environment.ProcessPath!, ["sleep", seconds.ToString()], AppContext.BaseDirectory, new Dictionary<string, string?>(), options);
    return 0;
}

[SupportedOSPlatform("windows")]
static int NoNesting(string line)
{
    // A job with a restriction on the user interface takes part in no nesting. Its handle stays open: this process is in it to its end.
    var job = WindowsContainmentOs.CreateJobObject(0, null);
    var restrictions = Native.LimitHandles;
    if (!Native.SetInformationJobObject(job, Native.BasicUiRestrictions, ref restrictions, sizeof(uint)) || !WindowsContainmentOs.AssignProcessToJobObject(job, Process.GetCurrentProcess().Handle))
    {
        return 4;
    }

    var start = new ProcessStartInfo(Environment.ProcessPath!) { CreateNoWindow = true, RedirectStandardOutput = true };
    start.ArgumentList.Add("echo");
    start.ArgumentList.Add(line);
    using var child = ContainedProcess.Start(start, new ProcessLimits());
    using var output = new StreamReader(child.StandardOutput!);
    Console.Out.WriteLine(output.ReadToEnd().Trim());
    var outcome = child.Report.Of(ContainedLimit.DiesWithParent)!;
    Console.Out.WriteLine($"{outcome.Status}: {outcome.Reason}");
    Console.Out.Flush();
    return 0;
}

static int Launch(int seconds)
{
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
    start.ArgumentList.Add("sleep");
    start.ArgumentList.Add(seconds.ToString());
    using var leaf = Process.Start(start)!;
    Console.Out.WriteLine(leaf.Id);
    Console.Out.Flush();
    return 0;
}

static int Orphan(int seconds)
{
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
    start.ArgumentList.Add("launch");
    start.ArgumentList.Add(seconds.ToString());
    using var middle = Process.Start(start)!;
    // One line only: the leaf inherits the pipe's write end, so reading to the end would wait for the leaf.
    var line = middle.StandardOutput.ReadLine();
    if (!middle.WaitForExit(TimeSpan.FromSeconds(20)))
    {
        Console.Error.WriteLine("orphan: the middle process did not exit within 20 seconds");
        return 3;
    }
    if (!int.TryParse(line, out var leaf))
    {
        Console.Error.WriteLine($"orphan: the middle process did not print the leaf's process id (it printed {(line is null ? "nothing" : $"\"{line}\"")}, exit code {middle.ExitCode})");
        return 3;
    }
    Console.Out.WriteLine(Environment.ProcessId);
    Console.Out.WriteLine(leaf);
    Console.Out.Flush();
    Thread.Sleep(TimeSpan.FromSeconds(seconds));
    return 0;
}

static int ReadGroup(string name, int? pid)
{
    var members = DetachedProcess.ReadGroup(name, pid);
    foreach (var id in members.ProcessIds)
    {
        Console.Out.WriteLine(id);
    }
    Console.Out.Flush();
    return members.Found ? 0 : 1;
}

static int EndGroup(string name, int? pid) => DetachedProcess.TryEndGroup(name, pid) ? 0 : 1;

static int Loopback(int count)
{
    Console.In.ReadLine();
    var timeout = (int)TimeSpan.FromSeconds(20).TotalMilliseconds;
    using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    listener.Start();
    using var client = new System.Net.Sockets.TcpClient { SendTimeout = timeout, ReceiveTimeout = timeout };
    client.Connect(System.Net.IPAddress.Loopback, ((System.Net.IPEndPoint)listener.LocalEndpoint).Port);
    using var server = listener.AcceptTcpClient();
    server.SendTimeout = timeout;
    server.ReceiveTimeout = timeout;
    var data = new byte[count];
    var stream = client.GetStream();
    stream.Write(data);
    var received = 0;
    var peer = server.GetStream();
    var buffer = new byte[8192];
    while (received < count)
    {
        var n = peer.Read(buffer, 0, Math.Min(buffer.Length, count - received));
        if (n == 0)
        {
            break;
        }
        peer.Write(buffer, 0, n);
        received += n;
    }
    var echoed = 0;
    while (echoed < received)
    {
        var n = stream.Read(buffer, 0, Math.Min(buffer.Length, received - echoed));
        if (n == 0)
        {
            break;
        }
        echoed += n;
    }
    return echoed == count ? 0 : 1;
}

static int Write(params string[] lines)
{
    foreach (var line in lines)
    {
        Console.Out.WriteLine(line);
    }
    Console.Out.Flush();
    return 0;
}

static int Cat()
{
    // Ends when the parent closes stdin (or, with no stdin, at once).
    Console.OpenStandardInput().CopyTo(Console.OpenStandardOutput());
    return 0;
}

static int Usage()
{
    Console.Error.WriteLine("usage: sleep <seconds> | alloc <MB> | parent <seconds> | hold <seconds> | cwd | env <NAME> | echo <args...> | cat | spawn <seconds> | both <out> <err> | loopback <bytes> | launch <seconds> | orphan <seconds> | read-group <name> [pid] | end-group <name> [pid] | stall <how> <moment> <seconds> | no-nesting <line>");
    return 2;
}

internal static class Native
{
    internal const int BasicUiRestrictions = 4; // JobObjectBasicUIRestrictions
    internal const uint LimitHandles = 1;       // JOB_OBJECT_UILIMIT_HANDLES

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool SetInformationJobObject(nint job, int informationClass, ref uint information, int size);
}
