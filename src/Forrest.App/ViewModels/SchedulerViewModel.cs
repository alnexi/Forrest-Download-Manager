using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Forrest.Core.Engine;
using Forrest.Core.Models;
using Forrest.Core.Persistence;
using Forrest.Core.Scheduling;

namespace Forrest.App.ViewModels;

public sealed partial class SchedulerViewModel : ObservableObject
{
    private readonly IQueueRepository _queueRepo;
    private readonly IDownloadRepository _downloadRepo;
    private readonly QueueSchedulerService _scheduler;

    private DownloadQueue? _selectedQueue;
    private DownloadItemViewModel? _selectedQueueDownload;
    private int _maxConcurrentDownloads = 4;
    private bool _isScheduleEnabled = true;
    private TimeSpan _startTime = new(2, 0, 0);
    private bool _hasStopTime;
    private TimeSpan _stopTime = new(6, 0, 0);
    private bool _sun = true, _mon = true, _tue = true, _wed = true, _thu = true, _fri = true, _sat = true;
    private PostCompletionAction _postCompletionAction = PostCompletionAction.None;
    private string _customCommand = string.Empty;
    private string _newQueueName = string.Empty;
    private string _statusMessage = string.Empty;

    public SchedulerViewModel(
        IQueueRepository queueRepo,
        IDownloadRepository downloadRepo,
        QueueSchedulerService scheduler)
    {
        _queueRepo = queueRepo;
        _downloadRepo = downloadRepo;
        _scheduler = scheduler;
    }

    public ObservableCollection<DownloadQueue> Queues { get; } = [];
    public ObservableCollection<DownloadItemViewModel> QueueDownloads { get; } = [];

    public IReadOnlyList<PostCompletionAction> PostCompletionActions { get; } =
    [
        PostCompletionAction.None,
        PostCompletionAction.ExitApplication,
        PostCompletionAction.Shutdown,
        PostCompletionAction.Sleep,
        PostCompletionAction.Hibernate,
        PostCompletionAction.RunCustomCommand
    ];

    public DownloadQueue? SelectedQueue
    {
        get => _selectedQueue;
        set
        {
            if (SetProperty(ref _selectedQueue, value))
            {
                OnPropertyChanged(nameof(HasSelectedQueue));
                OnPropertyChanged(nameof(CanDeleteSelectedQueue));
                OnPropertyChanged(nameof(IsSyncQueue));
                _ = LoadSelectedQueueDetailsAsync();
            }
        }
    }

    public DownloadItemViewModel? SelectedQueueDownload
    {
        get => _selectedQueueDownload;
        set
        {
            if (SetProperty(ref _selectedQueueDownload, value))
            {
                OnPropertyChanged(nameof(HasSelectedQueueDownload));
            }
        }
    }

    public bool HasSelectedQueue => _selectedQueue is not null;
    public bool CanDeleteSelectedQueue => _selectedQueue is not null && !_selectedQueue.IsMainQueue &&
        !string.Equals(_selectedQueue.Name, "Synchronization Queue", StringComparison.OrdinalIgnoreCase);
    public bool IsSyncQueue => _selectedQueue is not null &&
        string.Equals(_selectedQueue.Name, "Synchronization Queue", StringComparison.OrdinalIgnoreCase);
    public bool HasSelectedQueueDownload => _selectedQueueDownload is not null;

    public int MaxConcurrentDownloads
    {
        get => _maxConcurrentDownloads;
        set => SetProperty(ref _maxConcurrentDownloads, Math.Clamp(value, 1, 16));
    }

    public bool IsScheduleEnabled
    {
        get => _isScheduleEnabled;
        set => SetProperty(ref _isScheduleEnabled, value);
    }

    public TimeSpan StartTime
    {
        get => _startTime;
        set => SetProperty(ref _startTime, value);
    }

    public bool HasStopTime
    {
        get => _hasStopTime;
        set => SetProperty(ref _hasStopTime, value);
    }

    public TimeSpan StopTime
    {
        get => _stopTime;
        set => SetProperty(ref _stopTime, value);
    }

