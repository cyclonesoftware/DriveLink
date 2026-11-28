using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace DriveLink.Services;

/// <summary>
/// Keeps several <c>SSH_FXP_WRITE</c> operations in flight at once so a single
/// large sequential copy can fill the SSH bandwidth-delay product.
///
/// SSH.NET's <see cref="SftpFileStream"/> writes are synchronous and each write is
/// capped to the SSH channel packet size (~32 KiB), so a single stream can only put
/// ~32 KiB "on the wire" per round-trip.  On a latency-bound link that leaves most of
/// the pipe idle (e.g. ~1 MB/s over a 32 ms link that can do 7 MB/s).
///
/// This class fans a file's writes out across up to <c>maxWorkers</c> independent SFTP
/// write handles to the same path (SFTP writes carry an explicit offset, so disjoint
/// ranges on separate handles are safe).  Each WinFsp <c>Write</c> callback copies its
/// block into a pooled buffer, hands it off, and returns immediately; background workers
/// perform the actual network writes concurrently.
///
/// Correctness rules (deferred-error model):
///   • A write reported "success" to WinFsp may not yet be acked.  The first worker
///     failure is captured and re-thrown on the next <see cref="Write"/>,
///     <see cref="DrainPending"/>, or <see cref="Dispose"/> — so a failed copy never
///     silently looks successful.
///   • <see cref="DrainPending"/> blocks until every queued block has been written and
///     flushed; callers MUST drain before a read-after-write, truncate, or close.
///   • The bounded queue provides back-pressure: when workers can't keep up the
///     producer blocks (throttling the copy to drain speed) and an extra worker is
///     spun up, up to the cap.
///
/// Degrades gracefully: if extra handles can't be opened it simply runs with fewer
/// workers (worst case one), matching the old single-stream behaviour.
/// </summary>
internal sealed class SftpWriteBehind : IDisposable
{
    private readonly SftpClientPool _pool;
    private readonly string _path;
    private readonly int _maxWorkers;

    private readonly BlockingCollection<Job> _queue;
    private readonly List<Worker> _workers = new();
    private readonly object _gate = new();

    private long _enqueued;
    private long _completed;
    private long _knownLength;
    private Exception? _error;
    private bool _disposed;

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
        public SftpClientPool.Lease Lease;
        public SftpFileStream Stream = null!;
        public Thread Thread = null!;
    }

    public SftpWriteBehind(SftpClientPool pool, string path, int maxWorkers, long initialLength)
    {
        _pool        = pool;
        _path        = path;
        _maxWorkers  = Math.Max(1, maxWorkers);
        _knownLength = Math.Max(0, initialLength);
        // Bound queued blocks so a fast producer can't balloon memory; also the
        // back-pressure signal that tells us to add a worker.
        _queue = new BlockingCollection<Job>(boundedCapacity: _maxWorkers * 3);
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
    public void Write(long offset, byte[] rented, int length)
    {
        ThrowIfFaulted(() => ArrayPool<byte>.Shared.Return(rented));

        if (length <= 0)
        {
            ArrayPool<byte>.Shared.Return(rented);
            return;
        }

        // Optimistic length bump.
        long end = offset + length;
        long cur;
        while ((cur = Interlocked.Read(ref _knownLength)) < end)
            if (Interlocked.CompareExchange(ref _knownLength, end, cur) == cur) break;

        lock (_gate) { _enqueued++; }

        // Ensure at least one worker; ramp up when the queue is backing up.
        EnsureWorker(rampIfBusy: _queue.Count >= _workers.Count);

        try
        {
            _queue.Add(new Job(offset, rented, length));
        }
        catch (Exception ex)
        {
            // Add can throw if the collection was completed (disposed) mid-flight.
            ArrayPool<byte>.Shared.Return(rented);
            lock (_gate) { _completed++; Monitor.PulseAll(_gate); }
            throw _error is not null ? Rethrowable(_error) : Rethrowable(ex);
        }
    }

    /// <summary>Blocks until every block queued so far has been written and flushed.</summary>
    public void DrainPending()
    {
        lock (_gate)
        {
            while (_completed < _enqueued && _error is null)
                Monitor.Wait(_gate);
        }
        ThrowIfFaulted(null);
    }

    private void EnsureWorker(bool rampIfBusy)
    {
        lock (_gate)
        {
            if (_disposed) return;
            bool needFirst = _workers.Count == 0;
            bool canRamp   = rampIfBusy && _workers.Count < _maxWorkers;
            if (!needFirst && !canRamp) return;

            var worker = TryCreateWorker();
            if (worker != null)
            {
                _workers.Add(worker);
            }
            else if (needFirst)
            {
                // No worker at all and we couldn't open a handle — surface it so the
                // caller doesn't wait forever for a drain that can never complete.
                throw _error is not null
                    ? Rethrowable(_error)
                    : new SshException($"Could not open an SFTP write handle for '{_path}'.");
            }
        }
    }

    // Caller holds _gate.
    private Worker? TryCreateWorker()
    {
        SftpClientPool.Lease lease = default;
        bool acquired = false;
        try
        {
            lease = _pool.Acquire();
            acquired = true;
            var stream = lease.Client.Open(_path, FileMode.Open, FileAccess.Write);
            var worker = new Worker { Lease = lease, Stream = stream };
            worker.Thread = new Thread(() => WorkerLoop(worker))
            {
                IsBackground = true,
                Name = "sftp-write-behind",
            };
            worker.Thread.Start();
            return worker;
        }
        catch
        {
            if (acquired) { try { lease.Dispose(); } catch { } }
            return null;
        }
    }

    private void WorkerLoop(Worker worker)
    {
        foreach (var job in _queue.GetConsumingEnumerable())
        {
            try
            {
                if (_error is null)
                {
                    var s = worker.Stream;
                    if (s.Position != job.Offset)
                        s.Seek(job.Offset, SeekOrigin.Begin);
                    s.Write(job.Buffer, 0, job.Length);
                    s.Flush();   // force the SSH_FXP_WRITE now so blocks are actually in flight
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

    private void ThrowIfFaulted(Action? cleanup)
    {
        Exception? e;
        lock (_gate) { e = _error; }
        if (e is null) return;
        cleanup?.Invoke();
        throw Rethrowable(e);
    }

    private static SshException Rethrowable(Exception e) =>
        e as SshException ?? new SshException("A deferred SFTP write failed.", e);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        try { _queue.CompleteAdding(); } catch { }

        Worker[] workers;
        lock (_gate) { workers = _workers.ToArray(); }

        // Let workers finish draining the queue, then join.
        foreach (var w in workers)
        {
            try { w.Thread.Join(TimeSpan.FromSeconds(30)); } catch { }
        }

        foreach (var w in workers)
        {
            try { w.Stream.Flush(); } catch { }
            try { w.Stream.Dispose(); } catch { }
            try { w.Lease.Dispose(); } catch { }
        }

        // Return any buffers the workers didn't get to.
        while (_queue.TryTake(out var job))
            ArrayPool<byte>.Shared.Return(job.Buffer);

        try { _queue.Dispose(); } catch { }
    }
}
