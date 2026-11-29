using Forrest.Core.Models;

namespace Forrest.Core.Engine;

/// <summary>
/// Thread-safe coordinator managing byte-range segments and IDM-style dynamic work-stealing.
/// </summary>
internal sealed class SegmentCoordinator
{
    public const long MinSegmentSize = 256 * 1024;  // 256 KB
    public const long SplitThreshold = 512 * 1024;  // 512 KB
    public const int MaxAllowedConnections = 32;

    private readonly Lock _lock = new();
    private readonly Guid _downloadId;
    private readonly List<SegmentState> _segments = [];
    private int _nextSegmentIndex;

    public SegmentCoordinator(Guid downloadId, long totalBytes, int maxConnections)
    {
        _downloadId = downloadId;
        int clampedMax = Math.Clamp(maxConnections, 1, MaxAllowedConnections);
        int count = totalBytes <= 0
            ? 1
            : (int)Math.Min(clampedMax, Math.Max(1L, totalBytes / MinSegmentSize));

        long baseSize = totalBytes / count;
        long remainder = totalBytes % count;
        long offset = 0;

        for (int i = 0; i < count; i++)
        {
            long len = baseSize + (i < remainder ? 1 : 0);
            _segments.Add(new SegmentState
            {
                SegmentIndex = i,
                StartByte = offset,
                EndByte = offset + len - 1,
                DownloadedBytes = 0,
                Status = SegmentStatus.Pending
            });
            offset += len;
        }

        _nextSegmentIndex = count;
    }

    public SegmentCoordinator(Guid downloadId, IReadOnlyList<DownloadSegment> existingSegments)
    {
        _downloadId = downloadId;
        foreach (DownloadSegment seg in existingSegments.OrderBy(s => s.SegmentIndex))
        {
            bool isDone = seg.DownloadedBytes >= seg.TotalLength && seg.TotalLength > 0;
            _segments.Add(new SegmentState
            {
                SegmentIndex = seg.SegmentIndex,
                StartByte = seg.StartByte,
                EndByte = seg.EndByte,
                DownloadedBytes = seg.DownloadedBytes,
                Status = isDone ? SegmentStatus.Completed : SegmentStatus.Pending
            });
            _nextSegmentIndex = Math.Max(_nextSegmentIndex, seg.SegmentIndex + 1);
        }
    }

    public SegmentState? TryClaimInitialOrNextSegment()
    {
        lock (_lock)
        {
            SegmentState? pending = _segments.FirstOrDefault(s =>
                s.Status is SegmentStatus.Pending or SegmentStatus.Paused or SegmentStatus.Failed &&
                s.RemainingBytesLocked > 0);

            if (pending is not null)
            {
                pending.Status = SegmentStatus.Active;
                return pending;
            }

            return TrySplitLargestActiveLocked();
        }
    }

    public SegmentState? CompleteAndStealNext(SegmentState finished)
    {
        lock (_lock)
        {
            finished.InFlightBytes = 0;
            finished.Status = finished.RemainingBytesLocked <= 0
                ? SegmentStatus.Completed
                : SegmentStatus.Pending;

            SegmentState? pending = _segments.FirstOrDefault(s =>
                s.Status is SegmentStatus.Pending or SegmentStatus.Paused or SegmentStatus.Failed &&
                s.RemainingBytesLocked > 0);

            if (pending is not null)
            {
                pending.Status = SegmentStatus.Active;
                return pending;
            }

            return TrySplitLargestActiveLocked();
        }
    }

    public void MarkSegmentFailed(SegmentState segment)
    {
        lock (_lock)
        {
            segment.InFlightBytes = 0;
            if (segment.RemainingBytesLocked > 0)
            {
                segment.Status = SegmentStatus.Failed;
            }
            else
            {
                segment.Status = SegmentStatus.Completed;
            }
        }
    }

    public void MarkIncompleteSegmentsPaused()
    {
        lock (_lock)
        {
            foreach (SegmentState seg in _segments)
            {
                seg.InFlightBytes = 0;
                if (seg.Status != SegmentStatus.Completed)
                {
                    seg.Status = seg.RemainingBytesLocked <= 0
                        ? SegmentStatus.Completed
                        : SegmentStatus.Paused;
                }
            }
        }
    }

