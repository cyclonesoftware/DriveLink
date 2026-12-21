using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using Fsp;
using Fsp.Interop;
using FileInfo = Fsp.Interop.FileInfo;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;
using DriveLink.Helpers;
using DriveLink.Models;

namespace DriveLink.Services;

public class SftpFileSystem : FileSystemBase
{
    // The max number of concurrent SFTP write handles a single large file may fan out
    // across.  8 × ~32 KiB in flight covers the bandwidth-delay product of a typical
    // remote/VPN link (fills the pipe instead of stalling on one synchronous write at a
    // time).  Small files never ramp past one.  The handles share the mount's SSH
    // connections (ADR 0002); they open no connection of their own.
    private const int WriteWorkers = 8;

    // The shared connections of this mount's server, port and account (ADR 0002).
    // Every callback gets its session here; the file system opens no SftpClient itself.
    private SftpConnectionOwner? _connections;

    // True when Connect acquired _connections from the shared registry, so Disconnect
    // releases it. A test or caller that passes an owner keeps its own reference.
    private bool _ownsConnectionsReference;
    private int _connectionsReleased;
    private readonly ConnectionProfile _profile;
    private readonly bool _hideDotFiles;
    private readonly bool _readOnly;
    private readonly TimeSpan _attrCacheTtl;
    private readonly TimeSpan _dirCacheTtl;
    private readonly TimeSpan _negCacheTtl;
    private readonly TimeSpan _operationTimeout;
    private readonly TimeSpan _writeStallTimeout;

    // Optional listing source used by isolated tests in place of the shared
    // connections. When set, directory listing never touches _connections.
    private readonly Func<string, IEnumerable<ISftpFile>>? _listDirectory;

    /// <summary>
    /// Raised on a background thread when the shared connections change between
    /// connected and reconnecting (a lost connection is retried automatically, ADR
    /// 0002). The argument is the current state. Subscribers should not block.
    /// </summary>
    internal event Action<SftpConnectionState>? ConnectionStateChanged;

    /// <summary>
    /// Raised (on a WinFsp thread) when queued writes to a file could not be completed
    /// after its last handle closed: the file on the server may be incomplete. The
    /// arguments are the remote path and the failure. Subscribers should not block.
    /// </summary>
    public event Action<string, Exception>? DeferredWriteFailed;

    // ── Caches ───────────────────────────────────────────────────────────────
    //
    // Attribute cache — avoids a GetAttributes round-trip on every kernel
    // metadata query (GetSecurityByName fires for every path lookup).
    private readonly ConcurrentDictionary<string, (SftpFileAttributes Attrs, DateTime Expires)>
        _attrCache = new(StringComparer.Ordinal);

    // Directory listing cache — avoids re-fetching when navigating back to a
    // folder or when Explorer refreshes a view.  Each entry holds the full
    // pre-built list so ReadDirectoryEntry just iterates in-memory.
    private readonly ConcurrentDictionary<string, (List<(string Name, FileInfo Info)> Entries, DateTime Expires)>
        _dirCache = new(StringComparer.Ordinal);

    // Negative lookup cache — remembers paths that returned "not found" so
    // repeated GetSecurityByName probes (Explorer tries .lnk, desktop.ini,
    // thumbs.db, etc.) don't each trigger a network round-trip.
    private readonly ConcurrentDictionary<string, DateTime>
        _negCache = new(StringComparer.Ordinal);

    public SftpFileSystem(ConnectionProfile profile, bool hideDotFiles = false)
    {
        _profile = profile;
        _hideDotFiles = hideDotFiles;
        _readOnly = profile.ReadOnlyMount;

        var cacheSeconds = Math.Clamp(profile.CacheDurationSeconds, 0, 300);
        _attrCacheTtl = TimeSpan.FromSeconds(cacheSeconds);
        _dirCacheTtl = TimeSpan.FromSeconds(cacheSeconds);
        _negCacheTtl = TimeSpan.FromSeconds(Math.Min(cacheSeconds, 10));
        _operationTimeout = TimeSpan.FromSeconds(Math.Clamp(profile.OperationTimeoutSeconds, 5, 600));
        // A healthy write completes or times out within the operation timeout, so a
        // write-behind that makes no progress for longer than this is stuck.
        _writeStallTimeout = _operationTimeout + TimeSpan.FromSeconds(15);
    }

    // Test seam: lists directories through the given source instead of the shared connections.
    internal SftpFileSystem(ConnectionProfile profile, bool hideDotFiles,
        Func<string, IEnumerable<ISftpFile>> listDirectory)
        : this(profile, hideDotFiles)
    {
        _listDirectory = listDirectory ?? throw new ArgumentNullException(nameof(listDirectory));
    }

    // A mount that uses the given shared owner. The caller holds the owner's registry
    // reference and releases it; Connect starts or joins its connections.
    internal SftpFileSystem(ConnectionProfile profile, bool hideDotFiles, SftpConnectionOwner connections)
        : this(profile, hideDotFiles)
    {
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
    }

    /// <summary>Diagnostic counters for this mount's reads and writes (no paths or contents).</summary>
    internal SftpTransferStatistics TransferStatistics { get; } = new();

    private SftpConnectionOwner Connections => _connections
        ?? throw new SftpConnectionUnavailableException("The file system is not connected.");

    // ── Per-handle context ────────────────────────────────────────────────────
    //
    // Stored in the WinFsp fileDesc slot.  A FileContext owns an SFTP handle, not a
    // connection: its handle is opened on one of the mount's shared connections, which
    // many handles and requests use at once (ADR 0002).
    //
    // The SFTP stream is still opened lazily:
    //   • Open()   → allocates FileContext, NO SSH_FXP_OPEN yet
    //   • Read()   → opens stream on first actual read, then reuses it
    //   • Write()  → same
    //   • Close()  → disposes stream (closes the SFTP handle)

    private sealed class FileContext : IDisposable
    {
        private readonly SftpConnectionOwner _connections;
        private readonly SftpTransferStatistics _stats;
        private ISftpConnection? _connection;   // the shared connection _stream is open on
        private readonly string _path;
        private Stream? _stream;

        public readonly object Lock = new();

        private bool _disposed;

        // Reads fill the request by reading the handle until the request is full or the file
        // ends (spec PIPE-1); the former 256 KiB prefetch is retired (MT-3).

        // ── Write bookkeeping ───────────────────────────────────────────
        //
        // Best-known file length, tracked locally so the common sequential
        // write path never has to issue an FSTAT round-trip (SftpFileStream.Length
        // flushes and stats the server).  -1 = not yet known.
        private long _knownLength = -1;
        private bool _wroteThroughPrimary;

        // Base FileInfo captured at Open/Create so Write can return an updated
        // result (just the new size) without a GetAttributes round-trip.
        private FileInfo _baseInfo;
        private bool _hasBaseInfo;

        // Parent directory listing is evicted once per handle (on first write)
        // instead of on every block, so bulk copies don't churn the dir cache.
        public bool DirCacheInvalidated;

        // ── Async write-behind ──────────────────────────────────────────
        //
        // Engaged lazily on the first sequential write.  Fans a file's writes out
        // across several concurrent SFTP handles to fill the bandwidth-delay product.
        // Small files that only ever get one or two writes never ramp past a single
        // worker, so they don't pay for the extra handles.
        private readonly int _maxWriteWorkers;
        private readonly TimeSpan _writeStallTimeout;
        private SftpWriteBehind? _writeBehind;

