# Sequential transfer speed: fill reads and keep writes in flight

- **Size:** Large. Sequential file transport on the mounted drive; file integrity and throughput.
- **Zone:** Red for this change (remote file data integrity). No maintained risk-zone map
  exists; this is a scoped classification.
- **ADRs:** [0001](../adr/0001-use-dotnet-10-for-the-supported-desktop-baseline.md) (Accepted
  .NET 10 baseline). No new decision proposed here. Depending on non-public SSH.NET types
  would need a separate Proposed ADR before that choice is used.
- **Security requirements:** Preserve [SSHNET-SEC-2](../security.md) host-key refusal and the
  read-only denial contract. No SCP or shell fallback. No impact on credential storage.
- **Status:** Built, 2026-12-20 (uncommitted, in the working tree). All 34 isolated acceptance
  tests pass. Live PIPE-9 first failed on 2026-12-20 (socket buffers set by `ConnectAsync`);
  after the fix it **passed live on 2026-12-20** (drive 8.85 MiB/s write, 9.79 MiB/s read,
  against floors of 5.28 and 4.91). PIPE-7 and PIPE-10 are still open (see
  [Build result](#build-result)). Agreed, version 2, 2026-12-19, with the sequential-writes clarification under the
  criteria agreed on 2026-12-20. Version 1 assumed per-handle write acknowledgements
  were the main cause; the person's probe and harness runs showed connection stalls and short
  reads dominate. Rewritten after the person chose to "Revise all specs together".
  Open questions resolved and criteria agreed on 2026-12-19.
- **Agreed by:** the person, in chat on 2026-12-19: "Accept the defaults" (open questions), then "Agree the criteria" (criteria, this version); the clarification in chat on 2026-12-20: "Accept and agree".
- **Order:** third of four. Depends on the [connection budget](sftp-connection-budget.md):
  transfers must stay inside it.

## Why

A 64 MiB copy through the mounted drive runs at **0.28 MB/s writing and 0.50 MB/s reading**,
while SSH.NET on its own moves the same file at **about 10 MiB/s each way** over one connection
to the same server ([evidence](../evidence/sftp-performance-baseline-2026-12-19.md)). The gap is
in DriveLink, not the library, so the drive can approach the library's speed.

## Discovery and experience

Facts measured on 2026-12-19:

- **Reads return a fraction of each request.** Windows asked for 512 KiB per `Read` on
  average; DriveLink returned 32 KiB, one SFTP reply, and each call took one round trip
  (63 ms). 2,049 such calls account for the whole 129 s read.
- **Reads are not slowed by SSH.NET access patterns.** Sequential, seek-before-read,
  ReadWrite-handle and DriveLink's prefetch pattern all reached about 9.9 MiB/s in the probe
  when the caller kept reading until its buffer was full.
- **Writes are dominated by connection stalls.** 48 of 64 one-MiB writes returned at once; 16
  each waited about 15 s while the write queue opened another connection. That part is fixed
  by the connection budget, not here.
- **One stream's writes wait for every acknowledgement:** 0.50 MiB/s in the probe. SSH.NET's
  public `UploadFile` keeps many writes in flight and reached about 10 MiB/s. Its progress
  callback reports bytes acknowledged by the server.
- [`SftpWriteBehind`](../../Services/SftpWriteBehind.cs) gets concurrency by opening extra
  connections; under the connection budget that path is unavailable.
- [`Flush`](../../Services/SftpFileSystem.cs) and last-handle Cleanup must make accepted writes
  visible on the server before returning success, or report a deferred failure (beta spec
  WB-1 to WB-4, WB-6).

A candidate approach, recorded only so the criteria can be tested against it: feed sequential
writes for one handle into a single pipelined upload on a shared connection, and wait on its
acknowledged-bytes progress for `Flush` and Cleanup; make `Read` keep reading until the
request is filled or the file ends. The criteria do not require this design.

Assumptions (proposed defaults, accepted by the person on 2026-12-19):

- The live floor is **half of SSH.NET's own pipelined rate** for the same direction, host and
  64 MiB size, measured with the probe in the same session. The probe is the reference because
  OpenSSH's 5 MB runs finished in under a second.
- Isolated tests prove requests are filled and that several writes are outstanding on one
  handle; they do not claim a live rate.
- Live measurement needs WinFsp, a disposable SFTP account and a writable directory; without
  them the live criteria are unavailable, not passed.
- No new runtime dependency.

## Out of scope

- Connection count and connection-failure reporting ([connection budget](sftp-connection-budget.md)).
- Directory listing and browsing ([listing](directory-listing-completeness.md),
  [browsing speed](browsing-latency.md)).
- Random-access write speed; only its correctness is preserved.
- Truncate or rename while writes are queued, except drains an existing contract requires.
- SCP, reconnect policy, installer, UI, licensing, replacing SSH.NET.

## Change from current behavior

**Changed**

- A `Read` returns the whole requested range, or everything up to end of file, not one SFTP
  reply's worth.
- Sequential writes to one file keep several SFTP writes outstanding on one connection,
  without opening further connections.

**Preserved**

- SHA-256 identity of written and read-back data.
- Read-after-write on the same handle sees bytes already accepted from Windows.
- `Flush` and last-handle Cleanup wait for outstanding writes or report a deferred failure;
  they never report success for a truncated server copy.
- A failed deferred write surfaces as today (Complete/Cleanup report it, `DeferredWriteFailed`
  is logged, the process stays up).
- Read-only mounts refuse writes with access denied.
- Constrained writes stop at end of file; append writes land at the current end; random-access
  rewrites produce the same bytes as today.
- Read past end of file returns end-of-file.

**Removed**

- Extra write connections per file (with the connection budget). The custom 256 KiB prefetch
  may be retired if the criteria hold without it.

## Acceptance criteria

1. **PIPE-1, reads fill the request:** Given a read source that returns at most 32 KiB per
   underlying read, when Windows requests 512 KiB at an offset with at least 512 KiB
   remaining, then the call returns 512 KiB with the source's exact bytes; with fewer bytes
   remaining it returns exactly those bytes; at or past end of file it returns end-of-file.
2. **PIPE-2, writes in flight on one handle:** Given a write target that does not complete a
   write until the test releases it, when 8 sequential 32 KiB blocks are written through one
   handle, then at least 4 writes are outstanding on that single target before any is released,
   and no additional target or connection is opened. After release, every block is present once
   at its offset with its exact bytes.
3. **PIPE-3, bounded window:** Given the same delayed target, when writes continue, then
   outstanding unacknowledged data never exceeds the documented window (at least 4 writes),
   and Windows' `Write` calls wait rather than letting memory grow without bound.
4. **PIPE-4, flush and close wait for acknowledgement:** Given delayed writes outstanding, when
   `Flush` or last-handle Cleanup is called, then it does not return success until the server
   has acknowledged every accepted byte; afterwards a separate reader sees the full content.
5. **PIPE-5, write failure is never success:** Given a target that fails one outstanding write,
   when the caller flushes or closes, then the failure is returned or reported as a deferred
   write failure, and the caller is not told the copy succeeded.
6. **PIPE-6, read-after-write:** Given a handle that has accepted sequential writes and is still
   open, when it reads those offsets, then the bytes match the writes.
7. **PIPE-7, non-sequential writes keep their results:** Given random-access rewrites,
   append writes and constrained writes, when they run, then file contents and sizes match
   today's results (conformance harness battery).
8. **PIPE-8, read-only refusal:** Given a read-only mount, when Windows requests a write, then
   it is refused with access denied and the remote file is unchanged.
9. **PIPE-9, live sequential throughput:** Given WinFsp, the disposable server and a 64 MiB
   synthetic file, when the probe's pipelined upload and download run and the mounted drive
   then writes and reads the same size, then both drive directions match SHA-256 and each
   drive rate is at least half the probe's rate for that direction in the same session.
   Without WinFsp or the server this is unavailable, not passed.
10. **PIPE-10, inside the connection budget:** Given the PIPE-9 run, when it completes, then
    the mount opened no connection beyond the connection-budget limit and no `Write` or `Read`
    call waited for a connection attempt.

**Clarification, agreed 2026-12-20 (no criterion text above changes):** probe tests 9 to 11 showed that public SSH.NET can keep several writes outstanding
only for a file written from start to end (`UploadFile` fed by a queue: 10.57 MiB/s on one
connection). PIPE-2, PIPE-3 and PIPE-9 therefore apply to sequential writes, which may be
carried by such a streamed upload. Writes at arbitrary offsets are covered for correctness by
PIPE-4 to PIPE-7 and by PIPE-10, and may use several handles over the shared connections at
about 2.6 MiB/s with 8 handles; there is no speed floor for them (person's answer "Accept for
now", ADR 0002 revision 2). A writer that stops being sequential must keep every byte (PIPE-5,
PIPE-7) when it switches from the streamed upload to handles.

## Verification boundaries

| Criterion | Lowest effective check |
|---|---|
| PIPE-1 | Isolated test with a short-reading fake stream. No network or WinFsp. |
| PIPE-2 to PIPE-6 | Isolated tests with delayed or failing fake write targets; an existing seam (`IWriteTarget`) may need to change to model one target. |
| PIPE-7 | Live conformance battery (random-access, append, truncate, overwrite tests). |
| PIPE-8 | Isolated or harness check on a read-only mount; a missing driver is unavailable. |
| PIPE-9, PIPE-10 | Live: `tests/DriveLink.ThroughputProbe` then the conformance harness with its timing wrapper and connection counter, same session. Record rates, hashes, date. |

Expected results come from the delayed-fake schedules and the probe, not from the production
writer's own counters. `scripts/check.ps1` keeps running isolated tests only; PIPE-7, PIPE-9
and PIPE-10 stay a stated live gap until a person runs them.

Expected red before the change: PIPE-1 (32 KiB of 512 KiB returned), PIPE-2 (current
write-behind adds targets rather than overlapping writes on one), PIPE-9 (0.28 / 0.50 MB/s
against ~10 MiB/s), PIPE-10 (16 writes waited for connections). PIPE-4 to PIPE-8 are expected
to pass today and are recorded as preserved.

## Handoff to implementation: test seams

The isolated acceptance tests in
[`PipelinedIoTests.cs`](../../tests/DriveLink.Import.Tests/PipelinedIoTests.cs) were written
on 2026-12-20 in a separate test-writing context, before any implementation. They drive the
real `SftpFileSystem` callbacks (`Create`, `Open`, `Read`, `Write`, `Flush`, `Cleanup`,
`Close`) on a real `SftpConnectionOwner`, whose connections come from a synthetic factory
over an in-memory store. There is no network, SFTP server, WinFsp mount or DPAPI.

### Seams reused unchanged

The connection-budget seams: `ISftpConnection`, `ISftpConnectionFactory`,
`SftpConnectionRegistry(ISftpConnectionFactory, TimeProvider)` with `Acquire` and `Release`,
`SftpConnectionOwner`, and `internal SftpFileSystem(ConnectionProfile, bool hideDotFiles,
SftpConnectionOwner)`. The tests do not use `IWriteTarget` or `SftpWriteBehind`. The
implementer may keep, change or retire them. The existing `WriteBehindTests` still construct
`SftpWriteBehind` directly. Changing that class means changing those tests, which needs the
person's review.

### One new seam: a default interface member

```csharp
internal interface ISftpConnection : IDisposable
{
    // ...existing members...

    // SSH.NET's public SftpClient.UploadFile(Stream, string, bool, Action<ulong>).
    void UploadFile(Stream input, string path, bool canOverride, Action<ulong>? uploadCallback)
        => throw new NotSupportedException();
}
```

It must be a default member, so the connection-budget and listing fakes keep compiling. The
test fake implements it implicitly, so the name, parameter types and order must match exactly.
If they don't, production code calls the default and the write tests fail. The production
`SshNetSftpConnection` forwards it to `SftpClient.UploadFile(input, path, canOverride,
uploadCallback)`. The test `StreamedUploadIsADefaultMemberOfTheConnectionSeam` checks the
signature by reflection. If the implementation carries sequential writes some other way, the
person must agree to a change to that test first. Changing it is not the implementer's call.

### What the synthetic store models

These are the assumptions the expected results rest on. Each mirrors SSH.NET's public
behaviour.

- **Handle (`Open`):** `Read` returns at most 32 KiB per call (one SFTP reply). The irregular
  shape returns 32768, 1, 4096, 32767, 7, 20000, 32768 and 513 bytes in turn. `Write` is one
  SFTP write, and the caller waits until the server answers it. `Flush` does nothing, because
  every write has already been answered. `Length` is the server's current size.
- **Streamed upload (`UploadFile`):**
  - It creates or truncates the file, then reads `input` in pieces of up to 32 KiB until
    `Read` returns 0.
  - It keeps up to 1024 writes outstanding on one handle, so the window is DriveLink's to
    enforce.
  - Acknowledgements arrive on a separate thread. The callback receives the cumulative number
    of acknowledged bytes.
  - A failed write makes `UploadFile` throw an `SshException`. Like SSH.NET, an upload that is
    blocked in `input.Read` notices the failure only when `Read` returns. So a `Flush` that
    waits only for further progress can wait forever after a failure. Ending the upload
    (completing its input) does surface the failure.
- **Held acknowledgements:** the store can hold every write until the test releases it.
  `ReleaseOldest(n)` answers the oldest n writes in the order they were sent. `ReleaseAll`
  answers writes on one target in the order they were sent. Different targets are answered
  newest first, because separate handles can sit on different shared connections. An
  implementation that switches from the upload to handles must therefore let the upload's
  outstanding writes finish before it writes the same bytes elsewhere.
- **Failure injection:** the nth data write from a chosen point fails with
  `SSH_FX_FAILURE` when it is answered.
- **Connections:** the factory counts attempts. The rig waits until the owner has filled its
  budget of 3 after `Connect`. Every later attempt counts against PIPE-2 and PIPE-10. The
  factory performs no key exchange; host-key policy stays covered by `ConnectionBudgetTests`.

### Definitions used in the assertions

- **Write target:** one handle or one streamed upload that carried at least one data write
  for the file. The handle opened by `Create` counts only if data goes through it.
- **Outstanding:** sent to the store and not yet answered.
- **Accepted bytes:** the bytes of `Write` calls that returned `STATUS_SUCCESS`.
- **Acknowledged bytes:** the bytes the store has answered successfully.

### Interpretations for the person to confirm

**Confirmed 2026-12-20:** the person replied "Confirm and start" in chat. Two points had been put
to them:
- the window in item 1 counts data sent but not yet acknowledged;
- the seam check requires sequential writes to be carried by `ISftpConnection.UploadFile`
  (ADR 0002 decision 3).

Items 2 to 6 were not put to them one by one. They follow the agreed criteria text.

1. **PIPE-3 window:** accepted minus acknowledged bytes must never exceed 4 MiB. The test
   checks this after every `Write` returns and after each partial release. It counts data the
   upload has already sent but not had acknowledged, not just data still queued in DriveLink.
   A plain 4 MiB queue in front of `UploadFile`, as in probe test 9, would exceed the window
   by whatever is in flight.
2. **PIPE-3 lower bound:** with nothing acknowledged, `Write` must accept at least 4 writes
   (4 x 64 KiB) before it waits, and must wait before all 8 MiB are accepted.
3. **PIPE-2 "before any is released":** the test waits up to 5 s for 4 outstanding writes on
   one target. All 8 `Write` calls must succeed, and each block must be acknowledged exactly
   once (8 x 32 KiB in total).
4. **PIPE-5:** a failure counts as reported if any later `Write`, `Flush` or last-handle
   `Cleanup` reports it. At `Cleanup` that means `DeferredWriteFailed` is raised for the path
   and logged.
5. **PIPE-6 while writes are held:** a read on the same handle may wait for the writes, or
   serve the bytes another way. Either way it must return the written bytes.
6. **Switching (clarification):** besides the plain patterns, a seek back while sequential
   writes are still outstanding must keep the newer bytes, including when the newer write
   lands past a gap. A failure in the sequential part must still be reported after the switch.

### Tests and planned red

| Test | Criterion | Today (2026-12-20) |
|---|---|---|
| `ReadWithAtLeast512KiBRemainingReturns512KiBOfExactBytes` (5 cases) | PIPE-1 | **red**: 32768 of 524288 bytes returned |
| `SequentialReadsOfAWholeFileEachFillTheRequestUntilEndOfFile` | PIPE-1 | **red**: read 1 returned 32768 of 524288 |
| `ReadWithFewerBytesRemainingReturnsExactlyThoseBytes` (100000, 32769, 1) | PIPE-1 | **red** for 100000 and 32769 (32768 returned); 1 passes |
| `ReadAtOrPastEndOfFileReturnsEndOfFile` (4 cases) | PIPE-1 | passes (preserved) |
| `EightSequentialBlocksHaveAtLeastFourOutstandingOnOneTargetBeforeAnyIsReleased` | PIPE-2 | **red**: at most 1 outstanding per target, 4 handles on connections 2 and 3 |
| `UnacknowledgedDataNeverExceedsTheWindowAndWriteWaitsWhenItIsFull` | PIPE-3 | **red**: at most 1 outstanding on one target |
| `FlushDoesNotReturnUntilEveryAcceptedByteIsAcknowledged` | PIPE-4 | passes (preserved) |
| `LastHandleCleanupDoesNotReturnUntilEveryAcceptedByteIsAcknowledged` | PIPE-4 | passes (preserved) |
| `AFailedOutstandingWriteIsReturnedByFlush` | PIPE-5 | passes (preserved) |
| `AFailedOutstandingWriteIsReportedAtLastHandleCleanup` | PIPE-5 | passes (preserved) |
| `ReadAfterWriteOnTheSameOpenHandleReturnsTheWrittenBytes` | PIPE-6 | passes (preserved) |
| `ReadAfterWriteWhileWritesAreUnacknowledgedReturnsTheWrittenBytes` | PIPE-6 | passes (preserved) |
| `WriterThatStopsBeingSequentialKeepsEveryByteInPlace` (4 patterns) | PIPE-5, PIPE-7 (clarification) | passes (preserved) |
| `SeekBackWhileSequentialWritesAreOutstandingKeepsTheNewerBytes` (2 cases) | PIPE-5, PIPE-7 (clarification) | passes (preserved) |
| `FailureInTheSequentialPartIsStillReportedAfterTheWriterSeeksBack` | PIPE-5 (clarification) | passes (preserved) |
| `ReadOnlyMountRefusesWritesWithAccessDeniedAndLeavesTheFileUnchanged` (3 cases) | PIPE-8 | passes (preserved) |
| `ReadOnlyMountRefusesCreatingAFile` | PIPE-8 | passes (preserved) |
| `WritesAndReadsOpenNoConnectionBeyondTheSharedOwner` | PIPE-10 (isolated part) | passes (preserved) |
| `StreamedUploadIsADefaultMemberOfTheConnectionSeam` | seam contract | **red**: `ISftpConnection` has no `UploadFile` |

The planned red is assertion failures, not a compile error: the test project still compiles
and its other tests still run. Command and result, run 4 times with the same outcome:

```text
dotnet test tests/DriveLink.Import.Tests -c Release --filter "FullyQualifiedName~PipelinedIoTests"
Failed!  - Failed:    11, Passed:    23, Skipped:     0, Total:    34
```

The 11 failures are exactly the red rows above. `scripts/check.ps1` now runs 243 isolated
tests (209 + 34). Its isolated-test stage fails on those 11 until the feature is built.

Scratch validation, not a proposal: a throwaway reference implementation in a scratch copy
passed 34 of 34 in 3 runs, and 243 of 243 for the whole project. The reference added the
seam, a streamed upload with an acknowledged-bytes window, retirement of the upload on a
switch or `Flush`, and a read loop. Two deliberate defects were each caught:

- A window that ignores acknowledgements failed PIPE-3.
- Switching to handles without draining the upload failed both seek-back-while-outstanding
  cases and the unaligned overlapping rewrite.

### Live gaps (not covered by these tests)

- **PIPE-7:** the conformance battery has random-access rewrite, append, truncate and
  overwrite tests. It has no constrained (paging) write test, and no test that switches from
  sequential to non-sequential writes on one open handle. These are not added here.
- **PIPE-9:** the harness's large-file test prints rates and checks SHA-256. On 2026-12-20 it
  gained an optional floor check: `DRIVELINK_TEST_PROBE_WRITE_MIBS` and
  `DRIVELINK_TEST_PROBE_READ_MIBS` take the probe's streamed-upload and download MiB/s from
  the same session. If they are not set, the harness prints "PIPE-9 floor NOT CHECKED".
  Reference rates from the 2026-12-20 probe: 10.57 MiB/s streamed upload and about 9.9 MiB/s
  download, which gives floors of about 5.3 and 4.9 MiB/s. The criterion needs a fresh probe
  run in the same session.
- **PIPE-10:** the harness prints the SSH connections opened and the most open at once for
  each test, but it does not assert them. The peak can include the browsing tests' separate
  seeding connection, so a person reads the counts.

## Build result

Built on 2026-12-20 under ADR 0002 (revision 2), with public SSH.NET APIs only. Nothing is
committed. The acceptance tests in `PipelinedIoTests.cs` were not edited.

- **Seam:** `ISftpConnection.UploadFile(Stream input, string path, bool canOverride,
  Action<ulong>? uploadCallback)` is a default member (`Services/SftpConnectionOwner.cs`).
  `SshNetSftpConnection` forwards it to the public `SftpClient.UploadFile` with the same arguments.
- **PIPE-1:** `Read` reads the handle until the request is full or the file ends (`ReadFully`), on
  both the open-handle path and the no-context path. A read that returns nothing is still
  `STATUS_END_OF_FILE`. The 256 KiB `FileContext` prefetch is retired (MT-3): a filled request
  makes it redundant, and it had its own thread touching the handle.
- **PIPE-2, PIPE-3:** new `Services/SftpStreamedUpload.cs`. One upload per file, on one shared
  connection from the owner (`SftpConnectionUse.Data`), runs `UploadFile` on a dedicated thread. Its
  input is a bounded queue of accepted writes. The window is accepted minus acknowledged bytes (from
  the upload callback: SSH.NET reports each acknowledged request's end offset on the thread pool, so the largest seen is used), **4 MiB**. `Write` waits while
  the window is full. One write larger than the window is accepted only when nothing is outstanding.
  If nothing is acknowledged for the stall timeout (operation timeout + 15 s), `Write` fails with a
  timeout.
- **When `UploadFile` is used (it creates or truncates the file):** only when this handle has just
  created the file (`Create`), or has truncated it to zero (`Overwrite`, or `SetFileSize(0)` on the
  handle), nothing has been written through the handle since, no handle write-behind exists for it,
  and the first write is at offset 0. A cached size of zero from `Open` is not enough. Every other
  write uses handles. Constrained (paging) and append writes always use the primary handle.
- **Switching:** a write that is not at the upload's next offset first retires the upload. Its input
  ends, and the write waits until `UploadFile` returns, so every accepted byte is acknowledged or the
  failure is known. Then it continues on today's handle write-behind (`SftpWriteBehind`, unchanged)
  over the shared connections. A retired upload is not restarted, because restarting would truncate
  the file. Read, constrained or append writes, `Overwrite`, `SetFileSize`, `Flush`, Cleanup and
  Close also retire the upload first.
- **PIPE-4, PIPE-5:** `Flush` ends the upload rather than waiting for progress. That is how it
  surfaces a failed write while the upload is blocked waiting for input. It then drains the
  write-behind. An upload failure is kept on the handle. It is returned by the write that triggered
  the retirement, by later writes and by `Flush`, and it is reported once at last-handle Cleanup as
  `DeferredWriteFailed` and logged. Close cannot report; it only ends the upload.
- **Locking:** an upload `Write` waits under the handle's lock while the window is full. The
  upload's progress (its thread and the acknowledgement callback) never takes that lock, so it
  cannot deadlock. Concurrent reads or flushes on the same handle wait behind it.
- **Kept in place:** read-only refusal is checked before any of this (PIPE-8). Host-key verification
  and log redaction are not touched: the upload uses an owner connection that has already been
  verified. The upload opens no connection (PIPE-10, isolated). `SftpWriteBehind` and
  `WriteBehindTests` are unchanged.

### Verification, 2026-12-20

- `dotnet test tests\DriveLink.Import.Tests -c Release --filter "FullyQualifiedName~PipelinedIoTests"`:
  **Passed 34, Failed 0, Skipped 0** (red before the build: 11 failed, 23 passed).
- `dotnet test tests\DriveLink.Import.Tests -c Release`: **Passed 243, Failed 0, Skipped 0**,
  eight runs in a row (five, then three more after `check.ps1`).
- `pwsh -NoProfile -File .\scripts\check.ps1`: exit 1 by design (9 failed or unavailable stages: the
  C# style stage on existing violations, and 8 blocking gaps). Application build PASS; isolated tests
  PASS (found 243, ran 243, failed 0, skipped 0); SSH.NET dependency audit PASS; SSH.NET security
  acceptance fixtures 21/21; style, test-runner and .NET 10 acceptance fixtures pass; conformance harness
  builds. The style stage reports no violation on any line this change added, and none in the new
  `SftpStreamedUpload.cs`. `SftpFileSystem.cs` has fewer existing violations because the prefetch code was removed.

### Live result, 2026-12-20: PIPE-9 failed

Run by the person against the test droplet with `ufw limit` on; output relayed in chat.

- **Probe, same session, one connection, all hashes OK:** `UploadFile` 9.92 MiB/s, `DownloadFile`
  9.76. `SftpFileStream` sequential 64 KiB reads 9.90, seek and read 9.89, the 256 KiB prefetch
  pattern 9.92. Streamed `UploadFile` fed 64 KiB writes through a 4 MiB queue (test 9): 10.44. One
  `SftpFileStream` writing: 0.50.
- **Harness, full run:** 17 passed, 1 failed. The only failure is the large-file PIPE-9 floor.
  - **Write:** drive 2.77 MiB/s against a floor of 5.22. 64 `Write` calls, each 1024 KiB asked and
    done. p50 313 ms, p95 369 ms, max 858 ms, 20.7 s in total. One `Create` took 247 ms. Before this
    build, handle write-behind alone gave 3.50 MB/s with a p50 of 119 ms.
  - **Read:** drive 2.09 MiB/s against a floor of 4.88. 65 `Read` calls of 1024 KiB, about
    1008 KiB done each. p50 475 ms, p95 494 ms, 30.4 s in total. That is about 7.6 round trips of
    62 ms per MiB.
  - SHA-256 matched. Random access, append, truncate, overwrite, rename, browsing and the 24 held
    files all passed.
  - **PIPE-10:** the connection counter stayed flat: at most 5 open, which includes sessions that
    are not the mount's, and 0 opened during tests.
- **Verdict:** PIPE-9 is **not met**. PIPE-7's harness battery passed after the build, but its
  known gaps remain. The spec stays Built for its isolated criteria only.

### Diagnosis so far (offline; no server reachable from the implementing context)

- **What SSH.NET 2026.0.0 does,** from its source at tag `2026.0.0`:
  - `SftpFileStream.Read` returns at most one read-ahead chunk per call: min(`BufferSize`, local
    packet size) − 13 bytes. Read-ahead (`SftpFileReader`) starts with 1 request outstanding, adds 1
    per response up to 100, and gets the file size from the FSTAT that every `Open` sends. `Seek`
    always calls `Flush()`. It keeps the read-ahead only when the target lies inside the buffered
    window; any other target discards it.
  - `UploadFile` keeps writes outstanding with no cap. It reports progress through
    `ThreadPool.QueueUserWorkItem`, with each acknowledged request's end offset, so callbacks can
    arrive late and out of order. It returns after all acknowledgements on success. On a failed
    write it may return while other writes are still in flight, and it can skip closing the handle.
  - Read-ahead completions also run on the thread pool, as task continuations.
- **What this means for the two paths:**
  - The drive's writes and the probe's test 9 feed `UploadFile` the same way. The one structural
    difference is DriveLink's window: it waits for acknowledgements, which arrive only through
    thread-pool callbacks.
  - 313 ms per MiB with a 4 MiB window means each acknowledgement arrived about 1 s after the data
    was accepted. That points at delayed callbacks, or at writes not taking the upload path at all.
  - The drive's reads follow the same pattern as the probe's fast tests 4 to 6. The handle is
    persistent, each request is filled by a loop, and the seek lands on the current position.
  - Both directions ran 3 to 4 times slower than the probe. That suggests a common cause in the
    mount process rather than the access pattern. The leading hypothesis is thread-pool delay;
    the next run's counters are designed to confirm or rule it out.
- **Not yet known:** which write path the 64 writes took, how far acknowledgements lagged, whether
  the upload waited for input, how long each handle read took, and the thread-pool backlog.

### Changes after the live run (offline; not yet measured live)

- **Reads:** `Read` seeks only when the handle is not already at the offset, because SSH.NET's
  `Seek` always flushes. A sequential reader no longer seeks at all.
- **Diagnostics:** new `Services/SftpTransferStatistics.cs`, exposed as
  `SftpFileSystem.TransferStatistics`. It holds counts and durations only, with no paths, names or
  contents. It records:
  - the write path each write took (`write.path.*`), and why a write could not stream
    (`write.handles.*`);
  - why each upload ended (`upload.retired.*`);
  - upload window waits, acknowledgement lag and callbacks, peak unacknowledged KiB, and how long
    the upload waited for input;
  - handle opens, read calls, seeks, and each handle read's duration;
  - the thread pool's peak backlog and thread count.
- **Harness** (`tests/DriveLink.Conformance`):
  - prints those counters as `[drive]` lines after each test, and after the large-file test's read
    phase;
  - prints the processor count and the thread-pool minimum;
  - takes an optional `DRIVELINK_TEST_THREADPOOL_MIN`, which raises the pool minimum before
    mounting so the pool hypothesis can be tested directly.

  `DriveLink.csproj` grants `InternalsVisibleTo` to `DriveLink.Conformance` for this.
- **Probe:**
  - test 12 is DriveLink's write pattern outside the mount: 1 MiB writes and a 4 MiB window that
    counts acknowledgements. It prints acknowledgement lag and the thread-pool backlog.
  - test 13 is DriveLink's read pattern outside the mount: 1 MiB requests on a `ReadWrite` handle,
    each filled by a loop.
- **Isolated tests:** 243 of 243 pass, four runs after these changes. The acceptance tests are
  unedited.

### Rerun for the person (same session, test droplet, `ufw limit` on)

1. `dotnet run --project tests\DriveLink.ThroughputProbe -c Release`. Note tests 9, 12 and 13 and
   test 12's ack-lag line.
2. Set `DRIVELINK_TEST_PROBE_WRITE_MIBS` and `DRIVELINK_TEST_PROBE_READ_MIBS` to tests 9 and 2 of
   that run. Then run `dotnet run --project tests\DriveLink.Conformance -c Release`. Keep the large-file
   test's `[write phase]`, `[read phase]` and `[drive]` lines.
3. Set `DRIVELINK_TEST_THREADPOOL_MIN=64` and run the harness again. Then clear it.

**How to read the results:**

- **Test 12 near test 9, drive still slow:** the cause is in the mount process. Compare
  `upload.ack.lag` and `threadpool.pending.max`, and check whether step 3 speeds the drive up.
- **Test 12 itself slow:** the acknowledgement window is the limit. The fix is a design change, for
  example a larger window, which needs the person's agreement because PIPE-3's documented window and
  its test are 4 MiB.
- **`write.path.write-behind` instead of `write.path.upload`:** the `write.handles.*` line says why
  the write did not stream.
- **Test 13 slow:** SSH.NET's read path for this pattern is the limit.
- **Test 13 fast, `read.handle-read` slow in the drive:** the mount process is the limit.

### Probe rerun, 2026-12-20 (step 1 done; harness steps 2 and 3 still to run)

Same droplet, 64 MiB, aes128-ctr / hmac-sha2-256. Test 3 was dropped from the probe beforehand.

| Test | MiB/s |
| --- | --- |
| 1. UploadFile | 9.93 |
| 2. DownloadFile | 9.81 |
| 9. Streamed upload, 4 MiB queue | 10.56 |
| 12. DriveLink's write pattern (1 MiB writes, 4 MiB ack window) | 10.50 |
| 13. DriveLink's read pattern (1 MiB filled reads, ReadWrite) | 9.95 |

Test 12's acknowledgement lag was p50 371 ms, max 519 ms, with 6 late or out-of-order callbacks and
at most 4 pending thread-pool items. A full 4 MiB window at 10.5 MiB/s takes about 380 ms to drain,
so the window was full and still kept the link busy. Tests 7 and 8 (the old prefetch pattern) also
ran at line rate.

Outcome: DriveLink's write and read patterns reach line rate outside the mount. The 4 MiB window
and the read pattern are not the limit. The cause is in the mount process: the WinFsp path, the
thread pool there, or writes not taking the upload path. The harness `[drive]` lines from steps 2
and 3 decide which.

### Harness rerun, 2026-12-20 (step 2 done; PIPE-9 failed again)

Write 2.85 MiB/s (floor 5.28), read 2.10 MiB/s (floor 4.91). The `[drive]` counters rule out two
of the three candidates:

- **Writes take the upload path:** all 64 writes went to `write.path.upload`; one upload carried
  all 64 MiB.
- **The thread pool is not starved:** `threadpool.pending.max` was 3 during writes and 0 during
  reads, with 4 or 5 threads.
- **The window is full, but drains slowly:** at most 4064 KiB was unacknowledged, and 60 of the 64
  writes waited for the window, 20.1 s in all. Acknowledgement lag averaged 1322 ms (probe test 12:
  p50 371 ms). 4 MiB draining in 1.32 s is about 3 MiB/s, which matches the drive's write rate.
  The 2050 acknowledgements mean 32 KiB per write request, the server's packet size.
- **Reads are the same:** 1089 handle reads of about 60 KiB each, averaging 27.8 ms, is about
  2.1 MiB/s. That is about 2 chunks per 62 ms round trip, where probe test 13 gets about 10.

Both directions are limited below the WinFsp callbacks, at the SSH connection itself, which carries
about 3 MiB/s in the mount process against about 10 MiB/s in the probe. The connections differ in
how they are opened: DriveLink's factory uses `ConnectAsync`, a 15 s `KeepAliveInterval` and the
profile's timeouts; the probe uses `Connect`. The process also differs: the harness hosts WinFsp
and the mount.

Next diagnostic: `DRIVELINK_TEST_INPROC_PROBE=1` makes the harness run probe tests 1 and 2 inside
its own process after the battery, once on a probe-style client and once on a connection from
`SshNetSftpConnectionFactory`:

- **a) slow:** the harness process is the limit.
- **a) fast, b) slow:** DriveLink's connection setup is the limit; the fix is in the factory.
- **both fast:** the limit is in how the mount uses its connection.

### Cause found, 2026-12-20: socket buffers set by `ConnectAsync`

In-process probe, same process, drive mounted:

| Connection | Upload MiB/s | Read MiB/s |
| --- | --- | --- |
| a) probe-style client (`Connect`) | 9.95 | 8.01 |
| b) DriveLink factory connection (`ConnectAsync`) | 2.93 | 2.09 |

