using System.Security.Cryptography;
using System.Text.Json;
using DriveLink.Models;

namespace DriveLink.Services;

/// <summary>
/// Result of verifying a signed managed-configuration document. <see cref="Reason"/> names
/// a failure, or for a valid document lists connections whose secret fields were cleared.
/// It never contains document content.
/// </summary>
internal sealed record SignedConfigResult(
    bool IsValid, SystemConfig? Config, long Serial, DateTimeOffset? ExpiresUtc,
    int? RefreshMinutes, string Reason);

/// <summary>
/// Verifies the signed envelope that carries IT-managed configuration
/// (docs/specs/signed-managed-configuration.md, SIG-1 to SIG-8). Trust comes only from an
/// ECDSA P-256 signature by a key the administrator pinned, never from where the document
/// was stored.
/// </summary>
internal static class SignedConfig
{
    internal const string Format = "drivelink-config/1";
    internal const int MaxEnvelopeBytes = 1024 * 1024;
    internal const int MinRefreshMinutes = 5;
    internal const int MaxRefreshMinutes = 1440;
    internal static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

    internal static readonly JsonSerializerOptions PayloadJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    internal static SignedConfigResult Verify(
        ReadOnlySpan<byte> envelope,
        IReadOnlyList<byte[]> trustedKeys,
        long? minimumSerial,
        DateTimeOffset now)
    {
        return VerifyCore(envelope, trustedKeys, minimumSerial, now, checkExpiry: true);
    }

    /// <summary>Lower-case hex of the first 8 bytes of SHA-256 over the key's DER SubjectPublicKeyInfo.</summary>
    internal static string ComputeKeyId(byte[] subjectPublicKeyInfo)
    {
        var hash = SHA256.HashData(subjectPublicKeyInfo);
        return Convert.ToHexStringLower(hash, 0, 8);
    }

    /// <summary>
    /// Shared verification. <paramref name="checkExpiry"/> is false only when the caller
    /// needs the authentic serial and expiry of an expired cached document (CACHE-5).
    /// </summary>
    internal static SignedConfigResult VerifyCore(
        ReadOnlySpan<byte> envelope,
        IReadOnlyList<byte[]> trustedKeys,
        long? minimumSerial,
        DateTimeOffset now,
        bool checkExpiry)
    {
        if (trustedKeys.Count == 0)
        {
            return Invalid("no signing key configured");
        }

        if (envelope.Length > MaxEnvelopeBytes)
        {
            return Invalid("document is larger than 1 MiB");
        }

        string keyId;
        byte[] payload;
        byte[] signature;
        try
        {
            using var doc = JsonDocument.Parse(StripBom(envelope).ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Invalid("document is not a JSON object");
            }

            if (!root.TryGetProperty("format", out var format))
            {
                return Invalid("document is not signed; sign it with scripts/sign-config.ps1 " +
                    "as described in the deployment guide");
            }

            if (format.ValueKind != JsonValueKind.String || format.GetString() != Format)
            {
                return Invalid("unsupported document format");
            }

            if (!TryGetString(root, "keyId", out keyId) ||
                !TryGetString(root, "payload", out var payloadText) ||
                !TryGetString(root, "signature", out var signatureText))
            {
                return Invalid("signed envelope is missing keyId, payload or signature");
            }

            payload = Convert.FromBase64String(payloadText);
            signature = Convert.FromBase64String(signatureText);
        }
        catch (JsonException)
        {
            return Invalid("document is not valid JSON");
        }
        catch (FormatException)
        {
            return Invalid("signed envelope has invalid base64");
        }

        var key = FindKey(trustedKeys, keyId);
        if (key is null)
        {
            return Invalid("document is signed by a key that is not trusted");
        }

        bool verified;
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(key, out _);
            verified = ecdsa.VerifyData(payload, signature, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            verified = false;
        }

        if (!verified)
        {
            return Invalid("signature does not verify");
        }

        return ReadPayload(payload, minimumSerial, now, checkExpiry);
    }

