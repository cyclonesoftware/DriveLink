using System.IO;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using DriveLink.Models;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace DriveLink.Services;

/// <summary>One SSH/SFTP session. Production wraps an SSH.NET client; tests use fakes.</summary>
internal interface ISftpConnection : IDisposable
{
    bool IsConnected { get; }

    SftpFileAttributes GetAttributes(string path);

    IEnumerable<ISftpFile> ListDirectory(string path);

    Stream Open(string path, FileMode mode, FileAccess access);

    // Further operations are default members so that synthetic connections only
    // implement what they use (the connection-budget acceptance tests rely on this).
    void CreateDirectory(string path) => throw new NotSupportedException();

    void DeleteFile(string path) => throw new NotSupportedException();

    void DeleteDirectory(string path) => throw new NotSupportedException();

    void RenameFile(string oldPath, string newPath) => throw new NotSupportedException();

    void SetAttributes(string path, SftpFileAttributes attributes) => throw new NotSupportedException();

    byte[] ReadAllBytes(string path) => throw new NotSupportedException();

    void WriteAllBytes(string path, byte[] bytes) => throw new NotSupportedException();

    // SSH.NET's public SftpClient.UploadFile(Stream, string, bool, Action<ulong>): creates
    // or truncates the file, then writes the input from offset 0 to its end, keeping many
    // writes outstanding on one handle. The callback receives the bytes acknowledged so far.
    void UploadFile(Stream input, string path, bool canOverride, Action<ulong>? uploadCallback)
        => throw new NotSupportedException();
}

/// <summary>Opens one SSH/SFTP session, raising <c>verifyHostKey</c> for its host key.</summary>
internal interface ISftpConnectionFactory
{
    ISftpConnection Connect(ConnectionProfile profile,
        EventHandler<HostKeyEventArgs> verifyHostKey, CancellationToken cancellationToken);
}

internal enum SftpConnectionState
{
    NotConnected,
    Connected,
    Reconnecting,
    Closed,
}

/// <summary>What a caller needs a shared connection for; decides which session it prefers.</summary>
internal enum SftpConnectionUse
{
    /// <summary>Lookups, listings and other short requests.</summary>
    Metadata,

    /// <summary>File handles, reads and writes.</summary>
    Data,
}

/// <summary>No shared connection is available now; the owner is reconnecting or closed.</summary>
internal sealed class SftpConnectionUnavailableException : SshConnectionException
{
    public SftpConnectionUnavailableException(string message)
        : base(message, Renci.SshNet.Messages.Transport.DisconnectReason.ConnectionLost)
    {
    }
}

/// <summary>
/// Hands out one <see cref="SftpConnectionOwner"/> per server, port and account
/// (ADR 0002): every mount of the same account shares its connections, and the last
/// release closes them. Connection attempts to one server and port run one at a time,
/// across accounts.
/// </summary>
internal sealed class SftpConnectionRegistry
{
    private readonly ISftpConnectionFactory _factory;
    private readonly TimeProvider _timeProvider;
    private readonly bool _writeLog;
    private readonly object _lock = new();
    private readonly Dictionary<string, SftpConnectionOwner> _owners = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SemaphoreSlim> _serverGates = new(StringComparer.Ordinal);

    internal SftpConnectionRegistry(ISftpConnectionFactory factory, TimeProvider timeProvider)
        : this(factory, timeProvider, writeLog: false)
    {
    }

