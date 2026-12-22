---
title: Check a server's identity
linkTitle: Server identity
description: DriveLink remembers each server's key and stops if a different one appears.
group: Using DriveLink
weight: 60
---
Every SSH server has its own key. DriveLink saves the key's fingerprint, a short code that starts with `SHA256:`, and checks it each time you connect. This helps protect you from a fake server collecting your password.

## The first connection

DriveLink trusts the first key it receives in a successful test or connection. To check the server before you trust it, ask its administrator for the fingerprint and paste it into **SSH Host Key** before you connect.

{{< shot src="host-key" alt="SSH Host Key section with a trusted fingerprint and a Reset button" caption="The fingerprint is covered in this screenshot." >}}

## If the key changes

DriveLink refuses to connect. **Test Connection** shows the key you trusted and the one it received:

{{< shot src="host-key-mismatch" alt="Failed connection test: the server host key does not match the trusted fingerprint" >}}

It then asks if you want to trust the new key.

{{< shot src="host-key-changed" alt="Host Key Changed message asking whether to trust the received key" >}}

A key can change for a good reason, such as a rebuilt server. It can also mean that something is pretending to be your server.

1. Ask the server's administrator for the current fingerprint.
2. If it matches the received key, choose **Yes**, then **Save**.
3. If it doesn't match, choose **No** and don't connect.

**Reset** clears the saved key, so DriveLink trusts the next key it receives. Only use it when you know the key has changed.
