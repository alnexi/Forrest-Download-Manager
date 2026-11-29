using System.Text.Json;

namespace Forrest.Core.Ipc;

public enum IpcMessageType
{
    Ping,
    Pong,
    ShowMainWindow,
    AddDownload,
    AddBatchDownloads,
    MediaStreamDetected,
    Ack,
    Error
}

public sealed record IpcEnvelope
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public Guid MessageId { get; init; } = Guid.NewGuid();
    public required IpcMessageType Type { get; init; }
    public string? PayloadJson { get; init; }
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;

    public static IpcEnvelope Create(IpcMessageType type) =>
        new() { Type = type };

    public static IpcEnvelope Create<T>(IpcMessageType type, T payload) =>
        new()
        {
            Type = type,
            PayloadJson = JsonSerializer.Serialize(payload, JsonOptions)
        };

    public T? DeserializePayload<T>() =>
        string.IsNullOrWhiteSpace(PayloadJson)
            ? default
            : JsonSerializer.Deserialize<T>(PayloadJson, JsonOptions);
}

public sealed record AddDownloadPayload
{
    public required string Url { get; init; }
    public string? FileName { get; init; }
    public string? Referer { get; init; }
    public IReadOnlyDictionary<string, string>? Cookies { get; init; }
    public IReadOnlyDictionary<string, string>? Headers { get; init; }
    public string? UserAgent { get; init; }
    public string? Description { get; init; }
    public bool AutoStart { get; init; } = true;
}

public sealed record AddBatchDownloadsPayload
{
    public required IReadOnlyList<AddDownloadPayload> Items { get; init; }
    public bool AutoStart { get; init; } = true;
}

public sealed record MediaStreamDetectedPayload
{
    public required string PageUrl { get; init; }
    public string? Title { get; init; }
    public required string StreamUrl { get; init; }
    public string? MimeType { get; init; }
    public IReadOnlyDictionary<string, string>? Headers { get; init; }
}

public sealed record IpcAckPayload(
    bool Success,
    string? Message = null,
    Guid? DownloadId = null);
