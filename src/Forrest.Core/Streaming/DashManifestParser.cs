using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Forrest.Core.Streaming;

/// <summary>
/// Parses MPEG-DASH (.mpd) XML manifests into playable video/audio variants and segment lists.
/// </summary>
public static partial class DashManifestParser
{
    [GeneratedRegex(@"\$Number(?:%0(\d+)d)?\$", RegexOptions.CultureInvariant)]
    private static partial Regex NumberTokenRegex();

    public static DashManifest Parse(string xmlContent, Uri baseUri)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(xmlContent);
        ArgumentNullException.ThrowIfNull(baseUri);

        var doc = XDocument.Parse(xmlContent);
        XElement root = doc.Root ?? throw new InvalidDataException("MPD manifest is missing a root element.");

        TimeSpan? totalDuration = ParseIsoDuration(root.Attribute("mediaPresentationDuration")?.Value);
        Uri mpdBase = ResolveBaseUrl(baseUri, root);

        var variants = new List<StreamVariant>();
        int repCounter = 0;

        IEnumerable<XElement> periods = ElementsByLocalName(root, "Period");
        foreach (XElement period in periods)
        {
            TimeSpan? periodDuration = ParseIsoDuration(period.Attribute("duration")?.Value) ?? totalDuration;
            Uri periodBase = ResolveBaseUrl(mpdBase, period);

            foreach (XElement adaptation in ElementsByLocalName(period, "AdaptationSet"))
            {
                Uri adaptBase = ResolveBaseUrl(periodBase, adaptation);
                string? adaptMime = adaptation.Attribute("mimeType")?.Value;
                string? adaptContent = adaptation.Attribute("contentType")?.Value;
                string? lang = adaptation.Attribute("lang")?.Value;
                XElement? adaptTemplate = ElementsByLocalName(adaptation, "SegmentTemplate").FirstOrDefault();
                XElement? adaptList = ElementsByLocalName(adaptation, "SegmentList").FirstOrDefault();

                foreach (XElement rep in ElementsByLocalName(adaptation, "Representation"))
                {
                    string repId = rep.Attribute("id")?.Value ?? $"rep-{repCounter++}";
                    long bandwidth = long.TryParse(rep.Attribute("bandwidth")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long bw) ? bw : 0;
                    int? width = int.TryParse(rep.Attribute("width")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) ? w : null;
                    int? height = int.TryParse(rep.Attribute("height")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) ? h : null;
                    string? codecs = rep.Attribute("codecs")?.Value ?? adaptation.Attribute("codecs")?.Value;
                    string? mime = rep.Attribute("mimeType")?.Value ?? adaptMime;
                    bool isAudio = string.Equals(adaptContent, "audio", StringComparison.OrdinalIgnoreCase) ||
                                   (mime?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ?? false);

                    Uri repBase = ResolveBaseUrl(adaptBase, rep);
                    XElement? segTemplate = ElementsByLocalName(rep, "SegmentTemplate").FirstOrDefault() ?? adaptTemplate;
                    XElement? segList = ElementsByLocalName(rep, "SegmentList").FirstOrDefault() ?? adaptList;

                    string? initUri = null;
                    List<string> segmentUris = [];

                    if (segList is not null)
                    {
                        XElement? initEl = ElementsByLocalName(segList, "Initialization").FirstOrDefault();
                        string? initSrc = initEl?.Attribute("sourceURL")?.Value;
                        if (!string.IsNullOrWhiteSpace(initSrc))
                        {
                            initUri = new Uri(repBase, initSrc).AbsoluteUri;
                        }

                        foreach (XElement segUrl in ElementsByLocalName(segList, "SegmentURL"))
                        {
                            string? media = segUrl.Attribute("media")?.Value;
                            if (!string.IsNullOrWhiteSpace(media))
                            {
                                segmentUris.Add(new Uri(repBase, media).AbsoluteUri);
                            }
                        }
                    }
                    else if (segTemplate is not null)
                    {
                        (initUri, segmentUris) = ExpandSegmentTemplate(segTemplate, repBase, repId, bandwidth, periodDuration);
                    }
                    else if (ElementsByLocalName(rep, "BaseURL").FirstOrDefault() is XElement repDirectBase)
                    {
                        segmentUris.Add(new Uri(adaptBase, repDirectBase.Value.Trim()).AbsoluteUri);
                    }

                    variants.Add(new StreamVariant
                    {
                        Id = repId,
                        BandwidthBps = bandwidth,
                        Width = width,
                        Height = height,
                        Codecs = codecs,
                        Language = lang,
                        IsAudioOnly = isAudio,
                        Uri = segmentUris.FirstOrDefault() ?? repBase.AbsoluteUri,
                        InitSegmentUri = initUri,
                        PreResolvedSegmentUris = segmentUris
                    });
                }
            }
        }

