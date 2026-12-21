namespace DriveLink.Models;

public class SystemConfig
{
    // Branding (AppName, AppIcon, AboutText, SupportUrl) is managed via the
    // Windows registry at HKLM\SOFTWARE\DriveLink — see BrandingService.
    public bool AllowUserDriveLetterOverride { get; set; } = true;
    public bool HideDotFiles { get; set; } = false;
    public List<ConnectionProfile> Connections { get; set; } = new();

    /// <summary>
    /// Ignored and always null after loading. Only the administrator's registry setting
    /// (Group Policy or installer) chooses where managed configuration comes from; a
    /// signed document cannot redirect it (SIG-6).
    /// </summary>
    public string? ConfigUrl { get; set; }
}
