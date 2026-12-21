# Signed managed configuration: one secure channel for IT-managed settings

- **Size:** Large. Changes how managed configuration is read, verified and merged, plus
  the ADMX templates, installer properties, deployment guide and a signing tool.
- **Zone:** Red (trust of IT-managed configuration, connection targets and host-key
  fingerprints). No maintained risk-zone map exists; this is a scoped classification.
- **Status:** Agreed, version 2, 2026-12-21. Written by the agent at the person's
  request ("write the spec for the simplified config model ... as a security
  improvement and simplification"). The person agreed the criteria "as written" on
  2026-12-21, including the proposed answers to the decisions listed at the end.
- **Depends on:** the beta-blocker fixes on `claude/beta-blockers` (commit `a27434c`).
- **Existing deployments:** none. The person confirmed (2026-12-19) that DriveLink has
  run on only three machines, all their own. No migration, compatibility handling or
  legacy warnings are needed.

## Summary

DriveLink currently accepts IT-managed configuration from four places with three
different merge rules. Each place is trusted because of *where* it lives: a file
because of its folder's permissions, a URL because of TLS, and registry keys because
only administrators can write them.

This change makes trust depend on *who signed it* instead. All managed connections and
settings arrive as one **signed configuration document**. An administrator pins the
signing key once, through Group Policy or an installer property. The document can then
be delivered from any location IT already uses (an HTTPS server, a file share, or the
machine's `%ProgramData%` folder), and DriveLink verifies it the same way every time.

Supported ways to manage DriveLink after this change:

| Need | How |
|---|---|
| Push connections and settings to every PC | One signed document, published over HTTPS, on a file share, or in `%ProgramData%\DriveLink\system.json` |
| Point PCs at the document and pin its key | Group Policy (ADMX), or installer properties |
| Lock a setting so users and the document cannot change it | Group Policy (ADMX), as today |
| Branding | Unchanged |

The per-connection registry tree (`HKLM\SOFTWARE\DriveLink\Connections\{id}`) and
unsigned `system.json` files are replaced by the signed document. They are not read
after this change.

## Why

1. **Location-based trust is fragile.** The 2026-12-19 review found that any local user
   could plant `%ProgramData%\DriveLink\system.json` (fixed by an ownership check in
   `SystemConfigTrust`). The check is correct but depends on ACL details that are easy
   to get wrong when admins create the folder by other means.
2. **Remote configuration is only as trustworthy as its delivery path.**
   `SystemConfigService.MergeRemoteAsync` (`SystemConfigService.cs:164`) downloads and
   applies the document with a plain HTTPS request. Whoever controls that web server,
   its DNS name, its certificate, or a TLS-inspecting proxy can change every client's
   connections, including hosts and pinned host-key fingerprints. That could send users
   to a look-alike server where they type their passwords.
3. **Four sources, three merge rules.** Registry connections replace JSON and URL
   connections; URL connections replace JSON connections; ADMX values are re-applied
   after a remote merge. This is hard to explain to admins and hard to test.
4. **No offline start, and changes wait for a restart.** Remote connections are not
   cached, so a laptop that starts without network access loses every URL-delivered
   connection until the download succeeds. The document is fetched only once, at
   startup (`ConfigMergeService.StartRemoteRefreshAsync`), so an admin's change
   reaches a PC only when DriveLink restarts.
5. **Secrets have no business in managed configuration.** `ConnectionProfile` has
   `PasswordEncrypted` and `PrivateKeyPassphraseEncrypted` fields. Today nothing stops
   an admin from putting them in a managed document that every user can read.

## Model after the change

**Trust anchor.** One or two ECDSA P-256 public keys, set by an administrator. They are
read from `HKLM\SOFTWARE\Policies\DriveLink\ConfigSigningKeys` (ADMX) first, then from
`HKLM\SOFTWARE\DriveLink\ConfigSigningKeys` (written by the MSI property
`CONFIGSIGNINGKEYS`). Only administrators can write either key. Two keys allow rotation.

**Source.** `ConfigUrl`, read from the same two registry locations in the same order. It
accepts an `https://` URL or a `file://` URI (local path or UNC share). When it is not
set, the default is `%ProgramData%\DriveLink\system.json`. The document itself can no
longer redirect to another source.

**Document.** A JSON envelope that holds the existing configuration format:

```json
{
  "format": "drivelink-config/1",
  "keyId": "<first 16 hex characters of SHA-256 of the public key's SubjectPublicKeyInfo>",
  "payload": "<base64 of the UTF-8 configuration JSON>",
  "signature": "<base64 ECDSA P-256 / SHA-256 signature over the decoded payload bytes, IEEE P1363 format>"
}
```

The payload is today's `SystemConfig` JSON (global settings and connections), plus
`serial` (a 64-bit integer that the admin increases with each publish) and `issuedUtc`.
Two optional fields:

- `expiresUtc`: after this time the document is no longer accepted. A configuration
  server sets it and re-signs automatically; someone signing by hand can leave it out.
- `refreshMinutes`: how often clients check for a new version (see REFRESH).

Signing the exact payload bytes avoids any need for canonical JSON.

**Precedence.** There is one rule for everything:

1. Group Policy values (`HKLM\SOFTWARE\Policies\DriveLink`) win.
2. Then the verified signed document.
3. Then built-in defaults.

The user's own connections (`user.json`) are unchanged and stay separate from managed
connections, as today.

**Free and paid use.** Signing needs only the signing tool in this repository, so a
small site can sign a file and put it on a share or web server at no cost. A hosted or
self-hosted configuration server (a separate product) would sign documents for its
customers in the same format. The client needs no changes to support it.

## Acceptance criteria

### Verification (SIG)

Contract (internal, `DriveLink.Services`, visible to `DriveLink.Import.Tests`):

```csharp
internal sealed record SignedConfigResult(
    bool IsValid, SystemConfig? Config, long Serial, DateTimeOffset? ExpiresUtc,
    int? RefreshMinutes, string Reason);

internal static class SignedConfig
{
    // trustedKeys: DER SubjectPublicKeyInfo bytes. minimumSerial: null when no
    // previously accepted document exists for this source. now: the current time,
    // passed in so tests control it.
    internal static SignedConfigResult Verify(
        ReadOnlySpan<byte> envelope,
        IReadOnlyList<byte[]> trustedKeys,
        long? minimumSerial,
        DateTimeOffset now);
}
```

- **SIG-1:** A document signed by a trusted key, with a well-formed payload, is valid.
  `Config` holds its settings and connections, and `Serial` holds its serial.
- **SIG-2:** Each of the following is invalid. `Config` is null, and `Reason` names the
  failure without including payload content:
  - an unknown `format`;
  - a `keyId` that matches no trusted key;
  - a signature that does not verify;
  - a single changed byte in the payload or the signature;
  - a payload that is not valid JSON or has no `serial`;
  - an envelope over 1 MiB.
- **SIG-3:** With no trusted keys configured, every document is invalid, with the
  reason "no signing key configured".
- **SIG-4:** A document whose `serial` is lower than `minimumSerial` is invalid
  (rollback). An equal serial is valid.
- **SIG-5:** If an otherwise valid payload sets `PasswordEncrypted` or
  `PrivateKeyPassphraseEncrypted` on a connection, the document is still valid, but
  those fields are cleared and the result's `Reason` reports which connection IDs were
  affected. Secrets never reach the merged configuration from a managed document.
- **SIG-6:** A payload `configUrl` field is ignored. Only the administrator's registry
  setting chooses the source.
- **SIG-7:** A document whose `expiresUtc` is earlier than `now` minus 5 minutes (clock
  skew allowance) is invalid, with the reason "expired". A document without
  `expiresUtc` never expires. `ExpiresUtc` reports the value when present.
- **SIG-8:** `RefreshMinutes` reports the payload's `refreshMinutes` when it is between
  5 and 1440. A value outside that range is reported as null and does not make the
  document invalid.

### Loading and precedence (LOAD)

- **LOAD-1:** On start, DriveLink reads the trust anchor and source as described above.
  Policy values beat MSI-written values. A `ConfigUrl` that is neither `https://` nor
  `file://` is ignored and logged.
- **LOAD-2:** A valid document from the source replaces all managed connections and
  managed global settings. Group Policy values are then applied over it, as today for
  `AllowUserDriveLetterOverride` and `HideDotFiles`.
- **LOAD-3:** An invalid or unreachable document changes nothing that is already in
  effect. DriveLink logs a `ManagedConfigRejected` or `ManagedConfigUnavailable`
  warning with the reason, never the document's content.
- **LOAD-4:** A plain configuration JSON with no signed envelope is not applied. The
  warning says the document must be signed and points to the deployment guide.
- **LOAD-5:** Managed connections are marked `IsSystem`, and the existing
  drive-letter-override inheritance is unchanged.
- **LOAD-6:** Host-key behaviour is unchanged: SHA256 fingerprint normalisation and
  refusal on mismatch apply on every connection path. A managed document can supply a
  fingerprint for a connection, as today.

### Offline cache (CACHE)

- **CACHE-1:** After DriveLink accepts a document, it saves the exact envelope bytes per
  user under `%LocalAppData%\DriveLink\managed-config.json`, along with a hash of the
  source and keys it was accepted for.
- **CACHE-2:** On the next start, DriveLink verifies the cached envelope again with the
  current trusted keys before using it. If the source or keys have changed, or the
  cached copy fails verification, it is discarded. Connections are then available
  before the network fetch completes.
- **CACHE-3:** The cached serial is the `minimumSerial` for the next fetch (SIG-4).
- **CACHE-4:** Editing the cache file cannot inject configuration. An edited envelope
  fails verification and is discarded with a warning.
- **CACHE-5:** A cached document that has expired (SIG-7) is not used at startup. Its
  serial still counts as `minimumSerial`, so an expired document cannot be followed by
  an older one.

### Periodic refresh (REFRESH)

- **REFRESH-1:** While DriveLink runs, it checks the source again on a fixed interval.
  The interval comes from `HKLM\SOFTWARE\Policies\DriveLink\ConfigRefreshMinutes`
  first, then the accepted document's `refreshMinutes`, then a default of 15 minutes.
  Values are clamped to 5–1440 minutes. Each wait has a random spread of up to ±20%,
  so a fleet does not check in at the same moment.
- **REFRESH-2:** An HTTPS check sends `If-None-Match` with the ETag of the last
  accepted response, when there was one. A `304 Not Modified` changes nothing. A
  `file://` check reads the file again only if its size or last-write time changed.
- **REFRESH-3:** DriveLink also checks once after the PC resumes from sleep and once when
  network connectivity returns, at most once per minute in total.
- **REFRESH-4:** A newly accepted document updates the connection list without a
  restart. New connections appear, removed connections disappear from the list, and
  changed settings apply to the next connect. A drive that is mounted when its connection
  is changed or removed stays mounted until the user disconnects it, and the tray shows
  one notice saying that connection was changed by IT and will apply on reconnect.
  Forcing a disconnect is an open decision.
- **REFRESH-5:** An unchanged, rejected or unreachable check leaves everything in
  effect (LOAD-3). If the document in effect expires while DriveLink runs, managed
  connections stay listed until the next accepted document or restart, and DriveLink
  logs a `ManagedConfigExpired` warning once.
- **REFRESH-6:** Background checks do not show the startup "syncing" indicator, and log
  at most one line per check. The `ConfigRefreshMinutes` policy is added to the ADMX
  template.

### Remote fetch (NET)

- **NET-1:** HTTPS fetches use default certificate validation, refuse redirects to
  anything other than `https://`, stop reading after 1 MiB, and time out after 10
  seconds.
- **NET-2:** No credentials, cookies or user identifiers are sent with the request.
  Client authentication is out of scope (see Open decisions).

### Tooling, installer and documentation (OPS)

- **OPS-1:** `scripts/sign-config.ps1` creates a P-256 key pair
  (`-NewKey -Out <folder>`, writing the private key as PEM and printing the public key
  in the registry format), and signs a configuration JSON file
  (`-Sign -Config <file> -Key <pem> -Serial <n> [-ExpiresInDays <n>] -Out <file>`). It uses only .NET
  cryptography available in PowerShell 7, adds no dependency, and never prints or logs
  the private key.
- **OPS-2:** The ADMX template gains a `ConfigSigningKeys` policy (a list of up to two
  values) next to `ConfigUrl`. The `ConfigUrl` text says it accepts `https://` and
  `file://`. The MSI accepts `CONFIGURL` and `CONFIGSIGNINGKEYS` properties and writes
  them to `HKLM\SOFTWARE\DriveLink`.
- **OPS-3:** `deploy/README.md` describes the single model:
  - create a key;
  - pin the key;
  - choose where to publish;
  - sign and publish;
  - rotate keys.

  `deploy/system.template.json` becomes an example payload, not a deployable file.
- **OPS-4:** No new runtime dependency. `THIRD-PARTY-NOTICES.md` is unchanged.

### Retired code (RET)

- **RET-1:** `SystemConfigService.LoadFromRegistry` (the per-connection registry tree),
  unsigned `system.json` parsing, the separate remote-merge rules and `WriteTemplate`
  are removed, with their callers, ADMX text and documentation. One load path handles every
  source.
- **RET-2:** The `SystemConfigTrust` ACL check is no longer needed for configuration,
  because the signature replaces it. The MSI's locked-down `%ProgramData%\DriveLink`
  folder stays as defence in depth. Retiring `SystemConfigTrust` and its tests needs
  explicit human review (see Open decisions).

## Implementation contract (test-facing, added 2026-12-21)

These internal types let tests exercise the criteria without the registry, network,
WPF or real time. They are in `DriveLink.Services`, visible to `DriveLink.Import.Tests`.
They add no criteria; where they spell out a detail the criteria leave open, the detail
is noted.

```csharp
// SIG: SignedConfig.Verify and SignedConfigResult, as above. Details:
// - keyId is lower-case hex, compared case-insensitively.
// - A plain configuration JSON with no "format" property is invalid, and its Reason
//   contains "not signed" (LOAD-4).
// - For a valid document, Reason is empty unless SIG-5 cleared fields, in which case it
//   lists the affected connection IDs.
// - The payload uses the same JSON options as today: camelCase, case-insensitive.

// LOAD-1: bootstrap values
internal interface IManagedConfigRegistry
{
    // Returns the stored value (string, string[] or int), or null when absent.
    object? GetPolicyValue(string name);      // HKLM\SOFTWARE\Policies\DriveLink
    object? GetPreferenceValue(string name);  // HKLM\SOFTWARE\DriveLink
}

internal sealed record ManagedConfigBootstrap(
    Uri Source,                       // https:// or file:// URI; never null
    bool SourceIsExplicit,            // false when the default system.json path is used
    IReadOnlyList<byte[]> TrustedKeys,
    int? PolicyRefreshMinutes,        // clamped to 5..1440; null when absent
    bool? PolicyAllowUserDriveLetterOverride,
    bool? PolicyHideDotFiles,
    IReadOnlyList<string> Warnings)
{
    // False when no key and no explicit source are configured: DriveLink then does no
    // managed-configuration work and logs nothing about it.
    internal bool IsConfigured => TrustedKeys.Count > 0 || SourceIsExplicit;
}

internal static class ManagedConfigBootstrapReader
{
    // Values: ConfigUrl (string), ConfigSigningKeys (string[], or one string with entries
    // separated by whitespace, comma or semicolon; each entry base64 DER
    // SubjectPublicKeyInfo of a P-256 key), ConfigRefreshMinutes (int),
    // AllowUserDriveLetterOverride (int), HideDotFiles (int).
    // For ConfigUrl and ConfigSigningKeys, a policy value that is present wins over the
    // preference value. An invalid ConfigUrl (not an absolute https:// or file:// URI) is
    // ignored as if absent, with a warning. Invalid key entries are skipped with a
    // warning; more than two keys keeps the first two, with a warning. The refresh and
    // setting values are read from policy only.
    internal static ManagedConfigBootstrap Read(
        IManagedConfigRegistry registry, string defaultSystemJsonPath);
}

// NET, REFRESH-2: fetching
internal enum ManagedConfigFetchStatus { Ok, NotModified, Unavailable }

internal sealed record ManagedConfigFetchResult(
    ManagedConfigFetchStatus Status, byte[]? Content, string? Validator, string Reason);

internal interface IManagedConfigSource
{
    Task<ManagedConfigFetchResult> FetchAsync(
        string? previousValidator, CancellationToken cancellationToken);
}

internal sealed class HttpsManagedConfigSource : IManagedConfigSource
{
    internal const int MaxBytes = 1024 * 1024;

    // Production uses Create(uri): automatic redirects, cookies and credentials off,
    // 10-second timeout. Tests pass their own handler and a short timeout.
    internal HttpsManagedConfigSource(Uri uri, HttpMessageHandler handler, TimeSpan timeout);
    internal static HttpsManagedConfigSource Create(Uri uri);

    // GET. Sends If-None-Match: previousValidator when it is non-null. 304: NotModified.
    // 200: Ok, Content = body, Validator = the ETag header as sent, or null. Redirects
    // (301, 302, 303, 307, 308) are followed by the source itself, at most 3 times, only
    // to an absolute https:// Location (relative locations resolve against the current
    // URI). Anything else, a body over MaxBytes, a timeout or a network error:
    // Unavailable. Never sends Authorization or Cookie headers. Reason never contains the
    // body.
}

internal sealed class FileManagedConfigSource : IManagedConfigSource
{
    // Validator = "<length>:<last-write UTC ticks>". If it equals previousValidator the
    // file is not read: NotModified. Missing file, unreadable file or over
    // HttpsManagedConfigSource.MaxBytes: Unavailable.
    internal FileManagedConfigSource(string path);
}

// CACHE
internal sealed record ManagedConfigCacheEntry(
    string SourceKey, byte[] Envelope, string? Validator, long Serial);

internal sealed class ManagedConfigCache
{
    internal ManagedConfigCache(string path);
    internal ManagedConfigCacheEntry? Read();   // null when missing or unreadable
    internal void Write(ManagedConfigCacheEntry entry);

    // Lower-case hex SHA-256 over the source URI and the trusted keys. The same keys in a
    // different order give the same value.
    internal static string ComputeSourceKey(Uri source, IReadOnlyList<byte[]> trustedKeys);
}

// LOAD-2 to LOAD-5, CACHE, REFRESH: coordination
internal enum ManagedConfigCheckOutcome
{
    Applied, NotModified, Rejected, Unavailable, NotConfigured, Skipped
}

internal sealed class ManagedConfigAppliedEventArgs : EventArgs
{
    internal IReadOnlyList<string> AddedIds { get; }
    internal IReadOnlyList<string> ChangedIds { get; }   // any connection field differs
    internal IReadOnlyList<string> RemovedIds { get; }
}

internal sealed class ManagedConfigManager : IDisposable
{
    // random() returns a value in [0, 1). Each periodic wait is
    // BaseInterval * (0.8 + 0.4 * random()).
    internal ManagedConfigManager(
        ManagedConfigBootstrap bootstrap,
        Func<Uri, IManagedConfigSource> sourceFactory,
        ManagedConfigCache cache,
        TimeProvider time,
        Func<double> random);

    // The managed configuration in effect: the accepted document's settings and
    // connections (empty when none), with policy values applied over the settings,
    // connections marked IsSystem, and drive-letter-override inheritance applied.
    internal SystemConfig Current { get; }
    internal long? CurrentSerial { get; }
    internal DateTimeOffset? CurrentExpiresUtc { get; }

    // Policy refresh minutes, else the accepted document's refreshMinutes, else 15.
    internal TimeSpan BaseInterval { get; }

    // CACHE-2, CACHE-5: synchronous; used at startup before any network access.
    internal void LoadCached();

    // One check now. Returns Skipped when another check is running, NotConfigured when
    // bootstrap.IsConfigured is false.
    internal Task<ManagedConfigCheckOutcome> CheckNowAsync(
        CancellationToken cancellationToken = default);

    // Starts an immediate check, then periodic checks.
    internal void Start();

    // REFRESH-3: start a check unless any check started less than 60 seconds ago (by
    // the TimeProvider), or one is running.
    internal void NotifyResumed();
    internal void NotifyNetworkAvailable();

    // The most recent check started by Start, the timer or a Notify method; completed
    // when none has started.
    internal Task PendingCheck { get; }

    // Raised after every Applied outcome, on the thread that ran the check.
    internal event EventHandler<ManagedConfigAppliedEventArgs>? Applied;
}
```

Log event names, each with a reason and never document content:
`ManagedConfigApplied` (information, with serial), `ManagedConfigRejected`,
`ManagedConfigUnavailable`, `ManagedConfigExpired` (once per accepted document) and
`ManagedConfigBootstrapWarning`.

## Tests and isolation

- **Acceptance tests:** written in a separate context from this spec, in
  `tests/DriveLink.Import.Tests`.
- **Test keys:** generated in the test run and never committed.
- **Covered as unit tests:** SIG-1 to SIG-8 and CACHE-2 to CACHE-5, using in-memory
  envelopes and temporary files.
- **Covered through small seams:**
  - LOAD-1 to LOAD-4, with a fake for registry reads and the source fetch; no real
    registry writes.
  - NET-1 and NET-2, with a local test HTTP handler; no external network.
  - REFRESH-1 to REFRESH-5, with a fake `TimeProvider` (already used by
    `SftpConnectionRegistry`), a fake source, and simulated resume and network events.
    REFRESH-4's tray notice is checked through the event it raises, not the UI.
- **Expected failing result:** before implementation, the tests do not compile, because
  the contract does not exist.
- **Manual or later (not covered by these tests):** OPS-1 and OPS-2 are checked by
  script fixtures, and the MSI build is checked by hand. End-to-end mounting with a
  signed document belongs to the
  [automated testing plan](../plans/automated-testing.md) (L3/L4).

## Verification record (2026-12-21, uncommitted, branch `claude/signed-config`)

- **Acceptance tests:** a separate agent context wrote them from this spec: 134 test
  methods (219 cases) in `SignedConfigTests.cs`, `ManagedConfigBootstrapTests.cs`,
  `ManagedConfigSourceTests.cs`, `ManagedConfigCacheTests.cs` and
  `ManagedConfigManagerTests.cs`, with helpers in `ManagedConfigTestSupport.cs`. The
  implementer did not edit them.
- **Intended failing result: not recorded.** The implementation was written at the
  same time in the same worktree, so the "does not compile" result could not be
  observed. The test agent confirmed the tests compile against the contract names.
- **First run:** 217 of 219 passed. The 2 failures (LOAD-5) found a real bug:
  `BuildEffective` copied the configuration through JSON, which drops
  `allowDriveLetterOverride: false` because of its JSON ignore condition. It was
  fixed in `ManagedConfigManager`; no test was changed.
- **After the fix:** `dotnet test tests/DriveLink.Import.Tests -c Release` passed
  286/286, and again in 5 repeated runs. That is 219 new cases, plus 32 SSH.NET, 22
  importer and 13 write-behind cases. RET-2 removed `SystemConfigTrustTests.cs` (25
  methods, 86 cases).
- **OPS-1:** `scripts/test-sign-config.ps1` passed 7/7. It is added to
  `scripts/check.ps1`.
- **Full check:** `pwsh -NoProfile -File ./scripts/check.ps1` reported 9 failed or
  unavailable stages, the same as the beta-blocker baseline. They are the C# style
  stage, which fails on existing violations (new and changed lines add none), and the
  8 standing gaps.
- **Not verified:**
  - the MSI build and its CONFIGURL and CONFIGSIGNINGKEYS properties;
  - the Group Policy templates in GPMC;
  - the tray notice (REFRESH-4);
  - the resume and network triggers with real Windows events;
  - the in-place connection-list update in the running UI;
  - HTTPS against a real server.

## Out of scope

- The configuration server itself, its admin interface, and multi-customer signing.
- Client authentication to the configuration source (device certificates or tokens).
- Changes to user-defined connections, DPAPI credential storage, or branding.
- Changes to host-key trust beyond preserving current behaviour.

## Decisions (agreed 2026-12-21)

1. **Criteria:** agreed as written.
2. **Signature algorithm:** ECDSA P-256, built into .NET, with no new dependency.
3. **Expiry:** optional per document (SIG-7). A laptop offline past expiry starts with
   no managed connections (CACHE-5); one already running keeps them (REFRESH-5).
4. **Rollback protection:** per user and per machine for v1 (CACHE-3).
5. **Retiring `SystemConfigTrust`:** RET-2 is agreed in principle. The removal of
   `SystemConfigTrust` and `SystemConfigTrustTests.cs` (25 test methods) is a
   security-test change, so the person reviews that diff explicitly before merge.
6. **Client authentication:** deferred to the configuration server spec. Documents
   must contain no secrets, and SIG-5 enforces that for credential fields.
7. **Changed connections on mounted drives:** a mounted drive stays mounted until the
   user disconnects it (REFRESH-4). Forced disconnection can be revisited with the
   configuration server.
