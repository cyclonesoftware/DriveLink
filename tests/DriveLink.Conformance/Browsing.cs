using System.Diagnostics;
using System.IO;
using System.Linq;
using DriveLink.Services;
using Renci.SshNet;

namespace DriveLink.Conformance;

/// <summary>
/// Folder-browsing tests.  Folders are seeded and removed over a direct, host-key-pinned
/// SFTP connection (fast, and invisible to the mount's caches), then browsed through the
/// mounted drive with ordinary System.IO calls.
/// </summary>
internal static class Browsing
{
    private const int TreeDepth = 6;
    private const int FilesPerLevel = 50;
    private const int HeldOpenFiles = 24;
    private static readonly ParallelOptions Parallelism = new() { MaxDegreeOfParallelism = 16 };

    public static void Run(SftpClient direct, Program.Config cfg, string browseName)
    {
        string remoteRoot = RemoteJoin(cfg.RemotePath, browseName);
        string mountRoot = $"{cfg.Drive}:\\{browseName}";
        direct.CreateDirectory(remoteRoot);

        LargeFolder(direct, cfg.BrowseFiles, remoteRoot, mountRoot);
        TreeWalk(direct, remoteRoot, mountRoot);
        LookupsWhileFilesOpen(direct, remoteRoot, mountRoot);
    }

    /// <summary>
    /// A folder bigger than one WinFsp directory page must list every file exactly once,
    /// cold and warm.  Catches lost or repeated entries across pages.
    /// </summary>
    private static void LargeFolder(SftpClient direct, int count, string remoteRoot, string mountRoot)
    {
        string remote = $"{remoteRoot}/big";
        string mount = Path.Combine(mountRoot, "big");
        var expected = Enumerable.Range(0, count).Select(i => $"f-{i:D5}.txt").ToHashSet(StringComparer.Ordinal);

        var seed = Stopwatch.StartNew();
        direct.CreateDirectory(remote);
        Parallel.ForEach(expected, Parallelism, name => direct.Create($"{remote}/{name}").Dispose());
        Console.WriteLine($"  (seeded {count} files over direct SFTP in {seed.Elapsed.TotalSeconds:F1} s)");

        foreach (var pass in new[] { "cold", "warm" })
        {
            Program.Test($"large folder listing, {count} files, {pass}", () =>
            {
                var listed = Directory.EnumerateFiles(mount).Select(Path.GetFileName).ToList();
                var unique = listed.ToHashSet(StringComparer.Ordinal);
                int duplicates = listed.Count - unique.Count;
                int missing = expected.Count(n => !unique.Contains(n));
                int unexpected = unique.Count(n => !expected.Contains(n!));
                if (duplicates != 0 || missing != 0 || unexpected != 0)
                {
                    throw new Exception(
                        $"listed {listed.Count} entries for {count} files: " +
                        $"{missing} missing, {duplicates} repeated, {unexpected} unexpected");
                }
            });
        }
    }

    /// <summary>
    /// Walks down a nested tree, back up, and down again, listing each level and probing
    /// desktop.ini as Explorer does.  Each level must list its files and subfolder.
    /// </summary>
    private static void TreeWalk(SftpClient direct, string remoteRoot, string mountRoot)
    {
        var remoteLevels = new List<string>();
        var mountLevels = new List<string>();
        string remote = $"{remoteRoot}/tree";
        string mount = Path.Combine(mountRoot, "tree");
        for (int level = 0; level <= TreeDepth; level++)
        {
            remoteLevels.Add(remote);
            mountLevels.Add(mount);
            remote = $"{remote}/d{level + 1}";
            mount = Path.Combine(mount, $"d{level + 1}");
        }

        foreach (var dir in remoteLevels)
        {
            direct.CreateDirectory(dir);
        }

        Parallel.ForEach(
            remoteLevels.SelectMany(dir => Enumerable.Range(0, FilesPerLevel).Select(i => $"{dir}/file-{i:D3}.txt")),
            Parallelism,
            path => direct.Create(path).Dispose());

        void Walk(string label, IEnumerable<int> order)
        {
            Program.Test($"tree walk, {label}", () =>
            {
                var steps = new List<double>();
                foreach (int level in order)
                {
                    var step = Stopwatch.StartNew();
                    int entries = Directory.EnumerateFileSystemEntries(mountLevels[level]).Count();
                    _ = File.Exists(Path.Combine(mountLevels[level], "desktop.ini"));
                    steps.Add(step.Elapsed.TotalMilliseconds);

                    int expected = FilesPerLevel + (level < TreeDepth ? 1 : 0);
                    if (entries != expected)
                    {
                        throw new Exception($"level {level} listed {entries} entries, expected {expected}");
                    }
                }

                Console.Write($"per level {string.Join(" ", steps.Select(ms => $"{ms:F0}"))} ms  ");
            });
        }

        var down = Enumerable.Range(0, TreeDepth + 1).ToArray();
        Walk("down, cold", down);
        Walk("up", Enumerable.Reverse(down));
        Walk("down again", down);
    }

