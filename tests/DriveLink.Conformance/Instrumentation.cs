using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using Fsp;
using FileInfo = Fsp.Interop.FileInfo;
using VolumeInfo = Fsp.Interop.VolumeInfo;

namespace DriveLink.Conformance;

/// <summary>
/// Sits between WinFsp and the real <see cref="DriveLink.Services.SftpFileSystem"/> and
/// times every callback the file system implements.  It changes no behaviour: each
/// override delegates straight to the inner file system, and anything the inner file
/// system does not override falls through to the same <see cref="FileSystemBase"/>
/// default it would have used.  Only operation names, byte counts and durations are
/// recorded — no paths, names or file contents.
/// </summary>
internal sealed class TimingFileSystem : FileSystemBase
{
    private readonly FileSystemBase _inner;
    private readonly CallStats _stats;

    public TimingFileSystem(FileSystemBase inner, CallStats stats)
    {
        _inner = inner;
        _stats = stats;
    }

    public override int GetVolumeInfo(out VolumeInfo volumeInfo)
    {
        long start = Stopwatch.GetTimestamp();
        int status = _inner.GetVolumeInfo(out volumeInfo);
        _stats.Record("GetVolumeInfo", start, 0);
        return status;
    }

    public override int GetSecurityByName(string fileName, out uint fileAttributes,
        ref byte[] securityDescriptor)
    {
        long start = Stopwatch.GetTimestamp();
        int status = _inner.GetSecurityByName(fileName, out fileAttributes, ref securityDescriptor);
        _stats.Record("GetSecurityByName", start, 0);
        return status;
    }

    public override int GetFileInfo(object fileNode, object fileDesc, out FileInfo fileInfo)
    {
        long start = Stopwatch.GetTimestamp();
        int status = _inner.GetFileInfo(fileNode, fileDesc, out fileInfo);
        _stats.Record("GetFileInfo", start, 0);
        return status;
    }

    public override int Open(string fileName, uint createOptions, uint grantedAccess,
        out object fileNode, out object fileDesc, out FileInfo fileInfo, out string normalizedName)
    {
        long start = Stopwatch.GetTimestamp();
        int status = _inner.Open(fileName, createOptions, grantedAccess,
            out fileNode, out fileDesc, out fileInfo, out normalizedName);
        _stats.Record("Open", start, 0);
        return status;
    }

    public override int Create(string fileName, uint createOptions, uint grantedAccess,
        uint fileAttributes, byte[] securityDescriptor, ulong allocationSize,
        out object fileNode, out object fileDesc, out FileInfo fileInfo, out string normalizedName)
    {
        long start = Stopwatch.GetTimestamp();
        int status = _inner.Create(fileName, createOptions, grantedAccess, fileAttributes,
            securityDescriptor, allocationSize, out fileNode, out fileDesc, out fileInfo, out normalizedName);
        _stats.Record("Create", start, 0);
        return status;
    }

    public override void Close(object fileNode, object fileDesc)
    {
        long start = Stopwatch.GetTimestamp();
        _inner.Close(fileNode, fileDesc);
        _stats.Record("Close", start, 0);
    }

    public override int Overwrite(object fileNode, object fileDesc, uint fileAttributes,
        bool replaceFileAttributes, ulong allocationSize, out FileInfo fileInfo)
    {
        long start = Stopwatch.GetTimestamp();
        int status = _inner.Overwrite(fileNode, fileDesc, fileAttributes, replaceFileAttributes,
            allocationSize, out fileInfo);
        _stats.Record("Overwrite", start, 0);
        return status;
    }

    public override int Flush(object fileNode, object fileDesc, out FileInfo fileInfo)
    {
        long start = Stopwatch.GetTimestamp();
        int status = _inner.Flush(fileNode, fileDesc, out fileInfo);
        _stats.Record("Flush", start, 0);
        return status;
    }

