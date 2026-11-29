using System.Collections.Concurrent;
using System.Security.Cryptography;
using Forrest.Core.Engine;
using Forrest.Core.Models;
using Forrest.Core.Persistence;
using Forrest.Core.Scheduling;
using Forrest.Tests.Infrastructure;

namespace Forrest.Tests;

public sealed class QueueSchedulerTests : IAsyncLifetime
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly string _downloadDir;
    private TestHttpServer _server = null!;

    public QueueSchedulerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "ForrestSchedTests_" + Guid.NewGuid().ToString("N"));
        _dbPath = Path.Combine(_tempDir, "forrest_sched.db");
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
    public async Task QueueExecution_EnforcesMaxConcurrencyAndRespectsSortOrder()
    {
        byte[] payload = CreateBytes(256 * 1024, 1);
        string url = _server.MapRoute("/qfile.bin", new TestHttpRoute
        {
            Payload = payload,
            SupportsRanges = true,
            GlobalChunkDelayMs = 25
        });

        await using var db = new ForrestDatabase(_dbPath);
        await db.InitializeAsync();
        var queueRepo = new SqliteQueueRepository(db);
        var downloadRepo = new SqliteDownloadRepository(db);
        var powerMock = new RecordingPowerExecutor();

        DownloadQueue customQueue = await queueRepo.AddAsync(new DownloadQueue
        {
            Name = "Batch Queue",
            MaxConcurrentDownloads = 2,
            PostCompletionAction = PostCompletionAction.Shutdown,
            IsEnabled = true
        });

        await using var manager = new DownloadManager(db);
        await manager.InitializeAsync();

        var startOrder = new ConcurrentQueue<Guid>();
        int currentActive = 0;
        int peakActive = 0;

        manager.StateChanged += (_, e) =>
        {
            if (e.NewStatus == DownloadStatus.Downloading)
            {
                startOrder.Enqueue(e.DownloadId);
                int now = Interlocked.Increment(ref currentActive);
                int prevPeak;
                do
                {
                    prevPeak = Volatile.Read(ref peakActive);
                } while (now > prevPeak && Interlocked.CompareExchange(ref peakActive, now, prevPeak) != prevPeak);
            }
            else if (e.PreviousStatus == DownloadStatus.Downloading &&
                     e.NewStatus is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Cancelled or DownloadStatus.Paused)
            {
                Interlocked.Decrement(ref currentActive);
            }
        };

        using var scheduler = new QueueSchedulerService(queueRepo, downloadRepo, manager, powerMock);

        var ids = new List<Guid>();
        for (int i = 0; i < 4; i++)
        {
            DownloadItem dl = await manager.EnqueueDownloadAsync(url, new DownloadRequestOptions
            {
                SaveDirectory = _downloadDir,
                PreferredFileName = $"item_{i}.bin",
                QueueId = customQueue.Id,
                MaxConnections = 2
            }, startImmediately: false);
            ids.Add(dl.Id);
        }

        // Reverse order: [3, 2, 1, 0]
        Guid[] expectedOrder = [ids[3], ids[2], ids[1], ids[0]];
        await scheduler.ReorderQueueAsync(customQueue.Id, expectedOrder);

        var queueDoneTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.QueueCompleted += (_, qId) =>
        {
            if (qId == customQueue.Id) queueDoneTcs.TrySetResult();
        };

        await scheduler.StartQueueAsync(customQueue.Id);
        await queueDoneTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.True(peakActive <= 2, $"Peak concurrency exceeded queue limit of 2 (was {peakActive}).");
        Assert.Equal(expectedOrder, startOrder.ToArray());
        Assert.Single(powerMock.ExecutedActions);
        Assert.Equal(PostCompletionAction.Shutdown, powerMock.ExecutedActions[0]);
    }

    [Fact]
    public async Task ScheduledQueue_WithFakeTimeProvider_StartsAndStopsAutomatically()
    {
        byte[] payload = CreateBytes(2 * 1024 * 1024, 2);
        string url = _server.MapRoute("/scheduled.bin", new TestHttpRoute
        {
            Payload = payload,
            SupportsRanges = true,
            GlobalChunkDelayMs = 30
        });

        // Monday 2026-11-30 09:55:00Z
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 9, 55, 0, TimeSpan.Zero));

        await using var db = new ForrestDatabase(_dbPath);
        await db.InitializeAsync();
        var queueRepo = new SqliteQueueRepository(db);
        var downloadRepo = new SqliteDownloadRepository(db);
        var powerMock = new RecordingPowerExecutor();

        DownloadQueue scheduledQueue = await queueRepo.AddAsync(new DownloadQueue
        {
            Name = "Night Window",
            MaxConcurrentDownloads = 1,
            StartTimeUtc = "10:00",
            StopTimeUtc = "10:30",
            DaysOfWeekMask = 1 << (int)DayOfWeek.Monday,
            IsEnabled = true
        });

        await using var manager = new DownloadManager(db);
        await manager.InitializeAsync();
        await using var scheduler = new QueueSchedulerService(queueRepo, downloadRepo, manager, powerMock, fakeTime);
        scheduler.Start(TimeSpan.FromSeconds(1));

        DownloadItem dl = await manager.EnqueueDownloadAsync(url, new DownloadRequestOptions
        {
            SaveDirectory = _downloadDir,
            QueueId = scheduledQueue.Id,
            MaxConnections = 2
        }, startImmediately: false);

        // Advance to 10:00:00Z -> Start trigger fires
        fakeTime.Advance(TimeSpan.FromMinutes(5));
        await WaitUntilAsync(async () =>
        {
            DownloadItem? cur = await manager.GetDownloadAsync(dl.Id);
            return cur?.Status == DownloadStatus.Downloading;
        }, TimeSpan.FromSeconds(10));

        // Advance to 10:30:00Z -> Stop trigger fires and pauses active downloads
        fakeTime.Advance(TimeSpan.FromMinutes(30));
        await WaitUntilAsync(async () =>
        {
            DownloadItem? cur = await manager.GetDownloadAsync(dl.Id);
            return cur?.Status == DownloadStatus.Paused;
        }, TimeSpan.FromSeconds(10));

        Assert.Empty(powerMock.ExecutedActions);
    }

    [Fact]
    public async Task SynchronizationQueue_SkipsUnchangedFilesAndRedownloadsWhenChanged()
    {
        byte[] payloadV1 = CreateBytes(128 * 1024, 10);
        byte[] payloadV2 = CreateBytes(192 * 1024, 20);
        string shaV2 = Convert.ToHexStringLower(SHA256.HashData(payloadV2));

        var route = new TestHttpRoute
        {
            Payload = payloadV1,
            SupportsRanges = true,
            ETag = "\"sync-v1\""
        };
        string url = _server.MapRoute("/sync-feed.bin", route);

        await using var db = new ForrestDatabase(_dbPath);
        await db.InitializeAsync();
        var queueRepo = new SqliteQueueRepository(db);
        var downloadRepo = new SqliteDownloadRepository(db);

        IReadOnlyList<DownloadQueue> allQueues = await queueRepo.GetAllAsync();
        DownloadQueue syncQueue = allQueues.First(q => q.Name == "Synchronization Queue");

        await using var manager = new DownloadManager(db);
        await manager.InitializeAsync();
        await using var scheduler = new QueueSchedulerService(queueRepo, downloadRepo, manager);

        DownloadItem item = await manager.EnqueueDownloadAsync(url, new DownloadRequestOptions
        {
            SaveDirectory = _downloadDir,
            QueueId = syncQueue.Id
        });
        await manager.WaitForCompletionAsync(item.Id);

        // 1st sync run: unchanged ETag -> skipped
        SynchronizationRunResult run1 = await scheduler.RunSynchronizationQueueAsync(syncQueue.Id);
        Assert.Equal(1, run1.CheckedCount);
        Assert.Equal(1, run1.SkippedCount);
        Assert.Equal(0, run1.UpdatedCount);

        // Mutate server payload & ETag
        route.Payload = payloadV2;
        route.ETag = "\"sync-v2\"";

        // 2nd sync run: changed ETag -> re-downloaded
        SynchronizationRunResult run2 = await scheduler.RunSynchronizationQueueAsync(syncQueue.Id);
        Assert.Equal(1, run2.CheckedCount);
        Assert.Equal(0, run2.SkippedCount);
        Assert.Equal(1, run2.UpdatedCount);

        DownloadItem? updated = await manager.GetDownloadAsync(item.Id);
        Assert.NotNull(updated);
        Assert.Equal(DownloadStatus.Completed, updated.Status);
        Assert.Equal(shaV2, updated.ComputedSha256);
    }

    private static byte[] CreateBytes(int len, int seed)
    {
        byte[] data = new byte[len];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await predicate()) return;
            await Task.Delay(40);
        }

        throw new TimeoutException("Condition was not met within timeout.");
    }

    private sealed class RecordingPowerExecutor : ISystemPowerActionExecutor
    {
        public List<PostCompletionAction> ExecutedActions { get; } = [];

        public Task ExecuteAsync(PostCompletionAction action, string? customCommand = null, CancellationToken cancellationToken = default)
        {
            ExecutedActions.Add(action);
            return Task.CompletedTask;
        }
    }
}
