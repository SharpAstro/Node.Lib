using System.Globalization;
using Node.Lib.Processes;
using Shouldly;
using Xunit;

namespace Node.Lib.Tests;

/// <summary>
/// The decisions of a Windows detached start (flags, the class to apply, what the report says), with no real process and on
/// every OS: each fallback and its reason is reached through the facts a start would have met.
/// </summary>
public sealed class DetachedPlanningTests
{
    private static readonly DetachedOptions Plain = new();
    private static readonly DetachedOptions Idle = new() { Priority = DetachedPriority.Idle };
    private static readonly DetachedOptions Below = new() { Priority = DetachedPriority.BelowNormal };
    private static readonly DetachedOptions Group = new() { GroupName = "g" };
    private static readonly DetachedOptions Output = new() { OutputPath = "out.log" };

    /// <summary>Every step met went well: a job made, joined, limited, read back at idle, handle copied, file opened.</summary>
    private static DetachedFacts Good(uint readBack = WindowsPriorityClass.Idle) => new()
    {
        ClassBefore = WindowsPriorityClass.Normal,
        JobMade = true,
        Assigned = true,
        LimitSet = true,
        ClassReadBack = readBack,
        Duplicated = true,
        OutputOpened = true,
    };

    // Flags

    [Fact]
    public void APlainStartIsNotSuspendedAndHasNoStartupAttributes()
    {
        var flags = DetachedPlanning.Flags(Plain, breakaway: true);
        (flags & DetachedPlanning.CreateSuspended).ShouldBe(0u);
        (flags & DetachedPlanning.ExtendedStartupInfoPresent).ShouldBe(0u);
        (flags & DetachedPlanning.CreateBreakawayFromJob).ShouldNotBe(0u);
        (flags & DetachedPlanning.CreateNoWindow).ShouldNotBe(0u);
        (flags & DetachedPlanning.CreateNewProcessGroup).ShouldNotBe(0u);
        (flags & DetachedPlanning.CreateUnicodeEnvironment).ShouldNotBe(0u);
    }

    [Fact]
    public void WithoutBreakawayTheFlagIsLeftOut()
    {
        (DetachedPlanning.Flags(Plain, breakaway: false) & DetachedPlanning.CreateBreakawayFromJob).ShouldBe(0u);
    }

    [Theory]
    [InlineData(DetachedPriority.Idle)]
    [InlineData(DetachedPriority.BelowNormal)]
    public void APriorityOrAGroupSuspendsTheChildSoItIsBoundBeforeItRuns(DetachedPriority priority)
    {
        (DetachedPlanning.Flags(new DetachedOptions { Priority = priority }, breakaway: true) & DetachedPlanning.CreateSuspended).ShouldNotBe(0u);
        (DetachedPlanning.Flags(Group, breakaway: true) & DetachedPlanning.CreateSuspended).ShouldNotBe(0u);
    }

    [Fact]
    public void OutputAloneNeedsStartupAttributesButNoSuspendOrJob()
    {
        var flags = DetachedPlanning.Flags(Output, breakaway: true);
        (flags & DetachedPlanning.ExtendedStartupInfoPresent).ShouldNotBe(0u);
        (flags & DetachedPlanning.CreateSuspended).ShouldBe(0u);
        DetachedPlanning.NeedsJob(Output).ShouldBeFalse();
    }

    [Fact]
    public void NoCombinationOfOptionsPutsAPriorityClassInTheCreationFlags()
    {
        uint[] classes = [WindowsPriorityClass.Idle, WindowsPriorityClass.BelowNormal, WindowsPriorityClass.Normal, WindowsPriorityClass.AboveNormal, WindowsPriorityClass.High, WindowsPriorityClass.Realtime];
        var everything = new DetachedOptions { Priority = DetachedPriority.Idle, GroupName = "g", OutputPath = "o" };
        foreach (var options in new[] { Plain, Idle, Below, Group, Output, everything })
        {
            foreach (var breakaway in new[] { true, false })
            {
                var flags = DetachedPlanning.Flags(options, breakaway);
                foreach (var priorityClass in classes)
                {
                    (flags & priorityClass).ShouldBe(0u, $"{options} breakaway {breakaway} carries class 0x{priorityClass:X}");
                }
            }
        }
    }

    [Fact]
    public void OnlyAPriorityOrAGroupNeedsAJob()
    {
        DetachedPlanning.NeedsJob(Plain).ShouldBeFalse();
        DetachedPlanning.NeedsJob(Idle).ShouldBeTrue();
        DetachedPlanning.NeedsJob(Below).ShouldBeTrue();
        DetachedPlanning.NeedsJob(Group).ShouldBeTrue();
    }

    // The class to apply

    [Fact]
    public void NormalAsksNoClass()
    {
        DetachedPlanning.AskedClass(DetachedPriority.Normal).ShouldBeNull();
        DetachedPlanning.ClassToApply(Plain, WindowsPriorityClass.Normal).ShouldBeNull();
    }

    [Theory]
    [InlineData(WindowsPriorityClass.Normal, WindowsPriorityClass.Idle)]
    [InlineData(WindowsPriorityClass.High, WindowsPriorityClass.Idle)]
    [InlineData(WindowsPriorityClass.Idle, WindowsPriorityClass.Idle)]
    [InlineData(WindowsPriorityClass.BelowNormal, WindowsPriorityClass.Idle)]
    public void IdleLowersAndNeverRaises(uint current, uint expected)
    {
        DetachedPlanning.ClassToApply(Idle, current).ShouldBe(expected);
    }

    [Theory]
    [InlineData(WindowsPriorityClass.Normal, WindowsPriorityClass.BelowNormal)]
    [InlineData(WindowsPriorityClass.AboveNormal, WindowsPriorityClass.BelowNormal)]
    [InlineData(WindowsPriorityClass.BelowNormal, WindowsPriorityClass.BelowNormal)]
    [InlineData(WindowsPriorityClass.Idle, WindowsPriorityClass.Idle)]
    public void BelowNormalAppliesTheLowerOfTheTwo(uint current, uint expected)
    {
        DetachedPlanning.ClassToApply(Below, current).ShouldBe(expected);
    }

    [Fact]
    public void AnUnreadClassApplyTheAskedOne()
    {
        DetachedPlanning.ClassToApply(Idle, null).ShouldBe(WindowsPriorityClass.Idle);
        DetachedPlanning.ClassToApply(Below, null).ShouldBe(WindowsPriorityClass.BelowNormal);
    }

