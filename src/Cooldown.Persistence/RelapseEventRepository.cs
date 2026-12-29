using Microsoft.Data.Sqlite;

namespace Cooldown.Persistence;

public sealed record RelapseEvent(DateTimeOffset OccurredAtUtc, string LockType, int RemainingSeconds, string Reason);

public interface IRelapseEventRepository
{
    Task AddAsync(RelapseEvent relapse, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RelapseEvent>> GetAllAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Records every emergency unlock. The data never leaves the computer.
/// </summary>
public sealed class SqliteRelapseEventRepository : IRelapseEventRepository
{
    private readonly string _connectionString;

    public SqliteRelapseEventRepository(string databasePath)
    {
        _connectionString = $"Data Source={databasePath}";
    }

    public async Task AddAsync(RelapseEvent relapse, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = @"INSERT INTO RelapseEvents (OccurredAtUtc, LockType, RemainingSeconds, Reason)
                                VALUES ($occurredAt, $lockType, $remaining, $reason);";
        command.Parameters.AddWithValue("$occurredAt", relapse.OccurredAtUtc.ToString("o"));
        command.Parameters.AddWithValue("$lockType", relapse.LockType);
        command.Parameters.AddWithValue("$remaining", relapse.RemainingSeconds);
        command.Parameters.AddWithValue("$reason", relapse.Reason);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RelapseEvent>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT OccurredAtUtc, LockType, RemainingSeconds, Reason FROM RelapseEvents ORDER BY Id;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var events = new List<RelapseEvent>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            events.Add(new RelapseEvent(DateTimeOffset.Parse(reader.GetString(0)), reader.GetString(1), reader.GetInt32(2), reader.GetString(3)));
        }

        return events;
    }
}
