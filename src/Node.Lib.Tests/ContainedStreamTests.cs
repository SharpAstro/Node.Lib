using Microsoft.Extensions.Time.Testing;
using Node.Lib.Processes;
using Shouldly;
using Xunit;

namespace Node.Lib.Tests;

/// <summary>The end-of-stream decision and its stream wrapper, against fakes: no process, no real wait.</summary>
public sealed class ContainedStreamTests
{
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(2);

    /// <summary>A stream whose read waits until the test gives it data, or the cancel action fails it.</summary>
    private sealed class FakePipe : Stream
    {
        private TaskCompletionSource<byte[]> _next = New();
        public int Cancels;

        private static TaskCompletionSource<byte[]> New() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Give(params byte[] data) => _next.TrySetResult(data);

        public void Cancel()
        {
            Cancels++;
            if (IgnoreCancels > 0)
            {
                IgnoreCancels--;
                return;
            }
            _next.TrySetException(new IOException("The I/O operation has been aborted"));
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var current = _next;
            var data = await current.Task;
            if (ReferenceEquals(_next, current))
            {
                _next = New();
            }
            data.CopyTo(buffer);
            return data.Length;
        }

        /// <summary>Cancels that find no read yet are ignored (a CancelIoEx finds no I/O): the read has not started.</summary>
        public int IgnoreCancels;

        /// <summary>Set when a blocking read has taken the pending result and is about to wait on it.</summary>
        public readonly TaskCompletionSource SyncReadBlocked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override int Read(Span<byte> buffer)
        {
            // A blocking read: an event wait (never a spin) until data is given or a cancel fails it.
            var current = _next;
            SyncReadBlocked.TrySetResult();
            var data = current.Task.GetAwaiter().GetResult();
            if (ReferenceEquals(_next, current))
            {
                _next = New();
            }
            data.CopyTo(buffer);
            return data.Length;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count) { }
    }

    private sealed record Rig(FakeTimeProvider Time, FakePipe Pipe, StreamEndDecision Decision, EndingReadStream Stream);

    private static Rig MakeRig()
    {
        var time = new FakeTimeProvider();
        var pipe = new FakePipe();
        var decision = new StreamEndDecision(time, Grace, pipe.Cancel);
        return new Rig(time, pipe, decision, new EndingReadStream(pipe, decision));
    }

    private static Task<int> StartRead(Rig rig) => rig.Stream.ReadAsync(new byte[16], TestContext.Current.CancellationToken).AsTask();

    [Fact]
    public async Task EndsAfterTheExitPlusTheGrace()
    {
        var rig = MakeRig();
        var read = StartRead(rig);
        rig.Decision.NoteExited();
        rig.Time.Advance(Grace - TimeSpan.FromMilliseconds(1));
        read.IsCompleted.ShouldBeFalse();
        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        (await read).ShouldBe(0);
        rig.Pipe.Cancels.ShouldBe(1);
    }

    [Fact]
    public async Task NeverEndsBeforeTheChildHasExited()
    {
        var rig = MakeRig();
        var read = StartRead(rig);
        rig.Time.Advance(TimeSpan.FromHours(1));
        read.IsCompleted.ShouldBeFalse();
        rig.Decision.Ended.ShouldBeFalse();
        rig.Pipe.Give(1);
        (await read).ShouldBe(1);
    }

    [Fact]
    public async Task DataInThePipeIsReadFirstAndTheEndStaysEnded()
    {
        var rig = MakeRig();
        rig.Decision.NoteExited();
        var first = StartRead(rig);
        rig.Pipe.Give(7, 8);
        (await first).ShouldBe(2);

        var second = StartRead(rig);
        rig.Time.Advance(Grace);
        (await second).ShouldBe(0);
        (await StartRead(rig)).ShouldBe(0);
        rig.Stream.Read(new byte[16], 0, 16).ShouldBe(0);
    }

    [Fact]
    public async Task AWriteDuringTheGraceRestartsIt()
    {
        var rig = MakeRig();
        var read = StartRead(rig);
        rig.Decision.NoteExited();
        rig.Time.Advance(Grace - TimeSpan.FromMilliseconds(100));
        rig.Pipe.Give(5);
        (await read).ShouldBe(1);

        var next = StartRead(rig);
        rig.Time.Advance(Grace - TimeSpan.FromMilliseconds(100));
        next.IsCompleted.ShouldBeFalse("the grace began again with the next read");
        rig.Time.Advance(TimeSpan.FromMilliseconds(100));
        (await next).ShouldBe(0);
    }

    [Fact]
    public async Task ADisposedDecisionNeverCancels()
    {
        var rig = MakeRig();
        var read = StartRead(rig);
        rig.Decision.NoteExited();
        rig.Decision.Dispose();
        rig.Time.Advance(TimeSpan.FromHours(1));
        rig.Pipe.Cancels.ShouldBe(0);
        read.IsCompleted.ShouldBeFalse();
        rig.Pipe.Give(1);
        (await read).ShouldBe(1);
    }

    [Fact]
    public async Task ExitLearnedFromATaskArmsTheGrace()
    {
        var rig = MakeRig();
        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watch = rig.Decision.WatchExit(exit.Task);
        var read = StartRead(rig);
        rig.Time.Advance(TimeSpan.FromHours(1));
        read.IsCompleted.ShouldBeFalse();

        exit.SetResult();
        await watch.WaitAsync(TestContext.Current.CancellationToken); // the exit is noted when this task ends
        rig.Time.Advance(Grace);
        (await read).ShouldBe(0);
    }