    private static SignedConfigResult ReadPayload(
        byte[] payload, long? minimumSerial, DateTimeOffset now, bool checkExpiry)
    {
        long serial;
        DateTimeOffset? expiresUtc = null;
        int? refreshMinutes = null;
        SystemConfig? config;
        try
        {
            using (var doc = JsonDocument.Parse(payload))
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return Invalid("payload is not a JSON object");
                }

                if (!TryGetProperty(root, "serial", out var serialElement) ||
                    serialElement.ValueKind != JsonValueKind.Number ||
                    !serialElement.TryGetInt64(out serial))
                {
                    return Invalid("payload has no serial");
                }

                if (TryGetProperty(root, "expiresUtc", out var expiresElement) &&
                    expiresElement.ValueKind != JsonValueKind.Null)
                {
                    if (expiresElement.ValueKind != JsonValueKind.String ||
                        !DateTimeOffset.TryParse(expiresElement.GetString(),
                            System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
                    {
                        return Invalid("payload expiresUtc is not a valid time");
                    }

                    expiresUtc = parsed;
                }

                if (TryGetProperty(root, "refreshMinutes", out var refreshElement) &&
                    refreshElement.ValueKind == JsonValueKind.Number &&
                    refreshElement.TryGetInt32(out var minutes) &&
                    minutes >= MinRefreshMinutes && minutes <= MaxRefreshMinutes)
                {
                    refreshMinutes = minutes;
                }
            }

            config = JsonSerializer.Deserialize<SystemConfig>(payload, PayloadJsonOptions);
        }
        catch (JsonException)
        {
            return Invalid("payload is not valid JSON");
        }

        if (config is null)
        {
            return Invalid("payload is not valid JSON");
        }

        if (minimumSerial is { } min && serial < min)
        {
            return Invalid($"serial {serial} is older than the last accepted serial {min}", serial);
        }

        if (checkExpiry && expiresUtc is { } expires && expires < now - ClockSkew)
        {
            return Invalid("expired", serial);
        }

        // SIG-6: only the administrator's registry setting chooses the source.
        config.ConfigUrl = null;
        config.Connections ??= [];
        config.Connections.RemoveAll(c => c is null);

        // SIG-5: secrets never come from managed configuration.
        var cleared = new List<string>();
        foreach (var connection in config.Connections)
        {
            if (connection.PasswordEncrypted is not null ||
                connection.PrivateKeyPassphraseEncrypted is not null)
            {
                connection.PasswordEncrypted = null;
                connection.PrivateKeyPassphraseEncrypted = null;
                cleared.Add(connection.Id);
            }
        }

        var reason = cleared.Count == 0
            ? string.Empty
            : "secret fields were removed from connections: " + string.Join(", ", cleared);

        return new SignedConfigResult(true, config, serial, expiresUtc, refreshMinutes, reason);
    }

    private static byte[]? FindKey(IReadOnlyList<byte[]> trustedKeys, string keyId)
    {
        foreach (var key in trustedKeys)
        {
            if (key is { Length: > 0 } &&
                string.Equals(ComputeKeyId(key), keyId, StringComparison.OrdinalIgnoreCase))
            {
                return key;
            }
        }

        return null;
    }

    private static bool TryGetString(JsonElement root, string name, out string value)
    {
        if (root.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String)
        {
            value = element.GetString() ?? string.Empty;
            return true;
        }

        value = string.Empty;
        return false;
    }

    // Payload properties are read case-insensitively, like the rest of the payload.
    private static bool TryGetProperty(JsonElement root, string name, out JsonElement value)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static ReadOnlySpan<byte> StripBom(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> bom = [0xEF, 0xBB, 0xBF];
        return bytes.StartsWith(bom) ? bytes[3..] : bytes;
    }

    private static SignedConfigResult Invalid(string reason, long serial = 0) =>
        new(false, null, serial, null, null, reason);
}
