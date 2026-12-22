---
title: Deploy DriveLink
linkTitle: Deployment
description: Install silently with Intune, Configuration Manager or a script.
group: For IT
weight: 140
---
DriveLink installs once per PC, for all users. Each [release](https://github.com/cyclonesoftware/DriveLink/releases) has these files:

| File | Use |
|---|---|
| `DriveLink-<version>-setup.exe` | Installs WinFsp if it's missing, then DriveLink. |
| `DriveLink-<version>.msi` | Installs DriveLink only. Install WinFsp first. |
| `DriveLink-<version>-deployment.zip` | Group Policy templates, a configuration template and the signing script. |

## Install silently

```powershell
.\DriveLink-2026.12.21-setup.exe /install /quiet /norestart
```

If WinFsp is already installed, you can use the MSI:

```powershell
msiexec /i DriveLink-2026.12.21.msi /qn /norestart
```

## Remove silently

```powershell
.\DriveLink-2026.12.21-setup.exe /uninstall /quiet /norestart
```

WinFsp stays installed.

## Intune

Package the setup program as a **Win32 app** with the [Win32 Content Prep Tool](https://github.com/microsoft/Microsoft-Win32-Content-Prep-Tool). Use the install and uninstall commands above and set the install behaviour to **System**.

For the detection rule, use the registry:

| Setting | Value |
|---|---|
| Key path | `HKEY_LOCAL_MACHINE\SOFTWARE\DriveLink` |
| Value name | `InstalledVersion` |
| Detection method | String comparison, equals the MSI version, such as `26.12.21` |

## Upgrade

Install the new version the same way. It replaces the old one. DriveLink won't install an older version over a newer one.

## After installing

Give users their connections with [managed configuration](/docs/managed-configuration), and set the name and support link they see with [Group Policy](/docs/group-policy).

{{< note warning >}}
DriveLink is in beta and its installers aren't code-signed. Test installing, upgrading and removing it on a few PCs before a wider rollout.
{{< /note >}}
