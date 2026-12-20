# Supported .NET migration plan

Date: 2026-11-05. Updated: 2026-11-06. Status: authorized compatibility implementation;
execution evidence is recorded separately below.
Authority: [Accepted ADR 0001](../adr/0001-use-dotnet-10-for-the-supported-desktop-baseline.md),
repository AGENTS files and [current adoption evidence](../agent804-adoption.md).
The person's 2026-11-06 "proceed" authorized the local verified SDK and implementation
scope below. The person's 2026-11-28 approval accepted the ADR. Release and runtime proof remain separate.

## Recommended increment

Use .NET 10 LTS, initially SDK 10.0.403 / desktop runtime 10.0.14, keeping
self-contained win-x64 deployment. Install the SDK by extracting a verified
publisher ZIP into ignored `community/.dotnet-home/dotnet/10.0.403/`. Use process-local
PATH/DOTNET_ROOT/DOTNET_ROOT_X64 and CLI scratch/cache settings; restore them after
each command. No machine installer, global tool, registry or persistent PATH edit.
The existing SDK remains available. Revalidate metadata if implementation is delayed.

Official ZIP:
`https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.403/dotnet-sdk-10.0.403-win-x64.zip`

Expected SHA512 from [Microsoft release metadata](https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json):
`7a114c318fa7f1d9822991b534b2814d0e78386ceda816b371f5141acefe741d87ccb606ede06cadac8f9ac5070e32b708a67bbd1619ff5e5a7858a27874ef48`.
Verify before extraction/execution; a mismatch is a failure, not a reason to
silently choose a different binary. The authorized ZIP was downloaded, verified and
extracted on 2026-11-06; see [execution evidence](../evidence/0001-dotnet-10-baseline.md).

## Using the verified local SDK

The normal check does not acquire or install tools. Since 2026-12-19 `global.json` pins SDK 10.0.405 with `latestFeature` roll-forward (10.0.403 bundled the vulnerable runtime 10.0.14).
A normally installed 10.0.405 SDK needs no setup; the check requires exactly that version.
A checkout that keeps an extracted SDK under ignored `.dotnet-home/dotnet/<version>/`
can select it for one invocation and restore caller state:

```powershell
$sdkDirectory = (Resolve-Path '.\.dotnet-home\dotnet\10.0.405').Path
$previous = @{}
foreach ($name in @('PATH', 'DOTNET_ROOT', 'DOTNET_ROOT_X64')) {
    $previous[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}
try {
    $env:PATH = $sdkDirectory + [IO.Path]::PathSeparator + $env:PATH
    $env:DOTNET_ROOT = $sdkDirectory
    $env:DOTNET_ROOT_X64 = $sdkDirectory
    pwsh -NoProfile -File .\scripts\check.ps1
    $checkExit = $LASTEXITCODE
} finally {
    foreach ($name in $previous.Keys) {
        [Environment]::SetEnvironmentVariable($name, $previous[$name], 'Process')
    }
}
Write-Output "Check exit: $checkExit"
```

From the enterprise root, resolve `'.\community\.dotnet-home\dotnet\10.0.403'`
instead and invoke the same relative `scripts/check.ps1` enterprise entry point.
Its community child inherits the selected SDK. The enterprise root has no SDK pin;
do not assume its host resolves the child application's `global.json`. Both working
directories must select SDK 10.0.403 explicitly for consistent harness/app checks.
Missing local scratch requires separately authorized acquisition, not automatic download.

## Changes after scope approval

| Repository | Files / effect |
|---|---|
| Application | `DriveLink.csproj`, importer test csproj: net10.0-windows; keep RID and existing declared package versions initially |
| Application | `global.json`: reviewed exact SDK 10 pin; preserve no-roll-forward and VSTest behavior |
| Application | `scripts/csharp-style-lib.ps1`: validate exact selected SDK against authoritative global.json instead of an obsolete hardcoded SDK 9 value |
| Application | Independently review SDK-specific acceptance fixtures; retain historical evidence and expectations, change tests only for agreed new contracts |
| Application | README, AGENTS, profile/adoption/decision evidence: actual prerequisites and verified limits |
| Enterprise | Conformance csproj: matching target; harness must reference the same application build |
| Enterprise | MSI wixproj PublishDir: matching TFM; retain current self-contained publish mode; no WiX major/package upgrade in this increment |
| Enterprise | Root instructions/README, conformance README and profile/evidence: correct tooling/deployment paths and remaining runtime gaps |

