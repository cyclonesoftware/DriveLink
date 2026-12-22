---
title: Manage connections
description: Add, edit, copy and delete connections, and understand what each status means.
group: Using DriveLink
weight: 30
---
Each server has a card in the main window. Select a card, then use the buttons on the right. You can also right-click a card for the same actions.

{{< shot src="context-menu" alt="Right-click menu with Edit, Duplicate and Delete" >}}

## Edit a connection

Choose **Edit connection**, make your changes and choose **Save**. If the drive is connected, disconnect and connect again to use the new settings.

## Duplicate a connection

**Duplicate** opens a copy for you to change before saving, which is useful for a second folder on the same server. The copy:

- keeps the server, sign-in and [advanced settings](/docs/advanced)
- picks its drive letter automatically
- has **Auto Connect** turned off.

A copy of a connection that IT manages belongs to you, and doesn't include saved passwords.

## Delete a connection

{{< note warning >}}
**Delete** removes the connection straight away, without asking you to confirm. It also disconnects the drive. Files on the server aren't affected.
{{< /note >}}

## What the status means

| Status | Meaning |
|---|---|
| **Disconnected** | Ready to connect. |
| **Ready - will ask** | You'll be asked for your password or passphrase when you connect. |
| **Credentials needed** | IT set up this connection and it needs [your username and password](/docs/managed-connections). |
| **Connecting…** | DriveLink is signing in. |
| **Connected** | The drive is available. |
| **Reconnecting…** | The connection dropped and DriveLink is [trying again](/docs/mounting#if-the-connection-drops). |
