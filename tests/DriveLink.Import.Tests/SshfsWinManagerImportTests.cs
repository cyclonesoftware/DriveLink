using System.IO;
using System.Text.Json;
using DriveLink.Models;
using DriveLink.Services;
using Xunit;

namespace DriveLink.Import.Tests;

public sealed class SshfsWinManagerImportTests : IDisposable
{
    private readonly string _directory = Path.Combine(AppContext.BaseDirectory, "fixtures", Guid.NewGuid().ToString("N"));

    public SshfsWinManagerImportTests()
    {
        Directory.CreateDirectory(_directory);
    }

    private SshfsWinManagerImportService WriteInput(string json)
    {
        var path = Path.Combine(_directory, "connections.json");
        File.WriteAllText(path, json);
        return new SshfsWinManagerImportService(path);
    }

    [Fact]
    public void ValidRecordMapsNonSecretConnectionFields()
    {
        var service = WriteInput("""
            [{"name":"Synthetic display","host":"fixture.example.invalid","port":2222,
              "username":"fixture-user","path":"/synthetic/data","mountPoint":" z: "}]
            """);
        Assert.True(service.ConfigExists());
        Assert.Equal(Path.Combine(_directory, "connections.json"), service.ConfigPath);
        var profile = Assert.Single(service.ReadConnections());
        Assert.Equal("Synthetic display", profile.DisplayName);
        Assert.Equal("fixture.example.invalid", profile.Host);
        Assert.Equal(2222, profile.Port);
        Assert.Equal("fixture-user", profile.Username);
        Assert.Equal("/synthetic/data", profile.RemotePath);
        Assert.Equal('Z', profile.PreferredDriveLetter);
        Assert.False(profile.IsSystem);
    }

    [Theory]
    [InlineData(1, "A", 1, 'A')]
    [InlineData(65535, "Z:", 65535, 'Z')]
    [InlineData(0, null, 22, null)]
    [InlineData(-1, "", 22, null)]
    [InlineData(65536, "9:", 22, null)]
    [InlineData(22, " ", 22, null)]
    [InlineData(22, "?:", 22, null)]
    public void PortAndDriveLetterBoundariesHaveDocumentedDefaults(int port, string? mountPoint, int expectedPort, char? expectedDrive)
    {
        var service = WriteInput(JsonSerializer.Serialize(new[] { new { host = "fixture.example.invalid", port, mountPoint } }));
        var profile = Assert.Single(service.ReadConnections());
        Assert.Equal(expectedPort, profile.Port);
        Assert.Equal(expectedDrive, profile.PreferredDriveLetter);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"name\":null,\"path\":null}")]
    [InlineData("{\"name\":\"\",\"path\":\"\"}")]
    [InlineData("{\"name\":\"  \",\"path\":\"  \"}")]
    public void MissingOrBlankOptionalFieldsUseHostAndRootDefaults(string optionalFields)
    {
        var fields = JsonSerializer.Deserialize<Dictionary<string, object?>>(optionalFields)!;
        fields["host"] = "fixture.example.invalid";
        var profile = Assert.Single(WriteInput(JsonSerializer.Serialize(new[] { fields })).ReadConnections());
        Assert.Equal("fixture.example.invalid", profile.DisplayName);
        Assert.Equal("/", profile.RemotePath);
        Assert.Equal(string.Empty, profile.Username);
        Assert.Equal(22, profile.Port);
        Assert.Null(profile.PreferredDriveLetter);
    }

    [Fact]
    public void BlankHostsAreIgnoredWhileValidRecordsRemain()
    {
        var service = WriteInput("""
            [{},{"host":null},{"host":""},{"host":"  "},{"host":"fixture.example.invalid"}]
            """);
        Assert.Equal("fixture.example.invalid", Assert.Single(service.ReadConnections()).Host);
    }

    [Fact]
    public void ImportsDiscardSyntheticSecretsAndSourceIdentityAndRequireFreshCredentials()
    {
        var sourceId = Guid.NewGuid().ToString();
        var service = WriteInput(JsonSerializer.Serialize(new[] { new
        {
            id = sourceId, host = "fixture.example.invalid", password = "synthetic-only",
            passwordEncrypted = "synthetic-only", authType = "privateKey", privateKeyPath = "synthetic-key-no-file",
            passphrase = "synthetic-only", privateKeyPassphrase = "synthetic-only", privateKeyPassphraseEncrypted = "synthetic-only",
            secretStorageMode = "Save", autoConnect = true, isSystem = true
        } }));
        var first = Assert.Single(service.ReadConnections());
        var second = Assert.Single(service.ReadConnections());
        Assert.NotEqual(first.Id, second.Id);
        foreach (var profile in new[] { first, second })
        {
            Assert.True(Guid.TryParse(profile.Id, out _));
            Assert.NotEqual(sourceId, profile.Id);
            Assert.False(profile.AutoConnect);
            Assert.False(profile.IsSystem);
            Assert.Equal(SecretStorageMode.AskAtConnect, profile.SecretStorageMode);
            Assert.True(profile.RequiresSecretPrompt);
            Assert.Equal(AuthMode.Password, profile.AuthMode);
            Assert.Null(profile.PasswordEncrypted);
            Assert.Null(profile.PrivateKeyPath);
            Assert.Null(profile.PrivateKeyPassphraseEncrypted);
        }
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("")]
    public void InvalidInputsFailWithoutChangingInput(string json)
    {
        var service = WriteInput(json);
        var before = File.ReadAllBytes(service.ConfigPath);
        Assert.Throws<InvalidOperationException>(() => service.ReadConnections());
        Assert.Equal(before, File.ReadAllBytes(service.ConfigPath));
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public void MissingInputReportsImportFailureWithoutCreatingFiles()
    {
        var service = new SshfsWinManagerImportService(Path.Combine(_directory, "missing.json"));
        Assert.False(service.ConfigExists());
        Assert.Throws<InvalidOperationException>(() => service.ReadConnections());
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public void EmptyListIsAValidImport()
    {
        Assert.Empty(WriteInput("[]").ReadConnections());
    }

    [Fact]
    public void RepeatedReadsPreserveInputAndDoNotPersistProfilesInFixtureDirectory()
    {
        var service = WriteInput("[{\"host\":\"fixture.example.invalid\"}]");
        var before = File.ReadAllBytes(service.ConfigPath);
        var timestamp = File.GetLastWriteTimeUtc(service.ConfigPath);
        Assert.Single(service.ReadConnections());
        Assert.Single(service.ReadConnections());
        Assert.Equal(before, File.ReadAllBytes(service.ConfigPath));
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(service.ConfigPath));
        Assert.Equal(new[] { service.ConfigPath }, Directory.GetFiles(_directory, "*", SearchOption.AllDirectories));
    }

    public void Dispose()
    {
        Directory.Delete(_directory, recursive: true);
    }
}
