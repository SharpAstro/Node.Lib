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
}