    public bool TryReserveWrite(SegmentState seg, int bytesRead, out long writeOffset, out int bytesToWrite, out bool reachedSegmentEnd)
    {
        lock (_lock)
        {
            long currentPos = seg.StartByte + seg.DownloadedBytes;
            long remaining = seg.EndByte - currentPos + 1;
            if (remaining <= 0)
            {
                writeOffset = 0;
                bytesToWrite = 0;
                reachedSegmentEnd = true;
                return false;
            }

            bytesToWrite = (int)Math.Min(bytesRead, remaining);
            writeOffset = currentPos;
            seg.InFlightBytes = bytesToWrite;
            reachedSegmentEnd = bytesToWrite >= remaining;
            return true;
        }
    }

    public void CommitWrite(SegmentState seg, int bytesWritten)
    {
        lock (_lock)
        {
            seg.DownloadedBytes += bytesWritten;
            seg.InFlightBytes = 0;
        }
    }

    public void AbortInFlight(SegmentState seg)
    {
        lock (_lock)
        {
            seg.InFlightBytes = 0;
        }
    }

    public long GetTotalDownloadedBytes()
    {
        lock (_lock)
        {
            long sum = 0;
            foreach (SegmentState seg in _segments)
            {
                sum += seg.DownloadedBytes;
            }

            return sum;
        }
    }

    public bool AreAllCompleted()
    {
        lock (_lock)
        {
            return _segments.All(s => s.RemainingBytesLocked <= 0);
        }
    }

    public List<DownloadSegment> SnapshotEntities()
    {
        lock (_lock)
        {
            return _segments.Select(s => new DownloadSegment
            {
                DownloadId = _downloadId,
                SegmentIndex = s.SegmentIndex,
                StartByte = s.StartByte,
                EndByte = s.EndByte,
                DownloadedBytes = s.DownloadedBytes,
                Status = s.Status
            }).ToList();
        }
    }

    public List<SegmentProgressSnapshot> SnapshotProgress()
    {
        lock (_lock)
        {
            return _segments.Select(s => new SegmentProgressSnapshot(
                s.SegmentIndex,
                s.StartByte,
                s.EndByte,
                s.DownloadedBytes,
                s.Status)).ToList();
        }
    }

    private SegmentState? TrySplitLargestActiveLocked()
    {
        SegmentState? target = null;
        long largestAvailable = SplitThreshold;

        foreach (SegmentState seg in _segments)
        {
            if (seg.Status != SegmentStatus.Active)
            {
                continue;
            }

            long safeRemaining = seg.SafeRemainingAfterInFlightLocked;
            if (safeRemaining > largestAvailable)
            {
                largestAvailable = safeRemaining;
                target = seg;
            }
        }

        if (target is null)
        {
            return null;
        }

        long splitSize = largestAvailable / 2;
        if (splitSize < MinSegmentSize)
        {
            return null;
        }

        long newChildStart = target.EndByte - splitSize + 1;
        long oldEnd = target.EndByte;
        target.EndByte = newChildStart - 1;

        var child = new SegmentState
        {
            SegmentIndex = _nextSegmentIndex++,
            StartByte = newChildStart,
            EndByte = oldEnd,
            DownloadedBytes = 0,
            Status = SegmentStatus.Active
        };

        _segments.Add(child);
        return child;
    }

    internal sealed class SegmentState
    {
        public int SegmentIndex { get; init; }
        public long StartByte { get; init; }
        public long EndByte { get; set; }
        public long DownloadedBytes { get; set; }
        public long InFlightBytes { get; set; }
        public SegmentStatus Status { get; set; }

        public long RemainingBytesLocked => Math.Max(0, EndByte - (StartByte + DownloadedBytes) + 1);
        public long SafeRemainingAfterInFlightLocked =>
            Math.Max(0, EndByte - (StartByte + DownloadedBytes + InFlightBytes) + 1);
    }
}
