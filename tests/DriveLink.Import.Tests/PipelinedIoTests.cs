using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using DriveLink.Models;
using DriveLink.Services;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;
using Xunit;
using FspFileInfo = Fsp.Interop.FileInfo;

namespace DriveLink.Import.Tests;

// Acceptance tests for the isolated parts of docs/specs/sftp-pipelined-io.md
// (version 2, with the sequential-writes clarification agreed on 2026-12-20):
// PIPE-1 to PIPE-6, PIPE-8, PIPE-10, and the clarification's switch from a
// streamed upload to handles (PIPE-5, PIPE-7). Written from the agreed criteria
// before the change exists.
//
// No network, SFTP server, mounted WinFsp drive or DPAPI. The file system runs on
// a real SftpConnectionOwner whose connections come from a synthetic factory over
// an in-memory store. The store models what SSH.NET does on one connection:
//   - a file handle (ISftpConnection.Open) whose Read returns at most one SFTP
//     reply (32 KiB here) per call, and whose Write is one SFTP write that the
//     caller waits on until the server acknowledges it;
//   - a streamed upload (SSH.NET's public SftpClient.UploadFile, fed by a stream)
//     that keeps many writes outstanding on one handle and reports the bytes the
//     server has acknowledged through its progress callback.
// The store can hold acknowledgements until the test releases them, and can fail
// one chosen write. Expected results come from these schedules, never from the
// production writer's own counters.
//
// "Write target" means one SFTP handle or one streamed upload that carries file
// data. A handle opened by Create that never carries data is not counted.
//
// Seam these tests assume (not present yet; see the spec's "Handoff to
// implementation: test seams"). It is a default interface member, so existing
// fakes keep compiling; SyntheticConnection.UploadFile below implements it
// implicitly once it exists with exactly this signature:
//     void ISftpConnection.UploadFile(Stream input, string path, bool canOverride,
//         Action<ulong>? uploadCallback) => throw new NotSupportedException();
// Until it exists the tests still compile; the planned red is assertion failures.
//
// Not covered here (live gap, conformance harness and probe only): PIPE-7's full
// random-access, append, truncate and overwrite battery against a real server,
// PIPE-9's live rates and SHA-256 checks, and PIPE-10 measured during a live run.
public sealed class PipelinedIoTests
{
    private const int StatusSuccess = 0;
    private const int StatusEndOfFile = unchecked((int)0xC0000011);
    private const int StatusAccessDenied = unchecked((int)0xC0000022);

    // FILE_GENERIC_READ and FILE_GENERIC_READ | FILE_GENERIC_WRITE, as WinFsp passes them.
    private const uint ReadAccess = 0x00120089;
    private const uint ReadWriteAccess = 0x0012019F;
    private const uint NormalFileAttributes = 0x80;

    private const int KiB = 1024;
    private const int MiB = 1024 * KiB;

    // One SFTP reply's worth: the most the synthetic handle returns per Read call.
    private const int SftpReply = 32 * KiB;

    // A Windows read request as measured on 2026-12-19.
    private const int WindowsRead = 512 * KiB;

    // PIPE-2: blocks written and the outstanding writes required on one target.
    private const int BlockSize = 32 * KiB;
    private const int MinOutstanding = 4;

    // PIPE-3: the documented window of unacknowledged data per file (accepted
    // default, spec open question 3).
    private const long WindowBytes = 4 * MiB;

    // ADR 0002: connections per server and account.
    private const int Budget = 3;

    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(20);

    // ---------------------------------------------------------------------
    // PIPE-1: a Read returns the whole request, or everything up to end of file.
    // ---------------------------------------------------------------------

    [Theory(Timeout = 60000)]
    [InlineData(0L, ReadShape.OneReplyPerCall)]
    [InlineData(300_001L, ReadShape.OneReplyPerCall)]
    [InlineData(1_048_576L, ReadShape.OneReplyPerCall)]
    [InlineData(0L, ReadShape.Irregular)]
    [InlineData(777_777L, ReadShape.Irregular)]
    public void ReadWithAtLeast512KiBRemainingReturns512KiBOfExactBytes(long offset, ReadShape shape)
    {
        using var rig = new Rig();
        var content = SyntheticBytes(2 * MiB, seed: 101);
        rig.Store.SetFile(Rig.Remote(Rig.DataFile), content);
        rig.Store.UseReadShape(shape);
        var (node, desc) = rig.Open(Rig.DataFile);

        var status = ReadAt(rig.Fs, node, desc, offset, WindowsRead, out var data);

        Assert.True(status == StatusSuccess, $"Read of 512 KiB at {offset} returned {Describe(status)}.");
        Assert.True(data.Length == WindowsRead,
            $"Read of 512 KiB at offset {offset} with {content.Length - offset} bytes remaining returned {data.Length} bytes " +
            $"over a source that returns at most {SftpReply / KiB} KiB per call ({shape}); PIPE-1 requires all {WindowsRead}.");
        AssertSameBytes(content.AsSpan((int)offset, WindowsRead).ToArray(), data, $"512 KiB read at {offset}");
        rig.Close(node, desc);
    }

    [Fact(Timeout = 60000)]
    public void SequentialReadsOfAWholeFileEachFillTheRequestUntilEndOfFile()
    {
        using var rig = new Rig();
        var content = SyntheticBytes(2 * MiB + 12_345, seed: 102);
        rig.Store.SetFile(Rig.Remote(Rig.DataFile), content);
        var (node, desc) = rig.Open(Rig.DataFile);

        var received = new MemoryStream();
        long offset = 0;
        var calls = 0;
        while (true)
        {
            var status = ReadAt(rig.Fs, node, desc, offset, WindowsRead, out var data);
            calls++;
            Assert.True(calls <= 64, "Sequential reads never reached end of file.");
            if (status == StatusEndOfFile)
            {
                Assert.Empty(data);
                break;
            }

            Assert.True(status == StatusSuccess, $"Read at {offset} returned {Describe(status)}.");
            var expected = (int)Math.Min(WindowsRead, content.Length - offset);
            Assert.True(data.Length == expected,
                $"Read {calls} at offset {offset} returned {data.Length} bytes; expected {expected} " +
                "(the whole request, or exactly the bytes left before end of file).");
            received.Write(data);
            offset += data.Length;
        }

        Assert.Equal(content.Length, offset);
        AssertSameBytes(content, received.ToArray(), "file read in 512 KiB requests");
        rig.Close(node, desc);
    }

    [Theory(Timeout = 60000)]
    [InlineData(100_000)]
    [InlineData(1)]
    [InlineData(SftpReply + 1)]
    public void ReadWithFewerBytesRemainingReturnsExactlyThoseBytes(int remaining)
    {
        using var rig = new Rig();
        var content = SyntheticBytes(MiB + 4_321, seed: 103);
        rig.Store.SetFile(Rig.Remote(Rig.DataFile), content);
        var (node, desc) = rig.Open(Rig.DataFile);
        long offset = content.Length - remaining;

        var status = ReadAt(rig.Fs, node, desc, offset, WindowsRead, out var data);

        Assert.True(status == StatusSuccess, $"Read of the last {remaining} bytes returned {Describe(status)}.");
        Assert.True(data.Length == remaining,
            $"Read of 512 KiB with {remaining} bytes before end of file returned {data.Length} bytes; expected exactly {remaining}.");
        AssertSameBytes(content.AsSpan((int)offset).ToArray(), data, "tail of the file");
        rig.Close(node, desc);
    }

