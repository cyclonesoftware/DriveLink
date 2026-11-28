namespace DriveLink.Services;

/// <summary>Existing SHA256 identity comparison shared by mount and diagnostics.</summary>
public static class HostKeyPolicy
{
    public static HostKeyDecision Evaluate(string? trusted, string? presented)
    {
        var canonicalTrusted = NormalizeFingerprint(trusted);
        var canonicalPresented = NormalizeFingerprint(presented);
        var firstUse = string.IsNullOrWhiteSpace(canonicalTrusted);
        return new HostKeyDecision(
            firstUse || string.Equals(canonicalTrusted, canonicalPresented, StringComparison.Ordinal),
            firstUse, canonicalTrusted, canonicalPresented);
    }

    public static string? NormalizeFingerprint(string? fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            return null;
        }

        var value = fingerprint.Trim();
        if (value.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase))
        {
            value = value["SHA256:".Length..];
        }

        return "SHA256:" + value.Trim().TrimEnd('=');
    }
}

public sealed record HostKeyDecision(bool CanTrust, bool IsFirstUse,
    string? TrustedFingerprint, string? PresentedFingerprint);
