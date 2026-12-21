using System.IO;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace DriveLink.Services;

/// <summary>Reads the administrator's bootstrap values from HKLM.</summary>
internal interface IManagedConfigRegistry
{
    /// <summary>Value under HKLM\SOFTWARE\Policies\DriveLink, or null when absent.</summary>
    object? GetPolicyValue(string name);

    /// <summary>Value under HKLM\SOFTWARE\DriveLink, or null when absent.</summary>
    object? GetPreferenceValue(string name);
}

/// <summary>
/// Where managed configuration comes from and which keys may sign it. Only administrators
/// can write the registry locations these values come from, so they are the trust anchor.
/// </summary>
internal sealed record ManagedConfigBootstrap(
    Uri Source,
    bool SourceIsExplicit,
    IReadOnlyList<byte[]> TrustedKeys,
    int? PolicyRefreshMinutes,
    bool? PolicyAllowUserDriveLetterOverride,
    bool? PolicyHideDotFiles,
    IReadOnlyList<string> Warnings)
{
    /// <summary>
    /// False when no key and no explicit source are configured: DriveLink then does no
    /// managed-configuration work and logs nothing about it.
    /// </summary>
    internal bool IsConfigured => TrustedKeys.Count > 0 || SourceIsExplicit;
}

internal static class ManagedConfigBootstrapReader
{
    internal const string ConfigUrlName = "ConfigUrl";
    internal const string SigningKeysName = "ConfigSigningKeys";
    internal const string RefreshMinutesName = "ConfigRefreshMinutes";
    internal const int MaxTrustedKeys = 2;

    private static readonly char[] KeySeparators = [' ', '\t', '\r', '\n', ',', ';'];

    internal static ManagedConfigBootstrap Read(
        IManagedConfigRegistry registry, string defaultSystemJsonPath)
    {
        var warnings = new List<string>();

        var source = ReadSource(registry.GetPolicyValue(ConfigUrlName), "policy", warnings)
            ?? ReadSource(registry.GetPreferenceValue(ConfigUrlName), "preference", warnings);
        var explicitSource = source is not null;
        source ??= new Uri(Path.GetFullPath(defaultSystemJsonPath));

        var policyKeys = registry.GetPolicyValue(SigningKeysName);
        var keys = ReadKeys(policyKeys ?? registry.GetPreferenceValue(SigningKeysName), warnings);

        int? refreshMinutes = null;
        if (registry.GetPolicyValue(RefreshMinutesName) is int minutes)
        {
            refreshMinutes = Math.Clamp(minutes, SignedConfig.MinRefreshMinutes, SignedConfig.MaxRefreshMinutes);
        }

        return new ManagedConfigBootstrap(
            source,
            explicitSource,
            keys,
            refreshMinutes,
            ReadFlag(registry.GetPolicyValue("AllowUserDriveLetterOverride")),
            ReadFlag(registry.GetPolicyValue("HideDotFiles")),
            warnings);
    }

    private static Uri? ReadSource(object? value, string location, List<string> warnings)
    {
        if (value is not string text || string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeFile))
        {
            return uri;
        }

        warnings.Add($"Ignoring the {location} {ConfigUrlName} because it is not an https:// or file:// address.");
        return null;
    }

    private static List<byte[]> ReadKeys(object? value, List<string> warnings)
    {
        IEnumerable<string> entries = value switch
        {
            string[] many => many.SelectMany(SplitKeys),
            string one => SplitKeys(one),
            _ => [],
        };

        var keys = new List<byte[]>();
        var position = 0;
        foreach (var entry in entries)
        {
            position++;
            byte[] spki;
            try
            {
                spki = Convert.FromBase64String(entry);
                using var ecdsa = ECDsa.Create();
                ecdsa.ImportSubjectPublicKeyInfo(spki, out var read);
                if (read != spki.Length || ecdsa.KeySize != 256)
                {
                    throw new CryptographicException();
                }
            }
            catch (Exception ex) when (ex is FormatException or CryptographicException)
            {
                warnings.Add($"Ignoring signing key entry {position} because it is not a base64 P-256 public key.");
                continue;
            }

            if (keys.Count == MaxTrustedKeys)
            {
                warnings.Add($"Only the first {MaxTrustedKeys} signing keys are used.");
                break;
            }

            keys.Add(spki);
        }

        return keys;
    }

    private static IEnumerable<string> SplitKeys(string text) =>
        text.Split(KeySeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool? ReadFlag(object? value) => value is int number ? number != 0 : null;
}

/// <summary>Reads bootstrap values from the real HKLM registry.</summary>
internal sealed class WindowsManagedConfigRegistry : IManagedConfigRegistry
{
    public object? GetPolicyValue(string name) => Read(Branding.RegistryPolicies, name);

    public object? GetPreferenceValue(string name) => Read(Branding.RegistryPrefs, name);

    private static object? Read(string keyPath, string name)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(keyPath);
            return key?.GetValue(name);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}
