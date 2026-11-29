using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Forrest.Core.Models;
using Forrest.Core.Services;

namespace Forrest.Core.Grabber;

public static class GrabberExtensionPresets
{
    public static readonly IReadOnlySet<string> Images = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "jpg", "jpeg", "png", "gif", "webp", "bmp", "svg", "ico", "avif", "tif", "tiff" };

    public static readonly IReadOnlySet<string> Audio = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "mp3", "wav", "flac", "aac", "ogg", "m4a", "wma", "opus" };

    public static readonly IReadOnlySet<string> Video = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "mp4", "mkv", "avi", "mov", "wmv", "webm", "flv", "m4v", "ts", "m3u8" };

    public static readonly IReadOnlySet<string> Archives = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "zip", "rar", "7z", "gz", "tar", "bz2", "xz", "iso" };

    public static readonly IReadOnlySet<string> Documents = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "csv", "epub", "md" };
}

public sealed record SiteGrabberOptions
{
    public required string StartUrl { get; init; }
    public int MaxDepth { get; init; } = 2;
    public int MaxPagesToVisit { get; init; } = 200;
    public int MaxConcurrency { get; init; } = 4;
    public bool SameDomainOnly { get; init; } = true;
    public bool StayWithinStartPath { get; init; }
    public IReadOnlySet<string>? AllowedExtensions { get; init; }
    public IReadOnlyList<string>? ExcludeUrlPatterns { get; init; }
    public long? MinFileSizeBytes { get; init; }
    public long? MaxFileSizeBytes { get; init; }
    public bool PreserveFolderStructure { get; init; } = true;
    public DownloadRequestOptions? RequestOptions { get; init; }
}

public sealed record GrabbedAsset
{
    public required string Url { get; init; }
    public required string SourcePageUrl { get; init; }
    public required string FileName { get; init; }
    public required string RelativeFolder { get; init; }
    public string? ContentType { get; init; }
    public long? FileSizeBytes { get; init; }
    public int Depth { get; init; }
}

public sealed record SiteGrabSummary(int PagesVisited, IReadOnlyList<GrabbedAsset> Assets);

