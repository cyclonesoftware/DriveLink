using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using DriveLink.Services;
using Xunit;

namespace DriveLink.Import.Tests;

public sealed class SshNetSecurityTests : IDisposable
{
    private readonly string _directory = Path.Combine(AppContext.BaseDirectory, "security-fixtures", Guid.NewGuid().ToString("N"));

    public SshNetSecurityTests()
    {
        Directory.CreateDirectory(_directory);
    }

    public static TheoryData<string, string?> SupportedKeys => new()
    {
        { "Key.RSA.txt", null },
        { "Key.RSA.Encrypted.Aes.256.CBC.12345.txt", "12345" },
        { "Key.OPENSSH.RSA.txt", null },
        { "Key.OPENSSH.RSA.Encrypted.txt", "12345" },
        { "Key.PuTTY2.RSA.ppk", null },
        { "Key.PuTTY2.RSA.Encrypted.12345.ppk", "12345" },
        { "Key.PuTTY3.RSA.ppk", null },
        { "Key.PuTTY3.RSA.Encrypted.Argon2id.12345.ppk", "12345" },
    };

    public static TheoryData<string, string?> RefusedPassphrases => new()
    {
        { "Key.RSA.Encrypted.Aes.256.CBC.12345.txt", null },
        { "Key.RSA.Encrypted.Aes.256.CBC.12345.txt", "" },
        { "Key.RSA.Encrypted.Aes.256.CBC.12345.txt", "wrong-SYNTHETIC-secret" },
        { "Key.OPENSSH.RSA.Encrypted.txt", null },
        { "Key.OPENSSH.RSA.Encrypted.txt", "" },
        { "Key.OPENSSH.RSA.Encrypted.txt", "wrong-SYNTHETIC-secret" },
        { "Key.PuTTY2.RSA.Encrypted.12345.ppk", null },
        { "Key.PuTTY2.RSA.Encrypted.12345.ppk", "" },
        { "Key.PuTTY2.RSA.Encrypted.12345.ppk", "wrong-SYNTHETIC-secret" },
        { "Key.PuTTY3.RSA.Encrypted.Argon2id.12345.ppk", null },
        { "Key.PuTTY3.RSA.Encrypted.Argon2id.12345.ppk", "" },
        { "Key.PuTTY3.RSA.Encrypted.Argon2id.12345.ppk", "wrong-SYNTHETIC-secret" },
    };

    private string CopyFixture(string name)
    {
        var assembly = typeof(SshNetSecurityTests).Assembly;
        var resource = Assert.Single(assembly.GetManifestResourceNames().Where(value => value.EndsWith("." + name, StringComparison.Ordinal)));
        using var input = assembly.GetManifestResourceStream(resource)!;
        // Upstream resource names encode the public test passphrase. A neutral
        // runtime filename keeps a legitimate filename in an error from being
        // mistaken for disclosure of the passphrase itself.
        var path = Path.Combine(_directory, "synthetic-key" + Path.GetExtension(name));
        using var output = File.Create(path);
        input.CopyTo(output);
        return path;
    }

    [Theory]
    [MemberData(nameof(SupportedKeys))]
    public void SupportedSyntheticKeyLoadsWithoutRewritingSource(string name, string? passphrase)
    {
        var path = CopyFixture(name);
        var before = File.ReadAllBytes(path);
        using var key = PrivateKeyLoader.Load(path, passphrase);
        Assert.NotEmpty(key.HostKeyAlgorithms);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(new[] { Path.GetFileName(path) }, Directory.GetFiles(_directory).Select(Path.GetFileName));
    }

