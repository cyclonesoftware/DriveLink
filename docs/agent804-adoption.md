# Application check adoption

2026-11-03. Base `764822ee4b06d8890776000325b79ce88a919cce` plus pre-existing dirty
application source, instructions and documentation. Current task branch:
`codex/sshnet-remediation-spec`; prior increments used `codex/net10-migration`, `codex/import-tests`,
`codex/standalone-powershell-check` and `codex/csharp-style-check`.
No commits or app behavior changes. Approved test-only dependencies are recorded below.

## Original standalone-check increment

The person approved a standalone PowerShell application check using existing .NET
tools, preserving behavior and skipping the experimental Stop hook. From this
repository root:

```powershell
pwsh -NoProfile -File .\scripts\check.ps1
```

The script resolves its own root and builds `DriveLink.csproj` in Release. A
nonzero native exit or missing tool fails the build stage without suppressing
remaining gap reporting. CLI scratch stays under ignored `.dotnet-home`; caller
location/environment are restored. No enterprise parent or Python is required.

At that initial increment no application test targets/runner were configured: counts were
`found=0 ran=0 failed=0 skipped=0`, discovery is unavailable, and that stage fails.
Missing format/lint, architecture, maintainability, security, locked restore,
toolchain, runtime, documentation and independent CI/review checks remain blocking.
The script intentionally exits 1 even after a passing build. No full verification
or Agent804 level is claimed. The profile remains Draft.

## Evidence and boundaries

Separate acceptance and implementation contexts used the approved observable
criteria and frozen test artifact. Ten synthetic runner contracts passed after
nine intended baseline failures (one existing scope case already passed). They
exercise standalone paths with spaces from an unrelated working directory,
build success/exit 23/missing tool, honest empty-test/gap reporting and enterprise
child failure/continuation. These are tooling tests, not application coverage.
The acceptance suite lives in the enterprise repository; its absence from a
standalone clone remains a test-distribution gap, not a runtime dependency.

Actual command above: exit 1 in the restricted sandbox, MSB4184 registry access;
with reviewed local access the app build passed, while eight failed/unavailable
stage groups kept exit 1. Enterprise invocation of this child also preserved its
failure and continued its own successful harness/Hugo/syntax stages. Results apply
to this dirty working tree, not a clean clone or CI. Known SSH.NET high-severity
advisories remain visible; no suppression or accepted risk disposition was made.

No C#/XAML/project source was changed for this increment. Actual WinFsp loading,
mounting, remote integrity and UI behavior remain untested. See the
[stack profile](stack-profile.md) for remaining mechanisms. Next proposed increment:
agree a test framework and one isolated application behavior, with separate
acceptance authoring before implementation. That proposal was later explicitly
approved and implemented below; the original note alone did not authorize packages.

## Approved isolated importer increment

Later on 2026-11-03 the person approved xUnit v3 with test-only pinned packages,
isolated importer tests and credential non-import assertions. Branch:
`codex/import-tests`. See [criteria](import-tests-criteria.md) and the
[frozen independent handoff](../tests/import-tests-handoff.md) for exact package
versions, artifact hashes, source review and two baseline application runs.
No importer behavior, existing runtime package or hook was changed. Project setup
excludes `tests/**` from application compilation/resources/publish inputs.

The portable check now invokes the actual test project with `dotnet test -c Release`,
an explicit GUID results directory under `.dotnet-home/test-results/` and TRX logger.
It validates the current report's counters against actual result entries and
rejects absent, malformed, inconsistent, stale or empty evidence, failed/skipped
tests, non-passing outcomes/counters and native failure. Current valid counts are
preserved even after native exit 23. Missing project configuration explicitly fails
with zero counts and unavailable discovery. No filters, exclusions or retries were
added. The enterprise check runs the new synthetic runner fixture suite separately;
a missing fixture distribution fails visibly and does not bypass remaining stages.

Commands from the enterprise checkout root, with output saved under this app's
ignored `.dotnet-home/`:

```powershell
pwsh -NoProfile -File community/scripts/test-application-test-runner.ps1
pwsh -NoProfile -File community/scripts/check.ps1
pwsh -NoProfile -File scripts/check.ps1
```