        return new DashManifest
        {
            MediaPresentationDuration = totalDuration,
            Variants = variants.OrderByDescending(v => v.BandwidthBps).ToList()
        };
    }

    private static (string? InitUri, List<string> Segments) ExpandSegmentTemplate(
        XElement template,
        Uri repBase,
        string repId,
        long bandwidth,
        TimeSpan? periodDuration)
    {
        string? initPattern = template.Attribute("initialization")?.Value;
        string? mediaPattern = template.Attribute("media")?.Value;
        long startNumber = long.TryParse(template.Attribute("startNumber")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long sn) ? sn : 1;
        long timescale = long.TryParse(template.Attribute("timescale")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long ts) && ts > 0 ? ts : 1;
        long duration = long.TryParse(template.Attribute("duration")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long d) ? d : 0;

        string? initUri = null;
        if (!string.IsNullOrWhiteSpace(initPattern))
        {
            string replaced = ReplaceTemplateTokens(initPattern, repId, bandwidth, number: 0, time: 0);
            initUri = new Uri(repBase, replaced).AbsoluteUri;
        }

        var segments = new List<string>();
        if (string.IsNullOrWhiteSpace(mediaPattern))
        {
            return (initUri, segments);
        }

        XElement? timeline = ElementsByLocalName(template, "SegmentTimeline").FirstOrDefault();
        if (timeline is not null)
        {
            long currentTime = 0;
            long currentNum = startNumber;
            foreach (XElement s in ElementsByLocalName(timeline, "S"))
            {
                if (long.TryParse(s.Attribute("t")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long tAttr))
                {
                    currentTime = tAttr;
                }

                long segDur = long.TryParse(s.Attribute("d")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long dAttr) ? dAttr : 0;
                int repeat = int.TryParse(s.Attribute("r")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int rAttr) ? rAttr : 0;

                for (int r = 0; r <= repeat; r++)
                {
                    string segRel = ReplaceTemplateTokens(mediaPattern, repId, bandwidth, currentNum, currentTime);
                    segments.Add(new Uri(repBase, segRel).AbsoluteUri);
                    currentTime += segDur;
                    currentNum++;
                }
            }
        }
        else if (duration > 0 && periodDuration.HasValue)
        {
            double segSeconds = duration / (double)timescale;
            int count = Math.Max(1, (int)Math.Ceiling(periodDuration.Value.TotalSeconds / segSeconds));
            for (int i = 0; i < count; i++)
            {
                long num = startNumber + i;
                long time = i * duration;
                string segRel = ReplaceTemplateTokens(mediaPattern, repId, bandwidth, num, time);
                segments.Add(new Uri(repBase, segRel).AbsoluteUri);
            }
        }

        return (initUri, segments);
    }

    private static string ReplaceTemplateTokens(string pattern, string repId, long bandwidth, long number, long time)
    {
        string result = pattern
            .Replace("$RepresentationID$", repId, StringComparison.Ordinal)
            .Replace("$Bandwidth$", bandwidth.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("$Time$", time.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        result = NumberTokenRegex().Replace(result, m =>
        {
            if (m.Groups[1].Success && int.TryParse(m.Groups[1].Value, out int width))
            {
                return number.ToString($"D{width}", CultureInfo.InvariantCulture);
            }

            return number.ToString(CultureInfo.InvariantCulture);
        });

        return result;
    }

    private static Uri ResolveBaseUrl(Uri currentBase, XElement element)
    {
        XElement? baseEl = ElementsByLocalName(element, "BaseURL").FirstOrDefault();
        if (baseEl is null || string.IsNullOrWhiteSpace(baseEl.Value))
        {
            return currentBase;
        }

        return new Uri(currentBase, baseEl.Value.Trim());
    }

    private static IEnumerable<XElement> ElementsByLocalName(XElement parent, string localName) =>
        parent.Elements().Where(e => string.Equals(e.Name.LocalName, localName, StringComparison.Ordinal));

    private static TimeSpan? ParseIsoDuration(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            return XmlConvert.ToTimeSpan(value.Trim());
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
