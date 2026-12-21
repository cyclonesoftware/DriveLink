# Fix the four beta release blockers

- **Size:** Medium. Four bounded fixes in file transport, dependencies/toolchain,
  managed configuration trust and the installer.
- **Zone:** Red for this change (file data integrity, dependency security, trust of
  managed configuration). No maintained risk-zone map exists; this is a scoped
  classification.
- **Status:** Proposed, version 1, 2026-12-19. The person directing the work asked to
  "Fix all 4" blockers from the 2026-12-19 beta release readiness review. These
  criteria were written by the agent from that instruction. The person has **not**
  separately agreed to them, and they need the person's review before merge.
- **Licensing:** Out of scope. The person chose to hold any licence change.

## Why

The 2026-12-19 review found:

1. **Write-behind tail loss and crash.** `SftpFileSystem.Cleanup` does not wait for
   queued asynchronous writes. `FileContext.Dispose` (on `Close`) swallows any deferred
   failure. `SftpWriteBehind.Dispose` waits only 30 seconds for its workers, then disposes
   their streams and the queue while they may still run. A worker that then loops back
   throws `ObjectDisposedException` on its own thread, which ends the process.
2. **Vulnerable System.Text.Json.** `DriveLink.csproj` references System.Text.Json
   10.0.3, which is affected by GHSA-jhxf-6qff-p2jg and GHSA-mr7c-36pq-2g89 (high;
   affected 10.0.0–10.0.15, per the NuGet vulnerability feed on 2026-12-19). SDK
   10.0.403 bundles runtime 10.0.14, so the self-contained release also ships an
   affected runtime copy.
3. **Fresh clones cannot build.** `global.json` pins exactly 10.0.403 with roll-forward
   disabled, so any other installed SDK (this machine has 10.0.405) is refused.
4. **Untrusted `system.json`.** Nothing creates or locks `%ProgramData%\DriveLink`.
   A standard user can create `system.json` there, and every other user then loads it
   as IT-managed configuration (connections, `ConfigUrl`, global settings).

## Acceptance criteria

### Write-behind (WB)

Contract (internal, `DriveLink.Services`, visible to `DriveLink.Import.Tests`):

```csharp
internal interface IWriteTarget : IDisposable
{
    // Writes count bytes from buffer at offset and pushes them to the server.
    void WriteAt(long offset, byte[] buffer, int count);
}

internal sealed class SftpWriteBehind : IDisposable
{
    // Production: opens one SFTP write handle per worker from the pool.
    public SftpWriteBehind(SftpClientPool pool, string path, int maxWorkers,
        long initialLength, TimeSpan stallTimeout);
    // Test seam: each worker gets its own target from openTarget.
    internal SftpWriteBehind(Func<IWriteTarget> openTarget, string path, int maxWorkers,
        long initialLength, TimeSpan stallTimeout);
    long KnownLength { get; }
    void Write(long offset, byte[] rented, int length); // takes ownership of an ArrayPool<byte>.Shared buffer
    void DrainPending();                                 // throws a deferred failure
    Exception? Complete();                               // see WB-1..WB-4; never throws
    void Dispose();                                      // Complete(), result ignored
}
```

- **WB-1, deferred failure is reported:** if a target throws while writing a block
  after the last `Write` call returned, `Complete()` returns a non-null exception
  (the original exception, or one whose `InnerException` chain contains it). It does
  not throw.
- **WB-2, slow but progressing drains finish:** with one worker, `stallTimeout` of
  300 ms, and 10 queued blocks that each take about 100 ms to write, `Complete()`
  returns null and every block is written at its offset with its exact bytes. The old
  fixed 30-second cut-off no longer applies while blocks keep completing.
- **WB-3, stalled drains stop safely:** if a target blocks indefinitely inside
  `WriteAt`, `Complete()` returns a `TimeoutException` within `stallTimeout` plus
  5 seconds. When the blocked target is later released (returns or throws), no
  unhandled exception occurs on any thread, and nothing escapes `Complete()` or
  `Dispose()`.