Only minimal source changes required by demonstrated compiler/framework
incompatibilities may be proposed; no unrelated formatting, dependency upgrades,
new feature or credential/policy behavior changes. Preserve all pre-existing edits.
No release number bump: this is a compatibility increment. Existing app/WiX version
mismatch remains a release blocker requiring a documented mapping before release.

## Observable acceptance and independent test handoff

1. Verified local SDK reports exactly the reviewed version and supplies the target
   desktop runtime. Build/test subprocesses use that SDK from both repository
   working directories, preserve caller state, and fail visibly if it is unavailable.
2. All three project targets align, MSI harvest path matches the new app output,
   and published deployment mode remains self-contained win-x64 when separately
   exercised. Static metadata proof is not actual publishing/installer proof.
3. Actual application build, all 22 existing importer tests, conformance build and
   unchanged runner contracts pass. Use fresh TRX evidence, no hidden filters,
   skips, suppressions or retries. Existing source/test behavior stays unchanged.
4. Read-only style checks run under the new SDK, with real disposable red/fix/green/
   idempotence proof; legacy violations stay visible and are not bulk repaired.
5. Independent acceptance author gets this plan, current public contracts, exact
   base/dirty patch and expected SDK/TFM facts before implementation. Keep original
   tests frozen unless the agreed SDK contract requires a versioned update in
   that independent context; never weaken tests merely to get a pass.
6. Full checks still return nonzero for known unavailable security/runtime/CI and
   style gaps. Keep NuGet auditing enabled; report changed/pruned dependencies,
   SDK warnings and known SSH.NET advisories. No claim that a package TFM's
   .NET Standard compatibility verifies WinFsp native loading.

## Compatibility review points

Review both .NET 9 and .NET 10 changes because the app skips a runtime generation.
WPF resource/grid changes, mixed WinForms type names, C# overload resolution,
JSON behavior and native library search/loading deserve targeted review. SDK 10
may prune redundant framework package references, change restore auditing or
expose new warnings; report these rather than suppressing them. Keep VSTest/TRX
instead of silently adopting a different runner. Visual Studio metadata currently
names 17.14; actual IDE/version support is not verified by a CLI-only trial.

Static preflight: 11 XAML files parsed, no empty grid-definition elements and no
DynamicResource references; no unqualified conflicting C# menu/grid type names
were found. This narrows the review but does not establish runtime compatibility.

## Separate release/runtime verification

Do not launch the normal app against the current user's configuration: startup
can read settings/credentials and auto-connect. UI smoke, tray/clipboard behavior,
DPAPI compatibility, host-key/read-only refusal, disconnect/reconnect and real
WinFsp I/O need an explicitly disposable Windows profile/VM and SFTP environment.
Define supported customer Windows editions/versions using Microsoft's OS policy;
the README's broad "any Windows 10/11" claim is not sufficient evidence.

Installer builds currently invoke publishing. They remain outside the original
check scope; MSI/bundle compile, native loading, install/upgrade/uninstall and
signing/deployment require their own authorized verification phase. No production
credential/files, live server access, package publication, OS installation or
deployment is authorized by this plan. Runtime/release readiness cannot be claimed
until the applicable journeys and version mapping have evidence.

## Verification, recovery and handoff

Before edits, preserve exact relevant file contents/hashes, the dirty manifests,
current 40-C# snapshot and expected baseline check failures. Use task branches in
both repositories. Do not use blanket git restore/reset to recover: prior work is
uncommitted. Undo only migration-specific changes against the preserved baseline.
Generated outputs/local SDK remain ignored and never enter a commit. SDK removal
must target only its verified local directory, not global installations.

Record commands and per-stage outcomes in the append-only ADR evidence; distinguish
build/test success, expected legacy style failures, setup/network/feed failures
and unexecuted runtime/installer boundaries. Retain old artifacts for comparison.
See [execution evidence](../evidence/0001-dotnet-10-baseline.md) for the retargeting,
actual checks, failures and untested boundaries. No full compatibility or release
readiness claim follows from this scoped increment.
