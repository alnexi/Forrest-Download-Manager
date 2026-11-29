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
    ExitApplication,
    RunCustomCommand
}

/// <summary>
/// Authentication type for stored site credentials.
/// </summary>
public enum SiteAuthType
{
    Basic,
    Digest,
    FormCookie
}

/// <summary>
/// Result status of a post-download antivirus scan.
/// </summary>
public enum AntivirusScanStatus
{
    None,
    Pending,
    Clean,
    ThreatDetected,
    Failed
}
