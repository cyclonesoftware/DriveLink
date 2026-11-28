# Independent .NET 10 migration acceptance handoff

2026-11-06. Acceptance author worked in a separate context before compatibility
implementation, using the reviewed [plan](../docs/plans/net10-migration.md) and
[Proposed ADR 0001](../docs/adr/0001-use-dotnet-10-for-the-supported-desktop-baseline.md).
The person's latest "proceed" authorized the local verified SDK and implementation
increment. No ADR acceptance, release/deploy, installer publishing or live runtime
authority is inferred. Only new acceptance artifacts were written in this context.

## Frozen artifact and exact baseline

Enterprise `scripts/test-net10-migration.ps1`, SHA256:
`5ACE3D2574E32AC1A563BABF4432C85679D462787C6285C6126EBAAC79783A18`.
Implementation must not modify this acceptance artifact merely to obtain green.

Application base `764822ee4b06d8890776000325b79ce88a919cce` on
`codex/net10-migration`; enterprise base
`b546f494955fa67575d8bdb071cead41cc3f0320` on `codex/agent804-check`, both plus
pre-existing uncommitted work. Exact pre-migration contents of 15 relevant files
are preserved under application ignored `.dotnet-home/net10-migration/baseline/`,
with relative paths and SHA256 values in `manifest.json` (SHA256
`242A7FDD7A5B44913A1A82159A268FC1BB94733B1B370AA7CEEC282B16B96F37`).
Both dirty Git manifests and tracked binary patches are in that directory as
`enterprise-status.txt`, `community-status.txt`, `enterprise-tracked.patch` and
`community-tracked.patch`; untracked relevant file contents are covered by the
separate manifest/contents snapshot rather than those tracked patches.
Never blanket restore/reset this dirty checkout. The original 40-C# snapshot
remains enterprise `.dotnet-home/csharp-style-source-before.json`.

The prior frozen style acceptance SHA256 remains
`919AE599D5F534CEBEE13072C5C8D48929CCDCE4693649481DB5549C04CB2A27`; its handoff
SHA256 remains `F92C80E14BAC2C9BD73342C8ECC819483A277A3C57493936F571F772ED0D1A1B`.
Neither was changed. Other existing runner/importer tests remain frozen as recorded
in their original handoffs. Importer C# SHA256 remains
`411722579C319E40375666AB1EF1F8FFD07C7DC257EC3D033BD117CEEC74E325`.

## Observable contracts

The new enterprise-local acceptance checks all three maintained project targets
and existing win-x64 RIDs, exact reviewed SDK 10.0.403 pin without roll-forward or
prerelease selection, matching MSI harvest path and unchanged self-contained
publish arguments. Existing declared app/test package versions, app release
number and VSTest selection are asserted unchanged for this first pass.

Style wrappers are copied into a disposable standalone path with spaces. Child
PowerShell substitutes a fake `dotnet` command only inside that child, without
changing installed SDKs or the caller's PATH. Both stable exact pins 10.0.403 and
9.0.320 must be accepted when actual SDK output matches: the approved `global.json`
is authoritative rather than a helper's hardcoded old/new SDK. The existing
synthetic 9.0.320 acceptance remains valid without edits.

Malformed, null, numeric and prerelease version values, enabled prerelease and
roll-forward configuration fail before any tool invocation. Actual SDK mismatch
fails before formatting and names the required pin. Native format failure stays
nonzero while all four project/mode targets run. Normal checks retain
`--verify-no-changes --no-restore`, resolve the standalone root and preserve source
bytes. This seam tests the SDK guard and invocation contract, not Microsoft SDK
execution or runtime behavior.

## Intended red result

From the enterprise root:

```powershell
pwsh -NoProfile -File scripts/test-net10-migration.ps1
```

Exit **1**, `total=18 failed=8`. The eight intended failures are three .NET 8
targets, old SDK pin, old MSI path, rejection of a valid 10.0.403 style pin, the
obsolete mismatch message, and no format continuation because the old guard
rejects SDK 10 first. Existing dependencies/VSTest, old matching pin 9.0.320,
configuration refusal and source immutability already pass; no artificial failure
was introduced. PowerShell parser: **zero syntax errors**.

Actual per-case `results.json`, child stdout/stderr and command logs are retained
under application ignored
`.dotnet-home/net10 acceptance 99805cbe8ebe4561a6d1a6bcd3e85c1f/`.
No SDK 10 compatibility build or real formatter proof was run by this acceptance
context. SDK acquisition/extraction is separate parent work, not evidence that
this acceptance suite executed real SDK 10.

## Fresh implementation and verification handoff

Start in a fresh implementation context with this artifact, plan, preserved
baseline and red outputs. Keep existing acceptance unchanged. Run this suite,
the existing 6/10/15/25 runner contracts, the original real-SDK disposable style
proof, Release application/importer tests (22 cases, fresh TRX), conformance
build and aggregate checks using the verified local SDK selected process-locally.
Record environment restoration and actual SDK/runtime version evidence separately.

The new suite does not prove local SDK ZIP trust, actual package pruning/restore,
fresh TRX discovery, real formatting, UI/DPAPI/native loading, WinFsp I/O, SFTP,
installer lifecycle, target Windows estate, CI or customer behavior. Those proof
boundaries remain in the plan. Full checks must remain nonzero for existing
unwaived style/security/runtime/CI gaps; build success cannot waive them.
