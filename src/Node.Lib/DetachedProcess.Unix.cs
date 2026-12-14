using System.Diagnostics;

namespace Node.Lib.Processes;

// The Linux and macOS half of DetachedProcess. What to run and what to report is DetachedUnixPlanner's (pure, tested through a
// fake IUnixTools); this part probes the machine once and starts the planned argv.

public sealed partial class DetachedProcess
{
    private static readonly SystemUnixTools SystemTools = new();
    private static readonly ContainmentOsKind UnixOs = OperatingSystem.IsMacOS() ? ContainmentOsKind.MacOS : ContainmentOsKind.Linux;

    // Probed once per process: the scope probe runs systemd-run, so it is made only when a group is first asked for.
    private static readonly Lazy<DetachedUnixTools> CheapTools = new(() => DetachedUnixPlanner.Probe(SystemTools, UnixOs, probeScope: false));
    private static readonly Lazy<DetachedUnixTools> ScopeTools = new(() => DetachedUnixPlanner.Probe(SystemTools, UnixOs, probeScope: true));

    private static DetachedProcess StartOnUnix(string path, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string?> environment, DetachedOptions options)
    {
        // A plain start probes nothing and wraps nothing; a scope is probed only for a group.
        var tools = !options.AsksAnything ? new DetachedUnixTools { Os = UnixOs } : options.GroupName is not null ? ScopeTools.Value : CheapTools.Value;
        var plan = DetachedUnixPlanner.Plan(options, tools, path, arguments);

        var start = new ProcessStartInfo(plan.Program)
        {
            UseShellExecute = false,
            WorkingDirectory = workingDirectory,
        };
        foreach (var argument in plan.Arguments)
        {
            start.ArgumentList.Add(argument);
        }
        foreach (var (name, value) in environment)
        {
            if (value is null)
            {
                start.Environment.Remove(name);
            }
            else
            {
                start.Environment[name] = value;
            }
        }

        var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {path}");
        return new DetachedProcess(process.Id, outlivesClient: true, process, plan.Report);
    }

    private static bool TryEndGroupOnUnix(string name, int? processId) =>
        DetachedUnixPlanner.EndGroup(SystemTools, UnixOs, name, processId);

    // A placeholder: the next leg reads the scope's cgroup.procs and the process group.
    private static DetachedGroupMembers ReadGroupOnUnix(string name, int? processId) =>
        DetachedPlanning.UnixGroupNotRead();
}
