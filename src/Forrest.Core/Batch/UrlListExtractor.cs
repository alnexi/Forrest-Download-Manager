using System.Text.RegularExpressions;

namespace Forrest.Core.Batch;

/// <summary>
/// Extracts, validates, and deduplicates HTTP/HTTPS/FTP URLs from raw clipboard text or documents.
/// </summary>
public static partial class UrlListExtractor
{
    [GeneratedRegex(@"(?:https?|ftp)://[^\s<>""'\[\]{}|\\^`]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlRegex();

    public static IReadOnlyList<string> ExtractUrls(string rawText, IEnumerable<string>? allowedExtensions = null)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return [];
        }

        HashSet<string>? extFilter = null;
        if (allowedExtensions is not null)
        {
            extFilter = new HashSet<string>(
                allowedExtensions.Select(e => e.Trim().TrimStart('.')).Where(e => !string.IsNullOrEmpty(e)),
                StringComparer.OrdinalIgnoreCase);

            if (extFilter.Count == 0)
            {
                extFilter = null;
            }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<string>();

        foreach (Match match in UrlRegex().Matches(rawText))
        {
            string candidate = TrimTrailingPunctuation(match.Value);
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri))
            {
                continue;
            }

            if (uri.Scheme is not ("http" or "https" or "ftp"))
            {
                continue;
            }

            if (extFilter is not null)
            {
                string ext = Path.GetExtension(uri.AbsolutePath).TrimStart('.');
                if (string.IsNullOrEmpty(ext) || !extFilter.Contains(ext))
                {
                    continue;
                }
            }

            string normalized = uri.AbsoluteUri;
            if (seen.Add(normalized))
            {
                results.Add(candidate);
            }
        }

        return results;
    }

    private static string TrimTrailingPunctuation(string url)
    {
        while (url.Length > 0)
        {
            char last = url[^1];
            if (last is '.' or ',' or ';' or ':' or '!' or '?' or '\'' or '"' or '>')
            {
                url = url[..^1];
                continue;
            }

            if (last == ')' && url.Count(c => c == ')') > url.Count(c => c == '('))
            {
                url = url[..^1];
                continue;
            }

            break;
        }

        return url;
    }
}
