using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace DriveLink.Services;

/// <summary>
/// One worker's write handle. Production uses an SFTP stream; tests use fakes.
/// </summary>
internal interface IWriteTarget : IDisposable
{
    /// <summary>Writes <paramref name="count"/> bytes at <paramref name="offset"/> and pushes them to the server.</summary>
    void WriteAt(long offset, byte[] buffer, int count);
}

/// <summary>
/// Keeps several <c>SSH_FXP_WRITE</c> operations in flight at once so a single
/// large sequential copy can fill the SSH bandwidth-delay product.
///
/// SSH.NET's <see cref="SftpFileStream"/> writes are synchronous and each write is
/// capped to the SSH channel packet size (~32 KiB), so a single stream can only put
/// ~32 KiB "on the wire" per round-trip.  On a latency-bound link that leaves most of
/// the pipe idle (e.g. ~1 MB/s over a 32 ms link that can do 7 MB/s).
///
/// This class fans a file's writes out across up to <c>maxWorkers</c> independent
/// write handles to the same path (SFTP writes carry an explicit offset, so disjoint
/// ranges on separate handles are safe).  Each WinFsp <c>Write</c> callback copies its
/// block into a pooled buffer, hands it off, and returns immediately; background workers
/// perform the actual network writes concurrently.
///
/// Correctness rules (deferred-error model):
///   • A write reported "success" to WinFsp may not yet be acked.  The first worker
///     failure is captured and re-thrown on the next <see cref="Write"/> or
///     <see cref="DrainPending"/>, and returned by <see cref="Complete"/>, so a failed
///     copy never silently looks successful.
///   • <see cref="DrainPending"/> blocks until every queued block has been written;
///     callers MUST drain before a read-after-write or truncate.  The file system calls
///     <see cref="Complete"/> when the last handle closes (WinFsp Cleanup).
///   • <see cref="Complete"/> waits for as long as blocks keep completing.  It gives up
///     only when no block completes for the stall timeout, and then never tears down
///     state a still-running worker uses, so a late worker cannot crash the process.
///   • The bounded queue provides back-pressure: when workers can't keep up the
///     producer blocks (throttling the copy to drain speed) and an extra worker is
///     spun up, up to the cap.
///
/// Degrades gracefully: if extra handles can't be opened it simply runs with fewer
/// workers (worst case one), matching the old single-stream behaviour.
/// </summary>
internal sealed class SftpWriteBehind : IDisposable
{
    private readonly Func<IWriteTarget> _openTarget;
    private readonly string _path;
    private readonly int _maxWorkers;
    private readonly TimeSpan _stallTimeout;

    private readonly BlockingCollection<Job> _queue;
    private readonly List<Worker> _workers = new();
    private readonly object _gate = new();

    private long _enqueued;
    private long _completed;
    private long _knownLength;
    private int _creating;
    private int _abandoned;
    private Exception? _error;
    private bool _completeStarted;
    private bool _completeDone;
    private Exception? _completeResult;

    private readonly struct Job
    {
        public readonly long Offset;
        public readonly byte[] Buffer;   // rented from ArrayPool; returned by the worker
        public readonly int Length;
        public Job(long offset, byte[] buffer, int length)
        {
            Offset = offset; Buffer = buffer; Length = length;
        }
    }

    private sealed class Worker
    {
        public IWriteTarget Target = null!;
        public Thread Thread = null!;
        public bool Exited;
        public int TargetDisposed;
    }

    private sealed class SftpStreamTarget : IWriteTarget
    {
        private readonly SftpClientPool.Lease _lease;
        private readonly SftpFileStream _stream;

        public SftpStreamTarget(SftpClientPool.Lease lease, SftpFileStream stream)
        {
            _lease = lease;
            _stream = stream;
        }

        public void WriteAt(long offset, byte[] buffer, int count)
        {
            if (_stream.Position != offset)
            {
                _stream.Seek(offset, SeekOrigin.Begin);
            }

            _stream.Write(buffer, 0, count);
            _stream.Flush();   // force the SSH_FXP_WRITE now so blocks are actually in flight
        }

        public void Dispose()
        {
            try { _stream.Dispose(); } catch { }
            try { _lease.Dispose(); } catch { }
        }
    }

    /// <summary>Production constructor: each worker opens its own SFTP write handle from the pool.</summary>
    public SftpWriteBehind(SftpClientPool pool, string path, int maxWorkers, long initialLength,
        TimeSpan stallTimeout)
        : this(() => OpenSftpTarget(pool, path), path, maxWorkers, initialLength, stallTimeout)
    {
    }

