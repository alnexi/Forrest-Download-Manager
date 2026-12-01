using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Forrest.Core.Models;
using Forrest.Core.Persistence;
using Forrest.Core.Services;
using Forrest.Core.Streaming;

namespace Forrest.App.ViewModels;

public sealed class StreamVariantItemViewModel
{
    public StreamVariantItemViewModel(StreamVariant variant, StreamFormat format)
    {
        Variant = variant ?? throw new ArgumentNullException(nameof(variant));
        Format = format;
        FormatBadge = format == StreamFormat.Hls ? "HLS" : "DASH";

        ResolutionText = FormatResolutionLabel(variant);
        BandwidthText = variant.BandwidthBps > 0
            ? FormatBandwidth(variant.BandwidthBps)
            : "Adaptive";
        TrackRoleBadge = variant.IsAudioOnly
            ? "Audio Only"
            : (!string.IsNullOrWhiteSpace(variant.AudioUri) ? "Video + Audio" : "Muxed");
        CodecsText = string.IsNullOrWhiteSpace(variant.Codecs) ? "Auto" : variant.Codecs!;
        DetailsLine = string.Join(" • ", new[]
        {
            BandwidthText,
            TrackRoleBadge,
            CodecsText,
            variant.Language
        }.Where(s => !string.IsNullOrWhiteSpace(s)));
    }

    public StreamVariant Variant { get; }
    public StreamFormat Format { get; }
    public string Id => Variant.Id;
    public string FormatBadge { get; }
    public string ResolutionText { get; }
    public string BandwidthText { get; }
    public string TrackRoleBadge { get; }
    public string CodecsText { get; }
    public string DetailsLine { get; }

    private static string FormatResolutionLabel(StreamVariant v)
    {
        if (v.Height is > 0)
        {
            string dim = v.Width is > 0 ? $" ({v.Width}x{v.Height})" : string.Empty;
            return $"{v.Height}p{dim}";
        }

        if (!string.IsNullOrWhiteSpace(v.Name))
        {
            return v.Name!;
        }

        return v.IsAudioOnly ? "Audio Stream" : "Default Quality";
    }

    private static string FormatBandwidth(long bps)
    {
        if (bps >= 1_000_000)
        {
            return $"{bps / 1_000_000.0:F2} Mbps";
        }

        return $"{Math.Max(1, bps / 1_000.0):F0} Kbps";
    }
}

/// <summary>
/// ViewModel backing the Pitch-Black Liquid Glass HLS / MPEG-DASH Stream Download dialog.
/// </summary>
public sealed class StreamDownloadViewModel : ObservableObject
{
    private readonly StreamDownloadService _streamService;
    private readonly DownloadRequestOptions? _prefillOptions;
    private readonly CancellationTokenSource _probeCts = new();

    private StreamVariantItemViewModel? _selectedVariant;
    private string _fileName = string.Empty;
    private bool _userEditedFileName;
    private string _saveDirectory = string.Empty;
    private double _maxConnections = 8.0;
    private bool _isProbing = true;
    private string _probeStatusText = "Probing stream manifest and quality variants...";
    private string _probeErrorMessage = string.Empty;
    private StreamFormat _detectedFormat = StreamFormat.Hls;

