using System.Security.Cryptography;
using DriveLink.Services;
using Xunit;

namespace DriveLink.Import.Tests;

// Acceptance tests for LOAD-1 in docs/specs/signed-managed-configuration.md, against
// ManagedConfigBootstrapReader with a fake registry. No real registry is read or written.
public sealed class ManagedConfigBootstrapTests : IDisposable
{
    private const string DefaultPath = @"C:\SyntheticProgramData\DriveLink\system.json";
    private const string PolicyUrl = "https://policy-config.example.test/drivelink.json";
    private const string PreferenceUrl = "https://preference-config.example.test/drivelink.json";

    private readonly ECDsa _keyA = TestDocs.NewKey();
    private readonly ECDsa _keyB = TestDocs.NewKey();
    private readonly ECDsa _keyC = TestDocs.NewKey();
    private readonly FakeRegistry _registry = new();

    public void Dispose()
    {
        _keyA.Dispose();
        _keyB.Dispose();
        _keyC.Dispose();
    }

    private string A => Convert.ToBase64String(TestDocs.Spki(_keyA));

    private string B => Convert.ToBase64String(TestDocs.Spki(_keyB));

    private string C => Convert.ToBase64String(TestDocs.Spki(_keyC));

    private ManagedConfigBootstrap Read()
    {
        using var log = new LogCapture();
        return ManagedConfigBootstrapReader.Read(_registry, DefaultPath);
    }