    [Theory(Timeout = 60000)]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(4096L)]
    [InlineData(10L * 1024 * 1024)]
    public void ReadAtOrPastEndOfFileReturnsEndOfFile(long pastEnd)
    {
        using var rig = new Rig();
        var content = SyntheticBytes(300_000, seed: 104);
        rig.Store.SetFile(Rig.Remote(Rig.DataFile), content);
        var (node, desc) = rig.Open(Rig.DataFile);

        var status = ReadAt(rig.Fs, node, desc, content.Length + pastEnd, WindowsRead, out var data);

        Assert.True(status == StatusEndOfFile,
            $"Read {pastEnd} bytes past end of file returned {Describe(status)} with {data.Length} bytes; expected STATUS_END_OF_FILE.");
        Assert.Empty(data);
        rig.Close(node, desc);
    }

    // ---------------------------------------------------------------------
    // PIPE-2: sequential writes keep several writes outstanding on one target
    // and open no further target or connection.
    // ---------------------------------------------------------------------

    [Fact(Timeout = 60000)]
    public void EightSequentialBlocksHaveAtLeastFourOutstandingOnOneTargetBeforeAnyIsReleased()
    {
        using var rig = new Rig();
        var path = Rig.Remote(Rig.NewFile);
        var blocks = Blocks(8, BlockSize, seed: 201);
        var (node, desc) = rig.Create(Rig.NewFile);
        rig.Store.Hold();

        var writer = Background(() => WriteSequential(rig.Fs, node, desc, blocks));
        WaitUntil(() => rig.Store.MaxOutstandingOnOneTarget(path) >= MinOutstanding, TimeSpan.FromSeconds(5));
        Thread.Sleep(Settle);

        // Snapshot before anything is released.
        var maxOutstanding = rig.Store.MaxOutstandingOnOneTarget(path);
        var targets = rig.Store.TargetsWithData(path);
        var acknowledgedBeforeRelease = rig.Store.AcknowledgedBytes(path);
        var connectionsDuringWrites = rig.Factory.AttemptsSince(rig.AttemptsAtMount);

        rig.Store.ReleaseAll();
        var statuses = Await(writer, "the eight Write calls");
        var flush = FlushStatus(rig.Fs, node, desc);
        rig.Cleanup(Rig.NewFile, node, desc);

        Assert.Equal(0, acknowledgedBeforeRelease);
        Assert.True(maxOutstanding >= MinOutstanding,
            $"At most {maxOutstanding} write(s) were outstanding on one target before any was released; PIPE-2 requires at least {MinOutstanding}. " +
            $"Targets that carried data: {Describe(targets)}. (If writes use a streamed upload, ISftpConnection.UploadFile must have the " +
            "signature in the spec's test-seam handoff, or this fake is never called.)");
        Assert.True(targets.Count == 1,
            $"The eight sequential blocks were carried by {targets.Count} write targets ({Describe(targets)}); PIPE-2 allows one.");
        Assert.True(connectionsDuringWrites == 0,
            $"{connectionsDuringWrites} connection attempt(s) were made while writing; PIPE-2 allows none.");
        Assert.All(statuses, s => Assert.Equal(StatusSuccess, s));
        Assert.True(flush == StatusSuccess, $"Flush after release returned {Describe(flush)}.");
        AssertSameBytes(Concat(blocks), rig.Store.Content(path), "file after the eight blocks were released");
        Assert.True(rig.Store.AcknowledgedBytes(path) == 8L * BlockSize,
            $"The server acknowledged {rig.Store.AcknowledgedBytes(path)} bytes for {8 * BlockSize} written; each block must be written once.");
    }

    // ---------------------------------------------------------------------
    // PIPE-3: unacknowledged data stays within the 4 MiB window, and Write waits
    // rather than letting memory grow.
    // ---------------------------------------------------------------------

    [Fact(Timeout = 90000)]
    public void UnacknowledgedDataNeverExceedsTheWindowAndWriteWaitsWhenItIsFull()
    {
        using var rig = new Rig();
        var path = Rig.Remote(Rig.NewFile);
        const int Block = 64 * KiB;
        var blocks = Blocks(128, Block, seed: 301);   // 8 MiB, twice the window
        var (node, desc) = rig.Create(Rig.NewFile);
        rig.Store.Hold();

        long accepted = 0;
        long worstExcess = long.MinValue;
        var failedStatus = StatusSuccess;
        var writer = Background(() =>
        {
            long offset = 0;
            foreach (var block in blocks)
            {
                var status = WriteAt(rig.Fs, node, desc, offset, block, out _);
                if (status != StatusSuccess)
                {
                    failedStatus = status;
                    return false;
                }

                offset += block.Length;
                Interlocked.Add(ref accepted, block.Length);

                // Acknowledged bytes only grow, so reading them after the call
                // returned can only understate the excess, never invent one.
                var excess = Interlocked.Read(ref accepted) - rig.Store.AcknowledgedBytes(path) - WindowBytes;
                InterlockedMax(ref worstExcess, excess);
            }

            return true;
        });

        WaitForStall(() => Interlocked.Read(ref accepted), writer);
        var acceptedWhileHeld = Interlocked.Read(ref accepted);
        var writerFinishedWhileHeld = writer.IsCompleted;
        var maxOutstanding = rig.Store.MaxOutstandingOnOneTarget(path);
        var targets = rig.Store.TargetsWithData(path);

        // Release a little at a time; the writer may move on, but only by what was acknowledged.
        var excessAfterPartialRelease = new List<long>();
        for (var step = 0; step < 3 && !writer.IsCompleted; step++)
        {
            rig.Store.ReleaseOldest(16);
            WaitForStall(() => Interlocked.Read(ref accepted), writer);
            excessAfterPartialRelease.Add(Interlocked.Read(ref accepted) - rig.Store.AcknowledgedBytes(path) - WindowBytes);
        }

        rig.Store.ReleaseAll();
        var completed = Await(writer, "the 8 MiB of writes after release");
        rig.Cleanup(Rig.NewFile, node, desc);

        Assert.False(writerFinishedWhileHeld,
            $"All {blocks.Length * (long)Block / MiB} MiB were accepted while the server acknowledged nothing; " +
            $"Write must wait once {WindowBytes / MiB} MiB are unacknowledged (PIPE-3).");
        Assert.True(acceptedWhileHeld <= WindowBytes,
            $"{acceptedWhileHeld} bytes were accepted with nothing acknowledged; the window is {WindowBytes}.");
        Assert.True(acceptedWhileHeld >= MinOutstanding * (long)Block,
            $"Only {acceptedWhileHeld} bytes were accepted before Write waited; the window must hold at least {MinOutstanding} writes.");
        Assert.True(maxOutstanding >= MinOutstanding,
            $"At most {maxOutstanding} write(s) were outstanding on one target; the window must keep at least {MinOutstanding} in flight.");
        Assert.True(targets.Count == 1, $"Sequential writes used {targets.Count} write targets ({Describe(targets)}); one is allowed.");
        Assert.All(excessAfterPartialRelease, e => Assert.True(e <= 0,
            $"After a partial release, accepted minus acknowledged data exceeded the window by {e} bytes."));
        Assert.True(worstExcess <= 0, $"Accepted minus acknowledged data exceeded the {WindowBytes}-byte window by {worstExcess} bytes.");
        Assert.True(completed, $"A Write failed with {Describe(failedStatus)} after release.");
        AssertSameBytes(Concat(blocks), rig.Store.Content(path), "8 MiB file after release");
    }

    // ---------------------------------------------------------------------
    // PIPE-4: Flush and last-handle Cleanup wait for every acknowledgement.
    // ---------------------------------------------------------------------

    [Fact(Timeout = 60000)]
    public void FlushDoesNotReturnUntilEveryAcceptedByteIsAcknowledged()
    {
        using var rig = new Rig();
        var path = Rig.Remote(Rig.NewFile);
        var blocks = Blocks(8, BlockSize, seed: 401);
        var (node, desc) = rig.Create(Rig.NewFile);
        rig.Store.Hold();

        var writer = Background(() => WriteSequential(rig.Fs, node, desc, blocks));
        WaitForStall(() => rig.Store.WritesIssued(path), writer);
        var flush = Background(() => FlushStatus(rig.Fs, node, desc));
        var returnedWhileHeld = flush.Wait(Settle);
        var acknowledgedWhenHeld = rig.Store.AcknowledgedBytes(path);

        rig.Store.ReleaseAll();
        var writes = Await(writer, "the Write calls");
        var flushStatus = Await(flush, "Flush after release");
        var contentWhenFlushReturned = rig.Store.Content(path);

        // A separate reader (a second handle on the same mount) sees the whole file.
        var (readerNode, readerDesc) = rig.Open(Rig.NewFile);
        var readBack = ReadWhole(rig.Fs, readerNode, readerDesc, Concat(blocks).Length);
        rig.Close(readerNode, readerDesc);
        rig.Cleanup(Rig.NewFile, node, desc);

        Assert.False(returnedWhileHeld && flush.Result == StatusSuccess,
            $"Flush returned success while {8 * BlockSize - acknowledgedWhenHeld} accepted bytes were unacknowledged (PIPE-4).");
        Assert.All(writes, s => Assert.Equal(StatusSuccess, s));
        Assert.True(flushStatus == StatusSuccess, $"Flush after release returned {Describe(flushStatus)}.");
        AssertSameBytes(Concat(blocks), contentWhenFlushReturned, "server copy when Flush returned");
        AssertSameBytes(Concat(blocks), readBack, "separate reader after Flush");
    }

    [Fact(Timeout = 60000)]
    public void LastHandleCleanupDoesNotReturnUntilEveryAcceptedByteIsAcknowledged()
    {
        using var rig = new Rig();
        var path = Rig.Remote(Rig.NewFile);
        var blocks = Blocks(8, BlockSize, seed: 402);
        var log = new List<string>();
        using var capture = LoggingService.Capture(line =>
        {
            lock (log)
            {
                log.Add(line);
            }
        });
        var failures = new List<string>();
        rig.Fs.DeferredWriteFailed += (p, _) =>
        {
            lock (failures)
            {
                failures.Add(p);
            }
        };
        var (node, desc) = rig.Create(Rig.NewFile);
        rig.Store.Hold();

        var writer = Background(() => WriteSequential(rig.Fs, node, desc, blocks));
        WaitForStall(() => rig.Store.WritesIssued(path), writer);
        var cleanup = Background(() =>
        {
            rig.Fs.Cleanup(node, desc, Rig.NewFile, 0);
            return true;
        });
        var returnedWhileHeld = cleanup.Wait(Settle);

        rig.Store.ReleaseAll();
        var writes = Await(writer, "the Write calls");
        Await(cleanup, "Cleanup after release");
        var contentWhenCleanupReturned = rig.Store.Content(path);
        rig.Fs.Close(node, desc);

        Assert.False(returnedWhileHeld, "Last-handle Cleanup returned while accepted writes were unacknowledged (PIPE-4).");
        Assert.All(writes, s => Assert.Equal(StatusSuccess, s));
        Assert.Empty(failures);
        AssertSameBytes(Concat(blocks), contentWhenCleanupReturned, "server copy when Cleanup returned");
    }

    // ---------------------------------------------------------------------
    // PIPE-5: a failed outstanding write is never reported as success.
    // ---------------------------------------------------------------------

    [Fact(Timeout = 60000)]
    public void AFailedOutstandingWriteIsReturnedByFlush()
    {
        using var rig = new Rig();
        var path = Rig.Remote(Rig.NewFile);
        var blocks = Blocks(8, BlockSize, seed: 501);
        using var capture = LoggingService.Capture(_ => { });
        var (node, desc) = rig.Create(Rig.NewFile);
        rig.Store.Hold();
        rig.Store.FailNthWriteFromNow(3);

        var writer = Background(() => WriteSequential(rig.Fs, node, desc, blocks));
        WaitForStall(() => rig.Store.WritesIssued(path), writer);
        rig.Store.ReleaseAll();
        var writes = Await(writer, "the Write calls");
        var flush = Await(Background(() => FlushStatus(rig.Fs, node, desc)), "Flush after the failure");
        rig.Cleanup(Rig.NewFile, node, desc);

        Assert.Equal(1, rig.Store.FailuresInjected);
        var reportedByWrite = writes.Any(s => s != StatusSuccess);
        Assert.True(reportedByWrite || flush != StatusSuccess,
            "A write the server failed was reported by neither Write nor Flush: Flush returned STATUS_SUCCESS (PIPE-5).");
    }

    [Fact(Timeout = 60000)]
    public void AFailedOutstandingWriteIsReportedAtLastHandleCleanup()
    {
        using var rig = new Rig();
        var path = Rig.Remote(Rig.NewFile);
        var blocks = Blocks(8, BlockSize, seed: 502);
        var log = new List<string>();
        using var capture = LoggingService.Capture(line =>
        {
            lock (log)
            {
                log.Add(line);
            }
        });
        var failures = new List<(string Path, Exception Error)>();
        rig.Fs.DeferredWriteFailed += (p, e) =>
        {
            lock (failures)
            {
                failures.Add((p, e));
            }
        };
        var (node, desc) = rig.Create(Rig.NewFile);
        rig.Store.Hold();
        rig.Store.FailNthWriteFromNow(5);

        var writer = Background(() => WriteSequential(rig.Fs, node, desc, blocks));
        WaitForStall(() => rig.Store.WritesIssued(path), writer);
        var release = Background(() =>
        {
            Thread.Sleep(200);
            rig.Store.ReleaseAll();
            return true;
        });
        var writes = Await(writer, "the Write calls");
        rig.Fs.Cleanup(node, desc, Rig.NewFile, 0);
        Await(release, "the release");
        rig.Fs.Close(node, desc);

        Assert.Equal(1, rig.Store.FailuresInjected);
        var reportedByWrite = writes.Any(s => s != StatusSuccess);
        Assert.True(reportedByWrite || failures.Any(f => f.Path == path),
            "A write the server failed was reported neither by Write nor as a deferred write failure at Cleanup (PIPE-5).");
        if (!reportedByWrite)
        {
            lock (log)
            {
                Assert.Contains(log, line => line.Contains("DeferredWriteFailed", StringComparison.Ordinal));
            }
        }
    }

    // ---------------------------------------------------------------------
    // PIPE-6: read-after-write on the same open handle.
    // ---------------------------------------------------------------------

    [Fact(Timeout = 60000)]
    public void ReadAfterWriteOnTheSameOpenHandleReturnsTheWrittenBytes()
    {
        using var rig = new Rig();
        var blocks = Blocks(8, BlockSize, seed: 601);
        var all = Concat(blocks);
        var (node, desc) = rig.Create(Rig.NewFile);

        Assert.All(WriteSequential(rig.Fs, node, desc, blocks), s => Assert.Equal(StatusSuccess, s));

        foreach (var offset in new long[] { 0, 5 * BlockSize, 16 * KiB, 7 * BlockSize })
        {
            var status = ReadAt(rig.Fs, node, desc, offset, SftpReply, out var data);
            Assert.True(status == StatusSuccess, $"Read-after-write at {offset} returned {Describe(status)}.");
            Assert.True(data.Length == SftpReply, $"Read-after-write at {offset} returned {data.Length} bytes of {SftpReply}.");
            AssertSameBytes(all.AsSpan((int)offset, SftpReply).ToArray(), data, $"read-after-write at {offset}");
        }

        rig.Cleanup(Rig.NewFile, node, desc);
    }

    [Fact(Timeout = 60000)]
    public void ReadAfterWriteWhileWritesAreUnacknowledgedReturnsTheWrittenBytes()
    {
        using var rig = new Rig();
        var path = Rig.Remote(Rig.NewFile);
        var blocks = Blocks(8, BlockSize, seed: 602);
        var all = Concat(blocks);
        var (node, desc) = rig.Create(Rig.NewFile);
        rig.Store.Hold();

        var writer = Background(() => WriteSequential(rig.Fs, node, desc, blocks));
        WaitForStall(() => rig.Store.WritesIssued(path), writer);
        var reader = Background(() =>
        {
            var status = ReadAt(rig.Fs, node, desc, 5 * BlockSize, SftpReply, out var data);
            return (status, data);
        });
        Thread.Sleep(300);
        rig.Store.ReleaseAll();
        var (readStatus, readData) = Await(reader, "read-after-write");
        Assert.All(Await(writer, "the Write calls"), s => Assert.Equal(StatusSuccess, s));
        rig.Cleanup(Rig.NewFile, node, desc);

        Assert.True(readStatus == StatusSuccess, $"Read-after-write returned {Describe(readStatus)}.");
        AssertSameBytes(all.AsSpan(5 * BlockSize, SftpReply).ToArray(), readData, "read-after-write of block 5");
    }

    // ---------------------------------------------------------------------
    // Clarification (PIPE-5, PIPE-7): a writer that stops being sequential keeps
    // every byte in place when writes switch from the streamed upload to handles.
    // ---------------------------------------------------------------------

    public static TheoryData<string> SwitchPatterns => new()
    {
        "seek back and rewrite a block",
        "rewrite the first block after the last",
        "write past a gap, then fill it",
        "unaligned overlapping rewrite",
    };

    [Theory(Timeout = 60000)]
    [MemberData(nameof(SwitchPatterns))]
    public void WriterThatStopsBeingSequentialKeepsEveryByteInPlace(string pattern)
    {
        using var rig = new Rig();
        var path = Rig.Remote(Rig.NewFile);
        var writes = Pattern(pattern, seed: 701);
        var (node, desc) = rig.Create(Rig.NewFile);

        foreach (var (offset, data) in writes)
        {
            var status = WriteAt(rig.Fs, node, desc, offset, data, out var transferred);
            Assert.True(status == StatusSuccess, $"{pattern}: write of {data.Length} at {offset} returned {Describe(status)}.");
            Assert.Equal((uint)data.Length, transferred);
        }

        var flush = FlushStatus(rig.Fs, node, desc);
        rig.Cleanup(Rig.NewFile, node, desc);

        Assert.True(flush == StatusSuccess, $"{pattern}: Flush returned {Describe(flush)}.");
        AssertSameBytes(Apply(writes), rig.Store.Content(path), $"{pattern}: final file");
    }

    [Theory(Timeout = 60000)]
    [InlineData(false)]
    [InlineData(true)]
    public void SeekBackWhileSequentialWritesAreOutstandingKeepsTheNewerBytes(bool rewriteIntoGap)
    {
        using var rig = new Rig();
        var path = Rig.Remote(Rig.NewFile);
        var blocks = Blocks(8, BlockSize, seed: 702);
        var (node, desc) = rig.Create(Rig.NewFile);
        rig.Store.Hold();

        var writer = Background(() => WriteSequential(rig.Fs, node, desc, blocks));
        WaitForStall(() => rig.Store.WritesIssued(path), writer);

        // Not sequential any more: rewrite block 1 (and optionally write past a gap).
        var later = new List<(long Offset, byte[] Data)> { (1L * BlockSize, SyntheticBytes(BlockSize, seed: 703)) };
        if (rewriteIntoGap)
        {
            later.Add((11L * BlockSize, SyntheticBytes(BlockSize, seed: 704)));
        }

        var nonSequential = Background(() => later.Select(w => WriteAt(rig.Fs, node, desc, w.Offset, w.Data, out _)).ToList());
        Thread.Sleep(Settle);

        // Writes on different targets may be answered in any order (handles can sit on
        // different shared connections); the store answers the newest target first.
        rig.Store.ReleaseAll();
        Assert.All(Await(writer, "the sequential writes"), s => Assert.Equal(StatusSuccess, s));
        Assert.All(Await(nonSequential, "the non-sequential writes"), s => Assert.Equal(StatusSuccess, s));
        var flush = FlushStatus(rig.Fs, node, desc);
        rig.Cleanup(Rig.NewFile, node, desc);

        var expected = Apply(blocks.Select((b, i) => ((long)i * BlockSize, b)).Concat(later).ToList());
        Assert.True(flush == StatusSuccess, $"Flush returned {Describe(flush)}.");
        AssertSameBytes(expected, rig.Store.Content(path), "file after a seek back while writes were outstanding");
    }

    [Fact(Timeout = 60000)]
    public void FailureInTheSequentialPartIsStillReportedAfterTheWriterSeeksBack()
    {
        using var rig = new Rig();
        var path = Rig.Remote(Rig.NewFile);
        var blocks = Blocks(6, BlockSize, seed: 705);
        using var capture = LoggingService.Capture(_ => { });
        var deferred = 0;
        rig.Fs.DeferredWriteFailed += (_, _) => Interlocked.Increment(ref deferred);
        var (node, desc) = rig.Create(Rig.NewFile);
        rig.Store.Hold();
        rig.Store.FailNthWriteFromNow(3);

        var writer = Background(() => WriteSequential(rig.Fs, node, desc, blocks));
        WaitForStall(() => rig.Store.WritesIssued(path), writer);
        var rewrite = Background(() => WriteAt(rig.Fs, node, desc, 0, SyntheticBytes(BlockSize, seed: 706), out _));
        Thread.Sleep(Settle);
        rig.Store.ReleaseAll();
        var writes = Await(writer, "the sequential writes");
        var rewriteStatus = Await(rewrite, "the rewrite");
        var flush = FlushStatus(rig.Fs, node, desc);
        rig.Fs.Cleanup(node, desc, Rig.NewFile, 0);
        rig.Fs.Close(node, desc);

        Assert.Equal(1, rig.Store.FailuresInjected);
        var reported = writes.Any(s => s != StatusSuccess) || rewriteStatus != StatusSuccess
            || flush != StatusSuccess || Volatile.Read(ref deferred) > 0;
        Assert.True(reported,
            "A sequential write the server failed before the writer seeked back was never reported: every Write, Flush " +
            "and Cleanup looked successful (PIPE-5).");
    }

    // ---------------------------------------------------------------------
    // PIPE-8: a read-only mount refuses writes and leaves the file unchanged.
    // ---------------------------------------------------------------------

    [Theory(Timeout = 60000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ReadOnlyMountRefusesWritesWithAccessDeniedAndLeavesTheFileUnchanged(bool writeToEndOfFile, bool constrainedIo)
    {
        using var rig = new Rig(readOnly: true);
        var path = Rig.Remote(Rig.DataFile);
        var original = SyntheticBytes(200_000, seed: 801);
        rig.Store.SetFile(path, original);
        var (node, desc) = rig.Open(Rig.DataFile);

        var status = WriteAt(rig.Fs, node, desc, 4096, SyntheticBytes(BlockSize, seed: 802), out var transferred,
            writeToEndOfFile, constrainedIo);
        FlushStatus(rig.Fs, node, desc);
        rig.Cleanup(Rig.DataFile, node, desc);

        Assert.True(status == StatusAccessDenied, $"A write on a read-only mount returned {Describe(status)}; expected STATUS_ACCESS_DENIED.");
        Assert.Equal(0u, transferred);
        AssertSameBytes(original, rig.Store.Content(path), "file on the server after a refused write");
        Assert.Empty(rig.Store.TargetsWithData(path));
        Assert.Equal(0, rig.Store.Uploads);
    }

    [Fact(Timeout = 60000)]
    public void ReadOnlyMountRefusesCreatingAFile()
    {
        using var rig = new Rig(readOnly: true);

        var status = rig.Fs.Create(Rig.NewFile, 0, ReadWriteAccess, NormalFileAttributes, null!, 0,
            out _, out _, out FspFileInfo _, out _);

        Assert.True(status == StatusAccessDenied, $"Create on a read-only mount returned {Describe(status)}; expected STATUS_ACCESS_DENIED.");
        Assert.False(rig.Store.Exists(Rig.Remote(Rig.NewFile)), "Create on a read-only mount made a file on the server.");
    }

    // ---------------------------------------------------------------------
    // PIPE-10: no write or read path opens connections beyond the shared owner.
    // ---------------------------------------------------------------------

    [Fact(Timeout = 90000)]
    public void WritesAndReadsOpenNoConnectionBeyondTheSharedOwner()
    {
        using var rig = new Rig();
        var path = Rig.Remote(Rig.NewFile);
        const int Block = 64 * KiB;
        var blocks = Blocks(48, Block, seed: 1001);   // 3 MiB
        var existing = SyntheticBytes(3 * MiB, seed: 1002);
        rig.Store.SetFile(Rig.Remote(Rig.DataFile), existing);

        // Sequential copy with acknowledgements held part of the way.
        var (node, desc) = rig.Create(Rig.NewFile);
        rig.Store.Hold();
        var writer = Background(() => WriteSequential(rig.Fs, node, desc, blocks));
        WaitForStall(() => rig.Store.WritesIssued(path), writer);
        rig.Store.ReleaseAll();
        Assert.All(Await(writer, "the sequential writes"), s => Assert.Equal(StatusSuccess, s));

        // A seek back, read-after-write, and Flush on the same handle.
        var rewrite = SyntheticBytes(Block, seed: 1003);
        Assert.Equal(StatusSuccess, WriteAt(rig.Fs, node, desc, 2L * Block, rewrite, out _));
        Assert.Equal(StatusSuccess, ReadAt(rig.Fs, node, desc, 0, WindowsRead, out _));
        Assert.Equal(StatusSuccess, FlushStatus(rig.Fs, node, desc));

        // Meanwhile another file is read in 512 KiB requests on a second handle.
        var (readNode, readDesc) = rig.Open(Rig.DataFile);
        var readBack = ReadWhole(rig.Fs, readNode, readDesc, existing.Length);
        rig.Close(readNode, readDesc);
        rig.Cleanup(Rig.NewFile, node, desc);

        Assert.True(rig.Factory.AttemptsSince(rig.AttemptsAtMount) == 0,
            $"{rig.Factory.AttemptsSince(rig.AttemptsAtMount)} connection attempt(s) were made by writes and reads; PIPE-10 allows none beyond the owner's.");
        Assert.True(rig.Factory.MaxOpen <= Budget, $"{rig.Factory.MaxOpen} connections were open at once; the budget is {Budget}.");
        Assert.True(rig.Factory.TotalOpened <= Budget, $"{rig.Factory.TotalOpened} connections were opened in all; the budget is {Budget}.");
        AssertSameBytes(existing, readBack, "file read on the second handle");
        var expected = Concat(blocks);
        rewrite.CopyTo(expected, 2 * Block);
        AssertSameBytes(expected, rig.Store.Content(path), "copied file after the rewrite");
    }

    // ---------------------------------------------------------------------
    // Seam contract (spec handoff): the streamed upload is reachable through the
    // connection seam as a default member, so fakes that omit it still compile.
    // ---------------------------------------------------------------------

    [Fact]
    public void StreamedUploadIsADefaultMemberOfTheConnectionSeam()
    {
        var method = typeof(ISftpConnection).GetMethod("UploadFile",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            new[] { typeof(Stream), typeof(string), typeof(bool), typeof(Action<ulong>) });

        Assert.True(method is not null,
            "ISftpConnection has no UploadFile(Stream input, string path, bool canOverride, Action<ulong>? uploadCallback); " +
            "the spec's test-seam handoff names it so sequential writes can use SSH.NET's public streamed upload.");
        Assert.False(method!.IsAbstract, "ISftpConnection.UploadFile must be a default interface member so existing fakes keep compiling.");
    }

    // ---------------------------------------------------------------------
    // Calls into the file system, mapped as WinFsp's host maps exceptions.
    // ---------------------------------------------------------------------

    public enum ReadShape
    {
        // Every underlying read returns min(request, 32 KiB).
        OneReplyPerCall,

        // Underlying reads return varying short counts, never more than 32 KiB.
        Irregular,
    }

    private static int ReadAt(SftpFileSystem fs, object node, object desc, long offset, int length, out byte[] data)
    {
        data = Array.Empty<byte>();
        var buffer = Marshal.AllocHGlobal(length);
        try
        {
            var status = fs.Read(node, desc, buffer, (ulong)offset, (uint)length, out var transferred);
            Assert.True(transferred <= (uint)length, $"Read reported {transferred} bytes for a {length}-byte request.");
            if (status == StatusSuccess || transferred > 0)
            {
                data = new byte[transferred];
                Marshal.Copy(buffer, data, 0, (int)transferred);
            }

            return status;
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

    private static byte[] ReadWhole(SftpFileSystem fs, object node, object desc, int expectedLength)
    {
        var received = new MemoryStream();
        for (var calls = 0; calls < 1000; calls++)
        {
            var status = ReadAt(fs, node, desc, received.Length, WindowsRead, out var data);
            if (status == StatusEndOfFile)
            {
                break;
            }

            Assert.True(status == StatusSuccess, $"Reading back at {received.Length} returned {Describe(status)}.");
            Assert.NotEmpty(data);
            received.Write(data);
            if (received.Length >= expectedLength)
            {
                break;
            }
        }

        return received.ToArray();
    }

    private static int WriteAt(SftpFileSystem fs, object node, object desc, long offset, byte[] data, out uint transferred,
        bool writeToEndOfFile = false, bool constrainedIo = false)
    {
        transferred = 0;
        var buffer = Marshal.AllocHGlobal(data.Length);
        try
        {
            Marshal.Copy(data, 0, buffer, data.Length);
            return fs.Write(node, desc, buffer, (ulong)offset, (uint)data.Length, writeToEndOfFile, constrainedIo,
                out transferred, out FspFileInfo _);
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

    private static List<int> WriteSequential(SftpFileSystem fs, object node, object desc, IReadOnlyList<byte[]> blocks)
    {
        var statuses = new List<int>();
        long offset = 0;
        foreach (var block in blocks)
        {
            statuses.Add(WriteAt(fs, node, desc, offset, block, out _));
            offset += block.Length;
        }

        return statuses;
    }

    private static int FlushStatus(SftpFileSystem fs, object node, object desc)
    {
        try
        {
            return fs.Flush(node, desc, out FspFileInfo _);
        }
        catch (Exception ex)
        {
            return fs.ExceptionHandler(ex);
        }
    }

    // ---------------------------------------------------------------------
    // Synthetic data and expected results
    // ---------------------------------------------------------------------

    private static byte[] SyntheticBytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static byte[][] Blocks(int count, int size, int seed) =>
        Enumerable.Range(0, count).Select(i => SyntheticBytes(size, seed * 1000 + i)).ToArray();

    private static byte[] Concat(IEnumerable<byte[]> blocks) => blocks.SelectMany(b => b).ToArray();

    // The expected file: each write applied in order over zeros, as a server would.
    private static byte[] Apply(IReadOnlyList<(long Offset, byte[] Data)> writes)
    {
        var length = writes.Max(w => w.Offset + w.Data.Length);
        var file = new byte[length];
        foreach (var (offset, data) in writes)
        {
            data.CopyTo(file, offset);
        }

        return file;
    }

    private static List<(long Offset, byte[] Data)> Pattern(string name, int seed)
    {
        var n = 0;
        (long, byte[]) Block(long index) => (index * BlockSize, SyntheticBytes(BlockSize, seed * 100 + n++));
        var writes = new List<(long Offset, byte[] Data)>();
        switch (name)
        {
            case "seek back and rewrite a block":
                writes.AddRange(new[] { Block(0), Block(1), Block(2), Block(3), Block(4), Block(5), Block(2), Block(6), Block(7) });
                break;
            case "rewrite the first block after the last":
                writes.AddRange(new[] { Block(0), Block(1), Block(2), Block(3), Block(4), Block(5), Block(6), Block(7), Block(0) });
                break;
            case "write past a gap, then fill it":
                writes.AddRange(new[] { Block(0), Block(1), Block(2), Block(5), Block(3), Block(4), Block(6) });
                break;
            case "unaligned overlapping rewrite":
                writes.AddRange(new[] { Block(0), Block(1), Block(2), Block(3) });
                writes.Add((50_000, SyntheticBytes(10_000, seed * 100 + n++)));
                writes.Add(Block(4));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(name), name, "Unknown pattern.");
        }

        return writes;
    }

    private static void AssertSameBytes(byte[] expected, byte[] actual, string what)
    {
        var common = Math.Min(expected.Length, actual.Length);
        var firstDifference = -1;
        for (var i = 0; i < common; i++)
        {
            if (expected[i] != actual[i])
            {
                firstDifference = i;
                break;
            }
        }

        Assert.True(firstDifference < 0 && expected.Length == actual.Length,
            $"{what}: expected {expected.Length} bytes, got {actual.Length}" +
            (firstDifference >= 0 ? $"; first difference at offset {firstDifference} (block {firstDifference / BlockSize} of 32 KiB)." : "."));
    }

    private static string Describe(int status) => status switch
    {
        StatusSuccess => "STATUS_SUCCESS",
        StatusEndOfFile => "STATUS_END_OF_FILE",
        StatusAccessDenied => "STATUS_ACCESS_DENIED",
        _ => $"0x{status:X8}",
    };

    private static string Describe(IReadOnlyList<WriteTarget> targets) => targets.Count == 0
        ? "none"
        : string.Join(", ", targets.Select(t => $"{t.Kind} #{t.Id} on connection {t.ConnectionId}: {t.WritesIssued} writes, at most {t.MaxOutstanding} outstanding"));

    // ---------------------------------------------------------------------
    // Waiting helpers. Background work runs on dedicated threads so that a call
    // that blocks (as Write may, by design) never starves the thread pool.
    // ---------------------------------------------------------------------

    private static Task<T> Background<T>(Func<T> work)
    {
        // Thread.Start flows the execution context, so a LoggingService.Capture scope
        // opened by the test also covers the work.
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(work());
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        })
        { IsBackground = true, Name = "pipelined-io-test" };
        thread.Start();
        return completion.Task;
    }

    private static T Await<T>(Task<T> task, string what)
    {
        Assert.True(task.Wait(Generous), $"{what} did not finish within {Generous.TotalSeconds:F0} s.");
        return task.Result;
    }

    // Waits until the observed count stops changing for a settle period, or the task ends.
    private static void WaitForStall(Func<long> progress, Task task)
    {
        var limit = Stopwatch.StartNew();
        var quiet = Stopwatch.StartNew();
        var last = progress();
        while (limit.Elapsed < TimeSpan.FromSeconds(15) && !task.IsCompleted)
        {
            Thread.Sleep(20);
            var now = progress();
            if (now != last)
            {
                last = now;
                quiet.Restart();
            }
            else if (quiet.Elapsed >= Settle)
            {
                return;
            }
        }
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

    private static void InterlockedMax(ref long target, long value)
    {
        long current;
        while ((current = Interlocked.Read(ref target)) < value)
        {
            if (Interlocked.CompareExchange(ref target, value, current) == current)
            {
                return;
            }
        }
    }

    // ---------------------------------------------------------------------
    // Test rig: one mount on a real SftpConnectionOwner over synthetic connections
    // ---------------------------------------------------------------------

    private sealed class Rig : IDisposable
    {
        public const string RemoteRoot = "/home/synthetic";
        public const string DataFile = "\\data\\existing.bin";
        public const string NewFile = "\\data\\copied.bin";

        private readonly SftpConnectionOwner _owner;

        public Rig(bool readOnly = false)
        {
            Store = new SyntheticStore(RemoteRoot);
            Store.AddDirectory(RemoteRoot + "/data");
            Factory = new SyntheticConnectionFactory(Store);
            Registry = new SftpConnectionRegistry(Factory, TimeProvider.System);

            // Synthetic profile: the credential is an opaque placeholder, never a DPAPI
            // blob, and the synthetic factory performs no key exchange (host-key
            // policy is covered by the connection-budget tests).
            var profile = new ConnectionProfile
            {
                DisplayName = "synthetic pipelined io",
                Host = "sftp-pipe.synthetic.invalid",
                Port = 2222,
                Username = "synthetic-user",
                PasswordEncrypted = "SYNTHETIC-opaque-credential",
                RemotePath = RemoteRoot,
                CacheDurationSeconds = 0,
                ConnectionTimeoutSeconds = 15,
                OperationTimeoutSeconds = 30,
                ReadOnlyMount = readOnly,
            };
            _owner = Registry.Acquire(profile);
            Fs = new SftpFileSystem(profile, false, _owner);
            Fs.Connect();

            // The owner fills its budget in the background; wait so that later
            // attempts can only come from the paths under test.
            WaitUntil(() => Factory.TotalOpened >= Budget, TimeSpan.FromSeconds(5));
            Thread.Sleep(100);
            AttemptsAtMount = Factory.Attempts;
        }

        public SyntheticStore Store { get; }

        public SyntheticConnectionFactory Factory { get; }

        public SftpConnectionRegistry Registry { get; }

        public SftpFileSystem Fs { get; }

        public int AttemptsAtMount { get; }

        public static string Remote(string windowsName) => RemoteRoot + windowsName.Replace('\\', '/');

        public (object Node, object Desc) Create(string name)
        {
            var status = Fs.Create(name, 0, ReadWriteAccess, NormalFileAttributes, null!, 0,
                out var node, out var desc, out FspFileInfo _, out _);
            Assert.True(status == StatusSuccess, $"Create {name} returned {Describe(status)}.");
            return (node, desc);
        }

        public (object Node, object Desc) Open(string name)
        {
            var status = Fs.Open(name, 0, ReadAccess, out var node, out var desc, out FspFileInfo _, out _);
            Assert.True(status == StatusSuccess, $"Open {name} returned {Describe(status)}.");
            return (node, desc);
        }

        // Last handle closes: Cleanup (where queued writes finish), then Close.
        public void Cleanup(string name, object node, object desc)
        {
            Fs.Cleanup(node, desc, name, 0);
            Fs.Close(node, desc);
        }

        public void Close(object node, object desc) => Cleanup(DataFile, node, desc);

        public void Dispose()
        {
            // Nothing may stay blocked on a held acknowledgement after the test.
            Store.Shutdown();
            try
            {
                Fs.Disconnect();
                Registry.Release(_owner);
            }
            catch (Exception)
            {
                // Cleanup only; the assertions have already run.
            }
        }
    }

    private sealed class SyntheticConnectionFactory : ISftpConnectionFactory
    {
        private readonly SyntheticStore _store;
        private int _attempts;
        private int _opened;
        private int _open;
        private int _maxOpen;

        public SyntheticConnectionFactory(SyntheticStore store) => _store = store;

        public int Attempts => Volatile.Read(ref _attempts);

        public int TotalOpened => Volatile.Read(ref _opened);

        public int MaxOpen => Volatile.Read(ref _maxOpen);

        public int AttemptsSince(int mark) => Attempts - mark;

        public ISftpConnection Connect(ConnectionProfile profile, EventHandler<HostKeyEventArgs> verifyHostKey,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _attempts);
            var id = Interlocked.Increment(ref _opened);
            var open = Interlocked.Increment(ref _open);
            InterlockedMaxInt(ref _maxOpen, open);
            return new SyntheticConnection(_store, id, () => Interlocked.Decrement(ref _open));
        }

        private static void InterlockedMaxInt(ref int target, int value)
        {
            int current;
            while ((current = Volatile.Read(ref target)) < value)
            {
                if (Interlocked.CompareExchange(ref target, value, current) == current)
                {
                    return;
                }
            }
        }
    }

    // One synthetic SSH session. UploadFile implements the planned default member
    // ISftpConnection.UploadFile implicitly once it exists with this signature.
    private sealed class SyntheticConnection : ISftpConnection
    {
        private readonly SyntheticStore _store;
        private readonly int _id;
        private readonly Action _closed;
        private int _disposed;

        public SyntheticConnection(SyntheticStore store, int id, Action closed)
        {
            _store = store;
            _id = id;
            _closed = closed;
        }

        public bool IsConnected => Volatile.Read(ref _disposed) == 0;

        public SftpFileAttributes GetAttributes(string path)
        {
            ThrowIfDisposed();
            return _store.Stat(path);
        }

        public IEnumerable<ISftpFile> ListDirectory(string path) => throw new NotSupportedException("Listing is not used by these tests.");

        public Stream Open(string path, FileMode mode, FileAccess access)
        {
            ThrowIfDisposed();
            return _store.Open(_id, path, mode, access);
        }

        public void UploadFile(Stream input, string path, bool canOverride, Action<ulong>? uploadCallback)
        {
            ThrowIfDisposed();
            _store.Upload(_id, input, path, canOverride, uploadCallback);
        }

        public void SetAttributes(string path, SftpFileAttributes attributes) => ThrowIfDisposed();

        public byte[] ReadAllBytes(string path)
        {
            ThrowIfDisposed();
            return _store.Content(path);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _closed();
            }
        }

        private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    private sealed class WriteTarget
    {
        public required int Id { get; init; }

        public required string Kind { get; init; }

        public required string Path { get; init; }

        public required int ConnectionId { get; init; }

        public int WritesIssued { get; set; }

        public int Outstanding { get; set; }

        public int MaxOutstanding { get; set; }

        public long AcknowledgedBytes { get; set; }
    }

    private sealed class PendingWrite
    {
        public required WriteTarget Target { get; init; }

        public required long Offset { get; init; }

        public required byte[] Data { get; init; }

        public required long Sequence { get; init; }

        public required bool Fails { get; init; }

        public bool Held { get; set; }

        public ManualResetEventSlim Done { get; } = new(false);

        public Exception? Error { get; set; }
    }

    // The in-memory server. Every data write is one SFTP write request: applied and
    // acknowledged at once, or held until the test releases it.
    private sealed class SyntheticStore
    {
        // SSH.NET's upload reads its input in pieces of at most one SFTP write.
        private const int UploadChunk = 32 * KiB;

        // The fake upload itself never limits outstanding writes much; the window
        // under test is DriveLink's.
        private const int MaxPendingUploadWrites = 1024;

        private static readonly int[] IrregularReads = { 32 * KiB, 1, 4096, 32 * KiB - 1, 7, 20_000, 32 * KiB, 513 };

        private readonly object _lock = new();
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
        private readonly HashSet<string> _directories = new(StringComparer.Ordinal);
        private readonly List<WriteTarget> _targets = new();
        private readonly List<PendingWrite> _held = new();
        private readonly Dictionary<string, long> _acknowledged = new(StringComparer.Ordinal);
        private ReadShape _readShape = ReadShape.OneReplyPerCall;
        private int _readCalls;
        private bool _holding;
        private long _sequence;
        private long _failAt;
        private int _failuresInjected;
        private int _uploads;

        public SyntheticStore(string root) => _directories.Add(root);

        public int FailuresInjected => Volatile.Read(ref _failuresInjected);

        public int Uploads => Volatile.Read(ref _uploads);

        public void AddDirectory(string path)
        {
            lock (_lock)
            {
                _directories.Add(path);
            }
        }

        public void SetFile(string path, byte[] content)
        {
            lock (_lock)
            {
                _files[path] = content.ToArray();
            }
        }

        public bool Exists(string path)
        {
            lock (_lock)
            {
                return _files.ContainsKey(path);
            }
        }

        public byte[] Content(string path)
        {
            lock (_lock)
            {
                return _files.TryGetValue(path, out var content)
                    ? content.ToArray()
                    : throw new SftpPathNotFoundException("Synthetic: no such file.");
            }
        }

        public long Length(string path)
        {
            lock (_lock)
            {
                return _files.TryGetValue(path, out var content) ? content.Length : 0;
            }
        }

        public void UseReadShape(ReadShape shape)
        {
            lock (_lock)
            {
                _readShape = shape;
            }
        }

        // -- Acknowledgement control --

        public void Hold()
        {
            lock (_lock)
            {
                _holding = true;
            }
        }

        // The nth data write from now (1-based, across all targets) fails when it is answered.
        public void FailNthWriteFromNow(int n)
        {
            lock (_lock)
            {
                _failAt = _sequence + n;
            }
        }

        // Answers the oldest held writes, in the order they were sent. Holding continues.
        public void ReleaseOldest(int count)
        {
            lock (_lock)
            {
                foreach (var write in _held.OrderBy(w => w.Sequence).Take(count).ToList())
                {
                    _held.Remove(write);
                    AnswerUnsafe(write);
                }
            }
        }

        // Stops holding and answers every held write. Writes on one target are answered
        // in the order sent (one handle on one connection); different targets are
        // answered newest target first, as separate handles may be.
        public void ReleaseAll()
        {
            lock (_lock)
            {
                _holding = false;
                var order = _held
                    .GroupBy(w => w.Target)
                    .OrderByDescending(g => g.Min(w => w.Sequence))
                    .SelectMany(g => g.OrderBy(w => w.Sequence))
                    .ToList();
                _held.Clear();
                foreach (var write in order)
                {
                    AnswerUnsafe(write);
                }
            }
        }

        public void Shutdown() => ReleaseAll();

        // -- Observations --

        public IReadOnlyList<WriteTarget> TargetsWithData(string path)
        {
            lock (_lock)
            {
                return _targets.Where(t => t.Path == path && t.WritesIssued > 0).ToList();
            }
        }

        public int MaxOutstandingOnOneTarget(string path)
        {
            lock (_lock)
            {
                return _targets.Where(t => t.Path == path).Select(t => t.MaxOutstanding).DefaultIfEmpty(0).Max();
            }
        }

        public long WritesIssued(string path)
        {
            lock (_lock)
            {
                return _targets.Where(t => t.Path == path).Sum(t => t.WritesIssued);
            }
        }

        public long AcknowledgedBytes(string path)
        {
            lock (_lock)
            {
                return _acknowledged.GetValueOrDefault(path);
            }
        }

        // -- Server operations --

        public SftpFileAttributes Stat(string path)
        {
            lock (_lock)
            {
                var key = path.Length > 1 ? path.TrimEnd('/') : path;
                if (_directories.Contains(key))
                {
                    return SyntheticAttributes.Directory();
                }

                if (_files.TryGetValue(key, out var content))
                {
                    return SyntheticAttributes.File(content.Length);
                }

                throw new SftpPathNotFoundException("Synthetic: no such file.");
            }
        }

        public Stream Open(int connectionId, string path, FileMode mode, FileAccess access)
        {
            lock (_lock)
            {
                var exists = _files.ContainsKey(path);
                switch (mode)
                {
                    case FileMode.Open when !exists:
                        throw new SftpPathNotFoundException("Synthetic: no such file.");
                    case FileMode.CreateNew when exists:
                        throw new SshException("Synthetic: file already exists.");
                    case FileMode.Create:
                    case FileMode.CreateNew:
                    case FileMode.Truncate:
                        _files[path] = Array.Empty<byte>();
                        break;
                    case FileMode.OpenOrCreate:
                    case FileMode.Append:
                        if (!exists)
                        {
                            _files[path] = Array.Empty<byte>();
                        }

                        break;
                }

                var target = NewTargetUnsafe("handle", path, connectionId);
                var handle = new SyntheticHandle(this, target, path, access);
                if (mode == FileMode.Append)
                {
                    handle.Position = _files[path].Length;
                }

                return handle;
            }
        }

        // As SftpClient.UploadFile: create or truncate, then read the input to its end,
        // keeping many writes outstanding on one handle; the callback reports the bytes
        // the server has acknowledged so far. A failed write ends the upload with an exception.
        public void Upload(int connectionId, Stream input, string path, bool canOverride, Action<ulong>? callback)
        {
            WriteTarget target;
            lock (_lock)
            {
                if (!canOverride && _files.ContainsKey(path))
                {
                    throw new SshException("Synthetic: file already exists.");
                }

                _files[path] = Array.Empty<byte>();
                target = NewTargetUnsafe("upload", path, connectionId);
                _uploads++;
            }

            var gate = new object();
            var pending = new Queue<PendingWrite>();
            var inputDone = false;
            Exception? failure = null;

            // Acknowledgements arrive independently of the reader, as on SSH.NET's receive thread.
            var acknowledger = new Thread(() =>
            {
                long acknowledged = 0;
                while (true)
                {
                    PendingWrite write;
                    lock (gate)
                    {
                        while (pending.Count == 0 && !inputDone)
                        {
                            Monitor.Wait(gate);
                        }

                        if (pending.Count == 0)
                        {
                            return;
                        }

                        write = pending.Peek();
                    }

                    write.Done.Wait();
                    lock (gate)
                    {
                        pending.Dequeue();
                        if (write.Error is not null)
                        {
                            failure ??= write.Error;
                        }

                        Monitor.PulseAll(gate);
                    }

                    if (write.Error is null)
                    {
                        acknowledged += write.Data.Length;
                        callback?.Invoke((ulong)acknowledged);
                    }
                }
            })
            { IsBackground = true, Name = "synthetic-upload-acks" };
            acknowledger.Start();

            try
            {
                var buffer = new byte[UploadChunk];
                long offset = 0;
                while (true)
                {
                    lock (gate)
                    {
                        while (pending.Count >= MaxPendingUploadWrites && failure is null)
                        {
                            Monitor.Wait(gate);
                        }

                        if (failure is not null)
                        {
                            break;
                        }
                    }

                    var read = input.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                    {
                        break;
                    }

                    var write = Submit(target, offset, buffer.AsSpan(0, read).ToArray());
                    offset += read;
                    lock (gate)
                    {
                        pending.Enqueue(write);
                        Monitor.PulseAll(gate);
                    }
                }
            }
            finally
            {
                lock (gate)
                {
                    inputDone = true;
                    Monitor.PulseAll(gate);
                    while (pending.Count > 0 && failure is null)
                    {
                        Monitor.Wait(gate);
                    }
                }
            }

            if (failure is not null)
            {
                throw new SshException("Synthetic: the upload failed.", failure);
            }
        }

        public void SetLength(string path, long length)
        {
            lock (_lock)
            {
                var content = _files.GetValueOrDefault(path) ?? Array.Empty<byte>();
                var resized = new byte[length];
                Array.Copy(content, resized, Math.Min(content.Length, length));
                _files[path] = resized;
            }
        }

        public int ReadAt(string path, long offset, byte[] buffer, int bufferOffset, int count)
        {
            lock (_lock)
            {
                var content = _files.TryGetValue(path, out var c) ? c : throw new SftpPathNotFoundException("Synthetic: no such file.");
                var limit = _readShape == ReadShape.Irregular
                    ? IrregularReads[_readCalls++ % IrregularReads.Length]
                    : SftpReply;
                var n = (int)Math.Max(0, Math.Min(Math.Min(count, limit), content.Length - offset));
                if (n > 0)
                {
                    Array.Copy(content, offset, buffer, bufferOffset, n);
                }

                return n;
            }
        }

        // Sends one write request. Returns at once; Done is set when it is answered.
        public PendingWrite Submit(WriteTarget target, long offset, byte[] data)
        {
            lock (_lock)
            {
                var sequence = ++_sequence;
                var write = new PendingWrite
                {
                    Target = target,
                    Offset = offset,
                    Data = data,
                    Sequence = sequence,
                    Fails = sequence == _failAt,
                };
                target.WritesIssued++;
                if (_holding)
                {
                    write.Held = true;
                    target.Outstanding++;
                    target.MaxOutstanding = Math.Max(target.MaxOutstanding, target.Outstanding);
                    _held.Add(write);
                }
                else
                {
                    target.MaxOutstanding = Math.Max(target.MaxOutstanding, 1);
                    AnswerUnsafe(write);
                }

                return write;
            }
        }

        private void AnswerUnsafe(PendingWrite write)
        {
            if (write.Held)
            {
                write.Target.Outstanding--;
            }

            if (write.Fails)
            {
                _failuresInjected++;
                write.Error = new SshException("Synthetic: the server failed this write (SSH_FX_FAILURE).");
            }
            else
            {
                var path = write.Target.Path;
                var content = _files.GetValueOrDefault(path) ?? Array.Empty<byte>();
                var end = write.Offset + write.Data.Length;
                if (end > content.Length)
                {
                    var grown = new byte[end];
                    content.CopyTo(grown, 0);
                    content = grown;
                }

                write.Data.CopyTo(content, write.Offset);
                _files[path] = content;
                write.Target.AcknowledgedBytes += write.Data.Length;
                _acknowledged[path] = _acknowledged.GetValueOrDefault(path) + write.Data.Length;
            }

            write.Done.Set();
        }

        private WriteTarget NewTargetUnsafe(string kind, string path, int connectionId)
        {
            var target = new WriteTarget { Id = _targets.Count + 1, Kind = kind, Path = path, ConnectionId = connectionId };
            _targets.Add(target);
            return target;
        }
    }

    // An SFTP file handle: Read returns at most one reply; Write is one write request
    // that waits for the server's answer, as SSH.NET's SftpFileStream does.
    private sealed class SyntheticHandle : Stream
    {
        private readonly SyntheticStore _store;
        private readonly WriteTarget _target;
        private readonly string _path;
        private readonly FileAccess _access;

        public SyntheticHandle(SyntheticStore store, WriteTarget target, string path, FileAccess access)
        {
            _store = store;
            _target = target;
            _path = path;
            _access = access;
        }

        public override bool CanRead => (_access & FileAccess.Read) != 0;

        public override bool CanSeek => true;

        public override bool CanWrite => (_access & FileAccess.Write) != 0;

        public override long Length => _store.Length(_path);

        public override long Position { get; set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (!CanRead)
            {
                throw new NotSupportedException("Synthetic: handle not opened for reading.");
            }

            var read = _store.ReadAt(_path, Position, buffer, offset, count);
            Position += read;
            return read;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (!CanWrite)
            {
                throw new NotSupportedException("Synthetic: handle not opened for writing.");
            }

            if (count <= 0)
            {
                return;
            }

            var write = _store.Submit(_target, Position, buffer.AsSpan(offset, count).ToArray());
            Position += count;
            write.Done.Wait();
            if (write.Error is not null)
            {
                throw new SshException(write.Error.Message, write.Error);
            }
        }

        public override void Flush()
        {
            // Every Write was already sent and answered.
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => Position + offset,
                _ => Length + offset,
            };
            return Position;
        }

        public override void SetLength(long value) => _store.SetLength(_path, value);
    }

    private static class SyntheticAttributes
    {
        private static readonly DateTime Stamp = new(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc);

        public static SftpFileAttributes File(long size) => Create(0x8000 | 0x1A4, size); // S_IFREG | 0644

        public static SftpFileAttributes Directory() => Create(0x4000 | 0x1ED, 4096); // S_IFDIR | 0755

        // SSH.NET 2026.0.0 has no public constructor for SftpFileAttributes; the
        // internal one is used for synthetic data only, as in the other isolated tests.
        private static SftpFileAttributes Create(uint mode, long size)
        {
            var ctor = typeof(SftpFileAttributes).GetConstructor(
                BindingFlags.Instance | BindingFlags.NonPublic,
                new[] { typeof(DateTime), typeof(DateTime), typeof(long), typeof(int), typeof(int), typeof(uint), typeof(Dictionary<string, string>) });
            Assert.NotNull(ctor);
            return (SftpFileAttributes)ctor!.Invoke(new object?[] { Stamp, Stamp, size, 1000, 1000, mode, null });
        }
    }
}
