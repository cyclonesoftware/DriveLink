using System.IO;
using System.Net.NetworkInformation;
using DriveLink.Models;
using Microsoft.Win32;

namespace DriveLink.Services;

/// <summary>
/// IT-managed configuration. All managed connections and settings arrive as one signed
/// document whose key an administrator pinned in HKLM (see
/// docs/specs/signed-managed-configuration.md and deploy/README.md):
///
///   HKLM\SOFTWARE\Policies\DriveLink  (Group Policy, wins)  and
///   HKLM\SOFTWARE\DriveLink           (installer properties)
///     ConfigUrl             https:// or file:// address of the signed document;
///                           default %ProgramData%\DriveLink\system.json
///     ConfigSigningKeys     one or two base64 P-256 public keys
///   HKLM\SOFTWARE\Policies\DriveLink only
///     ConfigRefreshMinutes, AllowUserDriveLetterOverride, HideDotFiles
///
/// Precedence: Group Policy values, then the verified signed document, then defaults.
/// No credentials are ever accepted from managed configuration.
/// </summary>
public sealed class SystemConfigService : IDisposable
{
    private static readonly string DefaultSystemJsonPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        Branding.DataFolderName, "system.json");

    private static readonly string CachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Branding.DataFolderName, "managed-config.json");

    private ManagedConfigManager? _manager;
    private bool _watchingSystemEvents;

    /// <summary>The managed configuration in effect.</summary>
    public SystemConfig Config => _manager?.Current ?? new SystemConfig();

    /// <summary>True when an administrator configured a signing key or a source.</summary>
    public bool IsManaged { get; private set; }

    /// <summary>Raised after a newly accepted document, on the thread that checked.</summary>
    internal event EventHandler<ManagedConfigAppliedEventArgs>? Applied;

    /// <summary>The startup check, or a completed task when none has started.</summary>
    internal Task PendingCheck => _manager?.PendingCheck ?? Task.CompletedTask;

    /// <summary>Reads the administrator's settings and the verified cached document. No network access.</summary>
    public void Load()
    {
        var bootstrap = ManagedConfigBootstrapReader.Read(new WindowsManagedConfigRegistry(), DefaultSystemJsonPath);
        IsManaged = bootstrap.IsConfigured;

        if (IsManaged)
        {
            foreach (var warning in bootstrap.Warnings)
            {
                LoggingService.Warn("ManagedConfigBootstrapWarning", warning);
            }

            if (bootstrap.TrustedKeys.Count == 0)
            {
                LoggingService.Warn("ManagedConfigBootstrapWarning",
                    "A managed configuration source is set but no signing key is configured; no managed configuration will be applied.");
            }
        }

        _manager?.Dispose();
        _manager = new ManagedConfigManager(
            bootstrap, CreateSource, new ManagedConfigCache(CachePath), TimeProvider.System, Random.Shared.NextDouble);
        _manager.Applied += (sender, e) => Applied?.Invoke(this, e);
        _manager.LoadCached();
    }

    /// <summary>Starts the first check and the periodic refresh, and watches for resume and network return.</summary>
    public void StartRefresh()
    {
        if (_manager is null || !IsManaged)
        {
            return;
        }

        _manager.Start();
        if (!_watchingSystemEvents)
        {
            _watchingSystemEvents = true;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        }
    }

    public void Dispose()
    {
        if (_watchingSystemEvents)
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            _watchingSystemEvents = false;
        }

        _manager?.Dispose();
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            _manager?.NotifyResumed();
        }
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable)
        {
            _manager?.NotifyNetworkAvailable();
        }
    }

    private static IManagedConfigSource CreateSource(Uri source) =>
        source.Scheme == Uri.UriSchemeHttps
            ? HttpsManagedConfigSource.Create(source)
            : new FileManagedConfigSource(source.LocalPath);
}
