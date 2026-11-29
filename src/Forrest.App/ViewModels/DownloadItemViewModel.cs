using CommunityToolkit.Mvvm.ComponentModel;
using Forrest.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Forrest.App.ViewModels;

/// <summary>
/// Reactive presentation model wrapping a persistent DownloadItem and live engine telemetry.
/// </summary>
public sealed class DownloadItemViewModel : ObservableObject
{
    private readonly List<double> _speedHistory = [];
    private DownloadItem _item;
    private double _speedBytesPerSec;
    private TimeSpan? _eta;
    private int _activeConnections;
    private IReadOnlyList<SegmentProgressSnapshot> _segments = Array.Empty<SegmentProgressSnapshot>();
    private string _categoryName;
    private string _queueName;
    private bool _isSelected;

    public DownloadItemViewModel(DownloadItem item, string categoryName, string queueName)
    {
        _item = item ?? throw new ArgumentNullException(nameof(item));
        _categoryName = categoryName;
        _queueName = queueName;
    }

    public Guid Id => _item.Id;
    public DownloadItem Model => _item;

    public string FileName => _item.FileName;
    public string Url => _item.Url;
    public string FinalUrl => _item.FinalUrl ?? _item.Url;
    public string SaveDirectory => _item.SaveDirectory;
    public string FullFilePath => Path.Combine(_item.SaveDirectory, _item.FileName);
    public long? CategoryId => _item.CategoryId;
    public long? QueueId => _item.QueueId;
    public DownloadStatus Status => _item.Status;
    public string StatusLabel => Formatters.GetStatusLabel(_item.Status);
    public long? TotalBytes => _item.TotalBytes;
    public long DownloadedBytes => _item.DownloadedBytes;
    public bool SupportsResume => _item.SupportsResume;
    public string ResumeLabel => _item.SupportsResume ? "Yes" : "No";
    public string? Description => _item.Description;
    public string? ErrorMessage => _item.ErrorMessage;
    public bool HasError => !string.IsNullOrWhiteSpace(_item.ErrorMessage);
    public long? SpeedLimitBytesPerSec => _item.SpeedLimitBytesPerSec;
    public DateTimeOffset CreatedAtUtc => _item.CreatedAtUtc;
    public string CreatedAtText => _item.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    public string CategoryName
    {
        get => _categoryName;
        set
        {
            if (SetProperty(ref _categoryName, value))
            {
                OnPropertyChanged(nameof(FileTypeGlyph));
            }
        }
    }

    public string QueueName
    {
        get => _queueName;
        set => SetProperty(ref _queueName, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public string FileTypeGlyph => Formatters.GetCategoryGlyph(_categoryName);

    public double ProgressPercentage
    {
        get
        {
            if (_item.Status == DownloadStatus.Completed) return 100.0;
            if (_item.TotalBytes is > 0)
            {
                return Math.Clamp(_item.DownloadedBytes * 100.0 / _item.TotalBytes.Value, 0.0, 100.0);
            }
            return 0.0;
        }
    }

    public string ProgressText => _item.TotalBytes is > 0
        ? $"{ProgressPercentage:F1}%"
        : (_item.Status == DownloadStatus.Completed ? "100%" : "--");

    public string SizeSummaryText => _item.TotalBytes is > 0
        ? $"{Formatters.FormatBytes(_item.DownloadedBytes)} / {Formatters.FormatBytes(_item.TotalBytes.Value)}"
        : Formatters.FormatBytes(_item.DownloadedBytes);

    public string TotalSizeText => _item.TotalBytes is > 0
        ? Formatters.FormatBytes(_item.TotalBytes.Value)
        : "Unknown";

    public double SpeedBytesPerSec => _speedBytesPerSec;

    public string SpeedText => _item.Status == DownloadStatus.Downloading
        ? Formatters.FormatSpeed(_speedBytesPerSec)
        : "--";

    public string EtaText => _item.Status == DownloadStatus.Downloading
        ? Formatters.FormatEta(_eta)
        : "--";

    public int ActiveConnections => _activeConnections;

    public string ConnectionsText => _item.Status == DownloadStatus.Downloading
        ? $"{Math.Max(1, _activeConnections)} / {_item.MaxConnections}"
        : $"{_item.MaxConnections} max";

    public bool CanResume => _item.Status is DownloadStatus.Paused or DownloadStatus.Failed or DownloadStatus.Queued;
    public bool CanPause => _item.Status is DownloadStatus.Downloading or DownloadStatus.Probing;
    public bool IsActive => _item.Status is DownloadStatus.Downloading or DownloadStatus.Probing;

    public string Sha256StatusText
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_item.ExpectedSha256) && !string.IsNullOrWhiteSpace(_item.ComputedSha256))
            {
                return string.Equals(_item.ExpectedSha256.Trim(), _item.ComputedSha256, StringComparison.OrdinalIgnoreCase)
                    ? "Verified"
                    : "Mismatch";
            }