    /// <summary>Test seam: each worker gets its own target from <paramref name="openTarget"/>.</summary>
    internal SftpWriteBehind(Func<IWriteTarget> openTarget, string path, int maxWorkers,
        long initialLength, TimeSpan stallTimeout)
    {
        _openTarget = openTarget;
        _path = path;
        _maxWorkers = Math.Max(1, maxWorkers);
        _knownLength = Math.Max(0, initialLength);
        _stallTimeout = stallTimeout > TimeSpan.Zero ? stallTimeout : TimeSpan.FromSeconds(1);
        // Bound queued blocks so a fast producer can't balloon memory; also the
        // back-pressure signal that tells us to add a worker.
        _queue = new BlockingCollection<Job>(boundedCapacity: _maxWorkers * 3);
    }

    private static IWriteTarget OpenSftpTarget(SftpClientPool pool, string path)
    {
        var lease = pool.Acquire();
        try
        {
            var stream = lease.Client.Open(path, FileMode.Open, FileAccess.Write);
            return new SftpStreamTarget(lease, stream);
        }
        catch
        {
            try { lease.Dispose(); } catch { }
            throw;
        }
    }

    /// <summary>Best-known file length (max written offset). Optimistic — updated at enqueue time.</summary>
    public long KnownLength => Interlocked.Read(ref _knownLength);

    public void SetKnownLength(long length) => Interlocked.Exchange(ref _knownLength, Math.Max(0, length));

    /// <summary>
    /// Queue a block for asynchronous writing.  Takes ownership of <paramref name="rented"/>
    /// (an ArrayPool buffer) — the worker returns it once written.  May block for
    /// back-pressure.  Must NOT be called while holding a lock that <see cref="DrainPending"/>
    /// also needs, or the two can deadlock.
    /// </summary>
    /// <exception cref="ObjectDisposedException">After <see cref="Complete"/> has started.</exception>
    public void Write(long offset, byte[] rented, int length)
    {
        bool completing;
        lock (_gate) { completing = _completeStarted; }
        if (completing)
        {
            ArrayPool<byte>.Shared.Return(rented);
            throw new ObjectDisposedException(nameof(SftpWriteBehind));
        }

        ThrowIfFaulted(() => ArrayPool<byte>.Shared.Return(rented));

        if (length <= 0)
        {
            ArrayPool<byte>.Shared.Return(rented);
            return;
        }

        // Ensure at least one worker; ramp up when the queue is backing up.
        try
        {
            EnsureWorker(rampIfBusy: _queue.Count >= WorkerCount());
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(rented);
            throw;
        }

        // Count the block before it becomes visible to workers, so _completed can
        // never overtake _enqueued.
        lock (_gate) { _enqueued++; }
        try
        {
            _queue.Add(new Job(offset, rented, length));
        }
        catch (Exception ex)
        {
            // Add throws once Complete has called CompleteAdding.
            ArrayPool<byte>.Shared.Return(rented);
            lock (_gate) { _enqueued--; Monitor.PulseAll(_gate); }
            if (ex is InvalidOperationException or ObjectDisposedException)
            {
                throw new ObjectDisposedException(nameof(SftpWriteBehind));
            }

            throw;
        }

        // Optimistic length bump, only for blocks that were actually queued.
        long end = offset + length;
        long cur;
        while ((cur = Interlocked.Read(ref _knownLength)) < end)
        {
            if (Interlocked.CompareExchange(ref _knownLength, end, cur) == cur)
            {
                break;
            }
        }
    }

    /// <summary>Blocks until every block queued so far has been written.</summary>
    public void DrainPending()
    {
        lock (_gate)
        {
            while (_completed < _enqueued && _error is null)
            {
                Monitor.Wait(_gate);
            }
        }

        ThrowIfFaulted(null);
    }