    // The report

    [Fact]
    public void APlainStartReportsBreakawayAlone()
    {
        var report = DetachedPlanning.PlainReport(breakawayRefused: false);
        report.Outcomes.Length.ShouldBe(1);
        report.Of(DetachedHold.Breakaway)!.Status.ShouldBe(LimitStatus.Applied);
    }

    [Fact]
    public void ARefusedBreakawayIsNotAppliedAndSaysThePriceOfIt()
    {
        var outcome = DetachedPlanning.PlainReport(breakawayRefused: true).Of(DetachedHold.Breakaway)!;
        outcome.Status.ShouldBe(LimitStatus.NotApplied);
        outcome.Reason!.ShouldContain("ends with it");
    }

    [Fact]
    public void WithNoOptionAskedTheReportIsBreakawayAlone()
    {
        var report = DetachedPlanning.Report(Plain, Good());
        report.Outcomes.Length.ShouldBe(1);
        report.Of(DetachedHold.Priority).ShouldBeNull();
        report.Of(DetachedHold.Group).ShouldBeNull();
        report.Of(DetachedHold.Output).ShouldBeNull();
    }

    [Fact]
    public void ARefusedBreakawayIsInTheReportOfAnOptionedStart()
    {
        DetachedPlanning.Report(Idle, Good() with { BreakawayRefused = true }).Of(DetachedHold.Breakaway)!.Status.ShouldBe(LimitStatus.NotApplied);
    }

    [Fact]
    public void AHeldPriorityWithAJobLimitIsAppliedOnTheWholeTree()
    {
        var outcome = DetachedPlanning.Report(Idle, Good()).Of(DetachedHold.Priority)!;
        outcome.Status.ShouldBe(LimitStatus.Applied);
        outcome.Reason!.ShouldContain("whole tree");
    }

    [Fact]
    public void ABelowNormalAskedOfAChildReadBackAtIdleIsApplied()
    {
        // The class was already lower: it is kept, and that holds.
        DetachedPlanning.Report(Below, Good(WindowsPriorityClass.Idle)).Of(DetachedHold.Priority)!.Status.ShouldBe(LimitStatus.Applied);
    }

    [Theory]
    [InlineData("job")]
    [InlineData("assign")]
    [InlineData("limit")]
    public void APriorityHeldOnTheProcessAloneIsAppliedAndSaysItDoesNotCoverTheTree(string failed)
    {
        var facts = failed switch
        {
            "job" => Good() with { JobMade = false, Assigned = false, LimitSet = false, JobError = "CreateJobObjectW failed: no" },
            "assign" => Good() with { Assigned = false, AssignError = "AssignProcessToJobObject failed: no" },
            _ => Good() with { LimitSet = false, LimitError = "SetInformationJobObject(extended limits) failed: no" },
        };
        var outcome = DetachedPlanning.Report(Idle, facts).Of(DetachedHold.Priority)!;
        outcome.Status.ShouldBe(LimitStatus.Applied);
        outcome.Reason!.ShouldContain("process alone");
        outcome.Reason!.ShouldContain("failed: no");
    }

    [Fact]
    public void APriorityThatDidNotHoldIsNotAppliedAndNamesTheClassSeen()
    {
        var outcome = DetachedPlanning.Report(Idle, Good(WindowsPriorityClass.Normal)).Of(DetachedHold.Priority)!;
        outcome.Status.ShouldBe(LimitStatus.NotApplied);
        outcome.Reason!.ShouldContain("normal");
        outcome.Reason!.ShouldContain("idle");
    }

    [Fact]
    public void AnUnreadClassIsNotApplied()
    {
        var outcome = DetachedPlanning.Report(Idle, Good() with { ClassReadBack = null }).Of(DetachedHold.Priority)!;
        outcome.Status.ShouldBe(LimitStatus.NotApplied);
        outcome.Reason!.ShouldContain("unreadable");
    }

    [Fact]
    public void ANotHeldPriorityAlsoSaysWhyTheJobFailed()
    {
        var facts = Good(WindowsPriorityClass.Normal) with { LimitSet = false, LimitError = "limit refused" };
        DetachedPlanning.Report(Idle, facts).Of(DetachedHold.Priority)!.Reason!.ShouldContain("limit refused");
    }

    [Fact]
    public void AGroupWithItsJobHandleInTheChildIsApplied()
    {
        var outcome = DetachedPlanning.Report(Group, Good()).Of(DetachedHold.Group)!;
        outcome.Status.ShouldBe(LimitStatus.Applied);
        outcome.Reason!.ShouldContain("\"g\"");
    }

    [Fact]
    public void AGroupWhoseJobCouldNotBeMadeIsNotApplied()
    {
        var facts = Good() with { JobMade = false, Assigned = false, JobError = "CreateJobObjectW failed: denied" };
        var outcome = DetachedPlanning.Report(Group, facts).Of(DetachedHold.Group)!;
        outcome.Status.ShouldBe(LimitStatus.NotApplied);
        outcome.Reason.ShouldBe("CreateJobObjectW failed: denied");
    }

    [Fact]
    public void AGroupWhoseChildCouldNotJoinIsNotApplied()
    {
        var facts = Good() with { Assigned = false, AssignError = "AssignProcessToJobObject failed: nested" };
        DetachedPlanning.Report(Group, facts).Of(DetachedHold.Group)!.Reason.ShouldBe("AssignProcessToJobObject failed: nested");
    }

    [Fact]
    public void AGroupWhoseHandleCouldNotBeCopiedIsNotAppliedBecauseTheNameWouldEndWithTheClient()
    {
        var facts = Good() with { Duplicated = false, DuplicateError = "DuplicateHandle failed: denied" };
        var outcome = DetachedPlanning.Report(Group, facts).Of(DetachedHold.Group)!;
        outcome.Status.ShouldBe(LimitStatus.NotApplied);
        outcome.Reason!.ShouldContain("end with this process");
        outcome.Reason!.ShouldContain("denied");
    }

    [Fact]
    public void AnOpenedOutputIsApplied()
    {
        var outcome = DetachedPlanning.Report(Output, Good()).Of(DetachedHold.Output)!;
        outcome.Status.ShouldBe(LimitStatus.Applied);
        outcome.Reason!.ShouldContain("out.log");
    }

