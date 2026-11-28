# Frozen independent SSH.NET security acceptance

2026-11-06. Separate acceptance context, before production implementation, under
the person's agreement to [spec v1](../docs/specs/sshnet-security-remediation.md)
and [security requirements r1](../docs/security.md). No source/runtime package
upgrade or live operation was performed. The human reviewer remains the person.

## Exact artifacts and baseline

[Artifact manifest](sshnet-security-artifacts.json) gives community-relative paths
and SHA256 for both new test sources, test project setup, all eight key fixtures,
fixture README/license and unchanged importer source. Manifest SHA256:
`E229BE7AC1DFA8FF544C73CDC2BB612EE930CF55169EC4AB763F3DE066C23567`.

- `scripts/test-sshnet-security.ps1`:
  `C64CC3786246ACB682B18CA1ADC144EE4F7DA32E9577B8C801335D49C14D42E1`.
- `tests/DriveLink.Import.Tests/SshNetSecurityTests.cs`:
  `BE046B0D0B8E0095C6BB9847D4B9689D66C6E0BA045401CD66C2CCDDCD6DCF89`.
- Test project setup adds only embedded `Fixtures\SshNet\Key.*` resources;
  framework/package versions, VSTest and project reference are unchanged.
- Existing importer source remains
  `411722579C319E40375666AB1EF1F8FFD07C7DC257EC3D033BD117CEEC74E325`.

Both repositories are on `codex/sshnet-remediation-spec`, based on enterprise
`b546f494955fa67575d8bdb071cead41cc3f0320` and application
`764822ee4b06d8890776000325b79ce88a919cce` plus extensive pre-existing dirty work.
Exact 66-file contents/hashes and Git manifests/patches are preserved in ignored
application `.dotnet-home/sshnet-remediation/baseline/`. This includes the dirty
SftpFileSystem/SftpWriteBehind input; never blanket restore/reset this checkout.

## Fixtures and isolation

Eight public test-only RSA fixtures are from official SSH.NET tag `2025.1.0`,
`test/Data/`, with upstream MIT license retained. Source README names paths,
passphrase and scope. Upstream `PrivateKeyFileTest.cs` confirms these format/key
examples and passphrase `12345`. This is PEM/OpenSSH/PPK v2/PPK v3 coverage, encrypted
and plain; not every algorithm/cipher. An extra test generates a disposable RSA
PKCS#1 PEM through the application's export API. Fixtures are embedded and copied
under fresh test-output directories, with neutral filenames so an upstream
filename containing `12345` cannot masquerade as a passphrase leak.

Tests access explicit synthetic paths only. Missing logging-capture interfaces
fail before any logger call. No ordinary service network connection, actual
callback/event or WinFsp instantiation occurs. The policy/wiring proof is explicitly
not a real SSH handshake or mounting test. Capture tests exercise actual logger
format/redaction through the planned sink, not real AppData files.

## Planned minimal production interfaces

1. Public static `DriveLink.Services.HostKeyPolicy.Evaluate(string? trusted,
   string? presented)` returns a decision with public properties `CanTrust` (bool),
   `IsFirstUse` (bool), `TrustedFingerprint` (string?) and `PresentedFingerprint`
   (string?). The agreed normalization/ordinal comparison and existing first-use
   policy are preserved. Both actual callback implementations must consume that
   decision for `e.CanTrust`; mount retains first-use profile mutation, diagnostics
   never overwrite it. Pool/monitor attach `VerifyHostKey` as before. Source-wiring
   acceptance binds the evaluated variable to CanTrust, so an unused helper does
   not pass. Fresh human/code review remains necessary for full callback semantics.
2. Public static `LoggingService.Capture(Action<string> sink)` returns IDisposable.
   Capture is per async flow, nestable, restores the previous sink, and receives
   the same formatted/escaped/redacted line before any default filesystem/log
   maintenance operation. No capture preserves normal production logging behavior.
   Capture does not redefine redaction as a generic private-key-content scanner.
3. Portable `scripts/check-sshnet-security.ps1`, no bypass flags. It restores and
   validates the reviewed package/graph and fetches current official NuGet
   vulnerability index/pages; the normal check invokes it. Native/source/data
   failures cannot pass. Raw per-run evidence remains under ignored scratch.

These minimal test seams were reviewed with the parent before freeze. They are
not an invitation for broader architecture or security-policy changes.

## Actual baseline commands and results

