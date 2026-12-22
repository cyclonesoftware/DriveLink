using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using DriveLink.Helpers;
using DriveLink.Models;
using DriveLink.Services;
using Fsp;
using Renci.SshNet;

namespace DriveLink.Conformance;

/// <summary>
/// Filesystem conformance + throughput harness for DriveLink.
///
/// Mounts a real SFTP server through the actual <see cref="SftpFileSystem"/> / WinFsp
/// stack, then exercises a battery of file operations against the mounted drive letter
/// using ordinary <see cref="System.IO"/> APIs — the same path Explorer and apps take.
/// This is how we catch WinFsp-contract regressions (overwrite/merge, rename-replace,
/// EOF, truncate, random-access writes) and verify large-copy throughput before shipping.
///
/// Requires WinFsp installed and a reachable SFTP server. Connection details come from
/// environment variables (see README.md):
///   DRIVELINK_TEST_HOST      (required)
///   DRIVELINK_TEST_PORT      (default 22)
///   DRIVELINK_TEST_USER      (required)
///   DRIVELINK_TEST_PASS      (password auth) — or —
///   DRIVELINK_TEST_KEY       (path to an OpenSSH private key)
///   DRIVELINK_TEST_KEYPASS   (optional key passphrase)
///   DRIVELINK_TEST_REMOTE    (remote root path the mount maps to; default "/")
///   DRIVELINK_TEST_DRIVE     (drive letter to use; default first free from Z down)
///   DRIVELINK_TEST_LARGE_MB  (size of the throughput test file; default 64)
///   DRIVELINK_TEST_HOSTKEY   (SHA256 host-key fingerprint; pins the mount and enables
///                             the browsing tests, which seed folders over direct SFTP)
///   DRIVELINK_TEST_BROWSE_FILES (files in the large-folder test; default 2000)
///   DRIVELINK_TEST_PROBE_WRITE_MIBS, DRIVELINK_TEST_PROBE_READ_MIBS (optional: the
///                             throughput probe's streamed-upload and download MiB/s from
///                             the same session; the large-file test then enforces PIPE-9's
///                             floor of half each rate)
///   DRIVELINK_TEST_THREADPOOL_MIN (optional diagnostic: raise the thread pool's minimum
///                             worker threads before mounting. SSH.NET runs upload
///                             acknowledgements and read-ahead on the thread pool; compare a
///                             run with and without it to see whether pool delays slow the drive)
///
/// After each test the mount's own transfer counters are printed under "[drive]": which
/// write path each write took, why a streamed upload ended, window waits, acknowledgement
/// lag, upload input waits, handle reads and seeks, and the thread pool's peak backlog.
///
/// Every WinFsp callback is timed (see <see cref="TimingFileSystem"/>) and SSH
/// connections to the server are counted; each test prints its own breakdown.
///
/// Exit code = number of failed tests (0 = all passed).
/// </summary>
internal static class Program
{
    private static int _passed;
    private static int _failed;
    private static int _skipped;
    private static readonly CallStats Stats = new();
    private static ConnectionSampler? _sampler;
    private static SftpFileSystem? _fs;

