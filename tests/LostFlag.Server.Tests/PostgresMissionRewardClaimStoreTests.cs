using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresMissionRewardClaimStoreTests
{
    [Fact]
    public async Task ClaimPersistsAllMissionClaimsAndReplaysAfterStoreReconstruction()
    {
        await using var scope = await MissionScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync();
        await scope.SeedCompletedStageAsync(userId, missionMask: 7);
        await scope.SeedMissionEvidenceAsync(userId);
        var now = new DateTimeOffset(2026, 8, 30, 8, 0, 0, TimeSpan.Zero);
        var command = new MissionRewardClaimCommand(
            userId,
            [20013, 20011, 20012],
            "mission-claim-pg-001",
            "20011,20012,20013",
            now);

        var first = await scope.Store.ClaimAsync(
            command,
            (ids, _, _) => MissionFlowService.BuildRewardGainBody(ids).ToJsonString(),
            CancellationToken.None);

        Assert.True(
            first.Status == MissionRewardClaimStatus.Completed,
            $"Expected a completed claim, got {first.Status} ({first.ErrorCode}).");
        Assert.NotNull(first.ResponseJson);
        Assert.Null(first.ErrorCode);
        Assert.Equal(
            [20011, 20012, 20013],
            JsonMissionIds(first.ResponseJson!));
        Assert.Equal(3, (await scope.Store.ListClaimedMissionIdsAsync(
            userId,
            CancellationToken.None)).Count);

        var reconstructed = new PostgresMissionRewardClaimStore(scope.Configuration);
        await reconstructed.InitializeAsync(CancellationToken.None);
        var replay = await reconstructed.ClaimAsync(
            command,
            (ids, _, _) => MissionFlowService.BuildRewardGainBody(ids).ToJsonString(),
            CancellationToken.None);

        Assert.Equal(MissionRewardClaimStatus.Replayed, replay.Status);
        Assert.Equal(first.ResponseJson, replay.ResponseJson);
        Assert.Equal(
            3,
            await scope.ScalarAsync(
                "SELECT COUNT(*) FROM mission_reward_claims WHERE user_id = @user_id;",
                userId));
        Assert.Equal(
            1,
            await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = 'mission/reward_gain';",
                userId));
    }

    [Fact]
    public async Task ResponseFactoryFailureRollsBackClaimAndOperationForRetry()
    {
        await using var scope = await MissionScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync();
        await scope.SeedCompletedStageAsync(userId, missionMask: 1);
        await scope.SeedMissionEvidenceAsync(userId, 20011);
        var command = new MissionRewardClaimCommand(
            userId,
            [20011],
            "mission-claim-pg-rollback",
            "20011",
            DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<InvalidOperationException>(() => scope.Store.ClaimAsync(
            command,
            (_, _, _) => throw new InvalidOperationException("test response failure"),
            CancellationToken.None));

        Assert.Equal(
            0,
            await scope.ScalarAsync(
                "SELECT COUNT(*) FROM mission_reward_claims WHERE user_id = @user_id;",
                userId));
        Assert.Equal(
            0,
            await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id;",
                userId));

        var retry = await scope.Store.ClaimAsync(
            command,
            (ids, _, _) => MissionFlowService.BuildRewardGainBody(ids).ToJsonString(),
            CancellationToken.None);

        Assert.Equal(MissionRewardClaimStatus.Completed, retry.Status);
        Assert.Equal(
            1,
            await scope.ScalarAsync(
                "SELECT COUNT(*) FROM mission_reward_claims WHERE user_id = @user_id;",
                userId));
    }

    [Fact]
    public async Task MissingEvidenceFailsClosedAndReplaysTheFailureWithoutClaimRows()
    {
        await using var scope = await MissionScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync();
        await scope.SeedCompletedStageAsync(userId, missionMask: 7);
        await scope.SeedMissionEvidenceAsync(userId, 20011, 20012);
        var command = new MissionRewardClaimCommand(
            userId,
            [20011, 20012, 20013],
            "mission-claim-pg-missing-evidence",
            "20011,20012,20013",
            DateTimeOffset.UtcNow);

        var first = await scope.Store.ClaimAsync(
            command,
            (ids, _, _) => MissionFlowService.BuildRewardGainBody(ids).ToJsonString(),
            CancellationToken.None);
        var replay = await scope.Store.ClaimAsync(
            command,
            (ids, _, _) => MissionFlowService.BuildRewardGainBody(ids).ToJsonString(),
            CancellationToken.None);

        Assert.Equal(MissionRewardClaimStatus.Failed, first.Status);
        Assert.Equal(MissionRewardClaimPolicy.RewardUnavailableErrorCode, first.ErrorCode);
        Assert.Equal(MissionRewardClaimStatus.Failed, replay.Status);
        Assert.Equal(first.ErrorCode, replay.ErrorCode);
        Assert.Empty(await scope.Store.ListClaimedMissionIdsAsync(
            userId,
            CancellationToken.None));
    }

    [Fact]
    public async Task LegacyFailureCanBeRetriedAfterEvidenceAppears()
    {
        await using var scope = await MissionScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync();
        await scope.SeedCompletedStageAsync(userId, missionMask: 1);
        var operationId = MissionRewardClaimPolicy.BuildLegacyOperationId("20011");
        var command = new MissionRewardClaimCommand(
            userId,
            [20011],
            operationId,
            "20011",
            DateTimeOffset.UtcNow,
            IsLegacyOperation: true);

        var first = await scope.Store.ClaimAsync(
            command,
            (ids, _, _) => MissionFlowService.BuildRewardGainBody(ids).ToJsonString(),
            CancellationToken.None);
        Assert.Equal(MissionRewardClaimStatus.Failed, first.Status);
        Assert.Equal(MissionRewardClaimPolicy.RewardUnavailableErrorCode, first.ErrorCode);
        Assert.Equal(
            0,
            await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id;",
                userId));

        await scope.SeedMissionEvidenceAsync(userId, 20011);
        var retry = await scope.Store.ClaimAsync(
            command with { RequestedAtUtc = command.RequestedAtUtc.AddSeconds(1) },
            (ids, _, _) => MissionFlowService.BuildRewardGainBody(ids).ToJsonString(),
            CancellationToken.None);

        Assert.Equal(MissionRewardClaimStatus.Completed, retry.Status);
        Assert.Single(await scope.Store.ListClaimedMissionIdsAsync(
            userId,
            CancellationToken.None));
    }

    [Fact]
    public async Task LegacyRetryReopensAFailureWrittenByAnOlderVersion()
    {
        await using var scope = await MissionScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync();
        await scope.SeedCompletedStageAsync(userId, missionMask: 1);
        var operationId = MissionRewardClaimPolicy.BuildLegacyOperationId("20011");
        var oldCommand = new MissionRewardClaimCommand(
            userId,
            [20011],
            operationId,
            "20011",
            DateTimeOffset.UtcNow);

        var oldFailure = await scope.Store.ClaimAsync(
            oldCommand,
            (ids, _, _) => MissionFlowService.BuildRewardGainBody(ids).ToJsonString(),
            CancellationToken.None);
        Assert.Equal(MissionRewardClaimStatus.Failed, oldFailure.Status);
        await scope.SeedMissionEvidenceAsync(userId, 20011);

        var retry = await scope.Store.ClaimAsync(
            oldCommand with
            {
                IsLegacyOperation = true,
                RequestedAtUtc = oldCommand.RequestedAtUtc.AddSeconds(1)
            },
            (ids, _, _) => MissionFlowService.BuildRewardGainBody(ids).ToJsonString(),
            CancellationToken.None);

        Assert.Equal(MissionRewardClaimStatus.Completed, retry.Status);
    }

    [Fact]
    public async Task OperationConflictDoesNotChangeTheFirstClaim()
    {
        await using var scope = await MissionScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync();
        await scope.SeedCompletedStageAsync(userId, missionMask: 7);
        await scope.SeedMissionEvidenceAsync(userId);
        var now = DateTimeOffset.UtcNow;
        var firstCommand = new MissionRewardClaimCommand(
            userId,
            [20011],
            "mission-claim-pg-conflict",
            "20011",
            now);
        var conflictingCommand = firstCommand with
        {
            MissionIds = [20012],
            RequestFingerprint = "20012"
        };

        var first = await scope.Store.ClaimAsync(
            firstCommand,
            (ids, _, _) => MissionFlowService.BuildRewardGainBody(ids).ToJsonString(),
            CancellationToken.None);
        var conflict = await scope.Store.ClaimAsync(
            conflictingCommand,
            (ids, _, _) => MissionFlowService.BuildRewardGainBody(ids).ToJsonString(),
            CancellationToken.None);

        Assert.True(
            first.Status == MissionRewardClaimStatus.Completed,
            $"Expected a completed claim, got {first.Status} ({first.ErrorCode}).");
        Assert.Equal(MissionRewardClaimStatus.Conflict, conflict.Status);
        Assert.Equal(
            [20011],
            (await scope.Store.ListClaimedMissionIdsAsync(
                userId,
                CancellationToken.None)).OrderBy(id => id));
    }

    [Fact]
    public async Task LegacyQ101RevisionPersistsItsOwnRevision()
    {
        await using var scope = await MissionScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync();
        await scope.SeedCompletedStageAsync(userId, missionMask: 1);
        await scope.SeedMissionEvidenceAsync(userId, 20011);
        var command = new MissionRewardClaimCommand(
            userId,
            [20011],
            "mission-claim-pg-v3",
            "20011",
            DateTimeOffset.UtcNow,
            MissionRevision: MissionReleaseCatalog.Q101RewardClaimRevision);

        var result = await scope.Store.ClaimAsync(
            command,
            (ids, _, _) => MissionFlowService.BuildRewardGainBody(ids).ToJsonString(),
            CancellationToken.None);

        Assert.Equal(MissionRewardClaimStatus.Completed, result.Status);
        Assert.Equal(
            MissionReleaseCatalog.Q101RewardClaimRevision,
            await scope.ScalarTextAsync(
                "SELECT mission_revision FROM mission_reward_claims " +
                "WHERE user_id = @user_id AND mission_id = 20011;",
                userId));
    }

    [Fact]
    public async Task EventClaimPreservesProgressAndReplaysAfterTheEventBecomesUnavailable()
    {
        await using var scope = await MissionScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync();
        await scope.SeedEventProgressAsync(userId, eventPoint: 105, totalEventPoint: 105);
        var now = DateTimeOffset.UtcNow;
        var command = EventMissionCommand(userId, "event-mission-replay", now);

        var first = await scope.Store.ClaimAsync(
            command,
            EventMissionResponse,
            CancellationToken.None);
        var replay = await scope.Store.ClaimAsync(
            command with
            {
                MissionRevision = MissionReleaseCatalog.Q101RewardClaimRevision,
                EventMissionAvailable = false,
                RequestedAtUtc = now.AddMinutes(1)
            },
            EventMissionResponse,
            CancellationToken.None);
        var unavailable = await scope.Store.ClaimAsync(
            EventMissionCommand(
                userId,
                "event-mission-unavailable",
                now.AddMinutes(2),
                eventMissionAvailable: false),
            EventMissionResponse,
            CancellationToken.None);

        Assert.Equal(MissionRewardClaimStatus.Completed, first.Status);
        Assert.Equal(MissionRewardClaimStatus.Replayed, replay.Status);
        Assert.Equal(first.ResponseJson, replay.ResponseJson);
        var body = System.Text.Json.Nodes.JsonNode.Parse(first.ResponseJson!)!.AsObject();
        var mission = Assert.Single(body["user_missions"]!.AsArray())!.AsObject();
        Assert.Equal("105", mission["progress"]!.GetValue<string>());
        Assert.Equal(
            "105",
            mission["chunked_huge_int_progress"]!["progress_12_1"]!.GetValue<string>());
        Assert.Equal(MissionRewardClaimStatus.Failed, unavailable.Status);
        Assert.Equal(
            MissionRewardClaimPolicy.EventMissionUnavailableErrorCode,
            unavailable.ErrorCode);
        Assert.Equal(
            1,
            await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id;",
                userId));
    }

    [Fact]
    public async Task ConcurrentEventClaimCompletesAndCreditsExactlyOnce()
    {
        await using var scope = await MissionScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync();
        await scope.SeedEventProgressAsync(userId, eventPoint: 105, totalEventPoint: 105);
        var command = EventMissionCommand(
            userId,
            "event-mission-concurrent",
            DateTimeOffset.UtcNow);
        var reconstructed = new PostgresMissionRewardClaimStore(scope.Configuration);
        await reconstructed.InitializeAsync(CancellationToken.None);

        var results = await Task.WhenAll(
            scope.Store.ClaimAsync(command, EventMissionResponse, CancellationToken.None),
            reconstructed.ClaimAsync(command, EventMissionResponse, CancellationToken.None));

        Assert.Equal(
            [MissionRewardClaimStatus.Completed, MissionRewardClaimStatus.Replayed],
            results.Select(result => result.Status).Order());
        Assert.Equal(results[0].ResponseJson, results[1].ResponseJson);
        Assert.Equal(
            1,
            await scope.ScalarAsync(
                "SELECT COUNT(*) FROM event_mission_reward_claims WHERE user_id = @user_id;",
                userId));
        Assert.Equal(
            1,
            await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_asset_ledger " +
                "WHERE user_id = @user_id AND source_kind = 'event_mission';",
                userId));
        Assert.Equal(
            10,
            await scope.ScalarAsync(
                "SELECT amount FROM player_asset_balances WHERE user_id = @user_id " +
                "AND assortment_type = 2201 AND asset_id = 30000006;",
                userId));
    }

    [Fact]
    public async Task EventRewardLedgerFailureRollsBackClaimBalanceAndOperation()
    {
        await using var scope = await MissionScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync();
        await scope.SeedEventProgressAsync(userId, eventPoint: 105, totalEventPoint: 105);
        await scope.SeedAssetAsync(
            userId,
            "event_mission:500110112",
            assortmentType: 2201,
            assetId: 30000006,
            amount: 10);

        await Assert.ThrowsAsync<PostgresException>(() => scope.Store.ClaimAsync(
            EventMissionCommand(
                userId,
                "event-mission-ledger-collision",
                DateTimeOffset.UtcNow),
            EventMissionResponse,
            CancellationToken.None));

        Assert.Equal(
            0,
            await scope.ScalarAsync(
                "SELECT COUNT(*) FROM event_mission_reward_claims WHERE user_id = @user_id;",
                userId));
        Assert.Equal(
            0,
            await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id;",
                userId));
        Assert.Equal(
            1,
            await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
                userId));
        Assert.Equal(
            10,
            await scope.ScalarAsync(
                "SELECT amount FROM player_asset_balances WHERE user_id = @user_id " +
                "AND assortment_type = 2201 AND asset_id = 30000006;",
                userId));
    }

    [Fact]
    public async Task LegacyActivityTicketClaimsAcceptUniversalRewardsAndRetainHistoricalRows()
    {
        await using var scope = await MissionScope.CreateAsync();
        var historicalUser = await scope.CreatePlayerAsync();
        await using (var connection = new NpgsqlConnection(scope.ConnectionString))
        {
            await connection.OpenAsync();
            await using var insert = new NpgsqlCommand("""
                INSERT INTO event_mission_reward_claims
                    (user_id,mission_id,event_group_id,point_threshold,reward_type,reward_id,
                     reward_num,mission_revision,request_fingerprint,claimed_at)
                SELECT @user,id,1,threshold,2201,5000004,amount,
                    'lostflag-event1-point-missions-master-57206/v1','historical-ticket',NOW()
                FROM (VALUES (500110116,1500,1),(500110117,2500,1),
                    (500110118,5000,1),(500110120,15000,3)) AS old(id,threshold,amount);
                """, connection);
            insert.Parameters.AddWithValue("user", historicalUser);
            Assert.Equal(4, await insert.ExecuteNonQueryAsync());
        }
        var userId = await scope.CreatePlayerAsync();
        await scope.SeedEventProgressAsync(userId, eventPoint: 20000, totalEventPoint: 20000);
        MissionRewardClaimCommand? command = null;
        MissionRewardClaimResult? first = null;
        foreach (var id in Enumerable.Range(500110112, 10))
        {
            command = new MissionRewardClaimCommand(userId, [id], $"universal-event-ticket-{id}",
                id.ToString(), DateTimeOffset.UtcNow,
                MissionRevision: MissionReleaseCatalog.Revision, EventMissionAvailable: true);
            first = await scope.Store.ClaimAsync(command, EventMissionResponse, CancellationToken.None);
            Assert.True(first.Status == MissionRewardClaimStatus.Completed, first.ErrorCode);
        }
        Assert.Equal(6, await scope.ScalarAsync(
            "SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=5000001;", userId));
        Assert.Equal(4, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM event_mission_reward_claims WHERE user_id=@user_id AND reward_id=5000001;", userId));
        var replay = await new PostgresMissionRewardClaimStore(scope.Configuration).ClaimAsync(
            command!, EventMissionResponse, CancellationToken.None);
        Assert.Equal(MissionRewardClaimStatus.Replayed, replay.Status);
        Assert.Equal(first!.ResponseJson, replay.ResponseJson);
        Assert.Equal(6, await scope.ScalarAsync(
            "SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=5000001;", userId));
        Assert.Equal(4, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM event_mission_reward_claims WHERE user_id=@user_id AND reward_id=5000004;", historicalUser));
    }

    private static MissionRewardClaimCommand EventMissionCommand(
        long userId,
        string operationId,
        DateTimeOffset requestedAtUtc,
        bool eventMissionAvailable = true) =>
        new(
            userId,
            [500110112],
            operationId,
            "500110112",
            requestedAtUtc,
            MissionRevision: MissionReleaseCatalog.Revision,
            EventMissionAvailable: eventMissionAvailable);

    private static string EventMissionResponse(IReadOnlyList<int> missionIds, long progress, PlayerAssetBalances assets) =>
        MissionFlowService.BuildRewardGainBody(missionIds, progress).ToJsonString();

    private static IReadOnlyList<int> JsonMissionIds(string responseJson)
    {
        var body = System.Text.Json.Nodes.JsonNode.Parse(responseJson)!.AsObject();
        return body["user_missions"]!.AsArray()
            .Select(row => int.Parse(
                row!["mission_id"]!.GetValue<string>(),
                System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();
    }

    private sealed class MissionScope : IAsyncDisposable
    {
        private MissionScope(
            string schemaName,
            string schemaConnectionString,
            string connectionString,
            IConfiguration configuration,
            PostgresMissionRewardClaimStore store)
        {
            this.schemaName = schemaName;
            this.schemaConnectionString = schemaConnectionString;
            ConnectionString = connectionString;
            Configuration = configuration;
            Store = store;
        }

        private readonly string schemaName;
        private readonly string schemaConnectionString;

        public string ConnectionString { get; }

        public IConfiguration Configuration { get; }

        public PostgresMissionRewardClaimStore Store { get; }

        public static async Task<MissionScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_mission_claim_{Guid.NewGuid():N}";
            try
            {
                await using var connection = new NpgsqlConnection(schemaConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand(
                    $"CREATE SCHEMA \"{schemaName}\";",
                    connection);
                await command.ExecuteNonQueryAsync();
            }
            catch (NpgsqlException exception)
            {
                throw PostgresTestEnvironment.Unavailable(exception);
            }

            var connectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
            {
                SearchPath = schemaName,
                ApplicationName = schemaName
            }.ConnectionString;
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:LostFlag"] = connectionString
                })
                .Build();
            try
            {
                await PostgresTestEnvironment.MigrateAsync(
                    configuration,
                    CancellationToken.None);
                var store = new PostgresMissionRewardClaimStore(configuration);
                await store.InitializeAsync(CancellationToken.None);
                return new MissionScope(
                    schemaName,
                    schemaConnectionString,
                    connectionString,
                    configuration,
                    store);
            }
            catch
            {
                await DropSchemaAsync(schemaConnectionString, schemaName);
                throw;
            }
        }

        public async Task<long> CreatePlayerAsync()
        {
            const string sql =
                """
                INSERT INTO players
                    (device_uuid, alias_id, user_name, crypto_key, access_token,
                     session_id, is_created)
                VALUES
                    (@device_uuid, @alias_id, 'Mission Claim Player', 'mission-key',
                     'mission-token', 'mission-session', TRUE)
                RETURNING user_id;
                """;
            var suffix = Guid.NewGuid().ToString("N");
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("device_uuid", $"mission-device-{suffix}");
            command.Parameters.AddWithValue("alias_id", $"mission-alias-{suffix}");
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }

        public async Task SeedCompletedStageAsync(long userId, int missionMask)
        {
            const string sql =
                """
                INSERT INTO player_stage_progress
                    (user_id, stage_id, clear_count, is_cleared, mission_mask,
                     first_cleared_at, last_cleared_at)
                VALUES
                    (@user_id, @stage_id, 1, TRUE, @mission_mask, NOW(), NOW());
                """;
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue(
                "stage_id",
                FirstNormalStageSettlementPolicy.StageId);
            command.Parameters.AddWithValue("mission_mask", missionMask);
            await command.ExecuteNonQueryAsync();
        }

        public async Task SeedMissionEvidenceAsync(
            long userId,
            params int[] missionIds)
        {
            var requestedMissionIds = missionIds.Length == 0
                ? MissionRewardClaimPolicy.Definitions
                    .Select(definition => definition.MissionId)
                    .ToArray()
                : missionIds;
            foreach (var missionId in requestedMissionIds)
            {
                var definition = MissionRewardClaimPolicy.GetDefinition(missionId);
                const string sql =
                    """
                    INSERT INTO player_asset_ledger
                        (user_id, source_key, source_kind, source_id,
                         assortment_type, asset_id, delta, created_at)
                    VALUES
                        (@user_id, @source_key, 'mission', @source_id,
                         @assortment_type, @asset_id, @delta, NOW());
                    """;
                await using var connection = new NpgsqlConnection(ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand(sql, connection);
                command.Parameters.AddWithValue("user_id", userId);
                command.Parameters.AddWithValue(
                    "source_key",
                    $"mission-evidence:{userId}:{missionId}");
                command.Parameters.AddWithValue("source_id", definition.MissionId);
                command.Parameters.AddWithValue(
                    "assortment_type",
                    definition.AssortmentType);
                command.Parameters.AddWithValue("asset_id", definition.AssetId);
                command.Parameters.AddWithValue("delta", definition.Amount);
                await command.ExecuteNonQueryAsync();
            }
        }

        public async Task SeedEventProgressAsync(
            long userId,
            long eventPoint,
            long totalEventPoint)
        {
            const string sql =
                """
                INSERT INTO player_event_progress
                    (user_id, event_group_id, event_point, total_event_point, updated_at)
                VALUES (@user_id, 1, @event_point, @total_event_point, NOW())
                ON CONFLICT (user_id, event_group_id) DO UPDATE SET
                    event_point = EXCLUDED.event_point,
                    total_event_point = EXCLUDED.total_event_point,
                    updated_at = EXCLUDED.updated_at;
                """;
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("event_point", eventPoint);
            command.Parameters.AddWithValue("total_event_point", totalEventPoint);
            await command.ExecuteNonQueryAsync();
        }

        public async Task SeedAssetAsync(
            long userId,
            string sourceKey,
            int assortmentType,
            long assetId,
            long amount)
        {
            var assets = new PostgresPlayerAssetStore(Configuration);
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var inserted = await assets.InsertLedgerEntriesInTransactionAsync(
                connection,
                transaction,
                [new PlayerAssetLedgerEntry(
                    null,
                    userId,
                    sourceKey,
                    "test_seed",
                    assetId,
                    assortmentType,
                    assetId,
                    amount,
                    DateTimeOffset.UtcNow)],
                ignoreDuplicates: false,
                CancellationToken.None);
            Assert.Equal(1, inserted);
            await transaction.CommitAsync();
        }

        public async Task<long> ScalarAsync(string sql, long userId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }

        public async Task<string> ScalarTextAsync(string sql, long userId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            return Convert.ToString(await command.ExecuteScalarAsync(),
                System.Globalization.CultureInfo.InvariantCulture)!;
        }

        public async ValueTask DisposeAsync() =>
            await DropSchemaAsync(schemaConnectionString, schemaName);

        private static async Task DropSchemaAsync(
            string schemaConnectionString,
            string schemaName)
        {
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;",
                connection);
            await command.ExecuteNonQueryAsync();
        }
    }
}