    public StreamDownloadViewModel(
        StreamDownloadService streamService,
        IReadOnlyList<Category> categories,
        string streamUrl,
        string? pageTitle = null,
        DownloadRequestOptions? prefillOptions = null,
        int defaultMaxConnections = 8,
        string? explicitFileName = null)
    {
        _streamService = streamService ?? throw new ArgumentNullException(nameof(streamService));
        StreamUrl = streamUrl?.Trim() ?? throw new ArgumentNullException(nameof(streamUrl));
        _prefillOptions = prefillOptions;
        _maxConnections = Math.Clamp(defaultMaxConnections, 1, 16);

        Category? videoCat = categories.FirstOrDefault(c =>
            string.Equals(c.Name, "Video", StringComparison.OrdinalIgnoreCase))
            ?? categories.FirstOrDefault(c => c.IsDefault)
            ?? categories.FirstOrDefault();

        VideoCategoryId = videoCat?.Id;
        _saveDirectory = !string.IsNullOrWhiteSpace(prefillOptions?.SaveDirectory)
            ? prefillOptions.SaveDirectory!
            : (videoCat?.SaveFolder ?? ForrestDatabase.GetDefaultDownloadsFolder());

        string initialName = BuildDefaultFileName(
            !string.IsNullOrWhiteSpace(explicitFileName) ? explicitFileName : pageTitle,
            StreamUrl,
            isAudioOnly: false);
        _fileName = initialName;

        RefererText = !string.IsNullOrWhiteSpace(prefillOptions?.Referer) ? prefillOptions.Referer! : "None";
        int cookieCount = prefillOptions?.Cookies?.Count ?? 0;
        int headerCount = prefillOptions?.CustomHeaders?.Count ?? 0;
        CapturedContextText = $"Cookies: {cookieCount}  •  Headers: {headerCount}";

        if (StreamUrl.Contains(".mpd", StringComparison.OrdinalIgnoreCase))
        {
            _detectedFormat = StreamFormat.Dash;
        }
    }

    public string StreamUrl { get; }
    public long? VideoCategoryId { get; }
    public string RefererText { get; }
    public string CapturedContextText { get; }
    public ObservableCollection<StreamVariantItemViewModel> Variants { get; } = [];

    public StreamFormat DetectedFormat
    {
        get => _detectedFormat;
        private set => SetProperty(ref _detectedFormat, value);
    }

    public StreamVariantItemViewModel? SelectedVariant
    {
        get => _selectedVariant;
        set
        {
            if (SetProperty(ref _selectedVariant, value))
            {
                if (value is not null && !_userEditedFileName)
                {
                    string targetExt = value.Variant.IsAudioOnly ? ".m4a" : ".mp4";
                    string currentBase = Path.GetFileNameWithoutExtension(_fileName);
                    if (!string.IsNullOrWhiteSpace(currentBase))
                    {
                        _fileName = FileNameResolver.SanitizeFileName(currentBase + targetExt);
                        OnPropertyChanged(nameof(FileName));
                    }
                }

                OnPropertyChanged(nameof(CanDownload));
            }
        }
    }

    public string FileName
    {
        get => _fileName;
        set
        {
            if (SetProperty(ref _fileName, value))
            {
                _userEditedFileName = true;
                OnPropertyChanged(nameof(CanDownload));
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
                OnPropertyChanged(nameof(CanDownload));
            }
        }
    }

    public double MaxConnections
    {
        get => _maxConnections;
        set
        {
            double clamped = double.IsNaN(value) || double.IsInfinity(value)
                ? 8.0
                : Math.Clamp(Math.Round(value), 1.0, 16.0);
            if (SetProperty(ref _maxConnections, clamped))
            {
                OnPropertyChanged(nameof(MaxConnectionsLabel));
            }
        }
    }

    public string MaxConnectionsLabel => $"{(int)Math.Round(_maxConnections)} connections";

    public bool IsProbing
    {
        get => _isProbing;
        private set
        {
            if (SetProperty(ref _isProbing, value))
            {
                OnPropertyChanged(nameof(CanDownload));
            }
        }
    }

    public string ProbeStatusText
    {
        get => _probeStatusText;
        private set => SetProperty(ref _probeStatusText, value);
    }

    public string ProbeErrorMessage
    {
        get => _probeErrorMessage;
        private set
        {
            if (SetProperty(ref _probeErrorMessage, value))
            {
                OnPropertyChanged(nameof(HasProbeError));
            }
        }
    }

    public bool HasProbeError => !string.IsNullOrWhiteSpace(_probeErrorMessage);

    public bool CanDownload =>
        !_isProbing &&
        Variants.Count > 0 &&
        _selectedVariant is not null &&
        !string.IsNullOrWhiteSpace(_fileName) &&
        !string.IsNullOrWhiteSpace(_saveDirectory);

