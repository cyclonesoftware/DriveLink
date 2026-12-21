# Automated testing plan: functional, fault, performance and soak

- **Status:** Proposed, 2026-12-19. Not yet agreed. Several layers need new test-only
  tools (Toxiproxy, FlaUI, Windows OpenSSH Server on runners). AGENTS.md requires
  discussing new external dependencies first, so each one is marked below for a decision.
- **Scope:** the DriveLink desktop app, MSI/bundle and deployment assets in this
  repository. Licensing is out of scope.

## Why

Today's automated evidence is narrow. `scripts/check.ps1` builds the app, runs 153
isolated xUnit tests (importer, SSH.NET security, write-behind, configuration trust)
and checks syntax and style. Nothing automated mounts a drive, talks to an SFTP
server, measures throughput, runs for hours, or installs the MSI. The conformance
harness (`tests/DriveLink.Conformance`) covers the WinFsp contract, but people run
it by hand. The 2026-12-19 review found a data-loss bug that only appears on slow or
failing links during long copies, which is exactly what this plan has to catch.

## Principles

- Synthetic data and disposable servers only. Keys and passwords are generated per
  run, and nothing touches production hosts or users' real configuration.
- Every check reports found, ran, failed and skipped counts. A missing environment
  (no WinFsp, no server) is reported as **unavailable**, never as passed.
- Data correctness is checked end to end with SHA-256, not inferred from exit codes.
- Performance and soak results are stored as JSON beside a committed baseline, so a
  regression is a diff and not an opinion.
- Tests do not retry silently. Any rerun is reported, and a flaky test is a defect.

## Layers

| Layer | What runs | Where | When |
|---|---|---|---|
| L0 Static gates | Build, style, full-graph vulnerability audit, publish runtime floor, MSI build | Any Windows runner | Every PR |
| L1 Isolated tests | xUnit with fakes; no network or WinFsp | Any Windows runner | Every PR |
| L2 SFTP integration | Real SSH/SFTP server, no WinFsp | Windows runner + local sshd | Every PR (fast set) |
| L3 Mount end-to-end | WinFsp mount driven by Win32 file APIs | Windows runner with WinFsp | Every merge to master, nightly |
| L4 Fault injection | L2/L3 through a network proxy that adds faults | Windows runner + Toxiproxy | Nightly |
| L5 Performance | Fixed workloads on fixed network profiles | Dedicated self-hosted machine | Nightly smoke, weekly full |
| L6 Soak | Mixed workload for 2 h, 24 h or 72 h with periodic faults | Dedicated self-hosted machine | Nightly 2 h, weekly 24 h, release 72 h |
| L7 Installer | MSI/bundle install, upgrade, uninstall, policy | Disposable Windows VMs | Release candidates |
| L8 UI smoke | Main window, add/connect/disconnect, tray | Windows runner with a desktop session | Nightly |

### L0: static gates

Already present: build, C# style, the narrow SSH.NET audit, XML/JSON syntax.

Add:
1. **Full-graph vulnerability gate.** `dotnet list package --vulnerable
   --include-transitive` for the app, tests and harness, run against fresh feed data.
   Any high or critical finding fails. This would have caught System.Text.Json 10.0.3,
   which the SSH.NET-only gate missed.
2. **Bundled runtime floor.** A self-contained publish into scratch. The step asserts
   that the publish guard passed and that `System.Text.Json.dll` reports 10.0.16 or later.
3. **MSI and bundle build.** Build both WiX projects. Use WiX's ICE validation as the
   schema check for `Package.wxs`, including the new locked `ProgramData` folder.
4. **ADMX/ADML validation** against the Microsoft schema, not just XML syntax.

### L1: isolated tests (extend the existing project)

Existing: importer, private-key formats, host-key policy, log redaction, write-behind
WB-1 to WB-5, configuration trust CFG-1 to CFG-5.

Add, each needing only small behaviour-preserving seams:
- **SftpFileSystem callbacks against a fake SFTP session.** Introduce an internal
  `ISftpSession` over the few `SftpClient` calls used. Tests cover: Create collision
  versus new file; Overwrite truncation; constrained and append writes; read past
  EOF; read-only mounts refusing every mutating callback; dot-file hiding; Cleanup
  completing write-behind and raising `DeferredWriteFailed` (WB-6); and rename-replace
  never deleting the destination when the rename cannot succeed.