Commands ran from enterprise root, selecting the verified local SDK 10.0.403
process-locally via PATH/DOTNET_ROOT/DOTNET_ROOT_X64. MSBuild used reviewed local
access. Logs below are under application ignored
`.dotnet-home/sshnet-remediation/acceptance-author/`.

| Command | Actual result |
|---|---|
| `dotnet test community/tests/DriveLink.Import.Tests/DriveLink.Import.Tests.csproj -c Release --results-directory community/.dotnet-home/sshnet-remediation/acceptance-author/frozen-baseline-tests --logger trx` | Exit 1; 54 discovered/executed, 44 passed, 10 failed, 0 skipped; log `csharp-frozen-baseline.txt`, fresh TRX in named directory |
| `pwsh -NoProfile -File community/scripts/test-sshnet-security.ps1` | Exit 1; 4 cases, 3 intended failures, SFTP source guard passes; log `audit-frozen-red.txt`, artifacts `.dotnet-home/sshnet acceptance e02d6c6db4934a229970aa67c36e91bc/` |
| PowerShell parsers for acceptance and its embedded child | Zero syntax errors |
| Explicit new-test-only format, then read-only whitespace/style verification | Exit 0 for both verification commands; `new-test-whitespace.txt`, `new-test-style.txt`; no old source/test formatted |

C# ten failures: six missing HostKeyPolicy decisions and three missing Capture
interfaces are planned red. One is a genuine existing loader defect: encrypted
AES-256 PEM with the wrong passphrase throws raw CryptographicException
(`Padding is invalid and cannot be removed`) rather than its documented useful
InvalidOperationException mapping. That case remains unchanged for a minimal fix
under AC-4. All original 22 importer cases and 22 of 23 key cases already pass;
do not manufacture failures for those correct behaviors.

The first authoring run (`csharp-baseline.txt`) had 18 failures because upstream
filenames encoded the known passphrase. This was a fixture validity defect,
corrected before freeze using neutral disposable filenames without weakening the
no-disclosure assertions. `csharp-baseline-final.txt` and the finalized/formatted
artifact's `csharp-frozen-baseline.txt` both report 44 passed / 10 failed.

## Audit fixture contract and unexecuted cases

The four baseline cases check reviewed pin/TFM/VSTest, real policy callback wiring,
direct SFTP without new SCP/shell fallback and the planned audit entry point.
The absent wrapper is intended red. Once it exists, 17 additional cases run in
disposable standalone paths with spaces (21 total). These are not yet exercised:

- Matching patched graph, fresh successful restore, current index/page retrieval
  and visible resolved package; positive passes only the narrow audit.
- Vulnerable root, declared/resolved mismatch, synthetic current-version root
  critical advisory, transitive critical advisory, native exit 23, unavailable
  source, malformed JSON, empty index/page, invalid range, unsafe source URL,
  missing graph and stale prior evidence each fail visibly.
- Missing complete prerequisite configuration fails before any native/HTTP call.
- Moderate transitive and unrelated critical findings do not silently expand this
  agreed high/critical SSH.NET-subtree gate into full security closure.

Child functions replace `dotnet`, Invoke-WebRequest and Invoke-RestMethod only
inside that child; no actual fixture network calls/builds are intended. Native
metadata supports --version/--info/--list-sdks/--list-runtimes, then successful
restore or package-list JSON; the approved installed SDK location is supplied
for legitimate NuGet.Versioning.dll range parsing. The seam is a PowerShell
function, not an Application command. Parent/implementer must preserve that
testing seam instead of resolving an actual executable around it.

Advisory response schema is official NuGet index plus package/range pages. Source
last-update timestamps are not an arbitrary freshness TTL: current retrieval is
required, and a preseeded old clean report cannot satisfy a failed current query.
Do not dereference file/arbitrary-host URLs supplied by an untrusted index. Actual
feed/restore execution and raw evidence remain S2/S4 work, not proved by fake data.

## Next context

Fresh implementation receives spec, plan, this exact handoff/manifest and red
artifacts. Keep acceptance frozen; suspected wrong expectations return for review.
Run actual tests and all applicable existing 6/10/15/25 contracts, current TRX,
app/harness builds, real audit and aggregate checks; keep legacy style and broader
required gaps nonzero. Historical migration unchanged-dependency assertion stays
historical; do not edit it to manufacture green. No live handshake/SFTP/WinFsp,
customer algorithm matrix, installer, deployment or finding closure is established.
