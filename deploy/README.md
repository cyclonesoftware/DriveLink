# DriveLink — Enterprise Deployment Guide

This guide covers silent installation, branding, system connection deployment, and Group
Policy management for IT administrators deploying DriveLink across a Windows environment.

---

## Contents

1. [Installation](#1-installation)
2. [Runtime Branding](#2-runtime-branding)
3. [Registry Branding (without ADMX)](#3-registry-branding-without-admx)
4. [Group Policy — ADMX Templates](#4-group-policy--admx-templates)
5. [Managed Configuration (signed)](#5-managed-configuration-signed)
6. [Connection Policy Flags](#6-connection-policy-flags)
7. [Intune (Win32 App)](#7-intune-win32-app)
8. [Upgrade Behaviour](#8-upgrade-behaviour)
9. [Registry Reference](#9-registry-reference)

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

### MSI only (WinFsp already present)

```cmd
msiexec /i DriveLink.Installer.msi /qn /norestart
```

### SCCM / Intune detection rule

| Type | Value |
|---|---|
| Registry key | `HKLM\SOFTWARE\DriveLink` |
| Value | `InstalledVersion` |
| Detection | String equals the MSI version, for example `26.12.21` |

---

## 2. Runtime Branding

Set the name, description, support link and tray icon with Group Policy (§4) or the
registry (§3). Both work after installation, **without rebuilding the MSI**. They do not
change the Start menu shortcut or the Installed apps entry; those need a
[rebranded build](../README.md#branding-at-build-time).

The install path (`%ProgramFiles%\DriveLink\`) and registry root (`HKLM\SOFTWARE\DriveLink`)
are the same in every deployment.

---

## 3. Registry Branding (without ADMX)

The app reads branding from two registry keys in priority order:

| Priority | Key | Set by |
|---|---|---|
| **1 — enforced** | `HKLM\SOFTWARE\Policies\DriveLink` | ADMX / GPMC (see §4) |
| **2 — preference** | `HKLM\SOFTWARE\DriveLink` | Rebranded builds, GPO Registry Prefs, PowerShell |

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
| Connections | Managed configuration address | `ConfigUrl` |
| Connections | Configuration signing keys | `ConfigSigningKeys` |
| Connections | Configuration refresh interval | `ConfigRefreshMinutes` |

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

## 5. Managed Configuration (signed)

Managed configuration is how IT gives every user of a machine the same pre-configured
SFTP connections and settings. Users can see and mount managed connections, but cannot
edit or delete them.

All managed connections and settings arrive as **one signed document**. DriveLink
applies it only if it is signed by a key you have pinned, so the document can be
published wherever suits you: on an HTTPS server, on a file share, or in
`C:\ProgramData\DriveLink\system.json`. Nobody who can write to that location, intercept
the connection or run a look-alike server can change your users' connections without
your private key.

### Step 1: create a signing key

On an administrator's machine (PowerShell 7):

```powershell
pwsh -File scripts\sign-config.ps1 -NewKey -Out C:\SecureFolder\drivelink-key
```

This writes `signing-key.pem` (the **private** key) and `signing-key.pub.txt` (the
public key), and prints the public key. Keep the private key secret and backed up, for
example in your secrets vault: anyone who has it can change the connections every
DriveLink user sees. The public key is not secret.

### Step 2: point clients at the document and pin the key

Use Group Policy (recommended) or installer properties. Both write to `HKLM`, which only
administrators can change. Group Policy values win.

**Group Policy** (§4), under **Computer Configuration → Administrative Templates →
DriveLink → Connections**:

| Policy | Value |
|---|---|
| Configuration signing keys | The public key from step 1. Add a second key on its own line while rotating. |
| Managed configuration address | `https://…`, or `file://server/share/drivelink.json`. Leave it not configured to use `C:\ProgramData\DriveLink\system.json`. |
| Configuration refresh interval | Optional: minutes between checks, 5 to 1440 (default 15). |

**Installer properties**, for example from Intune or SCCM:

```powershell
msiexec /i DriveLink.Installer.msi /qn CONFIGURL="https://config.corp.example.com/drivelink.json" CONFIGSIGNINGKEYS="<public key>"
```

Separate two keys with `;`. These are written to `HKLM\SOFTWARE\DriveLink`.

To give different groups of computers different connections, publish one document per
group and point each group's GPO at its own address.

### Step 3: write the configuration

Start from [`system.template.json`](system.template.json):

```json
{
  "hideDotFiles": false,
  "allowUserDriveLetterOverride": true,
  "refreshMinutes": 15,
  "connections": [
    {
      "id": "prod-files",
      "displayName": "Production Files",
      "host": "sftp.contoso.com",
      "port": 22,
      "hostKeyFingerprint": "SHA256:exampleFingerprintFromSshKeyscan",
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
| `refreshMinutes` | int | Optional — minutes between checks, 5 to 1440; the Group Policy value wins |
| `id` | string | Unique connection identifier (no spaces recommended) |
| `displayName` | string | Name shown in the UI |
| `host` | string | SFTP server hostname or IP (**required**) |
| `port` | int | Default `22` |
| `hostKeyFingerprint` | string | Optional trusted SSH host key fingerprint, e.g. `SHA256:...` |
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

> **No secrets.** Anyone who can reach the document can read it. Usernames, passwords and
> key passphrases are entered by each user and stored encrypted in their own profile;
> DriveLink removes password and passphrase fields from managed configuration and logs
> which connections had them.

### Step 4: sign and publish

```powershell
pwsh -File scripts\sign-config.ps1 -Sign -Config drivelink.json -Key C:\SecureFolder\drivelink-key\signing-key.pem -Serial 1 -ExpiresInDays 30 -Out signed\drivelink.json
```

Publish `signed\drivelink.json` at the address from step 2: upload it to the web server,
copy it to the share, or deploy it to `C:\ProgramData\DriveLink\system.json` with GPO
File Preferences or Intune.

- **`-Serial`** must be higher each time you publish. DriveLink refuses a document older
  than the last one it accepted, so an old copy cannot be put back.
- **`-ExpiresInDays`** is optional. An expired document is not applied, so a stolen old
  copy stops working; re-sign and republish before it expires. A laptop that stays
  offline past expiry starts without managed connections until it can fetch a current
  document; one that is already running keeps them. Leave it out if you sign by hand
  and rarely republish.

### What clients do

- At startup DriveLink uses its cached copy of the last accepted document (verified
  again) so managed drives are available immediately, even offline. It then checks the
  address.
- While running it checks again every 15 minutes (or the configured interval, varied by
  up to 20%), after the computer wakes from sleep, and when the network returns. Web
  servers that support ETags are only downloaded from again when the document changes.
- A newly accepted document updates the connection list without a restart. A mounted
  drive whose connection changed or was removed stays mounted until the user disconnects
  it; the tray tells them the change applies when they reconnect.
- A document that cannot be fetched, is unsigned, is signed by another key, has been
  altered, is older than the last one accepted, or has expired is **not applied**, and the
  configuration in effect is kept. The reason is logged (`ManagedConfigUnavailable`,
  `ManagedConfigRejected` or `ManagedConfigExpired`) without the document's contents.

### Rotating the key

1. Create a new key (step 1).
2. Add the new public key as a second line in **Configuration signing keys** and wait
   for Group Policy to reach your machines.
3. Sign with the new key and publish.
4. Remove the old public key from the policy.

---

## 6. Connection Policy Flags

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
trusted `SHA256:` fingerprint for a managed connection using `hostKeyFingerprint` in the
signed managed configuration (§5).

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
| Signed managed configuration (§5) | `hideDotFiles` | `true` / `false` (default `false`) |

This is the default for every mounted connection. A managed connection can override it
with `hideDotFilesOverride`.

### Advanced mount options

Per-connection advanced options may be set in the signed managed configuration (§5).
`readOnlyMount` blocks mutating operations
from Windows while still allowing browse and open workflows. Cache and timeout values are
bounded by the app when users edit them in the UI.

### `AllowUserDriveLetterOverride` (global)

Controls whether users can reassign the drive letter of system connections.

| Source | Path / Key | Value |
|---|---|---|
| ADMX policy *(highest)* | `HKLM\SOFTWARE\Policies\DriveLink\AllowUserDriveLetterOverride` | `1` = allow, `0` = deny |
| Signed managed configuration (§5) | `allowUserDriveLetterOverride` | `true` / `false` (default `true`) |

### `AllowDriveLetterOverride` (per connection)

Set per-connection in the signed managed configuration (§5).  A connection with this
set to `false` locks its drive letter regardless of the global flag.

### `AutoConnect`

When `true` the connection is mounted automatically when the app starts.  Does not apply
if the connection requires credentials that have not yet been set by the user.

---

## 7. Intune (Win32 App)

1. Package `DriveLink.Bundle.exe` with the [Win32 Content Prep Tool](https://github.com/microsoft/Microsoft-Win32-Content-Prep-Tool):

   ```cmd
   IntuneWinAppUtil.exe -c <folder> -s DriveLink.Bundle.exe -o <output>
   ```

2. In Intune, create a **Win32 app**:

   | Setting | Value |
   |---|---|
   | Install command | `DriveLink.Bundle.exe /install /quiet /norestart` |
   | Uninstall command | `DriveLink.Bundle.exe /uninstall /quiet /norestart` |
   | Install behaviour | System |
   | Restart behaviour | No specific action |
   | Detection rule | Registry → `HKLM\SOFTWARE\DriveLink` → `InstalledVersion` equals the MSI version |
   | Requirement | OS: Windows 10 1809+ x64 |

3. To set branding after install, create a second Win32 app (or a Platform Script)
   running the PowerShell snippets from §3. For managed connections, deploy the
   Group Policy settings from §5, or install with the `CONFIGURL` and
   `CONFIGSIGNINGKEYS` MSI properties.

---

## 8. Upgrade Behaviour

| Item | On upgrade |
|---|---|
| Application binaries | Replaced; only one version is installed. Installing an older version is refused |
| `%ProgramData%\DriveLink\system.json` | **Never overwritten** — the signed document you published survives |
| `ConfigUrl` and `ConfigSigningKeys` set by the MSI | **Kept**, unless you pass a new `CONFIGURL` or `CONFIGSIGNINGKEYS` |
| Branding values you set in `HKLM\SOFTWARE\DriveLink` | **Not overwritten** by the standard build; a rebranded build writes its own `AppName` and `SupportUrl` |
| `%AppData%\DriveLink\user.json` | **Not touched** — user preferences and encrypted credentials survive |

---

## 9. Registry Reference

### `HKLM\SOFTWARE\DriveLink` — installer scaffold / preferences

| Value | Type | Default | Description |
|---|---|---|---|
| `AppName` | REG_SZ | `DriveLink` | App name |
| `InstalledVersion` | REG_SZ | *(MSI version)* | Written by the MSI; use it for detection |
| `AppIcon` | REG_SZ | *(empty)* | Absolute path to tray icon `.ico` |
| `AboutText` | REG_SZ | *(empty)* | About dialog body text |
| `SupportUrl` | REG_SZ | *(empty)* | Support hyperlink (http/https) |
| `ConfigUrl` | REG_SZ | *(empty)* | `https://` or `file://` address of the signed managed configuration (§5); set by MSI `CONFIGURL` |
| `ConfigSigningKeys` | REG_SZ | *(empty)* | Base64 P-256 public keys, separated by `;` (§5); set by MSI `CONFIGSIGNINGKEYS` |

### `HKLM\SOFTWARE\Policies\DriveLink` — ADMX-enforced policy (beats preference key)

| Value | Type | Description |
|---|---|---|
| `AppName` | REG_SZ | Overrides scaffold AppName |
| `AppIcon` | REG_SZ | Overrides scaffold AppIcon |
| `AboutText` | REG_SZ | Overrides scaffold AboutText |
| `SupportUrl` | REG_SZ | Overrides scaffold SupportUrl |
| `AllowUserDriveLetterOverride` | REG_DWORD | `1` allow / `0` deny (beats managed configuration) |
| `HideDotFiles` | REG_DWORD | `1` hide dot-files / `0` show all files (beats managed configuration) |
| `ConfigUrl` | REG_SZ | Address of the signed managed configuration — beats preference key |
| `ConfigSigningKeys` | REG_MULTI_SZ | One or two base64 P-256 public keys — beats preference key |
| `ConfigRefreshMinutes` | REG_DWORD | Minutes between checks, 5 to 1440 — beats the document's `refreshMinutes` |
