using System.IO;
using System.Text.Json;
using DriveLink.Models;

namespace DriveLink.Services;

internal enum ManagedConfigCheckOutcome
{
    Applied, NotModified, Rejected, Unavailable, NotConfigured, Skipped
}

/// <summary>Which managed connections a newly accepted document added, changed or removed.</summary>
internal sealed class ManagedConfigAppliedEventArgs : EventArgs
{
    internal ManagedConfigAppliedEventArgs(
        IReadOnlyList<string> addedIds, IReadOnlyList<string> changedIds, IReadOnlyList<string> removedIds)
    {
        AddedIds = addedIds;
        ChangedIds = changedIds;
        RemovedIds = removedIds;
    }

    internal IReadOnlyList<string> AddedIds { get; }
    internal IReadOnlyList<string> ChangedIds { get; }
    internal IReadOnlyList<string> RemovedIds { get; }
}

/// <summary>
/// Owns the managed configuration in effect: loads the verified cache at startup, checks
/// the source now and on a jittered schedule, and applies only documents that verify
/// (docs/specs/signed-managed-configuration.md, LOAD, CACHE and REFRESH).
/// </summary>
internal sealed class ManagedConfigManager : IDisposable
{
    internal const int DefaultRefreshMinutes = 15;
    internal static readonly TimeSpan NotifyMinimumGap = TimeSpan.FromMinutes(1);

    private readonly ManagedConfigBootstrap _bootstrap;
    private readonly Func<Uri, IManagedConfigSource> _sourceFactory;
    private readonly ManagedConfigCache _cache;
    private readonly TimeProvider _time;
    private readonly Func<double> _random;
    private readonly string _sourceKey;
    private readonly object _gate = new();

    private IManagedConfigSource? _source;
    private SignedConfigResult? _accepted;
    private SystemConfig _current;
    private long? _minimumSerial;
    private string? _validator;
    private long? _expiryLoggedForSerial;
    private DateTimeOffset? _lastCheckStarted;
    private int _checkRunning;
    private ITimer? _timer;
    private bool _started;
    private bool _disposed;
    private Task _pendingCheck = Task.CompletedTask;

    internal ManagedConfigManager(
        ManagedConfigBootstrap bootstrap,
        Func<Uri, IManagedConfigSource> sourceFactory,
        ManagedConfigCache cache,
        TimeProvider time,
        Func<double> random)
    {
        _bootstrap = bootstrap;
        _sourceFactory = sourceFactory;
        _cache = cache;
        _time = time;
        _random = random;
        _sourceKey = ManagedConfigCache.ComputeSourceKey(bootstrap.Source, bootstrap.TrustedKeys);
        _current = BuildEffective(null);
    }

    internal SystemConfig Current
    {
        get { lock (_gate) { return _current; } }
    }

    internal long? CurrentSerial
    {
        get { lock (_gate) { return _accepted?.Serial; } }
    }

    internal DateTimeOffset? CurrentExpiresUtc
    {
        get { lock (_gate) { return _accepted?.ExpiresUtc; } }
    }

    internal TimeSpan BaseInterval
    {
        get
        {
            lock (_gate)
            {
                var minutes = _bootstrap.PolicyRefreshMinutes ?? _accepted?.RefreshMinutes ?? DefaultRefreshMinutes;
                return TimeSpan.FromMinutes(minutes);
            }
        }
    }

    internal Task PendingCheck
    {
        get { lock (_gate) { return _pendingCheck; } }
    }

    internal event EventHandler<ManagedConfigAppliedEventArgs>? Applied;

    /// <summary>Uses the cached document, re-verified, before any network access (CACHE-2, CACHE-5).</summary>
    internal void LoadCached()
    {
        if (!_bootstrap.IsConfigured)
        {
            return;
        }

        var entry = _cache.Read();
        if (entry is null)
        {
            return;
        }

        if (!string.Equals(entry.SourceKey, _sourceKey, StringComparison.Ordinal))
        {
            LoggingService.Info("ManagedConfigCacheDiscarded",
                "Cached managed configuration was saved for another source or key set; it was not used.");
            return;
        }

        var now = _time.GetUtcNow();
        var result = SignedConfig.VerifyCore(entry.Envelope, _bootstrap.TrustedKeys, null, now, checkExpiry: false);
        if (!result.IsValid)
        {
            LoggingService.Warn("ManagedConfigCacheDiscarded",
                $"Cached managed configuration failed verification and was not used: {result.Reason}.");
            return;
        }

        lock (_gate)
        {
            // An expired document still proves its serial, so an older one cannot follow it.
            _minimumSerial = result.Serial;
            if (IsExpired(result, now))
            {
                LoggingService.Warn("ManagedConfigExpired",
                    $"Cached managed configuration (serial {result.Serial}) has expired and was not used.");
                return;
            }

            _accepted = result;
            _validator = entry.Validator;
            _current = BuildEffective(result.Config);
        }
    }