    [Theory]
    [MemberData(nameof(RefusedPassphrases))]
    public void MissingOrWrongPassphraseRefusesWithoutDisclosureOrRewrite(string name, string? passphrase)
    {
        var path = CopyFixture(name);
        var before = File.ReadAllBytes(path);
        var error = Assert.Throws<InvalidOperationException>(() => PrivateKeyLoader.Load(path, passphrase));
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
        Assert.DoesNotContain("12345", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("wrong-SYNTHETIC-secret", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("BEGIN RSA PRIVATE KEY", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Private-Lines:", error.Message, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(new[] { Path.GetFileName(path) }, Directory.GetFiles(_directory).Select(Path.GetFileName));
    }

    [Fact]
    public void GeneratedApplicationStyleRsaPemLoadsWithoutConversion()
    {
        using var rsa = RSA.Create(2048);
        var path = Path.Combine(_directory, "generated-test-only.pem");
        File.WriteAllText(path, rsa.ExportRSAPrivateKeyPem());
        var before = File.ReadAllBytes(path);
        using var key = PrivateKeyLoader.Load(path, null);
        Assert.NotEmpty(key.HostKeyAlgorithms);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void MissingKeyRefusesWithoutCreatingFiles()
    {
        var error = Assert.Throws<InvalidOperationException>(() => PrivateKeyLoader.Load(Path.Combine(_directory, "missing.pem"), "SYNTHETIC-secret"));
        Assert.Contains("not found", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SYNTHETIC-secret", error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public void MalformedKeyRefusesWithoutRewritingOrEchoingItsBody()
    {
        var path = Path.Combine(_directory, "malformed.pem");
        File.WriteAllText(path, "-----BEGIN RSA PRIVATE KEY-----\nSYNTHETIC-PRIVATE-BODY\n-----END RSA PRIVATE KEY-----");
        var before = File.ReadAllBytes(path);
        var error = Assert.Throws<InvalidOperationException>(() => PrivateKeyLoader.Load(path, "SYNTHETIC-secret"));
        Assert.DoesNotContain("SYNTHETIC-PRIVATE-BODY", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SYNTHETIC-secret", error.Message, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    // Planned missing interfaces are asserted by reflection so the valid existing
    // importer/key cases can still execute and report actual baseline results.
    private static object Decision(string? trusted, string? presented)
    {
        var type = typeof(PrivateKeyLoader).Assembly.GetType("DriveLink.Services.HostKeyPolicy");
        Assert.NotNull(type);
        var method = type.GetMethod("Evaluate", BindingFlags.Public | BindingFlags.Static, new[] { typeof(string), typeof(string) });
        Assert.NotNull(method);
        return Assert.IsType<object>(method.Invoke(null, new object?[] { trusted, presented }), exactMatch: false);
    }

    private static T Property<T>(object value, string name)
    {
        var property = value.GetType().GetProperty(name);
        Assert.NotNull(property);
        return (T)property.GetValue(value)!;
    }

    [Theory]
    [InlineData("SHA256:abc", "SHA256:abc", true, false, "SHA256:abc", "SHA256:abc")]
    [InlineData(" sha256:abc= ", " abc== ", true, false, "SHA256:abc", "SHA256:abc")]
    [InlineData("SHA256:abc", "SHA256:Abc", false, false, "SHA256:abc", "SHA256:Abc")]
    [InlineData("SHA256:abc", "SHA256:different", false, false, "SHA256:abc", "SHA256:different")]
    [InlineData(null, "abc=", true, true, null, "SHA256:abc")]
    [InlineData("  ", "SHA256:abc", true, true, null, "SHA256:abc")]
    public void HostKeyDecisionPreservesCanonicalMatchingRefusalAndFirstUse(string? trusted, string? presented, bool canTrust, bool firstUse, string? canonicalTrusted, string canonicalPresented)
    {
        var decision = Decision(trusted, presented);
        Assert.Equal(canTrust, Property<bool>(decision, "CanTrust"));
        Assert.Equal(firstUse, Property<bool>(decision, "IsFirstUse"));
        Assert.Equal(canonicalTrusted, Property<string?>(decision, "TrustedFingerprint"));
        Assert.Equal(canonicalPresented, Property<string>(decision, "PresentedFingerprint"));
        // Strings are immutable; mismatch must never substitute the presented key
        // as the trusted value in the returned production decision.
        if (!canTrust)
        {
            Assert.NotEqual(Property<string?>(decision, "TrustedFingerprint"), Property<string>(decision, "PresentedFingerprint"));
        }
    }

    private static IDisposable Capture(Action<string> sink)
    {
        var method = typeof(LoggingService).GetMethod("Capture", BindingFlags.Public | BindingFlags.Static, new[] { typeof(Action<string>) });
        Assert.NotNull(method);
        return Assert.IsAssignableFrom<IDisposable>(method.Invoke(null, new object[] { sink }));
    }

    [Fact]
    public void IsolatedLogCaptureUsesTheExistingEscapingAndSecretRedaction()
    {
        var output = new List<string>();
        using (Capture(output.Add))
        {
            LoggingService.Warn("Synthetic\nEvent", "password=SYNTHETIC-password; passphrase=SYNTHETIC-passphrase\nnext");
        }
        var line = Assert.Single(output);
        Assert.DoesNotContain("SYNTHETIC-password", line, StringComparison.Ordinal);
        Assert.DoesNotContain("SYNTHETIC-passphrase", line, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\r', line);
        Assert.Contains("Synthetic", line, StringComparison.Ordinal);
        Assert.Contains("[WARN]", line, StringComparison.Ordinal);
    }

    [Fact]
    public void NestedLogCapturesRestoreOuterSinkWithoutDefaultFileLogging()
    {
        var outer = new List<string>();
        var inner = new List<string>();
        using (Capture(outer.Add))
        {
            LoggingService.Info("OuterBefore", "synthetic");
            using (Capture(inner.Add))
            {
                LoggingService.Info("Inner", "synthetic");
            }
            LoggingService.Info("OuterAfter", "synthetic");
        }
        Assert.Equal(2, outer.Count);
        Assert.Single(inner);
        Assert.Contains("OuterBefore", outer[0], StringComparison.Ordinal);
        Assert.Contains("OuterAfter", outer[1], StringComparison.Ordinal);
        Assert.Contains("Inner", inner[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task LogCaptureIsScopedToItsAsyncFlow()
    {
        var outer = new List<string>();
        var inner = new List<string>();
        using (Capture(outer.Add))
        {
            await Task.Run(() =>
            {
                using (Capture(inner.Add))
                {
                    LoggingService.Info("Child", "synthetic");
                }
            });
            LoggingService.Info("Parent", "synthetic");
        }
        Assert.Contains("Parent", Assert.Single(outer), StringComparison.Ordinal);
        Assert.Contains("Child", Assert.Single(inner), StringComparison.Ordinal);
    }

    public void Dispose()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "security-fixtures")) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(_directory).StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Refusing cleanup outside disposable test directory.");
        }
        Directory.Delete(_directory, recursive: true);
    }
}
