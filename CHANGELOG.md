# Changelog

## v2026.12.21

### Beta release fixes (2026-12-19)
- Closing a file on a mounted drive now waits for its queued writes to reach the
  server before Windows reports the close. If they fail, DriveLink logs
  `DeferredWriteFailed` and shows a tray warning naming the file, instead of silently
  leaving a truncated file. A slow but working link no longer has its writes cut off
  after 30 seconds, and a stuck write can no longer crash the app and drop every drive.
- Removed the explicit System.Text.Json 10.0.3 package (GHSA-jhxf-6qff-p2jg,
  GHSA-mr7c-36pq-2g89). The self-contained build now ships runtime 10.0.16, and
  publishing refuses an SDK that would bundle an older runtime.
- `global.json` now asks for SDK 10.0.405 and rolls forward to newer 10.0 SDKs, so a
  fresh clone builds with any current .NET 10 SDK. The check still requires 10.0.405.
- The MSI now creates `%ProgramData%\DriveLink` locked to administrators.

### Folder listings, connections and transfer speed (2026-12-20)
- Large folders now list every file exactly once. Before, a 2,000-file folder could show
  only 702 entries, with files missing and others repeated. A listing that fails now
  reports an error instead of an empty or short folder.
- Drives on the same server share a few SFTP connections instead of opening more for each
  open file, so servers that limit new connections no longer stall copies.
- A connection failure is no longer reported as a missing file or folder, and DriveLink
  reconnects by itself after the connection drops.
- Copies run close to the speed of the connection. In a live test, a 64 MiB file went from
  0.28 to 8.85 MiB/s writing and from 0.50 to 9.79 MiB/s reading.

### Signed managed configuration (2026-12-21)
- IT-managed connections and settings now arrive as one signed document. DriveLink
  applies it only when it is signed by a key an administrator pinned with Group Policy
  or the `CONFIGSIGNINGKEYS` MSI property, so it can be published on an HTTPS server,
  a file share (`file://`) or in `%ProgramData%\DriveLink\system.json`. Create keys and
  sign with `scripts/sign-config.ps1`; see the deployment guide.
- Documents carry a serial (older ones are refused) and an optional expiry. Password
  and passphrase fields are removed from managed configuration.
- The last accepted document is cached per user, so managed drives are available
  offline. DriveLink checks for a new document every 15 minutes (configurable), after
  sleep and when the network returns, and updates the list without a restart; mounted
  drives keep their settings until reconnected, with a tray notice.
- Replaced: the per-connection registry tree `HKLM\SOFTWARE\DriveLink\Connections`,
  unsigned `system.json` files, the folder-ownership check on `system.json`, and the
  separate merge rules for remote configuration. New Group Policy settings:
  Configuration signing keys and Configuration refresh interval.

### Build and release (2026-12-21)
- Added GitHub Actions: checks and installer builds for pull requests and `master`, and
  draft releases from version tags. See Releasing in the README.
- The MSI is now 64-bit and installs to `C:\Program Files\DriveLink`. Before,
  `CONFIGURL` and `CONFIGSIGNINGKEYS` went to the 32-bit registry, which the app does not
  read. If you use Startup with Windows, turn it off and on again after upgrading.
- Installing a new version now replaces the old one instead of leaving both installed,
  keeps `CONFIGURL` and `CONFIGSIGNINGKEYS`, and refuses to install an older version.
- CI now installs, upgrades and removes the built installers.
- The MSI is now one self-contained file. Before, the app files were in a separate
  `cab1.cab` that had to stay beside it.
- Builds and installers now include `LICENSE` and `THIRD-PARTY-NOTICES.md`, and both
  installers show the AGPL-3.0 text. Before, the MSI showed placeholder text.
- Source, issue and support links now point to `github.com/cyclonesoftware/DriveLink`.

### Licensing
- Relicensed DriveLink, including the installer, ADMX/ADML templates and deployment
  documentation, under the GNU Affero General Public License version 3
  (AGPL-3.0-only), Copyright (C) 2026 Cyclone Software. Commercial licences are
  available from Cyclone Software. Releases through v2026.06.26 remain under PolyForm
  Perimeter 1.0.0.
- Contributions now grant Cyclone Software the right to distribute them under the
  AGPL-3.0 and commercial licences (see CONTRIBUTING.md).
- Added the WinFsp copyright notice and repository link to the About window and
  THIRD-PARTY-NOTICES.md, as the WinFsp FLOSS exception requires.
- Replaced the About window's sponsor and white-label links with source-code and
  issue links, and moved product URLs to the GitHub repository.

### Repository
- Merged the former enterprise repository into this one: the WiX installer is in
  `Installer/`, Group Policy templates, `system.template.json` and the deployment guide
  are in `deploy/` (was `Enterprise/`), and the live conformance harness is in
  `tests/DriveLink.Conformance/`. There is no longer a submodule or parent checkout.
