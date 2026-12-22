---
title: Group Policy and branding
linkTitle: Group Policy
description: Control DriveLink on your PCs, and show your organisation's name and support link.
group: For IT
weight: 160
---
## Add the templates

Copy these files from the deployment zip to `C:\Windows\PolicyDefinitions`, or to your domain's Central Store:

- `DriveLink.admx`
- `en-US\DriveLink.adml`

The settings appear under **Computer Configuration > Administrative Templates > DriveLink**.

## Policies

Policies are stored in `HKLM\SOFTWARE\Policies\DriveLink`.

| Policy | Registry value | What it does |
|---|---|---|
| **Application display name** | `AppName` | Changes the name in the window title, tray and **About**. |
| **About dialog text** | `AboutText` | Replaces the description in **About**. |
| **Support URL** | `SupportUrl` | Adds a support link to **About**. |
| **Application icon path** | `AppIcon` | Uses your own `.ico` file for the tray icon. |
| **Hide Linux dot-files on mounted drives** | `HideDotFiles` | Hides files that start with a dot. If it isn't enabled, each user's own setting applies. |
| **Managed configuration address** | `ConfigUrl` | Where to get the [signed configuration](/docs/managed-configuration). |
| **Configuration signing keys** | `ConfigSigningKeys` | The public keys DriveLink accepts. |
| **Configuration refresh interval** | `ConfigRefreshMinutes` | Minutes between checks, from 5 to 1440. |

A policy wins over the same setting in the managed configuration.

## Show your organisation's name

{{< shot src="about-branded" alt="About window showing a custom name, description and support link" caption="**About** with a custom name, description and support link." >}}

Without Group Policy, set the same branding values from an administrator's 64-bit PowerShell window:

```powershell
$key = 'HKLM:\SOFTWARE\DriveLink'
New-Item $key -Force | Out-Null
Set-ItemProperty $key AppName 'Contoso Drive Mapper'
Set-ItemProperty $key AboutText 'SFTP drive mapping managed by Contoso IT.'
Set-ItemProperty $key SupportUrl 'https://helpdesk.example.com'
```

Restart DriveLink to see the changes. The copyright notices in **About** stay in place, as the [licence](/open-source) requires.