    internal async Task<ManagedConfigCheckOutcome> CheckNowAsync(CancellationToken cancellationToken = default)
    {
        if (!_bootstrap.IsConfigured)
        {
            return ManagedConfigCheckOutcome.NotConfigured;
        }

        if (Interlocked.CompareExchange(ref _checkRunning, 1, 0) != 0)
        {
            return ManagedConfigCheckOutcome.Skipped;
        }

        try
        {
            string? validator;
            long? minimumSerial;
            lock (_gate)
            {
                _lastCheckStarted = _time.GetUtcNow();
                validator = _validator;
                minimumSerial = _minimumSerial;
            }

            // REFRESH-6: at most one log line per check, so a newly noticed expiry
            // replaces the check's own warning.
            var expiryLogged = LogExpiryOnce();

            ManagedConfigFetchResult fetch;
            try
            {
                _source ??= _sourceFactory(_bootstrap.Source);
                fetch = await _source.FetchAsync(validator, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                fetch = new ManagedConfigFetchResult(ManagedConfigFetchStatus.Unavailable, null, null,
                    $"source failed ({ex.GetType().Name})");
            }

            switch (fetch.Status)
            {
                case ManagedConfigFetchStatus.NotModified:
                    return ManagedConfigCheckOutcome.NotModified;

                case ManagedConfigFetchStatus.Unavailable:
                    if (!expiryLogged)
                    {
                        LoggingService.Warn("ManagedConfigUnavailable",
                            $"Managed configuration could not be fetched: {fetch.Reason}. Keeping the configuration in effect.");
                    }

                    return ManagedConfigCheckOutcome.Unavailable;
            }

            var content = fetch.Content ?? [];
            var result = SignedConfig.Verify(content, _bootstrap.TrustedKeys, minimumSerial, _time.GetUtcNow());
            if (!result.IsValid)
            {
                if (!expiryLogged)
                {
                    LoggingService.Warn("ManagedConfigRejected",
                        $"Managed configuration was rejected: {result.Reason}. Keeping the configuration in effect.");
                }

                return ManagedConfigCheckOutcome.Rejected;
            }

            ManagedConfigAppliedEventArgs change;
            lock (_gate)
            {
                change = Diff(_accepted?.Config, result.Config!);
                _accepted = result;
                _minimumSerial = result.Serial;
                _validator = fetch.Validator;
                _expiryLoggedForSerial = null;
                _current = BuildEffective(result.Config);
            }

            try
            {
                _cache.Write(new ManagedConfigCacheEntry(_sourceKey, content, fetch.Validator, result.Serial));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The document is applied; only the offline copy is missing.
            }

            var note = result.Reason.Length == 0 ? string.Empty : $" Note: {result.Reason}.";
            LoggingService.Info("ManagedConfigApplied",
                $"Applied managed configuration serial {result.Serial} with {result.Config!.Connections.Count} connection(s).{note}");

            Applied?.Invoke(this, change);
            return ManagedConfigCheckOutcome.Applied;
        }
        finally
        {
            Volatile.Write(ref _checkRunning, 0);
        }
    }

    /// <summary>Starts an immediate check, then periodic jittered checks (REFRESH-1).</summary>
    internal void Start()
    {
        if (!_bootstrap.IsConfigured)
        {
            return;
        }

        lock (_gate)
        {
            if (_started || _disposed)
            {
                return;
            }

            _started = true;
        }

        StartCheck();
    }

    internal void NotifyResumed() => StartTriggeredCheck();

    internal void NotifyNetworkAvailable() => StartTriggeredCheck();

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }
    }

    private void StartTriggeredCheck()
    {
        if (!_bootstrap.IsConfigured || Volatile.Read(ref _checkRunning) != 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_lastCheckStarted is { } last && _time.GetUtcNow() - last < NotifyMinimumGap)
            {
                return;
            }
        }

        StartCheck();
    }

    private void StartCheck()
    {
        var task = RunAndRescheduleAsync();
        lock (_gate)
        {
            _pendingCheck = task;
        }
    }

    private async Task RunAndRescheduleAsync()
    {
        try
        {
            await CheckNowAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LoggingService.Error("ManagedConfigCheckFailed", "Managed configuration check failed unexpectedly.", ex);
        }
        finally
        {
            ScheduleNext();
        }
    }

    private void ScheduleNext()
    {
        lock (_gate)
        {
            if (_disposed || !_started)
            {
                return;
            }

            var factor = 0.8 + (0.4 * Math.Clamp(_random(), 0.0, 1.0));
            var minutes = _bootstrap.PolicyRefreshMinutes ?? _accepted?.RefreshMinutes ?? DefaultRefreshMinutes;
            var delay = TimeSpan.FromMinutes(minutes * factor);

            _timer?.Dispose();
            _timer = _time.CreateTimer(_ => StartCheck(), null, delay, Timeout.InfiniteTimeSpan);
        }
    }

    // REFRESH-5: an expired document in effect stays in effect; say so once.
    private bool LogExpiryOnce()
    {
        lock (_gate)
        {
            if (_accepted is null || !IsExpired(_accepted, _time.GetUtcNow()) ||
                _expiryLoggedForSerial == _accepted.Serial)
            {
                return false;
            }

            _expiryLoggedForSerial = _accepted.Serial;
        }

        LoggingService.Warn("ManagedConfigExpired",
            "The managed configuration in effect has expired. It stays in effect until a newer document is accepted or DriveLink restarts.");
        return true;
    }

    private static bool IsExpired(SignedConfigResult result, DateTimeOffset now) =>
        result.ExpiresUtc is { } expires && expires < now - SignedConfig.ClockSkew;

    private SystemConfig BuildEffective(SystemConfig? document)
    {
        var config = document is null
            ? new SystemConfig()
            : JsonSerializer.Deserialize<SystemConfig>(
                JsonSerializer.SerializeToUtf8Bytes(document, SignedConfig.PayloadJsonOptions),
                SignedConfig.PayloadJsonOptions)!;

        // ConnectionProfile.AllowDriveLetterOverride is not written when false (its JSON
        // ignore condition), so the round trip above would turn false into the default
        // true. Copy it from the document explicitly.
        if (document is not null)
        {
            for (var i = 0; i < config.Connections.Count; i++)
            {
                config.Connections[i].AllowDriveLetterOverride = document.Connections[i].AllowDriveLetterOverride;
            }
        }

        config.ConfigUrl = null;
        if (_bootstrap.PolicyAllowUserDriveLetterOverride is { } allowOverride)
        {
            config.AllowUserDriveLetterOverride = allowOverride;
        }

        if (_bootstrap.PolicyHideDotFiles is { } hideDotFiles)
        {
            config.HideDotFiles = hideDotFiles;
        }

        foreach (var connection in config.Connections)
        {
            connection.IsSystem = true;
            if (!connection.AllowDriveLetterOverride && config.AllowUserDriveLetterOverride)
            {
                connection.AllowDriveLetterOverride = true;
            }
        }

        return config;
    }

    private static ManagedConfigAppliedEventArgs Diff(SystemConfig? previous, SystemConfig next)
    {
        var before = (previous?.Connections ?? [])
            .GroupBy(c => c.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => Serialize(g.First()), StringComparer.OrdinalIgnoreCase);
        var after = next.Connections
            .GroupBy(c => c.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => Serialize(g.First()), StringComparer.OrdinalIgnoreCase);

        var added = after.Keys.Where(id => !before.ContainsKey(id)).ToList();
        var removed = before.Keys.Where(id => !after.ContainsKey(id)).ToList();
        var changed = after.Keys.Where(id => before.TryGetValue(id, out var old) && old != after[id]).ToList();
        return new ManagedConfigAppliedEventArgs(added, changed, removed);
    }

    private static string Serialize(ConnectionProfile connection) =>
        JsonSerializer.Serialize(connection, SignedConfig.PayloadJsonOptions);
}
