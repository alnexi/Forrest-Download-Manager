using System.Net;
using Forrest.Core.Models;

namespace Forrest.Core.Services;

/// <summary>
/// Probes remote URLs via HEAD with automatic fallback to Range GET (bytes=0-0).
/// </summary>
public sealed class UrlProber
{
    private readonly HttpClient _defaultClient;

    public UrlProber()
        : this(HttpClientFactory.CreateClient())
    {
    }

    internal UrlProber(HttpClient defaultClient)
    {
        _defaultClient = defaultClient;
    }

    public async Task<UrlProbeResult> ProbeAsync(
        string url,
        DownloadRequestOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);

        HttpClient client = _defaultClient;
        bool ownsClient = false;
        if (options?.Proxy is { Type: not ProxyType.System })
        {
            client = HttpClientFactory.CreateClient(options.Proxy);
            ownsClient = true;
        }

        try
        {
            using HttpRequestMessage headReq = HttpClientFactory.BuildRequest(HttpMethod.Head, url, options);
            using HttpResponseMessage headResp = await client
                .SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            bool shouldFallback = headResp.StatusCode is
                HttpStatusCode.MethodNotAllowed or
                HttpStatusCode.Forbidden or
                HttpStatusCode.NotImplemented or
                HttpStatusCode.BadRequest;

            if (!shouldFallback && headResp.IsSuccessStatusCode)
            {
                long? headLength = headResp.Content.Headers.ContentLength;
                bool hasAcceptRanges = headResp.Headers.AcceptRanges.Count > 0;

                if (headLength.HasValue && hasAcceptRanges)
                {
                    bool supportsResume = headResp.Headers.AcceptRanges
                        .Any(v => string.Equals(v, "bytes", StringComparison.OrdinalIgnoreCase));

                    return BuildResult(url, headResp, headLength, supportsResume, options?.PreferredFileName);
                }

                // HEAD omitted Content-Length or Accept-Ranges; verify with Range: bytes=0-0
                shouldFallback = true;
            }

            if (!shouldFallback && !headResp.IsSuccessStatusCode)
            {
                throw new DownloadHttpException(
                    headResp.StatusCode,
                    $"HTTP {(int)headResp.StatusCode} ({headResp.ReasonPhrase}) while probing URL.",
                    DownloadHttpException.IsTransientStatus(headResp.StatusCode));
            }

            using HttpRequestMessage rangeReq = HttpClientFactory.BuildRequest(HttpMethod.Get, url, options, rangeStart: 0, rangeEnd: 0);
            using HttpResponseMessage rangeResp = await client
                .SendAsync(rangeReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!rangeResp.IsSuccessStatusCode)
            {
                throw new DownloadHttpException(
                    rangeResp.StatusCode,
                    $"HTTP {(int)rangeResp.StatusCode} ({rangeResp.ReasonPhrase}) while probing URL.",
                    DownloadHttpException.IsTransientStatus(rangeResp.StatusCode));
            }

            if (rangeResp.StatusCode == HttpStatusCode.PartialContent)
            {
                long? totalBytes = rangeResp.Content.Headers.ContentRange?.Length
                    ?? rangeResp.Content.Headers.ContentLength;

                return BuildResult(url, rangeResp, totalBytes, supportsResume: true, options?.PreferredFileName);
            }

            // Server ignored Range and returned 200 OK
            long? fullLength = rangeResp.Content.Headers.ContentLength;
            return BuildResult(url, rangeResp, fullLength, supportsResume: false, options?.PreferredFileName);
        }
        finally
        {
            if (ownsClient)
            {
                client.Dispose();
            }
        }
    }

    private static UrlProbeResult BuildResult(
        string requestedUrl,
        HttpResponseMessage response,
        long? totalBytes,
        bool supportsResume,
        string? preferredFileName)
    {
        string finalUrl = response.RequestMessage?.RequestUri?.ToString() ?? requestedUrl;

        string? rawContentDisposition = null;
        if (response.Content.Headers.TryGetValues("Content-Disposition", out IEnumerable<string>? cdValues))
        {
            rawContentDisposition = string.Join("; ", cdValues);
        }

        string? contentType = response.Content.Headers.ContentType?.MediaType;
        string fileName = FileNameResolver.ResolveFileName(finalUrl, rawContentDisposition, contentType, preferredFileName);

        string? eTag = response.Headers.ETag?.ToString();
        if (string.IsNullOrWhiteSpace(eTag) && response.Headers.TryGetValues("ETag", out IEnumerable<string>? eTags))
        {
            eTag = eTags.FirstOrDefault();
        }

        string? lastModified = response.Content.Headers.LastModified?.ToString("R");
        if (string.IsNullOrWhiteSpace(lastModified) &&
            response.Content.Headers.TryGetValues("Last-Modified", out IEnumerable<string>? lmValues))
        {
            lastModified = lmValues.FirstOrDefault();
        }

        return new UrlProbeResult
        {
            RequestedUrl = requestedUrl,
            FinalUrl = finalUrl,
            FileName = fileName,
            TotalBytes = totalBytes,
            SupportsResume = supportsResume,
            ETag = eTag,
            LastModified = lastModified,
            ContentType = contentType,
            ContentDisposition = rawContentDisposition,
            StatusCode = (int)response.StatusCode
        };
    }
}
