using System.Diagnostics;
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
//   end-group <name> [pid]  calls DetachedProcess.TryEndGroup(name, pid); exits 0 when it ended a group, 1 when it did not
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

static int EndGroup(string name, int? pid) => DetachedProcess.TryEndGroup(name, pid) ? 0 : 1;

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
    Console.Error.WriteLine("usage: sleep <seconds> | alloc <MB> | parent <seconds> | hold <seconds> | cwd | env <NAME> | echo <args...> | cat | spawn <seconds> | both <out> <err> | end-group <name> [pid]");
    return 2;
}
