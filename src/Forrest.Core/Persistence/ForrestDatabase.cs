using System.Data;
using Forrest.Core.Models;
using Microsoft.Data.Sqlite;

namespace Forrest.Core.Persistence;

/// <summary>
/// Manages local SQLite WAL connections, pragma configuration, and versioned schema migrations.
/// </summary>
public sealed class ForrestDatabase : IAsyncDisposable, IDisposable
{
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private bool _initialized;
    private bool _disposed;

    public ForrestDatabase(string? databasePath = null)
    {
        DatabasePath = string.IsNullOrWhiteSpace(databasePath)
            ? GetDefaultDatabasePath()
            : Path.GetFullPath(databasePath);

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        };
        ConnectionString = builder.ToString();
    }

    public string DatabasePath { get; }

    internal string ConnectionString { get; }

    public static string GetDefaultDatabasePath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = AppContext.BaseDirectory;
        }

        return Path.Combine(localAppData, "ForrestDM", "forrest.db");
    }

    public static string GetDefaultDownloadsFolder()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            return Path.Combine(userProfile, "Downloads");
        }

        string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        return string.IsNullOrWhiteSpace(docs)
            ? Path.Combine(AppContext.BaseDirectory, "Downloads")
            : docs;
    }

    /// <summary>
    /// Ensures the database directory exists, enables WAL mode, and applies all pending schema migrations.
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_initialized)
        {
            return;
        }

        await _initGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            string? directory = Path.GetDirectoryName(DatabasePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await using SqliteConnection connection = await CreateConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
            await EnsureSchemaMigrationsTableAsync(connection, cancellationToken).ConfigureAwait(false);
            await ApplyPendingMigrationsAsync(connection, cancellationToken).ConfigureAwait(false);

            _initialized = true;
        }
        finally
        {
            _initGate.Release();
        }
    }

    /// <summary>
    /// Opens a configured connection with WAL, synchronous=NORMAL, foreign_keys=ON, and busy_timeout=5000.
    /// </summary>
    public async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_initialized)
        {
            await InitializeAsync(cancellationToken).ConfigureAwait(false);
        }

        return await CreateConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Executes a serialized write transaction using BEGIN IMMEDIATE to eliminate SQLITE_BUSY write contention.
    /// </summary>
    public async Task ExecuteWriteAsync(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, Task> action,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_initialized)
        {
            await InitializeAsync(cancellationToken).ConfigureAwait(false);
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await CreateConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = (SqliteTransaction)await connection
                .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
                .ConfigureAwait(false);

            try
            {
                await action(connection, transaction, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// Executes a serialized write transaction returning a typed result.
    /// </summary>
    public async Task<T> ExecuteWriteAsync<T>(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_initialized)
        {
            await InitializeAsync(cancellationToken).ConfigureAwait(false);
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await CreateConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = (SqliteTransaction)await connection
                .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
                .ConfigureAwait(false);

            try
            {
                T result = await action(connection, transaction, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return result;
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task<SqliteConnection> CreateConfiguredConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand pragmaCmd = connection.CreateCommand();
            pragmaCmd.CommandText = """
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=NORMAL;
                PRAGMA foreign_keys=ON;
                PRAGMA busy_timeout=5000;
                """;
            await pragmaCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task EnsureSchemaMigrationsTableAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS SchemaMigrations (
                Version INTEGER PRIMARY KEY,
                Name TEXT NOT NULL,
                AppliedAtUtc TEXT NOT NULL
            );
            """;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyPendingMigrationsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var applied = new HashSet<int>();
        await using (SqliteCommand selectCmd = connection.CreateCommand())
        {
            selectCmd.CommandText = "SELECT Version FROM SchemaMigrations;";
            await using SqliteDataReader reader = await selectCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                applied.Add(reader.GetInt32(0));
            }
        }

        if (!applied.Contains(1))
        {
            await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await ApplyMigrationV1Async(connection, tx, cancellationToken).ConfigureAwait(false);

                await using SqliteCommand recordCmd = connection.CreateCommand();
                recordCmd.Transaction = tx;
                recordCmd.CommandText = "INSERT INTO SchemaMigrations (Version, Name, AppliedAtUtc) VALUES (@v, @name, @at);";
                recordCmd.Parameters.AddWithValue("@v", 1);
                recordCmd.Parameters.AddWithValue("@name", "V1_InitialSchemaAndSeeds");
                recordCmd.Parameters.AddWithValue("@at", DateTimeOffset.UtcNow.ToString("O"));
                await recordCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }

        if (!applied.Contains(2))
        {
            await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await ApplyMigrationV2Async(connection, tx, cancellationToken).ConfigureAwait(false);

                await using SqliteCommand recordCmd = connection.CreateCommand();
                recordCmd.Transaction = tx;
                recordCmd.CommandText = "INSERT INTO SchemaMigrations (Version, Name, AppliedAtUtc) VALUES (@v, @name, @at);";
                recordCmd.Parameters.AddWithValue("@v", 2);
                recordCmd.Parameters.AddWithValue("@name", "V2_SiteLoginsAndDownloadSecurity");
                recordCmd.Parameters.AddWithValue("@at", DateTimeOffset.UtcNow.ToString("O"));
                await recordCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
    }

    private static async Task ApplyMigrationV2Async(
        SqliteConnection connection,
        SqliteTransaction tx,
        CancellationToken cancellationToken)
    {
        await using (SqliteCommand ddlCmd = connection.CreateCommand())
        {
            ddlCmd.Transaction = tx;
            ddlCmd.CommandText = """
                CREATE TABLE IF NOT EXISTS SiteLogins (
                    Id TEXT PRIMARY KEY,
                    HostPattern TEXT NOT NULL,
                    Username TEXT NOT NULL,
                    EncryptedPassword TEXT NOT NULL,
                    AuthType TEXT NOT NULL,
                    CreatedAtUtc TEXT NOT NULL,
                    UpdatedAtUtc TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS IX_SiteLogins_HostPattern
                    ON SiteLogins(HostPattern);
                """;
            await ddlCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (SqliteCommand infoCmd = connection.CreateCommand())
        {
            infoCmd.Transaction = tx;
            infoCmd.CommandText = "PRAGMA table_info(Downloads);";
            await using SqliteDataReader reader = await infoCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                existingColumns.Add(reader.GetString(1));
            }
        }

        if (!existingColumns.Contains("Description"))
        {
            await using SqliteCommand alterDesc = connection.CreateCommand();
            alterDesc.Transaction = tx;
            alterDesc.CommandText = "ALTER TABLE Downloads ADD COLUMN Description TEXT NULL;";
            await alterDesc.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!existingColumns.Contains("AntivirusScanStatus"))
        {
            await using SqliteCommand alterAv = connection.CreateCommand();
            alterAv.Transaction = tx;
            alterAv.CommandText = "ALTER TABLE Downloads ADD COLUMN AntivirusScanStatus TEXT NOT NULL DEFAULT 'None';";
            await alterAv.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        (string Key, string Value)[] v2Settings =
        [
            (SettingKeys.AntivirusEnabled, "false"),
            (SettingKeys.AntivirusExecutablePath, @"C:\Program Files\Windows Defender\MpCmdRun.exe"),
            (SettingKeys.AntivirusArgumentsTemplate, "-Scan -ScanType 3 -File \"{file}\"")
        ];

        foreach ((string key, string value) in v2Settings)
        {
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT OR IGNORE INTO AppSettings (Key, Value) VALUES (@key, @val);";
            cmd.Parameters.AddWithValue("@key", key);
            cmd.Parameters.AddWithValue("@val", value);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ApplyMigrationV1Async(
        SqliteConnection connection,
        SqliteTransaction tx,
        CancellationToken cancellationToken)
    {
        await using (SqliteCommand ddlCmd = connection.CreateCommand())
        {
            ddlCmd.Transaction = tx;
            ddlCmd.CommandText = """
                CREATE TABLE IF NOT EXISTS Categories (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Name TEXT NOT NULL UNIQUE,
                    Extensions TEXT NOT NULL,
                    SaveFolder TEXT NOT NULL,
                    IsDefault INTEGER NOT NULL DEFAULT 0,
                    SortOrder INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS Queues (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Name TEXT NOT NULL UNIQUE,
                    MaxConcurrentDownloads INTEGER NOT NULL DEFAULT 4,
                    IsMainQueue INTEGER NOT NULL DEFAULT 0,
                    StartTimeUtc TEXT NULL,
                    StopTimeUtc TEXT NULL,
                    DaysOfWeekMask INTEGER NOT NULL DEFAULT 127,
                    PostCompletionAction TEXT NOT NULL DEFAULT 'None',
                    IsEnabled INTEGER NOT NULL DEFAULT 1
                );

                CREATE TABLE IF NOT EXISTS Downloads (
                    Id TEXT PRIMARY KEY,
                    Url TEXT NOT NULL,
                    FinalUrl TEXT NULL,
                    FileName TEXT NOT NULL,
                    SaveDirectory TEXT NOT NULL,
                    TempFilePath TEXT NOT NULL,
                    CategoryId INTEGER NULL REFERENCES Categories(Id) ON DELETE SET NULL,
                    QueueId INTEGER NULL REFERENCES Queues(Id) ON DELETE SET NULL,
                    Status TEXT NOT NULL,
                    TotalBytes INTEGER NULL,
                    DownloadedBytes INTEGER NOT NULL DEFAULT 0,
                    MaxConnections INTEGER NOT NULL DEFAULT 8,
                    SpeedLimitBytesPerSec INTEGER NULL,
                    ETag TEXT NULL,
                    LastModified TEXT NULL,
                    SupportsResume INTEGER NOT NULL DEFAULT 0,
                    Referer TEXT NULL,
                    UserAgent TEXT NULL,
                    CookiesJson TEXT NULL,
                    CustomHeadersJson TEXT NULL,
                    ProxyJson TEXT NULL,
                    ExpectedSha256 TEXT NULL,
                    ComputedSha256 TEXT NULL,
                    ErrorMessage TEXT NULL,
                    RetryCount INTEGER NOT NULL DEFAULT 0,
                    CreatedAtUtc TEXT NOT NULL,
                    StartedAtUtc TEXT NULL,
                    CompletedAtUtc TEXT NULL,
                    LastAttemptAtUtc TEXT NULL,
                    SortOrder INTEGER NOT NULL DEFAULT 0
                );

                CREATE INDEX IF NOT EXISTS IX_Downloads_Status_SortOrder
                    ON Downloads(Status, SortOrder);

                CREATE TABLE IF NOT EXISTS DownloadSegments (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    DownloadId TEXT NOT NULL REFERENCES Downloads(Id) ON DELETE CASCADE,
                    SegmentIndex INTEGER NOT NULL,
                    StartByte INTEGER NOT NULL,
                    EndByte INTEGER NOT NULL,
                    DownloadedBytes INTEGER NOT NULL DEFAULT 0,
                    Status TEXT NOT NULL,
                    UNIQUE(DownloadId, SegmentIndex)
                );

                CREATE INDEX IF NOT EXISTS IX_DownloadSegments_DownloadId
                    ON DownloadSegments(DownloadId, SegmentIndex);

                CREATE TABLE IF NOT EXISTS AppSettings (
                    Key TEXT PRIMARY KEY,
                    Value TEXT NOT NULL
                );
                """;
            await ddlCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        string downloadRoot = GetDefaultDownloadsFolder();

        (string Name, string Extensions, string SaveFolder, int IsDefault, int SortOrder)[] defaultCategories =
        [
            ("Compressed", "zip;rar;7z;gz;tar;bz2;xz;iso;z;arj;lzh", Path.Combine(downloadRoot, "Compressed"), 0, 1),
            ("Documents", "doc;docx;pdf;ppt;pptx;xls;xlsx;txt;rtf;epub;csv;md", Path.Combine(downloadRoot, "Documents"), 0, 2),
            ("Music", "mp3;wav;flac;aac;ogg;m4a;wma;opus", Path.Combine(downloadRoot, "Music"), 0, 3),
            ("Programs", "exe;msi;msix;apk;dmg;deb;appimage;bat;ps1", Path.Combine(downloadRoot, "Programs"), 0, 4),
            ("Video", "mp4;mkv;avi;mov;wmv;webm;flv;m4v;mpeg;mpg;ts;m3u8", Path.Combine(downloadRoot, "Video"), 0, 5),
            ("General", "*", downloadRoot, 1, 6)
        ];

        foreach ((string name, string extensions, string saveFolder, int isDefault, int sortOrder) in defaultCategories)
        {
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR IGNORE INTO Categories (Name, Extensions, SaveFolder, IsDefault, SortOrder)
                VALUES (@name, @ext, @folder, @def, @sort);
                """;
            cmd.Parameters.AddWithValue("@name", name);
            cmd.Parameters.AddWithValue("@ext", extensions);
            cmd.Parameters.AddWithValue("@folder", saveFolder);
            cmd.Parameters.AddWithValue("@def", isDefault);
            cmd.Parameters.AddWithValue("@sort", sortOrder);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        (string Name, int MaxConcurrent, int IsMain)[] defaultQueues =
        [
            ("Main Download Queue", 4, 1),
            ("Synchronization Queue", 4, 0)
        ];

        foreach ((string name, int maxConcurrent, int isMain) in defaultQueues)
        {
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR IGNORE INTO Queues (Name, MaxConcurrentDownloads, IsMainQueue, DaysOfWeekMask, PostCompletionAction, IsEnabled)
                VALUES (@name, @maxConc, @isMain, 127, 'None', 1);
                """;
            cmd.Parameters.AddWithValue("@name", name);
            cmd.Parameters.AddWithValue("@maxConc", maxConcurrent);
            cmd.Parameters.AddWithValue("@isMain", isMain);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        (string Key, string Value)[] defaultSettings =
        [
            (SettingKeys.DefaultMaxConnections, "8"),
            (SettingKeys.MaxConcurrentDownloads, "4"),
            (SettingKeys.GlobalSpeedLimitBytesPerSec, "0"),
            (SettingKeys.DefaultRetryAttempts, "10"),
            (SettingKeys.RetryBaseDelaySeconds, "2"),
            (SettingKeys.DefaultDownloadRoot, downloadRoot),
            (SettingKeys.AutoVerifySha256, "true")
        ];

        foreach ((string key, string value) in defaultSettings)
        {
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT OR IGNORE INTO AppSettings (Key, Value) VALUES (@key, @val);";
            cmd.Parameters.AddWithValue("@key", key);
            cmd.Parameters.AddWithValue("@val", value);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        using var conn = new SqliteConnection(ConnectionString);
        SqliteConnection.ClearPool(conn);
        _initGate.Dispose();
        _writeGate.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