SSH.NET 2026.0.0's `ConnectorBase` sets the socket's send and receive buffers after connecting:
10 x `Session.MaximumSshPacketSize` (685,360 bytes) on `Connect`, but 2 x (137,072 bytes) on
`ConnectAsync`. 137,072 bytes per 62 ms round trip is about 2.1 MiB/s, which matches the drive in
both directions. Everything else in the two paths (socket creation, `NoDelay`, the message-listener
thread, keep-alive) is the same.

**Fix (not yet measured live):** `SshNetSftpConnectionFactory` now calls `Connect`. Cancellation
disposes the client, which ends a connect in progress, and is reported as
`OperationCanceledException`. The host-key handler is attached before connecting, as before.
243 of 243 isolated tests pass. Rerun the harness, ideally with `DRIVELINK_TEST_INPROC_PROBE=1`:
b) should now match a), and PIPE-9 should pass.

### Live result after the fix, 2026-12-20: PIPE-9 passed

The person ran the probe, then the harness twice (default thread pool, then
`DRIVELINK_TEST_THREADPOOL_MIN=64`), with `DRIVELINK_TEST_INPROC_PROBE=1`, against the test
droplet with `ufw limit` on. Floors came from this probe run: test 9 10.56 MiB/s, test 2 9.82.

| Run | Drive write | Drive read | PIPE-9 floor | Harness |
| --- | --- | --- | --- | --- |
| Default thread pool | 8.85 | 9.79 | 5.28 / 4.91, pass | 18 passed, 0 failed |
| Thread pool minimum 64 | 8.97 | 9.78 | 5.28 / 4.91, pass | 18 passed, 0 failed |

