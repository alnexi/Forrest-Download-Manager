using System.Security.Cryptography;
using Forrest.Core.Engine;
using Forrest.Core.Models;
using Forrest.Core.Services;

namespace Forrest.Core.Streaming;

/// <summary>
/// Probes and downloads HLS (.m3u8) and MPEG-DASH (.mpd) segmented media streams concurrently.
/// </summary>
public sealed class StreamDownloadService : IDisposable
{
    private readonly HttpClient _sharedClient;
    private readonly bool _ownsClient;
    private readonly IMediaMuxer _muxer;
    private readonly BandwidthLimiter? _sharedLimiter;

    public StreamDownloadService(IMediaMuxer? muxer = null, BandwidthLimiter? sharedLimiter = null)
    {
        _sharedClient = HttpClientFactory.CreateClient();
        _ownsClient = true;
        _muxer = muxer ?? new FFmpegMediaMuxer();
        _sharedLimiter = sharedLimiter;
    }

    internal StreamDownloadService(HttpClient client, IMediaMuxer? muxer = null, BandwidthLimiter? sharedLimiter = null)
    {
        _sharedClient = client;
        _ownsClient = false;
        _muxer = muxer ?? new FFmpegMediaMuxer();
        _sharedLimiter = sharedLimiter;
    }

    public async Task<StreamProbeResult> ProbeStreamAsync(
        string url,
        DownloadRequestOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);

        (string manifestText, Uri finalUri) = await FetchStringAsync(url, options, cancellationToken).ConfigureAwait(false);

        if (manifestText.Contains("#EXTM3U", StringComparison.OrdinalIgnoreCase))
        {
            if (HlsManifestParser.IsMasterPlaylist(manifestText))
            {
                HlsMasterPlaylist master = HlsManifestParser.ParseMaster(manifestText, finalUri);
                return new StreamProbeResult(url, StreamFormat.Hls, master.Variants);
            }

            HlsMediaPlaylist media = HlsManifestParser.ParseMedia(manifestText, finalUri);
            var singleVariant = new StreamVariant
            {
                Id = "hls-default",
                BandwidthBps = 0,
                Uri = finalUri.AbsoluteUri,
                InitSegmentUri = media.InitSegmentUri,
                PreResolvedSegmentUris = media.Segments.Select(s => s.Uri).ToList()
            };
            return new StreamProbeResult(url, StreamFormat.Hls, [singleVariant]);
        }

        if (manifestText.Contains("<MPD", StringComparison.OrdinalIgnoreCase))
        {
            DashManifest dash = DashManifestParser.Parse(manifestText, finalUri);
            return new StreamProbeResult(url, StreamFormat.Dash, dash.Variants);
        }

