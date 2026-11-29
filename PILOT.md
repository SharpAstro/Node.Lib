# PILOT.md

What a plane can and cannot do in this repo. The node quotes this page whole into the planner, worker and reviewer
briefs, so it stays short. `CLAUDE.md` holds the architecture and conventions; this page holds only what a flight
needs to plan, build, check and land.

## What a plane can and cannot do

- A plane is a git worktree at `<repo>/.claude/worktrees/<code>` on `flight/<code>`. Work and commit only there. Do not
  push, open a PR or merge; the controller lands the flight. Leave nothing uncommitted, and put scratch output
  outside the plane.
- Node.Lib has no sibling dependencies, so a plane builds everything it needs. Its consumers (`pilot`, `tianwen`) cannot
  be built from a plane: a change's effect on a consumer is named in the leg's report, not checked, and a change a
  consumer must make is its own flight in that repo. A copy of code in a consumer that this repo now owns is deleted by
  that consumer's flight, not here.
- The code differs per operating system (`DetachedProcess.Windows.cs` and its Unix side). A plane runs on one OS; CI runs
  Windows and Linux. Keep each OS's decisions in a part a test can reach through a fake (what to call, what to fall back
  to, what to report), so the other OS's logic is tested on this one, and say in the leg's report which OS paths only CI
  ran.
- No network beyond loopback and the node socket. A test that needs a real process starts a short-lived one (the
  existing `DetachedProcessTests` shape) that ends by itself. **Nothing busy-spins**: a child that must look busy sleeps,
  every wait has a deadline, and nothing is left running when a test ends. A test that needs real limits (a memory or CPU
  cap, a systemd scope) is an integration test in its own `[Trait("Category", "Integration")]`, out of the default run,
  and skips when the OS cannot apply the limit, saying why.
- Never wait with a job that sleeps or polls: use `pilot leg wait --for-file <path>` and end the turn. Long builds
  and test runs go through `pilot run -- <command>`. The machine is shared, so a job may wait its turn first.

## Build and check

Always `-c Release`, as CI does. Run from the repo root.

```bash
dotnet build Node.Lib.slnx -c Release
dotnet test src/Node.Lib.Tests -c Release --no-build --filter "FullyQualifiedName~<Name>"
```

- Tests are xunit.v3 with Shouldly on the VSTest runner (`Microsoft.NET.Test.Sdk`), not Microsoft.Testing.Platform:
  `--filter` and `--logger` work as usual. The whole suite is CI's; a leg runs the tests of its change by `--filter`.
- Nothing here waits on time yet. New code that does takes an injected `TimeProvider`, and its test drives it with
  `FakeTimeProvider.Advance` (`Microsoft.Extensions.TimeProvider.Testing`, added to `Directory.Packages.props` when
  first needed), never a real delay.
- An async test passes `TestContext.Current.CancellationToken`.

## Compatibility and release

- **Merging to `main` publishes** both packages (`Node.Lib`, `Node.Lib.Hosting`) to nuget.org, as
  `X.Y.<run><attempt>`. There is no separate release step, so what lands on main ships.
- A flight that adds API bumps `VersionMajorMinor` in the root `Directory.Build.props` (additive is a minor, a break is
  a major) and, in the SAME commit, adds its release note to the `env:` comment block of `.github/workflows/dotnet.yml`
  (newest last): what changed, what is not included, and any behaviour change said plainly.
- Consumers compile against the published package, so a binary break is a real break even when every caller still
  compiles (a defaulted parameter added to a public record's constructor is one). `Node.Lib` stays free of ASP.NET: a
  client takes it alone; anything that needs Kestrel goes in `Node.Lib.Hosting`.
- AOT and trimming must stay clean (`IsAotCompatible`, `IsTrimmable`): no reflection, and native calls through
  `LibraryImport` (source-generated marshalling), never `DllImport`.

## How a flight merges

- main has no merge queue, but its ruleset requires **linear history** and refuses force pushes, so a PR lands by
  squash or rebase, never as a merge commit. Take main by a merge (`git fetch origin`, `git merge origin/main`), never
  a rebase, and never push with `--force`. A merge that resolved a conflict cannot be rebased onto main; say so in the
  leg's report, so the PR lands squashed.
- Keep a flight's commits few and each one whole.

## Writing

No em-dashes, and no `--` in their place: a full stop, a comma, a semicolon or parentheses. This holds for prose,
comments and commit messages.
