using System.IO;
using System.Net;
using System.Net.Http;

namespace DriveLink.Services;

internal enum ManagedConfigFetchStatus { Ok, NotModified, Unavailable }

/// <summary>
/// Outcome of one fetch. <see cref="Reason"/> describes a failure and never contains the
/// fetched content.
/// </summary>
internal sealed record ManagedConfigFetchResult(
    ManagedConfigFetchStatus Status, byte[]? Content, string? Validator, string Reason);

/// <summary>Fetches the signed configuration envelope. Trust comes from its signature, not from here.</summary>
internal interface IManagedConfigSource
{
    Task<ManagedConfigFetchResult> FetchAsync(string? previousValidator, CancellationToken cancellationToken);
}

/// <summary>
/// Fetches over HTTPS (NET-1, NET-2, REFRESH-2). Redirects are followed here rather than by
/// the handler, so a redirect to anything but https:// is refused. No credentials or
/// cookies are ever sent.
/// </summary>
internal sealed class HttpsManagedConfigSource : IManagedConfigSource
{
    internal const int MaxBytes = 1024 * 1024;
    internal const int MaxRedirects = 3;
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private readonly Uri _uri;
    private readonly HttpClient _client;
    private readonly TimeSpan _timeout;

    internal HttpsManagedConfigSource(Uri uri, HttpMessageHandler handler, TimeSpan timeout)
    {
        _uri = uri;
        _timeout = timeout;
        _client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal static HttpsManagedConfigSource Create(Uri uri)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            Credentials = null,
            PreAuthenticate = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };
        return new HttpsManagedConfigSource(uri, handler, DefaultTimeout);
    }

    public async Task<ManagedConfigFetchResult> FetchAsync(string? previousValidator, CancellationToken cancellationToken)
    {
        if (_uri.Scheme != Uri.UriSchemeHttps)
        {
            return Unavailable("the configuration address is not https://");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);

        try
        {
            var current = _uri;
            for (var redirects = 0; ; redirects++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                if (previousValidator is not null)
                {
                    request.Headers.TryAddWithoutValidation("If-None-Match", previousValidator);
                }

                using var response = await _client
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .WaitAsync(timeout.Token)
                    .ConfigureAwait(false);

                var status = (int)response.StatusCode;
                if (status is 301 or 302 or 303 or 307 or 308)
                {
                    if (redirects == MaxRedirects)
                    {
                        return Unavailable("too many redirects");
                    }

                    var location = response.Headers.Location;
                    if (location is null)
                    {
                        return Unavailable($"redirect ({status}) without a location");
                    }

                    var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                    if (next.Scheme != Uri.UriSchemeHttps)
                    {
                        return Unavailable("redirect to a non-https address was refused");
                    }

                    current = next;
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    return new ManagedConfigFetchResult(ManagedConfigFetchStatus.NotModified, null, previousValidator, string.Empty);
                }

                if (response.StatusCode != HttpStatusCode.OK)
                {
                    return Unavailable($"server returned HTTP {status}");
                }

                if (response.Content.Headers.ContentLength > MaxBytes)
                {
                    return Unavailable("document is larger than 1 MiB");
                }

                var body = await ReadCappedAsync(response.Content, timeout.Token)
                    .WaitAsync(timeout.Token)
                    .ConfigureAwait(false);
                if (body is null)
                {
                    return Unavailable("document is larger than 1 MiB");
                }

                var etag = response.Headers.ETag?.ToString();
                return new ManagedConfigFetchResult(ManagedConfigFetchStatus.Ok, body, etag, string.Empty);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Unavailable("timed out");
        }
        catch (HttpRequestException ex)
        {
            return Unavailable($"network error ({ex.HttpRequestError})");
        }
        catch (IOException)
        {
            return Unavailable("network error while reading");
        }
    }

    private static async Task<byte[]?> ReadCappedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static ManagedConfigFetchResult Unavailable(string reason) =>
        new(ManagedConfigFetchStatus.Unavailable, null, null, reason);
}

/// <summary>
/// Reads the envelope from a local path or UNC share. The validator is the file's size and
/// last-write time, so an unchanged file is not read again (REFRESH-2).
/// </summary>
internal sealed class FileManagedConfigSource : IManagedConfigSource
{
    private readonly string _path;

    internal FileManagedConfigSource(string path)
    {
        _path = path;
    }

    public async Task<ManagedConfigFetchResult> FetchAsync(string? previousValidator, CancellationToken cancellationToken)
    {
        try
        {
            var info = new FileInfo(_path);
            if (!info.Exists)
            {
                return Unavailable("file not found");
            }

            if (info.Length > HttpsManagedConfigSource.MaxBytes)
            {
                return Unavailable("document is larger than 1 MiB");
            }

            var validator = $"{info.Length}:{info.LastWriteTimeUtc.Ticks}";
            if (validator == previousValidator)
            {
                return new ManagedConfigFetchResult(ManagedConfigFetchStatus.NotModified, null, validator, string.Empty);
            }

            var content = await File.ReadAllBytesAsync(_path, cancellationToken).ConfigureAwait(false);
            if (content.Length > HttpsManagedConfigSource.MaxBytes)
            {
                return Unavailable("document is larger than 1 MiB");
            }

            return new ManagedConfigFetchResult(ManagedConfigFetchStatus.Ok, content, validator, string.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return Unavailable($"file could not be read ({ex.GetType().Name})");
        }
    }

    private static ManagedConfigFetchResult Unavailable(string reason) =>
        new(ManagedConfigFetchStatus.Unavailable, null, null, reason);
}
