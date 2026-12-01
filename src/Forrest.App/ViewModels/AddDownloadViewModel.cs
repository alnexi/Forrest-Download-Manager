using CommunityToolkit.Mvvm.ComponentModel;
using Forrest.Core.Batch;
using Forrest.Core.Engine;
using Forrest.Core.Models;
using Forrest.Core.Services;

namespace Forrest.App.ViewModels;

/// <summary>
/// ViewModel backing the Liquid Glass Add Download modal with debounced URL probing.
/// </summary>
public sealed class AddDownloadViewModel : ObservableObject
{
    private readonly UrlProber _prober;
    private readonly IReadOnlyList<Category> _categories;
    private readonly IReadOnlyList<DownloadQueue> _queues;
    private CancellationTokenSource? _probeCts;

    private string _url = string.Empty;
    private string _fileName = string.Empty;
    private string _saveDirectory = string.Empty;
    private bool _isSaveDirectoryCustom;
    private Category? _selectedCategory;
    private DownloadQueue? _selectedQueue;
    private int _maxConnections = 8;
    private bool _isProbing;
    private string _probeStatusText = "Enter a valid HTTP/HTTPS/FTP URL to inspect metadata.";
    private string _sizeLabel = "Unknown";
    private string _resumeLabel = "Checking...";
    private bool _canEnqueue;

    // Advanced options
    private string _description = string.Empty;
    private string _speedLimitKbpsText = string.Empty;
    private string _expectedSha256 = string.Empty;
    private string _referer = string.Empty;
    private string _userAgent = string.Empty;
    private string _customHeadersText = string.Empty;
    private string _cookiesText = string.Empty;
    private string _basicAuthUsername = string.Empty;
    private string _basicAuthPassword = string.Empty;

    public AddDownloadViewModel(
        UrlProber prober,
        IReadOnlyList<Category> categories,
        IReadOnlyList<DownloadQueue> queues,
        int defaultMaxConnections = 8,
        DownloadRequestOptions? prefill = null,
        string? initialUrl = null)
    {
        _prober = prober ?? throw new ArgumentNullException(nameof(prober));
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
        _queues = queues ?? throw new ArgumentNullException(nameof(queues));
        _maxConnections = Math.Clamp(defaultMaxConnections, 1, 32);

        _selectedCategory = _categories.FirstOrDefault(c => c.IsDefault) ?? _categories.FirstOrDefault();
        _selectedQueue = _queues.FirstOrDefault(q => q.IsMainQueue) ?? _queues.FirstOrDefault();
        if (_selectedCategory is not null)
        {
            _saveDirectory = _selectedCategory.SaveFolder;
        }

        if (prefill is not null)
        {
            if (!string.IsNullOrWhiteSpace(prefill.PreferredFileName)) _fileName = prefill.PreferredFileName;
            if (!string.IsNullOrWhiteSpace(prefill.Referer)) _referer = prefill.Referer;
            if (!string.IsNullOrWhiteSpace(prefill.UserAgent)) _userAgent = prefill.UserAgent;
            if (!string.IsNullOrWhiteSpace(prefill.Description)) _description = prefill.Description;
            if (!string.IsNullOrWhiteSpace(prefill.SaveDirectory))
            {
                _saveDirectory = prefill.SaveDirectory;
                _isSaveDirectoryCustom = true;
            }
            if (prefill.Cookies is { Count: > 0 })
            {
                _cookiesText = string.Join("; ", prefill.Cookies.Select(kv => $"{kv.Key}={kv.Value}"));
            }
            if (prefill.CustomHeaders is { Count: > 0 })
            {
                _customHeadersText = string.Join(Environment.NewLine, prefill.CustomHeaders.Select(kv => $"{kv.Key}: {kv.Value}"));
            }
        }

        if (!string.IsNullOrWhiteSpace(initialUrl))
        {
            Url = initialUrl;
        }
    }