    /// <summary>
    /// Writes every queued block, closes all write handles and returns the first failure,
    /// or null when everything was written.  Waits as long as blocks keep completing; if
    /// none completes for the stall timeout it returns a <see cref="TimeoutException"/>
    /// without waiting further.  Idempotent and never throws.
    /// </summary>
    public Exception? Complete()
    {
        lock (_gate)
        {
            if (_completeStarted)
            {
                while (!_completeDone)
                {
                    Monitor.Wait(_gate);
                }

                return _completeResult;
            }

            _completeStarted = true;
        }

        try { _queue.CompleteAdding(); } catch { }

        Exception? result;
        bool stalled = false;
        Worker[] workers;

        lock (_gate)
        {
            long lastCompleted = _completed;
            long lastProgress = Environment.TickCount64;
            long stallMs = (long)_stallTimeout.TotalMilliseconds;

            while (!AllWorkersExitedUnsafe())
            {
                if (_completed != lastCompleted)
                {
                    lastCompleted = _completed;
                    lastProgress = Environment.TickCount64;
                }

                long remaining = stallMs - (Environment.TickCount64 - lastProgress);
                if (remaining <= 0)
                {
                    stalled = true;
                    break;
                }

                Monitor.Wait(_gate, (int)Math.Min(remaining, int.MaxValue));
            }

            if (stalled)
            {
                Interlocked.Exchange(ref _abandoned, 1);
                var timeout = new TimeoutException(
                    $"Deferred SFTP writes to '{Path.GetFileName(_path)}' made no progress for " +
                    $"{_stallTimeout.TotalSeconds:0} seconds; the file on the server may be incomplete.");
                _error ??= timeout;
                result = timeout;
            }
            else
            {
                result = _error;
            }

            workers = _workers.ToArray();
        }

        if (stalled)
        {
            // A stalled worker still owns its target and the queue.  Dispose targets off
            // this thread (an SFTP stream's Dispose can wait for its in-flight write), and
            // leave the queue alone: abandoned workers skip remaining blocks, return their
            // buffers and exit on their own.
            foreach (var worker in workers)
            {
                var w = worker;
                ThreadPool.QueueUserWorkItem(_ => DisposeTarget(w));
            }
        }
        else
        {
            // Every worker has exited, so nothing else touches the queue or targets now.
            foreach (var worker in workers)
            {
                DisposeTarget(worker);
            }

            while (_queue.TryTake(out var job))
            {
                ArrayPool<byte>.Shared.Return(job.Buffer);
            }

            try { _queue.Dispose(); } catch { }
        }

        lock (_gate)
        {
            _completeResult = result;
            _completeDone = true;
            Monitor.PulseAll(_gate);
        }

        return result;
    }

    public void Dispose() => Complete();

    private int WorkerCount()
    {
        lock (_gate) { return _workers.Count; }
    }

    // Caller holds _gate.
    private bool AllWorkersExitedUnsafe()
    {
        if (_creating > 0)
        {
            return false;
        }

        foreach (var worker in _workers)
        {
            if (!worker.Exited)
            {
                return false;
            }
        }

        return true;
    }

    private void EnsureWorker(bool rampIfBusy)
    {
        lock (_gate)
        {
            if (_completeStarted)
            {
                return;
            }

            int count = _workers.Count + _creating;
            bool needFirst = count == 0;
            bool canRamp = rampIfBusy && count < _maxWorkers;
            if (!needFirst && !canRamp)
            {
                return;
            }

            _creating++;
        }

        // Open the handle outside the lock: it is a network round-trip, and workers
        // need the lock to report progress meanwhile.
        IWriteTarget? target = null;
        Exception? openError = null;
        try
        {
            target = _openTarget();
        }
        catch (Exception ex)
        {
            openError = ex;
        }

        lock (_gate)
        {
            _creating--;
            if (target != null)
            {
                var worker = new Worker { Target = target };
                worker.Thread = new Thread(() => WorkerLoop(worker))
                {
                    IsBackground = true,
                    Name = "sftp-write-behind",
                };
                _workers.Add(worker);
                worker.Thread.Start();
            }
            else if (_workers.Count == 0 && _creating == 0)
            {
                // No worker at all and we couldn't open a handle — fail now so nobody
                // waits for a drain that can never complete.
                _error ??= openError is SshException
                    ? openError
                    : new SshException($"Could not open an SFTP write handle for '{_path}'.", openError);
                Monitor.PulseAll(_gate);
                throw Rethrowable(_error);
            }
            else
            {
                Monitor.PulseAll(_gate);
            }
        }
    }

    private void WorkerLoop(Worker worker)
    {
        try
        {
            foreach (var job in _queue.GetConsumingEnumerable())
            {
                try
                {
                    if (Volatile.Read(ref _abandoned) == 0 && Volatile.Read(ref _error) is null)
                    {
                        worker.Target.WriteAt(job.Offset, job.Buffer, job.Length);
                    }
                }
                catch (Exception ex)
                {
                    lock (_gate) { _error ??= ex; }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(job.Buffer);
                    lock (_gate) { _completed++; Monitor.PulseAll(_gate); }
                }
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            // The queue was torn down after this worker was abandoned; nothing left to do.
        }
        catch (Exception ex)
        {
            // Never let a background worker take the process down.
            lock (_gate) { _error ??= ex; }
        }
        finally
        {
            DisposeTarget(worker);
            lock (_gate)
            {
                worker.Exited = true;
                Monitor.PulseAll(_gate);
            }
        }
    }

    private static void DisposeTarget(Worker worker)
    {
        if (Interlocked.Exchange(ref worker.TargetDisposed, 1) == 1)
        {
            return;
        }

        try { worker.Target.Dispose(); } catch { }
    }

    private void ThrowIfFaulted(Action? cleanup)
    {
        Exception? e;
        lock (_gate) { e = _error; }
        if (e is null)
        {
            return;
        }

        cleanup?.Invoke();
        throw Rethrowable(e);
    }

    private static SshException Rethrowable(Exception e) =>
        e as SshException ?? new SshException("A deferred SFTP write failed.", e);
}
