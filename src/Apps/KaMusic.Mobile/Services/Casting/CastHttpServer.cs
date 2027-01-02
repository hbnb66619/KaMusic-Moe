using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;

namespace KaMusic.Mobile.Services.Casting;

internal sealed record CastMediaSource(string Token, bool IsLocalFile, string Source, string ContentType, string Extension);

/// <summary>
/// 手机端临时 HTTP 媒体服务器：电视通过局域网从这里拉取当前歌曲（支持 Range 分段），
/// 本机再从酷狗 CDN 或本地文件转发，避免电视直接访问外网地址失效或缺少请求头。
/// </summary>
internal sealed class CastHttpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Any, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly HttpClient _http = CreateHttpClient();
    private Task? _acceptTask;
    private volatile CastMediaSource? _media;
    private volatile string? _coverToken;
    private volatile string? _coverUrl;
    private byte[]? _coverBytes;
    private string? _cachedCoverFor;

    public int Port { get; private set; }
    public string BaseUrl { get; private set; } = string.Empty;


    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            MaxResponseDrainSize = 0,
            ResponseDrainTimeout = TimeSpan.Zero
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 KaMusic/1.0");
        return client;
    }

    public void Start(string localIpAddress)
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        BaseUrl = $"http://{localIpAddress}:{Port}";
        _acceptTask = Task.Run(AcceptLoopAsync);
    }

    public void SetMedia(CastMediaSource media) => _media = media;

    public void SetCover(string token, string? url)
    {
        _coverToken = string.IsNullOrWhiteSpace(url) ? null : token;
        _coverUrl = url;
        _coverBytes = null;
        _cachedCoverFor = null;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (_cts.IsCancellationRequested)
                    break;
                continue;
            }
            _ = Task.Run(() => HandleClientAsync(client), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                using var stream = client.GetStream();
                var header = await ReadHeadersAsync(stream, _cts.Token).ConfigureAwait(false);
                if (header is null)
                    return;
                var lines = header.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0)
                    return;
                var requestLine = lines[0].Split(' ');
                if (requestLine.Length < 2)
                    return;
                var method = requestLine[0].ToUpperInvariant();
                var target = requestLine[1];
                var path = target.Split('?', 2)[0];
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in lines.Skip(1))
                {
                    var colon = line.IndexOf(':');
                    if (colon > 0)
                        headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                }
                headers.TryGetValue("Range", out var rangeHeader);
                var isHead = method == "HEAD";

                if (TryMatchToken(path, "/stream/", out var streamToken))
                {
                    var media = _media;
                    if (media is null || !string.Equals(media.Token, streamToken, StringComparison.Ordinal))
                    {
                        await WriteStatusAsync(stream, 404, "Not Found", isHead).ConfigureAwait(false);
                        return;
                    }
                    if (media.IsLocalFile)
                        await ServeLocalFileAsync(stream, media, rangeHeader, isHead, _cts.Token).ConfigureAwait(false);
                    else
                        await ServeRemoteAsync(stream, media, rangeHeader, isHead, _cts.Token).ConfigureAwait(false);
                    return;
                }

                if (TryMatchToken(path, "/cover/", out var coverToken))
                {
                    var bytes = await GetCoverBytesAsync(coverToken).ConfigureAwait(false);
                    if (bytes is null)
                    {
                        await WriteStatusAsync(stream, 404, "Not Found", isHead).ConfigureAwait(false);
                        return;
                    }
                    await WriteResponseHeadersAsync(stream, 200, "OK", "image/jpeg", bytes.Length, null, null, null)
                        .ConfigureAwait(false);
                    if (!isHead)
                        await stream.WriteAsync(bytes, _cts.Token).ConfigureAwait(false);
                    return;
                }

                await WriteStatusAsync(stream, 404, "Not Found", isHead).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 电视提前断开或网络抖动时忽略单个连接错误。
            }
        }
    }

    private async Task<byte[]?> GetCoverBytesAsync(string token)
    {
        if (_coverBytes is not null && string.Equals(_cachedCoverFor, token, StringComparison.Ordinal))
            return _coverBytes;
        var url = _coverUrl;
        if (string.IsNullOrWhiteSpace(url) || !string.Equals(_coverToken, token, StringComparison.Ordinal))
            return null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;
            var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
            if (bytes.Length == 0 || bytes.Length > 6 * 1024 * 1024)
                return null;
            _coverBytes = bytes;
            _cachedCoverFor = token;
            return bytes;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task ServeLocalFileAsync(
        NetworkStream client, CastMediaSource media, string? rangeHeader, bool isHead, CancellationToken token)
    {
        if (!File.Exists(media.Source))
        {
            await WriteStatusAsync(client, 404, "Not Found", isHead).ConfigureAwait(false);
            return;
        }
        var info = new FileInfo(media.Source);
        var total = info.Length;
        var (start, end, partial) = ResolveRange(rangeHeader, total);
        if (total <= 0 || start < 0 || start >= total)
        {
            await WriteStatusAsync(client, 416, "Range Not Satisfiable", isHead, $"bytes */{total}").ConfigureAwait(false);
            return;
        }
        var length = end - start + 1;
        await WriteResponseHeadersAsync(client, partial ? 206 : 200, partial ? "Partial Content" : "OK",
            media.ContentType, length, partial ? start : null, partial ? end : null, partial ? total : null).ConfigureAwait(false);
        if (isHead)
            return;
        await using var file = new FileStream(media.Source, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, true);
        file.Seek(start, SeekOrigin.Begin);
        await CopyLimitedAsync(file, client, length, token).ConfigureAwait(false);
    }

    private async Task ServeRemoteAsync(
        NetworkStream client, CastMediaSource media, string? rangeHeader, bool isHead, CancellationToken token)
    {
        var requestedRange = TryParseRangeStart(rangeHeader, out var requestedStart, out var requestedEnd);
        using var request = new HttpRequestMessage(HttpMethod.Get, media.Source);
        if (requestedRange)
            request.Headers.Range = new RangeHeaderValue(requestedStart, requestedEnd);

        using var upstream = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (!upstream.IsSuccessStatusCode)
        {
            await WriteStatusAsync(client, 502, "Bad Gateway", isHead).ConfigureAwait(false);
            return;
        }

        await using var body = await upstream.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var upstreamLength = upstream.Content.Headers.ContentLength;

        if (upstream.StatusCode == HttpStatusCode.PartialContent)
        {
            var contentRange = upstream.Content.Headers.ContentRange;
            var total = contentRange?.Length ?? (contentRange?.From is not null && upstreamLength is not null
                ? contentRange.From.Value + upstreamLength.Value
                : null);
            var start = contentRange?.From ?? requestedStart;
            var end = contentRange?.To ?? (upstreamLength is not null && contentRange?.From is not null
                ? contentRange.From.Value + upstreamLength.Value - 1
                : null);
            var length = upstreamLength ?? (end is not null ? end.Value - start + 1 : null);
            await WriteResponseHeadersAsync(client, 206, "Partial Content", media.ContentType, length,
                start, end, total).ConfigureAwait(false);
            if (isHead)
                return;
            await CopyLimitedAsync(body, client, length, token).ConfigureAwait(false);
            return;
        }

        if (upstream.StatusCode == HttpStatusCode.OK)
        {
            var total = upstreamLength;
            if (requestedRange && requestedStart > 0)
            {
                await SkipBytesAsync(body, requestedStart, token).ConfigureAwait(false);
                var end = requestedEnd ?? (total is not null ? total.Value - 1 : null);
                long? length = end is not null ? end.Value - requestedStart + 1 : (total is not null ? total.Value - requestedStart : null);
                await WriteResponseHeadersAsync(client, 206, "Partial Content", media.ContentType, length,
                    requestedStart, end, total).ConfigureAwait(false);
                if (isHead)
                    return;
                await CopyLimitedAsync(body, client, length, token).ConfigureAwait(false);
                return;
            }
            await WriteResponseHeadersAsync(client, 200, "OK", media.ContentType, total, null, null, null).ConfigureAwait(false);
            if (isHead)
                return;
            await CopyLimitedAsync(body, client, total, token).ConfigureAwait(false);
            return;
        }

        await WriteStatusAsync(client, 502, "Bad Gateway", isHead).ConfigureAwait(false);
    }

    private static async Task SkipBytesAsync(Stream stream, long count, CancellationToken token)
    {
        var buffer = new byte[64 * 1024];
        while (count > 0)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), token).ConfigureAwait(false);
            if (read <= 0)
                return;
            count -= read;
        }
    }

    private static async Task CopyLimitedAsync(Stream source, Stream destination, long? count, CancellationToken token)
    {
        var buffer = new byte[64 * 1024];
        var remaining = count ?? long.MaxValue;
        while (remaining > 0)
        {
            var toRead = (int)Math.Min(buffer.Length, remaining);
            var read = await source.ReadAsync(buffer.AsMemory(0, toRead), token).ConfigureAwait(false);
            if (read <= 0)
                break;
            await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            remaining -= read;
        }
    }

    internal static (long Start, long End, bool Partial) ResolveRange(string? rangeHeader, long total)
    {
        if (!TryParseRangeStart(rangeHeader, out var start, out var end))
            return (0, total - 1, false);
        if (start < 0)
            start = 0;
        var resolvedEnd = Math.Min(end ?? total - 1, total - 1);
        return (start, resolvedEnd, true);
    }

    private static bool TryParseRangeStart(string? rangeHeader, out long start, out long? end)
    {
        start = 0;
        end = null;
        if (string.IsNullOrWhiteSpace(rangeHeader))
            return false;
        var value = rangeHeader.Trim();
        if (!value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            return false;
        var spec = value["bytes=".Length..].Split(',', 2)[0].Trim();
        var dash = spec.IndexOf('-');
        if (dash <= 0)
            return false;
        if (!long.TryParse(spec[..dash], out start) || start < 0)
            return false;
        var endText = spec[(dash + 1)..].Trim();
        if (endText.Length > 0 && (!long.TryParse(endText, out var parsedEnd) || parsedEnd < start))
            return false;
        if (endText.Length > 0)
            end = long.Parse(endText);
        return true;
    }

    private static bool TryMatchToken(string path, string prefix, out string token)
    {
        token = string.Empty;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        var rest = path[prefix.Length..];
        var dot = rest.IndexOf('.');
        token = dot >= 0 ? rest[..dot] : rest;
        return token.Length > 0;
    }

    private static async Task<string?> ReadHeadersAsync(NetworkStream stream, CancellationToken token)
    {
        var buffer = new byte[16 * 1024];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length, buffer.Length - length), token).ConfigureAwait(false);
            if (read <= 0)
                return null;
            length += read;
            if (length >= 4 && buffer[length - 4] == '\r' && buffer[length - 3] == '\n' &&
                buffer[length - 2] == '\r' && buffer[length - 1] == '\n')
                return Encoding.ASCII.GetString(buffer, 0, length);
        }
        return null;
    }

    private static Task WriteStatusAsync(NetworkStream stream, int status, string reason, bool isHead, string? extra = null)
    {
        var headers = $"HTTP/1.1 {status} {reason}\r\n";
        if (extra is not null)
            headers += $"Content-Range: {extra}\r\n";
        headers += "Content-Length: 0\r\nConnection: close\r\n\r\n";
        var bytes = Encoding.ASCII.GetBytes(headers);
        return stream.WriteAsync(bytes, 0, bytes.Length);
    }

    private static Task WriteResponseHeadersAsync(
        NetworkStream stream, int status, string reason, string contentType, long? contentLength,
        long? rangeStart, long? rangeEnd, long? total)
    {
        var builder = new StringBuilder();
        builder.Append($"HTTP/1.1 {status} {reason}\r\n");
        builder.Append($"Content-Type: {contentType}\r\n");
        builder.Append("Accept-Ranges: bytes\r\n");
        builder.Append("transferMode.dlna.org: Streaming\r\n");
        builder.Append("contentFeatures.dlna.org: DLNA.ORG_OP=01;DLNA.ORG_CI=0;DLNA.ORG_FLAGS=01700000000000000000000000000000\r\n");
        if (contentLength is not null)
            builder.Append($"Content-Length: {contentLength.Value}\r\n");
        if (rangeStart is not null && rangeEnd is not null && total is not null)
            builder.Append($"Content-Range: bytes {rangeStart.Value}-{rangeEnd.Value}/{total.Value}\r\n");
        builder.Append("Connection: close\r\n\r\n");
        var bytes = Encoding.ASCII.GetBytes(builder.ToString());
        return stream.WriteAsync(bytes, 0, bytes.Length);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            _cts.Cancel();
            _listener.Stop();
        }
        catch (Exception)
        {
        }
        if (_acceptTask is not null)
        {
            try
            {
                await _acceptTask.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
        _http.Dispose();
        _cts.Dispose();
    }
}