            if (!string.IsNullOrWhiteSpace(_item.ComputedSha256))
            {
                return "Computed";
            }

            return "Not Checked";
        }
    }

    public Brush StatusBrush
    {
        get
        {
            ResourceDictionary? res = Application.Current?.Resources;
            string key = _item.Status switch
            {
                DownloadStatus.Completed => "GlassSuccessBrush",
                DownloadStatus.Downloading or DownloadStatus.Probing => "GlassAccentBrush",
                DownloadStatus.Paused or DownloadStatus.Queued => "GlassWarningBrush",
                DownloadStatus.Failed or DownloadStatus.Cancelled => "GlassDangerBrush",
                _ => "GlassTextMutedBrush"
            };

            if (res is not null && res.TryGetValue(key, out object? val) && val is Brush b)
            {
                return b;
            }

            return new SolidColorBrush(Color.FromArgb(255, 56, 224, 178));
        }
    }

    public IReadOnlyList<double> SpeedHistory => _speedHistory;
    public IReadOnlyList<SegmentProgressSnapshot> Segments => _segments;

    public void UpdateFromModel(DownloadItem updated, IReadOnlyList<DownloadSegment>? persistedSegments = null)
    {
        _item = updated;
        if (persistedSegments is not null)
        {
            _segments = persistedSegments.Select(s => new SegmentProgressSnapshot(
                s.SegmentIndex,
                s.StartByte,
                s.EndByte,
                s.DownloadedBytes,
                s.Status)).ToList();
        }

        if (_item.Status != DownloadStatus.Downloading)
        {
            _speedBytesPerSec = 0;
            _eta = null;
            _activeConnections = 0;
        }

        RaiseAllTelemetryProperties();
    }

    public void ApplyProgress(DownloadProgressSnapshot snapshot)
    {
        _item.Status = snapshot.Status;
        _item.DownloadedBytes = snapshot.DownloadedBytes;
        _item.TotalBytes = snapshot.TotalBytes;
        _speedBytesPerSec = snapshot.SpeedBytesPerSec;
        _eta = snapshot.EstimatedTimeRemaining;
        _activeConnections = snapshot.ActiveConnections;
        _segments = snapshot.Segments;

        if (snapshot.Status == DownloadStatus.Downloading)
        {
            _speedHistory.Add(snapshot.SpeedBytesPerSec);
            if (_speedHistory.Count > 120)
            {
                _speedHistory.RemoveAt(0);
            }
        }
        else if (snapshot.Status is DownloadStatus.Completed or DownloadStatus.Paused or DownloadStatus.Failed or DownloadStatus.Cancelled)
        {
            _speedBytesPerSec = 0;
            _eta = null;
            _activeConnections = 0;
        }

        RaiseAllTelemetryProperties();
    }

    public void ApplyStateChange(DownloadStateChangedEventArgs args)
    {
        _item.Status = args.NewStatus;
        if (args.ErrorMessage is not null)
        {
            _item.ErrorMessage = args.ErrorMessage;
        }

        if (args.NewStatus != DownloadStatus.Downloading)
        {
            _speedBytesPerSec = 0;
            _eta = null;
            _activeConnections = 0;
        }

        RaiseAllTelemetryProperties();
    }

    private void RaiseAllTelemetryProperties()
    {
        OnPropertyChanged(nameof(FileName));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(StatusBrush));
        OnPropertyChanged(nameof(TotalBytes));
        OnPropertyChanged(nameof(DownloadedBytes));
        OnPropertyChanged(nameof(ProgressPercentage));
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(SizeSummaryText));
        OnPropertyChanged(nameof(TotalSizeText));
        OnPropertyChanged(nameof(SpeedBytesPerSec));
        OnPropertyChanged(nameof(SpeedText));
        OnPropertyChanged(nameof(EtaText));
        OnPropertyChanged(nameof(ActiveConnections));
        OnPropertyChanged(nameof(ConnectionsText));
        OnPropertyChanged(nameof(CanResume));
        OnPropertyChanged(nameof(CanPause));
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(Sha256StatusText));
        OnPropertyChanged(nameof(ErrorMessage));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(SpeedLimitBytesPerSec));
        OnPropertyChanged(nameof(Segments));
        OnPropertyChanged(nameof(SpeedHistory));
    }
}
