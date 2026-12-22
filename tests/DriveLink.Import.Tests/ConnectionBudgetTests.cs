using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using DriveLink.Models;
using DriveLink.Services;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;
using Renci.SshNet.Security;
using Renci.SshNet.Sftp;
using Xunit;
using FspFileInfo = Fsp.Interop.FileInfo;

namespace DriveLink.Import.Tests;

// Acceptance tests for the isolated parts of docs/specs/sftp-connection-budget.md
// (version 2): connection ownership for CONN-1..CONN-3, and CONN-5..CONN-11.
// Written from the agreed criteria before the change exists.
//
// No network, SFTP server or mounted WinFsp drive. Every connection comes from a
// synthetic factory over an in-memory server that can refuse new connections,
// hang them, drop or stop answering on open ones, deny permission, or present a
// different host key. Retry waits run on a manual TimeProvider that only moves
// when a test advances it; "within 1 second" is measured on the real clock.
//
// Seams these tests assume (not present yet; the compile errors are the planned
// red). The contract is written down in the spec's "Handoff to implementation":
//     internal interface ISftpConnection : IDisposable          (one SSH/SFTP session)
//     internal interface ISftpConnectionFactory                 (opens one session)
//     internal sealed class SftpConnectionRegistry              (one owner per server, port, account)
//     internal sealed class SftpConnectionOwner                 (State, ReconnectNow)
//     internal enum SftpConnectionState                         (NotConnected, Connected, Reconnecting, Closed)
//     internal SftpFileSystem(ConnectionProfile, bool hideDotFiles, SftpConnectionOwner)
//
// Not covered here (live gap, conformance harness only): CONN-1's whole-battery
// count and 64 MiB copy, CONN-2 under a real `ufw limit`, CONN-3's timings on the
// test link and CONN-4 browsing during a copy. Write paths (Create, Write,
// write-behind) are left to the transfer-speed spec's tests and to live CONN-1.
public sealed class ConnectionBudgetTests
{
    private const int StatusSuccess = 0;
    private const int StatusEndOfFile = unchecked((int)0xC0000011);
    private const int StatusAccessDenied = unchecked((int)0xC0000022);
    private const int StatusObjectNameNotFound = unchecked((int)0xC0000034);
    private const int StatusObjectPathNotFound = unchecked((int)0xC000003A);

    // GENERIC_READ as WinFsp passes it to Open (FILE_GENERIC_READ).
    private const uint ReadAccess = 0x00120089;

    private const int Budget = 3;

    private static readonly TimeSpan FailFastLimit = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxRetryWait = TimeSpan.FromSeconds(30);

    // Statuses that tell Windows the server could not be reached or the request
    // failed in transit. "Not found", access denied and success are all wrong
    // answers for an unreachable server (CONN-5). The spec leaves the exact status
    // to the implementation, chosen by what Explorer shows.
    private static readonly Dictionary<int, string> ConnectionErrorStatuses = new()
    {
        [unchecked((int)0xC000009D)] = "STATUS_DEVICE_NOT_CONNECTED",
        [unchecked((int)0xC00000B5)] = "STATUS_IO_TIMEOUT",
        [unchecked((int)0xC00000C4)] = "STATUS_UNEXPECTED_NETWORK_ERROR",
        [unchecked((int)0xC00000E9)] = "STATUS_UNEXPECTED_IO_ERROR",
        [unchecked((int)0xC0000185)] = "STATUS_IO_DEVICE_ERROR",
        [unchecked((int)0xC000020C)] = "STATUS_CONNECTION_DISCONNECTED",
        [unchecked((int)0xC000020D)] = "STATUS_CONNECTION_RESET",
        [unchecked((int)0xC0000236)] = "STATUS_CONNECTION_REFUSED",
        [unchecked((int)0xC000023C)] = "STATUS_NETWORK_UNREACHABLE",
        [unchecked((int)0xC000023D)] = "STATUS_HOST_UNREACHABLE",
    };

    public enum Outage
    {
        // Open connections are dropped; new connections are refused at once.
        Refused,

        // Open connections are dropped; new connection attempts hang until the
        // server is back (then time out, as SSH.NET's connect timeout would).
        DroppedAndHanging,

        // Open connections stay up but every request times out (the server stopped
        // answering without closing anything); new connection attempts hang.
        Unanswered,
    }

    public static TheoryData<Outage> AllOutages => new() { Outage.Refused, Outage.DroppedAndHanging, Outage.Unanswered };

    public static TheoryData<Outage> FailedConnectionOutages => new() { Outage.Refused, Outage.DroppedAndHanging };

    // ---------------------------------------------------------------------
    // CONN-1..CONN-3 (isolated ownership): open files, reads and lookups share
    // at most 3 connections; held-open files do not cost new connections.
    // ---------------------------------------------------------------------

    [Fact(Timeout = 60000)]
    public void TwentyFourHeldOpenFilesThenFreshLookupProbeAndListingOpenNoNewConnection()
    {
        using var rig = new Rig();
        var (fs, _) = rig.Mount();
        var held = new List<(object Node, object Desc)>();
        try
        {
            for (var i = 0; i < 24; i++)
            {
                var name = $"\\files\\f-{i:D2}.bin";
                var status = fs.Open(name, 0, ReadAccess, out var node, out var desc, out FspFileInfo _, out _);
                Assert.True(status == StatusSuccess, $"Opening held file {i} returned {Describe(status)}.");
                held.Add((node, desc));
                AssertReadsServerContent(fs, node, desc, rig.Server.ContentOf(Rig.Remote(name)), $"held file {i}");
            }

            rig.Settle();
            var openedWithFilesHeld = rig.Factory.TotalOpened;
            Assert.True(openedWithFilesHeld <= Budget,
                $"24 held-open files led to {openedWithFilesHeld} connections; the budget is {Budget}, monitor included.");

            var requests = rig.Server.Requests;
            var lookup = Lookup(fs, rig.FreshFile());
            var lookupRequests = rig.Server.Requests - requests;

            requests = rig.Server.Requests;
            var probe = Lookup(fs, "\\p\\desktop.ini");
            var probeRequests = rig.Server.Requests - requests;

            requests = rig.Server.Requests;
            var listing = ListStatus(fs, rig.FreshDirectory(), out var names);
            var listingRequests = rig.Server.Requests - requests;
            rig.Settle();

            Assert.Equal(StatusSuccess, lookup);
            Assert.Equal(StatusObjectNameNotFound, probe);
            Assert.Equal(StatusSuccess, listing);
            Assert.Equal(new[] { "a.txt", "b.txt", "c.txt" }, names.OrderBy(n => n, StringComparer.Ordinal));
            Assert.True(rig.Factory.TotalOpened == openedWithFilesHeld,
                $"With 24 files held open, a lookup, a probe and a listing opened {rig.Factory.TotalOpened - openedWithFilesHeld} new connection(s) (CONN-3).");
            Assert.True(lookupRequests <= 2, $"Fresh lookup made {lookupRequests} server requests; CONN-3 allows 2.");
            Assert.True(probeRequests <= 2, $"Missing-name probe made {probeRequests} server requests; CONN-3 allows 2.");
            Assert.True(listingRequests <= 6, $"Fresh listing made {listingRequests} server requests; CONN-3 allows 6.");
            Assert.True(rig.Factory.MaxOpen <= Budget, $"{rig.Factory.MaxOpen} connections were open at once; the budget is {Budget}.");
        }
        finally
        {
            foreach (var (node, desc) in held)
            {
                fs.Close(node, desc);
            }
        }
    }

