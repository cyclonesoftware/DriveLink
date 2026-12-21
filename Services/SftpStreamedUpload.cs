using System.Buffers;
using System.Diagnostics;
using System.IO;
using Renci.SshNet.Common;

namespace DriveLink.Services;

/// <summary>
/// Carries one file's sequential writes as a single SSH.NET streamed upload
/// (<see cref="ISftpConnection.UploadFile"/>, public <c>SftpClient.UploadFile</c>) on one
/// shared connection, so several SFTP writes stay outstanding on one handle
/// (spec sftp-pipelined-io PIPE-2, PIPE-3; ADR 0002 decision 3).
///
/// Rules:
///   • <c>UploadFile</c> creates or truncates the file and writes from offset 0 to the end of
///     its input. Use this class only when that matches the file's state: the handle has just
///     created the file or truncated it to zero, nothing has been written yet, and the first
///     write is at offset 0. Every other write uses handles.
///   • Only a write at <see cref="NextOffset"/> may be accepted. A writer that stops being
///     sequential must call <see cref="Finish"/> first, which ends the upload and waits for
///     every accepted byte to be acknowledged, before it writes anywhere else.
///   • The window counts accepted minus acknowledged bytes (from the upload's callback), so it
///     covers data still queued here and data already sent and not yet answered.
///     <see cref="Write"/> waits while the window is full.
///   • A failed upload is never success: <see cref="Write"/> rethrows it once the upload has
///     ended, and <see cref="Finish"/> returns it. An upload blocked waiting for input does
///     not notice a failed write until its input ends, so callers that need a result call
///     <see cref="Finish"/> rather than waiting for progress.
/// </summary>
internal sealed class SftpStreamedUpload
{
    /// <summary>Unacknowledged data allowed per file (spec PIPE-3, accepted default).</summary>
    internal const long DefaultWindowBytes = 4L * 1024 * 1024;

    private readonly object _gate = new();
    private readonly Queue<Chunk> _queue = new();
    private readonly string _path;
    private readonly long _windowBytes;
    private readonly TimeSpan _stallTimeout;
    private readonly Thread _thread;

    private long _accepted;
    private long _acknowledged;
    private bool _inputComplete;
    private bool _ended;
    private Exception? _error;
    private long _lastProgressTicks;

    // Diagnostics only: when each accepted write's last byte was accepted, to measure how far
    // acknowledgements (raised by SSH.NET on the thread pool) lag behind.
    private readonly SftpTransferStatistics? _stats;
    private readonly Queue<(long End, long Timestamp)> _acceptedAt = new();

    private sealed class Chunk
    {
        public required byte[] Buffer { get; init; }   // rented from ArrayPool

        public required int Length { get; init; }

        public int Consumed { get; set; }
    }

    /// <summary>
    /// Starts the upload on <paramref name="connection"/> on a dedicated thread. The file is
    /// created or truncated by the upload. <paramref name="reportFailure"/> receives the
    /// upload's failure so the owner can take a lost connection out of use.
    /// </summary>
    public SftpStreamedUpload(ISftpConnection connection, string path, long windowBytes, TimeSpan stallTimeout,
        Action<ISftpConnection, Exception> reportFailure, SftpTransferStatistics? stats = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(reportFailure);
        _stats = stats;
        _stats?.Count("upload.started");
        _path = path;
        _windowBytes = Math.Max(1, windowBytes);
        _stallTimeout = stallTimeout > TimeSpan.Zero ? stallTimeout : TimeSpan.FromSeconds(1);
        _lastProgressTicks = Environment.TickCount64;

        var input = new InputStream(this);
        _thread = new Thread(() => Run(connection, input, reportFailure))
        {
            IsBackground = true,
            Name = "sftp-streamed-upload",
        };
        _thread.Start();
    }

    /// <summary>The offset the next sequential write must start at (bytes accepted so far).</summary>
    public long NextOffset
    {
        get
        {
            lock (_gate)
            {
                return _accepted;
            }
        }
    }

