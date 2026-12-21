using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DriveLink.Models;
using DriveLink.Services;
using Xunit;

namespace DriveLink.Import.Tests;

// Acceptance tests for LOAD-2..LOAD-5, CACHE-1..CACHE-5 and REFRESH-1..REFRESH-5 in
// docs/specs/signed-managed-configuration.md, against ManagedConfigManager with a fake
// source, a fake TimeProvider and a cache file in a temporary folder. No registry,
// network, UI or WinFsp is used.
public sealed class ManagedConfigManagerTests : IDisposable
{
    private static readonly Uri Source = new("https://config.example.test/drivelink.json");
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly TempFolder _temp = new();
    private readonly ECDsa _key = TestDocs.NewKey();
    private readonly ECDsa _otherKey = TestDocs.NewKey();
    private readonly FakeManagedConfigSource _source = new();
    private readonly FakeTimeProvider _time = new(TestDocs.Now);
    private readonly ConcurrentQueue<Uri> _factoryUris = new();
    private readonly List<ManagedConfigManager> _managers = new();

    public void Dispose()
    {
        foreach (var manager in _managers)
        {
            manager.Dispose();
        }

        _key.Dispose();
        _otherKey.Dispose();
        _temp.Dispose();
    }

    private IReadOnlyList<byte[]> Keys => [TestDocs.Spki(_key)];

    private string CachePath => _temp.File("managed-config.json");

    private ManagedConfigBootstrap Bootstrap(
        int? policyRefreshMinutes = null,
        bool? policyAllowOverride = null,
        bool? policyHideDotFiles = null,
        IReadOnlyList<byte[]>? keys = null,
        bool sourceIsExplicit = true)
    {
        var source = sourceIsExplicit ? Source : new Uri(_temp.File("system.json"));
        return new ManagedConfigBootstrap(
            source, sourceIsExplicit, keys ?? Keys, policyRefreshMinutes, policyAllowOverride, policyHideDotFiles,
            Array.Empty<string>());
    }

    private ManagedConfigManager Manager(ManagedConfigBootstrap? bootstrap = null, double random = 0.5)
    {
        var manager = new ManagedConfigManager(
            bootstrap ?? Bootstrap(),
            uri =>
            {
                _factoryUris.Enqueue(uri);
                return _source;
            },
            new ManagedConfigCache(CachePath),
            _time,
            () => random);
        _managers.Add(manager);
        return manager;
    }

    private byte[] Doc(long serial, params string[] ids) =>
        TestDocs.Signed(TestDocs.Payload(serial, ids.Select(id => TestDocs.Connection(id)).ToArray()), _key);

    private byte[] Doc(JsonObject payload) => TestDocs.Signed(payload, _key);

    private static string[] Ids(SystemConfig config) => config.Connections.Select(c => c.Id).Order().ToArray();

    private static string[] Sorted(IEnumerable<string> ids) => ids.Order().ToArray();

    private static async Task<ManagedConfigCheckOutcome> Check(ManagedConfigManager manager) =>
        await manager.CheckNowAsync(TestContext.Current.CancellationToken).WaitAsync(Wait, TestContext.Current.CancellationToken);

    private async Task<ManagedConfigManager> ManagerWithApplied(byte[] envelope, string? validator = null, ManagedConfigBootstrap? bootstrap = null)
    {
        var manager = Manager(bootstrap);
        _source.ReturnDocument(envelope, validator);
        Assert.Equal(ManagedConfigCheckOutcome.Applied, await Check(manager));
        return manager;
    }

    private void WriteCache(byte[] envelope, long serial, string? validator = "\"cached\"", string? sourceKey = null) =>
        new ManagedConfigCache(CachePath).Write(new ManagedConfigCacheEntry(
            sourceKey ?? ManagedConfigCache.ComputeSourceKey(Source, Keys), envelope, validator, serial));

    private static async Task Settle(ManagedConfigManager manager)
    {
        await manager.PendingCheck.WaitAsync(Wait, TestContext.Current.CancellationToken);
    }

    // Lets any work that a timer or Notify call might have started become visible.
    private static Task Quiet() => Task.Delay(250, TestContext.Current.CancellationToken);

    private async Task StartAndAwaitFirstCheck(ManagedConfigManager manager)
    {
        manager.Start();
        await Eventually.True(() => _source.FetchCount >= 1, "Start() should begin an immediate check.");
        await Settle(manager);
        await Eventually.True(() => _time.HasFutureTimer, "a periodic check should be scheduled after the first check.");
    }

    private async Task AdvanceAndExpectCheck(ManagedConfigManager manager, TimeSpan amount, int expectedFetches)
    {
        _time.Advance(amount);
        await Eventually.True(() => _source.FetchCount >= expectedFetches, $"check {expectedFetches} should start.");
        await Settle(manager);
        Assert.Equal(expectedFetches, _source.FetchCount);
    }

    private async Task AdvanceAndExpectNoCheck(ManagedConfigManager manager, TimeSpan amount, int expectedFetches)
    {
        _time.Advance(amount);
        await Quiet();
        await Settle(manager);
        Assert.Equal(expectedFetches, _source.FetchCount);
    }

    // ---------------------------------------------------------------------
    // LOAD-2: a valid document replaces managed connections and settings; policy wins.
    // ---------------------------------------------------------------------

