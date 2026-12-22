---
title: Test a connection
description: Check each step of signing in, and see exactly where it fails.
group: Using DriveLink
weight: 70
---
Choose **Test Connection** when you add or edit a connection. It checks your settings, contacts the server, checks its key, signs in and looks for the remote folder. It doesn't create a drive or save your changes.

{{< shot src="test-passed" alt="Connection test passed, listing each step" >}}

## When a test fails

Scroll to the step marked **Failed**. It says what went wrong.

{{< shot src="test-failed" alt="Connection test failed because the server name could not be found" >}}

| Failed step | What to check |
|---|---|
| **Connection** or **Network** | The host name, the port, your network or VPN, and any firewall. |
| **Host key** | The server's key has changed. See [Check a server's identity](/docs/host-keys). |
| **Authentication** | Your username, and your password or key. |
| **Private key** | The path to the key file, and its passphrase. |
| **Remote path** | The folder exists and your account can open it. |
| **SFTP** | The server allows SFTP for your account. |

**Copy Details** copies the results so you can send them to someone. They include the host, username, folder and fingerprints, but no passwords.

{{< note >}}
A connection set to **Ask me every time** can't check its password here. Use **Connect** instead.
{{< /note >}}