    [Fact]
    public void AnOutputThatCouldNotBeOpenedIsNotAppliedWithItsReason()
    {
        var facts = Good() with { OutputOpened = false, OutputError = "CreateFileW(out.log) failed: no directory" };
        var outcome = DetachedPlanning.Report(Output, facts).Of(DetachedHold.Output)!;
        outcome.Status.ShouldBe(LimitStatus.NotApplied);
        outcome.Reason.ShouldBe("CreateFileW(out.log) failed: no directory");
    }

    [Fact]
    public void EveryAskedOptionIsInTheReportInOrder()
    {
        var all = new DetachedOptions { Priority = DetachedPriority.Idle, GroupName = "g", OutputPath = "o" };
        DetachedPlanning.Report(all, Good()).Outcomes.Select(o => o.Hold)
            .ShouldBe([DetachedHold.Breakaway, DetachedHold.Priority, DetachedHold.Group, DetachedHold.Output]);
    }

    [Fact]
    public void ASystemThatHoldsNothingSaysEachAskedOptionNotAvailable()
    {
        var all = new DetachedOptions { Priority = DetachedPriority.BelowNormal, GroupName = "g", OutputPath = "o" };
        var report = DetachedPlanning.NotAvailable(all, "not here");
        report.Outcomes.Select(o => (o.Hold, o.Status, o.Reason)).ShouldBe(
        [
            (DetachedHold.Priority, LimitStatus.NotAvailable, "not here"),
            (DetachedHold.Group, LimitStatus.NotAvailable, "not here"),
            (DetachedHold.Output, LimitStatus.NotAvailable, "not here"),
        ]);
        DetachedPlanning.NotAvailable(Plain, "not here").Outcomes.ShouldBeEmpty();
    }

    [Fact]
    public void OutcomesAndReportReadAsLines()
    {
        DetachedOutcome.Applied(DetachedHold.Group).ToString().ShouldBe("group: applied");
        DetachedOutcome.NotApplied(DetachedHold.Priority, "above").ToString().ShouldBe("priority: not applied (above)");
        DetachedOutcome.NotAvailable(DetachedHold.Scope, "no systemd").ToString().ShouldBe("scope: not available (no systemd)");
        DetachedOutcome.Applied(DetachedHold.Output).ToString().ShouldBe("output: applied");
        DetachedOutcome.Applied(DetachedHold.Breakaway).ToString().ShouldBe("breakaway: applied");

        var report = DetachedPlanning.Report(Group, Good());
        report.Describe().ShouldBe($"breakaway: applied{Environment.NewLine}{report.Of(DetachedHold.Group)}");
        report.ToString().ShouldBe(report.Describe());
        report.Of(DetachedHold.Scope).ShouldBeNull();
    }

    // The options

    [Fact]
    public void DefaultOptionsAskNothingAndAreValid()
    {
        Plain.AsksAnything.ShouldBeFalse();
        Plain.Validate();
        Idle.AsksAnything.ShouldBeTrue();
        Group.AsksAnything.ShouldBeTrue();
        Output.AsksAnything.ShouldBeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("a\\b")]
    public void ABadGroupNameIsRefused(string name)
    {
        Should.Throw<ArgumentException>(() => new DetachedOptions { GroupName = name }.Validate());
    }

    [Fact]
    public void ATooLongGroupNameAndABadOutputPathAndAnUndefinedPriorityAreRefused()
    {
        Should.Throw<ArgumentException>(() => new DetachedOptions { GroupName = new string('x', 201) }.Validate());
        Should.Throw<ArgumentException>(() => new DetachedOptions { OutputPath = "" }.Validate());
        Should.Throw<ArgumentOutOfRangeException>(() => new DetachedOptions { Priority = (DetachedPriority)9 }.Validate());
    }

    // ---- Linux and macOS: the argv and the report, through a fake IUnixTools ----

    private static readonly string[] Command = ["/opt/app/run", "--flag", "a b; rm -rf /", "$(x)"];

    private static FakeTools Linux(bool systemdRun = true, bool setsid = true, bool nice = true, bool ionice = true, bool bash = true, bool scope = true, bool noExpand = true)
    {
        var tools = new FakeTools { Path = [] };
        if (systemdRun) { tools.Path.Add("systemd-run"); }
        if (setsid) { tools.Path.Add("setsid"); }
        if (nice) { tools.Path.Add("nice"); }
        if (ionice) { tools.Path.Add("ionice"); }
        if (bash) { tools.Files.Add("/bin/bash"); }
        if (!scope)
        {
            tools.Results["systemd-run --user --scope --quiet true"] = new(true, 1, "Failed to connect to bus: No medium found\n");
        }
        if (!noExpand)
        {
            tools.Results["systemd-run --user --scope --quiet --expand-environment=no true"] = new(true, 2, "unknown option");
        }
        return tools;
    }

    private static DetachedUnixPlan PlanLinux(DetachedOptions options, FakeTools tools, bool probeScope = true) =>
        DetachedUnixPlanner.Plan(options, DetachedUnixPlanner.Probe(tools, ContainmentOsKind.Linux, probeScope), Command[0], Command[1..]);

    private static string[] Argv(DetachedUnixPlan plan) => [plan.Program, .. plan.Arguments];

    [Fact]
    public void WithNoOptionTheArgvIsTheCommandAloneOnEveryUnix()
    {
        foreach (var os in new[] { ContainmentOsKind.Linux, ContainmentOsKind.MacOS })
        {
            var plan = DetachedUnixPlanner.Plan(Plain, DetachedUnixPlanner.Probe(Linux(), os, false), Command[0], Command[1..]);
            Argv(plan).ShouldBe(Command);
            plan.Report.Outcomes.ShouldBeEmpty();
        }
    }

    [Fact]
    public void LinuxIdleIsSetsidNiceNineteenAndIoniceThenTheCommand()
    {
        var plan = PlanLinux(Idle, Linux());
        Argv(plan).ShouldBe(["setsid", "nice", "-n", "19", "ionice", "-c3", .. Command]);
        plan.Report.Of(DetachedHold.Priority)!.Status.ShouldBe(LimitStatus.Applied);
        plan.Report.Of(DetachedHold.Breakaway)!.Status.ShouldBe(LimitStatus.Applied);
        plan.Report.Of(DetachedHold.Scope).ShouldBeNull("no group was asked, so no scope is");
    }

