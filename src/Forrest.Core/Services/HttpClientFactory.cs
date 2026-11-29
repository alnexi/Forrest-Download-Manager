using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Forrest.Core.Models;

namespace Forrest.Core.Services;

/// <summary>
/// Exception carrying HTTP status and transient classification for retry policy decisions.
/// </summary>
public sealed class DownloadHttpException : HttpRequestException
{
    public DownloadHttpException(HttpStatusCode statusCode, string message, bool isTransient)
        : base(message, null, statusCode)
    {
        IsTransient = isTransient;
    }

    public bool IsTransient { get; }

    public static bool IsTransientStatus(HttpStatusCode statusCode)
    {
        int code = (int)statusCode;
        return statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            || (code >= 500 && code <= 599);
    }
}

internal static class HttpClientFactory
{
    public const string DefaultUserAgent = "ForrestDM/1.0 (Windows NT; .NET 10)";

    public static HttpClient CreateClient(ProxyConfiguration? proxy = null)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            MaxConnectionsPerServer = 64,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            UseCookies = false
        };

        if (proxy is { Type: ProxyType.None })
        {
            handler.UseProxy = false;
        }
        else if (proxy is { RequiresCustomProxy: true })
        {
            handler.UseProxy = true;
            handler.Proxy = proxy.CreateWebProxy();
        }
        else
        {
            handler.UseProxy = true;
        }

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public static HttpRequestMessage BuildRequest(
        HttpMethod method,
        string url,
        DownloadRequestOptions? options,
        long? rangeStart = null,
        long? rangeEnd = null)
    {
        var request = new HttpRequestMessage(method, url);

        string userAgent = string.IsNullOrWhiteSpace(options?.UserAgent)
            ? DefaultUserAgent
            : options.UserAgent;
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);

        if (!string.IsNullOrWhiteSpace(options?.Referer) &&
            Uri.TryCreate(options.Referer, UriKind.Absolute, out Uri? refererUri))
        {
            request.Headers.Referrer = refererUri;
        }

        if (options?.Cookies is { Count: > 0 })
        {
            string cookieHeader = string.Join("; ", options.Cookies.Select(kv => $"{kv.Key}={kv.Value}"));
            request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        }

        if (options?.CustomHeaders is { Count: > 0 })
        {
            foreach ((string key, string value) in options.CustomHeaders)
            {
                if (!string.Equals(key, "Range", StringComparison.OrdinalIgnoreCase))
                {
                    request.Headers.TryAddWithoutValidation(key, value);
                }
            }
        }

        if (!string.IsNullOrEmpty(options?.BasicAuthUsername) &&
            !request.Headers.Contains("Authorization"))
        {
            string raw = $"{options.BasicAuthUsername}:{options.BasicAuthPassword ?? string.Empty}";
            string token = Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", token);
        }

        if (rangeStart.HasValue)
        {
            request.Headers.Range = rangeEnd.HasValue
                ? new RangeHeaderValue(rangeStart.Value, rangeEnd.Value)
                : new RangeHeaderValue(rangeStart.Value, null);
        }

        return request;
    }
}