Runner fixtures: exit 0, found=15 ran=15 passed=15 failed=0 skipped=0; baseline
was exit 1 with 12 failing contracts. Evidence directory:
`.dotnet-home/import runner acceptance cdd29b7eb5ad493a89511fae3e2d4945/`.
The first standalone attempt under restricted access failed MSB4184 (registry
access); no TRX was produced, and the test stage correctly reported zero counts
and unavailable results. Full log: `.dotnet-home/import-integrated-standalone.txt`.

With reviewed local MSBuild access, the standalone command built successfully,
executed all 22 importer tests (found=22 ran=22 failed=0 skipped=0, native exit 0),
and passed the application test stage. Aggregate exit remained 1 for seven required
gap groups. Log: `.dotnet-home/import-integrated-standalone-local.txt`.
Current report directory: `.dotnet-home/test-results/61e27a503dd74fd3a657531f10932cfa/`.

The enterprise command with the same reviewed access passed 6/6 runner contracts,
10/10 frozen standalone fixtures and 15/15 importer-runner fixtures. Its child
built and ran all 22 importer tests successfully with fresh evidence at
`.dotnet-home/test-results/450c73dd15cd478e8c0dcd85367698b2/`. Enterprise XML/JSON,
conformance compilation and Hugo memory build passed. Aggregate exit remained 1;
the child gaps, unexecuted live conformance and seven enterprise gap groups remain
blocking. Log: `.dotnet-home/import-integrated-enterprise-local.txt`.
Enterprise fixture evidence: app-relative
`.dotnet-home/import runner acceptance 3a42f3766bcb46ee9417a885e253d5dc/` and
parent-relative `.dotnet-home/standalone acceptance f28a02b566d24edca0d63be189367f94/`.
All six frozen acceptance/setup artifact hashes still match the handoff. The three
changed production PowerShell files parsed with zero syntax errors.

These results apply to this dirty working tree, not clean committed CI. Coverage
uses synthetic explicit file paths and importer model fields only. No UI, default
AppData/registry configuration, DPAPI, real keys, SFTP, WinFsp mounting or installer
lifecycle was exercised. File non-modification/persistence checks observe the
disposable fixture directory, not all process writes. Existing SSH.NET NU1903
advisories GHSA-mggc-4xg6-vcxf and GHSA-q939-rpr3-3284 remain unresolved; Hugo's
languageCode warning remains. Formatting/linting, architecture/maintainability,
full security scans/fresh feeds, locked restore/toolchain pins, runtime, CI and
human review enforcement remain unavailable. No full verification, accepted risk
disposition, commit, deployment or Agent804 level is claimed.

## Approved C# whitespace and limited lint increment

2026-11-05, branch `codex/csharp-style-check`. The person explicitly selected
"All C#; report existing violations". Exact installed SDK 9.0.320 is pinned in
`global.json` without roll-forward/prerelease selection; `.editorconfig` retains
four spaces, Allman braces, file-scoped namespaces and C# CRLF. Separate whitespace
and style commands select only IDE0005, IDE0011 and IDE0161. Default checks inspect
both projects without maintained-source include narrowing; failures remain red
and all four native targets run. `format-csharp.ps1 -Path` requires explicit
maintained files and uses invocation-relative `--include`; it has no bulk default.
No maintained C#/project source, dependency, runtime or Stop hook was changed.

Independent frozen acceptance first failed for the two missing public interfaces.
After implementation, commands from the enterprise root:

```powershell
pwsh -NoProfile -File community/scripts/test-csharp-style.ps1
pwsh -NoProfile -File community/scripts/test-csharp-style.ps1 -UseRealSdk
pwsh -NoProfile -File community/scripts/check.ps1
pwsh -NoProfile -File scripts/check.ps1
```

Final synthetic acceptance: exit 0, total=25 failed=0; output
`.dotnet-home/csharp-synthetic-final.txt`, artifacts
`.dotnet-home/csharp style acceptance b0c4458c28354a1ebfbabd403a525bb2/`.
The first restricted real-SDK attempt restored fixtures but timed out during
`real-red`; the harness invokes `Kill(true)` on timeout. Its first formatter output
was empty, so the cause was not established. Artifacts:
`.dotnet-home/csharp style acceptance 683d26dcdf6e474596e6583c066fa23e/`.
The first reviewed-local run exited 1, total=6 failed=2: the real formatter silently
matched no files for absolute include paths, so the repair assertion failed and
the subsequent check stayed red. Artifacts:
`.dotnet-home/csharp style acceptance 9d8e2b27a27040ffae65fda67ef4efe2/`.
Implementation corrected includes to invocation-relative paths; tests were not
changed. Final reviewed-local real-SDK acceptance: exit 0, total=6 failed=0,
with bad whitespace/IDE0161 red and unchanged bytes, explicit repair, green check,
unchanged nonselected source and byte-identical second fix. Output:
`.dotnet-home/csharp-real-local-final.txt`; artifacts:
`.dotnet-home/csharp style acceptance 3971e5d2b38b43809fbdff7e40022620/`.