    [Fact]
    public void LinuxBelowNormalIsNiceTenAndNoIonice()
    {
        Argv(PlanLinux(Below, Linux())).ShouldBe(["setsid", "nice", "-n", "10", .. Command]);
    }

    [Fact]
    public void WithoutNiceThePriorityIsNotAvailableAndWithoutIoniceItIsCpuOnly()
    {
        var noNice = PlanLinux(Idle, Linux(nice: false));
        Argv(noNice).ShouldBe(["setsid", .. Command]);
        noNice.Report.Of(DetachedHold.Priority)!.Status.ShouldBe(LimitStatus.NotAvailable);
        noNice.Report.Of(DetachedHold.Priority)!.Reason!.ShouldContain("nice is not installed");

        var noIonice = PlanLinux(Idle, Linux(ionice: false));
        Argv(noIonice).ShouldBe(["setsid", "nice", "-n", "19", .. Command]);
        noIonice.Report.Of(DetachedHold.Priority)!.Status.ShouldBe(LimitStatus.Applied);
        noIonice.Report.Of(DetachedHold.Priority)!.Reason!.ShouldContain("ionice is not installed");
    }

    [Fact]
    public void AGroupWithAScopeRunsUnderSystemdRunNamedAfterTheGroup()
    {
        var plan = PlanLinux(new DetachedOptions { GroupName = "my group/1", Priority = DetachedPriority.Idle }, Linux());
        Argv(plan).ShouldBe(["systemd-run", "--user", "--scope", "--quiet", "--collect", "--unit=my_group_1", "--expand-environment=no",
            "setsid", "nice", "-n", "19", "ionice", "-c3", .. Command]);
        plan.Unit.ShouldBe("my_group_1");
        plan.Report.Of(DetachedHold.Scope)!.Status.ShouldBe(LimitStatus.Applied);
        plan.Report.Of(DetachedHold.Group)!.Status.ShouldBe(LimitStatus.Applied);
    }

    [Theory]
    [InlineData("plain-name_1.x:y", "plain-name_1.x:y")]
    [InlineData("a b", "a_b")]
    [InlineData("a/b\\c@d", "a_b_c_d")]
    [InlineData("naïve", "na_ve")]
    public void TheScopeUnitMakesEveryCharacterSystemdDoesNotAllowAnUnderscore(string group, string unit) =>
        DetachedUnixPlanner.ScopeUnit(group).ShouldBe(unit);

    [Fact]
    public void WithNoUserManagerTheScopeIsNotAvailableWithTheProbesReasonAndTheGroupFallsBackToTheSession()
    {
        var plan = PlanLinux(Group, Linux(scope: false));
        Argv(plan).ShouldBe(["setsid", .. Command], "no systemd-run in the argv when no scope works");
        plan.Unit.ShouldBeNull();
        var scope = plan.Report.Of(DetachedHold.Scope)!;
        scope.Status.ShouldBe(LimitStatus.NotAvailable);
        scope.Reason!.ShouldContain("Failed to connect to bus");
        plan.Report.Of(DetachedHold.Group)!.Status.ShouldBe(LimitStatus.Applied);
        plan.Report.Of(DetachedHold.Group)!.Reason!.ShouldContain("process group");
    }

    [Fact]
    public void WithoutSystemdRunTheScopeReasonSaysSo()
    {
        var plan = PlanLinux(Group, Linux(systemdRun: false));
        plan.Report.Of(DetachedHold.Scope)!.Reason.ShouldBe("systemd-run is not installed");
    }

    [Fact]
    public void WithoutSetsidAndWithoutAScopeTheGroupIsNotAvailableAndBreakawayIsNotApplied()
    {
        var plan = PlanLinux(Group, Linux(setsid: false, scope: false));
        Argv(plan).ShouldBe(Command);
        plan.Report.Of(DetachedHold.Group)!.Status.ShouldBe(LimitStatus.NotAvailable);
        plan.Report.Of(DetachedHold.Breakaway)!.Status.ShouldBe(LimitStatus.NotApplied);
    }

    [Fact]
    public void WithoutSetsidAScopeStillTakesTheGroup()
    {
        Argv(PlanLinux(Group, Linux(setsid: false))).ShouldBe(["systemd-run", "--user", "--scope", "--quiet", "--collect", "--unit=g", "--expand-environment=no", .. Command]);
    }

    [Fact]
    public void TheScopeIsProbedOnlyWhenAGroupIsAsked()
    {
        var tools = Linux();
        DetachedUnixPlanner.Probe(tools, ContainmentOsKind.Linux, probeScope: false).ScopeWorks.ShouldBeFalse();
        tools.Ran.ShouldBeEmpty();
        DetachedUnixPlanner.Probe(tools, ContainmentOsKind.Linux, probeScope: true).ScopeWorks.ShouldBeTrue();
        tools.Ran.ShouldBe(["systemd-run --user --scope --quiet true", "systemd-run --user --scope --quiet --expand-environment=no true"]);
    }

    [Fact]
    public void AnOlderSystemdThatDoesNotKnowTheFlagGetsNoFlag()
    {
        var plan = PlanLinux(Group, Linux(noExpand: false));
        Argv(plan).ShouldNotContain("--expand-environment=no");
        plan.Report.Of(DetachedHold.Scope)!.Status.ShouldBe(LimitStatus.Applied);
    }

    [Fact]
    public void ADollarBraceInTheCommandOrTheOutputPathStaysOneUntouchedArgumentUnderAScope()
    {
        var plan = DetachedUnixPlanner.Plan(new DetachedOptions { GroupName = "g", OutputPath = "/tmp/${HOME}/o" },
            DetachedUnixPlanner.Probe(Linux(), ContainmentOsKind.Linux, true), "/bin/${X}", ["--a=${Y}"]);
        var argv = Argv(plan);
        argv.ShouldContain("--expand-environment=no");
        argv.ShouldContain("/tmp/${HOME}/o");
        argv.ShouldContain("/bin/${X}");
        argv.ShouldContain("--a=${Y}");
        argv.Select(a => a.Contains("${HOME}") || a.Contains("${X}") || a.Contains("${Y}")).Count(x => x).ShouldBe(3);
    }

