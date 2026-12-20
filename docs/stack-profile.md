# Windows desktop stack profile

Status: Draft. The partial PowerShell check is implemented; remaining mechanisms
are proposed. Updated 2026-11-06. Owned by this application repository;
usable standalone. Authority: [AGENTS.md](../AGENTS.md).

## Scope and standards

Current application: `net10.0-windows`, C#, WPF, nullable reference types, minimal
WinForms interop, CommunityToolkit.Mvvm, SSH.NET, winfsp.net and System.Text.Json.
Exact direct versions are in [DriveLink.csproj](../DriveLink.csproj).

Adopt [Microsoft .NET conventions](https://learn.microsoft.com/en-us/dotnet/csharp/fundamentals/coding-style/coding-conventions)
with four spaces, Allman braces, file-scoped namespaces, PascalCase public members,
camelCase locals and `_camelCase` private instance fields. Use expression-bodied
members where clear and consistent with surrounding code. Keep nullable checking.
Application-owned `.editorconfig` covers C# whitespace and IDE0005/IDE0011/IDE0161; naming remains guidance.

Preserve MVVM responsibilities and explicit UI-thread contracts. Public interfaces
document non-obvious inputs, outputs, failures, effects and concurrency; comments
explain constraints and reasons. Review security changes by their effects, including
changes presented as tests or tooling.

## Baseline mechanisms

| Concern | Proposed mechanism | Current evidence / remaining choice |
|---|---|---|
| Toolchain | Approved SDK in `global.json`; pinned analysis/tool versions | 10.0.405 pinned with latestFeature roll-forward and prerelease false (2026-12-19: 10.0.403 bundled the vulnerable runtime 10.0.14); checks require exactly 10.0.405, which bundles runtime 10.0.16; full reproducibility, publishing/native/customer OS proof remain gaps |
| Dependencies | NuGet integrity lock files, locked restore, publisher/identity/build-behavior review | Direct versions exist; committed locks and review evidence absent |
| C# format | SDK `dotnet format --verify-no-changes`; separate fix operation | Separate whitespace/style check on both projects with --no-restore; only IDE0005/IDE0011/IDE0161; legacy violations block, naming/broader lint pending |
| C# analysis/types | Compiler, nullable analysis, explicit SDK analysis level and rule severities | Nullable enabled; analysis configuration/fail policy pending |
| XAML format/lint | Pinned dedicated XAML formatter and WPF compilation | Formatter selection pending; `dotnet format` does not cover XAML |
| Tests | xUnit v3 4.0.2, VSTest adapter 4.0.1, Microsoft.NET.Test.Sdk 18.11.0; test-only private assets | 54 isolated importer/security cases exercised; broader contract/security/runtime coverage pending |
| Integration | Real WinFsp/SFTP with disposable server and isolated storage | Enterprise working tree has conformance harness; standalone coverage and execution pending |
| Architecture | Tests for declared dependency directions, cycles and shared rules | Contracts and enforcement need definition |
| Maintainability | Explicit CA1502 complexity rule, size and duplication checks | Measure first; thresholds and duplication-tool selection pending |
| Security | Narrow SSH.NET/subtree audit plus proposed broader secret/static/dependency scans | Current official feed/graph gate and isolated refusal tests exercised. Person closed GHSA-mggc-4xg6-vcxf and GHSA-q939-rpr3-3284 on 2026-11-28. Broader tool selection and coverage remain open |
| Documentation | Instruction budgets, link/example checks, meaningful contract review | Checks pending |
| Changelog/review | Change-linked notes; person reviewing exact revision | CI/review enforcement not established |

References: [SDK analysis](https://learn.microsoft.com/en-us/dotnet/fundamentals/code-analysis/overview),
[format verification](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-format),
[CA1502](https://learn.microsoft.com/en-us/dotnet/fundamentals/code-analysis/quality-rules/ca1502),
[NuGet auditing](https://learn.microsoft.com/en-us/nuget/concepts/auditing-packages).
The person authorized the .NET 10 compatibility increment on 2026-11-06.
[ADR 0001](adr/0001-use-dotnet-10-for-the-supported-desktop-baseline.md) was Accepted on 2026-11-28. Acceptance freezes the baseline choice. It does not prove mounting, installer lifecycle, or the deployed Windows estate.
See [migration evidence](evidence/0001-dotnet-10-baseline.md) and
[local SDK setup](plans/net10-migration.md#using-the-verified-local-sdk).
Publishing, native WinFsp, UI/DPAPI, supported customer Windows and release readiness
remain unverified; the profile does not authorize additional runtime dependencies.

## Partial check and intended full contract

The SSH.NET increment adds the [current behavior/security contract](sshnet-security.md).
The check first invokes `scripts/check-sshnet-security.ps1`, preserving its failure
and continuing remaining stages. It restores app/test graphs, observes current
official advisory data and leaves raw per-run evidence under ignored scratch.
The 21 synthetic audit contracts run separately from the enterprise command.
Only SSH.NET and its dependency subtree are covered. The person closed the two
known advisories on 2026-11-28. This does not fill broader security, freshness,
or runtime gaps.

From the application repository root (implemented partial runner):

```powershell
pwsh -NoProfile -File .\scripts\check.ps1
```

The script resolves its own repository root and can run from any working directory.
After build/test restore prerequisites, it runs `scripts/check-csharp-style.ps1`:
separate `dotnet format whitespace/style --verify-no-changes --no-restore` calls
for both actual projects, without maintained-source exclusions or include narrowing.
Style selects only IDE0005/IDE0011/IDE0161. All four targets run after native
failure; missing configuration/projects fail before any native command. Raw JSON
and output remain in `.dotnet-home/csharp-style/`. Existing violations fail.
`scripts/format-csharp.ps1 -Path <explicit C# files>` shares the same policy and
has no bulk default. It rejects invalid/outside/generated/build/scratch paths.
It invokes `dotnet build DriveLink.csproj -c Release`, checks the native exit status,
and continues reporting gaps after a build failure or missing tool. It then runs
`dotnet test tests/DriveLink.Import.Tests/DriveLink.Import.Tests.csproj -c Release`
with an explicit fresh results directory and TRX logger, without filters or retries.
Current report counters must agree with actual result entries. Missing, malformed,
inconsistent, stale or empty results, a nonzero native exit, non-passing summary
or result counters, and failed/skipped tests fail the stage. Counts remain visible
when a failing command produces valid evidence. Missing configuration fails with
`found=0 ran=0 failed=0 skipped=0` and unavailable discovery; no prior report is
reused. Broader style, architecture, maintainability,
security, locked restore/toolchain, documentation/CI/review and runtime integration
gaps remain blocking. Passing build and importer tests leave the command nonzero.

CLI scratch uses ignored `.dotnet-home/` in this checkout; the caller's location and
`DOTNET_CLI_HOME` are restored. Ordinary NuGet restore may fetch pinned dependencies.
No enterprise parent, Python, global tool installation,
source formatting, app launch, live service or hook is used. The Stop hook remains
deferred. The enterprise command runs the 15 synthetic native/TRX runner acceptance
fixtures without recursive application-check execution. Runner acceptance fixtures
are not application coverage. See [importer criteria](import-tests-criteria.md),
[frozen handoff](../tests/import-tests-handoff.md) and
[portable evidence](agent804-adoption.md).

Intended full order: validate prerequisites/tool versions; locked restore; non-writing format,
lint and maintainability checks; build/type and architecture checks; documentation
checks; secret/static/dependency scans; isolated unit, contract, security and
representative integration tests.

Every required stage reports pass, fail or unavailable, with command, reason and
next action. Missing prerequisites, empty expected test discovery, scanner errors
and unavailable/stale advisory feeds fail full verification. Print found, run,
failed, skipped and excluded test counts per target. No silent retries; quarantine
requires visible reason and ownership. Auditing remains enabled. Checking must not
rewrite source or contact production services.

A separate format operation can repair explicitly requested files. A future quick
mode must name omissions and cannot claim full verification. CI invokes the same
full check from committed state and provisions Windows, WinFsp and disposable SFTP
for required integration coverage. Isolate ports/storage/drive letters and hook
state if concurrent development is later introduced.

## Rule mapping and remaining gaps

| Rules | Planned protection / explicit gap |
|---|---|
| IN-1/3/4/5, CK-2 | Root guidance links here; add budgets, path and executable-example checks |
| CK-1/4/6/8, RV-1 | Partial script and explicit gaps implemented; editor feedback, clean CI and required human review pending |
| ST-1 | Limited pinned C# whitespace/style check exercised; legacy failures block; XAML/naming/broader analysis pending |
| GR-1/2/3/4/7 | Test-only data, branches and human authority in guidance; effective permissions/completion gates need actual-host records |
| GR-5/6 | No unattended/data-script baseline; require bounded scope and dry-run defaults if introduced |
| SK-1/2 | Prove reproducible bootstrap and a representative allowed/refused journey in CI |
| TS-1..12 | Independent importer criteria/tests and runner red/green/count evidence recorded; broader application and integration evidence pending |
| TS-13 | Optional isolated fault-sensitivity trials; no universal coverage/mutation quota |
| MT-1/2/3 | Contract review, measured complexity/size/duplication limits, investigated retirement candidates |
| AR-1/2/3/4/6 | Specify mutation/access paths, rule authority, module dependencies, shared validation and boundary-to-sink tests |
| SE-1 | Owned production threat model with versioned requirements pending |
| SE-2/3 | Safe detection fixtures, fresh feeds, source/build review and locked clean builds pending |
| SE-4/5/6 | Host-key mismatch, read-only refusal, transient-secret non-persistence and log-safety tests; owner/deadline/closure records pending; deployment evidence separate |
| WK-4/6 | Change-linked notes; writers sequential, concurrent isolation not applicable |
| OP-1..11 | Not applicable: no product agent endpoint or embedded model feature identified |

## Adoption and validation

Measure current code before choosing thresholds. Retained debt needs scope,
consequence, human reviewer and review condition; allow no unapproved new/worsened
violations. A baseline cannot accept security exposure or failing tests. Record
actual limits and dispositions when checks are implemented.

Application and harness compilation previously hit sandbox registry restrictions;
no runtime pass was established. Environment failures are neither proof of an app
defect nor passing tests. Record bootstrap, clean independent CI, intended-failure
fixtures and a passing allowed/refused journey before validating this profile.

## Stack-specific traps

- Actual native loading and SFTP compatibility require Windows runtime evidence.
- TOFU permits first trust; test pinned mismatch refusal on every connection path.
- `CredentialHelper.Decrypt(null)` is empty; handle transient authentication explicitly.
- Managed configuration and per-user credentials have different authorities.
- Every mutating WinFsp operation must preserve read-only refusal behavior.
- Mocks and compilation cannot establish remote-write integrity or UI-thread correctness.
