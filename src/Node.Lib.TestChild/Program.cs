using System.Diagnostics;
using Node.Lib.Processes;

// A helper for ContainedProcessIntegrationTests. Every mode ends by itself within its stated seconds; nothing spins.
//   sleep <seconds>   sleeps, then exits 0
//   alloc <MB>        commits and touches every page of N MB, sleeps a moment, exits 0 (a failed allocation exits 3)
//   parent <seconds>  starts a contained child in sleep mode, writes its pid to stdout, exits
return args switch
{
    ["sleep", var seconds] => Sleep(int.Parse(seconds)),
    ["alloc", var megabytes] => Allocate(int.Parse(megabytes)),
    ["parent", var seconds] => Parent(int.Parse(seconds)),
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

static int Usage()
{
    Console.Error.WriteLine("usage: sleep <seconds> | alloc <MB> | parent <seconds>");
    return 2;
}