        // ── Streamed upload for sequential writes ───────────────────────
        //
        // A file this handle has just created, or truncated to zero, and that is then
        // written from offset 0 in order goes through one SSH.NET streamed upload on one
        // shared connection (spec PIPE-2, PIPE-3). UploadFile creates or truncates the
        // file, so it is started only while _uploadEligible says the server copy is empty
        // and nothing has been written through this handle. The first write that is not at
        // the upload's next offset (and any read, flush, truncate or close) retires the
        // upload first: its input ends and every accepted byte is acknowledged before
        // anything else touches the file. Writes then use the handle-based write-behind.
        private SftpStreamedUpload? _upload;
        private bool _uploadEligible;
        private bool _usedUpload;

        // A failure of the retired upload, raised by later writes and Flush and reported
        // at last-handle Cleanup, so a failed write is never reported as success.
        private Exception? _writeError;

        /// <summary>
        /// Lazy constructor — does NOT open an SFTP handle.  The vast majority of
        /// FileContexts opened by Explorer are for metadata only and never read or
        /// write, so deferring the handle saves an open/close round trip per file.
        /// </summary>
        public FileContext(SftpConnectionOwner connections, string path, int maxWriteWorkers,
            TimeSpan writeStallTimeout, SftpTransferStatistics stats)
        {
            _connections = connections;
            _stats = stats;
            _path = path;
            _maxWriteWorkers = Math.Max(1, maxWriteWorkers);
            _writeStallTimeout = writeStallTimeout;
        }

        /// <summary>
        /// Eager constructor for Create — opens the handle immediately because we know
        /// data will be written right away.
        /// </summary>
        public FileContext(SftpConnectionOwner connections, string path, int maxWriteWorkers,
            TimeSpan writeStallTimeout, SftpTransferStatistics stats, Func<ISftpConnection, Stream> openStream)
            : this(connections, path, maxWriteWorkers, writeStallTimeout, stats)
        {
            var connection = connections.GetConnection(SftpConnectionUse.Data);
            try
            {
                _stream = openStream(connection);
            }
            catch (Exception ex)
            {
                connections.ReportFailure(connection, ex);
                throw;
            }

            _connection = connection;
        }

        public Stream GetOrOpenStreamUnsafe()
        {
            if (_stream != null)
            {
                return _stream;
            }

            // First actual I/O — open the handle on a shared connection now.
            var connection = _connections.GetConnection(SftpConnectionUse.Data);
            try
            {
                try
                {
                    _stream = connection.Open(_path, FileMode.Open, FileAccess.ReadWrite);
                }
                catch (SshException ex) when (!SftpConnectionOwner.IsConnectionFailure(ex))
                {
                    _stream = connection.Open(_path, FileMode.Open, FileAccess.Read);
                }
            }
            catch (Exception ex)
            {
                _connections.ReportFailure(connection, ex);
                throw;
            }

            _connection = connection;
            _stats.Count("handle.opens");
            return _stream;
        }

        /// <summary>
        /// Called after a read on this handle failed. Reports a lost connection to the
        /// owner and, when nothing was ever written through this handle, drops the dead
        /// SFTP handle so the next read reopens it on a healthy connection.
        /// </summary>
        public void OnReadFailure(Exception error)
        {
            lock (Lock)
            {
                var connection = _connection;
                if (connection is null || _disposed)
                {
                    return;
                }

                _connections.ReportFailure(connection, error);
                if (!SftpConnectionOwner.IsConnectionFailure(error) || _wroteThroughPrimary || _writeBehind != null
                    || _usedUpload)
                {
                    return;
                }

                try
                {
                    _stream?.Dispose();
                }
                catch
                {
                    // The handle belongs to a lost session.
                }

                _stream = null;
                _connection = null;
            }
        }

        /// <summary>
        /// Reads <paramref name="count"/> bytes at <paramref name="offset"/>, reading the handle
        /// until the request is full or the file ends (spec PIPE-1). Returns the bytes read;
        /// 0 means end of file. Must be called under Lock, after <see cref="RetireUploadUnsafe"/>
        /// and <see cref="DrainWriteBehind"/>.
        /// </summary>
        public int ReadFullyUnsafe(long offset, byte[] buffer, int count)
        {
            var stream = GetOrOpenStreamUnsafe();
            _stats.Count("read.calls");
            _stats.SampleThreadPool();

            // Seek only when the handle is elsewhere: SSH.NET's Seek always flushes, and a
            // seek outside its buffered window discards its read-ahead.
            if (stream.Position != offset)
            {
                _stats.Count("read.seeks");
                stream.Seek(offset, SeekOrigin.Begin);
            }

            return ReadFully(stream, buffer, count, _stats);
        }

        /// <summary>
        /// Allows the next write at offset 0 to start a streamed upload: this handle has just
        /// created the file or truncated it to zero. Must be called under Lock.
        /// </summary>
        public void AllowUploadWhileEmptyUnsafe()
        {
            if (_upload is null && _writeBehind is null && !_wroteThroughPrimary)
            {
                _uploadEligible = true;
            }
        }

        /// <summary>
        /// Carries a sequential write in the streamed upload when the rules allow it, waiting
        /// while its window is full. Returns false when the write must use handles; any upload
        /// has then been retired and every byte it accepted is acknowledged. Throws a failure
        /// of the upload. Must be called under Lock.
        /// </summary>
        public bool TryWriteSequentialUnsafe(long offset, byte[] data, int count)
        {
            ThrowIfWriteFailedUnsafe();
            if (_upload is null && _uploadEligible && offset == 0 && _writeBehind is null && !_wroteThroughPrimary)
            {
                var connection = _connections.GetConnection(SftpConnectionUse.Data);
                _upload = new SftpStreamedUpload(connection, _path, SftpStreamedUpload.DefaultWindowBytes,
                    _writeStallTimeout, _connections.ReportFailure, _stats);
                _uploadEligible = false;
                _usedUpload = true;
            }

            if (_upload is null)
            {
                // Say why a write could not stream (diagnostics for live PIPE-9 runs).
                _stats.Count(_usedUpload ? "write.handles.after-upload"
                    : _writeBehind is not null ? "write.handles.write-behind-active"
                    : _wroteThroughPrimary ? "write.handles.primary-written"
                    : offset != 0 ? "write.handles.first-write-not-at-0"
                    : "write.handles.file-not-known-empty");
                _uploadEligible = false;
                return false;
            }

            if (offset != _upload.NextOffset)
            {
                // No longer sequential: end the upload and wait for its writes first.
                if (RetireUploadUnsafe("non-sequential") is { } error)
                {
                    throw Rethrowable(error);
                }

                return false;
            }

            try
            {
                _upload.Write(data, 0, count);
            }
            catch (Exception ex)
            {
                RetireUploadUnsafe("write-failed");
                _writeError ??= ex;
                throw;
            }

            _stats.Count("write.path.upload");
            long end = offset + count;
            if (end > _knownLength)
            {
                _knownLength = end;
            }

            return true;
        }