    [Fact(Timeout = 60000)]
    public void SixtyFourConcurrentLookupsAndReadsNeverOpenMoreThanThreeConnections()
    {
        using var rig = new Rig();
        // Slow enough that the operations overlap and any per-operation or
        // overflow connection would show up.
        rig.Server.OperationDelay = TimeSpan.FromMilliseconds(25);
        var (fs, _) = rig.Mount();

        var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var held = new System.Collections.Concurrent.ConcurrentQueue<(object Node, object Desc)>();
        RunConcurrently(64, i =>
        {
            if (i % 2 == 0)
            {
                var status = Lookup(fs, rig.FreshFile());
                if (status != StatusSuccess)
                {
                    failures.Enqueue($"lookup {i}: {Describe(status)}");
                }
            }
            else
            {
                var name = $"\\files\\f-{i:D2}.bin";
                var status = fs.Open(name, 0, ReadAccess, out var node, out var desc, out FspFileInfo _, out _);
                if (status != StatusSuccess)
                {
                    failures.Enqueue($"open {i}: {Describe(status)}");
                    return;
                }

                held.Enqueue((node, desc));
                var read = ReadFirstBytes(fs, node, desc, out _);
                if (read != StatusSuccess)
                {
                    failures.Enqueue($"read {i}: {Describe(read)}");
                }
            }
        });
        rig.Settle();

        try
        {
            Assert.True(failures.IsEmpty, $"{failures.Count} operations failed; first: {string.Join(" | ", failures.Take(5))}");
            Assert.True(rig.Factory.MaxOpen <= Budget,
                $"{rig.Factory.MaxOpen} connections were open at once during 64 concurrent operations; the budget is {Budget}.");
            Assert.True(rig.Factory.TotalOpened <= Budget,
                $"{rig.Factory.TotalOpened} connections were opened in total on a healthy server; the budget is {Budget} (CONN-1).");
        }
        finally
        {
            foreach (var (node, desc) in held)
            {
                fs.Close(node, desc);
            }
        }
    }

    // ---------------------------------------------------------------------
    // CONN-5: unreachable is not missing; nothing is cached as absent, and the
    // same path is found once the server is reachable again.
    // ---------------------------------------------------------------------

    [Theory(Timeout = 60000)]
    [MemberData(nameof(AllOutages))]
    public void LookupOpenAndListingOfExistingPathsReportAConnectionErrorWhileTheServerIsUnreachable(Outage outage)
    {
        using var rig = new Rig();
        var (fs, _) = rig.Mount();
        rig.Server.Down(outage);

        var lookupName = rig.FreshFile();
        var openName = rig.FreshFile();
        var directory = rig.FreshDirectory();

        AssertConnectionError(WithinOneSecond("lookup", () => Lookup(fs, lookupName)), $"lookup of existing {lookupName} ({outage})");
        AssertConnectionError(WithinOneSecond("open", () => OpenAndReadStatus(fs, openName)), $"open of existing {openName} ({outage})");
        AssertConnectionError(WithinOneSecond("listing", () => ListStatus(fs, directory, out _)), $"listing of existing {directory} ({outage})");
    }

    [Theory(Timeout = 60000)]
    [MemberData(nameof(AllOutages))]
    public void PathsThatFailedWhileUnreachableAreFoundOnceTheServerIsBack(Outage outage)
    {
        using var rig = new Rig();
        var (fs, owner) = rig.Mount();
        rig.Server.Down(outage);

        var lookupName = rig.FreshFile();
        var openName = rig.FreshFile();
        var directory = rig.FreshDirectory();
        Assert.NotEqual(StatusSuccess, WithinOneSecond("lookup", () => Lookup(fs, lookupName)));
        Assert.NotEqual(StatusSuccess, WithinOneSecond("open", () => OpenAndReadStatus(fs, openName)));
        Assert.NotEqual(StatusSuccess, WithinOneSecond("listing", () => ListStatus(fs, directory, out _)));

        rig.Server.Recover();
        owner.ReconnectNow();
        var recovered = rig.AdvanceUntil(() => owner.State == SftpConnectionState.Connected, MaxRetryWait + TimeSpan.FromSeconds(5));
        Assert.True(recovered is not null, $"The owner did not report Connected after the server came back ({outage}); state {owner.State}.");

        // A cached "absent" answer would come back as not found without asking the server.
        var lookupRequests = rig.Server.RequestsFor(Rig.Remote(lookupName));
        var lookup = Lookup(fs, lookupName);
        Assert.True(lookup == StatusSuccess, $"After recovery, the lookup of {lookupName} returned {Describe(lookup)} ({outage}).");
        Assert.True(rig.Server.RequestsFor(Rig.Remote(lookupName)) > lookupRequests,
            $"{lookupName} was answered without a server request after recovery.");
        var open = OpenAndReadStatus(fs, openName);
        Assert.True(open == StatusSuccess, $"After recovery, opening {openName} returned {Describe(open)} ({outage}).");
        var listing = ListStatus(fs, directory, out var names);
        Assert.True(listing == StatusSuccess, $"After recovery, listing {directory} returned {Describe(listing)} ({outage}).");
        Assert.Equal(3, names.Count);
    }

    // ---------------------------------------------------------------------
    // CONN-6 (preserved): a genuinely missing path is not found and a repeat
    // lookup within the negative-cache period makes no server request.
    // ---------------------------------------------------------------------

    [Theory(Timeout = 60000)]
    [InlineData("\\p\\desktop.ini")]
    [InlineData("\\p\\Thumbs.db")]
    [InlineData("\\p\\missing-report.txt")]
    [InlineData("\\no-such-folder\\file.txt")]
    public void MissingPathIsNotFoundAndARepeatLookupMakesNoServerRequest(string name)
    {
        using var rig = new Rig();
        var (fs, _) = rig.Mount();

        var first = Lookup(fs, name);
        Assert.True(first is StatusObjectNameNotFound or StatusObjectPathNotFound, $"Lookup of missing {name} returned {Describe(first)}.");
        var requests = rig.Server.Requests;

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(first, Lookup(fs, name));
        }

