using System.Diagnostics;
using System.Security.Cryptography;
using Renci.SshNet;

namespace DriveLink.ThroughputProbe;

/// <summary>
/// Measures raw SSH.NET SFTP throughput to one host, with no WinFsp, client pool or
/// write-behind in the way. It answers one question: can SSH.NET itself get close to
/// OpenSSH on this link, or is it the ceiling?
///
/// Transfers of the same synthetic file, each checked by SHA-256:
///   1. SftpClient.UploadFile      — SSH.NET's pipelined upload
///   2. SftpClient.DownloadFile    — SSH.NET's pipelined download
///   3. (dropped 2026-12-20: one-handle sequential 64 KiB writes, known to run near 0.5 MiB/s)
///   4. SftpFileStream read        — one handle, sequential 64 KiB reads, no seeks
///   5. SftpFileStream seek + read — as 4, but Seek before every read (forward seeks only)
///   6. Read-write stream read     — as 4, but the handle is opened ReadWrite, as DriveLink does
///   7. Prefetch pattern           — DriveLink's 256 KiB read-ahead: each 64 KiB delivered costs a
///                                   backward Seek and a 256 KiB Read, the rest discarded
///   8. Prefetch pattern, ReadWrite — 7 on a ReadWrite handle: the full current DriveLink read path
///   9. Streamed upload            — 64 KiB writes handed over one at a time (as WinFsp does) into a
///                                   bounded 4 MiB queue that UploadFile drains: pipelining on one handle
///  10. 4 handles, one connection  — 4 SftpFileStreams on the same client write interleaved 64 KiB
///                                   chunks in parallel (write-behind's pattern without extra connections)
///  11. 8 handles, one connection  — as 10 with 8 handles
///  12. Upload, 1 MiB, ack window — DriveLink's streamed upload as built: 1 MiB writes, accepted only
///                                   while accepted minus acknowledged bytes is within 4 MiB; prints ack lag
///  13. 1 MiB filled reads         — DriveLink's read path as built: 1 MiB requests on a ReadWrite handle,
///                                   each filled by reading until full, Seek only when not already there
///
/// Tests 9 to 11 answer ADR 0002's open question: can writes reach a useful rate on ONE
/// connection using only public SSH.NET APIs? Each is verified afterwards by a download whose
/// time is not counted. Everything in this probe runs over one SSH connection.
///
/// Tests 7 and 8 can be slow (minutes at 64 MiB) if the pattern defeats read-ahead.
///
/// Environment variables (same names as the conformance harness):
///   DRIVELINK_TEST_HOST      (required)
///   DRIVELINK_TEST_PORT      (default 22)
///   DRIVELINK_TEST_USER      (required)
///   DRIVELINK_TEST_PASS      (password auth) — or —
///   DRIVELINK_TEST_KEY       (path to an OpenSSH private key)
///   DRIVELINK_TEST_KEYPASS   (optional key passphrase)
///   DRIVELINK_TEST_HOSTKEY   (required SHA256 host-key fingerprint, e.g. "SHA256:abc...")
///   DRIVELINK_TEST_REMOTE    (writable remote directory; default "/tmp")
///   DRIVELINK_TEST_LARGE_MB  (file size in MiB; default 64)
///
/// The connection is refused unless the server's key matches DRIVELINK_TEST_HOSTKEY.
/// Remote probe files are deleted at the end. Rates are MiB/s, the same unit OpenSSH
/// prints as "MB/s". Exit code: 0 all hashes matched, 1 a transfer failed or mismatched,
/// 2 configuration or connection error.
/// </summary>
internal static class Program
{
    private const int ChunkSize = 64 * 1024;

    // Read and Write size Windows used on the mounted drive in the harness large-file test (2026-12-20).
    private const int WindowsRequest = 1024 * 1024;

