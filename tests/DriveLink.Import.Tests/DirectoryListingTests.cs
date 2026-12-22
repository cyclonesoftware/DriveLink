using System.Reflection;
using DriveLink.Models;
using DriveLink.Services;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;
using Xunit;
using FspFileInfo = Fsp.Interop.FileInfo;

namespace DriveLink.Import.Tests;

// Acceptance tests for DIR-2..DIR-6 (and the isolated half of DIR-1) in
// docs/specs/directory-listing-completeness.md. Written from the agreed criteria
// before the fix exists.
//
// No network, SFTP server or mounted WinFsp drive: every listing comes from an
// in-memory synthetic source whose order deliberately differs from sorted order.
// Windows' paged directory reads are simulated by calling ReadDirectoryEntry the
// way WinFsp's default ReadDirectory does: each page starts with a fresh (null)
// context and the marker is the last name the previous page returned.
//
// Seam these tests assume (not present yet; the compile error is the planned red):
//     internal SftpFileSystem(ConnectionProfile profile, bool hideDotFiles,
//                             Func<string, IEnumerable<ISftpFile>> listDirectory)
// The delegate replaces lease.Client.ListDirectory(remoteDirPath) and lets the
// file system list without a connection pool. fileNode stays the remote directory
// path string, as today.
//
// DIR-1 live (2,000 files through the mounted drive, cold and warm) is the
// conformance harness test Browsing.LargeFolder in
// tests/DriveLink.Conformance/Browsing.cs; it is not duplicated here.
public sealed class DirectoryListingTests
{
    private const string SyntheticDir = "/synthetic/listing";

    // ---------------------------------------------------------------------
    // DIR-1 (isolated half): a 2,000-entry unsorted listing read in pages
    // returns each name exactly once, cold and again while cached.
    // ---------------------------------------------------------------------

    [Theory(Timeout = 60000)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(128)]
    [InlineData(1999)]
    public void LargeUnsortedListingReadInPagesReturnsEveryNameExactlyOnceColdAndWarm(int pageSize)
    {
        var names = SyntheticNames(2000, seed: 2026_12_19);
        AssertServerOrderIsNotSorted(names);
        var source = new SyntheticListingSource(names);
        var fs = CreateFileSystem(source, cacheSeconds: 60);

        var cold = ListInPages(fs, pageSize, TestContext.Current.CancellationToken);
        AssertExactlyOnce(names, cold, $"cold, page size {pageSize}");

        var warm = ListInPages(fs, pageSize, TestContext.Current.CancellationToken);
        AssertExactlyOnce(names, warm, $"warm, page size {pageSize}");

        // Preserved: listing a folder needs no more round trips than today
        // (one fetch while the listing is cached).
        Assert.Equal(1, source.Calls);
    }

    // ---------------------------------------------------------------------
    // DIR-2: a marker equal to any listed name resumes immediately after it.
    // ---------------------------------------------------------------------

    [Fact(Timeout = 60000)]
    public void NextPageAfterAnyListedMarkerStartsImmediatelyAfterItAndRepeatsNothing()
    {
        var names = SyntheticNames(300, seed: 42);
        AssertServerOrderIsNotSorted(names);
        var fs = CreateFileSystem(new SyntheticListingSource(names), cacheSeconds: 60);

        // The listing's order is whatever a whole read from the start returns.
        var order = ReadPage(fs, marker: null, max: int.MaxValue, TestContext.Current.CancellationToken);
        AssertExactlyOnce(names, order, "whole listing from the start");

        var failures = new List<string>();
        for (var i = 0; i < order.Count; i++)
        {
            var next = ReadPage(fs, marker: order[i], max: int.MaxValue, TestContext.Current.CancellationToken);
            var expected = order.Skip(i + 1).ToList();
            if (!next.SequenceEqual(expected, StringComparer.Ordinal))
            {
                failures.Add(
                    $"marker '{order[i]}' (position {i}): expected {expected.Count} entries starting " +
                    $"'{expected.FirstOrDefault()}', got {next.Count} starting '{next.FirstOrDefault()}'");
            }
        }

        Assert.True(failures.Count == 0,
            $"{failures.Count} of {order.Count} markers resumed wrongly; first: {string.Join(" | ", failures.Take(5))}");
    }

