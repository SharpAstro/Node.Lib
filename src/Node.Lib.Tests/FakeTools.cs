using Node.Lib.Processes;

namespace Node.Lib.Tests;

/// <summary>A machine's tools as a test says them: what is on PATH, which files exist and read, and what each run prints. Shared by the Unix planning tests.</summary>
internal sealed class FakeTools : IUnixTools
{
    public HashSet<string> Path { get; init; } = ["systemd-run", "setpriv", "nice", "ionice"];
    public HashSet<string> Files { get; init; } = [];
    public Dictionary<string, ToolResult> Results { get; init; } = new()
    {
        ["systemd-run --user --scope --quiet true"] = new(true, 0, ""),
        ["systemd-run --user --scope --quiet --expand-environment=no true"] = new(true, 0, ""),
        ["setpriv --help"] = new(true, 0, "Usage: setpriv [options]\n --pdeathsig <keep|clear|<signame>>"),
    };
    /// <summary>Answers for a line, given in order, one per ask, before <see cref="Results"/> answers it: for a tool that answers differently the second time.</summary>
    public Dictionary<string, Queue<ToolResult>> Queued { get; init; } = [];
    public Dictionary<string, string> Texts { get; init; } = [];
    public Dictionary<string, string[]> Directories { get; init; } = [];
    public List<string> Ran { get; } = [];

    public bool OnPath(string tool) => Path.Contains(tool);
    public bool FileExists(string path) => Files.Contains(path);
    public string? ReadText(string path) => Texts.GetValueOrDefault(path);

    public IReadOnlyList<string> ListDirectory(string path) => Directories.GetValueOrDefault(path) ?? [];

    public ToolResult Run(string tool, params string[] arguments)
    {
        var line = string.Join(' ', [tool, .. arguments]);
        Ran.Add(line);
        if (Queued.TryGetValue(line, out var queue) && queue.Count > 0)
        {
            return queue.Dequeue();
        }
        return Results.TryGetValue(line, out var result) ? result : new ToolResult(false, -1, "not found");
    }
}
