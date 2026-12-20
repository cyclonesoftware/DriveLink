using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace DriveLink.Services;

/// <summary>Whether a managed configuration file may be trusted, and why.</summary>
public sealed record SystemConfigTrustResult(bool IsTrusted, string Reason);

/// <summary>
/// Decides whether <c>%ProgramData%\DriveLink\system.json</c> can be trusted as
/// IT-managed configuration. Standard users can create files and folders under
/// ProgramData, so a file planted or editable by another non-admin user must not be
/// loaded as system configuration for everyone on the machine.
///
/// A file is trusted when (1) its owner is SYSTEM, Administrators, TrustedInstaller,
/// a direct member of the local Administrators group, or the current user (a user
/// tampering with their own view gains nothing), and (2) no Allow rule that applies to
/// the file grants a write-type right to anyone else. Deny and inherit-only rules are
/// ignored; read rights are always fine.
/// </summary>
public static class SystemConfigTrust
{
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier TrustedInstaller =
        new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
    private static readonly SecurityIdentifier OwnerRights = new("S-1-3-4");

    private const FileSystemRights WriteRights =
        FileSystemRights.WriteData | FileSystemRights.AppendData |
        FileSystemRights.WriteExtendedAttributes | FileSystemRights.Delete |
        FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    /// <summary>Pure trust decision; see the class summary for the rules.</summary>
    public static SystemConfigTrustResult Evaluate(
        SecurityIdentifier? owner,
        IEnumerable<FileSystemAccessRule> rules,
        SecurityIdentifier currentUser,
        IReadOnlySet<SecurityIdentifier> localAdministrators)
    {
        if (owner is null)
        {
            return new SystemConfigTrustResult(false, "The file has no readable owner.");
        }

        bool IsAdmin(SecurityIdentifier sid) =>
            sid == LocalSystem || sid == Administrators || sid == TrustedInstaller ||
            localAdministrators.Contains(sid);

        if (!IsAdmin(owner) && owner != currentUser)
        {
            return new SystemConfigTrustResult(false,
                $"The file is owned by {owner.Value}, which is not an administrator.");
        }

        foreach (var rule in rules)
        {
            if (rule.AccessControlType != AccessControlType.Allow ||
                (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0 ||
                (rule.FileSystemRights & WriteRights) == 0)
            {
                continue;
            }

            if (rule.IdentityReference is not SecurityIdentifier sid)
            {
                try
                {
                    sid = (SecurityIdentifier)rule.IdentityReference.Translate(typeof(SecurityIdentifier));
                }
                catch
                {
                    return new SystemConfigTrustResult(false,
                        $"The file grants write access to an unresolvable account '{rule.IdentityReference.Value}'.");
                }
            }

            if (IsAdmin(sid) || sid == owner || sid == currentUser || sid == OwnerRights)
            {
                continue;
            }

            return new SystemConfigTrustResult(false,
                $"The file grants write access to {sid.Value}, which is not an administrator.");
        }

        return new SystemConfigTrustResult(true, "The file is owned and writable only by administrators.");
    }

    /// <summary>Reads the file's owner and access rules and evaluates them. Any failure is untrusted.</summary>
    public static SystemConfigTrustResult Check(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return new SystemConfigTrustResult(false, "The file does not exist.");
            }

            var security = new FileInfo(path).GetAccessControl(
                AccessControlSections.Owner | AccessControlSections.Access);
            var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>();
            var currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser is null)
            {
                return new SystemConfigTrustResult(false, "The current user could not be identified.");
            }

            return Evaluate(owner, rules, currentUser, ReadLocalAdministrators());
        }
        catch (Exception ex)
        {
            return new SystemConfigTrustResult(false,
                $"The file's permissions could not be read ({ex.GetType().Name}).");
        }
    }

    /// <summary>Direct members of the local Administrators group; empty when they cannot be read.</summary>
    private static IReadOnlySet<SecurityIdentifier> ReadLocalAdministrators()
    {
        var members = new HashSet<SecurityIdentifier>();
        string groupName;
        try
        {
            var account = (NTAccount)Administrators.Translate(typeof(NTAccount));
            groupName = account.Value[(account.Value.IndexOf('\\') + 1)..];
        }
        catch
        {
            return members;
        }

        IntPtr buffer = IntPtr.Zero;
        try
        {
            IntPtr resume = IntPtr.Zero;
            int status = NetLocalGroupGetMembers(null, groupName, 0, out buffer, -1,
                out int read, out _, ref resume);
            if (status != 0 || buffer == IntPtr.Zero)
            {
                return members;
            }

            int size = Marshal.SizeOf<LocalGroupMembersInfo0>();
            for (int i = 0; i < read; i++)
            {
                var info = Marshal.PtrToStructure<LocalGroupMembersInfo0>(buffer + (i * size));
                if (info.Sid != IntPtr.Zero)
                {
                    members.Add(new SecurityIdentifier(info.Sid));
                }
            }
        }
        catch
        {
            // Fall back to well-known administrator principals only.
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                _ = NetApiBufferFree(buffer);
            }
        }

        return members;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LocalGroupMembersInfo0
    {
        public IntPtr Sid;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupGetMembers(string? serverName, string localGroupName,
        int level, out IntPtr bufPtr, int prefMaxLen, out int entriesRead, out int totalEntries,
        ref IntPtr resumeHandle);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);
}
