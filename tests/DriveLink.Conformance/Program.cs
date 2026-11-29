using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using DriveLink.Helpers;
using DriveLink.Models;
using DriveLink.Services;
using Fsp;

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
///
/// Exit code = number of failed tests (0 = all passed).
/// </summary>
internal static class Program
{
    private static int _passed;
    private static int _failed;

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

        var fs   = new SftpFileSystem(profile, hideDotFiles: false);
        var host = new FileSystemHost(fs)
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
        try
        {
            WaitForDrive(cfg.Drive);
            Directory.CreateDirectory(root);
            RunBattery(root, cfg);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Fatal: {ex}");
            _failed++;
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
            try { host.Unmount(); } catch { }
            try { host.Dispose(); } catch { }
            try { fs.Disconnect(); } catch { }
        }

        Console.WriteLine();
        Console.WriteLine($"===== {_passed} passed, {_failed} failed =====");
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

            sw.Restart();
            var readHash = HashFileStreaming(path);
            sw.Stop();
            double readMbps = size / 1024.0 / 1024.0 / Math.Max(sw.Elapsed.TotalSeconds, 0.001);

            Console.WriteLine($"      write {writeMbps,7:F2} MB/s   read {readMbps,7:F2} MB/s");
            AssertHashEqual(writeHash, readHash, "large file integrity");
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

    private static void Test(string name, Action body)
    {
        Console.Write($"  {name} ... ");
        try
        {
            body();
            _passed++;
            WriteColored("PASS", ConsoleColor.Green);
            Console.WriteLine();
        }
        catch (Exception ex)
        {
            _failed++;
            WriteColored("FAIL", ConsoleColor.Red);
            Console.WriteLine($"  {ex.Message}");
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

    private static byte[] Pattern(int length, int seed)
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

    private sealed class Config
    {
        public required string Host { get; init; }
        public required int Port { get; init; }
        public required string Username { get; init; }
        public string? Password { get; init; }
        public string? KeyPath { get; init; }
        public string? KeyPass { get; init; }
        public required string RemotePath { get; init; }
        public required char Drive { get; init; }
        public required int LargeMb { get; init; }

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
