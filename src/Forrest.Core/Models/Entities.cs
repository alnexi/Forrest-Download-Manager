namespace Forrest.Core.Models;

/// <summary>
/// File extension routing rule modeled after IDM download categories.
/// </summary>
public sealed class Category
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Extensions { get; set; } = string.Empty;
    public string SaveFolder { get; set; } = string.Empty;
    public bool IsDefault { get; set; }
    public int SortOrder { get; set; }
}

/// <summary>
/// Download execution queue with concurrency and schedule configuration.
/// </summary>
public sealed class DownloadQueue
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int MaxConcurrentDownloads { get; set; } = 4;
    public bool IsMainQueue { get; set; }
    public string? StartTimeUtc { get; set; }
    public string? StopTimeUtc { get; set; }
    public int DaysOfWeekMask { get; set; } = 127;
    public PostCompletionAction PostCompletionAction { get; set; } = PostCompletionAction.None;
    public bool IsEnabled { get; set; } = true;
}

/// <summary>
/// Persistent state of a single download job.
/// </summary>
public sealed class DownloadItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Url { get; set; } = string.Empty;
    public string? FinalUrl { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string SaveDirectory { get; set; } = string.Empty;
    public string TempFilePath { get; set; } = string.Empty;
    public long? CategoryId { get; set; }
    public long? QueueId { get; set; }
    public DownloadStatus Status { get; set; } = DownloadStatus.Queued;
    public long? TotalBytes { get; set; }
    public long DownloadedBytes { get; set; }
    public int MaxConnections { get; set; } = 8;
    public long? SpeedLimitBytesPerSec { get; set; }
    public string? ETag { get; set; }
    public string? LastModified { get; set; }
    public bool SupportsResume { get; set; }
    public string? Referer { get; set; }
    public string? UserAgent { get; set; }
    public string? CookiesJson { get; set; }
    public string? CustomHeadersJson { get; set; }
    public string? ProxyJson { get; set; }
    public string? ExpectedSha256 { get; set; }
    public string? ComputedSha256 { get; set; }
    public string? Description { get; set; }
    public AntivirusScanStatus AntivirusScanStatus { get; set; } = AntivirusScanStatus.None;
    public string? ErrorMessage { get; set; }
    public int RetryCount { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAtUtc { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
    public DateTimeOffset? LastAttemptAtUtc { get; set; }
    public int SortOrder { get; set; }
}

/// <summary>
/// Encrypted credentials for a host/path pattern used for automatic download authentication.
/// </summary>
public sealed class SiteLogin
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string HostPattern { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string EncryptedPassword { get; set; } = string.Empty;
    public SiteAuthType AuthType { get; set; } = SiteAuthType.Basic;
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Persistent state of a single byte-range segment within a download.
/// </summary>
public sealed class DownloadSegment
{
    public long Id { get; set; }
    public Guid DownloadId { get; set; }
    public int SegmentIndex { get; set; }
    public long StartByte { get; set; }
    public long EndByte { get; set; }
    public long DownloadedBytes { get; set; }
    public SegmentStatus Status { get; set; } = SegmentStatus.Pending;

    public long TotalLength => EndByte >= StartByte ? EndByte - StartByte + 1 : 0;
    public long NextByteOffset => StartByte + DownloadedBytes;
    public long RemainingBytes => Math.Max(0, EndByte - NextByteOffset + 1);
}
