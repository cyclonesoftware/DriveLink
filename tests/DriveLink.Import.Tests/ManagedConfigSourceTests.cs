using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using DriveLink.Services;
using Xunit;

namespace DriveLink.Import.Tests;

// Acceptance tests for NET-1, NET-2 and REFRESH-2 in
// docs/specs/signed-managed-configuration.md, against HttpsManagedConfigSource (with a
// local fake HttpMessageHandler, no external network) and FileManagedConfigSource
// (temporary files only).
public sealed class ManagedConfigSourceTests : IDisposable
{
    private static readonly Uri Start = new("https://config.example.test/drivelink/config.json");
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(500);

    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    private static byte[] Body(string text = "{\"synthetic\":true}") => Encoding.UTF8.GetBytes(text);

    private static HttpResponseMessage Ok(byte[] body, string? etag = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        if (etag is not null)
        {
            response.Headers.ETag = EntityTagHeaderValue.Parse(etag);
        }

        return response;
    }

    private static HttpResponseMessage Redirect(int status, string location)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    private static async Task<ManagedConfigFetchResult> Fetch(
        FakeHandler handler, string? validator = null, TimeSpan? timeout = null, Uri? uri = null)
    {
        using var log = new LogCapture();
        var source = new HttpsManagedConfigSource(uri ?? Start, handler, timeout ?? TimeSpan.FromSeconds(10));
        var result = await source.FetchAsync(validator, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.NotNull(result.Reason);
        log.AssertNoDocumentContent();
        return result;
    }

    // ---------------------------------------------------------------------
    // REFRESH-2: conditional requests over HTTPS.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task FirstFetchSendsNoIfNoneMatch()
    {
        var handler = new FakeHandler((_, _) => Ok(Body(), "\"v1\""));

        var result = await Fetch(handler, validator: null);

        Assert.Equal(ManagedConfigFetchStatus.Ok, result.Status);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(Start, request.Uri);
        Assert.False(request.HasHeader("If-None-Match"));
    }

    [Fact]
    public async Task ValidatorIsSentAsIfNoneMatch()
    {
        var handler = new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NotModified));

        var result = await Fetch(handler, validator: "\"v1\"");

