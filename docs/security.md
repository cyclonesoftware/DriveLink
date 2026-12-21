# Scoped security record

Revision 1, 2026-11-06. Scope: SSH.NET advisory remediation only.
This is not a complete threat model, security audit or accepted risk disposition.
Requirements below were agreed when the person replied "Proceed" to version 1 of
the linked [specification](specs/sshnet-security-remediation.md) on 2026-11-06.
Local implementation and selected checks have run; see [execution evidence](evidence/sshnet-security-remediation.md).
On 2026-11-28 the person directing the work closed both findings with the words
"SSH.NET findings are closed." That closure covers GHSA-mggc-4xg6-vcxf and
GHSA-q939-rpr3-3284 only. Live SSH, WinFsp mounting, and broader security scans
remain open.

## Assets, boundaries and baseline observations

Production use includes business/customer data. Relevant assets are remote file
integrity, host identity, authentication secrets, private keys and local writable
files. Untrusted inputs include server identities/responses, configured remote paths
and malformed key files; test fixtures are synthetic and explicit.

The baseline declared SSH.NET 2025.1.0. Known findings are
[SCP command injection](https://github.com/advisories/GHSA-mggc-4xg6-vcxf) and
[SCP download traversal](https://github.com/advisories/GHSA-q939-rpr3-3284).
Both advisories list 2026.0.0 as patched. Reviewed application consumers use SFTP;
no direct maintained SCP/shell client call was found. This is limited source evidence,
not a waiver, proof of complete reachability, or remediation closure.

| Threat | Existing contract / uncertainty | Proposed requirement |
|---|---|---|
| Attacker-controlled SCP path invokes a remote shell command | No direct ScpClient consumer found; affected dependency still present | SSHNET-SEC-1: resolve patched package; preserve SFTP without adding SCP/shell fallback |
| Malicious SCP recursive filenames escape a local download directory | No direct recursive SCP download found; affected dependency still present | SSHNET-SEC-1: patched dependency and current advisory evidence, no suppression-based closure |
| Wrong server key is trusted after upgrade, including pool/monitor paths | Current callbacks normalize and compare pinned fingerprints; real handshake behavior untested here | SSHNET-SEC-2: synthetic matching/mismatching/first-use decisions and retained wiring; pinned value unchanged on mismatch |
| Key parser compatibility changes or a refusal exposes secrets/modifies key files | PrivateKeyLoader has user-facing error mapping; documented formats lack regression coverage | SSHNET-SEC-3: synthetic PEM/OpenSSH/PPK v2/v3 success and passphrase/malformed/missing refusal cases, byte preservation and no secret disclosure |
| Test execution writes real logs/configuration or uses customer secrets | Logger defaults to real AppData; mount and diagnostic callbacks log | SSHNET-SEC-4: isolated effects/log capture before invoking those paths; no production files, registry, network or WinFsp |
| Stale/unavailable advisory data, empty tests or a build are mistaken for security verification | Aggregate intentionally partial; no narrow security audit yet | SSHNET-SEC-1/5: fail unavailable audit/current results; preserve independent acceptance and explicit live/runtime gaps |

## Requirement revision 1: agreed; selected local checks exercised

- **SSHNET-SEC-1:** Patched resolved dependency and honest current audit reporting;
  known vulnerabilities, new high/critical subtree findings or unavailable evidence
  cannot be silently accepted. Target exact SSH.NET 2026.0.0, subject to actual verification.
- **SSHNET-SEC-2:** Preserve canonical pinned-host identity decisions, refusal and
  first-use semantics on all existing connection paths; do not replace a trusted
  fingerprint on mismatch or add protocol fallback.
- **SSHNET-SEC-3:** Preserve documented key-loading contracts using synthetic format
  and refusal fixtures; no private-key/passphrase disclosure in application-facing
  errors/log output and no rewrite of supplied fixture files.
- **SSHNET-SEC-4:** Run tests with isolated side effects and synthetic data; no access
  to customer credentials, current user settings/logs or live services.
- **SSHNET-SEC-5:** Exercise the selected check and application contracts independently;
  report exact tested boundaries, failures, skips, unavailable checks and restored
  graph changes. Keep unexecuted runtime and broader security controls blocking.

The person selected isolated checks with live verification deferred, and coverage
of all documented key formats and agreed to the full v1 criteria with "Proceed".
Independent acceptance and local implementation/check evidence now exist. The person directing this chat
stated "I will review this security increment" on 2026-11-06. Neither the "Proceed"
nor that review promise closed a finding on that date. The person closed both
advisories on 2026-11-28, as recorded in the current disposition below.
Historical plans under the
enterprise .agents/completed directory supply context only.

## Current disposition

SSH.NET 2026.0.0 now resolves in app/test/harness graphs; its required transitive
BouncyCastle dependency is 2.7.0. The narrow fresh-feed gate and isolated 54-case
suite pass, with 21 audit/wiring fixtures. The observed feed reports neither known
advisory applicable and no high/critical subtree findings. This is local evidence,
not a complete security assessment, deployment claim or agent finding closure.
See [current behavior and limits](sshnet-security.md). On 2026-11-28 the person
closed GHSA-mggc-4xg6-vcxf and GHSA-q939-rpr3-3284. Live handshake/mounting and
broader security checks stay gaps. The narrow gate still fails if either advisory
applies again, or if a new high or critical SSH.NET subtree finding appears.

## Proposed addition, 2026-12-19: mount connection bursts (awaiting review)

Status: proposed by the agent. The person accepted the default "add the threat after
review" for the [connection-budget spec](specs/sftp-connection-budget.md) on
2026-12-19 ("Accept the defaults"). This row is not reviewed or agreed yet, and it does
not widen the scope statement above.

| Threat | Existing contract / uncertainty | Proposed requirement |
|---|---|---|
| Client connection bursts trip server rate limits or intrusion protection, making the drive unavailable and risking a ban of the user's address | The mount opens connections on demand (pool, overflow, per-file write workers); measured 11 open at once and 15 s stalls under `ufw limit` ([evidence](evidence/sftp-performance-baseline-2026-12-19.md)) | CONN-1 and CONN-2 in the connection-budget spec; [ADR 0002](adr/0002-mount-operations-share-a-small-fixed-set-of-sftp-sessions.md) (Accepted 2026-12-20). Host-key verification on every connection stays SSHNET-SEC-2 (CONN-8). |