    [Fact]
    public void NothingIsInEffectBeforeAnyDocument()
    {
        using var log = new LogCapture();
        var manager = Manager();

        Assert.Empty(manager.Current.Connections);
        Assert.Null(manager.CurrentSerial);
        Assert.Null(manager.CurrentExpiresUtc);
        Assert.True(manager.PendingCheck.IsCompleted);
    }

    [Fact]
    public async Task ValidDocumentFromSourceIsApplied()
    {
        using var log = new LogCapture();
        var manager = await ManagerWithApplied(Doc(4, "alpha-0001", "bravo-0002"));

        Assert.Equal(new[] { "alpha-0001", "bravo-0002" }, Ids(manager.Current));
        Assert.Equal(4, manager.CurrentSerial);
        Assert.All(_factoryUris, uri => Assert.Equal(Source, uri));
        Assert.True(log.Any("ManagedConfigApplied"));
        log.AssertNoDocumentContent();
    }

    [Fact]
    public async Task NewDocumentReplacesAllManagedConnectionsAndSettings()
    {
        using var log = new LogCapture();
        var first = TestDocs.Payload(1, TestDocs.Connection("alpha-0001"), TestDocs.Connection("bravo-0002"));
        first["hideDotFiles"] = true;
        first["allowUserDriveLetterOverride"] = false;
        var manager = await ManagerWithApplied(Doc(first));
        Assert.True(manager.Current.HideDotFiles);

        var second = TestDocs.Payload(2, TestDocs.Connection("bravo-0002"), TestDocs.Connection("charlie-0003"));
        second.Remove("hideDotFiles");
        second.Remove("allowUserDriveLetterOverride");
        _source.ReturnDocument(Doc(second));

        Assert.Equal(ManagedConfigCheckOutcome.Applied, await Check(manager));
        Assert.Equal(new[] { "bravo-0002", "charlie-0003" }, Ids(manager.Current));
        Assert.False(manager.Current.HideDotFiles);
        Assert.True(manager.Current.AllowUserDriveLetterOverride);
        Assert.Equal(2, manager.CurrentSerial);
    }

    [Fact]
    public async Task PolicyValuesOverrideDocumentSettings()
    {
        using var log = new LogCapture();
        var payload = TestDocs.Payload(1, TestDocs.Connection("alpha-0001"));
        payload["allowUserDriveLetterOverride"] = true;
        payload["hideDotFiles"] = false;

        var manager = await ManagerWithApplied(
            Doc(payload), bootstrap: Bootstrap(policyAllowOverride: false, policyHideDotFiles: true));

        Assert.False(manager.Current.AllowUserDriveLetterOverride);
        Assert.True(manager.Current.HideDotFiles);

        var next = TestDocs.Payload(2, TestDocs.Connection("alpha-0001"));
        next["allowUserDriveLetterOverride"] = true;
        next["hideDotFiles"] = false;
        _source.ReturnDocument(Doc(next));
        Assert.Equal(ManagedConfigCheckOutcome.Applied, await Check(manager));

        Assert.False(manager.Current.AllowUserDriveLetterOverride);
        Assert.True(manager.Current.HideDotFiles);
    }

    // ---------------------------------------------------------------------
    // LOAD-3 / LOAD-4: rejected or unreachable documents change nothing.
    // ---------------------------------------------------------------------

