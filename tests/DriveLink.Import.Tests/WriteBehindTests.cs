using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using DriveLink.Services;
using Xunit;

namespace DriveLink.Import.Tests;

// Acceptance tests for WB-1..WB-5 in docs/specs/beta-release-blockers.md.
// They use an in-memory fake IWriteTarget only: no network, SFTP server or WinFsp.
public sealed class WriteBehindTests
{
    private const string SyntheticPath = "/synthetic/write-behind.bin";

    private static readonly TimeSpan GenerousTimeout = TimeSpan.FromSeconds(30);

    // ---------------------------------------------------------------------
    // WB-1: a failure after the last Write returned is reported by Complete().
    // ---------------------------------------------------------------------

    [Fact(Timeout = 60000)]
    public async Task DeferredFailureAfterLastWriteIsReturnedByComplete()
    {
        var store = new FakeWriteStore
        {
            // Writes 1 and 2 succeed. Write 3 (the last block) waits, then throws,
            // so the failure happens after the last Write call has returned.
            ThrowOnWrite = 3,
            ThrowDelay = TimeSpan.FromMilliseconds(300),
        };
        using var writeBehind = new SftpWriteBehind(store.Open, SyntheticPath, 1, 0, TimeSpan.FromSeconds(10));

        var blocks = BuildBlocks(3, 1024);
        WriteBlocks(writeBehind, blocks, 1024);
        Assert.Equal(0, store.FailuresThrown);

        var (result, escaped) = await CompleteSafely(writeBehind, GenerousTimeout, TestContext.Current.CancellationToken);

        Assert.Null(escaped);
        Assert.NotNull(result);
        Assert.Equal(1, store.FailuresThrown);
        Assert.True(
            ChainContains(result, store.ThrownException),
            $"Complete() returned {result!.GetType().FullName} without the original failure in its InnerException chain.");
    }

    [Fact(Timeout = 60000)]
    public async Task DeferredFailureDoesNotThrowFromDisposeEither()
    {
        var store = new FakeWriteStore { ThrowOnWrite = 2, ThrowDelay = TimeSpan.FromMilliseconds(200) };
        var writeBehind = new SftpWriteBehind(store.Open, SyntheticPath, 1, 0, TimeSpan.FromSeconds(10));
        WriteBlocks(writeBehind, BuildBlocks(2, 512), 512);

        var escaped = await Task.Run(() => Record.Exception(writeBehind.Dispose)).WaitAsync(GenerousTimeout, TestContext.Current.CancellationToken);

        Assert.Null(escaped);
    }

    // ---------------------------------------------------------------------
    // WB-2: slow but progressing drains finish; no fixed cut-off applies.
    // ---------------------------------------------------------------------

