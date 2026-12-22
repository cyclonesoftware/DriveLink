using System.Collections.Concurrent;
using System.IO;
using Fsp;
using Renci.SshNet.Common;
using DriveLink.Helpers;
using DriveLink.Models;

namespace DriveLink.Services;

public class MountService
{
    private readonly ConfigMergeService _config;
    private readonly ConcurrentDictionary<string, ActiveMount> _mounts = new();

    public event EventHandler<MountStateChangedEventArgs>? MountStateChanged;

    /// <summary>
    /// Raised on a WinFsp thread when a file's queued writes could not be completed
    /// after it was closed, so the copy on the server may be incomplete.
    /// </summary>
    public event EventHandler<DeferredWriteFailedEventArgs>? DeferredWriteFailed;

    public MountService(ConfigMergeService config) => _config = config;

    public bool IsMounted(string profileId) =>
        _mounts.TryGetValue(profileId, out var m) && m.State.IsMounted;

    public MountState? GetState(string profileId) =>
        _mounts.TryGetValue(profileId, out var m) ? m.State : null;

    public async Task MountAsync(ConnectionProfile profile)
    {
        if (IsMounted(profile.Id)) return;

        var driveLetter = ResolveDriveLetter(profile);
        var state       = new MountState { ProfileId = profile.Id, DriveLetter = driveLetter };
        LoggingService.Info("MountStarted", $"Mounting as {driveLetter}:.", profile);

        try
        {
            await Task.Run(() =>
            {
                bool systemHide = _config.SystemConfig.HideDotFiles;
                bool defaultHide = systemHide ? true : _config.HideDotFiles;
                var hideDotFiles = profile.HideDotFilesOverride ?? defaultHide;
                var cacheTimeout = Math.Clamp(profile.CacheDurationSeconds, 0, 300) * 1000;
                var fs   = new SftpFileSystem(profile, hideDotFiles);
                fs.ConnectionStateChanged += connectionState => OnConnectionStateChanged(profile.Id, fs, connectionState);
                fs.DeferredWriteFailed += (remotePath, _) =>
                    DeferredWriteFailed?.Invoke(this, new DeferredWriteFailedEventArgs(
                        profile.DisplayName, driveLetter, Path.GetFileName(remotePath)));
                var host = new FileSystemHost(fs)
                {
                    FileSystemName  = Branding.FileSystemName,

                    // ── Kernel-level cache timeouts ─────────────────────────────
                    // These tell the WinFsp KERNEL DRIVER to cache results so that
                    // repeated Explorer probes never reach our usermode code at all.
                    // This is equivalent to SSHFS-Win's -okernel_cache flag.
                    //
                    // Without ALL of these set, WinFsp calls back into our code for
                    // every GetSecurityByName, ReadDirectoryEntry, and GetVolumeInfo
                    // — even if the data hasn't changed — causing hundreds of
                    // unnecessary SSH round-trips per folder browse.

                    FileInfoTimeout   = (uint)cacheTimeout,  // file attribute cache (GetFileInfo)
                    DirInfoTimeout    = (uint)cacheTimeout,  // directory listing cache (ReadDirectoryEntry)
                    SecurityTimeout   = (uint)cacheTimeout,  // security descriptor cache (GetSecurityByName)
                    VolumeInfoTimeout = (uint)Math.Max(cacheTimeout, 30_000),  // volume info cache (GetVolumeInfo)

                    SectorSize               = 4096,
                    SectorsPerAllocationUnit = 1,
                };

                try
                {
                    fs.Connect();
                }
                catch (SshAuthenticationException ex)
                {
                    throw new InvalidOperationException(
                        $"Authentication failed for '{profile.Username}@{profile.Host}'.\n\n" +
                        $"SSH server replied: {ex.Message}\n\n" +
                        "Check that the username and password (or private key) stored in the " +
                        "connection settings are correct, then try again.", ex);
                }
                catch (SshConnectionException ex)
                {
                    throw new InvalidOperationException(
                        $"Could not reach '{profile.Host}:{profile.Port}'.\n\n" +
                        $"SSH server replied: {ex.Message}\n\n" +
                        "Verify the host address and port are correct and that the server is reachable.",
                        ex);
                }

                // Use MountEx with explicit thread count and Synchronized=false.
                // - ThreadCount=0: let WinFsp use the number of CPU cores
                // - Synchronized=false: allow concurrent filesystem operations
                //   (our code is thread-safe via per-handle locks and ConcurrentDictionary caches)
                // Without this, WinFsp may serialize ALL operations through a single
                // dispatcher thread — the #1 reason for sluggish browsing vs SSHFS-Win.
                int result = host.MountEx($"{driveLetter}:",
                    ThreadCount: 0, SecurityDescriptor: null, Synchronized: false, DebugLog: 0);
                if (result != 0)
                {
                    fs.Disconnect();
                    LoggingService.Error("WinFspMountFailed", $"WinFsp mount failed: 0x{result:X8}.", profile: profile);
                    throw new InvalidOperationException($"WinFsp mount failed: 0x{result:X8}");
                }

                state.IsMounted = true;
                _mounts[profile.Id] = new ActiveMount(fs, host, state);

                // A drop between Connect and here raised its event before the mount was
                // registered, so read the current state once.
                if (fs.ConnectionState == SftpConnectionState.Reconnecting)
                {
                    state.IsMounted = false;
                    state.IsConnectionLost = true;
                }
            });

            _config.SaveHostKeyFingerprint(profile, profile.HostKeyFingerprint);
            LoggingService.Info("MountSucceeded", $"Mounted as {driveLetter}:.", profile);
            RaiseStateChanged(state);
        }
        catch (TypeInitializationException ex) when (ex.TypeName == "Fsp.Interop.Api")
        {
            var friendly = new InvalidOperationException(
                "WinFsp is not installed or could not be loaded.\n\n" +
                "DriveLink requires WinFsp to mount drives. " +
                "Download and install WinFsp from winfsp.dev, then try again.", ex);
            state.ErrorMessage = friendly.Message;
            LoggingService.Error("WinFspNotInstalled", "WinFsp is not installed or could not be loaded.", ex, profile);
            RaiseStateChanged(state);
            throw friendly;
        }
        catch (Exception ex)
        {
            state.ErrorMessage = ex.Message;
            LoggingService.Error("MountFailed", "Mount failed.", ex, profile);
            RaiseStateChanged(state);
            throw;
        }
    }

