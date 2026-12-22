---
title: Advanced settings
description: Make a drive read-only, rename it, or adjust caching, timeouts and hidden files.
group: Using DriveLink
weight: 90
---
Edit a connection and open **Advanced**. Changes apply the next time you connect.

{{< shot src="advanced" alt="Advanced section with read-only, volume label, cache duration and timeouts" >}}

| Setting | What it does | Default |
|---|---|---|
| **Mount read-only** | Blocks saving, deleting, renaming and any other change from this PC. | Off |
| **Volume label** | The drive's name in Explorer. | The display name |
| **Cache duration** | How long DriveLink reuses folder and file details before asking the server again, from 0 to 300 seconds. | 15 |
| **Connect timeout** | How long to wait for the server to answer, from 1 to 300 seconds. | 15 |
| **Operation timeout** | How long to wait for a file operation, from 5 to 600 seconds. | 30 |
| **Dot files** | Show or hide files that start with a dot, such as `.profile`. | Use system setting |

## Choose a cache duration

A longer cache makes browsing faster, but changes made by other people take longer to appear. Use a low number for a folder that others change often.

## Hide dot files

Linux servers use names that start with a dot for hidden files. **Use system setting** follows the choice in [Settings](/docs/settings). When dot files are hidden, you also can't open or create them through the drive.
