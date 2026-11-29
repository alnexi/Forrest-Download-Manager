using System.Net;
using System.Text;

namespace Forrest.Core.Services;

/// <summary>
/// Resolves, sanitizes, and deduplicates download filenames from HTTP headers and URLs.
/// </summary>
public static class FileNameResolver
{
    private static readonly HashSet<char> WindowsInvalidChars =
    [
        '<', '>', ':', '"', '/', '\\', '|', '?', '*'
    ];

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly Dictionary<string, string> MimeExtensionMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["application/zip"] = ".zip",
        ["application/x-rar-compressed"] = ".rar",
        ["application/x-7z-compressed"] = ".7z",
        ["application/gzip"] = ".gz",
        ["application/pdf"] = ".pdf",
        ["application/octet-stream"] = ".bin",
        ["video/mp4"] = ".mp4",
        ["video/x-matroska"] = ".mkv",
        ["video/webm"] = ".webm",
        ["audio/mpeg"] = ".mp3",
        ["audio/flac"] = ".flac",
        ["text/plain"] = ".txt",
        ["text/html"] = ".html",
        ["application/json"] = ".json"
    };

    /// <summary>
    /// Resolves a sanitized filename using Content-Disposition (RFC 5987 &amp; legacy), URL path, and Content-Type.
    /// </summary>
    public static string ResolveFileName(
        string url,
        string? contentDisposition = null,
        string? contentType = null,
        string? preferredFileName = null)
    {
        string? candidate = !string.IsNullOrWhiteSpace(preferredFileName)
            ? preferredFileName
            : ParseContentDisposition(contentDisposition);

        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = ExtractFromUrl(url);
        }

        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = "download";
        }

        string sanitized = SanitizeFileName(candidate);

        if (string.IsNullOrEmpty(Path.GetExtension(sanitized)) &&
            !string.IsNullOrWhiteSpace(contentType) &&
            MimeExtensionMap.TryGetValue(contentType.Split(';')[0].Trim(), out string? inferredExt))
        {
            sanitized += inferredExt;
        }

        return sanitized;
    }

    /// <summary>
    /// Extracts filename from Content-Disposition, preferring RFC 5987 filename* over filename.
    /// </summary>
    public static string? ParseContentDisposition(string? headerValue)
    {
        if (string.IsNullOrWhiteSpace(headerValue))
        {
            return null;
        }

        string? legacyName = null;
        string? extendedName = null;

        foreach (string part in SplitOutsideQuotes(headerValue, ';'))
        {
            int eqIdx = part.IndexOf('=');
            if (eqIdx <= 0)
            {
                continue;
            }

            string key = part[..eqIdx].Trim();
            string rawValue = part[(eqIdx + 1)..].Trim();

            if (string.Equals(key, "filename*", StringComparison.OrdinalIgnoreCase))
            {
                extendedName = DecodeRfc5987(Unquote(rawValue));
            }
            else if (string.Equals(key, "filename", StringComparison.OrdinalIgnoreCase))
            {
                legacyName = Unquote(rawValue);
            }
        }

        return !string.IsNullOrWhiteSpace(extendedName) ? extendedName : legacyName;
    }

    /// <summary>
    /// Sanitizes a filename for Windows NTFS/Win32 compatibility.
    /// </summary>
    public static string SanitizeFileName(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return "download";
        }

        // Strip any directory traversal or embedded paths
        string leaf = rawName.Replace('\\', '/');
        int lastSlash = leaf.LastIndexOf('/');
        if (lastSlash >= 0)
        {
            leaf = leaf[(lastSlash + 1)..];
        }

        var sb = new StringBuilder(leaf.Length);
        char[] platformInvalid = Path.GetInvalidFileNameChars();

        foreach (char ch in leaf)
        {
            if (ch < 0x20 || WindowsInvalidChars.Contains(ch) || Array.IndexOf(platformInvalid, ch) >= 0)
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }
        }

        string cleaned = sb.ToString().Trim().TrimEnd('.', ' ');
        if (string.IsNullOrEmpty(cleaned))
        {
            return "download";
        }

        // Check reserved Windows device names against the stem before the first dot
        int firstDot = cleaned.IndexOf('.');
        string stemBeforeFirstDot = firstDot >= 0 ? cleaned[..firstDot] : cleaned;
        if (WindowsReservedNames.Contains(stemBeforeFirstDot))
        {
            cleaned = "_" + cleaned;
        }

        // Clamp overly long filenames while preserving extension
        if (cleaned.Length > 200)
        {
            string ext = Path.GetExtension(cleaned);
            int maxBase = Math.Max(1, 200 - ext.Length);
            cleaned = cleaned[..maxBase].TrimEnd('.', ' ') + ext;
        }

        return cleaned;
    }

    /// <summary>
    /// Generates a non-colliding file path in <paramref name="directory"/> using "name (1).ext" numbering.
    /// </summary>
    public static string ResolveUniqueFilePath(
        string directory,
        string fileName,
        IReadOnlySet<string>? reservedPaths = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        string sanitized = SanitizeFileName(fileName);

        string candidate = Path.Combine(directory, sanitized);
        if (!PathExistsOrReserved(candidate, reservedPaths))
        {
            return candidate;
        }

        string stem = Path.GetFileNameWithoutExtension(sanitized);
        string ext = Path.GetExtension(sanitized);

        for (int i = 1; i < int.MaxValue; i++)
        {
            string numbered = $"{stem} ({i}){ext}";
            candidate = Path.Combine(directory, numbered);
            if (!PathExistsOrReserved(candidate, reservedPaths))
            {
                return candidate;
            }
        }

        return Path.Combine(directory, $"{stem}_{Guid.NewGuid():N}{ext}");
    }

    private static bool PathExistsOrReserved(string fullPath, IReadOnlySet<string>? reservedPaths)
    {
        if (File.Exists(fullPath) || File.Exists(fullPath + ".fdm"))
        {
            return true;
        }

        if (reservedPaths is not null &&
            (reservedPaths.Contains(fullPath) || reservedPaths.Contains(fullPath + ".fdm")))
        {
            return true;
        }

        return false;
    }

    private static string? ExtractFromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return null;
        }

        string path = uri.AbsolutePath.TrimEnd('/');
        if (!string.IsNullOrEmpty(path))
        {
            int lastSlash = path.LastIndexOf('/');
            string segment = lastSlash >= 0 ? path[(lastSlash + 1)..] : path;
            string decoded = Uri.UnescapeDataString(segment);
            if (!string.IsNullOrWhiteSpace(decoded))
            {
                return decoded;
            }
        }

        if (!string.IsNullOrEmpty(uri.Query))
        {
            foreach (string pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                string key = Uri.UnescapeDataString(pair[..eq]);
                if (key is "filename" or "file" or "name" or "download")
                {
                    string val = Uri.UnescapeDataString(pair[(eq + 1)..]);
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        return val;
                    }
                }
            }
        }

        return null;
    }

    private static string? DecodeRfc5987(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        int firstQuote = value.IndexOf('\'');
        int secondQuote = firstQuote >= 0 ? value.IndexOf('\'', firstQuote + 1) : -1;
        if (firstQuote > 0 && secondQuote > firstQuote)
        {
            string charset = value[..firstQuote].Trim();
            string encoded = value[(secondQuote + 1)..];
            return PercentDecode(encoded, charset);
        }

        return Uri.UnescapeDataString(value);
    }

    private static string PercentDecode(string input, string charsetName)
    {
        Encoding encoding;
        try
        {
            encoding = string.IsNullOrWhiteSpace(charsetName)
                ? Encoding.UTF8
                : Encoding.GetEncoding(charsetName);
        }
        catch (ArgumentException)
        {
            encoding = Encoding.UTF8;
        }

        var bytes = new List<byte>(input.Length);
        for (int i = 0; i < input.Length; i++)
        {
            if (input[i] == '%' && i + 2 < input.Length &&
                TryParseHex(input[i + 1], out int hi) &&
                TryParseHex(input[i + 2], out int lo))
            {
                bytes.Add((byte)((hi << 4) | lo));
                i += 2;
            }
            else
            {
                bytes.AddRange(encoding.GetBytes([input[i]]));
            }
        }

        return encoding.GetString(bytes.ToArray());
    }

    private static bool TryParseHex(char c, out int val)
    {
        if (c is >= '0' and <= '9') { val = c - '0'; return true; }
        if (c is >= 'a' and <= 'f') { val = c - 'a' + 10; return true; }
        if (c is >= 'A' and <= 'F') { val = c - 'A' + 10; return true; }
        val = 0;
        return false;
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            return value[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
        }

        return value;
    }

    private static List<string> SplitOutsideQuotes(string input, char separator)
    {
        var parts = new List<string>();
        bool inQuotes = false;
        int start = 0;

        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c == '"' && (i == 0 || input[i - 1] != '\\'))
            {
                inQuotes = !inQuotes;
            }
            else if (c == separator && !inQuotes)
            {
                parts.Add(input[start..i]);
                start = i + 1;
            }
        }

        if (start <= input.Length)
        {
            parts.Add(input[start..]);
        }

        return parts;
    }
}