- **Configuration precedence.** Group Policy, the signed managed configuration and
  user settings, using an injected registry reader and HTTP handler. This needs no real
  HKLM. Unit coverage is in docs/specs/signed-managed-configuration.md.
- **User config durability.** Atomic save (temp file and replace) and refusing to
  overwrite an unreadable config. Both are in the review's lower-priority notes.
- **ViewModels.** Connect, Reconnect, Ask-at-connect and Duplicate flows with a fake
  MountService.

### L2: SFTP integration (no WinFsp)

Server options, in order of preference for CI:
- **Windows OpenSSH Server** on the Windows runner itself: an optional Windows
  feature, no containers needed. *Decision needed:* enabling it on hosted runners.
- **atmoz/sftp or linuxserver/openssh-server** containers on a self-hosted Linux host
  or WSL2 (hosted Windows runners cannot run Linux containers).

Tests:
- Password, and key authentication with PEM, OpenSSH and PPK v2/v3, plus passphrase
  refusal on a live handshake.
- **Host-key trust on every path** (pool, monitor, diagnostics): first use pins the
  key; a second server with a different key is refused and the pinned value is kept.
- **SftpWriteBehind against a real server:** 1 GiB of random data, SHA-256 verified,
  with 1, 4 and 8 workers.
- Pool behaviour: idle reuse, overflow connections, disposal, and no leaked sessions
  (count server-side sessions before and after).

### L3: mount end-to-end (WinFsp)

Turn the conformance harness into a CI job that produces TRX and the same counts as
`check.ps1`. Install WinFsp silently on the runner first; that MSI is already
downloaded and hash-checked by the bundle build.

Keep the existing 11 checks and add:
- `CopyFileEx` of 1 GiB and of 5,000 small files, verified with SHA-256 (Explorer's
  own path).
- The Office save pattern: write a temp file, rename the original to a backup, then
  rename-replace the temp file over the original.
- Memory-mapped write (constrained I/O) and append-only handles.
- A read-only mount refuses create, write, rename, delete, truncate and timestamp
  changes with access denied.
- **Deferred-write failure (WB-6):** stop the server or fill its disk during the last
  blocks of a copy. Assert that `CloseHandle` completes, `DeferredWriteFailed` is
  logged, the tray event fires, and the process stays alive.
- Connection lost and Reconnect: drop the server, assert the "connection lost" state,
  restore it, reconnect, and confirm data written before the drop is intact.
- Unmount while files are open: no hang longer than the stall timeout, and no crash.

### L4: fault injection

Use **Toxiproxy** (a single Windows binary, MIT licence; *decision needed*) between
DriveLink and sshd. Each scenario runs a copy, verifies the result, and asserts the
user-visible outcome:

| Fault | Expected outcome |
|---|---|
| 300 ms latency, 2 Mbit/s bandwidth | Copy completes and the hash matches; the drain takes longer than the old 30 s cut-off without failing |
| Connection blackholed mid-copy | Writes fail within the operation timeout plus 15 s; failure is surfaced; no crash |
| TCP reset mid-copy | Failure is surfaced on the next write or at close; no truncated file is reported as successful |
| Server disk full (small tmpfs or quota) | Deferred failure reported, naming the file |
| Permission denied on target folder | Access denied returned to the caller, not an I/O error |
| Server restarts with a new host key | Mount refused with the mismatch message; the pinned key is unchanged |

### L5: performance

Run on a dedicated machine (*decision needed:* self-hosted runner) so numbers are
comparable. Network profiles come from Toxiproxy: **LAN** (0 ms, unlimited),
**WAN** (30 ms, 50 Mbit/s), **VPN** (80 ms, 10 Mbit/s).

| Workload | Metric |
|---|---|
| Sequential write, 1 GiB | MB/s, p50 and p95 per-write latency |
| Sequential read, 1 GiB | MB/s |
| 1,000 files of 4 KiB, create and write | Files per second |
| List a directory of 10,000 entries (cold and warm cache) | Seconds |
| Explorer-style metadata storm (GetSecurityByName and Open/Close on 2,000 entries) | Calls per second, SFTP round-trips |
| Mount time | Seconds from MountAsync to first directory listing |
| Resources during each run | CPU %, private bytes, handle and thread count, SSH sessions |