    [Fact]
    public async Task SeveralDecisionsWatchingOneExitTaskAllNoteTheExit()
    {
        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rigs = new[] { MakeRig(), MakeRig(), MakeRig() };
        var watches = rigs.Select(r => r.Decision.WatchExit(exit.Task)).ToArray();
        var reads = rigs.Select(StartRead).ToArray();
        foreach (var rig in rigs)
        {
            rig.Time.Advance(TimeSpan.FromHours(1));
        }
        reads.ShouldAllBe(r => !r.IsCompleted);

        exit.SetResult();
        await Task.WhenAll(watches).WaitAsync(TestContext.Current.CancellationToken);
        foreach (var rig in rigs)
        {
            rig.Time.Advance(Grace);
        }
        (await Task.WhenAll(reads)).ShouldAllBe(n => n == 0);
    }

    [Fact]
    public async Task AFaultedExitTaskEndsNothing()
    {
        var rig = MakeRig();
        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watch = rig.Decision.WatchExit(exit.Task);
        var read = StartRead(rig);
        exit.SetException(new InvalidOperationException("the wait failed"));
        await watch.WaitAsync(TestContext.Current.CancellationToken);
        rig.Time.Advance(TimeSpan.FromHours(1));
        read.IsCompleted.ShouldBeFalse();
        rig.Decision.Ended.ShouldBeFalse();
        rig.Pipe.Give(1);
        (await read).ShouldBe(1);
    }

    [Fact]
    public async Task ANeverCompletingExitTaskEndsNothing()
    {
        var rig = MakeRig();
        var watch = rig.Decision.WatchExit(new TaskCompletionSource().Task);
        var read = StartRead(rig);
        rig.Time.Advance(TimeSpan.FromHours(1));
        read.IsCompleted.ShouldBeFalse();
        rig.Decision.Ended.ShouldBeFalse();
        rig.Decision.Dispose();
        await watch.WaitAsync(TestContext.Current.CancellationToken); // a disposed decision stops its watch
        rig.Pipe.Give(1);
        (await read).ShouldBe(1);
    }

    [Fact]
    public async Task DisposeStopsTheWatchSoALaterExitEndsNothing()
    {
        var rig = MakeRig();
        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watch = rig.Decision.WatchExit(exit.Task);
        var read = StartRead(rig);
        rig.Decision.Dispose();
        await watch.WaitAsync(TestContext.Current.CancellationToken);
        exit.SetResult();
        rig.Time.Advance(TimeSpan.FromHours(1));
        rig.Pipe.Cancels.ShouldBe(0);
        rig.Pipe.Give(1);
        (await read).ShouldBe(1);
    }

    [Fact]
    public async Task ABlockedSynchronousReadIsCancelledAfterTheExitAndTheGraceAndReturnsZero()
    {
        var rig = MakeRig();
        var read = Task.Run(() => rig.Stream.Read(new byte[16], 0, 16), TestContext.Current.CancellationToken);
        // The pipe signals once the read is blocked on it, so the exit is noted after the read has started: no wait, no poll.
        await rig.Pipe.SyncReadBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        rig.Decision.NoteExited();
        rig.Time.Advance(Grace);
        (await read.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).ShouldBe(0);
    }

    [Fact]
    public async Task ACancelThatFindsNoReadYetIsRepeatedUntilTheReadReturnsZero()
    {
        var rig = MakeRig();
        rig.Pipe.IgnoreCancels = 1;
        var read = StartRead(rig);
        rig.Decision.NoteExited();
        rig.Time.Advance(Grace);
        rig.Pipe.Cancels.ShouldBe(1);
        read.IsCompleted.ShouldBeFalse("the first cancel found no I/O");
        rig.Time.Advance(StreamEndDecision.RetryInterval);
        (await read).ShouldBe(0);
        rig.Pipe.Cancels.ShouldBe(2);
        rig.Time.Advance(TimeSpan.FromSeconds(5));
        rig.Pipe.Cancels.ShouldBe(2, "nothing is pending, so the repeat has stopped");
    }

    [Fact]
    public void AReadStartedAfterTheEndIsCancelledStraightAway()
    {
        var time = new FakeTimeProvider();
        var cancels = 0;
        using var decision = new StreamEndDecision(time, Grace, () => cancels++);
        decision.ReadStarted();
        decision.NoteExited();
        time.Advance(Grace);
        cancels.ShouldBe(1);
        decision.ReadStarted();
        cancels.ShouldBe(2);
    }

    [Fact]
    public async Task DataReadAsTheEndLandsWithdrawsTheEnd()
    {
        var rig = MakeRig();
        // The read is pending when the end lands, and the cancel finds no I/O: the data arrives instead, through the stream.
        rig.Pipe.IgnoreCancels = 1;
        var read = StartRead(rig);
        rig.Decision.NoteExited();
        rig.Time.Advance(Grace);
        rig.Decision.Ended.ShouldBeTrue();
        read.IsCompleted.ShouldBeFalse();
        rig.Pipe.Give(1, 2, 3);
        (await read).ShouldBe(3);
        rig.Decision.Ended.ShouldBeFalse("a writer is still writing");
    }
}