    private static int Main()
    {
        Config cfg;
        try { cfg = Config.FromEnvironment(); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Configuration error: {ex.Message}");
            Console.Error.WriteLine("See README.md for the required DRIVELINK_TEST_* environment variables.");
            return 2;
        }

        Console.WriteLine($"DriveLink conformance harness");
        Console.WriteLine($"  server : {cfg.Username}@{cfg.Host}:{cfg.Port}  remote={cfg.RemotePath}");
        Console.WriteLine($"  mount  : {cfg.Drive}:   large-file test = {cfg.LargeMb} MiB");
        if (cfg.ThreadPoolMin is { } poolMin)
        {
            ThreadPool.GetMinThreads(out _, out var ioMin);
            ThreadPool.SetMinThreads(poolMin, Math.Max(ioMin, poolMin));
        }

        ThreadPool.GetMinThreads(out var workerMin, out _);
        Console.WriteLine($"  threads: {Environment.ProcessorCount} processors, thread pool minimum {workerMin} workers" +
            (cfg.ThreadPoolMin is null ? " (default)" : " (DRIVELINK_TEST_THREADPOOL_MIN)"));
        Console.WriteLine();

        var profile = new ConnectionProfile
        {
            DisplayName = "conformance",
            Host        = cfg.Host,
            Port        = cfg.Port,
            Username    = cfg.Username,
            RemotePath  = cfg.RemotePath,
        };
        if (cfg.KeyPath is not null)
        {
            profile.PrivateKeyPath = cfg.KeyPath;
            profile.PrivateKeyPassphraseEncrypted = CredentialHelper.Encrypt(cfg.KeyPass ?? string.Empty);
        }
        else
        {
            profile.PasswordEncrypted = CredentialHelper.Encrypt(cfg.Password!);
        }

        if (cfg.HostKey is not null)
        {
            profile.HostKeyFingerprint = cfg.HostKey;   // pinned: a mismatch refuses the mount
        }

        try { _sampler = new ConnectionSampler(cfg.Host, cfg.Port); }
        catch (Exception ex) { Console.WriteLine($"  (connection counting unavailable: {ex.GetType().Name})"); }

        // Open the browsing tests' seeding connection now, before the mount opens its
        // own, so those tests never need a new connection late in the run.
        SftpClient? direct = null;
        string? browseSkipReason = cfg.HostKey is null ? "set DRIVELINK_TEST_HOSTKEY to enable them" : null;
        if (cfg.HostKey is not null)
        {
            try { direct = Browsing.OpenDirectClient(cfg); }
            catch (Exception ex) { browseSkipReason = $"seeding connection failed: {ex.GetType().Name}: {ex.Message}"; }
        }

        var fs   = new SftpFileSystem(profile, hideDotFiles: false);
        _fs = fs;
        var host = new FileSystemHost(new TimingFileSystem(fs, Stats))
        {
            FileSystemName           = "DriveLink",
            FileInfoTimeout          = 15_000,
            DirInfoTimeout           = 15_000,
            SecurityTimeout          = 15_000,
            VolumeInfoTimeout        = 30_000,
            SectorSize               = 4096,
            SectorsPerAllocationUnit = 1,
        };

        try { fs.Connect(); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Connect failed: {ex.Message}");
            return 2;
        }

        int mount = host.MountEx($"{cfg.Drive}:",
            ThreadCount: 0, SecurityDescriptor: null, Synchronized: false, DebugLog: 0);
        if (mount != 0)
        {
            fs.Disconnect();
            Console.Error.WriteLine($"WinFsp mount failed: 0x{mount:X8} (is WinFsp installed?)");
            return 2;
        }

        string root = $"{cfg.Drive}:\\drivelink-conformance-{Guid.NewGuid():N}";
        string browseName = $"drivelink-browse-{Guid.NewGuid():N}";
        try
        {
            WaitForDrive(cfg.Drive);
            Directory.CreateDirectory(root);
            if (cfg.BrowseOnly)
            {
                Skip("file-operation battery", "DRIVELINK_TEST_ONLY=browse");
            }
            else
            {
                RunBattery(root, cfg);
            }

            Console.WriteLine();
            if (direct is null)
            {
                Skip("browsing tests", browseSkipReason!);
            }
            else
            {
                Browsing.Run(direct, cfg, browseName);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Fatal: {ex}");
            _failed++;
        }
        finally
        {
            // Large seeded folders are removed over direct SFTP, not through the mount.
            if (direct is not null)
            {
                Browsing.DeleteRemoteTree(direct, Browsing.RemoteJoin(cfg.RemotePath, browseName));
            }

            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
            try { host.Unmount(); } catch { }
            try { host.Dispose(); } catch { }
            try { fs.Disconnect(); } catch { }
            try { direct?.Dispose(); } catch { }
            _sampler?.Dispose();
        }

        Console.WriteLine();
        Console.WriteLine($"===== {_passed} passed, {_failed} failed, {_skipped} skipped =====");
        return _failed;
    }

    // ── Test battery ────────────────────────────────────────────────────────────

    private static void RunBattery(string root, Config cfg)
    {
        Test("small file write/read roundtrip", () =>
        {
            var path = Path.Combine(root, "small.bin");
            var data = Pattern(64 * 1024, seed: 1);
            File.WriteAllBytes(path, data);
            AssertBytesEqual(data, File.ReadAllBytes(path), "small roundtrip");
        });

        Test("large file write/read roundtrip + throughput", () =>
        {
            var path = Path.Combine(root, "large.bin");
            long size = (long)cfg.LargeMb * 1024 * 1024;

            var sw = Stopwatch.StartNew();
            var writeHash = WritePatternStreaming(path, size, seed: 7);
            sw.Stop();
            double writeMbps = size / 1024.0 / 1024.0 / Math.Max(sw.Elapsed.TotalSeconds, 0.001);
            PrintBreakdown("write phase");

            sw.Restart();
            var readHash = HashFileStreaming(path);
            sw.Stop();
            double readMbps = size / 1024.0 / 1024.0 / Math.Max(sw.Elapsed.TotalSeconds, 0.001);
            PrintBreakdown("read phase");

            Console.WriteLine($"      write {writeMbps,7:F2} MB/s   read {readMbps,7:F2} MB/s");
            AssertHashEqual(writeHash, readHash, "large file integrity");
            CheckSequentialFloor(cfg, writeMbps, readMbps);
        });

        Test("overwrite existing file (replace content)", () =>
        {
            var path = Path.Combine(root, "replace.bin");
            File.WriteAllBytes(path, Pattern(200_000, seed: 2));
            var v2 = Pattern(120_000, seed: 3);      // different size + content
            File.WriteAllBytes(path, v2);
            AssertBytesEqual(v2, File.ReadAllBytes(path), "overwrite replace");
        });

        Test("copy directory tree onto an existing directory (merge)", () =>
        {
            // Reproduces the reported bug: copying a folder over one that already
            // exists must merge, not hard-error.
            var dst = Path.Combine(root, "dest");
            Directory.CreateDirectory(dst);
            File.WriteAllBytes(Path.Combine(dst, "existing.txt"), Pattern(1000, seed: 4));

            // Simulate the merge: dir already exists (must not throw), add another file.
            Directory.CreateDirectory(dst);                            // idempotent — must succeed
            File.WriteAllBytes(Path.Combine(dst, "added.txt"), Pattern(1000, seed: 5));

            if (!File.Exists(Path.Combine(dst, "existing.txt")) ||
                !File.Exists(Path.Combine(dst, "added.txt")))
                throw new Exception("merge lost a file");
        });

        Test("random-access rewrite (seek + overwrite middle)", () =>
        {
            var path = Path.Combine(root, "random.bin");
            var data = Pattern(512 * 1024, seed: 6);
            File.WriteAllBytes(path, data);

            var patch = Pattern(4096, seed: 99);
            const int at = 100_000;
            using (var fsw = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
            {
                fsw.Seek(at, SeekOrigin.Begin);
                fsw.Write(patch, 0, patch.Length);
            }
            Array.Copy(patch, 0, data, at, patch.Length);
            AssertBytesEqual(data, File.ReadAllBytes(path), "random-access rewrite");
        });

        Test("append", () =>
        {
            var path = Path.Combine(root, "append.bin");
            var a = Pattern(10_000, seed: 8);
            var b = Pattern(7_000, seed: 9);
            File.WriteAllBytes(path, a);
            using (var fsw = new FileStream(path, FileMode.Append, FileAccess.Write))
                fsw.Write(b, 0, b.Length);
            var expected = new byte[a.Length + b.Length];
            Array.Copy(a, expected, a.Length);
            Array.Copy(b, 0, expected, a.Length, b.Length);
            AssertBytesEqual(expected, File.ReadAllBytes(path), "append");
        });

        Test("truncate (grow and shrink via SetLength)", () =>
        {
            var path = Path.Combine(root, "trunc.bin");
            File.WriteAllBytes(path, Pattern(50_000, seed: 10));
            using (var fsw = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
                fsw.SetLength(20_000);
            if (new FileInfo(path).Length != 20_000) throw new Exception("shrink size mismatch");
            using (var fsw = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
                fsw.SetLength(30_000);
            if (new FileInfo(path).Length != 30_000) throw new Exception("grow size mismatch");
        });

        Test("rename file", () =>
        {
            var a = Path.Combine(root, "rn-a.bin");
            var b = Path.Combine(root, "rn-b.bin");
            var data = Pattern(5000, seed: 11);
            File.WriteAllBytes(a, data);
            File.Move(a, b);
            if (File.Exists(a)) throw new Exception("source still exists after rename");
            AssertBytesEqual(data, File.ReadAllBytes(b), "rename");
        });

        Test("move with overwrite (rename-replace)", () =>
        {
            var a = Path.Combine(root, "mv-a.bin");
            var b = Path.Combine(root, "mv-b.bin");
            var da = Pattern(6000, seed: 12);
            File.WriteAllBytes(a, da);
            File.WriteAllBytes(b, Pattern(3000, seed: 13));
            File.Move(a, b, overwrite: true);
            if (File.Exists(a)) throw new Exception("source still exists after move");
            AssertBytesEqual(da, File.ReadAllBytes(b), "move-overwrite");
        });

        Test("read past EOF returns 0", () =>
        {
            var path = Path.Combine(root, "eof.bin");
            var data = Pattern(4096, seed: 14);
            File.WriteAllBytes(path, data);
            using var fsr = new FileStream(path, FileMode.Open, FileAccess.Read);
            fsr.Seek(0, SeekOrigin.End);
            var one = new byte[16];
            int n = fsr.Read(one, 0, one.Length);
            if (n != 0) throw new Exception($"expected 0 bytes at EOF, got {n}");
        });

        Test("delete file and directory", () =>
        {
            var dir = Path.Combine(root, "todelete");
            Directory.CreateDirectory(dir);
            var f = Path.Combine(dir, "f.bin");
            File.WriteAllBytes(f, Pattern(100, seed: 15));
            File.Delete(f);
            if (File.Exists(f)) throw new Exception("file still exists after delete");
            Directory.Delete(dir);
            if (Directory.Exists(dir)) throw new Exception("dir still exists after delete");
        });
    }

    // ── Test plumbing ─────────────────────────────────────────────────────────────

    internal static void Test(string name, Action body)
    {
        Console.Write($"  {name} ... ");
        Stats.Reset();
        _sampler?.SnapshotAndReset();
        var sw = Stopwatch.StartNew();
        try
        {
            body();
            _passed++;
            WriteColored("PASS", ConsoleColor.Green);
            Console.WriteLine($"  ({sw.Elapsed.TotalSeconds:F1} s)");
        }
        catch (Exception ex)
        {
            _failed++;
            WriteColored("FAIL", ConsoleColor.Red);
            Console.WriteLine($"  ({sw.Elapsed.TotalSeconds:F1} s)  {ex.Message}");
        }

        PrintBreakdown(null);
    }

    internal static void Skip(string name, string reason)
    {
        _skipped++;
        Console.Write($"  {name} ... ");
        WriteColored("SKIPPED", ConsoleColor.Yellow);
        Console.WriteLine($"  {reason}");
    }

    /// <summary>Prints the WinFsp call timings and SSH connection counts since the last reset.</summary>
    internal static void PrintBreakdown(string? label)
    {
        var lines = Stats.SummarizeAndReset(top: 6);
        var driveLines = _fs?.TransferStatistics.SummarizeAndReset() ?? new List<string>();
        var (opened, peak) = _sampler?.SnapshotAndReset() ?? (-1, -1);
        if (lines.Count == 0 && driveLines.Count == 0 && opened <= 0)
        {
            return;
        }

        if (label is not null)
        {
            Console.WriteLine($"      [{label}]");
        }

        foreach (var line in lines)
        {
            Console.WriteLine($"      {line}");
        }

        foreach (var line in driveLines)
        {
            Console.WriteLine($"      [drive] {line}");
        }

        if (opened >= 0)
        {
            Console.WriteLine($"      SSH connections opened {opened}, most open at once {peak}");
        }
    }

    private static void WriteColored(string text, ConsoleColor color)
    {
        var prev = Console.ForegroundColor;
        Console.ForegroundColor = color;
        Console.Write(text);
        Console.ForegroundColor = prev;
    }

    // ── Data helpers ──────────────────────────────────────────────────────────────

    internal static byte[] Pattern(int length, int seed)
    {
        var rng  = new Random(seed);
        var data = new byte[length];
        rng.NextBytes(data);
        return data;
    }

    private static byte[] WritePatternStreaming(string path, long size, int seed)
    {
        var rng   = new Random(seed);
        var chunk = new byte[1024 * 1024];
        using var sha = SHA256.Create();
        using (var fsw = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None,
                   bufferSize: 1024 * 1024, FileOptions.SequentialScan))
        {
            long remaining = size;
            while (remaining > 0)
            {
                int n = (int)Math.Min(chunk.Length, remaining);
                rng.NextBytes(chunk.AsSpan(0, n));
                fsw.Write(chunk, 0, n);
                sha.TransformBlock(chunk, 0, n, null, 0);
                remaining -= n;
            }
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return sha.Hash!;
    }

    private static byte[] HashFileStreaming(string path)
    {
        using var sha = SHA256.Create();
        using var fsr = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 1024 * 1024, FileOptions.SequentialScan);
        return sha.ComputeHash(fsr);
    }

    private static void AssertBytesEqual(byte[] expected, byte[] actual, string what)
    {
        if (expected.Length != actual.Length)
            throw new Exception($"{what}: length {actual.Length} != expected {expected.Length}");
        if (!expected.AsSpan().SequenceEqual(actual))
            throw new Exception($"{what}: content mismatch");
    }

    // PIPE-9 (docs/specs/sftp-pipelined-io.md): each drive direction must reach at least
    // half of the throughput probe's rate for the same direction, host and size, measured
    // in the same session. The harness cannot measure the probe itself, so the person
    // passes the probe's streamed-upload and download rates in MiB/s. Without them the
    // floor is reported as not checked, never as passed.
    private static void CheckSequentialFloor(Config cfg, double writeMibs, double readMibs)
    {
        if (cfg.ProbeWriteMibs is not { } probeWrite || cfg.ProbeReadMibs is not { } probeRead)
        {
            Console.WriteLine("      PIPE-9 floor NOT CHECKED: set DRIVELINK_TEST_PROBE_WRITE_MIBS and " +
                "DRIVELINK_TEST_PROBE_READ_MIBS to the probe's streamed-upload and download MiB/s from this session");
            return;
        }

        if (cfg.LargeMb != 64)
        {
            Console.WriteLine($"      PIPE-9 note: the criterion is stated for 64 MiB; this run used {cfg.LargeMb} MiB");
        }

        double writeFloor = probeWrite / 2;
        double readFloor = probeRead / 2;
        Console.WriteLine($"      PIPE-9 floor: write {writeMibs:F2} >= {writeFloor:F2} (half of probe {probeWrite:F2}), " +
            $"read {readMibs:F2} >= {readFloor:F2} (half of probe {probeRead:F2}) MiB/s");
        if (writeMibs < writeFloor || readMibs < readFloor)
        {
            throw new Exception($"PIPE-9 floor missed: write {writeMibs:F2} (floor {writeFloor:F2}), " +
                $"read {readMibs:F2} (floor {readFloor:F2}) MiB/s");
        }
    }

    private static double? ParseRate(string? value) =>
        double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var rate)
        && rate > 0 ? rate : null;

    private static void AssertHashEqual(byte[] a, byte[] b, string what)
    {
        if (!a.AsSpan().SequenceEqual(b))
            throw new Exception($"{what}: SHA-256 mismatch (data corrupted in transit)");
    }

    private static void WaitForDrive(char drive)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (Directory.Exists($"{drive}:\\")) return;
            Thread.Sleep(100);
        }
        throw new Exception($"drive {drive}: did not become ready");
    }

