using Npgsql;

namespace LostFlag.Server.Storage;

public interface ICompatibilityClockAnchorStore
{
    string ProviderName { get; }

    Task InitializeAsync(CancellationToken cancellationToken);

    Task<DateTimeOffset> GetOrCreateAsync(
        DateTimeOffset fallbackUtc,
        CancellationToken cancellationToken);
}

internal sealed class InMemoryCompatibilityClockAnchorStore :
    ICompatibilityClockAnchorStore
{
    private readonly object gate = new();
    private DateTimeOffset? anchorUtc;

    public string ProviderName => "InMemory";

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<DateTimeOffset> GetOrCreateAsync(
        DateTimeOffset fallbackUtc,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            anchorUtc ??= fallbackUtc.ToUniversalTime();
            return Task.FromResult(anchorUtc.Value);
        }
    }
}

internal sealed class PostgresCompatibilityClockAnchorStore(
    IConfiguration configuration) : ICompatibilityClockAnchorStore
{
    private readonly string connectionString =
        configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");

    public string ProviderName => "Postgres";

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT anchor_utc FROM compatibility_clock_anchor WHERE anchor_id = 1 LIMIT 0;",
            connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<DateTimeOffset> GetOrCreateAsync(
        DateTimeOffset fallbackUtc,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var insert = new NpgsqlCommand(
                         """
                         INSERT INTO compatibility_clock_anchor (anchor_id, anchor_utc)
                         VALUES (1, @anchor_utc)
                         ON CONFLICT (anchor_id) DO NOTHING;
                         """,
                         connection,
                         transaction))
        {
            insert.Parameters.AddWithValue("anchor_utc", fallbackUtc.ToUniversalTime());
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        DateTimeOffset anchor;
        await using (var select = new NpgsqlCommand(
                         "SELECT anchor_utc FROM compatibility_clock_anchor WHERE anchor_id = 1;",
                         connection,
                         transaction))
        await using (var reader = await select.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException(
                    "The compatibility clock anchor row could not be read after initialization.");
            }

            anchor = reader.GetFieldValue<DateTimeOffset>(0).ToUniversalTime();
        }

        await transaction.CommitAsync(cancellationToken);
        return anchor;
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }
}