    public async Task UnmountAsync(string profileId)
    {
        if (!_mounts.TryRemove(profileId, out var mount)) return;
        LoggingService.Info("UnmountStarted", $"Unmounting {mount.State.DriveLetter}:.");

        await Task.Run(() =>
        {
            mount.Host.Unmount();
            mount.Host.Dispose();
            mount.Fs.Disconnect();
        }).ConfigureAwait(false);   // avoid deadlock when called via .GetAwaiter().GetResult()

        mount.State.IsMounted = false;
        mount.State.IsConnectionLost = false;
        LoggingService.Info("UnmountSucceeded", $"Unmounted {mount.State.DriveLetter}:.");
        RaiseStateChanged(mount.State);
    }

    /// <summary>
    /// The Reconnect action for a drive that is still mounted: retries the shared
    /// connections at once instead of waiting for the next automatic retry (ADR 0002).
    /// Returns false when the profile has no active mount, so the caller can mount it
    /// afresh. Throws <see cref="InvalidOperationException"/> with a message for the
    /// person when the attempt fails, including a refused host key.
    /// </summary>
    public async Task<bool> RetryConnectionNowAsync(string profileId)
    {
        if (!_mounts.TryGetValue(profileId, out var mount))
        {
            return false;
        }

        LoggingService.Info("ReconnectRequested", $"Retrying the connection for {mount.State.DriveLetter}: now.");
        await Task.Run(mount.Fs.RetryConnectionNow).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Invoked when a mount's shared SSH connections are lost or restored. While lost,
    /// the mount shows as "connection lost" (reconnecting) and keeps its WinFsp host and
    /// drive letter; the connections are retried automatically with growing waits and
    /// the drive returns to mounted by itself — see <see cref="MountState.IsConnectionLost"/>.
    /// </summary>
    private void OnConnectionStateChanged(string profileId, SftpFileSystem fs, SftpConnectionState connectionState)
    {
        if (connectionState is not (SftpConnectionState.Reconnecting or SftpConnectionState.Connected))
        {
            return;
        }

        // Ignore a late event from a session that has already been replaced
        // (e.g. after the user reconnected) or torn down.
        if (!_mounts.TryGetValue(profileId, out var mount) || !ReferenceEquals(mount.Fs, fs))
        {
            return;
        }

        var lost = connectionState == SftpConnectionState.Reconnecting;
        if (mount.State.IsConnectionLost == lost)
        {
            return;
        }

        mount.State.IsMounted = !lost;
        mount.State.IsConnectionLost = lost;
        if (lost)
        {
            LoggingService.Warn("ConnectionLost",
                $"Connection lost on {mount.State.DriveLetter}:; reconnecting automatically.");
        }
        else
        {
            LoggingService.Info("ConnectionRestored", $"Connection restored on {mount.State.DriveLetter}:.");
        }

        RaiseStateChanged(mount.State);
    }

    public void UnmountAll()
    {
        foreach (var id in _mounts.Keys.ToList())
            UnmountAsync(id).GetAwaiter().GetResult();
    }

    public async Task AutoConnectAsync()
    {
        foreach (var profile in _config.MergedConnections
                     .Where(p => p.AutoConnect)
                     .ToList())
        {
            if (profile.RequiresSecretPrompt)
            {
                LoggingService.Info("AutoConnectSkipped",
                    "Auto-connect skipped because this connection asks for a secret at connect time.",
                    profile);
                continue;
            }

            try { await MountAsync(profile); }
            catch (Exception ex)
            {
                LoggingService.Error("AutoConnectFailed", "Auto-connect failed.", ex, profile);
            }
        }
    }

    private char ResolveDriveLetter(ConnectionProfile profile)
    {
        if (profile.PreferredDriveLetter.HasValue)
        {
            var inUse = DriveInfo.GetDrives().Select(d => char.ToUpper(d.Name[0])).ToHashSet();
            if (!inUse.Contains(char.ToUpper(profile.PreferredDriveLetter.Value)))
                return char.ToUpper(profile.PreferredDriveLetter.Value);
        }
        var reserved = _mounts.Values.Select(m => m.State.DriveLetter);
        var next = DriveLetterHelper.GetNextAvailable(reserved);
        if (!next.HasValue)
            throw new InvalidOperationException(
                "No drive letters are available. Disconnect another mapped drive, then try again.");
        return next.Value;
    }

    private void RaiseStateChanged(MountState state) =>
        MountStateChanged?.Invoke(this, new MountStateChangedEventArgs(state));

    private sealed record ActiveMount(SftpFileSystem Fs, FileSystemHost Host, MountState State);
}

public class DeferredWriteFailedEventArgs : EventArgs
{
    public string ConnectionName { get; }
    public char DriveLetter { get; }
    public string FileName { get; }

    public DeferredWriteFailedEventArgs(string connectionName, char driveLetter, string fileName)
    {
        ConnectionName = connectionName;
        DriveLetter = driveLetter;
        FileName = fileName;
    }
}

public class MountStateChangedEventArgs : EventArgs
{
    public MountState State { get; }
    public MountStateChangedEventArgs(MountState state) => State = state;
}
