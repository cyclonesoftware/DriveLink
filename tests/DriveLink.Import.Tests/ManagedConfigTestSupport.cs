using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DriveLink.Services;

namespace DriveLink.Import.Tests;

// Shared synthetic helpers for the signed managed configuration acceptance tests
// (docs/specs/signed-managed-configuration.md). Keys are generated per test run and
// never written to disk; documents are built in memory from the spec's envelope format.

internal static class TestDocs
{
    internal const string Format = "drivelink-config/1";

    // Distinctive text placed in payload content only (never in IDs), so tests can
    // assert that reasons and log lines never contain document content.
    internal const string Marker = "ZQX-PAYLOAD-MARKER-7341";

    internal static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    internal static ECDsa NewKey() => ECDsa.Create(ECCurve.NamedCurves.nistP256);

    internal static byte[] Spki(ECDsa key) => key.ExportSubjectPublicKeyInfo();

    // First 16 lower-case hex characters of SHA-256 over the DER SubjectPublicKeyInfo.
    internal static string KeyId(ECDsa key) =>
        Convert.ToHexString(SHA256.HashData(Spki(key))).ToLowerInvariant()[..16];

    internal static JsonObject Connection(string id, string? host = null)
    {
        return new JsonObject
        {
            ["id"] = id,
            ["displayName"] = $"Synthetic {id} {Marker}",
            ["host"] = host ?? $"sftp-{id}.example.test",
            ["port"] = 2222,
            ["username"] = "synthetic-user",
            ["remotePath"] = "/synthetic",
            ["volumeLabel"] = Marker,
        };
    }

    // A well-formed payload: today's SystemConfig JSON plus serial and issuedUtc.
    internal static JsonObject Payload(long serial, params JsonObject[] connections)
    {
        var array = new JsonArray();
        foreach (var connection in connections)
        {
            array.Add(connection);
        }

        return new JsonObject
        {
            ["serial"] = serial,
            ["issuedUtc"] = "2026-12-21T11:00:00Z",
            ["allowUserDriveLetterOverride"] = true,
            ["hideDotFiles"] = false,
            ["connections"] = array,
        };
    }

    internal static byte[] Sign(byte[] payload, ECDsa key) =>
        key.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    internal static byte[] Envelope(
        byte[] payload, byte[] signature, string keyId, string? format = Format)
    {
        var envelope = new JsonObject();
        if (format is not null)
        {
            envelope["format"] = format;
        }

        envelope["keyId"] = keyId;
        envelope["payload"] = Convert.ToBase64String(payload);
        envelope["signature"] = Convert.ToBase64String(signature);
        return Encoding.UTF8.GetBytes(envelope.ToJsonString());
    }

    internal static byte[] Signed(string payloadJson, ECDsa key, string? keyId = null, string? format = Format)
    {
        var payload = Encoding.UTF8.GetBytes(payloadJson);
        return Envelope(payload, Sign(payload, key), keyId ?? KeyId(key), format);
    }

    internal static byte[] Signed(JsonObject payload, ECDsa key) => Signed(payload.ToJsonString(), key);

    // Re-encodes the envelope with one byte of the decoded payload changed, keeping the
    // original signature. The changed byte is inside the marker, so the JSON stays valid.
    internal static byte[] WithPayloadByteChanged(byte[] envelope)
    {
        var node = JsonNode.Parse(envelope)!.AsObject();
        var payload = Convert.FromBase64String(node["payload"]!.GetValue<string>());
        var text = Encoding.UTF8.GetString(payload);
        var index = text.IndexOf(Marker, StringComparison.Ordinal);
        if (index < 0)
        {
            throw new InvalidOperationException("Test payload has no marker to change.");
        }

        var bytes = Encoding.UTF8.GetBytes(text);
        bytes[Encoding.UTF8.GetByteCount(text[..index])] = (byte)'Y';
        node["payload"] = Convert.ToBase64String(bytes);
        return Encoding.UTF8.GetBytes(node.ToJsonString());
    }

    internal static byte[] WithSignatureByteChanged(byte[] envelope)
    {
        var node = JsonNode.Parse(envelope)!.AsObject();
        var signature = Convert.FromBase64String(node["signature"]!.GetValue<string>());
        signature[signature.Length / 2] ^= 0x01;
        node["signature"] = Convert.ToBase64String(signature);
        return Encoding.UTF8.GetBytes(node.ToJsonString());
    }
}

internal sealed class TempFolder : IDisposable
{
    internal TempFolder()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "drivelink-managed-config-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    internal string Path { get; }

    internal string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

// Captures LoggingService lines for the current async flow so tests never write to the
// real log folder and can assert event names and the absence of document content.
internal sealed class LogCapture : IDisposable
{
    private readonly ConcurrentQueue<string> _lines = new();
    private readonly IDisposable _scope;

    internal LogCapture()
    {
        _scope = LoggingService.Capture(line => _lines.Enqueue(line));
    }

