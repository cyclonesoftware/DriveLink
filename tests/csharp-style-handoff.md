# Independent C# style acceptance handoff

2026-11-05. Derived from `docs/csharp-style-criteria.md` in a separate acceptance
context before implementation. No application/test C#, packages, production
configuration, existing acceptance artifacts, hooks or runner were edited.

Frozen artifact: `scripts/test-csharp-style.ps1`, SHA256
`919AE599D5F534CEBEE13072C5C8D48929CCDCE4693649481DB5549C04CB2A27`.
Implementation must not change this artifact to obtain a pass.

Public contract: `scripts/check-csharp-style.ps1` takes no arguments and checks
both configured projects with separate whitespace/style native calls, using
`--verify-no-changes --no-restore`. Style explicitly selects IDE0005, IDE0011 and
IDE0161. The scripts resolve their own checkout. Failures preserve native status
and continue remaining check targets. Missing configuration/projects fail before
any native invocation, preserving older distributed fixtures without these files.
`scripts/format-csharp.ps1 -Path <explicit file(s)>` has no bulk default and uses
the same rules, `--no-restore` and explicit `--include`; invalid/non-C#/outside/
generated/build-output paths fail before format. Caller location and relevant
environment variables survive success and failure.

Default acceptance uses native stubs in a disposable standalone path containing
spaces. `pwsh -NoProfile -File community/scripts/test-csharp-style.ps1`, run from
the enterprise root, exited **1**, `total=1 failed=1`, for the intended missing
public interfaces `check-csharp-style.ps1, format-csharp.ps1`. PowerShell's parser
reported zero syntax errors. Baseline stdout is retained in enterprise ignored
scratch `.dotnet-home/csharp-style-acceptance-red.txt`; result JSON is under
`community/.dotnet-home/csharp style acceptance f4a6facf89634171b80dc869874490a6/`.
Only the absent-interface assertion ran; downstream fixture contracts have not
yet run against an implementation. This is intended red, not a green fixture run.

After implementation, run the default command, then
`pwsh -NoProfile -File community/scripts/test-csharp-style.ps1 -UseRealSdk`.
Real mode copies the actual configs/wrappers to ignored disposable no-package
net8 projects, restores those fixtures using an official-source-only NuGet config,
and retains all output there. It requires real red/read-only evidence including
IDE0161, explicit-file repair, green verification, unchanged nonselected source,
and byte-idempotent second repair. Restore failures are labelled setup failures.
It formats no maintained application/test source. **Real mode has not been run**;
there is no real-SDK fixture pass or application style pass at handoff.

The original 40-C# snapshot at enterprise
`.dotnet-home/csharp-style-source-before.json` still has zero changed hashes.
Both frozen enterprise test scripts, the application runner acceptance and the
importer C# test retain the hashes supplied in the task handoff. No full enterprise
check was run by this acceptance context; legacy violations, integration into the
application/enterprise runners, remaining required gaps and runtime verification
remain implementation/verification work. No debt or risk acceptance is inferred.