    // ---------------------------------------------------------------------
    // DIR-3: a marker no longer in the listing (deleted since the previous
    // page) continues with the first entry that sorts after it.
    // ---------------------------------------------------------------------

    [Theory(Timeout = 60000)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(57)]
    [InlineData(118)]
    [InlineData(119)]
    public void NextPageAfterDeletedMarkerContinuesWithFollowingEntryAndRepeatsNothing(int markerPosition)
    {
        var names = SyntheticNames(120, seed: 7);
        AssertServerOrderIsNotSorted(names);
        var source = new SyntheticListingSource(names);
        // No listing cache, so the next page sees the folder as it is now.
        var fs = CreateFileSystem(source, cacheSeconds: 0);

        var order = ReadPage(fs, marker: null, max: int.MaxValue, TestContext.Current.CancellationToken);
        AssertExactlyOnce(names, order, "whole listing before the deletion");

        // Windows has received order[0..markerPosition]; that last name is then deleted.
        var alreadyReturned = order.Take(markerPosition + 1).ToList();
        var marker = order[markerPosition];
        source.Remove(marker);

        var next = ReadPage(fs, marker: marker, max: int.MaxValue, TestContext.Current.CancellationToken);

        var expected = order.Skip(markerPosition + 1).ToList();
        Assert.Equal(expected, next);
        Assert.Empty(next.Intersect(alreadyReturned, StringComparer.Ordinal));
    }

    // ---------------------------------------------------------------------
    // DIR-4: names that differ only by case are both listed exactly once.
    // ---------------------------------------------------------------------

