# Remediate the known SSH.NET advisories

- **Size:** Large: a bounded dependency change in authentication, server identity and file transport, with security refusal tests.
- **Zone:** Treat as red for this change. No maintained risk-zone map was found; this is a scoped classification, not a repository-wide assessment.
- **ADRs:** 0001 (.NET 10 baseline, Accepted 2026-11-28; its implementation was separately authorized). No new architecture decision is proposed.
- **Security requirements:** [SSHNET-SEC-1 to SSHNET-SEC-5, revision 1](../security.md).
- **Status:** Agreed, version 1, 2026-11-06. Scoped local implementation/verification recorded. On 2026-11-28 the person closed GHSA-mggc-4xg6-vcxf and GHSA-q939-rpr3-3284.
- **Agreed choices:** The person selected isolated checks with live verification remaining a gap, and coverage of PEM, OpenSSH and PuTTY PPK v2/v3, in this chat.
- **Human security reviewer:** The person directing this chat, who stated "I will review this security increment" on 2026-11-06. This is review ownership, not finding closure.
- **Criteria agreement:** The person replied "Proceed" on 2026-11-06 to the explicit request to agree to v1, including the audit gate and isolated security tests. This authorizes the scoped work, not finding closure or release actions.

## Why and verified baseline

At specification baseline, DriveLink handled business/customer data and referenced SSH.NET 2025.1.0
in [DriveLink.csproj](../../DriveLink.csproj). The two known high-severity advisories
are [GHSA-mggc-4xg6-vcxf](https://github.com/advisories/GHSA-mggc-4xg6-vcxf)
(SCP remote-path command injection) and
[GHSA-q939-rpr3-3284](https://github.com/advisories/GHSA-q939-rpr3-3284)
(SCP recursive-download path traversal). Both list 2026.0.0 as patched.
[Upstream release](https://github.com/sshnet/SSH.NET/releases/tag/2026.0.0) and
[NuGet package](https://www.nuget.org/packages/SSH.NET/2026.0.0) were reviewed on 2026-11-06.
An absent warning alone is not proof of remediation: audit source availability and
the actual restored dependency graph must be evidenced.

Reviewed consumers are [SftpFileSystem](../../Services/SftpFileSystem.cs),
[SftpClientPool](../../Services/SftpClientPool.cs),
[ConnectionTestService](../../Services/ConnectionTestService.cs), and
[PrivateKeyLoader](../../Services/PrivateKeyLoader.cs). Main/overflow pooled clients
and the monitor use SftpClient; the diagnostic service also uses SftpClient.
No maintained C# ScpClient or SshClient call site was found. This narrows direct
exposure; it does not prove all dependency internals unreachable or accept a risk.

Mount host-key callbacks accept a first-use key and set it on the in-memory profile;
diagnostics report first use without that mutation. Both normalize SHA256 prefix,
outer whitespace and trailing padding, then compare fingerprints ordinally.
A mismatch sets CanTrust false, and the mount path records an explanatory error.
PrivateKeyLoader reads explicit key files, reports missing/corrupt/passphrase
failures, and documents PEM/OpenSSH/PPK support. The key-generation UI emits RSA
PKCS#1 PEM. These are source contracts, not new runtime verification claims.

The baseline check built .NET 10 and ran 22
isolated importer tests through xUnit v3/VSTest/current TRX; there was no host-key
or private-key regression suite at baseline. Ordinary service calls use the global
[logger](../../Services/LoggingService.cs), which writes/rotates real AppData logs.
Tests must isolate this boundary before invoking those paths. Historical security
plans are intent, not evidence. No maintained security/debt/quality-scenario record
was found; the linked scoped security record introduces proposed requirements only.

## Selected scope and change from current behavior

Proposed change: replace the vulnerable SSH.NET dependency with exact 2026.0.0,
add isolated regressions and a narrow dependency-audit check to the existing
PowerShell check, and record actual package/advisory results. Preserve SFTP,
authentication selection, timeout settings, first-use trust, mismatch refusal,
key formats, credential storage, logging policy and read-only filesystem rules.
Minimal behavior-preserving test seams may isolate host-key decisions and logging;
they must exercise the actual production decision path, not a copied test algorithm.
A broader refactor or policy change returns for agreement.

No new test framework or unrelated runtime package upgrade is proposed. Reuse the
existing isolated test project and its .NET 10/VSTest/TRX setup. Required transitive
changes from the SSH.NET update are reviewed and reported rather than hidden.

## Agreed acceptance criteria

1. **AC-1, dependency remediation.** Given a fresh successful restore and current
   advisory-source response, the app and referencing tests/harness resolve SSH.NET
   2026.0.0, neither known advisory applies to the resolved package, and no new
   high/critical finding in its resolved dependency subtree is silently accepted.
   No audit exclusion, warning suppression or disabled auditing supplies a pass.
   Unexpected findings stop closure and return for scoped disposition.
2. **AC-2, honest check.** Running the normal PowerShell check executes the narrow
   audit and isolated suite, preserves native failures/output and current result
   counts, and reports nonzero for a vulnerable fixture, failed audit, unavailable
   source, malformed/empty/stale evidence or failed/skipped/empty tests. Positive
   synthetic audit evidence passes only that stage. Existing unrelated gaps remain
   blocking; this is not a complete security pipeline or offline-cache freshness claim.
3. **AC-3, server identity decisions.** Synthetic callbacks through the production
   mount and diagnostic decision paths accept the same canonical trusted SHA256
   fingerprint, refuse a different fingerprint with CanTrust false, and leave the
   pinned fingerprint unchanged on refusal. First-use behavior stays as above.
   Main pool, lazy/overflow pool and monitor wiring must retain the same verification
   path; no connection failure adds SCP/shell fallback. Offline decision/wiring proof
   must be labeled separately from rejection during a real SSH handshake.
4. **AC-4, supported keys.** Synthetic valid PEM (including app-generated RSA
   PKCS#1), OpenSSH, PPK v2 and PPK v3 load through PrivateKeyLoader. Include
   unencrypted and passphrase-protected examples for each supported family.
   Missing files, malformed keys, wrong passphrases and absent required passphrases
   fail with a useful application error rather than yielding a usable key. No
   passphrase or private-key body appears in application-facing error/log output.
   Successful and failing loads leave all fixture key bytes unchanged.
5. **AC-5, safe effects.** All new tests use synthetic keys/fingerprints and disposable
   explicit paths. They make no network calls, initialize no WinFsp mount, touch no
   real user configuration/registry/credential store/AppData logs, and perform no
   production operation. Isolated log capture preserves the production redaction
   contract and lets refusal tests assert that secrets were not disclosed. Any
   required seam preserves normal default application behavior.
6. **AC-6, compatibility and honest closure.** Existing 22 importer cases and
   applicable runner fixtures pass unchanged; app and harness Release builds pass
   with SDK 10.0.403; new test counts and failures/skips come from fresh per-run
   results. Read-only style checks still run without bulk repair. Whole checks
   remain nonzero for unwaived style and other required gaps. Evidence names exact
   artifacts, before/after results, graph changes and remaining runtime boundaries.

## Verification boundaries and historical contracts

Lowest effective levels: restored graph plus a fresh NuGet advisory query for AC-1;
synthetic positive/refusal/failure fixtures and actual aggregate invocation for AC-2;
offline production decision tests plus reviewed connection wiring for AC-3;
synthetic key fixtures through the actual loader for AC-4; isolated effects and
captured outputs for AC-5; existing/new actual tests and builds for AC-6.
Fixture provenance and license must be reviewed; generated/test-only keys must
never be usable customer keys. Expected fingerprints/key facts come from independent
fixture facts, not the application normalizer under test. Already-passing behavior
is recorded as such; do not manufacture a failing security test.

The frozen [migration acceptance](../../../scripts/test-net10-migration.ps1) asserts
the then-unchanged SSH.NET 2025.1.0 version. That assertion belongs to the completed
compatibility increment and conflicts with this proposed upgrade by design. Keep
the artifact/evidence intact; independent new acceptance must establish the new
dependency contract and retain applicable target/SDK/VSTest protections. Do not edit
historical tests to manufacture a green run or claim that the old 18-case suite
passes against the upgraded dependency. It is not currently in the aggregate check.

Explicitly deferred: authenticated SFTP/password/key handshakes, host-key refusal
over a live transport, WinFsp/read-only/monitor/reconnect/mount lifecycle, transfer
integrity/performance, customer server algorithm compatibility, installer lifecycle,
publishing and deployment. Do not add SCP as an application feature or claim that
offline tests reproduce upstream SCP exploits. Those exploits concern an unused
direct API and are addressed here through the patched package and exposure review.

## Requirement trace and next handoff

| Requirement | Criteria | Tests / implementation / evidence |
|---|---|---|
| SSHNET-SEC-1 r1 | AC-1, AC-2 | 21 audit/wiring fixtures and actual current feed/graph audit; [execution evidence](../evidence/sshnet-security-remediation.md); person closed both advisories on 2026-11-28 |
| SSHNET-SEC-2 r1 | AC-3 | SshNetSecurityTests identity decisions plus source wiring acceptance; actual handshake deferred |
| SSHNET-SEC-3 r1 | AC-4, AC-5 | SshNetSecurityTests key/refusal matrix; minimal CryptographicException mapping fix |
| SSHNET-SEC-4 r1 | AC-5 | SshNetSecurityTests three actual logger capture/redaction cases; no default AppData logging invoked |
| SSHNET-SEC-5 r1 | AC-6 | Both aggregates executed; 54 tests and 6/10/15/25/21 fixtures pass; full checks remain red for required gaps |

Discovery and criteria agreement are resolved: isolated scope, all documented key
formats, the person's own human security review and the 2026-11-06 "Proceed".
Use the [bounded plan](../plans/sshnet-security-remediation.md) to give a
separate acceptance context this spec, security requirements, exact dirty baseline
and existing frozen artifacts. That context writes/runs tests before a fresh
implementation context receives the exact handoff. Only this agreed scope is
authorized; commits, deployment, and live verification remain separate. The
2026-11-06 "Proceed" did not close the findings. The person closed both advisories
on 2026-11-28.

Local delivery now has [execution evidence](../evidence/sshnet-security-remediation.md)
and a reconciled [current behavior contract](../sshnet-security.md). Historical
baseline descriptions above remain context; fresh review/human closure are pending.