- **WB-4, idempotent teardown:** a second `Complete()` returns the same result
  without blocking. `Dispose()` after `Complete()` does not throw. `Write()` after
  `Complete()` throws `ObjectDisposedException` and writes nothing. Every target that
  was opened is disposed by the time `Complete()` returns (the stalled target of WB-3
  is disposed at the latest when it is released).
- **WB-5, data integrity with several workers:** with 4 workers and 64 blocks of
  distinct content written at contiguous offsets, after `Complete()` returns null the
  combined target writes reproduce the full content exactly, with no block written
  twice and none missing.
- **WB-6, file-system wiring:** `SftpFileSystem.Cleanup` completes a handle's
  write-behind and flushes its primary stream before returning. A failure returned by
  `Complete()` is logged as `DeferredWriteFailed` (warning, with the profile context
  and the escaped file name, never file contents). It also raises
  `SftpFileSystem.DeferredWriteFailed`, which `MountService` relays and the tray shows
  as a warning balloon naming the file and drive. The stall timeout is the connection's
  operation timeout plus 15 seconds. *Verification:* source review only.
  Exercising it needs WinFsp and an SFTP server, which is a stated gap covered by the
  [automated testing plan](../plans/automated-testing.md).

### Dependencies and toolchain (DEP)

- **DEP-1:** `DriveLink.csproj` has no System.Text.Json `PackageReference`. The
  library comes from the .NET runtime. `THIRD-PARTY-NOTICES.md` no longer lists the
  package separately.
- **DEP-2:** `global.json` selects SDK `10.0.405`, `rollForward: latestFeature`,
  `allowPrerelease: false`. `dotnet build DriveLink.csproj -c Release` succeeds on a
  machine whose only 10.0 SDK is 10.0.405. A newer 10.0 feature band is also accepted
  (documented; not verifiable on this machine).
- **DEP-3:** a self-contained publish fails with an error naming the minimum
  runtime when the SDK would bundle a `Microsoft.NETCore.App` runtime older than
  10.0.16. With SDK 10.0.405 the publish output's `System.Text.Json.dll` has file
  version 10.0.16 or later.
- **DEP-4:** a restore of the app and test projects with SDK 10.0.405 reports no
  NU1901–NU1904 vulnerability warnings.
- **DEP-5:** the check scripts accept exactly the new reviewed policy (10.0.405,
  `latestFeature`, prerelease false) and still require the SDK that is actually
  selected to equal the pin. Other versions, prerelease pins/settings and other
  roll-forward values are still refused. Edited acceptance fixtures change only the
  reviewed literals. Their negative cases are kept.

### Managed configuration trust (CFG)

> **Superseded (2026-12-21).** The ownership check below was replaced by signature
> verification in [signed-managed-configuration.md](signed-managed-configuration.md)
> (RET-2). `SystemConfigTrust` and `SystemConfigTrustTests.cs` were removed; CFG-6
> (the locked-down MSI folder) remains as defence in depth.

Contract (`DriveLink.Services`):

```csharp
public sealed record SystemConfigTrustResult(bool IsTrusted, string Reason);

public static class SystemConfigTrust
{
    // Pure decision used by Check.
    public static SystemConfigTrustResult Evaluate(
        SecurityIdentifier? owner,
        IEnumerable<FileSystemAccessRule> rules,
        SecurityIdentifier currentUser,
        IReadOnlySet<SecurityIdentifier> localAdministrators);

    // Reads the file's owner and DACL from disk; any failure is untrusted.
    public static SystemConfigTrustResult Check(string path);
}
```

Trusted principals are SYSTEM (S-1-5-18), BUILTIN\Administrators (S-1-5-32-544),
TrustedInstaller (S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464),
and the direct members of the local Administrators group passed in as
`localAdministrators`.

- **CFG-1:** a file is trusted only if its owner is a trusted principal or
  `currentUser`. A null owner, or any other owner, is untrusted.
- **CFG-2:** a file is untrusted if any *Allow* rule that is not inherit-only grants
  any of WriteData, AppendData, WriteExtendedAttributes, Delete, ChangePermissions or
  TakeOwnership to a SID other than the trusted principals, the owner, `currentUser`
  or OWNER RIGHTS (S-1-3-4). Deny rules and inherit-only rules are ignored. Read,
  execute and attribute rights for anyone are allowed.
