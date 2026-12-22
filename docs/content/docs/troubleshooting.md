---
title: Troubleshooting
description: Fix common problems with connecting, drives and files.
group: Help
weight: 170
---
Start with [Test Connection](/docs/test-connection). It shows which step is failing.

## "WinFsp is not installed or could not be loaded"

Install WinFsp from [winfsp.dev](https://winfsp.dev/), or run the DriveLink setup program again. Then connect again.

## "Could not reach" the server

Check the host and port, and connect to your VPN if the server needs one. Some servers temporarily block a PC after several failed sign-ins, so wait a few minutes before you try again.

## "Authentication failed"

Check your username and password. If you use a key, make sure its public key is in `~/.ssh/authorized_keys` on the server.

## "The server host key does not match"

Don't connect until you know why it changed. See [Check a server's identity](/docs/host-keys#if-the-key-changes).

## The drive opens but is empty

Check **Remote path**. A dot (`.`) opens your home folder, and `/` opens the top of the server. If files that start with a dot are missing, check the [dot files setting](/docs/advanced#hide-dot-files).

## A file someone else changed looks old

DriveLink remembers file details for a short time. Wait for the [cache duration](/docs/advanced#choose-a-cache-duration) to pass, then press **F5** in Explorer.

## My drive didn't connect at startup

Check that both settings in [Start automatically](/docs/startup) are on, and that the connection isn't set to **Ask me every time**.

## I can't find the window

DriveLink is probably in the system tray. Select the arrow near the clock to see hidden icons, then select DriveLink.

## Still stuck?

Search or open an [issue on GitHub](https://github.com/cyclonesoftware/DriveLink/issues), and include the [support details](/docs/settings#get-details-for-support). Report security problems privately, using **Report a vulnerability** on the repository's **Security** tab.
