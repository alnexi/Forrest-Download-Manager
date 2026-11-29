using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Forrest.Tests.Infrastructure;

public sealed class TestHttpRoute
{
    public required byte[] Payload { get; set; }
    public bool SupportsRanges { get; init; } = true;
    public bool ChunkedUnknownLength { get; init; }
    public bool RejectHeadWith405 { get; init; }
    public string ETag { get; set; } = "\"forrest-test-etag-v1\"";
    public string? LastModified { get; set; } = "Wed, 21 Oct 2026 07:28:00 GMT";
    public string? ContentDisposition { get; init; }
    public string ContentType { get; init; } = "application/octet-stream";
    public string? RequiredBasicAuth { get; init; }

    public int FailFirstNRequestsWith503 { get; set; }
    public bool IsExpired { get; set; }
    public long? ExpireAfterTotalBytesServed { get; set; }

    /// <summary>
    /// Optional delay in ms per 32 KB chunk when serving a Range starting at 0 (for deterministic work-stealing tests).
    /// </summary>
    public int SlowZeroStartChunkDelayMs { get; set; }

    /// <summary>
    /// Optional delay in ms per 32 KB chunk for all requests (useful for pause/speed tests).
    /// </summary>
    public int GlobalChunkDelayMs { get; set; }

    internal int RequestCount;
    internal long TotalBytesServed;
    internal long RangeBytesServed;
}

