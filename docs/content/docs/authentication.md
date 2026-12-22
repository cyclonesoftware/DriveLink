---
title: Passwords and keys
description: Sign in with a password or an SSH key, or create a new key pair in DriveLink.
group: Using DriveLink
weight: 40
---
Choose **Password** or **Private Key** under **Authentication** when you add or edit a connection.

## Use an SSH key

Choose **Private Key**, then **Browse** to your key file. Enter the passphrase if the key has one.

{{< shot src="private-key" alt="Connection window with Private Key selected and a key path entered" >}}

DriveLink reads OpenSSH and PEM keys, and PuTTY `.ppk` files (versions 2 and 3). You don't need to convert a PuTTY key first.

## Create a new key pair

1. Choose **Generate New Key Pair…**. DriveLink creates a 4096-bit RSA key.
2. Choose **Copy Public Key**, and add the copied line to `~/.ssh/authorized_keys` on your server.
3. Check where the private key will be saved, then choose **Save Private Key**.

{{< shot src="generate-key" alt="Generate SSH Key Pair window with the public key covered" caption="The public key is covered in this screenshot." >}}

DriveLink saves both files, limits the private key to your Windows account and fills in its path for you.

{{< note warning >}}
If a key with the same name already exists, DriveLink asks before replacing it. Replacing it locks you out of any server that only knows the old key, so choose a different name if you're not sure.
{{< /note >}}

The new private key has no passphrase. Anyone who gets the file can sign in as you, so don't share it.