    private byte[] BadDocument(string kind) => kind switch
    {
        "payload-byte" => TestDocs.WithPayloadByteChanged(Doc(9, "mallory-0009")),
        "signature-byte" => TestDocs.WithSignatureByteChanged(Doc(9, "mallory-0009")),
        "untrusted-key" => TestDocs.Signed(TestDocs.Payload(9, TestDocs.Connection("mallory-0009")), _otherKey),
        "plain-json" => Encoding.UTF8.GetBytes(TestDocs.Payload(9, TestDocs.Connection("mallory-0009")).ToJsonString()),
        "older-serial" => Doc(4, "mallory-0009"),
        "garbage" => Encoding.UTF8.GetBytes($"<html>{TestDocs.Marker}</html>"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    [Theory]
    [InlineData("payload-byte")]
    [InlineData("signature-byte")]
    [InlineData("untrusted-key")]
    [InlineData("plain-json")]
    [InlineData("older-serial")]
    [InlineData("garbage")]
    public async Task RejectedDocumentChangesNothing(string kind)
    {
        using var log = new LogCapture();
        var manager = await ManagerWithApplied(Doc(5, "alpha-0001", "bravo-0002"));
        var applied = new ConcurrentQueue<ManagedConfigAppliedEventArgs>();
        manager.Applied += (_, e) => applied.Enqueue(e);
        _source.ReturnDocument(BadDocument(kind), "\"bad\"");

        Assert.Equal(ManagedConfigCheckOutcome.Rejected, await Check(manager));

        Assert.Equal(new[] { "alpha-0001", "bravo-0002" }, Ids(manager.Current));
        Assert.Equal(5, manager.CurrentSerial);
        Assert.Empty(applied);
        Assert.True(log.Any("ManagedConfigRejected"));
        log.AssertNoDocumentContent();
    }

    [Fact]
    public async Task UnreachableSourceChangesNothing()
    {
        using var log = new LogCapture();
        var manager = await ManagerWithApplied(Doc(5, "alpha-0001"));
        _source.ReturnUnavailable();

        Assert.Equal(ManagedConfigCheckOutcome.Unavailable, await Check(manager));

        Assert.Equal(new[] { "alpha-0001" }, Ids(manager.Current));
        Assert.Equal(5, manager.CurrentSerial);
        Assert.True(log.Any("ManagedConfigUnavailable"));
    }

    [Fact]
    public async Task RejectedFirstDocumentLeavesNoManagedConnections()
    {
        using var log = new LogCapture();
        var manager = Manager();
        _source.ReturnDocument(BadDocument("untrusted-key"));

        Assert.Equal(ManagedConfigCheckOutcome.Rejected, await Check(manager));

        Assert.Empty(manager.Current.Connections);
        Assert.Null(manager.CurrentSerial);
    }

    [Fact]
    public async Task SourceThatThrowsIsTreatedAsUnavailable()
    {
        // Ambiguity resolved protectively: a faulting source must not crash the check
        // or change what is in effect.
        using var log = new LogCapture();
        var manager = await ManagerWithApplied(Doc(5, "alpha-0001"));
        _source.Next = () => throw new InvalidOperationException("synthetic source failure");

        var outcome = await Check(manager);

        Assert.Contains(outcome, new[] { ManagedConfigCheckOutcome.Unavailable, ManagedConfigCheckOutcome.Rejected });
        Assert.Equal(new[] { "alpha-0001" }, Ids(manager.Current));
    }

    [Fact]
    public async Task PlainJsonWarningSaysSignedAndPointsToDeploymentGuide()
    {
        using var log = new LogCapture();
        var manager = Manager();
        _source.ReturnDocument(BadDocument("plain-json"));

        Assert.Equal(ManagedConfigCheckOutcome.Rejected, await Check(manager));

        // The spec does not fix the wording; "deploy" matches both "deployment guide"
        // and a deploy/README.md path.
        var line = Assert.Single(log.Lines, l => l.Contains("ManagedConfigRejected", StringComparison.Ordinal));
        Assert.Contains("[WARN]", line, StringComparison.Ordinal);
        Assert.Contains("signed", line, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("deploy", line, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(manager.Current.Connections);
    }

    [Fact]
    public async Task ExplicitSourceWithoutKeysRejectsEveryDocumentWithReason()
    {
        using var log = new LogCapture();
        var manager = Manager(Bootstrap(keys: Array.Empty<byte[]>()));
        _source.ReturnDocument(Doc(1, "alpha-0001"));

        Assert.Equal(ManagedConfigCheckOutcome.Rejected, await Check(manager));

        Assert.Empty(manager.Current.Connections);
        Assert.Contains(log.Lines, l =>
            l.Contains("ManagedConfigRejected", StringComparison.Ordinal) &&
            l.Contains("no signing key configured", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task NotConfiguredDoesNoManagedConfigurationWork()
    {
        using var log = new LogCapture();
        WriteCache(Doc(3, "alpha-0001"), 3);
        var manager = Manager(Bootstrap(keys: Array.Empty<byte[]>(), sourceIsExplicit: false));
        _source.ReturnDocument(Doc(3, "alpha-0001"));

        manager.LoadCached();
        Assert.Equal(ManagedConfigCheckOutcome.NotConfigured, await Check(manager));
        manager.Start();
        manager.NotifyResumed();
        manager.NotifyNetworkAvailable();
        _time.Advance(TimeSpan.FromDays(1));
        await Quiet();

        Assert.True(manager.PendingCheck.IsCompleted);
        Assert.Equal(0, _source.FetchCount);
        Assert.Empty(manager.Current.Connections);
        Assert.DoesNotContain(log.Lines, l => l.Contains("ManagedConfig", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------------
    // LOAD-5 and SIG-5 in effect: IsSystem, drive-letter inheritance, no secrets.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task ManagedConnectionsAreMarkedIsSystem()
    {
        using var log = new LogCapture();
        var manager = await ManagerWithApplied(Doc(1, "alpha-0001", "bravo-0002"));

        Assert.All(manager.Current.Connections, c => Assert.True(c.IsSystem, $"{c.Id} is not IsSystem."));
    }

    // policy: -1 absent, 0 false, 1 true.
    [Theory]
    [InlineData(true, false, -1, true)]
    [InlineData(false, false, -1, false)]
    [InlineData(false, true, -1, true)]
    [InlineData(true, true, -1, true)]
    [InlineData(false, false, 1, true)]
    [InlineData(true, false, 0, false)]
    public async Task DriveLetterOverrideInheritanceIsUnchanged(
        bool documentAllowsOverride, bool connectionAllowsOverride, int policy, bool expected)
    {
        using var log = new LogCapture();
        var connection = TestDocs.Connection("alpha-0001");
        connection["allowDriveLetterOverride"] = connectionAllowsOverride;
        var payload = TestDocs.Payload(1, connection);
        payload["allowUserDriveLetterOverride"] = documentAllowsOverride;
        bool? policyValue = policy < 0 ? null : policy == 1;

        var manager = await ManagerWithApplied(Doc(payload), bootstrap: Bootstrap(policyAllowOverride: policyValue));

        Assert.Equal(expected, Assert.Single(manager.Current.Connections).AllowDriveLetterOverride);
    }

    [Fact]
    public async Task SecretsInDocumentNeverReachConfigurationInEffect()
    {
        using var log = new LogCapture();
        var connection = TestDocs.Connection("alpha-0001");
        connection["passwordEncrypted"] = "c3ludGhldGljLXBhc3N3b3Jk";
        connection["privateKeyPassphraseEncrypted"] = "c3ludGhldGljLXBhc3NwaHJhc2U=";

        var manager = await ManagerWithApplied(Doc(TestDocs.Payload(1, connection)));

        var applied = Assert.Single(manager.Current.Connections);
        Assert.True(string.IsNullOrEmpty(applied.PasswordEncrypted));
        Assert.True(string.IsNullOrEmpty(applied.PrivateKeyPassphraseEncrypted));
    }

    // ---------------------------------------------------------------------
    // CACHE-1: accepted documents are cached with source key, validator and serial.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task AcceptedDocumentIsCachedExactly()
    {
        using var log = new LogCapture();
        var envelope = Doc(7, "alpha-0001");

        await ManagerWithApplied(envelope, "\"etag-7\"");

        var entry = new ManagedConfigCache(CachePath).Read();
        Assert.NotNull(entry);
        Assert.Equal(envelope, entry!.Envelope);
        Assert.Equal(7, entry.Serial);
        Assert.Equal("\"etag-7\"", entry.Validator);
        Assert.Equal(ManagedConfigCache.ComputeSourceKey(Source, Keys), entry.SourceKey);
    }

    [Fact]
    public async Task RejectedOrUnavailableDocumentIsNotCached()
    {
        using var log = new LogCapture();
        var envelope = Doc(7, "alpha-0001");
        var manager = await ManagerWithApplied(envelope, "\"etag-7\"");

        _source.ReturnDocument(BadDocument("untrusted-key"), "\"bad\"");
        await Check(manager);
        _source.ReturnUnavailable();
        await Check(manager);

        var entry = new ManagedConfigCache(CachePath).Read()!;
        Assert.Equal(envelope, entry.Envelope);
        Assert.Equal("\"etag-7\"", entry.Validator);
    }

    // ---------------------------------------------------------------------
    // CACHE-2: the cache is re-verified at startup and used before any fetch.
    // ---------------------------------------------------------------------

    [Fact]
    public void CachedDocumentIsUsedAtStartupWithoutFetching()
    {
        using var log = new LogCapture();
        WriteCache(Doc(6, "alpha-0001", "bravo-0002"), 6);
        var manager = Manager();

        manager.LoadCached();

        Assert.Equal(0, _source.FetchCount);
        Assert.Equal(new[] { "alpha-0001", "bravo-0002" }, Ids(manager.Current));
        Assert.All(manager.Current.Connections, c => Assert.True(c.IsSystem));
        Assert.Equal(6, manager.CurrentSerial);
        log.AssertNoDocumentContent();
    }

    [Fact]
    public void CachedDocumentGetsPolicyValuesApplied()
    {
        using var log = new LogCapture();
        var payload = TestDocs.Payload(6, TestDocs.Connection("alpha-0001"));
        payload["hideDotFiles"] = false;
        WriteCache(Doc(payload), 6);
        var manager = Manager(Bootstrap(policyHideDotFiles: true));

        manager.LoadCached();

        Assert.True(manager.Current.HideDotFiles);
    }

    [Fact]
    public void CacheForAnotherSourceIsDiscarded()
    {
        using var log = new LogCapture();
        var otherSource = new Uri("https://previous-config.example.test/drivelink.json");
        WriteCache(Doc(6, "alpha-0001"), 6, sourceKey: ManagedConfigCache.ComputeSourceKey(otherSource, Keys));
        var manager = Manager();

        manager.LoadCached();

        Assert.Empty(manager.Current.Connections);
        Assert.Null(manager.CurrentSerial);
    }

    [Fact]
    public void CacheForOtherKeysIsDiscardedEvenWhenItsSignatureStillVerifies()
    {
        using var log = new LogCapture();
        // Cached for {key}; now {key, otherKey} are trusted. The envelope still verifies,
        // but the key set changed, so the cache must not be used.
        WriteCache(Doc(6, "alpha-0001"), 6);
        var manager = Manager(Bootstrap(keys: [TestDocs.Spki(_key), TestDocs.Spki(_otherKey)]));

        manager.LoadCached();

        Assert.Empty(manager.Current.Connections);
    }

    [Fact]
    public void SameKeysInAnotherOrderStillUseTheCache()
    {
        using var log = new LogCapture();
        var keys = new[] { TestDocs.Spki(_key), TestDocs.Spki(_otherKey) };
        WriteCache(Doc(6, "alpha-0001"), 6, sourceKey: ManagedConfigCache.ComputeSourceKey(Source, keys));
        var manager = Manager(Bootstrap(keys: [keys[1], keys[0]]));

        manager.LoadCached();

        Assert.Equal(new[] { "alpha-0001" }, Ids(manager.Current));
    }

    [Fact]
    public async Task DiscardedCacheDoesNotSetMinimumSerial()
    {
        using var log = new LogCapture();
        var otherSource = new Uri("https://previous-config.example.test/drivelink.json");
        WriteCache(Doc(50, "alpha-0001"), 50, sourceKey: ManagedConfigCache.ComputeSourceKey(otherSource, Keys));
        var manager = Manager();
        manager.LoadCached();
        _source.ReturnDocument(Doc(1, "bravo-0002"));

        Assert.Equal(ManagedConfigCheckOutcome.Applied, await Check(manager));
        Assert.Equal(new[] { "bravo-0002" }, Ids(manager.Current));
    }

    // ---------------------------------------------------------------------
    // CACHE-3: the cached serial is the minimum for the next fetch.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task CachedSerialIsMinimumForNextFetch()
    {
        using var log = new LogCapture();
        WriteCache(Doc(10, "alpha-0001"), 10);
        var manager = Manager();
        manager.LoadCached();

        _source.ReturnDocument(Doc(9, "mallory-0009"));
        Assert.Equal(ManagedConfigCheckOutcome.Rejected, await Check(manager));
        Assert.Equal(new[] { "alpha-0001" }, Ids(manager.Current));
        Assert.Equal(10, manager.CurrentSerial);

        _source.ReturnDocument(Doc(10, "bravo-0002"));
        Assert.Equal(ManagedConfigCheckOutcome.Applied, await Check(manager));
        Assert.Equal(new[] { "bravo-0002" }, Ids(manager.Current));

        _source.ReturnDocument(Doc(11, "charlie-0003"));
        Assert.Equal(ManagedConfigCheckOutcome.Applied, await Check(manager));
        Assert.Equal(11, manager.CurrentSerial);
    }

    [Fact]
    public async Task AcceptedSerialIsMinimumForLaterChecksInTheSameRun()
    {
        using var log = new LogCapture();
        var manager = await ManagerWithApplied(Doc(5, "alpha-0001"));
        _source.ReturnDocument(Doc(4, "mallory-0009"));

        Assert.Equal(ManagedConfigCheckOutcome.Rejected, await Check(manager));
        Assert.Equal(5, manager.CurrentSerial);
    }

    [Fact]
    public async Task AcceptedSerialIsMinimumAfterRestart()
    {
        using var log = new LogCapture();
        await ManagerWithApplied(Doc(8, "alpha-0001"));

        var restarted = Manager();
        restarted.LoadCached();
        _source.ReturnDocument(Doc(7, "mallory-0009"));

        Assert.Equal(ManagedConfigCheckOutcome.Rejected, await Check(restarted));
        Assert.Equal(new[] { "alpha-0001" }, Ids(restarted.Current));
    }

    // ---------------------------------------------------------------------
    // CACHE-4: an edited cache cannot inject configuration.
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("payload-byte")]
    [InlineData("signature-byte")]
    [InlineData("untrusted-key")]
    [InlineData("plain-json")]
    [InlineData("garbage")]
    public void EditedCacheIsDiscardedWithWarning(string kind)
    {
        using var log = new LogCapture();
        WriteCache(BadDocument(kind), 9);
        var manager = Manager();

        manager.LoadCached();

        Assert.Empty(manager.Current.Connections);
        Assert.Null(manager.CurrentSerial);
        Assert.True(log.AnyWarning, "Discarding an edited cache should log a warning.");
        log.AssertNoDocumentContent();
    }

    [Fact]
    public async Task EditedCacheSerialDoesNotBlockNewerDocuments()
    {
        using var log = new LogCapture();
        WriteCache(BadDocument("untrusted-key"), 9999);
        var manager = Manager();
        manager.LoadCached();
        _source.ReturnDocument(Doc(1, "alpha-0001"));

        Assert.Equal(ManagedConfigCheckOutcome.Applied, await Check(manager));
        Assert.Equal(new[] { "alpha-0001" }, Ids(manager.Current));
    }

    // ---------------------------------------------------------------------
    // CACHE-5: an expired cached document is not used, but its serial still counts.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task ExpiredCachedDocumentIsNotUsedButItsSerialStillCounts()
    {
        using var log = new LogCapture();
        var expired = TestDocs.Payload(10, TestDocs.Connection("alpha-0001"));
        expired["expiresUtc"] = TestDocs.Now.AddDays(-1).ToString("O");
        WriteCache(Doc(expired), 10);
        var manager = Manager();

        manager.LoadCached();

        Assert.Empty(manager.Current.Connections);
        Assert.Equal(0, _source.FetchCount);

        _source.ReturnDocument(Doc(9, "mallory-0009"));
        Assert.Equal(ManagedConfigCheckOutcome.Rejected, await Check(manager));
        Assert.Empty(manager.Current.Connections);

        _source.ReturnDocument(Doc(10, "bravo-0002"));
        Assert.Equal(ManagedConfigCheckOutcome.Applied, await Check(manager));
        Assert.Equal(new[] { "bravo-0002" }, Ids(manager.Current));
    }

    // ---------------------------------------------------------------------
    // REFRESH-2 through the manager: the last accepted validator is sent.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task ValidatorOfLastAcceptedResponseIsSent()
    {
        using var log = new LogCapture();
        var manager = await ManagerWithApplied(Doc(1, "alpha-0001"), "\"v1\"");
        var applied = new ConcurrentQueue<ManagedConfigAppliedEventArgs>();
        manager.Applied += (_, e) => applied.Enqueue(e);

        _source.ReturnNotModified();
        Assert.Equal(ManagedConfigCheckOutcome.NotModified, await Check(manager));
        _source.ReturnDocument(BadDocument("untrusted-key"), "\"v2-rejected\"");
        Assert.Equal(ManagedConfigCheckOutcome.Rejected, await Check(manager));
        _source.ReturnNotModified();
        Assert.Equal(ManagedConfigCheckOutcome.NotModified, await Check(manager));

        Assert.Equal(new string?[] { null, "\"v1\"", "\"v1\"", "\"v1\"" }, _source.Validators.ToArray());
        Assert.Equal(new[] { "alpha-0001" }, Ids(manager.Current));
        Assert.Empty(applied);
    }

    [Fact]
    public async Task CachedValidatorIsSentAfterRestart()
    {
        using var log = new LogCapture();
        WriteCache(Doc(3, "alpha-0001"), 3, validator: "\"cached-v3\"");
        var manager = Manager();
        manager.LoadCached();
        _source.ReturnNotModified();

        Assert.Equal(ManagedConfigCheckOutcome.NotModified, await Check(manager));

        Assert.Equal("\"cached-v3\"", Assert.Single(_source.Validators));
        Assert.Equal(new[] { "alpha-0001" }, Ids(manager.Current));
    }

    // ---------------------------------------------------------------------
    // REFRESH-1: interval precedence, clamping and jitter.
    // ---------------------------------------------------------------------

    [Fact]
    public void DefaultIntervalIsFifteenMinutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(15), Manager().BaseInterval);
    }

    // documentMinutes: 0 means the document has no refreshMinutes.
    [Theory]
    [InlineData(-1, 0, 15)]
    [InlineData(-1, 60, 60)]
    [InlineData(-1, 5, 5)]
    [InlineData(-1, 3, 15)]
    [InlineData(-1, 2000, 15)]
    [InlineData(30, 60, 30)]
    [InlineData(30, 0, 30)]
    [InlineData(1440, 5, 1440)]
    public async Task IntervalPrecedenceIsPolicyThenDocumentThenDefault(int policyMinutes, int documentMinutes, int expectedMinutes)
    {
        using var log = new LogCapture();
        var payload = TestDocs.Payload(1, TestDocs.Connection("alpha-0001"));
        if (documentMinutes != 0)
        {
            payload["refreshMinutes"] = documentMinutes;
        }

        var manager = await ManagerWithApplied(
            Doc(payload), bootstrap: Bootstrap(policyRefreshMinutes: policyMinutes < 0 ? null : policyMinutes));

        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), manager.BaseInterval);
    }

    [Fact(Timeout = 60000)]
    public async Task StartChecksImmediatelyThenWaitsAtLeastEightyPercent()
    {
        using var log = new LogCapture();
        _source.ReturnNotModified();
        var manager = Manager(random: 0.0);

        await StartAndAwaitFirstCheck(manager);
        Assert.Equal(1, _source.FetchCount);

        // random() = 0: the wait is 0.8 x 15 min = 12 min.
        await AdvanceAndExpectNoCheck(manager, TimeSpan.FromMinutes(12) - TimeSpan.FromSeconds(1), 1);
        await AdvanceAndExpectCheck(manager, TimeSpan.FromSeconds(2), 2);
    }

    [Fact(Timeout = 60000)]
    public async Task WaitStaysBelowOneHundredTwentyPercent()
    {
        using var log = new LogCapture();
        _source.ReturnNotModified();
        var manager = Manager(random: 0.9999999);

        await StartAndAwaitFirstCheck(manager);

        // random() close to 1: the wait is just under 1.2 x 15 min = 18 min.
        await AdvanceAndExpectNoCheck(manager, TimeSpan.FromMinutes(17) + TimeSpan.FromSeconds(50), 1);
        await AdvanceAndExpectCheck(manager, TimeSpan.FromSeconds(15), 2);
    }

    [Fact(Timeout = 60000)]
    public async Task ChecksRepeatOnEveryInterval()
    {
        using var log = new LogCapture();
        _source.ReturnNotModified();
        var manager = Manager(random: 0.5);

        await StartAndAwaitFirstCheck(manager);

        for (var expected = 2; expected <= 4; expected++)
        {
            await AdvanceAndExpectNoCheck(manager, TimeSpan.FromMinutes(14), expected - 1);
            await AdvanceAndExpectCheck(manager, TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1), expected);
            await Eventually.True(() => _time.HasFutureTimer, "the next periodic check should be scheduled.");
        }
    }

    [Fact(Timeout = 60000)]
    public async Task DocumentRefreshMinutesDrivesTheSchedule()
    {
        using var log = new LogCapture();
        var payload = TestDocs.Payload(1, TestDocs.Connection("alpha-0001"));
        payload["refreshMinutes"] = 60;
        _source.ReturnDocument(Doc(payload));
        var manager = Manager(random: 0.0);

        await StartAndAwaitFirstCheck(manager);
        Assert.Equal(1, manager.CurrentSerial);
        _source.ReturnNotModified();

        // 0.8 x 60 min = 48 min.
        await AdvanceAndExpectNoCheck(manager, TimeSpan.FromMinutes(47), 1);
        await AdvanceAndExpectCheck(manager, TimeSpan.FromMinutes(2), 2);
    }

    [Fact(Timeout = 60000)]
    public async Task PolicyRefreshMinutesBeatsDocumentInTheSchedule()
    {
        using var log = new LogCapture();
        var payload = TestDocs.Payload(1, TestDocs.Connection("alpha-0001"));
        payload["refreshMinutes"] = 60;
        _source.ReturnDocument(Doc(payload));
        var manager = Manager(Bootstrap(policyRefreshMinutes: 10), random: 0.0);

        await StartAndAwaitFirstCheck(manager);
        _source.ReturnNotModified();

        // 0.8 x 10 min = 8 min.
        await AdvanceAndExpectNoCheck(manager, TimeSpan.FromMinutes(8) - TimeSpan.FromSeconds(1), 1);
        await AdvanceAndExpectCheck(manager, TimeSpan.FromSeconds(2), 2);
    }

    // ---------------------------------------------------------------------
    // REFRESH-3: resume and network-return checks, at most once per minute in total.
    // ---------------------------------------------------------------------

    [Fact(Timeout = 60000)]
    public async Task NotificationsAreRateLimitedToOnePerMinuteInTotal()
    {
        using var log = new LogCapture();
        _source.ReturnNotModified();
        var manager = Manager();
        await StartAndAwaitFirstCheck(manager);

        _time.Advance(TimeSpan.FromSeconds(59));
        manager.NotifyResumed();
        manager.NotifyNetworkAvailable();
        await Quiet();
        await Settle(manager);
        Assert.Equal(1, _source.FetchCount);

        _time.Advance(TimeSpan.FromSeconds(2));
        manager.NotifyResumed();
        await Eventually.True(() => _source.FetchCount == 2, "a resume more than 60 s after the last check runs.");
        await Settle(manager);

        _time.Advance(TimeSpan.FromSeconds(30));
        manager.NotifyNetworkAvailable();
        await Quiet();
        await Settle(manager);
        Assert.Equal(2, _source.FetchCount);

        _time.Advance(TimeSpan.FromSeconds(31));
        manager.NotifyNetworkAvailable();
        await Eventually.True(() => _source.FetchCount == 3, "network return more than 60 s after the last check runs.");
        await Settle(manager);
    }

    [Fact(Timeout = 60000)]
    public async Task NotificationWithNoEarlierCheckRuns()
    {
        using var log = new LogCapture();
        _source.ReturnNotModified();
        var manager = Manager();

        manager.NotifyNetworkAvailable();
        await Eventually.True(() => _source.FetchCount == 1, "a notification with no earlier check runs.");
        await Settle(manager);

        manager.NotifyResumed();
        await Quiet();
        await Settle(manager);
        Assert.Equal(1, _source.FetchCount);
    }

    [Fact(Timeout = 60000)]
    public async Task NotificationAndCheckNowAreSkippedWhileACheckRuns()
    {
        using var log = new LogCapture();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _source.Gate = gate.Task;
        _source.ReturnNotModified();
        var manager = Manager();

        manager.Start();
        await Eventually.True(() => _source.FetchCount == 1, "Start() should begin a check.");
        _time.Advance(TimeSpan.FromSeconds(61));

        manager.NotifyResumed();
        manager.NotifyNetworkAvailable();
        var concurrent = await Check(manager);

        Assert.Equal(ManagedConfigCheckOutcome.Skipped, concurrent);
        gate.SetResult();
        await Settle(manager);
        await Quiet();
        Assert.Equal(1, _source.FetchCount);
    }

    // ---------------------------------------------------------------------
    // REFRESH-4: the Applied event reports added, changed and removed connections.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task AppliedEventReportsAddedChangedAndRemovedConnections()
    {
        using var log = new LogCapture();
        var manager = Manager();
        var events = new ConcurrentQueue<ManagedConfigAppliedEventArgs>();
        manager.Applied += (_, e) => events.Enqueue(e);

        _source.ReturnDocument(Doc(1, "alpha-0001", "bravo-0002", "charlie-0003"));
        Assert.Equal(ManagedConfigCheckOutcome.Applied, await Check(manager));
        var first = Assert.Single(events);
        Assert.Equal(new[] { "alpha-0001", "bravo-0002", "charlie-0003" }, Sorted(first.AddedIds));
        Assert.Empty(first.ChangedIds);
        Assert.Empty(first.RemovedIds);

        var payload = TestDocs.Payload(
            2,
            TestDocs.Connection("bravo-0002"),
            TestDocs.Connection("charlie-0003", host: "moved-charlie.example.test"),
            TestDocs.Connection("delta-0004"));
        _source.ReturnDocument(Doc(payload));
        Assert.Equal(ManagedConfigCheckOutcome.Applied, await Check(manager));

        Assert.Equal(2, events.Count);
        var second = events.Last();
        Assert.Equal(new[] { "delta-0004" }, Sorted(second.AddedIds));
        Assert.Equal(new[] { "charlie-0003" }, Sorted(second.ChangedIds));
        Assert.Equal(new[] { "alpha-0001" }, Sorted(second.RemovedIds));
        Assert.Equal(new[] { "bravo-0002", "charlie-0003", "delta-0004" }, Ids(manager.Current));
        Assert.Equal("moved-charlie.example.test", manager.Current.Connections.Single(c => c.Id == "charlie-0003").Host);
    }

    [Theory]
    [InlineData("port")]
    [InlineData("username")]
    [InlineData("remotePath")]
    [InlineData("hostKeyFingerprint")]
    [InlineData("readOnlyMount")]
    public async Task AnyChangedConnectionFieldIsReportedAsChanged(string field)
    {
        using var log = new LogCapture();
        var manager = await ManagerWithApplied(Doc(1, "alpha-0001", "bravo-0002"));
        var events = new ConcurrentQueue<ManagedConfigAppliedEventArgs>();
        manager.Applied += (_, e) => events.Enqueue(e);
        var changed = TestDocs.Connection("alpha-0001");
        changed[field] = field switch
        {
            "port" => 2200,
            "username" => "other-synthetic-user",
            "remotePath" => "/other",
            "hostKeyFingerprint" => "SHA256:b3RoZXItc3ludGhldGljLWZpbmdlcnByaW50LTAwMDI",
            "readOnlyMount" => true,
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };
        _source.ReturnDocument(Doc(TestDocs.Payload(2, changed, TestDocs.Connection("bravo-0002"))));

        Assert.Equal(ManagedConfigCheckOutcome.Applied, await Check(manager));

        var e = Assert.Single(events);
        Assert.Equal(new[] { "alpha-0001" }, Sorted(e.ChangedIds));
        Assert.Empty(e.AddedIds);
        Assert.Empty(e.RemovedIds);
    }

    [Fact]
    public async Task ResignedIdenticalConnectionsReportNoChanges()
    {
        using var log = new LogCapture();
        var manager = await ManagerWithApplied(Doc(1, "alpha-0001", "bravo-0002"));
        var events = new ConcurrentQueue<ManagedConfigAppliedEventArgs>();
        manager.Applied += (_, e) => events.Enqueue(e);
        _source.ReturnDocument(Doc(2, "alpha-0001", "bravo-0002"));

        Assert.Equal(ManagedConfigCheckOutcome.Applied, await Check(manager));

        var e = Assert.Single(events);
        Assert.Empty(e.AddedIds);
        Assert.Empty(e.ChangedIds);
        Assert.Empty(e.RemovedIds);
        Assert.Equal(2, manager.CurrentSerial);
    }

    [Fact]
    public async Task NoAppliedEventForNotModifiedRejectedOrUnavailable()
    {
        using var log = new LogCapture();
        var manager = await ManagerWithApplied(Doc(1, "alpha-0001"));
        var events = new ConcurrentQueue<ManagedConfigAppliedEventArgs>();
        manager.Applied += (_, e) => events.Enqueue(e);

        _source.ReturnNotModified();
        Assert.Equal(ManagedConfigCheckOutcome.NotModified, await Check(manager));
        _source.ReturnDocument(BadDocument("signature-byte"));
        Assert.Equal(ManagedConfigCheckOutcome.Rejected, await Check(manager));
        _source.ReturnUnavailable();
        Assert.Equal(ManagedConfigCheckOutcome.Unavailable, await Check(manager));

        Assert.Empty(events);
    }

    // ---------------------------------------------------------------------
    // REFRESH-5: expiry while running keeps connections and logs once.
    // ---------------------------------------------------------------------

    [Fact(Timeout = 60000)]
    public async Task ExpiryWhileRunningKeepsConnectionsAndLogsOnce()
    {
        using var log = new LogCapture();
        var expires = TestDocs.Now.AddHours(1);
        var payload = TestDocs.Payload(1, TestDocs.Connection("alpha-0001"));
        payload["expiresUtc"] = expires.ToString("O");
        var manager = await ManagerWithApplied(Doc(payload), "\"v1\"");
        Assert.Equal(expires, manager.CurrentExpiresUtc);
        Assert.Equal(0, log.Count("ManagedConfigExpired"));

        _time.Advance(TimeSpan.FromHours(2));
        _source.ReturnNotModified();
        await Check(manager);
        _source.ReturnUnavailable();
        await Check(manager);
        _source.ReturnDocument(BadDocument("untrusted-key"));
        await Check(manager);
        await Quiet();

        Assert.Equal(new[] { "alpha-0001" }, Ids(manager.Current));
        Assert.Equal(1, log.Count("ManagedConfigExpired"));
        Assert.Contains(log.Lines, l => l.Contains("ManagedConfigExpired", StringComparison.Ordinal) && l.Contains("[WARN]", StringComparison.Ordinal));
        log.AssertNoDocumentContent();
    }

    [Fact(Timeout = 60000)]
    public async Task ExpiredLogRepeatsOnlyForANewlyAcceptedDocument()
    {
        using var log = new LogCapture();
        var first = TestDocs.Payload(1, TestDocs.Connection("alpha-0001"));
        first["expiresUtc"] = TestDocs.Now.AddHours(1).ToString("O");
        var manager = await ManagerWithApplied(Doc(first));
        _time.Advance(TimeSpan.FromHours(2));
        _source.ReturnNotModified();
        await Check(manager);
        await Quiet();
        Assert.Equal(1, log.Count("ManagedConfigExpired"));

        var second = TestDocs.Payload(2, TestDocs.Connection("bravo-0002"));
        second["expiresUtc"] = _time.GetUtcNow().AddHours(1).ToString("O");
        _source.ReturnDocument(Doc(second));
        Assert.Equal(ManagedConfigCheckOutcome.Applied, await Check(manager));
        Assert.Equal(new[] { "bravo-0002" }, Ids(manager.Current));

        _time.Advance(TimeSpan.FromHours(2));
        _source.ReturnNotModified();
        await Check(manager);
        await Check(manager);
        await Quiet();

        Assert.Equal(2, log.Count("ManagedConfigExpired"));
        Assert.Equal(new[] { "bravo-0002" }, Ids(manager.Current));
    }
}
