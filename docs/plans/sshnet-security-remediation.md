# Plan: SSH.NET advisory remediation

- Spec: [agreed v1](../specs/sshnet-security-remediation.md), AC-1 through AC-6.
- Security: [requirements revision 1](../security.md).
- Branches: `codex/sshnet-remediation-spec` in both enterprise and community.
- State: active, 2026-11-06. The person's "Proceed" agreed to v1 and its scoped work.
- Human security reviewer/finding closure: the person directing this chat, explicitly confirmed.
- Baseline: enterprise b546f494955fa67575d8bdb071cead41cc3f0320 and community
  764822ee4b06d8890776000325b79ce88a919cce, plus extensive existing dirty work.
  Preserve exact file contents/manifests under ignored `.dotnet-home/sshnet-remediation/baseline/`.

## Ordered increments

| ID | Observable outcome and criteria | Depends on | Responsible context | Proof / status |
|---|---|---|---|---|
| S1 | Independent acceptance defines audit success/refusal and offline key/identity contracts, AC-1 to AC-6 | none | /root/sshnet_acceptance | Verified: [frozen handoff](../../tests/sshnet-security-handoff.md), 54-case baseline 44 pass/10 fail; PowerShell baseline 4/3 fail |
| S2 | Patched resolved SSH.NET and narrow fail-closed audit run from the portable PowerShell check, AC-1/2 | S1 | /root/sshnet_implementation | Locally verified: 21/21 and current source/graph audit pass; [evidence](../evidence/sshnet-security-remediation.md) |
| S3 | Offline production identity decisions and supported-key loading retain safe success/refusal behavior, AC-3/4/5 | S1, S2 | /root/sshnet_implementation | Locally verified: actual 54/54 including offline policy/key/capture cases; actual callback/handshake execution remains deferred |
| S4 | Combined checks and records describe actual delivery and untested boundaries, AC-6 and all combined | S2, S3 | implementation, then fresh read-only review; person closes findings | Combined checks executed, expected full aggregate red. On 2026-11-28 the person closed GHSA-mggc-4xg6-vcxf and GHSA-q939-rpr3-3284 |

One writer at a time in the shared checkout; no concurrent implementation/test
writers. The spec directs separate acceptance and fresh implementation contexts.
The plan itself grants no new authority to start unrelated workers or spend models.
All criteria map above; no deployment/migration or unrelated change is included.

## Contracts and implementation boundaries

- Reuse .NET SDK 10.0.403 from the verified ignored local SDK, selected only in
  process environment as documented in the previous migration. No global installation.
- Reuse existing xUnit v3/VSTest/TRX project and its private test dependencies.
  Keep all 22 importer cases and existing runner artifacts frozen. New C# tests
  remain within the existing maintained test project's style-check scope.
- New portable entry point: `scripts/check-sshnet-security.ps1`, no bypass flags.
  It may restore/write ignored evidence/build state but never format or rewrite
  maintained source. The ordinary check invokes it and preserves failure/continuation.
  Acceptance must exercise the actual wrapper with fake native/source failures.
- Audit proves the selected resolved package/subtree against current advisory
  evidence; a cached quiet build is insufficient. Preserve fresh per-run raw
  evidence and timestamps, actual versions/source, native output, feed failures
  and changed transitive assets. Do not suppress findings or disable auditing.
  Missing/malformed/empty/stale input and source failure are blocking, not clean.
- Small behavior-preserving identity/logging test seams may be needed. Keep
  normal logging defaults and actual mount/diagnostic callbacks using the tested
  decision logic. Verify pool/overflow/monitor attachment, not merely a copied
  normalization function. Do not invoke normal AppData logging or WinFsp from tests.
- Use generated test-only or reviewed upstream fixtures with explicit provenance,
  licenses and known passphrases; never current user key/configuration paths.
- Update only SSH.NET to exact 2026.0.0 initially. Review necessary transitive
  changes; unexpected incompatibilities or vulnerabilities return for scope review.
  No product version bump, unrelated runtime upgrade, style cleanup or CI/Stop hook.
- Keep historical migration acceptance intact. Its frozen unchanged-dependency
  assertion is historical for that increment; independent new acceptance covers
  the new SSH.NET pin and retains applicable target/SDK/VSTest protections.

## Handoffs, integration and recovery

S1 supplies exact test files/hashes, fixture provenance, proposed testable interface
contracts if necessary, baseline snapshot/dirty patch and actual commands/output.
Syntax/setup failures do not count as intended red. Existing correct behavior is
reported passing. Never change acceptance merely to make implementation pass.
S2/S3 are not separately releasable: the combined S4 result and human review are
required. No intermediate state is deployed or published.

Before edits, retain relevant current files/hashes including dirty SftpFileSystem
and SftpWriteBehind work. Recovery reverts only this increment against that snapshot;
no blanket restore/reset. This change migrates no persisted data or settings.
Failed verification leaves a visible pending result, not an accepted risk baseline.

At S4 run the portable/enterprise PowerShell commands with exact process-local SDK,
new/old synthetic contracts and actual tests, current TRX counts, application and
harness Release builds and read-only style. Expect full aggregate nonzero for
legacy style and unavailable required stages; do not claim full-check green.
Capture before/after graph and advisory data, skipped runtime, current dirty patch
and fresh read-only review. Update the maintained README/profile/security/adoption
records and spec trace to observed behavior; preserve historic evidence.

## Resume and completion boundary

The review run verified the integrated checks before the final audit adjustment.
The final audit explicitly restores both projects, and the enterprise rerun verified
the adjustment. See the [execution evidence](../evidence/sshnet-security-remediation.md).
On 2026-11-28 the person closed GHSA-mggc-4xg6-vcxf and GHSA-q939-rpr3-3284.
No commits/pushes, signing, installer publishing, production credentials, live
SFTP/WinFsp, customer Windows proof or deployment is included. Those remain gaps.