Reviewed-local standalone check exited 1: build passed; importer tests
found=22 ran=22 failed=0 skipped=0; style failed plus seven remaining gap groups.
Log: `.dotnet-home/csharp-integrated-standalone-local.txt`; fresh TRX directory:
`.dotnet-home/test-results/2be8daa837de401e84d19a42cf4d40ae/`.
Raw style JSON/output: `.dotnet-home/csharp-style/e884530d886e43b689f1f76656ac917f/`.
The reviewed-local enterprise command also exited 1: 6/6 runner, 10/10 standalone,
15/15 importer runner and 25/25 formatter contracts passed; child build/importer22,
XML/JSON, harness compilation and Hugo memory build passed. Child style, live
conformance and seven enterprise gaps remain blocking. Log:
`.dotnet-home/csharp-integrated-enterprise-local.txt`; its child raw style reports:
`.dotnet-home/csharp-style/8931896ce91b4559af4023bbfa7aafff/`.

Both actual style runs report the same unwaived findings:

| Target/mode | Native exit | Report entries / unique files | Reported changes/diagnostics |
|---|---:|---:|---|
| Application whitespace | 2 | 27 / 26 | 600: WHITESPACE=368, ENDOFLINE=232 |
| Application style | 2 | 208 / 28 | 208: IDE0005=5, IDE0011=203 |
| Importer whitespace | 2 | 1 / 1 | 148: ENDOFLINE=148 |
| Importer style | 0 | 0 / 0 | 0 |

Report entries can repeat files; counts describe formatter suggestions in this
dirty checkout, not accepted debt or executed source fixes. All original 40
maintained C# hashes still match the pre-increment snapshot, including prior dirty
files. Frozen C# acceptance/handoff hashes remain
`919AE599D5F534CEBEE13072C5C8D48929CCDCE4693649481DB5549C04CB2A27` /
`F92C80E14BAC2C9BD73342C8ECC819483A277A3C57493936F571F772ED0D1A1B`.
The existing six/ten/fifteen fixtures and importer source hashes also remain
unchanged. Tool versions: PowerShell 7.4.22, SDK 9.0.320, Hugo 0.163.0 extended.