    [Fact]
    public void OutputAddsABashPreludeWithTheFileAndTheCommandAsArguments()
    {
        var plan = PlanLinux(new DetachedOptions { OutputPath = "/tmp/out; evil.log" }, Linux());
        var argv = Argv(plan);
        argv.Take(5).ShouldBe(["setsid", "/bin/bash", "-c", DetachedUnixPlanner.Prelude(bash: true), "sh"]);
        argv.Skip(5).ShouldBe(["/tmp/out; evil.log", .. Command]);
        argv[3].ShouldContain("/proc/self/fd/*");
        argv[3].ShouldContain("exec </dev/null >\"$out\" 2>&1; exec \"$@\"");
        plan.Report.Of(DetachedHold.Output)!.Status.ShouldBe(LimitStatus.Applied);
    }

    [Fact]
    public void WithoutBashThePreludeIsPlainShClosingDescriptorsThreeToNine()
    {
        var argv = Argv(PlanLinux(Output, Linux(bash: false)));
        argv.Skip(1).Take(2).ShouldBe(["/bin/sh", "-c"]);
        argv[3].ShouldContain("3 4 5 6 7 8 9");
        argv[3].ShouldNotContain("/proc/self/fd");
    }

    [Fact]
    public void TheCommandAndItsArgumentsAreNeverSplicedIntoShellText()
    {
        var plan = PlanLinux(new DetachedOptions { OutputPath = "o.log", Priority = DetachedPriority.Idle, GroupName = "g" }, Linux());
        var argv = Argv(plan);
        foreach (var part in Command.Append("o.log"))
        {
            argv.ShouldContain(part, "each is its own argument");
            argv.Where(a => a != part && a.Contains(part)).ShouldBeEmpty("and appears in no other argument, the shell script included");
        }
        DetachedUnixPlanner.Prelude(true).ShouldNotContain("opt");
    }

    [Fact]
    public void EveryWrapperComesInPilotsOrderScopeSetsidNiceIoniceShellCommand()
    {
        var argv = Argv(PlanLinux(new DetachedOptions { GroupName = "g", Priority = DetachedPriority.Idle, OutputPath = "o" }, Linux()));
        string[] expected = ["systemd-run", "setsid", "nice", "ionice", "/bin/bash", "/opt/app/run"];
        expected.Select(e => Array.IndexOf(argv, e)).ShouldBe(expected.Select(e => Array.IndexOf(argv, e)).Order());
        expected.ShouldAllBe(e => Array.IndexOf(argv, e) >= 0);
    }

    [Fact]
    public void MacTakesTaskpolicyForEitherPriorityAndHasNoGroup()
    {
        var tools = new FakeTools { Path = ["taskpolicy"] };
        foreach (var priority in new[] { DetachedPriority.Idle, DetachedPriority.BelowNormal })
        {
            var plan = DetachedUnixPlanner.Plan(new DetachedOptions { Priority = priority, GroupName = "g" },
                DetachedUnixPlanner.Probe(tools, ContainmentOsKind.MacOS, true), Command[0], Command[1..]);
            Argv(plan).ShouldBe(["taskpolicy", "-b", .. Command]);
            plan.Report.Of(DetachedHold.Priority)!.Status.ShouldBe(LimitStatus.Applied);
            plan.Report.Of(DetachedHold.Group)!.Status.ShouldBe(LimitStatus.NotAvailable);
        }
        tools.Ran.ShouldBeEmpty("macOS runs no probe tool");
    }

    [Fact]
    public void MacWithoutTaskpolicyIsNotAvailableAndOutputStillGoesThroughThePrelude()
    {
        var plan = DetachedUnixPlanner.Plan(new DetachedOptions { Priority = DetachedPriority.Idle, OutputPath = "o" },
            DetachedUnixPlanner.Probe(new FakeTools { Path = [] }, ContainmentOsKind.MacOS, false), Command[0], Command[1..]);
        plan.Report.Of(DetachedHold.Priority)!.Status.ShouldBe(LimitStatus.NotAvailable);
        Argv(plan).Take(3).ShouldBe(["/bin/sh", "-c", DetachedUnixPlanner.Prelude(bash: false)]);
    }

    [Fact]
    public void TheScopeProbeKeepsItsOutputAsTheReason()
    {
        UnixProbe.ScopeProbe(new FakeTools { Path = [] }).ShouldBe((false, "systemd-run is not installed"));
        var failed = new FakeTools { Results = { ["systemd-run --user --scope --quiet true"] = new(true, 1, "no bus\n") } };
        UnixProbe.ScopeProbe(failed).Reason.ShouldBe("systemd-run --user --scope failed (exit code 1): no bus");
        var cannotStart = new FakeTools { Results = { ["systemd-run --user --scope --quiet true"] = new(false, -1, "denied") } };
        UnixProbe.ScopeProbe(cannotStart).Reason.ShouldBe("systemd-run could not be started: denied");
        UnixProbe.ScopeProbe(new FakeTools()).ShouldBe((true, null));
    }

    // ---- Ending a group on Unix ----

    private static FakeTools Ends(params (string Line, int Exit)[] results)
    {
        var tools = new FakeTools();
        foreach (var (line, exit) in results)
        {
            tools.Results[line] = new ToolResult(true, exit, "");
        }
        return tools;
    }

    [Fact]
    public void EndingAGroupKillsItsScopeUnitFirstAndStopsThere()
    {
        var tools = Ends(("systemctl --user kill --signal=KILL my_group.scope", 0));
        DetachedUnixPlanner.EndGroup(tools, ContainmentOsKind.Linux, "my group", 4242).ShouldBeTrue();
        tools.Ran.ShouldBe(["systemctl --user kill --signal=KILL my_group.scope"]);
    }

    [Fact]
    public void WithNoScopeUnitTheProcessGroupOfThePidIsKilled()
    {
        var tools = Ends(("systemctl --user kill --signal=KILL g.scope", 5), ("kill -KILL -- -4242", 0));
        DetachedUnixPlanner.EndGroup(tools, ContainmentOsKind.Linux, "g", 4242).ShouldBeTrue();
        tools.Ran.ShouldBe(["systemctl --user kill --signal=KILL g.scope", "kill -KILL -- -4242"]);
    }

