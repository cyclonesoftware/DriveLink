# 0002. Mount operations share a small, fixed set of SFTP sessions

- **Status:** Accepted, revision 2, 2026-12-20
- **Date:** 2026-12-19
- **Deciders:** person directing the work (owner of DriveLink)
- **Topics:** connection model, availability, SSH.NET usage, file transport
- **Recording:** the person accepted the default "record a Proposed ADR" for the
  [connection-budget spec](../specs/sftp-connection-budget.md) on 2026-12-19 ("Accept the
  defaults"). That authorises this record as Proposed only; it is not acceptance.
- **Revision 2, 2026-12-20:** decisions 1, 3 and 5 revised after the agent's review and probe
  tests 9 to 11. The person chose, in answers to the agent's questions on 2026-12-20: "Share per
  server", "Retry with backoff", and "Accept for now" (the slower arbitrary-offset writes).
- **Accepted:** by the person, in chat on 2026-12-20, after reviewing revision 2: "Accept and
  agree". Decision text is frozen from here; later evidence goes in the evidence record, and
  changes need an amending or superseding ADR.

## Context

- DriveLink gets concurrency by opening more SSH connections: up to 8 pooled connections
  created on demand, an extra overflow connection for every lease while all 8 are busy, a
  pooled lease held by every open file that reads or writes, up to 8 more leases per file being
  written (write-behind), and a dedicated monitor connection.
- Many servers limit new SSH connections. The test droplet's `ufw limit` (Ubuntu's and
  DigitalOcean's recommended setup) rejects a 6th new connection from one source within
  30 seconds; Windows then waits DriveLink's 15 s connect timeout. Intrusion tools such as
  fail2ban can also ban an address that opens connections in bursts.
- Measured 2026-12-19 ([evidence](../evidence/sftp-performance-baseline-2026-12-19.md)):
  11 connections open at once; 16 of 64 one-MiB writes waited about 15 s each; lookups that
  timed out were cached as "not found", so test folders vanished mid-run.
- One SSH.NET 2026.0.0 connection moved 64 MiB at about 10 MiB/s each way using its public
  pipelined upload and download, so throughput does not require more connections.
- SFTP allows many outstanding requests on one session; a new connection costs about 2 s on
  the test server even when allowed.
- Probe, 2026-12-20, one connection: 64 KiB writes handed over one at a time and drained by
  public `UploadFile` reached 10.57 MiB/s. Public `SftpFileStream` writes wait for each
  acknowledgement, so writes at arbitrary offsets reach about 0.33 MiB/s per handle: 1.32 MiB/s
  with 4 handles and 2.62 MiB/s with 8 sharing the connection. `UploadFile` cannot write at an
  offset.
- Several drives can point at the same server. If each mount had its own 3 connections, three
  drives connecting automatically at sign-in would open 9 at once and trip the same limit.

## Decision

1. All mounts of the same server, port and account (the same credentials) share one set of at
   most **3** SSH connections, the monitor included. They are opened when the first such mount
   starts or on first need, are never added in response to load, and close when the last such
   mount stops.
2. File handles, write queues, lookups and listings do not own a connection. They share those
   connections and run concurrently over them; several SFTP handles may share one connection.
3. Speed never comes from additional connections. A file written from its start to its end is
   sent as one pipelined upload with several writes outstanding. Writes at arbitrary offsets use
   several handles in parallel over the shared connections and are accepted as slower (about
   2.6 MiB/s with 8 handles on the test link).
4. Every connection, including any opened after mount, uses the same host-key verification
   (SSHNET-SEC-2).
5. When a connection cannot be opened or is lost, operations report a connection error and
   fail quickly. DriveLink then retries by itself, one connection attempt at a time per server,
   with growing waits between attempts (for example 2, 5, 15, then every 30 s), and the drive
   recovers without the person's action once the server answers. It never opens replacement
   connections in a burst. The Reconnect action stays available and retries at once.
6. Only public SSH.NET APIs are used. Needing non-public APIs requires an amending ADR.

## Consequences

- Easier: works under common server connection limits, including several drives on one server;
  predictable server load; no 15 s stalls from connection attempts; one place verifies host
  keys; a dropped connection heals by itself.
- Harder: concurrent callers contend for shared sessions, so one long transfer must not block
  browsing (connection-budget criterion CONN-4); sequential write speed now depends on
  a streamed upload, and a writer that stops being sequential must switch to handles without
  losing or reordering data ([transfer-speed spec](../specs/sftp-pipelined-io.md)); writes at
  arbitrary offsets stay slower than sequential ones; drives of one server are coupled, so a
  lost connection affects all of them; the existing write-behind design and its tests change.
- Revisit decision 3 if real use shows arbitrary-offset writes need to be faster; that would
  need non-public SSH.NET APIs and therefore an amending ADR (decision 6).
- Rules once accepted: CONN-1 and CONN-2 in the connection-budget spec, checked by the
  conformance harness's connection counter against a rate-limited server. No automated check
  enforces this in `scripts/check.ps1`; isolated tests cover connection ownership.
- Reversing it later would mean reintroducing per-handle connections and their failure modes.

## Evidence

[Evidence record for ADR 0002](../evidence/0002-shared-sftp-sessions.md)