        /// <summary>
        /// Ends the streamed upload, if any, and waits until every byte it accepted is
        /// acknowledged or it failed. Returns that failure (also kept for later writes, Flush
        /// and Cleanup), or null. Must be called under Lock.
        /// </summary>
        public Exception? RetireUploadUnsafe(string reason)
        {
            _uploadEligible = false;
            var upload = _upload;
            if (upload is null)
            {
                return null;
            }

            _stats.Count("upload.retired." + reason);
            var error = upload.Finish();
            _upload = null;
            _knownLength = Math.Max(_knownLength, upload.NextOffset);
            if (error is not null)
            {
                _writeError ??= error;
            }

            return error;
        }

        /// <summary>Throws the kept failure of a retired upload. Must be called under Lock.</summary>
        public void ThrowIfWriteFailedUnsafe()
        {
            if (_writeError is { } error)
            {
                throw Rethrowable(error);
            }
        }

        /// <summary>Seeds the FileInfo template returned by writes. Called after Open/Create.</summary>
        public void SetBaseInfo(FileInfo info)
        {
            _baseInfo    = info;
            _hasBaseInfo = true;
            _knownLength = (long)info.FileSize;
        }

        /// <summary>
        /// Current length as far as we know, querying the server (via the stream)
        /// only the first time — needed for constrained/append writes.
        /// Must be called under Lock (drain the write-behind first for accuracy).
        /// </summary>
        public long GetLengthUnsafe()
        {
            long len = _knownLength;
            if (_writeBehind != null) len = Math.Max(len, _writeBehind.KnownLength);
            if (len < 0)
            {
                len = GetOrOpenStreamUnsafe().Length;
                _knownLength = len;
            }
            return len;
        }

        /// <summary>
        /// Returns the async write-behind engine, creating it on first use.  Must be
        /// called under Lock, but the returned engine's <c>Write</c> must be invoked
        /// WITHOUT Lock held (it can block for back-pressure while a concurrent Drain
        /// needs to make progress).
        /// </summary>
        public SftpWriteBehind AcquireWriteBehindUnsafe()
            => _writeBehind ??= new SftpWriteBehind(
                   OpenWriteTarget, _path, _maxWriteWorkers, _knownLength < 0 ? 0 : _knownLength,
                   _writeStallTimeout);

        // Each write-behind worker gets its own SFTP handle on a shared connection.
        private IWriteTarget OpenWriteTarget()
        {
            var connection = _connections.GetConnection(SftpConnectionUse.Data);
            try
            {
                return new SftpWriteBehind.StreamWriteTarget(
                    connection.Open(_path, FileMode.Open, FileAccess.Write));
            }
            catch (Exception ex)
            {
                _connections.ReportFailure(connection, ex);
                throw;
            }
        }

        /// <summary>Blocks until all queued async writes are written and flushed. Must be called under Lock.</summary>
        public void DrainWriteBehind() => _writeBehind?.DrainPending();

        /// <summary>
        /// Writes <paramref name="count"/> bytes at <paramref name="offset"/>.  Skips the
        /// Seek when the stream is already positioned there, so contiguous writes accumulate
        /// in SSH.NET's 256 KiB buffer and flush as batched SFTP writes instead of one
        /// synchronous round-trip per block.  No per-write Flush — data is flushed on the
        /// WinFsp Flush callback and on Close.  Must be called under Lock.
        /// </summary>
        public void WriteAtUnsafe(long offset, byte[] data, int count)
        {
            var stream = GetOrOpenStreamUnsafe();
            if (stream.Position != offset)
                stream.Seek(offset, SeekOrigin.Begin);
            stream.Write(data, 0, count);
            _wroteThroughPrimary = true;
            long end = offset + count;
            if (end > _knownLength) _knownLength = end;
        }

        /// <summary>Records a length change made outside WriteAtUnsafe (truncate/set-size). Must be called under Lock.</summary>
        public void SetKnownLength(long length)
        {
            _knownLength = length;
            _writeBehind?.SetKnownLength(length);
        }

        /// <summary>Builds the post-write FileInfo from the tracked size — no round-trip.</summary>
        public bool TryBuildWriteResult(out FileInfo info)
        {
            info = _baseInfo;
            if (!_hasBaseInfo) return false;
            long len = _knownLength;
            if (_writeBehind != null) len = Math.Max(len, _writeBehind.KnownLength);
            ulong size = (ulong)Math.Max(len, 0);
            info.FileSize       = size;
            info.AllocationSize = (size + 4095) & ~4095UL;
            return true;
        }

        /// <summary>
        /// Flushes buffered + queued writes to the server: ends any streamed upload and waits
        /// for its acknowledgements, so a failed write surfaces instead of waiting for
        /// progress that never comes. Must be called under Lock.
        /// </summary>
        public void FlushUnsafe()
        {
            RetireUploadUnsafe("flush");
            ThrowIfWriteFailedUnsafe();
            _writeBehind?.DrainPending();
            _stream?.Flush();
        }

        /// <summary>
        /// Writes every queued block and flushes the primary handle, keeping the handles
        /// open. Called when the last user handle closes (WinFsp Cleanup). Returns whether
        /// the handle wrote anything, and the first failure, if any. Never throws.
        /// </summary>
        public (bool Wrote, Exception? Error) CompletePendingWrites()
        {
            lock (Lock)
            {
                if (_disposed)
                {
                    return (false, null);
                }

                bool wrote = _writeBehind != null || _wroteThroughPrimary || _usedUpload;
                RetireUploadUnsafe("cleanup");

                // Reported here once; a later handle on the file starts clean.
                Exception? error = _writeError;
                _writeError = null;
                if (_writeBehind != null)
                {
                    _knownLength = Math.Max(_knownLength, _writeBehind.KnownLength);
                    var writeBehindError = _writeBehind.Complete();
                    error ??= writeBehindError;
                    _writeBehind = null;
                }
                try { _stream?.Flush(); }
                catch (Exception ex) { error ??= ex; }
                return (wrote, error);
            }
        }

        public void Dispose()
        {
            lock (Lock)
            {
                if (_disposed) return;
                _disposed = true;
                // End any streamed upload, then drain and close the async write handles,
                // so all data is committed before we tear down the primary handle.
                try
                {
                    RetireUploadUnsafe("close");
                }
                catch
                {
                    // Close cannot report a failure; Cleanup already did.
                }

                try { _writeBehind?.Dispose(); } catch { }
                _writeBehind = null;
                try { _stream?.Flush(); } catch { }
                try
                {
                    _stream?.Dispose();
                }
                catch (Exception ex) when (SftpConnectionOwner.IsConnectionFailure(ex))
                {
                    // Closing the handle needs the connection; it is already gone.
                }

                _stream = null;
                _connection = null;
            }
        }
    }

    // ── Connection ────────────────────────────────────────────────────────────

    /// <summary>
    /// Starts or joins the shared connections for this mount's server, port and
    /// account. Throws if no connection can be opened; a refused host key becomes an
    /// <see cref="InvalidOperationException"/> carrying the mismatch warning.
    /// </summary>
    public void Connect()
    {
        if (_connections is null)
        {
            _connections = SftpConnectionRegistry.Shared.Acquire(_profile);
            _ownsConnectionsReference = true;
        }

        var connections = _connections;
        connections.StateChanged += OnConnectionsStateChanged;
        try
        {
            connections.EnsureConnected();
        }
        catch (SshConnectionException ex) when (IsHostKeyRefusal(ex, connections))
        {
            var message = connections.HostKeyMismatchMessage!;
            ReleaseConnections();
            throw new InvalidOperationException(message, ex);
        }
        catch
        {
            ReleaseConnections();
            throw;
        }

        // Trust on first use when the shared connections were opened for another
        // mount of the same account: record the key they verified against.
        if (string.IsNullOrWhiteSpace(_profile.HostKeyFingerprint) && connections.TrustedFingerprint is { } learned)
        {
            _profile.HostKeyFingerprint = learned;
        }
    }

