using System.Collections.Immutable;
using System.Diagnostics;
using Node.Lib.Processes;
using Shouldly;
using Xunit;

namespace Node.Lib.Tests;

/// <summary>
/// ContainedProcess's decisions for Windows, Linux and macOS, all on this one machine: the planners are pure and a fake
/// OS layer stands in for the real ones. No real process is started.
/// </summary>
public sealed class ContainedProcessTests
{
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void StdioPipesMakeNoEndInheritableUntilTheLaunch()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows handle flags: the pipes are kernel handles only Windows has.");
        var start = new ProcessStartInfo("unused") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var pipes = new WindowsContainmentOs.StdioPipes(start);

        var child = pipes.ChildHandles();
        var parent = pipes.ParentHandles();
        child.Length.ShouldBe(3);
        parent.Length.ShouldBe(3);
        foreach (var handle in child.Concat(parent))
        {
            WindowsContainmentOs.StdioPipes.IsInheritable(handle).ShouldBeFalse($"handle {handle} must not be inheritable before CreateProcess");
        }
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void TheCreateProcessLockFinderReturnsTheBclLockOnThisRuntime()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Process.s_createProcessLock is a Windows BCL field.");
        WindowsContainmentOs.FindCreateProcessLock().ShouldNotBeNull();
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void TheInheritStepRunsUnderTheLockAndLeavesEveryChildEndNonInheritable()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows handle flags: the pipes are kernel handles only Windows has.");
        var start = new ProcessStartInfo("unused") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var pipes = new WindowsContainmentOs.StdioPipes(start);
        var gate = new object();
        var child = pipes.ChildHandles();
        var entered = false;
        var inheritableDuring = new List<bool>();

        WindowsContainmentOs.WithInheritableEnds(gate, child, () =>
        {
            entered = Monitor.IsEntered(gate);
            inheritableDuring.AddRange(child.Select(WindowsContainmentOs.StdioPipes.IsInheritable));
            return 0;
        });

        entered.ShouldBeTrue();
        inheritableDuring.ShouldAllBe(i => i);
        Monitor.IsEntered(gate).ShouldBeFalse();
        child.ShouldAllBe(h => !WindowsContainmentOs.StdioPipes.IsInheritable(h));
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void TheInheritStepWithNoLockStillRunsAndLeavesEveryChildEndNonInheritable()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows handle flags: the pipes are kernel handles only Windows has.");
        var start = new ProcessStartInfo("unused") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var pipes = new WindowsContainmentOs.StdioPipes(start);
        var child = pipes.ChildHandles();
        var ran = false;

        Should.Throw<InvalidOperationException>(() => WindowsContainmentOs.WithInheritableEnds<int>(null, child, () =>
        {
            ran = true;
            child.ShouldAllBe(h => WindowsContainmentOs.StdioPipes.IsInheritable(h));
            throw new InvalidOperationException("the launch failed");
        }));

        ran.ShouldBeTrue();
        child.ShouldAllBe(h => !WindowsContainmentOs.StdioPipes.IsInheritable(h), "a failed launch must still clear inherit");
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void TheInheritStepReleasesARealLockWhenTheCreateStepThrows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows handle flags: the pipes are kernel handles only Windows has.");
        var start = new ProcessStartInfo("unused") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var pipes = new WindowsContainmentOs.StdioPipes(start);
        var child = pipes.ChildHandles();
        var gate = new object();
        var heldInside = false;

        Should.Throw<InvalidOperationException>(() => WindowsContainmentOs.WithInheritableEnds<int>(gate, child, () =>
        {
            heldInside = Monitor.IsEntered(gate);
            throw new InvalidOperationException("the launch failed");
        }));

        heldInside.ShouldBeTrue("the create step runs under the lock");
        Monitor.IsEntered(gate).ShouldBeFalse("a leaked lock would block every Process.Start in the process");
        child.ShouldAllBe(h => !WindowsContainmentOs.StdioPipes.IsInheritable(h));
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void TheInheritStepWithNoLockReturnsTheCreateResultAndClearsInherit()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows handle flags: the pipes are kernel handles only Windows has.");
        var start = new ProcessStartInfo("unused") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var pipes = new WindowsContainmentOs.StdioPipes(start);
        var child = pipes.ChildHandles();

        var result = WindowsContainmentOs.WithInheritableEnds(null, child, () =>
        {
            child.ShouldAllBe(h => WindowsContainmentOs.StdioPipes.IsInheritable(h));
            return 42;
        });

        result.ShouldBe(42);
        child.ShouldAllBe(h => !WindowsContainmentOs.StdioPipes.IsInheritable(h));
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void StdioPipesWithOnlyOutputRedirectedAlsoMakeNoEndInheritable()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows handle flags: the pipes are kernel handles only Windows has.");
        var start = new ProcessStartInfo("unused") { RedirectStandardOutput = true };
        using var pipes = new WindowsContainmentOs.StdioPipes(start);

