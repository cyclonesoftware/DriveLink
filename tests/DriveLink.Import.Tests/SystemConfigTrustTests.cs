using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using DriveLink.Models;
using DriveLink.Services;
using Xunit;

namespace DriveLink.Import.Tests;

// Acceptance tests for CFG-1..CFG-5 in docs/specs/beta-release-blockers.md.
// Synthetic SIDs and disposable temp files only: no registry, ProgramData or real config.
public sealed class SystemConfigTrustTests : IDisposable
{
    private const string NonAdminUser = "S-1-5-21-1000-2000-3000-1001";
    private const string OtherUser = "S-1-5-21-1000-2000-3000-1002";
    private const string DirectLocalAdmin = "S-1-5-21-1000-2000-3000-500";
    private const string LocalSystem = "S-1-5-18";
    private const string Administrators = "S-1-5-32-544";
    private const string Users = "S-1-5-32-545";
    private const string AuthenticatedUsers = "S-1-5-11";
    private const string Everyone = "S-1-1-0";
    private const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private const string OwnerRights = "S-1-3-4";
    private const string CreatorOwner = "S-1-3-0";

    private static readonly SecurityIdentifier CurrentUser = Sid(NonAdminUser);

    private static readonly IReadOnlySet<SecurityIdentifier> LocalAdmins = new HashSet<SecurityIdentifier> { Sid(DirectLocalAdmin) };

    private static readonly IReadOnlySet<SecurityIdentifier> NoLocalAdmins = new HashSet<SecurityIdentifier>();

    private readonly string _directory = Path.Combine(AppContext.BaseDirectory, "config-trust-fixtures", Guid.NewGuid().ToString("N"));

    public SystemConfigTrustTests()
    {
        Directory.CreateDirectory(_directory);
    }

    private static SecurityIdentifier Sid(string value) => new(value);

    private static FileSystemAccessRule Allow(string sid, FileSystemRights rights) =>
        new(Sid(sid), rights, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow);

    private static FileSystemAccessRule Deny(string sid, FileSystemRights rights) =>
        new(Sid(sid), rights, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny);

    private static FileSystemAccessRule AllowInheritOnly(string sid, FileSystemRights rights) =>
        new(Sid(sid), rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly, AccessControlType.Allow);

    // CFG-3: owner Administrators; SYSTEM full, Administrators full, Users read-and-execute.
    private static List<FileSystemAccessRule> DefaultProgramDataRules() => new()
    {
        Allow(LocalSystem, FileSystemRights.FullControl),
        Allow(Administrators, FileSystemRights.FullControl),
        Allow(Users, FileSystemRights.ReadAndExecute),
    };

    private static SystemConfigTrustResult Evaluate(string? owner, IEnumerable<FileSystemAccessRule> rules, IReadOnlySet<SecurityIdentifier>? localAdmins = null) =>
        SystemConfigTrust.Evaluate(owner is null ? null : Sid(owner), rules, CurrentUser, localAdmins ?? LocalAdmins);

    private static void AssertTrusted(SystemConfigTrustResult result)
    {
        Assert.True(result.IsTrusted, "Expected trusted; reason: " + result.Reason);
    }

