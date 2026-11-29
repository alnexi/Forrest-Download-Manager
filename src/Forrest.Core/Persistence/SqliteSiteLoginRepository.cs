using System.Globalization;
using Forrest.Core.Models;
using Microsoft.Data.Sqlite;

namespace Forrest.Core.Persistence;

public sealed class SqliteSiteLoginRepository : ISiteLoginRepository
{
    private readonly ForrestDatabase _database;

    public SqliteSiteLoginRepository(ForrestDatabase database)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
    }

    public async Task<IReadOnlyList<SiteLogin>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM SiteLogins ORDER BY HostPattern ASC;";

        var results = new List<SiteLogin>();
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadSiteLogin(reader));
        }

        return results;
    }

    public async Task<SiteLogin?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM SiteLogins WHERE Id = @id LIMIT 1;";
        cmd.Parameters.AddWithValue("@id", id.ToString());

        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadSiteLogin(reader) : null;
    }

    public async Task<SiteLogin?> FindMatchingAsync(string url, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return null;
        }

        IReadOnlyList<SiteLogin> all = await GetAllAsync(cancellationToken).ConfigureAwait(false);
        SiteLogin? best = null;
        int bestScore = -1;

        foreach (SiteLogin login in all)
        {
            int score = ScorePatternMatch(login.HostPattern, uri);
            if (score > bestScore)
            {
                bestScore = score;
                best = login;
            }
        }

        return best;
    }

    public async Task AddAsync(SiteLogin login, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(login);

        await _database.ExecuteWriteAsync(async (conn, tx, ct) =>
        {
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO SiteLogins (
                    Id, HostPattern, Username, EncryptedPassword, AuthType, CreatedAtUtc, UpdatedAtUtc
                ) VALUES (
                    @id, @pattern, @user, @pass, @authType, @createdAt, @updatedAt
                );
                """;
            BindParameters(cmd, login);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateAsync(SiteLogin login, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(login);

        login.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await _database.ExecuteWriteAsync(async (conn, tx, ct) =>
        {
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE SiteLogins SET
                    HostPattern = @pattern,
                    Username = @user,
                    EncryptedPassword = @pass,
                    AuthType = @authType,
                    CreatedAtUtc = @createdAt,
                    UpdatedAtUtc = @updatedAt
                WHERE Id = @id;
                """;
            BindParameters(cmd, login);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _database.ExecuteWriteAsync(async (conn, tx, ct) =>
        {
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM SiteLogins WHERE Id = @id;";
            cmd.Parameters.AddWithValue("@id", id.ToString());
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    internal static int ScorePatternMatch(string pattern, Uri uri)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return -1;
        }

        string trimmed = pattern.Trim();
        int schemeIdx = trimmed.IndexOf("://", StringComparison.Ordinal);
        if (schemeIdx >= 0)
        {
            string scheme = trimmed[..schemeIdx];
            if (!string.Equals(scheme, uri.Scheme, StringComparison.OrdinalIgnoreCase))
            {
                return -1;
            }

            trimmed = trimmed[(schemeIdx + 3)..];
        }

        int slashIdx = trimmed.IndexOf('/');
        string hostPortPattern = slashIdx >= 0 ? trimmed[..slashIdx] : trimmed;
        string? pathPrefix = slashIdx >= 0 ? trimmed[slashIdx..] : null;

        if (!string.IsNullOrEmpty(pathPrefix) &&
            !uri.AbsolutePath.StartsWith(pathPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return -1;
        }

        string patternHost = hostPortPattern;
        int? patternPort = null;
        int colonIdx = hostPortPattern.LastIndexOf(':');
        if (colonIdx > 0 && int.TryParse(hostPortPattern[(colonIdx + 1)..], out int parsedPort))
        {
            patternHost = hostPortPattern[..colonIdx];
            patternPort = parsedPort;
        }

        if (patternPort.HasValue && uri.Port != patternPort.Value)
        {
            return -1;
        }

        bool hostMatches;
        int specificityBonus = 0;

        if (patternHost.StartsWith("*.", StringComparison.Ordinal))
        {
            string suffix = patternHost[1..]; // ".example.com"
            hostMatches = uri.Host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
                          uri.Host.Length > suffix.Length;
            specificityBonus = 100;
        }
        else
        {
            hostMatches = string.Equals(uri.Host, patternHost, StringComparison.OrdinalIgnoreCase);
            specificityBonus = 500;
        }

        if (!hostMatches)
        {
            return -1;
        }

        return specificityBonus + (patternPort.HasValue ? 200 : 0) + (pathPrefix?.Length ?? 0) + patternHost.Length;
    }

    private static void BindParameters(SqliteCommand cmd, SiteLogin login)
    {
        cmd.Parameters.AddWithValue("@id", login.Id.ToString());
        cmd.Parameters.AddWithValue("@pattern", login.HostPattern);
        cmd.Parameters.AddWithValue("@user", login.Username);
        cmd.Parameters.AddWithValue("@pass", login.EncryptedPassword);
        cmd.Parameters.AddWithValue("@authType", login.AuthType.ToString());
        cmd.Parameters.AddWithValue("@createdAt", login.CreatedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("@updatedAt", login.UpdatedAtUtc.ToString("O"));
    }

    private static SiteLogin ReadSiteLogin(SqliteDataReader r) => new()
    {
        Id = Guid.Parse(r.GetString(r.GetOrdinal("Id"))),
        HostPattern = r.GetString(r.GetOrdinal("HostPattern")),
        Username = r.GetString(r.GetOrdinal("Username")),
        EncryptedPassword = r.GetString(r.GetOrdinal("EncryptedPassword")),
        AuthType = Enum.Parse<SiteAuthType>(r.GetString(r.GetOrdinal("AuthType")), ignoreCase: true),
        CreatedAtUtc = DateTimeOffset.Parse(r.GetString(r.GetOrdinal("CreatedAtUtc")), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        UpdatedAtUtc = DateTimeOffset.Parse(r.GetString(r.GetOrdinal("UpdatedAtUtc")), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
    };
}
