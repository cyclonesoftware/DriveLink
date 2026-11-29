# SSH.NET remediation execution evidence

2026-11-06. [Agreed spec v1](../specs/sshnet-security-remediation.md),
[security requirements r1](../security.md), [plan](../plans/sshnet-security-remediation.md).
Local implementation/verification only; fresh review and human finding closure
remain separate. No production verification or deployment is inferred.

## Inputs and independent baseline

Both repositories use `codex/sshnet-remediation-spec`. Enterprise base
`b546f494955fa67575d8bdb071cead41cc3f0320` and application base
`764822ee4b06d8890776000325b79ce88a919cce` plus extensive existing dirty work.
The exact 66-file baseline, hashes, both dirty manifests and tracked patches are
retained in application ignored `.dotnet-home/sshnet-remediation/baseline/`.
Production file hashes after implementation are in `production-manifest.json`
under the same ignored parent. No commits or submodule-pointer update were made.

The [frozen independent handoff](../../tests/sshnet-security-handoff.md) records
exact fixtures, provenance/license, public seams, and intended baseline results:
54 tests executed, 44 passed, 10 failed, none skipped. Nine failures concerned
missing identity/capture interfaces; one exposed the existing wrong-passphrase
encrypted-PEM CryptographicException mapping defect. The standalone PowerShell
acceptance initially ran four cases with three expected failures. Its full 21
cases became executable when the audit wrapper existed. Already-correct importer
and key behavior was not forced to fail. Frozen artifacts and setup remain unchanged.

## Implemented scope

- Only direct runtime dependency change: SSH.NET 2025.1.0 to exact 2026.0.0.
  Actual app/test/harness assets resolve SSH.NET 2026.0.0 in both framework/RID
  targets. Its required BouncyCastle.Cryptography transitive changed 2.6.2 to 2.7.0.
  All other app package versions and product/WiX versions remain unchanged.
- HostKeyPolicy centralizes the existing normalization/ordinal comparison. Actual
  mount/diagnostic callbacks consume its decision; first-use profile mutation is
  retained only on the mount path. Pool/monitor attachment and authentication/
  timeout/read-only behavior remain unchanged. No SCP/shell fallback was added.
- LoggingService.Capture supplies a nested per-async-flow sink before any default
  file/log-maintenance action, receiving the existing escaped/redacted line.
  With no capture, ordinary default logging remains. Logging failures still do
  not break application behavior. Tests invoke no normal AppData log writes.
- PrivateKeyLoader maps CryptographicException into its existing useful unreadable
  key error, keeping inner cause without putting passphrases/key bodies in the
  application-facing message. No key conversion or source rewrite was added.
- `scripts/check-sshnet-security.ps1` validates reviewed configuration before any
  native/network operation, restores app/test graphs with auditing enabled and a
  fresh per-run HTTP cache, snapshots those graphs, then retrieves official NuGet
  index/pages. It validates the complete page schema and uses the selected SDK's
  NuGet.Versioning parser. Only official HTTPS page URLs may be dereferenced.
  Two known applicable advisories or any high/critical subtree finding block;
  moderate subtree findings are reported. Broader security gaps remain blocking.

Only four of the original 40 C# files changed: SftpFileSystem,
ConnectionTestService, LoggingService and PrivateKeyLoader. Existing dirty
SftpWriteBehind and every other original source hash remain unchanged. New source
is HostKeyPolicy; independent new tests/fixtures were handed over separately.
No source bulk formatting occurred.

## Discovered and corrected failures

The first implementation passed all 21 synthetic cases and all 54 actual tests.
Read-only parent review then found a schema bypass: an HTTP-200 JSON error object
could be counted as nonempty advisory data while containing no matching package.
Implementation now validates all package/advisory entries, including unrelated
ones. A nonempty valid base is required; an empty update dictionary is allowed.
Supporting probes execute the actual production validator: error envelope, empty
base, empty update, unrelated bad range and valid base, **5/5 passed**. Script/log:
`.dotnet-home/sshnet-remediation/probe-advisory-schema.ps1` / `schema-probe.txt`.
The frozen acceptance was not edited. Subsequent enterprise execution passed 21/21.

The first actual audit failed visibly because the real SDK writes assets schema
version 4 while fixtures use version 3. The validator now explicitly supports 3/4;
no unknown schema is silently accepted. Failed log `audit-actual.txt` and raw run
`a22477db95fb4bd0bd5e52477aa81f51` are retained. Corrected direct audit exited 0;
`audit-actual-final.txt`, raw `8d6aedf645754acfba085ce7faaabc1b`.

## Actual commands and results

Commands below ran from enterprise root using the previously checksum-verified
local SDK 10.0.403, selected via process PATH/DOTNET_ROOT/DOTNET_ROOT_X64. No global
installation/environment changes. Reviewed local MSBuild/network access was used;
the execution shell exits afterward and scripts restore caller location/home/cache.
Logs are under application `.dotnet-home/sshnet-remediation/`.

