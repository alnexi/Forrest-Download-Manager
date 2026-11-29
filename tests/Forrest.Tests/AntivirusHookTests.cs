using Forrest.Core.Engine;
using Forrest.Core.Models;
using Forrest.Core.Persistence;
using Forrest.Core.Security;
using Forrest.Tests.Infrastructure;

namespace Forrest.Tests;

public sealed class AntivirusHookTests : IAsyncLifetime
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly string _downloadDir;
    private TestHttpServer _server = null!;

    public AntivirusHookTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "ForrestAvTests_" + Guid.NewGuid().ToString("N"));
        _dbPath = Path.Combine(_tempDir, "forrest_av.db");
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

    [Theory]
    [InlineData(AntivirusScanStatus.Clean)]
    [InlineData(AntivirusScanStatus.ThreatDetected)]
    public async Task DownloadManager_InvokesAntivirusScannerWhenEnabled_AndPersistsStatus(AntivirusScanStatus expectedStatus)
    {
        byte[] payload = new byte[64 * 1024];
        new Random(77).NextBytes(payload);
        string url = _server.MapRoute("/scan-target.exe", new TestHttpRoute { Payload = payload });

        await using var db = new ForrestDatabase(_dbPath);
        await db.InitializeAsync();
        var settings = new SqliteSettingsRepository(db);
        await settings.SetAsync(SettingKeys.AntivirusEnabled, "true");

        var fakeScanner = new FakeAntivirusScanner(expectedStatus);
        await using var manager = new DownloadManager(db, ownsDatabase: false, antivirusScanner: fakeScanner);
        await manager.InitializeAsync();

        DownloadItem item = await manager.EnqueueDownloadAsync(url, new DownloadRequestOptions
        {
            SaveDirectory = _downloadDir,
            MaxConnections = 2
        });

        DownloadItem completed = await manager.WaitForCompletionAsync(item.Id);

        Assert.Equal(DownloadStatus.Completed, completed.Status);
        Assert.Equal(expectedStatus, completed.AntivirusScanStatus);
        Assert.Single(fakeScanner.ScannedPaths);

        DownloadItem? persisted = await manager.GetDownloadAsync(item.Id);
        Assert.NotNull(persisted);
        Assert.Equal(expectedStatus, persisted.AntivirusScanStatus);
    }

    private sealed class FakeAntivirusScanner : IAntivirusScanner
    {
        private readonly AntivirusScanStatus _status;

        public FakeAntivirusScanner(AntivirusScanStatus status) => _status = status;

        public List<string> ScannedPaths { get; } = [];

        public Task<AntivirusScanOutcome> ScanAsync(string filePath, CancellationToken cancellationToken = default)
        {
            ScannedPaths.Add(filePath);
            return Task.FromResult(new AntivirusScanOutcome(_status, $"Mock scan: {_status}"));
        }
    }
}
