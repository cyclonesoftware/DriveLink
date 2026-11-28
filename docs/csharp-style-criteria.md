# C# style adoption increment

2026-11-05. The person said "proceed" with C# formatting/lint setup after the
importer-test increment. Existing profile conventions are retained. The person
explicitly chose all maintained application/test C# sources: "All C#; report existing violations (Recommended)",
report legacy violations as failures and perform no bulk edits. XAML, PowerShell,
XML/web style enforcement, general analyzer/security policy and app behavior are
outside this increment; their gaps remain visible. Stop hooks stay skipped.

## Tool and scope choices

Use the already-installed Microsoft .NET SDK 9.0.320 and its `dotnet format`
component, pinned with application-owned `global.json` (exact SDK, no silent
roll-forward or prerelease selection). No package/tool installation or target
framework/runtime dependency upgrade. This pin covers this check's tool version;
it does not claim full build reproducibility or enterprise toolchain coverage.

Existing `.gitattributes` requires CRLF for C#; preserve that. Encode four spaces,
Allman braces, spacing and file-scoped namespace preference in `.editorconfig`.
Limit style lint to explicit documented SDK rules: IDE0005 (unnecessary using),
IDE0011 (braces) and IDE0161 (file-scoped namespace). Do not alter security rules,
nullable checking, runtime analyzer policy or unrelated sources. Naming and other
style guidance remains prose until separately enforceable, not falsely claimed met.

Use separate whitespace and style checks (`dotnet format whitespace/style`,
`--verify-no-changes`, `--no-restore`); check both application and importer test
projects, with no source suppression/exclusion beyond generated/build output.
Restore/build prerequisites remain explicit. Provide a separate fix command that
requires explicit maintained C# file paths and never defaults to a repository-wide fix.

Sources reviewed:
- https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-format
- https://learn.microsoft.com/en-us/dotnet/core/tools/global-json

Time-sensitive unresolved finding: .NET 8 and 9 reach end of support 2026-11-10,
per https://devblogs.microsoft.com/dotnet/dotnet-8-9-end-of-support/ . The current
SDK/target are only being made explicit here; this record cannot accept the risk
of continuing past support. Plan/validate a supported SDK/runtime migration next.

## Observable criteria and independent handoff

1. Application PowerShell check invokes an application-owned C# style check in
   read-only mode; enterprise inherits its status and still reports other stages.
   Project/test files, tool pin and style configuration must be present; missing
   configuration/tool/project or native error fails visibly, with remaining gaps
   still reported. No new Python or active Stop hook.
2. Check all maintained C# source in the two actual projects. Expose both
   whitespace and the explicit style-lint diagnostics, with useful per-project
   results/reports. A violation/nonzero command cannot pass the stage; continue
   remaining style targets after a failure. Existing violations remain blocking.
3. A separate explicit-file fix operation uses the same rules. Reject missing,
   outside-checkout, non-C# or generated/build-output paths rather than allowing
   accidental broad rewrites. Preserve caller location/environment.
4. In a disposable fixture under ignored scratch space, a deliberate whitespace
   and file-scoped-namespace violation fails the real SDK check without changing
   the file. The explicit-file fix repairs it; the next check passes and a second
   fix is byte-idempotent. Restore/retain only disposable fixture data; no real
   application/test source is formatted. An acceptable fixture starts from a
   copy of this configuration and a tiny synthetic project, with no packages.
5. Actual source hashes before/after verification remain identical, including
   existing dirty C#/test files. Record real violation counts/diagnostic IDs from
   reports and original source state, without baselining away findings or calling
   a partial/all-red aggregate green. No human debt or risk acceptance is inferred.
6. All existing frozen acceptance/test artifacts and the 22 importer tests stay
   unchanged. Missing style config in synthetic distributed fixtures must fail
   the style stage without invoking unexpected tools; do not add bypass variables
   or weaken older tests. Update instructions/profiles/evidence for actual scope.

Application branch `codex/csharp-style-check`, base
`764822ee4b06d8890776000325b79ce88a919cce` plus prior uncommitted increments and
pre-existing source edits. Enterprise branch `codex/agent804-check`. No commits.
Use separate acceptance and fresh implementation contexts per the invoked spec
workflow, sequential writers. Acceptance authors freeze behavior tests and report
baseline failures; implementation does not edit acceptance artifacts to get green.
Real formatting may require reviewed MSBuild registry access. A real check's
legacy violations are expected red, distinct from green isolated contracts.

## Result: exercised; legacy violations remain blocking

Independent acceptance artifact `scripts/test-csharp-style.ps1` SHA256
`919AE599D5F534CEBEE13072C5C8D48929CCDCE4693649481DB5549C04CB2A27` and
[handoff](../tests/csharp-style-handoff.md) SHA256
`F92C80E14BAC2C9BD73342C8ECC819483A277A3C57493936F571F772ED0D1A1B`
are unchanged. Prior acceptance scripts/importer tests also retain their hashes.
Acceptance and fresh implementation contexts wrote sequentially.

Baseline acceptance exited 1 for the planned absent public entry points; only
that interface assertion ran. After implementation, synthetic acceptance passes
25/25 (exit 0), and real-SDK disposable verification passes 6/6 (exit 0):

```powershell
pwsh -NoProfile -File community/scripts/test-csharp-style.ps1
pwsh -NoProfile -File community/scripts/test-csharp-style.ps1 -UseRealSdk
```

Real proof includes deliberate red without writes, explicit-file repair, green
verification, unchanged nonselected source and a byte-identical second repair.
The first local proof caught absolute `--include` paths silently selecting no
files (two failed assertions). The implementation now passes invocation-relative
paths; no tests were weakened. An earlier restricted run timed out without
formatter output; the harness called `Kill(true)`. Its cause was not established
and it is not counted as intended red or success.

Final application scratch evidence: `.dotnet-home/csharp style acceptance
b0c4458c28354a1ebfbabd403a525bb2/` (synthetic), and
`csharp style acceptance 3971e5d2b38b43809fbdff7e40022620/` (real).

Actual standalone/enterprise checks both exited 1 with reviewed local access.
Builds, 22 importer cases and the existing 6+10+15 plus new 25 runner contracts
passed. Style native exits were 2/2/2/0 for app whitespace, app style, importer
whitespace and importer style. Reports contain 956 proposed changes across 35
distinct source paths: 748 line-ending/whitespace changes, 5 IDE0005 and 203
IDE0011. These are raw formatter entries, not an accepted debt baseline. No
build/generated-output paths were present in these reports.

All 40 original maintained C# hashes match the pre-increment snapshot; no C# was
bulk formatted. Application raw reports: `.dotnet-home/csharp-style/
e884530d886e43b689f1f76656ac917f/` (standalone),
`8931896ce91b4559af4023bbfa7aafff/` (enterprise). Logs:
`.dotnet-home/csharp-integrated-standalone-local.txt` and
`csharp-integrated-enterprise-local.txt`. Full runs preceded the fix-only
include-path correction; the read-only path was unchanged, and final real and
synthetic fix proofs cover that correction. App target/runtime packages remain
unchanged. Other language/lint/security/runtime/CI gaps persist, and a supported
.NET migration before 2026-11-10 remains urgent.
