using Forrest.Core.Models;

namespace Forrest.Core.Streaming;

public enum StreamFormat
{
    Hls,
    Dash
}

public sealed record StreamVariant
{
    public required string Id { get; init; }
    public long BandwidthBps { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public string? Codecs { get; init; }
    public string? Language { get; init; }
    public string? Name { get; init; }
    public bool IsAudioOnly { get; init; }
    public required string Uri { get; init; }
    public string? AudioUri { get; init; }
    public string? InitSegmentUri { get; init; }
    public IReadOnlyList<string>? PreResolvedSegmentUris { get; init; }

    public string ResolutionLabel =>
        Width.HasValue && Height.HasValue ? $"{Width}x{Height}" :
        IsAudioOnly ? "Audio" : "Unknown";
}

public sealed record HlsMediaSegment(
    int Index,
    string Uri,
    double DurationSeconds,
    string? Title = null,
    string? InitSegmentUri = null,
    string? KeyMethod = null,
    string? KeyUri = null,
    string? KeyIv = null);

public sealed record HlsMediaPlaylist
{
    public int TargetDurationSeconds { get; init; }
    public int MediaSequence { get; init; }
    public bool IsEndList { get; init; }
    public string? InitSegmentUri { get; init; }
    public required IReadOnlyList<HlsMediaSegment> Segments { get; init; }
}

public sealed record HlsAudioRendition(
    string GroupId,
    string? Name,
    string? Language,
    string? Uri);

public sealed record HlsMasterPlaylist
{
    public required IReadOnlyList<StreamVariant> Variants { get; init; }
    public IReadOnlyList<HlsAudioRendition> AudioRenditions { get; init; } = [];
}

public sealed record DashManifest
{
    public TimeSpan? MediaPresentationDuration { get; init; }
    public required IReadOnlyList<StreamVariant> Variants { get; init; }
}

public sealed record StreamProbeResult(
    string SourceUrl,
    StreamFormat Format,
    IReadOnlyList<StreamVariant> Variants);

public sealed record StreamDownloadRequest
{
    public required string Url { get; init; }
    public required string OutputFilePath { get; init; }
    public string? VariantId { get; init; }
    public int MaxConnections { get; init; } = 4;
    public long? SpeedLimitBytesPerSec { get; init; }
    public DownloadRequestOptions? RequestOptions { get; init; }
}

public sealed record StreamProgressSnapshot(
    int CompletedSegments,
    int TotalSegments,
    long DownloadedBytes,
    double SpeedBytesPerSec,
    TimeSpan? EstimatedTimeRemaining);

public sealed record StreamDownloadResult(
    string OutputFilePath,
    long TotalBytes,
    int TotalSegments,
    string ComputedSha256,
    bool UsedMuxer);
