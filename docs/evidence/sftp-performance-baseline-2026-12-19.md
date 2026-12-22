# Evidence: SFTP mount performance and correctness baseline, 2026-12-19

Measurements that the four mount specs cite:
[directory listing](../specs/directory-listing-completeness.md),
[connection budget](../specs/sftp-connection-budget.md),
[transfer speed](../specs/sftp-pipelined-io.md) and
[browsing speed](../specs/browsing-latency.md).

## Environment

- Client: the person's Windows 11 machine with WinFsp, application revision `a27434c`
  plus uncommitted diagnostic changes (throughput probe, harness timing wrapper and
  browsing tests) on branch `claude/beta-blockers`.
- Server: disposable DigitalOcean droplet (1 vCPU, 512 MB, single disk), OpenSSH,
  remote directory `/tmp/test`. Round trip about 62 ms (harness single-round-trip
  calls) to 72 ms (ping).
- Server firewall (person's `ufw status verbose` / `iptables -S`): `22/tcp LIMIT IN`,
  i.e. a 6th new connection to port 22 from one source within 30 seconds is rejected
  with ICMP port-unreachable. Windows retries the connection attempt instead of failing,
  so the client waits for its own connect timeout. sshd: `maxstartups 10:30:100`,
  `maxsessions 10`; fail2ban had no current bans.
- Agent did not run any live command; every live result below was run and pasted by
  the person.

## OpenSSH reference (5035 KB file)

| Command | Rate |
|---|---|
| `scp` upload | 6.3 MB/s |
| `sftp put` | 6.3 MB/s |
| `sftp get` | 6.1 MB/s |

Each finished in under a second, so these are indicative. OpenSSH "MB" is MiB.

## SSH.NET 2026.0.0 alone, no WinFsp (`tests/DriveLink.ThroughputProbe`, 64 MiB)

Two runs, consistent. Connect (TCP, key exchange, auth) about 2.0 s; cipher
aes128-ctr / hmac-sha2-256. All transfers matched SHA-256.

| Transfer | MiB/s |
|---|---|
| `UploadFile` (pipelined) | 9.95–10.01 |
| `DownloadFile` (pipelined) | 9.84–9.85 |
| One `SftpFileStream`, sequential 64 KiB writes | 0.50 |
| One `SftpFileStream`, sequential reads | 9.96 |
| Same, Seek before every read | 9.93–9.96 |
| Same, handle opened ReadWrite | 9.93 |
| DriveLink's 256 KiB prefetch pattern (backward seek, 64 KiB used) | 9.94 |
| Prefetch pattern on a ReadWrite handle | 9.94 |

Conclusion: SSH.NET can move about 10 MiB/s each way over one connection. A single
stream's writes wait for each acknowledgement (0.50 MiB/s). Seeks, ReadWrite handles and
the prefetch access pattern do not by themselves slow SSH.NET reads when the caller
keeps reading until its buffer is full.

### Added 2026-12-20: writes on one connection (probe tests 9 to 11)

Third run, same server and settings, run by the person; tests 1 to 8 repeated the figures above
(UploadFile 10.03, DownloadFile 9.83, single-stream write 0.50, reads 9.90–9.95). Every test uses
the probe's one SSH connection. Write time excludes the verifying download.

| Transfer | MiB/s |
|---|---|
| 64 KiB writes handed over one at a time into a 4 MiB queue drained by `UploadFile` | 10.57 |
| 4 `SftpFileStream` handles, interleaved 64 KiB chunks in parallel | 1.32 |
| 8 handles, same | 2.62 |

Conclusion: a sequential writer reaches full link speed on one connection through the public
`UploadFile` (which keeps several writes outstanding). Writes at arbitrary offsets only go as
fast as the number of handles waiting in parallel, about 0.33 MiB/s per handle here, because a
public `SftpFileStream` write waits for its acknowledgement. `UploadFile` cannot write at an
offset, so it covers files written from the start to the end only.

## Mounted drive (`tests/DriveLink.Conformance`, timing wrapper)

### Full battery, 64 MiB large file

- Large file: write 0.28 MB/s, read 0.50 MB/s; SHA-256 matched.
- Write phase: 64 `Write` calls of 1 MiB; 48 returned in ~0 ms, 16 took ~15,000 ms.
  `GetSecurityByName` 7 calls over 1 s (max 15,015 ms). 15 s is the default
  `ConnectionTimeoutSeconds`.
- Read phase: 2,049 `Read` calls; Windows asked for 512 KiB on average, DriveLink
  returned 32 KiB; p50 and p95 63 ms (one round trip each); 128.6 s of the read time.
- Small operations: `GetSecurityByName` miss 124 ms (2 round trips), `Create` ~250 ms,
  `Overwrite` 373 ms, `Cleanup` up to 63 ms.
- From the random-access test on, every `GetSecurityByName` for the test folder took
  ~15 s and the folder was reported missing: random-access, append, truncate, rename,
  rename-replace, read-past-EOF and delete all failed with "could not find" errors.
  Final result 4 passed, 8 failed (the 8th: the harness's own late seeding connection
  timed out with Windows error 10060).

### Browsing only (`DRIVELINK_TEST_ONLY=browse`)

- 2,000 empty files seeded over one direct SFTP connection in 23.4 s.
- Large-folder listing, cold and warm: **702 entries for 2,000 files: 1,346 missing,
  48 repeated, 0 unexpected.** First directory page 1,575 ms (63.9 KiB), six later
  pages ~4 KiB each.
- Tree walk, 7 levels of 50 files plus one subfolder: cold ~435 ms per level
  (listing ~311 ms, plus ~124 ms for one `GetSecurityByName` miss per level, mostly the
  `desktop.ini` probe); return visits 0 ms. Counts correct (51 or 50 entries per level).
- Holding files open: after 7 of 24 files were opened and read, `GetSecurityByName`
  p50 rose to 1,029 ms, then 15,003 ms; file 8 was reported not found. With those files
  open, a fresh stat, a missing-file probe and a listing each took ~15 s and the folder
  was reported missing. Connections opened 5, most open at once 11.

## Limits of this evidence

One server, one network path, one run per configuration (probe: two). No CPU or server-side
profiling. The SSH.NET probe used incompressible data and no WinFsp. The mount runs used
the harness's 15 s WinFsp cache timeouts. None of this was run by `scripts/check.ps1`.
