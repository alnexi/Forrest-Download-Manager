using System.Globalization;
using Forrest.Core.Models;
using Microsoft.Data.Sqlite;

namespace Forrest.Core.Persistence;

public sealed class SqliteDownloadRepository : IDownloadRepository
{
    private readonly ForrestDatabase _database;

    public SqliteDownloadRepository(ForrestDatabase database)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
    }

    public async Task<DownloadItem?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Downloads WHERE Id = @id LIMIT 1;";
        cmd.Parameters.AddWithValue("@id", id.ToString());

        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadDownload(reader) : null;
    }

    public async Task<IReadOnlyList<DownloadItem>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Downloads ORDER BY SortOrder ASC, CreatedAtUtc ASC;";

        var results = new List<DownloadItem>();
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadDownload(reader));
        }

        return results;
    }

    public async Task<IReadOnlyList<DownloadItem>> GetByStatusAsync(DownloadStatus status, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Downloads WHERE Status = @status ORDER BY SortOrder ASC, CreatedAtUtc ASC;";
        cmd.Parameters.AddWithValue("@status", status.ToString());

        var results = new List<DownloadItem>();
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadDownload(reader));
        }

        return results;
    }

    public async Task AddAsync(
        DownloadItem download,
        IReadOnlyList<DownloadSegment>? segments = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(download);

        await _database.ExecuteWriteAsync(async (conn, tx, ct) =>
        {
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO Downloads (
                    Id, Url, FinalUrl, FileName, SaveDirectory, TempFilePath, CategoryId, QueueId,
                    Status, TotalBytes, DownloadedBytes, MaxConnections, SpeedLimitBytesPerSec,
                    ETag, LastModified, SupportsResume, Referer, UserAgent, CookiesJson,
                    CustomHeadersJson, ProxyJson, ExpectedSha256, ComputedSha256, Description,
                    AntivirusScanStatus, ErrorMessage, RetryCount, CreatedAtUtc, StartedAtUtc,
                    CompletedAtUtc, LastAttemptAtUtc, SortOrder
                ) VALUES (
                    @id, @url, @finalUrl, @fileName, @saveDir, @tempPath, @catId, @queueId,
                    @status, @totalBytes, @downloadedBytes, @maxConn, @speedLimit,
                    @etag, @lastMod, @supportsResume, @referer, @userAgent, @cookiesJson,
                    @headersJson, @proxyJson, @expectedSha, @computedSha, @description,
                    @avStatus, @errorMsg, @retryCount, @createdAt, @startedAt,
                    @completedAt, @lastAttemptAt, @sortOrder
                );
                """;
            BindDownloadParameters(cmd, download);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            if (segments is { Count: > 0 })
            {
                await InsertSegmentsInternalAsync(conn, tx, download.Id, segments, ct).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateAsync(DownloadItem download, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(download);

        await _database.ExecuteWriteAsync(async (conn, tx, ct) =>
        {
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE Downloads SET
                    Url = @url,
                    FinalUrl = @finalUrl,
                    FileName = @fileName,
                    SaveDirectory = @saveDir,
                    TempFilePath = @tempPath,
                    CategoryId = @catId,
                    QueueId = @queueId,
                    Status = @status,
                    TotalBytes = @totalBytes,
                    DownloadedBytes = @downloadedBytes,
                    MaxConnections = @maxConn,
                    SpeedLimitBytesPerSec = @speedLimit,
                    ETag = @etag,
                    LastModified = @lastMod,
                    SupportsResume = @supportsResume,
                    Referer = @referer,
                    UserAgent = @userAgent,
                    CookiesJson = @cookiesJson,
                    CustomHeadersJson = @headersJson,
                    ProxyJson = @proxyJson,
                    ExpectedSha256 = @expectedSha,
                    ComputedSha256 = @computedSha,
                    Description = @description,
                    AntivirusScanStatus = @avStatus,
                    ErrorMessage = @errorMsg,
                    RetryCount = @retryCount,
                    CreatedAtUtc = @createdAt,
                    StartedAtUtc = @startedAt,
                    CompletedAtUtc = @completedAt,
                    LastAttemptAtUtc = @lastAttemptAt,
                    SortOrder = @sortOrder
                WHERE Id = @id;
                """;
            BindDownloadParameters(cmd, download);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _database.ExecuteWriteAsync(async (conn, tx, ct) =>
        {
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM Downloads WHERE Id = @id;";
            cmd.Parameters.AddWithValue("@id", id.ToString());
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DownloadSegment>> GetSegmentsAsync(Guid downloadId, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM DownloadSegments WHERE DownloadId = @id ORDER BY SegmentIndex ASC;";
        cmd.Parameters.AddWithValue("@id", downloadId.ToString());

        var segments = new List<DownloadSegment>();
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            segments.Add(new DownloadSegment
            {
                Id = reader.GetInt64(reader.GetOrdinal("Id")),
                DownloadId = Guid.Parse(reader.GetString(reader.GetOrdinal("DownloadId"))),
                SegmentIndex = reader.GetInt32(reader.GetOrdinal("SegmentIndex")),
                StartByte = reader.GetInt64(reader.GetOrdinal("StartByte")),
                EndByte = reader.GetInt64(reader.GetOrdinal("EndByte")),
                DownloadedBytes = reader.GetInt64(reader.GetOrdinal("DownloadedBytes")),
                Status = Enum.Parse<SegmentStatus>(reader.GetString(reader.GetOrdinal("Status")), ignoreCase: true)
            });
        }

        return segments;
    }

    public async Task ReplaceSegmentsAsync(
        Guid downloadId,
        IReadOnlyList<DownloadSegment> segments,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(segments);

        await _database.ExecuteWriteAsync(async (conn, tx, ct) =>
        {
            await using (SqliteCommand delCmd = conn.CreateCommand())
            {
                delCmd.Transaction = tx;
                delCmd.CommandText = "DELETE FROM DownloadSegments WHERE DownloadId = @id;";
                delCmd.Parameters.AddWithValue("@id", downloadId.ToString());
                await delCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (segments.Count > 0)
            {
                await InsertSegmentsInternalAsync(conn, tx, downloadId, segments, ct).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpsertSegmentCheckpointAsync(
        Guid downloadId,
        long downloadedBytes,
        IReadOnlyList<DownloadSegment> segments,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(segments);

        await _database.ExecuteWriteAsync(async (conn, tx, ct) =>
        {
            await using (SqliteCommand dlCmd = conn.CreateCommand())
            {
                dlCmd.Transaction = tx;
                dlCmd.CommandText = "UPDATE Downloads SET DownloadedBytes = @downloaded WHERE Id = @id;";
                dlCmd.Parameters.AddWithValue("@downloaded", downloadedBytes);
                dlCmd.Parameters.AddWithValue("@id", downloadId.ToString());
                await dlCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (segments.Count == 0)
            {
                return;
            }

            await using SqliteCommand segCmd = conn.CreateCommand();
            segCmd.Transaction = tx;
            segCmd.CommandText = """
                INSERT INTO DownloadSegments (DownloadId, SegmentIndex, StartByte, EndByte, DownloadedBytes, Status)
                VALUES (@dlId, @segIdx, @startByte, @endByte, @downloaded, @status)
                ON CONFLICT(DownloadId, SegmentIndex) DO UPDATE SET
                    StartByte = excluded.StartByte,
                    EndByte = excluded.EndByte,
                    DownloadedBytes = excluded.DownloadedBytes,
                    Status = excluded.Status;
                """;

            SqliteParameter pDlId = segCmd.Parameters.Add("@dlId", SqliteType.Text);
            SqliteParameter pSegIdx = segCmd.Parameters.Add("@segIdx", SqliteType.Integer);
            SqliteParameter pStart = segCmd.Parameters.Add("@startByte", SqliteType.Integer);
            SqliteParameter pEnd = segCmd.Parameters.Add("@endByte", SqliteType.Integer);
            SqliteParameter pDown = segCmd.Parameters.Add("@downloaded", SqliteType.Integer);
            SqliteParameter pStatus = segCmd.Parameters.Add("@status", SqliteType.Text);

            string idText = downloadId.ToString();
            foreach (DownloadSegment seg in segments)
            {
                pDlId.Value = idText;
                pSegIdx.Value = seg.SegmentIndex;
                pStart.Value = seg.StartByte;
                pEnd.Value = seg.EndByte;
                pDown.Value = seg.DownloadedBytes;
                pStatus.Value = seg.Status.ToString();
                await segCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task InsertSegmentsInternalAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Guid downloadId,
        IReadOnlyList<DownloadSegment> segments,
        CancellationToken ct)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO DownloadSegments (DownloadId, SegmentIndex, StartByte, EndByte, DownloadedBytes, Status)
            VALUES (@dlId, @segIdx, @startByte, @endByte, @downloaded, @status);
            """;

        SqliteParameter pDlId = cmd.Parameters.Add("@dlId", SqliteType.Text);
        SqliteParameter pSegIdx = cmd.Parameters.Add("@segIdx", SqliteType.Integer);
        SqliteParameter pStart = cmd.Parameters.Add("@startByte", SqliteType.Integer);
        SqliteParameter pEnd = cmd.Parameters.Add("@endByte", SqliteType.Integer);
        SqliteParameter pDown = cmd.Parameters.Add("@downloaded", SqliteType.Integer);
        SqliteParameter pStatus = cmd.Parameters.Add("@status", SqliteType.Text);

        string idText = downloadId.ToString();
        foreach (DownloadSegment seg in segments)
        {
            pDlId.Value = idText;
            pSegIdx.Value = seg.SegmentIndex;
            pStart.Value = seg.StartByte;
            pEnd.Value = seg.EndByte;
            pDown.Value = seg.DownloadedBytes;
            pStatus.Value = seg.Status.ToString();
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static void BindDownloadParameters(SqliteCommand cmd, DownloadItem download)
    {
        cmd.Parameters.AddWithValue("@id", download.Id.ToString());
        cmd.Parameters.AddWithValue("@url", download.Url);
        cmd.Parameters.AddWithValue("@finalUrl", (object?)download.FinalUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@fileName", download.FileName);
        cmd.Parameters.AddWithValue("@saveDir", download.SaveDirectory);
        cmd.Parameters.AddWithValue("@tempPath", download.TempFilePath);
        cmd.Parameters.AddWithValue("@catId", (object?)download.CategoryId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@queueId", (object?)download.QueueId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@status", download.Status.ToString());
        cmd.Parameters.AddWithValue("@totalBytes", (object?)download.TotalBytes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@downloadedBytes", download.DownloadedBytes);
        cmd.Parameters.AddWithValue("@maxConn", download.MaxConnections);
        cmd.Parameters.AddWithValue("@speedLimit", (object?)download.SpeedLimitBytesPerSec ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@etag", (object?)download.ETag ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@lastMod", (object?)download.LastModified ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@supportsResume", download.SupportsResume ? 1 : 0);
        cmd.Parameters.AddWithValue("@referer", (object?)download.Referer ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@userAgent", (object?)download.UserAgent ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@cookiesJson", (object?)download.CookiesJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@headersJson", (object?)download.CustomHeadersJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@proxyJson", (object?)download.ProxyJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@expectedSha", (object?)download.ExpectedSha256 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@computedSha", (object?)download.ComputedSha256 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@description", (object?)download.Description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@avStatus", download.AntivirusScanStatus.ToString());
        cmd.Parameters.AddWithValue("@errorMsg", (object?)download.ErrorMessage ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@retryCount", download.RetryCount);
        cmd.Parameters.AddWithValue("@createdAt", download.CreatedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("@startedAt", (object?)download.StartedAtUtc?.ToString("O") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@completedAt", (object?)download.CompletedAtUtc?.ToString("O") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@lastAttemptAt", (object?)download.LastAttemptAtUtc?.ToString("O") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@sortOrder", download.SortOrder);
    }

    private static DownloadItem ReadDownload(SqliteDataReader r)
    {
        static string? NullableString(SqliteDataReader reader, string col)
        {
            int ord = reader.GetOrdinal(col);
            return reader.IsDBNull(ord) ? null : reader.GetString(ord);
        }

        static long? NullableInt64(SqliteDataReader reader, string col)
        {
            int ord = reader.GetOrdinal(col);
            return reader.IsDBNull(ord) ? null : reader.GetInt64(ord);
        }

        static DateTimeOffset? NullableDateTimeOffset(SqliteDataReader reader, string col)
        {
            string? text = NullableString(reader, col);
            return text is null
                ? null
                : DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        }

        return new DownloadItem
        {
            Id = Guid.Parse(r.GetString(r.GetOrdinal("Id"))),
            Url = r.GetString(r.GetOrdinal("Url")),
            FinalUrl = NullableString(r, "FinalUrl"),
            FileName = r.GetString(r.GetOrdinal("FileName")),
            SaveDirectory = r.GetString(r.GetOrdinal("SaveDirectory")),
            TempFilePath = r.GetString(r.GetOrdinal("TempFilePath")),
            CategoryId = NullableInt64(r, "CategoryId"),
            QueueId = NullableInt64(r, "QueueId"),
            Status = Enum.Parse<DownloadStatus>(r.GetString(r.GetOrdinal("Status")), ignoreCase: true),
            TotalBytes = NullableInt64(r, "TotalBytes"),
            DownloadedBytes = r.GetInt64(r.GetOrdinal("DownloadedBytes")),
            MaxConnections = r.GetInt32(r.GetOrdinal("MaxConnections")),
            SpeedLimitBytesPerSec = NullableInt64(r, "SpeedLimitBytesPerSec"),
            ETag = NullableString(r, "ETag"),
            LastModified = NullableString(r, "LastModified"),
            SupportsResume = r.GetInt32(r.GetOrdinal("SupportsResume")) != 0,
            Referer = NullableString(r, "Referer"),
            UserAgent = NullableString(r, "UserAgent"),
            CookiesJson = NullableString(r, "CookiesJson"),
            CustomHeadersJson = NullableString(r, "CustomHeadersJson"),
            ProxyJson = NullableString(r, "ProxyJson"),
            ExpectedSha256 = NullableString(r, "ExpectedSha256"),
            ComputedSha256 = NullableString(r, "ComputedSha256"),
            Description = NullableString(r, "Description"),
            AntivirusScanStatus = Enum.TryParse<AntivirusScanStatus>(NullableString(r, "AntivirusScanStatus"), ignoreCase: true, out AntivirusScanStatus av)
                ? av
                : AntivirusScanStatus.None,
            ErrorMessage = NullableString(r, "ErrorMessage"),
            RetryCount = r.GetInt32(r.GetOrdinal("RetryCount")),
            CreatedAtUtc = DateTimeOffset.Parse(r.GetString(r.GetOrdinal("CreatedAtUtc")), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            StartedAtUtc = NullableDateTimeOffset(r, "StartedAtUtc"),
            CompletedAtUtc = NullableDateTimeOffset(r, "CompletedAtUtc"),
            LastAttemptAtUtc = NullableDateTimeOffset(r, "LastAttemptAtUtc"),
            SortOrder = r.GetInt32(r.GetOrdinal("SortOrder"))
        };
    }
}
