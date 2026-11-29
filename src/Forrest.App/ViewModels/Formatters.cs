using Forrest.Core.Models;

namespace Forrest.App.ViewModels;

internal static class Formatters
{
    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "0 B";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F2} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    public static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec <= 0) return "0 B/s";
        if (bytesPerSec < 1024) return $"{bytesPerSec:F0} B/s";
        if (bytesPerSec < 1024 * 1024) return $"{bytesPerSec / 1024.0:F1} KB/s";
        return $"{bytesPerSec / (1024.0 * 1024.0):F2} MB/s";
    }

    public static string FormatEta(TimeSpan? eta)
    {
        if (!eta.HasValue) return "--";
        TimeSpan t = eta.Value;
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours}h {t.Minutes:D2}m";
        if (t.TotalMinutes >= 1) return $"{t.Minutes}m {t.Seconds:D2}s";
        return $"{Math.Max(0, (int)Math.Ceiling(t.TotalSeconds))}s";
    }

    public static string GetCategoryGlyph(string? categoryName) => categoryName?.ToLowerInvariant() switch
    {
        "compressed" => "\uE7B8",
        "documents" => "\uE8A5",
        "music" => "\uE8D6",
        "programs" => "\uE74C",
        "video" => "\uE714",
        _ => "\uE8B7"
    };

    public static string GetStatusLabel(DownloadStatus status) => status switch
    {
        DownloadStatus.Queued => "Queued",
        DownloadStatus.Probing => "Probing",
        DownloadStatus.Downloading => "Downloading",
        DownloadStatus.Paused => "Paused",
        DownloadStatus.Completed => "Completed",
        DownloadStatus.Failed => "Failed",
        DownloadStatus.Cancelled => "Cancelled",
        _ => status.ToString()
    };
}
