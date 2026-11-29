namespace Forrest.Core.Models;

/// <summary>
/// Request customization, authentication, proxy, and destination overrides for a download.
/// </summary>
public sealed record DownloadRequestOptions
{
    public string? UserAgent { get; init; }
    public string? Referer { get; init; }
    public IReadOnlyDictionary<string, string>? Cookies { get; init; }
    public IReadOnlyDictionary<string, string>? CustomHeaders { get; init; }
    public string? BasicAuthUsername { get; init; }
    public string? BasicAuthPassword { get; init; }
    public ProxyConfiguration? Proxy { get; init; }
    public int? MaxConnections { get; init; }
    public long? SpeedLimitBytesPerSec { get; init; }
    public string? ExpectedSha256 { get; init; }
    public string? Description { get; init; }
    public string? PreferredFileName { get; init; }
    public string? SaveDirectory { get; init; }
    public long? QueueId { get; init; }
    public long? CategoryId { get; init; }
}
