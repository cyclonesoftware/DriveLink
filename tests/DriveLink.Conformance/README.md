# DriveLink conformance harness

Mounts a real SFTP server through the actual `SftpFileSystem` + WinFsp stack and runs a
battery of filesystem operations against the mounted drive letter using ordinary
`System.IO` APIs — the same path Explorer and applications take.

This is how we catch **WinFsp-contract regressions** (overwrite/merge, rename-replace,
read-past-EOF, truncate, random-access writes) and verify **large-copy throughput**
before shipping. The app also has isolated importer tests; those do not cover mounting.

## Requirements

- Windows with **WinFsp installed** (same prerequisite as running DriveLink itself).
- .NET SDK 10.0.405 or newer 10.0 SDK, matching the app pin; see [local SDK setup](../../docs/plans/net10-migration.md#using-the-verified-local-sdk).
- A reachable SFTP server — either your own test box, or the throwaway one below.

## Quick start (throwaway server via Docker)

```powershell
cd tests\DriveLink.Conformance
docker compose up -d

$env:DRIVELINK_TEST_HOST   = "localhost"
$env:DRIVELINK_TEST_PORT   = "2222"
$env:DRIVELINK_TEST_USER   = "tester"
$env:DRIVELINK_TEST_PASS   = "testpass"
$env:DRIVELINK_TEST_REMOTE = "/upload"

dotnet run -c Release --project .

docker compose down -v
```

## Against your own SFTP server (e.g. the Tailscale test box)

```powershell
$env:DRIVELINK_TEST_HOST   = "your-host"        # or Tailscale name/IP
$env:DRIVELINK_TEST_USER   = "you"
$env:DRIVELINK_TEST_PASS   = "secret"           # or use a key (below)
$env:DRIVELINK_TEST_REMOTE = "/home/you/drivelink-test"
$env:DRIVELINK_TEST_LARGE_MB = "256"            # bigger file = better throughput signal
dotnet run -c Release --project .
```

Key auth instead of a password:

```powershell
$env:DRIVELINK_TEST_KEY     = "C:\Users\you\.ssh\id_ed25519"   # OpenSSH format
$env:DRIVELINK_TEST_KEYPASS = "passphrase-if-any"
```

## Environment variables

| Variable | Required | Default | Meaning |
|---|---|---|---|
| `DRIVELINK_TEST_HOST` | yes | — | SFTP host |
| `DRIVELINK_TEST_USER` | yes | — | SFTP username |
| `DRIVELINK_TEST_PASS` | one of PASS/KEY | — | password |
| `DRIVELINK_TEST_KEY` | one of PASS/KEY | — | path to an OpenSSH private key |
| `DRIVELINK_TEST_KEYPASS` | no | — | key passphrase |
| `DRIVELINK_TEST_PORT` | no | `22` | SFTP port |
| `DRIVELINK_TEST_REMOTE` | no | `/` | remote root the mount maps to (must be writable) |
| `DRIVELINK_TEST_DRIVE` | no | first free, Z→F | drive letter to mount |
| `DRIVELINK_TEST_LARGE_MB` | no | `64` | size of the throughput test file |

## What it checks

- small file write/read roundtrip
- **large file write/read roundtrip + throughput** (SHA-256 verified end-to-end; prints MB/s)
- overwrite an existing file with different content/size
- **copy a directory onto an existing directory (merge)** — the reported overwrite bug
- random-access rewrite (seek + overwrite middle of a file)
- append
- truncate (grow and shrink via `SetLength`)
- rename file
- move with overwrite (rename-replace)
- read past EOF returns 0
- delete file and directory

Exit code is the number of failed tests (`0` = all passed). The harness creates a unique
`drivelink-conformance-<guid>` folder under the remote root and deletes it on the way out.

## Notes

- The large-file test is the throughput check. On a latency-bound link (remote/VPN) the
  write rate should now approach the link's raw bandwidth thanks to the async write-behind
  engine; before that change a single synchronous write stream capped it far below.
- Mounting is a user-mode WinFsp operation and does not require admin, but the driver must
  be installed. If the mount fails with `0xC0000034`/`not installed`, install WinFsp.
- This project references the app source at the repository root via a project reference.
