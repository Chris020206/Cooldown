using Microsoft.Data.Sqlite;

namespace Cooldown.Persistence;

public sealed record Stats(int Locks, long LockedSeconds, int AppsClosed);

public interface IStatsRepository
{
    Task AddLockAsync(DateTimeOffset startedAt, DateTimeOffset endsAt, CancellationToken cancellationToken = default);

    /// <summary>
    /// Shortens the latest lock when it ends early. Does nothing after its planned end.
    /// </summary>
    Task EndLockAsync(DateTimeOffset endedAt, CancellationToken cancellationToken = default);

    Task AddClosedAppAsync(DateTimeOffset closedAt, CancellationToken cancellationToken = default);

    Task<Stats> GetAsync(DateTimeOffset from, DateTimeOffset now, CancellationToken cancellationToken = default);
}

/// <summary>
/// History for the user's own statistics. It holds no app names and never leaves the computer.
/// </summary>
public sealed class SqliteStatsRepository : IStatsRepository
{
    private readonly string _connectionString;

    public SqliteStatsRepository(string databasePath)
    {
        _connectionString = $"Data Source={databasePath}";
    }

    public Task AddLockAsync(DateTimeOffset startedAt, DateTimeOffset endsAt, CancellationToken cancellationToken = default) =>
        ExecuteAsync("INSERT INTO LockHistory (StartedAt, EndsAt) VALUES ($a, $b);", startedAt, endsAt, cancellationToken);

    public Task EndLockAsync(DateTimeOffset endedAt, CancellationToken cancellationToken = default) =>
        ExecuteAsync(
            @"UPDATE LockHistory SET EndsAt = MAX(StartedAt, $a)
              WHERE Id = (SELECT MAX(Id) FROM LockHistory) AND EndsAt > $a;",
            endedAt, null, cancellationToken);

    public Task AddClosedAppAsync(DateTimeOffset closedAt, CancellationToken cancellationToken = default) =>
        ExecuteAsync("INSERT INTO ClosedApps (ClosedAt) VALUES ($a);", closedAt, null, cancellationToken);

    public async Task<Stats> GetAsync(DateTimeOffset from, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        // A lock that crosses midnight counts as started on the first day, but its time is split.
        command.CommandText = @"SELECT
            (SELECT COUNT(*) FROM LockHistory WHERE StartedAt >= $from),
            (SELECT COALESCE(SUM(MAX(0, MIN(EndsAt, $now) - MAX(StartedAt, $from))), 0) FROM LockHistory),
            (SELECT COUNT(*) FROM ClosedApps WHERE ClosedAt >= $from);";
        command.Parameters.AddWithValue("$from", from.ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$now", now.ToUnixTimeSeconds());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return new Stats(reader.GetInt32(0), reader.GetInt64(1), reader.GetInt32(2));
    }

    private async Task ExecuteAsync(string sql, DateTimeOffset a, DateTimeOffset? b, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$a", a.ToUnixTimeSeconds());
        if (b is { } second)
        {
            command.Parameters.AddWithValue("$b", second.ToUnixTimeSeconds());
        }

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