    private static int Main()
    {
        Config cfg;
        try
        {
            cfg = Config.FromEnvironment();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Configuration error: {ex.Message}");
            return 2;
        }

        Console.WriteLine("DriveLink SSH.NET throughput probe");
        Console.WriteLine($"  server : {cfg.Username}@{cfg.Host}:{cfg.Port}  remote={cfg.RemoteDir}");
        Console.WriteLine($"  size   : {cfg.SizeMb} MiB   SSH.NET {typeof(SftpClient).Assembly.GetName().Version}");

        var data = BuildData(cfg.SizeMb * 1024L * 1024L);
        var expectedHash = Convert.ToHexString(SHA256.HashData(data));

        using var client = new SftpClient(cfg.BuildConnectionInfo())
        {
            // Same request buffer DriveLink's pool uses, so results are comparable.
            BufferSize = 256 * 1024,
            OperationTimeout = TimeSpan.FromMinutes(5),
        };

        string? presented = null;
        bool hostKeyOk = false;
        client.HostKeyReceived += (_, e) =>
        {
            presented = e.FingerPrintSHA256;
            hostKeyOk = Config.NormalizeFingerprint(presented) == cfg.HostKey;
            e.CanTrust = hostKeyOk;
        };

        var connectTimer = Stopwatch.StartNew();
        try
        {
            client.Connect();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(hostKeyOk || presented is null
                ? $"Connect failed: {ex.GetType().Name}: {ex.Message}"
                : $"Host key refused. Server presented SHA256:{presented}; expected SHA256:{cfg.HostKey}.");
            return 2;
        }

        connectTimer.Stop();
        Console.WriteLine($"  connect: {connectTimer.Elapsed.TotalMilliseconds:F0} ms (TCP + key exchange + auth)");
        Console.WriteLine($"  cipher : {client.ConnectionInfo.CurrentServerEncryption} / {client.ConnectionInfo.CurrentServerHmacAlgorithm}");
        Console.WriteLine();

        var stamp = Guid.NewGuid().ToString("N")[..12];
        var pipelinedPath = $"{cfg.RemoteDir.TrimEnd('/')}/drivelink-probe-{stamp}-a.bin";
        var streamPath = $"{cfg.RemoteDir.TrimEnd('/')}/drivelink-probe-{stamp}-b.bin";
        var writePath = $"{cfg.RemoteDir.TrimEnd('/')}/drivelink-probe-{stamp}-c.bin";
        int failures = 0;

        try
        {
            failures += Measure("1. UploadFile (pipelined)", data.Length, expectedHash, () =>
            {
                using var source = new MemoryStream(data, writable: false);
                client.UploadFile(source, pipelinedPath, canOverride: true);
                return expectedHash;   // verified by the download that follows
            });

            failures += Measure("2. DownloadFile (pipelined)", data.Length, expectedHash, () =>
            {
                using var sink = new MemoryStream(data.Length);
                client.DownloadFile(pipelinedPath, sink);
                return Hash(sink);
            });

            // Test 3 (one handle, sequential 64 KiB SftpFileStream writes) was dropped on
            // 2026-12-20: it ran at about 0.5 MiB/s, which is already known, and dominated the
            // probe's runtime. The file the read tests use is now written untimed by UploadFile;
            // the other tests keep their numbers so earlier results still compare.
            using (var source = new MemoryStream(data, writable: false))
            {
                client.UploadFile(source, streamPath, canOverride: true);
            }

            failures += Measure("4. SftpFileStream read", data.Length, expectedHash, () =>
            {
                using var stream = client.OpenRead(streamPath);
                return ReadAll(stream, data.Length, seekEachRead: false);
            });

            failures += Measure("5. SftpFileStream seek + read", data.Length, expectedHash, () =>
            {
                using var stream = client.OpenRead(streamPath);
                return ReadAll(stream, data.Length, seekEachRead: true);
            });

            failures += Measure("6. Read-write stream read", data.Length, expectedHash, () =>
            {
                using var stream = client.Open(streamPath, FileMode.Open, FileAccess.ReadWrite);
                return ReadAll(stream, data.Length, seekEachRead: false);
            });

            failures += Measure("7. Prefetch pattern", data.Length, expectedHash, () =>
            {
                using var stream = client.OpenRead(streamPath);
                return ReadWithPrefetchPattern(stream, data.Length);
            });

            failures += Measure("8. Prefetch pattern, ReadWrite", data.Length, expectedHash, () =>
            {
                using var stream = client.Open(streamPath, FileMode.Open, FileAccess.ReadWrite);
                return ReadWithPrefetchPattern(stream, data.Length);
            });

            string VerifyWritten()
            {
                using var sink = new MemoryStream(data.Length);
                client.DownloadFile(writePath, sink);
                return Hash(sink);
            }

            failures += Measure("9. Streamed upload (4 MiB queue)", data.Length, expectedHash, () =>
            {
                WriteThroughStreamedUpload(client, writePath, data, 4 * 1024 * 1024);
                return string.Empty;
            }, VerifyWritten);

            failures += Measure("10. 4 handles, one connection", data.Length, expectedHash, () =>
            {
                WriteWithParallelHandles(client, writePath, data, 4);
                return string.Empty;
            }, VerifyWritten);

            failures += Measure("11. 8 handles, one connection", data.Length, expectedHash, () =>
            {
                WriteWithParallelHandles(client, writePath, data, 8);
                return string.Empty;
            }, VerifyWritten);

            // 12 and 13 copy DriveLink's own patterns since the transfer-speed build (spec
            // sftp-pipelined-io, live PIPE-9 diagnosis), so a slow drive can be compared with
            // the same pattern outside the mount, in the same session.
            var lag = new AckLag();
            failures += Measure("12. Upload, 1 MiB, ack window", data.Length, expectedHash, () =>
            {
                WriteThroughAcknowledgedWindow(client, writePath, data, 4 * 1024 * 1024, WindowsRequest, lag);
                return string.Empty;
            }, VerifyWritten);
            Console.WriteLine($"      {lag}");

            failures += Measure("13. 1 MiB filled reads, ReadWrite", data.Length, expectedHash, () =>
            {
                using var stream = client.Open(streamPath, FileMode.Open, FileAccess.ReadWrite);
                return ReadFilledRequests(stream, data.Length, WindowsRequest);
            });
            Console.WriteLine($"      thread pool now: {ThreadPool.ThreadCount} threads, {ThreadPool.PendingWorkItemCount} pending");
        }
        finally
        {
            foreach (var path in new[] { pipelinedPath, streamPath, writePath })
            {
                try
                {
                    if (client.Exists(path))
                    {
                        client.DeleteFile(path);
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"  cleanup: could not delete {path}: {ex.GetType().Name}");
                }
            }

            client.Disconnect();
        }

        Console.WriteLine();
        Console.WriteLine(failures == 0
            ? "All transfers matched SHA-256."
            : $"{failures} transfer(s) failed or did not match SHA-256.");
        return failures == 0 ? 0 : 1;
    }

