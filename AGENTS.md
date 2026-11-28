# DriveLink application agent guidance

## Check and completion

The partial application check, run from this repository root, is:

```powershell
pwsh -NoProfile -File .\scripts\check.ps1
```

It also works from another working directory using the script's full path. It builds
the application in Release and runs the configured isolated importer/security xUnit v3
project with `dotnet test -c Release`. Fresh per-run TRX evidence supplies found,
ran, failed and skipped counts; absent/invalid/empty results, native failures,
failed or skipped tests fail the stage. Missing configuration explicitly reports
zero counts and fails. It then runs separate read-only C# whitespace/style checks for both projects, using SDK 10.0.403 and --no-restore. Existing violations fail; raw JSON/output stays under ignored .dotnet-home/csharp-style/. It reports blocking broader quality, security,
locked-restore/toolchain and runtime gaps.
It exits nonzero even when the build passes. Scratch stays under ignored
`.dotnet-home/`; ordinary NuGet restore may fetch pinned dependencies. No parent
checkout, Python, global tool installation, source formatting
or live operations are used. Stop hooks remain deferred. Read the Draft
[Windows desktop profile](docs/stack-profile.md) for standards, checks and gaps.
Current development command: `dotnet run --project DriveLink.csproj`.
WinFsp is required to verify mounting; a successful build is insufficient.
The check first runs `scripts/check-sshnet-security.ps1`: it restores app/test
graphs with the reviewed SDK, fetches current official NuGet vulnerability data,
and fails on unavailable/malformed evidence, a mismatched SSH.NET 2026.0.0, the
two known advisories, or high/critical findings in its dependency subtree. Raw
per-run graphs/feed/responses remain in ignored `.dotnet-home/sshnet-security/`.
This narrow gate is not a complete security scan; human finding closure is pending.
The 54 importer/security tests use explicit synthetic disposable files and scoped
redacted log capture; they do not exercise
mounting, UI, registry/default AppData configuration, DPAPI or live SFTP.
The enterprise check also runs `scripts/test-application-test-runner.ps1` as
synthetic runner acceptance; it is separate from application coverage and does
not recurse through the application check.
Report exact commands/results, skipped checks and remaining verification limits.

## Workflow and authority

Work on a task branch, preserving unrelated changes. Commit, push, merge, deploy,
migration and live-system writes require the person's explicit authorization for
the action. Agents cannot supply consent or mark their own decisions Accepted.
Tool permission, automatic approval review, a passing check and plan approval do
not themselves authorize those actions. Security policy, tests, permissions and
CI enforcement changes require explicit human review.

Agree observable criteria before behavior changes. Use a separate context for
acceptance tests, with criteria and exact artifacts; sequential chats suffice.
Record intended failing and passing results. Do not weaken tests to get green.
Use synthetic data/disposable services, not production credentials or files.
Discuss new external runtime dependencies before introducing them.

## Standards and code navigation

Use Microsoft .NET conventions with the project choices in the profile: four spaces,
Allman braces, file-scoped namespaces, PascalCase public members, camelCase locals
and `_camelCase` private instance fields. Preserve surrounding style and avoid
unrelated reformatting while enforcement is introduced.
`.editorconfig` and `scripts/check-csharp-style.ps1` cover C# whitespace and only IDE0005, IDE0011 and IDE0161. Naming, XAML, PowerShell and broader analysis remain gaps. `scripts/format-csharp.ps1 -Path <explicit C# files>` has no bulk default; checks never repair source. App and importer tests target .NET 10 with exact SDK 10.0.403 selected on PATH; see [local SDK setup](docs/plans/net10-migration.md#using-the-verified-local-sdk). Build/test success does not establish UI, DPAPI, native WinFsp, mounting or customer Windows compatibility.

- `Services/MountService.cs`: mount lifecycle and auto-connect orchestration.
- `Services/SftpFileSystem.cs`: WinFsp contracts, read-only guards and host-key trust.
- `Services/SystemConfigService.cs`: global and connection-specific configuration
  precedence differ; consult its contract before changes.
- `Services/ConfigMergeService.cs` and `UserConfigService.cs`: merged profiles and
  persistence; preserve boundaries between managed settings and per-user secrets.
- `ViewModels/` and `Views/`: MVVM/UI behavior; preserve WPF thread affinity.
- `Helpers/CredentialHelper.cs`: Windows user-scoped DPAPI. `Decrypt(null)` returns
  `string.Empty`, not null or an exception.

Never log passwords, passphrases, encrypted blobs or key contents. Preserve
redaction and `LoggingService.Safe()` escaping. Read-only mounts must refuse
mutating WinFsp operations with the applicable denial contract. Preserve SHA256
fingerprint normalization and mismatch refusal on every connection path.

## Repository boundary and licensing

This app may be checked out standalone or as an enterprise submodule. Keep source,
application conventions and portable checks here; do not require a parent checkout
for application guidance or a standalone build. In an enterprise checkout, commit
application work here only when authorized, then update the parent pointer under
separately applicable commit authorization.
Do not commit `bin/`, `obj/`, `publish/` or generated build output.

The license is PolyForm Perimeter 1.0.0: source-available and noncompete, not MIT
or OSI open source.
