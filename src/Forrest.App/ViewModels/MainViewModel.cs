using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Forrest.App.Services;
using Forrest.Core.Engine;
using Forrest.Core.Models;
using Forrest.Core.Persistence;
using Forrest.Core.Scheduling;
using Forrest.Core.Theming;
using Forrest.Core.Transfer;
using Microsoft.UI.Dispatching;

namespace Forrest.App.ViewModels;

public enum WorkspaceSection
{
    Downloads,
    Scheduler,
    SiteGrabber,
    ThemeStudio,
    Settings
}

public enum DownloadSortField
{
    DateAdded,
    Name,
    Size,
    Progress,
    Speed,
    Category
}

/// <summary>
/// Primary application ViewModel connecting Forrest.Core services to the Liquid Glass WinUI 3 shell.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly DownloadManager _downloadManager;
    private readonly QueueSchedulerService _scheduler;
    private readonly ICategoryRepository _categoriesRepo;
    private readonly IQueueRepository _queuesRepo;
    private readonly ISettingsRepository _settingsRepo;
    private readonly ThemeService _themeService;
    private readonly DispatcherQueue _dispatcher;

    private readonly Dictionary<Guid, DownloadItemViewModel> _itemsById = new();
    private readonly Dictionary<long, string> _categoryNames = new();
    private readonly Dictionary<long, string> _queueNames = new();

    private SidebarFilterItem? _selectedFilter;
    private DownloadItemViewModel? _selectedDownload;
    private WorkspaceSection _activeSection = WorkspaceSection.Downloads;
    private bool _isTableView;
    private bool _isInspectorOpen = true;
    private string _searchQuery = string.Empty;
    private DownloadSortField _sortField = DownloadSortField.DateAdded;
    private bool _sortDescending = true;
    private string _globalSpeedText = "0 B/s";
    private int _activeCount;
    private long _globalSpeedLimitBytesPerSec;
    private double _themePosition;
    private string _themePhaseLabel = string.Empty;
    private string _bannerMessage = string.Empty;
    private bool _hasBanner;
    private bool _disposed;

    public MainViewModel(
        DownloadManager downloadManager,
        QueueSchedulerService scheduler,
        ICategoryRepository categoriesRepo,
        IQueueRepository queuesRepo,
        ISettingsRepository settingsRepo,
        ThemeService themeService,
        DispatcherQueue dispatcher)
    {
        _downloadManager = downloadManager;
        _scheduler = scheduler;
        _categoriesRepo = categoriesRepo;
        _queuesRepo = queuesRepo;
        _settingsRepo = settingsRepo;
        _themeService = themeService;
        _dispatcher = dispatcher;

        _themePosition = _themeService.CurrentPosition;
        _themePhaseLabel = _themeService.CurrentPalette.PhaseLabel;

        _downloadManager.ProgressChanged += OnDownloadProgressChanged;
        _downloadManager.StateChanged += OnDownloadStateChanged;
        _themeService.ThemeChanged += OnThemeChanged;
    }

    public ObservableCollection<SidebarFilterItem> StatusFilters { get; } = [];
    public ObservableCollection<SidebarFilterItem> CategoryFilters { get; } = [];
    public ObservableCollection<SidebarFilterItem> QueueFilters { get; } = [];
    public ObservableCollection<DownloadItemViewModel> VisibleDownloads { get; } = [];

    public IReadOnlyList<Category> Categories { get; private set; } = Array.Empty<Category>();
    public IReadOnlyList<DownloadQueue> Queues { get; private set; } = Array.Empty<DownloadQueue>();

    public event EventHandler<DownloadItemViewModel>? ProgressTickForInspector;

    public SidebarFilterItem? SelectedFilter
    {
        get => _selectedFilter;
        set
        {
            if (SetProperty(ref _selectedFilter, value))
            {
                foreach (SidebarFilterItem item in StatusFilters.Concat(CategoryFilters).Concat(QueueFilters))
                {
                    item.IsSelected = ReferenceEquals(item, value);
                }

                if (value is not null && ActiveSection != WorkspaceSection.Downloads)
                {
                    ActiveSection = WorkspaceSection.Downloads;
                }

                ApplyFilterAndSort();
            }
        }
    }

    public DownloadItemViewModel? SelectedDownload
    {
        get => _selectedDownload;
        set
        {
            if (_selectedDownload is not null)
            {
                _selectedDownload.IsSelected = false;
            }

            if (SetProperty(ref _selectedDownload, value))
            {
                if (_selectedDownload is not null)
                {
                    _selectedDownload.IsSelected = true;
                    _ = LoadPersistedSegmentsIfNeededAsync(_selectedDownload);
                }

                RaiseSelectionCommandStates();
            }
        }
    }

    public WorkspaceSection ActiveSection
    {
        get => _activeSection;
        set
        {
            if (SetProperty(ref _activeSection, value))
            {
                OnPropertyChanged(nameof(IsDownloadsSection));
                OnPropertyChanged(nameof(IsSchedulerSection));
                OnPropertyChanged(nameof(IsSiteGrabberSection));
                OnPropertyChanged(nameof(IsThemeStudioSection));
                OnPropertyChanged(nameof(IsSettingsSection));
            }
        }
    }

    public bool IsDownloadsSection => _activeSection == WorkspaceSection.Downloads;
    public bool IsSchedulerSection => _activeSection == WorkspaceSection.Scheduler;
    public bool IsSiteGrabberSection => _activeSection == WorkspaceSection.SiteGrabber;
    public bool IsThemeStudioSection => _activeSection == WorkspaceSection.ThemeStudio;
    public bool IsSettingsSection => _activeSection == WorkspaceSection.Settings;

    public bool IsTableView
    {
        get => _isTableView;
        set
        {
            if (SetProperty(ref _isTableView, value))
            {
                OnPropertyChanged(nameof(IsCardsView));
            }
        }
    }

    public bool IsCardsView => !_isTableView;

    public bool IsInspectorOpen
    {
        get => _isInspectorOpen;
        set => SetProperty(ref _isInspectorOpen, value);
    }

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value))
            {
                ApplyFilterAndSort();
            }
        }
    }

    public string GlobalSpeedText
    {
        get => _globalSpeedText;
        private set => SetProperty(ref _globalSpeedText, value);
    }

    public int ActiveCount
    {
        get => _activeCount;
        private set
        {
            if (SetProperty(ref _activeCount, value))
            {
                OnPropertyChanged(nameof(HasActiveDownloads));
            }
        }
    }

    public bool HasActiveDownloads => _activeCount > 0;

    public long GlobalSpeedLimitBytesPerSec
    {
        get => _globalSpeedLimitBytesPerSec;
        private set
        {
            if (SetProperty(ref _globalSpeedLimitBytesPerSec, value))
            {
                OnPropertyChanged(nameof(GlobalSpeedLimitLabel));
                OnPropertyChanged(nameof(IsGlobalSpeedLimited));
            }
        }
    }

    public bool IsGlobalSpeedLimited => _globalSpeedLimitBytesPerSec > 0;

    public string GlobalSpeedLimitLabel => _globalSpeedLimitBytesPerSec > 0
        ? $"Cap: {Formatters.FormatSpeed(_globalSpeedLimitBytesPerSec)}"
        : "Unlimited";

    public double ThemePosition
    {
        get => _themePosition;
        set
        {
            double clamped = Math.Clamp(value, 0.0, 1.0);
            if (SetProperty(ref _themePosition, clamped))
            {
                _themeService.SetPosition(clamped, persist: true);
                OnPropertyChanged(nameof(ThemePercentageLabel));
            }
        }
    }

    public string ThemePercentageLabel => $"{Math.Round(_themePosition * 100):F0}%";

    public string ThemePhaseLabel
    {
        get => _themePhaseLabel;
        private set => SetProperty(ref _themePhaseLabel, value);
    }

    public string BannerMessage
    {
        get => _bannerMessage;
        private set => SetProperty(ref _bannerMessage, value);
    }

    public bool HasBanner
    {
        get => _hasBanner;
        private set => SetProperty(ref _hasBanner, value);
    }

    public bool IsEmptyWorkspace => VisibleDownloads.Count == 0;

    public bool CanResumeSelected => _selectedDownload?.CanResume == true;
    public bool CanPauseSelected => _selectedDownload?.CanPause == true;
    public bool HasSelection => _selectedDownload is not null;

    public async Task LoadAsync()
    {
        Categories = await _categoriesRepo.GetAllAsync();
        Queues = await _queuesRepo.GetAllAsync();

        _categoryNames.Clear();
        foreach (Category cat in Categories)
        {
            _categoryNames[cat.Id] = cat.Name;
        }

        _queueNames.Clear();
        foreach (DownloadQueue q in Queues)
        {
            _queueNames[q.Id] = q.Name;
        }

        StatusFilters.Clear();
        StatusFilters.Add(new SidebarFilterItem { Kind = SidebarFilterKind.All, Title = "All Downloads", Glyph = "\uE896" });
        StatusFilters.Add(new SidebarFilterItem { Kind = SidebarFilterKind.Active, Title = "Active", Glyph = "\uE768" });
        StatusFilters.Add(new SidebarFilterItem { Kind = SidebarFilterKind.Completed, Title = "Completed", Glyph = "\uE73E" });
        StatusFilters.Add(new SidebarFilterItem { Kind = SidebarFilterKind.Unfinished, Title = "Unfinished", Glyph = "\uE769" });

        CategoryFilters.Clear();
        foreach (Category cat in Categories)
        {
            CategoryFilters.Add(new SidebarFilterItem
            {
                Kind = SidebarFilterKind.Category,
                EntityId = cat.Id,
                Title = cat.Name,
                Glyph = Formatters.GetCategoryGlyph(cat.Name)
            });
        }

        QueueFilters.Clear();
        foreach (DownloadQueue q in Queues)
        {
            QueueFilters.Add(new SidebarFilterItem
            {
                Kind = SidebarFilterKind.Queue,
                EntityId = q.Id,
                Title = q.Name,
                Glyph = "\uE902"
            });
        }

        IReadOnlyList<DownloadItem> persisted = await _downloadManager.GetAllDownloadsAsync();
        _itemsById.Clear();
        foreach (DownloadItem dl in persisted)
        {
            string catName = dl.CategoryId.HasValue && _categoryNames.TryGetValue(dl.CategoryId.Value, out string? cn)
                ? cn : "General";
            string qName = dl.QueueId.HasValue && _queueNames.TryGetValue(dl.QueueId.Value, out string? qn)
                ? qn : "Main Download Queue";

            _itemsById[dl.Id] = new DownloadItemViewModel(dl, catName, qName);
        }

        GlobalSpeedLimitBytesPerSec = _downloadManager.GlobalSpeedLimitBytesPerSec;
        SelectedFilter = StatusFilters.FirstOrDefault();
        UpdateCountsAndGlobalSpeed();
    }

    public async Task<DownloadItem> EnqueueFromDialogAsync(
        string url,
        DownloadRequestOptions options,
        bool startImmediately)
    {
        DownloadItem item = await _downloadManager.EnqueueDownloadAsync(url, options, startImmediately);
        UpsertDownloadItem(item);
        return item;
    }

    public void SortBy(DownloadSortField field)
    {
        if (_sortField == field)
        {
            _sortDescending = !_sortDescending;
        }
        else
        {
            _sortField = field;
            _sortDescending = field == DownloadSortField.DateAdded;
        }

        ApplyFilterAndSort();
    }

    public async Task ApplyGlobalSpeedLimitAsync(long bytesPerSec)
    {
        await _downloadManager.SetGlobalSpeedLimitAsync(bytesPerSec);
        GlobalSpeedLimitBytesPerSec = _downloadManager.GlobalSpeedLimitBytesPerSec;
    }

    public async Task ApplySelectedDownloadSpeedLimitAsync(long bytesPerSec)
    {
        if (_selectedDownload is null)
        {
            return;
        }

        await _downloadManager.SetDownloadSpeedLimitAsync(_selectedDownload.Id, bytesPerSec);
        DownloadItem? refreshed = await _downloadManager.GetDownloadAsync(_selectedDownload.Id);
        if (refreshed is not null)
        {
            _selectedDownload.UpdateFromModel(refreshed);
        }
    }

    public void ShowBanner(string message)
    {
        BannerMessage = message;
        HasBanner = !string.IsNullOrWhiteSpace(message);
    }

    [RelayCommand]
    private void DismissBanner()
    {
        HasBanner = false;
        BannerMessage = string.Empty;
    }

    [RelayCommand]
    private void ShowThemeStudio() => ActiveSection = WorkspaceSection.ThemeStudio;

    [RelayCommand]
    private void ShowSettings() => ActiveSection = WorkspaceSection.Settings;

    [RelayCommand]
    private void ShowScheduler() => ActiveSection = WorkspaceSection.Scheduler;

    [RelayCommand]
    private void ShowSiteGrabber() => ActiveSection = WorkspaceSection.SiteGrabber;

    [RelayCommand]
    private void ShowDownloads() => ActiveSection = WorkspaceSection.Downloads;

    public async Task RefreshCategoriesAndQueuesAsync()
    {
        Categories = await _categoriesRepo.GetAllAsync();
        Queues = await _queuesRepo.GetAllAsync();

        _categoryNames.Clear();
        foreach (Category cat in Categories) _categoryNames[cat.Id] = cat.Name;

        _queueNames.Clear();
        foreach (DownloadQueue q in Queues) _queueNames[q.Id] = q.Name;

        CategoryFilters.Clear();
        foreach (Category cat in Categories)
        {
            CategoryFilters.Add(new SidebarFilterItem
            {
                Kind = SidebarFilterKind.Category,
                EntityId = cat.Id,
                Title = cat.Name,
                Glyph = Formatters.GetCategoryGlyph(cat.Name)
            });
        }

        QueueFilters.Clear();
        foreach (DownloadQueue q in Queues)
        {
            QueueFilters.Add(new SidebarFilterItem
            {
                Kind = SidebarFilterKind.Queue,
                EntityId = q.Id,
                Title = q.Name,
                Glyph = "\uE902"
            });
        }

        foreach (DownloadItemViewModel vm in _itemsById.Values)
        {
            if (vm.CategoryId.HasValue && _categoryNames.TryGetValue(vm.CategoryId.Value, out string? cn))
                vm.CategoryName = cn;
            if (vm.QueueId.HasValue && _queueNames.TryGetValue(vm.QueueId.Value, out string? qn))
                vm.QueueName = qn;
        }

        GlobalSpeedLimitBytesPerSec = _downloadManager.GlobalSpeedLimitBytesPerSec;
        UpdateCountsAndGlobalSpeed();
    }

    public ForrestExportPackage BuildExportPackage(bool selectedOnly)
    {
        IEnumerable<DownloadItemViewModel> source = selectedOnly && _selectedDownload is not null
            ? [_selectedDownload]
            : VisibleDownloads;

        List<TransferDownloadEntry> entries = source.Select(vm => new TransferDownloadEntry
        {
            Url = vm.Url,
            FileName = vm.FileName,
            Referer = vm.Model.Referer,
            UserAgent = vm.Model.UserAgent,
            Description = vm.Description,
            CategoryName = vm.CategoryName,
            QueueName = vm.QueueName,
            SaveDirectory = vm.SaveDirectory,
            MaxConnections = vm.Model.MaxConnections,
            ExpectedSha256 = vm.Model.ExpectedSha256
        }).ToList();

        return new ForrestExportPackage
        {
            Categories = Categories,
            Queues = Queues,
            Entries = entries
        };
    }

    public async Task<int> ImportTransferEntriesAsync(IReadOnlyList<TransferDownloadEntry> entries, bool startImmediately = false)
    {
        int imported = 0;
        foreach (TransferDownloadEntry entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Url)) continue;

            Dictionary<string, string>? cookies = null;
            if (!string.IsNullOrWhiteSpace(entry.CookieHeader))
            {
                cookies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string pair in entry.CookieHeader.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    int eq = pair.IndexOf('=');
                    if (eq > 0) cookies[pair[..eq].Trim()] = pair[(eq + 1)..].Trim();
                }
            }

            long? catId = !string.IsNullOrWhiteSpace(entry.CategoryName)
                ? Categories.FirstOrDefault(c => string.Equals(c.Name, entry.CategoryName, StringComparison.OrdinalIgnoreCase))?.Id
                : null;
            long? qId = !string.IsNullOrWhiteSpace(entry.QueueName)
                ? Queues.FirstOrDefault(q => string.Equals(q.Name, entry.QueueName, StringComparison.OrdinalIgnoreCase))?.Id
                : null;

            var opts = new DownloadRequestOptions
            {
                PreferredFileName = entry.FileName,
                Referer = entry.Referer,
                Cookies = cookies,
                UserAgent = entry.UserAgent,
                BasicAuthUsername = entry.Username,
                BasicAuthPassword = entry.Password,
                Description = entry.Description,
                SaveDirectory = entry.SaveDirectory,
                MaxConnections = entry.MaxConnections,
                ExpectedSha256 = entry.ExpectedSha256,
                CategoryId = catId,
                QueueId = qId
            };

            try
            {
                await EnqueueFromDialogAsync(entry.Url, opts, startImmediately);
                imported++;
            }
            catch
            {
                // Skip unreachable entries while continuing import batch
            }
        }

        return imported;
    }

    [RelayCommand]
    private void ToggleViewMode() => IsTableView = !IsTableView;

    [RelayCommand]
    private void ToggleInspector() => IsInspectorOpen = !IsInspectorOpen;

    [RelayCommand]
    private async Task ResumeSelectedAsync()
    {
        if (_selectedDownload is null) return;
        await _downloadManager.ResumeDownloadAsync(_selectedDownload.Id);
    }

    [RelayCommand]
    private async Task PauseSelectedAsync()
    {
        if (_selectedDownload is null) return;
        await _downloadManager.PauseDownloadAsync(_selectedDownload.Id);
    }

    [RelayCommand]
    private async Task StopAllAsync()
    {
        List<DownloadItemViewModel> active = _itemsById.Values.Where(d => d.CanPause).ToList();
        foreach (DownloadItemViewModel item in active)
        {
            await _downloadManager.PauseDownloadAsync(item.Id);
        }
    }

    public async Task DeleteDownloadAsync(DownloadItemViewModel item, bool deleteFromDisk)
    {
        await _downloadManager.DeleteDownloadAsync(item.Id, deleteFromDisk);
        _itemsById.Remove(item.Id);
        VisibleDownloads.Remove(item);
        if (ReferenceEquals(SelectedDownload, item))
        {
            SelectedDownload = VisibleDownloads.FirstOrDefault();
        }
        UpdateCountsAndGlobalSpeed();
        OnPropertyChanged(nameof(IsEmptyWorkspace));
    }

    [RelayCommand]
    private void OpenSelectedFile()
    {
        if (_selectedDownload is null || !File.Exists(_selectedDownload.FullFilePath))
        {
            return;
        }

        Process.Start(new ProcessStartInfo(_selectedDownload.FullFilePath) { UseShellExecute = true });
    }

    [RelayCommand]
    private void OpenSelectedFolder()
    {
        if (_selectedDownload is null)
        {
            return;
        }

        string path = File.Exists(_selectedDownload.FullFilePath)
            ? _selectedDownload.FullFilePath
            : _selectedDownload.SaveDirectory;

        if (File.Exists(path))
        {
            Process.Start("explorer.exe", $"/select,\"{path}\"");
        }
        else if (Directory.Exists(_selectedDownload.SaveDirectory))
        {
            Process.Start("explorer.exe", $"\"{_selectedDownload.SaveDirectory}\"");
        }
    }

    [RelayCommand]
    private async Task StartQueueAsync(long queueId)
    {
        await _scheduler.StartQueueAsync(queueId);
        UpdateQueueActiveIndicators();
    }

    [RelayCommand]
    private async Task StopQueueAsync(long queueId)
    {
        await _scheduler.StopQueueAsync(queueId);
        UpdateQueueActiveIndicators();
    }

    private void UpsertDownloadItem(DownloadItem item)
    {
        string catName = item.CategoryId.HasValue && _categoryNames.TryGetValue(item.CategoryId.Value, out string? cn)
            ? cn : "General";
        string qName = item.QueueId.HasValue && _queueNames.TryGetValue(item.QueueId.Value, out string? qn)
            ? qn : "Main Download Queue";

        if (_itemsById.TryGetValue(item.Id, out DownloadItemViewModel? existing))
        {
            existing.UpdateFromModel(item);
        }
        else
        {
            var vm = new DownloadItemViewModel(item, catName, qName);
            _itemsById[item.Id] = vm;
            ApplyFilterAndSort();
            SelectedDownload = vm;
        }

        UpdateCountsAndGlobalSpeed();
    }

    private async Task LoadPersistedSegmentsIfNeededAsync(DownloadItemViewModel vm)
    {
        if (vm.Segments.Count > 0)
        {
            return;
        }

        IReadOnlyList<DownloadSegment> segs = await _downloadManager.GetSegmentsAsync(vm.Id);
        if (segs.Count > 0)
        {
            _dispatcher.TryEnqueue(() =>
            {
                vm.UpdateFromModel(vm.Model, segs);
                if (ReferenceEquals(SelectedDownload, vm))
                {
                    ProgressTickForInspector?.Invoke(this, vm);
                }
            });
        }
    }

    private void OnDownloadProgressChanged(object? sender, DownloadProgressSnapshot snapshot)
    {
        _dispatcher.TryEnqueue(() =>
        {
            if (_disposed) return;

            if (_itemsById.TryGetValue(snapshot.DownloadId, out DownloadItemViewModel? vm))
            {
                vm.ApplyProgress(snapshot);
                UpdateCountsAndGlobalSpeed();

                if (ReferenceEquals(SelectedDownload, vm))
                {
                    ProgressTickForInspector?.Invoke(this, vm);
                }
            }
        });
    }

    private void OnDownloadStateChanged(object? sender, DownloadStateChangedEventArgs args)
    {
        _dispatcher.TryEnqueue(async () =>
        {
            if (_disposed) return;

            if (_itemsById.TryGetValue(args.DownloadId, out DownloadItemViewModel? vm))
            {
                vm.ApplyStateChange(args);
                if (args.NewStatus is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Paused)
                {
                    DownloadItem? fresh = await _downloadManager.GetDownloadAsync(args.DownloadId);
                    IReadOnlyList<DownloadSegment> segs = await _downloadManager.GetSegmentsAsync(args.DownloadId);
                    if (fresh is not null)
                    {
                        vm.UpdateFromModel(fresh, segs);
                    }
                }
            }
            else
            {
                DownloadItem? fresh = await _downloadManager.GetDownloadAsync(args.DownloadId);
                if (fresh is not null)
                {
                    UpsertDownloadItem(fresh);
                }
            }

            ApplyFilterAndSort();
            UpdateCountsAndGlobalSpeed();
            RaiseSelectionCommandStates();

            if (_selectedDownload is not null && _selectedDownload.Id == args.DownloadId)
            {
                ProgressTickForInspector?.Invoke(this, _selectedDownload);
            }
        });
    }

    private void OnThemeChanged(object? sender, ForestThemePalette palette)
    {
        _dispatcher.TryEnqueue(() =>
        {
            if (_disposed) return;
            _themePosition = palette.Position;
            OnPropertyChanged(nameof(ThemePosition));
            OnPropertyChanged(nameof(ThemePercentageLabel));
            ThemePhaseLabel = palette.PhaseLabel;
        });
    }

    private void ApplyFilterAndSort()
    {
        IEnumerable<DownloadItemViewModel> query = _itemsById.Values;

        if (_selectedFilter is not null)
        {
            query = _selectedFilter.Kind switch
            {
                SidebarFilterKind.Active => query.Where(d => d.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Queued),
                SidebarFilterKind.Completed => query.Where(d => d.Status == DownloadStatus.Completed),
                SidebarFilterKind.Unfinished => query.Where(d => d.Status is DownloadStatus.Paused or DownloadStatus.Failed or DownloadStatus.Queued or DownloadStatus.Cancelled),
                SidebarFilterKind.Category => query.Where(d => d.CategoryId == _selectedFilter.EntityId),
                SidebarFilterKind.Queue => query.Where(d => d.QueueId == _selectedFilter.EntityId),
                _ => query
            };
        }

        if (!string.IsNullOrWhiteSpace(_searchQuery))
        {
            string term = _searchQuery.Trim();
            query = query.Where(d =>
                d.FileName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                d.Url.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(d.Description) && d.Description.Contains(term, StringComparison.OrdinalIgnoreCase)));
        }

        query = (_sortField, _sortDescending) switch
        {
            (DownloadSortField.Name, false) => query.OrderBy(d => d.FileName, StringComparer.OrdinalIgnoreCase),
            (DownloadSortField.Name, true) => query.OrderByDescending(d => d.FileName, StringComparer.OrdinalIgnoreCase),
            (DownloadSortField.Size, false) => query.OrderBy(d => d.TotalBytes ?? d.DownloadedBytes),
            (DownloadSortField.Size, true) => query.OrderByDescending(d => d.TotalBytes ?? d.DownloadedBytes),
            (DownloadSortField.Progress, false) => query.OrderBy(d => d.ProgressPercentage),
            (DownloadSortField.Progress, true) => query.OrderByDescending(d => d.ProgressPercentage),
            (DownloadSortField.Speed, false) => query.OrderBy(d => d.SpeedBytesPerSec),
            (DownloadSortField.Speed, true) => query.OrderByDescending(d => d.SpeedBytesPerSec),
            (DownloadSortField.Category, false) => query.OrderBy(d => d.CategoryName, StringComparer.OrdinalIgnoreCase),
            (DownloadSortField.Category, true) => query.OrderByDescending(d => d.CategoryName, StringComparer.OrdinalIgnoreCase),
            (DownloadSortField.DateAdded, false) => query.OrderBy(d => d.CreatedAtUtc),
            _ => query.OrderByDescending(d => d.CreatedAtUtc)
        };

        List<DownloadItemViewModel> sorted = query.ToList();

        VisibleDownloads.Clear();
        foreach (DownloadItemViewModel vm in sorted)
        {
            VisibleDownloads.Add(vm);
        }

        OnPropertyChanged(nameof(IsEmptyWorkspace));
    }

    private void UpdateCountsAndGlobalSpeed()
    {
        int total = _itemsById.Count;
        int active = _itemsById.Values.Count(d => d.Status is DownloadStatus.Downloading or DownloadStatus.Probing);
        int completed = _itemsById.Values.Count(d => d.Status == DownloadStatus.Completed);
        int unfinished = _itemsById.Values.Count(d => d.Status is DownloadStatus.Paused or DownloadStatus.Failed or DownloadStatus.Queued or DownloadStatus.Cancelled);

        foreach (SidebarFilterItem f in StatusFilters)
        {
            f.Count = f.Kind switch
            {
                SidebarFilterKind.All => total,
                SidebarFilterKind.Active => active,
                SidebarFilterKind.Completed => completed,
                SidebarFilterKind.Unfinished => unfinished,
                _ => 0
            };
        }

        foreach (SidebarFilterItem f in CategoryFilters)
        {
            f.Count = _itemsById.Values.Count(d => d.CategoryId == f.EntityId);
        }

        foreach (SidebarFilterItem f in QueueFilters)
        {
            f.Count = _itemsById.Values.Count(d => d.QueueId == f.EntityId);
        }

        UpdateQueueActiveIndicators();

        double combinedSpeed = _itemsById.Values
            .Where(d => d.Status == DownloadStatus.Downloading)
            .Sum(d => d.SpeedBytesPerSec);

        ActiveCount = active;
        GlobalSpeedText = Formatters.FormatSpeed(combinedSpeed);
    }

    private void UpdateQueueActiveIndicators()
    {
        foreach (SidebarFilterItem f in QueueFilters)
        {
            f.IsQueueActive = _itemsById.Values.Any(d =>
                d.QueueId == f.EntityId && d.Status is DownloadStatus.Downloading or DownloadStatus.Probing);
        }
    }

    private void RaiseSelectionCommandStates()
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(CanResumeSelected));
        OnPropertyChanged(nameof(CanPauseSelected));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _downloadManager.ProgressChanged -= OnDownloadProgressChanged;
        _downloadManager.StateChanged -= OnDownloadStateChanged;
        _themeService.ThemeChanged -= OnThemeChanged;
    }
}
