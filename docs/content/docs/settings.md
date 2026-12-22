---
title: Settings, logs and support
linkTitle: Settings and logs
description: Change app-wide options, open the logs and copy details for support.
group: Using DriveLink
weight: 120
---
## Settings

{{< shot src="settings" alt="Settings window" >}}

| Setting | What it does |
|---|---|
| **Startup with Windows** | Starts DriveLink when you sign in. |
| **Show hidden files (dot-files)** | Shows or hides files that start with a dot on all drives. A connection can [use its own choice](/docs/advanced#hide-dot-files), and IT can hide them for everyone. |
| **Keep logs for** | 3, 7, 14 or 30 days. The default is 7. |
| **Diagnostics** | **View Logs** opens the log folder. |

**Cancel** undoes changes made since you opened the window.

## Logs

Logs are in `%AppData%\DriveLink\Logs` and stay on your PC. They record connections and errors, including connection names, hosts and usernames. They don't include passwords, passphrases or keys.

## Get details for support

1. Select the connection you need help with.
2. Choose **About**, then **Copy Details**.
3. Paste the result into your message.

{{< shot src="about" alt="About window with version, support details and licence information" >}}

The details include your DriveLink, Windows and WinFsp versions, the selected connection's settings, and recent log entries.

{{< note warning >}}
Passwords are removed, but hosts and usernames are not. Read the text before posting it in public.
{{< /note >}}