    public bool Sun { get => _sun; set => SetProperty(ref _sun, value); }
    public bool Mon { get => _mon; set => SetProperty(ref _mon, value); }
    public bool Tue { get => _tue; set => SetProperty(ref _tue, value); }
    public bool Wed { get => _wed; set => SetProperty(ref _wed, value); }
    public bool Thu { get => _thu; set => SetProperty(ref _thu, value); }
    public bool Fri { get => _fri; set => SetProperty(ref _fri, value); }
    public bool Sat { get => _sat; set => SetProperty(ref _sat, value); }

    public PostCompletionAction PostCompletionAction
    {
        get => _postCompletionAction;
        set
        {
            if (SetProperty(ref _postCompletionAction, value))
            {
                OnPropertyChanged(nameof(IsCustomCommandSelected));
            }
        }
    }

    public bool IsCustomCommandSelected => _postCompletionAction == PostCompletionAction.RunCustomCommand;

    public string CustomCommand
    {
        get => _customCommand;
        set => SetProperty(ref _customCommand, value);
    }

    public string NewQueueName
    {
        get => _newQueueName;
        set => SetProperty(ref _newQueueName, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public async Task LoadAsync()
    {
        long? prevId = _selectedQueue?.Id;
        IReadOnlyList<DownloadQueue> all = await _queueRepo.GetAllAsync();
        Queues.Clear();
        foreach (DownloadQueue q in all)
        {
            Queues.Add(q);
        }

        SelectedQueue = prevId.HasValue
            ? Queues.FirstOrDefault(q => q.Id == prevId.Value) ?? Queues.FirstOrDefault()
            : Queues.FirstOrDefault();
    }

    private async Task LoadSelectedQueueDetailsAsync()
    {
        QueueDownloads.Clear();
        if (_selectedQueue is null) return;

        MaxConcurrentDownloads = _selectedQueue.MaxConcurrentDownloads;
        IsScheduleEnabled = _selectedQueue.IsEnabled;

        if (!string.IsNullOrWhiteSpace(_selectedQueue.StartTimeUtc) &&
            TimeSpan.TryParse(_selectedQueue.StartTimeUtc, CultureInfo.InvariantCulture, out TimeSpan st))
        {
            StartTime = st;
        }
        else
        {
            StartTime = new TimeSpan(2, 0, 0);
        }

        if (!string.IsNullOrWhiteSpace(_selectedQueue.StopTimeUtc) &&
            TimeSpan.TryParse(_selectedQueue.StopTimeUtc, CultureInfo.InvariantCulture, out TimeSpan et))
        {
            HasStopTime = true;
            StopTime = et;
        }
        else
        {
            HasStopTime = false;
            StopTime = new TimeSpan(6, 0, 0);
        }

        int mask = _selectedQueue.DaysOfWeekMask;
        Sun = (mask & (1 << 0)) != 0;
        Mon = (mask & (1 << 1)) != 0;
        Tue = (mask & (1 << 2)) != 0;
        Wed = (mask & (1 << 3)) != 0;
        Thu = (mask & (1 << 4)) != 0;
        Fri = (mask & (1 << 5)) != 0;
        Sat = (mask & (1 << 6)) != 0;

        PostCompletionAction = _selectedQueue.PostCompletionAction;

        IReadOnlyList<DownloadItem> all = await _downloadRepo.GetAllAsync();
        foreach (DownloadItem dl in all.Where(d => d.QueueId == _selectedQueue.Id)
            .OrderBy(d => d.SortOrder)
            .ThenBy(d => d.CreatedAtUtc))
        {
            QueueDownloads.Add(new DownloadItemViewModel(dl, string.Empty, _selectedQueue.Name));
        }
    }

    [RelayCommand]
    private async Task CreateQueueAsync()
    {
        if (string.IsNullOrWhiteSpace(_newQueueName)) return;

        DownloadQueue created = await _queueRepo.AddAsync(new DownloadQueue
        {
            Name = _newQueueName.Trim(),
            MaxConcurrentDownloads = 4,
            DaysOfWeekMask = 127,
            IsEnabled = true
        });
        NewQueueName = string.Empty;
        await LoadAsync();
        SelectedQueue = Queues.FirstOrDefault(q => q.Id == created.Id);
        StatusMessage = $"Created queue '{created.Name}'.";
    }

    [RelayCommand]
    private async Task DeleteSelectedQueueAsync()
    {
        if (_selectedQueue is null || !CanDeleteSelectedQueue) return;

        string name = _selectedQueue.Name;
        await _queueRepo.DeleteAsync(_selectedQueue.Id);
        await LoadAsync();
        StatusMessage = $"Deleted queue '{name}'.";
    }

    [RelayCommand]
    private async Task SaveScheduleAsync()
    {
        if (_selectedQueue is null) return;

        int mask = (Sun ? 1 : 0)
            | (Mon ? 1 << 1 : 0)
            | (Tue ? 1 << 2 : 0)
            | (Wed ? 1 << 3 : 0)
            | (Thu ? 1 << 4 : 0)
            | (Fri ? 1 << 5 : 0)
            | (Sat ? 1 << 6 : 0);

        _selectedQueue.MaxConcurrentDownloads = MaxConcurrentDownloads;
        _selectedQueue.IsEnabled = IsScheduleEnabled;
        _selectedQueue.StartTimeUtc = StartTime.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
        _selectedQueue.StopTimeUtc = HasStopTime ? StopTime.ToString(@"hh\:mm", CultureInfo.InvariantCulture) : null;
        _selectedQueue.DaysOfWeekMask = mask;
        _selectedQueue.PostCompletionAction = PostCompletionAction;

        await _queueRepo.UpdateAsync(_selectedQueue);
        _scheduler.SetQueueCustomCommand(_selectedQueue.Id, IsCustomCommandSelected ? CustomCommand : null);
        StatusMessage = $"Saved schedule settings for '{_selectedQueue.Name}'.";
    }

    [RelayCommand]
    private async Task StartQueueAsync()
    {
        if (_selectedQueue is null) return;
        await _scheduler.StartQueueAsync(_selectedQueue.Id);
        StatusMessage = $"Started '{_selectedQueue.Name}'.";
        await LoadSelectedQueueDetailsAsync();
    }

    [RelayCommand]
    private async Task StopQueueAsync()
    {
        if (_selectedQueue is null) return;
        await _scheduler.StopQueueAsync(_selectedQueue.Id);
        StatusMessage = $"Stopped '{_selectedQueue.Name}'.";
        await LoadSelectedQueueDetailsAsync();
    }

    [RelayCommand]
    private async Task SyncNowAsync()
    {
        if (_selectedQueue is null) return;
        SynchronizationRunResult result = await _scheduler.RunSynchronizationQueueAsync(_selectedQueue.Id, waitForCompletion: false);
        StatusMessage = $"Sync checked {result.CheckedCount}: {result.UpdatedCount} updated, {result.SkippedCount} unchanged.";
        await LoadSelectedQueueDetailsAsync();
    }

    [RelayCommand]
    private async Task MoveUpAsync()
    {
        if (_selectedQueue is null || _selectedQueueDownload is null) return;
        int idx = QueueDownloads.IndexOf(_selectedQueueDownload);
        if (idx <= 0) return;

        QueueDownloads.Move(idx, idx - 1);
        await _scheduler.ReorderQueueAsync(_selectedQueue.Id, QueueDownloads.Select(d => d.Id).ToList());
    }

    [RelayCommand]
    private async Task MoveDownAsync()
    {
        if (_selectedQueue is null || _selectedQueueDownload is null) return;
        int idx = QueueDownloads.IndexOf(_selectedQueueDownload);
        if (idx < 0 || idx >= QueueDownloads.Count - 1) return;

        QueueDownloads.Move(idx, idx + 1);
        await _scheduler.ReorderQueueAsync(_selectedQueue.Id, QueueDownloads.Select(d => d.Id).ToList());
    }

    [RelayCommand]
    private async Task RemoveFromQueueAsync()
    {
        if (_selectedQueueDownload is null) return;
        await _scheduler.RemoveFromQueueAsync(_selectedQueueDownload.Id);
        QueueDownloads.Remove(_selectedQueueDownload);
    }
}
