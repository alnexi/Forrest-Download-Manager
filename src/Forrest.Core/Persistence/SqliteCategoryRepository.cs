using Forrest.Core.Models;
using Microsoft.Data.Sqlite;

namespace Forrest.Core.Persistence;

public sealed class SqliteCategoryRepository : ICategoryRepository
{
    private readonly ForrestDatabase _database;

    public SqliteCategoryRepository(ForrestDatabase database)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
    }

    public async Task<IReadOnlyList<Category>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Categories ORDER BY SortOrder ASC, Id ASC;";

        var categories = new List<Category>();
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            categories.Add(ReadCategory(reader));
        }

        return categories;
    }

    public async Task<Category?> GetByIdAsync(long id, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Categories WHERE Id = @id LIMIT 1;";
        cmd.Parameters.AddWithValue("@id", id);

        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadCategory(reader) : null;
    }

    public async Task<Category?> GetByNameAsync(string name, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Categories WHERE Name = @name COLLATE NOCASE LIMIT 1;";
        cmd.Parameters.AddWithValue("@name", name);

        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadCategory(reader) : null;
    }

    public async Task<Category> AddAsync(Category category, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(category);

        long id = await _database.ExecuteWriteAsync(async (conn, tx, ct) =>
        {
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO Categories (Name, Extensions, SaveFolder, IsDefault, SortOrder)
                VALUES (@name, @ext, @folder, @def, @sort);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("@name", category.Name);
            cmd.Parameters.AddWithValue("@ext", category.Extensions);
            cmd.Parameters.AddWithValue("@folder", category.SaveFolder);
            cmd.Parameters.AddWithValue("@def", category.IsDefault ? 1 : 0);
            cmd.Parameters.AddWithValue("@sort", category.SortOrder);
            object? scalar = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return Convert.ToInt64(scalar);
        }, cancellationToken).ConfigureAwait(false);

        category.Id = id;
        return category;
    }

    public async Task UpdateAsync(Category category, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(category);

        await _database.ExecuteWriteAsync(async (conn, tx, ct) =>
        {
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE Categories SET
                    Name = @name,
                    Extensions = @ext,
                    SaveFolder = @folder,
                    IsDefault = @def,
                    SortOrder = @sort
                WHERE Id = @id;
                """;
            cmd.Parameters.AddWithValue("@id", category.Id);
            cmd.Parameters.AddWithValue("@name", category.Name);
            cmd.Parameters.AddWithValue("@ext", category.Extensions);
            cmd.Parameters.AddWithValue("@folder", category.SaveFolder);
            cmd.Parameters.AddWithValue("@def", category.IsDefault ? 1 : 0);
            cmd.Parameters.AddWithValue("@sort", category.SortOrder);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(long id, CancellationToken cancellationToken = default)
    {
        await _database.ExecuteWriteAsync(async (conn, tx, ct) =>
        {
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM Categories WHERE Id = @id;";
            cmd.Parameters.AddWithValue("@id", id);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static Category ReadCategory(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(r.GetOrdinal("Id")),
        Name = r.GetString(r.GetOrdinal("Name")),
        Extensions = r.GetString(r.GetOrdinal("Extensions")),
        SaveFolder = r.GetString(r.GetOrdinal("SaveFolder")),
        IsDefault = r.GetInt32(r.GetOrdinal("IsDefault")) != 0,
        SortOrder = r.GetInt32(r.GetOrdinal("SortOrder"))
    };
}
