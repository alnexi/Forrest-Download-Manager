using Forrest.Core.Models;
using Forrest.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace Forrest.Tests;

public sealed class PersistenceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public PersistenceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "ForrestTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "forrest_test.db");
    }

    [Fact]
    public async Task InitializeAsync_EnablesWalAndForeignKeys_AndSeedsIdmDefaults()
    {
        await using var db = new ForrestDatabase(_dbPath);
        await db.InitializeAsync();

        await using SqliteConnection conn = await db.OpenConnectionAsync();

        await using (SqliteCommand pragmaCmd = conn.CreateCommand())
        {
            pragmaCmd.CommandText = "PRAGMA journal_mode;";
            string? mode = (await pragmaCmd.ExecuteScalarAsync())?.ToString();
            Assert.Equal("wal", mode, ignoreCase: true);
        }

        await using (SqliteCommand fkCmd = conn.CreateCommand())
        {
            fkCmd.CommandText = "PRAGMA foreign_keys;";
            long fk = Convert.ToInt64(await fkCmd.ExecuteScalarAsync());
            Assert.Equal(1L, fk);
        }

        var categoryRepo = new SqliteCategoryRepository(db);
        IReadOnlyList<Category> categories = await categoryRepo.GetAllAsync();
        Assert.Equal(6, categories.Count);
        Assert.Contains(categories, c => c.Name == "Compressed" && c.Extensions.Contains("zip"));
        Assert.Contains(categories, c => c.Name == "Documents" && c.Extensions.Contains("pdf"));
        Assert.Contains(categories, c => c.Name == "Music" && c.Extensions.Contains("flac"));
        Assert.Contains(categories, c => c.Name == "Programs" && c.Extensions.Contains("msix"));
        Assert.Contains(categories, c => c.Name == "Video" && c.Extensions.Contains("mkv"));
        Assert.Contains(categories, c => c.Name == "General" && c.IsDefault && c.Extensions == "*");

        var queueRepo = new SqliteQueueRepository(db);
        IReadOnlyList<DownloadQueue> queues = await queueRepo.GetAllAsync();
        Assert.Equal(2, queues.Count);
        Assert.Contains(queues, q => q.Name == "Main Download Queue" && q.IsMainQueue && q.MaxConcurrentDownloads == 4);
        Assert.Contains(queues, q => q.Name == "Synchronization Queue" && !q.IsMainQueue);

        var settingsRepo = new SqliteSettingsRepository(db);
        Assert.Equal(8, await settingsRepo.GetIntAsync(SettingKeys.DefaultMaxConnections, 0));
        Assert.Equal(4, await settingsRepo.GetIntAsync(SettingKeys.MaxConcurrentDownloads, 0));
        Assert.Equal(0, await settingsRepo.GetLongAsync(SettingKeys.GlobalSpeedLimitBytesPerSec, -1));
        Assert.Equal(10, await settingsRepo.GetIntAsync(SettingKeys.DefaultRetryAttempts, 0));
        Assert.Equal(2, await settingsRepo.GetIntAsync(SettingKeys.RetryBaseDelaySeconds, 0));
        Assert.True(await settingsRepo.GetBoolAsync(SettingKeys.AutoVerifySha256, false));
        Assert.False(string.IsNullOrWhiteSpace(await settingsRepo.GetAsync(SettingKeys.DefaultDownloadRoot)));
    }

    [Fact]
    public async Task SettingsRepository_CrudOperations_WorkCorrectly()
    {
        await using var db = new ForrestDatabase(_dbPath);
        await db.InitializeAsync();
        var settings = new SqliteSettingsRepository(db);

        await settings.SetAsync("CustomKey", "ValueA");
        Assert.Equal("ValueA", await settings.GetAsync("CustomKey"));

        await settings.SetAsync("CustomKey", "ValueB");
        Assert.Equal("ValueB", await settings.GetAsync("CustomKey"));

        IReadOnlyDictionary<string, string> all = await settings.GetAllAsync();
        Assert.Equal("ValueB", all["CustomKey"]);

        await settings.DeleteAsync("CustomKey");
        Assert.Null(await settings.GetAsync("CustomKey"));
    }

    [Fact]
    public async Task DownloadRepository_DeleteDownload_CascadeDeletesSegments()
    {
        await using var db = new ForrestDatabase(_dbPath);
        await db.InitializeAsync();
        var downloadRepo = new SqliteDownloadRepository(db);

        var id = Guid.NewGuid();
        var item = new DownloadItem
        {
            Id = id,
            Url = "http://127.0.0.1/test.bin",
            FileName = "test.bin",
            SaveDirectory = _tempDir,
            TempFilePath = Path.Combine(_tempDir, "test.bin.fdm"),
            Status = DownloadStatus.Paused,
            TotalBytes = 1024
        };

        DownloadSegment[] segments =
        [
            new() { DownloadId = id, SegmentIndex = 0, StartByte = 0, EndByte = 511, DownloadedBytes = 200, Status = SegmentStatus.Paused },
            new() { DownloadId = id, SegmentIndex = 1, StartByte = 512, EndByte = 1023, DownloadedBytes = 100, Status = SegmentStatus.Paused }
        ];

        await downloadRepo.AddAsync(item, segments);
        Assert.Equal(2, (await downloadRepo.GetSegmentsAsync(id)).Count);

        await downloadRepo.DeleteAsync(id);
        Assert.Null(await downloadRepo.GetByIdAsync(id));
        Assert.Empty(await downloadRepo.GetSegmentsAsync(id));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