    // ── Config ──────────────────────────────────────────────────────────────────

    internal sealed class Config
    {
        public string? HostKey { get; init; }
        public bool BrowseOnly { get; init; }
        public required int BrowseFiles { get; init; }
        public required string Host { get; init; }
        public required int Port { get; init; }
        public required string Username { get; init; }
        public string? Password { get; init; }
        public string? KeyPath { get; init; }
        public string? KeyPass { get; init; }
        public required string RemotePath { get; init; }
        public required char Drive { get; init; }
        public required int LargeMb { get; init; }
        public double? ProbeWriteMibs { get; init; }
        public double? ProbeReadMibs { get; init; }
        public int? ThreadPoolMin { get; init; }

        public static Config FromEnvironment()
        {
            string Req(string name) =>
                Environment.GetEnvironmentVariable(name)
                ?? throw new Exception($"missing required environment variable {name}");
            string? Opt(string name) => Environment.GetEnvironmentVariable(name);

            var host = Req("DRIVELINK_TEST_HOST");
            var user = Req("DRIVELINK_TEST_USER");
            var pass = Opt("DRIVELINK_TEST_PASS");
            var key  = Opt("DRIVELINK_TEST_KEY");
            if (pass is null && key is null)
                throw new Exception("set either DRIVELINK_TEST_PASS or DRIVELINK_TEST_KEY");

            int port = int.TryParse(Opt("DRIVELINK_TEST_PORT"), out var p) ? p : 22;
            int mb   = int.TryParse(Opt("DRIVELINK_TEST_LARGE_MB"), out var m) ? m : 64;
            char drive = ResolveDrive(Opt("DRIVELINK_TEST_DRIVE"));

            return new Config
            {
                Host = host, Port = port, Username = user,
                Password = pass, KeyPath = key, KeyPass = Opt("DRIVELINK_TEST_KEYPASS"),
                RemotePath = Opt("DRIVELINK_TEST_REMOTE") ?? "/",
                Drive = drive, LargeMb = mb,
                ProbeWriteMibs = ParseRate(Opt("DRIVELINK_TEST_PROBE_WRITE_MIBS")),
                ProbeReadMibs = ParseRate(Opt("DRIVELINK_TEST_PROBE_READ_MIBS")),
                ThreadPoolMin = int.TryParse(Opt("DRIVELINK_TEST_THREADPOOL_MIN"), out var tp) && tp is > 0 and <= 512 ? tp : null,
                HostKey = string.IsNullOrWhiteSpace(Opt("DRIVELINK_TEST_HOSTKEY")) ? null : Opt("DRIVELINK_TEST_HOSTKEY")!.Trim(),
                BrowseOnly = string.Equals(Opt("DRIVELINK_TEST_ONLY"), "browse", StringComparison.OrdinalIgnoreCase),
                BrowseFiles = int.TryParse(Opt("DRIVELINK_TEST_BROWSE_FILES"), out var bf) && bf > 0 && bf <= 50_000 ? bf : 2000,
            };
        }

        private static char ResolveDrive(string? requested)
        {
            var inUse = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
            if (!string.IsNullOrWhiteSpace(requested))
            {
                char c = char.ToUpperInvariant(requested![0]);
                if (inUse.Contains(c)) throw new Exception($"drive {c}: is already in use");
                return c;
            }
            for (char c = 'Z'; c >= 'F'; c--)
                if (!inUse.Contains(c)) return c;
            throw new Exception("no free drive letters");
        }
    }
}
