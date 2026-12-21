# Work within a small, fixed set of SSH connections and report failures honestly

- **Size:** Large. Changes how every file-system callback gets a connection, and how
  connection failures are reported to Windows.
- **Zone:** Red for this change (availability of the mounted drive, files wrongly reported as
  missing, host-key verification on every connection). No maintained risk-zone map exists;
  this is a scoped classification.
- **ADRs:** [0001](../adr/0001-use-dotnet-10-for-the-supported-desktop-baseline.md) applies.
  [0002](../adr/0002-mount-operations-share-a-small-fixed-set-of-sftp-sessions.md) (Accepted,
  revision 2, 2026-12-20) records the shared-session connection model this spec makes testable.
- **Security requirements:** SSHNET-SEC-2 must hold for every connection, including any
  opened after the mount starts. No SCP or shell fallback. A proposed threat for the security
  record is listed under Security below; it is not added there until the person reviews it.
- **Status:** Built, 2026-12-20 (uncommitted, in the working tree). All isolated acceptance tests
  pass; the live checks are still open (see [Build result](#build-result)). Agreed, version 2, 2026-12-20: CONN-1 and CONN-7 changed, CONN-10 and CONN-11
  added, after the person's answers to the ADR 0002 review ("Share per server", "Retry with
  backoff"). Version 1: Agreed, 2026-12-19. Proposed by the agent after the person's live runs
  and their choice to "Revise all specs together". Open questions resolved and criteria agreed on 2026-12-19.
- **Agreed by:** the person, in chat on 2026-12-20: "Accept and agree" (version 2). Version 1:
  in chat on 2026-12-19, "Accept the defaults" (open questions), then "Agree the criteria".
- **Order:** second of four. The [transfer-speed spec](sftp-pipelined-io.md) depends on it.

## Why

DriveLink opens new SSH connections in the middle of ordinary work: one per open file that
reads or writes, extra "overflow" connections when its pool of 8 is busy, and up to 8 extra
write connections per file being copied. Many servers limit new SSH connections; the test
server's `ufw limit` (Ubuntu's and DigitalOcean's recommended setup) rejects a 6th new
connection within 30 seconds. Each blocked attempt waits DriveLink's 15-second connect
timeout, and a lookup that times out is then reported and cached as "not found"
([evidence](../evidence/sftp-performance-baseline-2026-12-19.md)). The result: copies crawl at
0.28 MB/s, and folders vanish from Explorer mid-session.

## Discovery and experience

Facts from source and live runs:

- [`SftpClientPool`](../../Services/SftpClientPool.cs) creates up to 8 pooled connections
  lazily, then an extra overflow connection for every lease while all are busy; overflow
  connections are closed when the lease ends.
- Each `FileContext` that reads or writes holds a pooled lease until the handle closes.
- [`SftpWriteBehind`](../../Services/SftpWriteBehind.cs) opens up to 8 more leases per file,
  each opened on the WinFsp `Write` callback thread.
- `SftpFileSystem` also opens a dedicated monitor connection at mount.
- Connect takes about 2 s on this server even when allowed (probe); a blocked connect waits
  `ConnectionTimeoutSeconds` (default 15).
- `GetSecurityByName` catches every exception, caches the path as absent for up to 10 s and
  returns not found. `Create` and `Open` map unknown `SshException`s to unexpected I/O error,
  but socket failures are not `SshException`.
- After a lost connection there is no automatic reconnect; the person reconnects from the UI
  ([`MountService`](../../Services/MountService.cs)).
- SSH.NET carried a 64 MiB upload and download at about 10 MiB/s over one connection, so one
  connection can carry far more than DriveLink currently gets from many.

Assumptions (proposed defaults, accepted by the person on 2026-12-19):

- A mount opens at most **3** SSH connections in total while it stays healthy, including the
  monitor. That stays under a 6-per-30-seconds limit with room for the person's own `ssh`.
- Concurrent operations share those connections; SFTP allows many outstanding requests per
  session.
- Failing fast after a failed connect is preferred to making every caller wait the full timeout.

## Out of scope

- Automatic reconnection (today's manual Reconnect stays).
- Transfer speed beyond not adding connections (see [transfer speed](sftp-pipelined-io.md)).
- Directory-listing order (see [listing completeness](directory-listing-completeness.md)).
- Server configuration, including relaxing `ufw limit`.
- Changing `ConnectionTimeoutSeconds` defaults.

## Change from current behavior

**Changed**

- The number of SSH connections a mount opens is fixed and small, whatever Explorer or a copy
  is doing.
- Open files, write queues and lookups share those connections; none opens its own.
- A lookup, open or listing that fails because the server cannot be reached returns an error
  that says so, not "not found", and is not cached as absent.
- After a connection failure, further operations fail quickly instead of each waiting the
  connect timeout.

**Preserved**

- A genuinely missing path is reported not found and is still briefly cached, so Explorer's
  probes for `desktop.ini`, `thumbs.db` and similar stay cheap.
- Permission denied stays access denied.
- Host-key mismatch refuses the connection and leaves the pinned fingerprint unchanged, on
  every connection (SSHNET-SEC-2).
- Lost-connection detection and the manual Reconnect flow.
- Deferred-write failure reporting (beta spec WB-1 to WB-4, WB-6).

**Removed**

- Per-lease overflow connections and per-file extra write connections.

## Acceptance criteria

1. **CONN-1, fixed connection count (v2):** Given healthy mounts of one server and account,
   when the full conformance battery, the browsing tests and a 64 MiB copy run, then together
   they never have more than 3 SSH connections open to that server and open no more than 3 in
   total.
2. **CONN-2, works under a connection rate limit:** Given a server that rejects a 6th new
   connection from one source within 30 seconds, when the same workload runs after a 30-second
   quiet period, then no file-system call waits for a connection attempt and no test fails
   because of a refused connection.
3. **CONN-3, open files do not hold connections:** Given 24 files on the mount opened, read
   and kept open, when a fresh lookup, a missing-name probe and a fresh listing are made, then
   no new connection is opened, the lookup and the probe each complete within 2 round trips
   of the server and the listing within 6 (about 125 ms and 375 ms on the 62 ms test link,
   today's cost when no files are held open).
4. **CONN-4, browsing during a copy:** Given a 64 MiB copy in progress, when another folder
   is listed and a file in it is looked up, then both complete without waiting for the copy to
   finish (each within 1 s on the test link).
5. **CONN-5, unreachable is not missing:** Given the server stops answering or refuses new
   connections, when Windows looks up, opens or lists a path that exists, then the call returns
   a network or I/O error status, not "object name not found", and the path is not cached as
   absent. When the server is reachable again, the same path is found on the next lookup.
6. **CONN-6, genuine absence:** Given a path that does not exist on a healthy mount, when it
   is looked up, then it is reported not found, and a repeat lookup within the negative-cache
   period makes no server request.
7. **CONN-7, fail fast after a connection failure (v2):** Given a connection attempt has just
   failed, when file-system calls arrive before the next scheduled retry, then each returns an
   error within 1 second instead of waiting the connect timeout, and the drive is shown as
   reconnecting.
8. **CONN-8, host key on every connection:** Given a pinned fingerprint that does not match the
   server, when the mount connects or any later connection is opened, then that connection is
   refused, no file data or listing passes over it, and the pinned value is unchanged.
9. **CONN-9, permission denied preserved:** Given a path the SFTP user cannot read, when it is
   opened or listed, then the result is access denied, not not found and not an I/O error.
10. **CONN-10, drives of one server share connections (v2, new):** Given two drives configured
    for the same server, port and account and connected at the same time (as at sign-in), when
    both are browsed, then at most 3 connections are open to that server in total and neither
    drive waits for a refused connection. Two drives of the same server with different accounts
    or credentials do not share.
11. **CONN-11, automatic recovery without bursts (v2, new):** Given a mount whose server stops
    answering, when the server answers again, then the drive recovers by itself within the
    current retry wait (at most 30 s) without the person pressing Reconnect; while it is down,
    no more than one connection attempt to that server is in progress at any time, attempts are
    spaced by growing waits (for example 2, 5, 15, then 30 s), and every new connection passes
    host-key verification (CONN-8). Pressing Reconnect retries at once.

## Security

Proposed new threat, added to [the security record](../security.md#proposed-addition-2026-12-19-mount-connection-bursts-awaiting-review)
as awaiting review:
*Client connection bursts trip server rate limits or intrusion protection, making the drive
unavailable and, with fail2ban-style tools, risking a ban of the user's address.* Proposed
requirement: CONN-1 and CONN-2. No change to credential handling or host-key policy beyond
CONN-8 confirming it covers every connection.

## Verification boundaries

| Criterion | Lowest effective check |
|---|---|
| CONN-1, CONN-2, CONN-4 | Live harness with its connection counter and timing wrapper, against the test droplet with `ufw limit` left on. |
| CONN-3 | Live harness "held files" tests (currently failing at file 8). |
| CONN-5, CONN-7, CONN-11 | Isolated tests with a connection factory that refuses or hangs, and a controllable clock for the retry waits; live confirmation by blocking the port on a disposable server is optional. |
| CONN-10 | Isolated test that two mounts with the same server, port and account get the same connection owner and different accounts do not; live check with two drives and the connection counter. |
| CONN-6, CONN-9 | Isolated tests with synthetic not-found and permission-denied results. |
| CONN-8 | Existing SSHNET-SEC-2 tests plus a test that every connection the new connection owner opens uses the same verification. |

Expected red before the change: CONN-1 (11 connections at once observed), CONN-2 and CONN-3
(15 s stalls, file 8 not found), CONN-5 and CONN-7 (catch-all and 15 s waits). CONN-6, CONN-8
and CONN-9 are expected to pass already and are recorded as preserved.

## Handoff to implementation: test seams

The isolated acceptance tests in
[`ConnectionBudgetTests.cs`](../../tests/DriveLink.Import.Tests/ConnectionBudgetTests.cs)
were written on 2026-12-20 in a separate test-writing context, before any implementation.
They need these internal seams in `DriveLink.Services`. The names and signatures are the
contract. Everything else is the implementer's choice.

```csharp
internal interface ISftpConnection : IDisposable            // one SSH/SFTP session
{
    bool IsConnected { get; }
    SftpFileAttributes GetAttributes(string path);
    IEnumerable<ISftpFile> ListDirectory(string path);
    Stream Open(string path, FileMode mode, FileAccess access);
}

internal interface ISftpConnectionFactory                    // opens one session
{
    ISftpConnection Connect(ConnectionProfile profile,
        EventHandler<HostKeyEventArgs> verifyHostKey, CancellationToken cancellationToken);
}

internal enum SftpConnectionState { NotConnected, Connected, Reconnecting, Closed }

internal sealed class SftpConnectionRegistry                 // one owner per server, port, account
{
    internal SftpConnectionRegistry(ISftpConnectionFactory factory, TimeProvider timeProvider);
    internal SftpConnectionOwner Acquire(ConnectionProfile profile);   // adds a reference
    internal void Release(SftpConnectionOwner owner);                  // last release closes
}

internal sealed class SftpConnectionOwner
{
    internal SftpConnectionState State { get; }
    internal void ReconnectNow();                            // the Reconnect action
}

// SftpFileSystem: a mount that uses a shared owner
internal SftpFileSystem(ConnectionProfile profile, bool hideDotFiles, SftpConnectionOwner connections);
```

What the tests assume:

- **Every connection goes through the factory**, including the monitor and every reconnect.
  The factory gets the owner's host-key handler, and it raises the handler for each new
  session, as SSH.NET's `HostKeyReceived` does. A session the handler refuses throws
  `SshConnectionException`. The production factory builds the `SftpClient` with the
  profile's timeouts and credentials. Its connection-count and host-key behaviour is not
  checked by these tests.
- **`SftpFileSystem.Connect()`** with an owner starts or joins the shared connections.
  It throws if the first connection cannot be opened, and it opens no `SftpClient` of its
  own. Callbacks then get their sessions only from the owner.
- **The clock is `System.TimeProvider`** (BCL, no new dependency). Retry waits must use it
  (`CreateTimer`, `Task.Delay(…, timeProvider)` or `GetTimestamp`). The tests drive it
  manually and check "within 1 s" on the real clock.
- **Sharing key:** host, port, username and credential identity (password blob, key path,
  passphrase blob), compared as opaque strings. The key must not decrypt secrets: the tests
  use placeholder strings, not DPAPI blobs. Display name, remote path, drive letter,
  volume label and read-only do not split the owner.
- **Statuses:** a connection failure reaches Windows as one of `STATUS_DEVICE_NOT_CONNECTED`,
  `STATUS_IO_TIMEOUT`, `STATUS_UNEXPECTED_NETWORK_ERROR`, `STATUS_UNEXPECTED_IO_ERROR`,
  `STATUS_IO_DEVICE_ERROR`, `STATUS_CONNECTION_DISCONNECTED`, `STATUS_CONNECTION_RESET`,
  `STATUS_CONNECTION_REFUSED`, `STATUS_NETWORK_UNREACHABLE` or `STATUS_HOST_UNREACHABLE`.
  The status can come from the callback's return value, or from `ExceptionHandler` for an
  exception that `ReadDirectoryEntry` throws. Permission denied from a stat, an open or a
  listing becomes `STATUS_ACCESS_DENIED`, and it is never cached as absent.
- **Interpretations recorded for review:** these readings go slightly beyond the criteria'
  wording.
  - The first call after a drop also fails within 1 s (ADR 0002 decision 5, CONN-2).
  - Calls that arrive while a retry attempt is still hanging fail within 1 s.
  - CONN-11's "one attempt in progress per server" covers owners of different accounts on
    the same host and port.
  - Retry waits are at least 1 s, never shrink, end longer than they start, and never
    exceed 30 s.
- **Adding members:** if the implementation needs more `ISftpConnection` members (write,
  rename, delete and so on), add them as default interface members, or the test fakes stop
  compiling. Changing the fakes means changing the tests, which needs human review.

Not covered by these tests (live gap): CONN-1's full battery count and 64 MiB copy, CONN-2
under a real `ufw limit`, CONN-3's timings on the test link, and CONN-4. These stay
conformance-harness checks. The isolated round-trip counts in CONN-3 count one request per
call on the fake (stat, listing or open), not SFTP packets. Write paths are not exercised.
They belong to the transfer-speed spec and to live CONN-1.

**Planned red.** In the shared checkout, `dotnet build tests/DriveLink.Import.Tests -c Release`
fails with CS0246 only, for the missing `ISftpConnectionFactory`, `ISftpConnection`,
`SftpConnectionOwner` and `SftpConnectionRegistry`. Like the listing tests before their
seam existed, this stops the whole test project from compiling, so the isolated test stage
of `scripts/check.ps1` fails until the seams exist. A scratch copy (not the repository) was
used for two checks:

- With probe seams that keep today's behaviour (a pool of 8 per mount plus overflow
  connections, a separate monitor, no sharing, no fail-fast, no automatic reconnect),
  25 tests fail for the intended reasons and 6 pass. The 6 that pass are the CONN-6 cases,
  the CONN-9 file case and the CONN-8 verifier case.
- With a throwaway reference implementation, all 31 pass, three runs in a row.

Two failures today are real findings:

- Listing an unreadable folder returns `STATUS_UNEXPECTED_IO_ERROR`.
- A lookup whose stat is denied returns not found and is cached as absent.

So CONN-9 is not fully preserved today, and its fix belongs with CONN-5's.

## Build result

Built on 2026-12-20 under ADR 0002 (revision 2). Nothing is committed.

- `Services/SftpConnectionOwner.cs` (new): the seams (`ISftpConnection`, `ISftpConnectionFactory`,
  `SftpConnectionState`), `SftpConnectionRegistry` and `SftpConnectionOwner`. The registry gives one
  owner per server, port, account and credential. The pinned host-key fingerprint is also part of the
  key, so mounts that pin different keys never share. It compares stored values as opaque strings and
  decrypts nothing. Attempts to one server and port pass a per-server gate, one at a time, across
  accounts. An owner holds at most 3 connections. It fills them one after another when the first
  mount connects, never in response to load. The last release closes them. Lookups and listings
  prefer the first connection; file handles, reads and write-behind handles rotate over the other two.
- Fail fast: with no healthy connection, a caller gets `SftpConnectionUnavailableException` at once and
  never waits for an attempt. A connection whose request fails with a connection error or an operation
  timeout is taken out of use. A lost connection is reopened at once. After a failed attempt the owner
  retries after 2, 5, 15, then every 30 s, on `TimeProvider`. `ReconnectNow()` retries at once, and so does
  the app's Reconnect button, through `SftpFileSystem.RetryConnectionNow`. A health check every 20 s
  probes each open connection; it replaces the separate monitor connection.
- Host keys: one handler in the owner checks every connection, at mount and on every reconnect, with
  `HostKeyPolicy`: SHA256 normalisation, refusal on mismatch, pinned value unchanged, first use only
  when nothing is pinned. `Services/SshNetSftpConnection.cs` (new) is the production factory: it
  refuses to connect without a handler and attaches the handler before `ConnectAsync`. It is now the
  only `new SftpClient(` in the mount path. **Security review needed:** host-key verification moved out
  of `SftpFileSystem.cs`.
- `Services/SftpFileSystem.cs`: every callback gets its session from the owner. `FileContext` holds an
  SFTP handle, not a connection. After a lost connection the handle is reopened only if nothing was
  written through it. `GetSecurityByName` caches only `SftpPathNotFoundException` as absent. Permission
  denied returns `STATUS_ACCESS_DENIED`, a timeout `STATUS_IO_TIMEOUT`, and a lost or unavailable
  connection `STATUS_CONNECTION_DISCONNECTED`; none is cached. Other server errors on a lookup now
  return `STATUS_UNEXPECTED_IO_ERROR`, uncached; before, they returned not found and were cached.
  `GetFileInfo` maps errors the same way instead of always returning not found. `ExceptionHandler` is
  overridden with the same mapping, so a denied listing is access denied (it was
  `STATUS_UNEXPECTED_IO_ERROR`). New constructor:
  `SftpFileSystem(ConnectionProfile, bool, SftpConnectionOwner)`. The listing seam is unchanged.
- `Services/SftpWriteBehind.cs`: the pool constructor and per-worker pool leases are gone. Workers still
  use up to 8 handles, opened on the shared connections. `Services/SftpClientPool.cs` is deleted, and
  with it the overflow connections.
- `Services/MountService.cs`, `ViewModels/MainViewModel.cs`, `ViewModels/ConnectionViewModel.cs`,
  `Models/MountState.cs`, `Views/MainWindow.xaml`: the existing "connection lost" state now means
  reconnecting. The status reads "Reconnecting…" and returns to Connected by itself. On a drive that is
  still mounted, Reconnect retries at once and shows the failure if that retry fails, including the
  host-key mismatch warning. State events reach the view models from a background thread, as before;
  no new UI-thread work.
- Logging: only the process-wide registry writes to the application log (`ConnectionLost`,
  `ConnectionRestored`, `ConnectionAttemptFailed`, `HostKeyMismatch`). The registries the isolated tests
  build write nothing to the person's log folder. No secret, blob or key content is logged.

Commands and results (2026-12-20, SDK 10.0.405):

- `dotnet build tests\DriveLink.Import.Tests -c Release`: 0 errors (was CS0246). The only warnings are
  xUnit analyzer warnings in the test files.
- `dotnet test tests\DriveLink.Import.Tests -c Release`: 208 passed, 0 failed, 0 skipped (177 existing
  plus 31 `ConnectionBudgetTests`), four runs in a row.
- `pwsh -NoProfile -File .\scripts\check.ps1`: exit 1, as designed. Isolated tests PASS (found=208
  ran=208 failed=0 skipped=0). The C# style stage still fails, on findings that were already there:
  application whitespace went from 595 to 578 findings and style from 198 to 187, none on a changed
  line. **New failure:** the `scripts/test-sshnet-security.ps1` case "Tested policy is consumed by
  mount/monitor and diagnostic callbacks". It reads `SftpFileSystem.cs` as text, looking for the
  host-key handler and its two attachments (pool and monitor), which ADR 0002 removed. The check was
  not changed: it is a security sensor, and pointing it at the owner and factory needs the person's review.
- Conformance harness: built by `check.ps1`, not run.

Follow-up, 2026-12-20, approved by the person in chat ("Approve both"):

- The security case was renamed "Tested policy is consumed by mount connection owner and diagnostic
  callbacks". It now checks:
  - `SftpConnectionOwner.cs` applies the tested policy result to `CanTrust`, and keeps first-use
    saving.
  - The owner passes its callback to every `_factory.Connect`.
  - `SshNetSftpConnection.cs` attaches exactly one host-key handler and refuses a null callback.
  - `SftpClient` is constructed only in that factory and `ConnectionTestService.cs`.
  - That factory is the only `ISftpConnectionFactory` in `Services`.
  - The diagnostic path never overwrites stored trust.

  `scripts/test-sshnet-security.ps1`: total=21 failed=0.
- Supporting test (not an acceptance test): `tests/DriveLink.Import.Tests/SharedTrustOnFirstUseTests.cs`.
  When two unpinned drives share connections, the drive that joins later records the fingerprint the
  shared connections learned. The behaviour was already in `SftpFileSystem.Connect`. With that line
  removed, the test failed as intended (expected the fingerprint, got null). With it restored, it passed.
- `pwsh -NoProfile -File .\scripts\check.ps1`: exit 1, as designed. Isolated tests found=209 ran=209
  failed=0 skipped=0. SSH.NET security fixtures pass. The failed or unavailable stages dropped to 9.
  The C# style stage fails only on findings that were already there.

Live run, 2026-12-20: the person ran the conformance harness, full battery plus browsing tests,
against the test droplet with `ufw limit` on. **18 passed, 0 failed.**
- CONN-2: no call waited for a connection attempt.
- CONN-3: with 24 files open, lookup 124 ms, probe 124 ms, listing call 309 ms.
- CONN-1 is not settled: the counter showed at most 5 open, but it also counts the harness's
  direct client and any other SSH session from the machine. It stayed flat with 0 new connections
  during the tests.

Details are in the [ADR 0002 evidence](../evidence/0002-shared-sftp-sessions.md). The list below
stays open except where this run covered it.
Not verified. These live checks are open for the person, run with the conformance harness's
connection counter against the test droplet with `ufw limit` left on:

- CONN-1: the full battery, the browsing tests and a 64 MiB copy never have more than 3 connections
  open to the server and open no more than 3 in total.
- CONN-2: the same workload after a 30 s quiet period, with no call waiting for a refused connection.
- CONN-3 timings: the held-files tests (24 files open), with lookup and probe within about 125 ms and
  listing within about 375 ms.
- CONN-4: browsing during a 64 MiB copy (another folder listed, a file in it looked up), each within 1 s.
- CONN-10: two drives of the same server and account connected together and browsed, with at most 3
  connections in total.
- Optional: CONN-5, CONN-7 and CONN-11, by blocking the port on a disposable server. The drive should
  show "Reconnecting…" and recover by itself.

Also not covered: write paths over the shared connections (write-behind, create, rename, delete)
beyond compiling; real SSH.NET behaviour on a silent drop; how Explorer reacts to the chosen statuses;
WinFsp mounting, the UI and DPAPI.

## Requirement trace

| Requirement | Criterion | Tests | Implementation revision | Verification evidence |
|---|---|---|---|---|
| Fixed, small connection count | CONN-1, CONN-2 | harness connection counter (live); isolated ownership: `ConnectionBudgetTests.SixtyFourConcurrentLookupsAndReadsNeverOpenMoreThanThreeConnections` | Built 2026-12-20, uncommitted | 2026-12-19: 11 open at once; 16 writes waited 15 s. 2026-12-20: isolated ownership passes; live not rerun |
| Shared connections | CONN-3, CONN-4 | harness `Browsing.LookupsWhileFilesOpen` (live); isolated: `ConnectionBudgetTests.TwentyFourHeldOpenFiles…` | Built 2026-12-20, uncommitted | 2026-12-19: stalls from file 8, folder reported missing. 2026-12-20: isolated test passes; live CONN-3 and CONN-4 not rerun |
| Honest connection errors | CONN-5, CONN-7 | `ConnectionBudgetTests` CONN-5 (2 theories × 3 outages), CONN-7 (theory × 2 outages) | Built 2026-12-20, uncommitted | 2026-12-19: 7 battery tests failed after a 15 s lookup was cached as not found. 2026-12-20: isolated tests pass |
| Shared per server, self-healing (v2) | CONN-10, CONN-11 | `ConnectionBudgetTests` CONN-10 (3 tests), CONN-11 (4 tests) | Built 2026-12-20, uncommitted | Before: each mount had its own pool and Reconnect was manual. 2026-12-20: isolated tests pass; live CONN-10 not run |
| Preserved behavior | CONN-6, CONN-8, CONN-9 | existing host-key tests; `ConnectionBudgetTests` CONN-6 (4 cases), CONN-8 (3), CONN-9 (3) | Built 2026-12-20, uncommitted | 2026-12-20: isolated tests pass; both CONN-9 findings (denied listing, denied stat) fixed |

## Open questions

- **Resolved, default accepted:** Confirm the budget: at most **3** connections per mount including the
  monitor. Alternative: 2, folding the monitor into a shared connection.
- **Resolved, default accepted:** Confirm CONN-7's fail-fast window (proposed 10 s) and that the drive
  still waits for the person's Reconnect. **Superseded 2026-12-20** by the person's answer
  "Retry with backoff" (CONN-7 v2, CONN-11).
- **Resolved 2026-12-20:** the budget is per server and account, not per mount (person's answer
  "Share per server"; CONN-1 v2, CONN-10).
- **Resolved, default accepted:** Which error status should "server unreachable" return to Windows?
  Proposed: a network status (for example `STATUS_NETWORK_UNREACHABLE` or
  `STATUS_CONNECTION_DISCONNECTED`), chosen by testing what Explorer shows.
- **Resolved, default accepted:** Record a Proposed ADR for "concurrent operations share a small fixed
  set of SFTP sessions" before planning? Proposed default: yes.
- **Resolved, default accepted:** Add the proposed threat above to `docs/security.md`? Proposed default:
  yes, after review.

## Decisions this touches

ADR 0001 (baseline). [ADR 0002](../adr/0002-mount-operations-share-a-small-fixed-set-of-sftp-sessions.md), Accepted (revision 2) on 2026-12-20; planning may build on it.