/// <summary>
/// Deterministic in-process HTTP/1.1 loopback test server on 127.0.0.1:0.
/// </summary>
public sealed class TestHttpServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<string, TestHttpRoute> _routes = new(StringComparer.Ordinal);
    private readonly Task _acceptLoopTask;
    private bool _disposed;

    public TestHttpServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        BaseUrl = $"http://127.0.0.1:{port}";
        _acceptLoopTask = Task.Run(AcceptLoopAsync);
    }

    public string BaseUrl { get; }

    public string MapRoute(string path, TestHttpRoute route)
    {
        string normalized = path.StartsWith('/') ? path : "/" + path;
        _routes[normalized] = route;
        return BaseUrl + normalized;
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
            catch (SocketException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            _ = Task.Run(() => HandleClientAsync(client), _cts.Token);
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            client.NoDelay = true;
            await using NetworkStream stream = client.GetStream();

            while (!_cts.IsCancellationRequested)
            {
                string? requestHeaderBlock = await ReadHeaderBlockAsync(stream, _cts.Token).ConfigureAwait(false);
                if (requestHeaderBlock is null)
                {
                    break;
                }

                string[] lines = requestHeaderBlock.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0)
                {
                    break;
                }

                string[] requestLine = lines[0].Split(' ', 3);
                if (requestLine.Length < 2)
                {
                    break;
                }

                string method = requestLine[0].ToUpperInvariant();
                string rawTarget = requestLine[1];
                string path = rawTarget.Split('?')[0];

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 1; i < lines.Length; i++)
                {
                    int colon = lines[i].IndexOf(':');
                    if (colon > 0)
                    {
                        headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
                    }
                }

                bool closeConnection = headers.TryGetValue("Connection", out string? connVal) &&
                    connVal.Contains("close", StringComparison.OrdinalIgnoreCase);

                if (!_routes.TryGetValue(path, out TestHttpRoute? route))
                {
                    await WriteSimpleResponseAsync(stream, 404, "Not Found", close: true, _cts.Token).ConfigureAwait(false);
                    break;
                }

                int reqNum = Interlocked.Increment(ref route.RequestCount);

                if (!string.IsNullOrEmpty(route.RequiredBasicAuth))
                {
                    string expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(route.RequiredBasicAuth));
                    if (!headers.TryGetValue("Authorization", out string? actualAuth) ||
                        !string.Equals(actualAuth, expected, StringComparison.Ordinal))
                    {
                        string unauth =
                            "HTTP/1.1 401 Unauthorized\r\n" +
                            "WWW-Authenticate: Basic realm=\"ForrestTest\"\r\n" +
                            "Content-Length: 0\r\n" +
                            "Connection: close\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(unauth), _cts.Token).ConfigureAwait(false);
                        await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
                        break;
                    }
                }

                if (route.IsExpired ||
                    (route.ExpireAfterTotalBytesServed.HasValue &&
                     Interlocked.Read(ref route.TotalBytesServed) >= route.ExpireAfterTotalBytesServed.Value))
                {
                    await WriteSimpleResponseAsync(stream, 403, "Forbidden", close: true, _cts.Token).ConfigureAwait(false);
                    break;
                }

                if (reqNum <= route.FailFirstNRequestsWith503)
                {
                    await WriteSimpleResponseAsync(stream, 503, "Service Unavailable", close: true, _cts.Token).ConfigureAwait(false);
                    break;
                }

                if (method == "HEAD" && route.RejectHeadWith405)
                {
                    await WriteSimpleResponseAsync(stream, 405, "Method Not Allowed", close: closeConnection, _cts.Token).ConfigureAwait(false);
                    if (closeConnection) break;
                    continue;
                }

                if (route.ChunkedUnknownLength)
                {
                    await HandleChunkedResponseAsync(stream, method, route, close: true, _cts.Token).ConfigureAwait(false);
                    break;
                }

                await HandleStandardOrRangeResponseAsync(stream, method, headers, route, closeConnection, _cts.Token)
                    .ConfigureAwait(false);

                if (closeConnection)
                {
                    break;
                }
            }
        }
    }

    private static async Task HandleStandardOrRangeResponseAsync(
        NetworkStream stream,
        string method,
        Dictionary<string, string> headers,
        TestHttpRoute route,
        bool close,
        CancellationToken ct)
    {
        byte[] payload = route.Payload;
        long total = payload.Length;
        bool isRange = false;
        long start = 0;
        long end = total - 1;

        if (route.SupportsRanges &&
            headers.TryGetValue("Range", out string? rangeHeader) &&
            TryParseRange(rangeHeader, total, out long parsedStart, out long parsedEnd))
        {
            isRange = true;
            start = parsedStart;
            end = parsedEnd;
        }

        long length = end >= start ? end - start + 1 : 0;
        int statusCode = isRange ? 206 : 200;
        string statusText = isRange ? "Partial Content" : "OK";

        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {statusCode} {statusText}\r\n");
        sb.Append($"Content-Type: {route.ContentType}\r\n");
        sb.Append($"Content-Length: {length}\r\n");
        if (route.SupportsRanges)
        {
            sb.Append("Accept-Ranges: bytes\r\n");
        }
        if (isRange)
        {
            sb.Append($"Content-Range: bytes {start}-{end}/{total}\r\n");
        }
        if (!string.IsNullOrEmpty(route.ETag))
        {
            sb.Append($"ETag: {route.ETag}\r\n");
        }
        if (!string.IsNullOrEmpty(route.LastModified))
        {
            sb.Append($"Last-Modified: {route.LastModified}\r\n");
        }
        if (!string.IsNullOrEmpty(route.ContentDisposition))
        {
            sb.Append($"Content-Disposition: {route.ContentDisposition}\r\n");
        }
        sb.Append(close ? "Connection: close\r\n" : "Connection: keep-alive\r\n");
        sb.Append("\r\n");

        byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);

        if (method != "HEAD" && length > 0)
        {
            const int chunkSize = 32768;
            long pos = start;
            long remaining = length;

            while (remaining > 0)
            {
                if (route.ExpireAfterTotalBytesServed.HasValue &&
                    Interlocked.Read(ref route.TotalBytesServed) >= route.ExpireAfterTotalBytesServed.Value)
                {
                    route.IsExpired = true;
                    // Abruptly close socket to simulate mid-transfer expiration
                    stream.Close();
                    return;
                }

                int toSend = (int)Math.Min(chunkSize, remaining);

                if (route.SlowZeroStartChunkDelayMs > 0 && start == 0)
                {
                    await Task.Delay(route.SlowZeroStartChunkDelayMs, ct).ConfigureAwait(false);
                }
                else if (route.GlobalChunkDelayMs > 0)
                {
                    await Task.Delay(route.GlobalChunkDelayMs, ct).ConfigureAwait(false);
                }

                await stream.WriteAsync(payload.AsMemory((int)pos, toSend), ct).ConfigureAwait(false);
                pos += toSend;
                remaining -= toSend;

                Interlocked.Add(ref route.TotalBytesServed, toSend);
                if (isRange)
                {
                    Interlocked.Add(ref route.RangeBytesServed, toSend);
                }
            }
        }

        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task HandleChunkedResponseAsync(
        NetworkStream stream,
        string method,
        TestHttpRoute route,
        bool close,
        CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 200 OK\r\n");
        sb.Append($"Content-Type: {route.ContentType}\r\n");
        sb.Append("Transfer-Encoding: chunked\r\n");
        if (!string.IsNullOrEmpty(route.ContentDisposition))
        {
            sb.Append($"Content-Disposition: {route.ContentDisposition}\r\n");
        }
        sb.Append(close ? "Connection: close\r\n" : "Connection: keep-alive\r\n");
        sb.Append("\r\n");

        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct).ConfigureAwait(false);

        if (method != "HEAD")
        {
            byte[] payload = route.Payload;
            const int chunkSize = 32768;
            int offset = 0;

            while (offset < payload.Length)
            {
                int toSend = Math.Min(chunkSize, payload.Length - offset);
                byte[] sizeLine = Encoding.ASCII.GetBytes($"{toSend.ToString("X", CultureInfo.InvariantCulture)}\r\n");
                await stream.WriteAsync(sizeLine, ct).ConfigureAwait(false);
                await stream.WriteAsync(payload.AsMemory(offset, toSend), ct).ConfigureAwait(false);
                await stream.WriteAsync("\r\n"u8.ToArray(), ct).ConfigureAwait(false);
                offset += toSend;
                Interlocked.Add(ref route.TotalBytesServed, toSend);
            }

            await stream.WriteAsync("0\r\n\r\n"u8.ToArray(), ct).ConfigureAwait(false);
        }

        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task WriteSimpleResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        bool close,
        CancellationToken ct)
    {
        string response =
            $"HTTP/1.1 {statusCode} {reason}\r\n" +
            "Content-Length: 0\r\n" +
            (close ? "Connection: close\r\n" : "Connection: keep-alive\r\n") +
            "\r\n";

        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<string?> ReadHeaderBlockAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[1];
        var bytes = new List<byte>(512);

        while (true)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            }
            catch
            {
                return null;
            }

            if (read == 0)
            {
                return null;
            }

            bytes.Add(buffer[0]);
            int n = bytes.Count;
            if (n >= 4 &&
                bytes[n - 4] == '\r' &&
                bytes[n - 3] == '\n' &&
                bytes[n - 2] == '\r' &&
                bytes[n - 1] == '\n')
            {
                return Encoding.ASCII.GetString(bytes.ToArray());
            }

            if (n > 32768)
            {
                return null;
            }
        }
    }

    private static bool TryParseRange(string header, long totalLength, out long start, out long end)
    {
        start = 0;
        end = totalLength - 1;

        if (!header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string spec = header[6..].Trim();
        int dash = spec.IndexOf('-');
        if (dash < 0)
        {
            return false;
        }

        string startPart = spec[..dash].Trim();
        string endPart = spec[(dash + 1)..].Trim();

        if (!long.TryParse(startPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out start) || start < 0)
        {
            return false;
        }

        if (string.IsNullOrEmpty(endPart))
        {
            end = totalLength - 1;
            return start <= end;
        }

        if (!long.TryParse(endPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out end))
        {
            return false;
        }

        end = Math.Min(end, totalLength - 1);
        return start <= end;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();
        _listener.Stop();
        try
        {
            await _acceptLoopTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            // Ignore shutdown exceptions
        }
        _cts.Dispose();
    }
}