        Assert.True(rig.Server.Requests == requests,
            $"Repeat lookups of missing {name} made {rig.Server.Requests - requests} server requests within the negative-cache period.");
    }

    // ---------------------------------------------------------------------
    // CONN-7: after a failed connection attempt, calls fail within 1 second
    // and the drive is shown as reconnecting.
    // ---------------------------------------------------------------------

    [Theory(Timeout = 60000)]
    [MemberData(nameof(FailedConnectionOutages))]
    public void CallsAfterAFailedConnectionAttemptFailWithinOneSecondAndTheDriveShowsReconnecting(Outage outage)
    {
        using var rig = new Rig();
        var (fs, owner) = rig.Mount();
        var mark = rig.Factory.AttemptCount;
        rig.Server.Down(outage);

        // The first call meets the dropped connection. ADR 0002 decision 5 and CONN-2:
        // it reports a connection error quickly instead of waiting for a new connection.
        AssertConnectionError(WithinOneSecond("first lookup after the drop", () => Lookup(fs, rig.FreshFile())), $"first lookup ({outage})");

        // Let the owner make its first connection attempt (scheduled waits run on
        // the manual clock). Refused: wait until it has failed. Hanging: until it is
        // in progress, so the calls below arrive while it hangs.
        Func<bool> attempted = outage == Outage.Refused
            ? () => rig.Factory.FailedAttemptsSince(mark) >= 1 && rig.Factory.InFlight == 0
            : () => rig.Factory.AttemptsSince(mark).Count >= 1;
        Assert.True(rig.AdvanceUntil(attempted, MaxRetryWait + TimeSpan.FromSeconds(1)) is not null,
            $"No connection attempt was made within {MaxRetryWait.TotalSeconds:F0} s of the drop ({outage}).");

        for (var i = 0; i < 12; i++)
        {
            var (what, call) = (i % 3) switch
            {
                0 => ("lookup", (Func<int>)(() => Lookup(fs, rig.FreshFile()))),
                1 => ("open", () => OpenAndReadStatus(fs, rig.FreshFile())),
                _ => ("listing", () => ListStatus(fs, rig.FreshDirectory(), out _)),
            };
            AssertConnectionError(WithinOneSecond($"{what} {i} after a failed attempt", call), $"{what} {i} ({outage})");
        }

        Assert.Equal(SftpConnectionState.Reconnecting, owner.State);
    }

    // ---------------------------------------------------------------------
    // CONN-8: every connection the owner opens, at mount or later, is checked
    // with the same host-key verification; a mismatch is refused, no data passes
    // over it and the pinned fingerprint is unchanged.
    // ---------------------------------------------------------------------

    [Fact(Timeout = 60000)]
    public void MismatchedHostKeyAtMountRefusesTheConnectionAndKeepsThePinnedFingerprint()
    {
        using var rig = new Rig();
        rig.Server.PresentedKey = SyntheticHostKey.B;
        var profile = rig.Profile();
        var pinned = profile.HostKeyFingerprint;
        var owner = rig.Acquire(profile);
        var fs = new SftpFileSystem(profile, false, owner);

        Assert.NotNull(Record.Exception(fs.Connect));
        var status = Lookup(fs, rig.FreshFile());
        rig.Settle();

        Assert.True(rig.Factory.HostKeyRefusals >= 1, "The factory never saw the mismatched key refused.");
        Assert.Equal(0, rig.Factory.MissingVerifier);
        Assert.Equal(0, rig.Factory.TotalOpened);
        Assert.Equal(0, rig.Server.RequestsOverUnverifiedConnections);
        Assert.Equal(pinned, profile.HostKeyFingerprint);

        // CONN-5 applied to a refused connection: the path exists, so not "not found".
        Assert.True(status != StatusSuccess && status != StatusObjectNameNotFound,
            $"A lookup over a refused host key returned {Describe(status)} (CONN-5: unreachable is not missing).");
    }

    [Fact(Timeout = 60000)]
    public void EveryConnectionTheOwnerOpensUsesTheSameHostKeyVerification()
    {
        using var rig = new Rig();
        rig.Server.OperationDelay = TimeSpan.FromMilliseconds(25);
        var profile = rig.Profile();
        var pinned = profile.HostKeyFingerprint;
        var (fs, owner) = rig.Mount(profile);

        // Concurrent load (lets the owner use up to its budget), then a lost
        // connection with automatic recovery, then a manual Reconnect.
        RunConcurrently(32, _ => Lookup(fs, rig.FreshFile()));
        rig.Server.Down(Outage.Refused);
        Lookup(fs, rig.FreshFile());
        rig.Server.Recover();
        Assert.True(rig.AdvanceUntil(() => owner.State == SftpConnectionState.Connected, MaxRetryWait + TimeSpan.FromSeconds(5)) is not null,
            "The owner did not reconnect after the server came back.");
        RunConcurrently(32, _ => Lookup(fs, rig.FreshFile()));
        rig.Server.Down(Outage.Refused);
        Lookup(fs, rig.FreshFile());
        rig.Server.Recover();
        owner.ReconnectNow();
        Assert.True(rig.AdvanceUntil(() => owner.State == SftpConnectionState.Connected, TimeSpan.FromSeconds(5)) is not null,
            "Reconnect did not bring the owner back.");
        rig.Settle();

        var verifiers = rig.Factory.Verifiers;
        Assert.True(rig.Factory.TotalOpened >= 2,
            $"Only {rig.Factory.TotalOpened} connection(s) were opened; the test needs connections opened after mount.");
        Assert.Equal(0, rig.Factory.MissingVerifier);
        Assert.Equal(rig.Factory.TotalOpened, verifiers.Count);

        for (var i = 0; i < verifiers.Count; i++)
        {
            var mismatched = SyntheticHostKey.B.NewEventArgs();
            verifiers[i](rig.Factory, mismatched);
            Assert.False(mismatched.CanTrust, $"Connection {i}'s host-key check trusted a key that does not match the pinned fingerprint.");

            var matching = SyntheticHostKey.A.NewEventArgs();
            verifiers[i](rig.Factory, matching);
            Assert.True(matching.CanTrust, $"Connection {i}'s host-key check refused the pinned key.");
        }

        Assert.Equal(pinned, profile.HostKeyFingerprint);
    }

    [Fact(Timeout = 60000)]
    public void LaterConnectionPresentingADifferentHostKeyIsRefusedAndNoDataPassesOverIt()
    {
        using var rig = new Rig();
        var profile = rig.Profile();
        var pinned = profile.HostKeyFingerprint;
        var (fs, owner) = rig.Mount(profile);
        Assert.Equal(StatusSuccess, Lookup(fs, rig.FreshFile()));
        var openedBefore = rig.Factory.TotalOpened;

        // The connection drops; when the server answers again it presents another key.
        rig.Server.Down(Outage.Refused);
        Lookup(fs, rig.FreshFile());
        rig.Server.PresentedKey = SyntheticHostKey.B;
        rig.Server.Recover();
        rig.AdvanceUntil(() => false, TimeSpan.FromSeconds(60));
        owner.ReconnectNow();
        rig.AdvanceUntil(() => false, TimeSpan.FromSeconds(2));

        var status = Lookup(fs, rig.FreshFile());
        rig.Settle();

        Assert.True(rig.Factory.HostKeyRefusals >= 1, "No later connection attempt reached the host-key check.");
        Assert.Equal(0, rig.Factory.MissingVerifier);
        Assert.Equal(0, rig.Server.RequestsOverUnverifiedConnections);
        Assert.Equal(openedBefore, rig.Factory.TotalOpened);
        Assert.NotEqual(StatusSuccess, status);
        Assert.NotEqual(SftpConnectionState.Connected, owner.State);
        Assert.Equal(pinned, profile.HostKeyFingerprint);
    }

    // ---------------------------------------------------------------------
    // CONN-9 (preserved): permission denied stays access denied.
    // ---------------------------------------------------------------------

    [Fact(Timeout = 60000)]
    public void UnreadableFileOpenedForReadingIsAccessDenied()
    {
        using var rig = new Rig();
        var (fs, _) = rig.Mount();

        // The file is visible (stat succeeds); opening it for reading is denied.
        Assert.Equal(StatusSuccess, Lookup(fs, "\\secret\\unreadable.txt"));
        Assert.Equal(StatusAccessDenied, OpenAndReadStatus(fs, "\\secret\\unreadable.txt"));
    }

    [Fact(Timeout = 60000)]
    public void UnreadableFolderListedIsAccessDenied()
    {
        using var rig = new Rig();
        var (fs, _) = rig.Mount();

        Assert.Equal(StatusSuccess, Lookup(fs, "\\locked"));
        var status = ListStatus(fs, Rig.RemoteRoot + "/locked", out _);
        Assert.True(status == StatusAccessDenied, $"Listing an unreadable folder returned {Describe(status)}, not access denied.");
    }

    [Fact(Timeout = 60000)]
    public void PathWhoseLookupIsDeniedIsAccessDeniedNotNotFound()
    {
        using var rig = new Rig();
        var (fs, _) = rig.Mount();

        // Windows opens a path by looking it up first (GetSecurityByName); a denied
        // stat must reach Windows as access denied, and not be cached as absent.
        for (var i = 0; i < 2; i++)
        {
            var status = Lookup(fs, "\\locked-parent\\child.txt");
            Assert.True(status == StatusAccessDenied, $"Lookup {i + 1} of a path whose stat is denied returned {Describe(status)}.");
        }
    }

    // ---------------------------------------------------------------------
    // CONN-10: mounts of the same server, port and account share one connection
    // owner; a different server, port, account or credential does not.
    // ---------------------------------------------------------------------

    [Fact(Timeout = 60000)]
    public void MountsOfTheSameServerPortAndAccountShareOneOwnerAndStayWithinTheBudget()
    {
        using var rig = new Rig();
        rig.Server.OperationDelay = TimeSpan.FromMilliseconds(25);
        var first = rig.Profile();
        var second = rig.Profile();
        second.DisplayName = "synthetic second drive";
        second.RemotePath = Rig.RemoteRoot + "/p";
        second.PreferredDriveLetter = 'Q';
        second.VolumeLabel = "synthetic-second";
        second.ReadOnlyMount = true;
        Assert.NotEqual(first.Id, second.Id);

        // Both drives connect as at sign-in, then are browsed at the same time.
        var (fsFirst, ownerFirst) = rig.Mount(first);
        var (fsSecond, ownerSecond) = rig.Mount(second);
        Assert.Same(ownerFirst, ownerSecond);

        var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
        RunConcurrently(48, i =>
        {
            var status = i % 2 == 0
                ? Lookup(fsFirst, rig.FreshFile())
                : Lookup(fsSecond, $"\\item-{i + 900:D4}.txt");
            if (status != StatusSuccess)
            {
                failures.Enqueue($"{i}: {Describe(status)}");
            }
        });
        rig.Settle();

        Assert.True(failures.IsEmpty, $"{failures.Count} lookups failed; first: {string.Join(" | ", failures.Take(5))}");
        Assert.True(rig.Factory.MaxOpen <= Budget, $"Two drives of one account had {rig.Factory.MaxOpen} connections open at once; the budget is {Budget}.");
        Assert.True(rig.Factory.TotalOpened <= Budget, $"Two drives of one account opened {rig.Factory.TotalOpened} connections; the budget is {Budget}.");
    }

    public static TheoryData<string> AccountDifferences => new() { "username", "password", "private-key", "port", "host" };

    [Theory(Timeout = 60000)]
    [MemberData(nameof(AccountDifferences))]
    public void MountsThatDifferInServerPortAccountOrCredentialDoNotShareAnOwner(string difference)
    {
        using var rig = new Rig();
        var first = rig.Profile();
        var second = rig.Profile();
        switch (difference)
        {
            case "username":
                second.Username = "synthetic-other";
                break;
            case "password":
                second.PasswordEncrypted = "SYNTHETIC-opaque-credential-different";
                break;
            case "private-key":
                second.PasswordEncrypted = null;
                second.PrivateKeyPath = @"C:\synthetic-not-a-real-path\id_synthetic";
                break;
            case "port":
                second.Port = rig.OtherPortServer.Port;
                break;
            case "host":
                second.Host = rig.OtherHostServer.Host;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(difference));
        }

        var ownerFirst = rig.Acquire(first);
        var ownerSecond = rig.Acquire(second);

        Assert.NotSame(ownerFirst, ownerSecond);
        Assert.Same(ownerFirst, rig.Acquire(rig.Profile()));
    }

    [Fact(Timeout = 60000)]
    public void SharedConnectionsStayWhileOneMountStopsAndCloseWhenTheLastStops()
    {
        using var rig = new Rig();
        var (fsFirst, owner) = rig.Mount();
        var (fsSecond, ownerSecond) = rig.Mount();
        Assert.Same(owner, ownerSecond);
        Assert.Equal(StatusSuccess, Lookup(fsFirst, rig.FreshFile()));
        var opened = rig.Factory.TotalOpened;

        rig.Release(owner);
        Assert.Equal(StatusSuccess, Lookup(fsSecond, rig.FreshFile()));
        Assert.True(rig.Factory.OpenConnections >= 1, "Stopping one of two mounts closed the shared connections.");
        Assert.Equal(opened, rig.Factory.TotalOpened);

        rig.Release(ownerSecond);
        Assert.True(WaitUntil(() => rig.Factory.OpenConnections == 0, TimeSpan.FromSeconds(5)),
            $"{rig.Factory.OpenConnections} connection(s) stayed open after the last mount stopped.");
        Assert.Equal(SftpConnectionState.Closed, owner.State);
        Assert.NotSame(owner, rig.Acquire(rig.Profile()));
    }

    // ---------------------------------------------------------------------
    // CONN-11: automatic recovery without bursts.
    // ---------------------------------------------------------------------

    [Fact(Timeout = 120000)]
    public void WhileDownAttemptsAreSpacedByGrowingWaitsAndCallsDoNotAddAttempts()
    {
        using var rig = new Rig();
        var (fs, _) = rig.Mount();
        var mark = rig.Factory.AttemptCount;
        rig.Server.Down(Outage.Refused);

        // Calls keep arriving about once a second of drive time; none may cause an
        // attempt outside the retry schedule.
        var steps = 0;
        var callsAfterDrop = 0;
        Lookup(fs, rig.FreshFile());
        rig.AdvanceUntil(() => false, TimeSpan.FromSeconds(150), () =>
        {
            if (++steps % 4 == 0)
            {
                Lookup(fs, rig.FreshFile());
                callsAfterDrop++;
            }
        });

        var attempts = rig.Factory.AttemptsSince(mark);
        var times = string.Join(", ", attempts.Select(a => $"{(a.At - attempts[0].At).TotalSeconds:F2}s"));
        Assert.True(attempts.Count >= 4,
            $"{attempts.Count} attempt(s) in 150 s of outage; waits of at most {MaxRetryWait.TotalSeconds:F0} s give at least 4. Attempts at: {times}");
        Assert.True(rig.Factory.MaxInFlightFor(rig.Server) <= 1,
            $"{rig.Factory.MaxInFlightFor(rig.Server)} connection attempts to the server were in progress at once.");

        var gaps = attempts.Zip(attempts.Skip(1), (a, b) => b.At - a.At).ToList();
        var tolerance = Rig.Step + TimeSpan.FromMilliseconds(50);
        for (var i = 0; i < gaps.Count; i++)
        {
            Assert.True(gaps[i] >= TimeSpan.FromSeconds(1) - tolerance,
                $"Attempts {i} and {i + 1} were {gaps[i].TotalSeconds:F2} s apart (a burst; {callsAfterDrop} calls arrived meanwhile). Attempts at: {times}");
            Assert.True(gaps[i] <= MaxRetryWait + tolerance,
                $"Attempts {i} and {i + 1} were {gaps[i].TotalSeconds:F2} s apart; the retry wait is at most {MaxRetryWait.TotalSeconds:F0} s. Attempts at: {times}");
            if (i > 0)
            {
                Assert.True(gaps[i] >= gaps[i - 1] - tolerance,
                    $"Retry wait shrank from {gaps[i - 1].TotalSeconds:F2} s to {gaps[i].TotalSeconds:F2} s. Attempts at: {times}");
            }
        }

        Assert.True(gaps[^1] > gaps[0] + tolerance,
            $"Retry waits did not grow (first {gaps[0].TotalSeconds:F2} s, last {gaps[^1].TotalSeconds:F2} s). Attempts at: {times}");
    }

    [Fact(Timeout = 60000)]
    public void NoMoreThanOneConnectionAttemptToAServerIsInProgressAtATime()
    {
        using var rig = new Rig();
        // Two accounts on the same server: separate owners, one server.
        var (fsFirst, ownerFirst) = rig.Mount(rig.Profile("synthetic-user"));
        var (fsSecond, ownerSecond) = rig.Mount(rig.Profile("synthetic-other"));
        Assert.NotSame(ownerFirst, ownerSecond);
        var mark = rig.Factory.AttemptCount;
        rig.Server.Down(Outage.DroppedAndHanging);

        var slowest = TimeSpan.Zero;
        var slowestLock = new object();
        using var stop = new CancellationTokenSource();
        var callers = Enumerable.Range(0, 8).Select(t => new Thread(() =>
        {
            var fs = t % 2 == 0 ? fsFirst : fsSecond;
            for (var n = t; !stop.IsCancellationRequested; n += 8)
            {
                var watch = Stopwatch.StartNew();
                Lookup(fs, Rig.AnyFile(n));
                lock (slowestLock)
                {
                    slowest = watch.Elapsed > slowest ? watch.Elapsed : slowest;
                }

                Thread.Sleep(1);
            }
        })
        { IsBackground = true }).ToList();
        callers.ForEach(c => c.Start());

        try
        {
            var steps = 0;
            rig.AdvanceUntil(() => false, TimeSpan.FromSeconds(60), () =>
            {
                if (++steps % 20 == 0)
                {
                    ownerFirst.ReconnectNow();
                    ownerSecond.ReconnectNow();
                    ownerFirst.ReconnectNow();
                }
            });
        }
        finally
        {
            stop.Cancel();
        }

        Assert.True(callers.All(c => c.Join(TimeSpan.FromSeconds(5))), "A caller was still blocked 5 s after the run ended.");
        Assert.True(rig.Factory.AttemptsSince(mark).Count >= 1, "No reconnection attempt was made while the server was down.");
        Assert.True(rig.Factory.MaxInFlightFor(rig.Server) <= 1,
            $"{rig.Factory.MaxInFlightFor(rig.Server)} connection attempts to one server were in progress at once.");
        Assert.True(slowest <= FailFastLimit,
            $"The slowest call while an attempt hung took {slowest.TotalMilliseconds:F0} ms; calls must not wait for the attempt.");
    }

    [Fact(Timeout = 60000)]
    public void DriveRecoversByItselfWithinTheRetryWaitAfterTheServerAnswersAgain()
    {
        using var rig = new Rig();
        var (fs, owner) = rig.Mount();
        rig.Server.Down(Outage.Refused);
        Lookup(fs, rig.FreshFile());
        rig.AdvanceUntil(() => false, TimeSpan.FromSeconds(90));
        Assert.Equal(SftpConnectionState.Reconnecting, owner.State);

        rig.Server.Recover();
        var took = rig.AdvanceUntil(() => owner.State == SftpConnectionState.Connected, MaxRetryWait + Rig.Step);

        Assert.True(took is not null, $"No recovery within {MaxRetryWait.TotalSeconds:F0} s of the server answering again, without Reconnect.");
        Assert.Equal(StatusSuccess, Lookup(fs, rig.FreshFile()));
        Assert.True(rig.Factory.MaxOpen <= Budget, $"{rig.Factory.MaxOpen} connections were open at once around recovery; the budget is {Budget}.");
    }

    [Fact(Timeout = 60000)]
    public void ReconnectRetriesAtOnce()
    {
        using var rig = new Rig();
        var (fs, owner) = rig.Mount();
        rig.Server.Down(Outage.Refused);
        Lookup(fs, rig.FreshFile());
        rig.AdvanceUntil(() => false, TimeSpan.FromSeconds(120));
        rig.Server.Recover();
        var mark = rig.Factory.AttemptCount;
        Assert.Equal(SftpConnectionState.Reconnecting, owner.State);

        // The manual clock does not move: only Reconnect can cause this attempt.
        owner.ReconnectNow();

        Assert.True(WaitUntil(() => owner.State == SftpConnectionState.Connected, TimeSpan.FromSeconds(3)),
            $"Reconnect did not retry at once; state {owner.State}, {rig.Factory.AttemptsSince(mark).Count} attempt(s).");
        Assert.True(rig.Factory.AttemptsSince(mark).Count >= 1, "The owner reported Connected without a new connection attempt.");
        Assert.Equal(StatusSuccess, Lookup(fs, rig.FreshFile()));
    }

    // ---------------------------------------------------------------------
    // Helpers: file-system calls as WinFsp makes them
    // ---------------------------------------------------------------------

    // GetSecurityByName; an exception is mapped as WinFsp's host does.
    private static int Lookup(SftpFileSystem fs, string fileName)
    {
        byte[] securityDescriptor = null!;
        try
        {
            return fs.GetSecurityByName(fileName, out _, ref securityDescriptor);
        }
        catch (Exception ex)
        {
            return fs.ExceptionHandler(ex);
        }
    }

    // Open, read the first bytes and close, as an application reading a file does.
    private static int OpenAndReadStatus(SftpFileSystem fs, string fileName)
    {
        try
        {
            var status = fs.Open(fileName, 0, ReadAccess, out var node, out var desc, out FspFileInfo _, out _);
            if (status != StatusSuccess)
            {
                return status;
            }

            try
            {
                return ReadFirstBytes(fs, node, desc, out _);
            }
            finally
            {
                fs.Close(node, desc);
            }
        }
        catch (Exception ex)
        {
            return fs.ExceptionHandler(ex);
        }
    }

    private static int ReadFirstBytes(SftpFileSystem fs, object node, object desc, out byte[] data)
    {
        const int Length = 16;
        data = Array.Empty<byte>();
        var buffer = Marshal.AllocHGlobal(Length);
        try
        {
            var status = fs.Read(node, desc, buffer, 0, Length, out var transferred);
            if (status == StatusSuccess)
            {
                data = new byte[transferred];
                Marshal.Copy(buffer, data, 0, (int)transferred);
            }

            return status == StatusEndOfFile ? StatusSuccess : status;
        }
        catch (Exception ex)
        {
            return fs.ExceptionHandler(ex);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void AssertReadsServerContent(SftpFileSystem fs, object node, object desc, byte[] expected, string what)
    {
        var status = ReadFirstBytes(fs, node, desc, out var data);
        Assert.True(status == StatusSuccess, $"Reading {what} returned {Describe(status)}.");
        Assert.Equal(expected.Take(data.Length), data);
        Assert.NotEmpty(data);
    }

    // One ReadDirectory request from the start; an exception is mapped as WinFsp does.
    private static int ListStatus(SftpFileSystem fs, string remoteDirectory, out List<string> names)
    {
        names = new List<string>();
        object context = null!;
        try
        {
            while (fs.ReadDirectoryEntry(remoteDirectory, null!, null!, null!, ref context, out var name, out FspFileInfo _))
            {
                names.Add(name);
                Assert.True(names.Count <= 10_000, "ReadDirectoryEntry never reported the end of the directory.");
            }

            return StatusSuccess;
        }
        catch (Exception ex)
        {
            return fs.ExceptionHandler(ex);
        }
    }

    // Runs the call on a worker and fails if it takes longer than CONN-7's 1 second.
    // A call that is still blocked after 5 s is reported instead of hanging the run.
    private static int WithinOneSecond(string what, Func<int> call)
    {
        var elapsed = TimeSpan.Zero;
        var task = Task.Run(() =>
        {
            var watch = Stopwatch.StartNew();
            var status = call();
            elapsed = watch.Elapsed;
            return status;
        });
        if (!task.Wait(TimeSpan.FromSeconds(5)))
        {
            Assert.Fail($"{what} was still waiting after 5 s; it must return an error within {FailFastLimit.TotalSeconds:F0} s.");
        }

        Assert.True(elapsed <= FailFastLimit,
            $"{what} took {elapsed.TotalMilliseconds:F0} ms; it must return within {FailFastLimit.TotalSeconds:F0} s.");
        return task.Result;
    }

    private static void AssertConnectionError(int status, string what)
    {
        Assert.True(ConnectionErrorStatuses.ContainsKey(status),
            $"{what} returned {Describe(status)}; expected a network or I/O error status " +
            $"({string.Join(", ", ConnectionErrorStatuses.Values)}), not not-found, access denied or success.");
    }

    private static string Describe(int status) => status switch
    {
        StatusSuccess => "STATUS_SUCCESS",
        StatusAccessDenied => "STATUS_ACCESS_DENIED",
        StatusObjectNameNotFound => "STATUS_OBJECT_NAME_NOT_FOUND",
        StatusObjectPathNotFound => "STATUS_OBJECT_PATH_NOT_FOUND",
        _ when ConnectionErrorStatuses.TryGetValue(status, out var name) => name,
        _ => $"0x{status:X8}",
    };

    private static void RunConcurrently(int count, Action<int> work)
    {
        using var start = new ManualResetEventSlim(false);
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        var threads = Enumerable.Range(0, count).Select(i => new Thread(() =>
        {
            start.Wait();
            try
            {
                work(i);
            }
            catch (Exception ex)
            {
                errors.Enqueue(ex);
            }
        })
        { IsBackground = true }).ToList();
        threads.ForEach(t => t.Start());
        start.Set();
        Assert.True(threads.All(t => t.Join(TimeSpan.FromSeconds(30))), "Concurrent operations did not finish within 30 s.");
        Assert.True(errors.IsEmpty, $"Concurrent operations threw: {string.Join(" | ", errors.Take(3).Select(e => e.GetType().Name + ": " + e.Message))}");
    }

    private static bool WaitUntil(Func<bool> condition, TimeSpan limit)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > limit)
            {
                return false;
            }

            Thread.Sleep(10);
        }

        return true;
    }

    // ---------------------------------------------------------------------
    // Test rig: synthetic servers, factory, manual clock and registry
    // ---------------------------------------------------------------------

    private sealed class Rig : IDisposable
    {
        public const string RemoteRoot = "/home/synthetic";

        public static readonly TimeSpan Step = TimeSpan.FromMilliseconds(250);

        private readonly List<SftpConnectionOwner> _acquired = new();
        private int _freshFile;
        private int _freshDirectory;

        public Rig()
        {
            Time = new ManualTimeProvider();
            Server = new SyntheticServer("sftp-a.synthetic.invalid", 2222);
            OtherPortServer = new SyntheticServer("sftp-a.synthetic.invalid", 2223);
            OtherHostServer = new SyntheticServer("sftp-b.synthetic.invalid", 2222);
            Factory = new SyntheticConnectionFactory(Time, Server, OtherPortServer, OtherHostServer);
            Registry = new SftpConnectionRegistry(Factory, Time);
        }

        public ManualTimeProvider Time { get; }

        public SyntheticServer Server { get; }

        public SyntheticServer OtherPortServer { get; }

        public SyntheticServer OtherHostServer { get; }

        public SyntheticConnectionFactory Factory { get; }

        public SftpConnectionRegistry Registry { get; }

        public static string Remote(string windowsName) => RemoteRoot + windowsName.Replace('\\', '/');

        // Synthetic profile. Secrets are opaque placeholders, never DPAPI blobs:
        // sharing is decided without decrypting anything.
        public ConnectionProfile Profile(string username = "synthetic-user") => new()
        {
            DisplayName = $"synthetic {username}",
            Host = Server.Host,
            Port = Server.Port,
            Username = username,
            PasswordEncrypted = "SYNTHETIC-opaque-credential-" + username,
            HostKeyFingerprint = SyntheticHostKey.A.Fingerprint,
            RemotePath = RemoteRoot,
            CacheDurationSeconds = 60,
            ConnectionTimeoutSeconds = 15,
            OperationTimeoutSeconds = 30,
        };

        public SftpConnectionOwner Acquire(ConnectionProfile profile)
        {
            var owner = Registry.Acquire(profile);
            lock (_acquired)
            {
                _acquired.Add(owner);
            }

            return owner;
        }

        public void Release(SftpConnectionOwner owner)
        {
            lock (_acquired)
            {
                Assert.True(_acquired.Remove(owner), "Released an owner the test had not acquired.");
            }

            Registry.Release(owner);
        }

        // As MountService would: one registry reference per mount, then Connect.
        public (SftpFileSystem Fs, SftpConnectionOwner Owner) Mount(ConnectionProfile? profile = null)
        {
            profile ??= Profile();
            var owner = Acquire(profile);
            var fs = new SftpFileSystem(profile, false, owner);
            fs.Connect();
            Settle();
            return (fs, owner);
        }

        // An existing file never looked up before in this test.
        public string FreshFile()
        {
            var n = Interlocked.Increment(ref _freshFile);
            Assert.True(n <= SyntheticServer.FreshFiles, "The test used more fresh files than the synthetic server holds.");
            return $"\\p\\item-{n:D4}.txt";
        }

        // An existing file for repeated calls; it may have been looked up before.
        public static string AnyFile(int n) => $"\\p\\item-{(n % SyntheticServer.FreshFiles) + 1:D4}.txt";

        // Remote path of an existing folder (a.txt, b.txt, c.txt) never listed before.
        public string FreshDirectory()
        {
            var n = Interlocked.Increment(ref _freshDirectory);
            Assert.True(n <= SyntheticServer.FreshDirectories, "The test used more fresh folders than the synthetic server holds.");
            return $"{RemoteRoot}/d-{n:D3}";
        }

        // Moves the manual clock in steps until the condition holds or maxElapsed
        // passes; returns the elapsed drive time, or null. Background work woken
        // by a step (a retry attempt) is allowed to finish before the next step,
        // so each attempt is recorded at the drive time it was made.
        public TimeSpan? AdvanceUntil(Func<bool> condition, TimeSpan maxElapsed, Action? eachStep = null)
        {
            var start = Time.GetUtcNow();

            // Work queued just before this call (Reconnect) gets its chance first.
            Settle();
            while (true)
            {
                var elapsed = Time.GetUtcNow() - start;
                if (condition())
                {
                    return elapsed;
                }

                if (elapsed >= maxElapsed)
                {
                    return null;
                }

                if (Time.Advance(Step) > 0 || Factory.InFlight > Factory.Hanging)
                {
                    Settle();
                }

                eachStep?.Invoke();
            }
        }

        // Waits (real time, at most 1 s) until no connection attempt is starting
        // or finishing; a hanging attempt counts as settled.
        public void Settle()
        {
            var deadline = Stopwatch.StartNew();
            var quiet = Stopwatch.StartNew();
            var last = Factory.AttemptCount;
            while (deadline.Elapsed < TimeSpan.FromSeconds(1))
            {
                Thread.Sleep(10);
                var now = Factory.AttemptCount;
                if (now != last || Factory.InFlight > Factory.Hanging)
                {
                    last = now;
                    quiet.Restart();
                    continue;
                }

                if (quiet.Elapsed >= TimeSpan.FromMilliseconds(60))
                {
                    return;
                }
            }
        }

        public void Dispose()
        {
            Server.Shutdown();
            OtherPortServer.Shutdown();
            OtherHostServer.Shutdown();
            List<SftpConnectionOwner> remaining;
            lock (_acquired)
            {
                remaining = _acquired.ToList();
                _acquired.Clear();
            }

            foreach (var owner in remaining)
            {
                try
                {
                    Registry.Release(owner);
                }
                catch (Exception)
                {
                    // Cleanup only; the assertions have already run.
                }
            }
        }
    }

    private sealed record Attempt(DateTimeOffset At, string Server, string Username)
    {
        public bool Failed { get; set; }
    }

    private sealed class SyntheticConnectionFactory : ISftpConnectionFactory
    {
        private readonly ManualTimeProvider _time;
        private readonly Dictionary<string, SyntheticServer> _servers;
        private readonly object _lock = new();
        private readonly List<Attempt> _attempts = new();
        private readonly List<EventHandler<HostKeyEventArgs>> _verifiers = new();
        private readonly Dictionary<string, int> _inFlight = new();
        private readonly Dictionary<string, int> _maxInFlight = new();
        private int _inFlightTotal;
        private int _hanging;
        private int _open;
        private int _maxOpen;
        private int _opened;
        private int _missingVerifier;
        private int _hostKeyRefusals;

        public SyntheticConnectionFactory(ManualTimeProvider time, params SyntheticServer[] servers)
        {
            _time = time;
            _servers = servers.ToDictionary(s => s.Key, StringComparer.OrdinalIgnoreCase);
        }

        public int AttemptCount
        {
            get
            {
                lock (_lock)
                {
                    return _attempts.Count;
                }
            }
        }

        public int InFlight => Volatile.Read(ref _inFlightTotal);

        public int Hanging => Volatile.Read(ref _hanging);

        public int OpenConnections => Volatile.Read(ref _open);

        public int MaxOpen => Volatile.Read(ref _maxOpen);

        public int TotalOpened => Volatile.Read(ref _opened);

        public int MissingVerifier => Volatile.Read(ref _missingVerifier);

        public int HostKeyRefusals => Volatile.Read(ref _hostKeyRefusals);

        public IReadOnlyList<EventHandler<HostKeyEventArgs>> Verifiers
        {
            get
            {
                lock (_lock)
                {
                    return _verifiers.ToList();
                }
            }
        }

        public IReadOnlyList<Attempt> AttemptsSince(int mark)
        {
            lock (_lock)
            {
                return _attempts.Skip(mark).ToList();
            }
        }

        public int FailedAttemptsSince(int mark)
        {
            lock (_lock)
            {
                return _attempts.Skip(mark).Count(a => a.Failed);
            }
        }

        public int MaxInFlightFor(SyntheticServer server)
        {
            lock (_lock)
            {
                return _maxInFlight.TryGetValue(server.Key, out var max) ? max : 0;
            }
        }

        public ISftpConnection Connect(ConnectionProfile profile, EventHandler<HostKeyEventArgs> verifyHostKey, CancellationToken cancellationToken)
        {
            var key = SyntheticServer.KeyOf(profile.Host, profile.Port);
            var attempt = new Attempt(_time.GetUtcNow(), key, profile.Username);
            lock (_lock)
            {
                _attempts.Add(attempt);
                _inFlightTotal++;
                _inFlight[key] = _inFlight.GetValueOrDefault(key) + 1;
                _maxInFlight[key] = Math.Max(_maxInFlight.GetValueOrDefault(key), _inFlight[key]);
            }

            try
            {
                if (!_servers.TryGetValue(key, out var server))
                {
                    throw new SocketException((int)SocketError.HostNotFound);
                }

                server.ThrowIfUnreachable(this, cancellationToken);

                // As SSH.NET does: the HostKeyReceived handler decides; with no
                // handler, the key is trusted silently (a CONN-8 violation).
                var verified = false;
                if (verifyHostKey is null)
                {
                    Interlocked.Increment(ref _missingVerifier);
                }
                else
                {
                    var args = server.PresentedKey.NewEventArgs();
                    lock (_lock)
                    {
                        _verifiers.Add(verifyHostKey);
                    }

                    verifyHostKey(this, args);
                    if (!args.CanTrust)
                    {
                        Interlocked.Increment(ref _hostKeyRefusals);
                        throw new SshConnectionException("Key exchange negotiation failed.", DisconnectReason.KeyExchangeFailed);
                    }

                    verified = true;
                }

                var connection = new SyntheticConnection(server, verified, this);
                Interlocked.Increment(ref _opened);
                var open = Interlocked.Increment(ref _open);
                lock (_lock)
                {
                    _maxOpen = Math.Max(_maxOpen, open);
                }

                return connection;
            }
            catch
            {
                attempt.Failed = true;
                throw;
            }
            finally
            {
                lock (_lock)
                {
                    _inFlightTotal--;
                    _inFlight[key]--;
                }
            }
        }

        public void EnterHang() => Interlocked.Increment(ref _hanging);

        public void ExitHang() => Interlocked.Decrement(ref _hanging);

        public void Closed() => Interlocked.Decrement(ref _open);
    }

    private sealed class SyntheticConnection : ISftpConnection
    {
        private readonly SyntheticServer _server;
        private readonly bool _verified;
        private readonly SyntheticConnectionFactory _factory;
        private readonly int _generation;
        private int _disposed;

        public SyntheticConnection(SyntheticServer server, bool verified, SyntheticConnectionFactory factory)
        {
            _server = server;
            _verified = verified;
            _factory = factory;
            _generation = server.Generation;
        }

        public bool IsConnected => Volatile.Read(ref _disposed) == 0 && _generation == _server.Generation;

        public SftpFileAttributes GetAttributes(string path)
        {
            Enter(path);
            return _server.Stat(path);
        }

        public IEnumerable<ISftpFile> ListDirectory(string path)
        {
            Enter(path);
            return _server.List(path);
        }

        public Stream Open(string path, FileMode mode, FileAccess access)
        {
            Enter(path);
            return _server.OpenFile(path, access);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _factory.Closed();
            }
        }

        private void Enter(string path)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_generation != _server.Generation)
            {
                throw new SshConnectionException("Synthetic: the connection was dropped by the server.", DisconnectReason.ConnectionLost);
            }

            if (_server.Mode == Outage.Unanswered && _server.IsDown)
            {
                // The request would wait the operation timeout; simulated as already elapsed.
                throw new SshOperationTimeoutException("Synthetic: no response within the operation timeout.");
            }

            _server.CountRequest(path, _verified);
        }
    }

    private sealed class SyntheticServer
    {
        public const int FreshFiles = 1000;
        public const int FreshDirectories = 200;

        private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> _children = new(StringComparer.Ordinal);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _requestsByPath = new(StringComparer.Ordinal);
        private readonly object _lock = new();
        private ManualResetEventSlim _gate = new(false);
        private int _requests;
        private int _unverifiedRequests;
        private int _generation;
        private volatile bool _down;
        private volatile bool _shutdown;
        private volatile SyntheticHostKey _presentedKey = SyntheticHostKey.A;

        public SyntheticServer(string host, int port)
        {
            Host = host;
            Port = port;
            AddDirectory(Rig.RemoteRoot);
            AddDirectory(Rig.RemoteRoot + "/p");
            for (var i = 1; i <= FreshFiles; i++)
            {
                AddFile($"{Rig.RemoteRoot}/p/item-{i:D4}.txt");
            }

            AddDirectory(Rig.RemoteRoot + "/files");
            for (var i = 0; i < 64; i++)
            {
                AddFile($"{Rig.RemoteRoot}/files/f-{i:D2}.bin");
            }

            for (var i = 1; i <= FreshDirectories; i++)
            {
                var dir = $"{Rig.RemoteRoot}/d-{i:D3}";
                AddDirectory(dir);
                AddFile(dir + "/a.txt");
                AddFile(dir + "/b.txt");
                AddFile(dir + "/c.txt");
            }

            AddDirectory(Rig.RemoteRoot + "/secret");
            AddFile(Rig.RemoteRoot + "/secret/unreadable.txt", denyOpen: true);
            AddDirectory(Rig.RemoteRoot + "/locked", denyList: true);
            AddFile(Rig.RemoteRoot + "/locked/hidden.txt");
            AddDirectory(Rig.RemoteRoot + "/locked-parent");
            AddFile(Rig.RemoteRoot + "/locked-parent/child.txt", denyStat: true);
        }

        public string Host { get; }

        public int Port { get; }

        public string Key => KeyOf(Host, Port);

        public Outage Mode { get; private set; }

        public bool IsDown => _down;

        public int Generation => Volatile.Read(ref _generation);

        public TimeSpan OperationDelay { get; set; }

        public SyntheticHostKey PresentedKey
        {
            get => _presentedKey;
            set => _presentedKey = value;
        }

        public int Requests => Volatile.Read(ref _requests);

        public int RequestsOverUnverifiedConnections => Volatile.Read(ref _unverifiedRequests);

        public static string KeyOf(string host, int port) => $"{host}:{port}";

        public int RequestsFor(string path) => _requestsByPath.GetValueOrDefault(path);

        public byte[] ContentOf(string path) => _entries[path].Content;

        public void Down(Outage outage)
        {
            lock (_lock)
            {
                Mode = outage;
                if (_gate.IsSet)
                {
                    _gate = new ManualResetEventSlim(false);
                }

                _down = true;
                if (outage != Outage.Unanswered)
                {
                    Interlocked.Increment(ref _generation);
                }
            }
        }

        // The server answers again. Attempts still hanging time out (they were
        // aimed at the unreachable server); new attempts succeed.
        public void Recover()
        {
            lock (_lock)
            {
                _down = false;
                _gate.Set();
            }
        }

        public void Shutdown()
        {
            _shutdown = true;
            Recover();
        }

        public void ThrowIfUnreachable(SyntheticConnectionFactory factory, CancellationToken cancellationToken)
        {
            ManualResetEventSlim gate;
            lock (_lock)
            {
                if (!_down)
                {
                    return;
                }

                gate = _gate;
            }

            if (Mode == Outage.Refused)
            {
                Thread.Sleep(15);
                throw new SocketException((int)SocketError.ConnectionRefused);
            }

            factory.EnterHang();
            try
            {
                WaitHandle.WaitAny(new[] { gate.WaitHandle, cancellationToken.WaitHandle }, TimeSpan.FromSeconds(30));
            }
            finally
            {
                factory.ExitHang();
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw new SshOperationTimeoutException(_shutdown
                ? "Synthetic: test ended while the connection attempt hung."
                : "Synthetic: connection attempt timed out.");
        }

        public void CountRequest(string path, bool verified)
        {
            if (OperationDelay > TimeSpan.Zero)
            {
                Thread.Sleep(OperationDelay);
            }

            Interlocked.Increment(ref _requests);
            if (!verified)
            {
                Interlocked.Increment(ref _unverifiedRequests);
            }

            _requestsByPath.AddOrUpdate(Normalize(path), 1, (_, n) => n + 1);
        }

        public SftpFileAttributes Stat(string path)
        {
            var entry = Find(path);
            if (entry.DenyStat)
            {
                throw new SftpPermissionDeniedException("Synthetic: permission denied.");
            }

            return entry.Attributes;
        }

        public IEnumerable<ISftpFile> List(string path)
        {
            var key = Normalize(path);
            var entry = Find(key);
            if (!entry.IsDirectory)
            {
                throw new SshException("Synthetic: not a directory.");
            }

            if (entry.DenyList)
            {
                throw new SftpPermissionDeniedException("Synthetic: permission denied.");
            }

            var result = new List<ISftpFile>
            {
                new SyntheticSftpFile(key + "/.", ".", entry.Attributes),
                new SyntheticSftpFile(key + "/..", "..", entry.Attributes),
            };
            foreach (var child in _children[key])
            {
                result.Add(new SyntheticSftpFile(child, child[(child.LastIndexOf('/') + 1)..], _entries[child].Attributes));
            }

            return result;
        }

        public Stream OpenFile(string path, FileAccess access)
        {
            var entry = Find(path);
            if (entry.DenyOpen)
            {
                throw new SftpPermissionDeniedException("Synthetic: permission denied.");
            }

            if (entry.IsDirectory)
            {
                throw new SshException("Synthetic: is a directory.");
            }

            var stream = new MemoryStream();
            stream.Write(entry.Content);
            stream.Position = 0;
            return access == FileAccess.Read ? new MemoryStream(entry.Content, writable: false) : stream;
        }

        private static string Normalize(string path) => path.Length > 1 ? path.TrimEnd('/') : path;

        private Entry Find(string path)
        {
            if (_entries.TryGetValue(Normalize(path), out var entry))
            {
                return entry;
            }

            throw new SftpPathNotFoundException("Synthetic: no such file.");
        }

        private void AddDirectory(string path, bool denyList = false)
        {
            _entries[path] = new Entry(true, Array.Empty<byte>(), SyntheticAttributes.Directory(), DenyStat: false, DenyList: denyList, DenyOpen: false);
            _children[path] = new List<string>();
            AddToParent(path);
        }

        private void AddFile(string path, bool denyOpen = false, bool denyStat = false)
        {
            var content = Encoding.ASCII.GetBytes($"synthetic content of {path}\n");
            _entries[path] = new Entry(false, content, SyntheticAttributes.File(content.Length), denyStat, DenyList: false, denyOpen);
            AddToParent(path);
        }

        private void AddToParent(string path)
        {
            var slash = path.LastIndexOf('/');
            if (slash > 0 && _children.TryGetValue(path[..slash], out var siblings))
            {
                siblings.Add(path);
            }
        }

        private sealed record Entry(bool IsDirectory, byte[] Content, SftpFileAttributes Attributes, bool DenyStat, bool DenyList, bool DenyOpen);
    }

    // Two throwaway RSA host keys generated per run: A is pinned, B is "another server".
    private sealed class SyntheticHostKey
    {
        public static readonly SyntheticHostKey A = new();
        public static readonly SyntheticHostKey B = new();

        private readonly KeyHostAlgorithm _algorithm;

        private SyntheticHostKey()
        {
            using var rsa = RSA.Create(2048);
            var keyFile = new PrivateKeyFile(new MemoryStream(Encoding.ASCII.GetBytes(rsa.ExportRSAPrivateKeyPem())));
            _algorithm = keyFile.HostKeyAlgorithms.OfType<KeyHostAlgorithm>().First();
            Fingerprint = HostKeyPolicy.NormalizeFingerprint(NewEventArgs().FingerPrintSHA256)!;
        }

        public string Fingerprint { get; }

        public HostKeyEventArgs NewEventArgs() => new(_algorithm);
    }

    private static class SyntheticAttributes
    {
        private static readonly DateTime Stamp = new(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc);

        public static SftpFileAttributes File(long size) => Create(0x8000 | 0x1A4, size); // S_IFREG | 0644

        public static SftpFileAttributes Directory() => Create(0x4000 | 0x1ED, 4096); // S_IFDIR | 0755

        // SSH.NET 2026.0.0 has no public constructor for SftpFileAttributes; the
        // internal one is used for synthetic data only, as in DirectoryListingTests.
        private static SftpFileAttributes Create(uint mode, long size)
        {
            var ctor = typeof(SftpFileAttributes).GetConstructor(
                BindingFlags.Instance | BindingFlags.NonPublic,
                new[] { typeof(DateTime), typeof(DateTime), typeof(long), typeof(int), typeof(int), typeof(uint), typeof(Dictionary<string, string>) });
            Assert.NotNull(ctor);
            return (SftpFileAttributes)ctor!.Invoke(new object?[] { Stamp, Stamp, size, 1000, 1000, mode, null });
        }
    }

    // Minimal ISftpFile for listings; mutating members are not used by listing.
    private sealed class SyntheticSftpFile : ISftpFile
    {
        public SyntheticSftpFile(string fullName, string name, SftpFileAttributes attributes)
        {
            FullName = fullName;
            Name = name;
            Attributes = attributes;
        }

        public SftpFileAttributes Attributes { get; }

        public string FullName { get; }

        public string Name { get; }

        public DateTime LastAccessTime { get => Attributes.LastAccessTime; set => throw new NotSupportedException(); }

        public DateTime LastWriteTime { get => Attributes.LastWriteTime; set => throw new NotSupportedException(); }

        public DateTime LastAccessTimeUtc { get => Attributes.LastAccessTimeUtc; set => throw new NotSupportedException(); }

        public DateTime LastWriteTimeUtc { get => Attributes.LastWriteTimeUtc; set => throw new NotSupportedException(); }

        public long Length => Attributes.Size;

        public int UserId { get => 1000; set => throw new NotSupportedException(); }

        public int GroupId { get => 1000; set => throw new NotSupportedException(); }

        public bool IsSocket => false;

        public bool IsSymbolicLink => false;

        public bool IsRegularFile => Attributes.IsRegularFile;

        public bool IsBlockDevice => false;

        public bool IsDirectory => Attributes.IsDirectory;

        public bool IsCharacterDevice => false;

        public bool IsNamedPipe => false;

        public bool OwnerCanRead { get => true; set => throw new NotSupportedException(); }

        public bool OwnerCanWrite { get => true; set => throw new NotSupportedException(); }

        public bool OwnerCanExecute { get => IsDirectory; set => throw new NotSupportedException(); }

        public bool GroupCanRead { get => true; set => throw new NotSupportedException(); }

        public bool GroupCanWrite { get => false; set => throw new NotSupportedException(); }

        public bool GroupCanExecute { get => IsDirectory; set => throw new NotSupportedException(); }

        public bool OthersCanRead { get => true; set => throw new NotSupportedException(); }

        public bool OthersCanWrite { get => false; set => throw new NotSupportedException(); }

        public bool OthersCanExecute { get => IsDirectory; set => throw new NotSupportedException(); }

        public void SetPermissions(short mode) => throw new NotSupportedException();

        public void Delete() => throw new NotSupportedException();

        public Task DeleteAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public void MoveTo(string destFileName) => throw new NotSupportedException();

        public void UpdateStatus() => throw new NotSupportedException();
    }

    // A TimeProvider whose clock moves only when the test calls Advance. Timer
    // callbacks run on the thread pool, as System.Threading.Timer's do, so
    // Task.Delay(…, timeProvider) and CreateTimer behave as in production.
    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object _lock = new();
        private readonly List<ManualTimer> _timers = new();
        private DateTimeOffset _now = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
            {
                return _now;
            }
        }

        public override long GetTimestamp()
        {
            lock (_lock)
            {
                return _now.UtcTicks;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        // Moves the clock forward, firing every timer that falls due in order.
        // Returns how many timer callbacks were queued.
        public int Advance(TimeSpan by)
        {
            var due = new List<ManualTimer>();
            lock (_lock)
            {
                var target = _now + by;
                while (true)
                {
                    ManualTimer? next = null;
                    foreach (var timer in _timers)
                    {
                        if (timer.Due is { } at && at <= target && (next is null || at < next.Due))
                        {
                            next = timer;
                        }
                    }

                    if (next is null)
                    {
                        break;
                    }

                    if (next.Due > _now)
                    {
                        _now = next.Due.Value;
                    }

                    next.Due = next.Period is { } period ? _now + period : null;
                    due.Add(next);
                }

                _now = target;
            }

            foreach (var timer in due)
            {
                ThreadPool.UnsafeQueueUserWorkItem(_ => timer.Fire(), null);
            }

            return due.Count;
        }

        internal bool Change(ManualTimer timer, TimeSpan dueTime, TimeSpan period)
        {
            var fireNow = false;
            lock (_lock)
            {
                if (timer.Disposed)
                {
                    return false;
                }

                timer.Period = period == Timeout.InfiniteTimeSpan || period <= TimeSpan.Zero ? null : period;
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    timer.Due = null;
                }
                else if (dueTime <= TimeSpan.Zero)
                {
                    fireNow = true;
                    timer.Due = timer.Period is { } p ? _now + p : null;
                }
                else
                {
                    timer.Due = _now + dueTime;
                }

                if (!_timers.Contains(timer))
                {
                    _timers.Add(timer);
                }
            }

            if (fireNow)
            {
                ThreadPool.UnsafeQueueUserWorkItem(_ => timer.Fire(), null);
            }

            return true;
        }

        internal void Remove(ManualTimer timer)
        {
            lock (_lock)
            {
                timer.Disposed = true;
                timer.Due = null;
                _timers.Remove(timer);
            }
        }
    }

    private sealed class ManualTimer : ITimer
    {
        private readonly ManualTimeProvider _provider;
        private readonly TimerCallback _callback;
        private readonly object? _state;

        public ManualTimer(ManualTimeProvider provider, TimerCallback callback, object? state)
        {
            _provider = provider;
            _callback = callback;
            _state = state;
        }

        internal DateTimeOffset? Due { get; set; }

        internal TimeSpan? Period { get; set; }

        internal bool Disposed { get; set; }

        public bool Change(TimeSpan dueTime, TimeSpan period) => _provider.Change(this, dueTime, period);

        public void Fire()
        {
            if (!Disposed)
            {
                _callback(_state);
            }
        }

        public void Dispose() => _provider.Remove(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
