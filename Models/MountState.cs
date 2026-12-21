namespace DriveLink.Models;

public class MountState
{
    public string ProfileId   { get; init; } = string.Empty;
    public char   DriveLetter { get; init; }
    public bool   IsMounted   { get; set; }

    /// <summary>
    /// True when the underlying SSH session dropped (network loss, VPN disconnect,
    /// server reboot) while the drive was mounted. The WinFsp host and drive letter
    /// are kept reserved and the connection is retried automatically with growing
    /// waits; Reconnect retries at once. File operations fail quickly until the
    /// connection is back. Mutually exclusive with <see cref="IsMounted"/>.
    /// </summary>
    public bool   IsConnectionLost { get; set; }

    public string? ErrorMessage { get; set; }
}
