# CLAUDE.md

`Node.Lib` holds the pieces every per-user local node in SharpAstro shares with its clients; `Node.Lib.Hosting` its
Kestrel side (the socket host and `ListenOnNodeNetwork`, the local-only-aware TCP listen). `Node.Lib` also holds
`DetachedProcess` (namespace `Node.Lib.Processes`), which starts a node so it outlives its client, and so needs `AllowUnsafeBlocks` for its Windows
`CreateProcessW` call. See `README.md` for what is in each and who uses them (pilot, tianwen). **That call is made in one place, `WindowsStart`, for
`ContainedProcess` too**: a child created suspended is born in a job that ends it with its starter until it is resumed, or a starter killed in
between leaves it suspended for ever.
`ContainedProcess` (same namespace, with `ProcessLimits`) starts a child under CPU, memory, background and idle priority and dies-with-parent
limits and reports which held; it is to replace pilot's `KillOnCloseJob` and tianwen's `AscomHostJob` and workbench worker.

Tests that need real limits or real processes carry `[Trait("Category", "Integration")]`; the CI test step leaves them out, except
four classes, each with real short-lived children that end by themselves and each in a CI step on both OSes:
`ContainedProcessExitTests` ("Test exit waits") and `ContainedProcessIdleTests` ("Test idle priority", read-backs of the idle class
and nice) and `DetachedProcessIntegrationTests` ("Test detached processes", a priority, a group and an output file on a real
child, and on Linux a scope, a group and an output file) and `SuspendedStartTests` (the same step, Windows only: a starter killed while its
child is suspended takes it along). `.github/workflows/integration.yml` (workflow_dispatch only, ubuntu and windows) runs all of them on demand.

**Which to use.** `DetachedProcess` when the child must outlive its starter (a node, a build job): it takes `DetachedOptions` (a priority,
Idle or BelowNormal, held on its whole tree; a group name another process ends with `DetachedProcess.TryEndGroup` or reads with `DetachedProcess.ReadGroup` (Windows: the job, only while the direct child holds its name; Linux: scope and process group; macOS: none; `CpuTime`, ended processes included, is the job's accounting on Windows, gone with the name, and the scope's cgroup v2 `cpu.stat` on Linux, so not a `ContainedProcess` that moved to its own scope, and null on cgroup v1 or with only a process group; macOS has none); its output to a file),
reports what held in a `DetachedReport` and hands out the `Process`. `ContainedProcess` when the child is held down and dies with its parent
(CPU and memory caps). `OwnProcess` reads this process's own containment (`JobObject()`: in a Windows job, kills on close; `Cgroup()`: `/proc/self/cgroup` on Linux), so job object and cgroup code stays in Node.Lib (SharpAstro/.github#19). `ProcessIoAccounting` reads the I/O of a running process (Windows: an anonymous nested job, OtherTransferCount; elsewhere
it says unavailable).

## Build & test

```bash
dotnet build
dotnet test src/Node.Lib.Tests
dotnet test src/Node.Lib.Tests --filter "FullyQualifiedName~NodeLibTests.OneNodeHoldsTheLock"
```

Tests are xunit.v3 with Shouldly. Package versions are central (`Directory.Packages.props`).

## Versioning

`VersionMajorMinor` in the repo-root `Directory.Build.props` is the one place `MAJOR.MINOR` is written; CI reads it
back and appends the run number. Minor for an addition, major for a breaking change. **Merging to `main` publishes**
both packages to nuget.org, through trusted publishing (nuget.org's policy for this repo and `dotnet.yml`).

## Consumers

pilot and tianwen, and any library change is built against both before it is called done
(`.github/docs/framework-consumers.md` in the org's `.github` repo).
