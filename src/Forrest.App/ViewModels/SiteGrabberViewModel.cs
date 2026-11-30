using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Forrest.Core.Engine;
using Forrest.Core.Grabber;
using Forrest.Core.Models;
using Forrest.Core.Persistence;

namespace Forrest.App.ViewModels;

public sealed class GrabbedAssetItemViewModel : ObservableObject
{
    private bool _isSelected = true;

    public GrabbedAssetItemViewModel(GrabbedAsset asset)
    {
        Asset = asset;
        Extension = Path.GetExtension(asset.FileName).TrimStart('.').ToUpperInvariant();
        SizeText = asset.FileSizeBytes.HasValue ? Formatters.FormatBytes(asset.FileSizeBytes.Value) : "--";
    }

    public GrabbedAsset Asset { get; }
    public string FileName => Asset.FileName;
    public string Extension { get; }
    public string SizeText { get; }
    public string Url => Asset.Url;
    public string SourcePageUrl => Asset.SourcePageUrl;

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed partial class SiteGrabberViewModel : ObservableObject, IDisposable
{
    private readonly SiteGrabberService _grabber = new();
    private readonly DownloadManager _downloadManager;
    private readonly ISettingsRepository _settings;
    private CancellationTokenSource? _crawlCts;

    private string _startUrl = string.Empty;
    private int _maxDepth = 2;
    private int _maxPages = 200;
    private int _maxConcurrency = 4;
    private bool _sameDomainOnly = true;
    private bool _stayWithinStartPath;
    private int _presetIndex; // 0 All, 1 Images, 2 Video, 3 Audio, 4 Archives, 5 Documents, 6 Custom
    private string _customExtensionsText = string.Empty;
    private string _minSizeKbText = string.Empty;
    private string _maxSizeKbText = string.Empty;
    private bool _preserveFolderStructure = true;
    private bool _isCrawling;
    private string _statusText = "Enter a website URL to scan for downloadable media and files.";

    public SiteGrabberViewModel(DownloadManager downloadManager, ISettingsRepository settings)
    {
        _downloadManager = downloadManager;
        _settings = settings;
    }

    public ObservableCollection<GrabbedAssetItemViewModel> Assets { get; } = [];

    public event EventHandler<string>? StatusNotification;

    public string StartUrl { get => _startUrl; set => SetProperty(ref _startUrl, value); }
    public int MaxDepth { get => _maxDepth; set => SetProperty(ref _maxDepth, Math.Clamp(value, 1, 5)); }
    public int MaxPages { get => _maxPages; set => SetProperty(ref _maxPages, Math.Clamp(value, 1, 2000)); }
    public int MaxConcurrency { get => _maxConcurrency; set => SetProperty(ref _maxConcurrency, Math.Clamp(value, 1, 16)); }
    public bool SameDomainOnly { get => _sameDomainOnly; set => SetProperty(ref _sameDomainOnly, value); }
    public bool StayWithinStartPath { get => _stayWithinStartPath; set => SetProperty(ref _stayWithinStartPath, value); }
    public bool PreserveFolderStructure { get => _preserveFolderStructure; set => SetProperty(ref _preserveFolderStructure, value); }

    public int PresetIndex
    {
        get => _presetIndex;
        set
        {
            if (SetProperty(ref _presetIndex, value))
            {
                OnPropertyChanged(nameof(IsCustomPreset));
            }
        }
    }

    public bool IsCustomPreset => _presetIndex == 6;
    public string CustomExtensionsText { get => _customExtensionsText; set => SetProperty(ref _customExtensionsText, value); }
    public string MinSizeKbText { get => _minSizeKbText; set => SetProperty(ref _minSizeKbText, value); }
    public string MaxSizeKbText { get => _maxSizeKbText; set => SetProperty(ref _maxSizeKbText, value); }

    public bool IsCrawling
    {
        get => _isCrawling;
        private set
        {
            if (SetProperty(ref _isCrawling, value))
            {
                OnPropertyChanged(nameof(CanStartCrawl));
            }
        }
    }

    public bool CanStartCrawl => !_isCrawling;
    public bool HasAssets => Assets.Count > 0;
    public bool HasSelectedAssets => Assets.Any(a => a.IsSelected);

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    [RelayCommand]
    private async Task StartCrawlAsync()
    {
        if (IsCrawling) return;
        if (!Uri.TryCreate(_startUrl?.Trim(), UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https"))
        {
            StatusText = "Please enter a valid HTTP or HTTPS start URL.";
            return;
        }

        Assets.Clear();
        OnPropertyChanged(nameof(HasAssets));
        OnPropertyChanged(nameof(HasSelectedAssets));

        _crawlCts?.Dispose();
        _crawlCts = new CancellationTokenSource();
        CancellationToken ct = _crawlCts.Token;

        IsCrawling = true;
        StatusText = $"Crawling {uri.Host}...";

        try
        {
            IReadOnlySet<string>? allowed = _presetIndex switch
            {
                1 => GrabberExtensionPresets.Images,
                2 => GrabberExtensionPresets.Video,
                3 => GrabberExtensionPresets.Audio,
                4 => GrabberExtensionPresets.Archives,
                5 => GrabberExtensionPresets.Documents,
                6 => ParseCustomExtensions(_customExtensionsText),
                _ => null
            };

            long? minBytes = long.TryParse(_minSizeKbText.Trim(), out long minKb) && minKb > 0 ? minKb * 1024L : null;
            long? maxBytes = long.TryParse(_maxSizeKbText.Trim(), out long maxKb) && maxKb > 0 ? maxKb * 1024L : null;

            var options = new SiteGrabberOptions
            {
                StartUrl = uri.AbsoluteUri,
                MaxDepth = _maxDepth,
                MaxPagesToVisit = _maxPages,
                MaxConcurrency = _maxConcurrency,
                SameDomainOnly = _sameDomainOnly,
                StayWithinStartPath = _stayWithinStartPath,
                AllowedExtensions = allowed,
                MinFileSizeBytes = minBytes,
                MaxFileSizeBytes = maxBytes,
                PreserveFolderStructure = _preserveFolderStructure
            };

            await foreach (GrabbedAsset asset in _grabber.CrawlAsync(options, ct))
            {
                var vm = new GrabbedAssetItemViewModel(asset);
                vm.PropertyChanged += (_, _) => OnPropertyChanged(nameof(HasSelectedAssets));
                Assets.Add(vm);
                OnPropertyChanged(nameof(HasAssets));
                OnPropertyChanged(nameof(HasSelectedAssets));
                StatusText = $"Discovered {Assets.Count} file(s)...";
            }

            StatusText = $"Crawl complete — {Assets.Count} asset(s) discovered.";
        }
        catch (OperationCanceledException)
        {
            StatusText = $"Crawl stopped — {Assets.Count} asset(s) discovered.";
        }
        catch (Exception ex)
        {
            StatusText = $"Crawl error: {ex.Message}";
        }
        finally
        {
            IsCrawling = false;
        }
    }

    [RelayCommand]
    private void StopCrawl()
    {
        _crawlCts?.Cancel();
    }

    [RelayCommand]
    private void SelectAll()
    {
        foreach (GrabbedAssetItemViewModel item in Assets) item.IsSelected = true;
        OnPropertyChanged(nameof(HasSelectedAssets));
    }

    [RelayCommand]
    private void SelectNone()
    {
        foreach (GrabbedAssetItemViewModel item in Assets) item.IsSelected = false;
        OnPropertyChanged(nameof(HasSelectedAssets));
    }

    [RelayCommand]
    private async Task DownloadSelectedAsync()
    {
        List<GrabbedAssetItemViewModel> selected = Assets.Where(a => a.IsSelected).ToList();
        if (selected.Count == 0) return;

        string rootDir = await _settings.GetAsync(SettingKeys.DefaultDownloadRoot)
            ?? ForrestDatabase.GetDefaultDownloadsFolder();

        int enqueued = 0;
        foreach (GrabbedAssetItemViewModel item in selected)
        {
            string? saveDir = null;
            if (_preserveFolderStructure && !string.IsNullOrWhiteSpace(item.Asset.RelativeFolder))
            {
                saveDir = Path.Combine(rootDir, "SiteGrabber", item.Asset.RelativeFolder);
            }

            await _downloadManager.EnqueueDownloadAsync(
                item.Url,
                new DownloadRequestOptions
                {
                    PreferredFileName = item.FileName,
                    Referer = item.SourcePageUrl,
                    SaveDirectory = saveDir
                },
                startImmediately: true);
            enqueued++;
        }

        StatusText = $"Queued {enqueued} grabbed file(s) into Download Manager.";
        StatusNotification?.Invoke(this, StatusText);
    }

    private static HashSet<string>? ParseCustomExtensions(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var set = new HashSet<string>(
            raw.Split([';', ',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
               .Select(e => e.TrimStart('.')),
            StringComparer.OrdinalIgnoreCase);
        return set.Count > 0 ? set : null;
    }

    public void Dispose()
    {
        _crawlCts?.Cancel();
        _crawlCts?.Dispose();
        _grabber.Dispose();
    }
}
