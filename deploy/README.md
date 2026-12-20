# DriveLink — Enterprise Deployment Guide

This guide covers silent installation, branding, system connection deployment, and Group
Policy management for IT administrators deploying DriveLink across a Windows environment.

---

## Contents

1. [Installation](#1-installation)
2. [Runtime Branding](#2-runtime-branding)
3. [Registry Branding (without ADMX)](#3-registry-branding-without-admx)
4. [Group Policy — ADMX Templates](#4-group-policy--admx-templates)
5. [System Connections — system.json](#5-system-connections--systemjson)
6. [System Connections — Registry / GPO](#6-system-connections--registry--gpo)
7. [Remote Configuration URL](#7-remote-configuration-url)
8. [Connection Policy Flags](#8-connection-policy-flags)
9. [Intune (Win32 App)](#9-intune-win32-app)
10. [Upgrade Behaviour](#10-upgrade-behaviour)
11. [Registry Reference](#11-registry-reference)

---

## 1. Installation

### Prerequisites

| Requirement | Notes |
|---|---|
| Windows 10 / 11 (x64) | Per-machine install, all users |
| [WinFsp](https://winfsp.dev/) | Kernel file-system driver — must be installed first |
| No .NET runtime required | Self-contained publish; runtime is bundled |

### Bootstrapper (recommended)

The bootstrapper (`DriveLink.Bundle.exe`) installs WinFsp silently if absent, then
installs the DriveLink MSI.  A single command handles everything:

```cmd
DriveLink.Bundle.exe /install /quiet /norestart
```

To brand the app at install time:

```cmd
DriveLink.Bundle.exe /install /quiet /norestart /BundleAppName="Contoso Drive Mapper"
```

### MSI only (WinFsp already present)

```cmd
msiexec /i DriveLink.Installer.msi /qn /norestart
```

With branding:

```cmd
msiexec /i DriveLink.Installer.msi /qn /norestart APPNAME="Contoso Drive Mapper"
```

### SCCM / Intune detection rule

| Type | Value |
|---|---|
| Registry key | `HKLM\SOFTWARE\DriveLink` |
| Value | `AppName` |
| Detection | Key exists |

---

## 2. Runtime Branding

The `APPNAME` MSI property controls the name written to the registry and used in the
Programs and Features entry, Start Menu shortcut, and window title — **without rebuilding
the MSI**.

| Tool | Command |
|---|---|
| Bootstrapper | `/BundleAppName="Your App Name"` |
| MSI direct | `APPNAME="Your App Name"` |

The internal install path (`%ProgramFiles%\DriveLink\`) and registry root
(`HKLM\SOFTWARE\DriveLink`) are **not** parameterised — the app reads those paths
directly and they stay consistent across all branded deployments.

---

## 3. Registry Branding (without ADMX)

The app reads branding from two registry keys in priority order:

| Priority | Key | Set by |
|---|---|---|
| **1 — enforced** | `HKLM\SOFTWARE\Policies\DriveLink` | ADMX / GPMC (see §4) |
| **2 — preference** | `HKLM\SOFTWARE\DriveLink` | MSI scaffold, GPO Registry Prefs, PowerShell |

All values are `REG_SZ` and optional.

| Value | Default | Description |
|---|---|---|
| `AppName` | `DriveLink` | Window title, tray tooltip, About heading |
| `AboutText` | *(built-in)* | Paragraph in the About dialog |
| `SupportUrl` | *(hidden)* | Clickable support link in About (http/https) |
| `AppIcon` | *(built-in)* | Absolute path to a `.ico` file for the tray icon |

**Deploy via GPO Registry Preferences:**

```
Computer Configuration → Preferences → Windows Settings → Registry
  Action:      Update
  Hive:        HKEY_LOCAL_MACHINE
  Key path:    SOFTWARE\DriveLink
  Value name:  AppName
  Value type:  REG_SZ
  Value data:  Contoso Drive Mapper
```

**Deploy via PowerShell (run as admin / SYSTEM):**

```powershell
$k = "HKLM:\SOFTWARE\DriveLink"
New-Item $k -Force | Out-Null
Set-ItemProperty $k AppName    "Contoso Drive Mapper"
Set-ItemProperty $k AboutText  "SFTP drive mapping managed by Contoso IT."
Set-ItemProperty $k SupportUrl "https://helpdesk.contoso.com"
```

---

## 4. Group Policy — ADMX Templates

The ADMX templates provide a native GPMC UI for all DriveLink settings.
Once deployed, navigate to:

> **Computer Configuration → Administrative Templates → DriveLink**

### Available policies

| Category | Policy | Registry value |
|---|---|---|
| Branding | Application display name | `AppName` |
| Branding | About dialog text | `AboutText` |
| Branding | Support URL | `SupportUrl` |
| Branding | Application icon path | `AppIcon` |
| Connections | Allow users to change drive letter | `AllowUserDriveLetterOverride` |
| Connections | Hide Linux dot-files on mounted drives | `HideDotFiles` |
| Connections | Remote configuration URL | `ConfigUrl` |

All policies write to `HKLM\SOFTWARE\Policies\DriveLink\` — the standard enforced
policy hive.  These values take precedence over the preference key (`SOFTWARE\DriveLink`).

### Deploying the templates

**Local machine (test / single host):**

```
ADMX\DriveLink.admx       → %SystemRoot%\PolicyDefinitions\DriveLink.admx
ADMX\en-US\DriveLink.adml → %SystemRoot%\PolicyDefinitions\en-US\DriveLink.adml
```

**Domain Central Store (all DCs — recommended for production):**

```
ADMX\DriveLink.admx       → \\<domain>\SYSVOL\<domain>\Policies\PolicyDefinitions\DriveLink.admx
ADMX\en-US\DriveLink.adml → \\<domain>\SYSVOL\<domain>\Policies\PolicyDefinitions\en-US\DriveLink.adml
```

After copying, refresh GPMC — the DriveLink node appears immediately under
Administrative Templates in any Computer GPO.

---

## 5. System Connections — system.json

System connections are pre-configured SFTP connections that appear for every user on the
machine.  Users can see and mount them but cannot edit or delete them.

**File location:** `C:\ProgramData\DriveLink\system.json`

The MSI creates `C:\ProgramData\DriveLink` but does not install or overwrite a
`system.json`, so admin customisations survive version bumps. Start from
[`system.template.json`](system.template.json).

**Only administrator-controlled files are loaded.** Standard users can create files
under ProgramData. To stop one user from planting connections for everyone else,
DriveLink ignores `system.json` unless both of the following hold:

- its owner is SYSTEM, Administrators, TrustedInstaller or a direct member of the local
  Administrators group (or the signed-in user, which affects only that user), and
- no account other than those, the owner or the signed-in user has write, delete,
  change-permissions or take-ownership access to it.

The MSI creates the folder owned by Administrators, with full control for SYSTEM and
Administrators and read access for Users, so files that GPO, Intune or an administrator
copies into it qualify. An ignored file is logged as `SystemConfigUntrusted` with the
reason. If the folder was created some other way, repair it from an elevated prompt:

```powershell
icacls "$env:ProgramData\DriveLink" /setowner *S-1-5-32-544 /T
icacls "$env:ProgramData\DriveLink" /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-32-545:(OI)(CI)RX" /T
```

Registry and ADMX settings are unaffected: only administrators can write `HKLM`.

**Deploy the real file via GPO File Preferences:**

```
Computer Configuration → Preferences → Windows Settings → Files
  Action:          Replace
  Source:          \\fileserver\deploy\DriveLink\system.json
  Destination:     C:\ProgramData\DriveLink\system.json
```

**Schema:**

```json
{
  "hideDotFiles": false,
  "allowUserDriveLetterOverride": true,
  "connections": [
    {
      "id": "prod-files",
      "displayName": "Production Files",
      "host": "sftp.contoso.com",
      "port": 22,
      "hostKeyFingerprint": "SHA256:exampleFingerprintFromSshKeyscan",
      "username": "svc_sftp",
      "remotePath": "/",
      "preferredDriveLetter": "P",
      "volumeLabel": "Production Files",
      "allowDriveLetterOverride": true,
      "readOnlyMount": false,
      "cacheDurationSeconds": 15,
      "connectionTimeoutSeconds": 15,
      "operationTimeoutSeconds": 30,
      "hideDotFilesOverride": null,
      "autoConnect": false
    }
  ]
}
```

| Field | Type | Description |
|---|---|---|
| `hideDotFiles` | bool | Global — hide files/directories starting with `.` (default `false`) |
| `allowUserDriveLetterOverride` | bool | Global — users may reassign drive letters |
| `id` | string | Unique connection identifier (no spaces recommended) |
| `displayName` | string | Name shown in the UI |
| `host` | string | SFTP server hostname or IP (**required**) |
| `port` | int | Default `22` |
| `hostKeyFingerprint` | string | Optional trusted SSH host key fingerprint, e.g. `SHA256:...` |
| `username` | string | SFTP username |
| `secretStorageMode` | string | Optional; `Save` or `AskAtConnect` |
| `remotePath` | string | Remote directory to mount (default `/`) |
| `preferredDriveLetter` | char\|null | `null` = auto-assign |
| `volumeLabel` | string | Optional drive label shown in Windows |
| `allowDriveLetterOverride` | bool | Per-connection override permission |
| `readOnlyMount` | bool | `true` blocks writes, deletes, renames, timestamp updates, and truncation |
| `cacheDurationSeconds` | int | File, directory, and security cache duration; app accepts `0` to `300` |
| `connectionTimeoutSeconds` | int | SSH connect timeout; app accepts `1` to `300` |
| `operationTimeoutSeconds` | int | SFTP operation timeout; app accepts `5` to `600` |
| `hideDotFilesOverride` | bool\|null | `true` hide, `false` show, `null` inherit global `hideDotFiles` |
| `autoConnect` | bool | Mount automatically at app startup |

> **Note:** Do not include passwords or private key passphrases in `system.json`.
> Credentials are entered by the user and stored encrypted in their own profile.

---

## 6. System Connections — Registry / GPO

Registry-based connections are an alternative to (or merge with) `system.json`.
This approach suits environments where individual connections must be added, modified,
or removed per-machine without touching a shared JSON file.

**Registry structure:**

```
HKLM\SOFTWARE\DriveLink\Connections\
  {connection-id}\               ← subkey name = connection ID
    DisplayName    REG_SZ        "Production Files"
    Host           REG_SZ        "sftp.contoso.com"       (required)
    Port           REG_DWORD     22
    HostKeyFingerprint REG_SZ     "SHA256:..."             (optional)
    RemotePath     REG_SZ        "/"
    PreferredDriveLetter  REG_SZ "P"                      (single char, empty = auto)
    VolumeLabel    REG_SZ        ""                       (optional)
    ReadOnlyMount  REG_DWORD     0
    CacheDurationSeconds  REG_DWORD  15
    ConnectionTimeoutSeconds  REG_DWORD  15
    OperationTimeoutSeconds   REG_DWORD  30
    HideDotFilesOverride      REG_DWORD  0                (optional; absent = system default)
    AutoConnect    REG_DWORD     0
    AllowDriveLetterOverride  REG_DWORD  1
```

The MSI creates the `Connections` parent key with a `ReadMe` value at install time so
the key is visible in regedit immediately.

**Precedence:** Registry connections with the same `id` as a `system.json` entry
**replace** the JSON entry.  This lets you override a file-deployed connection per-machine
without editing the shared JSON.

**Deploy via GPO Registry Preferences:**

```
Computer Configuration → Preferences → Windows Settings → Registry
  Action:      Update
  Hive:        HKEY_LOCAL_MACHINE
  Key path:    SOFTWARE\DriveLink\Connections\prod-files
  Value name:  Host
  Value type:  REG_SZ
  Value data:  sftp.contoso.com
```

Repeat the above entry for each value (`DisplayName`, `Port`, etc.).  Group Policy
Preferences supports item-level targeting, so you can deploy different connections
to different OUs, security groups, or site codes without separate GPOs.

**Deploy via PowerShell:**

```powershell
$base = "HKLM:\SOFTWARE\DriveLink\Connections\prod-files"
New-Item $base -Force | Out-Null
Set-ItemProperty $base DisplayName    "Production Files"
Set-ItemProperty $base Host           "sftp.contoso.com"
Set-ItemProperty $base HostKeyFingerprint "SHA256:exampleFingerprintFromSshKeyscan"
Set-ItemProperty $base RemotePath     "/"
Set-ItemProperty $base Username       "svc_sftp"
New-ItemProperty  $base Port          -Value 22 -PropertyType DWord -Force | Out-Null
New-ItemProperty  $base AutoConnect   -Value 0  -PropertyType DWord -Force | Out-Null
New-ItemProperty  $base AllowDriveLetterOverride -Value 1 -PropertyType DWord -Force | Out-Null
```

---

## 7. Remote Configuration URL

Instead of pushing `system.json` to every machine via GPO File Preferences, you can host
a single authoritative file on a web server and point DriveLink at it.  The app downloads
the remote config in the background after each startup and merges the result into the live
connection list — no MSI re-deploy and no GPO file update required when connections change.

### How it works

1. The app loads the local `system.json` synchronously on startup (no delay to the user).
2. A background task fetches the remote URL; a subtle **"↻ Syncing remote config…"**
   indicator appears in the connection list while the download runs.
3. When the download completes the remote connections are merged into the live list:
   - Remote connections replace local `system.json` connections with the same ID.
   - Registry-deployed connections (§6) always take precedence over remote connections.
   - Remote connections not present locally are appended.
4. On any error (network timeout, HTTP 4xx/5xx, invalid JSON) the local config is kept
   silently — no error is shown to the user.

### Source priority

| Priority | Source | ConfigUrl |
|---|---|---|
| **1 — highest** | `HKLM\SOFTWARE\Policies\DriveLink\ConfigUrl` | ADMX-enforced |
| **2** | `HKLM\SOFTWARE\DriveLink\ConfigUrl` | Registry preference / GPO Prefs |
| **3 — lowest** | `configUrl` field in `system.json` | Bootstrap: deploy a minimal file |

Only `https://` URLs are accepted; `http://` is silently ignored.

### Deploy via registry preference (PowerShell / GPO Registry Preferences)

```powershell
Set-ItemProperty "HKLM:\SOFTWARE\DriveLink" ConfigUrl "https://fileserver.corp.example.com/drivelink/system.json"
```

Or via **GPO Registry Preferences**:

```
Computer Configuration → Preferences → Windows Settings → Registry
  Action:      Update
  Hive:        HKEY_LOCAL_MACHINE
  Key path:    SOFTWARE\DriveLink
  Value name:  ConfigUrl
  Value type:  REG_SZ
  Value data:  https://fileserver.corp.example.com/drivelink/system.json
```

### Deploy via ADMX (enforced policy)

After deploying the ADMX templates (§4), navigate to:

> **Computer Configuration → Administrative Templates → DriveLink → Connections →
> Remote configuration URL**

Enter the `https://` URL and click **Enabled**.  This writes to
`HKLM\SOFTWARE\Policies\DriveLink\ConfigUrl` and overrides any registry preference or
`system.json` value.

### Bootstrap scenario

Deploy a minimal `system.json` that just sets the URL — the app picks up the full
connection list from the server on first run:

```json
{
  "configUrl": "https://fileserver.corp.example.com/drivelink/system.json"
}
```

### Remote file format

The remote file uses the same schema as a local `system.json` (see §5).  You may omit
`configUrl` from the remote file — it is not read from the downloaded copy.

> **Security note:** Host the remote file on an internal HTTPS endpoint accessible only
> from corporate networks.  Do not include passwords or private key passphrases in
> the file — credentials are always entered by the user and stored encrypted in their
> own profile.

---

## 8. Connection Policy Flags

### Logs and support details

DriveLink writes redacted user-level diagnostic logs to `%AppData%\DriveLink\Logs`.
The main window includes **View Logs** and **Copy Support Details** actions so users can
share troubleshooting context without browsing hidden folders. Support details include
app version, Windows details, WinFsp detection, selected connection metadata, and recent
redacted logs.

Logs and copied support details may include connection names, hostnames, usernames, and
remote paths. Passwords, passphrases, encrypted secret blobs, and private key contents
are not written.

### Credential storage mode

Per-user credentials can either save secrets encrypted in the user's Windows profile or
ask interactively when a connection is mounted. The persisted value is `secretStorageMode`:

| Value | Behaviour |
|---|---|
| `Save` | Store the password or key passphrase encrypted with the user's Windows profile |
| `AskAtConnect` | Do not store the secret; prompt when the user connects |

For private-key connections, `AskAtConnect` still stores the private key path but does not
store the key passphrase. Auto-connect skips connections that require an interactive secret
so startup never shows an unexpected prompt.

### SSH host-key fingerprints

DriveLink pins the server SSH host key for each connection. Admins may pre-seed a
trusted `SHA256:` fingerprint in `system.json`, remote config, or registry-managed
connections using `hostKeyFingerprint` / `HostKeyFingerprint`.

If no fingerprint is configured, the first successful test or connection stores the
fingerprint in the user's profile. If a server later presents a different key, DriveLink
blocks the connection and shows both the trusted and received fingerprints. Users should
only reset or replace a trusted key after verifying the new fingerprint with the server
administrator.

### `HideDotFiles` (global)

Controls whether files and directories whose name starts with `.` (Linux hidden files such
as `.profile`, `.bashrc`, `.ssh/`) are visible on mounted SFTP drives.  When enabled, dot-files
are filtered from directory listings and cannot be opened or created through the drive letter.

| Source | Path / Key | Value |
|---|---|---|
| ADMX policy *(highest)* | `HKLM\SOFTWARE\Policies\DriveLink\HideDotFiles` | `1` = hide, `0` = show |
| Remote URL | `hideDotFiles` in remote system.json | `true` / `false` |
| system.json *(fallback)* | `hideDotFiles` | `true` / `false` (default `false`) |

This is the default for every mounted connection. A connection can override it with
`hideDotFilesOverride` in JSON or `HideDotFilesOverride` in the registry.

### Advanced mount options

Per-connection advanced options may be set in `system.json`, remote config, or the
connection registry subkey. `readOnlyMount` / `ReadOnlyMount` blocks mutating operations
from Windows while still allowing browse and open workflows. Cache and timeout values are
bounded by the app when users edit them in the UI.

### `AllowUserDriveLetterOverride` (global)

Controls whether users can reassign the drive letter of system connections.

| Source | Path / Key | Value |
|---|---|---|
| ADMX policy *(highest)* | `HKLM\SOFTWARE\Policies\DriveLink\AllowUserDriveLetterOverride` | `1` = allow, `0` = deny |
| Remote URL | `allowUserDriveLetterOverride` in remote system.json | `true` / `false` |
| system.json *(fallback)* | `allowUserDriveLetterOverride` | `true` / `false` |

### `AllowDriveLetterOverride` (per connection)

Set per-connection in either `system.json` or the registry subkey.  A connection with this
set to `false` locks its drive letter regardless of the global flag.

### `AutoConnect`

When `true` the connection is mounted automatically when the app starts.  Does not apply
if the connection requires credentials that have not yet been set by the user.

---

## 9. Intune (Win32 App)

1. Package `DriveLink.Bundle.exe` with the [Win32 Content Prep Tool](https://github.com/microsoft/Microsoft-Win32-Content-Prep-Tool):

   ```cmd
   IntuneWinAppUtil.exe -c <folder> -s DriveLink.Bundle.exe -o <output>
   ```

2. In Intune, create a **Win32 app**:

   | Setting | Value |
   |---|---|
   | Install command | `DriveLink.Bundle.exe /install /quiet /norestart /BundleAppName="Contoso Drive Mapper"` |
   | Uninstall command | `DriveLink.Bundle.exe /uninstall /quiet /norestart` |
   | Install behaviour | System |
   | Restart behaviour | No specific action |
   | Detection rule | Registry → `HKLM\SOFTWARE\DriveLink` → key exists |
   | Requirement | OS: Windows 10 1809+ x64 |

3. To push branding and connections after install, create a second Win32 app (or a
   Platform Script) running the PowerShell snippets from §3 and §6.

---

## 10. Upgrade Behaviour

| Item | On upgrade |
|---|---|
| Application binaries | Replaced by new version |
| `%ProgramData%\DriveLink\system.json` | **Never overwritten** — admin edits survive |
| `HKLM\SOFTWARE\DriveLink` branding values | **Never overwritten** — GPO-set values survive |
| `HKLM\SOFTWARE\DriveLink\Connections\*` | **Not touched** — individual connection subkeys are managed by IT/GPO only |
| `%AppData%\DriveLink\user.json` | **Not touched** — user preferences and encrypted credentials survive |

---

## 11. Registry Reference

### `HKLM\SOFTWARE\DriveLink` — installer scaffold / preferences

| Value | Type | Default | Description |
|---|---|---|---|
| `AppName` | REG_SZ | `DriveLink` | App name (set by MSI `APPNAME` property) |
| `AppIcon` | REG_SZ | *(empty)* | Absolute path to tray icon `.ico` |
| `AboutText` | REG_SZ | *(empty)* | About dialog body text |
| `SupportUrl` | REG_SZ | *(empty)* | Support hyperlink (http/https) |
| `ConfigUrl` | REG_SZ | *(empty)* | `https://` URL for remote system.json (§7) |

### `HKLM\SOFTWARE\Policies\DriveLink` — ADMX-enforced policy (beats preference key)

| Value | Type | Description |
|---|---|---|
| `AppName` | REG_SZ | Overrides scaffold AppName |
| `AppIcon` | REG_SZ | Overrides scaffold AppIcon |
| `AboutText` | REG_SZ | Overrides scaffold AboutText |
| `SupportUrl` | REG_SZ | Overrides scaffold SupportUrl |
| `AllowUserDriveLetterOverride` | REG_DWORD | `1` allow / `0` deny (beats system.json) |
| `HideDotFiles` | REG_DWORD | `1` hide dot-files / `0` show all files (beats system.json) |
| `ConfigUrl` | REG_SZ | `https://` URL for remote system.json — beats preference key |

### `HKLM\SOFTWARE\DriveLink\Connections\{id}` — per-connection (IT-managed)

| Value | Type | Default | Description |
|---|---|---|---|
| `DisplayName` | REG_SZ | *(subkey name)* | UI display name |
| `Host` | REG_SZ | — | SFTP hostname (**required**; empty = skip) |
| `Port` | REG_DWORD | `22` | SFTP port |
| `HostKeyFingerprint` | REG_SZ | *(empty)* | Optional trusted SSH host key fingerprint, e.g. `SHA256:...` |
| `RemotePath` | REG_SZ | `/` | Remote mount path |
| `PreferredDriveLetter` | REG_SZ | *(auto)* | Single letter A–Z; empty = auto-assign |
| `VolumeLabel` | REG_SZ | *(none)* | Custom volume label |
| `ReadOnlyMount` | REG_DWORD | `0` | `1` blocks writes/deletes/renames; `0` allows normal read/write behavior |
| `CacheDurationSeconds` | REG_DWORD | `15` | File, directory, and security cache duration; valid app range is `0` to `300` |
| `ConnectionTimeoutSeconds` | REG_DWORD | `15` | SSH connect timeout; valid app range is `1` to `300` |
| `OperationTimeoutSeconds` | REG_DWORD | `30` | SFTP operation timeout; valid app range is `5` to `600` |
| `HideDotFilesOverride` | REG_DWORD | *(system default)* | `1` hide Linux dot-files / `0` show them for this connection |
| `AutoConnect` | REG_DWORD | `0` | Auto-mount on startup |
| `AllowDriveLetterOverride` | REG_DWORD | *(global)* | Per-connection drive letter lock |
