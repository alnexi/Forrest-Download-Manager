using CommunityToolkit.Mvvm.ComponentModel;
using Forrest.Core.Models;
using Forrest.Core.Streaming;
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
    private int? _streamCompletedSegments;
    private int? _streamTotalSegments;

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
            if (_streamTotalSegments is > 0)
            {
                return Math.Clamp(_streamCompletedSegments.GetValueOrDefault() * 100.0 / _streamTotalSegments.Value, 0.0, 100.0);
            }
            return 0.0;
        }
    }

    public string ProgressText => _item.TotalBytes is > 0 || _streamTotalSegments is > 0
        ? $"{ProgressPercentage:F1}%"
        : (_item.Status == DownloadStatus.Completed ? "100%" : "--");

    public string SizeSummaryText
    {
        get
        {
            if (_item.TotalBytes is > 0)
            {
                return $"{Formatters.FormatBytes(_item.DownloadedBytes)} / {Formatters.FormatBytes(_item.TotalBytes.Value)}";
            }

            if (_streamTotalSegments is > 0 && _item.Status == DownloadStatus.Downloading)
            {
                return $"{_streamCompletedSegments.GetValueOrDefault()}/{_streamTotalSegments.Value} segs • {Formatters.FormatBytes(_item.DownloadedBytes)}";
            }

            return Formatters.FormatBytes(_item.DownloadedBytes);
        }
    }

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
    public bool IsCompleted => _item.Status == DownloadStatus.Completed;
    public bool IsFailed => _item.Status is DownloadStatus.Failed or DownloadStatus.Cancelled;
    public bool IsStandardStatus => !IsCompleted && !IsFailed;

    public string CardMetadataLine
    {
        get
        {
            string sizeLabel = _item.TotalBytes is > 0
                ? $"{Formatters.FormatBytes(_item.DownloadedBytes)} of {Formatters.FormatBytes(_item.TotalBytes.Value)}"
                : SizeSummaryText;

            if (_item.Status == DownloadStatus.Downloading)
            {
                int conns = Math.Max(1, _activeConnections);
                string connLabel = conns == 1 ? "1 connection" : $"{conns} connections";
                string etaPart = _eta.HasValue ? $"{Formatters.FormatEta(_eta)} left" : "-- left";
                return $"{sizeLabel}  ·  {SpeedText}  ·  {etaPart}  ·  {connLabel}";
            }

            if (_item.Status == DownloadStatus.Completed)
            {
                string finalSize = _item.TotalBytes is > 0
                    ? Formatters.FormatBytes(_item.TotalBytes.Value)
                    : Formatters.FormatBytes(_item.DownloadedBytes);
                return $"{finalSize}  ·  {CreatedAtText}";
            }

            if (IsFailed && !string.IsNullOrWhiteSpace(_item.ErrorMessage))
            {
                return $"{sizeLabel}  ·  {_item.ErrorMessage}";
            }

            return $"{sizeLabel}  ·  {ProgressText}  ·  {StatusLabel}";
        }
    }

    public Brush ProgressFillBrush
    {
        get
        {
            Color color = _item.Status switch
            {
                DownloadStatus.Downloading or DownloadStatus.Probing => Color.FromArgb(255, 255, 255, 255),
                DownloadStatus.Completed => Color.FromArgb(255, 209, 209, 214),
                DownloadStatus.Failed or DownloadStatus.Cancelled => Color.FromArgb(255, 255, 255, 255),
                _ => Color.FromArgb(255, 110, 110, 115)
            };

            if (_item.Status is DownloadStatus.Downloading or DownloadStatus.Probing)
            {
                return ResolveResourceBrush("GlassAccentBrush", color);
            }

            return new SolidColorBrush(color);
        }
    }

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
            string key = _item.Status switch
            {
                DownloadStatus.Completed => "GlassSuccessBrush",
                DownloadStatus.Downloading or DownloadStatus.Probing => "GlassAccentBrush",
                DownloadStatus.Paused or DownloadStatus.Queued => "GlassWarningBrush",
                DownloadStatus.Failed or DownloadStatus.Cancelled => "GlassDangerBrush",
                _ => "GlassTextMutedBrush"
            };

            return ResolveResourceBrush(key, Color.FromArgb(255, 255, 255, 255));
        }
    }

    private static Brush ResolveResourceBrush(string key, Color fallback)
    {
        ResourceDictionary? res = Application.Current?.Resources;
        if (res is not null && res.TryGetValue(key, out object? val) && val is Brush b)
        {
            return b;
        }

        return new SolidColorBrush(fallback);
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
            if (_item.Status == DownloadStatus.Completed)
            {
                _streamCompletedSegments = null;
                _streamTotalSegments = null;
            }
        }

        RaiseAllTelemetryProperties();
    }

    public void ApplyStreamProgress(StreamProgressSnapshot snapshot)
    {
        _item.Status = DownloadStatus.Downloading;
        _item.DownloadedBytes = snapshot.DownloadedBytes;
        _streamCompletedSegments = snapshot.CompletedSegments;
        _streamTotalSegments = snapshot.TotalSegments;
        _speedBytesPerSec = snapshot.SpeedBytesPerSec;
        _eta = snapshot.EstimatedTimeRemaining;
        _activeConnections = snapshot.TotalSegments > snapshot.CompletedSegments ? Math.Min(8, Math.Max(1, snapshot.TotalSegments - snapshot.CompletedSegments)) : 0;

        _speedHistory.Add(snapshot.SpeedBytesPerSec);
        if (_speedHistory.Count > 120)
        {
            _speedHistory.RemoveAt(0);
        }

        int lanes = Math.Clamp(snapshot.TotalSegments, 1, 32);
        var visualSegments = new List<SegmentProgressSnapshot>(lanes);
        for (int i = 0; i < lanes; i++)
        {
            double laneProgress = (i + 1) / (double)lanes;
            double ratio = snapshot.TotalSegments > 0
                ? snapshot.CompletedSegments / (double)snapshot.TotalSegments
                : 0.0;
            SegmentStatus segStatus = ratio >= laneProgress
                ? SegmentStatus.Completed
                : (i == (int)(ratio * lanes) ? SegmentStatus.Active : SegmentStatus.Pending);
            visualSegments.Add(new SegmentProgressSnapshot(i, i * 100L, (i + 1) * 100L - 1, segStatus == SegmentStatus.Completed ? 100L : 0L, segStatus));
        }
        _segments = visualSegments;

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
        OnPropertyChanged(nameof(ProgressFillBrush));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsStandardStatus));
        OnPropertyChanged(nameof(CardMetadataLine));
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