    public IReadOnlyList<Category> Categories => _categories;
    public IReadOnlyList<DownloadQueue> Queues => _queues;

    public string Url
    {
        get => _url;
        set
        {
            if (SetProperty(ref _url, value))
            {
                _canEnqueue = IsValidDownloadUrl(value);
                OnPropertyChanged(nameof(CanEnqueue));
                OnPropertyChanged(nameof(IsStreamingUrl));
                TriggerDebouncedProbe(value);
            }
        }
    }

    public string FileName
    {
        get => _fileName;
        set
        {
            if (SetProperty(ref _fileName, value) && !string.IsNullOrWhiteSpace(value))
            {
                Category matched = CategoryMatcher.Match(value, _categories);
                SelectedCategory = matched;
            }
        }
    }

    public string SaveDirectory
    {
        get => _saveDirectory;
        set
        {
            if (SetProperty(ref _saveDirectory, value))
            {
                _isSaveDirectoryCustom = true;
            }
        }
    }

    public void SetCustomSaveDirectory(string folder)
    {
        _isSaveDirectoryCustom = true;
        _saveDirectory = folder;
        OnPropertyChanged(nameof(SaveDirectory));
    }

    public Category? SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            if (SetProperty(ref _selectedCategory, value) && value is not null && !_isSaveDirectoryCustom)
            {
                _saveDirectory = value.SaveFolder;
                OnPropertyChanged(nameof(SaveDirectory));
            }
        }
    }

    public DownloadQueue? SelectedQueue
    {
        get => _selectedQueue;
        set => SetProperty(ref _selectedQueue, value);
    }

    public int MaxConnections
    {
        get => _maxConnections;
        set => SetProperty(ref _maxConnections, Math.Clamp(value, 1, 32));
    }

    public bool IsProbing
    {
        get => _isProbing;
        private set => SetProperty(ref _isProbing, value);
    }

    public string ProbeStatusText
    {
        get => _probeStatusText;
        private set => SetProperty(ref _probeStatusText, value);
    }

    public string SizeLabel
    {
        get => _sizeLabel;
        private set => SetProperty(ref _sizeLabel, value);
    }

    public string ResumeLabel
    {
        get => _resumeLabel;
        private set => SetProperty(ref _resumeLabel, value);
    }

    public bool CanEnqueue => _canEnqueue;

    public string Description { get => _description; set => SetProperty(ref _description, value); }
    public string SpeedLimitKbpsText { get => _speedLimitKbpsText; set => SetProperty(ref _speedLimitKbpsText, value); }
    public string ExpectedSha256 { get => _expectedSha256; set => SetProperty(ref _expectedSha256, value); }
    public string Referer { get => _referer; set => SetProperty(ref _referer, value); }
    public string UserAgent { get => _userAgent; set => SetProperty(ref _userAgent, value); }
    public string CustomHeadersText { get => _customHeadersText; set => SetProperty(ref _customHeadersText, value); }
    public string CookiesText { get => _cookiesText; set => SetProperty(ref _cookiesText, value); }
    public string BasicAuthUsername { get => _basicAuthUsername; set => SetProperty(ref _basicAuthUsername, value); }
    public string BasicAuthPassword { get => _basicAuthPassword; set => SetProperty(ref _basicAuthPassword, value); }

    public DownloadRequestOptions BuildOptions()
    {
        long? speedBytesPerSec = long.TryParse(_speedLimitKbpsText.Trim(), out long kbps) && kbps > 0
            ? kbps * 1024L
            : null;

        Dictionary<string, string>? cookies = ParseCookies(_cookiesText);
        Dictionary<string, string>? headers = ParseHeaders(_customHeadersText);

        return new DownloadRequestOptions
        {
            PreferredFileName = string.IsNullOrWhiteSpace(_fileName) ? null : _fileName.Trim(),
            SaveDirectory = string.IsNullOrWhiteSpace(_saveDirectory) ? null : _saveDirectory.Trim(),
            CategoryId = _selectedCategory?.Id,
            QueueId = _selectedQueue?.Id,
            MaxConnections = _maxConnections,
            SpeedLimitBytesPerSec = speedBytesPerSec,
            ExpectedSha256 = string.IsNullOrWhiteSpace(_expectedSha256) ? null : _expectedSha256.Trim(),
            Description = string.IsNullOrWhiteSpace(_description) ? null : _description.Trim(),
            Referer = string.IsNullOrWhiteSpace(_referer) ? null : _referer.Trim(),
            UserAgent = string.IsNullOrWhiteSpace(_userAgent) ? null : _userAgent.Trim(),
            Cookies = cookies,
            CustomHeaders = headers,
            BasicAuthUsername = string.IsNullOrWhiteSpace(_basicAuthUsername) ? null : _basicAuthUsername.Trim(),
            BasicAuthPassword = string.IsNullOrEmpty(_basicAuthPassword) ? null : _basicAuthPassword
        };
    }

    public static string? TryExtractClipboardUrl(string? clipboardText)
    {
        IReadOnlyList<string> found = UrlListExtractor.ExtractUrls(clipboardText ?? string.Empty);
        return found.Count > 0 ? found[0] : null;
    }

    public void CancelProbe()
    {
        _probeCts?.Cancel();
        _probeCts?.Dispose();
        _probeCts = null;
    }

    private void TriggerDebouncedProbe(string rawUrl)
    {
        CancelProbe();

        if (!IsValidDownloadUrl(rawUrl))
        {
            IsProbing = false;
            ProbeStatusText = "Enter a valid HTTP, HTTPS, or FTP URL.";
            SizeLabel = "Unknown";
            ResumeLabel = "--";
            return;
        }

        _probeCts = new CancellationTokenSource();
        CancellationToken ct = _probeCts.Token;

        _ = ProbeAsync(rawUrl.Trim(), ct);
    }

    private async Task ProbeAsync(string url, CancellationToken ct)
    {
        try
        {
            IsProbing = true;
            ProbeStatusText = "Probing remote server...";
            await Task.Delay(250, ct);

            DownloadRequestOptions probeOpts = BuildOptions();
            UrlProbeResult result = await _prober.ProbeAsync(url, probeOpts, ct);

            if (ct.IsCancellationRequested)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(_fileName))
            {
                _fileName = result.FileName;
                OnPropertyChanged(nameof(FileName));
            }

            Category matched = CategoryMatcher.Match(_fileName, _categories);
            SelectedCategory = matched;

            SizeLabel = result.TotalBytes.HasValue ? Formatters.FormatBytes(result.TotalBytes.Value) : "Unknown";
            ResumeLabel = result.SupportsResume ? "Yes (Multi-Segment Ready)" : "No (Single Stream)";
            ProbeStatusText = $"Ready • HTTP {result.StatusCode}";
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer input
        }
        catch (Exception ex)
        {
            SizeLabel = "Unknown";
            ResumeLabel = "Unavailable";
            ProbeStatusText = $"Probe warning: {ex.Message}";
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                IsProbing = false;
            }
        }
    }

    public bool IsStreamingUrl => IsStreamingManifestUrl(_url);

    public static bool IsStreamingManifestUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri))
        {
            string path = uri.AbsolutePath;
            return path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                   path.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool IsValidDownloadUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url) &&
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri) &&
        uri.Scheme is "http" or "https" or "ftp";

    private static Dictionary<string, string>? ParseCookies(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string pair in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq > 0)
            {
                dict[pair[..eq].Trim()] = pair[(eq + 1)..].Trim();
            }
        }

        return dict.Count > 0 ? dict : null;
    }

    private static Dictionary<string, string>? ParseHeaders(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in raw.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = line.IndexOf(':');
            if (colon > 0)
            {
                dict[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }
        }

        return dict.Count > 0 ? dict : null;
    }
}