    private SftpConnectionRegistry(ISftpConnectionFactory factory, TimeProvider timeProvider, bool writeLog)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _writeLog = writeLog;
    }

    /// <summary>The process-wide registry used by mounts. Only it writes to the application log.</summary>
    internal static SftpConnectionRegistry Shared { get; } =
        new(new SshNetSftpConnectionFactory(), TimeProvider.System, writeLog: true);

    /// <summary>Returns the owner for the profile's server, port and account, adding a reference.</summary>
    internal SftpConnectionOwner Acquire(ConnectionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var key = SharingKey(profile);
        lock (_lock)
        {
            if (!_owners.TryGetValue(key, out var owner))
            {
                var serverKey = ServerKey(profile);
                if (!_serverGates.TryGetValue(serverKey, out var gate))
                {
                    gate = new SemaphoreSlim(1, 1);
                    _serverGates[serverKey] = gate;
                }

                owner = new SftpConnectionOwner(key, profile, _factory, _timeProvider, gate, _writeLog);
                _owners[key] = owner;
            }

            owner.References++;
            return owner;
        }
    }

    /// <summary>Drops a reference; the last one closes the owner's connections.</summary>
    internal void Release(SftpConnectionOwner owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        lock (_lock)
        {
            if (owner.References <= 0)
            {
                return;
            }

            owner.References--;
            if (owner.References > 0)
            {
                return;
            }

            if (_owners.TryGetValue(owner.Key, out var current) && ReferenceEquals(current, owner))
            {
                _owners.Remove(owner.Key);
            }
        }

        owner.Close();
    }

    private static string ServerKey(ConnectionProfile profile) =>
        $"{profile.Host.Trim().ToLowerInvariant()}:{profile.Port}";

    // Server, port, account and credential identity, compared as opaque strings: no
    // secret is decrypted. The pinned host-key fingerprint is part of the key too, so
    // mounts that pin different keys never share a session verified against another's.
    // The key stays in memory and is never logged.
    private static string SharingKey(ConnectionProfile profile) => string.Join('\0',
        ServerKey(profile),
        profile.Username ?? string.Empty,
        profile.PasswordEncrypted ?? string.Empty,
        profile.PrivateKeyPath ?? string.Empty,
        profile.PrivateKeyPassphraseEncrypted ?? string.Empty,
        HostKeyPolicy.NormalizeFingerprint(profile.HostKeyFingerprint) ?? string.Empty);
}

/// <summary>
/// Owns the at most <see cref="Budget"/> SSH connections that all mounts of one server,
/// port and account share (ADR 0002). Callers never wait for a connection attempt: with
/// no healthy connection they get <see cref="SftpConnectionUnavailableException"/> at
/// once. Lost connections are reopened in the background, one attempt at a time, with
/// growing waits between failed attempts; <see cref="ReconnectNow"/> retries at once.
/// Every connection is verified against the same host-key policy (SSHNET-SEC-2).
/// </summary>
internal sealed class SftpConnectionOwner
{
    internal const int Budget = 3;

    private static readonly TimeSpan[] RetryWaits =
    {
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
    };

    private static readonly TimeSpan HealthCheckInterval = TimeSpan.FromSeconds(20);

    private readonly ConnectionProfile _profile;
    private readonly ISftpConnectionFactory _factory;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _serverGate;
    private readonly bool _writeLog;
    private readonly TimeSpan _connectWait;
    private readonly EventHandler<HostKeyEventArgs> _verifyHostKey;
    private readonly CancellationTokenSource _closing = new();
    private readonly object _lock = new();
    private readonly ISftpConnection?[] _slots = new ISftpConnection?[Budget];

    private SftpConnectionState _state = SftpConnectionState.NotConnected;
    private string? _trustedFingerprint;
    private volatile string? _hostKeyMismatchMessage;
    private bool _everConnected;
    private bool _loopRunning;
    private bool _runNow;
    private int _failures;
    private long _attemptsStarted;
    private long _attemptsCompleted;
    private Exception? _lastAttemptError;
    private ITimer? _retryTimer;
    private ITimer? _healthTimer;
    private int _healthCheckRunning;
    private int _nextData;

    internal SftpConnectionOwner(string key, ConnectionProfile profile, ISftpConnectionFactory factory,
        TimeProvider timeProvider, SemaphoreSlim serverGate, bool writeLog)
    {
        Key = key;
        _profile = profile;
        _factory = factory;
        _time = timeProvider;
        _serverGate = serverGate;
        _writeLog = writeLog;
        _trustedFingerprint = HostKeyPolicy.NormalizeFingerprint(profile.HostKeyFingerprint);
        _connectWait = TimeSpan.FromSeconds(2 * Math.Clamp(profile.ConnectionTimeoutSeconds, 1, 300) + 10);
        _verifyHostKey = VerifyHostKey;
    }

    /// <summary>Raised on a thread-pool thread when <see cref="State"/> may have changed.</summary>
    internal event Action? StateChanged;

    internal string Key { get; }

    /// <summary>Mount references; read and written only under the registry's lock.</summary>
    internal int References { get; set; }

    internal SftpConnectionState State
    {
        get
        {
            lock (_lock)
            {
                return _state;
            }
        }
    }

