# Evidence: proposed .NET 10 baseline

ADR: [0001](../adr/0001-use-dotnet-10-for-the-supported-desktop-baseline.md).

## 2026-11-05: planning and static preflight

- Scope: [migration plan](../plans/net10-migration.md); no installation, retargeting,
  new runtime execution or application launch performed.
- Revision: application `764822ee4b06d8890776000325b79ce88a919cce` plus previous
  uncommitted adoption and existing source edits; branch `codex/net10-migration`.
  Enterprise `b546f494955fa67575d8bdb071cead41cc3f0320` plus dirty work on
  `codex/agent804-check`.
- Commands: `dotnet --list-sdks` reports only 9.0.320; `dotnet --list-runtimes`
  lists .NET/WindowsDesktop 8.0.33 and 9.0.22 (and older), no .NET 10.
- Static XAML XML parsing: 11 files parsed; zero empty Grid.ColumnDefinitions or
  Grid.RowDefinitions elements, zero files mentioning DynamicResource. This is
  targeted inspection, not .NET 10 compilation or runtime proof.
- Source search found no unqualified conflicting menu/grid/toolbar identifiers
  in maintained C#. App already excludes implicit System.Windows.Forms and
  System.Drawing usings; WPF/WinForms compilation still needs actual SDK 10 proof.
- Confirmed: app/tests/harness currently target net8.0-windows; MSI PublishDir
  explicitly contains that TFM and PublishApp is self-contained win-x64.
- Not tested: any SDK 10 build/test/publish/native loading, UI, DPAPI, transport,
  WinFsp mounting, installer lifecycle, target customer OS or clean-clone/CI.
- Contradicted: no runtime proposal was exercised, so no compatibility finding
  is inferred. Existing version mapping mismatch and SSH.NET advisories remain.
- Follow-up: review the concrete SDK/dependency/platform proposal, then authorize
  the compatibility implementation. Only the person can accept the ADR.

Primary sources reviewed:

