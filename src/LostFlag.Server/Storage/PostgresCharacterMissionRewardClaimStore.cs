using System.Text.Json;
using LostFlag.Server.Application;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed class PostgresCharacterMissionRewardClaimStore(
    IConfiguration configuration,
    PostgresPlayerAssetStore assets) : ICharacterMissionRewardClaimStore
{
    private const string Route = "character_mission/reward_gain";

    private readonly string connectionString = configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");

    public async Task<IReadOnlyDictionary<int, IReadOnlySet<int>>> ListClaimedMissionIdsByUnitAsync(
        long userId,
        IReadOnlyCollection<int> unitIds,
        CancellationToken ct)
    {
        if (userId <= 0) throw new ArgumentOutOfRangeException(nameof(userId));
        ArgumentNullException.ThrowIfNull(unitIds);
        if (unitIds.Any(unitId => unitId <= 0))
            throw new ArgumentOutOfRangeException(nameof(unitIds));
        ct.ThrowIfCancellationRequested();

        var units = unitIds.Distinct().ToArray();
        var claimed = units.ToDictionary(unitId => unitId, _ => new HashSet<int>());
        if (units.Length > 0)
        {
            const string sql =
                "SELECT unit_id, mission_id FROM player_character_mission_claims " +
                "WHERE user_id = @user_id AND unit_id = ANY(@units) ORDER BY unit_id, mission_id;";
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(ct);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("units", units);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                claimed[reader.GetInt32(0)].Add(reader.GetInt32(1));
        }
        return claimed.ToDictionary(entry => entry.Key, entry => (IReadOnlySet<int>)entry.Value);
    }

    public async Task<IReadOnlySet<int>> ListClaimedMissionIdsAsync(
        long userId,
        int unitId,
        CancellationToken ct)
    {
        if (userId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userId));
        }

        if (unitId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(unitId));
        }

        const string sql =
            "SELECT mission_id FROM player_character_mission_claims " +
            "WHERE user_id = @user_id AND unit_id = @unit_id ORDER BY mission_id;";

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("unit_id", unitId);

        await using var reader = await command.ExecuteReaderAsync(ct);
        var missionIds = new HashSet<int>();
        while (await reader.ReadAsync(ct))
        {
            missionIds.Add(reader.GetInt32(0));
        }

        return missionIds;
    }

    public async Task<CharacterMissionClaimResult> ClaimAsync(
        CharacterMissionClaimCommand command,
        Func<IReadOnlyList<CharacterMissionClaimCandidate>, PlayerAssetBalances, string> responseFactory,
        CancellationToken ct)
    {
        Validate(command);
        ArgumentNullException.ThrowIfNull(responseFactory);

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        try
        {
            await using (var timeout = new NpgsqlCommand(
                             "SET LOCAL lock_timeout = '5s';",
                             connection,
                             transaction))
            {
                await timeout.ExecuteNonQueryAsync(ct);
            }

            await PostgresPlayerAssetLock.AcquireAsync(
                connection,
                transaction,
                command.UserId,
                ct);

            var operation = await PostgresPlayerOperationStore.ClaimAsync(
                connection,
                transaction,
                command.UserId,
                command.UnitId == 0 ? "mission/character_reward_gain" : Route,
                command.OperationId,
                command.RequestFingerprint,
                command.RequestedAtUtc,
                ct);

            switch (operation.Status)
            {
                case PostgresPlayerOperationClaimStatus.Replayed:
                    if (operation.ResponseJson is null)
                    {
                        throw new InvalidOperationException(
                            "A replayed character mission operation has no response snapshot.");
                    }

                    await transaction.CommitAsync(ct);
                    return new CharacterMissionClaimResult(
                        CharacterMissionClaimStatus.Replayed,
                        operation.ResponseJson,
                        null);

                case PostgresPlayerOperationClaimStatus.Conflict:
                    await transaction.RollbackAsync(ct);
                    return new CharacterMissionClaimResult(
                        CharacterMissionClaimStatus.Conflict,
                        null,
                        null);

                case PostgresPlayerOperationClaimStatus.InProgress:
                    await transaction.RollbackAsync(ct);
                    return new CharacterMissionClaimResult(
                        CharacterMissionClaimStatus.OperationInProgress,
                        null,
                        null);

                case PostgresPlayerOperationClaimStatus.Failed:
                    await transaction.RollbackAsync(ct);
                    return new CharacterMissionClaimResult(
                        CharacterMissionClaimStatus.Failed,
                        null,
                        operation.ErrorCode);

                case PostgresPlayerOperationClaimStatus.Started:
                    break;

                default:
                    throw new InvalidOperationException(
                        "The character mission operation has an unsupported state.");
            }

            var claimed = new HashSet<(int UnitId, int MissionId)>();
            var unitIds = command.Candidates.Select(candidate => candidate.UnitId > 0 ? candidate.UnitId : command.UnitId).Distinct().ToArray();
            await using (var readClaims = new NpgsqlCommand(
                "SELECT unit_id, mission_id FROM player_character_mission_claims WHERE user_id=@user AND unit_id=ANY(@units);", connection, transaction))
            {
                readClaims.Parameters.AddWithValue("user", command.UserId);
                readClaims.Parameters.AddWithValue("units", unitIds);
                await using var reader = await readClaims.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) claimed.Add((reader.GetInt32(0), reader.GetInt32(1)));
            }
            var payable = command.Candidates
                .Where(candidate => candidate.IsAchieved &&
                    !claimed.Contains((candidate.UnitId > 0 ? candidate.UnitId : command.UnitId, candidate.MissionId)))
                .ToArray();

            if (payable.Length == 0)
            {
                var errorCode = command.Candidates.Any(candidate => candidate.IsAchieved)
                    ? MissionRewardClaimPolicy.AlreadyClaimedErrorCode
                    : MissionRewardClaimPolicy.MissionNotCompletedErrorCode;
                await transaction.RollbackAsync(ct);
                return new CharacterMissionClaimResult(
                    CharacterMissionClaimStatus.Failed,
                    null,
                    errorCode);
            }

            if (payable.Any(candidate => candidate.Grants.Count == 0 ||
                    candidate.Grants.Any(grant =>
                        grant.AnyNum <= 0 ||
                        !PlayerAssetPolicy.IsSupported(grant.AnyType, grant.AnyId))))
            {
                await transaction.RollbackAsync(ct);
                return new CharacterMissionClaimResult(
                    CharacterMissionClaimStatus.Failed,
                    null,
                    MissionRewardClaimPolicy.RewardUnavailableErrorCode);
            }

            var now = command.RequestedAtUtc.ToUniversalTime();
            foreach (var candidate in payable)
            {
                var claimId = Guid.NewGuid();
                await InsertClaimAsync(
                    connection,
                    transaction,
                    command,
                    candidate,
                    claimId,
                    now,
                    ct);

                var entries = candidate.Grants
                    .Select((grant, index) => new PlayerAssetLedgerEntry(
                        null,
                        command.UserId,
                        $"character-mission:{claimId:D}:{index}:{grant.AnyType}:{grant.AnyId}",
                        "character_mission",
                        candidate.MissionId,
                        grant.AnyType,
                        grant.AnyId,
                        grant.AnyNum,
                        now))
                    .ToArray();

                await assets.InsertLedgerEntriesInTransactionAsync(
                    connection,
                    transaction,
                    entries,
                    ignoreDuplicates: false,
                    ct);

                var ruinGrants = candidate.Grants
                    .Where(grant => grant.AnyType is 2601 or 2602 or 10101 or 10201)
                    .Select(grant => new PlayerAssetMutation(
                        grant.AnyType,
                        grant.AnyId,
                        grant.AnyNum))
                    .ToArray();
                if (ruinGrants.Length > 0)
                {
                    await PostgresRuinInventoryStore.RecordGrantsAsync(
                        connection,
                        transaction,
                        command.UserId,
                        ruinGrants,
                        now,
                        ct);
                }
            }

            var afterAssets = await assets.ReadInTransactionAsync(
                connection, transaction, command.UserId, false, ct);
            var responseJson = responseFactory(payable, afterAssets);
            if (string.IsNullOrWhiteSpace(responseJson))
            {
                throw new InvalidOperationException(
                    "The character mission response factory returned an empty snapshot.");
            }

            using (JsonDocument.Parse(responseJson))
            {
            }

            await PostgresPlayerOperationStore.CompleteAsync(
                connection,
                transaction,
                command.UserId,
                command.UnitId == 0 ? "mission/character_reward_gain" : Route,
                command.OperationId,
                command.RequestFingerprint,
                responseJson,
                now,
                ct);

            await transaction.CommitAsync(ct);
            return new CharacterMissionClaimResult(
                CharacterMissionClaimStatus.Completed,
                responseJson,
                null);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private static async Task<HashSet<int>> ReadClaimedMissionIdsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int unitId,
        CancellationToken ct)
    {
        const string sql =
            "SELECT mission_id FROM player_character_mission_claims " +
            "WHERE user_id = @user_id AND unit_id = @unit_id;";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("unit_id", unitId);

        await using var reader = await command.ExecuteReaderAsync(ct);
        var missionIds = new HashSet<int>();
        while (await reader.ReadAsync(ct))
        {
            missionIds.Add(reader.GetInt32(0));
        }

        return missionIds;
    }

    private static async Task InsertClaimAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CharacterMissionClaimCommand command,
        CharacterMissionClaimCandidate candidate,
        Guid claimId,
        DateTimeOffset claimedAt,
        CancellationToken ct)
    {
        const string sql =
            "INSERT INTO player_character_mission_claims " +
            "(claim_id, user_id, unit_id, mission_id, progress, rewards_json, catalog_revision, claimed_at) " +
            "VALUES (@claim_id, @user_id, @unit_id, @mission_id, @progress, @rewards_json::jsonb, @revision, @claimed_at);";

        await using var insert = new NpgsqlCommand(sql, connection, transaction);
        insert.Parameters.AddWithValue("claim_id", claimId);
        insert.Parameters.AddWithValue("user_id", command.UserId);
        insert.Parameters.AddWithValue("unit_id", candidate.UnitId > 0 ? candidate.UnitId : command.UnitId);
        insert.Parameters.AddWithValue("mission_id", candidate.MissionId);
        insert.Parameters.AddWithValue("progress", candidate.Progress);
        insert.Parameters.AddWithValue("rewards_json", JsonSerializer.Serialize(candidate.Grants));
        insert.Parameters.AddWithValue("revision", CharacterMissionCatalog.Revision);
        insert.Parameters.AddWithValue("claimed_at", claimedAt);
        await insert.ExecuteNonQueryAsync(ct);
    }

    private static void Validate(CharacterMissionClaimCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(command.Candidates);

        if (command.UserId <= 0 ||
            command.UnitId < 0 ||
            command.Candidates.Count == 0 ||
            command.Candidates.Any(candidate =>
                candidate is null ||
                candidate.MissionId <= 0 ||
                (candidate.UnitId <= 0 && command.UnitId <= 0) ||
                candidate.Progress < 0 ||
                candidate.Grants is null) ||
            command.Candidates.Select(candidate => (candidate.UnitId > 0 ? candidate.UnitId : command.UnitId, candidate.MissionId)).Distinct().Count() !=
                command.Candidates.Count ||
            string.IsNullOrWhiteSpace(command.OperationId) ||
            command.OperationId.Length > 128 ||
            string.IsNullOrWhiteSpace(command.RequestFingerprint) ||
            command.RequestFingerprint.Length > 128)
        {
            throw new ArgumentException(
                "The character mission claim command is invalid.",
                nameof(command));
        }
    }
}
