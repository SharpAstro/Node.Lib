# SharpAstro.Node

The hosting pieces every per-user local node in SharpAstro shares, lifted out of tianwen and pilot (phase 6 of pilot v2's
design). Two packages:

```bash
dotnet add package SharpAstro.Node            # a client, or anything that only finds or locks the socket
dotnet add package SharpAstro.Node.Hosting    # the node process itself (ASP.NET Core)
```

Up to 1.6 they were `Node.Lib` and `Node.Lib.Hosting`, now deprecated in favour of these ids; the assemblies and the
`Node.Lib` namespaces kept their names. [SharpAstro.Node.Hosting](https://www.nuget.org/packages/SharpAstro.Node.Hosting) has its own page with a usage example.

| Package (assembly) | What | Depends on |
| --- | --- | --- |
| `SharpAstro.Node` (`Node.Lib`) | `NodeSocketLocation` (where an application's per-user socket and data folder are; `Resolve`, `TryGetNamed`, the `sun_path` limit, the lock path, the socket-connected HTTP handler, a listening probe) and `NodeLock` (one node per socket, cleared and bound only by its holder); `CircularBuffer<T>` (a lock-free ring of the most recent items, with how many were ever added, so a client asks for only what it lacks: a notification feed, a job's last lines); `LocalOnlyMode` (a process binds nothing but loopback and its socket: an app's environment variable or `--local-only`, decided once); `WebSocketEventQueue` (one event-stream client's bounded queue and its one sender: a write never waits, order holds, a stalled send ends and the client is dropped); `DetachedProcess` (in `Node.Lib.Processes`; starts a node so it outlives its client: on Windows it breaks away from the client's job, has no window and its own process group, and says whether it could, `OutlivesClient`; it takes `DetachedOptions` (an Idle or BelowNormal priority held on the whole tree, a group name, an output file), says what held in a `DetachedReport`, hands out its `Process`, `TryEndGroup` ends a named group from any process, and `ReadGroup` reads its member process ids (Windows: the job object's list, readable only while the direct child holds the job's name; Linux: the scope's cgroup.procs united with the members of the process group of a given process id; macOS: none) and the CPU time the group has used in all, ended processes included (`CpuTime`; Windows: the job object's accounting, gone with the job's name when the direct child exits; Linux: the scope's cgroup v2 `cpu.stat`, the scope's alone, so a `ContainedProcess` that moved to a scope of its own is not counted, and null on cgroup v1 or with only a process group; macOS: none); on Linux setsid and a systemd user scope, on macOS `taskpolicy -b`); `OwnProcess` (also in `Node.Lib.Processes`; reads how this process is contained by whoever started it, so no program carries job object or cgroup code of its own: `JobObject()` says whether it sits in a Windows job and whether that job kills on close (`OwnJobObject`: `LimitsRead`, `KillsOnClose`), null when it is in none or this is not Windows; `Cgroup()` is the text of `/proc/self/cgroup` on Linux, null elsewhere or unreadable); `ProcessIoAccounting` (also in `Node.Lib.Processes`; watches a running process and reads its OtherTransferCount through an anonymous Windows job, unavailable with a reason elsewhere); `ContainedProcess` and `ProcessLimits` (also in `Node.Lib.Processes`; starts a child under stated limits: CPU, memory, background priority, idle priority, dies with its parent; the idle limit is a job priority-class limit on Windows, nice 19 and the idle I/O class on Linux, `taskpolicy -b` on macOS, and a priority limit never raises a process already lower; on Windows a job object, on Linux a systemd user scope with `setpriv`, `nice` and `ionice`, on macOS `taskpolicy`; its report says which limits held and which fell back; `Exited` and `WaitForExitAsync(CancellationToken)` wait for the child's exit from the launch's one exit task, safe with any number of waiters, where `Process.WaitForExitAsync` on its `Process` is not) | nothing |
| `SharpAstro.Node.Hosting` (`Node.Lib.Hosting`) | `NodeSocketHosting`: Kestrel on the socket the lock admits it to, owner-only on Unix, and `ListenOnNodeNetwork`, a TCP listen on every address that binds only when the process's `LocalOnlyMode` allows it and says whether it did; `NodeAccessGate`: seeing is free, commands need control (a node's `NodeAccessPolicy` says which route is open, a command or this machine's, and checks the grant), the socket passes untouched | ASP.NET Core |

A client takes `SharpAstro.Node` alone, so it never carries ASP.NET.

## Who uses it

- **pilot**: `Pilot.Contracts.NodeSocket` is pilot's names (`pilot2`, `PILOT_NODE_SOCKET`) over a
  `NodeSocketLocation`; the node takes the lock and hosting from here; `NodeHolder` says how a refused node asks the
  holder who it is; its client starts the node with `DetachedProcess`, and `--lan` listens through `ListenOnNodeNetwork`.
- **tianwen**: `TianWen.Hosting.Contracts.Api.NodeSocket` is its names over a `NodeSocketLocation` under its own data
  root (`() => TianWenDataRoot.Directory.FullName`); its clients ask `TryGetNamed`; the node takes the lock and hosting
  from here.
- pilot's `DetachedShell` moves onto `DetachedOptions`, `TryEndGroup` and `ProcessIoAccounting` in SharpAstro/pilot#1816.
- **ContainedProcess** is to replace pilot's `KillOnCloseJob`, tianwen's `AscomHostJob` and tianwen's workbench worker; each is its own flight in that repo.
- Both nodes' `EventHub`s put each client's events on a `WebSocketEventQueue` and keep their own policy: pilot resumes a
  dropped client from the last delta it applied, tianwen's resyncs by polling and keeps its two pools and presence.

## Next

Jobs stay each node's own: tianwen's are in-process work holding a device or a kind (a second start joins or is
refused), pilot's are processes queued by count and free memory. They share the model (a state, a step, an error, start
and end), not code. (The grants'
file store is LAN.Lib's `LanGrantFile`.)

## Build and test

```bash
dotnet build
dotnet test src/Node.Lib.Tests --filter "Category!=Integration"
dotnet test src/Node.Lib.Tests --filter "Category=Integration"   # real limits and processes, on demand
```
