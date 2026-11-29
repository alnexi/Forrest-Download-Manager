using System.Globalization;
using System.Text.RegularExpressions;

namespace Forrest.Core.Streaming;

/// <summary>
/// Parses HLS (.m3u8) Master Playlists and Media Playlists.
/// </summary>
public static partial class HlsManifestParser
{
    [GeneratedRegex(@"([A-Z0-9\-]+)\s*=\s*(?:""([^""]*)""|([^,\s]+))", RegexOptions.CultureInvariant)]
    private static partial Regex AttributeRegex();

    public static bool IsMasterPlaylist(string content) =>
        content.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase);

    public static HlsMasterPlaylist ParseMaster(string content, Uri baseUri)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        ArgumentNullException.ThrowIfNull(baseUri);

        string[] lines = SplitLines(content);
        var audioRenditions = new List<HlsAudioRendition>();
        var rawVariants = new List<(Dictionary<string, string> Attrs, string Uri)>();

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.StartsWith("#EXT-X-MEDIA:", StringComparison.OrdinalIgnoreCase))
            {
                Dictionary<string, string> attrs = ParseAttributes(line["#EXT-X-MEDIA:".Length..]);
                if (attrs.TryGetValue("TYPE", out string? mediaType) &&
                    string.Equals(mediaType, "AUDIO", StringComparison.OrdinalIgnoreCase))
                {
                    attrs.TryGetValue("GROUP-ID", out string? groupId);
                    attrs.TryGetValue("NAME", out string? name);
                    attrs.TryGetValue("LANGUAGE", out string? lang);
                    attrs.TryGetValue("URI", out string? rawUri);

                    audioRenditions.Add(new HlsAudioRendition(
                        groupId ?? string.Empty,
                        name,
                        lang,
                        string.IsNullOrWhiteSpace(rawUri) ? null : ResolveUri(baseUri, rawUri)));
                }
            }
            else if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
            {
                Dictionary<string, string> attrs = ParseAttributes(line["#EXT-X-STREAM-INF:".Length..]);
                string? nextUri = FindNextUriLine(lines, i + 1);
                if (!string.IsNullOrWhiteSpace(nextUri))
                {
                    rawVariants.Add((attrs, ResolveUri(baseUri, nextUri)));
                }
            }
        }

        var variants = new List<StreamVariant>(rawVariants.Count);
        int idx = 0;
        foreach ((Dictionary<string, string> attrs, string uri) in rawVariants)
        {
            long bandwidth = attrs.TryGetValue("BANDWIDTH", out string? bwStr) &&
                long.TryParse(bwStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long bw)
                ? bw : 0;

            int? width = null;
            int? height = null;
            if (attrs.TryGetValue("RESOLUTION", out string? res))
            {
                string[] parts = res.Split('x', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2 &&
                    int.TryParse(parts[0], out int w) &&
                    int.TryParse(parts[1], out int h))
                {
                    width = w;
                    height = h;
                }
            }

            attrs.TryGetValue("CODECS", out string? codecs);
            attrs.TryGetValue("NAME", out string? name);
            string? audioUri = null;
            if (attrs.TryGetValue("AUDIO", out string? audioGroup))
            {
                audioUri = audioRenditions.FirstOrDefault(a =>
                    string.Equals(a.GroupId, audioGroup, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(a.Uri))?.Uri;
            }

            variants.Add(new StreamVariant
            {
                Id = $"hls-{idx++}",
                BandwidthBps = bandwidth,
                Width = width,
                Height = height,
                Codecs = codecs,
                Name = name,
                Uri = uri,
                AudioUri = audioUri
            });
        }

        return new HlsMasterPlaylist
        {
            Variants = variants.OrderByDescending(v => v.BandwidthBps).ToList(),
            AudioRenditions = audioRenditions
        };
    }

    public static HlsMediaPlaylist ParseMedia(string content, Uri baseUri)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        ArgumentNullException.ThrowIfNull(baseUri);

        string[] lines = SplitLines(content);
        int targetDuration = 0;
        int mediaSequence = 0;
        bool isEndList = false;
        string? currentInitUri = null;
        string? currentKeyMethod = null;
        string? currentKeyUri = null;
        string? currentKeyIv = null;
        double pendingDuration = 0;
        string? pendingTitle = null;
        bool hasPendingInf = false;

        var segments = new List<HlsMediaSegment>();
        int segIndex = 0;

        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            if (line.StartsWith("#EXT-X-TARGETDURATION:", StringComparison.OrdinalIgnoreCase))
            {
                int.TryParse(line["#EXT-X-TARGETDURATION:".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out targetDuration);
            }
            else if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.OrdinalIgnoreCase))
            {
                int.TryParse(line["#EXT-X-MEDIA-SEQUENCE:".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out mediaSequence);
            }
            else if (line.Equals("#EXT-X-ENDLIST", StringComparison.OrdinalIgnoreCase))
            {
                isEndList = true;
            }
            else if (line.StartsWith("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase))
            {
                Dictionary<string, string> attrs = ParseAttributes(line["#EXT-X-MAP:".Length..]);
                if (attrs.TryGetValue("URI", out string? mapUri))
                {
                    currentInitUri = ResolveUri(baseUri, mapUri);
                }
            }
            else if (line.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase))
            {
                Dictionary<string, string> attrs = ParseAttributes(line["#EXT-X-KEY:".Length..]);
                attrs.TryGetValue("METHOD", out currentKeyMethod);
                currentKeyUri = attrs.TryGetValue("URI", out string? ku) ? ResolveUri(baseUri, ku) : null;
                attrs.TryGetValue("IV", out currentKeyIv);
            }
            else if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                string spec = line["#EXTINF:".Length..];
                int comma = spec.IndexOf(',');
                string durPart = comma >= 0 ? spec[..comma] : spec;
                double.TryParse(durPart.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out pendingDuration);
                pendingTitle = comma >= 0 ? spec[(comma + 1)..].Trim() : null;
                hasPendingInf = true;
            }
            else if (!line.StartsWith('#'))
            {
                if (hasPendingInf)
                {
                    segments.Add(new HlsMediaSegment(
                        mediaSequence + segIndex++,
                        ResolveUri(baseUri, line),
                        pendingDuration,
                        pendingTitle,
                        currentInitUri,
                        currentKeyMethod,
                        currentKeyUri,
                        currentKeyIv));
                    hasPendingInf = false;
                }
            }
        }

        return new HlsMediaPlaylist
        {
            TargetDurationSeconds = targetDuration,
            MediaSequence = mediaSequence,
            IsEndList = isEndList,
            InitSegmentUri = currentInitUri,
            Segments = segments
        };
    }

    private static Dictionary<string, string> ParseAttributes(string input)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in AttributeRegex().Matches(input))
        {
            string key = m.Groups[1].Value;
            string val = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
            dict[key] = val;
        }

        return dict;
    }

    private static string? FindNextUriLine(string[] lines, int startIndex)
    {
        for (int i = startIndex; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (!string.IsNullOrEmpty(line) && !line.StartsWith('#'))
            {
                return line;
            }
        }

        return null;
    }

    private static string[] SplitLines(string content) =>
        content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

    private static string ResolveUri(Uri baseUri, string relativeOrAbsolute) =>
        new Uri(baseUri, relativeOrAbsolute).AbsoluteUri;
}