| Command | Actual outcome |
|---|---|
| `pwsh -NoProfile -File community/scripts/test-sshnet-security.ps1` | Exit 0; 21/21; `synthetic-first.txt`; artifact `sshnet acceptance a2f9dd17d190439e971ed604f488b479` |
| `dotnet test community/tests/DriveLink.Import.Tests/DriveLink.Import.Tests.csproj -c Release --results-directory community/.dotnet-home/sshnet-remediation/first-implementation-tests --logger trx` | Exit 0; 54/54, 0 failed/skipped; `tests-first.txt` and fresh TRX |
| `pwsh -NoProfile -File community/scripts/check-sshnet-security.ps1` | Corrected exit 0; current restore/source; four subtree packages, zero applicable/blocking findings |
| `pwsh -NoProfile -File community/scripts/check.ps1` | Exit 1; audit/build/54 tests pass; style plus seven required gap groups block; `standalone.txt` |
| `pwsh -NoProfile -File scripts/check.ps1` | Exit 1; 6/10/15/25/21 fixture suites, child audit/build/54 tests, eight XML/one JSON, harness build and Hugo nine-page memory build pass; child style/gaps, skipped live conformance and seven enterprise gap groups block; `enterprise.txt` |

Fresh standalone TRX: `.dotnet-home/test-results/f16ee8f5f7494b38864c5c1c54a16472/`.
Enterprise child TRX: `1243046925f34c23a72118753f293eb7/` under that same prefix.
Both report found=54 ran=54 failed=0 skipped=0 and native exit 0. The original 22
importers remain unchanged; new cases cover eight valid fixture families/encryption
states, generated PEM, refusals, six identity decisions and three capture behaviors.

Enterprise synthetic security artifacts: `.dotnet-home/sshnet acceptance 4d9380583a6b46e39e6ddcbc7d734525/`.
Actual standalone and child audit runs are respectively
`.dotnet-home/sshnet-security/a3effa6cc91346fdbb7100dcf998f48f/` and
`9ce6204d140042e887f12872ba165f6b/`. Each retains raw index/pages, retrieval hashes/
times, restored graph snapshots, SDK/native output and decisions. The latter
observed 7,493 advisory records at 2026-11-06T21:06:13Z. Its source index reports
base updated Nov 4 and update Nov 6 05:49 UTC. These are source publication times,
not claims about upstream freshness; current HTTP retrieval is the evidence boundary.
Known ranges are `(, 2025.1.0]` and `(, 2026.0.0)`, neither matching 2026.0.0.

Both full style reports remain red: app whitespace 663 suggestions, app style
204, importer whitespace 162, importer style 0. Raw directories:
`.dotnet-home/csharp-style/215ab82aad67499d8a67ba581fd9ca66/` and
`4a82bd79071b47208908708476b2b047/`. Those runs preceded normalizing only the new
HostKeyPolicy file's 34 LF endings to the configured CRLF. Explicit new-helper-only
read-only whitespace/style checks then both exited 0 (`new-helper-whitespace.txt`,
`new-helper-style.txt`). No legacy file or frozen test was formatted afterward.
No additional full test rerun was required for that line-ending-only change.

NU1510 for the redundant System.Text.Json reference remains. Frozen tests produce
xUnit2031/xUnit1051 analyzer warnings; these are not vulnerability advisories and
were not silenced or edited. Hugo's languageCode warning remains. The two previous
SSH.NET NU1903 warnings no longer occur, backed by actual graph and source evidence
rather than warning absence alone.

## Limits and human review

Offline shared-policy tests and source wiring review do not execute an actual SSH
host-key callback or handshake. Key tests cover selected RSA families/ciphers,
not all customer algorithms. No application launch, user configuration/registry/
credential-store access, live SFTP/authentication/WinFsp, mount/read-only/reconnect
or integrity/performance journey, installer lifecycle, signing or deployment was
performed. Broad secret/static/dependency coverage, locks, CI, host completion and
human review enforcement remain gaps. Existing release-version mapping is unresolved.

The local evidence supports the selected package and isolated contracts against
the observed feed. The parent will record fresh read-only review and the person
will review the exact change and decide finding closure. Findings remain **pending
human review**, not agent-closed; no overall Agent804 level/full verification is claimed.

## Explicit restore verification

The audit now explicitly restores both `DriveLink.csproj` and
`tests/DriveLink.Import.Tests/DriveLink.Import.Tests.csproj` before reading their
graphs. Each restore has its own raw log and independently blocks the audit on
native failure or unavailable advisory data. This removes the dependency on the
test project's reference to refresh the app graph.

From the enterprise root, `pwsh -NoProfile -File scripts/check.ps1` ran with local
SDK 10.0.403 and exited 1. All 21 SSH.NET fixtures passed, both explicit restores
ran, and the current NuGet audit returned four subtree packages, zero applicable
advisories and zero blocking findings. All 54 application tests passed with zero
skips. The harness and Hugo builds passed. Existing style violations and required
gaps, including skipped live conformance, kept the enterprise check nonzero.
The PowerShell parser reported no errors and all 14 frozen artifact hashes matched.

App-relative raw evidence is in `.dotnet-home/sshnet-security/9c50ccd4c850418e8782ee48ea65f76b/`,
including `restore-DriveLink.txt` and `restore-DriveLink.Import.Tests.txt`.
The enterprise log is `.dotnet-home/sshnet-remediation/enterprise-explicit-restore.txt`.
The two findings await the developer's closure decision.

## 2026-11-28: owner closure

The person directing the work wrote "SSH.NET findings are closed." That closes
GHSA-mggc-4xg6-vcxf (CVE-2026-85756) and GHSA-q939-rpr3-3284 (CVE-2026-48798)
for this application. The 2026-11-06 statement that closure was still pending
was true on that date. This entry does not re-run the audit.

The closure rests on the evidence above: resolved SSH.NET 2026.0.0, no maintained
`ScpClient` consumer, and a fresh-feed gate that reported neither advisory
applicable and no high or critical SSH.NET subtree finding. It does not accept
a later advisory, a live handshake, WinFsp mounting, or a broader security scan.
The ordinary check still fails if either advisory applies again.