The full checks ran before the fix-only include correction; the read-only check
path was unchanged, and final synthetic/real acceptance verified the correction.
Naming, XAML, PowerShell and broader analyzer enforcement remain unavailable,
alongside architecture/maintainability, security/fresh feeds, locked restore/full
toolchain reproducibility, CI/review and real runtime verification. Existing
SSH.NET high-severity advisories and Hugo's `languageCode` warning remain.
The exact SDK pin is not lifecycle risk acceptance: official .NET guidance says
[.NET 8/9 support ends 2026-11-10](https://devblogs.microsoft.com/dotnet/dotnet-8-9-end-of-support/).
Validate a supported SDK/runtime migration next; this increment performs none.
No clean-CI, mounting, SFTP, installer lifecycle or full verification claim is made.

## Authorized .NET 10 compatibility increment

2026-11-06, branch `codex/net10-migration`. After reviewing the concrete proposal,
the person authorized acquisition and implementation. Separate acceptance and
fresh implementation contexts used the [frozen handoff](../tests/net10-migration-handoff.md).
App and importer targets are now `net10.0-windows`, global SDK pin is 10.0.403,
and the formatter validates actual SDK output against that authoritative exact pin.
The enterprise harness and MSI harvesting metadata align. Declared runtime/test
packages and product versions remain unchanged; all 40 maintained C# hashes match.
The verified ignored local SDK supplies Desktop Runtime 10.0.14, with no global
installation or persistent environment edit. See [local SDK setup](plans/net10-migration.md#using-the-verified-local-sdk).

Migration contracts: 18/18 pass (initially eight expected failures). Existing
6/10/15/25 runner contracts pass, and the frozen real formatter suite passes all
six disposable red/fix/green/idempotence assertions. Both aggregate paths build
the application and run 22 importer tests with fresh TRX and zero failed/skipped.
Enterprise harness/XML/JSON/Hugo stages pass. Full standalone and enterprise checks
still exit **1** for legacy style and unavailable required stages. No tests were
edited, filtered or weakened. The first SDK 10 run failed because xUnit's MTP
package marks projects as MTP applications by default; explicitly setting
`IsTestingPlatformApplication=false` alongside the existing runner option preserves
VSTest/TRX rather than changing test platforms.

See [append-only execution evidence](evidence/0001-dotnet-10-baseline.md) for exact
commands/logs, first failure, fresh reports, changed dependency/runtime resolution,
NU1510 and remaining SSH.NET advisories. No ordinary app launch, production data,
native WinFsp/mounting, installer publishing or deployment was exercised. Broader
security/style/architecture/maintainability/locks/CI and deployed Windows evidence
remain gaps. On 2026-11-06 ADR 0001 was still Proposed; its full platform/runtime consequences are
not validated by build/importer success. On 2026-11-28 the person approved that version and its status is Accepted. Next proposed increment is a scoped
SSH.NET security finding review/remediation, requiring its own agreement.

## SSH.NET remediation specification in discovery

2026-11-06. The person invoked Agent804 spec 0.6.1 and selected isolated checks,
leaving live verification blocking, plus synthetic PEM/OpenSSH/PPK v2/v3 coverage.
See the [Draft specification](specs/sshnet-security-remediation.md) and
[proposed scoped security requirements](security.md). Reviewed source uses SFTP;
the patched dependency and narrow audit/refusal checks are proposed, not delivered.
The current global logger's real AppData effects must be isolated for tests.
The historical migration test's unchanged SSH.NET pin is explicitly scope-bound,
not an obstacle to silently edit away. The person agreed to provide human security
review; full criteria agreement is pending before planning or independent security test authoring.
All 40 maintained C# hashes and the application project remain unchanged.

## SSH.NET scoped local implementation and verification

2026-11-06. The person agreed to spec v1 with "Proceed", including the narrow audit
gate and isolated security tests. Independent acceptance was frozen before a fresh
implementation context: 54-case baseline 44 passed/10 failed and PowerShell four
cases/three failures. [Exact handoff](../tests/sshnet-security-handoff.md) preserves
fixtures, hashes, the nine missing interfaces and pre-existing PEM refusal defect.

The local application now resolves SSH.NET 2026.0.0, with required BouncyCastle
2.7.0. Shared identity decisions preserve the existing mount/diagnostic trust
behavior; scoped capture keeps tests out of real AppData; unreadable encrypted PEM
now gets the documented application error. Only four pre-existing C# files changed;
SftpWriteBehind and unrelated source edits remain byte-preserved. No bulk formatting.

The portable check runs the current official-feed/subtree audit and all 54 isolated
cases. Frozen audit/wiring acceptance passes 21/21; prior 6/10/15/25 fixtures,
app/harness builds, XML/JSON and Hugo pass. Whole standalone/enterprise checks remain
exit **1** for existing style and required gaps. Review caught and corrected a JSON
error-envelope audit bypass; five supporting schema probes pass. Frozen tests were
not edited. Actual SDK schema 4 and fixture schema 3 are explicitly supported.

[Current behavior](sshnet-security.md), [execution evidence](evidence/sshnet-security-remediation.md)
and the [plan](plans/sshnet-security-remediation.md) distinguish observed feed/graph,
actual tests, first failures and unexecuted boundaries. NuGet audit sources are
observed anew each run; upstream freshness is not guaranteed by an old publication
timestamp. NU1510, xUnit analyzer warnings and Hugo's warning remain visible.
On 2026-11-06 fresh review and finding closure were still pending. On 2026-11-28
the person closed GHSA-mggc-4xg6-vcxf and GHSA-q939-rpr3-3284. No live
handshake/SFTP/WinFsp, installer publishing, deployment, commits, overall
level or full security verification is claimed. The Stop hook remains deferred.