    [Fact(Timeout = 60000)]
    public async Task SlowButProgressingDrainCompletesWithEveryBlockIntact()
    {
        const int blockSize = 4096;
        const int blockCount = 10;
        var store = new FakeWriteStore { WriteDelay = TimeSpan.FromMilliseconds(100) };
        using var writeBehind = new SftpWriteBehind(store.Open, SyntheticPath, 1, 0, TimeSpan.FromMilliseconds(300));

        var blocks = BuildBlocks(blockCount, blockSize);
        // Write may apply back-pressure; keep it bounded too.
        await Task.Run(() => WriteBlocks(writeBehind, blocks, blockSize), TestContext.Current.CancellationToken).WaitAsync(GenerousTimeout, TestContext.Current.CancellationToken);

        var stopwatch = Stopwatch.StartNew();
        var (result, escaped) = await CompleteSafely(writeBehind, GenerousTimeout, TestContext.Current.CancellationToken);
        stopwatch.Stop();

        Assert.Null(escaped);
        Assert.Null(result);
        AssertExactBlocks(store, blocks, blockSize);
        // The total drain (about 1 s) is longer than the 300 ms stall timeout, so a
        // fixed whole-drain cut-off equal to the stall timeout would have failed above.
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(20), $"Drain took {stopwatch.Elapsed}.");
    }

    // ---------------------------------------------------------------------
    // WB-3: stalled drains stop safely.
    // ---------------------------------------------------------------------

    [Theory(Timeout = 60000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StalledDrainReturnsTimeoutAndLaterReleaseCausesNoUnhandledException(bool releaseThrows)
    {
        var stallTimeout = TimeSpan.FromMilliseconds(500);
        var unhandled = new ConcurrentQueue<object>();
        UnhandledExceptionEventHandler handler = (_, args) => unhandled.Enqueue(args.ExceptionObject);
        AppDomain.CurrentDomain.UnhandledException += handler;

        var store = new FakeWriteStore
        {
            BlockOnWrite = 1,
            Gate = new ManualResetEventSlim(false),
            ThrowAfterRelease = releaseThrows,
        };
        try
        {
            var writeBehind = new SftpWriteBehind(store.Open, SyntheticPath, 1, 0, stallTimeout);
            WriteBlocks(writeBehind, BuildBlocks(2, 256), 256);
            Assert.True(store.Entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken), "The fake target was never asked to write.");

            var stopwatch = Stopwatch.StartNew();
            var (result, escaped) = await CompleteSafely(writeBehind, GenerousTimeout, TestContext.Current.CancellationToken);
            stopwatch.Stop();

            Assert.Null(escaped);
            Assert.IsType<TimeoutException>(result, exactMatch: false);
            Assert.True(
                stopwatch.Elapsed <= stallTimeout + TimeSpan.FromSeconds(5),
                $"Complete() took {stopwatch.Elapsed}; the bound is stallTimeout + 5 s.");

            // Dispose while the target is still blocked.
            Assert.Null(Record.Exception(writeBehind.Dispose));

            // Release the blocked target (it returns or throws), then give any
            // background continuation time to run.
            store.Gate.Set();
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

            // Nothing escapes a later Complete()/Dispose() either.
            Assert.Null(Record.Exception(() => writeBehind.Complete()));
            Assert.Null(Record.Exception(writeBehind.Dispose));

            Assert.True(unhandled.IsEmpty, "Unhandled exception(s): " + string.Join(" | ", unhandled));

            // WB-4: the stalled target is disposed at the latest when it is released.
            Assert.True(
                await WaitUntil(() => store.OpenedCount > 0 && store.DisposedCount == store.OpenedCount, TimeSpan.FromSeconds(5)),
                $"Opened {store.OpenedCount} target(s) but disposed {store.DisposedCount}.");
        }
        finally
        {
            store.Gate.Set();
            AppDomain.CurrentDomain.UnhandledException -= handler;
        }
    }

    // ---------------------------------------------------------------------
    // WB-4: idempotent teardown.
    // ---------------------------------------------------------------------

    [Fact(Timeout = 60000)]
    public async Task SecondCompleteAfterSuccessReturnsNullWithoutBlocking()
    {
        var store = new FakeWriteStore();
        using var writeBehind = new SftpWriteBehind(store.Open, SyntheticPath, 2, 0, TimeSpan.FromSeconds(5));
        WriteBlocks(writeBehind, BuildBlocks(4, 512), 512);

        var (first, firstEscaped) = await CompleteSafely(writeBehind, GenerousTimeout, TestContext.Current.CancellationToken);
        Assert.Null(firstEscaped);
        Assert.Null(first);

        var stopwatch = Stopwatch.StartNew();
        var (second, secondEscaped) = await CompleteSafely(writeBehind, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        stopwatch.Stop();

        Assert.Null(secondEscaped);
        Assert.Null(second);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"Second Complete() took {stopwatch.Elapsed}.");
    }

    [Fact(Timeout = 60000)]
    public async Task SecondCompleteAfterFailureReturnsTheSameResultWithoutBlocking()
    {
        var store = new FakeWriteStore { ThrowOnWrite = 1 };
        using var writeBehind = new SftpWriteBehind(store.Open, SyntheticPath, 1, 0, TimeSpan.FromSeconds(5));
        WriteBlocks(writeBehind, BuildBlocks(1, 512), 512);

        var (first, _) = await CompleteSafely(writeBehind, GenerousTimeout, TestContext.Current.CancellationToken);
        Assert.NotNull(first);

        var stopwatch = Stopwatch.StartNew();
        var (second, escaped) = await CompleteSafely(writeBehind, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        stopwatch.Stop();

        Assert.Null(escaped);
        Assert.Same(first, second);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"Second Complete() took {stopwatch.Elapsed}.");
    }

    [Fact(Timeout = 60000)]
    public async Task SecondCompleteAfterStallReturnsTheSameTimeoutWithoutBlocking()
    {
        var store = new FakeWriteStore { BlockOnWrite = 1, Gate = new ManualResetEventSlim(false) };
        try
        {
            using var writeBehind = new SftpWriteBehind(store.Open, SyntheticPath, 1, 0, TimeSpan.FromMilliseconds(300));
            WriteBlocks(writeBehind, BuildBlocks(1, 256), 256);
            Assert.True(store.Entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken), "The fake target was never asked to write.");

            var (first, _) = await CompleteSafely(writeBehind, GenerousTimeout, TestContext.Current.CancellationToken);
            Assert.IsType<TimeoutException>(first, exactMatch: false);

            var stopwatch = Stopwatch.StartNew();
            var (second, escaped) = await CompleteSafely(writeBehind, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            stopwatch.Stop();

            Assert.Null(escaped);
            Assert.Same(first, second);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"Second Complete() took {stopwatch.Elapsed}.");
        }
        finally
        {
            store.Gate.Set();
        }
    }

    [Fact(Timeout = 60000)]
    public async Task DisposeAfterCompleteDoesNotThrow()
    {
        var store = new FakeWriteStore();
        var writeBehind = new SftpWriteBehind(store.Open, SyntheticPath, 2, 0, TimeSpan.FromSeconds(5));
        WriteBlocks(writeBehind, BuildBlocks(3, 512), 512);

        var (result, _) = await CompleteSafely(writeBehind, GenerousTimeout, TestContext.Current.CancellationToken);
        Assert.Null(result);

        Assert.Null(Record.Exception(writeBehind.Dispose));
        Assert.Null(Record.Exception(writeBehind.Dispose));
    }

    [Fact(Timeout = 60000)]
    public async Task WriteAfterCompleteThrowsObjectDisposedAndWritesNothing()
    {
        var store = new FakeWriteStore();
        using var writeBehind = new SftpWriteBehind(store.Open, SyntheticPath, 2, 0, TimeSpan.FromSeconds(5));
        WriteBlocks(writeBehind, BuildBlocks(2, 512), 512);

        var (result, _) = await CompleteSafely(writeBehind, GenerousTimeout, TestContext.Current.CancellationToken);
        Assert.Null(result);
        var writesBefore = store.Writes.Count;

        // Ownership of a refused buffer is unspecified, so it is not returned to the pool here.
        var late = ArrayPool<byte>.Shared.Rent(512);
        late.AsSpan(0, 512).Fill(0xEE);
        Assert.Throws<ObjectDisposedException>(() => writeBehind.Write(4096, late, 512));

        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal(writesBefore, store.Writes.Count);
        Assert.DoesNotContain(store.Writes, write => write.Offset == 4096);
    }

    [Fact(Timeout = 60000)]
    public async Task EveryOpenedTargetIsDisposedWhenCompleteReturns()
    {
        var store = new FakeWriteStore { WriteDelay = TimeSpan.FromMilliseconds(5) };
        using var writeBehind = new SftpWriteBehind(store.Open, SyntheticPath, 4, 0, TimeSpan.FromSeconds(5));
        await Task.Run(() => WriteBlocks(writeBehind, BuildBlocks(16, 1024), 1024), TestContext.Current.CancellationToken).WaitAsync(GenerousTimeout, TestContext.Current.CancellationToken);

        var (result, _) = await CompleteSafely(writeBehind, GenerousTimeout, TestContext.Current.CancellationToken);

        Assert.Null(result);
        Assert.True(store.OpenedCount > 0, "No target was opened.");
        Assert.Equal(store.OpenedCount, store.DisposedCount);
    }

    [Fact(Timeout = 60000)]
    public async Task EveryOpenedTargetIsDisposedWhenCompleteReturnsAFailure()
    {
        var store = new FakeWriteStore { ThrowOnWrite = 3, WriteDelay = TimeSpan.FromMilliseconds(5) };
        using var writeBehind = new SftpWriteBehind(store.Open, SyntheticPath, 2, 0, TimeSpan.FromSeconds(5));
        WriteBlocks(writeBehind, BuildBlocks(4, 1024), 1024);

        var (result, _) = await CompleteSafely(writeBehind, GenerousTimeout, TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.True(store.OpenedCount > 0, "No target was opened.");
        Assert.Equal(store.OpenedCount, store.DisposedCount);
    }

    // ---------------------------------------------------------------------
    // WB-5: data integrity with several workers.
    // ---------------------------------------------------------------------

    [Fact(Timeout = 120000)]
    public async Task FourWorkersReproduceSixtyFourBlocksExactlyOnce()
    {
        const int blockSize = 8192;
        const int blockCount = 64;
        var store = new FakeWriteStore { RandomDelayMaxMs = 4 };
        using var writeBehind = new SftpWriteBehind(store.Open, SyntheticPath, 4, 0, TimeSpan.FromSeconds(10));

        var blocks = BuildBlocks(blockCount, blockSize);
        await Task.Run(() => WriteBlocks(writeBehind, blocks, blockSize), TestContext.Current.CancellationToken).WaitAsync(GenerousTimeout, TestContext.Current.CancellationToken);

        var (result, escaped) = await CompleteSafely(writeBehind, TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);

        Assert.Null(escaped);
        Assert.Null(result);
        AssertExactBlocks(store, blocks, blockSize);

        // Reassemble the file from the recorded writes and compare to the source.
        var expected = new byte[blockCount * blockSize];
        for (var i = 0; i < blockCount; i++)
        {
            blocks[i].CopyTo(expected, i * blockSize);
        }
        var actual = new byte[expected.Length];
        foreach (var write in store.Writes)
        {
            write.Data.CopyTo(actual, write.Offset);
        }
        Assert.Equal(expected, actual);
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    private static byte[][] BuildBlocks(int count, int size)
    {
        var blocks = new byte[count][];
        for (var i = 0; i < count; i++)
        {
            var block = new byte[size];
            new Random(1000 + i).NextBytes(block);
            // Stamp the block index so no two blocks can be identical.
            BitConverter.TryWriteBytes(block.AsSpan(0, 4), i);
            blocks[i] = block;
        }
        return blocks;
    }

    private static void WriteBlocks(SftpWriteBehind writeBehind, byte[][] blocks, int blockSize)
    {
        for (var i = 0; i < blocks.Length; i++)
        {
            // Write takes ownership of the rented buffer.
            var rented = ArrayPool<byte>.Shared.Rent(blockSize);
            blocks[i].CopyTo(rented, 0);
            writeBehind.Write((long)i * blockSize, rented, blockSize);
        }
    }

    private static async Task<(Exception? Result, Exception? Escaped)> CompleteSafely(SftpWriteBehind writeBehind, TimeSpan bound, CancellationToken cancellationToken)
    {
        return await Task.Run(() =>
        {
            try
            {
                return (writeBehind.Complete(), (Exception?)null);
            }
            catch (Exception ex)
            {
                return ((Exception?)null, ex);
            }
        }).WaitAsync(bound, cancellationToken);
    }

    private static void AssertExactBlocks(FakeWriteStore store, byte[][] blocks, int blockSize)
    {
        var writes = store.Writes.ToArray();
        var offsets = writes.Select(write => write.Offset).ToArray();
        Assert.Equal(offsets.Length, offsets.Distinct().Count());
        Assert.Equal(blocks.Length, writes.Length);
        var expectedOffsets = Enumerable.Range(0, blocks.Length).Select(i => (long)i * blockSize).ToHashSet();
        Assert.True(expectedOffsets.SetEquals(offsets), "Recorded offsets differ from the written offsets.");
        foreach (var write in writes)
        {
            var index = (int)(write.Offset / blockSize);
            Assert.Equal(blocks[index], write.Data);
        }
    }

    private static bool ChainContains(Exception? candidate, Exception? original)
    {
        if (original is null)
        {
            return false;
        }
        for (var current = candidate; current is not null; current = current.InnerException)
        {
            if (ReferenceEquals(current, original))
            {
                return true;
            }
        }
        return false;
    }

    private static async Task<bool> WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (condition())
            {
                return true;
            }
            await Task.Delay(25);
        }
        return condition();
    }

    internal sealed record RecordedWrite(long Offset, byte[] Data);

    // Shared, thread-safe store for every target the write-behind opens.
    internal sealed class FakeWriteStore
    {
        private int _writeCalls;
        private int _opened;
        private int _disposed;
        private int _failures;
        private readonly ConcurrentQueue<RecordedWrite> _writes = new();

        public TimeSpan WriteDelay { get; init; }

        public int RandomDelayMaxMs { get; init; }

        // 1-based global write call that throws; 0 disables.
        public int ThrowOnWrite { get; init; }

        public TimeSpan ThrowDelay { get; init; }

        // 1-based global write call that blocks on Gate; 0 disables.
        public int BlockOnWrite { get; init; }

        public ManualResetEventSlim Gate { get; init; } = new(true);

        public bool ThrowAfterRelease { get; init; }

        public ManualResetEventSlim Entered { get; } = new(false);

        public Exception? ThrownException { get; private set; }

        public IReadOnlyCollection<RecordedWrite> Writes => _writes;

        public int OpenedCount => Volatile.Read(ref _opened);

        public int DisposedCount => Volatile.Read(ref _disposed);

        public int FailuresThrown => Volatile.Read(ref _failures);

        public IWriteTarget Open()
        {
            Interlocked.Increment(ref _opened);
            return new FakeWriteTarget(this);
        }

        internal void OnDisposed() => Interlocked.Increment(ref _disposed);

        internal void Write(FakeWriteTarget target, long offset, byte[] buffer, int count)
        {
            var call = Interlocked.Increment(ref _writeCalls);

            if (call == BlockOnWrite)
            {
                Entered.Set();
                Gate.Wait();
                if (ThrowAfterRelease)
                {
                    throw new IOException("SYNTHETIC released-target failure");
                }
            }

            if (WriteDelay > TimeSpan.Zero)
            {
                Thread.Sleep(WriteDelay);
            }
            if (RandomDelayMaxMs > 0)
            {
                Thread.Sleep(Random.Shared.Next(0, RandomDelayMaxMs + 1));
            }

            if (call == ThrowOnWrite)
            {
                if (ThrowDelay > TimeSpan.Zero)
                {
                    Thread.Sleep(ThrowDelay);
                }
                var failure = new IOException("SYNTHETIC deferred write failure");
                ThrownException = failure;
                Interlocked.Increment(ref _failures);
                throw failure;
            }

            // Like a real SFTP stream, a disposed target refuses further writes.
            ObjectDisposedException.ThrowIf(target.IsDisposed, target);

            _writes.Enqueue(new RecordedWrite(offset, buffer.AsSpan(0, count).ToArray()));
        }
    }

    internal sealed class FakeWriteTarget : IWriteTarget
    {
        private readonly FakeWriteStore _store;
        private int _disposed;

        public FakeWriteTarget(FakeWriteStore store)
        {
            _store = store;
        }

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public void WriteAt(long offset, byte[] buffer, int count) => _store.Write(this, offset, buffer, count);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _store.OnDisposed();
            }
        }
    }
}
