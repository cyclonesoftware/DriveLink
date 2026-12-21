using System.Diagnostics;

namespace DriveLink.Services;

/// <summary>
/// Diagnostic counters for one mount's data path: which write path each write took, why a
/// streamed upload ended, how long writes waited for its window, how far acknowledgements
/// lagged behind accepted data, how long the upload waited for input, and how reads were
/// served. Counts, bytes and durations only: no paths, names or contents. The conformance
/// harness prints them per phase (spec sftp-pipelined-io, live PIPE-9 diagnosis).
/// </summary>
internal sealed class SftpTransferStatistics
{
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _counts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long Count, double TotalMs, double MaxMs)> _durations = new(StringComparer.Ordinal);

    public void Count(string name, long increment = 1)
    {
        lock (_gate)
        {
            _counts[name] = _counts.GetValueOrDefault(name) + increment;
        }
    }

    public void Max(string name, long value)
    {
        lock (_gate)
        {
            if (!_counts.TryGetValue(name, out var current) || value > current)
            {
                _counts[name] = value;
            }
        }
    }

    public void Duration(string name, long startTimestamp) =>
        DurationMs(name, Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);

    public void DurationMs(string name, double ms)
    {
        lock (_gate)
        {
            var (count, total, max) = _durations.GetValueOrDefault(name);
            _durations[name] = (count + 1, total + ms, Math.Max(max, ms));
        }
    }

    /// <summary>Samples the thread pool, whose callbacks carry SSH.NET's upload progress and read-ahead.</summary>
    public void SampleThreadPool()
    {
        Max("threadpool.pending.max", ThreadPool.PendingWorkItemCount);
        Max("threadpool.threads.max", ThreadPool.ThreadCount);
    }

    /// <summary>One line per counter and per duration, sorted by name; clears everything.</summary>
    public List<string> SummarizeAndReset()
    {
        lock (_gate)
        {
            var lines = _counts.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => $"{kv.Key,-34} {kv.Value,12}")
                .Concat(_durations.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .Select(kv => $"{kv.Key,-34} {kv.Value.Count,12}x  total {kv.Value.TotalMs / 1000,7:F2} s  " +
                        $"avg {kv.Value.TotalMs / Math.Max(1, kv.Value.Count),8:F1} ms  max {kv.Value.MaxMs,8:F1} ms"))
                .ToList();
            _counts.Clear();
            _durations.Clear();
            return lines;
        }
    }
}
