using Forrest.Core.Models;

namespace Forrest.Core.Persistence;

public interface IDownloadRepository
{
    Task<DownloadItem?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DownloadItem>> GetAllAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DownloadItem>> GetByStatusAsync(DownloadStatus status, CancellationToken cancellationToken = default);
    Task AddAsync(DownloadItem download, IReadOnlyList<DownloadSegment>? segments = null, CancellationToken cancellationToken = default);
    Task UpdateAsync(DownloadItem download, CancellationToken cancellationToken = default);
    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DownloadSegment>> GetSegmentsAsync(Guid downloadId, CancellationToken cancellationToken = default);
    Task ReplaceSegmentsAsync(Guid downloadId, IReadOnlyList<DownloadSegment> segments, CancellationToken cancellationToken = default);
    Task UpsertSegmentCheckpointAsync(Guid downloadId, long downloadedBytes, IReadOnlyList<DownloadSegment> segments, CancellationToken cancellationToken = default);
}

public interface ICategoryRepository
{
    Task<IReadOnlyList<Category>> GetAllAsync(CancellationToken cancellationToken = default);
    Task<Category?> GetByIdAsync(long id, CancellationToken cancellationToken = default);
    Task<Category?> GetByNameAsync(string name, CancellationToken cancellationToken = default);
    Task<Category> AddAsync(Category category, CancellationToken cancellationToken = default);
    Task UpdateAsync(Category category, CancellationToken cancellationToken = default);
    Task DeleteAsync(long id, CancellationToken cancellationToken = default);
}

public interface IQueueRepository
{
    Task<IReadOnlyList<DownloadQueue>> GetAllAsync(CancellationToken cancellationToken = default);
    Task<DownloadQueue?> GetByIdAsync(long id, CancellationToken cancellationToken = default);
    Task<DownloadQueue?> GetMainQueueAsync(CancellationToken cancellationToken = default);
    Task<DownloadQueue> AddAsync(DownloadQueue queue, CancellationToken cancellationToken = default);
    Task UpdateAsync(DownloadQueue queue, CancellationToken cancellationToken = default);
    Task DeleteAsync(long id, CancellationToken cancellationToken = default);
}

public interface ISettingsRepository
{
    Task<string?> GetAsync(string key, CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<string, string>> GetAllAsync(CancellationToken cancellationToken = default);
    Task SetAsync(string key, string value, CancellationToken cancellationToken = default);
    Task DeleteAsync(string key, CancellationToken cancellationToken = default);
    Task<int> GetIntAsync(string key, int defaultValue, CancellationToken cancellationToken = default);
    Task<long> GetLongAsync(string key, long defaultValue, CancellationToken cancellationToken = default);
    Task<bool> GetBoolAsync(string key, bool defaultValue, CancellationToken cancellationToken = default);
}

public interface ISiteLoginRepository
{
    Task<IReadOnlyList<SiteLogin>> GetAllAsync(CancellationToken cancellationToken = default);
    Task<SiteLogin?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<SiteLogin?> FindMatchingAsync(string url, CancellationToken cancellationToken = default);
    Task AddAsync(SiteLogin login, CancellationToken cancellationToken = default);
    Task UpdateAsync(SiteLogin login, CancellationToken cancellationToken = default);
    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}