    public override int SetBasicInfo(object fileNode, object fileDesc, uint fileAttributes,
        ulong creationTime, ulong lastAccessTime, ulong lastWriteTime, ulong changeTime,
        out FileInfo fileInfo)
    {
        long start = Stopwatch.GetTimestamp();
        int status = _inner.SetBasicInfo(fileNode, fileDesc, fileAttributes, creationTime,
            lastAccessTime, lastWriteTime, changeTime, out fileInfo);
        _stats.Record("SetBasicInfo", start, 0);
        return status;
    }

    public override int Read(object fileNode, object fileDesc, IntPtr buffer, ulong offset,
        uint length, out uint bytesTransferred)
    {
        long start = Stopwatch.GetTimestamp();
        int status = _inner.Read(fileNode, fileDesc, buffer, offset, length, out bytesTransferred);
        _stats.Record("Read", start, bytesTransferred, length);
        return status;
    }

    public override int Write(object fileNode, object fileDesc, IntPtr buffer, ulong offset,
        uint length, bool writeToEndOfFile, bool constrainedIo, out uint bytesTransferred,
        out FileInfo fileInfo)
    {
        long start = Stopwatch.GetTimestamp();
        int status = _inner.Write(fileNode, fileDesc, buffer, offset, length, writeToEndOfFile,
            constrainedIo, out bytesTransferred, out fileInfo);
        _stats.Record("Write", start, bytesTransferred, length);
        return status;
    }

    // Timed per page (one WinFsp directory request), not per entry.  The base
    // implementation calls ReadDirectoryEntry below, which delegates to the inner
    // file system, exactly as the base implementation would on the inner one.
    public override int ReadDirectory(object fileNode, object fileDesc, string pattern,
        string marker, IntPtr buffer, uint length, out uint bytesTransferred)
    {
        long start = Stopwatch.GetTimestamp();
        int status = base.ReadDirectory(fileNode, fileDesc, pattern, marker, buffer, length,
            out bytesTransferred);
        _stats.Record(marker is null ? "ReadDirectory first page" : "ReadDirectory next page",
            start, bytesTransferred);
        return status;
    }

    public override bool ReadDirectoryEntry(object fileNode, object fileDesc, string pattern,
        string marker, ref object context, out string fileName, out FileInfo fileInfo)
        => _inner.ReadDirectoryEntry(fileNode, fileDesc, pattern, marker, ref context,
            out fileName, out fileInfo);

    public override int CanDelete(object fileNode, object fileDesc, string fileName)
    {
        long start = Stopwatch.GetTimestamp();
        int status = _inner.CanDelete(fileNode, fileDesc, fileName);
        _stats.Record("CanDelete", start, 0);
        return status;
    }

    public override void Cleanup(object fileNode, object fileDesc, string fileName, uint flags)
    {
        long start = Stopwatch.GetTimestamp();
        _inner.Cleanup(fileNode, fileDesc, fileName, flags);
        _stats.Record("Cleanup", start, 0);
    }

    public override int Rename(object fileNode, object fileDesc, string fileName,
        string newFileName, bool replaceIfExists)
    {
        long start = Stopwatch.GetTimestamp();
        int status = _inner.Rename(fileNode, fileDesc, fileName, newFileName, replaceIfExists);
        _stats.Record("Rename", start, 0);
        return status;
    }

    public override int SetFileSize(object fileNode, object fileDesc, ulong newSize,
        bool setAllocationSize, out FileInfo fileInfo)
    {
        long start = Stopwatch.GetTimestamp();
        int status = _inner.SetFileSize(fileNode, fileDesc, newSize, setAllocationSize, out fileInfo);
        _stats.Record("SetFileSize", start, 0);
        return status;
    }
}

/// <summary>Thread-safe per-operation timing, summarised and cleared per test phase.</summary>
internal sealed class CallStats
{
    private readonly object _gate = new();
    private readonly Dictionary<string, List<(double Ms, long Bytes, long Requested)>> _calls = new();

