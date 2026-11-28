# Frozen independent acceptance handoff

2026-11-03. Criteria: `docs/import-tests-criteria.md`. Application base:
`764822ee4b06d8890776000325b79ce88a919cce`, task branch `codex/import-tests`,
including pre-existing uncommitted edits. No application C#/XAML implementation,
runner implementation, runtime package, solution, root acceptance fixture, hook,
commit or live operation was changed by the acceptance author.

## Artifacts frozen before runner implementation

SHA256 (paths relative to this application checkout):

| Artifact | SHA256 |
| --- | --- |
| `DriveLink.csproj` | `222D8AC5101D9103E8169E959458891CE17C35969AE21AA801BE98CBE353741C` |
| `tests/DriveLink.Import.Tests/DriveLink.Import.Tests.csproj` | `16FC7888152E86FBDE94BEE7844E3D0C442CB7AACBEAED951D11641D60628FD7` |
| `tests/DriveLink.Import.Tests/SshfsWinManagerImportTests.cs` | `411722579C319E40375666AB1EF1F8FFD07C7DC257EC3D033BD117CEEC74E325` |
| `scripts/test-application-test-runner.ps1` | `1DF329986CB8E3F12A08134754CE1F152A01897EB39859C10CCB9EB2BD8689FC` |

The only production project setup is removal of `tests/**` from Compile,
EmbeddedResource, Resource, Page, None and Content inputs. The test project uses
an actual ProjectReference, Windows .NET 8, WPF framework reference and win-x64,
with VSTest explicitly selected (`UseMicrosoftTestingPlatformRunner=false`).
It introduces no global MTP configuration or installed templates.

Root frozen acceptance hashes remain unchanged:
`scripts/test-check.ps1`: `B02E771C6E9287D9E0FD96F6F56C63D974DEE1B3890260F98FF6660D1E5B7407`;
`scripts/test-standalone-check.ps1`: `EC3CD8A878D5EBBF3CF37DF6A38EFCA3705E17694492ED8619E903C5DA779A85`.

## Reviewed dependencies and commands

Reviewed publisher documentation and official NuGet package pages on 2026-11-03:

- https://xunit.net/docs/nuget-packages-v3 (VSTest adapter and .NET 8 support)
- https://www.nuget.org/packages/xunit.v3 (4.0.2; includes mtp-v2 transitively)
- https://www.nuget.org/packages/xunit.runner.visualstudio/4.0.1 (.NET 8 support)
- https://www.nuget.org/packages/Microsoft.NET.Test.Sdk (18.11.0; VSTest integration)

All three direct test packages are version pinned with PrivateAssets=all.
SDK 9.0.320 and existing .NET/WindowsDesktop 8 runtime were used. SDK/cache/registry
access required reviewed sandbox escalation. The first unprivileged restore failed
MSB4184 because registry access was denied; the same restore with approved access
succeeded, exit 0. No compatibility fallback package was needed.

Commands from the enterprise root `C:/Users/Michael/Repos/DriveLink` (set
`$env:DOTNET_CLI_HOME = Join-Path (Get-Location) 'community/.dotnet-home'`
before restore/test):

```powershell
dotnet restore community/tests/DriveLink.Import.Tests/DriveLink.Import.Tests.csproj --source https://api.nuget.org/v3/index.json
dotnet test community/tests/DriveLink.Import.Tests/DriveLink.Import.Tests.csproj -c Release --no-restore --results-directory community/.dotnet-home/import-baseline/run1 --logger 'trx;LogFileName=import.trx'
dotnet test community/tests/DriveLink.Import.Tests/DriveLink.Import.Tests.csproj -c Release --no-restore --results-directory community/.dotnet-home/import-baseline/run2 --logger 'trx;LogFileName=import.trx'
pwsh -NoProfile -File community/scripts/test-application-test-runner.ps1
pwsh -NoProfile -File community/scripts/check.ps1
pwsh -NoProfile -File scripts/check.ps1
```

Both real importer runs: exit 0; TRX total=22 executed=22 passed=22 failed=0
notExecuted=0. VSTest 17.14.1. Report paths are the explicit run1/run2 directories
above, each `import.trx`. SHA256:
run1 `2AC04A42E03F7E4160EEAD2AA5AE98187E176258FB352090B11F38C2A240B320`;
run2 `40F99DC8CE24D8C6FB5804EF9A9083177E87C8A7881B2BE66D32CC0E9E93AB31`.
No existing behavior discrepancy was observed.

## Runner baseline and handoff contract

Runner acceptance: exit 1; found=15 ran=15 passed=3 failed=12 skipped=0.
The red cases expose the current check's absence of native test execution,
current-report counts and per-run result directories. Missing configuration and
continued blocking gaps already behave correctly. Exact fixture evidence is retained:
`C:/Users/Michael/Repos/DriveLink/community/.dotnet-home/import runner acceptance 1ccb5a18b808404a8684d89d6f133411/`.
It contains results.json, per-scenario native JSONL, output and result-directory
logs, plus the synthetic native stub. The stub was separately invoked through its
native cmd wrapper with a spaced path and logger argument: exit 0; XML parsed,
total/executed/passed=3 and failed/notExecuted=0. Self-check evidence is in
`stub-selfcheck.jsonl`, `stub-selfcheck.directories.txt` and `stub selfcheck results/`.

The configured synthetic project uses the real project's relative path
`tests/DriveLink.Import.Tests/DriveLink.Import.Tests.csproj`. Fixtures copy the
actual portable check distribution (excluding acceptance scripts), invoke it from
another cwd, and restrict PATH to synthetic native tools plus PowerShell/System32.
The adapter is expected to use `dotnet test` with an explicit per-invocation
results directory and TRX report. Reports model three passed, one failed, one
skipped, zero, missing, malformed and inconsistent evidence, native exit 23 with
passing report details, then a reportless invocation after a passing report.
Expected count semantics: ran=executed, skipped=notExecuted. No filters or retries.
Missing reports must fail/unavailable with zero current counts, never reuse history.
Keep these acceptance artifacts unchanged while implementing the runner.

Standalone baseline exit 1: build passes; test stage explicitly fails with all
counts zero; seven blocking gaps continue. Enterprise baseline exit 1: frozen
runner fixtures 6/6 pass, standalone fixtures 10/10 pass, community failure retained,
XML/JSON, conformance build and Hugo pass; runtime stage and remaining gaps fail.
Full outputs retained as `.dotnet-home/import-baseline/standalone.txt` and
`enterprise.txt` in the application checkout. No installer publish/build was run.

## Limits and retained findings

Build/restore emitted existing SSH.NET 2025.1.0 NU1903 advisories
GHSA-mggc-4xg6-vcxf and GHSA-q939-rpr3-3284. They remain unresolved and were not
waived or hidden. Hugo reported an existing languageCode deprecation warning.

These tests cover only explicit synthetic importer paths and observable model
fields; they do not launch UI, load real keys, access default AppData files,
registry configuration, SFTP or WinFsp. File non-modification/persistence assertions
observe only the disposable fixture directory. No process-wide filesystem audit
or general security assurance is claimed. No mounting, DPAPI, installer, network,
full quality/security scanning, locked restore, CI enforcement or hook enforcement
was verified. Aggregate red remains required even after this test stage passes.
