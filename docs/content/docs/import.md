---
title: Import from SSHFS-Win Manager
linkTitle: Import connections
description: Bring your existing connections across without typing them again.
group: Using DriveLink
weight: 110
---
If you've used SSHFS-Win Manager on this PC, **Import from SSHFS-Win Manager…** appears in the main window.

1. Choose **Import from SSHFS-Win Manager…**.
2. Clear any connections you don't want.
3. Choose **Import Selected**.

{{< shot src="import" alt="Import window listing three connections with check boxes" >}}

Passwords aren't imported. SSHFS-Win Manager doesn't encrypt them, so DriveLink leaves them alone and asks for yours when you connect. To save it encrypted, edit the connection and choose [Remember (encrypted)](/docs/passwords).

Connections you already have, with the same host, port, folder and username, are skipped. Your SSHFS-Win Manager settings aren't changed.

{{< note >}}
Can't see the button? DriveLink looks for `%AppData%\sshfs-win-manager\connections.json` whenever you return to its window. If that file doesn't exist, there's nothing to import.
{{< /note >}}
