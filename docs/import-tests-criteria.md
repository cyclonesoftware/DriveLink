# First application tests: approved scope and independent handoff

2026-11-03. The person approved "xUnit v3 with isolated import tests" after
reviewing the test-only dependency and security-test scope. Continue Agent804 adopt
using spec's separate acceptance/implementation contexts. No app behavior change,
Stop hook, package upgrade to existing runtime dependencies or live service.

## Scope and mechanisms

Add a Windows/.NET 8 test project under this repository's `tests/`, referencing the
actual application assembly (not copied implementation source). Test-only package
sources reviewed: xUnit's package documentation and the publisher's NuGet pages.
Pin compatible exact versions of xUnit.net v3, its VSTest adapter and
Microsoft.NET.Test.Sdk with private assets; use existing `dotnet test` through the
PowerShell check. Available SDK: 9.0.320; .NET/WindowsDesktop runtime: 8.0.33.
Current published candidates: `xunit.v3` 4.0.2, `xunit.runner.visualstudio` 4.0.1,
`Microsoft.NET.Test.Sdk` 18.11.0. Validate compatibility; report source/restore
problems rather than introducing other packages or tooling. No global template
installation. Keep app compilation/publish inputs free of test source/assets.

References:
- https://xunit.net/docs/nuget-packages-v3
- https://xunit.net/docs/getting-started/v3/microsoft-testing-platform
- https://www.nuget.org/packages/xunit.v3
- https://www.nuget.org/packages/xunit.runner.visualstudio
- https://www.nuget.org/packages/Microsoft.NET.Test.Sdk

## Approved observable application criteria

Using explicit synthetic input paths and the existing public importer contract:

1. Valid SSHFS-Win Manager records map host, display name, port, username, remote
   path and normalized preferred drive letter into user-owned connection profiles.
2. Blank host records are ignored. Missing/blank optional display name or remote
   path uses the documented host/root defaults; invalid ports use 22 and an invalid
   or missing drive letter is unassigned. Valid boundaries remain valid.
3. Imported profiles have fresh IDs, never auto-connect and require credentials at
   connection time. Supplied password, source identity, authentication/private-key
   fields and passphrase content are not copied into the resulting credentials.
4. Missing, malformed or JSON-null input produces the documented import failure,
   not a silently successful import. An empty list is valid and returns no records.
5. Import reads do not modify the input or persist profiles. Fixtures are unique
   disposable directories with synthetic data only; no default AppData paths,
   registry reads, SFTP/native mounting, UI launch, real keys or production files.

These characterize existing behavior: passing baseline scenarios remain passing.
Do not change application semantics or weaken tests to manufacture red/green.
Report an actual discrepancy for human review before changing app implementation.

## Approved observable runner criteria

6. The application PowerShell check runs the configured test project with
   `dotnet test` and a fresh per-run machine-readable result directory. It prints
   found, ran, failed and skipped counts from the current report, not hardcoded
   values. There are no silent test filters, exclusions, quarantines or retries.
7. Positive all-passing results pass the test stage. Native nonzero exit, a failed
   or skipped result, zero expected tests, absent/malformed/inconsistent results,
   or a stale report from a previous invocation cannot produce a passing stage.
   Missing discovery/results are reported as unavailable, not a successful test run.
   Retain report details/counts when a failing native command still produces them.
8. Missing test configuration remains an explicit zero-test failure (important for
   partial/distributed check installations). Existing PowerShell acceptance fixtures
   remain unchanged. No Python or new test-runner framework for PowerShell.
9. Standalone/enterprise commands continue their other stage/gap reporting after
   test failures. Required remaining quality/security/runtime/CI gaps keep the
   aggregate nonzero even when the application test stage passes. Document the
   small exercised boundary without implying mounting/security completeness.

## Handoff and evidence

Application base `764822ee4b06d8890776000325b79ce88a919cce`, current task branch
`codex/import-tests`, plus earlier uncommitted check work and pre-existing source
edits. Enterprise remains on `codex/agent804-check`. Preserve both working trees.
No current ADR/risk-zone/model-routing file was found for this increment; no
accepted decision is changed. Do not add a dependency or security behavior beyond
the approved scope. Human reviewer/finding ownership is still an open project choice.

The independent acceptance author receives this file and public application
contracts. They create/freeze the .NET test project/tests and PowerShell runner
acceptance fixtures, and record baseline results before runner implementation.
Minimal project/solution setup to exclude test sources from app compilation is
allowed; no C#/XAML application implementation edits. The implementation context
then receives the exact artifacts/hashes/results and only changes runner
integration/docs needed to satisfy these criteria. Writers run sequentially.
All existing acceptance files remain frozen. Isolated runner fixtures use native
stubs and synthetic reports under ignored scratch space; they are not app coverage.

Run real application tests twice to check isolated/repeatable execution, then the
standalone and enterprise checks once. Record command/exit/report counts, separate
expected aggregate red from test-stage success, and preserve unresolved build or
security failures. No commits, pushes, installer publishing or deployment.

## Result: scoped increment built and exercised

The approved pinned candidates restored successfully from the reviewed official
NuGet source with local access. All test packages have private assets. No new
runtime dependency version was introduced. Test sources/assets are excluded from
the application project inputs; importer C# implementation is unchanged.

Independent acceptance authoring and fresh runner implementation used the frozen
[handoff](../tests/import-tests-handoff.md). All six frozen setup/test artifact
hashes remain unchanged, including the two earlier root PowerShell suites.
No acceptance tests were weakened or rewritten during implementation.

Application characterization already passed before runner implementation: two
separate runs each exit 0, found=22 ran=22 passed=22 failed=0 skipped=0. Runner
acceptance was red for missing integration (3 pass/12 fail), then green (15/15,
exit 0) with the same frozen acceptance script. No false application red phase
was manufactured for this existing behavior.

The integrated standalone check passed its app build and actual 22-test stage,
then exited 1 for seven remaining gap groups. Enterprise passed its three fixture
suites (6+10+15), importer tests, XML/JSON, harness build and Hugo, then exited 1
for child gap status, skipped live conformance and remaining enterprise gaps.
Initial restricted execution still fails MSB4184; reviewed local execution is not
clean-clone/CI evidence. Commands and logs are in the
[application adoption record](agent804-adoption.md).

Current standalone TRX directory:
`.dotnet-home/test-results/61e27a503dd74fd3a657531f10932cfa/`, report SHA256
`54AAD8EE615AFC947FB252C7D32EE9D8A8C03362C838C32F7E5C1306B8F95D1F`.
Enterprise-invoked TRX directory:
`.dotnet-home/test-results/450c73dd15cd478e8c0dcd85367698b2/`, report SHA256
`D36A41FBBCC31B51396D3A53D1FF634563D87474EE65FE410B11FE80C2BD2A8E`.
No ADR or accepted decision was changed. Full style/security/runtime/CI coverage,
locks/toolchain pins and human review enforcement remain gaps. The Stop hook
stays skipped; no full verification or overall Agent804 level is claimed.