        var request = Assert.Single(handler.Requests);
        Assert.Equal("\"v1\"", request.Header("If-None-Match"));
        Assert.Equal(ManagedConfigFetchStatus.NotModified, result.Status);
    }

    [Theory]
    [InlineData("\"v2\"")]
    [InlineData("W/\"v2-weak\"")]
    public async Task OkReturnsBodyAndETagAsSent(string etag)
    {
        var body = Body();
        var handler = new FakeHandler((_, _) => Ok(body, etag));

        var result = await Fetch(handler);

        Assert.Equal(ManagedConfigFetchStatus.Ok, result.Status);
        Assert.Equal(body, result.Content);
        Assert.Equal(etag, result.Validator);
    }

    [Fact]
    public async Task OkWithoutETagHasNoValidator()
    {
        var handler = new FakeHandler((_, _) => Ok(Body()));

        var result = await Fetch(handler);

        Assert.Equal(ManagedConfigFetchStatus.Ok, result.Status);
        Assert.Null(result.Validator);
    }

    // ---------------------------------------------------------------------
    // NET-1: redirects only to https, at most 3.
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task RedirectToHttpsIsFollowed(int status)
    {
        const string target = "https://mirror.example.test/drivelink/config.json";
        var body = Body();
        var handler = new FakeHandler((request, _) =>
            request.RequestUri == Start ? Redirect(status, target) : Ok(body));

        var result = await Fetch(handler);

        Assert.Equal(ManagedConfigFetchStatus.Ok, result.Status);
        Assert.Equal(body, result.Content);
        Assert.Equal(new[] { Start, new Uri(target) }, handler.Requests.Select(r => r.Uri).ToArray());
    }

    [Fact]
    public async Task RelativeRedirectResolvesAgainstCurrentUri()
    {
        var handler = new FakeHandler((request, _) =>
            request.RequestUri == Start ? Redirect(302, "/moved/config.json") : Ok(Body()));

        var result = await Fetch(handler);

        Assert.Equal(ManagedConfigFetchStatus.Ok, result.Status);
        Assert.Equal(new Uri("https://config.example.test/moved/config.json"), handler.Requests[^1].Uri);
    }

    [Theory]
    [InlineData("http://config.example.test/drivelink/config.json")]
    [InlineData("http://attacker.example.test/config.json")]
    [InlineData("file:///C:/Synthetic/config.json")]
    [InlineData("ftp://config.example.test/config.json")]
    public async Task RedirectToNonHttpsIsRefused(string target)
    {
        var handler = new FakeHandler((request, _) =>
            request.RequestUri == Start ? Redirect(302, target) : Ok(Body()));

        var result = await Fetch(handler);

        Assert.Equal(ManagedConfigFetchStatus.Unavailable, result.Status);
        Assert.Null(result.Content);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RedirectWithoutLocationIsUnavailable()
    {
        var handler = new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Found));

        var result = await Fetch(handler);

        Assert.Equal(ManagedConfigFetchStatus.Unavailable, result.Status);
    }

    [Fact]
    public async Task ThreeRedirectsAreFollowed()
    {
        var handler = new FakeHandler((request, index) =>
            index < 3 ? Redirect(302, $"https://hop{index + 1}.example.test/config.json") : Ok(Body()));

        var result = await Fetch(handler);

        Assert.Equal(ManagedConfigFetchStatus.Ok, result.Status);
        Assert.Equal(4, handler.Requests.Count);
    }

    [Fact]
    public async Task FourRedirectsAreRefused()
    {
        var handler = new FakeHandler((request, index) =>
            index < 4 ? Redirect(302, $"https://hop{index + 1}.example.test/config.json") : Ok(Body()));

        var result = await Fetch(handler);

        Assert.Equal(ManagedConfigFetchStatus.Unavailable, result.Status);
        Assert.Null(result.Content);
        Assert.True(handler.Requests.Count <= 4, $"Followed {handler.Requests.Count - 1} redirects.");
    }

    // ---------------------------------------------------------------------
    // NET-1: size limit, timeout and errors.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task BodyOfExactlyMaxBytesIsAccepted()
    {
        var body = new byte[HttpsManagedConfigSource.MaxBytes];
        Array.Fill(body, (byte)'a');
        var handler = new FakeHandler((_, _) => Ok(body));

        var result = await Fetch(handler);

        Assert.Equal(1024 * 1024, HttpsManagedConfigSource.MaxBytes);
        Assert.Equal(ManagedConfigFetchStatus.Ok, result.Status);
        Assert.Equal(body.Length, result.Content!.Length);
    }

    [Fact]
    public async Task BodyOverMaxBytesIsUnavailable()
    {
        var body = new byte[HttpsManagedConfigSource.MaxBytes + 1];
        Array.Fill(body, (byte)'a');
        var handler = new FakeHandler((_, _) => Ok(body));

        var result = await Fetch(handler);

        Assert.Equal(ManagedConfigFetchStatus.Unavailable, result.Status);
        Assert.Null(result.Content);
    }

    [Fact(Timeout = 60000)]
    public async Task StreamedBodyWithoutLengthStopsReadingAfterLimit()
    {
        var stream = new EndlessStream(limit: 64 * 1024 * 1024);
        var handler = new FakeHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) });

        var result = await Fetch(handler);

        Assert.Equal(ManagedConfigFetchStatus.Unavailable, result.Status);
        Assert.True(
            stream.BytesRead <= 2 * HttpsManagedConfigSource.MaxBytes,
            $"The source read {stream.BytesRead} bytes; it should stop after {HttpsManagedConfigSource.MaxBytes}.");
    }

    [Fact(Timeout = 60000)]
    public async Task SlowServerTimesOutAsUnavailable()
    {
        var handler = new FakeHandler(async (_, _, cancellationToken) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            return Ok(Body());
        });
        var stopwatch = Stopwatch.StartNew();

        var result = await Fetch(handler, timeout: ShortTimeout);

        stopwatch.Stop();
        Assert.Equal(ManagedConfigFetchStatus.Unavailable, result.Status);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"Timeout took {stopwatch.Elapsed}.");
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(204)]
    public async Task NonSuccessStatusIsUnavailableAndReasonOmitsBody(int status)
    {
        var handler = new FakeHandler((_, _) => new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent($"server error page {TestDocs.Marker}"),
        });

        var result = await Fetch(handler);

        Assert.Equal(ManagedConfigFetchStatus.Unavailable, result.Status);
        Assert.Null(result.Content);
        Assert.DoesNotContain(TestDocs.Marker, result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OversizedBodyReasonOmitsBody()
    {
        var text = TestDocs.Marker + new string('x', HttpsManagedConfigSource.MaxBytes);
        var handler = new FakeHandler((_, _) => Ok(Encoding.UTF8.GetBytes(text)));

        var result = await Fetch(handler);

        Assert.Equal(ManagedConfigFetchStatus.Unavailable, result.Status);
        Assert.DoesNotContain(TestDocs.Marker, result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NetworkErrorIsUnavailable()
    {
        var handler = new FakeHandler((_, _) => throw new HttpRequestException("synthetic network failure"));

        var result = await Fetch(handler);

        Assert.Equal(ManagedConfigFetchStatus.Unavailable, result.Status);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
    }

    // ---------------------------------------------------------------------
    // NET-2: no credentials, cookies or user identifiers.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task NoCredentialsCookiesOrUserIdentifiersAreSentOnAnyRequest()
    {
        var handler = new FakeHandler((request, index) =>
        {
            if (index == 0)
            {
                var response = Redirect(302, "https://mirror.example.test/config.json");
                response.Headers.Add("Set-Cookie", "session=synthetic-cookie; Secure");
                response.Headers.WwwAuthenticate.ParseAdd("Basic realm=\"synthetic\"");
                return response;
            }

            return Ok(Body(), "\"v1\"");
        });

        var result = await Fetch(handler, validator: "\"v0\"");

        Assert.Equal(ManagedConfigFetchStatus.Ok, result.Status);
        Assert.Equal(2, handler.Requests.Count);
        var identifiers = new[] { Environment.UserName, Environment.MachineName, Environment.UserDomainName }
            .Where(value => !string.IsNullOrEmpty(value) && value.Length >= 3)
            .ToArray();
        foreach (var request in handler.Requests)
        {
            Assert.False(request.HasHeader("Authorization"), "Authorization header sent.");
            Assert.False(request.HasHeader("Proxy-Authorization"), "Proxy-Authorization header sent.");
            Assert.False(request.HasHeader("Cookie"), "Cookie header sent.");
            Assert.Equal(string.Empty, request.Uri.UserInfo);
            foreach (var (name, value) in request.Headers)
            {
                foreach (var identifier in identifiers)
                {
                    Assert.False(
                        value.Contains(identifier, StringComparison.OrdinalIgnoreCase),
                        $"Header {name} contains a user or machine identifier.");
                }
            }
        }
    }

    // ---------------------------------------------------------------------
    // REFRESH-2: file:// sources re-read only when size or last-write time changes.
    // ---------------------------------------------------------------------

    private static string Validator(string path)
    {
        var info = new FileInfo(path);
        return $"{info.Length}:{info.LastWriteTimeUtc.Ticks}";
    }

    private static async Task<ManagedConfigFetchResult> FetchFile(string path, string? validator)
    {
        using var log = new LogCapture();
        var result = await new FileManagedConfigSource(path)
            .FetchAsync(validator, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.NotNull(result.Reason);
        log.AssertNoDocumentContent();
        return result;
    }

    [Fact]
    public async Task FileFetchReturnsContentAndLengthTicksValidator()
    {
        var path = _temp.File("system.json");
        var body = Body($"{{\"synthetic\":\"{TestDocs.Marker}\"}}");
        File.WriteAllBytes(path, body);

        var result = await FetchFile(path, null);

        Assert.Equal(ManagedConfigFetchStatus.Ok, result.Status);
        Assert.Equal(body, result.Content);
        Assert.Equal(Validator(path), result.Validator);
    }

    [Fact]
    public async Task UnchangedSizeAndTimeIsNotModifiedWithoutReading()
    {
        var path = _temp.File("system.json");
        File.WriteAllText(path, "{\"version\":\"AAAA\"}");
        var original = new FileInfo(path).LastWriteTimeUtc;
        var validator = (await FetchFile(path, null)).Validator;

        // Same length, different bytes, last-write time restored: the decision must come
        // from size and time alone, so the new bytes are not returned.
        File.WriteAllText(path, "{\"version\":\"BBBB\"}");
        File.SetLastWriteTimeUtc(path, original);

        var result = await FetchFile(path, validator);

        Assert.Equal(ManagedConfigFetchStatus.NotModified, result.Status);
        Assert.Null(result.Content);
    }

    [Fact]
    public async Task ChangedSizeIsReadAgain()
    {
        var path = _temp.File("system.json");
        File.WriteAllText(path, "{\"version\":1}");
        var original = new FileInfo(path).LastWriteTimeUtc;
        var validator = (await FetchFile(path, null)).Validator;
        var updated = Body("{\"version\":22222}");
        File.WriteAllBytes(path, updated);
        File.SetLastWriteTimeUtc(path, original);

        var result = await FetchFile(path, validator);

        Assert.Equal(ManagedConfigFetchStatus.Ok, result.Status);
        Assert.Equal(updated, result.Content);
        Assert.NotEqual(validator, result.Validator);
    }

    [Fact]
    public async Task ChangedLastWriteTimeIsReadAgain()
    {
        var path = _temp.File("system.json");
        File.WriteAllText(path, "{\"version\":\"AAAA\"}");
        var original = new FileInfo(path).LastWriteTimeUtc;
        var validator = (await FetchFile(path, null)).Validator;
        File.WriteAllText(path, "{\"version\":\"BBBB\"}");
        File.SetLastWriteTimeUtc(path, original.AddMinutes(1));

        var result = await FetchFile(path, validator);

        Assert.Equal(ManagedConfigFetchStatus.Ok, result.Status);
        Assert.Equal(Body("{\"version\":\"BBBB\"}"), result.Content);
        Assert.Equal(Validator(path), result.Validator);
    }

    [Fact]
    public async Task MissingFileIsUnavailable()
    {
        var result = await FetchFile(_temp.File("absent.json"), null);

        Assert.Equal(ManagedConfigFetchStatus.Unavailable, result.Status);
        Assert.Null(result.Content);
    }

    [Fact]
    public async Task FileOverMaxBytesIsUnavailable()
    {
        var path = _temp.File("large.json");
        File.WriteAllBytes(path, new byte[HttpsManagedConfigSource.MaxBytes + 1]);

        var result = await FetchFile(path, null);

        Assert.Equal(ManagedConfigFetchStatus.Unavailable, result.Status);
        Assert.Null(result.Content);
    }

    [Fact]
    public async Task FileOfExactlyMaxBytesIsRead()
    {
        var path = _temp.File("limit.json");
        File.WriteAllBytes(path, new byte[HttpsManagedConfigSource.MaxBytes]);

        var result = await FetchFile(path, null);

        Assert.Equal(ManagedConfigFetchStatus.Ok, result.Status);
        Assert.Equal(HttpsManagedConfigSource.MaxBytes, result.Content!.Length);
    }

    [Fact]
    public async Task UnreadableFileIsUnavailable()
    {
        var path = _temp.File("locked.json");
        File.WriteAllText(path, "{\"version\":1}");
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var result = await FetchFile(path, null);

            Assert.Equal(ManagedConfigFetchStatus.Unavailable, result.Status);
            Assert.Null(result.Content);
        }
    }

    // ---------------------------------------------------------------------
    // Test doubles
    // ---------------------------------------------------------------------

    private sealed record RecordedRequest(HttpMethod Method, Uri Uri, IReadOnlyList<(string Name, string Value)> Headers)
    {
        internal bool HasHeader(string name) =>
            Headers.Any(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase));

        internal string? Header(string name)
        {
            var values = Headers
                .Where(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase))
                .Select(h => h.Value)
                .ToArray();
            return values.Length == 0 ? null : string.Join(", ", values);
        }
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> _respond;
        private readonly ConcurrentQueue<RecordedRequest> _requests = new();
        private int _count;

        internal FakeHandler(Func<HttpRequestMessage, int, HttpResponseMessage> respond)
            : this((request, index, _) => Task.FromResult(respond(request, index)))
        {
        }

        internal FakeHandler(Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> respond)
        {
            _respond = respond;
        }

        internal IReadOnlyList<RecordedRequest> Requests => _requests.ToArray();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers
                .SelectMany(h => h.Value.Select(v => (h.Key, v)))
                .Concat(request.Content is null
                    ? []
                    : request.Content.Headers.SelectMany(h => h.Value.Select(v => (h.Key, v))))
                .ToList();
            _requests.Enqueue(new RecordedRequest(request.Method, request.RequestUri!, headers));
            var index = Interlocked.Increment(ref _count) - 1;
            return _respond(request, index, cancellationToken);
        }
    }

    // Non-seekable stream with no known length, counting how much the reader consumed.
    private sealed class EndlessStream(long limit) : Stream
    {
        private long _read;

        internal long BytesRead => Interlocked.Read(ref _read);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var remaining = limit - BytesRead;
            if (remaining <= 0)
            {
                return 0;
            }

            var n = (int)Math.Min(count, remaining);
            Array.Fill(buffer, (byte)'a', offset, n);
            Interlocked.Add(ref _read, n);
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
