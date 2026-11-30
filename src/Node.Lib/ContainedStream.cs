namespace Node.Lib.Processes;

// On Windows a child's output pipe can have its write end inherited by an unrelated process (native CreateProcess with
// inheritance outside the BCL's process-creation lock, or any Process.Start on a runtime without that lock field; a BCL
// Process.Start cannot while the lock is held), so the reader never sees end of stream when the child exits. These two types end
// the stream a grace period after the child exits: the decision (when) is here, driven by a TimeProvider and an injected
// cancel, so it is tested with fakes; the Windows layer supplies the cancel (CancelIoEx on the pipe handle).
//
// Unix needs none of this: its Process.Start runs inside the BCL's process-creation lock, so no unrelated process can
// inherit a pipe end, and the read ends when the child (and any grandchild it started) closes the write end.

/// <summary>
/// Decides when a read on a child's output stream is ended: once the child has exited, a read that is pending and finds
/// nothing for <see cref="Grace"/> is cancelled. Data restarts the wait (the next read arms it afresh). It never waits on
/// the CPU: a <see cref="TimeProvider"/> timer, and the exit is learned from a task, never polled.
/// </summary>
internal sealed class StreamEndDecision : IDisposable
{
    /// <summary>How long after the child's exit a read may find nothing before the stream ends.</summary>
    internal static readonly TimeSpan DefaultGrace = TimeSpan.FromSeconds(2);

    /// <summary>
    /// While the stream has ended and a read is still pending, the cancel is repeated this often: a cancel only hits I/O
    /// already issued, and a read can be pending in the stream before it has reached the kernel read (a busy thread pool).
    /// </summary>
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(100);

    private readonly TimeProvider _time;
    private readonly Action _cancel;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _watchStop = new();
    private ITimer? _timer;
    private ITimer? _retry;
    private long _generation;
    private int _pending;
    private bool _exited;
    private bool _ended;
    private bool _disposed;

    public StreamEndDecision(TimeProvider time, TimeSpan grace, Action cancel)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(cancel);
        _time = time;
        Grace = grace;
        _cancel = cancel;
    }

    public TimeSpan Grace { get; }

    /// <summary>Whether the decision has ended the stream: reads after this return end of stream.</summary>
    public bool Ended
    {
        get { lock (_gate) { return _ended; } }
    }

    /// <summary>
    /// Learns of the exit from <paramref name="exit"/>, the launch's one exit task (shared by every decision of a launch, so no
    /// decision waits on the process itself); stops with <see cref="Dispose"/>.
    /// </summary>
    /// <returns>A task that ends once the exit is noted, or the exit task faulted or the watch was stopped.</returns>
    public Task WatchExit(Task exit)
    {
        ArgumentNullException.ThrowIfNull(exit);
        var stop = _watchStop.Token;
        return Task.Run(async () =>
        {
            try
            {
                await exit.WaitAsync(stop).ConfigureAwait(false);
                NoteExited();
            }
            catch
            {
                // Disposed, or the exit task faulted: no exit is learned, nothing is ended.
            }
        }, CancellationToken.None);
    }

    /// <summary>The child has exited: a read pending now, or started later, is given the grace.</summary>
    public void NoteExited()
    {
        lock (_gate)
        {
            _exited = true;
            ArmIfNeeded();
        }
    }

    /// <summary>A read is about to wait on the stream.</summary>
    public void ReadStarted()
    {
        lock (_gate)
        {
            _pending++;
            if (_ended && !_disposed)
            {
                // Ended while this read was not yet pending (or it raced the end): cancel it straight away, and keep trying.
                _cancel();
                StartRetry();
                return;
            }
            ArmIfNeeded();
        }
    }

    /// <summary>A read came back, with <paramref name="bytes"/> bytes (0 is end of stream, or a cancelled read).</summary>
    public void ReadCompleted(int bytes)
    {
        lock (_gate)
        {
            _pending--;
            // Whatever came back, the wait this read was under is over; a further read waits afresh.
            Disarm();
            if (_pending <= 0)
            {
                StopRetry();
            }
            if (bytes > 0)
            {
                // Data came back after the end (the end landed as the read returned): a writer is still writing, so the end is
                // withdrawn and the next read that finds nothing is given the grace again.
                _ended = false;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            Disarm();
            StopRetry();
        }
        _watchStop.Cancel();
        _watchStop.Dispose();
    }

    private void ArmIfNeeded()
    {
        if (_disposed || _ended || !_exited || _pending <= 0 || _timer is not null)
        {
            return;
        }
        var generation = ++_generation;
        _timer = _time.CreateTimer(_ => Expire(generation), null, Grace, Timeout.InfiniteTimeSpan);
    }

    private void Disarm()
    {
        _generation++;
        _timer?.Dispose();
        _timer = null;
    }

    private void Expire(long generation)
    {
        lock (_gate)
        {
            if (_disposed || _ended || generation != _generation || _pending <= 0)
            {
                return;
            }
            _ended = true;
            Disarm();
            // Under the lock, so Dispose (which closes the handle the cancel uses) cannot run between the check and the cancel.
            _cancel();
            StartRetry();
        }
    }

    private void StartRetry()
    {
        if (_retry is null && !_disposed && _pending > 0)
        {
            _retry = _time.CreateTimer(_ => Retry(), null, RetryInterval, RetryInterval);
        }
    }

    private void StopRetry()
    {
        _retry?.Dispose();
        _retry = null;
    }

    private void Retry()
    {
        lock (_gate)
        {
            if (_disposed || !_ended || _pending <= 0)
            {
                StopRetry();
                return;
            }
            _cancel();
        }
    }
}

/// <summary>
/// A read-only stream over a child's output pipe that reads through to it, and returns 0 (end of stream) once
/// <see cref="StreamEndDecision"/> has ended it: the cancelled read comes back as 0, not an exception, and every read after.
/// </summary>
internal sealed class EndingReadStream : Stream
{
    private readonly Stream _inner;
    private readonly StreamEndDecision _decision;

    public EndingReadStream(Stream inner, StreamEndDecision decision)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(decision);
        _inner = inner;
        _decision = decision;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_decision.Ended)
        {
            return 0;
        }
        var read = 0;
        _decision.ReadStarted();
        try
        {
            read = _inner.Read(buffer);
            return read;
        }
        catch (Exception e) when (_decision.Ended && IsCancellation(e))
        {
            return 0;
        }
        finally
        {
            _decision.ReadCompleted(read);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_decision.Ended)
        {
            return 0;
        }
        var read = 0;
        _decision.ReadStarted();
        try
        {
            read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            return read;
        }
        catch (Exception e) when (_decision.Ended && !cancellationToken.IsCancellationRequested && IsCancellation(e))
        {
            return 0;
        }
        finally
        {
            _decision.ReadCompleted(read);
        }
    }

    private static bool IsCancellation(Exception e) => e is IOException or OperationCanceledException or ObjectDisposedException;

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // The decision first: it cancels through the handle the inner stream closes.
            _decision.Dispose();
            _inner.Dispose();
        }
        base.Dispose(disposing);
    }
}
