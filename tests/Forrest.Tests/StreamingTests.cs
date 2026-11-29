using System.Security.Cryptography;
using System.Text;
using Forrest.Core.Streaming;
using Forrest.Tests.Infrastructure;

namespace Forrest.Tests;

public sealed class StreamingTests : IAsyncLifetime
{
    private readonly string _tempDir;
    private TestHttpServer _server = null!;

    public StreamingTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "ForrestStreamTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public Task InitializeAsync()
    {
        _server = new TestHttpServer();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task HlsStream_ProbesVariantsAndDownloadsAllSegmentsWithExactSha256()
    {
        byte[][] segments = new byte[6][];
        using var expectedConcat = new MemoryStream();
        var rng = new Random(1234);

        var mediaBuilder = new StringBuilder();
        mediaBuilder.AppendLine("#EXTM3U");
        mediaBuilder.AppendLine("#EXT-X-VERSION:3");
        mediaBuilder.AppendLine("#EXT-X-TARGETDURATION:4");
        mediaBuilder.AppendLine("#EXT-X-MEDIA-SEQUENCE:0");

        for (int i = 0; i < segments.Length; i++)
        {
            segments[i] = new byte[48 * 1024];
            rng.NextBytes(segments[i]);
            expectedConcat.Write(segments[i]);

            _server.MapRoute($"/hls/720p/seg_{i}.ts", new TestHttpRoute
            {
                Payload = segments[i],
                ContentType = "video/mp2t"
            });

            mediaBuilder.AppendLine("#EXTINF:4.0,");
            mediaBuilder.AppendLine($"seg_{i}.ts");
        }
        mediaBuilder.AppendLine("#EXT-X-ENDLIST");

        string expectedSha = Convert.ToHexStringLower(SHA256.HashData(expectedConcat.ToArray()));

        _server.MapRoute("/hls/720p/playlist.m3u8", new TestHttpRoute
        {
            Payload = Encoding.UTF8.GetBytes(mediaBuilder.ToString()),
            ContentType = "application/vnd.apple.mpegurl"
        });
        _server.MapRoute("/hls/480p/playlist.m3u8", new TestHttpRoute
        {
            Payload = Encoding.UTF8.GetBytes("#EXTM3U\n#EXT-X-ENDLIST\n"),
            ContentType = "application/vnd.apple.mpegurl"
        });

        string masterPlaylist = """
            #EXTM3U
            #EXT-X-STREAM-INF:BANDWIDTH=1000000,RESOLUTION=854x480,CODECS="avc1.4d401e"
            480p/playlist.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=2500000,RESOLUTION=1280x720,CODECS="avc1.4d401f"
            720p/playlist.m3u8
            """;

        string masterUrl = _server.MapRoute("/hls/master.m3u8", new TestHttpRoute
        {
            Payload = Encoding.UTF8.GetBytes(masterPlaylist),
            ContentType = "application/vnd.apple.mpegurl"
        });

        using var service = new StreamDownloadService();
        StreamProbeResult probe = await service.ProbeStreamAsync(masterUrl);
        Assert.Equal(StreamFormat.Hls, probe.Format);
        Assert.Equal(2, probe.Variants.Count);
        Assert.Equal("1280x720", probe.Variants[0].ResolutionLabel);
        Assert.Equal(2_500_000, probe.Variants[0].BandwidthBps);

        string outputPath = Path.Combine(_tempDir, "video_720p.ts");
        var reports = new List<StreamProgressSnapshot>();
        var progress = new Progress<StreamProgressSnapshot>(s => reports.Add(s));

        StreamDownloadResult result = await service.DownloadStreamAsync(new StreamDownloadRequest
        {
            Url = masterUrl,
            OutputFilePath = outputPath,
            MaxConnections = 4
        }, progress);

        Assert.Equal(6, result.TotalSegments);
        Assert.Equal(expectedConcat.Length, result.TotalBytes);
        Assert.Equal(expectedSha, result.ComputedSha256);

        byte[] actualHash = SHA256.HashData(await File.ReadAllBytesAsync(outputPath));
        Assert.Equal(expectedSha, Convert.ToHexStringLower(actualHash));
    }

    [Fact]
    public void DashManifestParser_ParsesSegmentTemplateRepresentations()
    {
        string mpdXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" mediaPresentationDuration="PT12S">
              <Period>
                <AdaptationSet mimeType="video/mp4" contentType="video">
                  <SegmentTemplate timescale="1000" duration="4000" startNumber="1" initialization="$RepresentationID$/init.mp4" media="$RepresentationID$/seg-$Number%03d$.m4s" />
                  <Representation id="v1080" bandwidth="5000000" width="1920" height="1080" codecs="avc1.640028" />
                  <Representation id="v720" bandwidth="2500000" width="1280" height="720" codecs="avc1.4d401f" />
                </AdaptationSet>
                <AdaptationSet mimeType="audio/mp4" contentType="audio" lang="en">
                  <SegmentTemplate timescale="1000" duration="4000" startNumber="1" initialization="audio/init.mp4" media="audio/seg-$Number$.m4s" />
                  <Representation id="a128" bandwidth="128000" codecs="mp4a.40.2" />
                </AdaptationSet>
              </Period>
            </MPD>
            """;

        DashManifest manifest = DashManifestParser.Parse(mpdXml, new Uri("https://cdn.example.com/dash/stream.mpd"));

        Assert.Equal(TimeSpan.FromSeconds(12), manifest.MediaPresentationDuration);
        Assert.Equal(3, manifest.Variants.Count);

        StreamVariant top = manifest.Variants[0];
        Assert.Equal("v1080", top.Id);
        Assert.Equal("1920x1080", top.ResolutionLabel);
        Assert.Equal("https://cdn.example.com/dash/v1080/init.mp4", top.InitSegmentUri);
        Assert.Equal(3, top.PreResolvedSegmentUris!.Count);
        Assert.Equal("https://cdn.example.com/dash/v1080/seg-001.m4s", top.PreResolvedSegmentUris[0]);
        Assert.Equal("https://cdn.example.com/dash/v1080/seg-003.m4s", top.PreResolvedSegmentUris[2]);

        StreamVariant audio = manifest.Variants.First(v => v.IsAudioOnly);
        Assert.Equal("a128", audio.Id);
        Assert.Equal("en", audio.Language);
    }
}
