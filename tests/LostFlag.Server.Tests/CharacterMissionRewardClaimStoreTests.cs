using System.Diagnostics;
using System.Text.Json;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class CharacterMissionRewardClaimStoreTests
{
    private const int UnitOne = 201;
    private const int UnitTwo = 202;
    private const int MissionOne = 402010101;
    private const int MissionTwo = 402010102;
    private const int MissionThree = 402010103;

    [Fact]
    public async Task EmptyBatchReturnsWithoutOpeningAConnection()
    {
        var store = CreateOfflineStore();
        Assert.Empty(await store.ListClaimedMissionIdsByUnitAsync(1, [], CancellationToken.None));
    }

    [Fact]
    public async Task BatchValidatesInputsBeforeOpeningAConnection()
    {
        var store = CreateOfflineStore();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.ListClaimedMissionIdsByUnitAsync(0, [], CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            store.ListClaimedMissionIdsByUnitAsync(1, null!, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.ListClaimedMissionIdsByUnitAsync(1, [UnitOne, 0], CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.ListClaimedMissionIdsByUnitAsync(1, [], new CancellationToken(true)));
    }

    private static PostgresCharacterMissionRewardClaimStore CreateOfflineStore()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:LostFlag"] = "not a connection string" }).Build();
        return new PostgresCharacterMissionRewardClaimStore(configuration, new PostgresPlayerAssetStore(configuration));
    }

    [Fact]
    public async Task BatchClaimedMissionReadsDeduplicateUnitsAndIsolateUsers()
    {
        await using var scope = await MissionScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync();
        var otherUserId = await scope.CreatePlayerAsync();
        var grant = new CharacterMissionRewardGrant(2201, 30000006, 1, 0, 0);
        foreach (var (user, unit, mission) in new[]
                 { (userId, UnitOne, MissionOne), (userId, UnitTwo, MissionTwo),
                   (otherUserId, UnitOne, MissionThree) })
        {
            var result = await scope.Store.ClaimAsync(
                CreateCommand(user, unit, $"batch-read-{unit}", "batch-read", Achieved(mission, 1, grant)),
                Response, CancellationToken.None);
            Assert.Equal(CharacterMissionClaimStatus.Completed, result.Status);
        }

        var claimed = await scope.Store.ListClaimedMissionIdsByUnitAsync(
            userId, [UnitTwo, UnitOne, UnitOne, 203], CancellationToken.None);
        Assert.Equal(new[] { UnitOne, UnitTwo, 203 }, claimed.Keys.Order());
        Assert.Equal(new[] { MissionOne }, claimed[UnitOne]);
        Assert.Equal(new[] { MissionTwo }, claimed[UnitTwo]);
        Assert.Empty(claimed[203]);
        Assert.Equal(await scope.Store.ListClaimedMissionIdsAsync(userId, UnitOne, CancellationToken.None),
            claimed[UnitOne]);
        var otherClaims = await scope.Store.ListClaimedMissionIdsByUnitAsync(
            otherUserId, [UnitOne, UnitTwo], CancellationToken.None);
        Assert.Equal(new[] { MissionThree }, otherClaims[UnitOne]);
        Assert.Empty(otherClaims[UnitTwo]);
    }

    [Fact]
    public async Task CrossCharacterClaimIsAtomicConcurrentAndReplaySafe()
    {
        await using var scope = await MissionScope.CreateAsync();
        var user = await scope.CreatePlayerAsync();
        var candidates = new[]
        {
            Achieved(MissionOne, 1, new CharacterMissionRewardGrant(2201, 30000006, 3, 0, 0)) with { UnitId = UnitOne },
            Achieved(MissionTwo, 2, new CharacterMissionRewardGrant(2201, 30000006, 5, 0, 0)) with { UnitId = UnitTwo },
            NotAchieved(MissionThree, 0, new CharacterMissionRewardGrant(2201, 30000006, 50, 0, 0)) with { UnitId = UnitTwo }
        };
        var command = CreateCommand(user, 0, "cross-unit-190", "character-board-v1", candidates);
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => scope.Store.ClaimAsync(command, Response, default)));
        Assert.Single(results, result => result.Status == CharacterMissionClaimStatus.Completed);
        Assert.Equal(3, results.Count(result => result.Status == CharacterMissionClaimStatus.Replayed));
        Assert.All(results, result => Assert.Equal(results[0].ResponseJson, result.ResponseJson));
        Assert.Equal(new[] { MissionOne }, (await scope.Store.ListClaimedMissionIdsAsync(user, UnitOne, default)).Order().ToArray());
        Assert.Equal(new[] { MissionTwo }, (await scope.Store.ListClaimedMissionIdsAsync(user, UnitTwo, default)).Order().ToArray());
        Assert.Equal(8, await scope.ScalarLongAsync(
            "SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=30000006;", ("user_id", user)));
        var replay = await scope.Store.ClaimAsync(command with { Candidates = candidates.Select(candidate => candidate with { IsAchieved = false }).ToArray() },
            (_, _) => throw new Exception("Replay must restore original receipt"), default);
        Assert.Equal(CharacterMissionClaimStatus.Replayed, replay.Status);
    }

    [Fact]
    public async Task CrossCharacterFailureRollsBackEveryCharacterAndReward()
    {
        await using var scope = await MissionScope.CreateAsync();
        var user = await scope.CreatePlayerAsync();
        var command = CreateCommand(user, 0, "cross-unit-rollback", "character-board-v1",
            Achieved(MissionOne, 1, new CharacterMissionRewardGrant(2201, 30000006, 3, 0, 0)) with { UnitId = UnitOne },
            Achieved(MissionTwo, 1, new CharacterMissionRewardGrant(2201, 30000006, 5, 0, 0)) with { UnitId = UnitTwo });
        await Assert.ThrowsAsync<InvalidOperationException>(() => scope.Store.ClaimAsync(command,
            (_, _) => throw new InvalidOperationException("receipt failure"), default));
        Assert.Empty(await scope.Store.ListClaimedMissionIdsAsync(user, UnitOne, default));
        Assert.Empty(await scope.Store.ListClaimedMissionIdsAsync(user, UnitTwo, default));
        Assert.Equal(0, await scope.ScalarLongAsync("SELECT count(*) FROM player_asset_ledger WHERE user_id=@user_id;", ("user_id", user)));
        Assert.Equal(CharacterMissionClaimStatus.Completed, (await scope.Store.ClaimAsync(command, Response, default)).Status);
    }

    [Fact]
    public async Task CompletedClaimWritesClaimLedgerAndBalances()
    {
        await using var scope = await MissionScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync();
        var candidate = Achieved(
            MissionOne,
            progress: 7,
            new CharacterMissionRewardGrant(2201, 30000006, 3, 0, 0),
            new CharacterMissionRewardGrant(6000, 0, 11, 0, 0));
        var command = CreateCommand(userId, UnitOne, "character-claim-success", "mission-1", candidate);

        var result = await scope.Store.ClaimAsync(command, Response, CancellationToken.None);

        Assert.Equal(CharacterMissionClaimStatus.Completed, result.Status);
        Assert.Equal("[402010101]", result.ResponseJson);
        Assert.Null(result.ErrorCode);
        Assert.Equal(1, await scope.ScalarLongAsync(
            "SELECT COUNT(*) FROM player_character_mission_claims " +
            "WHERE user_id = @user_id AND unit_id = @unit_id AND mission_id = @mission_id " +
            "AND progress = 7 AND catalog_revision = @revision;",
            ("user_id", userId),
            ("unit_id", UnitOne),
            ("mission_id", MissionOne),
            ("revision", CharacterMissionCatalog.Revision)));
        Assert.Equal(2, await scope.ScalarLongAsync(
            "SELECT COUNT(*) FROM player_asset_ledger " +
            "WHERE user_id = @user_id AND source_kind = 'character_mission' AND source_id = @mission_id;",
            ("user_id", userId),
            ("mission_id", MissionOne)));
        Assert.Equal(3, await scope.ScalarLongAsync(
            "SELECT amount FROM player_asset_balances WHERE user_id = @user_id " +
            "AND assortment_type = 2201 AND asset_id = 30000006;",
            ("user_id", userId)));
        Assert.Equal(11, await scope.ScalarLongAsync(
            "SELECT amount FROM player_asset_balances WHERE user_id = @user_id " +
            "AND assortment_type = 6000 AND asset_id = 0;",
            ("user_id", userId)));
        Assert.Equal(2, await scope.ScalarLongAsync(
            "SELECT COUNT(*) FROM player_asset_ledger ledger " +
            "JOIN player_character_mission_claims claim " +
            "ON claim.user_id = ledger.user_id AND claim.mission_id = ledger.source_id " +
            "WHERE claim.user_id = @user_id AND claim.mission_id = @mission_id AND " +
            "((ledger.source_key = 'character-mission:' || claim.claim_id::text || ':0:2201:30000006') OR " +
            "(ledger.source_key = 'character-mission:' || claim.claim_id::text || ':1:6000:0'));",
            ("user_id", userId),
            ("mission_id", MissionOne)));
    }

    [Fact]
    public async Task ClaimAllPaysOnlyAchievedUnclaimedCandidates()
    {
        await using var scope = await MissionScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync();

        var first = await scope.Store.ClaimAsync(
            CreateCommand(
                userId,
                UnitOne,
                "character-claim-partial-first",
                "first",
                Achieved(MissionOne, 2, new CharacterMissionRewardGrant(2201, 30000006, 2, 0, 0))),
            Response,
            CancellationToken.None);
        Assert.Equal(CharacterMissionClaimStatus.Completed, first.Status);

        var result = await scope.Store.ClaimAsync(
            CreateCommand(
                userId,
                UnitOne,
                "character-claim-partial-second",
                "second",
                Achieved(MissionOne, 2, new CharacterMissionRewardGrant(2201, 30000006, 2, 0, 0)),
                Achieved(MissionTwo, 5, new CharacterMissionRewardGrant(2201, 30000006, 5, 0, 0)),
                NotAchieved(MissionThree, 0, new CharacterMissionRewardGrant(2201, 30000006, 7, 0, 0))),
            Response,
            CancellationToken.None);

        Assert.Equal(CharacterMissionClaimStatus.Completed, result.Status);
        Assert.Equal("[402010102]", result.ResponseJson);
        Assert.Equal(2, await scope.ScalarLongAsync(
            "SELECT COUNT(*) FROM player_character_mission_claims WHERE user_id = @user_id;",
            ("user_id", userId)));
        Assert.Equal(7, await scope.ScalarLongAsync(
            "SELECT amount FROM player_asset_balances WHERE user_id = @user_id " +
            "AND assortment_type = 2201 AND asset_id = 30000006;",
            ("user_id", userId)));
    }

    [Fact]
    public async Task EmptyPayableSetReturnsAlreadyClaimedOrNotCompletedAndRollsBackOperation()
    {
        await using var scope = await MissionScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync();
        var grant = new CharacterMissionRewardGrant(2201, 30000006, 1, 0, 0);
        var first = await scope.Store.ClaimAsync(
            CreateCommand(userId, UnitOne, "character-claim-before-failures", "initial", Achieved(MissionOne, 1, grant)),
            Response,
            CancellationToken.None);
        Assert.Equal(CharacterMissionClaimStatus.Completed, first.Status);

        var alreadyClaimed = await scope.Store.ClaimAsync(
            CreateCommand(userId, UnitOne, "character-claim-already", "already", Achieved(MissionOne, 1, grant)),
            Response,
            CancellationToken.None);
        Assert.Equal(CharacterMissionClaimStatus.Failed, alreadyClaimed.Status);
        Assert.Equal(MissionRewardClaimPolicy.AlreadyClaimedErrorCode, alreadyClaimed.ErrorCode);
        Assert.Null(alreadyClaimed.ResponseJson);

        var notCompleted = await scope.Store.ClaimAsync(
            CreateCommand(userId, UnitOne, "character-claim-incomplete", "incomplete", NotAchieved(MissionTwo, 0, grant)),
            Response,
            CancellationToken.None);
        Assert.Equal(CharacterMissionClaimStatus.Failed, notCompleted.Status);
        Assert.Equal(MissionRewardClaimPolicy.MissionNotCompletedErrorCode, notCompleted.ErrorCode);
        Assert.Equal(1, await scope.ScalarLongAsync(
            "SELECT COUNT(*) FROM player_character_mission_claims WHERE user_id = @user_id;",
            ("user_id", userId)));
        Assert.Equal(1, await scope.ScalarLongAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = @route;",
            ("user_id", userId),
            ("route", "character_mission/reward_gain")));
    }

    [Fact]
    public async Task SameOperationReplaysSavedResponseWithoutPayingAgain()
    {
        await using var scope = await MissionScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync();
        var command = CreateCommand(
            userId,
            UnitOne,
            "character-claim-replay",
            "same-fingerprint",
            Achieved(MissionOne, 5, new CharacterMissionRewardGrant(2201, 30000006, 4, 0, 0)));

        var first = await scope.Store.ClaimAsync(command, Response, CancellationToken.None);
        var replay = await scope.Store.ClaimAsync(command, Response, CancellationToken.None);

        Assert.Equal(CharacterMissionClaimStatus.Completed, first.Status);
        Assert.Equal(CharacterMissionClaimStatus.Replayed, replay.Status);
        Assert.Equal(first.ResponseJson, replay.ResponseJson);
        Assert.Equal(1, await scope.ScalarLongAsync(
            "SELECT COUNT(*) FROM player_character_mission_claims WHERE user_id = @user_id;",
            ("user_id", userId)));
        Assert.Equal(1, await scope.ScalarLongAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id AND source_kind = 'character_mission';",
            ("user_id", userId)));
    }

    [Fact]
    public async Task SameOperationWithDifferentFingerprintReturnsConflict()
    {
        await using var scope = await MissionScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync();
        var first = await scope.Store.ClaimAsync(
            CreateCommand(
                userId,
                UnitOne,
                "character-claim-conflict",
                "fingerprint-one",
                Achieved(MissionOne, 1, new CharacterMissionRewardGrant(2201, 30000006, 2, 0, 0))),
            Response,
            CancellationToken.None);
        var conflict = await scope.Store.ClaimAsync(
            CreateCommand(
                userId,
                UnitOne,
                "character-claim-conflict",
                "fingerprint-two",
                Achieved(MissionTwo, 1, new CharacterMissionRewardGrant(2201, 30000006, 3, 0, 0))),
            Response,
            CancellationToken.None);

        Assert.Equal(CharacterMissionClaimStatus.Completed, first.Status);
        Assert.Equal(CharacterMissionClaimStatus.Conflict, conflict.Status);
        Assert.Equal(1, await scope.ScalarLongAsync(
            "SELECT COUNT(*) FROM player_character_mission_claims WHERE user_id = @user_id;",
            ("user_id", userId)));
        Assert.Equal(2, await scope.ScalarLongAsync(
            "SELECT amount FROM player_asset_balances WHERE user_id = @user_id " +
            "AND assortment_type = 2201 AND asset_id = 30000006;",
            ("user_id", userId)));
    }

    [Fact]
    public async Task ResponseFactoryFailureRollsBackClaimsLedgerAndOperation()
    {
        await using var scope = await MissionScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync();
        var command = CreateCommand(
            userId,
            UnitOne,
            "character-claim-response-rollback",
            "response-rollback",
            Achieved(MissionOne, 4, new CharacterMissionRewardGrant(2201, 30000006, 6, 0, 0)));

        await Assert.ThrowsAsync<InvalidOperationException>(() => scope.Store.ClaimAsync(
            command,
            (_, _) => throw new InvalidOperationException("response construction failed"),
            CancellationToken.None));

        Assert.Equal(0, await scope.ScalarLongAsync(
            "SELECT COUNT(*) FROM player_character_mission_claims WHERE user_id = @user_id;",
            ("user_id", userId)));
        Assert.Equal(0, await scope.ScalarLongAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
            ("user_id", userId)));
        Assert.Equal(0, await scope.ScalarLongAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id;",
            ("user_id", userId)));
    }

    [Fact]
    public async Task ConcurrentRequestsOnTwoPostgresSessionsPayOnlyOnce()
    {
        await using var scope = await MissionScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync();
        var firstCommand = CreateCommand(
            userId,
            UnitOne,
            "character-claim-concurrent-first",
            "concurrent-first",
            Achieved(MissionOne, 6, new CharacterMissionRewardGrant(2201, 30000006, 9, 0, 0)));
        var secondCommand = CreateCommand(
            userId,
            UnitOne,
            "character-claim-concurrent-second",
            "concurrent-second",
            Achieved(MissionOne, 6, new CharacterMissionRewardGrant(2201, 30000006, 9, 0, 0)));
        var secondStore = new PostgresCharacterMissionRewardClaimStore(
            scope.Configuration,
            new PostgresPlayerAssetStore(scope.Configuration));

        var gateConnectionString = new NpgsqlConnectionStringBuilder(scope.ConnectionString)
        {
            ApplicationName = $"{scope.SchemaName}_gate"
        }.ConnectionString;
        await using var gateConnection = new NpgsqlConnection(gateConnectionString);
        await gateConnection.OpenAsync();
        await using var gateTransaction = await gateConnection.BeginTransactionAsync();
        await PostgresPlayerAssetLock.AcquireAsync(
            gateConnection,
            gateTransaction,
            userId,
            CancellationToken.None);

        var firstTask = scope.Store.ClaimAsync(firstCommand, Response, CancellationToken.None);
        var secondTask = secondStore.ClaimAsync(secondCommand, Response, CancellationToken.None);
        var observedTwoSessions = await scope.WaitForClaimLockWaitersAsync(
            expectedCount: 2,
            timeout: TimeSpan.FromSeconds(10));
        await gateTransaction.RollbackAsync();

        var results = await Task.WhenAll(firstTask, secondTask);

        Assert.True(observedTwoSessions, "Both independent Postgres claim connections must wait on the same player lock.");
        Assert.Equal(
            1,
            results.Count(result => result.Status == CharacterMissionClaimStatus.Completed));
        Assert.Equal(
            1,
            results.Count(result => result.Status == CharacterMissionClaimStatus.Failed));
        Assert.Equal(
            MissionRewardClaimPolicy.AlreadyClaimedErrorCode,
            results.Single(result => result.Status == CharacterMissionClaimStatus.Failed).ErrorCode);
        Assert.Equal(1, await scope.ScalarLongAsync(
            "SELECT COUNT(*) FROM player_character_mission_claims WHERE user_id = @user_id;",
            ("user_id", userId)));
        Assert.Equal(1, await scope.ScalarLongAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id AND source_kind = 'character_mission';",
            ("user_id", userId)));
        Assert.Equal(9, await scope.ScalarLongAsync(
            "SELECT amount FROM player_asset_balances WHERE user_id = @user_id " +
            "AND assortment_type = 2201 AND asset_id = 30000006;",
            ("user_id", userId)));
    }

    [Fact]
    public async Task UnsupportedGrantFailsClosedWithoutWritingClaimOrBalance()
    {
        await using var scope = await MissionScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync();
        var unsupported = new CharacterMissionRewardGrant(2111, 123456, 1, 0, 0);
        Assert.False(PlayerAssetPolicy.IsSupported(unsupported.AnyType, unsupported.AnyId));

        var result = await scope.Store.ClaimAsync(
            CreateCommand(userId, UnitOne, "character-claim-unsupported", "unsupported", Achieved(MissionOne, 1, unsupported)),
            Response,
            CancellationToken.None);

        Assert.Equal(CharacterMissionClaimStatus.Failed, result.Status);
        Assert.Equal(MissionRewardClaimPolicy.RewardUnavailableErrorCode, result.ErrorCode);
        Assert.Equal(0, await scope.ScalarLongAsync(
            "SELECT COUNT(*) FROM player_character_mission_claims WHERE user_id = @user_id;",
            ("user_id", userId)));
        Assert.Equal(0, await scope.ScalarLongAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
            ("user_id", userId)));
        Assert.Equal(0, await scope.ScalarLongAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id;",
            ("user_id", userId)));
    }

    [Fact]
    public async Task ClaimedMissionReadsAreFilteredByUnit()
    {
        await using var scope = await MissionScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync();
        var grant = new CharacterMissionRewardGrant(2201, 30000006, 1, 0, 0);
        Assert.Equal(CharacterMissionClaimStatus.Completed, (await scope.Store.ClaimAsync(
            CreateCommand(userId, UnitOne, "character-claim-unit-one", "unit-one", Achieved(MissionOne, 1, grant)),
            Response,
            CancellationToken.None)).Status);
        Assert.Equal(CharacterMissionClaimStatus.Completed, (await scope.Store.ClaimAsync(
            CreateCommand(userId, UnitTwo, "character-claim-unit-two", "unit-two", Achieved(MissionTwo, 1, grant)),
            Response,
            CancellationToken.None)).Status);

        Assert.Equal(
            new HashSet<int> { MissionOne },
            await scope.Store.ListClaimedMissionIdsAsync(userId, UnitOne, CancellationToken.None));
        Assert.Equal(
            new HashSet<int> { MissionTwo },
            await scope.Store.ListClaimedMissionIdsAsync(userId, UnitTwo, CancellationToken.None));
    }

    [Fact]
    public async Task SynonymGrantWritesPlayerSynonymInSameTransaction()
    {
        await using var scope = await MissionScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync();
        const long synonymId = 161001;
        var result = await scope.Store.ClaimAsync(
            CreateCommand(
                userId,
                UnitOne,
                "character-claim-synonym",
                "synonym",
                Achieved(
                    MissionOne,
                    1,
                    new CharacterMissionRewardGrant(
                        PostgresRuinInventoryStore.SynonymAssortmentType,
                        synonymId,
                        1,
                        11481,
                        114812))),
            Response,
            CancellationToken.None);

        Assert.Equal(CharacterMissionClaimStatus.Completed, result.Status);
        Assert.Equal(1, await scope.ScalarLongAsync(
            "SELECT COUNT(*) FROM player_synonyms WHERE user_id = @user_id AND synonym_id = @synonym_id;",
            ("user_id", userId),
            ("synonym_id", synonymId)));
        Assert.Equal(1, await scope.ScalarLongAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id " +
            "AND source_kind = 'character_mission' AND assortment_type = @type AND asset_id = @synonym_id;",
            ("user_id", userId),
            ("type", PostgresRuinInventoryStore.SynonymAssortmentType),
            ("synonym_id", synonymId)));
    }

    [Fact]
    public async Task DeletingPlayerCascadesCharacterMissionClaims()
    {
        await using var scope = await MissionScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync();
        var result = await scope.Store.ClaimAsync(
            CreateCommand(
                userId,
                UnitOne,
                "character-claim-delete-player",
                "delete-player",
                Achieved(MissionOne, 1, new CharacterMissionRewardGrant(2201, 30000006, 1, 0, 0))),
            Response,
            CancellationToken.None);
        Assert.Equal(CharacterMissionClaimStatus.Completed, result.Status);

        await scope.DeletePlayerAsync(userId);

        Assert.Equal(0, await scope.ScalarLongAsync(
            "SELECT COUNT(*) FROM player_character_mission_claims WHERE user_id = @user_id;",
            ("user_id", userId)));
    }

    private static CharacterMissionClaimCandidate Achieved(
        int missionId,
        long progress,
        params CharacterMissionRewardGrant[] grants) =>
        new(missionId, progress, true, grants);

    private static CharacterMissionClaimCandidate NotAchieved(
        int missionId,
        long progress,
        params CharacterMissionRewardGrant[] grants) =>
        new(missionId, progress, false, grants);

    private static CharacterMissionClaimCommand CreateCommand(
        long userId,
        int unitId,
        string operationId,
        string requestFingerprint,
        params CharacterMissionClaimCandidate[] candidates) =>
        new(
            userId,
            unitId,
            candidates,
            operationId,
            requestFingerprint,
            DateTimeOffset.UtcNow);

    private static string Response(
        IReadOnlyList<CharacterMissionClaimCandidate> payable, PlayerAssetBalances assets) =>
        JsonSerializer.Serialize(payable.Select(candidate => candidate.MissionId).ToArray());

    private sealed class MissionScope : IAsyncDisposable
    {
        private readonly string schemaConnectionString;

        private MissionScope(
            string schemaName,
            string schemaConnectionString,
            string connectionString,
            IConfiguration configuration,
            PostgresCharacterMissionRewardClaimStore store)
        {
            SchemaName = schemaName;
            this.schemaConnectionString = schemaConnectionString;
            ConnectionString = connectionString;
            Configuration = configuration;
            Store = store;
        }

        public string SchemaName { get; }

        public string ConnectionString { get; }

        public IConfiguration Configuration { get; }

        public PostgresCharacterMissionRewardClaimStore Store { get; }

        public static async Task<MissionScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_character_claim_{Guid.NewGuid():N}";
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
                await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
                var assets = new PostgresPlayerAssetStore(configuration);
                var store = new PostgresCharacterMissionRewardClaimStore(configuration, assets);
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
                    (@device_uuid, @alias_id, 'Character Mission Player', 'test-key',
                     'test-token', 'test-session', TRUE)
                RETURNING user_id;
                """;
            var suffix = Guid.NewGuid().ToString("N");
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("device_uuid", $"character-mission-device-{suffix}");
            command.Parameters.AddWithValue("alias_id", $"character-mission-alias-{suffix}");
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }

        public async Task DeletePlayerAsync(long userId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "DELETE FROM players WHERE user_id = @user_id;",
                connection);
            command.Parameters.AddWithValue("user_id", userId);
            await command.ExecuteNonQueryAsync();
        }

        public Task<long> ScalarLongAsync(
            string sql,
            params (string Name, object Value)[] parameters) =>
            ScalarLongAsync(ConnectionString, sql, parameters);

        public async Task<bool> WaitForClaimLockWaitersAsync(int expectedCount, TimeSpan timeout)
        {
            var observerConnectionString = new NpgsqlConnectionStringBuilder(ConnectionString)
            {
                ApplicationName = $"{SchemaName}_observer"
            }.ConnectionString;
            var stopwatch = Stopwatch.StartNew();
            do
            {
                var waiterCount = await ScalarLongAsync(
                    observerConnectionString,
                    "SELECT COUNT(DISTINCT pid) FROM pg_stat_activity " +
                    "WHERE datname = current_database() AND application_name = @application_name " +
                    "AND wait_event_type = 'Lock' AND wait_event = 'advisory' " +
                    "AND query ILIKE '%pg_advisory_xact_lock%';",
                    ("application_name", SchemaName));
                if (waiterCount >= expectedCount)
                {
                    return true;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(50));
            }
            while (stopwatch.Elapsed < timeout);

            return false;
        }

        public async ValueTask DisposeAsync() =>
            await DropSchemaAsync(schemaConnectionString, SchemaName);

        private static async Task<long> ScalarLongAsync(
            string connectionString,
            string sql,
            params (string Name, object Value)[] parameters)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            foreach (var (name, value) in parameters)
            {
                command.Parameters.AddWithValue(name, value);
            }

            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }

        private static async Task DropSchemaAsync(string connectionString, string schemaName)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;",
                connection);
            await command.ExecuteNonQueryAsync();
        }
    }
}