        throw new InvalidDataException("URL did not return a recognized HLS (.m3u8) or MPEG-DASH (.mpd) manifest.");
    }

    public async Task<StreamDownloadResult> DownloadStreamAsync(
        StreamDownloadRequest request,
        IProgress<StreamProgressSnapshot>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Url);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OutputFilePath);

        StreamProbeResult probe = await ProbeStreamAsync(request.Url, request.RequestOptions, cancellationToken)
            .ConfigureAwait(false);

        if (probe.Variants.Count == 0)
        {
            throw new InvalidDataException("No playable variants found in stream manifest.");
        }

        StreamVariant selected = !string.IsNullOrWhiteSpace(request.VariantId)
            ? probe.Variants.FirstOrDefault(v => string.Equals(v.Id, request.VariantId, StringComparison.OrdinalIgnoreCase))
              ?? throw new KeyNotFoundException($"Variant '{request.VariantId}' not found.")
            : probe.Variants.FirstOrDefault(v => !v.IsAudioOnly) ?? probe.Variants[0];

        (string? videoInit, List<string> videoSegments) = await ResolveSegmentListAsync(
            probe.Format, selected, request.RequestOptions, cancellationToken).ConfigureAwait(false);

        string? audioInit = null;
        List<string> audioSegments = [];
        if (!string.IsNullOrWhiteSpace(selected.AudioUri))
        {
            var audioVariant = new StreamVariant
            {
                Id = "audio",
                Uri = selected.AudioUri,
                IsAudioOnly = true
            };
            (audioInit, audioSegments) = await ResolveSegmentListAsync(
                probe.Format, audioVariant, request.RequestOptions, cancellationToken).ConfigureAwait(false);
        }

        string tempDir = request.OutputFilePath + ".fdm_segments";
        Directory.CreateDirectory(tempDir);

        string? outDir = Path.GetDirectoryName(Path.GetFullPath(request.OutputFilePath));
        if (!string.IsNullOrWhiteSpace(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        using var perStreamLimiter = new BandwidthLimiter(request.SpeedLimitBytesPerSec ?? 0);
        var speedCalc = new SpeedCalculator();
        int totalSegments = (videoInit is not null ? 1 : 0) + videoSegments.Count +
                            (audioInit is not null ? 1 : 0) + audioSegments.Count;
        int completedSegments = 0;
        long totalDownloadedBytes = 0;

        int maxConn = Math.Clamp(request.MaxConnections, 1, 32);

        List<string> videoFiles = await DownloadTrackSegmentsAsync(
            tempDir,
            prefix: "v",
            videoInit,
            videoSegments,
            maxConn,
            perStreamLimiter,
            request.RequestOptions,
            bytes =>
            {
                speedCalc.RecordBytes(bytes);
                Interlocked.Add(ref totalDownloadedBytes, bytes);
            },
            () =>
            {
                int done = Interlocked.Increment(ref completedSegments);
                EmitProgress(progress, done, totalSegments, Volatile.Read(ref totalDownloadedBytes), speedCalc);
            },
            cancellationToken).ConfigureAwait(false);

        List<string> audioFiles = audioSegments.Count > 0
            ? await DownloadTrackSegmentsAsync(
                tempDir,
                prefix: "a",
                audioInit,
                audioSegments,
                maxConn,
                perStreamLimiter,
                request.RequestOptions,
                bytes =>
                {
                    speedCalc.RecordBytes(bytes);
                    Interlocked.Add(ref totalDownloadedBytes, bytes);
                },
                () =>
                {
                    int done = Interlocked.Increment(ref completedSegments);
                    EmitProgress(progress, done, totalSegments, Volatile.Read(ref totalDownloadedBytes), speedCalc);
                },
                cancellationToken).ConfigureAwait(false)
            : [];

        string tempMergedVideo = Path.Combine(tempDir, "merged_video.bin");
        await ConcatenateFilesAsync(videoFiles, tempMergedVideo, cancellationToken).ConfigureAwait(false);

        bool usedMuxer = false;
        if (audioFiles.Count > 0 && await _muxer.IsAvailableAsync(cancellationToken).ConfigureAwait(false))
        {
            string tempMergedAudio = Path.Combine(tempDir, "merged_audio.bin");
            await ConcatenateFilesAsync(audioFiles, tempMergedAudio, cancellationToken).ConfigureAwait(false);
            await _muxer.MuxAsync([tempMergedVideo, tempMergedAudio], request.OutputFilePath, cancellationToken)
                .ConfigureAwait(false);
            usedMuxer = true;
        }
        else
        {
            if (File.Exists(request.OutputFilePath))
            {
                File.Delete(request.OutputFilePath);
            }

            File.Move(tempMergedVideo, request.OutputFilePath);
        }

        string sha256;
        await using (FileStream fs = File.OpenRead(request.OutputFilePath))
        {
            byte[] hash = await SHA256.HashDataAsync(fs, cancellationToken).ConfigureAwait(false);
            sha256 = Convert.ToHexStringLower(hash);
        }

        long finalLength = new FileInfo(request.OutputFilePath).Length;

        try
        {
            Directory.Delete(tempDir, recursive: true);
        }
        catch
        {
            // Best-effort temp folder cleanup
        }

        return new StreamDownloadResult(request.OutputFilePath, finalLength, totalSegments, sha256, usedMuxer);
    }

    private async Task<(string? InitUri, List<string> Segments)> ResolveSegmentListAsync(
        StreamFormat format,
        StreamVariant variant,
        DownloadRequestOptions? options,
        CancellationToken ct)
    {
        if (variant.PreResolvedSegmentUris is { Count: > 0 })
        {
            return (variant.InitSegmentUri, variant.PreResolvedSegmentUris.ToList());
        }

        if (format == StreamFormat.Hls)
        {
            (string text, Uri finalUri) = await FetchStringAsync(variant.Uri, options, ct).ConfigureAwait(false);
            HlsMediaPlaylist media = HlsManifestParser.ParseMedia(text, finalUri);
            return (media.InitSegmentUri, media.Segments.Select(s => s.Uri).ToList());
        }

        return (variant.InitSegmentUri, [variant.Uri]);
    }

    private async Task<List<string>> DownloadTrackSegmentsAsync(
        string tempDir,
        string prefix,
        string? initUri,
        List<string> segmentUris,
        int maxConcurrency,
        BandwidthLimiter perStreamLimiter,
        DownloadRequestOptions? options,
        Action<int> onBytesReceived,
        Action onSegmentCompleted,
        CancellationToken ct)
    {
        var allUris = new List<(int Index, string Uri)>(segmentUris.Count + 1);
        int idx = 0;
        if (!string.IsNullOrWhiteSpace(initUri))
        {
            allUris.Add((idx++, initUri));
        }

        foreach (string segUri in segmentUris)
        {
            allUris.Add((idx++, segUri));
        }

        string[] outputPaths = new string[allUris.Count];
        using var gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);

        HttpClient client = _sharedClient;
        bool ownsClient = false;
        if (options?.Proxy is { RequiresCustomProxy: true } || options?.Proxy is { Type: ProxyType.None })
        {
            client = HttpClientFactory.CreateClient(options.Proxy);
            ownsClient = true;
        }

        try
        {
            IEnumerable<Task> tasks = allUris.Select(async entry =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    string segPath = Path.Combine(tempDir, $"{prefix}_{entry.Index:D6}.seg");
                    outputPaths[entry.Index] = segPath;

                    // Support resume by skipping already completed segment files
                    string doneMarker = segPath + ".done";
                    if (File.Exists(segPath) && File.Exists(doneMarker))
                    {
                        onBytesReceived((int)Math.Min(int.MaxValue, new FileInfo(segPath).Length));
                        onSegmentCompleted();
                        return;
                    }

                    using HttpRequestMessage req = HttpClientFactory.BuildRequest(HttpMethod.Get, entry.Uri, options);
                    using HttpResponseMessage resp = await client
                        .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                        .ConfigureAwait(false);
                    resp.EnsureSuccessStatusCode();

                    await using Stream src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using (var dst = new FileStream(segPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                    {
                        byte[] buffer = new byte[65536];
                        while (true)
                        {
                            int maxRead = buffer.Length;
                            int g1 = await perStreamLimiter.AcquireAsync(maxRead, ct).ConfigureAwait(false);
                            int g2 = _sharedLimiter is not null
                                ? await _sharedLimiter.AcquireAsync(g1, ct).ConfigureAwait(false)
                                : g1;
                            if (g2 < g1)
                            {
                                perStreamLimiter.Refund(g1 - g2);
                            }

                            int read = await src.ReadAsync(buffer.AsMemory(0, g2), ct).ConfigureAwait(false);
                            if (read < g2)
                            {
                                perStreamLimiter.Refund(g2 - read);
                                _sharedLimiter?.Refund(g2 - read);
                            }

                            if (read == 0)
                            {
                                break;
                            }

                            await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                            onBytesReceived(read);
                        }
                    }

                    await File.WriteAllTextAsync(doneMarker, string.Empty, ct).ConfigureAwait(false);
                    onSegmentCompleted();
                }
                finally
                {
                    gate.Release();
                }
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);
            return outputPaths.ToList();
        }
        finally
        {
            if (ownsClient)
            {
                client.Dispose();
            }
        }
    }

    private async Task<(string Text, Uri FinalUri)> FetchStringAsync(
        string url,
        DownloadRequestOptions? options,
        CancellationToken ct)
    {
        HttpClient client = _sharedClient;
        bool ownsClient = false;
        if (options?.Proxy is { RequiresCustomProxy: true } || options?.Proxy is { Type: ProxyType.None })
        {
            client = HttpClientFactory.CreateClient(options.Proxy);
            ownsClient = true;
        }

        try
        {
            using HttpRequestMessage req = HttpClientFactory.BuildRequest(HttpMethod.Get, url, options);
            using HttpResponseMessage resp = await client.SendAsync(req, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            Uri finalUri = resp.RequestMessage?.RequestUri ?? new Uri(url);
            return (text, finalUri);
        }
        finally
        {
            if (ownsClient)
            {
                client.Dispose();
            }
        }
    }

    private static async Task ConcatenateFilesAsync(
        IReadOnlyList<string> partFiles,
        string outputPath,
        CancellationToken ct)
    {
        await using var output = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 131072, useAsync: true);
        foreach (string part in partFiles)
        {
            await using var input = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, useAsync: true);
            await input.CopyToAsync(output, 131072, ct).ConfigureAwait(false);
        }
    }

    private static void EmitProgress(
        IProgress<StreamProgressSnapshot>? progress,
        int completedSegments,
        int totalSegments,
        long downloadedBytes,
        SpeedCalculator speedCalc)
    {
        if (progress is null)
        {
            return;
        }

        double speed = speedCalc.GetBytesPerSecond();
        TimeSpan? eta = null;
        if (completedSegments > 0 && completedSegments < totalSegments && speed > 0)
        {
            double avgBytesPerSeg = downloadedBytes / (double)completedSegments;
            double remainingBytes = avgBytesPerSeg * (totalSegments - completedSegments);
            eta = TimeSpan.FromSeconds(remainingBytes / speed);
        }

        progress.Report(new StreamProgressSnapshot(
            completedSegments,
            totalSegments,
            downloadedBytes,
            speed,
            eta));
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _sharedClient.Dispose();
        }
    }
}