    public void Record(string op, long startTimestamp, long bytes, long requested = 0)
    {
        double ms = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
        lock (_gate)
        {
            if (!_calls.TryGetValue(op, out var list))
            {
                list = new List<(double, long, long)>();
                _calls[op] = list;
            }

            list.Add((ms, bytes, requested));
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _calls.Clear();
        }
    }

    /// <summary>One line per operation, most total time first; clears the counters.</summary>
    public List<string> SummarizeAndReset(int top)
    {
        Dictionary<string, List<(double Ms, long Bytes, long Requested)>> snapshot;
        lock (_gate)
        {
            snapshot = new Dictionary<string, List<(double, long, long)>>(_calls);
            _calls.Clear();
        }

        var lines = new List<string>();
        foreach (var (op, calls) in snapshot.OrderByDescending(kv => kv.Value.Sum(c => c.Ms)).Take(top))
        {
            var sorted = calls.Select(c => c.Ms).OrderBy(ms => ms).ToArray();
            double total = sorted.Sum();
            string line =
                $"{op,-24} {calls.Count,6}x  total {total / 1000,7:F1} s  " +
                $"p50 {Percentile(sorted, 0.50),6:F0} ms  p95 {Percentile(sorted, 0.95),6:F0} ms  " +
                $"max {sorted[^1],6:F0} ms  >1s {sorted.Count(ms => ms > 1000),4}";
            long bytes = calls.Sum(c => c.Bytes);
            if (bytes > 0 && op is "Read" or "Write")
            {
                line += $"  avg {calls.Average(c => c.Requested) / 1024,5:F0} KiB asked, " +
                        $"{(double)bytes / calls.Count / 1024,5:F0} KiB done";
            }
            else if (op.StartsWith("ReadDirectory", StringComparison.Ordinal))
            {
                line += $"  avg {(double)bytes / calls.Count / 1024,5:F1} KiB/page";
            }

            lines.Add(line);
        }

        return lines;
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0)
        {
            return 0;
        }

        int index = (int)Math.Ceiling(p * sorted.Length) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }
}

/// <summary>
/// Counts SSH connections to the test server by sampling this machine's TCP table, so
/// connection churn is visible without touching the app's pool.  A connection shorter
/// than one sample interval can be missed; DriveLink connections take seconds to set up.
/// </summary>
internal sealed class ConnectionSampler : IDisposable
{
    private readonly HashSet<IPAddress> _addresses;
    private readonly int _port;
    private readonly object _gate = new();
    private readonly Thread _thread;
    private volatile bool _stop;

    private HashSet<int> _alive = new();
    private int _opened;
    private int _peak;

    public ConnectionSampler(string host, int port)
    {
        _port = port;
        _addresses = Dns.GetHostAddresses(host).Select(Normalize).ToHashSet();
        _thread = new Thread(Loop) { IsBackground = true, Name = "connection-sampler" };
        _thread.Start();
    }

    /// <summary>Connections opened since the last call, and the most open at once.</summary>
    public (int Opened, int Peak) SnapshotAndReset()
    {
        lock (_gate)
        {
            var result = (_opened, _peak);
            _opened = 0;
            _peak = _alive.Count;
            return result;
        }
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join(1000);
    }

    private void Loop()
    {
        while (!_stop)
        {
            try
            {
                var now = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections()
                    .Where(c => c.State == TcpState.Established
                        && c.RemoteEndPoint.Port == _port
                        && _addresses.Contains(Normalize(c.RemoteEndPoint.Address)))
                    .Select(c => c.LocalEndPoint.Port)
                    .ToHashSet();

                lock (_gate)
                {
                    _opened += now.Count(p => !_alive.Contains(p));
                    _alive = now;
                    _peak = Math.Max(_peak, now.Count);
                }
            }
            catch
            {
                // Sampling is best-effort diagnostics; never fail a test over it.
            }

            Thread.Sleep(100);
        }
    }

    private static IPAddress Normalize(IPAddress address)
        => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
