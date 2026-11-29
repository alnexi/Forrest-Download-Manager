using System.Collections.Concurrent;
using System.Globalization;
using Forrest.Core.Engine;
using Forrest.Core.Models;
using Forrest.Core.Persistence;

namespace Forrest.Core.Scheduling;

public sealed record SynchronizationRunResult(
    int CheckedCount,
    int UpdatedCount,
    int SkippedCount,
    int FailedCount);

/// <summary>
/// Orchestrates queue concurrency, download ordering, scheduled start/stop windows,
/// synchronization queue checks, and post-completion system actions.
/// </summary>
public sealed class QueueSchedulerService : IAsyncDisposable, IDisposable
{
    private readonly IQueueRepository _queues;
    private readonly IDownloadRepository _downloads;
    private readonly DownloadManager _downloadManager;
    private readonly ISystemPowerActionExecutor _powerExecutor;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private readonly ConcurrentDictionary<long, QueueRunState> _runningQueues = new();
    private readonly ConcurrentDictionary<long, string?> _customCommands = new();
    private readonly ConcurrentDictionary<long, string> _triggeredStarts = new();
    private readonly ConcurrentDictionary<long, string> _triggeredStops = new();

    private ITimer? _scheduleTimer;
    private DateTimeOffset _lastEvaluatedUtc;
    private int _evaluatingFlag;
    private bool _disposed;

    public QueueSchedulerService(
        IQueueRepository queues,
        IDownloadRepository downloads,
        DownloadManager downloadManager,
        ISystemPowerActionExecutor? powerExecutor = null,
        TimeProvider? timeProvider = null)
    {
        _queues = queues ?? throw new ArgumentNullException(nameof(queues));
        _downloads = downloads ?? throw new ArgumentNullException(nameof(downloads));
        _downloadManager = downloadManager ?? throw new ArgumentNullException(nameof(downloadManager));
        _powerExecutor = powerExecutor ?? new WindowsSystemPowerActionExecutor();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _lastEvaluatedUtc = _timeProvider.GetUtcNow();

        _downloadManager.StateChanged += OnDownloadStateChanged;
    }

    public event EventHandler<long>? QueueCompleted;

    public void Start(TimeSpan? pollInterval = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_scheduleTimer is not null)
        {
            return;
        }

