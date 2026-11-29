# 0001. Use .NET 10 for the supported desktop baseline

- Status: Accepted
- Date: 2026-11-05
- Accepted: 2026-11-28
- Deciders: person directing the work; deployment/Windows estate owner to confirm
- Acceptance: The person directing the work wrote "0001 is approved" on 2026-11-28. That statement accepts this version. Decision 5 still requires confirmation of the deployed Windows estate before release.
- Topics: runtime support, desktop deployment, SDK/tooling

## Context

The production application handles business/customer data. It targets .NET 8
Windows; its SDK/formatter is pinned to the only installed SDK, 9.0.320. Both
runtime lines reach end of support on 2026-11-10. Existing isolated tests pass,
but WinFsp mounting, UI and installer lifecycle remain unverified. No prior ADR
on this topic was found. This proposal does not accept continued unsupported use.

## Proposed decision

1. Target the application, importer tests and conformance harness at
   `net10.0-windows`, retaining win-x64 and the existing self-contained deployment
   model. Preserve product behavior and persisted-data contracts.
2. Initially evaluate stable Microsoft SDK 10.0.403 / runtime 10.0.14, identified
   in the publisher's 2026-10-25 release metadata, using a verified Windows x64 ZIP
   under ignored repository-local scratch. Select it only for child build/test
   processes; do not install globally or change persistent PATH/trust settings.
3. Keep existing declared runtime/test package versions for the first compatibility
   pass. Report changed/pruned runtime assets and warnings, especially the explicit
   System.Text.Json reference. Dependency upgrades need their own reviewed scope.
4. Align installer harvesting paths and SDK/formatter checks with the new target.
   Keep VSTest/TRX semantics and source read-only checks. Tests must derive expected
   SDK selection from the reviewed pin; do not weaken historical acceptance to green.
5. Production support is restricted to the reviewed .NET 10 Windows support matrix;
   do not promise every Windows 10/11 edition/version. Confirm the deployed estate
   before release. Preserve separate WinFsp and installer runtime proof requirements.

## Consequences

This adds a new SDK/runtime baseline and can change compiler, framework, native
interop and desktop behavior. Compile/test success alone cannot validate release
readiness. Microsoft-supported OS editions, native driver compatibility and actual
application journeys must be reviewed. The SDK pin/check must move together; the
current hardcoded 9.0.320 guard cannot simply remain in the migrated runner.
No artifact may be deployed merely because a compatibility build passes.

## Evidence

[Append-only evidence](../evidence/0001-dotnet-10-baseline.md).
[Migration plan](../plans/net10-migration.md). Accepted 2026-11-28. The decision text above is frozen. Mounting, UI, installer lifecycle, and the customer Windows estate remain unverified.
