# SSH.NET security behavior and local verification

2026-11-06. The application pins SSH.NET 2026.0.0. Both diagnostic and mount
callbacks use [HostKeyPolicy](../Services/HostKeyPolicy.cs) for the existing SHA256
normalization and ordinal matching. A pinned mismatch is refused; the mount path
remembers a first-use fingerprint in its profile, while diagnostics only report
it. Pool/overflow clients and the monitor retain the same mount verification
callback. This change adds no SCP/shell fallback or new trust policy.

[PrivateKeyLoader](../Services/PrivateKeyLoader.cs) reads explicit source files
without conversion or rewriting. Wrong encrypted-PEM passphrases that previously
escaped as CryptographicException now receive the same useful application error
as other unreadable keys. Synthetic RSA fixtures exercise PEM, OpenSSH and PuTTY
PPK v2/v3, each encrypted/plain, plus missing/malformed/passphrase refusals. This
does not establish every key algorithm/cipher or actual server authentication.

[LoggingService](../Services/LoggingService.cs) provides a nested per-async-flow
`Capture(Action<string>)` scope for isolated tests. It captures the same escaped,
redacted line before default file/log maintenance. With no capture scope, normal
logging remains in place. Tests never invoke normal AppData log access.

The ordinary PowerShell check invokes `scripts/check-sshnet-security.ps1`. It
requires the reviewed SDK 10.0.405 (latestFeature pin) and SSH.NET 2026.0.0, restores the app/test graphs with
auditing enabled and a fresh per-run HTTP cache, then fetches the official NuGet
vulnerability index/pages with no previous-report fallback. It validates schema
for all page records and evaluates NuGet version ranges using the selected SDK's
NuGet.Versioning library. Only official HTTPS NuGet page URLs may be dereferenced.
An empty update dictionary is legitimate; a missing/empty base or error envelope
cannot pass. Source update dates are not falsely treated as fetch-freshness TTLs.

The gate fails native/source/data errors, a missing/mismatched graph, either known
applicable advisory or any high/critical finding in the SSH.NET subtree. Moderate
subtree findings are reported; unrelated packages remain outside this narrow gate.
Raw graph snapshots, source responses/hashes/timestamps and decisions stay under
ignored `.dotnet-home/sshnet-security/<run>/`. This is an observation against the
retrieved feed, not proof that all vulnerabilities or stale upstream data are known.

[Frozen tests and handoff](../tests/sshnet-security-handoff.md),
[agreed requirements](security.md), [specification](specs/sshnet-security-remediation.md)
and [execution evidence](evidence/sshnet-security-remediation.md) trace this work.
On 2026-11-28 the person directing the work closed GHSA-mggc-4xg6-vcxf and
GHSA-q939-rpr3-3284 with the words "SSH.NET findings are closed." The closure
uses the recorded 2026.0.0 pin, the absence of an application `ScpClient` call,
and the narrow feed gate that observed neither advisory as applicable. It does
not close later advisories. The gate still fails if either finding applies again.
Live SSH host-key refusal/authentication, WinFsp mounting/read-only/reconnect/file
integrity, customer algorithms, installer lifecycle and deployment remain unverified.
Full checks remain nonzero for existing style and required gaps. No commit or
deployment follows from passing isolated tests or this dependency audit.
