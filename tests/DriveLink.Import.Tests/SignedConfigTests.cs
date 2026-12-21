using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DriveLink.Services;
using Xunit;

namespace DriveLink.Import.Tests;

// Acceptance tests for SIG-1..SIG-8 and LOAD-4 in docs/specs/signed-managed-configuration.md,
// against SignedConfig.Verify. Keys are generated in memory for each run; no files,
// registry or network are used.
public sealed class SignedConfigTests : IDisposable
{
    private static readonly DateTimeOffset Now = TestDocs.Now;

    private readonly ECDsa _trusted = TestDocs.NewKey();
    private readonly ECDsa _second = TestDocs.NewKey();
    private readonly ECDsa _untrusted = TestDocs.NewKey();

    public void Dispose()
    {
        _trusted.Dispose();
        _second.Dispose();
        _untrusted.Dispose();
    }

    private IReadOnlyList<byte[]> TrustedKeys => [TestDocs.Spki(_trusted)];

    // Runs Verify inside a log capture, so nothing reaches the real log folder and any
    // log line it writes is checked for document content too.
    private static SignedConfigResult Verify(
        byte[] envelope, IReadOnlyList<byte[]> keys, long? minimumSerial = null, DateTimeOffset? now = null)
    {
        using var log = new LogCapture();
        var result = SignedConfig.Verify(envelope, keys, minimumSerial, now ?? Now);
        log.AssertNoDocumentContent();
        Assert.NotNull(result.Reason);
        Assert.DoesNotContain(TestDocs.Marker, result.Reason, StringComparison.Ordinal);
        return result;
    }