    /// <summary>
    /// Accepts <paramref name="count"/> bytes at <see cref="NextOffset"/>, waiting while the
    /// window is full. Throws the upload's failure if it has ended, or an
    /// <see cref="SshOperationTimeoutException"/> if nothing is acknowledged for the stall
    /// timeout while the window is full.
    /// </summary>
    public void Write(byte[] data, int offset, int count)
    {
        if (count <= 0)
        {
            return;
        }

        var rented = ArrayPool<byte>.Shared.Rent(count);
        Buffer.BlockCopy(data, offset, rented, 0, count);
        var waitStart = Environment.TickCount64;
        var waitTimestamp = Stopwatch.GetTimestamp();
        var waited = false;
        lock (_gate)
        {
            // A single write larger than the window is accepted once nothing is outstanding.
            while (!_ended && !_inputComplete
                && _accepted - _acknowledged > 0
                && _accepted + count - _acknowledged > _windowBytes)
            {
                waited = true;
                var remaining = _stallTimeout.TotalMilliseconds - (Environment.TickCount64 - Math.Max(waitStart, _lastProgressTicks));
                if (remaining <= 0)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                    throw new SshOperationTimeoutException(
                        $"Writes to '{Path.GetFileName(_path)}' were not acknowledged for " +
                        $"{_stallTimeout.TotalSeconds:0} seconds.");
                }

                Monitor.Wait(_gate, TimeSpan.FromMilliseconds(Math.Min(remaining, int.MaxValue)));
            }

            if (_ended || _inputComplete)
            {
                ArrayPool<byte>.Shared.Return(rented);
                throw Rethrowable(_error)
                    ?? new SshException($"The streamed upload of '{Path.GetFileName(_path)}' has ended.");
            }

            if (_accepted == _acknowledged)
            {
                _lastProgressTicks = Environment.TickCount64;
            }

            _queue.Enqueue(new Chunk { Buffer = rented, Length = count });
            _accepted += count;
            if (_stats is not null)
            {
                _acceptedAt.Enqueue((_accepted, Stopwatch.GetTimestamp()));
            }

            Monitor.PulseAll(_gate);
        }

