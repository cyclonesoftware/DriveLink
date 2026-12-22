---
title: Managed configuration
description: Give every PC the same connections with one signed file.
group: For IT
weight: 150
---
You publish one signed file with your organisation's connections. DriveLink applies it only if it was signed with a key you've approved in Group Policy, so changing the file or the server it's on isn't enough to redirect your users.

The file never contains passwords. Each user [adds their own sign-in details](/docs/managed-connections).

The script used here is `sign-config.ps1`, from the deployment zip. It needs PowerShell 7.

## 1. Create a signing key

```powershell
pwsh -File sign-config.ps1 -NewKey -Out C:\SecureFolder\drivelink-key
```

This creates `signing-key.pem`, the private key, and `signing-key.pub.txt`, the public key.

{{< note warning >}}
Keep the private key secret and backed up. Anyone who has it can change the connections your users see.
{{< /note >}}

## 2. Point PCs at the file

Set these [policies](/docs/group-policy) under **DriveLink > Connections**:

| Policy | Value |
|---|---|
| **Configuration signing keys** | The contents of `signing-key.pub.txt`. |
| **Managed configuration address** | An `https://` address, or a file share such as `file://server/share/drivelink.json`. Leave it unset to use `C:\ProgramData\DriveLink\system.json`. |

Without Group Policy, you can pass both values to the MSI as `CONFIGURL` and `CONFIGSIGNINGKEYS`. Upgrades keep them. If a policy sets the same value, the policy wins.

To give groups of PCs different connections, publish a file for each group and use a separate policy for each.

## 3. Write the configuration

Start from `system.template.json` in the deployment zip:

```json
{
  "hideDotFiles": false,
  "refreshMinutes": 15,
  "connections": [
    {
      "id": "company-files",
      "displayName": "Company Files",
      "host": "files.example.com",
      "port": 22,
      "hostKeyFingerprint": "SHA256:your-server-fingerprint",
      "remotePath": "/shared",
      "preferredDriveLetter": "P",
      "readOnlyMount": false,
      "autoConnect": false
    }
  ]
}
```

| Field | Meaning |
|---|---|
| `id` | A unique name that you don't change later. |
| `displayName` | The name users see. |
| `host`, `port` | The server. `host` is required and the default port is 22. |
| `hostKeyFingerprint` | The server's fingerprint. Include it so users don't have to trust the first key they see. |
| `remotePath` | The folder to open. The default is `/`. |
| `preferredDriveLetter` | A letter, or `null` to choose one automatically. |
| `volumeLabel` | The drive's name in Explorer. |
| `readOnlyMount` | `true` blocks changes from the PC. |
| `autoConnect` | `true` connects when DriveLink starts, once the user has added credentials. |
| `cacheDurationSeconds` | 0 to 300. |
| `connectionTimeoutSeconds` | 1 to 300. |
| `operationTimeoutSeconds` | 5 to 600. |
| `hideDotFilesOverride` | `true` to hide, `false` to show, or `null` to follow `hideDotFiles` and the user's setting. |

## 4. Sign and publish

```powershell
pwsh -File sign-config.ps1 -Sign -Config drivelink.json -Key C:\SecureFolder\drivelink-key\signing-key.pem -Serial 1 -Out signed\drivelink.json
```

Copy the signed file to the address from step 2.

- **Raise `-Serial` every time you publish.** DriveLink refuses a file older than the last one it accepted.
- **Add `-ExpiresInDays 30`** if you want old copies to stop working. Publish a new file before the old one expires.

## How PCs get updates

DriveLink checks for a new file when it starts, about every 15 minutes, after sleep and when the network returns. If the file can't be reached or fails a check, DriveLink keeps the configuration it has and writes the reason to its [log](/docs/settings#logs):

| Log entry | Meaning |
|---|---|
| `ManagedConfigUnavailable` | The file couldn't be downloaded or read. |
| `ManagedConfigRejected` | The signature, serial or contents weren't accepted. |
| `ManagedConfigExpired` | The file has expired. |

## Replace the signing key

1. Create a new key pair.
2. Add the new public key to the policy on its own line, and keep the old one.
3. When the policy has reached your PCs, sign and publish with the new key.
4. Remove the old public key from the policy.