- The bundle build now downloads the WinFsp MSI from its upstream release and checks
  its SHA-256, instead of keeping the binary in git.
- `scripts/check.ps1` now also runs the acceptance fixtures, checks XML/JSON syntax of
  the installer and deployment files, and builds the conformance harness.

## v2026.06.26

### Security
- Added SSH host-key fingerprint storage to connection and credential models.
- Added host-key pinning during SFTP connection setup.
  - First successful connection stores the received SHA256 fingerprint.
  - Later mismatches fail closed with a warning message.
- Preserved trusted host-key fingerprints when users update saved credentials.
- Kept connection-test diagnostic output redacted: passwords and private-key passphrases are not copied.

### Added
- Added visible SSH host-key management in connection and credentials dialogs.
  - Shows trusted/not trusted status.
  - Supports manually pasting a verified `SHA256:` fingerprint.
  - Supports resetting the trusted key with confirmation.
- Added host-key mismatch handling after connection tests, with trusted and received fingerprints shown before a user can trust the received key.
- Added enterprise support for optional `HostKeyFingerprint` registry values.
- Added **Ask when connecting** credential storage mode.
  - Password connections can prompt for the password at mount time without saving it.
  - Private-key connections can save the key path while prompting for the passphrase at mount time.
  - Auto-connect skips connections that require an interactive secret.
- Added mount-time credential prompt for transient passwords and key passphrases.
- Added **Duplicate** action for connections.
  - Duplicates open in the editor before they are saved, so canceling leaves config unchanged.
  - Duplicates get a new ID, automatic drive-letter assignment, and auto-connect disabled.
  - User-owned duplicates keep saved credential settings; system-connection duplicates become user-owned copies without saved secrets.
- Added an **Advanced** section to the connection editor.
  - Supports read-only mounts.
  - Supports custom volume labels.
  - Supports per-connection cache duration.
  - Supports per-connection SSH connect and SFTP operation timeouts.
  - Supports per-connection dot-file visibility overrides.
- Added enterprise/system config support for advanced per-connection mount settings.
- Added privacy-conscious local diagnostic logging under `%AppData%\DriveLink\Logs`.
  - Logs app start/shutdown, config load and refresh, mount/unmount, auto-connect failures, connection tests, host-key mismatches, and WinFsp mount errors.
  - Logs are rotated by size and retained for a short period.
  - Passwords, passphrases, encrypted secret blobs, and private key contents are not logged.
- Added **View Logs** and **Copy Support Details** actions to the main window.
  - Support details include app/environment information, WinFsp detection, selected connection metadata, and recent redacted logs.
- Added README and website positioning for users comparing DriveLink with SSHFS-Win Manager.
- Added migration guidance for moving from SSHFS-Win Manager to DriveLink.
- Added `ConnectionTestService` for structured pre-mount connection testing.
- Added a connection diagnostics window with step-by-step results and copyable details.
- Added **Test Connection** actions to the user connection editor and system credentials dialog.
- Added host-key fingerprint propagation from successful connection tests into the in-memory form before saving.
- Added `.agentplans/` action plans for the seven user-facing release priorities.

### Changed
- Remote configuration refresh now rebuilds observable connection state on the UI thread.
- Connection-test diagnostics now show trusted and received host-key fingerprints separately.
- Credential dialogs now distinguish saved encrypted secrets from connect-time prompts.
- Connection tests now use the same connect and operation timeout settings as real mounts.
- Drive-letter selection now reports a clear error when no drive letters are available.
- Mount caching now follows each connection's cache duration setting.
- Dot-file hiding can now inherit the system default or be overridden per connection.
- Refreshed comparison documents to reflect host-key pinning, connection tests, duplicate connections, advanced settings, and support details.
- Updated product URLs to `https://drivelink.cyclonesoftwaresolutions.com`.
- Updated installer branding registry scaffold to write to `HKLM\SOFTWARE\DriveLink`, matching the key read by the app.
- Added `.dotnet-home` to `.gitignore` so local .NET verification artifacts are not tracked.

### Fixed
- Fixed branded installer/runtime mismatch where a custom `AppName` installer property wrote branding values under a registry path the app did not read.
- Fixed silent remote-config refresh failure risk caused by background-thread updates to WPF-bound collections.
- Fixed no-drive-letter fallback that could attempt to mount an invalid `\0:` drive.
- Fixed host-key reset behavior for system credentials by adding an explicit fingerprint set/clear path.
- Fixed secret persistence behavior so transient connect-time secrets are not written back to user config.

### Verification
- NuGet vulnerability checks reported no vulnerable direct or transitive packages.
- Full release build could not be completed in this environment because NuGet restore failed before compilation:
  - `Unable to load the service index for source https://api.nuget.org/v3/index.json`
  - The failure occurred both with restricted networking and after temporary network access was enabled, where the environment reported SSL/auth credential errors.
