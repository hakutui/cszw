using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresTutorialGachaCompletionStoreTests
{
    [Fact]
    public async Task CompletionWaitsForAssetLockBeforeLockingPlayer()
    {
        await using var scope = await PostgresTutorialScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await using var connection = new NpgsqlConnection(scope.Configuration.GetConnectionString("LostFlag"));
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, player.UserId, default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var completion = scope.Store.CompleteAsync(Request(player), timeout.Token);
        try
        {
            await ArchitecturePostgresWait.ForBlockedAsync(connection.ConnectionString, connection.ProcessID);
            await using var update = new NpgsqlCommand("""
                SET LOCAL lock_timeout='700ms';
                UPDATE players SET user_name=user_name WHERE user_id=@user;
                """, connection, transaction);
            update.Parameters.AddWithValue("user", player.UserId);
            await update.ExecuteNonQueryAsync();
        }
        finally { await transaction.RollbackAsync(); }
        Assert.True((await completion).IsRewardGranted);
    }

    [Fact]
    public async Task ConcurrentCompletionGrantsExactlyOnceAndSurvivesStoreRecreation()
    {
        await using var scope = await PostgresTutorialScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var request = Request(player);

        var completions = await Task.WhenAll(
            Enumerable.Range(0, 12)
                .Select(_ => scope.Store.CompleteAsync(request, CancellationToken.None)));

        Assert.Single(completions, completion => completion.IsFirstCompletion);
        Assert.Single(completions, completion => completion.IsRewardGranted);
        Assert.All(completions, completion => Assert.True(completion.IsAuthorized));
        Assert.Equal(6000, (await scope.Assets.GetAssetsAsync(
            player.UserId,
            CancellationToken.None)).FreeCoin);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_transactions WHERE user_id = @user_id;",
            player.UserId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id AND source_kind = 'tutorial_completion_reward';",
            player.UserId));

        var recreated = scope.CreateStore();
        await recreated.InitializeAsync(CancellationToken.None);
        var replay = await recreated.CompleteAsync(
            request with { RequestedAtUtc = request.RequestedAtUtc.AddDays(1) },
            CancellationToken.None);

        Assert.True(replay.IsAuthorized);
        Assert.False(replay.IsFirstCompletion);
        Assert.False(replay.IsRewardGranted);
        Assert.Equal(6000, (await scope.Assets.GetAssetsAsync(
            player.UserId,
            CancellationToken.None)).FreeCoin);
    }

    [Fact]
    public async Task FailureAfterAssetSettlementRollsBackTutorialBalanceLedgerAndMetadata()
    {
        await using var scope = await PostgresTutorialScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var failing = scope.CreateStore(
            _ => throw new InvalidOperationException("tutorial completion fault"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => failing.CompleteAsync(
            Request(player),
            CancellationToken.None));

        var unchanged = await scope.Players.GetByUserIdAsync(
            player.UserId,
            CancellationToken.None);
        Assert.NotNull(unchanged);
        Assert.False(unchanged!.TutorialGachaPlayed);
        Assert.Null(unchanged.TutorialCompletionRewardRevision);
        Assert.Null(unchanged.TutorialCompletionRewardGrantedAtUtc);
        Assert.Equal(0, (await scope.Assets.GetAssetsAsync(
            player.UserId,
            CancellationToken.None)).FreeCoin);
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_transactions WHERE user_id = @user_id;",
            player.UserId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
            player.UserId));
    }

    [Fact]
    public async Task CompletionReturnsTheAuthorizedRequestSnapshotWhenLoginRotatesAfterCommit()
    {
        await using var scope = await PostgresTutorialScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var committed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResponse = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var store = scope.CreateStore(
            afterCommitAsync: async cancellationToken =>
            {
                committed.TrySetResult();
                await releaseResponse.Task.WaitAsync(cancellationToken);
            });

        var completionTask = store.CompleteAsync(Request(player), CancellationToken.None);
        PlayerRecord rotated;
        try
        {
            await committed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            rotated = await scope.Players.LoginAsync(player.UserId, CancellationToken.None);
        }
        finally
        {
            releaseResponse.TrySetResult();
        }

        var completion = await completionTask;

        Assert.True(completion.IsAuthorized);
        Assert.Equal(player.AccessToken, completion.Player!.AccessToken);
        Assert.Equal(player.SessionId, completion.Player.SessionId);
        Assert.NotEqual(player.AccessToken, rotated.AccessToken);
        Assert.NotEqual(player.SessionId, rotated.SessionId);
    }

    [Fact]
    public async Task StoredAssetReplayRepairsMissingRewardMetadataWithoutASecondGrant()
    {
        await using var scope = await PostgresTutorialScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var requestedAt = new DateTimeOffset(2026, 8, 27, 10, 0, 0, TimeSpan.Zero);
        var preexisting = await scope.Assets.TransactAsync(
            TutorialCompletionRewardPolicy.CreateTransaction(
                player.UserId,
                RewardReleaseCatalog.Revision,
                requestedAt.AddMinutes(-1)),
            CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, preexisting.Status);

        var completion = await scope.Store.CompleteAsync(
            Request(player, requestedAt),
            CancellationToken.None);

        Assert.True(completion.IsAuthorized);
        Assert.False(completion.IsRewardGranted);
        Assert.Equal(RewardReleaseCatalog.Revision, completion.Player!.TutorialCompletionRewardRevision);
        Assert.Equal(6000, (await scope.Assets.GetAssetsAsync(
            player.UserId,
            CancellationToken.None)).FreeCoin);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
            player.UserId));
    }

    [Fact]
    public async Task MigrationCanonicalizesV2RewardFingerprintAndRepairsMetadataWithoutRegranting()
    {
        await using var scope = await PostgresTutorialScope.CreateThroughAsync(36);
        var userId = await scope.InsertLegacyPlayerAsync();
        var historicalAssets = new PostgresPlayerAssetStore(scope.Configuration);
        await historicalAssets.InitializeAsync(CancellationToken.None);
        var requestedAt = new DateTimeOffset(2026, 8, 31, 12, 0, 0, TimeSpan.Zero);
        var historical = await historicalAssets.TransactAsync(
            new PlayerAssetTransactionCommand(
                userId,
                TutorialCompletionRewardPolicy.OperationKey,
                TutorialCompletionRewardPolicy.OperationKey +
                ":reward:lostflag-rewards-aggregate/v2",
                TutorialCompletionRewardPolicy.SourceKind,
                TutorialCompletionRewardPolicy.SourceId,
                [new PlayerAssetMutation(
                    TutorialCompletionRewardPolicy.FreeJewelAssortmentType,
                    TutorialCompletionRewardPolicy.FreeJewelAssetId,
                    TutorialCompletionRewardPolicy.FreeJewelAmount)],
                "{}",
                requestedAt.AddMinutes(-1)),
            CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, historical.Status);

        await scope.MigrateToLatestAndInitializeAsync();
        var player = await scope.Players.GetByUserIdAsync(userId, CancellationToken.None);
        Assert.NotNull(player);
        var completion = await scope.Store.CompleteAsync(
            Request(player!, requestedAt),
            CancellationToken.None);

        Assert.True(completion.IsAuthorized);
        Assert.False(completion.IsRewardGranted);
        Assert.Equal(
            RewardReleaseCatalog.Revision,
            completion.Player!.TutorialCompletionRewardRevision);
        Assert.Equal(6000, (await scope.Assets.GetAssetsAsync(
            userId,
            CancellationToken.None)).FreeCoin);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_transactions " +
            "WHERE user_id = @user_id " +
            $"AND request_fingerprint = '{TutorialCompletionRewardPolicy.TransactionFingerprint}';",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger " +
            "WHERE user_id = @user_id AND source_kind = 'tutorial_completion_reward';",
            userId));
    }

    [Fact]
    public async Task MigrationExcludesExistingAccountsAndDefaultsNewAccountsToEligible()
    {
        await using var scope = await PostgresTutorialScope.CreateThroughAsync(16);
        var legacyUserId = await scope.InsertLegacyPlayerAsync();

        await scope.MigrateToLatestAndInitializeAsync();

        var legacy = await scope.Players.GetByUserIdAsync(
            legacyUserId,
            CancellationToken.None);
        Assert.NotNull(legacy);
        Assert.False(legacy!.TutorialCompletionRewardEligible);
        var legacyCompletion = await scope.Store.CompleteAsync(
            Request(legacy),
            CancellationToken.None);
        Assert.True(legacyCompletion.IsAuthorized);
        Assert.False(legacyCompletion.IsRewardGranted);
        Assert.Equal(0, (await scope.Assets.GetAssetsAsync(
            legacy.UserId,
            CancellationToken.None)).FreeCoin);

        var current = await scope.CreatePlayerAsync();
        Assert.True(current.TutorialCompletionRewardEligible);
        await Assert.ThrowsAsync<PostgresException>(() => scope.ExecuteAsync(
            """
            UPDATE players
            SET tutorial_completion_reward_revision = 'invalid-direct-grant',
                tutorial_completion_reward_granted_at = NOW()
            WHERE user_id = @user_id;
            """,
            current.UserId));
    }

    private static TutorialGachaCompletionRequest Request(
        PlayerRecord player,
        DateTimeOffset? requestedAtUtc = null) =>
        new(
            player.UserId,
            player.AccessToken,
            player.SessionId,
            player.DeviceUuid,
            RewardReleaseCatalog.Revision,
            requestedAtUtc ?? new DateTimeOffset(2026, 8, 27, 9, 0, 0, TimeSpan.Zero));

    private sealed class PostgresTutorialScope : IAsyncDisposable
    {
        private readonly string schemaName;
        private readonly string schemaConnectionString;

        private PostgresTutorialScope(
            string schemaName,
            string schemaConnectionString,
            IConfiguration configuration)
        {
            this.schemaName = schemaName;
            this.schemaConnectionString = schemaConnectionString;
            Configuration = configuration;
        }

        public IConfiguration Configuration { get; }

        public PostgresPlayerStore Players { get; private set; } = null!;

        public PostgresPlayerAssetStore Assets { get; private set; } = null!;

        public PostgresTutorialGachaCompletionStore Store { get; private set; } = null!;

        public static async Task<PostgresTutorialScope> CreateAsync()
        {
            var scope = await CreateSchemaAsync();
            try
            {
                await PostgresTestEnvironment.MigrateAsync(
                    scope.Configuration,
                    CancellationToken.None);
                await scope.InitializeAsync();
                return scope;
            }
            catch
            {
                await scope.DisposeAsync();
                throw;
            }
        }

        public static async Task<PostgresTutorialScope> CreateThroughAsync(int maximumVersion)
        {
            var scope = await CreateSchemaAsync();
            try
            {
                await PostgresTestEnvironment.ApplyMigrationsThroughAsync(
                    scope.Configuration,
                    maximumVersion,
                    CancellationToken.None);
                return scope;
            }
            catch
            {
                await scope.DisposeAsync();
                throw;
            }
        }

        public PostgresTutorialGachaCompletionStore CreateStore(
            Func<CancellationToken, Task>? afterAssetTransactionAsync = null,
            Func<CancellationToken, Task>? afterCommitAsync = null) =>
            new(
                Configuration,
                Players,
                Assets,
                afterAssetTransactionAsync,
                afterCommitAsync);

        public async Task<PlayerRecord> CreatePlayerAsync()
        {
            var pending = await Players.GetOrCreatePendingAsync(
                $"tutorial-completion-{Guid.NewGuid():N}",
                CancellationToken.None);
            await Players.MarkCreatedAsync(
                pending.UserId,
                pending.AccessToken,
                CancellationToken.None);
            return await Players.LoginAsync(pending.UserId, CancellationToken.None);
        }

        public async Task<long> InsertLegacyPlayerAsync()
        {
            await using var connection = new NpgsqlConnection(
                Configuration.GetConnectionString("LostFlag"));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                INSERT INTO players
                    (device_uuid, alias_id, user_name, crypto_key, access_token,
                     session_id, is_created)
                VALUES
                    (@device_uuid, @alias_id, 'Legacy Player', 'legacy-crypto',
                     'legacy-access', 'legacy-session', TRUE)
                RETURNING user_id;
                """,
                connection);
            var suffix = Guid.NewGuid().ToString("N");
            command.Parameters.AddWithValue("device_uuid", $"legacy-device-{suffix}");
            command.Parameters.AddWithValue("alias_id", $"legacy-alias-{suffix}");
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }

        public async Task MigrateToLatestAndInitializeAsync()
        {
            await PostgresTestEnvironment.MigrateAsync(
                Configuration,
                CancellationToken.None);
            await InitializeAsync();
        }

        public async Task<int> CountAsync(string sql, long userId)
        {
            await using var connection = new NpgsqlConnection(
                Configuration.GetConnectionString("LostFlag"));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            return Convert.ToInt32(await command.ExecuteScalarAsync());
        }

        public async Task ExecuteAsync(string sql, long userId)
        {
            await using var connection = new NpgsqlConnection(
                Configuration.GetConnectionString("LostFlag"));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;",
                connection);
            await command.ExecuteNonQueryAsync();
        }

        private static async Task<PostgresTutorialScope> CreateSchemaAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_tutorial_reward_{Guid.NewGuid():N}";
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
            return new PostgresTutorialScope(
                schemaName,
                schemaConnectionString,
                configuration);
        }

        private async Task InitializeAsync()
        {
            Players = new PostgresPlayerStore(Configuration);
            await Players.InitializeAsync(CancellationToken.None);
            Assets = new PostgresPlayerAssetStore(Configuration);
            await Assets.InitializeAsync(CancellationToken.None);
            Store = CreateStore();
            await Store.InitializeAsync(CancellationToken.None);
        }
    }
}