    /// <summary>
    /// The Reconnect action for a mounted drive: makes a connection attempt now instead
    /// of at the next scheduled retry and waits for it. Throws an
    /// <see cref="InvalidOperationException"/> with a message for the person if the
    /// attempt fails; automatic retries continue either way.
    /// </summary>
    public void RetryConnectionNow()
    {
        var connections = Connections;
        try
        {
            connections.EnsureConnected();
        }
        catch (SshConnectionException ex) when (IsHostKeyRefusal(ex, connections))
        {
            throw new InvalidOperationException(connections.HostKeyMismatchMessage, ex);
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            throw new InvalidOperationException(
                $"Could not reach '{_profile.Host}:{_profile.Port}' yet. " +
                "DriveLink keeps retrying automatically.\n\n" +
                $"{ex.GetType().Name}: {ex.Message}", ex);
        }
    }

    internal SftpConnectionState ConnectionState => _connections?.State ?? SftpConnectionState.NotConnected;

    public void Disconnect() => ReleaseConnections();

    private static bool IsHostKeyRefusal(SshConnectionException ex, SftpConnectionOwner connections) =>
        ex.DisconnectReason == Renci.SshNet.Messages.Transport.DisconnectReason.KeyExchangeFailed
        && !string.IsNullOrWhiteSpace(connections.HostKeyMismatchMessage);

    private void OnConnectionsStateChanged()
    {
        var connections = _connections;
        if (connections is null || Volatile.Read(ref _connectionsReleased) != 0)
        {
            return;
        }

        ConnectionStateChanged?.Invoke(connections.State);
    }