/// <summary>
/// Crawls HTML pages concurrently to discover downloadable files and media assets (IDM Site Grabber core).
/// </summary>
public sealed partial class SiteGrabberService : IDisposable
{
    private static readonly HashSet<string> HtmlExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "html", "htm", "xhtml", "php", "asp", "aspx", "jsp"
    };

    private readonly HttpClient _sharedClient;
    private readonly bool _ownsClient;

    public SiteGrabberService()
    {
        _sharedClient = HttpClientFactory.CreateClient();
        _ownsClient = true;
    }

    internal SiteGrabberService(HttpClient client)
    {
        _sharedClient = client;
        _ownsClient = false;
    }

    [GeneratedRegex(@"<a\b[^>]*?\bhref\s*=\s*(?:""([^""]+)""|'([^']+)'|([^\s>]+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnchorHrefRegex();

    [GeneratedRegex(@"<(?:img|video|audio|source)\b[^>]*?\bsrc\s*=\s*(?:""([^""]+)""|'([^']+)'|([^\s>]+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MediaSrcRegex();

    [GeneratedRegex(@"<link\b[^>]*?\bhref\s*=\s*(?:""([^""]+)""|'([^']+)'|([^\s>]+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LinkHrefRegex();

    [GeneratedRegex(@"url\(\s*(?:""([^""]+)""|'([^']+)'|([^\s)]+))\s*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssUrlRegex();

    public async Task<SiteGrabSummary> CrawlToListAsync(
        SiteGrabberOptions options,
        CancellationToken cancellationToken = default)
    {
        var assets = new List<GrabbedAsset>();
        int pagesVisited = 0;

        await foreach (GrabbedAsset asset in CrawlInternalAsync(
            options,
            onPageVisited: () => Interlocked.Increment(ref pagesVisited),
            cancellationToken).ConfigureAwait(false))
        {
            assets.Add(asset);
        }

        return new SiteGrabSummary(pagesVisited, assets);
    }

    public IAsyncEnumerable<GrabbedAsset> CrawlAsync(
        SiteGrabberOptions options,
        CancellationToken cancellationToken = default) =>
        CrawlInternalAsync(options, onPageVisited: null, cancellationToken);

    private async IAsyncEnumerable<GrabbedAsset> CrawlInternalAsync(
        SiteGrabberOptions options,
        Action? onPageVisited,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Uri.TryCreate(options.StartUrl, UriKind.Absolute, out Uri? startUri))
        {
            throw new ArgumentException("StartUrl must be an absolute URI.", nameof(options));
        }

        Channel<GrabbedAsset> channel = Channel.CreateUnbounded<GrabbedAsset>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        Task crawlTask = Task.Run(async () =>
        {
            try
            {
                await ExecuteCrawlAsync(startUri, options, channel.Writer, onPageVisited, cancellationToken)
                    .ConfigureAwait(false);
                channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                channel.Writer.TryComplete(ex);
            }
        }, CancellationToken.None);

        await foreach (GrabbedAsset asset in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return asset;
        }

        await crawlTask.ConfigureAwait(false);
    }

    private async Task ExecuteCrawlAsync(
        Uri startUri,
        SiteGrabberOptions options,
        ChannelWriter<GrabbedAsset> writer,
        Action? onPageVisited,
        CancellationToken cancellationToken)
    {
        HttpClient client = _sharedClient;
        bool ownsCustomClient = false;
        if (options.RequestOptions?.Proxy is { RequiresCustomProxy: true } || options.RequestOptions?.Proxy is { Type: ProxyType.None })
        {
            client = HttpClientFactory.CreateClient(options.RequestOptions.Proxy);
            ownsCustomClient = true;
        }

        try
        {
            string startBasePath = GetBaseDirectoryPath(startUri);
            var visitedPages = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            var seenAssets = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            int pagesVisitedCount = 0;

            var currentLevel = new List<Uri> { StripFragment(startUri) };
            visitedPages.TryAdd(currentLevel[0].AbsoluteUri, 0);

            int maxDepth = Math.Max(0, options.MaxDepth);
            int maxPages = Math.Max(1, options.MaxPagesToVisit);
            int concurrency = Math.Max(1, options.MaxConcurrency);

            for (int depth = 0; depth <= maxDepth && currentLevel.Count > 0; depth++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var nextLevelBag = new ConcurrentBag<Uri>();
                using var gate = new SemaphoreSlim(concurrency, concurrency);
                int currentDepth = depth;

                IEnumerable<Task> tasks = currentLevel.Select(async pageUri =>
                {
                    await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        if (Interlocked.Increment(ref pagesVisitedCount) > maxPages)
                        {
                            return;
                        }

                        onPageVisited?.Invoke();
                        await ProcessPageAsync(
                            client,
                            pageUri,
                            currentDepth,
                            maxDepth,
                            startUri,
                            startBasePath,
                            options,
                            visitedPages,
                            seenAssets,
                            nextLevelBag,
                            writer,
                            cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        gate.Release();
                    }
                });

                await Task.WhenAll(tasks).ConfigureAwait(false);

                if (Volatile.Read(ref pagesVisitedCount) >= maxPages)
                {
                    break;
                }

                currentLevel = nextLevelBag.ToList();
            }
        }
        finally
        {
            if (ownsCustomClient)
            {
                client.Dispose();
            }
        }
    }

    private async Task ProcessPageAsync(
        HttpClient client,
        Uri pageUri,
        int depth,
        int maxDepth,
        Uri startUri,
        string startBasePath,
        SiteGrabberOptions options,
        ConcurrentDictionary<string, byte> visitedPages,
        ConcurrentDictionary<string, byte> seenAssets,
        ConcurrentBag<Uri> nextLevel,
        ChannelWriter<GrabbedAsset> writer,
        CancellationToken ct)
    {
        using HttpRequestMessage req = HttpClientFactory.BuildRequest(HttpMethod.Get, pageUri.AbsoluteUri, options.RequestOptions);
        using HttpResponseMessage resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return;
        }

        string? mediaType = resp.Content.Headers.ContentType?.MediaType;
        bool isHtml = mediaType is null ||
            mediaType.Contains("html", StringComparison.OrdinalIgnoreCase);

        if (!isHtml)
        {
            await TryEmitAssetAsync(
                client,
                pageUri,
                pageUri,
                depth,
                startUri,
                startBasePath,
                options,
                seenAssets,
                writer,
                mediaType,
                resp.Content.Headers.ContentLength,
                ct).ConfigureAwait(false);
            return;
        }

        string html = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        Uri baseUri = resp.RequestMessage?.RequestUri ?? pageUri;

        // 1. Anchor links (<a href>) can be child pages and/or downloadable assets
        foreach (string rawHref in ExtractCaptureValues(AnchorHrefRegex(), html))
        {
            if (!TryResolveCandidateUri(baseUri, rawHref, out Uri? targetUri))
            {
                continue;
            }

            if (IsExcluded(targetUri, options))
            {
                continue;
            }

            if (!PassesDomainAndPathScope(targetUri, startUri, startBasePath, options))
            {
                continue;
            }

            await TryEmitAssetAsync(
                client,
                targetUri,
                baseUri,
                depth,
                startUri,
                startBasePath,
                options,
                seenAssets,
                writer,
                contentType: null,
                knownSize: null,
                ct).ConfigureAwait(false);

            if (depth < maxDepth && IsProbableHtmlPage(targetUri))
            {
                if (visitedPages.TryAdd(targetUri.AbsoluteUri, 0))
                {
                    nextLevel.Add(targetUri);
                }
            }
        }

        // 2. Direct asset references (<img/video/audio/source src>, <link href>, CSS url(...))
        IEnumerable<string> assetRefs = ExtractCaptureValues(MediaSrcRegex(), html)
            .Concat(ExtractCaptureValues(LinkHrefRegex(), html))
            .Concat(ExtractCaptureValues(CssUrlRegex(), html));

        foreach (string rawRef in assetRefs)
        {
            if (!TryResolveCandidateUri(baseUri, rawRef, out Uri? assetUri))
            {
                continue;
            }

            if (IsExcluded(assetUri, options))
            {
                continue;
            }

            if (!PassesDomainAndPathScope(assetUri, startUri, startBasePath, options))
            {
                continue;
            }

            await TryEmitAssetAsync(
                client,
                assetUri,
                baseUri,
                depth,
                startUri,
                startBasePath,
                options,
                seenAssets,
                writer,
                contentType: null,
                knownSize: null,
                ct).ConfigureAwait(false);
        }
    }

    private async Task TryEmitAssetAsync(
        HttpClient client,
        Uri assetUri,
        Uri sourcePageUri,
        int depth,
        Uri startUri,
        string startBasePath,
        SiteGrabberOptions options,
        ConcurrentDictionary<string, byte> seenAssets,
        ChannelWriter<GrabbedAsset> writer,
        string? contentType,
        long? knownSize,
        CancellationToken ct)
    {
        string ext = Path.GetExtension(assetUri.AbsolutePath).TrimStart('.');

        if (options.AllowedExtensions is { Count: > 0 })
        {
            if (string.IsNullOrEmpty(ext) || !options.AllowedExtensions.Contains(ext))
            {
                return;
            }
        }
        else if (string.IsNullOrEmpty(ext) || HtmlExtensions.Contains(ext))
        {
            // Without explicit extension allow-list, avoid reporting HTML navigation pages as binary downloads
            return;
        }

        if (!seenAssets.TryAdd(assetUri.AbsoluteUri, 0))
        {
            return;
        }

        long? size = knownSize;
        string? resolvedContentType = contentType;

        if ((options.MinFileSizeBytes.HasValue || options.MaxFileSizeBytes.HasValue) && !size.HasValue)
        {
            try
            {
                using HttpRequestMessage headReq = HttpClientFactory.BuildRequest(HttpMethod.Head, assetUri.AbsoluteUri, options.RequestOptions);
                using HttpResponseMessage headResp = await client.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (headResp.IsSuccessStatusCode)
                {
                    size = headResp.Content.Headers.ContentLength;
                    resolvedContentType ??= headResp.Content.Headers.ContentType?.MediaType;
                }
            }
            catch
            {
                // Ignore probe failures for size check
            }
        }

        if (options.MinFileSizeBytes.HasValue && (!size.HasValue || size.Value < options.MinFileSizeBytes.Value))
        {
            return;
        }

        if (options.MaxFileSizeBytes.HasValue && size.HasValue && size.Value > options.MaxFileSizeBytes.Value)
        {
            return;
        }

        string fileName = FileNameResolver.ResolveFileName(assetUri.AbsoluteUri, contentType: resolvedContentType);
        string relativeFolder = options.PreserveFolderStructure
            ? ComputeRelativeFolder(assetUri, startUri, startBasePath)
            : string.Empty;

        await writer.WriteAsync(new GrabbedAsset
        {
            Url = assetUri.AbsoluteUri,
            SourcePageUrl = sourcePageUri.AbsoluteUri,
            FileName = fileName,
            RelativeFolder = relativeFolder,
            ContentType = resolvedContentType,
            FileSizeBytes = size,
            Depth = depth
        }, ct).ConfigureAwait(false);
    }

    private static IEnumerable<string> ExtractCaptureValues(Regex regex, string html)
    {
        foreach (Match m in regex.Matches(html))
        {
            for (int g = 1; g < m.Groups.Count; g++)
            {
                if (m.Groups[g].Success && !string.IsNullOrWhiteSpace(m.Groups[g].Value))
                {
                    yield return m.Groups[g].Value.Trim();
                    break;
                }
            }
        }
    }

    private static bool TryResolveCandidateUri(Uri baseUri, string rawRef, out Uri resolved)
    {
        resolved = null!;
        if (string.IsNullOrWhiteSpace(rawRef) ||
            rawRef.StartsWith('#') ||
            rawRef.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
            rawRef.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ||
            rawRef.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
            rawRef.StartsWith("tel:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!Uri.TryCreate(baseUri, rawRef, out Uri? candidate))
        {
            return false;
        }

        if (candidate.Scheme is not ("http" or "https"))
        {
            return false;
        }

        resolved = StripFragment(candidate);
        return true;
    }

    private static Uri StripFragment(Uri uri)
    {
        if (string.IsNullOrEmpty(uri.Fragment))
        {
            return uri;
        }

        var builder = new UriBuilder(uri) { Fragment = string.Empty };
        return builder.Uri;
    }

    private static bool PassesDomainAndPathScope(Uri candidate, Uri startUri, string startBasePath, SiteGrabberOptions options)
    {
        if (options.SameDomainOnly && !string.Equals(candidate.Host, startUri.Host, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (options.StayWithinStartPath &&
            !candidate.AbsolutePath.StartsWith(startBasePath, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static bool IsExcluded(Uri uri, SiteGrabberOptions options)
    {
        if (options.ExcludeUrlPatterns is not { Count: > 0 })
        {
            return false;
        }

        foreach (string pattern in options.ExcludeUrlPatterns)
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                continue;
            }

            if (uri.AbsoluteUri.Contains(pattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsProbableHtmlPage(Uri uri)
    {
        string ext = Path.GetExtension(uri.AbsolutePath).TrimStart('.');
        return string.IsNullOrEmpty(ext) || HtmlExtensions.Contains(ext);
    }

    private static string GetBaseDirectoryPath(Uri uri)
    {
        string path = uri.AbsolutePath;
        int lastSlash = path.LastIndexOf('/');
        return lastSlash >= 0 ? path[..(lastSlash + 1)] : "/";
    }

    private static string ComputeRelativeFolder(Uri assetUri, Uri startUri, string startBasePath)
    {
        string path = assetUri.AbsolutePath;
        int lastSlash = path.LastIndexOf('/');
        string dir = lastSlash > 0 ? path[..lastSlash].Trim('/') : string.Empty;

        if (string.Equals(assetUri.Host, startUri.Host, StringComparison.OrdinalIgnoreCase) &&
            dir.StartsWith(startBasePath.Trim('/'), StringComparison.OrdinalIgnoreCase))
        {
            dir = dir[startBasePath.Trim('/').Length..].Trim('/');
        }

        return dir.Replace('/', Path.DirectorySeparatorChar);
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _sharedClient.Dispose();
        }
    }
}
