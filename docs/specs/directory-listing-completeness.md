# List every file in large folders exactly once

- **Size:** Medium. One file-system callback path, but it decides which files a person can see.
- **Zone:** Red for this change (files silently missing from the mounted drive). No maintained
  risk-zone map exists; this is a scoped classification.
- **ADRs:** none applied or proposed.
- **Security requirements:** no impact on credentials, host-key trust (SSHNET-SEC-2) or
  read-only enforcement. Listing contents are already visible to the signed-in user.
- **Status:** Built, 2026-12-20 (uncommitted, in the working tree). Isolated acceptance tests pass;
  live DIR-1 passed on 2026-12-20 (see [Build result](#build-result)). Agreed, version 1, 2026-12-19. Proposed by the agent after the person ran the
  browsing tests and chose to "Revise all specs together". Open questions resolved and criteria agreed on 2026-12-19.
- **Agreed by:** the person, in chat on 2026-12-19: "Accept the defaults" (open questions), then "Agree the criteria" (criteria, this version).
- **Order:** first of four related specs; independent of the others.

## Why

A folder of 2,000 files on the mounted drive lists **702 entries: 1,346 files missing and 48
shown twice** ([evidence](../evidence/sftp-performance-baseline-2026-12-19.md#browsing-only-drivelink_test_onlybrowse)).
Anyone browsing or copying a large folder through DriveLink silently gets an incomplete view,
and a folder copy made from Explorer would leave files behind without an error.

## Discovery and experience

Facts from source and the live run:

- Windows reads a directory in pages. Each later page asks to continue after the last name it
  received (the marker).
- [`ReadDirectoryEntry`](../../Services/SftpFileSystem.cs) returns the first page in the
  server's order (unsorted on this ext4 server). Later pages sort the cached list
  case-insensitively and skip every name up to the marker. Names that sort before the marker
  but were not on page 1 are lost; names after it that were already shown repeat.
- Folders that fit in one page (the 51-entry tree-walk folders) list correctly, which is why
  ordinary browsing hid the defect.
- WinFsp caches the listing, so the warm listing repeats the same wrong result.
- A listing error (`SshException`, permission denied) ends the enumeration as if the folder
  were empty or complete.
- The `hideDotFiles` option and "." / ".." removal are applied when the listing is fetched.

Assumptions (proposed defaults, accepted by the person on 2026-12-19):

- One stable order, used for every page of one listing, is enough; the specific order does not
  matter to Windows beyond being consistent with how the marker is compared.
- Names that differ only by case on a case-sensitive server (for example `a.txt` and `A.txt`)
  are both listed. What opening them does is unchanged and out of scope.

## Out of scope

- Listing speed (see [browsing speed](browsing-latency.md)); this spec only must not make it
  slower than the evidence baseline.
- How lookup or connection failures are reported outside directory listing
  (see [connection budget](sftp-connection-budget.md)).
- Opening or distinguishing names that differ only by case.

## Change from current behavior

**Changed**

- A listing that spans several pages returns every entry exactly once.
- A listing failure is reported as a failure instead of an empty or shortened folder.

**Preserved**

- Small folders list exactly as today.
- `hideDotFiles` hides dot entries on every page; "." and ".." never appear.
- Listing pre-warms the attribute cache so following lookups of listed names need no round trip.
- Listing a folder needs no more round trips than today.

**Removed:** none.

## Acceptance criteria

1. **DIR-1, complete multi-page listing:** Given a remote folder with 2,000 files whose
   server order differs from sorted order, when it is listed through the mounted drive, then
   each of the 2,000 names appears exactly once and no other names appear. The same holds when
   the folder is listed again while cached.
2. **DIR-2, resume after any marker:** Given a cached listing and a marker equal to any listed
   name, when the next page is requested, then it starts with the entry immediately after that
   name in the listing's order and contains no entry already returned before it.
3. **DIR-3, marker no longer present:** Given a marker naming an entry that is not in the
   current listing (deleted since the previous page), when the next page is requested, then it
   continues with the first entry that sorts after the marker; nothing before it is repeated.
4. **DIR-4, case-only differences:** Given a folder containing `a.txt` and `A.txt` on a
   case-sensitive server, when it is listed across pages, then both names appear exactly once.
5. **DIR-5, hidden dot files:** Given `hideDotFiles` is on and a multi-page folder contains dot
   files, when it is listed, then no dot file appears on any page and every other file appears
   exactly once.
6. **DIR-6, listing failure is not an empty folder:** Given the server returns an error or the
   connection fails while a folder is being listed, when Windows reads the directory, then the
   request fails with an error status, and no partial result is cached as the folder's contents.

## Verification boundaries

| Criterion | Lowest effective check |
|---|---|
| DIR-1 | Live: harness "large folder listing" test (2,000 files, cold and warm). Isolated: the same with a synthetic unsorted listing. |
| DIR-2 to DIR-5 | Isolated tests against `ReadDirectoryEntry` with a synthetic listing source; no network or WinFsp. A listing seam may be needed; that is implementation, not a criterion. |
| DIR-6 | Isolated test with a failing listing source; live confirmation optional. |

Expected red before the fix: DIR-1 live already fails (702 of 2,000). DIR-2, DIR-3 and DIR-6
are expected to fail; DIR-4 and DIR-5 may pass or fail depending on the synthetic order and are
recorded either way.

## Build result

Built on 2026-12-20 in `Services/SftpFileSystem.cs`:

- The cached listing is stored in ordinal order, so every page of one listing uses the same order.
  A later page starts with the first name that sorts strictly after the marker (binary search),
  whether or not the marker is still listed. `.`, `..` and `hideDotFiles` filtering are unchanged.
- A listing failure is no longer caught in `ReadDirectoryEntry`. It reaches WinFsp, whose default
  `ExceptionHandler` returns an NTSTATUS error. The listing is read in full before it is cached, so a
  failure caches nothing for the folder. `MapException` and other callbacks are unchanged.
- Test seam: `internal SftpFileSystem(ConnectionProfile, bool, Func<string, IEnumerable<ISftpFile>>)`.
  The public constructor and the pool path are unchanged; `InternalsVisibleTo` already covered the tests.

Commands and results (2026-12-20, SDK 10.0.405):

- `dotnet build tests\DriveLink.Import.Tests -c Release`: 0 errors (was CS1729).
- `dotnet test tests\DriveLink.Import.Tests -c Release`: 177 passed, 0 failed, 0 skipped. The 24
  `DirectoryListingTests` cases pass alone too (`--filter FullyQualifiedName~DirectoryListingTests`: 24 passed).
- `pwsh -NoProfile -File .\scripts\check.ps1`: exit 1, as designed. Isolated tests PASS (found=177 ran=177
  failed=0 skipped=0). The C# style stage fails on findings that were already there, none on the changed lines.

Live run (2026-12-20, by the person, conformance harness with `DRIVELINK_TEST_ONLY=browse`, same DigitalOcean test
server as the baseline): the 2,000-file folder listed completely, cold PASS (1.7 s: first page 1.59 s, then 38 pages
from cache) and warm PASS (0.0 s). That compares with 702 entries (1,346 missing, 48 repeated) before the fix. Tree walk
unchanged (about 435 ms per cold level, 0 ms warm). The two held-files tests still fail with 15 s lookups and
not-found: that is the connection-budget defect (`sftp-connection-budget.md`), not this spec.

Not verified at build time (live DIR-1 has since passed, above): no live SFTP server, WinFsp mount or Explorer run was made. Live DIR-1 (the harness's
`Browsing.LargeFolder`, 2,000 files, cold and warm) and a live check of DIR-6 remain for the person, through the
conformance harness with `DRIVELINK_TEST_ONLY=browse`. Explorer's own paging and sorting of the ordinal
order were not observed. Statuses for a permission-denied listing come from WinFsp's default mapping
(`STATUS_UNEXPECTED_IO_ERROR`), not `STATUS_ACCESS_DENIED`. The tests require only an error status.

## Requirement trace

| Requirement | Criterion | Tests | Implementation revision | Verification evidence |
|---|---|---|---|---|
| Every file listed once | DIR-1, DIR-2, DIR-3 | harness `Browsing.LargeFolder` (live, DIR-1); isolated in `tests/DriveLink.Import.Tests/DirectoryListingTests.cs`: `LargeUnsortedListingReadInPagesReturnsEveryNameExactlyOnceColdAndWarm` (DIR-1, 4 page sizes), `NextPageAfterAnyListedMarkerStartsImmediatelyAfterItAndRepeatsNothing` (DIR-2), `NextPageAfterDeletedMarkerContinuesWithFollowingEntryAndRepeatsNothing` (DIR-3, 5 marker positions) | Built 2026-12-20, uncommitted | 2026-12-19: 702 of 2,000 listed, 1,346 missing, 48 repeated (before the fix). 2026-12-20: isolated tests pass; live DIR-1 not rerun |
| Case-only names | DIR-4 | `DirectoryListingTests.CaseOnlyVariantsAreBothListedExactlyOnceAcrossPages` (4 page sizes) | Built 2026-12-20, uncommitted | 2026-12-20: isolated tests pass |
| Hidden dot files | DIR-5 | `DirectoryListingTests.HiddenDotFilesNeverAppearAndEveryOtherFileAppearsOnceAcrossPages` (3 page sizes); preserved "." and "..": `DotAndDotDotNeverAppearWhenDotFilesAreShown` | Built 2026-12-20, uncommitted | 2026-12-20: isolated tests pass |
| Honest listing failure | DIR-6 | `DirectoryListingTests.ListingFailureFailsTheRequestWithAnErrorStatusInsteadOfAnEmptyOrShortFolder`, `ListingFailureLeavesNoPartialResultCachedAsTheFolderContents` (each: SSH error, permission denied, connection lost) | Built 2026-12-20, uncommitted | 2026-12-20: isolated tests pass |

## Open questions

- **Resolved, default accepted:** Confirm DIR-4: list both case-only variants (proposed), rather than
  hiding one.
- **Resolved, default accepted:** Confirm DIR-6 applies to listing only, with all other lookup errors
  handled in the connection-budget spec. Proposed default: yes.

## Decisions this touches

None.
