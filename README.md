# DriveLink

[![License: AGPL v3](https://img.shields.io/badge/License-AGPL_v3-blue.svg)](LICENSE)

Map remote SFTP servers as Windows drive letters — browse them in Explorer, open files
in any application, and have them available every time you log in.

---

## What it does

DriveLink sits in your system tray and lets you connect to any SFTP server as a lettered
drive (e.g. `P:\`).  Once mounted, the drive behaves like any other — drag and drop,
save-as dialogs, and command-line tools all work normally.

- **Password or SSH key authentication** — use an existing key or generate a new 4096-bit
  RSA pair directly from the app
- **Multiple connections** — add as many servers as you need, each on its own drive letter
- **Auto-connect** — optional per-connection setting to mount automatically at startup
- **Runs silently** — starts to the system tray; the main window opens only when you need it

---

## Why DriveLink instead of SSHFS-Win Manager?

SSHFS-Win Manager is a useful open-source GUI for SSHFS-Win. DriveLink is built for
people and IT teams who want the same basic outcome, an SFTP server as a Windows drive
letter, with stronger Windows-native security, deployment, and support workflows.

| Need | DriveLink approach |
|---|---|
| Safer saved secrets | Passwords and key passphrases are encrypted with Windows user-scope DPAPI instead of being stored as readable text. |
| Server identity checks | SSH host-key fingerprints can be pinned, tested, reset, and pre-seeded by IT. |
| Easier first install | The bundle installer can install WinFsp for users during setup. |
| Day-to-day desktop use | Native tray app, per-connection auto-connect, duplicate connection, test connection, and Explorer-focused diagnostics. |
| Enterprise rollout | System connections, registry/GPO/Intune deployment, remote config URL, branding, and support contact customization. |
| Troubleshooting | Redacted logs and copyable support details are available from the main window. |

The honest tradeoff: SSHFS-Win Manager exposes raw SSHFS command-line options and supports
some SSHFS-specific workflows DriveLink does not expose yet. DriveLink now covers common
advanced settings such as read-only mounts, cache duration, timeouts, custom volume labels,
and dot-file behavior, but some highly specific SSHFS flags may still require SSHFS-Win
Manager or command-line SSHFS.

### Moving from SSHFS-Win Manager

1. Create a new DriveLink connection with the same host, port, and remote path.
2. Choose password or private-key authentication. PuTTY `.ppk` keys (v2 and v3) work
   directly — just browse to the file; no PuTTYgen export needed.
3. Click **Test Connection** and verify the received SSH host-key fingerprint.
4. Save the connection and mount it.
5. Enable **Auto Connect** for the connections that should mount when DriveLink starts.
6. Use **Copy Support Details** if IT needs a redacted troubleshooting report.

---

## Requirements

- Windows 10 or 11 (64-bit)
- [WinFsp](https://winfsp.dev/) — free, open-source kernel driver that powers the drive
  mounting; the installer handles this automatically

---

## Installation

Download the latest installer from the [Releases](../../releases) page and run it.
The installer will prompt to install WinFsp if it is not already present.

For a **silent install** (no UI):

```cmd
DriveLink.Bundle.exe /install /quiet /norestart
```

---

## Documentation site

The user documentation is a [Hugo](https://gohugo.io/) site in `docs/`. Only
`docs/content/` is published; the specs, decisions and plans beside it are not.

```powershell
hugo server --source docs
```

`hugo --source docs` writes the site to `docs/public/`. Broken internal links and
missing screenshots fail the build. Cover server addresses, usernames, fingerprints and
file names in new screenshots.

---

## Building from source

The app, the WiX v4 installer (`Installer/`), Group Policy templates and deployment
guide (`deploy/`), and the conformance harness (`tests/DriveLink.Conformance/`) all
live in this repository.

### Prerequisites

| Requirement | Notes |
|---|---|
| [.NET 10 SDK 10.0.405 or a newer 10.0 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) | `global.json` asks for 10.0.405 and rolls forward to newer 10.0 feature bands. `scripts\check.ps1` requires exactly 10.0.405. A self-contained publish refuses any SDK that bundles a .NET runtime older than 10.0.16 (System.Text.Json advisories). See [local SDK setup](docs/plans/net10-migration.md#using-the-verified-local-sdk). |
| WiX v4 toolset | Only for the installer: `dotnet tool install -g wix`. The WiX SDK and extensions restore from NuGet on build. WiX compatibility with the .NET 10 publish is unverified. |
| [WinFsp](https://winfsp.dev/) | Installed on the build machine to run or verify mounts. |

### Run the app (dev)

```powershell
dotnet run --project DriveLink.csproj
```

### Publish the app only

```powershell
dotnet publish DriveLink.csproj -c Release -r win-x64 --self-contained -o publish\
```

`publish\DriveLink.exe` is self-contained for Windows x64 and requires WinFsp. A
successful build does not establish Windows, WinFsp or mounting compatibility; verify
in a disposable environment.

### Build the MSI

Building the MSI publishes the app first (self-contained `win-x64`) via a `BeforeBuild`
target:

```powershell
dotnet build Installer\DriveLink.Installer.wixproj -c Release
```

Output: `Installer\bin\Release\en-US\DriveLink.Installer.msi`, plus branded ADMX/ADML
under `Installer\bin\Release\deploy\`.

### Build the full installer (bundle)

The bundle is a WiX Burn bootstrapper that chains WinFsp and the DriveLink MSI into one
`.exe`. Build it after the MSI:

```powershell
dotnet build Installer\DriveLink.Bundle.wixproj -c Release
```

Output: `Installer\bin\Release\DriveLink.Bundle.exe`.

On first build, the bundle downloads the unmodified WinFsp MSI from the
[WinFsp releases](https://github.com/winfsp/winfsp/releases) and fails unless its
SHA-256 matches the value pinned in `Installer/DriveLink.Bundle.wixproj`. The file is
git-ignored. To upgrade WinFsp, update the version, tag and hash there, `SourceFile` in
`Installer/Bundle.wxs`, and the `winfsp.net` package in `DriveLink.csproj`.

### Branding at build time

Both WiX projects accept `AppName` / `AppUrl` overrides to white-label the installer,
shortcuts, Programs-and-Features entry and the generated ADMX templates. Pass the same
values to both builds:

```powershell
dotnet build Installer\DriveLink.Installer.wixproj -c Release -p:AppName="Contoso Drive Mapper" -p:AppUrl="https://helpdesk.contoso.com"
dotnet build Installer\DriveLink.Bundle.wixproj    -c Release -p:AppName="Contoso Drive Mapper" -p:AppUrl="https://helpdesk.contoso.com"
```

Without rebuilding, administrators can change the displayed name and support link through
Group Policy or the registry; see the [deployment guide](deploy/README.md).
A rebranded build distributed under a non-open-source license is no longer covered by
the WinFsp FLOSS exception; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

### Checks

```powershell
pwsh -NoProfile -File .\scripts\check.ps1
```

The partial check builds the app and conformance harness, runs the isolated
importer/key/host-identity tests, the acceptance fixtures, a narrow SSH.NET dependency
audit, C# style checks and XML/JSON syntax checks of the installer and deployment
files. It stays nonzero while existing style violations and other listed gaps are open;
see [security behavior and verification limits](docs/sshnet-security.md). Live mount
tests are in the [conformance harness](tests/DriveLink.Conformance/README.md).

GitHub Actions ([ci.yml](.github/workflows/ci.yml)) runs these stages for every pull
request and push to `master`, except that C# style is report-only for now. It also
refuses high or critical NuGet advisories and builds the MSI and setup bundle, which it
keeps for 14 days. It installs, upgrades and removes them on the runner
([test-installer.ps1](scripts/test-installer.ps1)), but does not mount a drive.

### Releasing

1. Update the version fields below and `CHANGELOG.md`, and merge to `master`.
2. Tag that commit `v` plus the app version, for example `v2026.12.21`, and push the tag.
3. [release.yml](.github/workflows/release.yml) checks the tag, runs CI and creates a
   **draft** release with the setup program, MSI, deployment files and SHA-256 sums.
4. Install and test the draft on a real machine, then publish it on GitHub.

The installers are not code-signed, so Windows SmartScreen warns about them.

### Version sync

The product version is `<Version>` in [`DriveLink.csproj`](DriveLink.csproj). The
current value is `2026.12.21`, a calendar version `YYYY.MM.DD`. The About window and
support details show the assembly form, without leading zeros.

Windows Installer `ProductVersion` is `major.minor.build`, with major and minor at most
255 and build at most 65535, so the year cannot be the MSI major. The MSI and bundle use
`(year - 2000).month.day`; for `2026.12.21` that is `26.12.21`. Keep it in sync in:

- [`Installer/Package.wxs`](Installer/Package.wxs) `Package/@Version`
- [`Installer/Bundle.wxs`](Installer/Bundle.wxs) `Bundle/@Version`
- [`Installer/DriveLink.Installer.wixproj`](Installer/DriveLink.Installer.wixproj)
- [`Installer/DriveLink.Bundle.wixproj`](Installer/DriveLink.Bundle.wixproj)

Also update the app version expected by
[`scripts/test-net10-migration.ps1`](scripts/test-net10-migration.ps1).

`scripts/check-release-version.ps1` fails when they disagree.

CI tests install, upgrade and uninstall. Mounting with the installed build is a manual check.

---

## Getting started

1. The app starts in the system tray — look for the DriveLink icon near the clock.
2. Right-click the tray icon and choose **Open** (or it opens automatically on first run).
3. Click **Add Connection** and fill in your server details.
4. Click the toggle next to a connection to mount it as a drive letter.

---

## SSH key authentication

In the **Edit Connection** dialog, choose **Private Key** as the auth method, then either:

- **Browse** to an existing private key file (OpenSSH or PKCS#1 PEM format, e.g. `id_rsa`), or
- Click **Generate New Key Pair…** to create a fresh 4096-bit RSA pair:
  1. The **public key** is shown — paste it into `~/.ssh/authorized_keys` on the server.
  2. Choose where to save the **private key** (saved as PEM, restricted to your user account).
  3. The key path is automatically set in the connection editor.

Passphrase-protected keys are fully supported.

---

## Credential storage choices

For each connection, DriveLink can either save the secret encrypted in your Windows
profile or ask when you connect. Password connections prompt for the password when
set to **Ask when connecting**. Private-key connections keep the key path but prompt
for the key passphrase when needed.

Connections that require an interactive secret are skipped during silent auto-connect
startup so DriveLink never shows an unexpected password prompt in the background.

---

## SSH host key trust

DriveLink pins each server's SSH host key to help detect server impersonation.
On first successful test or connection, the server's `SHA256:` fingerprint is saved
with the connection. If the server later presents a different key, DriveLink blocks
the connection until you verify the new fingerprint.

In the connection editor or credentials dialog, use **Test Connection** to view the
trusted and received fingerprints. If your server was rebuilt or its SSH host key was
intentionally rotated, verify the new fingerprint with the server administrator, then
reset or replace the trusted host key in the dialog and save.

---

## Advanced connection options

The connection editor includes an **Advanced** section for power users and managed
deployments. Each connection can be mounted read-only, use a custom drive label,
tune cache and timeout behavior, and choose whether Linux dot-files are shown,
hidden, or inherited from the system default.

Read-only mounts block writes, deletes, renames, timestamp changes, and truncation
requests from Windows while still allowing normal browsing and file opens.

---

## Logs and support details

DriveLink keeps short-lived local diagnostic logs under your Windows profile at
`%AppData%\DriveLink\Logs`. Logs are designed for troubleshooting connection and mount
issues; they include connection names, hostnames, usernames, and status messages, but
not passwords, passphrases, encrypted secret blobs, or private key contents.

From the main window, use **View Logs** to open the log folder or **Copy Support Details**
to copy a redacted report with app version, Windows details, WinFsp detection, selected
connection settings, and recent log entries.

---

## About dialog

**Help → About** shows the app version and any support contact information set by your
IT department.

---

## Enterprise deployment

DriveLink is designed for managed environments:

- **Silent MSI / Bootstrapper** install with runtime branding via command-line property
- **Pre-configured system connections** deployed by IT — users see them automatically
- **Group Policy and Intune** integration for centrally managed settings

Group Policy ADMX templates, silent branding, system connection management and Intune
packaging are documented in the [Enterprise Deployment Guide](deploy/README.md).

---

---

## Contributing and security

Bugs and feature requests are welcome via [Issues](../../issues). See
[CONTRIBUTING.md](CONTRIBUTING.md), and report vulnerabilities privately as described in
[SECURITY.md](SECURITY.md).

This project uses AI assistance for tasks such as architecture planning, code review,
documentation and implementation support. All final code, design decisions and project
direction are by human maintainers.

---

## License

Copyright (C) 2026 Cyclone Software.

DriveLink is free software: you can redistribute it and/or modify it under the terms
of the [GNU Affero General Public License](LICENSE) as published by the Free Software
Foundation, version 3 (AGPL-3.0-only). It is distributed in the hope that it will be
useful, but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY
or FITNESS FOR A PARTICULAR PURPOSE. See the licence for details.

Commercial licences for use outside the AGPL terms are available from Cyclone Software.
Releases up to and including 2026.06.26 were published under PolyForm Perimeter 1.0.0.

DriveLink is built on [SSH.NET](https://github.com/sshnet/SSH.NET) and
[WinFsp](https://github.com/winfsp/winfsp). WinFsp - Windows File System Proxy,
Copyright (C) Bill Zissimopoulos. The installer redistributes WinFsp under its own
license; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
