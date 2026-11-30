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

        public override int Read(Span<byte> buffer) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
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
        var watch = rig.Decision.WatchExit(_ => exit.Task);
        var read = StartRead(rig);
        rig.Time.Advance(TimeSpan.FromHours(1));
        read.IsCompleted.ShouldBeFalse();

        exit.SetResult();
        await watch.WaitAsync(TestContext.Current.CancellationToken); // the exit is noted when this task ends
        rig.Time.Advance(Grace);
        (await read).ShouldBe(0);
    }
}
