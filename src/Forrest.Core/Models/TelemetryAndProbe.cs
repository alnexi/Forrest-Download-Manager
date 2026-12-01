namespace Forrest.Core.Models;

/// <summary>
/// Well-known application setting keys stored in the AppSettings table.
/// </summary>
public static class SettingKeys
{
    public const string DefaultMaxConnections = "DefaultMaxConnections";
    public const string MaxConcurrentDownloads = "MaxConcurrentDownloads";
    public const string GlobalSpeedLimitBytesPerSec = "GlobalSpeedLimitBytesPerSec";
    public const string DefaultRetryAttempts = "DefaultRetryAttempts";
    public const string RetryBaseDelaySeconds = "RetryBaseDelaySeconds";
    public const string DefaultDownloadRoot = "DefaultDownloadRoot";
    public const string AutoVerifySha256 = "AutoVerifySha256";
    public const string AntivirusEnabled = "AntivirusEnabled";
    public const string AntivirusExecutablePath = "AntivirusExecutablePath";
    public const string AntivirusArgumentsTemplate = "AntivirusArgumentsTemplate";
    public const string ThemeCelestialPosition = "ThemeCelestialPosition";
    public const string PitchBlackDefaultApplied = "PitchBlackDefaultApplied";
    public const string LaunchAtStartup = "LaunchAtStartup";
    public const string MinimizeToTrayOnClose = "MinimizeToTrayOnClose";
    public const string ShowDropTargetOnStartup = "ShowDropTargetOnStartup";
    public const string AutoMonitorClipboard = "AutoMonitorClipboard";
    public const string DefaultUserAgent = "DefaultUserAgent";
    public const string ProxyTypeSetting = "ProxyType";
    public const string ProxyHost = "ProxyHost";
    public const string ProxyPort = "ProxyPort";
    public const string ProxyUsername = "ProxyUsername";
    public const string ProxyEncryptedPassword = "ProxyEncryptedPassword";
    public const string AdditionalChromiumExtensionIds = "AdditionalChromiumExtensionIds";
}

/// <summary>
/// Metadata obtained by probing a download URL via HEAD / Range GET.
/// </summary>
public sealed record UrlProbeResult
{
    public required string RequestedUrl { get; init; }
    public required string FinalUrl { get; init; }
    public required string FileName { get; init; }
    public long? TotalBytes { get; init; }
    public bool SupportsResume { get; init; }
    public string? ETag { get; init; }
    public string? LastModified { get; init; }
    public string? ContentType { get; init; }
    public string? ContentDisposition { get; init; }
    public int StatusCode { get; init; }
}

/// <summary>
/// Point-in-time telemetry snapshot of a single segment for UI visualization.
/// </summary>
public sealed record SegmentProgressSnapshot(
    int SegmentIndex,
    long StartByte,
    long EndByte,
    long DownloadedBytes,
    SegmentStatus Status);

/// <summary>
/// Point-in-time telemetry snapshot for an active or transitioning download.
/// </summary>
public sealed record DownloadProgressSnapshot
{
    public required Guid DownloadId { get; init; }
    public required DownloadStatus Status { get; init; }
    public long? TotalBytes { get; init; }
    public long DownloadedBytes { get; init; }
    public double? ProgressPercentage { get; init; }
    public double SpeedBytesPerSec { get; init; }
    public TimeSpan? EstimatedTimeRemaining { get; init; }
    public int ActiveConnections { get; init; }
    public required IReadOnlyList<SegmentProgressSnapshot> Segments { get; init; }
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Notification emitted whenever a download transitions between lifecycle states.
/// </summary>
public sealed record DownloadStateChangedEventArgs
{
    public required Guid DownloadId { get; init; }
    public required DownloadStatus PreviousStatus { get; init; }
    public required DownloadStatus NewStatus { get; init; }
    public string? ErrorMessage { get; init; }
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;
}