        if (_stats is not null)
        {
            _stats.Count("upload.writes");
            _stats.Count("upload.bytes", count);
            if (waited)
            {
                _stats.Duration("upload.window.wait", waitTimestamp);
            }
        }
    }

    /// <summary>
    /// Ends the upload's input and waits until the upload has returned, so every accepted byte
    /// is acknowledged, or it failed. Returns the failure, or null on success. Waits as long as
    /// acknowledgements keep arriving; returns a timeout after the stall timeout without
    /// progress. Idempotent and never throws.
    /// </summary>
    public Exception? Finish()
    {
        var waitStart = Environment.TickCount64;
        var finishTimestamp = Stopwatch.GetTimestamp();
        try
        {
            return FinishCore(waitStart);
        }
        finally
        {
            _stats?.Duration("upload.finish", finishTimestamp);
        }
    }

    private Exception? FinishCore(long waitStart)
    {
        lock (_gate)
        {
            _inputComplete = true;
            Monitor.PulseAll(_gate);
            while (!_ended)
            {
                var remaining = _stallTimeout.TotalMilliseconds - (Environment.TickCount64 - Math.Max(waitStart, _lastProgressTicks));
                if (remaining <= 0)
                {
                    _error ??= new SshOperationTimeoutException(
                        $"Writes to '{Path.GetFileName(_path)}' made no progress for " +
                        $"{_stallTimeout.TotalSeconds:0} seconds; the file on the server may be incomplete.");
                    return _error;
                }

                Monitor.Wait(_gate, TimeSpan.FromMilliseconds(Math.Min(remaining, int.MaxValue)));
            }

            return _error;
        }
    }

    private void Run(ISftpConnection connection, InputStream input, Action<ISftpConnection, Exception> reportFailure)
    {
        Exception? failure = null;
        try
        {
            connection.UploadFile(input, _path, true, OnAcknowledged);
        }
        catch (Exception ex)
        {
            failure = ex;
            try
            {
                reportFailure(connection, ex);
            }
            catch
            {
                // Reporting is best effort; the failure itself is kept below.
            }
        }

        lock (_gate)
        {
            if (failure is null && !_inputComplete)
            {
                // The upload returned before its input ended; the remaining bytes were never written.
                failure = new SshException($"The streamed upload of '{Path.GetFileName(_path)}' ended early.");
            }

            if (failure is null)
            {
                // UploadFile returns after every write it sent has been answered.
                _acknowledged = _accepted;
            }

            _error ??= failure;
            _ended = true;
            while (_queue.Count > 0)
            {
                ArrayPool<byte>.Shared.Return(_queue.Dequeue().Buffer);
            }

            Monitor.PulseAll(_gate);
        }
    }

    // SSH.NET 2026.0.0 reports the end offset of each acknowledged write request, through
    // ThreadPool.QueueUserWorkItem, so callbacks can run late and out of order. Servers answer
    // a handle's writes in order, so the largest value seen never exceeds what is acknowledged.
    private void OnAcknowledged(ulong acknowledged)
    {
        _stats?.Count("upload.ack.callbacks");
        _stats?.SampleThreadPool();
        lock (_gate)
        {
            var value = (long)Math.Min(acknowledged, (ulong)long.MaxValue);
            if (value > _acknowledged)
            {
                _acknowledged = Math.Min(value, _accepted);
                _lastProgressTicks = Environment.TickCount64;
                Monitor.PulseAll(_gate);
                RecordAcknowledgementLagUnsafe();
            }
            else
            {
                _stats?.Count("upload.ack.late-or-out-of-order");
            }
        }
    }

    // Caller holds _gate. Lag = acknowledgement time minus acceptance time of the last byte.
    private void RecordAcknowledgementLagUnsafe()
    {
        if (_stats is null)
        {
            return;
        }

        while (_acceptedAt.Count > 0 && _acceptedAt.Peek().End <= _acknowledged)
        {
            _stats.Duration("upload.ack.lag", _acceptedAt.Dequeue().Timestamp);
        }

        _stats.Max("upload.unacked.max.KiB", (_accepted - _acknowledged) / 1024);
    }

    // Called by the upload thread: blocks until data is queued or the input is complete.
    private int ReadInput(byte[] buffer, int offset, int count)
    {
        if (count <= 0)
        {
            return 0;
        }

        lock (_gate)
        {
            if (_queue.Count == 0 && !_inputComplete && _stats is not null)
            {
                // The upload is waiting for Windows to hand over more data.
                var starved = Stopwatch.GetTimestamp();
                while (_queue.Count == 0 && !_inputComplete)
                {
                    Monitor.Wait(_gate);
                }

                _stats.Duration("upload.input.wait", starved);
            }

            while (_queue.Count == 0 && !_inputComplete)
            {
                Monitor.Wait(_gate);
            }

            _stats?.Count("upload.input.reads");

            var copied = 0;
            while (copied < count && _queue.Count > 0)
            {
                var head = _queue.Peek();
                var n = Math.Min(count - copied, head.Length - head.Consumed);
                Buffer.BlockCopy(head.Buffer, head.Consumed, buffer, offset + copied, n);
                head.Consumed += n;
                copied += n;
                if (head.Consumed == head.Length)
                {
                    ArrayPool<byte>.Shared.Return(_queue.Dequeue().Buffer);
                }
            }

            if (copied > 0)
            {
                Monitor.PulseAll(_gate);
            }

            return copied;
        }
    }

    private static SshException? Rethrowable(Exception? e) => e switch
    {
        null => null,
        SshException ssh => ssh,
        _ => new SshException("A deferred SFTP write failed.", e),
    };

    // The upload's input: what DriveLink has accepted, in order; ends when Finish is called.
    private sealed class InputStream : Stream
    {
        private readonly SftpStreamedUpload _owner;

        public InputStream(SftpStreamedUpload owner) => _owner = owner;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => _owner.ReadInput(buffer, offset, count);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
