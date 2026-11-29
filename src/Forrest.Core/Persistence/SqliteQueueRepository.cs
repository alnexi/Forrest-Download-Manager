using Forrest.Core.Models;
using Microsoft.Data.Sqlite;

namespace Forrest.Core.Persistence;

public sealed class SqliteQueueRepository : IQueueRepository
{
    private readonly ForrestDatabase _database;

    public SqliteQueueRepository(ForrestDatabase database)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
    }

    public async Task<IReadOnlyList<DownloadQueue>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Queues ORDER BY IsMainQueue DESC, Id ASC;";

        var queues = new List<DownloadQueue>();
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            queues.Add(ReadQueue(reader));
        }

        return queues;
    }

    public async Task<DownloadQueue?> GetByIdAsync(long id, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Queues WHERE Id = @id LIMIT 1;";
        cmd.Parameters.AddWithValue("@id", id);

        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadQueue(reader) : null;
    }

    public async Task<DownloadQueue?> GetMainQueueAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Queues WHERE IsMainQueue = 1 LIMIT 1;";

        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadQueue(reader) : null;
    }

    public async Task<DownloadQueue> AddAsync(DownloadQueue queue, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(queue);

        long id = await _database.ExecuteWriteAsync(async (conn, tx, ct) =>
        {
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO Queues (
                    Name, MaxConcurrentDownloads, IsMainQueue, StartTimeUtc, StopTimeUtc,
                    DaysOfWeekMask, PostCompletionAction, IsEnabled
                ) VALUES (
                    @name, @maxConc, @isMain, @startUtc, @stopUtc, @daysMask, @postAction, @enabled
                );
                SELECT last_insert_rowid();
                """;
            BindQueueParameters(cmd, queue);
            object? scalar = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return Convert.ToInt64(scalar);
        }, cancellationToken).ConfigureAwait(false);

        queue.Id = id;
        return queue;
    }

    public async Task UpdateAsync(DownloadQueue queue, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(queue);

        await _database.ExecuteWriteAsync(async (conn, tx, ct) =>
        {
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE Queues SET
                    Name = @name,
                    MaxConcurrentDownloads = @maxConc,
                    IsMainQueue = @isMain,
                    StartTimeUtc = @startUtc,
                    StopTimeUtc = @stopUtc,
                    DaysOfWeekMask = @daysMask,
                    PostCompletionAction = @postAction,
                    IsEnabled = @enabled
                WHERE Id = @id;
                """;
            cmd.Parameters.AddWithValue("@id", queue.Id);
            BindQueueParameters(cmd, queue);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(long id, CancellationToken cancellationToken = default)
    {
        await _database.ExecuteWriteAsync(async (conn, tx, ct) =>
        {
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM Queues WHERE Id = @id;";
            cmd.Parameters.AddWithValue("@id", id);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static void BindQueueParameters(SqliteCommand cmd, DownloadQueue queue)
    {
        cmd.Parameters.AddWithValue("@name", queue.Name);
        cmd.Parameters.AddWithValue("@maxConc", queue.MaxConcurrentDownloads);
        cmd.Parameters.AddWithValue("@isMain", queue.IsMainQueue ? 1 : 0);
        cmd.Parameters.AddWithValue("@startUtc", (object?)queue.StartTimeUtc ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@stopUtc", (object?)queue.StopTimeUtc ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@daysMask", queue.DaysOfWeekMask);
        cmd.Parameters.AddWithValue("@postAction", queue.PostCompletionAction.ToString());
        cmd.Parameters.AddWithValue("@enabled", queue.IsEnabled ? 1 : 0);
    }

    private static DownloadQueue ReadQueue(SqliteDataReader r)
    {
        int startOrd = r.GetOrdinal("StartTimeUtc");
        int stopOrd = r.GetOrdinal("StopTimeUtc");

        return new DownloadQueue
        {
            Id = r.GetInt64(r.GetOrdinal("Id")),
            Name = r.GetString(r.GetOrdinal("Name")),
            MaxConcurrentDownloads = r.GetInt32(r.GetOrdinal("MaxConcurrentDownloads")),
            IsMainQueue = r.GetInt32(r.GetOrdinal("IsMainQueue")) != 0,
            StartTimeUtc = r.IsDBNull(startOrd) ? null : r.GetString(startOrd),
            StopTimeUtc = r.IsDBNull(stopOrd) ? null : r.GetString(stopOrd),
            DaysOfWeekMask = r.GetInt32(r.GetOrdinal("DaysOfWeekMask")),
            PostCompletionAction = Enum.Parse<PostCompletionAction>(r.GetString(r.GetOrdinal("PostCompletionAction")), ignoreCase: true),
            IsEnabled = r.GetInt32(r.GetOrdinal("IsEnabled")) != 0
        };
    }
}