    private static void AssertUntrusted(SystemConfigTrustResult result)
    {
        Assert.False(result.IsTrusted);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason), "An untrusted result must give a reason.");
    }

    // ---------------------------------------------------------------------
    // CFG-1: owner
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(LocalSystem)]
    [InlineData(Administrators)]
    [InlineData(TrustedInstaller)]
    [InlineData(NonAdminUser)]
    [InlineData(DirectLocalAdmin)]
    public void TrustedOrCurrentUserOwnerIsTrusted(string owner)
    {
        AssertTrusted(Evaluate(owner, DefaultProgramDataRules()));
    }

    [Fact]
    public void NullOwnerIsUntrusted()
    {
        AssertUntrusted(Evaluate(null, DefaultProgramDataRules()));
    }

    [Theory]
    [InlineData(OtherUser)]
    [InlineData(Users)]
    [InlineData(AuthenticatedUsers)]
    [InlineData(Everyone)]
    [InlineData(CreatorOwner)]
    public void AnyOtherOwnerIsUntrusted(string owner)
    {
        AssertUntrusted(Evaluate(owner, DefaultProgramDataRules()));
    }

    [Fact]
    public void LocalAdminAccountIsUntrustedOwnerWhenNotInTheLocalAdministratorsSet()
    {
        AssertUntrusted(Evaluate(DirectLocalAdmin, DefaultProgramDataRules(), NoLocalAdmins));
    }

    // ---------------------------------------------------------------------
    // CFG-2: write-capable Allow rules for untrusted SIDs
    // ---------------------------------------------------------------------

    public static TheoryData<string, FileSystemRights> SensitiveGrants()
    {
        var data = new TheoryData<string, FileSystemRights>();
        var rights = new[]
        {
            FileSystemRights.WriteData,
            FileSystemRights.AppendData,
            FileSystemRights.WriteExtendedAttributes,
            FileSystemRights.Delete,
            FileSystemRights.ChangePermissions,
            FileSystemRights.TakeOwnership,
            FileSystemRights.Write,
            FileSystemRights.Modify,
            FileSystemRights.FullControl,
        };
        foreach (var sid in new[] { Users, AuthenticatedUsers, Everyone, OtherUser })
        {
            foreach (var right in rights)
            {
                data.Add(sid, right);
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(SensitiveGrants))]
    public void SensitiveAllowRuleForUntrustedSidIsUntrusted(string sid, FileSystemRights rights)
    {
        var rules = DefaultProgramDataRules();
        rules.Add(Allow(sid, rights));
        AssertUntrusted(Evaluate(Administrators, rules));
    }

    [Fact]
    public void InheritableButNotInheritOnlyRuleStillApplies()
    {
        var rules = DefaultProgramDataRules();
        rules.Add(new FileSystemAccessRule(Sid(Users), FileSystemRights.Write, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        AssertUntrusted(Evaluate(Administrators, rules));
    }

    [Fact]
    public void SensitiveGrantToALocalAdminOutsideTheAdministratorsSetIsUntrusted()
    {
        var rules = DefaultProgramDataRules();
        rules.Add(Allow(DirectLocalAdmin, FileSystemRights.FullControl));
        AssertUntrusted(Evaluate(Administrators, rules, NoLocalAdmins));
    }

    [Theory]
    [InlineData(LocalSystem)]
    [InlineData(Administrators)]
    [InlineData(TrustedInstaller)]
    [InlineData(DirectLocalAdmin)]
    [InlineData(NonAdminUser)]
    [InlineData(OwnerRights)]
    public void FullControlForTrustedPrincipalsCurrentUserOrOwnerRightsIsTrusted(string sid)
    {
        var rules = DefaultProgramDataRules();
        rules.Add(Allow(sid, FileSystemRights.FullControl));
        AssertTrusted(Evaluate(Administrators, rules));
    }

    [Fact]
    public void FullControlForTheOwnerIsTrusted()
    {
        // The owner (here the current user) may hold write rights on its own file.
        var rules = DefaultProgramDataRules();
        rules.Add(Allow(NonAdminUser, FileSystemRights.FullControl));
        AssertTrusted(Evaluate(NonAdminUser, rules));
    }

    [Theory]
    [InlineData(FileSystemRights.Read)]
    [InlineData(FileSystemRights.ReadAndExecute)]
    [InlineData(FileSystemRights.ReadData)]
    [InlineData(FileSystemRights.ExecuteFile)]
    [InlineData(FileSystemRights.ReadAttributes)]
    [InlineData(FileSystemRights.ReadExtendedAttributes)]
    [InlineData(FileSystemRights.WriteAttributes)]
    [InlineData(FileSystemRights.ReadPermissions)]
    [InlineData(FileSystemRights.ReadAndExecute | FileSystemRights.WriteAttributes)]
    public void ReadExecuteAndAttributeRightsForAnyoneAreTrusted(FileSystemRights rights)
    {
        var rules = DefaultProgramDataRules();
        rules.Add(Allow(Everyone, rights));
        rules.Add(Allow(OtherUser, rights));
        AssertTrusted(Evaluate(Administrators, rules));
    }

    [Theory]
    [InlineData(Users)]
    [InlineData(Everyone)]
    [InlineData(OtherUser)]
    public void DenyRulesAreIgnored(string sid)
    {
        var rules = DefaultProgramDataRules();
        rules.Add(Deny(sid, FileSystemRights.FullControl));
        AssertTrusted(Evaluate(Administrators, rules));
    }

    [Theory]
    [InlineData(Users)]
    [InlineData(Everyone)]
    [InlineData(CreatorOwner)]
    [InlineData(OtherUser)]
    public void InheritOnlyAllowRulesAreIgnored(string sid)
    {
        var rules = DefaultProgramDataRules();
        rules.Add(AllowInheritOnly(sid, FileSystemRights.FullControl));
        AssertTrusted(Evaluate(Administrators, rules));
    }

    [Fact]
    public void EmptyRuleSetWithTrustedOwnerIsTrusted()
    {
        AssertTrusted(Evaluate(Administrators, Array.Empty<FileSystemAccessRule>()));
    }

    // ---------------------------------------------------------------------
    // CFG-3: realistic layouts
    // ---------------------------------------------------------------------

    [Fact]
    public void DefaultProgramDataLayoutIsTrusted()
    {
        AssertTrusted(Evaluate(Administrators, DefaultProgramDataRules()));
    }

    [Fact]
    public void DefaultProgramDataLayoutIsTrustedWithoutLocalAdmins()
    {
        AssertTrusted(Evaluate(Administrators, DefaultProgramDataRules(), NoLocalAdmins));
    }

    [Fact]
    public void FileCreatedByDirectLocalAdminWithExplicitFullControlIsTrusted()
    {
        var rules = DefaultProgramDataRules();
        rules.Add(Allow(DirectLocalAdmin, FileSystemRights.FullControl));
        AssertTrusted(Evaluate(DirectLocalAdmin, rules));
    }

    // ---------------------------------------------------------------------
    // CFG-4: Check reads the real owner and DACL
    // ---------------------------------------------------------------------

    private string CreateFileWithKnownDacl()
    {
        var path = Path.Combine(_directory, "system.json");
        File.WriteAllText(path, "{}");
        var current = WindowsIdentity.GetCurrent().User!;
        var info = new FileInfo(path);
        var security = info.GetAccessControl();
        // Protect the DACL so the baseline does not depend on the checkout's inherited ACEs.
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            security.RemoveAccessRuleSpecific(rule);
        }
        security.AddAccessRule(new FileSystemAccessRule(current, FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Sid(LocalSystem), FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Sid(Administrators), FileSystemRights.FullControl, AccessControlType.Allow));
        info.SetAccessControl(security);
        return path;
    }

    private static void AddAllow(string path, string sid, FileSystemRights rights)
    {
        var info = new FileInfo(path);
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(Sid(sid), rights, AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    [Fact]
    public void CheckTrustsATempFileCreatedByTheCurrentUser()
    {
        var path = CreateFileWithKnownDacl();
        AssertTrusted(SystemConfigTrust.Check(path));
    }

    [Fact]
    public void CheckRefusesAFileWritableByUsers()
    {
        var path = CreateFileWithKnownDacl();
        AssertTrusted(SystemConfigTrust.Check(path));
        AddAllow(path, Users, FileSystemRights.Write);
        AssertUntrusted(SystemConfigTrust.Check(path));
    }

    [Fact]
    public void CheckRefusesAFileWithEveryoneFullControl()
    {
        var path = CreateFileWithKnownDacl();
        AssertTrusted(SystemConfigTrust.Check(path));
        AddAllow(path, Everyone, FileSystemRights.FullControl);
        AssertUntrusted(SystemConfigTrust.Check(path));
    }

    [Fact]
    public void CheckOnAMissingPathIsUntrustedAndDoesNotThrow()
    {
        var missing = Path.Combine(_directory, "missing", "system.json");
        SystemConfigTrustResult? result = null;
        var thrown = Record.Exception(() => result = SystemConfigTrust.Check(missing));
        Assert.Null(thrown);
        Assert.NotNull(result);
        AssertUntrusted(result);
        Assert.False(Directory.Exists(Path.GetDirectoryName(missing)));
    }

    // ---------------------------------------------------------------------
    // CFG-5: SystemConfigService.LoadSystemJson
    // ---------------------------------------------------------------------

    private const string Marker = "SYNTHETIC-MARKER-c0nf1g";

    private const string ValidJson = """
        {
          "allowUserDriveLetterOverride": false,
          "hideDotFiles": true,
          "connections": [
            {
              "id": "synthetic-connection-1",
              "displayName": "Synthetic SYNTHETIC-MARKER-c0nf1g",
              "host": "sftp.SYNTHETIC-MARKER-c0nf1g.invalid",
              "port": 2222,
              "username": "synthetic-user",
              "remotePath": "/synthetic"
            }
          ],
          "configUrl": "https://config.invalid/SYNTHETIC-MARKER-c0nf1g/system.json"
        }
        """;

    private string WriteConfig(string contents)
    {
        var path = Path.Combine(_directory, "system.json");
        File.WriteAllText(path, contents);
        return path;
    }

    private static void AssertDefaults(SystemConfig config)
    {
        var defaults = new SystemConfig();
        Assert.NotNull(config);
        Assert.Empty(config.Connections);
        Assert.Null(config.ConfigUrl);
        Assert.Equal(defaults.AllowUserDriveLetterOverride, config.AllowUserDriveLetterOverride);
        Assert.Equal(defaults.HideDotFiles, config.HideDotFiles);
    }

    [Fact]
    public void TrustedValidFileReturnsItsContents()
    {
        var path = WriteConfig(ValidJson);
        var checkedPaths = new List<string>();
        var output = new List<string>();
        SystemConfig config;
        using (LoggingService.Capture(output.Add))
        {
            config = SystemConfigService.LoadSystemJson(path, p =>
            {
                checkedPaths.Add(p);
                return new SystemConfigTrustResult(true, "synthetic-trusted");
            });
        }

        var connection = Assert.Single(config.Connections);
        Assert.Equal("synthetic-connection-1", connection.Id);
        Assert.Equal("sftp.SYNTHETIC-MARKER-c0nf1g.invalid", connection.Host);
        Assert.Equal(2222, connection.Port);
        Assert.Equal("synthetic-user", connection.Username);
        Assert.Equal("/synthetic", connection.RemotePath);
        Assert.Equal("https://config.invalid/SYNTHETIC-MARKER-c0nf1g/system.json", config.ConfigUrl);
        Assert.False(config.AllowUserDriveLetterOverride);
        Assert.True(config.HideDotFiles);
        Assert.Contains(path, checkedPaths);
        Assert.DoesNotContain(output, line => line.Contains("SystemConfigUntrusted", StringComparison.Ordinal));
    }

    [Fact]
    public void UntrustedFileReturnsDefaultsAndLogsReasonWithoutContents()
    {
        const string reason = "synthetic-untrusted-reason";
        var path = WriteConfig(ValidJson);
        var checkedPaths = new List<string>();
        var output = new List<string>();
        SystemConfig config;
        using (LoggingService.Capture(output.Add))
        {
            config = SystemConfigService.LoadSystemJson(path, p =>
            {
                checkedPaths.Add(p);
                return new SystemConfigTrustResult(false, reason);
            });
        }

        AssertDefaults(config);
        Assert.Contains(path, checkedPaths);
        var warning = Assert.Single(output.Where(line => line.Contains("SystemConfigUntrusted", StringComparison.Ordinal)).Take(1));
        Assert.Contains(reason, warning, StringComparison.Ordinal);
        Assert.Contains("[WARN]", warning, StringComparison.Ordinal);
        Assert.DoesNotContain(output, line => line.Contains(Marker, StringComparison.Ordinal));
        // The file is left untouched.
        Assert.Equal(ValidJson, File.ReadAllText(path));
    }

    [Fact]
    public void UntrustedInvalidFileReturnsDefaultsAndLogsTheTrustRefusal()
    {
        // An untrusted file is not deserialized, so invalid contents cannot surface
        // in a parse error and the trust warning is still the reported cause.
        var path = WriteConfig("{ \"connections\": [ SYNTHETIC-MARKER-c0nf1g ");
        var output = new List<string>();
        SystemConfig config;
        using (LoggingService.Capture(output.Add))
        {
            config = SystemConfigService.LoadSystemJson(path, _ => new SystemConfigTrustResult(false, "synthetic-untrusted-reason"));
        }

        AssertDefaults(config);
        Assert.Contains(output, line => line.Contains("SystemConfigUntrusted", StringComparison.Ordinal));
        Assert.DoesNotContain(output, line => line.Contains(Marker, StringComparison.Ordinal));
    }

    [Fact]
    public void MissingFileReturnsDefaultsWithoutAWarning()
    {
        var path = Path.Combine(_directory, "absent", "system.json");
        var output = new List<string>();
        SystemConfig config;
        using (LoggingService.Capture(output.Add))
        {
            // Check() reports a missing path as untrusted; a missing file must still
            // be silent, so the fake mirrors that.
            config = SystemConfigService.LoadSystemJson(path, _ => new SystemConfigTrustResult(false, "synthetic-missing"));
        }

        AssertDefaults(config);
        Assert.DoesNotContain(output, line => line.Contains("[WARN]", StringComparison.Ordinal));
        Assert.DoesNotContain(output, line => line.Contains("SystemConfigUntrusted", StringComparison.Ordinal));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void TrustedInvalidFileReturnsDefaults()
    {
        var path = WriteConfig("{ this is not valid json SYNTHETIC-MARKER-c0nf1g");
        SystemConfig config;
        var output = new List<string>();
        using (LoggingService.Capture(output.Add))
        {
            config = SystemConfigService.LoadSystemJson(path, _ => new SystemConfigTrustResult(true, "synthetic-trusted"));
        }

        AssertDefaults(config);
        Assert.DoesNotContain(output, line => line.Contains("SystemConfigUntrusted", StringComparison.Ordinal));
    }

    public void Dispose()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "config-trust-fixtures")) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(_directory).StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Refusing cleanup outside disposable test directory.");
        }
        Directory.Delete(_directory, recursive: true);
    }
}