    [Fact]
    public void WhenNeitherIsThereEndingAGroupIsFalse()
    {
        var tools = Ends(("systemctl --user kill --signal=KILL g.scope", 5), ("kill -KILL -- -4242", 1));
        DetachedUnixPlanner.EndGroup(tools, ContainmentOsKind.Linux, "g", 4242).ShouldBeFalse();
        DetachedUnixPlanner.EndGroup(Ends(("systemctl --user kill --signal=KILL g.scope", 5)), ContainmentOsKind.Linux, "g", null).ShouldBeFalse();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(-5)]
    public void AProcessIdThatCouldNameEveryProcessIsNeverKilledAsAGroup(int pid)
    {
        var tools = Ends(("systemctl --user kill --signal=KILL g.scope", 5), ($"kill -KILL -- -{pid}", 0));
        DetachedUnixPlanner.EndGroup(tools, ContainmentOsKind.Linux, "g", pid).ShouldBeFalse();
        tools.Ran.ShouldNotContain(r => r.StartsWith("kill ", StringComparison.Ordinal));
    }

    [Fact]
    public void OnMacOSEndingAGroupRunsNothingAndIsFalse()
    {
        var tools = Ends(("systemctl --user kill --signal=KILL g.scope", 0));
        DetachedUnixPlanner.EndGroup(tools, ContainmentOsKind.MacOS, "g", 4242).ShouldBeFalse();
        tools.Ran.ShouldBeEmpty();
    }

    // Reading a group's members

