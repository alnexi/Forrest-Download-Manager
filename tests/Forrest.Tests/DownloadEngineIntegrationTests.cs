using System.Diagnostics;
using System.Security.Cryptography;
using Forrest.Core.Engine;
using Forrest.Core.Models;
using Forrest.Core.Persistence;
using Forrest.Tests.Infrastructure;

namespace Forrest.Tests;

public sealed class DownloadEngineIntegrationTests : IAsyncLifetime
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly string _downloadDir;
    private TestHttpServer _server = null!;

    public DownloadEngineIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "ForrestEngineTests_" + Guid.NewGuid().ToString("N"));
        _dbPath = Path.Combine(_tempDir, "forrest.db");
        _downloadDir = Path.Combine(_tempDir, "downloads");
        Directory.CreateDirectory(_downloadDir);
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
    public async Task MultiSegmentDownload_WithSlowSegment_TriggersDynamicWorkStealingAndMatchesSha256()
    {
        byte[] payload = CreateDeterministicPayload(6 * 1024 * 1024, seed: 101);
        string expectedSha = Convert.ToHexStringLower(SHA256.HashData(payload));

        string url = _server.MapRoute("/steal.bin", new TestHttpRoute
        {
            Payload = payload,
            SupportsRanges = true,
            SlowZeroStartChunkDelayMs = 35
        });

        await using DownloadManager manager = await DownloadManager.CreateAsync(_dbPath);

        DownloadItem item = await manager.EnqueueDownloadAsync(url, new DownloadRequestOptions
        {
            MaxConnections = 8,
            SaveDirectory = _downloadDir,
            ExpectedSha256 = expectedSha
        });

        DownloadItem completed = await manager.WaitForCompletionAsync(item.Id);

        Assert.Equal(DownloadStatus.Completed, completed.Status);
        Assert.Equal(expectedSha, completed.ComputedSha256);

        string outputPath = Path.Combine(completed.SaveDirectory, completed.FileName);
        Assert.True(File.Exists(outputPath));
        Assert.Equal(expectedSha, await ComputeFileSha256Async(outputPath));

        IReadOnlyList<DownloadSegment> segments = await manager.GetSegmentsAsync(item.Id);
        Assert.True(segments.Count > 8, $"Expected dynamic work-stealing to split into > 8 segments, got {segments.Count}.");
    }

    [Fact]
    public async Task NonRangeAndChunkedUnknownLength_FallbackToSingleStreamAndMatchSha256()
    {
        byte[] nonRangePayload = CreateDeterministicPayload(512 * 1024, seed: 202);
        string nonRangeSha = Convert.ToHexStringLower(SHA256.HashData(nonRangePayload));
        string nonRangeUrl = _server.MapRoute("/nonrange.dat", new TestHttpRoute
        {
            Payload = nonRangePayload,
            SupportsRanges = false
        });

        byte[] chunkedPayload = CreateDeterministicPayload(384 * 1024, seed: 303);
        string chunkedSha = Convert.ToHexStringLower(SHA256.HashData(chunkedPayload));
        string chunkedUrl = _server.MapRoute("/chunked.dat", new TestHttpRoute
        {
            Payload = chunkedPayload,
            SupportsRanges = false,
            ChunkedUnknownLength = true
        });

        await using DownloadManager manager = await DownloadManager.CreateAsync(_dbPath);

        DownloadItem item1 = await manager.EnqueueDownloadAsync(nonRangeUrl, new DownloadRequestOptions
        {
            MaxConnections = 8,
            SaveDirectory = _downloadDir
        });
        DownloadItem item2 = await manager.EnqueueDownloadAsync(chunkedUrl, new DownloadRequestOptions
        {
            MaxConnections = 8,
            SaveDirectory = _downloadDir
        });

        DownloadItem done1 = await manager.WaitForCompletionAsync(item1.Id);
        DownloadItem done2 = await manager.WaitForCompletionAsync(item2.Id);

        Assert.Equal(DownloadStatus.Completed, done1.Status);
        Assert.Equal(nonRangeSha, done1.ComputedSha256);
        Assert.Equal(nonRangeSha, await ComputeFileSha256Async(Path.Combine(done1.SaveDirectory, done1.FileName)));

        Assert.Equal(DownloadStatus.Completed, done2.Status);
        Assert.Equal(chunkedSha, done2.ComputedSha256);
        Assert.Equal(chunkedSha, await ComputeFileSha256Async(Path.Combine(done2.SaveDirectory, done2.FileName)));
    }

    [Fact]
    public async Task PauseDisposeAndResumeInNewManager_CompletesWithExactSha256()
    {
        byte[] payload = CreateDeterministicPayload(4 * 1024 * 1024, seed: 404);
        string expectedSha = Convert.ToHexStringLower(SHA256.HashData(payload));

        string url = _server.MapRoute("/pause-resume.bin", new TestHttpRoute
        {
            Payload = payload,
            SupportsRanges = true,
            GlobalChunkDelayMs = 20
        });

        Guid downloadId;
        await using (DownloadManager manager1 = await DownloadManager.CreateAsync(_dbPath))
        {
            DownloadItem item = await manager1.EnqueueDownloadAsync(url, new DownloadRequestOptions
            {
                MaxConnections = 4,
                SaveDirectory = _downloadDir
            });
            downloadId = item.Id;

            await WaitUntilAsync(async () =>
            {
                DownloadItem? current = await manager1.GetDownloadAsync(downloadId);
                return current is not null && current.DownloadedBytes >= 256 * 1024;
            }, TimeSpan.FromSeconds(10));

            await manager1.PauseDownloadAsync(downloadId);
            DownloadItem? paused = await manager1.GetDownloadAsync(downloadId);
            Assert.NotNull(paused);
            Assert.Equal(DownloadStatus.Paused, paused.Status);
            Assert.InRange(paused.DownloadedBytes, 1, payload.Length - 1);
        }

        // Brand-new DownloadManager pointing to the same SQLite database
        await using DownloadManager manager2 = await DownloadManager.CreateAsync(_dbPath);
        await manager2.ResumeDownloadAsync(downloadId);
        DownloadItem completed = await manager2.WaitForCompletionAsync(downloadId);

        Assert.Equal(DownloadStatus.Completed, completed.Status);
        Assert.Equal(expectedSha, completed.ComputedSha256);
        Assert.Equal(expectedSha, await ComputeFileSha256Async(Path.Combine(completed.SaveDirectory, completed.FileName)));
    }

    [Fact]
    public async Task RefreshDownloadAddress_ResumesFromExistingBytesWithoutRestarting()
    {
        byte[] payload = CreateDeterministicPayload(3 * 1024 * 1024, seed: 505);
        string expectedSha = Convert.ToHexStringLower(SHA256.HashData(payload));

        var expiredRoute = new TestHttpRoute
        {
            Payload = payload,
            SupportsRanges = true,
            GlobalChunkDelayMs = 15,
            ExpireAfterTotalBytesServed = 900 * 1024
        };
        var refreshedRoute = new TestHttpRoute
        {
            Payload = payload,
            SupportsRanges = true,
            ETag = "\"forrest-refreshed-etag\""
        };

        string expiredUrl = _server.MapRoute("/expired", expiredRoute);
        string refreshedUrl = _server.MapRoute("/refreshed", refreshedRoute);

        await using DownloadManager manager = await DownloadManager.CreateAsync(_dbPath);

        DownloadItem item = await manager.EnqueueDownloadAsync(expiredUrl, new DownloadRequestOptions
        {
            MaxConnections = 4,
            SaveDirectory = _downloadDir
        });

        DownloadItem failed = await manager.WaitForCompletionAsync(item.Id);
        Assert.Equal(DownloadStatus.Failed, failed.Status);
        Assert.True(failed.DownloadedBytes > 0, "Expected partial progress before expiration.");

        long bytesBeforeRefresh = failed.DownloadedBytes;

        DownloadItem refreshed = await manager.RefreshDownloadAddressAsync(item.Id, refreshedUrl);
        Assert.Equal(DownloadStatus.Paused, refreshed.Status);
        Assert.Equal(refreshedUrl, refreshed.Url);
        Assert.Equal(bytesBeforeRefresh, refreshed.DownloadedBytes);

        await manager.ResumeDownloadAsync(item.Id);
        DownloadItem completed = await manager.WaitForCompletionAsync(item.Id);

        Assert.Equal(DownloadStatus.Completed, completed.Status);
        Assert.Equal(expectedSha, completed.ComputedSha256);
        Assert.Equal(expectedSha, await ComputeFileSha256Async(Path.Combine(completed.SaveDirectory, completed.FileName)));
        Assert.True(
            Interlocked.Read(ref refreshedRoute.RangeBytesServed) < payload.Length,
            "Refreshed URL should only transfer remaining byte ranges, not restart from 0.");
    }

    [Fact]
    public async Task BandwidthLimiter_EnforcesPerDownloadAndGlobalLimitsAndSupportsLiveUpdates()
    {
        byte[] payload = CreateDeterministicPayload(1024 * 1024, seed: 606); // 1 MB
        string expectedSha = Convert.ToHexStringLower(SHA256.HashData(payload));

        string url = _server.MapRoute("/throttled.bin", new TestHttpRoute
        {
            Payload = payload,
            SupportsRanges = true
        });

        await using DownloadManager manager = await DownloadManager.CreateAsync(_dbPath);

        // Cap per-download at 256 KB/s -> 1 MB should take ~3.5-4.5s, then remove cap mid-download after 1.2s
        var sw = Stopwatch.StartNew();
        DownloadItem item = await manager.EnqueueDownloadAsync(url, new DownloadRequestOptions
        {
            MaxConnections = 4,
            SpeedLimitBytesPerSec = 256 * 1024,
            SaveDirectory = _downloadDir
        });

        await Task.Delay(1200);
        DownloadItem? mid = await manager.GetDownloadAsync(item.Id);
        Assert.NotNull(mid);
        Assert.NotEqual(DownloadStatus.Completed, mid.Status);

        // Live-update limit to unlimited (0) and also exercise global limiter update
        manager.SetGlobalSpeedLimit(512 * 1024);
        await manager.SetDownloadSpeedLimitAsync(item.Id, 0);
        manager.SetGlobalSpeedLimit(0);

        DownloadItem completed = await manager.WaitForCompletionAsync(item.Id);
        sw.Stop();

        Assert.Equal(DownloadStatus.Completed, completed.Status);
        Assert.Equal(expectedSha, completed.ComputedSha256);
        Assert.True(sw.ElapsedMilliseconds >= 1100, $"Expected throttled phase to hold transfer >= 1.1s, elapsed {sw.ElapsedMilliseconds}ms.");
    }

    [Fact]
    public async Task Transient503Errors_AutomaticallyRetryAndComplete()
    {
        byte[] payload = CreateDeterministicPayload(512 * 1024, seed: 707);
        string expectedSha = Convert.ToHexStringLower(SHA256.HashData(payload));

        string url = _server.MapRoute("/flaky.bin", new TestHttpRoute
        {
            Payload = payload,
            SupportsRanges = true,
            FailFirstNRequestsWith503 = 2
        });

        await using var db = new ForrestDatabase(_dbPath);
        await db.InitializeAsync();
        var settings = new SqliteSettingsRepository(db);
        await settings.SetAsync(SettingKeys.RetryBaseDelaySeconds, "1");

        await using var manager = new DownloadManager(db);
        await manager.InitializeAsync();

        DownloadItem item = await manager.EnqueueDownloadAsync(url, new DownloadRequestOptions
        {
            MaxConnections = 4,
            SaveDirectory = _downloadDir
        });

        DownloadItem completed = await manager.WaitForCompletionAsync(item.Id);
        Assert.Equal(DownloadStatus.Completed, completed.Status);
        Assert.Equal(expectedSha, completed.ComputedSha256);
    }

    [Fact]
    public async Task UrlProber_Head405FallbackToRangeGet_DetectsResumeAndLength()
    {
        byte[] payload = CreateDeterministicPayload(256 * 1024, seed: 808);
        string url = _server.MapRoute("/nohead.zip", new TestHttpRoute
        {
            Payload = payload,
            SupportsRanges = true,
            RejectHeadWith405 = true,
            ContentDisposition = "attachment; filename=\"custom-package.zip\""
        });

        await using DownloadManager manager = await DownloadManager.CreateAsync(_dbPath);
        UrlProbeResult probe = await manager.ProbeUrlAsync(url);

        Assert.True(probe.SupportsResume);
        Assert.Equal(payload.Length, probe.TotalBytes);
        Assert.Equal("custom-package.zip", probe.FileName);
    }

    private static byte[] CreateDeterministicPayload(int sizeBytes, int seed)
    {
        byte[] data = new byte[sizeBytes];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static async Task<string> ComputeFileSha256Async(string path)
    {
        await using FileStream fs = File.OpenRead(path);
        byte[] hash = await SHA256.HashDataAsync(fs);
        return Convert.ToHexStringLower(hash);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (await predicate())
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Condition was not met within {timeout}.");
    }
}
