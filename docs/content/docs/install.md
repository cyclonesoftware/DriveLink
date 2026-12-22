---
title: Install DriveLink
linkTitle: Install
description: Download the setup program, run it and open DriveLink from the system tray.
group: Get started
weight: 10
---
## What you need

- Windows 10 or 11, 64-bit.
- Administrator rights to install.
- An SFTP server you can sign in to.

DriveLink uses [WinFsp](https://winfsp.dev/) to create drives. The setup program installs WinFsp if your PC doesn't have it. You don't need to install .NET.

## Install

1. Open the [Releases page](https://github.com/cyclonesoftware/DriveLink/releases) and download the file ending in `-setup.exe`.
2. Run it, read the licence, select **I agree to the license terms and conditions** and choose **Install**.
3. Start **DriveLink** from the Start menu.

The main window opens the first time. After that, DriveLink starts in the system tray, near the clock. Select its icon to open the window.

{{< note warning >}}
**DriveLink is in beta.** The installers aren't code-signed yet, so Windows SmartScreen may warn you. Download them only from the Releases page, and keep a separate copy of important files.
{{< /note >}}

## Check your download

Each release has a `SHA256SUMS.txt` file. Run this command in the download folder and compare the result with the line for your file:

```powershell
Get-FileHash .\DriveLink-2026.12.21-setup.exe -Algorithm SHA256
```

## Upgrade

Exit DriveLink from the tray icon, then run the new setup program. It replaces the old version and keeps your connections.

If you're upgrading from 26.3.2 and use **Startup with Windows**, turn it off and on again afterwards, because the app's folder has changed.

## Uninstall

Open **Settings > Apps > Installed apps** in Windows, find **DriveLink** and choose **Uninstall**. WinFsp stays installed because other programs may use it. You can remove it from the same list.

Your connections stay in `%AppData%\DriveLink`. Delete that folder if you don't want to keep them.