- **In-process probe:** a) probe-style client 10.02 up / 9.88 read; b) DriveLink factory
  connection 9.96 / 9.89. The two paths now match, confirming the `ConnectAsync` buffer cause.
- **Thread pool:** raising the minimum changed nothing measurable; that hypothesis is ruled out.
- **Large file, write phase:** all 64 writes took the streamed upload (`write.path.upload` 64),
  at most 4,064 KiB unacknowledged, Write p50 85 ms, none over 1 s.
- **Large file, read phase:** 65 Read calls, p50 98 ms, average 1,008 KiB returned per 1 MiB asked.
- **Probe tests 12 and 13** (DriveLink's patterns outside the mount): 10.55 and 9.95 MiB/s, so the
  4 MiB window is not a limit on this connection.
- **Other results unchanged:** listing 2,000 files cold 1.7 s; tree walk about 435 ms per level
  cold, 0 warm; lookups with 24 files open 123 ms.

### Live checks still open

- **PIPE-9:** passed live on 2026-12-20 (above). The in-process probe
  (`DRIVELINK_TEST_INPROC_PROBE`) was diagnostic only and was removed from the harness on
  2026-12-20 at the person's request; the `[drive]` counters, the PIPE-9 floor variables and
  `DRIVELINK_TEST_THREADPOOL_MIN` remain.
- **PIPE-7:** the harness battery passed on 2026-12-20 after the build. Its gaps remain: no
  constrained (paging) write test, and no test that switches from sequential to non-sequential
  writes on one open handle.
- **PIPE-10:** 2026-12-20 counts stayed flat (at most 5 open, 0 opened during tests), but that
  total includes non-mount sessions. A count taken just before mounting would isolate the mount.
- **Real SSH.NET behaviour the fake only models:**
  - Acknowledgements arrive late and out of order on the thread pool.
  - On failure, `UploadFile` can return while other writes are still in flight and can leave its
    handle open. A later write on the switched-to handles could then overlap a write still in
    flight; that is not tested.
- **Explorer copies that set the file size before writing:** these would take the handle path. The
  `write.handles.*` counters now show it.

## Requirement trace

| Requirement | Criterion | Tests | Implementation revision | Verification evidence |
|---|---|---|---|---|
| Reads fill requests | PIPE-1 | `PipelinedIoTests`: 4 tests, 13 cases | built 2026-12-20, uncommitted (`SftpFileSystem.Read`, `ReadFully`) | 2026-12-19: 512 KiB asked, 32 KiB returned, 63 ms each; 2026-12-20 isolated red: 32768 of 524288; after the build: isolated pass |
| Writes in flight on one handle | PIPE-2, PIPE-3 | `PipelinedIoTests`: `EightSequentialBlocks...`, `UnacknowledgedDataNeverExceedsTheWindow...`; seam contract test | built 2026-12-20, uncommitted (`SftpStreamedUpload`, `ISftpConnection.UploadFile`) | probe: single stream 0.50 MiB/s, `UploadFile` ~10 MiB/s; 2026-12-20 isolated red: at most 1 outstanding per target, 4 targets; after the build: isolated pass |
| Flush, failure, read-after-write | PIPE-4, PIPE-5, PIPE-6 | `PipelinedIoTests`: 6 tests; existing `WriteBehindTests` | built 2026-12-20, uncommitted | 2026-12-20 isolated: pass before and after the build |
| Switch from streamed upload to handles | PIPE-5, PIPE-7 (clarification) | `PipelinedIoTests`: 3 tests, 7 cases | built 2026-12-20, uncommitted (`RetireUploadUnsafe`) | 2026-12-20 isolated: pass before and after the build |
| Non-sequential and read-only | PIPE-7, PIPE-8 | harness battery (PIPE-7, live); `PipelinedIoTests`: 2 tests, 4 cases (PIPE-8) | built 2026-12-20, uncommitted | 2026-12-19 harness: blocked by connection failures, not run to completion; 2026-12-20 isolated PIPE-8: pass before and after the build; 2026-12-20 live harness battery passed after the build (PIPE-7 gaps remain) |
| Live throughput and budget | PIPE-9, PIPE-10 | probe + harness (live; optional PIPE-9 floor check added 2026-12-20); `WritesAndReadsOpenNoConnectionBeyondTheSharedOwner` (isolated part of PIPE-10) | built 2026-12-20, uncommitted | 2026-12-19 baseline: drive 0.28 / 0.50 MB/s; probe ~10 MiB/s; 2026-12-20 probe: upload 10.57 MiB/s; isolated part of PIPE-10 passes; 2026-12-20 live after the build: **PIPE-9 failed** (drive write 2.77, read 2.09 MiB/s against floors of 5.22 and 4.88; probe 9.92 / 9.76 / test 9 10.44), PIPE-10 counts flat |

## Open questions

- **Resolved, default accepted:** Confirm the live floor: each direction at least **half** the probe's
  pipelined SSH.NET rate in the same session. Proposed default: yes.
- **Resolved, default accepted:** Confirm PIPE-9 and PIPE-10 must be run on the test droplet, with
  `ufw limit` left on, before this spec is treated as built. Proposed default: yes.
- **Resolved, default accepted:** The write window size to document for PIPE-3 (proposed: 4 MiB of
  unacknowledged data per file, which covers the 62 ms link at 10 MiB/s with margin).

## Decisions this touches

None yet. ADR 0001 stays the .NET baseline. A later choice to call non-public SSH.NET APIs
would need its own Proposed ADR.