    /// <summary>The message for the last refused host key, until a connection succeeds.</summary>
    internal string? HostKeyMismatchMessage => _hostKeyMismatchMessage;

    /// <summary>The fingerprint every connection is checked against (learned on first use if none was pinned).</summary>
    internal string? TrustedFingerprint
    {
        get
        {
            lock (_lock)
            {
                return _trustedFingerprint;
            }
        }
    }

    /// <summary>
    /// Starts or joins the shared connections: returns at once if one is healthy,
    /// otherwise asks for an immediate attempt and waits for it. Throws the attempt's
    /// failure. Used when a mount starts and by the person's Reconnect action.
    /// </summary>
    internal void EnsureConnected()
    {
        long mark;
        lock (_lock)
        {
            ThrowIfClosedUnsafe();
            PruneUnsafe(out var dead);
            DisposeLater(dead);
            if (HasHealthyUnsafe())
            {
                return;
            }

            mark = _attemptsStarted;
            RequestAttemptNowUnsafe();
        }

        // Real time: this bounds how long a mount or the Reconnect action waits.
        var waited = System.Diagnostics.Stopwatch.StartNew();
        lock (_lock)
        {
            while (true)
            {
                ThrowIfClosedUnsafe();
                if (HasHealthyUnsafe())
                {
                    return;
                }

                if (_attemptsCompleted > mark && _lastAttemptError is { } error)
                {
                    ExceptionDispatchInfo.Throw(error);
                }

                var remaining = _connectWait - waited.Elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    throw new SftpConnectionUnavailableException(
                        $"No connection to '{_profile.Host}:{_profile.Port}' could be opened in time.");
                }

                Monitor.Wait(_lock, remaining);
            }
        }
    }

    /// <summary>The Reconnect action: makes a connection attempt now instead of at the next scheduled retry.</summary>
    internal void ReconnectNow()
    {
        List<ISftpConnection>? dead;
        lock (_lock)
        {
            if (_state == SftpConnectionState.Closed)
            {
                return;
            }

            PruneUnsafe(out dead);
            RequestAttemptNowUnsafe();
        }

        DisposeLater(dead);
    }

    /// <summary>
    /// A healthy shared connection for one request, without waiting for any connection
    /// attempt. Throws <see cref="SftpConnectionUnavailableException"/> when none is open.
    /// </summary>
    internal ISftpConnection GetConnection(SftpConnectionUse use)
    {
        List<ISftpConnection>? dead = null;
        Action? raise = null;
        ISftpConnection? chosen = null;
        lock (_lock)
        {
            if (_state == SftpConnectionState.Closed)
            {
                throw new SftpConnectionUnavailableException("The connection to the server has been closed.");
            }

            // Lookups and listings prefer the first session; file data rotates over
            // the others, so a long transfer does not queue behind browsing or vice versa.
            var dataStart = use == SftpConnectionUse.Data ? (Interlocked.Increment(ref _nextData) & 1) + 1 : 0;
            for (var n = 0; n < Budget && chosen is null; n++)
            {
                var index = use == SftpConnectionUse.Data ? (n == 2 ? 0 : (n == 0 ? dataStart : 3 - dataStart)) : n;
                var connection = _slots[index];
                if (connection is null)
                {
                    continue;
                }

                if (!IsAlive(connection))
                {
                    _slots[index] = null;
                    (dead ??= new List<ISftpConnection>()).Add(connection);
                    continue;
                }

                chosen = connection;
            }

            if (dead is not null)
            {
                raise = OnConnectionsLostUnsafe();
            }
        }

        DisposeLater(dead);
        Raise(raise);
        return chosen ?? throw new SftpConnectionUnavailableException(
            $"The server '{_profile.Host}:{_profile.Port}' is not connected; DriveLink is reconnecting.");
    }

    /// <summary>Runs one request on a shared connection, reporting a lost connection.</summary>
    internal T Run<T>(SftpConnectionUse use, Func<ISftpConnection, T> operation)
    {
        var connection = GetConnection(use);
        try
        {
            return operation(connection);
        }
        catch (Exception ex)
        {
            ReportFailure(connection, ex);
            throw;
        }
    }

    internal void Run(SftpConnectionUse use, Action<ISftpConnection> operation) =>
        Run(use, connection =>
        {
            operation(connection);
            return true;
        });

    /// <summary>
    /// Called after a request on <paramref name="connection"/> failed. A connection
    /// failure or timeout takes that connection out of use (requests on it would each
    /// wait the operation timeout) and starts reconnecting; server answers such as
    /// "not found" or "permission denied" change nothing.
    /// </summary>
    internal void ReportFailure(ISftpConnection connection, Exception error)
    {
        if (!IsConnectionFailure(error) && IsAlive(connection))
        {
            return;
        }

        Action? raise = null;
        var removed = false;
        lock (_lock)
        {
            var index = Array.IndexOf(_slots, connection);
            if (index >= 0)
            {
                _slots[index] = null;
                removed = true;
                raise = OnConnectionsLostUnsafe();
            }
        }

        if (removed)
        {
            DisposeLater(new List<ISftpConnection> { connection });
        }

        Raise(raise);
    }

    /// <summary>True for failures that mean the session is gone or not answering, not a server status.</summary>
    internal static bool IsConnectionFailure(Exception error) => error switch
    {
        SshConnectionException => true,
        SshOperationTimeoutException => true,
        ProxyException => true,
        SocketException => true,
        ObjectDisposedException => true,
        IOException => true,
        AggregateException aggregate => aggregate.InnerExceptions.Any(IsConnectionFailure),
        _ => false,
    };

    internal void Close()
    {
        List<ISftpConnection> connections = new();
        Action? raise;
        lock (_lock)
        {
            if (_state == SftpConnectionState.Closed)
            {
                return;
            }

            raise = SetStateUnsafe(SftpConnectionState.Closed);
            CancelRetryTimerUnsafe();
            _healthTimer?.Dispose();
            _healthTimer = null;
            for (var i = 0; i < Budget; i++)
            {
                if (_slots[i] is { } connection)
                {
                    connections.Add(connection);
                    _slots[i] = null;
                }
            }

            Monitor.PulseAll(_lock);
        }

        try
        {
            _closing.Cancel();
        }
        catch (AggregateException)
        {
            // A cancellation callback failed; the owner is closed regardless.
        }

        foreach (var connection in connections)
        {
            SafeDispose(connection);
        }

        Raise(raise);
    }

    // ── Connection attempts ──────────────────────────────────────────────────

    private void RequestAttemptNowUnsafe()
    {
        _runNow = true;
        CancelRetryTimerUnsafe();
        StartAttemptsUnsafe();
    }

    private void StartAttemptsUnsafe()
    {
        if (_loopRunning || _state == SftpConnectionState.Closed)
        {
            return;
        }

        if (!NeedsConnectionUnsafe())
        {
            _runNow = false;
            return;
        }

        _loopRunning = true;
        _ = Task.Run(RunAttemptsAsync);
    }

    // The only place connections are opened. One loop per owner, and the registry's
    // per-server gate keeps attempts to one server and port to one at a time.
    private async Task RunAttemptsAsync()
    {
        while (true)
        {
            long attempt;
            lock (_lock)
            {
                if (_state == SftpConnectionState.Closed || !NeedsConnectionUnsafe())
                {
                    _runNow = false;
                    _loopRunning = false;
                    Monitor.PulseAll(_lock);
                    return;
                }

                _runNow = false;
                attempt = ++_attemptsStarted;
            }

            ISftpConnection? opened = null;
            Exception? error = null;
            try
            {
                await _serverGate.WaitAsync(_closing.Token).ConfigureAwait(false);
                try
                {
                    opened = _factory.Connect(_profile, _verifyHostKey, _closing.Token);
                }
                finally
                {
                    _serverGate.Release();
                }
            }
            catch (Exception ex)
            {
                error = ex;
            }

            ISftpConnection? discard = null;
            Action? raise = null;
            var stop = false;
            var wasEverConnected = false;
            var nextWait = TimeSpan.Zero;
            lock (_lock)
            {
                _attemptsCompleted = attempt;
                _lastAttemptError = error;
                wasEverConnected = _everConnected;
                if (_state == SftpConnectionState.Closed)
                {
                    discard = opened;
                    _loopRunning = false;
                    stop = true;
                }
                else if (opened is not null)
                {
                    var index = Array.IndexOf(_slots, null);
                    if (index >= 0)
                    {
                        _slots[index] = opened;
                    }
                    else
                    {
                        discard = opened;
                    }

                    _failures = 0;
                    _everConnected = true;
                    _hostKeyMismatchMessage = null;
                    raise = SetStateUnsafe(SftpConnectionState.Connected);
                    StartHealthChecksUnsafe();
                }
                else
                {
                    _failures++;
                    if (_everConnected && !HasHealthyUnsafe())
                    {
                        raise = SetStateUnsafe(SftpConnectionState.Reconnecting);
                    }

                    if (!_runNow)
                    {
                        // Before the first connection no mount is running: the caller
                        // of EnsureConnected reports the failure and nothing retries.
                        if (_everConnected)
                        {
                            nextWait = ScheduleRetryUnsafe();
                        }

                        _loopRunning = false;
                        stop = true;
                    }
                }

                Monitor.PulseAll(_lock);
            }

            if (discard is not null)
            {
                SafeDispose(discard);
            }

            if (error is not null && wasEverConnected && _writeLog)
            {
                LoggingService.Warn("ConnectionAttemptFailed",
                    $"Could not open an SSH connection ({error.GetType().Name}: {error.Message}). " +
                    (nextWait > TimeSpan.Zero ? $"Next attempt in {nextWait.TotalSeconds:0} s." : "Retrying."),
                    _profile);
            }

            Raise(raise);
            if (stop)
            {
                return;
            }
        }
    }

    private TimeSpan ScheduleRetryUnsafe()
    {
        CancelRetryTimerUnsafe();
        var wait = RetryWaits[Math.Clamp(_failures - 1, 0, RetryWaits.Length - 1)];
        ITimer? timer = null;
        timer = _time.CreateTimer(_ => OnRetryTimer(timer), null, wait, Timeout.InfiniteTimeSpan);
        _retryTimer = timer;
        return wait;
    }

    private void OnRetryTimer(ITimer? timer)
    {
        lock (_lock)
        {
            if (timer is null || !ReferenceEquals(_retryTimer, timer))
            {
                return;
            }

            CancelRetryTimerUnsafe();
            _runNow = true;
            StartAttemptsUnsafe();
        }
    }

    private void CancelRetryTimerUnsafe()
    {
        _retryTimer?.Dispose();
        _retryTimer = null;
    }

    // A lost connection is reopened at once unless a retry wait is already running
    // (then the schedule stands) or an attempt is already in progress. Callers that
    // find no connection never add attempts.
    private Action? OnConnectionsLostUnsafe()
    {
        Action? raise = null;
        if (_state == SftpConnectionState.Connected && !HasHealthyUnsafe())
        {
            raise = SetStateUnsafe(SftpConnectionState.Reconnecting);
        }

        if (!_loopRunning && _retryTimer is null && _state != SftpConnectionState.Closed)
        {
            _runNow = true;
            StartAttemptsUnsafe();
        }

        return raise;
    }

    // ── Health checks ────────────────────────────────────────────────────────
    //
    // SSH keepalive alone does not reliably notice a silent drop (a VPN that dies
    // without a TCP reset), so each open connection is probed with a cheap request.

    private void StartHealthChecksUnsafe()
    {
        _healthTimer ??= _time.CreateTimer(_ => HealthCheck(), null, HealthCheckInterval, HealthCheckInterval);
    }

    private void HealthCheck()
    {
        if (Interlocked.Exchange(ref _healthCheckRunning, 1) == 1)
        {
            return;
        }

        try
        {
            ISftpConnection?[] snapshot;
            lock (_lock)
            {
                if (_state == SftpConnectionState.Closed)
                {
                    return;
                }

                snapshot = (ISftpConnection?[])_slots.Clone();
            }

            foreach (var connection in snapshot)
            {
                if (connection is null)
                {
                    continue;
                }

                try
                {
                    if (!IsAlive(connection))
                    {
                        throw new SftpConnectionUnavailableException("The SSH session is no longer connected.");
                    }

                    connection.GetAttributes(_profile.RemotePath);
                }
                catch (Exception ex)
                {
                    // Any server answer ("not found", "denied") proves the session is alive.
                    ReportFailure(connection, ex);
                }
            }
        }
        finally
        {
            Volatile.Write(ref _healthCheckRunning, 0);
        }
    }

    // ── Host-key verification (SSHNET-SEC-2) ─────────────────────────────────

    // The one handler given to the factory for every connection, at mount and on
    // every reconnect. SHA256 fingerprints are normalised by HostKeyPolicy; a mismatch
    // is refused and the pinned value is never changed. Only a profile with no pinned
    // fingerprint learns the first key presented (trust on first use, as before).
    private void VerifyHostKey(object? sender, HostKeyEventArgs e)
    {
        string? trusted;
        lock (_lock)
        {
            trusted = _trustedFingerprint;
        }

        var decision = HostKeyPolicy.Evaluate(trusted, e.FingerPrintSHA256);
        e.CanTrust = decision.CanTrust;

        if (decision.IsFirstUse)
        {
            // Attempts to one server run one at a time, so only one first use can happen;
            // ??= keeps a value already learned all the same.
            lock (_lock)
            {
                _trustedFingerprint ??= decision.PresentedFingerprint;
            }

            _profile.HostKeyFingerprint = decision.PresentedFingerprint;
            return;
        }

        if (!e.CanTrust)
        {
            _hostKeyMismatchMessage =
                $"The SSH host key for '{_profile.Host}:{_profile.Port}' does not match " +
                "the trusted fingerprint saved for this connection.\n\n" +
                $"Trusted:  {decision.TrustedFingerprint}\n" +
                $"Received: {decision.PresentedFingerprint}\n\n" +
                "This can happen after a legitimate server rebuild, but it can also indicate " +
                "a man-in-the-middle attack. Verify the server fingerprint before reconnecting.";
            if (_writeLog)
            {
                LoggingService.Warn("HostKeyMismatch",
                    $"Trusted fingerprint did not match received fingerprint. trusted={decision.TrustedFingerprint}; received={decision.PresentedFingerprint}.",
                    _profile);
            }
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private bool HasHealthyUnsafe()
    {
        foreach (var connection in _slots)
        {
            if (connection is not null && IsAlive(connection))
            {
                return true;
            }
        }

        return false;
    }

    private bool NeedsConnectionUnsafe() => Array.IndexOf(_slots, null) >= 0;

    private void PruneUnsafe(out List<ISftpConnection>? dead)
    {
        dead = null;
        for (var i = 0; i < Budget; i++)
        {
            if (_slots[i] is { } connection && !IsAlive(connection))
            {
                _slots[i] = null;
                (dead ??= new List<ISftpConnection>()).Add(connection);
            }
        }
    }

    private void ThrowIfClosedUnsafe()
    {
        if (_state == SftpConnectionState.Closed)
        {
            throw new ObjectDisposedException(nameof(SftpConnectionOwner));
        }
    }

    private Action? SetStateUnsafe(SftpConnectionState state)
    {
        if (_state == state)
        {
            return null;
        }

        var previous = _state;
        _state = state;
        return () =>
        {
            if (_writeLog && previous == SftpConnectionState.Connected && state == SftpConnectionState.Reconnecting)
            {
                LoggingService.Warn("ConnectionLost",
                    "The SSH connection dropped; DriveLink is reconnecting automatically.", _profile);
            }
            else if (_writeLog && previous == SftpConnectionState.Reconnecting && state == SftpConnectionState.Connected)
            {
                LoggingService.Info("ConnectionRestored", "The SSH connection was restored.", _profile);
            }

            StateChanged?.Invoke();
        };
    }

    // State events and logging run on the thread pool, never on the caller's thread
    // (a WinFsp callback) and never under the owner's lock.
    private static void Raise(Action? raise)
    {
        if (raise is null)
        {
            return;
        }

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                raise();
            }
            catch (Exception)
            {
                // A subscriber failure must not take down a thread-pool thread.
            }
        });
    }

    private static bool IsAlive(ISftpConnection connection)
    {
        try
        {
            return connection.IsConnected;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    // Closing a dead SSH session can block until its socket gives up, so it never
    // happens on a caller's thread.
    private static void DisposeLater(List<ISftpConnection>? connections)
    {
        if (connections is null)
        {
            return;
        }

        foreach (var connection in connections)
        {
            ThreadPool.QueueUserWorkItem(_ => SafeDispose(connection));
        }
    }

    private static void SafeDispose(ISftpConnection connection)
    {
        try
        {
            connection.Dispose();
        }
        catch (Exception)
        {
            // Best effort: the session is being discarded.
        }
    }
}
