using System.IO;
using System.Security.Cryptography;
using DriveLink.Services;
using Xunit;

namespace DriveLink.Import.Tests;

// Acceptance tests for the cache store behind CACHE-1..CACHE-5 in
// docs/specs/signed-managed-configuration.md: ManagedConfigCache persistence and the
// source key. Startup use of the cache is covered in ManagedConfigManagerTests.
public sealed class ManagedConfigCacheTests : IDisposable
{
    private static readonly Uri Source = new("https://config.example.test/drivelink.json");

    private readonly TempFolder _temp = new();
    private readonly ECDsa _keyA = TestDocs.NewKey();
    private readonly ECDsa _keyB = TestDocs.NewKey();

    public void Dispose()
    {
        _keyA.Dispose();
        _keyB.Dispose();
        _temp.Dispose();
    }

    private string CachePath => _temp.File("managed-config.json");

    [Fact]
    public void MissingCacheReadsAsNull()
    {
        Assert.Null(new ManagedConfigCache(CachePath).Read());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"unexpected\":true}")]
    [InlineData("[1,2,3]")]
    public void UnreadableCacheReadsAsNull(string content)
    {
        File.WriteAllText(CachePath, content);

        Assert.Null(new ManagedConfigCache(CachePath).Read());
    }

    // CACHE-1: the exact envelope bytes are saved with the source key, validator and serial.
    [Fact]
    public void WrittenEntryRoundTripsExactEnvelopeBytes()
    {
        var envelope = TestDocs.Signed(TestDocs.Payload(12, TestDocs.Connection("alpha-0001")), _keyA);
        var key = ManagedConfigCache.ComputeSourceKey(Source, [TestDocs.Spki(_keyA)]);
        var entry = new ManagedConfigCacheEntry(key, envelope, "\"etag-12\"", 12);

        new ManagedConfigCache(CachePath).Write(entry);
        var read = new ManagedConfigCache(CachePath).Read();

        Assert.NotNull(read);
        Assert.Equal(key, read!.SourceKey);
        Assert.Equal(envelope, read.Envelope);
        Assert.Equal("\"etag-12\"", read.Validator);
        Assert.Equal(12, read.Serial);
    }

    [Fact]
    public void NullValidatorRoundTrips()
    {
        var entry = new ManagedConfigCacheEntry("abc", [1, 2, 3], null, 1);

        new ManagedConfigCache(CachePath).Write(entry);

        Assert.Null(new ManagedConfigCache(CachePath).Read()!.Validator);
    }

    [Fact]
    public void LaterWriteReplacesEarlierEntry()
    {
        var cache = new ManagedConfigCache(CachePath);
        cache.Write(new ManagedConfigCacheEntry("first", [1], "\"v1\"", 1));
        cache.Write(new ManagedConfigCacheEntry("second", [2, 2], "\"v2\"", 2));

        var read = cache.Read()!;

        Assert.Equal("second", read.SourceKey);
        Assert.Equal(new byte[] { 2, 2 }, read.Envelope);
        Assert.Equal(2, read.Serial);
    }

    // CACHE-2: the source key is a lower-case hex SHA-256 over source and keys.
    [Fact]
    public void SourceKeyIsLowerCaseHexSha256()
    {
        var key = ManagedConfigCache.ComputeSourceKey(Source, [TestDocs.Spki(_keyA)]);

        Assert.Equal(64, key.Length);
        Assert.Matches("^[0-9a-f]{64}$", key);
    }

    [Fact]
    public void SourceKeyIsStableAndIgnoresKeyOrder()
    {
        var a = TestDocs.Spki(_keyA);
        var b = TestDocs.Spki(_keyB);

        var first = ManagedConfigCache.ComputeSourceKey(Source, [a, b]);
        var again = ManagedConfigCache.ComputeSourceKey(new Uri(Source.ToString()), [a, b]);
        var reversed = ManagedConfigCache.ComputeSourceKey(Source, [b, a]);

        Assert.Equal(first, again);
        Assert.Equal(first, reversed);
    }

    [Fact]
    public void SourceKeyChangesWithSource()
    {
        var keys = new[] { TestDocs.Spki(_keyA) };

        Assert.NotEqual(
            ManagedConfigCache.ComputeSourceKey(Source, keys),
            ManagedConfigCache.ComputeSourceKey(new Uri("https://other-config.example.test/drivelink.json"), keys));
        Assert.NotEqual(
            ManagedConfigCache.ComputeSourceKey(Source, keys),
            ManagedConfigCache.ComputeSourceKey(new Uri("file:///C:/SyntheticConfig/system.json"), keys));
    }

    [Fact]
    public void SourceKeyChangesWithKeys()
    {
        var a = TestDocs.Spki(_keyA);
        var b = TestDocs.Spki(_keyB);

        var onlyA = ManagedConfigCache.ComputeSourceKey(Source, [a]);
        var onlyB = ManagedConfigCache.ComputeSourceKey(Source, [b]);
        var both = ManagedConfigCache.ComputeSourceKey(Source, [a, b]);
        var none = ManagedConfigCache.ComputeSourceKey(Source, Array.Empty<byte[]>());

        Assert.Equal(4, new[] { onlyA, onlyB, both, none }.Distinct().Count());
    }
}