    private static void AssertKeys(ManagedConfigBootstrap bootstrap, params ECDsa[] expected)
    {
        Assert.Equal(expected.Length, bootstrap.TrustedKeys.Count);
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.Equal(TestDocs.Spki(expected[i]), bootstrap.TrustedKeys[i]);
        }
    }

    private static void AssertDefaultSource(ManagedConfigBootstrap bootstrap)
    {
        Assert.False(bootstrap.SourceIsExplicit);
        Assert.True(bootstrap.Source.IsFile, $"Default source should be a file URI, was {bootstrap.Source}.");
        Assert.Equal(DefaultPath, bootstrap.Source.LocalPath, ignoreCase: true);
    }

    // ---------------------------------------------------------------------
    // Source selection
    // ---------------------------------------------------------------------

    [Fact]
    public void NothingConfiguredUsesDefaultPathAndIsNotConfigured()
    {
        var bootstrap = Read();

        AssertDefaultSource(bootstrap);
        Assert.Empty(bootstrap.TrustedKeys);
        Assert.Null(bootstrap.PolicyRefreshMinutes);
        Assert.Null(bootstrap.PolicyAllowUserDriveLetterOverride);
        Assert.Null(bootstrap.PolicyHideDotFiles);
        Assert.Empty(bootstrap.Warnings);
        Assert.False(bootstrap.IsConfigured);
    }

    [Fact]
    public void PolicyConfigUrlBeatsPreference()
    {
        _registry.Policy["ConfigUrl"] = PolicyUrl;
        _registry.Preference["ConfigUrl"] = PreferenceUrl;

        var bootstrap = Read();

        Assert.Equal(new Uri(PolicyUrl), bootstrap.Source);
        Assert.True(bootstrap.SourceIsExplicit);
        Assert.True(bootstrap.IsConfigured);
    }

    [Fact]
    public void PreferenceConfigUrlIsUsedWithoutPolicy()
    {
        _registry.Preference["ConfigUrl"] = PreferenceUrl;

        var bootstrap = Read();

        Assert.Equal(new Uri(PreferenceUrl), bootstrap.Source);
        Assert.True(bootstrap.SourceIsExplicit);
    }

    [Theory]
    [InlineData("http://config.example.test/drivelink.json")]
    [InlineData("ftp://config.example.test/drivelink.json")]
    [InlineData("relative/drivelink.json")]
    [InlineData("not a url at all")]
    [InlineData("javascript:alert(1)")]
    public void ConfigUrlThatIsNotHttpsOrFileIsIgnoredWithWarning(string url)
    {
        _registry.Policy["ConfigUrl"] = url;

        var bootstrap = Read();

        AssertDefaultSource(bootstrap);
        Assert.NotEmpty(bootstrap.Warnings);
    }

    [Fact]
    public void InvalidPolicyConfigUrlIsTreatedAsAbsentSoPreferenceApplies()
    {
        // Contract: an invalid ConfigUrl "is ignored as if absent, with a warning".
        _registry.Policy["ConfigUrl"] = "http://insecure-config.example.test/drivelink.json";
        _registry.Preference["ConfigUrl"] = PreferenceUrl;

        var bootstrap = Read();

        Assert.Equal(new Uri(PreferenceUrl), bootstrap.Source);
        Assert.True(bootstrap.SourceIsExplicit);
        Assert.NotEmpty(bootstrap.Warnings);
    }

    [Theory]
    [InlineData("file:///C:/SyntheticConfig/drivelink/system.json")]
    [InlineData("file://fileserver.example.test/share/drivelink/system.json")]
    public void FileUriIsAccepted(string url)
    {
        _registry.Policy["ConfigUrl"] = url;

        var bootstrap = Read();

        Assert.Equal(new Uri(url), bootstrap.Source);
        Assert.True(bootstrap.Source.IsFile);
        Assert.True(bootstrap.SourceIsExplicit);
        Assert.Empty(bootstrap.Warnings);
    }

    [Fact]
    public void UncFileUriIsAcceptedAsUnc()
    {
        _registry.Preference["ConfigUrl"] = "file://fileserver.example.test/share/drivelink/system.json";

        var bootstrap = Read();

        Assert.True(bootstrap.Source.IsUnc);
        Assert.True(bootstrap.SourceIsExplicit);
    }

    // ---------------------------------------------------------------------
    // Trusted keys
    // ---------------------------------------------------------------------

    [Fact]
    public void PolicyKeysBeatPreferenceKeys()
    {
        _registry.Policy["ConfigSigningKeys"] = new[] { A };
        _registry.Preference["ConfigSigningKeys"] = new[] { B };

        var bootstrap = Read();

        AssertKeys(bootstrap, _keyA);
        Assert.True(bootstrap.IsConfigured);
    }

    [Fact]
    public void PreferenceKeysAreUsedWithoutPolicy()
    {
        _registry.Preference["ConfigSigningKeys"] = new[] { A, B };

        var bootstrap = Read();

        AssertKeys(bootstrap, _keyA, _keyB);
        Assert.Empty(bootstrap.Warnings);
    }

    [Fact]
    public void PresentPolicyKeysWinEvenWhenAllEntriesAreInvalid()
    {
        // Ambiguity resolved protectively: a policy value that is present wins, so an
        // administrator's (broken) policy never silently falls back to the MSI keys.
        _registry.Policy["ConfigSigningKeys"] = new[] { "!!!not-base64!!!" };
        _registry.Preference["ConfigSigningKeys"] = new[] { B };

        var bootstrap = Read();

        Assert.Empty(bootstrap.TrustedKeys);
        Assert.NotEmpty(bootstrap.Warnings);
    }

    [Fact]
    public void KeysAsStringArrayAreRead()
    {
        _registry.Policy["ConfigSigningKeys"] = new[] { A, B };

        AssertKeys(Read(), _keyA, _keyB);
    }

    [Theory]
    [InlineData(" ")]
    [InlineData(",")]
    [InlineData(";")]
    [InlineData("\r\n")]
    [InlineData("\t")]
    [InlineData(" ; ")]
    [InlineData(", ")]
    public void KeysAsOneSeparatedStringAreRead(string separator)
    {
        _registry.Preference["ConfigSigningKeys"] = A + separator + B;

        var bootstrap = Read();

        AssertKeys(bootstrap, _keyA, _keyB);
        Assert.Empty(bootstrap.Warnings);
    }

    [Fact]
    public void SingleKeyStringIsRead()
    {
        _registry.Policy["ConfigSigningKeys"] = A;

        AssertKeys(Read(), _keyA);
    }

    [Theory]
    [InlineData("not-base64")]
    [InlineData("random-bytes")]
    [InlineData("rsa")]
    [InlineData("p384")]
    [InlineData("private-key")]
    public void InvalidKeyEntriesAreSkippedWithWarning(string kind)
    {
        var invalid = kind switch
        {
            "not-base64" => "!!!not-base64!!!",
            "random-bytes" => Convert.ToBase64String(RandomNumberGenerator.GetBytes(91)),
            "rsa" => RsaSpki(),
            "p384" => P384Spki(),
            "private-key" => Convert.ToBase64String(_keyC.ExportPkcs8PrivateKey()),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        _registry.Policy["ConfigSigningKeys"] = new[] { invalid, A };

        var bootstrap = Read();

        AssertKeys(bootstrap, _keyA);
        Assert.NotEmpty(bootstrap.Warnings);
    }

    [Fact]
    public void MoreThanTwoKeysKeepsTheFirstTwoWithWarning()
    {
        _registry.Policy["ConfigSigningKeys"] = new[] { A, B, C };

        var bootstrap = Read();

        AssertKeys(bootstrap, _keyA, _keyB);
        Assert.NotEmpty(bootstrap.Warnings);
    }

    [Fact]
    public void MoreThanTwoKeysInOneStringKeepsTheFirstTwoWithWarning()
    {
        _registry.Preference["ConfigSigningKeys"] = $"{A};{B};{C}";

        var bootstrap = Read();

        AssertKeys(bootstrap, _keyA, _keyB);
        Assert.NotEmpty(bootstrap.Warnings);
    }

    // ---------------------------------------------------------------------
    // Policy-only values
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(1, 5)]
    [InlineData(0, 5)]
    [InlineData(-10, 5)]
    [InlineData(5, 5)]
    [InlineData(30, 30)]
    [InlineData(1440, 1440)]
    [InlineData(2000, 1440)]
    public void PolicyRefreshMinutesIsClamped(int stored, int expected)
    {
        _registry.Policy["ConfigRefreshMinutes"] = stored;

        Assert.Equal(expected, Read().PolicyRefreshMinutes);
    }

    [Fact]
    public void RefreshAndSettingsAreReadFromPolicyOnly()
    {
        _registry.Preference["ConfigRefreshMinutes"] = 30;
        _registry.Preference["AllowUserDriveLetterOverride"] = 0;
        _registry.Preference["HideDotFiles"] = 1;

        var bootstrap = Read();

        Assert.Null(bootstrap.PolicyRefreshMinutes);
        Assert.Null(bootstrap.PolicyAllowUserDriveLetterOverride);
        Assert.Null(bootstrap.PolicyHideDotFiles);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public void PolicySettingsAreRead(int stored, bool expected)
    {
        _registry.Policy["AllowUserDriveLetterOverride"] = stored;
        _registry.Policy["HideDotFiles"] = stored;

        var bootstrap = Read();

        Assert.Equal(expected, bootstrap.PolicyAllowUserDriveLetterOverride);
        Assert.Equal(expected, bootstrap.PolicyHideDotFiles);
    }

    // ---------------------------------------------------------------------
    // IsConfigured
    // ---------------------------------------------------------------------

    [Fact]
    public void KeysWithoutExplicitSourceAreConfigured()
    {
        _registry.Policy["ConfigSigningKeys"] = new[] { A };

        var bootstrap = Read();

        AssertDefaultSource(bootstrap);
        Assert.True(bootstrap.IsConfigured);
    }

    [Fact]
    public void ExplicitSourceWithoutKeysIsConfigured()
    {
        _registry.Policy["ConfigUrl"] = PolicyUrl;

        var bootstrap = Read();

        Assert.Empty(bootstrap.TrustedKeys);
        Assert.True(bootstrap.IsConfigured);
    }

    [Fact]
    public void OnlyIgnoredValuesLeavesBootstrapNotConfigured()
    {
        _registry.Policy["ConfigUrl"] = "http://insecure-config.example.test/drivelink.json";

        var bootstrap = Read();

        AssertDefaultSource(bootstrap);
        Assert.False(bootstrap.IsConfigured);
    }

    private static string RsaSpki()
    {
        using var rsa = RSA.Create(2048);
        return Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo());
    }

    private static string P384Spki()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        return Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    }
}
