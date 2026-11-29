using System.Net;
using Forrest.Core.Models;
using Forrest.Core.Persistence;
using Forrest.Core.Security;

namespace Forrest.Core.Services;

/// <summary>
/// Probes remote URLs via HEAD with automatic fallback to Range GET (bytes=0-0).
/// </summary>
public sealed class UrlProber
{
    private readonly HttpClient _defaultClient;
    private readonly ISiteLoginRepository? _siteLogins;
    private readonly ISecretProtector? _secretProtector;

    public UrlProber(ISiteLoginRepository? siteLogins = null, ISecretProtector? secretProtector = null)
        : this(HttpClientFactory.CreateClient(), siteLogins, secretProtector)
    {
    }

    internal UrlProber(
        HttpClient defaultClient,
        ISiteLoginRepository? siteLogins = null,
        ISecretProtector? secretProtector = null)
    {
        _defaultClient = defaultClient;
        _siteLogins = siteLogins;
        _secretProtector = secretProtector ?? SecretProtectorFactory.CreateDefault();
    }

    public async Task<UrlProbeResult> ProbeAsync(
        string url,
        DownloadRequestOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);

        DownloadRequestOptions? effectiveOptions = await ResolveSiteLoginAsync(url, options, cancellationToken)
            .ConfigureAwait(false);

        HttpClient client = _defaultClient;
        bool ownsClient = false;
        if (effectiveOptions?.Proxy is { Type: not ProxyType.System })
        {
            client = HttpClientFactory.CreateClient(effectiveOptions.Proxy);
            ownsClient = true;
        }

        try
        {
            using HttpRequestMessage headReq = HttpClientFactory.BuildRequest(HttpMethod.Head, url, effectiveOptions);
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

                    return BuildResult(url, headResp, headLength, supportsResume, effectiveOptions?.PreferredFileName);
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

            using HttpRequestMessage rangeReq = HttpClientFactory.BuildRequest(HttpMethod.Get, url, effectiveOptions, rangeStart: 0, rangeEnd: 0);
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

                return BuildResult(url, rangeResp, totalBytes, supportsResume: true, effectiveOptions?.PreferredFileName);
            }

            // Server ignored Range and returned 200 OK
            long? fullLength = rangeResp.Content.Headers.ContentLength;
            return BuildResult(url, rangeResp, fullLength, supportsResume: false, effectiveOptions?.PreferredFileName);
        }
        finally
        {
            if (ownsClient)
            {
                client.Dispose();
            }
        }
    }

    internal async Task<DownloadRequestOptions?> ResolveSiteLoginAsync(
        string url,
        DownloadRequestOptions? options,
        CancellationToken cancellationToken)
    {
        if (_siteLogins is null || _secretProtector is null)
        {
            return options;
        }

        bool hasExplicitAuth = !string.IsNullOrEmpty(options?.BasicAuthUsername) ||
            (options?.CustomHeaders is not null && options.CustomHeaders.ContainsKey("Authorization"));

        if (hasExplicitAuth)
        {
            return options;
        }

        SiteLogin? login = await _siteLogins.FindMatchingAsync(url, cancellationToken).ConfigureAwait(false);
        if (login is null)
        {
            return options;
        }

        string plainPassword = _secretProtector.Unprotect(login.EncryptedPassword);
        DownloadRequestOptions baseOptions = options ?? new DownloadRequestOptions();

        if (login.AuthType == SiteAuthType.FormCookie)
        {
            if (baseOptions.Cookies is { Count: > 0 })
            {
                return baseOptions;
            }

            var cookies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [login.Username] = plainPassword
            };
            return baseOptions with { Cookies = cookies };
        }

        return baseOptions with
        {
            BasicAuthUsername = login.Username,
            BasicAuthPassword = plainPassword
        };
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