    private void ReleaseConnections()
    {
        var connections = _connections;
        if (connections is null || Interlocked.Exchange(ref _connectionsReleased, 1) != 0)
        {
            return;
        }

        connections.StateChanged -= OnConnectionsStateChanged;
        if (_ownsConnectionsReference)
        {
            SftpConnectionRegistry.Shared.Release(connections);
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private string RemotePath(string fileName)
    {
        var base_    = _profile.RemotePath.TrimEnd('/');
        var relative = fileName.Replace('\\', '/').TrimStart('/');
        return string.IsNullOrEmpty(relative) ? base_ : $"{base_}/{relative}";
    }

    private static ulong ToFileTime(DateTime dt) => (ulong)dt.ToFileTimeUtc();

    // An SFTP handle returns at most one reply per Read; keep reading until the request
    // is full or the file ends (spec PIPE-1). Returns 0 only at end of file.
    private static int ReadFully(Stream stream, byte[] buffer, int count, SftpTransferStatistics? stats = null)
    {
        var total = 0;
        while (total < count)
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var read = stream.Read(buffer, total, count - total);
            stats?.Duration("read.handle-read", started);
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private static SshException Rethrowable(Exception error) =>
        error as SshException ?? new SshException("A deferred SFTP write failed.", error);

    // ── Attribute cache ───────────────────────────────────────────────────────

    private SftpFileAttributes GetAttributesCached(string remotePath)
    {
        if (_attrCache.TryGetValue(remotePath, out var entry) && DateTime.UtcNow < entry.Expires)
            return entry.Attrs;

        var attrs = Connections.Run(SftpConnectionUse.Metadata, c => c.GetAttributes(remotePath));
        _attrCache[remotePath] = (attrs, DateTime.UtcNow.Add(_attrCacheTtl));
        _negCache.TryRemove(remotePath, out _);
        return attrs;
    }

    /// <summary>
    /// Full invalidation — clears the file's own attr/neg cache AND the parent
    /// directory listing.  Use only for mutations (create, delete, rename, write,
    /// truncate, timestamp change) where the directory listing is stale.
    /// </summary>
    private void InvalidateCache(string remotePath)
    {
        _attrCache.TryRemove(remotePath, out _);
        _negCache.TryRemove(remotePath, out _);
        var trimmed = remotePath.TrimEnd('/');
        int lastSlash = trimmed.LastIndexOf('/');
        if (lastSlash > 0)
            _dirCache.TryRemove(trimmed[..lastSlash], out _);
    }

    /// <summary>
    /// Lightweight invalidation — clears only the file's own attr/neg cache.
    /// Does NOT touch the parent directory listing.  Use for Close and other
    /// non-mutating operations where the directory contents haven't changed.
    /// </summary>
    private void InvalidateFileOnly(string remotePath)
    {
        _attrCache.TryRemove(remotePath, out _);
        _negCache.TryRemove(remotePath, out _);
    }

    /// <summary>
    /// Returns true if the final path segment starts with '.' and dot-file hiding is active.
    /// Used to block access to Linux hidden files when the admin has enabled filtering.
    /// </summary>
    private bool IsDotFile(string fileName)
    {
        if (!_hideDotFiles) return false;
        var name = Path.GetFileName(fileName.TrimEnd('\\', '/'));
        return name.Length > 0 && name[0] == '.';
    }

    // ── FileInfo builders ─────────────────────────────────────────────────────

    private FileInfo BuildFileInfoFromAttrs(SftpFileAttributes attrs)
    {
        var info = new FileInfo
        {
            FileAttributes = attrs.IsDirectory
                ? (uint)System.IO.FileAttributes.Directory
                : (uint)System.IO.FileAttributes.Normal,
            CreationTime   = ToFileTime(attrs.LastWriteTime),
            LastWriteTime  = ToFileTime(attrs.LastWriteTime),
            LastAccessTime = ToFileTime(attrs.LastAccessTime),
            ChangeTime     = ToFileTime(attrs.LastWriteTime),
            FileSize       = (ulong)attrs.Size,
        };
        info.AllocationSize = (info.FileSize + 4095) & ~4095UL;
        return info;
    }

    private static FileInfo BuildFileInfo(ISftpFile f)
    {
        var info = new FileInfo
        {
            FileAttributes = f.IsDirectory
                ? (uint)System.IO.FileAttributes.Directory
                : (uint)System.IO.FileAttributes.Normal,
            CreationTime   = ToFileTime(f.LastWriteTime),
            LastWriteTime  = ToFileTime(f.LastWriteTime),
            LastAccessTime = ToFileTime(f.LastAccessTime),
            ChangeTime     = ToFileTime(f.LastWriteTime),
            FileSize       = (ulong)f.Attributes.Size,
        };
        info.AllocationSize = (info.FileSize + 4095) & ~4095UL;
        return info;
    }

    // ── Volume ────────────────────────────────────────────────────────────────

    public override int GetVolumeInfo(out VolumeInfo volumeInfo)
    {
        volumeInfo = default;
        volumeInfo.TotalSize = 1UL << 40;
        volumeInfo.FreeSize  = 1UL << 39;
        volumeInfo.SetVolumeLabel(_profile.VolumeLabel ?? _profile.Host);
        return STATUS_SUCCESS;
    }

    // ── Metadata ──────────────────────────────────────────────────────────────

    public override int GetSecurityByName(string fileName, out uint fileAttributes,
        ref byte[] securityDescriptor)
    {
        fileAttributes = 0;
        if (IsDotFile(fileName)) return STATUS_OBJECT_NAME_NOT_FOUND;

        var remotePath = RemotePath(fileName);

        // Negative cache: skip the network call if we recently confirmed this path
        // doesn't exist.  Explorer probes dozens of shell-metadata paths per folder
        // (desktop.ini, thumbs.db, *.lnk, Zone.Identifier, etc.) — this avoids
        // one SSH_FXP_STAT round-trip per probe.
        if (_negCache.TryGetValue(remotePath, out var negExpiry) && DateTime.UtcNow < negExpiry)
            return STATUS_OBJECT_NAME_NOT_FOUND;

        try
        {
            var attrs = GetAttributesCached(remotePath);
            fileAttributes = attrs.IsDirectory
                ? (uint)System.IO.FileAttributes.Directory
                : (uint)System.IO.FileAttributes.Normal;
            return STATUS_SUCCESS;
        }
        catch (SftpPathNotFoundException)
        {
            // Only the server's own "no such file" answer is cached as absent (CONN-6).
            _negCache[remotePath] = DateTime.UtcNow.Add(_negCacheTtl);
            return STATUS_OBJECT_NAME_NOT_FOUND;
        }
        catch (Exception ex)
        {
            // Permission denied stays access denied (CONN-9); an unreachable server is
            // a network or I/O error (CONN-5). Neither is cached as absent.
            return StatusFor(ex);
        }
    }

    public override int GetFileInfo(object fileNode, object fileDesc, out FileInfo fileInfo)
    {
        fileInfo = default;
        try
        {
            fileInfo = BuildFileInfoFromAttrs(GetAttributesCached((string)fileNode));
            return STATUS_SUCCESS;
        }
        catch (Exception ex)
        {
            return StatusFor(ex);
        }
    }

    // ── Open / Create / Close ─────────────────────────────────────────────────

    public override int Open(string fileName, uint createOptions, uint grantedAccess,
        out object fileNode, out object fileDesc, out FileInfo fileInfo, out string normalizedName)
    {
        normalizedName = fileName;
        var path = RemotePath(fileName);
        fileNode = path;
        fileDesc = null!;
        fileInfo = default;
        if (IsDotFile(fileName)) return STATUS_OBJECT_NAME_NOT_FOUND;
        try
        {
            var attrs = GetAttributesCached(path);
            fileInfo  = BuildFileInfoFromAttrs(attrs);

            // For files: create a FileContext but do NOT open the SFTP handle yet.
            // The handle is opened lazily in Read/Write only if the caller actually
            // transfers data.  Explorer opens every file in a folder just for shell
            // metadata — without lazy open that would be an SSH_FXP_OPEN + SSH_FXP_CLOSE
            // round-trip per file, serialised over a single SSH channel = seconds of delay.
            if (!attrs.IsDirectory)
            {
                var ctx = new FileContext(Connections, path, WriteWorkers, _writeStallTimeout, TransferStatistics);
                ctx.SetBaseInfo(fileInfo);   // seed size/timestamps for cheap write results
                fileDesc = ctx;
            }

            return STATUS_SUCCESS;
        }
        catch (SshException ex) { return MapException(ex); }
    }

    public override int Create(string fileName, uint createOptions, uint grantedAccess,
        uint fileAttributes, byte[] securityDescriptor, ulong allocationSize,
        out object fileNode, out object fileDesc, out FileInfo fileInfo, out string normalizedName)
    {
        normalizedName = fileName;
        var path = RemotePath(fileName);
        fileNode = path; fileDesc = null!; fileInfo = default;
        if (_readOnly) return STATUS_ACCESS_DENIED;
        if (IsDotFile(fileName)) return STATUS_ACCESS_DENIED;

        // If the target already exists, report a collision so WinFsp falls back to
        // Open.  This is the WinFsp contract for the OPEN_IF / OVERWRITE_IF / SUPERSEDE
        // dispositions — it's what lets Explorer show the merge/replace/skip prompt
        // when copying a folder (or file) over an existing one, instead of a hard
        // "unexpected error".  It also stops OPEN_IF on an existing file from
        // truncating it (FileMode.Create below would otherwise wipe it).
        //
        // Lean on the caches that GetSecurityByName just warmed: a cached attr entry
        // means it exists (collision); a fresh negative-cache entry means it doesn't,
        // so the common brand-new-file path adds no round-trip.  Only fall through to
        // a stat when neither cache can answer.
        if (_attrCache.TryGetValue(path, out var cachedAttr) && DateTime.UtcNow < cachedAttr.Expires)
            return STATUS_OBJECT_NAME_COLLISION;

        bool knownAbsent = _negCache.TryGetValue(path, out var negExp) && DateTime.UtcNow < negExp;
        if (!knownAbsent)
        {
            try
            {
                GetAttributesCached(path);
                return STATUS_OBJECT_NAME_COLLISION;
            }
            catch (SftpPathNotFoundException)
            {
                _negCache[path] = DateTime.UtcNow.Add(_negCacheTtl);
            }
            catch (SshException ex) when (SftpConnectionOwner.IsConnectionFailure(ex))
            {
                // Unreachable is not absent: never cache it, and do not try to create.
                return MapException(ex);
            }
            catch (SshException)
            {
                // Another server answer (such as permission denied on the stat): try the
                // create, which reports its own error, but cache nothing.
            }
        }

        bool isDir = (fileAttributes & (uint)System.IO.FileAttributes.Directory) != 0;
        try
        {
            if (isDir)
            {
                Connections.Run(SftpConnectionUse.Metadata, c => c.CreateDirectory(path));
            }
            else
            {
                // Open eagerly for Create — creating the file server-side now so the
                // async write-behind workers can open their own write handles to it.
                fileDesc = new FileContext(Connections, path, WriteWorkers, _writeStallTimeout, TransferStatistics, connection =>
                {
                    try
                    {
                        return connection.Open(path, FileMode.Create, FileAccess.ReadWrite);
                    }
                    catch (SshException ex) when (!SftpConnectionOwner.IsConnectionFailure(ex))
                    {
                        return connection.Open(path, FileMode.Create, FileAccess.Write);
                    }
                });
            }
            InvalidateCache(path);
            int status = GetFileInfo(path, fileDesc, out fileInfo);
            if (status == STATUS_SUCCESS && fileDesc is FileContext created)
            {
                created.SetBaseInfo(fileInfo);   // seed size/timestamps for cheap write results

                // The file was just created empty, so writes from offset 0 may stream.
                lock (created.Lock)
                {
                    created.AllowUploadWhileEmptyUnsafe();
                }
            }

            return status;
        }
        catch (SshException ex) { return MapException(ex); }
    }

    public override void Close(object fileNode, object fileDesc)
    {
        (fileDesc as FileContext)?.Dispose();
        // Do NOT invalidate any caches here.  Close is called for every file
        // Explorer opens for metadata — clearing even the attr cache would
        // force a fresh SFTP round-trip on the next GetSecurityByName/GetFileInfo.
        // The WinFsp kernel-level cache (FileInfoTimeout = 15s) plus our own
        // userspace _attrCache / _dirCache provide the necessary staleness window.
        // Actual mutations (Create, Delete, Rename, Write) invalidate caches
        // at their own call sites.
    }

    // ── Overwrite / Flush / SetBasicInfo ──────────────────────────────────────
    //
    // These callbacks are required for copy/paste to work.  Without them WinFsp
    // returns STATUS_INVALID_DEVICE_REQUEST ("Invalid MS-DOS function") when
    // Explorer copies files to the mounted drive.

    public override int Overwrite(object fileNode, object fileDesc,
        uint fileAttributes, bool replaceFileAttributes, ulong allocationSize,
        out FileInfo fileInfo)
    {
        fileInfo = default;
        var path = (string)fileNode;
        if (_readOnly) return STATUS_ACCESS_DENIED;
        try
        {
            // Truncate the file to zero length — Explorer will Write the new content.
            if (fileDesc is FileContext ctx)
            {
                lock (ctx.Lock)
                {
                    // Writes the upload accepted must land before the truncate; a failure
                    // stays kept for Flush and Cleanup.
                    ctx.RetireUploadUnsafe("truncate");
                    var stream = ctx.GetOrOpenStreamUnsafe();
                    stream.SetLength(0);
                    ctx.SetKnownLength(0);
                    ctx.AllowUploadWhileEmptyUnsafe();
                }
            }
            else
            {
                Connections.Run(SftpConnectionUse.Data, c => c.WriteAllBytes(path, []));
            }
            InvalidateCache(path);
            return GetFileInfo(path, fileDesc, out fileInfo);
        }
        catch (SshException ex) { return MapException(ex); }
    }

    public override int Flush(object fileNode, object fileDesc, out FileInfo fileInfo)
    {
        fileInfo = default;
        // Writes are buffered in SSH.NET and flushed lazily, so honor the flush
        // request by pushing any buffered data to the server now.
        try
        {
            if (fileDesc is FileContext ctx)
            {
                lock (ctx.Lock)
                {
                    ctx.FlushUnsafe();
                    // Return the tracked size without a GetAttributes round-trip
                    // (Write evicts the attr cache, so GetFileInfo would hit the wire).
                    if (ctx.TryBuildWriteResult(out fileInfo))
                        return STATUS_SUCCESS;
                }
            }

            if (fileNode is string path)
                return GetFileInfo(path, fileDesc, out fileInfo);
            return STATUS_SUCCESS;
        }
        catch (SshException ex) { return MapException(ex); }
    }

    public override int SetBasicInfo(object fileNode, object fileDesc,
        uint fileAttributes, ulong creationTime, ulong lastAccessTime,
        ulong lastWriteTime, ulong changeTime, out FileInfo fileInfo)
    {
        fileInfo = default;
        var path = (string)fileNode;

        // During browsing, Explorer calls SetBasicInfo on every file just to
        // update the last-access time.  Pushing that to the SFTP server would
        // cost 2 round-trips (GetAttributes + SetAttributes) per file — the
        // #1 reason directory browsing was 10x slower than SSHFS-Win.
        //
        // Strategy: if only the access time is being set, accept silently
        // (SSHFS-Win does the same).  Only pay for a network call when the
        // caller is changing the *write* time (copy/paste, touch, etc.).

        bool hasWriteTime = lastWriteTime != 0 && lastWriteTime != ulong.MaxValue;
        if (_readOnly && hasWriteTime) return STATUS_ACCESS_DENIED;

        if (!hasWriteTime)
        {
            // Fast path — no network I/O, just return cached info.
            try { return GetFileInfo(path, fileDesc, out fileInfo); }
            catch { return STATUS_SUCCESS; }
        }

        // Slow path — actually push the timestamp to the server.
        try
        {
            Connections.Run(SftpConnectionUse.Metadata, c =>
            {
                var attrs = c.GetAttributes(path);

                attrs.LastWriteTime = DateTime.FromFileTimeUtc((long)lastWriteTime);

                if (lastAccessTime != 0 && lastAccessTime != ulong.MaxValue)
                {
                    attrs.LastAccessTime = DateTime.FromFileTimeUtc((long)lastAccessTime);
                }

                c.SetAttributes(path, attrs);
            });

            InvalidateFileOnly(path);
            return GetFileInfo(path, fileDesc, out fileInfo);
        }
        catch (SshException)
        {
            // Some SFTP servers reject timestamp changes — don't fail the copy.
            try { return GetFileInfo(path, fileDesc, out fileInfo); }
            catch { return STATUS_SUCCESS; }
        }
    }

    // ── Read ──────────────────────────────────────────────────────────────────

    public override int Read(object fileNode, object fileDesc,
        IntPtr buffer, ulong offset, uint length, out uint bytesTransferred)
    {
        bytesTransferred = 0;
        var buf = ArrayPool<byte>.Shared.Rent((int)length);
        try
        {
            if (fileDesc is FileContext ctx)
            {
                lock (ctx.Lock)
                {
                    // End any streamed upload and flush queued async writes so a
                    // read-after-write on the same handle observes the written bytes
                    // (PIPE-6). An upload failure stays kept for Write, Flush and Cleanup.
                    ctx.RetireUploadUnsafe("read");
                    ctx.DrainWriteBehind();

                    int read = ctx.ReadFullyUnsafe((long)offset, buf, (int)length);
                    if (read > 0)
                    {
                        Marshal.Copy(buf, 0, buffer, read);
                    }

                    bytesTransferred = (uint)read;
                }
            }
            else
            {
                int read = Connections.Run(SftpConnectionUse.Data, c =>
                {
                    using var s = c.Open((string)fileNode, FileMode.Open, FileAccess.Read);
                    s.Seek((long)offset, SeekOrigin.Begin);
                    return ReadFully(s, buf, (int)length);
                });
                if (read > 0)
                {
                    Marshal.Copy(buf, 0, buffer, read);
                }

                bytesTransferred = (uint)read;
            }

            // WinFsp contract: a read that returns no bytes for a non-empty request
            // is end-of-file, not a zero-length success.
            if (bytesTransferred == 0 && length > 0)
                return STATUS_END_OF_FILE;
            return STATUS_SUCCESS;
        }
        catch (Exception ex) when (ex is SshException || SftpConnectionOwner.IsConnectionFailure(ex))
        {
            (fileDesc as FileContext)?.OnReadFailure(ex);
            return StatusFor(ex);
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }

    // ── Write ─────────────────────────────────────────────────────────────────

    public override int Write(object fileNode, object fileDesc,
        IntPtr buffer, ulong offset, uint length,
        bool writeToEndOfFile, bool constrainedIo,
        out uint bytesTransferred, out FileInfo fileInfo)
    {
        bytesTransferred = 0; fileInfo = default;
        if (_readOnly) return STATUS_ACCESS_DENIED;
        var path = (string)fileNode;
        try
        {
            if (fileDesc is FileContext ctx)
            {
                // Constrained-I/O and append writes need a consistent view of the
                // current length, so they run synchronously against the primary handle
                // after draining any in-flight async writes.  These are rare (paging /
                // memory-mapped / append); the common copy path never hits them.
                if (constrainedIo || writeToEndOfFile)
                {
                    var buf = ArrayPool<byte>.Shared.Rent((int)length);
                    try
                    {
                        lock (ctx.Lock)
                        {
                            if (ctx.RetireUploadUnsafe("constrained-or-append") is { } uploadError)
                            {
                                throw Rethrowable(uploadError);
                            }

                            ctx.ThrowIfWriteFailedUnsafe();
                            TransferStatistics.Count("write.path.primary-constrained-or-append");
                            ctx.DrainWriteBehind();
                            long fileLen = ctx.GetLengthUnsafe();
                            long writeAt = (long)offset;
                            if (constrainedIo)
                            {
                                if ((long)offset >= fileLen)
                                    return GetFileInfo(path, fileDesc, out fileInfo);
                                long available = fileLen - (long)offset;
                                if ((long)length > available) length = (uint)available;
                            }
                            if (writeToEndOfFile) writeAt = fileLen;

                            Marshal.Copy(buffer, buf, 0, (int)length);
                            ctx.WriteAtUnsafe(writeAt, buf, (int)length);
                            ctx.FlushUnsafe();
                            bytesTransferred = length;
                            InvalidateWriteCaches(ctx, path);
                            if (ctx.TryBuildWriteResult(out fileInfo))
                                return STATUS_SUCCESS;
                            return GetFileInfo(path, fileDesc, out fileInfo);
                        }
                    }
                    finally { ArrayPool<byte>.Shared.Return(buf); }
                }

                // Fast path — copy the block into a pooled buffer. A sequential write to a
                // file this handle created or truncated goes into the streamed upload,
                // which keeps several writes in flight on one shared connection; Write
                // waits there under ctx.Lock while the upload's window is full (its
                // progress never needs ctx.Lock). Any other write retires the upload
                // first and goes to the async write-behind engine, which spreads writes
                // over handles on the shared connections. Enqueue there is done WITHOUT
                // ctx.Lock held so back-pressure can't deadlock a concurrent drain.
                var jobBuf = ArrayPool<byte>.Shared.Rent((int)length);
                Marshal.Copy(buffer, jobBuf, 0, (int)length);

                SftpWriteBehind? wb = null;
                try
                {
                    lock (ctx.Lock)
                    {
                        InvalidateWriteCaches(ctx, path);
                        if (!ctx.TryWriteSequentialUnsafe((long)offset, jobBuf, (int)length))
                        {
                            TransferStatistics.Count("write.path.write-behind");
                            wb = ctx.AcquireWriteBehindUnsafe();
                        }
                    }
                }
                finally
                {
                    if (wb is null)
                    {
                        ArrayPool<byte>.Shared.Return(jobBuf);
                    }
                }

                // The streamed upload copied the block; otherwise the write-behind takes it.
                wb?.Write((long)offset, jobBuf, (int)length);   // takes ownership of jobBuf
                bytesTransferred = length;

                lock (ctx.Lock) ctx.TryBuildWriteResult(out fileInfo);
                return STATUS_SUCCESS;
            }
            else
            {
                var buf = ArrayPool<byte>.Shared.Rent((int)length);
                try
                {
                    Marshal.Copy(buffer, buf, 0, (int)length);
                    var existing = Connections.Run(SftpConnectionUse.Data, c => c.ReadAllBytes(path));
                    long writeAt = writeToEndOfFile ? existing.Length : (long)offset;

                    if (constrainedIo)
                    {
                        if (writeAt >= existing.Length)
                            return GetFileInfo(path, fileDesc, out fileInfo);
                        long available = existing.Length - writeAt;
                        if ((long)length > available) length = (uint)available;
                    }

                    long newSize = Math.Max(existing.Length, writeAt + length);
                    var  merged  = new byte[newSize];
                    Buffer.BlockCopy(existing, 0, merged, 0, existing.Length);
                    Buffer.BlockCopy(buf,      0, merged, (int)writeAt, (int)length);
                    Connections.Run(SftpConnectionUse.Data, c => c.WriteAllBytes(path, merged));
                    bytesTransferred = length;

                    InvalidateCache(path);
                    return GetFileInfo(path, fileDesc, out fileInfo);
                }
                finally { ArrayPool<byte>.Shared.Return(buf); }
            }
        }
        catch (SshException ex) { return MapException(ex); }
    }

    /// <summary>
    /// Post-write cache maintenance: keep the attr cache from serving a stale size,
    /// and evict the parent directory listing once per handle (not per block).
    /// </summary>
    private void InvalidateWriteCaches(FileContext ctx, string path)
    {
        InvalidateFileOnly(path);
        if (ctx.DirCacheInvalidated) return;
        ctx.DirCacheInvalidated = true;
        var trimmed = path.TrimEnd('/');
        int lastSlash = trimmed.LastIndexOf('/');
        if (lastSlash > 0) _dirCache.TryRemove(trimmed[..lastSlash], out _);
    }

    // ── Directory listing ─────────────────────────────────────────────────────

    public override bool ReadDirectoryEntry(object fileNode, object fileDesc,
        string pattern, string marker, ref object context,
        out string fileName, out FileInfo fileInfo)
    {
        fileName = default!;
        fileInfo = default;

        // A listing failure is not caught here: it propagates to WinFsp, which turns
        // it into an error status through ExceptionHandler instead of reporting an
        // empty or shortened folder (DIR-6).
        if (context is null)
        {
            var remoteDirPath = (string)fileNode;
            var entries = GetDirectoryEntriesCached(remoteDirPath);

            // Every page of a listing uses the same ordinal order (the cached list is
            // stored sorted), and a later page resumes with the first name that sorts
            // strictly after the marker, whether or not the marker is still listed.
            var start = marker is null ? 0 : FirstIndexAfter(entries, marker);
            context = entries.Skip(start).GetEnumerator();
        }

        var enumerator = (IEnumerator<(string Name, FileInfo Info)>)context;
        if (enumerator.MoveNext())
        {
            fileName = enumerator.Current.Name;
            fileInfo = enumerator.Current.Info;
            return true;
        }

        return false;
    }

    // Index of the first entry whose name sorts ordinally after marker, in a list
    // sorted with StringComparer.Ordinal.
    private static int FirstIndexAfter(List<(string Name, FileInfo Info)> entries, string marker)
    {
        int low = 0, high = entries.Count;
        while (low < high)
        {
            var mid = low + (high - low) / 2;
            if (string.CompareOrdinal(entries[mid].Name, marker) <= 0)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        return low;
    }

    /// <summary>
    /// Returns a cached directory listing, fetching from the server only if the
    /// cache entry is missing or expired.  Also pre-warms the attribute cache
    /// from the SSH_FXP_READDIR response so subsequent GetSecurityByName /
    /// GetFileInfo calls for these entries are free.
    /// </summary>
    private List<(string Name, FileInfo Info)> GetDirectoryEntriesCached(string remoteDirPath)
    {
        if (_dirCache.TryGetValue(remoteDirPath, out var cached) && DateTime.UtcNow < cached.Expires)
            return cached.Entries;

        var attrExpiry = DateTime.UtcNow.Add(_attrCacheTtl);

        // The whole listing is read before anything is cached, so a failure part-way
        // through leaves no partial result cached for this folder.
        List<(string Name, FileInfo Info)> entries;
        if (_listDirectory is not null)
        {
            entries = BuildDirectoryEntries(remoteDirPath, _listDirectory(remoteDirPath), attrExpiry);
        }
        else
        {
            // Built inside Run, so a failure part-way through the listing is reported
            // against the connection it happened on.
            entries = Connections.Run(SftpConnectionUse.Metadata,
                c => BuildDirectoryEntries(remoteDirPath, c.ListDirectory(remoteDirPath), attrExpiry));
        }

        _dirCache[remoteDirPath] = (entries, DateTime.UtcNow.Add(_dirCacheTtl));
        return entries;
    }

    private List<(string Name, FileInfo Info)> BuildDirectoryEntries(
        string remoteDirPath, IEnumerable<ISftpFile> listing, DateTime attrExpiry)
    {
        var entries = listing
            .Where(e => e.Name is not "." and not "..")
            .Where(e => !_hideDotFiles || !e.Name.StartsWith('.'))
            .Select(e =>
            {
                var entryPath = $"{remoteDirPath.TrimEnd('/')}/{e.Name}";
                _attrCache[entryPath] = (e.Attributes, attrExpiry);
                _negCache.TryRemove(entryPath, out _);
                return (e.Name, BuildFileInfo(e));
            })
            .ToList();

        // One stable order for every page of this listing (see ReadDirectoryEntry).
        entries.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return entries;
    }

    // ── Mutations ─────────────────────────────────────────────────────────────

    public override int CanDelete(object fileNode, object fileDesc, string fileName)
        => _readOnly ? STATUS_ACCESS_DENIED : STATUS_SUCCESS;

    // Cleanup is called by WinFsp when the last user-mode handle on a file/directory
    // is closed.  CleanupDelete is the flag that means "actually remove this object" —
    // CanDelete only checks permission; the real work belongs here.
    public override void Cleanup(object fileNode, object fileDesc, string fileName, uint flags)
    {
        if ((flags & CleanupDelete) == 0)
        {
            // The last user handle is closing: finish queued writes now, while the
            // caller's CloseHandle is still waiting, rather than later in Close where a
            // failure could only be discarded.
            if (fileDesc is FileContext closing)
            {
                var (wrote, error) = closing.CompletePendingWrites();
                if (wrote)
                    InvalidateFileOnly((string)fileNode);
                if (error != null)
                    ReportDeferredWriteFailure((string)fileNode, error);
            }
            return;
        }
        if (_readOnly) return;

        var path = (string)fileNode;  // fileNode is already the remote path (set in Open/Create)

        // Release the SFTP stream before issuing the delete so the server-side
        // file handle is closed first (some servers reject delete on open handles).
        (fileDesc as FileContext)?.Dispose();

        try
        {
            bool isDir = _attrCache.TryGetValue(path, out var cached) && cached.Attrs.IsDirectory;

            Connections.Run(SftpConnectionUse.Metadata, c =>
            {
                if (isDir)
                {
                    c.DeleteDirectory(path);
                }
                else
                {
                    c.DeleteFile(path);
                }
            });

            InvalidateCache(path);
        }
        catch { /* Cleanup must never throw — WinFsp has no way to handle it */ }
    }

    private void ReportDeferredWriteFailure(string remotePath, Exception error)
    {
        LoggingService.Warn("DeferredWriteFailed",
            $"Queued writes to {Path.GetFileName(remotePath)} could not be completed; " +
            $"the file on the server may be incomplete. {error.GetType().Name}: {error.Message}",
            _profile);
        try { DeferredWriteFailed?.Invoke(remotePath, error); }
        catch { /* Cleanup must never throw */ }
    }

    public override int Rename(object fileNode, object fileDesc,
        string fileName, string newFileName, bool replaceIfExists)
    {
        if (_readOnly) return STATUS_ACCESS_DENIED;
        var oldPath = RemotePath(fileName);
        var newPath = RemotePath(newFileName);
        try
        {
            Connections.Run(SftpConnectionUse.Metadata, c =>
            {
                try
                {
                    c.RenameFile(oldPath, newPath);
                }
                catch (SshException ex) when (replaceIfExists && !SftpConnectionOwner.IsConnectionFailure(ex))
                {
                    // SSH_FXP_RENAME fails if the destination exists on most servers,
                    // but WinFsp asked us to replace it (e.g. a move-with-overwrite).
                    // Remove the destination file, then retry the rename.
                    try
                    {
                        c.DeleteFile(newPath);
                    }
                    catch (SshException deleteError) when (!SftpConnectionOwner.IsConnectionFailure(deleteError))
                    {
                        // Not a plain file, or already gone.
                    }

                    c.RenameFile(oldPath, newPath);
                }
            });
            InvalidateCache(oldPath);
            InvalidateCache(newPath);
            return STATUS_SUCCESS;
        }
        catch (SshException ex) { return MapException(ex); }
    }

    public override int SetFileSize(object fileNode, object fileDesc,
        ulong newSize, bool setAllocationSize, out FileInfo fileInfo)
    {
        fileInfo = default;
        var path = (string)fileNode;

        if (_readOnly) return STATUS_ACCESS_DENIED;

        if (setAllocationSize)
            return GetFileInfo(path, fileDesc, out fileInfo);

        try
        {
            if (fileDesc is FileContext ctx)
            {
                lock (ctx.Lock)
                {
                    // Writes the upload accepted must land before the size changes; a
                    // failure stays kept for Flush and Cleanup.
                    ctx.RetireUploadUnsafe("set-size");
                    var stream = ctx.GetOrOpenStreamUnsafe();
                    stream.SetLength((long)newSize);
                    ctx.SetKnownLength((long)newSize);
                    if (newSize == 0)
                    {
                        ctx.AllowUploadWhileEmptyUnsafe();
                    }
                }
            }
            else
            {
                var existing = Connections.Run(SftpConnectionUse.Data, c => c.ReadAllBytes(path));
                var truncated = new byte[newSize];
                Buffer.BlockCopy(existing, 0, truncated, 0,
                    (int)Math.Min((ulong)existing.Length, newSize));
                Connections.Run(SftpConnectionUse.Data, c => c.WriteAllBytes(path, truncated));
            }
            InvalidateCache(path);
            return GetFileInfo(path, fileDesc, out fileInfo);
        }
        catch (SshException ex) { return MapException(ex); }
    }

    // ── Error mapping ─────────────────────────────────────────────────────────

    // An unreachable or unanswering server reaches Windows as a network or I/O
    // error, never as "not found" (CONN-5); permission denied stays access denied.
    private static int MapException(SshException ex) => ex switch
    {
        SftpPermissionDeniedException => STATUS_ACCESS_DENIED,
        SftpPathNotFoundException => STATUS_OBJECT_NAME_NOT_FOUND,
        SshOperationTimeoutException => STATUS_IO_TIMEOUT,
        SshConnectionException => STATUS_CONNECTION_DISCONNECTED,
        _ => STATUS_UNEXPECTED_IO_ERROR,
    };

    private int StatusFor(Exception ex) => ExceptionHandler(ex);

    // WinFsp turns an exception thrown by a callback (a listing, for example) into the
    // status this returns.
    public override int ExceptionHandler(Exception ex) => ex switch
    {
        SshException ssh => MapException(ssh),
        _ when SftpConnectionOwner.IsConnectionFailure(ex) => STATUS_CONNECTION_DISCONNECTED,
        _ => base.ExceptionHandler(ex),
    };
}