Method: one warm-up run plus five measured runs; report the median and spread. A
result more than 15% worse than the committed baseline median fails nightly, and more
than 10% fails a release. Baselines change only in a reviewed commit that gives the
reason. Results are written to `.dotnet-home/perf/<run>/results.json`.

### L6: soak

One long-running process mounts two drives (read-write and read-only) and runs a
seeded, mixed workload:

- Copy loop: large and small files written, read back and hash-verified, then deleted.
- Random reads, renames, rename-replace, truncates and directory listings.
- Four concurrent writers on separate files, plus one Explorer-style metadata scanner.
- Faults every 30 minutes, rotating through: 60 s blackhole, TCP reset, a latency
  spike, and an sshd restart. Reconnect is triggered programmatically after each
  connection loss.

Durations: 2 h nightly, 24 h weekly, 72 h for a release candidate.

Pass criteria:
- **Zero** data mismatches, crashes or unhandled exceptions.
- Every injected fault that hits an in-flight write is reported (log and event), and
  no file is left truncated without a report.
- After a 30-minute warm-up, private bytes grow less than 20 MB per hour, and handle
  and thread counts stay within ±10% of their warm-up level.
- Server-side SSH sessions return to the pool size within 2 minutes of the end of
  each fault.
- Log files rotate and stay within the retention settings.

Samples are taken every 60 s: counters, sessions, queue depth, and the ArrayPool
bytes rented. They go to a CSV that the run summary charts.

### L7: installer

On disposable VMs (Windows 10 22H2, Windows 11 24H2, Server 2022 and 2025):
- Install, upgrade from 2026.06.26, repair and uninstall, silently and interactively.
- Assert that `%ProgramData%\DriveLink` exists, is owned by Administrators, has the
  protected DACL, and survives uninstall when it contains `system.json`.
- Apply ADMX policies and a signed managed configuration; assert its connections
  appear in the app, and that the MSI properties CONFIGURL and CONFIGSIGNINGKEYS are
  written.
- A standard user plants an unsigned or wrongly signed `system.json`; the other
  user's app ignores it and logs `ManagedConfigRejected`.

### L8: UI smoke

**FlaUI** (MIT; *decision needed*) drives the WPF window: add a connection, connect,
open the drive, disconnect, edit and delete. It also checks the tray menu and that
the About window still shows the WinFsp notice and link.

## Gates

| Gate | Required to pass |
|---|---|
| Pull request | L0, L1, L2 fast set |
| Merge to master | Plus L3 |
| Nightly | Plus L4, L5 smoke (WAN profile), L6 2 h, L8 |
| Weekly | Plus L5 full and L6 24 h |
| Release candidate | Everything, including L6 72 h and L7 on all four Windows versions |

A gate whose environment is unavailable fails as **unavailable** instead of passing.

## Rollout

1. **L0 additions** (vulnerability gate, runtime floor, MSI build). These are small
   check-script changes, so they need human review of security/CI enforcement.
2. **L3 in CI.** Run the conformance harness with WinFsp and Windows OpenSSH on a
   hosted runner, producing TRX and counts. This adds the deferred-write and
   read-only cases.
3. **L1 seams** (`ISftpSession`, an injected registry reader and HTTP handler) and the
   callback tests. Each seam is a behaviour-preserving refactor with before/after
   test results.
4. **Toxiproxy-based L4**, then **L5** on a self-hosted machine with committed baselines.
5. **L6 soak harness** (2 h first, then 24 h and 72 h) and **L7** VMs before a 1.0
   release.

Each step gets its own spec with criteria, and its acceptance tests are written in a
separate context.

## Decisions needed from a person

- Test-only tools: Toxiproxy, FlaUI, Windows OpenSSH Server on runners, and a
  self-hosted performance and soak machine (hardware, isolation, who maintains it).
- CI host. The repository is not public yet (licence decided: AGPL-3.0); the hosting
  decision is pending.
- Performance thresholds (15% nightly, 10% release) and soak limits (20 MB per hour).
