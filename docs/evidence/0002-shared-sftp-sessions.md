# Evidence: ADR 0002, mount operations share a small, fixed set of SFTP sessions

- **ADR:** [0002](../adr/0002-mount-operations-share-a-small-fixed-set-of-sftp-sessions.md)

## 2026-12-19: baseline before the decision is built

- **Spec and criteria:** [connection budget](../specs/sftp-connection-budget.md) CONN-1 to
  CONN-9; context from [transfer speed](../specs/sftp-pipelined-io.md).
- **Revision:** `a27434c` plus uncommitted diagnostic work on `claude/beta-blockers`
  (`tests/DriveLink.ThroughputProbe`, conformance harness timing wrapper and browsing tests).
  No implementation of this decision exists.
- **Tests:** `tests/DriveLink.ThroughputProbe` (SSH.NET alone);
  `tests/DriveLink.Conformance` full battery and `DRIVELINK_TEST_ONLY=browse` run.
- **Command and result:** run by the person, output pasted in chat; summarised in the
  [baseline record](sftp-performance-baseline-2026-12-19.md). Probe: about 10 MiB/s each way
  over one connection. Harness: 11 connections open at once, 15 s connect stalls under
  `ufw limit`, lookups cached as not found, 4 passed / 8 failed (full) and 3 passed /
  4 failed (browse).
- **Confirmed:** one connection can carry the throughput DriveLink needs; the current
  connection-per-load model fails under a common server limit.
- **Contradicted:** none observed (decision not yet built).
- **Learned:** Windows retries a connection attempt rejected with ICMP port-unreachable, so a
  rate-limited connect costs the full connect timeout rather than failing at once.
- **Not tested or built:** the decision itself; contention between a long transfer and
  browsing on shared sessions; servers other than the test droplet.
- **Owner follow-up:** the person decides whether to accept, amend or reject this ADR.

## 2026-12-20: can writes be fast on one connection with public SSH.NET APIs?

- **Question:** raised in the agent's review of this ADR: decisions 3 and 6 assume
  pipelined writes on one connection are possible through public APIs.
- **Revision:** as above, plus probe tests 9 to 11 in `tests/DriveLink.ThroughputProbe/Program.cs`
  (uncommitted). The decision itself is still not built.