- [Microsoft .NET 8/9 end-of-support notice](https://devblogs.microsoft.com/dotnet/dotnet-8-9-end-of-support/)
- [Official .NET 10 release metadata](https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json)
- [.NET 9 breaking changes](https://learn.microsoft.com/en-us/dotnet/core/compatibility/9.0)
- [.NET 10 breaking changes](https://learn.microsoft.com/en-us/dotnet/core/compatibility/10)
- [Mixed WPF/WinForms names](https://learn.microsoft.com/en-us/dotnet/core/compatibility/windows-forms/10.0/menuitem-contextmenu)
- [WPF grid definitions](https://learn.microsoft.com/en-us/dotnet/core/compatibility/wpf/10.0/empty-grid-definitions)
- [WPF DynamicResource behavior](https://learn.microsoft.com/en-us/dotnet/core/compatibility/wpf/10.0/dynamicresource-crash)
- [Supported OS policy/matrix](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md)
- [Existing winfsp.net package targets](https://www.nuget.org/packages/winfsp.net/2.1.25156)

## 2026-11-06: authorized compatibility implementation and execution

The person's "proceed" authorized the proposed repository-local SDK acquisition
and compatibility implementation. The ADR remains Proposed: implementation consent
does not establish the untested production/runtime consequences or authorize an
agent to accept it. Branches/base revisions remain those above, plus prior dirty
work and this increment. Exact 15-file baseline contents/hashes, both Git dirty
manifests and tracked patches are retained under ignored
`.dotnet-home/net10-migration/baseline/`. No commits or submodule pointer updates.

SDK acquisition first failed with restricted DNS (`No such host is known`). The
reviewed local attempt fetched Microsoft's release metadata and exact SDK ZIP,
compared the metadata URL/hash against the reviewed artifact, then verified SHA512
before extraction. Actual SHA512:
`7a114c318fa7f1d9822991b534b2814d0e78386ceda816b371f5141acefe741d87ccb606ede06cadac8f9ac5070e32b708a67bbd1619ff5e5a7858a27874ef48`.
Extraction: `.dotnet-home/dotnet/10.0.403/`. Actual `dotnet --info` reports SDK
10.0.403, MSBuild 18.9.15, and host/Core/WindowsDesktop 10.0.14. Raw metadata,
ZIP and `sdk-info.txt` stay under `.dotnet-home/net10-migration/`. No machine
installer, global tool, registry or persistent PATH change was used.

Application/importer/harness targets changed to `net10.0-windows`; RIDs remain
win-x64. MSI PublishDir now matches that TFM; self-contained publish arguments,
WiX/package versions and release numbers were preserved. Application global.json
pins 10.0.403, no roll-forward/prerelease selection. Formatter preflight validates
a stable string pin and strict policy, then checks actual SDK output against it;
it no longer duplicates the old SDK number. All original 40 maintained C# file
hashes are unchanged, including pre-existing dirty files. No C#/XAML bulk repair.

### Independent acceptance and discovered incompatibility

[Frozen handoff](../../tests/net10-migration-handoff.md) links exact artifacts and
baseline. New enterprise `scripts/test-net10-migration.ps1` initially exited 1,
18 cases/eight intended failures. After implementation it exits **0**, 18/18 pass;
raw output `.dotnet-home/net10-migration/acceptance-green.txt`, artifacts
`.dotnet-home/net10 acceptance 9cac3e068cec4100b6c49be7354d6db7/`.
The old synthetic formatter baseline also passed 25/25 before edits. No test was
modified to obtain a pass. Frozen acceptance SHA256 values still match:

| Artifact | SHA256 |
|---|---|
| New migration acceptance | `5ACE3D2574E32AC1A563BABF4432C85679D462787C6285C6126EBAAC79783A18` |
| Migration handoff | `06B5E32218B54EAE96D56EF667E98EE43A3AD0FDA9D902E6CD9BA45E7A6E8730` |
| Existing formatter acceptance | `919AE599D5F534CEBEE13072C5C8D48929CCDCE4693649481DB5549C04CB2A27` |
| Existing formatter handoff | `F92C80E14BAC2C9BD73342C8ECC819483A277A3C57493936F571F772ED0D1A1B` |

The first actual standalone check built successfully but failed test invocation:
Microsoft.Testing.Platform.MSBuild 2.5.1 refuses its legacy VSTest bridge with SDK
10 when `IsTestingPlatformApplication=true`. xunit.v3.core.mtp-v2 4.0.2 props
defaults that flag to true; the prior `UseMicrosoftTestingPlatformRunner=false`
alone did not override it. Initial log `net10-migration/standalone.txt` is retained;
no TRX was produced and the runner correctly failed with unavailable current results.

The importer project now explicitly sets `IsTestingPlatformApplication=false`
alongside the existing runner option, preserving the VSTest adapter/TRX contract
and every test/package version. This follows the actual upstream props/targets
contract rather than bypassing the error or changing tests. See
[xUnit's runner guidance](https://xunit.net/docs/getting-started/v3/microsoft-testing-platform)
and the restored package `xunit.v3.core.mtp-v2/4.0.2/buildTransitive/*.props` /
`microsoft.testing.platform.msbuild/2.5.1/buildMultiTargeting/*.targets` under ignored
NuGet scratch. Corrected actual executions below ran all 22 tests successfully.

### Commands and actual results

All commands below ran from the enterprise root with verified local SDK prepended
to process PATH, DOTNET_ROOT and DOTNET_ROOT_X64. CLI scratch/first-run settings
were process-local; the execution shell exits afterward. The documented setup
uses try/finally to restore the caller's environment. Existing 25 synthetic contracts
also verify check/fix caller location/CLI-home restoration on pass/native failure.
The enterprise root has no global.json; explicit SDK selection is necessary there.
MSBuild commands used reviewed local access for registry/restore, with no app launch.

| Command | Result |
|---|---|
| `dotnet build tests/DriveLink.Conformance/DriveLink.Conformance.csproj -c Release` before retarget, SDK 10/net8 | Exit 0; six known SSH.NET warnings; `net10-migration/baseline-harness-sdk10-net8.txt` |
| `pwsh -NoProfile -File scripts/test-net10-migration.ps1` | Exit 0; 18/18 after intended red; metadata/fake-native contracts only |
| `pwsh -NoProfile -File community/scripts/check.ps1` corrected run | Exit 1; application build and 22 importer tests pass; existing style plus seven required gap groups block |
| `pwsh -NoProfile -File scripts/check.ps1` | Exit 1; 6/6 runner, 10/10 standalone, 15/15 test-runner, 25/25 style fixtures pass; child build/importer22, eight XML/one JSON, harness compilation and Hugo nine-page memory build pass; child failure, skipped live conformance and seven enterprise gaps block |
| `pwsh -NoProfile -File community/scripts/test-csharp-style.ps1 -UseRealSdk` | Exit 0; 6/6; disposable restore, deliberate red/read-only bytes, explicit-file repair, green and second-fix idempotence |

Logs in `.dotnet-home/net10-migration/`: `standalone-final.txt`, `enterprise.txt`,
`style-real.txt`, `baseline-style.txt`. Corrected fresh TRX directories:
`.dotnet-home/test-results/ef3a3689ec514f70901358b781251f5a/` (standalone) and
`1d108b6ad96644ba8c842da364e8fee0/` (enterprise child). Each reports found=22,
ran=22, failed=0, skipped=0, native exit 0. Real formatter artifacts:
`.dotnet-home/csharp style acceptance a1680f8d231148b0bd2744a293c4ad31/`.
Enterprise synthetic style artifacts: `bdfd19c9656242b780e953555bd7c42f/` under
the same `csharp style acceptance ` prefix. No retries/filters/skips hid test failures.

Both actual style runs remain red with identical SDK 10 suggestions:

| Target | Exit | Proposed changes |
|---|---:|---|
| App whitespace | 2 | 629: WHITESPACE=368, ENDOFLINE=261; 26 unique files |
| App style | 2 | 208: IDE0005=5, IDE0011=203; 28 files |
| Importer whitespace | 2 | 162 ENDOFLINE; one file |
| Importer style | 0 | 0 |

Raw reports: `.dotnet-home/csharp-style/92139c349a774a188e98a94da94effe7/`
and `64ff286edb374feeb88cc898576c596c/`. SDK 10 reports more ENDOFLINE suggestions
than SDK 9; source hashes are unchanged. No generated/build/scratch files occur in
these reports. Findings remain unwaived, not a debt baseline.

### Dependencies, learning and untested boundaries

Declared app/test packages are unchanged. Saved SDK10/net8 restore graph has 14
library keys; net10 has eight. No longer separate package entries:
Microsoft.NETCore.Platforms 5.0.0, Microsoft.Win32.Registry 5.0.0,
System.IO.Pipelines 10.0.3, System.Security.AccessControl 5.0.0,
System.Security.Principal.Windows 5.0.0, System.Text.Encodings.Web 10.0.3.
System.Text.Json 10.0.3 remains in package metadata and produces **NU1510** (redundant
explicit reference). It has no runtime entry in the new app deps/output DLL set;
the framework-dependent build uses the .NET 10 framework implementation. The app
runtimeconfig requests Core/WindowsDesktop 10.0.0 and the local SDK supplies
10.0.14. Do not equate preserved declared references with identical runtime assets.
Self-contained publish output was not generated or verified.

Known SSH.NET NU1903 advisories GHSA-mggc-4xg6-vcxf and GHSA-q939-rpr3-3284 remain
visible with no suppression or risk acceptance; Hugo's languageCode warning also
remains. No ordinary app launch/current-user configuration, UI/tray/clipboard,
DPAPI/credential migration, native WinFsp loading/mounting, SFTP/file integrity,
installer publish/build/install/upgrade/uninstall, target customer Windows estate,
signing/deployment or clean committed CI was exercised. Existing product/WiX
version mapping remains a release blocker. Broader style/security/architecture/
maintainability, locked restore and human review/host enforcement remain gaps.
Build/importer success validates this bounded compatibility path, not the entire
ADR or production readiness. Next proposed increment: agree a narrow review and
remediation of SSH.NET findings with independent acceptance; no security change
or dependency upgrade is authorized merely by this evidence.

Final scoped verification: production helper parser has zero errors, changed-file
trailing whitespace has zero findings, and both repositories' `git diff --check`
exit 0 (existing CRLF/LF normalization warnings only). The final migration suite
rerun exits 0, 18/18, raw `net10-migration/acceptance-final.txt`, artifacts
`.dotnet-home/net10 acceptance c20b942df6224061ab5fbf5572296b85/`. All 40 maintained
C# hashes and seven frozen acceptance/handoff hashes remain unchanged. Final
implementation file hashes are retained in ignored
`.dotnet-home/net10-migration/implementation-manifest.json` for dirty-tree review.

## 2026-11-28: owner acceptance

The person directing the work wrote "0001 is approved." The ADR status is Accepted and its decision text is frozen. This entry does not re-run the 2026-11-06 commands. It relies on the compatibility evidence already recorded above: `net10.0-windows` for the application, importer tests, and harness; SDK pin 10.0.403; migration contracts 18/18; application build and 22 importer tests; enterprise XML/JSON, harness compilation, and Hugo build. Those aggregate checks exited 1 for existing style findings and required gaps.

The 2026-11-06 statement that the ADR remained Proposed was true on that date. Later SSH.NET 2026.0.0 work is a separate record and is not part of this acceptance.

Still not tested or accepted as release proof: ordinary app launch, UI, DPAPI, native WinFsp loading, live SFTP, installer publish/install/upgrade/uninstall, the deployed customer Windows estate, signing, and clean committed CI. Decision 5 still requires that estate confirmation before release. Build and importer success do not validate production readiness.