    internal IReadOnlyList<string> Lines => _lines.ToArray();

    internal int Count(string eventName) =>
        Lines.Count(line => line.Contains(eventName, StringComparison.Ordinal));

    internal bool Any(string eventName) => Count(eventName) > 0;

    internal bool AnyWarning => Lines.Any(line => line.Contains("[WARN]", StringComparison.Ordinal));

    internal void AssertNoDocumentContent()
    {
        foreach (var line in Lines)
        {
            Xunit.Assert.DoesNotContain(TestDocs.Marker, line, StringComparison.Ordinal);
        }
    }

    public void Dispose() => _scope.Dispose();
}

internal sealed class FakeRegistry : IManagedConfigRegistry
{
    internal Dictionary<string, object> Policy { get; } = new(StringComparer.OrdinalIgnoreCase);

    internal Dictionary<string, object> Preference { get; } = new(StringComparer.OrdinalIgnoreCase);

    public object? GetPolicyValue(string name) => Policy.TryGetValue(name, out var value) ? value : null;

    public object? GetPreferenceValue(string name) => Preference.TryGetValue(name, out var value) ? value : null;
}

// Fake source: returns the configured result and records each call's validator.
internal sealed class FakeManagedConfigSource : IManagedConfigSource
{
    private readonly ConcurrentQueue<string?> _validators = new();
    private int _fetchCount;

    internal Func<ManagedConfigFetchResult> Next { get; set; } =
        () => new ManagedConfigFetchResult(ManagedConfigFetchStatus.Unavailable, null, null, "not set");

    // When set, each fetch waits for this task before returning (simulates a slow check).
    internal Task? Gate { get; set; }

    internal int FetchCount => Volatile.Read(ref _fetchCount);

    internal IReadOnlyList<string?> Validators => _validators.ToArray();

    internal void ReturnDocument(byte[] envelope, string? validator = null) =>
        Next = () => new ManagedConfigFetchResult(ManagedConfigFetchStatus.Ok, envelope, validator, string.Empty);

    internal void ReturnNotModified() =>
        Next = () => new ManagedConfigFetchResult(ManagedConfigFetchStatus.NotModified, null, null, string.Empty);

    internal void ReturnUnavailable() =>
        Next = () => new ManagedConfigFetchResult(ManagedConfigFetchStatus.Unavailable, null, null, "synthetic outage");

    public async Task<ManagedConfigFetchResult> FetchAsync(string? previousValidator, CancellationToken cancellationToken)
    {
        _validators.Enqueue(previousValidator);
        Interlocked.Increment(ref _fetchCount);
        if (Gate is { } gate)
        {
            await gate.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        }

        return Next();
    }
}

// Minimal manual TimeProvider: time moves only when the test calls Advance, and timers
// created through CreateTimer fire (on the calling thread) when their due time is reached.
internal sealed class FakeTimeProvider : TimeProvider
{
    private readonly object _lock = new();
    private readonly List<FakeTimer> _timers = new();
    private DateTimeOffset _now;

    internal FakeTimeProvider(DateTimeOffset start)
    {
        _now = start;
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
        {
            return _now;
        }
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => GetUtcNow().UtcTicks;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new FakeTimer(this, callback, state);
        lock (_lock)
        {
            _timers.Add(timer);
        }

        timer.Change(dueTime, period);
        return timer;
    }

    // True when some timer is scheduled to fire after the current time.
    internal bool HasFutureTimer
    {
        get
        {
            lock (_lock)
            {
                return _timers.Any(t => t.Due is { } due && due > _now);
            }
        }
    }

    internal void Advance(TimeSpan amount)
    {
        DateTimeOffset target;
        lock (_lock)
        {
            target = _now + amount;
        }

        while (true)
        {
            FakeTimer? next;
            lock (_lock)
            {
                next = _timers
                    .Where(t => t.Due is { } due && due <= target)
                    .OrderBy(t => t.Due)
                    .FirstOrDefault();
                if (next is null)
                {
                    _now = target;
                    return;
                }

                if (next.Due > _now)
                {
                    _now = next.Due!.Value;
                }

                next.Due = next.Period is { } period ? _now + period : null;
            }

            next.Fire();
        }
    }

    private void Remove(FakeTimer timer)
    {
        lock (_lock)
        {
            _timers.Remove(timer);
        }
    }

    private sealed class FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        internal DateTimeOffset? Due { get; set; }

        internal TimeSpan? Period { get; set; }

        internal void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._lock)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
                Period = period == Timeout.InfiniteTimeSpan || period == TimeSpan.Zero ? null : period;
            }

            return true;
        }

        public void Dispose() => owner.Remove(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

internal static class Eventually
{
    internal static async Task True(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Xunit.Assert.Fail($"Timed out waiting: {because}");
            }

            await Task.Delay(10);
        }
    }
}
