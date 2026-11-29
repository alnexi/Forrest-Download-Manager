namespace Forrest.Core.Models;

/// <summary>
/// Lifecycle state of a download job.
/// </summary>
public enum DownloadStatus
{
    Queued,
    Probing,
    Downloading,
    Paused,
    Completed,
    Failed,
    Cancelled
}

/// <summary>
/// Lifecycle state of an individual byte-range segment.
/// </summary>
public enum SegmentStatus
{
    Pending,
    Active,
    Paused,
    Completed,
    Failed
}

/// <summary>
/// Proxy protocol configuration for HTTP/HTTPS/FTP transfers.
/// </summary>
public enum ProxyType
{
    None,
    System,
    Http,
    Https,
    Socks5
}

/// <summary>
/// Action to execute after a queue completes all downloads.
/// </summary>
public enum PostCompletionAction
{
    None,
    OpenFile,
    OpenFolder,
    Shutdown,
    Sleep,
    Hibernate,
    ExitApp
}
