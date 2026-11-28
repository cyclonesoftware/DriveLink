# Public synthetic SSH.NET key fixtures

These are public **test-only** RSA keys from the official SSH.NET repository,
tag `2025.1.0`, directory `test/Data/`. Never use these keys for authentication.
Passphrase for each encrypted fixture: `12345`, as declared by upstream
`test/Renci.SshNet.Tests/Classes/PrivateKeyFileTest.cs` at the same tag.

Source: https://github.com/sshnet/SSH.NET/tree/2025.1.0/test/Data
License: MIT, retained verbatim in `SSH.NET-LICENSE.txt`.

Selected matrix: PKCS#1 PEM RSA, OpenSSH RSA, PuTTY PPK v2 RSA and PPK v3 RSA,
each unencrypted and encrypted (PPK v3 uses Argon2id). This is family-level
compatibility coverage, not every supported cipher, key algorithm or key format.
The tests also generate a separate disposable RSA PKCS#1 PEM with the same .NET
export API used by the application's key-generation UI. No test reads user keys.

Files are embedded in the test assembly and copied only to a fresh explicit
directory under its build output. No network/tool/key-generator prerequisite is
needed at test runtime. Source hashes are frozen in the security handoff.