    private static int Measure(
        string label, long bytes, string expectedHash, Func<string> transfer, Func<string>? verify = null)
    {
        Console.Write($"  {label,-32}");
        var timer = Stopwatch.StartNew();
        string actualHash;
        try
        {
            actualHash = transfer();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"FAIL  {ex.GetType().Name}: {ex.Message}");
            return 1;
        }

        timer.Stop();
        if (verify is not null)
        {
            try
            {
                actualHash = verify();   // untimed
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAIL  verify: {ex.GetType().Name}: {ex.Message}");
                return 1;
            }
        }

        double mibPerSecond = bytes / 1024.0 / 1024.0 / Math.Max(timer.Elapsed.TotalSeconds, 0.001);
        bool match = actualHash == expectedHash;
        Console.WriteLine($"{mibPerSecond,8:F2} MiB/s  {timer.Elapsed.TotalSeconds,7:F1} s  {(match ? "hash OK" : "HASH MISMATCH")}");
        return match ? 0 : 1;
    }

    private static string ReadAll(Stream stream, int length, bool seekEachRead)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[ChunkSize];
        long offset = 0;
        while (offset < length)
        {
            if (seekEachRead)
            {
                stream.Seek(offset, SeekOrigin.Begin);
            }

            int read = stream.Read(buffer, 0, buffer.Length);
            if (read <= 0)
            {
                break;
            }

            sha.AppendData(buffer, 0, read);
            offset += read;
        }

        return Convert.ToHexString(sha.GetHashAndReset());
    }

    /// <summary>
    /// Mirrors SftpFileSystem's FileContext read-ahead for a sequential 64 KiB reader:
    /// the first block is read directly; each later block is served from a 256 KiB
    /// prefetch read at that offset, of which only the first 64 KiB is used.  Because the
    /// previous prefetch left the stream 256 KiB ahead, every prefetch starts with a
    /// backward Seek.  Run synchronously here; in DriveLink the next Read waits for it.
    /// </summary>
    private static string ReadWithPrefetchPattern(Stream stream, int length)
    {
        const int prefetchSize = 256 * 1024;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[prefetchSize];

        stream.Seek(0, SeekOrigin.Begin);
        int read = stream.Read(buffer, 0, ChunkSize);
        long offset = 0;
        while (read > 0)
        {
            sha.AppendData(buffer, 0, read);
            offset += read;
            if (offset >= length)
            {
                break;
            }

            // MaybeStartPrefetch: Seek(readEnd) then Read(256 KiB); TryReadFromPrefetch
            // then hands back min(64 KiB, prefetched) and discards the remainder.
            stream.Seek(offset, SeekOrigin.Begin);
            int prefetched = stream.Read(buffer, 0, prefetchSize);
            read = Math.Min(ChunkSize, prefetched);
        }

        return Convert.ToHexString(sha.GetHashAndReset());
    }

    /// <summary>
    /// A producer hands over 64 KiB writes one at a time, as WinFsp's Write callback does, and
    /// blocks only when 4 MiB are queued. UploadFile drains the queue on the same connection with
    /// its own outstanding requests. Covers sequential writes only: UploadFile cannot write at an
    /// offset.
    /// </summary>
    private static void WriteThroughStreamedUpload(SftpClient client, string path, byte[] data, int windowBytes)
    {
        using var queue = new BoundedPipeStream(windowBytes);
        var upload = Task.Run(() => client.UploadFile(queue, path, canOverride: true));

        // If the upload fails, release a writer blocked on a full queue.
        _ = upload.ContinueWith(_ => queue.CompleteWriting(), TaskContinuationOptions.OnlyOnFaulted);
        try
        {
            for (int offset = 0; offset < data.Length; offset += ChunkSize)
            {
                queue.Write(data, offset, Math.Min(ChunkSize, data.Length - offset));
            }
        }
        catch (IOException) when (upload.IsFaulted)
        {
            // The upload's own exception is rethrown below.
        }
        finally
        {
            queue.CompleteWriting();
        }

        upload.GetAwaiter().GetResult();
    }

    /// <summary>
    /// DriveLink's streamed upload as built: Windows-sized writes (1 MiB, as the harness's
    /// large-file test sees them) are accepted only while accepted minus acknowledged bytes stays
    /// within the window. Acknowledgements come from UploadFile's callback, which SSH.NET
    /// 2026.0.0 raises on the thread pool with the end offset of each acknowledged write.
    /// Unlike test 9, whose queue counts only bytes not yet read by UploadFile, this window also
    /// counts bytes sent and not yet acknowledged.
    /// </summary>
    private static void WriteThroughAcknowledgedWindow(
        SftpClient client, string path, byte[] data, long window, int writeSize, AckLag lag)
    {
        using var queue = new BoundedPipeStream(int.MaxValue);
        var gate = new object();
        long accepted = 0;
        long acknowledged = 0;
        var acceptedAt = new Queue<(long End, long Timestamp)>();

        void OnAcknowledged(ulong value)
        {
            lock (gate)
            {
                if ((long)value <= acknowledged)
                {
                    lag.LateOrOutOfOrder++;
                    return;
                }

                acknowledged = (long)value;
                while (acceptedAt.Count > 0 && acceptedAt.Peek().End <= acknowledged)
                {
                    lag.Add(Stopwatch.GetElapsedTime(acceptedAt.Dequeue().Timestamp).TotalMilliseconds);
                }

                lag.MaxPending = Math.Max(lag.MaxPending, (int)Math.Min(int.MaxValue, ThreadPool.PendingWorkItemCount));
                Monitor.PulseAll(gate);
            }
        }

        var upload = Task.Run(() => client.UploadFile(queue, path, canOverride: true, OnAcknowledged));
        _ = upload.ContinueWith(_ => queue.CompleteWriting(), TaskContinuationOptions.OnlyOnFaulted);
        try
        {
            for (int offset = 0; offset < data.Length; offset += writeSize)
            {
                int count = Math.Min(writeSize, data.Length - offset);
                var waitStart = Stopwatch.GetTimestamp();
                lock (gate)
                {
                    while (accepted - acknowledged > 0 && accepted + count - acknowledged > window && !upload.IsCompleted)
                    {
                        Monitor.Wait(gate, 100);
                    }

                    accepted += count;
                    acceptedAt.Enqueue((accepted, Stopwatch.GetTimestamp()));
                }

                lag.WindowWaitMs += Stopwatch.GetElapsedTime(waitStart).TotalMilliseconds;
                queue.Write(data, offset, count);
            }
        }
        catch (IOException) when (upload.IsFaulted)
        {
            // The upload's own exception is rethrown below.
        }
        finally
        {
            queue.CompleteWriting();
        }

        upload.GetAwaiter().GetResult();
    }

    /// <summary>
    /// DriveLink's read path as built: each Windows-sized request (1 MiB) is filled by reading the
    /// handle until it is full, with a Seek only when the handle is not already at the offset.
    /// </summary>
    private static string ReadFilledRequests(Stream stream, int length, int requestSize)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[requestSize];
        long offset = 0;
        while (offset < length)
        {
            if (stream.Position != offset)
            {
                stream.Seek(offset, SeekOrigin.Begin);
            }

            int filled = 0;
            while (filled < requestSize)
            {
                int read = stream.Read(buffer, filled, requestSize - filled);
                if (read <= 0)
                {
                    break;
                }

                filled += read;
            }

            if (filled == 0)
            {
                break;
            }

            sha.AppendData(buffer, 0, filled);
            offset += filled;
        }

        return Convert.ToHexString(sha.GetHashAndReset());
    }

    /// <summary>How far upload acknowledgements lagged behind accepted data, for test 12.</summary>
    private sealed class AckLag
    {
        private readonly List<double> _lagMs = new();

        public int LateOrOutOfOrder { get; set; }

        public int MaxPending { get; set; }

        public double WindowWaitMs { get; set; }

        public void Add(double ms) => _lagMs.Add(ms);

        public override string ToString()
        {
            if (_lagMs.Count == 0)
            {
                return "ack lag: no acknowledgements recorded";
            }

            var sorted = _lagMs.OrderBy(x => x).ToArray();
            return $"ack lag per write: p50 {sorted[sorted.Length / 2]:F0} ms, max {sorted[^1]:F0} ms; " +
                $"window waits {WindowWaitMs / 1000:F1} s; late/out-of-order callbacks {LateOrOutOfOrder}; " +
                $"thread pool pending max {MaxPending}";
        }
    }

    /// <summary>
    /// Chunk i goes to handle i mod N; each handle seeks and writes its own chunks on its own
    /// thread. All handles belong to the one SftpClient, so they share one SSH connection.
    /// </summary>
    private static void WriteWithParallelHandles(SftpClient client, string path, byte[] data, int handles)
    {
        using (client.Open(path, FileMode.Create, FileAccess.Write))
        {
            // Create or truncate once, so the workers only write.
        }

        int chunks = (data.Length + ChunkSize - 1) / ChunkSize;
        Parallel.For(0, handles, new ParallelOptions { MaxDegreeOfParallelism = handles }, worker =>
        {
            using var stream = client.Open(path, FileMode.Open, FileAccess.Write);
            for (int chunk = worker; chunk < chunks; chunk += handles)
            {
                long offset = (long)chunk * ChunkSize;
                stream.Seek(offset, SeekOrigin.Begin);
                stream.Write(data, (int)offset, (int)Math.Min(ChunkSize, data.Length - offset));
            }

            stream.Flush();
        });
    }

    private static string Hash(MemoryStream stream) =>
        Convert.ToHexString(SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length)));

    // Incompressible synthetic data, so SSH compression (if negotiated) cannot flatter the rate.
    private static byte[] BuildData(long size)
    {
        var data = new byte[size];
        new Random(804).NextBytes(data);
        return data;
    }

    /// <summary>
    /// A blocking, bounded, read-once byte queue: Write blocks while more than the window is
    /// buffered; Read blocks until data arrives and returns 0 once writing is complete.
    /// </summary>
    private sealed class BoundedPipeStream : Stream
    {
        private readonly object _gate = new();
        private readonly Queue<ArraySegment<byte>> _segments = new();
        private readonly int _window;
        private int _buffered;
        private int _headOffset;
        private bool _completed;

        public BoundedPipeStream(int window) => _window = window;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            var copy = buffer.AsSpan(offset, count).ToArray();
            lock (_gate)
            {
                while (_buffered >= _window && !_completed)
                {
                    Monitor.Wait(_gate);
                }

                if (_completed)
                {
                    throw new IOException("the reader has stopped");
                }

                _segments.Enqueue(copy);
                _buffered += count;
                Monitor.PulseAll(_gate);
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            lock (_gate)
            {
                while (_segments.Count == 0 && !_completed)
                {
                    Monitor.Wait(_gate);
                }

                if (_segments.Count == 0)
                {
                    return 0;
                }

                int copied = 0;
                while (copied < count && _segments.Count > 0)
                {
                    var head = _segments.Peek();
                    int take = Math.Min(count - copied, head.Count - _headOffset);
                    head.AsSpan(_headOffset, take).CopyTo(buffer.AsSpan(offset + copied));
                    copied += take;
                    _headOffset += take;
                    if (_headOffset == head.Count)
                    {
                        _segments.Dequeue();
                        _headOffset = 0;
                    }
                }

                _buffered -= copied;
                Monitor.PulseAll(_gate);
                return copied;
            }
        }

        public void CompleteWriting()
        {
            lock (_gate)
            {
                _completed = true;
                Monitor.PulseAll(_gate);
            }
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                CompleteWriting();
            }

            base.Dispose(disposing);
        }

    }

    private sealed class Config
    {
        public required string Host { get; init; }
        public required int Port { get; init; }
        public required string Username { get; init; }
        public string? Password { get; init; }
        public string? KeyPath { get; init; }
        public string? KeyPass { get; init; }
        public required string HostKey { get; init; }
        public required string RemoteDir { get; init; }
        public required int SizeMb { get; init; }

        public static Config FromEnvironment()
        {
            string Req(string name) =>
                Environment.GetEnvironmentVariable(name)
                ?? throw new InvalidOperationException($"missing required environment variable {name}");
            string? Opt(string name) => Environment.GetEnvironmentVariable(name);

            var pass = Opt("DRIVELINK_TEST_PASS");
            var key = Opt("DRIVELINK_TEST_KEY");
            if (pass is null && key is null)
            {
                throw new InvalidOperationException("set either DRIVELINK_TEST_PASS or DRIVELINK_TEST_KEY");
            }

            var hostKey = Opt("DRIVELINK_TEST_HOSTKEY");
            if (string.IsNullOrWhiteSpace(hostKey))
            {
                throw new InvalidOperationException(
                    "set DRIVELINK_TEST_HOSTKEY to the server's SHA256 fingerprint " +
                    "(for example from: ssh-keygen -l -F <host>)");
            }

            int port = int.TryParse(Opt("DRIVELINK_TEST_PORT"), out var p) ? p : 22;
            int mb = int.TryParse(Opt("DRIVELINK_TEST_LARGE_MB"), out var m) && m > 0 && m <= 1024 ? m : 64;

            return new Config
            {
                Host = Req("DRIVELINK_TEST_HOST"),
                Port = port,
                Username = Req("DRIVELINK_TEST_USER"),
                Password = pass,
                KeyPath = key,
                KeyPass = Opt("DRIVELINK_TEST_KEYPASS"),
                HostKey = NormalizeFingerprint(hostKey),
                RemoteDir = Opt("DRIVELINK_TEST_REMOTE") ?? "/tmp",
                SizeMb = mb,
            };
        }

        public ConnectionInfo BuildConnectionInfo()
        {
            AuthenticationMethod auth = KeyPath is not null
                ? new PrivateKeyAuthenticationMethod(Username,
                    string.IsNullOrEmpty(KeyPass) ? new PrivateKeyFile(KeyPath) : new PrivateKeyFile(KeyPath, KeyPass))
                : new PasswordAuthenticationMethod(Username, Password!);
            return new ConnectionInfo(Host, Port, Username, auth)
            {
                Timeout = TimeSpan.FromSeconds(30),
            };
        }

        // "SHA256:abc=" and "abc" compare equal; base64 itself stays case-sensitive.
        public static string NormalizeFingerprint(string value)
        {
            var trimmed = value.Trim();
            if (trimmed.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed["SHA256:".Length..];
            }

            return trimmed.TrimEnd('=');
        }
    }
}