        _lastEvaluatedUtc = _timeProvider.GetUtcNow();
        TimeSpan interval = pollInterval ?? TimeSpan.FromSeconds(1);
        _scheduleTimer = _timeProvider.CreateTimer(OnTimerTick, state: null, interval, interval);
    }

    public void SetQueueCustomCommand(long queueId, string? customCommand)
    {
        _customCommands[queueId] = customCommand;
    }

    public async Task AddToQueueAsync(Guid downloadId, long queueId, CancellationToken cancellationToken = default)
    {
        DownloadItem item = await _downloads.GetByIdAsync(downloadId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Download '{downloadId}' was not found.");

        IReadOnlyList<DownloadItem> all = await _downloads.GetAllAsync(cancellationToken).ConfigureAwait(false);
        int maxSort = all.Where(d => d.QueueId == queueId).Select(d => d.SortOrder).DefaultIfEmpty(-1).Max();

        item.QueueId = queueId;
        item.SortOrder = maxSort + 1;
        await _downloads.UpdateAsync(item, cancellationToken).ConfigureAwait(false);
    }

    public async Task RemoveFromQueueAsync(Guid downloadId, CancellationToken cancellationToken = default)
    {
        DownloadItem item = await _downloads.GetByIdAsync(downloadId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Download '{downloadId}' was not found.");

        if (item.QueueId is long qId && _runningQueues.TryGetValue(qId, out QueueRunState? state))
        {
            state.ActiveDownloads.TryRemove(downloadId, out _);
        }

        if (item.Status is DownloadStatus.Downloading or DownloadStatus.Probing)
        {
            await _downloadManager.PauseDownloadAsync(downloadId, cancellationToken).ConfigureAwait(false);
            item = (await _downloads.GetByIdAsync(downloadId, cancellationToken).ConfigureAwait(false))!;
        }

        item.QueueId = null;
        await _downloads.UpdateAsync(item, cancellationToken).ConfigureAwait(false);
    }

    public Task MoveToQueueAsync(Guid downloadId, long targetQueueId, CancellationToken cancellationToken = default) =>
        AddToQueueAsync(downloadId, targetQueueId, cancellationToken);

    public async Task ReorderQueueAsync(
        long queueId,
        IReadOnlyList<Guid> orderedDownloadIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(orderedDownloadIds);

        IReadOnlyList<DownloadItem> all = await _downloads.GetAllAsync(cancellationToken).ConfigureAwait(false);
        var byId = all.Where(d => d.QueueId == queueId).ToDictionary(d => d.Id);

        int sort = 0;
        foreach (Guid id in orderedDownloadIds)
        {
            if (byId.TryGetValue(id, out DownloadItem? item))
            {
                item.SortOrder = sort++;
                await _downloads.UpdateAsync(item, cancellationToken).ConfigureAwait(false);
                byId.Remove(id);
            }
        }

        foreach (DownloadItem remaining in byId.Values.OrderBy(d => d.SortOrder).ThenBy(d => d.CreatedAtUtc))
        {
            remaining.SortOrder = sort++;
            await _downloads.UpdateAsync(remaining, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task StartQueueAsync(long queueId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        DownloadQueue queue = await _queues.GetByIdAsync(queueId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Queue '{queueId}' was not found.");

        if (!queue.IsEnabled)
        {
            return;
        }

        if (string.Equals(queue.Name, "Synchronization Queue", StringComparison.OrdinalIgnoreCase))
        {
            await RunSynchronizationQueueAsync(queueId, waitForCompletion: false, cancellationToken).ConfigureAwait(false);
        }

        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            QueueRunState state = _runningQueues.GetOrAdd(queueId, _ => new QueueRunState(queueId));
            state.StopRequested = false;
            await PumpQueueLockedAsync(queue, state, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _stateGate.Release();
        }
    }

    public async Task StopQueueAsync(long queueId, CancellationToken cancellationToken = default)
    {
        List<Guid> toPause;
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_runningQueues.TryRemove(queueId, out QueueRunState? state))
            {
                state.StopRequested = true;
                toPause = state.ActiveDownloads.Keys.ToList();
            }
            else
            {
                IReadOnlyList<DownloadItem> all = await _downloads.GetAllAsync(cancellationToken).ConfigureAwait(false);
                toPause = all
                    .Where(d => d.QueueId == queueId && d.Status is DownloadStatus.Downloading or DownloadStatus.Probing)
                    .Select(d => d.Id)
                    .ToList();
            }
        }
        finally
        {
            _stateGate.Release();
        }

        foreach (Guid id in toPause)
        {
            await _downloadManager.PauseDownloadAsync(id, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Re-probes completed items in a Synchronization Queue and re-downloads only files whose server metadata changed.
    /// </summary>
    public async Task<SynchronizationRunResult> RunSynchronizationQueueAsync(
        long queueId,
        bool waitForCompletion = true,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<DownloadItem> all = await _downloads.GetAllAsync(cancellationToken).ConfigureAwait(false);
        List<DownloadItem> completedItems = all
            .Where(d => d.QueueId == queueId && d.Status == DownloadStatus.Completed)
            .OrderBy(d => d.SortOrder)
            .ThenBy(d => d.CreatedAtUtc)
            .ToList();

        int checkedCount = 0;
        int updatedCount = 0;
        int skippedCount = 0;
        int failedCount = 0;
        var startedIds = new List<Guid>();

        foreach (DownloadItem item in completedItems)
        {
            checkedCount++;
            try
            {
                UrlProbeResult probe = await _downloadManager.ProbeUrlAsync(item.Url, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!HasRemoteFileChanged(item, probe))
                {
                    skippedCount++;
                    continue;
                }

                // Server file changed: reset state and re-download
                item.FinalUrl = probe.FinalUrl;
                item.ETag = probe.ETag;
                item.LastModified = probe.LastModified;
                item.TotalBytes = probe.TotalBytes;
                item.SupportsResume = probe.SupportsResume;
                item.DownloadedBytes = 0;
                item.ComputedSha256 = null;
                item.CompletedAtUtc = null;
                item.ErrorMessage = null;
                item.Status = DownloadStatus.Queued;

                string targetPath = Path.Combine(item.SaveDirectory, item.FileName);
                if (File.Exists(targetPath))
                {
                    File.Delete(targetPath);
                }

                await _downloads.ReplaceSegmentsAsync(item.Id, [], cancellationToken).ConfigureAwait(false);
                await _downloads.UpdateAsync(item, cancellationToken).ConfigureAwait(false);

                await _downloadManager.StartDownloadAsync(item.Id, cancellationToken).ConfigureAwait(false);
                startedIds.Add(item.Id);
                updatedCount++;
            }
            catch
            {
                failedCount++;
            }
        }

        if (waitForCompletion && startedIds.Count > 0)
        {
            foreach (Guid id in startedIds)
            {
                await _downloadManager.WaitForCompletionAsync(id, cancellationToken).ConfigureAwait(false);
            }
        }

        return new SynchronizationRunResult(checkedCount, updatedCount, skippedCount, failedCount);
    }

    public async Task EvaluateSchedulesAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        DateTimeOffset nowUtc = _timeProvider.GetUtcNow();
        DateTimeOffset previousUtc = _lastEvaluatedUtc;
        if (nowUtc < previousUtc)
        {
            previousUtc = nowUtc;
        }

        IReadOnlyList<DownloadQueue> queues = await _queues.GetAllAsync(cancellationToken).ConfigureAwait(false);
        foreach (DownloadQueue queue in queues)
        {
            if (!queue.IsEnabled)
            {
                continue;
            }

            bool startDue = IsTriggerDue(
                queue.StartTimeUtc,
                queue.DaysOfWeekMask,
                previousUtc,
                nowUtc,
                _triggeredStarts,
                queue.Id);

            bool stopDue = IsTriggerDue(
                queue.StopTimeUtc,
                queue.DaysOfWeekMask,
                previousUtc,
                nowUtc,
                _triggeredStops,
                queue.Id);

            if (stopDue)
            {
                await StopQueueAsync(queue.Id, cancellationToken).ConfigureAwait(false);
            }

            if (startDue && !stopDue)
            {
                await StartQueueAsync(queue.Id, cancellationToken).ConfigureAwait(false);
            }
        }

        _lastEvaluatedUtc = nowUtc;
    }

    private async Task PumpQueueLockedAsync(
        DownloadQueue queue,
        QueueRunState state,
        CancellationToken cancellationToken)
    {
        if (state.StopRequested)
        {
            return;
        }

        IReadOnlyList<DownloadItem> all = await _downloads.GetAllAsync(cancellationToken).ConfigureAwait(false);
        List<DownloadItem> queueItems = all
            .Where(d => d.QueueId == queue.Id)
            .OrderBy(d => d.SortOrder)
            .ThenBy(d => d.CreatedAtUtc)
            .ToList();

        // Sync active set with persisted statuses
        foreach (Guid activeId in state.ActiveDownloads.Keys.ToList())
        {
            DownloadItem? match = queueItems.FirstOrDefault(d => d.Id == activeId);
            if (match is null || match.Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Cancelled or DownloadStatus.Paused)
            {
                state.ActiveDownloads.TryRemove(activeId, out _);
            }
        }

        int maxConcurrent = Math.Max(1, queue.MaxConcurrentDownloads);
        List<DownloadItem> candidates = queueItems
            .Where(d => d.Status is DownloadStatus.Queued or DownloadStatus.Paused && !state.ActiveDownloads.ContainsKey(d.Id))
            .ToList();

        foreach (DownloadItem item in candidates)
        {
            if (state.ActiveDownloads.Count >= maxConcurrent)
            {
                break;
            }

            state.ActiveDownloads[item.Id] = 0;
            if (item.Status == DownloadStatus.Paused)
            {
                await _downloadManager.ResumeDownloadAsync(item.Id, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _downloadManager.StartDownloadAsync(item.Id, cancellationToken).ConfigureAwait(false);
            }
        }

        if (state.ActiveDownloads.IsEmpty && candidates.Count == 0 && !state.StopRequested)
        {
            _runningQueues.TryRemove(queue.Id, out _);
            _customCommands.TryGetValue(queue.Id, out string? customCmd);
            await _powerExecutor.ExecuteAsync(queue.PostCompletionAction, customCmd, cancellationToken).ConfigureAwait(false);
            QueueCompleted?.Invoke(this, queue.Id);
        }
    }

    private void OnDownloadStateChanged(object? sender, DownloadStateChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (e.NewStatus is not (DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Cancelled))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _stateGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    foreach ((long queueId, QueueRunState state) in _runningQueues)
                    {
                        if (state.ActiveDownloads.TryRemove(e.DownloadId, out _))
                        {
                            DownloadQueue? queue = await _queues.GetByIdAsync(queueId).ConfigureAwait(false);
                            if (queue is not null && !state.StopRequested)
                            {
                                await PumpQueueLockedAsync(queue, state, CancellationToken.None).ConfigureAwait(false);
                            }
                        }
                    }
                }
                finally
                {
                    _stateGate.Release();
                }
            }
            catch
            {
                // Avoid unobserved background exception on shutdown
            }
        });
    }

    private void OnTimerTick(object? state)
    {
        if (_disposed || Interlocked.CompareExchange(ref _evaluatingFlag, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await EvaluateSchedulesAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Prevent timer crash
            }
            finally
            {
                Volatile.Write(ref _evaluatingFlag, 0);
            }
        });
    }

    private static bool IsTriggerDue(
        string? scheduleSpec,
        int daysMask,
        DateTimeOffset previousUtc,
        DateTimeOffset nowUtc,
        ConcurrentDictionary<long, string> triggeredRegistry,
        long queueId)
    {
        if (string.IsNullOrWhiteSpace(scheduleSpec))
        {
            return false;
        }

        string trimmed = scheduleSpec.Trim();

        // Check one-time ISO-8601 timestamp
        if (trimmed.Contains('T', StringComparison.OrdinalIgnoreCase) || trimmed.Contains('-', StringComparison.Ordinal))
        {
            if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset oneTimeUtc))
            {
                string key = "once:" + oneTimeUtc.ToString("O");
                if (nowUtc >= oneTimeUtc && previousUtc <= oneTimeUtc &&
                    (!triggeredRegistry.TryGetValue(queueId, out string? prev) || prev != key))
                {
                    triggeredRegistry[queueId] = key;
                    return true;
                }
            }

            return false;
        }

        // Recurring daily HH:mm or HH:mm:ss
        if (!TimeOnly.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out TimeOnly tod))
        {
            return false;
        }

        // Check each day from previousUtc.Date through nowUtc.Date
        DateTime startDate = previousUtc.UtcDateTime.Date;
        DateTime endDate = nowUtc.UtcDateTime.Date;

        for (DateTime day = startDate; day <= endDate; day = day.AddDays(1))
        {
            int dayBit = 1 << (int)day.DayOfWeek;
            if ((daysMask & dayBit) == 0)
            {
                continue;
            }

            DateTimeOffset occurrence = new DateTimeOffset(day + tod.ToTimeSpan(), TimeSpan.Zero);
            if (occurrence > previousUtc && occurrence <= nowUtc)
            {
                string key = occurrence.ToString("O");
                if (!triggeredRegistry.TryGetValue(queueId, out string? last) || last != key)
                {
                    triggeredRegistry[queueId] = key;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasRemoteFileChanged(DownloadItem item, UrlProbeResult probe)
    {
        if (!string.IsNullOrEmpty(item.ETag) && !string.IsNullOrEmpty(probe.ETag))
        {
            return !string.Equals(item.ETag, probe.ETag, StringComparison.Ordinal);
        }

        if (item.TotalBytes.HasValue && probe.TotalBytes.HasValue && item.TotalBytes.Value != probe.TotalBytes.Value)
        {
            return true;
        }

        if (!string.IsNullOrEmpty(item.LastModified) && !string.IsNullOrEmpty(probe.LastModified))
        {
            return !string.Equals(item.LastModified, probe.LastModified, StringComparison.Ordinal);
        }

        return false;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _downloadManager.StateChanged -= OnDownloadStateChanged;

        if (_scheduleTimer is not null)
        {
            await _scheduleTimer.DisposeAsync().ConfigureAwait(false);
            _scheduleTimer = null;
        }

        _stateGate.Dispose();
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private sealed class QueueRunState
    {
        public QueueRunState(long queueId)
        {
            QueueId = queueId;
        }

        public long QueueId { get; }
        public ConcurrentDictionary<Guid, byte> ActiveDownloads { get; } = new();
        public volatile bool StopRequested;
    }
}