- **Command and result:** `dotnet run --project tests\DriveLink.ThroughputProbe -c Release`, run by
  the person against the test droplet, output pasted in chat; all 11 transfers matched SHA-256.
  Streamed `UploadFile` fed by 64 KiB writes through a 4 MiB queue: 10.57 MiB/s. 4 parallel
  handles on one connection: 1.32 MiB/s. 8 handles: 2.62 MiB/s. Details in the
  [baseline record](sftp-performance-baseline-2026-12-19.md#added-2026-12-20-writes-on-one-connection-probe-tests-9-to-11).
- **Confirmed:** sequential writes reach link speed on one connection with public APIs only.
- **Contradicted:** decision 3 as worded ("speed comes from outstanding requests") holds only for
  sequential writes. Writes at arbitrary offsets cannot be pipelined on one handle through public
  APIs; their speed comes from several handles sharing a connection, about 0.33 MiB/s each here.
- **Learned:** today's write-behind pattern (several handles) keeps working on shared connections,
  at about 2.6 MiB/s with 8 handles, without opening connections.
- **Not tested or built:** switching from the streamed upload to handles when a writer stops being
  sequential; a file opened for append or rewritten in place; contention with browsing.
- **Owner decision:** the ADR was revised (revision 2: per-server sharing, automatic retry with
  backoff, slower arbitrary-offset writes accepted) and the person accepted it in chat on
  2026-12-20: "Accept and agree". The decision is still not built; this record grows as the
  connection-budget and transfer-speed specs are implemented.

## 2026-12-20: connection-budget spec built; isolated tests only

- **Spec and criteria:** [connection budget](../specs/sftp-connection-budget.md) version 2, CONN-1 to
  CONN-11; see its [build result](../specs/sftp-connection-budget.md#build-result).
- **Revision:** `a27434c` plus uncommitted work on `claude/beta-blockers`: new
  `Services/SftpConnectionOwner.cs` and `Services/SshNetSftpConnection.cs`, changes to
  `SftpFileSystem.cs`, `SftpWriteBehind.cs`, `MountService.cs` and the connection view models, and
  `SftpClientPool.cs` deleted. The acceptance tests in `tests/DriveLink.Import.Tests/ConnectionBudgetTests.cs`
  were written beforehand in a separate context and were not edited.
- **Command and result:** `dotnet test tests\DriveLink.Import.Tests -c Release`: 208 passed, 0 failed,
  0 skipped, four runs in a row (31 connection-budget tests plus 177 existing).
  `pwsh -NoProfile -File .\scripts\check.ps1`: exit 1 by design; isolated tests PASS (208/208). One new
  failure: the SSH.NET security sensor still looks for host-key verification in `SftpFileSystem.cs`. It
  now lives in the connection owner and factory, and the sensor awaits the person's review.
- **Confirmed (synthetic connection factory, manual clock):** these hold against an in-memory server:
  - 64 concurrent lookups and reads, and 24 held-open files, use at most 3 connections, the monitor
    role included, and open none under load.
  - Two mounts of one account share one owner; a different host, port, user, password or key does not
    share.
  - The shared connections survive one mount stopping and close with the last.
  - An unreachable server (refused, hanging or not answering) gives a connection or timeout status
    within 1 s and is never cached as absent.
  - Retries are spaced 2, 5, 15, then 30 s, one attempt per server at a time across accounts, with no
    attempts added by callers. Recovery happens by itself within the retry wait, and Reconnect retries at once.
  - Every connection, including reconnects, gets the same host-key check, a changed key is refused
    with no data passed, and the pinned value stays unchanged.
  - Permission denied stays access denied for a stat, an open and a listing.
- **Contradicted:** none.
- **Learned:** the decision fits public SSH.NET APIs only (`SftpClient`, `ConnectAsync`,
  `HostKeyReceived`). An operation timeout has to retire the connection it happened on; otherwise every
  later request on a silently dead session would wait the full operation timeout.
- **Not tested:**
  - The live criteria CONN-1, CONN-2, CONN-3 timings, CONN-4 and CONN-10 against a server with
    `ufw limit`, with the conformance harness's connection counter.
  - Write paths on shared connections (write-behind, create, rename, delete) beyond compiling.
  - Contention between a long transfer and browsing on real sessions.
  - Real SSH.NET behaviour on a silent drop, and Explorer's reaction to the chosen statuses
    (`STATUS_CONNECTION_DISCONNECTED`, `STATUS_IO_TIMEOUT`).
  - WinFsp mounting and the UI.
- **Owner follow-up:** the person runs the live checks, reviews the host-key verification move and the
  sensor update, and decides on committing.

## 2026-12-20: first live run after the build

- **Spec:** [connection budget](../specs/sftp-connection-budget.md). Transfer speed is not built yet.
- **Revision:** `a27434c` plus the uncommitted connection-budget implementation and listing fix.
- **Command and result:** the conformance harness, full battery plus browsing tests, 64 MiB large
  file. The person ran it against the test droplet with `ufw limit` on and pasted the output in chat.
  **18 passed, 0 failed, 0 skipped.** Before the build the same run gave 4 passed and 8 failed, and
  browse-only gave 5 passed and 2 failed.
- **Confirmed:**
  - No file-system call waited for a connection attempt. No lookup took 15 s, and none was
    reported missing.
  - With 24 files held open: lookup 124 ms, missing-name probe 124 ms, listing call 309 ms
    (5 round trips). The harness's 432 ms "list" also includes the folder's own lookup.
  - Large-file write rose from 0.28 to 3.50 MB/s, with the hash correct.
  - The harness's connection counter stayed flat at most 5 open and 0 new during every test after
    the first.
- **Not confirmed:**
  - The connection counter counts every established TCP connection from the client machine to the
    server's port 22. That includes the harness's own direct SFTP client and any SSH session the
    person had open. It never rose under load, but this run does not show that the mount alone
    stayed within 3 (CONN-1). A count taken just before mounting would settle it.
- **Contradicted:** none.
- **Learned:**
  - Reads are now the slowest path: 0.50 MB/s, with 512 KiB asked and 32 KiB returned per call at
    one round trip each. That is the transfer-speed spec's PIPE-1, unchanged by this ADR.
  - 4 of 64 one-MiB writes took more than 1 s, so writes on shared connections still wait at times.
- **Not tested:**
  - CONN-4 (browsing during a copy) and CONN-10 (two drives of one server): the harness has no test
    for them yet.
  - CONN-5, CONN-7 and CONN-11 against a blocked port.
## 2026-12-20: transfer-speed spec built; writes on shared connections, isolated tests only

- **Spec and criteria:** [transfer speed](../specs/sftp-pipelined-io.md) version 2, PIPE-1 to
  PIPE-10, with the 2026-12-20 sequential-writes clarification. See its
  [build result](../specs/sftp-pipelined-io.md#build-result).
- **Revision:** `a27434c` plus the uncommitted connection-budget implementation and listing fix, and
  now: new `Services/SftpStreamedUpload.cs`; the `ISftpConnection.UploadFile` default member in
  `Services/SftpConnectionOwner.cs`; its forwarding in `Services/SshNetSftpConnection.cs`; read, write,
  flush and cleanup changes in `Services/SftpFileSystem.cs`. The acceptance tests in
  `tests/DriveLink.Import.Tests/PipelinedIoTests.cs` were written beforehand in a separate context and
  were not edited.
- **Command and result:** `dotnet test tests\DriveLink.Import.Tests -c Release`: 243 passed, 0 failed,
  0 skipped, eight runs in a row (34 transfer-speed tests, 11 of them red before the build).
  `pwsh -NoProfile -File .\scripts\check.ps1`: exit 1 by design; isolated tests PASS (243/243), SSH.NET
  security fixtures 21/21, no style violation on any added line.
- **Confirmed (synthetic connections over an in-memory server that holds acknowledgements):**
  - A sequential copy to a new file goes through one streamed upload on one shared connection.
    At least 4 writes are outstanding on that one target. Accepted minus acknowledged data stays
    within 4 MiB, and `Write` waits when the window is full. No connection is opened.
  - Decision 3 holds for sequential writes, through the public `SftpClient.UploadFile` only.
  - When a writer seeks back or leaves a gap, the upload is ended and drained before the write
    continues on handles over the same shared connections. No byte is lost or reordered, including
    when handles are answered before older upload writes would be.
  - A failed write in the streamed part is reported by `Write`, `Flush` or last-handle Cleanup,
    never hidden. `Flush` ends the upload, so it does not hang waiting for progress after a failure.
- **Contradicted:** none.
- **Learned:**
  - `UploadFile` creates or truncates the file, so it can carry a file only while the server copy is
    known to be empty: just created, or truncated, by the same handle. After a switch to handles it
    cannot be restarted.
  - Arbitrary-offset writes keep today's multi-handle write-behind on the shared connections. This
    is the slower path revision 2 accepted.
- **Not tested:**
  - Live PIPE-7, PIPE-9 and PIPE-10: the conformance harness and the probe in the same session, with
    `DRIVELINK_TEST_PROBE_WRITE_MIBS` and `DRIVELINK_TEST_PROBE_READ_MIBS` set from that probe run.
  - Real SSH.NET acknowledgement, failure and timing behaviour under `UploadFile` fed by a blocking
    stream.
  - Whether Explorer extends the file before writing. That would send copies down the handle path.
  - Contention between a streamed upload and browsing on the same shared connection.
  - WinFsp mounting and the UI.
- **Owner follow-up:** the person runs the live checks and decides on committing.

## 2026-12-20: live run after the transfer-speed build; PIPE-9 failed

- **Spec:** [transfer speed](../specs/sftp-pipelined-io.md), the
  [live result and diagnosis](../specs/sftp-pipelined-io.md#live-result-2026-12-20-pipe-9-failed).
- **Revision:** `a27434c` plus the uncommitted connection-budget, listing and transfer-speed work.
- **Command and result:** run by the person against the test droplet with `ufw limit` on, and relayed
  in chat.
  - Probe, one connection: `UploadFile` 9.92 MiB/s, `DownloadFile` 9.76, sequential stream reads 9.90.
    Test 9, a streamed upload fed through a 4 MiB queue: 10.44.
  - Harness: 17 passed, 1 failed. The large-file floor failed: drive write 2.77 MiB/s (floor 5.22),
    read 2.09 (floor 4.88), SHA-256 matched.
  - Windows asked for 1 MiB per `Read` and per `Write`. Each write took p50 313 ms; each read p50
    475 ms (about 7.6 round trips per MiB).
- **Confirmed:**
  - The shared connections carried the whole battery: random access, append, truncate, overwrite,
    rename, browsing and 24 held files.
  - No connection was opened during tests; at most 5 were open, including sessions that are not the
    mount's.
- **Contradicted:** decision 3's expectation that a streamed upload on a shared connection reaches
  about link speed. It has not yet held for the drive. In the same session, the probe's equivalent
  reached 10.44 MiB/s and the drive 2.77.
- **Learned** (SSH.NET 2026.0.0 source):
  - Upload acknowledgements arrive through the thread pool, as the end offset of each request.
    `UploadFile` may return on a failure while other writes are still in flight.
  - Read-ahead ramps from 1 request and survives a seek only within its buffer. Its completions also
    run on the thread pool.
  - Both drive directions ran 3 to 4 times slower than the probe, so a common cause in the mount
    process, such as thread-pool delay, is the leading hypothesis. It is unconfirmed.
- **Not tested:**
  - The cause: which write path the 64 writes took, acknowledgement lag, and the thread-pool backlog.
    Diagnostics have been added for the next run: `[drive]` counters in the harness,
    `DRIVELINK_TEST_THREADPOOL_MIN`, and probe tests 12 and 13, which copy DriveLink's patterns.
  - The read-path change (no seek when the handle is already at the offset) has not been measured live.
- **Owner follow-up:** the person reruns the probe and the harness as listed in the spec, then decides
  on the fix. A larger window would change PIPE-3's documented 4 MiB and its test.

## 2026-12-20: cause of the slow drive found; connection setup, not shared sessions

- **Spec:** [transfer speed](../specs/sftp-pipelined-io.md), "Cause found".
- **Revision:** `a27434c` plus the uncommitted work, before the factory fix.
- **Command and result:** run by the person against the test droplet and relayed:
  - `dotnet run --project tests\DriveLink.ThroughputProbe -c Release`: test 12 (DriveLink's write
    pattern, 4 MiB window) 10.50 MiB/s; test 13 (its read pattern) 9.95.
  - `dotnet run -c Release --project tests\DriveLink.Conformance`: 17 passed, 1 failed (PIPE-9:
    write 2.85, read 2.10). All 64 writes streamed; thread-pool backlog at most 3.
  - The same with `DRIVELINK_TEST_INPROC_PROBE=1`: probe-style client 9.95 up and 8.01 read; DriveLink
    factory connection 2.93 up and 2.09 read, in the same process.
- **Confirmed:** decision 3 can hold. One shared connection carries the drive's write and read
  patterns at link speed when its socket buffers are the size `Connect` sets.
- **Learned:** SSH.NET 2026.0.0 sets 685,360-byte socket buffers on `Connect` but 137,072-byte buffers
  on `ConnectAsync`. The smaller size caps a connection near 2 MiB/s at a 62 ms round trip. The
  earlier thread-pool hypothesis was wrong.
- **Not tested:** the fix (the factory now calls `Connect`, with cancellation by disposing the client)
  has not been run live.
- **Owner follow-up:** rerun the harness with `DRIVELINK_TEST_INPROC_PROBE=1`; PIPE-9 should pass.

## 2026-12-20: live run after the connection-setup fix; PIPE-9 passed

- **Spec:** [transfer speed](../specs/sftp-pipelined-io.md), "Live result after the fix".
- **Revision:** `a27434c` plus the uncommitted work, including the factory's switch to `Connect`.
- **Command and result:** run by the person against the test droplet (`ufw limit` on) and relayed:
  - `dotnet run --project tests\DriveLink.ThroughputProbe -c Release`: all hashes OK; test 9 10.56
    MiB/s, test 2 9.82, test 12 10.55, test 13 9.95.
  - `dotnet run --project tests\DriveLink.Conformance -c Release` with the PROBE floors set from
    that run and `DRIVELINK_TEST_INPROC_PROBE=1`: 18 passed, 0 failed. Drive write 8.85, read 9.79
    MiB/s (floors 5.28 and 4.91). In-process: probe-style client 10.02 / 9.88, DriveLink factory
    connection 9.96 / 9.89.
  - The same with `DRIVELINK_TEST_THREADPOOL_MIN=64`: 18 passed; write 8.97, read 9.78.
- **Confirmed:** decision 3 holds live for sequential transfers. Shared connections carry the
  drive's writes and reads at close to link speed, with all 64 large-file writes on the streamed
  upload and at most 4,064 KiB unacknowledged. The `ConnectAsync` buffer size was the whole gap.
- **Contradicted:** nothing.
- **Learned:** the thread-pool minimum makes no measurable difference here.
- **Not tested:** the connection count before mounting (CONN-1 isolation, PIPE-10), CONN-4, CONN-10,
  recovery by blocking the port (CONN-5, CONN-7, CONN-11), PIPE-7 gaps, cancelling a connect in
  progress against a real server, and arbitrary-offset write speed beyond the probe.