        var child = pipes.ChildHandles();
        child.Length.ShouldBe(3, "stdin and stderr are stood in for by duplicated or NUL handles");
        foreach (var handle in child.Concat(pipes.ParentHandles()))
        {
            WindowsContainmentOs.StdioPipes.IsInheritable(handle).ShouldBeFalse($"handle {handle} must not be inheritable before CreateProcess");
        }
    }

    private static ContainmentCapabilities Windows(bool job = true, bool eco = true, bool rate = true, string? why = null) => new()
    {
        Os = ContainmentOsKind.Windows, JobObject = job, JobObjectReason = why, CpuRateControl = rate, EcoQos = eco, ProcessorCount = 8,
    };

    private static ContainmentCapabilities Linux(bool systemd = true, bool setpriv = true, bool nice = true, bool ionice = true) => new()
    {
        Os = ContainmentOsKind.Linux, SystemdRun = systemd, ScopeNoExpand = systemd, Setpriv = setpriv, Nice = nice, Ionice = ionice, ProcessorCount = 8,
    };

    private static ContainmentCapabilities Mac(bool taskpolicy = true) => new() { Os = ContainmentOsKind.MacOS, Taskpolicy = taskpolicy };

    private static ContainmentPlan Plan(ProcessLimits limits, ContainmentCapabilities caps, ContainmentMode mode = ContainmentMode.Start) =>
        ContainmentPlanner.For(caps.Os).Plan(limits, caps, mode);

    private static readonly ProcessLimits Everything = new()
    {
        CpuCapPercent = 50, MemoryMaxBytes = 1L << 30, Background = true, EfficiencyCores = true,
    };

    // Validation

    [Theory]
    [InlineData(0.0)]
    [InlineData(-5.0)]
    [InlineData(100.5)]
    [InlineData(double.NaN)]
    public void ACpuCapOutsideZeroToHundredIsRefused(double cap) =>
        Should.Throw<ArgumentOutOfRangeException>(() => new ProcessLimits { CpuCapPercent = cap }.Validate());

    [Theory]
    [InlineData(0)]
    [InlineData(10001)]
    public void AWeightOutsideTheCgroupRangeIsRefused(int weight) =>
        Should.Throw<ArgumentOutOfRangeException>(() => new ProcessLimits { CpuWeight = weight }.Validate());

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    public void AMemoryCeilingMustBePositive(long bytes) =>
        Should.Throw<ArgumentOutOfRangeException>(() => new ProcessLimits { MemoryMaxBytes = bytes }.Validate());

    [Fact]
    public void TheEdgesOfEachRangeAreAccepted()
    {
        new ProcessLimits { CpuCapPercent = 100, CpuWeight = 1, MemoryMaxBytes = 1 }.Validate();
        new ProcessLimits { CpuCapPercent = 0.01, CpuWeight = 10000 }.Validate();
    }

    [Fact]
    public void DiesWithParentDefaultsToTrueAndNothingElseIsAsked()
    {
        var limits = new ProcessLimits();
        limits.DiesWithParent.ShouldBeTrue();
        limits.CpuCapPercent.ShouldBeNull();
        limits.Background.ShouldBeFalse();
    }

    [Fact]
    public void StartRefusesAnInvalidLimitBeforeTouchingTheOs()
    {
        var os = new FakeOs(Windows());
        Should.Throw<ArgumentOutOfRangeException>(() => ContainedProcess.Start(new ProcessStartInfo("x"), new ProcessLimits { CpuCapPercent = 0 }, os));
        os.Launched.ShouldBeNull();
    }

    // Windows

    [Fact]
    public void WindowsAppliesEveryLimitThroughAJobObject()
    {
        var plan = Plan(Everything, Windows());

        plan.Steps.Select(s => s.Kind).ShouldBe([
            ContainmentStepKind.CreateJob,
            ContainmentStepKind.CpuHardCap,
            ContainmentStepKind.JobMemoryLimit,
            ContainmentStepKind.PriorityBelowNormal,
            ContainmentStepKind.MemoryPriorityLow,
            ContainmentStepKind.EcoQos,
            ContainmentStepKind.KillOnClose,
        ]);
        plan.Steps.Single(s => s.Kind == ContainmentStepKind.CpuHardCap).Value.ShouldBe(5000); // hundredths of a percent
        plan.Steps.Single(s => s.Kind == ContainmentStepKind.JobMemoryLimit).Value.ShouldBe(1L << 30);
        plan.Wrapper.ShouldBeEmpty();
        plan.Report.AllApplied.ShouldBeTrue();
        plan.Report.CoversChildTree.ShouldBeTrue();
        plan.Report.HasEscapeWindow.ShouldBeFalse();
    }

    [Fact]
    public void WindowsScalesAWeightToTheJobsOneToNineAndNeverUsesBothWithACap()
    {
        var weightOnly = Plan(new ProcessLimits { CpuWeight = 5000 }, Windows());
        weightOnly.Steps.Single(s => s.Kind == ContainmentStepKind.CpuWeight).Value.ShouldBe(5);
        Plan(new ProcessLimits { CpuWeight = 1 }, Windows()).Steps.Single(s => s.Kind == ContainmentStepKind.CpuWeight).Value.ShouldBe(1);
        Plan(new ProcessLimits { CpuWeight = 10000 }, Windows()).Steps.Single(s => s.Kind == ContainmentStepKind.CpuWeight).Value.ShouldBe(9);

        var both = Plan(new ProcessLimits { CpuCapPercent = 30, CpuWeight = 500 }, Windows());
        both.Steps.ShouldNotContain(s => s.Kind == ContainmentStepKind.CpuWeight);
        both.Report.Of(ContainedLimit.CpuCap)!.Status.ShouldBe(LimitStatus.Applied);
        both.Report.Of(ContainedLimit.CpuWeight)!.Status.ShouldBe(LimitStatus.NotApplied);
    }

    [Fact]
    public void WindowsWithANestedJobRefusedKeepsPriorityAndSaysTheRest()
    {
        var plan = Plan(Everything, Windows(job: false, why: "the parent's job forbids a nested job"));

        plan.Steps.ShouldNotContain(s => s.Kind == ContainmentStepKind.CreateJob);
        foreach (var limit in new[] { ContainedLimit.CpuCap, ContainedLimit.MemoryMax, ContainedLimit.DiesWithParent })
        {
            var outcome = plan.Report.Of(limit)!;
            outcome.Status.ShouldBe(LimitStatus.NotAvailable);
            outcome.Reason.ShouldBe("the parent's job forbids a nested job");
        }
        plan.Report.Of(ContainedLimit.Background)!.Status.ShouldBe(LimitStatus.Applied);
        plan.Report.Of(ContainedLimit.EfficiencyCores)!.Status.ShouldBe(LimitStatus.Applied);
        plan.Report.CoversChildTree.ShouldBeFalse();
    }

    [Fact]
    public void WindowsAppliesEfficiencyCoresOnlyThroughEcoQos()
    {
        var limits = new ProcessLimits { EfficiencyCores = true, DiesWithParent = false };

        var with = Plan(limits, Windows(eco: true));
        with.Steps.Select(s => s.Kind).ShouldBe([ContainmentStepKind.EcoQos]);
        with.Report.Of(ContainedLimit.EfficiencyCores)!.Status.ShouldBe(LimitStatus.Applied);

        var without = Plan(limits, Windows(eco: false));
        without.Steps.ShouldBeEmpty();
        without.Report.Of(ContainedLimit.EfficiencyCores)!.Status.ShouldBe(LimitStatus.NotAvailable);
    }

    [Fact]
    public void WindowsWithoutCpuRateControlSaysSoAndStillCapsMemory()
    {
        var plan = Plan(new ProcessLimits { CpuCapPercent = 50, MemoryMaxBytes = 100 }, Windows(rate: false));
        plan.Report.Of(ContainedLimit.CpuCap)!.Status.ShouldBe(LimitStatus.NotAvailable);
        plan.Report.Of(ContainedLimit.MemoryMax)!.Status.ShouldBe(LimitStatus.Applied);
    }

    [Fact]
    public void WindowsAskingForNothingMakesNoJob()
    {
        var plan = Plan(new ProcessLimits { DiesWithParent = false }, Windows());
        plan.Steps.ShouldBeEmpty();
        plan.Report.Outcomes.ShouldBeEmpty();
    }

    // Linux

    [Fact]
    public void LinuxWrapsInScopeThenSetprivThenNiceThenIonice()
    {
        var plan = Plan(new ProcessLimits { CpuCapPercent = 50, CpuWeight = 200, MemoryMaxBytes = 2048, Background = true }, Linux());

        plan.Wrapper.ShouldBe([
            "systemd-run", "--user", "--scope", "--quiet", "--expand-environment=no",
            "-p", "CPUQuota=400%", // 50% of 8 processors
            "-p", "CPUWeight=200",
            "-p", "MemoryMax=2048",
            "-p", "MemorySwapMax=0",
            "--",
            "setpriv", "--pdeathsig", "KILL",
            "nice", "-n", "10",
            "ionice", "-c3",
        ]);
        plan.Report.AllApplied.ShouldBeTrue();
        plan.Report.CoversChildTree.ShouldBeTrue();
        plan.Steps.ShouldBeEmpty();
    }

    [Fact]
    public void LinuxNeverAsksForAnAddressSpaceLimit()
    {
        var plan = Plan(Everything, Linux());
        string.Join(' ', plan.Wrapper).ShouldNotContain("ulimit");
        string.Join(' ', plan.Wrapper).ShouldNotContain("RLIMIT");
        string.Join(' ', plan.Wrapper).ShouldNotContain("LimitAS");
        string.Join(' ', plan.Wrapper).ShouldContain("MemoryMax=");
    }

    [Fact]
    public void LinuxWithoutSystemdKeepsPriorityAndSaysCapsAreNotAvailable()
    {
        var plan = Plan(Everything, Linux(systemd: false));

        plan.Wrapper.ShouldBe(["setpriv", "--pdeathsig", "KILL", "nice", "-n", "10", "ionice", "-c3"]);
        foreach (var limit in new[] { ContainedLimit.CpuCap, ContainedLimit.MemoryMax })
        {
            var outcome = plan.Report.Of(limit)!;
            outcome.Status.ShouldBe(LimitStatus.NotAvailable);
            outcome.Reason!.ShouldContain("systemd");
        }
        plan.Report.Of(ContainedLimit.Background)!.Status.ShouldBe(LimitStatus.Applied);
        plan.Report.CoversChildTree.ShouldBeFalse();
    }

    [Fact]
    public void LinuxSaysWhatAMissingToolCosts()
    {
        var plan = Plan(Everything, Linux(setpriv: false, ionice: false));
        plan.Wrapper.ShouldNotContain("setpriv");
        plan.Wrapper.ShouldNotContain("ionice");
        plan.Report.Of(ContainedLimit.DiesWithParent)!.Status.ShouldBe(LimitStatus.NotAvailable);
        plan.Report.Of(ContainedLimit.Background)!.Reason!.ShouldContain("ionice");
        plan.NeedsLongLivedLauncherThread.ShouldBeFalse();

        var noNice = Plan(new ProcessLimits { Background = true }, Linux(nice: false));
        noNice.Report.Of(ContainedLimit.Background)!.Status.ShouldBe(LimitStatus.NotAvailable);
    }

    [Fact]
    public void LinuxPdeathsigTiesToTheStartingThreadSoTheLayerMustKeepOneAlive()
    {
        var plan = Plan(new ProcessLimits(), Linux());
        plan.NeedsLongLivedLauncherThread.ShouldBeTrue();
        plan.Report.Of(ContainedLimit.DiesWithParent)!.Reason!.ShouldContain("thread");

        Plan(new ProcessLimits { DiesWithParent = false }, Linux()).NeedsLongLivedLauncherThread.ShouldBeFalse();
    }

    [Fact]
    public void LinuxHasNoEfficiencyCores()
    {
        var plan = Plan(new ProcessLimits { EfficiencyCores = true, DiesWithParent = false }, Linux());
        plan.Report.Of(ContainedLimit.EfficiencyCores)!.Status.ShouldBe(LimitStatus.NotAvailable);
    }

    [Fact]
    public void LinuxContainingARunningProcessSetsPriorityInPlaceAndSaysTheRestCannot()
    {
        var plan = Plan(Everything, Linux(), ContainmentMode.Contain);

        plan.Wrapper.ShouldBeEmpty();
        plan.Steps.Select(s => s.Kind).ShouldBe([ContainmentStepKind.SetNice, ContainmentStepKind.SetIoIdle]);
        plan.Report.HasEscapeWindow.ShouldBeTrue();
        plan.Report.Of(ContainedLimit.CpuCap)!.Status.ShouldBe(LimitStatus.NotAvailable);
        plan.Report.Of(ContainedLimit.MemoryMax)!.Status.ShouldBe(LimitStatus.NotAvailable);
        plan.Report.Of(ContainedLimit.DiesWithParent)!.Status.ShouldBe(LimitStatus.NotAvailable);
        plan.Report.Of(ContainedLimit.Background)!.Status.ShouldBe(LimitStatus.Applied);
    }

    // macOS

    [Fact]
    public void MacOsHasBackgroundAndAParentKillButNoCaps()
    {
        var plan = Plan(Everything, Mac());

        plan.Wrapper.ShouldBe(["taskpolicy", "-b"]);
        plan.ParentKillsOnExit.ShouldBeTrue();
        plan.Report.Of(ContainedLimit.CpuCap)!.Status.ShouldBe(LimitStatus.NotAvailable);
        plan.Report.Of(ContainedLimit.MemoryMax)!.Status.ShouldBe(LimitStatus.NotAvailable);
        plan.Report.Of(ContainedLimit.EfficiencyCores)!.Status.ShouldBe(LimitStatus.NotAvailable);
        plan.Report.Of(ContainedLimit.Background)!.Status.ShouldBe(LimitStatus.Applied);
        var dies = plan.Report.Of(ContainedLimit.DiesWithParent)!;
        dies.Status.ShouldBe(LimitStatus.Applied);
        dies.Reason!.ShouldContain("exits in order");
        plan.Report.CoversChildTree.ShouldBeFalse();
    }

    [Fact]
    public void MacOsWithNoTaskpolicySaysBackgroundIsNotAvailableAndAContainedProcessUsesTaskpolicyOnTheRunningProcess()
    {
        var start = Plan(new ProcessLimits { Background = true }, Mac(taskpolicy: false));
        start.Wrapper.ShouldBeEmpty();
        start.Report.Of(ContainedLimit.Background)!.Status.ShouldBe(LimitStatus.NotAvailable);

        var contain = Plan(new ProcessLimits { Background = true }, Mac(taskpolicy: false), ContainmentMode.Contain);
        contain.Steps.Select(s => s.Kind).ShouldBe([ContainmentStepKind.SetDarwinBackground]);
        contain.Report.Of(ContainedLimit.Background)!.Status.ShouldBe(LimitStatus.Applied);
        contain.Report.HasEscapeWindow.ShouldBeTrue();
    }

    [Fact]
    public void MacOsWithAWeightOnlySaysItIsNotAvailable()
    {
        var plan = Plan(new ProcessLimits { CpuWeight = 100, DiesWithParent = false }, Mac());
        plan.Report.Of(ContainedLimit.CpuWeight)!.Status.ShouldBe(LimitStatus.NotAvailable);
    }

    // Wrapping the command

    [Fact]
    public void AWrapperGoesInFrontOfTheCommandAndItsArguments()
    {
        var plan = Plan(new ProcessLimits { Background = true, DiesWithParent = false }, Linux());
        var start = new ProcessStartInfo("/usr/bin/work") { ArgumentList = { "--fast", "a b" } };

        var (file, args) = plan.Wrap(start);

        file.ShouldBe("nice");
        args.ShouldBe(["-n", "10", "ionice", "-c3", "/usr/bin/work", "--fast", "a b"]);
    }

    [Fact]
    public void WithoutAWrapperTheCommandIsUnchanged()
    {
        var plan = Plan(new ProcessLimits { DiesWithParent = false }, Linux());
        var (file, args) = plan.Wrap(new ProcessStartInfo("work") { ArgumentList = { "x" } });
        file.ShouldBe("work");
        args.ShouldBe(["x"]);
    }

    [Fact]
    public void AUnixStartRefusesAnArgumentsStringEvenWithoutAWrapper()
    {
        var plan = Plan(new ProcessLimits { DiesWithParent = false }, Linux());
        plan.Wrapper.ShouldBeEmpty();
        Should.Throw<ArgumentException>(() => UnixContainmentOs.BuildStartInfo(new ProcessStartInfo("work") { Arguments = "x y" }, plan)).Message.ShouldContain("ArgumentList");
        UnixContainmentOs.BuildStartInfo(new ProcessStartInfo("work") { ArgumentList = { "x" } }, plan).ArgumentList.ShouldBe(["x"]);
    }

    [Fact]
    public void ARefusedJobReportsItsLimitsButNeverBackgroundWhichThePriorityCallsDecide()
    {
        var failed = ContainmentPlanner.JobFailures(
            [ContainmentStepKind.KillOnClose, ContainmentStepKind.JobMemoryLimit, ContainmentStepKind.CpuHardCap, ContainmentStepKind.PriorityBelowNormal],
            "nested job refused");

        failed.Select(f => f.Limit).ShouldBe([ContainedLimit.DiesWithParent, ContainedLimit.MemoryMax, ContainedLimit.CpuCap], ignoreOrder: true);
        failed.ShouldAllBe(f => f.Reason == "nested job refused");
    }

    [Fact]
    public void AWrapperRefusesAnArgumentsString()
    {
        var plan = Plan(new ProcessLimits { Background = true }, Linux());
        Should.Throw<ArgumentException>(() => plan.Wrap(new ProcessStartInfo("work") { Arguments = "x y" }));
    }

    // The report text

    [Fact]
    public void TheReportReadsAsLinesAnAppCanShow()
    {
        var report = Plan(Everything, Linux(systemd: false)).Report;
        var text = report.Describe();

        text.ShouldContain("CPU cap: not available (systemd-run --user is not available");
        text.ShouldContain("memory ceiling: not available");
        text.ShouldContain("background priority: applied (nice 10 and idle I/O class)");
        text.ShouldContain("efficiency cores: not available");
        text.ShouldContain("the limits do not cover the child's own children");
        text.ShouldNotContain("already running");
    }

    [Fact]
    public void AContainReportSaysItHasAnEscapeWindow()
    {
        var text = Plan(new ProcessLimits(), Windows(), ContainmentMode.Contain).Report.Describe();
        text.ShouldContain("already running");
        text.ShouldContain("dies with parent: applied");
    }

    [Fact]
    public void AReportNamesOnlyTheLimitsThatWereAsked()
    {
        var report = Plan(new ProcessLimits { MemoryMaxBytes = 1, DiesWithParent = false }, Linux()).Report;
        report.Outcomes.Select(o => o.Limit).ShouldBe([ContainedLimit.MemoryMax]);
        report.Of(ContainedLimit.CpuCap).ShouldBeNull();
    }

    // Windows priority classes: never raised, read back

    [Fact]
    public void LowerKeepsIdleWhenBelowNormalIsAsked() => WindowsPriorityClass.Lower(0x40, 0x4000).ShouldBe(0x40u);

    [Fact]
    public void LowerLowersNormalToIdle() => WindowsPriorityClass.Lower(0x20, 0x40).ShouldBe(0x40u);

    [Fact]
    public void LowerLowersHighToBelowNormal() => WindowsPriorityClass.Lower(0x80, 0x4000).ShouldBe(0x4000u);

    [Fact]
    public void LowerKeepsAnEqualClass() => WindowsPriorityClass.Lower(0x4000, 0x4000).ShouldBe(0x4000u);

    [Fact]
    public void LowerNeverRaisesAnUnknownAskedClass() => WindowsPriorityClass.Lower(0x20, 0x1234).ShouldBe(0x20u);

    [Fact]
    public void LowerAppliesTheAskedClassWhenTheCurrentOneIsUnknownOrUnread()
    {
        WindowsPriorityClass.Lower(null, 0x40).ShouldBe(0x40u);
        WindowsPriorityClass.Lower(0x1234, 0x40).ShouldBe(0x40u);
    }

    [Fact]
    public void HeldIsTrueForTheAskedClassOrLower()
    {
        WindowsPriorityClass.Held(0x40, 0x40).ShouldBeTrue();
        WindowsPriorityClass.Held(0x40, 0x4000).ShouldBeTrue();
    }

    [Fact]
    public void HeldIsFalseForAReadBackAboveTheAskedClassOrNone()
    {
        WindowsPriorityClass.Held(0x20, 0x40).ShouldBeFalse();
        WindowsPriorityClass.Held(0x20, 0x4000).ShouldBeFalse();
        WindowsPriorityClass.Held(null, 0x40).ShouldBeFalse();
        WindowsPriorityClass.Held(0x1234, 0x40).ShouldBeFalse();
    }

    // Idle

    [Fact]
    public void WindowsIdleAloneWithoutDiesWithParentStillMakesAJobAndPlansTheIdleClass()
    {
        var plan = Plan(new ProcessLimits { Idle = true, DiesWithParent = false }, Windows());

        plan.Steps.Select(s => s.Kind).ShouldBe([ContainmentStepKind.CreateJob, ContainmentStepKind.PriorityIdle, ContainmentStepKind.MemoryPriorityLow]);
        plan.Report.Of(ContainedLimit.Idle)!.Status.ShouldBe(LimitStatus.Applied);
        plan.Report.Of(ContainedLimit.Idle)!.Reason!.ShouldContain("job's priority limit");
        ContainmentPlanner.LimitOf(plan.Steps.Single(s => s.Kind == ContainmentStepKind.MemoryPriorityLow)).ShouldBe(ContainedLimit.Idle);
    }

    [Fact]
    public void WindowsIdleWithBackgroundPlansOnePriorityStepAndReportsBothApplied()
    {
        var plan = Plan(new ProcessLimits { Idle = true, Background = true, DiesWithParent = false }, Windows());

        plan.Steps.Count(s => s.Kind is ContainmentStepKind.PriorityIdle or ContainmentStepKind.PriorityBelowNormal).ShouldBe(1);
        plan.Steps.ShouldContain(s => s.Kind == ContainmentStepKind.PriorityIdle);
        plan.Steps.Count(s => s.Kind == ContainmentStepKind.MemoryPriorityLow).ShouldBe(1);
        plan.Report.Of(ContainedLimit.Idle)!.Status.ShouldBe(LimitStatus.Applied);
        var background = plan.Report.Of(ContainedLimit.Background)!;
        background.Status.ShouldBe(LimitStatus.Applied);
        background.Reason!.ShouldContain("Idle was asked too");
        plan.Report.Outcomes.Select(o => o.Limit).ShouldBe([ContainedLimit.Background, ContainedLimit.Idle]);
    }

    [Fact]
    public void WindowsIdleWithoutAJobPlansTheDirectCallAndSaysAParentJobMayKeepItHigher()
    {
        var plan = Plan(new ProcessLimits { Idle = true, DiesWithParent = false }, Windows(job: false, why: "nested job refused"));

        plan.Steps.Select(s => s.Kind).ShouldBe([ContainmentStepKind.PriorityIdle, ContainmentStepKind.MemoryPriorityLow]);
        plan.Report.Of(ContainedLimit.Idle)!.Status.ShouldBe(LimitStatus.Applied);
        plan.Report.Of(ContainedLimit.Idle)!.Reason!.ShouldContain("parent job");
    }

    [Fact]
    public void AMemoryPriorityStepIsSaidOnBackgroundWhenOnlyBackgroundWasAsked()
    {
        var plan = Plan(new ProcessLimits { Background = true, DiesWithParent = false }, Windows());
        ContainmentPlanner.LimitOf(plan.Steps.Single(s => s.Kind == ContainmentStepKind.MemoryPriorityLow)).ShouldBe(ContainedLimit.Background);
    }

    [Fact]
    public void ARefusedJobLeavesPriorityIdleOutOfItsFailures()
    {
        var failed = ContainmentPlanner.JobFailures(
            [ContainmentStepKind.KillOnClose, ContainmentStepKind.PriorityIdle, ContainmentStepKind.PriorityBelowNormal], "nested job refused");

        failed.Select(f => f.Limit).ShouldBe([ContainedLimit.DiesWithParent]);
        ContainmentPlanner.LimitOf(ContainmentStepKind.PriorityIdle).ShouldBe(ContainedLimit.Idle);
    }

    [Fact]
    public void LinuxIdleStartPutsNiceNineteenAndOneIoniceInTheWrapperAlsoWithBackground()
    {
        var idle = Plan(new ProcessLimits { Idle = true, DiesWithParent = false }, Linux());
        idle.Wrapper.ShouldBe(["nice", "-n", "19", "ionice", "-c3"]);
        idle.Report.Of(ContainedLimit.Idle)!.Reason!.ShouldContain("nice 19 and idle I/O class");

        var both = Plan(new ProcessLimits { Idle = true, Background = true, DiesWithParent = false }, Linux());
        both.Wrapper.ShouldBe(["nice", "-n", "19", "ionice", "-c3"]);
        both.Report.Of(ContainedLimit.Background)!.Status.ShouldBe(LimitStatus.Applied);
        both.Report.Of(ContainedLimit.Idle)!.Status.ShouldBe(LimitStatus.Applied);

        Plan(new ProcessLimits { Idle = true, DiesWithParent = false }, Linux(ionice: false)).Report.Of(ContainedLimit.Idle)!.Reason!.ShouldContain("ionice is not installed");
        Plan(new ProcessLimits { Idle = true, DiesWithParent = false }, Linux(nice: false)).Report.Of(ContainedLimit.Idle)!.Status.ShouldBe(LimitStatus.NotAvailable);
    }

    [Fact]
    public void LinuxIdleContainPlansNiceNineteenAndBackgroundAloneKeepsTen()
    {
        var plan = Plan(new ProcessLimits { Idle = true, Background = true, DiesWithParent = false }, Linux(), ContainmentMode.Contain);
        plan.Steps.ShouldBe([new ContainmentStep(ContainmentStepKind.SetNice, 19), new ContainmentStep(ContainmentStepKind.SetIoIdle, 0)]);
        plan.Report.Of(ContainedLimit.Idle)!.Reason!.ShouldContain("main thread only");

        Plan(new ProcessLimits { Background = true, DiesWithParent = false }, Linux(), ContainmentMode.Contain)
            .Steps.First().ShouldBe(new ContainmentStep(ContainmentStepKind.SetNice, 10));
    }

    [Fact]
    public void MacOsIdlePlansTaskpolicyOnceForStartAndContain()
    {
        var start = Plan(new ProcessLimits { Idle = true, Background = true, DiesWithParent = false }, Mac());
        start.Wrapper.ShouldBe(["taskpolicy", "-b"]);
        start.Report.Of(ContainedLimit.Idle)!.Reason!.ShouldBe("taskpolicy -b, macOS's lowest policy (the same as Background)");
        start.Report.Of(ContainedLimit.Background)!.Status.ShouldBe(LimitStatus.Applied);

        var contain = Plan(new ProcessLimits { Idle = true, Background = true, DiesWithParent = false }, Mac(), ContainmentMode.Contain);
        contain.Steps.Select(s => s.Kind).ShouldBe([ContainmentStepKind.SetDarwinBackground]);

        Plan(new ProcessLimits { Idle = true, DiesWithParent = false }, Mac(taskpolicy: false)).Report.Of(ContainedLimit.Idle)!.Status.ShouldBe(LimitStatus.NotAvailable);
    }

    [Fact]
    public void TheReportNamesIdleAndKeepsDiesWithParentItsOwnName()
    {
        LimitOutcome.Applied(ContainedLimit.Idle).ToString().ShouldBe("idle priority: applied");
        LimitOutcome.Applied(ContainedLimit.DiesWithParent).ToString().ShouldBe("dies with parent: applied");
        ((int)ContainedLimit.Idle).ShouldBeGreaterThan((int)ContainedLimit.DiesWithParent);
    }

    // The public flow through a fake OS layer

    [Fact]
    public void StartPlansProbesAndLaunchesThroughTheOsLayer()
    {
        var os = new FakeOs(Linux());
        using var contained = ContainedProcess.Start(new ProcessStartInfo("work"), new ProcessLimits { MemoryMaxBytes = 4096 }, os);

        os.Launched!.Wrapper.ShouldContain("MemoryMax=4096");
        contained.Report.Of(ContainedLimit.MemoryMax)!.Status.ShouldBe(LimitStatus.Applied);
        contained.Process.ShouldBeSameAs(os.Process);
    }

    [Fact]
    public async Task ExitedComesFromTheLaunchAndWaitForExitAsyncHonoursCancellation()
    {
        var os = new FakeOs(Windows());
        using var contained = ContainedProcess.Start(new ProcessStartInfo("work"), new ProcessLimits(), os);

        contained.Exited.ShouldBeSameAs(os.ExitSource.Task);

        using var cancel = new CancellationTokenSource();
        var cancelled = contained.WaitForExitAsync(cancel.Token);
        cancelled.IsCompleted.ShouldBeFalse();
        await cancel.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => cancelled);

        var afterExit = contained.WaitForExitAsync(TestContext.Current.CancellationToken);
        afterExit.IsCompleted.ShouldBeFalse();
        os.ExitSource.SetResult();
        await afterExit.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        contained.Exited.IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Fact]
    public void ALimitThatFailsWhenMadeIsReportedNotApplied()
    {
        var os = new FakeOs(Windows())
        {
            Failures = new Dictionary<ContainedLimit, string> { [ContainedLimit.MemoryMax] = "AssignProcessToJobObject was denied" },
        };
        using var contained = ContainedProcess.Start(new ProcessStartInfo("work"), new ProcessLimits { MemoryMaxBytes = 4096 }, os);

        var outcome = contained.Report.Of(ContainedLimit.MemoryMax)!;
        outcome.Status.ShouldBe(LimitStatus.NotApplied);
        outcome.Reason.ShouldBe("AssignProcessToJobObject was denied");
        contained.Report.CoversChildTree.ShouldBeFalse();
    }

    [Fact]
    public void ContainAdoptsARunningProcessAndReportsTheEscapeWindow()
    {
        var os = new FakeOs(Windows());
        using var running = new Process();
        using var contained = ContainedProcess.Contain(running, new ProcessLimits(), os);

        os.Adopted.ShouldBeTrue();
        contained.Report.HasEscapeWindow.ShouldBeTrue();
        contained.Process.ShouldBeSameAs(running);
    }

    [Fact]
    public void AdoptedExitedComesFromTheLaunch()
    {
        var os = new FakeOs(Windows());
        using var running = new Process();
        using var contained = ContainedProcess.Contain(running, new ProcessLimits(), os);

        contained.Exited.ShouldBeSameAs(os.ExitSource.Task);
        contained.Exited.IsCompleted.ShouldBeFalse();
        os.ExitSource.SetResult();
        contained.Exited.IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Fact]
    public void ReleaseClearsDiesWithParentOnceAndDisposeLeavesTheGroupToTheLayer()
    {
        var os = new FakeOs(Windows());
        var contained = ContainedProcess.Start(new ProcessStartInfo("work"), new ProcessLimits(), os);

        contained.Release();
        contained.Release();
        os.Released.ShouldBe(1);

        contained.Dispose();
        os.Group.Disposed.ShouldBeTrue();
    }

    [Fact]
    public void ReleaseSaysWhatHeldAndSaysTheSameTwice()
    {
        var os = new FakeOs(Windows());
        using var contained = ContainedProcess.Start(new ProcessStartInfo("work"), new ProcessLimits(), os);

        contained.Release().Status.ShouldBe(LimitStatus.Applied);
        contained.Release().ShouldBeSameAs(contained.Release());
    }

    // Unix probe and launch, through a fake set of tools

    [Fact]
    public void TheProbeReadsTheControllersDelegatedToTheUsersManager()
    {
        var tools = new FakeTools
        {
            Texts =
            {
                ["/proc/self/status"] = "Name:\tdotnet\nUid:\t1000\t1000\t1000\t1000\nGid:\t1000\n",
                ["/sys/fs/cgroup/user.slice/user-1000.slice/user@1000.service/cgroup.controllers"] = "cpu memory pids\n",
            },
        };
        UnixProbe.Detect(tools, ContainmentOsKind.Linux, 1).UserControllers!.ShouldBe(["cpu", "memory", "pids"], ignoreOrder: true);

        UnixProbe.Detect(new FakeTools(), ContainmentOsKind.Linux, 1).UserControllers.ShouldBeNull("nothing readable: unknown, not empty");

        var v2NoUserFile = new FakeTools { Texts = { ["/proc/self/status"] = "Uid:\t1000\t1000\t1000\t1000\n", ["/sys/fs/cgroup/cgroup.controllers"] = "cpu memory\n" } };
        UnixProbe.Detect(v2NoUserFile, ContainmentOsKind.Linux, 1).UserControllers.ShouldBeNull("a v2 host whose user file cannot be read: unknown");
    }

    [Fact]
    public void ACgroupV1HostDelegatesNothingSoItsCapsAreNotReportedApplied()
    {
        var v1 = new FakeTools { Texts = { ["/proc/self/status"] = "Uid:\t1000\t1000\t1000\t1000\n" } };
        var caps = UnixProbe.Detect(v1, ContainmentOsKind.Linux, 1);

        caps.UserControllers.ShouldNotBeNull().ShouldBeEmpty();
        Plan(new ProcessLimits { CpuCapPercent = 50 }, caps).Report.Of(ContainedLimit.CpuCap)!.Status.ShouldBe(LimitStatus.NotAvailable);
    }

    [Fact]
    public void DisposingAMacGroupDropsItFromTheExitListAndStopsItKillingEvenWhenForgettingThrows()
    {
        var forgotten = 0;
        var group = new UnixGroup(null, killOnExit: true, pdeathsig: false, forget: _ => forgotten++);
        group.Dispose();
        forgotten.ShouldBe(1);
        group.KillsOnExit.ShouldBeFalse();

        // A throwing forget must not skip the rest: the old Dispose let it escape before the watch was disposed.
        // An unstarted Process as the watch makes KillNow's HasExited throw InvalidOperationException, which it swallows.
        using var spy = new SpyProcess();
        var throwing = new UnixGroup(spy, killOnExit: true, pdeathsig: false, forget: _ => throw new InvalidOperationException("forget"));
        Should.Throw<InvalidOperationException>(throwing.Dispose);
        throwing.KillsOnExit.ShouldBeFalse("StopKilling must still run (KillsOnExit false) although forgetting threw");
        spy.WasDisposed.ShouldBeTrue("the watch is disposed even when forgetting throws");
    }

    private sealed class SpyProcess : Process
    {
        public bool WasDisposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            base.Dispose(disposing);
        }
    }

    [Fact]
    public void KillingTheGroupsOnExitGoesOnPastOneThatThrows()
    {
        var groups = new[]
        {
            new UnixGroup(null, killOnExit: true, pdeathsig: false),
            new UnixGroup(null, killOnExit: true, pdeathsig: false),
            new UnixGroup(null, killOnExit: true, pdeathsig: false),
        };
        var killed = new List<UnixGroup>();

        UnixContainmentOs.KillEach(groups, g =>
        {
            killed.Add(g);
            if (g == groups[0])
            {
                throw new InvalidOperationException("kill");
            }
        });

        killed.ShouldBe(groups);
    }

    [Fact]
    public void ALinuxCapWhoseControllerIsNotDelegatedIsSaidNotAvailable()
    {
        var caps = Linux() with { UserControllers = ["memory", "pids"] };
        var report = Plan(new ProcessLimits { CpuCapPercent = 50, CpuWeight = 200, MemoryMaxBytes = 1L << 30 }, caps).Report;

        report.Of(ContainedLimit.CpuCap)!.Status.ShouldBe(LimitStatus.NotAvailable);
        report.Of(ContainedLimit.CpuCap)!.Reason!.ShouldContain("cpu controller is not delegated");
        report.Of(ContainedLimit.CpuWeight)!.Status.ShouldBe(LimitStatus.NotAvailable);
        report.Of(ContainedLimit.MemoryMax)!.Status.ShouldBe(LimitStatus.Applied);
        report.Of(ContainedLimit.MemoryMax)!.Reason!.ShouldContain("swap is capped at 0");
        report.CoversChildTree.ShouldBeTrue("the memory ceiling still holds over the tree");

        var none = Plan(new ProcessLimits { CpuCapPercent = 50, DiesWithParent = false }, Linux() with { UserControllers = ["pids"] }).Report;
        none.CoversChildTree.ShouldBeFalse("no limit of the scope is enforced");

        var unknown = Plan(new ProcessLimits { CpuCapPercent = 50 }, Linux()).Report.Of(ContainedLimit.CpuCap)!;
        unknown.Status.ShouldBe(LimitStatus.Applied);
        unknown.Reason!.ShouldContain("could not be read");
    }

    [Fact]
    public void LinuxProbeFindsEveryToolWhenAllAreThere()
    {
        var caps = UnixProbe.Detect(new FakeTools(), ContainmentOsKind.Linux, 4);

        caps.SystemdRun.ShouldBeTrue();
        caps.Setpriv.ShouldBeTrue();
        caps.Nice.ShouldBeTrue();
        caps.Ionice.ShouldBeTrue();
        caps.ProcessorCount.ShouldBe(4);
    }

    [Fact]
    public void ASystemdRunThatFailsOrIsMissingMeansNoScope()
    {
        var failing = new FakeTools { Results = { ["systemd-run --user --scope --quiet true"] = new ToolResult(true, 1, "Failed to connect to bus") } };
        UnixProbe.Detect(failing, ContainmentOsKind.Linux, 1).SystemdRun.ShouldBeFalse();

        var missing = new FakeTools { Path = ["setpriv"] };
        UnixProbe.Detect(missing, ContainmentOsKind.Linux, 1).SystemdRun.ShouldBeFalse();
        missing.Ran.ShouldNotContain(r => r.StartsWith("systemd-run"), "a tool that is not on PATH is not run");
    }

    /// <summary>
    /// systemd 258 expands a '$' in a scope's arguments unless told not to, which turned a child's "$$" into "$" (tianwen's nightly
    /// tests, on Ubuntu 26.04). One before 254 does not know the flag, and never expands for a scope.
    /// </summary>
    [Fact]
    public void AScopeIsToldToLeaveTheChildsArgumentsAloneWhereSystemdRunKnowsHow()
    {
        var limits = new ProcessLimits { MemoryMaxBytes = 1L << 20 };
        var caps = UnixProbe.Detect(new FakeTools(), ContainmentOsKind.Linux, 1);
        caps.ScopeNoExpand.ShouldBeTrue();
        var wrapper = Plan(limits, caps).Wrapper;
        wrapper.ShouldContain("--expand-environment=no");
        wrapper.IndexOf("--expand-environment=no").ShouldBeLessThan(wrapper.IndexOf("--"), "it is systemd-run's own, not the child's");

        var old = new FakeTools();
        old.Results["systemd-run --user --scope --quiet --expand-environment=no true"] = new ToolResult(true, 1, "unrecognized option '--expand-environment=no'");
        var oldCaps = UnixProbe.Detect(old, ContainmentOsKind.Linux, 1);
        oldCaps.SystemdRun.ShouldBeTrue("the scope itself works");
        oldCaps.ScopeNoExpand.ShouldBeFalse();
        Plan(limits, oldCaps).Wrapper.ShouldNotContain("--expand-environment=no");
    }

    [Fact]
    public void AFailureThatIsNotAnUnknownOptionIsAskedAgainBeforeTheFlagIsGivenUp()
    {
        const string Line = "systemd-run --user --scope --quiet --expand-environment=no true";

        var timedOut = new FakeTools();
        timedOut.Results[Line] = new ToolResult(true, -1, "");
        UnixProbe.ScopeTakesNoExpand(timedOut).ShouldBeFalse("a launch without the flag always works");
        timedOut.Ran.Count(r => r == Line).ShouldBe(2, "a failure that is not 'unknown option' is asked once more");

        var unknown = new FakeTools();
        unknown.Results[Line] = new ToolResult(true, 1, "systemd-run: unrecognized option '--expand-environment=no'");
        UnixProbe.ScopeTakesNoExpand(unknown).ShouldBeFalse();
        unknown.Ran.Count(r => r == Line).ShouldBe(1, "an unknown option is an answer, not a failure to retry");

        var recovers = new FakeTools();
        recovers.Queued[Line] = new Queue<ToolResult>([new ToolResult(true, -1, ""), new ToolResult(true, 0, "")]);
        UnixProbe.ScopeTakesNoExpand(recovers).ShouldBeTrue("a first failure then a success on the second ask is a yes");
        recovers.Ran.Count(r => r == Line).ShouldBe(2);
    }

    [Fact]
    public void ASetprivWithoutPdeathsigInItsHelpIsNotUsed()
    {
        var old = new FakeTools { Results = { ["setpriv --help"] = new ToolResult(true, 0, "Usage: setpriv --reuid") } };
        UnixProbe.Detect(old, ContainmentOsKind.Linux, 1).Setpriv.ShouldBeFalse();

        UnixProbe.SetprivKnowsPdeathsig(new ToolResult(false, -1, "--pdeathsig")).ShouldBeFalse();
    }

    [Fact]
    public void MacProbeLooksForTaskpolicyAndRunsNothing()
    {
        var tools = new FakeTools { Files = ["/usr/sbin/taskpolicy"] };
        UnixProbe.Detect(tools, ContainmentOsKind.MacOS, 8).Taskpolicy.ShouldBeTrue();
        tools.Ran.ShouldBeEmpty();

        UnixProbe.Detect(new FakeTools(), ContainmentOsKind.MacOS, 8).Taskpolicy.ShouldBeFalse();
    }

    [Fact]
    public void ALinuxStartIsWrappedInThePlannedArgvAndKeepsItsEnvironmentAndDirectory()
    {
        var start = new ProcessStartInfo("/bin/work") { WorkingDirectory = "/tmp", RedirectStandardOutput = true };
        start.ArgumentList.Add("a b");
        start.Environment.Clear();
        start.Environment["ONLY"] = "this";
        var plan = Plan(new ProcessLimits { MemoryMaxBytes = 1L << 20, Background = true }, Linux());

        var wrapped = UnixContainmentOs.BuildStartInfo(start, plan);

        wrapped.FileName.ShouldBe("systemd-run");
        wrapped.ArgumentList.ShouldBe([
            "--user", "--scope", "--quiet", "--expand-environment=no", "-p", "MemoryMax=1048576", "-p", "MemorySwapMax=0", "--", "setpriv", "--pdeathsig", "KILL", "nice", "-n", "10", "ionice", "-c3", "/bin/work", "a b",
        ]);
        wrapped.WorkingDirectory.ShouldBe("/tmp");
        wrapped.RedirectStandardOutput.ShouldBeTrue();
        wrapped.UseShellExecute.ShouldBeFalse();
        wrapped.Environment.Keys.ShouldBe(["ONLY"]);
        plan.NeedsLongLivedLauncherThread.ShouldBeTrue();
    }

    [Fact]
    public void AMacStartIsWrappedInTaskpolicyAndAParentKill()
    {
        var plan = Plan(new ProcessLimits { Background = true }, Mac());
        var wrapped = UnixContainmentOs.BuildStartInfo(new ProcessStartInfo("work"), plan);

        wrapped.FileName.ShouldBe("taskpolicy");
        wrapped.ArgumentList.ShouldBe(["-b", "work"]);
        plan.ParentKillsOnExit.ShouldBeTrue();
        plan.NeedsLongLivedLauncherThread.ShouldBeFalse();
        plan.Report.Of(ContainedLimit.DiesWithParent)!.Reason!.ShouldContain("crashes");
    }

    [Fact]
    public void ANoToolLinuxStartIsAPlainCommandAndSaysWhyEachLimitIsMissing()
    {
        var caps = Linux(systemd: false, setpriv: false, nice: false, ionice: false);
        var plan = Plan(Everything, caps);
        var wrapped = UnixContainmentOs.BuildStartInfo(new ProcessStartInfo("work"), plan);

        wrapped.FileName.ShouldBe("work");
        foreach (var outcome in plan.Report.Outcomes)
        {
            outcome.Status.ShouldBe(LimitStatus.NotAvailable);
            outcome.Reason.ShouldNotBeNullOrWhiteSpace();
        }
    }

    [Fact]
    public void AUnixStartRefusesWhatItDoesNotHonour()
    {
        var plan = Plan(new ProcessLimits(), Linux());
        Should.Throw<ArgumentException>(() => UnixContainmentOs.BuildStartInfo(new ProcessStartInfo("x") { UseShellExecute = true }, plan));
        Should.Throw<ArgumentException>(() => UnixContainmentOs.BuildStartInfo(new ProcessStartInfo("x") { UserName = "u" }, plan));
    }

    [Fact]
    public void LinuxReleaseSaysItDidNotHoldAndMacReleaseStopsTheParentKill()
    {
        var os = new UnixContainmentOs(new FakeTools(), ContainmentOsKind.Linux);
        os.Release(new UnixGroup(null, killOnExit: false, pdeathsig: true)).Status.ShouldBe(LimitStatus.NotApplied);

        var mac = new UnixGroup(null, killOnExit: true, pdeathsig: false);
        os.Release(mac).Status.ShouldBe(LimitStatus.Applied);
        mac.KillsOnExit.ShouldBeFalse();
    }

    [Fact]
    public void TheUnixLayerProbesItsToolsOnceNoMatterHowOftenItIsAsked()
    {
        var tools = new FakeTools();
        var os = new UnixContainmentOs(tools, ContainmentOsKind.Linux);

        os.Probe();
        os.Probe();

        tools.Ran.Count.ShouldBe(3); // systemd-run for a scope and for its flag, and setpriv, once each
    }

    [Fact]
    public void TheNiceIsReadExactlyFromProcStatAfterTheLastParenthesis()
    {
        // Field 2 (the command name) holds spaces and a ')'; field 19 (nice) is the 17th after it.
        var tools = new FakeTools { Texts = { ["/proc/42/stat"] = "42 (my (odd) name) S 1 42 42 0 -1 4194304 100 0 0 0 1 2 0 0 20 10 1 0 5000 1000 100 18446744073709551615" } };
        UnixContainmentOs.ReadNice(tools, 42).ShouldBe(10);

        tools.Texts["/proc/43/stat"] = "43 (x) S 1 43 43 0 -1 4194304 1 0 0 0 1 2 0 0 39 19 1 0 5000";
        UnixContainmentOs.ReadNice(tools, 43).ShouldBe(19);
    }

    [Fact]
    public void AnUnreadableOrShortStatReadsAsNull()
    {
        var tools = new FakeTools { Texts = { ["/proc/1/stat"] = "1 (init) S 1 2", ["/proc/2/stat"] = "no parenthesis here" } };
        UnixContainmentOs.ReadNice(tools, 1).ShouldBeNull();
        UnixContainmentOs.ReadNice(tools, 2).ShouldBeNull();
        UnixContainmentOs.ReadNice(tools, 3).ShouldBeNull();
    }

    [Theory]
    [InlineData(19, 10, false)] // already lower priority than asked: kept, never raised
    [InlineData(10, 10, false)]
    [InlineData(0, 19, true)]
    [InlineData(10, 19, true)]
    [InlineData(null, 19, true)] // unreadable: set as before
    [InlineData(null, 10, true)]
    public void ANiceIsSetOnlyWhenTheCurrentOneIsLower(int? current, int target, bool sets) =>
        UnixContainmentOs.NiceNeedsSetting(current, target).ShouldBe(sets);

    [Fact]
    public void UnixStepsServeIdleWhenIdleWasAskedAndBackgroundOtherwise()
    {
        UnixContainmentOs.ServedLimit(Plan(new ProcessLimits { Idle = true }, Linux(), ContainmentMode.Contain)).ShouldBe(ContainedLimit.Idle);
        UnixContainmentOs.ServedLimit(Plan(new ProcessLimits { Idle = true, Background = true }, Linux(), ContainmentMode.Contain)).ShouldBe(ContainedLimit.Idle);
        UnixContainmentOs.ServedLimit(Plan(new ProcessLimits { Background = true }, Linux(), ContainmentMode.Contain)).ShouldBe(ContainedLimit.Background);
        UnixContainmentOs.ServedLimit(Plan(new ProcessLimits { Idle = true }, Mac(), ContainmentMode.Contain)).ShouldBe(ContainedLimit.Idle);
    }

    [Fact]
    public void ANiceStepServesIdleAtNineteenAndBackgroundAtTen()
    {
        var idle = Plan(new ProcessLimits { Idle = true, DiesWithParent = false }, Linux(), ContainmentMode.Contain).Steps.Single(s => s.Kind == ContainmentStepKind.SetNice);
        idle.Value.ShouldBe(19L);
        UnixContainmentOs.NiceLimit(idle).ShouldBe(ContainedLimit.Idle);

        var background = Plan(new ProcessLimits { Background = true, DiesWithParent = false }, Linux(), ContainmentMode.Contain).Steps.Single(s => s.Kind == ContainmentStepKind.SetNice);
        background.Value.ShouldBe(10L);
        UnixContainmentOs.NiceLimit(background).ShouldBe(ContainedLimit.Background);
    }

    // Adopt runs against this test's own process, held at nice 19 by the fake /proc so SetNice takes its never-raise branch
    // and makes no setpriority call; DiesWithParent is off so no kill-on-exit is registered for it. Only the fake tools run.
    [Theory]
    [InlineData(true, false, ContainedLimit.Idle)]
    [InlineData(true, true, ContainedLimit.Idle)]
    [InlineData(false, true, ContainedLimit.Background)]
    public void AFailedIoniceIsSaidOnTheLimitItServes(bool idle, bool background, ContainedLimit expected)
    {
        using var self = Process.GetCurrentProcess();
        var tools = SelfAtNiceNineteen(self.Id);
        tools.Results[$"ionice -c3 -p {self.Id}"] = new ToolResult(true, 1, "ionice: Operation not permitted");
        var plan = Plan(new ProcessLimits { Idle = idle, Background = background, DiesWithParent = false }, Linux(), ContainmentMode.Contain);

        var launch = new UnixContainmentOs(tools, ContainmentOsKind.Linux).Adopt(self, plan);

        tools.Ran.ShouldContain($"ionice -c3 -p {self.Id}");
        launch.Failures.Keys.ShouldBe([expected]);
        launch.Failures[expected].ShouldContain("ionice failed");
    }

    [Fact]
    public void ASucceedingIoniceLeavesNoFailure()
    {
        using var self = Process.GetCurrentProcess();
        var tools = SelfAtNiceNineteen(self.Id);
        tools.Results[$"ionice -c3 -p {self.Id}"] = new ToolResult(true, 0, "");
        var plan = Plan(new ProcessLimits { Idle = true, Background = true, DiesWithParent = false }, Linux(), ContainmentMode.Contain);

        new UnixContainmentOs(tools, ContainmentOsKind.Linux).Adopt(self, plan).Failures.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true, ContainedLimit.Idle)]
    [InlineData(false, ContainedLimit.Background)]
    public void AFailedTaskpolicyIsSaidOnTheLimitItServes(bool idle, ContainedLimit expected)
    {
        using var self = Process.GetCurrentProcess();
        var tools = new FakeTools { Results = { [$"taskpolicy -b -p {self.Id}"] = new ToolResult(true, 1, "taskpolicy: denied") } };
        var plan = Plan(new ProcessLimits { Idle = idle, Background = !idle, DiesWithParent = false }, Mac(), ContainmentMode.Contain);

        var launch = new UnixContainmentOs(tools, ContainmentOsKind.MacOS).Adopt(self, plan);

        tools.Ran.ShouldContain($"taskpolicy -b -p {self.Id}");
        launch.Failures.Keys.ShouldBe([expected]);
    }

    private static FakeTools SelfAtNiceNineteen(int pid) =>
        new() { Texts = { [$"/proc/{pid}/stat"] = $"{pid} (testhost) S 1 {pid} {pid} 0 -1 4194304 1 0 0 0 1 2 0 0 39 19 1 0 5000" } };

    private sealed class FakeGroup : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeOs(ContainmentCapabilities caps) : IContainmentOs
    {
        public ContainmentOsKind Kind => caps.Os;
        public ContainmentPlan? Launched { get; private set; }
        public bool Adopted { get; private set; }
        public int Released { get; private set; }
        public FakeGroup Group { get; } = new();
        public Process Process { get; } = new();
        public TaskCompletionSource ExitSource { get; } = new();
        public IReadOnlyDictionary<ContainedLimit, string> Failures { get; init; } = new Dictionary<ContainedLimit, string>();

        public ContainmentCapabilities Probe() => caps;

        public ContainmentLaunch Launch(ProcessStartInfo start, ContainmentPlan plan)
        {
            Launched = plan;
            return new ContainmentLaunch { Process = Process, Exit = ExitSource.Task, Group = Group, Failures = Failures };
        }

        public ContainmentLaunch Adopt(Process process, ContainmentPlan plan)
        {
            Adopted = true;
            return new ContainmentLaunch { Process = process, Exit = ExitSource.Task, Group = Group, Failures = Failures };
        }

        public LimitOutcome Release(IDisposable? group)
        {
            Released++;
            return LimitOutcome.Applied(ContainedLimit.DiesWithParent);
        }
    }
}