    private static void AssertInvalid(SignedConfigResult result)
    {
        Assert.False(result.IsValid);
        Assert.Null(result.Config);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason), "An invalid result must name the failure.");
    }

    private static JsonObject TwoConnections(long serial) =>
        TestDocs.Payload(serial, TestDocs.Connection("alpha-0001"), TestDocs.Connection("bravo-0002"));

    // ---------------------------------------------------------------------
    // SIG-1: a document signed by a trusted key with a well-formed payload is valid.
    // ---------------------------------------------------------------------

    [Fact]
    public void TrustedSignatureWithWellFormedPayloadIsValid()
    {
        var payload = TwoConnections(42);
        payload["allowUserDriveLetterOverride"] = false;
        payload["hideDotFiles"] = true;
        var connection = payload["connections"]![0]!.AsObject();
        connection["hostKeyFingerprint"] = "SHA256:c3ludGhldGljLWZpbmdlcnByaW50LXZhbHVlLTAwMDE";

        var result = Verify(TestDocs.Signed(payload, _trusted), TrustedKeys);

        Assert.True(result.IsValid, result.Reason);
        Assert.NotNull(result.Config);
        Assert.Equal(42, result.Serial);
        Assert.Equal(string.Empty, result.Reason);
        Assert.False(result.Config!.AllowUserDriveLetterOverride);
        Assert.True(result.Config.HideDotFiles);
        Assert.Equal(new[] { "alpha-0001", "bravo-0002" }, result.Config.Connections.Select(c => c.Id).ToArray());
        var first = result.Config.Connections[0];
        Assert.Equal("sftp-alpha-0001.example.test", first.Host);
        Assert.Equal(2222, first.Port);
        Assert.Equal("synthetic-user", first.Username);
        Assert.Equal("SHA256:c3ludGhldGljLWZpbmdlcnByaW50LXZhbHVlLTAwMDE", first.HostKeyFingerprint);
    }

    [Fact]
    public void EitherOfTwoTrustedKeysCanSign()
    {
        var keys = new[] { TestDocs.Spki(_trusted), TestDocs.Spki(_second) };

        var bySecond = Verify(TestDocs.Signed(TwoConnections(7), _second), keys);
        var byFirst = Verify(TestDocs.Signed(TwoConnections(7), _trusted), keys);

        Assert.True(bySecond.IsValid, bySecond.Reason);
        Assert.True(byFirst.IsValid, byFirst.Reason);
    }

    [Fact]
    public void KeyIdIsComparedCaseInsensitively()
    {
        var envelope = TestDocs.Signed(TwoConnections(3).ToJsonString(), _trusted, TestDocs.KeyId(_trusted).ToUpperInvariant());

        var result = Verify(envelope, TrustedKeys);

        Assert.True(result.IsValid, result.Reason);
    }

    [Fact]
    public void PayloadIsReadCaseInsensitively()
    {
        const string payload = """
            {"Serial":9,"IssuedUtc":"2026-12-21T11:00:00Z","HideDotFiles":true,
             "Connections":[{"Id":"alpha-0001","Host":"sftp-alpha.example.test","Username":"synthetic-user"}]}
            """;

        var result = Verify(TestDocs.Signed(payload, _trusted), TrustedKeys);

        Assert.True(result.IsValid, result.Reason);
        Assert.Equal(9, result.Serial);
        Assert.True(result.Config!.HideDotFiles);
        Assert.Equal("alpha-0001", Assert.Single(result.Config.Connections).Id);
    }

    // ---------------------------------------------------------------------
    // SIG-2: malformed, unknown or tampered documents are invalid, and Reason names the
    // failure without payload content.
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("drivelink-config/2")]
    [InlineData("drivelink-config/0")]
    [InlineData("DriveLink-Config/1-extra")]
    [InlineData("")]
    public void UnknownFormatIsInvalid(string format)
    {
        var envelope = TestDocs.Signed(TwoConnections(1).ToJsonString(), _trusted, format: format);

        AssertInvalid(Verify(envelope, TrustedKeys));
    }

    [Fact]
    public void KeyIdMatchingNoTrustedKeyIsInvalid()
    {
        var envelope = TestDocs.Signed(TwoConnections(1), _untrusted);

        AssertInvalid(Verify(envelope, TrustedKeys));
    }

    [Fact]
    public void SignatureByAnotherKeyUnderATrustedKeyIdIsInvalid()
    {
        var envelope = TestDocs.Signed(TwoConnections(1).ToJsonString(), _untrusted, TestDocs.KeyId(_trusted));

        AssertInvalid(Verify(envelope, TrustedKeys));
    }

    [Fact]
    public void SignatureInDerFormatIsInvalid()
    {
        // The spec requires IEEE P1363; a DER (RFC 3279) signature must not be accepted.
        var payload = Encoding.UTF8.GetBytes(TwoConnections(1).ToJsonString());
        var der = _trusted.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        var envelope = TestDocs.Envelope(payload, der, TestDocs.KeyId(_trusted));

        AssertInvalid(Verify(envelope, TrustedKeys));
    }

    [Fact]
    public void OneChangedPayloadByteIsInvalid()
    {
        var original = TestDocs.Signed(TwoConnections(1), _trusted);
        Assert.True(Verify(original, TrustedKeys).IsValid);

        AssertInvalid(Verify(TestDocs.WithPayloadByteChanged(original), TrustedKeys));
    }

    [Fact]
    public void OneChangedSignatureByteIsInvalid()
    {
        var original = TestDocs.Signed(TwoConnections(1), _trusted);
        Assert.True(Verify(original, TrustedKeys).IsValid);

        AssertInvalid(Verify(TestDocs.WithSignatureByteChanged(original), TrustedKeys));
    }

    [Fact]
    public void SignedPayloadThatIsNotJsonIsInvalid()
    {
        var envelope = TestDocs.Signed($"{{ not json {TestDocs.Marker}", _trusted);

        AssertInvalid(Verify(envelope, TrustedKeys));
    }

    [Fact]
    public void SignedPayloadWithoutSerialIsInvalid()
    {
        var payload = TwoConnections(1);
        payload.Remove("serial");

        AssertInvalid(Verify(TestDocs.Signed(payload, _trusted), TrustedKeys));
    }

    [Fact]
    public void EnvelopeOverOneMebibyteIsInvalidEvenWhenItsSignatureVerifies()
    {
        // A correctly signed envelope padded with trailing whitespace (still valid JSON),
        // so only the size limit can reject it.
        var signed = TestDocs.Signed(TwoConnections(1), _trusted);
        Assert.True(Verify(signed, TrustedKeys).IsValid);
        var oversized = new byte[(1024 * 1024) + 1];
        Array.Fill(oversized, (byte)' ');
        signed.CopyTo(oversized, 0);

        AssertInvalid(Verify(oversized, TrustedKeys));
    }

    [Fact]
    public void EnvelopeOverOneMebibyteWithLargePayloadIsInvalid()
    {
        var payload = TestDocs.Payload(1, TestDocs.Connection("alpha-0001"));
        payload["connections"]![0]!["remotePath"] = "/" + new string('p', 900 * 1024);
        var envelope = TestDocs.Signed(payload, _trusted);
        Assert.True(envelope.Length > 1024 * 1024);

        AssertInvalid(Verify(envelope, TrustedKeys));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json at all")]
    [InlineData("[]")]
    [InlineData("{\"format\":\"drivelink-config/1\"}")]
    [InlineData("{\"format\":\"drivelink-config/1\",\"keyId\":\"0011223344556677\",\"payload\":\"%%%\",\"signature\":\"%%%\"}")]
    public void MalformedEnvelopeIsInvalid(string envelope)
    {
        AssertInvalid(Verify(Encoding.UTF8.GetBytes(envelope), TrustedKeys));
    }

    [Fact]
    public void MissingSignatureIsInvalid()
    {
        var node = JsonNode.Parse(TestDocs.Signed(TwoConnections(1), _trusted))!.AsObject();
        node.Remove("signature");

        AssertInvalid(Verify(Encoding.UTF8.GetBytes(node.ToJsonString()), TrustedKeys));
    }

    // LOAD-4 (contract detail): plain configuration JSON with no "format" is invalid and
    // its Reason contains "not signed".
    [Fact]
    public void PlainConfigurationJsonIsInvalidAndSaysNotSigned()
    {
        var plain = Encoding.UTF8.GetBytes(TwoConnections(1).ToJsonString());

        var result = Verify(plain, TrustedKeys);

        AssertInvalid(result);
        Assert.Contains("not signed", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------------
    // SIG-3: with no trusted keys, every document is invalid.
    // ---------------------------------------------------------------------

    [Fact]
    public void NoTrustedKeysMakesEveryDocumentInvalid()
    {
        var result = Verify(TestDocs.Signed(TwoConnections(1), _trusted), Array.Empty<byte[]>());

        AssertInvalid(result);
        Assert.Contains("no signing key configured", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------------
    // SIG-4: rollback protection.
    // ---------------------------------------------------------------------

    [Fact]
    public void LowerSerialThanMinimumIsInvalid()
    {
        AssertInvalid(Verify(TestDocs.Signed(TwoConnections(5), _trusted), TrustedKeys, minimumSerial: 6));
    }

    [Theory]
    [InlineData(5L)]
    [InlineData(4L)]
    [InlineData(0L)]
    public void SerialEqualToOrAboveMinimumIsValid(long minimumSerial)
    {
        var result = Verify(TestDocs.Signed(TwoConnections(5), _trusted), TrustedKeys, minimumSerial);

        Assert.True(result.IsValid, result.Reason);
        Assert.Equal(5, result.Serial);
    }

    [Fact]
    public void NoMinimumSerialAcceptsAnySerial()
    {
        var result = Verify(TestDocs.Signed(TwoConnections(1), _trusted), TrustedKeys, minimumSerial: null);

        Assert.True(result.IsValid, result.Reason);
    }

    [Fact]
    public void SerialUsesTheFull64BitRange()
    {
        var result = Verify(TestDocs.Signed(TwoConnections(long.MaxValue), _trusted), TrustedKeys, long.MaxValue - 1);

        Assert.True(result.IsValid, result.Reason);
        Assert.Equal(long.MaxValue, result.Serial);
    }

    // ---------------------------------------------------------------------
    // SIG-5: secret fields are cleared, and the affected connection IDs are reported.
    // ---------------------------------------------------------------------

    [Fact]
    public void SecretFieldsAreClearedAndAffectedIdsReported()
    {
        const string passwordBlob = "c3ludGhldGljLXBhc3N3b3JkLWJsb2I=";
        const string passphraseBlob = "c3ludGhldGljLXBhc3NwaHJhc2UtYmxvYg==";
        var alpha = TestDocs.Connection("alpha-0001");
        alpha["passwordEncrypted"] = passwordBlob;
        alpha["privateKeyPassphraseEncrypted"] = passphraseBlob;
        var bravo = TestDocs.Connection("bravo-0002");
        bravo["privateKeyPassphraseEncrypted"] = passphraseBlob;
        var charlie = TestDocs.Connection("charlie-0003");
        var payload = TestDocs.Payload(3, alpha, bravo, charlie);

        var result = Verify(TestDocs.Signed(payload, _trusted), TrustedKeys);

        Assert.True(result.IsValid, result.Reason);
        Assert.Equal(3, result.Config!.Connections.Count);
        Assert.All(result.Config.Connections, c =>
        {
            Assert.True(string.IsNullOrEmpty(c.PasswordEncrypted), $"{c.Id} kept PasswordEncrypted.");
            Assert.True(string.IsNullOrEmpty(c.PrivateKeyPassphraseEncrypted), $"{c.Id} kept PrivateKeyPassphraseEncrypted.");
        });
        Assert.Contains("alpha-0001", result.Reason, StringComparison.Ordinal);
        Assert.Contains("bravo-0002", result.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("charlie-0003", result.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(passwordBlob, result.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(passphraseBlob, result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ClearedSecretsDoNotSurviveSerialization()
    {
        const string passwordBlob = "c3ludGhldGljLXBhc3N3b3JkLWJsb2I=";
        var alpha = TestDocs.Connection("alpha-0001");
        alpha["passwordEncrypted"] = passwordBlob;

        var result = Verify(TestDocs.Signed(TestDocs.Payload(3, alpha), _trusted), TrustedKeys);

        Assert.True(result.IsValid, result.Reason);
        Assert.DoesNotContain(passwordBlob, JsonSerializer.Serialize(result.Config), StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------------
    // SIG-6: a payload configUrl is ignored.
    // ---------------------------------------------------------------------

    [Fact]
    public void PayloadConfigUrlIsIgnored()
    {
        const string redirect = "https://redirect-target.example.test/other-config.json";
        var payload = TwoConnections(2);
        payload["configUrl"] = redirect;

        var result = Verify(TestDocs.Signed(payload, _trusted), TrustedKeys);

        // Valid, but the URL does not survive into the configuration in any field.
        Assert.True(result.IsValid, result.Reason);
        Assert.DoesNotContain("redirect-target", JsonSerializer.Serialize(result.Config), StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------------
    // SIG-7: expiry with a 5-minute clock skew allowance.
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(-301)]      // earlier than now minus 5 minutes
    [InlineData(-3600)]
    [InlineData(-86400 * 30)]
    public void DocumentExpiredBeyondSkewIsInvalid(int offsetSeconds)
    {
        var payload = TwoConnections(1);
        payload["expiresUtc"] = Now.AddSeconds(offsetSeconds).ToString("O");

        var result = Verify(TestDocs.Signed(payload, _trusted), TrustedKeys);

        AssertInvalid(result);
        Assert.Contains("expired", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(-300)]      // exactly now minus 5 minutes: not earlier, so still valid
    [InlineData(-299)]
    [InlineData(-60)]
    [InlineData(0)]
    [InlineData(3600)]
    public void DocumentWithinSkewOrNotYetExpiredIsValid(int offsetSeconds)
    {
        var expires = Now.AddSeconds(offsetSeconds);
        var payload = TwoConnections(1);
        payload["expiresUtc"] = expires.ToString("O");

        var result = Verify(TestDocs.Signed(payload, _trusted), TrustedKeys);

        Assert.True(result.IsValid, result.Reason);
        Assert.Equal(expires, result.ExpiresUtc);
    }

    [Fact]
    public void DocumentWithoutExpiryNeverExpires()
    {
        var result = Verify(
            TestDocs.Signed(TwoConnections(1), _trusted), TrustedKeys, now: Now.AddYears(50));

        Assert.True(result.IsValid, result.Reason);
        Assert.Null(result.ExpiresUtc);
    }

    // ---------------------------------------------------------------------
    // SIG-8: refreshMinutes is reported only within 5..1440.
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(5)]
    [InlineData(60)]
    [InlineData(1440)]
    public void RefreshMinutesInRangeIsReported(int minutes)
    {
        var payload = TwoConnections(1);
        payload["refreshMinutes"] = minutes;

        var result = Verify(TestDocs.Signed(payload, _trusted), TrustedKeys);

        Assert.True(result.IsValid, result.Reason);
        Assert.Equal(minutes, result.RefreshMinutes);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1441)]
    [InlineData(100000)]
    public void RefreshMinutesOutOfRangeIsNullButDocumentStaysValid(int minutes)
    {
        var payload = TwoConnections(1);
        payload["refreshMinutes"] = minutes;

        var result = Verify(TestDocs.Signed(payload, _trusted), TrustedKeys);

        Assert.True(result.IsValid, result.Reason);
        Assert.Null(result.RefreshMinutes);
        Assert.NotNull(result.Config);
    }

    [Fact]
    public void AbsentRefreshMinutesIsNull()
    {
        var result = Verify(TestDocs.Signed(TwoConnections(1), _trusted), TrustedKeys);

        Assert.True(result.IsValid, result.Reason);
        Assert.Null(result.RefreshMinutes);
    }
}