    private static byte[] IdList(int pointerSize, uint assigned, uint listed, params ulong[] ids)
    {
        var buffer = new byte[8 + ids.Length * pointerSize];
        BitConverter.TryWriteBytes(buffer.AsSpan(0), assigned);
        BitConverter.TryWriteBytes(buffer.AsSpan(4), listed);
        for (var i = 0; i < ids.Length; i++)
        {
            if (pointerSize == 8)
            {
                BitConverter.TryWriteBytes(buffer.AsSpan(8 + i * 8), ids[i]);
            }
            else
            {
                BitConverter.TryWriteBytes(buffer.AsSpan(8 + i * 4), (uint)ids[i]);
            }
        }
        return buffer;
    }

    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    public void AnIdListIsDecodedSortedAndDistinctForEitherPointerSize(int pointerSize)
    {
        var buffer = IdList(pointerSize, 4, 4, 300, 7, 300, 42);
        DetachedPlanning.DecodeProcessIds(buffer, pointerSize).ShouldBe([7, 42, 300]);
        DetachedPlanning.AssignedProcessCount(buffer).ShouldBe(4);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    public void ATruncatedIdListYieldsOnlyTheIdsItHolds(int pointerSize)
    {
        // The header claims 5 listed, the buffer holds 2; and a count larger than the buffer never reads past it.
        DetachedPlanning.DecodeProcessIds(IdList(pointerSize, 9, 5, 11, 12), pointerSize).ShouldBe([11, 12]);
        var cut = IdList(pointerSize, 2, 2, 11, 12)[..^1];
        DetachedPlanning.DecodeProcessIds(cut, pointerSize).ShouldBe([11]);
    }

    [Fact]
    public void AShortOrEmptyBufferDecodesToNothing()
    {
        DetachedPlanning.DecodeProcessIds([], 8).ShouldBeEmpty();
        DetachedPlanning.DecodeProcessIds(new byte[7], 8).ShouldBeEmpty();
        DetachedPlanning.DecodeProcessIds(IdList(8, 0, 0), 8).ShouldBeEmpty();
        DetachedPlanning.AssignedProcessCount(new byte[3]).ShouldBe(0);
    }

    [Fact]
    public void APointerSizeThatIsNotFourOrEightIsRefused() =>
        Should.Throw<ArgumentOutOfRangeException>(() => DetachedPlanning.DecodeProcessIds(new byte[16], 2));

    [Fact]
    public void AListShorterThanTheJobHoldsIsNotComplete()
    {
        DetachedPlanning.IsCompleteIdList(IdList(8, 3, 2, 5, 6), 8).ShouldBeFalse();
        DetachedPlanning.IsCompleteIdList(IdList(8, 2, 2, 5, 6), 8).ShouldBeTrue();
        DetachedPlanning.IsCompleteIdList(new byte[4], 8).ShouldBeFalse();
    }

    [Fact]
    public void ContainsDoesNotRelyOnTheIdsBeingSorted()
    {
        var members = new DetachedGroupMembers { Found = true, ProcessIds = [9, 3, 7] };
        members.Contains(3).ShouldBeTrue();
        members.Contains(9).ShouldBeTrue();
        members.Contains(4).ShouldBeFalse();
    }

    [Fact]
    public void AProcessIdAloneFindsAGroupWhateverTheNameAndTheReasonSaysSo()
    {
        var tools = ScopeTools(cgroup: "");
        Process(tools, 500, "500 (setsid) S 1 500 500 0 -1");
        var members = DetachedUnixPlanner.ReadGroup(tools, ContainmentOsKind.Linux, "any-name", 500);
        members.Found.ShouldBeTrue();
        members.Reason.ShouldNotBeNull().ShouldContain("name was not checked");
    }

    [Fact]
    public void AJobThatCannotBeOpenedIsNotFoundWithItsReason()
    {
        var members = DetachedPlanning.WindowsGroupMembers(new DetachedGroupFacts { OpenError = "The system cannot find the file specified." });
        members.Found.ShouldBeFalse();
        members.ProcessIds.ShouldBeEmpty();
        members.Reason.ShouldNotBeNull().ShouldContain("could not be opened");
        members.Reason.ShouldContain("cannot find the file");
        members.Contains(1).ShouldBeFalse();
    }

    [Fact]
    public void AJobWhoseListWasRefusedIsNotFoundWithItsReason()
    {
        var members = DetachedPlanning.WindowsGroupMembers(new DetachedGroupFacts { Opened = true, QueryError = "Access is denied." });
        members.Found.ShouldBeFalse();
        members.Reason.ShouldNotBeNull().ShouldContain("could not be read");
        members.Reason.ShouldContain("Access is denied.");
    }

    [Fact]
    public void AJobWhoseIdsWereReadIsFoundAndContainsThem()
    {
        var members = DetachedPlanning.WindowsGroupMembers(new DetachedGroupFacts { Opened = true, Queried = true, ProcessIds = [5, 9] });
        members.Found.ShouldBeTrue();
        members.ProcessIds.ShouldBe([5, 9]);
        members.Contains(9).ShouldBeTrue();
        members.Contains(6).ShouldBeFalse();
        members.Reason.ShouldNotBeNull().ShouldContain("2 processes");
        members.ToString().ShouldContain("(5, 9)");
    }

    [Fact]
    public void AFoundJobWithNoProcessesSaysSo()
    {
        var members = DetachedPlanning.WindowsGroupMembers(new DetachedGroupFacts { Opened = true, Queried = true });
        members.Found.ShouldBeTrue();
        members.Reason.ShouldNotBeNull().ShouldContain("empty");
    }

    // CPU time

    private static readonly TimeSpan Used = TimeSpan.FromMilliseconds(420);

    [Fact]
    public void AReadAccountingIsTheCpuTime()
    {
        var members = DetachedPlanning.WindowsGroupMembers(new DetachedGroupFacts { Opened = true, Queried = true, ProcessIds = [5, 9], CpuTime = Used });
        members.Found.ShouldBeTrue();
        members.CpuTime.ShouldBe(Used);
        members.Reason.ShouldNotBeNull().ShouldNotContain("CPU time");
    }

    [Fact]
    public void ARefusedAccountingKeepsTheIdsAndSaysWhy()
    {
        var members = DetachedPlanning.WindowsGroupMembers(new DetachedGroupFacts { Opened = true, Queried = true, ProcessIds = [5, 9], CpuTimeError = "Access is denied." });
        members.Found.ShouldBeTrue();
        members.ProcessIds.ShouldBe([5, 9]);
        members.CpuTime.ShouldBeNull();
        members.Reason.ShouldNotBeNull().ShouldContain("CPU time could not be read (Access is denied.)");
    }

    [Fact]
    public void ARefusedIdListStillCarriesTheCpuTimeAndIsNotFound()
    {
        var members = DetachedPlanning.WindowsGroupMembers(new DetachedGroupFacts { Opened = true, QueryError = "Access is denied.", CpuTime = Used });
        members.Found.ShouldBeFalse();
        members.CpuTime.ShouldBe(Used);
        members.Reason.ShouldNotBeNull().ShouldContain("process list could not be read");
        members.Reason.ShouldNotContain("CPU time");
    }

    [Fact]
    public void BothRefusedSaysBoth()
    {
        var members = DetachedPlanning.WindowsGroupMembers(new DetachedGroupFacts { Opened = true, QueryError = "list refused", CpuTimeError = "accounting refused" });
        members.Found.ShouldBeFalse();
        members.CpuTime.ShouldBeNull();
        members.Reason.ShouldNotBeNull().ShouldContain("list refused");
        members.Reason.ShouldContain("accounting refused");
    }

    private const string CpuStat = "/sys/fs/cgroup/user.slice/g.scope/cpu.stat";

    [Theory]
    [InlineData("usage_usec 420000\nuser_usec 300000\nsystem_usec 120000\n")]
    [InlineData("user_usec 300000\nsystem_usec 120000\nusage_usec 420000\n")]
    public void ALinuxScopeSaysTheCpuTimeOfItsCpuStatWithNoFurtherRun(string stat)
    {
        var tools = ScopeTools(procs: "7\n");
        tools.Texts[CpuStat] = stat;
        var members = DetachedUnixPlanner.ReadGroup(tools, ContainmentOsKind.Linux, "g", null);
        members.CpuTime.ShouldBe(Used);
        members.Reason.ShouldNotBeNull().ShouldNotContain("CPU time");
        tools.Ran.ShouldBe([Show]);
    }

    [Fact]
    public void AHybridHostReadsTheCpuStatBesideTheCgroupProcsItRead()
    {
        const string folder = "/sys/fs/cgroup/unified/user.slice/g.scope";
        var tools = ScopeTools(procsPath: $"{folder}/cgroup.procs", procs: "7\n");
        tools.Texts[$"{folder}/cpu.stat"] = "usage_usec 420000\n";
        var members = DetachedUnixPlanner.ReadGroup(tools, ContainmentOsKind.Linux, "g", null);
        members.ProcessIds.ShouldBe([7]);
        members.CpuTime.ShouldBe(Used);
        members.Reason.ShouldNotBeNull().ShouldNotContain("CPU time");
    }

    [Fact]
    public void AMissingCpuStatGivesNoCpuTimeAndSaysSo()
    {
        var members = DetachedUnixPlanner.ReadGroup(ScopeTools(procs: "7\n"), ContainmentOsKind.Linux, "g", null);
        members.Found.ShouldBeTrue();
        members.CpuTime.ShouldBeNull();
        members.Reason.ShouldNotBeNull().ShouldContain($"no CPU time: {CpuStat} could not be read");
    }

    [Theory]
    [InlineData("")]
    [InlineData("usage_usec\n")]
    [InlineData("usage_usec lots\n")]
    [InlineData("usage_usec -5\n")]
    [InlineData("usage_usec 9223372036854775807\n")]
    [InlineData("usage_usec 99999999999999999999\n")]
    [InlineData("usage_usec_extra 5\n")]
    [InlineData("nr_periods 0\nnr_throttled 0\nthrottled_time 0\n")]
    public void ACpuStatWithoutAReadableUsageGivesNoCpuTimeAndSaysSo(string stat)
    {
        var tools = ScopeTools(procs: "7\n");
        tools.Texts[CpuStat] = stat;
        var members = DetachedUnixPlanner.ReadGroup(tools, ContainmentOsKind.Linux, "g", null);
        members.Found.ShouldBeTrue();
        members.CpuTime.ShouldBeNull();
        members.Reason.ShouldNotBeNull().ShouldContain("has no readable usage_usec");
    }

    [Fact]
    public void AProcessGroupAloneHasNoCpuTimeAndSaysSo()
    {
        var tools = ScopeTools(cgroup: "");
        Process(tools, 500, "500 (setsid) S 1 500 500 0 -1");
        var members = DetachedUnixPlanner.ReadGroup(tools, ContainmentOsKind.Linux, "g", 500);
        members.Found.ShouldBeTrue();
        members.CpuTime.ShouldBeNull();
        members.Reason.ShouldNotBeNull().ShouldContain("a process group has no accounting");
    }

    [Theory]
    [InlineData(true, "group found: 2 processes (5, 9), 0.42 s of CPU time; why")]
    [InlineData(false, "group not found, 0.42 s of CPU time; why")]
    public void ToStringNamesTheCpuTimeInInvariantSeconds(bool found, string expected)
    {
        var before = CultureInfo.CurrentCulture;
        var comma = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        comma.NumberFormat.NumberDecimalSeparator = ",";
        CultureInfo.CurrentCulture = comma;
        try
        {
            var members = new DetachedGroupMembers { Found = found, ProcessIds = found ? [5, 9] : [], Reason = "why" };
            (members with { CpuTime = Used }).ToString().ShouldBe(expected);
            members.ToString().ShouldBe(found ? "group found: 2 processes (5, 9); why" : "group not found; why");
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    private const string Show = "systemctl --user show --property=ControlGroup --value g.scope";

    private static FakeTools ScopeTools(string cgroup = "/user.slice/g.scope", string? procsPath = null, string? procs = null)
    {
        var tools = new FakeTools();
        tools.Results[Show] = new ToolResult(true, 0, cgroup + "\n");
        if (procs is not null)
        {
            tools.Texts[procsPath ?? $"/sys/fs/cgroup{cgroup}/cgroup.procs"] = procs;
        }
        return tools;
    }

    private static void Process(FakeTools tools, int pid, string stat)
    {
        tools.Texts[$"/proc/{pid}/stat"] = stat;
        tools.Directories["/proc"] = [.. tools.Directories.GetValueOrDefault("/proc") ?? [], pid.ToString()];
    }

    [Fact]
    public void ALinuxScopeIsReadFromTheV2CgroupProcs()
    {
        var tools = ScopeTools(procs: "30\n10\n20\n");
        var members = DetachedUnixPlanner.ReadGroup(tools, ContainmentOsKind.Linux, "g", null);
        members.Found.ShouldBeTrue();
        members.ProcessIds.ShouldBe([10, 20, 30]);
        members.Reason.ShouldNotBeNull().ShouldContain("g.scope");
        members.Reason.ShouldContain("/user.slice/g.scope");
    }

    [Fact]
    public void AV1HostIsReadFromTheSystemdHierarchy()
    {
        var tools = ScopeTools(procsPath: "/sys/fs/cgroup/systemd/user.slice/g.scope/cgroup.procs", procs: "7\n");
        var members = DetachedUnixPlanner.ReadGroup(tools, ContainmentOsKind.Linux, "g", null);
        members.Found.ShouldBeTrue();
        members.ProcessIds.ShouldBe([7]);
    }

    [Fact]
    public void AnEmptyControlGroupIsNoScopeAndFallsToTheProcessGroup()
    {
        var tools = ScopeTools(cgroup: "");
        Process(tools, 500, "500 (setsid) S 1 500 500 0 -1");
        Process(tools, 501, "501 (child) S 500 500 500 0 -1");
        Process(tools, 502, "502 (other) S 1 9 9 0 -1");
        var members = DetachedUnixPlanner.ReadGroup(tools, ContainmentOsKind.Linux, "g", 500);
        members.Found.ShouldBeTrue();
        members.ProcessIds.ShouldBe([500, 501]);
        members.Reason.ShouldNotBeNull().ShouldContain("no scope unit g.scope");
    }

    [Fact]
    public void ACommWithSpacesAndParenthesesStillParsesTheProcessGroup()
    {
        var tools = ScopeTools(cgroup: "");
        Process(tools, 600, "600 (a) b (c) S 1 600 600 0 -1");
        DetachedUnixPlanner.ReadGroup(tools, ContainmentOsKind.Linux, "g", 600).ProcessIds.ShouldBe([600]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ProcessIdsZeroAndOneAreNeverReadAsAGroup(int pid)
    {
        var tools = ScopeTools(cgroup: "");
        Process(tools, 1, "1 (init) S 0 1 1 0 -1");
        var members = DetachedUnixPlanner.ReadGroup(tools, ContainmentOsKind.Linux, "g", pid);
        members.Found.ShouldBeFalse();
        members.ProcessIds.ShouldBeEmpty();
    }

    [Fact]
    public void AProcessThatVanishedBetweenTheListingAndTheReadIsSkipped()
    {
        var tools = ScopeTools(cgroup: "");
        Process(tools, 700, "700 (a) S 1 700 700 0 -1");
        tools.Directories["/proc"] = [.. tools.Directories["/proc"], "701", "self", "net"];
        var members = DetachedUnixPlanner.ReadGroup(tools, ContainmentOsKind.Linux, "g", 700);
        members.ProcessIds.ShouldBe([700]);
    }

    [Fact]
    public void TheUnionOfScopeAndProcessGroupIsSortedAndDistinct()
    {
        var tools = ScopeTools(procs: "42\n7\n");
        Process(tools, 7, "7 (a) S 1 7 7 0 -1");
        Process(tools, 5, "5 (b) S 1 7 7 0 -1");
        var members = DetachedUnixPlanner.ReadGroup(tools, ContainmentOsKind.Linux, "g", 7);
        members.ProcessIds.ShouldBe([5, 7, 42]);
    }

    [Fact]
    public void ASystemctlThatCannotStartStillReadsTheProcessGroupAndSaysWhyThereWasNoScope()
    {
        var tools = new FakeTools();
        Process(tools, 800, "800 (a) S 1 800 800 0 -1");
        var members = DetachedUnixPlanner.ReadGroup(tools, ContainmentOsKind.Linux, "g", 800);
        members.Found.ShouldBeTrue();
        members.ProcessIds.ShouldBe([800]);
        members.Reason.ShouldNotBeNull().ShouldContain("systemctl could not be started");
    }

    [Fact]
    public void ANamedGroupNothingKnowsIsNotFound()
    {
        var members = DetachedUnixPlanner.ReadGroup(new FakeTools(), ContainmentOsKind.Linux, "g", null);
        members.Found.ShouldBeFalse();
        members.Reason.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void MacOsRunsNothingAndIsNotFound()
    {
        var tools = new FakeTools();
        var members = DetachedUnixPlanner.ReadGroup(tools, ContainmentOsKind.MacOS, "g", 500);
        members.Found.ShouldBeFalse();
        members.CpuTime.ShouldBeNull();
        members.Reason.ShouldNotBeNull().ShouldContain("macOS");
        tools.Ran.ShouldBeEmpty();
    }
}
