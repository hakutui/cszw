using Npgsql;
using NpgsqlTypes;

namespace LostFlag.Server.Storage;

public sealed class PostgresNormalGachaRecoveryGateStore(IConfiguration configuration) :
    INormalGachaRecoveryGateStore
{
    private const string CandidateColumns =
        "candidate_id, pool_id, button_id, state, protocol_evidence_reference, " +
        "required_resource_paths, missing_resource_paths, blocking_reason, created_at";
    private readonly string connectionString =
        configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");

    public string ProviderName => "Postgres";

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        const string readinessSql =
            """
            SELECT candidate_id, pool_id, button_id, state,
                   protocol_evidence_reference, required_resource_paths,
                   missing_resource_paths, blocking_reason, created_at
            FROM normal_gacha_recovery_gate_candidates LIMIT 0;
            """;

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(readinessSql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<NormalGachaRecoveryGateCandidate> CreateAsync(
        NormalGachaRecoveryGateCandidate candidate,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var snapshot = candidate.Snapshot();
        const string sql =
            """
            INSERT INTO normal_gacha_recovery_gate_candidates
                (candidate_id, pool_id, button_id, state, protocol_evidence_reference,
                 required_resource_paths, missing_resource_paths, blocking_reason, created_at)
            VALUES
                (@candidate_id, @pool_id, @button_id, @state, @protocol_evidence_reference,
                 @required_resource_paths, @missing_resource_paths, @blocking_reason, @created_at);
            """;

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        AddCandidateParameters(command, snapshot);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return snapshot;
    }

    public async Task<NormalGachaRecoveryGateCandidate?> GetAsync(
        Guid candidateId,
        CancellationToken cancellationToken)
    {
        const string sql =
            $"SELECT {CandidateColumns} FROM normal_gacha_recovery_gate_candidates " +
            "WHERE candidate_id = @candidate_id;";
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("candidate_id", candidateId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadCandidate(reader) : null;
    }

    public async Task<IReadOnlyList<NormalGachaRecoveryGateCandidate>> ListAsync(
        CancellationToken cancellationToken)
    {
        const string sql =
            $"SELECT {CandidateColumns} FROM normal_gacha_recovery_gate_candidates " +
            "ORDER BY created_at DESC, candidate_id DESC;";
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var candidates = new List<NormalGachaRecoveryGateCandidate>();
        while (await reader.ReadAsync(cancellationToken))
        {
            candidates.Add(ReadCandidate(reader));
        }

        return candidates;
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static void AddCandidateParameters(
        NpgsqlCommand command,
        NormalGachaRecoveryGateCandidate candidate)
    {
        command.Parameters.AddWithValue("candidate_id", candidate.CandidateId);
        command.Parameters.AddWithValue("pool_id", candidate.PoolId);
        command.Parameters.AddWithValue("button_id", candidate.ButtonId);
        command.Parameters.AddWithValue("state", (int)candidate.State);
        command.Parameters.Add("protocol_evidence_reference", NpgsqlDbType.Text).Value =
            (object?)candidate.ProtocolEvidenceReference ?? DBNull.Value;
        command.Parameters.Add("required_resource_paths", NpgsqlDbType.Array | NpgsqlDbType.Text).Value =
            candidate.RequiredResourcePaths.ToArray();
        command.Parameters.Add("missing_resource_paths", NpgsqlDbType.Array | NpgsqlDbType.Text).Value =
            candidate.MissingResourcePaths.ToArray();
        command.Parameters.Add("blocking_reason", NpgsqlDbType.Text).Value =
            (object?)candidate.BlockingReason ?? DBNull.Value;
        command.Parameters.AddWithValue("created_at", candidate.CreatedAtUtc);
    }

    private static NormalGachaRecoveryGateCandidate ReadCandidate(NpgsqlDataReader reader) =>
        NormalGachaRecoveryGateCandidate.Rehydrate(
            reader.GetGuid(0),
            reader.GetInt32(1),
            reader.GetInt32(2),
            (NormalGachaRecoveryGateState)reader.GetInt32(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetFieldValue<string[]>(5),
            reader.GetFieldValue<string[]>(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.GetFieldValue<DateTimeOffset>(8));
}