    public async Task ProbeAsync()
    {
        IsProbing = true;
        ProbeErrorMessage = string.Empty;
        ProbeStatusText = "Probing stream manifest and quality variants...";

        try
        {
            StreamProbeResult result = await _streamService.ProbeStreamAsync(
                StreamUrl,
                _prefillOptions,
                _probeCts.Token);

            DetectedFormat = result.Format;
            Variants.Clear();

            IOrderedEnumerable<StreamVariant> ordered = result.Variants
                .OrderBy(v => v.IsAudioOnly ? 1 : 0)
                .ThenByDescending(v => v.Height ?? 0)
                .ThenByDescending(v => v.Width ?? 0)
                .ThenByDescending(v => v.BandwidthBps);

            foreach (StreamVariant variant in ordered)
            {
                Variants.Add(new StreamVariantItemViewModel(variant, result.Format));
            }

            SelectedVariant = Variants.FirstOrDefault();
            ProbeStatusText = Variants.Count > 0
                ? $"Detected {result.Format.ToString().ToUpperInvariant()} stream • {Variants.Count} variant(s) ready"
                : "No playable stream variants found in manifest.";

            if (Variants.Count == 0)
            {
                ProbeErrorMessage = "Manifest returned zero stream variants.";
            }
        }
        catch (OperationCanceledException)
        {
            // Dialog closed
        }
        catch (Exception ex)
        {
            ProbeErrorMessage = ex.Message;
            ProbeStatusText = "Stream probing failed.";
        }
        finally
        {
            IsProbing = false;
        }
    }

    public void CancelProbe()
    {
        if (!_probeCts.IsCancellationRequested)
        {
            _probeCts.Cancel();
        }
        _probeCts.Dispose();
    }

    public StreamDownloadRequest BuildRequest()
    {
        string raw = string.IsNullOrWhiteSpace(_fileName) ? "stream.mp4" : _fileName.Trim();
        string sanitized = FileNameResolver.SanitizeFileName(raw);
        if (string.IsNullOrWhiteSpace(Path.GetExtension(sanitized)))
        {
            sanitized += _selectedVariant?.Variant.IsAudioOnly == true ? ".m4a" : ".mp4";
        }

        string uniquePath = FileNameResolver.ResolveUniqueFilePath(_saveDirectory.Trim(), sanitized);

        return new StreamDownloadRequest
        {
            Url = StreamUrl,
            OutputFilePath = uniquePath,
            VariantId = _selectedVariant?.Id,
            MaxConnections = Math.Clamp((int)Math.Round(_maxConnections), 1, 16),
            SpeedLimitBytesPerSec = _prefillOptions?.SpeedLimitBytesPerSec,
            RequestOptions = _prefillOptions
        };
    }

    private static string BuildDefaultFileName(string? titleOrName, string streamUrl, bool isAudioOnly)
    {
        string defaultExt = isAudioOnly ? ".m4a" : ".mp4";

        if (!string.IsNullOrWhiteSpace(titleOrName))
        {
            string trimmed = titleOrName.Trim();
            string existingExt = Path.GetExtension(trimmed);
            if (existingExt.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                existingExt.Equals(".ts", StringComparison.OrdinalIgnoreCase) ||
                existingExt.Equals(".m4a", StringComparison.OrdinalIgnoreCase) ||
                existingExt.Equals(".mkv", StringComparison.OrdinalIgnoreCase))
            {
                return FileNameResolver.SanitizeFileName(trimmed);
            }

            if (existingExt.Equals(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                existingExt.Equals(".mpd", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = Path.GetFileNameWithoutExtension(trimmed);
            }

            if (!string.IsNullOrWhiteSpace(trimmed))
            {
                return FileNameResolver.SanitizeFileName(trimmed + defaultExt);
            }
        }

        if (Uri.TryCreate(streamUrl, UriKind.Absolute, out Uri? uri))
        {
            string seg = Uri.UnescapeDataString(Path.GetFileNameWithoutExtension(uri.AbsolutePath));
            if (!string.IsNullOrWhiteSpace(seg))
            {
                return FileNameResolver.SanitizeFileName(seg + defaultExt);
            }
        }

        return "stream" + defaultExt;
    }
}
