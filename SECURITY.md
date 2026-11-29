# Security policy

## Reporting a vulnerability

Please do not open a public issue for security problems. Report them privately through
GitHub's **Report a vulnerability** button on this repository's **Security** tab.

Include the DriveLink version (Help → About), the Windows and WinFsp versions, and steps
to reproduce. If you attach **Copy Support Details** output, check it first; it is
redacted but includes hostnames and usernames.

This is a volunteer-maintained project with no guaranteed response time. Fixes are made
on the latest release only.

## Scope

In scope: credential storage (DPAPI), SSH host-key trust and pinning, read-only mount
enforcement, private-key import, log redaction, policy/registry handling and the
installer. Vulnerabilities in SSH.NET or WinFsp themselves should go to those projects.

See [docs/security.md](docs/security.md) for the security design and its known limits.
