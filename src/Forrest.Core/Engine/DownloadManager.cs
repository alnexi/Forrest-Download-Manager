using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Forrest.Core.Models;
using Forrest.Core.Persistence;
using Forrest.Core.Security;
using Forrest.Core.Services;
using Microsoft.Win32.SafeHandles;

namespace Forrest.Core.Engine;

/// <summary>
/// Orchestrates multi-segment downloads, queueing, speed limiting, pause/resume, and UI telemetry.
/// </summary>
public sealed class DownloadManager : IAsyncDisposable, IDisposable
{
    private readonly ForrestDatabase _database;
    private readonly bool _ownsDatabase;
    private readonly IDownloadRepository _downloads;
    private readonly ICategoryRepository _categories;
    private readonly IQueueRepository _queues;
    private readonly ISettingsRepository _settings;
    private readonly ISiteLoginRepository _siteLogins;
    private readonly ISecretProtector _secretProtector;
    private readonly IAntivirusScanner _antivirusScanner;
    private readonly UrlProber _prober;
    private readonly HttpClient _sharedClient;
    private readonly BandwidthLimiter _globalLimiter = new(0);
    private readonly ConcurrentDictionary<Guid, ActiveDownloadContext> _active = new();
    private readonly ConcurrentDictionary<Guid, byte> _autoPumpEligible = new();
    private readonly ConcurrentDictionary<Task, byte> _pendingPumpTasks = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<DownloadItem>> _completionWaiters = new();
    private readonly Lock _reserveLock = new();
    private readonly HashSet<string> _reservedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _queuePumpLock = new(1, 1);
    private readonly Channel<DownloadProgressSnapshot> _telemetryChannel =
        Channel.CreateBounded<DownloadProgressSnapshot>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = false,
            SingleWriter = false
        });

    private int _maxConcurrentDownloads = 4;
    private int _defaultMaxConnections = 8;
    private int _defaultRetryAttempts = 10;
    private int _retryBaseDelaySeconds = 2;
    private bool _autoVerifySha256 = true;
    private bool _antivirusEnabled;
    private bool _initialized;
    private bool _disposed;

    public DownloadManager(
        ForrestDatabase database,
        bool ownsDatabase = false,
        ISecretProtector? secretProtector = null,
        IAntivirusScanner? antivirusScanner = null)
        : this(
            database,
            new SqliteDownloadRepository(database),
            new SqliteCategoryRepository(database),
            new SqliteQueueRepository(database),
            new SqliteSettingsRepository(database),
            ownsDatabase,
            new SqliteSiteLoginRepository(database),
            secretProtector,
            antivirusScanner)
    {
    }

    public DownloadManager(
        ForrestDatabase database,
        IDownloadRepository downloads,
        ICategoryRepository categories,
        IQueueRepository queues,
        ISettingsRepository settings,
        bool ownsDatabase = false,
        ISiteLoginRepository? siteLogins = null,
        ISecretProtector? secretProtector = null,
        IAntivirusScanner? antivirusScanner = null)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _downloads = downloads ?? throw new ArgumentNullException(nameof(downloads));
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
        _queues = queues ?? throw new ArgumentNullException(nameof(queues));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _ownsDatabase = ownsDatabase;
        _siteLogins = siteLogins ?? new SqliteSiteLoginRepository(database);
        _secretProtector = secretProtector ?? SecretProtectorFactory.CreateDefault();
        _antivirusScanner = antivirusScanner ?? new CommandLineAntivirusScanner(_settings);
        _sharedClient = HttpClientFactory.CreateClient();
        _prober = new UrlProber(_sharedClient, _siteLogins, _secretProtector);
    }

    public event EventHandler<DownloadProgressSnapshot>? ProgressChanged;
    public event EventHandler<DownloadStateChangedEventArgs>? StateChanged;

    public long GlobalSpeedLimitBytesPerSec => _globalLimiter.BytesPerSec;

    public static async Task<DownloadManager> CreateAsync(
        string? databasePath = null,
        CancellationToken cancellationToken = default)
    {
        var db = new ForrestDatabase(databasePath);
        var manager = new DownloadManager(db, ownsDatabase: true);
        await manager.InitializeAsync(cancellationToken).ConfigureAwait(false);
        return manager;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _database.InitializeAsync(cancellationToken).ConfigureAwait(false);

        _defaultMaxConnections = Math.Clamp(
            await _settings.GetIntAsync(SettingKeys.DefaultMaxConnections, 8, cancellationToken).ConfigureAwait(false),
            1,
            SegmentCoordinator.MaxAllowedConnections);
        _maxConcurrentDownloads = Math.Max(1,
            await _settings.GetIntAsync(SettingKeys.MaxConcurrentDownloads, 4, cancellationToken).ConfigureAwait(false));
        _defaultRetryAttempts = Math.Max(0,
            await _settings.GetIntAsync(SettingKeys.DefaultRetryAttempts, 10, cancellationToken).ConfigureAwait(false));
        _retryBaseDelaySeconds = Math.Max(1,
            await _settings.GetIntAsync(SettingKeys.RetryBaseDelaySeconds, 2, cancellationToken).ConfigureAwait(false));
        _autoVerifySha256 =
            await _settings.GetBoolAsync(SettingKeys.AutoVerifySha256, true, cancellationToken).ConfigureAwait(false);
        _antivirusEnabled =
            await _settings.GetBoolAsync(SettingKeys.AntivirusEnabled, false, cancellationToken).ConfigureAwait(false);

        long globalLimit = await _settings
            .GetLongAsync(SettingKeys.GlobalSpeedLimitBytesPerSec, 0, cancellationToken)
            .ConfigureAwait(false);
        _globalLimiter.UpdateLimit(globalLimit);

        _initialized = true;
    }

    public Task<UrlProbeResult> ProbeUrlAsync(
        string url,
        DownloadRequestOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return ProbeWithRetryAsync(url, options, cancellationToken);
    }

    public async Task<DownloadItem> EnqueueDownloadAsync(
        string url,
        DownloadRequestOptions? options = null,
        bool startImmediately = true,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        ArgumentException.ThrowIfNullOrWhiteSpace(url);

        UrlProbeResult probe = await ProbeWithRetryAsync(url, options, cancellationToken).ConfigureAwait(false);

        IReadOnlyList<Category> categories = await _categories.GetAllAsync(cancellationToken).ConfigureAwait(false);
        Category category = options?.CategoryId is long catId
            ? categories.FirstOrDefault(c => c.Id == catId) ?? CategoryMatcher.Match(probe.FileName, categories)
            : CategoryMatcher.Match(probe.FileName, categories);

        string saveDir = !string.IsNullOrWhiteSpace(options?.SaveDirectory)
            ? Path.GetFullPath(options.SaveDirectory)
            : category.SaveFolder;
        Directory.CreateDirectory(saveDir);

        string finalPath;
        lock (_reserveLock)
        {
            finalPath = FileNameResolver.ResolveUniqueFilePath(saveDir, probe.FileName, _reservedPaths);
            _reservedPaths.Add(finalPath);
            _reservedPaths.Add(finalPath + ".fdm");
        }

        DownloadQueue? mainQueue = options?.QueueId is null
            ? await _queues.GetMainQueueAsync(cancellationToken).ConfigureAwait(false)
            : null;

        int maxConn = Math.Clamp(
            options?.MaxConnections ?? _defaultMaxConnections,
            1,
            SegmentCoordinator.MaxAllowedConnections);

        var item = new DownloadItem
        {
            Id = Guid.NewGuid(),
            Url = url,
            FinalUrl = probe.FinalUrl,
            FileName = Path.GetFileName(finalPath),
            SaveDirectory = saveDir,
            TempFilePath = finalPath + ".fdm",
            CategoryId = category.Id,
            QueueId = options?.QueueId ?? mainQueue?.Id,
            Status = DownloadStatus.Queued,
            TotalBytes = probe.TotalBytes,
            DownloadedBytes = 0,
            MaxConnections = maxConn,
            SpeedLimitBytesPerSec = options?.SpeedLimitBytesPerSec,
            ETag = probe.ETag,
            LastModified = probe.LastModified,
            SupportsResume = probe.SupportsResume,
            Referer = options?.Referer,
            UserAgent = options?.UserAgent,
            CookiesJson = SerializeOrNull(options?.Cookies),
            CustomHeadersJson = SerializeHeadersWithBasicAuth(options),
            ProxyJson = SerializeOrNull(options?.Proxy),
            ExpectedSha256 = options?.ExpectedSha256,
            Description = options?.Description,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };

        List<DownloadSegment>? initialSegments = null;
        if (item.SupportsResume && item.TotalBytes is > 0)
        {
            var coordinator = new SegmentCoordinator(item.Id, item.TotalBytes.Value, item.MaxConnections);
            initialSegments = coordinator.SnapshotEntities();
        }

        await _downloads.AddAsync(item, initialSegments, cancellationToken).ConfigureAwait(false);
        EmitStateChanged(item.Id, DownloadStatus.Queued, DownloadStatus.Queued);

        if (startImmediately)
        {
            _autoPumpEligible[item.Id] = 0;
            await TryPumpQueueAsync(cancellationToken).ConfigureAwait(false);
        }

        return item;
    }

    public async Task StartDownloadAsync(Guid downloadId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        if (_active.ContainsKey(downloadId))
        {
            return;
        }

        DownloadItem item = await _downloads.GetByIdAsync(downloadId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Download '{downloadId}' was not found.");

        if (item.Status == DownloadStatus.Completed)
        {
            return;
        }

        bool isResume = item.DownloadedBytes > 0 && File.Exists(item.TempFilePath);
        await LaunchDownloadTask(item, isResume).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task PauseDownloadAsync(Guid downloadId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        if (_active.TryGetValue(downloadId, out ActiveDownloadContext? ctx))
        {
            ctx.StopReason = StopReason.Pause;
            ctx.Cts.Cancel();
            try
            {
                await ctx.ExecutionTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Expected when download task cancels cleanly
            }

            return;
        }

        DownloadItem? item = await _downloads.GetByIdAsync(downloadId, cancellationToken).ConfigureAwait(false);
        if (item is not null && item.Status is DownloadStatus.Queued or DownloadStatus.Probing or DownloadStatus.Downloading)
        {
            DownloadStatus prev = item.Status;
            item.Status = DownloadStatus.Paused;
            await _downloads.UpdateAsync(item, cancellationToken).ConfigureAwait(false);
            EmitStateChanged(item.Id, prev, DownloadStatus.Paused);
        }
    }

    public async Task ResumeDownloadAsync(Guid downloadId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        if (_active.ContainsKey(downloadId))
        {
            return;
        }

        DownloadItem item = await _downloads.GetByIdAsync(downloadId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Download '{downloadId}' was not found.");

        if (item.Status == DownloadStatus.Completed)
        {
            return;
        }

        await LaunchDownloadTask(item, isResume: true).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task CancelDownloadAsync(
        Guid downloadId,
        bool deleteTempFile = true,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        if (_active.TryGetValue(downloadId, out ActiveDownloadContext? ctx))
        {
            ctx.StopReason = StopReason.Cancel;
            ctx.DeleteTempOnCancel = deleteTempFile;
            ctx.Cts.Cancel();
            try
            {
                await ctx.ExecutionTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Expected
            }

            return;
        }

        DownloadItem? item = await _downloads.GetByIdAsync(downloadId, cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            return;
        }

        DownloadStatus prev = item.Status;
        item.Status = DownloadStatus.Cancelled;
        await _downloads.UpdateAsync(item, cancellationToken).ConfigureAwait(false);

        if (deleteTempFile && File.Exists(item.TempFilePath))
        {
            File.Delete(item.TempFilePath);
        }

        ReleaseReservedPaths(item);
        EmitStateChanged(item.Id, prev, DownloadStatus.Cancelled);
        NotifyWaiter(item);
    }

    public async Task DeleteDownloadAsync(
        Guid downloadId,
        bool deleteFromDisk = false,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        DownloadItem? item = await _downloads.GetByIdAsync(downloadId, cancellationToken).ConfigureAwait(false);
        if (_active.ContainsKey(downloadId))
        {
            await CancelDownloadAsync(downloadId, deleteTempFile: true, cancellationToken).ConfigureAwait(false);
        }

        if (item is not null)
        {
            if (File.Exists(item.TempFilePath))
            {
                File.Delete(item.TempFilePath);
            }

            if (deleteFromDisk)
            {
                string finalPath = Path.Combine(item.SaveDirectory, item.FileName);
                if (File.Exists(finalPath))
                {
                    File.Delete(finalPath);
                }
            }

            ReleaseReservedPaths(item);
        }

        await _downloads.DeleteAsync(downloadId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Refreshes an expired or broken download URL while preserving all already-downloaded segments in the .fdm file.
    /// </summary>
    public async Task<DownloadItem> RefreshDownloadAddressAsync(
        Guid downloadId,
        string newUrl,
        DownloadRequestOptions? updatedOptions = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        ArgumentException.ThrowIfNullOrWhiteSpace(newUrl);

        if (_active.ContainsKey(downloadId))
        {
            await PauseDownloadAsync(downloadId, cancellationToken).ConfigureAwait(false);
        }

        DownloadItem item = await _downloads.GetByIdAsync(downloadId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Download '{downloadId}' was not found.");

        if (updatedOptions is not null)
        {
            if (updatedOptions.UserAgent is not null) item.UserAgent = updatedOptions.UserAgent;
            if (updatedOptions.Referer is not null) item.Referer = updatedOptions.Referer;
            if (updatedOptions.Cookies is not null) item.CookiesJson = SerializeOrNull(updatedOptions.Cookies);
            if (updatedOptions.CustomHeaders is not null || !string.IsNullOrEmpty(updatedOptions.BasicAuthUsername))
            {
                item.CustomHeadersJson = SerializeHeadersWithBasicAuth(updatedOptions);
            }
            if (updatedOptions.Proxy is not null) item.ProxyJson = SerializeOrNull(updatedOptions.Proxy);
            if (updatedOptions.MaxConnections.HasValue)
            {
                item.MaxConnections = Math.Clamp(updatedOptions.MaxConnections.Value, 1, SegmentCoordinator.MaxAllowedConnections);
            }
            if (updatedOptions.SpeedLimitBytesPerSec.HasValue)
            {
                item.SpeedLimitBytesPerSec = updatedOptions.SpeedLimitBytesPerSec;
            }
        }

        DownloadRequestOptions effectiveOptions = BuildRequestOptions(item);
        UrlProbeResult probe = await ProbeWithRetryAsync(newUrl, effectiveOptions, cancellationToken).ConfigureAwait(false);

        if (!probe.SupportsResume)
        {
            throw new InvalidOperationException("The refreshed URL does not support HTTP byte-range resuming.");
        }

        if (item.TotalBytes.HasValue && probe.TotalBytes.HasValue && item.TotalBytes.Value != probe.TotalBytes.Value)
        {
            throw new InvalidOperationException(
                $"Refreshed URL file size ({probe.TotalBytes.Value}) does not match existing download size ({item.TotalBytes.Value}).");
        }

        DownloadStatus prev = item.Status;
        item.Url = newUrl;
        item.FinalUrl = probe.FinalUrl;
        item.ETag = probe.ETag;
        item.LastModified = probe.LastModified;
        item.TotalBytes ??= probe.TotalBytes;
        item.ErrorMessage = null;
        item.Status = DownloadStatus.Paused;

        await _downloads.UpdateAsync(item, cancellationToken).ConfigureAwait(false);
        EmitStateChanged(item.Id, prev, DownloadStatus.Paused);

        return item;
    }

    public void SetGlobalSpeedLimit(long bytesPerSec)
    {
        _globalLimiter.UpdateLimit(bytesPerSec);
    }

    public async Task SetGlobalSpeedLimitAsync(long bytesPerSec, CancellationToken cancellationToken = default)
    {
        long normalized = Math.Max(0, bytesPerSec);
        _globalLimiter.UpdateLimit(normalized);
        await _settings
            .SetAsync(SettingKeys.GlobalSpeedLimitBytesPerSec, normalized.ToString(), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task SetDownloadSpeedLimitAsync(
        Guid downloadId,
        long bytesPerSec,
        CancellationToken cancellationToken = default)
    {
        long normalized = Math.Max(0, bytesPerSec);
        if (_active.TryGetValue(downloadId, out ActiveDownloadContext? ctx))
        {
            ctx.Item.SpeedLimitBytesPerSec = normalized;
            ctx.Limiter.UpdateLimit(normalized);
        }

        DownloadItem? item = await _downloads.GetByIdAsync(downloadId, cancellationToken).ConfigureAwait(false);
        if (item is not null)
        {
            item.SpeedLimitBytesPerSec = normalized;
            await _downloads.UpdateAsync(item, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task<DownloadItem?> GetDownloadAsync(Guid downloadId, CancellationToken cancellationToken = default) =>
        _downloads.GetByIdAsync(downloadId, cancellationToken);

    public Task<IReadOnlyList<DownloadItem>> GetAllDownloadsAsync(CancellationToken cancellationToken = default) =>
        _downloads.GetAllAsync(cancellationToken);

    public Task<IReadOnlyList<DownloadSegment>> GetSegmentsAsync(Guid downloadId, CancellationToken cancellationToken = default) =>
        _downloads.GetSegmentsAsync(downloadId, cancellationToken);

    public async Task<DownloadItem> WaitForCompletionAsync(
        Guid downloadId,
        CancellationToken cancellationToken = default)
    {
        DownloadItem? existing = await _downloads.GetByIdAsync(downloadId, cancellationToken).ConfigureAwait(false);
        if (existing is not null &&
            existing.Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Cancelled &&
            !_active.ContainsKey(downloadId) &&
            existing.AntivirusScanStatus != AntivirusScanStatus.Pending)
        {
            return existing;
        }

        TaskCompletionSource<DownloadItem> tcs = _completionWaiters.GetOrAdd(
            downloadId,
            _ => new TaskCompletionSource<DownloadItem>(TaskCreationOptions.RunContinuationsAsynchronously));

        // Re-check after registering waiter to avoid missing a race
        existing = await _downloads.GetByIdAsync(downloadId, cancellationToken).ConfigureAwait(false);
        if (existing is not null &&
            existing.Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Cancelled &&
            !_active.ContainsKey(downloadId) &&
            existing.AntivirusScanStatus != AntivirusScanStatus.Pending)
        {
            tcs.TrySetResult(existing);
        }

        return await tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<DownloadProgressSnapshot> WatchProgressAsync(
        Guid? downloadId = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (DownloadProgressSnapshot snapshot in _telemetryChannel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (downloadId is null || snapshot.DownloadId == downloadId.Value)
            {
                yield return snapshot;
            }
        }
    }

    private async Task TryPumpQueueAsync(CancellationToken cancellationToken)
    {
        if (_disposed || _autoPumpEligible.IsEmpty)
        {
            return;
        }

        await _queuePumpLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || _autoPumpEligible.IsEmpty || _active.Count >= _maxConcurrentDownloads)
            {
                return;
            }

            IReadOnlyList<DownloadItem> queued = await _downloads
                .GetByStatusAsync(DownloadStatus.Queued, cancellationToken)
                .ConfigureAwait(false);

            foreach (DownloadItem item in queued)
            {
                if (_active.Count >= _maxConcurrentDownloads)
                {
                    break;
                }

                if (_autoPumpEligible.TryRemove(item.Id, out _) && !_active.ContainsKey(item.Id))
                {
                    await LaunchDownloadTask(item, isResume: item.DownloadedBytes > 0 && File.Exists(item.TempFilePath))
                        .WaitAsync(cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _queuePumpLock.Release();
        }
    }

    private Task LaunchDownloadTask(DownloadItem item, bool isResume)
    {
        var ctx = new ActiveDownloadContext(item);
        if (!_active.TryAdd(item.Id, ctx))
        {
            ctx.Dispose();
            return Task.CompletedTask;
        }

        ctx.ExecutionTask = Task.Run(() => ExecuteDownloadAsync(ctx, isResume), CancellationToken.None);
        return ctx.InitialTransitionTcs.Task;
    }

    private async Task ExecuteDownloadAsync(ActiveDownloadContext ctx, bool isResume)
    {
        DownloadItem item = ctx.Item;
        CancellationToken ct = ctx.Cts.Token;
        DownloadRequestOptions requestOptions = await _prober
            .ResolveSiteLoginAsync(item.Url, BuildRequestOptions(item), ct)
            .ConfigureAwait(false) ?? new DownloadRequestOptions();

        HttpClient client = _sharedClient;
        bool ownsClient = false;
        if (requestOptions.Proxy is { RequiresCustomProxy: true } || requestOptions.Proxy is { Type: ProxyType.None })
        {
            client = HttpClientFactory.CreateClient(requestOptions.Proxy);
            ownsClient = true;
        }

        SegmentCoordinator? coordinator = null;
        SafeFileHandle? fileHandle = null;
        CancellationTokenSource? telemetryCts = null;
        Task? telemetryTask = null;

        try
        {
            item.LastAttemptAtUtc = DateTimeOffset.UtcNow;
            item.StartedAtUtc ??= item.LastAttemptAtUtc;
            item.ErrorMessage = null;

            bool canResumeExisting = false;
            if (isResume && item.SupportsResume && File.Exists(item.TempFilePath))
            {
                TransitionState(item, DownloadStatus.Probing);
                ctx.InitialTransitionTcs.TrySetResult();
                await _downloads.UpdateAsync(item, ct).ConfigureAwait(false);

                UrlProbeResult probe = await ProbeWithRetryAsync(item.Url, requestOptions, ct).ConfigureAwait(false);
                if (IsResumeValid(item, probe))
                {
                    item.FinalUrl = probe.FinalUrl;
                    IReadOnlyList<DownloadSegment> existingSegs = await _downloads.GetSegmentsAsync(item.Id, ct).ConfigureAwait(false);
                    if (existingSegs.Count > 0)
                    {
                        coordinator = new SegmentCoordinator(item.Id, existingSegs);
                        canResumeExisting = true;
                    }
                }
                else
                {
                    // Server file changed; restart cleanly
                    item.TotalBytes = probe.TotalBytes;
                    item.ETag = probe.ETag;
                    item.LastModified = probe.LastModified;
                    item.SupportsResume = probe.SupportsResume;
                    item.FinalUrl = probe.FinalUrl;
                    item.DownloadedBytes = 0;
                }
            }

            if (!canResumeExisting)
            {
                if (File.Exists(item.TempFilePath))
                {
                    File.Delete(item.TempFilePath);
                }

                item.DownloadedBytes = 0;
                if (item.SupportsResume && item.TotalBytes is > 0)
                {
                    coordinator = new SegmentCoordinator(item.Id, item.TotalBytes.Value, item.MaxConnections);
                    await _downloads.ReplaceSegmentsAsync(item.Id, coordinator.SnapshotEntities(), ct).ConfigureAwait(false);
                }
                else
                {
                    await _downloads.ReplaceSegmentsAsync(item.Id, [], ct).ConfigureAwait(false);
                }
            }

            TransitionState(item, DownloadStatus.Downloading);
            ctx.InitialTransitionTcs.TrySetResult();
            await _downloads.UpdateAsync(item, ct).ConfigureAwait(false);

            Directory.CreateDirectory(item.SaveDirectory);
            FileMode fileMode = canResumeExisting ? FileMode.Open : FileMode.Create;
            fileHandle = File.OpenHandle(
                item.TempFilePath,
                fileMode,
                FileAccess.ReadWrite,
                FileShare.Read,
                FileOptions.Asynchronous | FileOptions.RandomAccess);

            if (!canResumeExisting && item.TotalBytes is > 0)
            {
                RandomAccess.SetLength(fileHandle, item.TotalBytes.Value);
            }

            ctx.Speed.Reset();
            telemetryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            telemetryTask = RunTelemetryAndCheckpointLoopAsync(ctx, coordinator, telemetryCts.Token);

            string targetUrl = item.FinalUrl ?? item.Url;

            if (coordinator is not null && item.SupportsResume && item.TotalBytes is > 0)
            {
                int workerCount = Math.Clamp(item.MaxConnections, 1, SegmentCoordinator.MaxAllowedConnections);
                var workers = new List<Task>(workerCount);
                for (int i = 0; i < workerCount; i++)
                {
                    workers.Add(RunSegmentWorkerAsync(ctx, coordinator, client, targetUrl, requestOptions, fileHandle, ct));
                }

                await Task.WhenAll(workers).ConfigureAwait(false);

                if (!coordinator.AreAllCompleted())
                {
                    throw new IOException("Download finished with incomplete byte segments.");
                }

                item.DownloadedBytes = coordinator.GetTotalDownloadedBytes();
            }
            else
            {
                await RunSingleStreamDownloadAsync(ctx, client, targetUrl, requestOptions, fileHandle, ct)
                    .ConfigureAwait(false);
            }

            // Stop telemetry loop before closing file and finalizing
            await StopTelemetryLoopAsync(telemetryCts, telemetryTask).ConfigureAwait(false);
            telemetryCts = null;
            telemetryTask = null;

            RandomAccess.FlushToDisk(fileHandle);
            fileHandle.Dispose();
            fileHandle = null;

            // Compute SHA-256 and verify if requested
            item.ComputedSha256 = await ComputeSha256Async(item.TempFilePath, ct).ConfigureAwait(false);
            if (_autoVerifySha256 && !string.IsNullOrWhiteSpace(item.ExpectedSha256))
            {
                if (!string.Equals(item.ComputedSha256, item.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"SHA-256 verification failed. Expected '{item.ExpectedSha256}', got '{item.ComputedSha256}'.");
                }
            }

            string finalPath;
            lock (_reserveLock)
            {
                _reservedPaths.Remove(Path.Combine(item.SaveDirectory, item.FileName));
                _reservedPaths.Remove(item.TempFilePath);
                finalPath = FileNameResolver.ResolveUniqueFilePath(item.SaveDirectory, item.FileName, _reservedPaths);
            }

            File.Move(item.TempFilePath, finalPath, overwrite: false);

            item.FileName = Path.GetFileName(finalPath);
            item.TotalBytes ??= item.DownloadedBytes;
            item.CompletedAtUtc = DateTimeOffset.UtcNow;

            bool runAv = await _settings.GetBoolAsync(SettingKeys.AntivirusEnabled, _antivirusEnabled, CancellationToken.None).ConfigureAwait(false);
            if (runAv)
            {
                item.AntivirusScanStatus = AntivirusScanStatus.Pending;
            }

            if (coordinator is not null)
            {
                await _downloads
                    .UpsertSegmentCheckpointAsync(item.Id, item.DownloadedBytes, coordinator.SnapshotEntities(), CancellationToken.None)
                    .ConfigureAwait(false);
            }

            TransitionState(item, DownloadStatus.Completed);
            await _downloads.UpdateAsync(item, CancellationToken.None).ConfigureAwait(false);
            EmitSnapshot(ctx, coordinator, force: true);

            // Release active concurrency slot before AV scan so other downloads are never blocked
            _active.TryRemove(item.Id, out _);
            ScheduleQueuePump();

            if (runAv)
            {
                AntivirusScanOutcome avOutcome = await _antivirusScanner
                    .ScanAsync(finalPath, CancellationToken.None)
                    .ConfigureAwait(false);
                item.AntivirusScanStatus = avOutcome.Status;
                await _downloads.UpdateAsync(item, CancellationToken.None).ConfigureAwait(false);
            }

            NotifyWaiter(item);
        }
        catch (OperationCanceledException) when (ctx.Cts.IsCancellationRequested)
        {
            await StopTelemetryLoopAsync(telemetryCts, telemetryTask).ConfigureAwait(false);
            fileHandle?.Dispose();
            fileHandle = null;

            if (ctx.StopReason == StopReason.Cancel)
            {
                TransitionState(item, DownloadStatus.Cancelled);
                if (ctx.DeleteTempOnCancel && File.Exists(item.TempFilePath))
                {
                    File.Delete(item.TempFilePath);
                }

                await _downloads.UpdateAsync(item, CancellationToken.None).ConfigureAwait(false);
                ReleaseReservedPaths(item);
                NotifyWaiter(item);
            }
            else
            {
                // Pause or Shutdown
                if (coordinator is not null)
                {
                    coordinator.MarkIncompleteSegmentsPaused();
                    item.DownloadedBytes = coordinator.GetTotalDownloadedBytes();
                    await _downloads
                        .UpsertSegmentCheckpointAsync(item.Id, item.DownloadedBytes, coordinator.SnapshotEntities(), CancellationToken.None)
                        .ConfigureAwait(false);
                }

                TransitionState(item, DownloadStatus.Paused);
                await _downloads.UpdateAsync(item, CancellationToken.None).ConfigureAwait(false);
                EmitSnapshot(ctx, coordinator, force: true);
            }
        }
        catch (Exception ex)
        {
            await StopTelemetryLoopAsync(telemetryCts, telemetryTask).ConfigureAwait(false);
            fileHandle?.Dispose();
            fileHandle = null;

            if (coordinator is not null)
            {
                coordinator.MarkIncompleteSegmentsPaused();
                item.DownloadedBytes = coordinator.GetTotalDownloadedBytes();
                await _downloads
                    .UpsertSegmentCheckpointAsync(item.Id, item.DownloadedBytes, coordinator.SnapshotEntities(), CancellationToken.None)
                    .ConfigureAwait(false);
            }

            item.ErrorMessage = ex.Message;
            TransitionState(item, DownloadStatus.Failed, ex.Message);
            await _downloads.UpdateAsync(item, CancellationToken.None).ConfigureAwait(false);
            EmitSnapshot(ctx, coordinator, force: true);
            NotifyWaiter(item);
        }
        finally
        {
            ctx.InitialTransitionTcs.TrySetResult();
            if (ownsClient)
            {
                client.Dispose();
            }

            _active.TryRemove(item.Id, out _);
            ctx.Dispose();
            ScheduleQueuePump();
        }
    }

    private void ScheduleQueuePump()
    {
        if (_disposed || _autoPumpEligible.IsEmpty)
        {
            return;
        }

        Task pump = Task.Run(() => TryPumpQueueAsync(CancellationToken.None));
        _pendingPumpTasks[pump] = 0;
        _ = pump.ContinueWith(
            static (t, state) => ((ConcurrentDictionary<Task, byte>)state!).TryRemove(t, out _),
            _pendingPumpTasks,
            TaskScheduler.Default);
    }

    private async Task RunSegmentWorkerAsync(
        ActiveDownloadContext ctx,
        SegmentCoordinator coordinator,
        HttpClient client,
        string url,
        DownloadRequestOptions options,
        SafeFileHandle fileHandle,
        CancellationToken ct)
    {
        SegmentCoordinator.SegmentState? segment = coordinator.TryClaimInitialOrNextSegment();
        while (segment is not null)
        {
            ct.ThrowIfCancellationRequested();

            int attempt = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                long rangeStart = segment.StartByte + segment.DownloadedBytes;
                long rangeEnd = segment.EndByte;
                if (rangeStart > rangeEnd)
                {
                    break;
                }

                try
                {
                    using HttpRequestMessage req = HttpClientFactory.BuildRequest(
                        HttpMethod.Get,
                        url,
                        options,
                        rangeStart,
                        rangeEnd);

                    using HttpResponseMessage resp = await client
                        .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                        .ConfigureAwait(false);

                    if (!resp.IsSuccessStatusCode)
                    {
                        bool transient = DownloadHttpException.IsTransientStatus(resp.StatusCode);
                        throw new DownloadHttpException(
                            resp.StatusCode,
                            $"HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}) on segment {segment.SegmentIndex}.",
                            transient);
                    }

                    await using Stream stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    byte[] buffer = new byte[65536];

                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();

                        int maxRead = Math.Min(buffer.Length, GetSuggestedBufferSize(ctx));
                        int g1 = await ctx.Limiter.AcquireAsync(maxRead, ct).ConfigureAwait(false);
                        int g2 = await _globalLimiter.AcquireAsync(g1, ct).ConfigureAwait(false);
                        if (g2 < g1)
                        {
                            ctx.Limiter.Refund(g1 - g2);
                        }

                        int bytesRead;
                        try
                        {
                            bytesRead = await stream.ReadAsync(buffer.AsMemory(0, g2), ct).ConfigureAwait(false);
                        }
                        catch
                        {
                            ctx.Limiter.Refund(g2);
                            _globalLimiter.Refund(g2);
                            throw;
                        }

                        if (bytesRead < g2)
                        {
                            int unused = g2 - bytesRead;
                            ctx.Limiter.Refund(unused);
                            _globalLimiter.Refund(unused);
                        }

                        if (bytesRead == 0)
                        {
                            break;
                        }

                        if (!coordinator.TryReserveWrite(segment, bytesRead, out long writeOffset, out int toWrite, out bool reachedEnd))
                        {
                            break;
                        }

                        try
                        {
                            await RandomAccess
                                .WriteAsync(fileHandle, buffer.AsMemory(0, toWrite), writeOffset, ct)
                                .ConfigureAwait(false);
                        }
                        catch
                        {
                            coordinator.AbortInFlight(segment);
                            throw;
                        }

                        coordinator.CommitWrite(segment, toWrite);
                        ctx.Speed.RecordBytes(toWrite);

                        if (reachedEnd)
                        {
                            break;
                        }
                    }

                    break; // Segment completed
                }
                catch (Exception ex) when (IsTransientException(ex, ct) && attempt < _defaultRetryAttempts)
                {
                    attempt++;
                    ctx.Item.RetryCount++;
                    TimeSpan delay = GetBackoffDelay(attempt);
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
                catch
                {
                    coordinator.MarkSegmentFailed(segment);
                    throw;
                }
            }

            segment = coordinator.CompleteAndStealNext(segment);
        }
    }

    private async Task RunSingleStreamDownloadAsync(
        ActiveDownloadContext ctx,
        HttpClient client,
        string url,
        DownloadRequestOptions options,
        SafeFileHandle fileHandle,
        CancellationToken ct)
    {
        int attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            long offset = 0;
            ctx.Item.DownloadedBytes = 0;

            try
            {
                using HttpRequestMessage req = HttpClientFactory.BuildRequest(HttpMethod.Get, url, options);
                using HttpResponseMessage resp = await client
                    .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);

                if (!resp.IsSuccessStatusCode)
                {
                    bool transient = DownloadHttpException.IsTransientStatus(resp.StatusCode);
                    throw new DownloadHttpException(
                        resp.StatusCode,
                        $"HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}) during single-stream download.",
                        transient);
                }

                if (resp.Content.Headers.ContentLength is long contentLength)
                {
                    ctx.Item.TotalBytes ??= contentLength;
                }

                await using Stream stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                byte[] buffer = new byte[65536];

                while (true)
                {
                    ct.ThrowIfCancellationRequested();

                    int maxRead = Math.Min(buffer.Length, GetSuggestedBufferSize(ctx));
                    int g1 = await ctx.Limiter.AcquireAsync(maxRead, ct).ConfigureAwait(false);
                    int g2 = await _globalLimiter.AcquireAsync(g1, ct).ConfigureAwait(false);
                    if (g2 < g1)
                    {
                        ctx.Limiter.Refund(g1 - g2);
                    }

                    int bytesRead;
                    try
                    {
                        bytesRead = await stream.ReadAsync(buffer.AsMemory(0, g2), ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        ctx.Limiter.Refund(g2);
                        _globalLimiter.Refund(g2);
                        throw;
                    }

                    if (bytesRead < g2)
                    {
                        int unused = g2 - bytesRead;
                        ctx.Limiter.Refund(unused);
                        _globalLimiter.Refund(unused);
                    }

                    if (bytesRead == 0)
                    {
                        break;
                    }

                    await RandomAccess
                        .WriteAsync(fileHandle, buffer.AsMemory(0, bytesRead), offset, ct)
                        .ConfigureAwait(false);

                    offset += bytesRead;
                    ctx.Item.DownloadedBytes = offset;
                    ctx.Speed.RecordBytes(bytesRead);
                }

                if (ctx.Item.TotalBytes is > 0 && offset != ctx.Item.TotalBytes.Value)
                {
                    throw new IOException($"Incomplete single-stream download: expected {ctx.Item.TotalBytes.Value} bytes, received {offset}.");
                }

                return;
            }
            catch (Exception ex) when (IsTransientException(ex, ct) && attempt < _defaultRetryAttempts)
            {
                attempt++;
                ctx.Item.RetryCount++;
                RandomAccess.SetLength(fileHandle, 0);
                await Task.Delay(GetBackoffDelay(attempt), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<UrlProbeResult> ProbeWithRetryAsync(
        string url,
        DownloadRequestOptions? options,
        CancellationToken ct)
    {
        int attempt = 0;
        while (true)
        {
            try
            {
                return await _prober.ProbeAsync(url, options, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsTransientException(ex, ct) && attempt < _defaultRetryAttempts)
            {
                attempt++;
                await Task.Delay(GetBackoffDelay(attempt), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task RunTelemetryAndCheckpointLoopAsync(
        ActiveDownloadContext ctx,
        SegmentCoordinator? coordinator,
        CancellationToken ct)
    {
        int tick = 0;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                tick++;
                if (coordinator is not null)
                {
                    ctx.Item.DownloadedBytes = coordinator.GetTotalDownloadedBytes();
                }

                EmitSnapshot(ctx, coordinator, force: false);

                // Checkpoint to SQLite WAL every ~500ms (every 3 ticks ~= 600ms)
                if (tick % 3 == 0)
                {
                    List<DownloadSegment> segs = coordinator?.SnapshotEntities() ?? [];
                    await _downloads
                        .UpsertSegmentCheckpointAsync(ctx.Item.Id, ctx.Item.DownloadedBytes, segs, ct)
                        .ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal exit
        }
    }

    private static async Task StopTelemetryLoopAsync(CancellationTokenSource? cts, Task? task)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
            if (task is not null)
            {
                await task.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected
        }
        finally
        {
            cts.Dispose();
        }
    }

    private void EmitSnapshot(ActiveDownloadContext ctx, SegmentCoordinator? coordinator, bool force)
    {
        List<SegmentProgressSnapshot> segments = coordinator?.SnapshotProgress() ?? [];
        long downloaded = coordinator?.GetTotalDownloadedBytes() ?? ctx.Item.DownloadedBytes;
        long? total = ctx.Item.TotalBytes;
        double speed = ctx.Item.Status == DownloadStatus.Downloading ? ctx.Speed.GetBytesPerSecond() : 0;

        double? pct = total is > 0
            ? Math.Clamp(downloaded * 100.0 / total.Value, 0.0, 100.0)
            : null;

        TimeSpan? eta = speed > 0 && total is > 0 && total.Value > downloaded
            ? TimeSpan.FromSeconds((total.Value - downloaded) / speed)
            : null;

        int activeConn = segments.Count(s => s.Status == SegmentStatus.Active);
        if (activeConn == 0 && ctx.Item.Status == DownloadStatus.Downloading && coordinator is null)
        {
            activeConn = 1;
        }

        var snapshot = new DownloadProgressSnapshot
        {
            DownloadId = ctx.Item.Id,
            Status = ctx.Item.Status,
            TotalBytes = total,
            DownloadedBytes = downloaded,
            ProgressPercentage = pct,
            SpeedBytesPerSec = speed,
            EstimatedTimeRemaining = eta,
            ActiveConnections = activeConn,
            Segments = segments,
            TimestampUtc = DateTimeOffset.UtcNow
        };

        ProgressChanged?.Invoke(this, snapshot);
        _telemetryChannel.Writer.TryWrite(snapshot);
        _ = force;
    }

    private void TransitionState(DownloadItem item, DownloadStatus newStatus, string? errorMessage = null)
    {
        DownloadStatus prev = item.Status;
        item.Status = newStatus;
        EmitStateChanged(item.Id, prev, newStatus, errorMessage);
    }

    private void EmitStateChanged(
        Guid downloadId,
        DownloadStatus previousStatus,
        DownloadStatus newStatus,
        string? errorMessage = null)
    {
        StateChanged?.Invoke(this, new DownloadStateChangedEventArgs
        {
            DownloadId = downloadId,
            PreviousStatus = previousStatus,
            NewStatus = newStatus,
            ErrorMessage = errorMessage
        });
    }

    private void NotifyWaiter(DownloadItem item)
    {
        if (_completionWaiters.TryRemove(item.Id, out TaskCompletionSource<DownloadItem>? tcs))
        {
            tcs.TrySetResult(item);
        }
    }

    private int GetSuggestedBufferSize(ActiveDownloadContext ctx)
    {
        int dl = ctx.Limiter.SuggestedBufferSize;
        int gl = _globalLimiter.SuggestedBufferSize;
        return Math.Min(dl, gl);
    }

    private TimeSpan GetBackoffDelay(int attempt)
    {
        double seconds = Math.Min(30.0, _retryBaseDelaySeconds * Math.Pow(2, attempt - 1));
        return TimeSpan.FromSeconds(seconds);
    }

    private static bool IsTransientException(Exception ex, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return false;
        }

        return ex switch
        {
            DownloadHttpException httpEx => httpEx.IsTransient,
            HttpRequestException => true,
            IOException => true,
            TimeoutException => true,
            TaskCanceledException when !ct.IsCancellationRequested => true,
            _ => false
        };
    }

    private static bool IsResumeValid(DownloadItem existing, UrlProbeResult probe)
    {
        if (!probe.SupportsResume)
        {
            return false;
        }

        if (existing.TotalBytes.HasValue && probe.TotalBytes != existing.TotalBytes)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(existing.ETag) && !string.IsNullOrEmpty(probe.ETag))
        {
            return string.Equals(existing.ETag, probe.ETag, StringComparison.Ordinal);
        }

        if (!string.IsNullOrEmpty(existing.LastModified) && !string.IsNullOrEmpty(probe.LastModified))
        {
            return string.Equals(existing.LastModified, probe.LastModified, StringComparison.Ordinal);
        }

        return true;
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 131072,
            useAsync: true);

        byte[] hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    private void ReleaseReservedPaths(DownloadItem item)
    {
        lock (_reserveLock)
        {
            _reservedPaths.Remove(Path.Combine(item.SaveDirectory, item.FileName));
            _reservedPaths.Remove(item.TempFilePath);
        }
    }

    private async Task EnsureInitializedAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_initialized)
        {
            await InitializeAsync(ct).ConfigureAwait(false);
        }
    }

    private static string? SerializeOrNull<T>(T? value) where T : class =>
        value is null ? null : JsonSerializer.Serialize(value);

    private static string? SerializeHeadersWithBasicAuth(DownloadRequestOptions? options)
    {
        if (options is null)
        {
            return null;
        }

        if ((options.CustomHeaders is null || options.CustomHeaders.Count == 0) &&
            string.IsNullOrEmpty(options.BasicAuthUsername))
        {
            return null;
        }

        var merged = options.CustomHeaders is not null
            ? new Dictionary<string, string>(options.CustomHeaders, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrEmpty(options.BasicAuthUsername) && !merged.ContainsKey("Authorization"))
        {
            string raw = $"{options.BasicAuthUsername}:{options.BasicAuthPassword ?? string.Empty}";
            merged["Authorization"] = "Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(raw));
        }

        return JsonSerializer.Serialize(merged);
    }

    private static DownloadRequestOptions BuildRequestOptions(DownloadItem item)
    {
        Dictionary<string, string>? cookies = string.IsNullOrWhiteSpace(item.CookiesJson)
            ? null
            : JsonSerializer.Deserialize<Dictionary<string, string>>(item.CookiesJson);

        Dictionary<string, string>? headers = string.IsNullOrWhiteSpace(item.CustomHeadersJson)
            ? null
            : JsonSerializer.Deserialize<Dictionary<string, string>>(item.CustomHeadersJson);

        ProxyConfiguration? proxy = string.IsNullOrWhiteSpace(item.ProxyJson)
            ? null
            : JsonSerializer.Deserialize<ProxyConfiguration>(item.ProxyJson);

        return new DownloadRequestOptions
        {
            UserAgent = item.UserAgent,
            Referer = item.Referer,
            Cookies = cookies,
            CustomHeaders = headers,
            Proxy = proxy,
            MaxConnections = item.MaxConnections,
            SpeedLimitBytesPerSec = item.SpeedLimitBytesPerSec,
            ExpectedSha256 = item.ExpectedSha256,
            SaveDirectory = item.SaveDirectory,
            QueueId = item.QueueId,
            CategoryId = item.CategoryId
        };
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        List<ActiveDownloadContext> activeSnapshot = _active.Values.ToList();
        foreach (ActiveDownloadContext ctx in activeSnapshot)
        {
            ctx.StopReason = StopReason.Pause;
            ctx.Cts.Cancel();
        }

        if (activeSnapshot.Count > 0)
        {
            try
            {
                await Task.WhenAll(activeSnapshot.Select(c => c.ExecutionTask)).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort graceful pause on shutdown
            }
        }

        Task[] pumpSnapshot = _pendingPumpTasks.Keys.ToArray();
        if (pumpSnapshot.Length > 0)
        {
            try
            {
                await Task.WhenAll(pumpSnapshot).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch
            {
                // Ignore
            }
        }

        _telemetryChannel.Writer.TryComplete();
        _globalLimiter.Dispose();
        _sharedClient.Dispose();
        _queuePumpLock.Dispose();

        if (_ownsDatabase)
        {
            await _database.DisposeAsync().ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private enum StopReason
    {
        Pause,
        Cancel
    }

    private sealed class ActiveDownloadContext : IDisposable
    {
        public ActiveDownloadContext(DownloadItem item)
        {
            Item = item;
            Limiter = new BandwidthLimiter(item.SpeedLimitBytesPerSec ?? 0);
        }

        public DownloadItem Item { get; }
        public CancellationTokenSource Cts { get; } = new();
        public BandwidthLimiter Limiter { get; }
        public SpeedCalculator Speed { get; } = new();
        public StopReason StopReason { get; set; } = StopReason.Pause;
        public bool DeleteTempOnCancel { get; set; }
        public Task ExecutionTask { get; set; } = Task.CompletedTask;
        public TaskCompletionSource InitialTransitionTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Dispose()
        {
            Cts.Dispose();
            Limiter.Dispose();
        }
    }
}
