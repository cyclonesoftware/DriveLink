---
title: Save or ask for passwords
description: Keep your password encrypted on this PC, or type it each time you connect.
group: Using DriveLink
weight: 50
---
Under **Password Storage** (or **Key Passphrase Storage**), choose how DriveLink handles your secret.

{{< shot src="ask-every-time" alt="Connection window with Ask me every time selected" >}}

| Option | What happens |
|---|---|
| **Remember (encrypted)** | The password or passphrase is saved with Windows encryption tied to your account. Other Windows users on the PC can't read it. |
| **Ask me every time** | Nothing is saved. DriveLink asks when you connect. |

## Connect when DriveLink asks

The card shows **Ready - will ask**. Choose **Connect** and enter the password. It's used for this connection only.

{{< shot src="secret-prompt" alt="Credentials Required window asking for a password" >}}

{{< note >}}
A connection that asks for its password can't use **Auto Connect**. DriveLink skips it at startup, so you never get a password prompt from the background.
{{< /note >}}

If you move to a new PC or Windows account, enter your passwords again. Saved ones can't be read there.