    [Theory(Timeout = 60000)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public void CaseOnlyVariantsAreBothListedExactlyOnceAcrossPages(int pageSize)
    {
        // Unsorted, with case-only pairs adjacent to page boundaries for small pages.
        var names = new List<string>
        {
            "m.txt", "A.txt", "z.txt", "a.txt", "B.TXT", "b.txt", "readme", "README", "ReadMe", "c.txt",
        };
        AssertServerOrderIsNotSorted(names);
        var fs = CreateFileSystem(new SyntheticListingSource(names), cacheSeconds: 60);

        var listed = ListInPages(fs, pageSize, TestContext.Current.CancellationToken);

        AssertExactlyOnce(names, listed, $"page size {pageSize}");
        Assert.Contains("a.txt", listed);
        Assert.Contains("A.txt", listed);
    }

    // ---------------------------------------------------------------------
    // DIR-5: with hideDotFiles on, no dot file appears on any page and every
    // other file appears exactly once; "." and ".." never appear.
    // ---------------------------------------------------------------------

    [Theory(Timeout = 60000)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(32)]
    public void HiddenDotFilesNeverAppearAndEveryOtherFileAppearsOnceAcrossPages(int pageSize)
    {
        var visible = SyntheticNames(150, seed: 99);
        var dotFiles = Enumerable.Range(0, 30).Select(i => $".hidden-{i:D2}").ToList();
        var serverOrder = Interleave(visible, dotFiles.Concat(new[] { ".", ".." }).ToList());
        AssertServerOrderIsNotSorted(serverOrder);
        var fs = CreateFileSystem(new SyntheticListingSource(serverOrder), cacheSeconds: 60, hideDotFiles: true);

        var pages = ListPages(fs, pageSize, TestContext.Current.CancellationToken);

        for (var p = 0; p < pages.Count; p++)
        {
            var dots = pages[p].Where(n => n.StartsWith('.')).ToList();
            Assert.True(dots.Count == 0, $"Page {p} contains dot entries: {string.Join(", ", dots)}");
        }

        AssertExactlyOnce(visible, pages.SelectMany(p => p).ToList(), $"page size {pageSize}");
    }

    [Fact(Timeout = 60000)]
    public void DotAndDotDotNeverAppearWhenDotFilesAreShown()
    {
        var visible = SyntheticNames(40, seed: 5);
        var serverOrder = Interleave(visible, new List<string> { ".", "..", ".profile" });
        var fs = CreateFileSystem(new SyntheticListingSource(serverOrder), cacheSeconds: 60, hideDotFiles: false);

        // Preserved behaviour, one read request (multi-page dot handling is DIR-5).
        var listed = ReadPage(fs, marker: null, max: int.MaxValue, TestContext.Current.CancellationToken);

        AssertExactlyOnce(visible.Append(".profile").ToList(), listed, "hideDotFiles off, one request");
    }

    // ---------------------------------------------------------------------
    // DIR-6: a listing failure fails the request with an error status and
    // caches no partial result.
    // ---------------------------------------------------------------------

    public static TheoryData<string> ListingFailures => new() { "ssh", "permission-denied", "connection-lost" };

    [Theory(Timeout = 60000)]
    [MemberData(nameof(ListingFailures))]
    public void ListingFailureFailsTheRequestWithAnErrorStatusInsteadOfAnEmptyOrShortFolder(string failure)
    {
        var names = SyntheticNames(50, seed: 11);
        // Fails after yielding some entries, so a partial listing is possible.
        var source = new SyntheticListingSource(names) { FailAfter = 10, Failure = MakeFailure(failure) };
        var fs = CreateFileSystem(source, cacheSeconds: 60);

        object context = null!;
        var outcome = Record.Exception(() =>
        {
            // Read like WinFsp does for one ReadDirectory request.
            while (fs.ReadDirectoryEntry(SyntheticDir, null!, null!, null!, ref context, out _, out FspFileInfo _))
            {
                TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
            }
        });

        // Returning false (end of directory) would show an empty or shortened folder.
        Assert.NotNull(outcome);
        // WinFsp's host turns an exception from the callback into the status returned
        // by ExceptionHandler; that status must be an NTSTATUS error.
        var status = fs.ExceptionHandler(outcome!);
        Assert.True(status < 0, $"Listing failure '{failure}' mapped to status 0x{status:X8}, which is not an error.");
    }

    [Theory(Timeout = 60000)]
    [MemberData(nameof(ListingFailures))]
    public void ListingFailureLeavesNoPartialResultCachedAsTheFolderContents(string failure)
    {
        var names = SyntheticNames(50, seed: 13);
        var source = new SyntheticListingSource(names) { FailAfter = 10, Failure = MakeFailure(failure) };
        // A long cache lifetime: anything cached by the failed read would be served next.
        var fs = CreateFileSystem(source, cacheSeconds: 300);

        object context = null!;
        _ = Record.Exception(() =>
        {
            while (fs.ReadDirectoryEntry(SyntheticDir, null!, null!, null!, ref context, out _, out FspFileInfo _))
            {
                TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
            }
        });
        Assert.Equal(1, source.Calls);

        // The server recovers; the next read must fetch again and see the whole folder.
        // One read request, so this checks caching only, not multi-page resumption (DIR-2).
        source.FailAfter = null;
        var listed = ReadPage(fs, marker: null, max: int.MaxValue, TestContext.Current.CancellationToken);

        Assert.Equal(2, source.Calls);
        AssertExactlyOnce(names, listed, $"after a '{failure}' failure");
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    private static SftpFileSystem CreateFileSystem(SyntheticListingSource source, int cacheSeconds, bool hideDotFiles = false)
    {
        var profile = new ConnectionProfile
        {
            DisplayName = "synthetic",
            Host = "synthetic.invalid",
            Username = "synthetic",
            RemotePath = SyntheticDir,
            CacheDurationSeconds = cacheSeconds,
        };
        return new SftpFileSystem(profile, hideDotFiles, source.List);
    }

    // One ReadDirectory request: fresh context, given marker, at most max entries.
    private static List<string> ReadPage(SftpFileSystem fs, string? marker, int max, CancellationToken cancellationToken)
    {
        var page = new List<string>();
        object context = null!;
        while (page.Count < max
               && fs.ReadDirectoryEntry(SyntheticDir, null!, null!, marker!, ref context, out var name, out FspFileInfo _))
        {
            cancellationToken.ThrowIfCancellationRequested();
            page.Add(name);
            Assert.True(page.Count <= 100_000, "ReadDirectoryEntry never reported the end of the directory.");
        }

        return page;
    }

    // Windows' paging: each page resumes after the last name of the previous page.
    private static List<List<string>> ListPages(SftpFileSystem fs, int pageSize, CancellationToken cancellationToken)
    {
        var pages = new List<List<string>>();
        string? marker = null;
        while (true)
        {
            var page = ReadPage(fs, marker, pageSize, cancellationToken);
            if (page.Count > 0)
            {
                pages.Add(page);
            }

            if (page.Count < pageSize)
            {
                return pages;
            }

            marker = page[^1];
            Assert.True(pages.Count <= 100_000, "Paging never reached the end of the directory.");
        }
    }

    private static List<string> ListInPages(SftpFileSystem fs, int pageSize, CancellationToken cancellationToken)
        => ListPages(fs, pageSize, cancellationToken).SelectMany(p => p).ToList();

    private static void AssertExactlyOnce(IReadOnlyCollection<string> expected, IReadOnlyCollection<string> listed, string scenario)
    {
        var counts = listed.GroupBy(n => n, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var missing = expected.Where(n => !counts.ContainsKey(n)).ToList();
        var repeated = counts.Where(kv => kv.Value > 1).Select(kv => kv.Key).ToList();
        var unexpected = counts.Keys.Except(expected, StringComparer.Ordinal).ToList();

        Assert.True(
            missing.Count == 0 && repeated.Count == 0 && unexpected.Count == 0,
            $"{scenario}: listed {listed.Count} of {expected.Count}; missing {missing.Count}, repeated {repeated.Count}, " +
            $"unexpected {unexpected.Count}. First missing: {string.Join(", ", missing.Take(5))}; " +
            $"first repeated: {string.Join(", ", repeated.Take(5))}; first unexpected: {string.Join(", ", unexpected.Take(5))}");
    }

    private static void AssertServerOrderIsNotSorted(IReadOnlyList<string> serverOrder)
    {
        Assert.False(serverOrder.SequenceEqual(serverOrder.OrderBy(n => n, StringComparer.Ordinal), StringComparer.Ordinal),
            "Synthetic server order is ordinal-sorted; the test would not exercise unsorted listings.");
        Assert.False(serverOrder.SequenceEqual(serverOrder.OrderBy(n => n, StringComparer.OrdinalIgnoreCase), StringComparer.Ordinal),
            "Synthetic server order is case-insensitively sorted; the test would not exercise unsorted listings.");
    }

    // Deterministic, deliberately unsorted names mixing case, digits and punctuation
    // that order differently under ordinal and case-insensitive comparison.
    private static List<string> SyntheticNames(int count, int seed)
    {
        string[] stems = { "report", "Report", "_draft", "data-", "Zeta", "alpha", "IMG_", "notes" };
        var names = Enumerable.Range(0, count)
            .Select(i => $"{stems[i % stems.Length]}{i:D4}.{(i % 3 == 0 ? "TXT" : "dat")}")
            .ToList();
        var random = new Random(seed);
        for (var i = names.Count - 1; i > 0; i--)
        {
            var j = random.Next(i + 1);
            (names[i], names[j]) = (names[j], names[i]);
        }

        return names;
    }

    private static List<string> Interleave(List<string> first, List<string> second)
    {
        var result = new List<string>(first.Count + second.Count);
        var step = Math.Max(1, first.Count / Math.Max(1, second.Count));
        var s = 0;
        for (var i = 0; i < first.Count; i++)
        {
            if (i % step == 0 && s < second.Count)
            {
                result.Add(second[s++]);
            }

            result.Add(first[i]);
        }

        result.AddRange(second.Skip(s));
        return result;
    }

    private static Exception MakeFailure(string failure) => failure switch
    {
        "ssh" => new SshException("Synthetic listing failure."),
        "permission-denied" => new SftpPermissionDeniedException("Synthetic permission denied."),
        "connection-lost" => new SshConnectionException("Synthetic connection lost."),
        _ => throw new ArgumentOutOfRangeException(nameof(failure)),
    };

    // In-memory listing source: returns entries in a fixed, unsorted server order.
    private sealed class SyntheticListingSource
    {
        private readonly List<string> _names;
        private readonly object _lock = new();
        private int _calls;

        public SyntheticListingSource(IEnumerable<string> serverOrder)
        {
            _names = serverOrder.ToList();
        }

        public int Calls => Volatile.Read(ref _calls);

        public int? FailAfter { get; set; }

        public Exception Failure { get; set; } = new SshException("Synthetic listing failure.");

        public void Remove(string name)
        {
            lock (_lock)
            {
                Assert.True(_names.Remove(name), $"'{name}' was not in the synthetic listing.");
            }
        }

        public IEnumerable<ISftpFile> List(string path)
        {
            Interlocked.Increment(ref _calls);
            Assert.Equal(SyntheticDir, path.TrimEnd('/'));
            List<string> snapshot;
            lock (_lock)
            {
                snapshot = _names.ToList();
            }

            return Enumerate(snapshot, FailAfter, Failure, path);
        }

        private static IEnumerable<ISftpFile> Enumerate(List<string> names, int? failAfter, Exception failure, string path)
        {
            for (var i = 0; i < names.Count; i++)
            {
                if (failAfter is { } limit && i >= limit)
                {
                    throw failure;
                }

                yield return new SyntheticSftpFile($"{path.TrimEnd('/')}/{names[i]}", names[i], i);
            }

            if (failAfter is { } after && after >= names.Count)
            {
                throw failure;
            }
        }
    }

    // Minimal ISftpFile for listing only; mutating members are not used by listing.
    private sealed class SyntheticSftpFile : ISftpFile
    {
        private static readonly DateTime Stamp = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);

        public SyntheticSftpFile(string fullName, string name, int index)
        {
            FullName = fullName;
            Name = name;
            Attributes = CreateRegularFileAttributes(Stamp, size: 100 + index);
        }

        public SftpFileAttributes Attributes { get; }

        public string FullName { get; }

        public string Name { get; }

        public DateTime LastAccessTime { get => Stamp.ToLocalTime(); set => throw new NotSupportedException(); }

        public DateTime LastWriteTime { get => Stamp.ToLocalTime(); set => throw new NotSupportedException(); }

        public DateTime LastAccessTimeUtc { get => Stamp; set => throw new NotSupportedException(); }

        public DateTime LastWriteTimeUtc { get => Stamp; set => throw new NotSupportedException(); }

        public long Length => Attributes.Size;

        public int UserId { get => 1000; set => throw new NotSupportedException(); }

        public int GroupId { get => 1000; set => throw new NotSupportedException(); }

        public bool IsSocket => false;

        public bool IsSymbolicLink => false;

        public bool IsRegularFile => true;

        public bool IsBlockDevice => false;

        public bool IsDirectory => false;

        public bool IsCharacterDevice => false;

        public bool IsNamedPipe => false;

        public bool OwnerCanRead { get => true; set => throw new NotSupportedException(); }

        public bool OwnerCanWrite { get => true; set => throw new NotSupportedException(); }

        public bool OwnerCanExecute { get => false; set => throw new NotSupportedException(); }

        public bool GroupCanRead { get => true; set => throw new NotSupportedException(); }

        public bool GroupCanWrite { get => false; set => throw new NotSupportedException(); }

        public bool GroupCanExecute { get => false; set => throw new NotSupportedException(); }

        public bool OthersCanRead { get => true; set => throw new NotSupportedException(); }

        public bool OthersCanWrite { get => false; set => throw new NotSupportedException(); }

        public bool OthersCanExecute { get => false; set => throw new NotSupportedException(); }

        public void SetPermissions(short mode) => throw new NotSupportedException();

        public void Delete() => throw new NotSupportedException();

        public Task DeleteAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public void MoveTo(string destFileName) => throw new NotSupportedException();

        public void UpdateStatus() => throw new NotSupportedException();

        // SSH.NET 2026.0.0 has no public constructor for SftpFileAttributes; the
        // internal one (lastAccess, lastWrite, size, uid, gid, permissions, extensions)
        // is used for synthetic data only. Revisit if the pinned SSH.NET version changes.
        private static SftpFileAttributes CreateRegularFileAttributes(DateTime stamp, long size)
        {
            var ctor = typeof(SftpFileAttributes).GetConstructor(
                BindingFlags.Instance | BindingFlags.NonPublic,
                new[] { typeof(DateTime), typeof(DateTime), typeof(long), typeof(int), typeof(int), typeof(uint), typeof(Dictionary<string, string>) });
            Assert.NotNull(ctor);
            const uint RegularFileMode = 0x8000 | 0x1A4; // S_IFREG | 0644
            return (SftpFileAttributes)ctor!.Invoke(new object?[] { stamp, stamp, size, 1000, 1000, RegularFileMode, null });
        }
    }
}
