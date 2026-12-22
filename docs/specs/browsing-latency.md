# Faster folder browsing: answer from fresh listings, fewer round trips per visit

- **Size:** Medium. Lookup and listing paths of the file system; no data is written.
- **Zone:** Yellow. A wrong cached answer could hide a file for up to the cache period, but
  no data is changed or lost. No maintained risk-zone map exists; this is a scoped
  classification.
- **ADRs:** none applied. Removing SSH.NET's per-call path resolution would likely need
  non-public APIs and therefore a Proposed ADR (see Open questions).
- **Security requirements:** no impact on credentials or host-key trust; read-only mounts are
  unaffected because nothing here writes.
- **Status:** Agreed, version 1, 2026-12-19. Proposed by the agent after the person reported
  slow browsing of large folders and moving up and down the tree, and chose to "Revise all
  specs together". Open questions resolved and criteria agreed on 2026-12-19.
- **Agreed by:** the person, in chat on 2026-12-19: "Accept the defaults" (open questions), then "Agree the criteria" (criteria, this version).
- **Order:** fourth of four. Assumes [listing completeness](directory-listing-completeness.md)
  and the [connection budget](sftp-connection-budget.md) are in place; their failures
  dominate browsing today.

## Why

The person finds browsing slow, especially large folders and moving up and down the tree.
Measured cold, each folder visit costs about 435 ms on a 62 ms link: about 311 ms (five round
trips) to list it and about 124 ms (two round trips) for a lookup of a name the listing has
just shown is absent, mostly Explorer's `desktop.ini` probe. Return visits are instant
([evidence](../evidence/sftp-performance-baseline-2026-12-19.md#browsing-only-drivelink_test_onlybrowse)).
Explorer probes several such names per folder, so each cold visit pays for them repeatedly.

## Discovery and experience

Facts from source and live runs:

- `GetDirectoryEntriesCached` lists a folder through SSH.NET `ListDirectory` and pre-warms the
  attribute cache for every entry, so lookups of listed names need no round trip.
- A lookup of a name not in the attribute cache (`GetAttributesCached`) costs two round trips;
  SSH.NET resolves the path on the server before fetching its attributes.
- Not-found results are cached for at most 10 s (`_negCacheTtl`); listings and attributes for
  `CacheDurationSeconds` (default 15 s). WinFsp also caches for the mount's timeouts.
- Listing 51 entries costs about five round trips; 2,000 entries cost about 1.6 s for the
  first page.
- Explorer's per-folder probes (`desktop.ini`, `thumbs.db`, `folder.jpg`, `autorun.inf` and
  others) are lookups of names that usually do not exist.

Assumptions (proposed defaults, accepted by the person on 2026-12-19):

- While a folder's listing is fresh, a name that matches no entry in it, compared without
  regard to case, can be reported not found without asking the server. A file created on the
  server by someone else becomes visible when the listing expires, as it does today for
  listing contents.
- A case-insensitive match with a different case still goes to the server, so a lookup
  never wrongly reports a name missing because of case.

## Out of scope

- Missing or repeated entries in large listings ([listing completeness](directory-listing-completeness.md)).
- Stalls caused by connection limits ([connection budget](sftp-connection-budget.md)).
- Thumbnail and preview generation, which reads file contents.
- Changing cache duration defaults or WinFsp cache timeouts.
- Server-side configuration.

## Change from current behavior

**Changed**

- A lookup of a name absent from a fresh listing of its folder makes no server request.

**Preserved**

- Lookups of listed names make no server request.
- Return visits within the cache period make no server request.
- Changes made through the mount (create, rename, delete, write) are visible immediately.
- Changes made on the server by others become visible within `CacheDurationSeconds`.
- Listing round trips are not increased.

**Removed:** none.

## Acceptance criteria

1. **BROWSE-1, absent names from a fresh listing:** Given a folder was listed less than the
   cache period ago and contains no `desktop.ini` in any case, when `desktop.ini` is looked up,
   then it is reported not found and no server request is made.
2. **BROWSE-2, case never hides a file:** Given a fresh listing that contains `Desktop.ini`,
   when `desktop.ini` is looked up, then the server is asked (or the listed entry is used), and
   the file is not reported missing.
3. **BROWSE-3, expired listing asks the server:** Given a folder listing older than the cache
   period, when a name absent from that old listing is looked up, then the server is asked,
   and a file created there since is found.
4. **BROWSE-4, changes through the mount stay visible:** Given a fresh listing, when a file is
   created, renamed or deleted through the mount and the folder is looked up or listed again,
   then the change is visible at once.
5. **BROWSE-5, cold folder visit:** Given the conformance tree (folders of 50 files and one
   subfolder) on the 62 ms test link, when each level is visited cold with a listing and a
   `desktop.ini` probe, then each level costs no more than the listing alone (about 311 ms
   today), with no separate round trips for the probe.
6. **BROWSE-6, warm visits stay free:** Given the same tree visited within the cache period,
   when it is walked up and down again, then each level makes no server request (0 ms today).
7. **BROWSE-7, large folder listing time:** Given the 2,000-file folder, when it is listed
   cold, then the complete listing (all pages) takes no longer than today's first page plus
   10% (about 1.7 s on the test link).

## Verification boundaries

| Criterion | Lowest effective check |
|---|---|
| BROWSE-1 to BROWSE-4 | Isolated tests with a synthetic listing source that counts server requests; a controllable clock for BROWSE-3. |
| BROWSE-5 to BROWSE-7 | Live harness tree-walk and large-folder tests with the timing wrapper, after the listing and connection specs are built. |

Expected red before the change: BROWSE-1 and BROWSE-5 (one extra two-round-trip lookup per
level today). BROWSE-2, BROWSE-3, BROWSE-4 and BROWSE-6 are expected to pass and are recorded
as preserved. BROWSE-7 cannot be judged until listing completeness is fixed.

## Requirement trace

| Requirement | Criterion | Tests | Implementation revision | Verification evidence |
|---|---|---|---|---|
| Absent names answered locally | BROWSE-1, BROWSE-5 | harness tree walk (live); isolated not written yet | not built yet | 2026-12-19: ~124 ms probe per cold level |
| Freshness and case safety | BROWSE-2, BROWSE-3, BROWSE-4 | not written yet | not built yet | pending |
| Warm and large-folder cost | BROWSE-6, BROWSE-7 | harness browsing tests (live) | not built yet | 2026-12-19: warm 0 ms; first page 1.6 s, listing incomplete |

## Open questions

- **Resolved, default accepted:** Accept answering absent names from a fresh listing, with the
  staleness described (a file created on the server by someone else can stay invisible to a
  lookup for up to `CacheDurationSeconds`)? Proposed default: yes; listings already behave so.
- **Resolved, default accepted:** Should a later slice cut lookups from two round trips to one? It
  likely needs SSH.NET internals (a Proposed ADR) or a server-side path assumption. Proposed
  default: not in this spec; measure again after BROWSE-1.

## Decisions this touches

None. A Proposed ADR would be needed before using non-public SSH.NET APIs.
