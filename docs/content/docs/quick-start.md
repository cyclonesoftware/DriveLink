---
title: Quick start
description: Add a server, test it and open it as a drive.
group: Get started
weight: 20
---
## 1. Add a connection

Choose **Add Connection** in the main window and fill in the details for your server.

{{< shot src="add-connection" alt="Connection window with a display name, host, port, username and remote path filled in" >}}

| Field | What to enter |
|---|---|
| **Display name** | Any name you'll recognise. |
| **Host** and **Port** | The server's name or IP address. The usual port is 22. |
| **Username** | Your account on the server. |
| **Authentication** | **Password** or **Private Key**. See [Passwords and keys](/docs/authentication). |
| **Remote path** | The folder to open. A single dot (`.`) opens your home folder on the server. |

## 2. Test it

Choose **Test Connection**. DriveLink signs in, checks the folder and shows each step. If a step fails, see [Test a connection](/docs/test-connection).

The first successful test also saves the server's key, so DriveLink can [recognise the server](/docs/host-keys) from then on.

## 3. Connect

Choose **Save**, then choose **Connect** on the new card. When the status turns green, the drive letter appears next to the server name.

{{< shot src="main-connected" alt="Main window with the first connection showing Connected and drive D" >}}

Select the folder button to open the drive in Explorer.
