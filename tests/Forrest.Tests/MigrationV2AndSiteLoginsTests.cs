using System.Security.Cryptography;
using Forrest.Core.Engine;
using Forrest.Core.Models;
using Forrest.Core.Persistence;
using Forrest.Core.Security;
using Forrest.Tests.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Forrest.Tests;

public sealed class MigrationV2AndSiteLoginsTests : IAsyncLifetime
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly string _downloadDir;
    private TestHttpServer _server = null!;

    public MigrationV2AndSiteLoginsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "ForrestV2Tests_" + Guid.NewGuid().ToString("N"));
        _dbPath = Path.Combine(_tempDir, "forrest_v2.db");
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
    public async Task MigrationV1ToV2_UpgradesExistingDatabaseSafelyAndPreservesData()
    {
        // Manually construct a v1 schema database without v2 columns or SiteLogins table
        var builder = new SqliteConnectionStringBuilder { DataSource = _dbPath, Pooling = false };
        await using (var conn = new SqliteConnection(builder.ConnectionString))
        {
            await conn.OpenAsync();
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE SchemaMigrations (Version INTEGER PRIMARY KEY, Name TEXT NOT NULL, AppliedAtUtc TEXT NOT NULL);
                INSERT INTO SchemaMigrations VALUES (1, 'V1_InitialSchemaAndSeeds', '2026-01-01T00:00:00Z');
                CREATE TABLE Categories (Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL UNIQUE, Extensions TEXT NOT NULL, SaveFolder TEXT NOT NULL, IsDefault INTEGER NOT NULL DEFAULT 0, SortOrder INTEGER NOT NULL DEFAULT 0);
                CREATE TABLE Queues (Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL UNIQUE, MaxConcurrentDownloads INTEGER NOT NULL DEFAULT 4, IsMainQueue INTEGER NOT NULL DEFAULT 0, StartTimeUtc TEXT NULL, StopTimeUtc TEXT NULL, DaysOfWeekMask INTEGER NOT NULL DEFAULT 127, PostCompletionAction TEXT NOT NULL DEFAULT 'None', IsEnabled INTEGER NOT NULL DEFAULT 1);
                CREATE TABLE Downloads (
                    Id TEXT PRIMARY KEY, Url TEXT NOT NULL, FinalUrl TEXT NULL, FileName TEXT NOT NULL,
                    SaveDirectory TEXT NOT NULL, TempFilePath TEXT NOT NULL, CategoryId INTEGER NULL, QueueId INTEGER NULL,
                    Status TEXT NOT NULL, TotalBytes INTEGER NULL, DownloadedBytes INTEGER NOT NULL DEFAULT 0,
                    MaxConnections INTEGER NOT NULL DEFAULT 8, SpeedLimitBytesPerSec INTEGER NULL,
                    ETag TEXT NULL, LastModified TEXT NULL, SupportsResume INTEGER NOT NULL DEFAULT 0,
                    Referer TEXT NULL, UserAgent TEXT NULL, CookiesJson TEXT NULL, CustomHeadersJson TEXT NULL,
                    ProxyJson TEXT NULL, ExpectedSha256 TEXT NULL, ComputedSha256 TEXT NULL, ErrorMessage TEXT NULL,
                    RetryCount INTEGER NOT NULL DEFAULT 0, CreatedAtUtc TEXT NOT NULL, StartedAtUtc TEXT NULL,
                    CompletedAtUtc TEXT NULL, LastAttemptAtUtc TEXT NULL, SortOrder INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE DownloadSegments (Id INTEGER PRIMARY KEY AUTOINCREMENT, DownloadId TEXT NOT NULL, SegmentIndex INTEGER NOT NULL, StartByte INTEGER NOT NULL, EndByte INTEGER NOT NULL, DownloadedBytes INTEGER NOT NULL DEFAULT 0, Status TEXT NOT NULL);
                CREATE TABLE AppSettings (Key TEXT PRIMARY KEY, Value TEXT NOT NULL);
                INSERT INTO Downloads (Id, Url, FileName, SaveDirectory, TempFilePath, Status, CreatedAtUtc)
                VALUES ('11111111-1111-1111-1111-111111111111', 'http://example.com/old.zip', 'old.zip', 'C:\\dl', 'C:\\dl\\old.zip.fdm', 'Completed', '2026-01-01T00:00:00Z');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        await using var db = new ForrestDatabase(_dbPath);
        await db.InitializeAsync();

        await using SqliteConnection upgraded = await db.OpenConnectionAsync();
        await using (SqliteCommand migCmd = upgraded.CreateCommand())
        {
            migCmd.CommandText = "SELECT COUNT(*) FROM SchemaMigrations WHERE Version IN (1, 2);";
            long count = Convert.ToInt64(await migCmd.ExecuteScalarAsync());
            Assert.Equal(2L, count);
        }

        var downloadRepo = new SqliteDownloadRepository(db);
        DownloadItem? old = await downloadRepo.GetByIdAsync(Guid.Parse("11111111-1111-1111-1111-111111111111"));
        Assert.NotNull(old);
        Assert.Equal("old.zip", old.FileName);
        Assert.Equal(AntivirusScanStatus.None, old.AntivirusScanStatus);
        Assert.Null(old.Description);

        var settingsRepo = new SqliteSettingsRepository(db);
        Assert.Equal("false", await settingsRepo.GetAsync(SettingKeys.AntivirusEnabled));
    }

    [Fact]
    public async Task SiteLogins_EncryptPasswordAtRest_AndAutoAuthenticateDownloadManager()
    {
        byte[] payload = new byte[512 * 1024];
        new Random(999).NextBytes(payload);
        string expectedSha = Convert.ToHexStringLower(SHA256.HashData(payload));

        string url = _server.MapRoute("/private/secret.bin", new TestHttpRoute
        {
            Payload = payload,
            SupportsRanges = true,
            RequiredBasicAuth = "alice:s3cr3t-pass!"
        });

        await using var db = new ForrestDatabase(_dbPath);
        await db.InitializeAsync();

        ISecretProtector protector = SecretProtectorFactory.CreateDefault();
        var siteLogins = new SqliteSiteLoginRepository(db);

        // Save encrypted credential matching 127.0.0.1/private
        string cipher = protector.Protect("s3cr3t-pass!");
        Assert.DoesNotContain("s3cr3t-pass!", cipher, StringComparison.Ordinal);

        await siteLogins.AddAsync(new SiteLogin
        {
            HostPattern = "127.0.0.1/private",
            Username = "alice",
            EncryptedPassword = cipher,
            AuthType = SiteAuthType.Basic
        });

        await using var manager = new DownloadManager(db, ownsDatabase: false, secretProtector: protector);
        await manager.InitializeAsync();

        DownloadItem item = await manager.EnqueueDownloadAsync(url, new DownloadRequestOptions
        {
            MaxConnections = 4,
            SaveDirectory = _downloadDir,
            Description = "Protected archive"
        });

        DownloadItem completed = await manager.WaitForCompletionAsync(item.Id);
        Assert.Equal(DownloadStatus.Completed, completed.Status);
        Assert.Equal("Protected archive", completed.Description);
        Assert.Equal(expectedSha, completed.ComputedSha256);

        // Also test cross-platform AES protector round-trip explicitly
        var aes = new AesSecretProtector();
        string aesCipher = aes.Protect("forrest-aes-secret");
        Assert.StartsWith("aes:", aesCipher, StringComparison.Ordinal);
        Assert.Equal("forrest-aes-secret", aes.Unprotect(aesCipher));
    }
}
