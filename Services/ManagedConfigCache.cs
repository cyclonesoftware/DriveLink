using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DriveLink.Services;

/// <summary>
/// The last accepted envelope, exactly as received. It is re-verified before every use, so
/// editing the cache cannot inject configuration (CACHE-4).
/// </summary>
internal sealed record ManagedConfigCacheEntry(
    string SourceKey, byte[] Envelope, string? Validator, long Serial);

/// <summary>Per-user cache of the last accepted managed configuration (CACHE-1).</summary>
internal sealed class ManagedConfigCache
{
    private readonly string _path;

    internal ManagedConfigCache(string path)
    {
        _path = path;
    }

    internal ManagedConfigCacheEntry? Read()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return null;
            }

            var stored = JsonSerializer.Deserialize<StoredEntry>(File.ReadAllBytes(_path));
            if (stored?.SourceKey is null || stored.Envelope is null)
            {
                return null;
            }

            return new ManagedConfigCacheEntry(
                stored.SourceKey, Convert.FromBase64String(stored.Envelope), stored.Validator, stored.Serial);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException)
        {
            return null;
        }
    }

    internal void Write(ManagedConfigCacheEntry entry)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var stored = new StoredEntry
        {
            SourceKey = entry.SourceKey,
            Envelope = Convert.ToBase64String(entry.Envelope),
            Validator = entry.Validator,
            Serial = entry.Serial,
        };

        var temp = _path + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(stored));
        File.Move(temp, _path, overwrite: true);
    }

    /// <summary>
    /// Lower-case hex SHA-256 over the source and the trusted keys, independent of key
    /// order. A cache written for another source or key set is not used (CACHE-2).
    /// </summary>
    internal static string ComputeSourceKey(Uri source, IReadOnlyList<byte[]> trustedKeys)
    {
        var builder = new StringBuilder(source.AbsoluteUri);
        foreach (var key in trustedKeys.Select(Convert.ToHexStringLower).Order(StringComparer.Ordinal))
        {
            builder.Append('\n').Append(key);
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private sealed class StoredEntry
    {
        public string? SourceKey { get; set; }
        public string? Envelope { get; set; }
        public string? Validator { get; set; }
        public long Serial { get; set; }
    }
}