- **CFG-3:** the default ProgramData layout is trusted: owner Administrators, rules
  SYSTEM full, Administrators full, Users read-and-execute. A file created by a direct
  local administrator, with an explicit full-control rule for that account, is also
  trusted.
- **CFG-4:** `Check` on a real temporary file created by the test (so owned by the
  current user) is trusted. After the test adds an Allow Write rule for BUILTIN\Users
  (S-1-5-32-545), or Everyone (S-1-1-0) FullControl, it is untrusted. `Check` on a
  missing path is untrusted and does not throw.
- **CFG-5:** contract
  `internal static SystemConfig SystemConfigService.LoadSystemJson(string path, Func<string, SystemConfigTrustResult> trustCheck)`.
  A missing file returns a default `SystemConfig` without a warning. An untrusted file
  returns a default `SystemConfig` (no connections, `ConfigUrl` null, default global
  settings), logs a `SystemConfigUntrusted` warning that contains the reason but no
  file contents, and does not deserialize the file. A trusted, valid file returns its
  contents. A trusted, invalid file returns a default `SystemConfig` as before.
  `Load()` uses this with `SystemConfigTrust.Check`. Registry sources are unchanged.
- **CFG-6:** the MSI creates `%ProgramData%\DriveLink`, owned by Administrators, with
  a protected DACL: SYSTEM and Administrators full control, Users read and execute,
  inherited by files and subfolders. It is not removed while it contains files.
  *Verification:* XML syntax in the check, and source review. Building the MSI and
  testing install/upgrade remain stated gaps.
- **CFG-7:** the deployment guide states the ownership requirement and gives the
  repair command for a folder created another way.

## Tests and isolation

New xUnit tests in `tests/DriveLink.Import.Tests` cover WB-1 to WB-5 and CFG-1 to
CFG-5, using fakes and temporary files only: no network, WinFsp, registry writes,
user configuration or real logs (log capture via `LoggingService.Capture`). The
tests are written in a separate context from the implementation. Expected result
before the fix: the new tests do not compile, because the contracts do not exist yet.
Expected result after the fix: they pass, and the existing 54 still pass.

## Verification record (2026-12-19, uncommitted working tree on `claude/beta-blockers`)

- **Acceptance tests:** written by a separate agent context from this spec, in
  `WriteBehindTests.cs` (WB-1 to WB-5) and `SystemConfigTrustTests.cs` (CFG-1 to
  CFG-5). Before the fix they did not compile, because the contracts did not exist,
  which is the expected failing result. The implementer added only a missing
  `using System.IO;` to `WriteBehindTests.cs`; no assertion was changed.
- **After the fix:** `dotnet test tests/DriveLink.Import.Tests -c Release` passed
  153/153 (54 existing, 99 new), and passed again in 5 repeated runs with no failures.
- **DEP-2 to DEP-4:** the app built with SDK 10.0.405 with 0 warnings and 0 errors.
  `dotnet list package --vulnerable --include-transitive` reports no vulnerable
  packages. A self-contained publish produced `System.Text.Json.dll` with file version
  10.0.1626.57010 (runtime 10.0.16). The same publish with
  `-p:MinimumBundledRuntimeVersion=10.0.99` failed with the guard's error.
- **DEP-5:** edited fixtures pass: .NET 10 migration 18/18 and SSH.NET 21/21. The
  migration fixture's expected package list drops System.Text.Json, with the reason
  recorded inline.
- **Style:** touched files have no new whitespace or style violations; existing
  violations elsewhere remain and still fail the stage.
- **Not verified:** WB-6 and CFG-6 at runtime (WinFsp mount, live SFTP, MSI build,
  install). These are covered by the
  [automated testing plan](../plans/automated-testing.md).

## Out of scope

Licence changes; reconnect or retry policy; rename-replace and user-config atomicity
(lower-priority review notes); a full-graph vulnerability gate (proposed in the
testing plan).
