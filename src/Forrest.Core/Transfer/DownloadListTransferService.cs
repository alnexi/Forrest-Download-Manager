using System.Text;
using System.Text.Json;
using Forrest.Core.Models;

namespace Forrest.Core.Transfer;

public sealed record TransferDownloadEntry
{
    public required string Url { get; init; }
    public string? FileName { get; init; }
    public string? Referer { get; init; }
    public string? CookieHeader { get; init; }
    public string? UserAgent { get; init; }
    public string? Username { get; init; }
    public string? Password { get; init; }
    public string? Description { get; init; }
    public string? CategoryName { get; init; }
    public string? QueueName { get; init; }
    public string? SaveDirectory { get; init; }
    public int? MaxConnections { get; init; }
    public string? ExpectedSha256 { get; init; }
}

public sealed record ForrestExportPackage
{
    public int Version { get; init; } = 1;
    public DateTimeOffset ExportedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public IReadOnlyList<Category> Categories { get; init; } = [];
    public IReadOnlyList<DownloadQueue> Queues { get; init; } = [];
    public IReadOnlyList<TransferDownloadEntry> Entries { get; init; } = [];
}

/// <summary>
/// Imports and exports download lists in IDM .ef2, plain .txt, and structured Forrest JSON formats.
/// </summary>
public static class DownloadListTransferService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static IReadOnlyList<TransferDownloadEntry> ParseEf2(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return [];
        }

        var entries = new List<TransferDownloadEntry>();
        string[] lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        bool inBlock = false;
        string? url = null;
        string? referer = null;
        string? cookie = null;
        string? userAgent = null;
        string? username = null;
        string? password = null;
        string? description = null;
        string? fileName = null;

        void ResetBlock()
        {
            url = null;
            referer = null;
            cookie = null;
            userAgent = null;
            username = null;
            password = null;
            description = null;
            fileName = null;
        }

        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line == "<")
            {
                inBlock = true;
                ResetBlock();
                continue;
            }

            if (line == ">")
            {
                if (inBlock && !string.IsNullOrWhiteSpace(url))
                {
                    entries.Add(new TransferDownloadEntry
                    {
                        Url = url,
                        Referer = referer,
                        CookieHeader = cookie,
                        UserAgent = userAgent,
                        Username = username,
                        Password = password,
                        Description = description,
                        FileName = fileName
                    });
                }

                inBlock = false;
                ResetBlock();
                continue;
            }

            if (!inBlock || string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (url is null && Uri.TryCreate(line, UriKind.Absolute, out _))
            {
                url = line;
                continue;
            }

            int colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            string key = line[..colon].Trim().ToLowerInvariant();
            string val = line[(colon + 1)..].Trim();

            switch (key)
            {
                case "referer":
                    referer = val;
                    break;
                case "cookie":
                    cookie = val;
                    break;
                case "useragent":
                    userAgent = val;
                    break;
                case "username":
                    username = val;
                    break;
                case "password":
                    password = val;
                    break;
                case "description":
                    description = val;
                    break;
                case "filename":
                    fileName = val;
                    break;
            }
        }

        return entries;
    }

    public static string SerializeEf2(IEnumerable<TransferDownloadEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var sb = new StringBuilder();
        foreach (TransferDownloadEntry entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Url))
            {
                continue;
            }

            sb.AppendLine("<");
            sb.AppendLine(entry.Url);
            if (!string.IsNullOrWhiteSpace(entry.Referer)) sb.AppendLine($"referer: {entry.Referer}");
            if (!string.IsNullOrWhiteSpace(entry.CookieHeader)) sb.AppendLine($"cookie: {entry.CookieHeader}");
            if (!string.IsNullOrWhiteSpace(entry.UserAgent)) sb.AppendLine($"useragent: {entry.UserAgent}");
            if (!string.IsNullOrWhiteSpace(entry.Username)) sb.AppendLine($"username: {entry.Username}");
            if (!string.IsNullOrWhiteSpace(entry.Password)) sb.AppendLine($"password: {entry.Password}");
            if (!string.IsNullOrWhiteSpace(entry.Description)) sb.AppendLine($"description: {entry.Description}");
            if (!string.IsNullOrWhiteSpace(entry.FileName)) sb.AppendLine($"filename: {entry.FileName}");
            sb.AppendLine(">");
        }

        return sb.ToString();
    }

    public static IReadOnlyList<TransferDownloadEntry> ParseText(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return [];
        }

        var entries = new List<TransferDownloadEntry>();
        string[] lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
            {
                continue;
            }

            if (Uri.TryCreate(line, UriKind.Absolute, out Uri? uri) &&
                uri.Scheme is "http" or "https" or "ftp")
            {
                entries.Add(new TransferDownloadEntry { Url = line });
            }
        }

        return entries;
    }

    public static string SerializeText(IEnumerable<TransferDownloadEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var sb = new StringBuilder();
        foreach (TransferDownloadEntry entry in entries)
        {
            if (!string.IsNullOrWhiteSpace(entry.Url))
            {
                sb.AppendLine(entry.Url);
            }
        }

        return sb.ToString();
    }

    public static ForrestExportPackage ParseJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize<ForrestExportPackage>(json, JsonOptions)
            ?? throw new InvalidDataException("Failed to deserialize Forrest JSON export package.");
    }

    public static string SerializeJson(ForrestExportPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        return JsonSerializer.Serialize(package, JsonOptions);
    }
}
