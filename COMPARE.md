# DriveLink vs SSHFS-Win Manager — Full Comparison

> Last updated: 2026-06-25

This document provides a full feature, security, performance, and architecture
comparison between **DriveLink** and **SSHFS-Win Manager**, the most widely used
open-source SFTP drive mapper for Windows.

---

## Table of Contents

1. [Technology Stack](#1-technology-stack)
2. [Core Functionality](#2-core-functionality)
3. [Authentication & Security](#3-authentication--security)
4. [Performance & Reliability](#4-performance--reliability)
5. [Enterprise & IT Management](#5-enterprise--it-management)
6. [Installation & Deployment](#6-installation--deployment)
7. [User Interface](#7-user-interface)
8. [Architecture](#8-architecture)
9. [Known Gaps](#9-known-gaps)
10. [Summary](#10-summary)
11. [Migration Notes](#11-migration-notes)

---

## 1. Technology Stack

| | SSHFS-Win Manager | DriveLink |
|---|---|---|
| **UI framework** | Electron + Vue.js (Chromium) | Native WPF (.NET 8) |
| **Language** | JavaScript / Vue | C# |
| **SFTP implementation** | Shells out to `sshfs-win.exe` (native C child process) | SSH.NET in-process |
| **File system driver** | WinFsp (via sshfs-win) | WinFsp (via winfsp.net) |
| **Memory footprint** | ~150–400 MB (Chromium + Node.js runtime) | ~30–80 MB |
| **Startup time** | Slow (Chromium bootstrap) | Fast |
| **Installer package size** | ~100–200 MB (Electron runtime bundled) | ~60–80 MB (self-contained .NET 8) |
| **Active maintenance** | Latest GitHub release shown as v1.3.1 from 2021-09-28 | Actively developed |

### Why this matters

SSHFS-Win Manager is essentially a **Chromium browser window** acting as a GUI
wrapper around a command-line tool. It constructs a command line, spawns
`sshfs-win.exe` as a child process, and has limited control over what happens
inside it.

DriveLink implements the entire SFTP-to-drive-letter stack **in-process**:
SSH.NET handles the SSH/SFTP protocol, and WinFsp exposes the virtual file
system to Windows — all without spawning any external processes.

---

## 2. Core Functionality

| Feature | SSHFS-Win Manager | DriveLink |
|---|---|---|
| SFTP → Windows drive letter | ✅ | ✅ |
| Multiple simultaneous connections | ✅ | ✅ |
| Auto-connect on startup | ✅ Global toggle only | ✅ Per-connection toggle |
| Drive letter — auto assign | ✅ | ✅ |
| Drive letter — manual select | ✅ | ✅ |
| Custom remote root path | ✅ | ✅ |
| Custom volume label | ❌ | ✅ |
| System tray management | ✅ | ✅ |
| Quick connect/disconnect from tray | ✅ | ✅ |
| Open in Explorer from tray | ✅ | ✅ |
| SSH key pair generation | ❌ | ✅ RSA 4096-bit, OpenSSH format |
| Duplicate connections | ✅ | ✅ |
| Connection test / diagnostics | ✅ Debug log | ✅ Test connection with step-by-step diagnostics |
| Local support bundle | ✅ Connection debug log | ✅ Redacted logs + copyable support details |
| Read-only mount option | Via raw SSHFS option | ✅ Advanced option |
| Per-connection cache / timeout controls | Via raw SSHFS options | ✅ Advanced option |
| IT-managed system connections | ❌ | ✅ |
| Per-user credentials on system connections | ❌ | ✅ |
| "Credentials needed" state indicator | ❌ | ✅ |
| First-run guided experience | ❌ | ✅ Main window auto-opens |

### Notable DriveLink advantages

- **Per-connection auto-connect** — SSHFS-Win Manager forces a global all-or-nothing
  startup behaviour. DriveLink lets users independently toggle auto-connect for each
  connection, which matters when some servers are available from the office but not
  remotely.

- **Built-in key generation** — Users can generate an RSA 4096-bit OpenSSH key pair
  directly in the app, complete with correct file permissions (`600` equivalent via
  Windows ACL). No need to install PuTTYgen or a standalone SSH client.

- **Custom volume label** — The mounted drive shows a meaningful name in Explorer
  (e.g., "Production Files") rather than a bare drive letter.

---

## 3. Authentication & Security

| | SSHFS-Win Manager | DriveLink |
|---|---|---|
| Password authentication | ✅ | ✅ |
| SSH private key authentication | ✅ (OpenSSH + PuTTY .ppk) | ✅ (OpenSSH only) |
| Key passphrase support | ✅ | ✅ |
| Ask for password/passphrase at connect time | ✅ | ✅ |
| Password storage | ⚠️ Plaintext or Base64 in JSON | ✅ DPAPI encrypted |
| Passphrase storage | ⚠️ Plaintext in JSON | ✅ DPAPI encrypted |
| Credential encryption scope | None | Current Windows user + machine |
| Credentials portable to another machine | ✅ (insecure) | ❌ (by design — DPAPI bound) |
| Admin can read user passwords from file | ✅ Trivially | ❌ DPAPI prevents this |
| Passwords exposed via process arguments | ⚠️ Possible (CLI pass-through) | ✅ In-process only |
| System config isolated from user credentials | ❌ | ✅ |
| SSH host-key pinning | Depends on SSHFS/OpenSSH config | ✅ Per-connection fingerprint trust |
| Host-key mismatch guidance | Raw SSH/client behavior | ✅ Blocks connection and shows trusted/received fingerprints |

### DPAPI encryption

DriveLink uses Windows **Data Protection API** (`ProtectedData.Protect` with
`DataProtectionScope.CurrentUser`) for all stored passwords and key passphrases.
The encrypted blob in `user.json` is cryptographically tied to the Windows user
account and machine — it cannot be decrypted by any other user, on any other
machine, or by reading the file directly.

SSHFS-Win Manager stores credentials in plaintext or Base64 (which is not
encryption) in its configuration JSON. Any user or process with read access to
`%AppData%\sshfs-win-manager\` can recover all stored passwords immediately.

### Key format compatibility

DriveLink currently supports **OpenSSH format keys only** (the standard
`-----BEGIN OPENSSH PRIVATE KEY-----` format). SSHFS-Win Manager also accepts
PuTTY `.ppk` format keys.

Users migrating from SSHFS-Win Manager who use `.ppk` keys will need to convert
them to OpenSSH format using PuTTYgen:
`Conversions → Export OpenSSH key`.

---

## 4. Performance & Reliability

| | SSHFS-Win Manager | DriveLink |
|---|---|---|
| Underlying SSH implementation | libssh2 (native C) | SSH.NET (.NET managed) |
| Bulk large-file transfer speed | ⚡ Faster (native C) | Slightly slower |
| Explorer metadata browsing | Average | ✅ Significantly faster |
| Attribute cache (app-level) | ❌ | ✅ Per-connection TTL |
| Lazy file handle opening | ❌ | ✅ Eliminates redundant SSH round-trips |
| Directory listing | Blocking | ✅ Lazy enumeration |
| Connection / operation timeouts | Via raw SSHFS options | ✅ Per-connection controls |
| Error recovery (crash/hang) | ⚠️ Child process — limited | ✅ In-process exception handling |
| User-friendly auth error messages | ❌ Raw stderr output | ✅ Parsed to readable messages |
| Reconnect on network drop | ❌ | ❌ (manual disconnect/reconnect) |

### Performance notes

SSHFS-Win Manager uses **libssh2** (a native C library), which has higher
raw throughput for sequential bulk transfers. If your primary use case is
large file uploads or downloads, the native implementation will be faster.

For **typical enterprise usage** — opening Office documents, browsing project
folders, editing files — DriveLink's attribute cache and lazy handle opening
produce a noticeably more responsive experience. Without caching, every
Explorer thumbnail, file property query, or directory refresh triggers separate
SSH round-trips. DriveLink eliminates most of these.

| Scenario | SSHFS-Win Manager | DriveLink |
|---|---|---|
| Browse folder with 500 files | Many sequential SSH_FXP_STAT calls | Attributes pre-warmed from listing |
| Open file metadata in Explorer | SSH round-trip every time | Served from per-connection cache |
| Copy 10 GB file | Faster | Slightly slower |
| SSH connection drops mid-session | Process may hang | Exception caught, error surfaced |

---

## 5. Enterprise & IT Management

This is the area of greatest differentiation. SSHFS-Win Manager has **no
enterprise features** — it was built for individual developers. DriveLink was
designed from the ground up for managed enterprise environments.

| Feature | SSHFS-Win Manager | DriveLink |
|---|---|---|
| IT-managed server connections (signed managed configuration) | ❌ | ✅ |
| Users cannot modify server host/port/path | ❌ | ✅ `IsSystem` lock |
| Central, signed config over HTTPS, file share or GPO file deployment | ❌ | ✅ |
| GPO registry branding | ❌ | ✅ `HKLM\SOFTWARE\DriveLink` |
| Custom app name (white-label) | ❌ | ✅ `AppName` registry value |
| Custom tray icon | ❌ | ✅ `AppIcon` registry value |
| Custom About text | ❌ | ✅ `AboutText` registry value |
| Custom support URL | ❌ | ✅ `SupportUrl` registry value |
| User can adjust drive letter for system connections | ❌ | ✅ `AllowDriveLetterOverride` flag |
| Per-user credentials for shared connections | ❌ | ✅ `UserCredential` per profile |
| Startup for all users (HKLM Run) | ❌ | ✅ |
| Per-user startup override (HKCU Run) | ❌ | ✅ |

### System / User config split

DriveLink separates configuration into two layers:

```
Signed managed configuration          ← IT-controlled (HTTPS, file share or %ProgramData%)
%AppData%\DriveLink\user.json         ← User-controlled (personal connections + overrides)
```

IT defines the SFTP **server endpoints** (host, port, remote path). Users supply
their own **credentials** (username, password or SSH key). Neither can interfere
with the other's data.

### GPO deployment workflow

```
Computer Configuration
  → Preferences
    → Windows Settings
      → Files
        → signed system.json → %ProgramData%\DriveLink\system.json
    → Registry
      → HKLM\SOFTWARE\DriveLink\AppName    = "Your Company Drive Mapper"
      → HKLM\SOFTWARE\DriveLink\AboutText  = "..."
      → HKLM\SOFTWARE\DriveLink\SupportUrl = "https://helpdesk.yourcompany.com"
      → HKLM\SOFTWARE\DriveLink\AppIcon    = "C:\Assets\icon.ico"
```

---

## 6. Installation & Deployment

| | SSHFS-Win Manager | DriveLink |
|---|---|---|
| Installer type | Basic NSIS / zip extract | WiX v4 MSI + Burn bootstrapper |
| WinFsp auto-install | ❌ Manual prerequisite | ✅ Bundled, silently chained |
| WinFsp detection (32-bit + 64-bit registry) | N/A | ✅ Both hives checked |
| Silent install | ❌ | ✅ `/install /quiet /norestart` |
| Per-machine install | ❌ Per-user only | ✅ `Scope="perMachine"` |
| Upgrade handling | Manual uninstall/reinstall | ✅ `MajorUpgrade` (automatic) |
| Downgrade protection | ❌ | ✅ |
| Managed configuration survives upgrades | N/A | ✅ |
| SCCM / Intune Win32 app | ❌ | ✅ |
| Start Menu shortcut | ❌ | ✅ |
| Add/Remove Programs entry | Basic | ✅ With icon and support URL |

### Silent enterprise deployment

```powershell
# Full install (WinFsp + DriveLink, no UI)
DriveLink.Bundle.exe /install /quiet /norestart

# MSI only (when WinFsp already present)
msiexec /i DriveLink.Installer.msi /qn /norestart
```

---

## 7. User Interface

| | SSHFS-Win Manager | DriveLink |
|---|---|---|
| Theme | Light only | ✅ Full dark theme |
| Rendering | Chromium (web) | ✅ Native WPF (hardware-accelerated) |
| Connection status — color-coded | ❌ | ✅ Green/amber/blue/grey |
| "Credentials needed" indicator | ❌ | ✅ Amber badge |
| Per-connection auto-connect toggle | ❌ | ✅ |
| SYSTEM badge on IT-managed connections | ❌ | ✅ |
| Drive letter displayed per connection | ❌ | ✅ |
| Drive letter selection — pill buttons | ❌ | ✅ |
| Settings window | Basic | ✅ Dark-themed, startup toggle |
| About window | Basic | ✅ Branded, version, support URL |
| First-run auto-open | ❌ | ✅ |
| Connection test button | ✅ Debug tool | ✅ Test from editor or credentials dialog |
| Host-key management UI | ❌ | ✅ Trusted fingerprint shown/resettable |
| Support details action | ❌ | ✅ Copy redacted support details |

---

## 8. Architecture

### SSHFS-Win Manager

```
Electron (Chromium + Node.js)
  └── Vue.js UI
        └── spawn: sshfs-win.exe [host] [remote] [drive:] [options]
              └── libssh2 (native C)
                    └── WinFsp kernel driver
```

- UI process and SFTP process are **separate** — if sshfs-win.exe hangs, the UI
  has no way to recover it cleanly.
- Credentials may pass through **command-line arguments**, which are visible in
  process listings.
- Error messages come from **stderr parsing** — fragile and often unhelpful.
- No attribute caching — every Explorer interaction generates SSH round-trips.

### DriveLink

```
WPF (.NET 8)
  ├── ConfigMergeService (signed managed config + user.json → MergedConnections)
  ├── BrandingService    (HKLM registry → AppName, AppIcon, AboutText)
  ├── MountService
  │     └── SftpFileSystem (FileSystemBase — WinFsp callback interface)
  │           ├── SSH.NET SftpClient (SFTP protocol, in-process)
  │           ├── Attribute cache (per-connection TTL, pre-warmed from listings)
  │           └── Lazy file handle opening
  └── TrayService        (system tray icon + context menu)
```

- Everything runs **in-process** — full exception handling and clean lifecycle.
- Credentials passed directly to SSH.NET in memory — never touch a command line.
- Attribute cache and lazy handles eliminate unnecessary SSH round-trips.
- `MountStateChanged` event propagates live status to all UI bindings.

---

## 9. Known Gaps

These are areas where DriveLink is behind or has room to improve:

| Gap | Severity | Detail |
|---|---|---|
| OpenSSH keys only (no `.ppk`) | Medium | Users with PuTTY keys must convert via PuTTYgen (`Conversions → Export OpenSSH key`). In-app conversion is a future option. |
| No auto-reconnect on network drop | Medium | If a VPN disconnects, the mounted drive goes dead. The user must manually disconnect and reconnect. |
| No raw SSHFS option passthrough | Medium | DriveLink exposes common advanced settings, but not every low-level SSHFS flag. Users with unusual SSHFS command lines may need a compatibility review. |
| Volume size reports placeholder values | Low | SFTP protocol doesn't expose real disk usage, so DriveLink reports 1 TB / 512 GB free. Same limitation applies to SSHFS-Win Manager. |
| No bulk transfer progress indicator | Low | Large directory listings or file copies appear to hang in Explorer. A background progress mechanism would help. |
| Bulk large-file transfer speed | Low | SSH.NET (managed .NET) is slower than libssh2 (native C) for sequential high-throughput transfers. Acceptable for typical office file usage; noticeable for large media/backup operations. |

---

## 10. Summary

| Category | Winner | Notes |
|---|---|---|
| Core SFTP functionality | Tie | Both map SFTP to drive letters reliably |
| Security & credential protection | **DriveLink** | DPAPI encryption vs. plaintext storage |
| Performance (bulk transfers) | SSHFS-Win Manager | Native C libssh2 outperforms SSH.NET |
| Performance (Explorer browsing) | **DriveLink** | Attribute cache + lazy handles |
| Enterprise / IT management | **DriveLink** | No competition — SSHFS-Win Manager has none |
| Installation & deployment | **DriveLink** | MSI, silent install, auto-WinFsp, Intune-ready |
| Resource usage | **DriveLink** | 30–80 MB vs. 150–400 MB (Electron) |
| Startup time | **DriveLink** | Native vs. Chromium bootstrap |
| SSH key compatibility | SSHFS-Win Manager | Also accepts PuTTY `.ppk` format |
| Active development | **DriveLink** | SSHFS-Win Manager's latest GitHub release is shown as v1.3.1 from 2021-09-28 |
| Architecture reliability | **DriveLink** | In-process vs. child process |

**DriveLink is the better choice for any managed or enterprise Windows
environment.** SSHFS-Win Manager retains an edge only for bulk large-file
transfer throughput and PuTTY key compatibility.

---

## 11. Migration Notes

For users or IT teams moving from SSHFS-Win Manager to DriveLink:

### Connection settings
Connection settings (host, port, remote path) must be recreated — there is no
automatic import from SSHFS-Win Manager's `connections.json`. The fields map
directly: host → host, port → port, remote path → remote path.

Recommended migration sequence:

1. Create the equivalent DriveLink connection.
2. Choose password or private-key authentication.
3. If you do not want DriveLink to save the secret, choose **Ask when connecting**.
4. Click **Test Connection** and verify the received SSH host-key fingerprint.
5. Save and mount the connection.
6. Enable per-connection **Auto Connect** only after the manual mount works.
7. Use **Copy Support Details** if IT needs a redacted report during rollout.

### SSH key conversion
If users have PuTTY `.ppk` private keys:

1. Open **PuTTYgen**
2. Load the `.ppk` file (`File → Load private key`)
3. `Conversions → Export OpenSSH key`
4. Save as `id_rsa` (no extension, or `.pem`)
5. Point DriveLink's key path to the new file

### WinFsp
If SSHFS-Win Manager was installed, **WinFsp is already present** on the machine.
DriveLink's installer will detect it and skip the WinFsp installation step.

### Coexistence
DriveLink and SSHFS-Win Manager can run on the same machine simultaneously,
as they share the WinFsp driver but manage their own mount sessions independently.
Drive letters must not overlap.

### Advanced SSHFS flags
DriveLink exposes common advanced behaviors directly: read-only mounts, cache
duration, connection timeout, operation timeout, dot-file visibility, and volume
label. If an existing SSHFS-Win Manager connection depends on a specialized raw
SSHFS command-line option, validate that workflow before migrating that connection.