    /// <summary>
    /// Measurement: with many files held open after a read (each holds a pooled SSH
    /// connection in DriveLink), how long do a fresh lookup and a fresh listing take?
    /// Passes when the calls complete; the numbers are the result.
    /// </summary>
    private static void LookupsWhileFilesOpen(SftpClient direct, string remoteRoot, string mountRoot)
    {
        string remoteOpen = $"{remoteRoot}/held";
        string remoteFresh = $"{remoteRoot}/fresh";
        direct.CreateDirectory(remoteOpen);
        direct.CreateDirectory(remoteFresh);
        var content = Program.Pattern(4096, seed: 21);
        Parallel.For(0, HeldOpenFiles, Parallelism, i => direct.WriteAllBytes($"{remoteOpen}/h-{i:D2}.bin", content));
        Parallel.For(0, 10, Parallelism, i => direct.WriteAllBytes($"{remoteFresh}/n-{i:D2}.bin", content));

        var held = new List<FileStream>();
        try
        {
            Program.Test($"open and read {HeldOpenFiles} files, keep them open", () =>
            {
                var buffer = new byte[4096];
                for (int i = 0; i < HeldOpenFiles; i++)
                {
                    var stream = new FileStream(Path.Combine(mountRoot, "held", $"h-{i:D2}.bin"),
                        FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
                    held.Add(stream);
                    if (stream.Read(buffer, 0, buffer.Length) != buffer.Length)
                    {
                        throw new Exception($"short read on held file {i}");
                    }
                }
            });

            Program.Test($"fresh lookups and listing with {HeldOpenFiles} files open (measurement)", () =>
            {
                var timings = new List<string>();
                var sw = Stopwatch.StartNew();
                _ = File.Exists(Path.Combine(mountRoot, "fresh", "n-00.bin"));
                timings.Add($"stat {sw.ElapsedMilliseconds} ms");

                sw.Restart();
                _ = File.Exists(Path.Combine(mountRoot, "fresh", "does-not-exist.bin"));
                timings.Add($"missing {sw.ElapsedMilliseconds} ms");

                sw.Restart();
                int entries = Directory.EnumerateFiles(Path.Combine(mountRoot, "fresh")).Count();
                timings.Add($"list {sw.ElapsedMilliseconds} ms");

                Console.Write($"{string.Join(", ", timings)}  ");
                if (entries != 10)
                {
                    throw new Exception($"fresh folder listed {entries} files, expected 10");
                }
            });
        }
        finally
        {
            foreach (var stream in held)
            {
                try { stream.Dispose(); } catch { }
            }
        }
    }

    public static SftpClient OpenDirectClient(Program.Config cfg)
    {
        AuthenticationMethod auth = cfg.KeyPath is not null
            ? new PrivateKeyAuthenticationMethod(cfg.Username,
                string.IsNullOrEmpty(cfg.KeyPass) ? new PrivateKeyFile(cfg.KeyPath) : new PrivateKeyFile(cfg.KeyPath, cfg.KeyPass))
            : new PasswordAuthenticationMethod(cfg.Username, cfg.Password!);
        var client = new SftpClient(new ConnectionInfo(cfg.Host, cfg.Port, cfg.Username, auth))
        {
            OperationTimeout = TimeSpan.FromMinutes(2),
        };

        // Pinned only: no first-use trust for the seeding connection.
        client.HostKeyReceived += (_, e) =>
        {
            var decision = HostKeyPolicy.Evaluate(cfg.HostKey, e.FingerPrintSHA256);
            e.CanTrust = !decision.IsFirstUse && decision.CanTrust;
        };
        client.Connect();
        return client;
    }

    public static void DeleteRemoteTree(SftpClient direct, string path)
    {
        try
        {
            if (!direct.Exists(path))
            {
                return;
            }

            var entries = direct.ListDirectory(path).Where(e => e.Name is not "." and not "..").ToList();
            Parallel.ForEach(entries.Where(e => !e.IsDirectory), Parallelism, e => direct.DeleteFile(e.FullName));
            foreach (var dir in entries.Where(e => e.IsDirectory))
            {
                DeleteRemoteTree(direct, dir.FullName);
            }

            direct.DeleteDirectory(path);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  cleanup: could not remove a seeded folder ({ex.GetType().Name}: {ex.Message})");
        }
    }

    public static string RemoteJoin(string remoteRoot, string name) => $"{remoteRoot.TrimEnd('/')}/{name}";
}
