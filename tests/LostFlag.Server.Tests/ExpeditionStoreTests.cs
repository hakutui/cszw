using System.Text.Json;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ExpeditionStoreTests
{
    [Fact]
    public async Task InMemoryLifecycleSettlesEachRunOnceAndReplaysTheStoredResponse()
    {
        var assets = new InMemoryBattleSettlementStore();
        var store = new InMemoryExpeditionStore(assets);
        var userId = 701L;
        var acceptedAt = DateTimeOffset.UtcNow;
        var first = await store.AcceptAsync(
            CreateAcceptCommand(userId, "accept-one", acceptedAt),
            CancellationToken.None);

        var tooEarly = await Assert.ThrowsAsync<ExpeditionStateException>(
            () => store.FinishAsync(
                CreateFinishCommand(
                    userId,
                    "finish-one",
                    acceptedAt.AddSeconds(PermanentExpeditionPolicy.DurationSeconds - 1)),
                CancellationToken.None));
        Assert.Equal("expedition_not_ready", tooEarly.Code);

        var firstFinish = await store.FinishAsync(
            CreateFinishCommand(
                userId,
                "finish-one",
                acceptedAt.AddSeconds(PermanentExpeditionPolicy.DurationSeconds)),
            CancellationToken.None);
        var replay = await store.FinishAsync(
            CreateFinishCommand(
                userId,
                "finish-one",
                acceptedAt.AddSeconds(PermanentExpeditionPolicy.DurationSeconds + 1)),
            CancellationToken.None);

        Assert.False(firstFinish.Replayed);
        Assert.True(replay.Replayed);
        Assert.Equal(firstFinish.ResponseJson, replay.ResponseJson);
        Assert.Equal(200, (await assets.GetAssetsAsync(userId, CancellationToken.None)).OrdinaryCoin);
        Assert.Equal(
            1,
            Assert.Single((await assets.GetAssetsAsync(userId, CancellationToken.None)).Items).Amount);
        // Three ledger entries per run: ordinary coin, the drop item, and the conquest
        // points that expedition_requests.reward_conquest_point has always promised.
        Assert.Equal(3, (await assets.ListAssetLedgerAsync(userId, CancellationToken.None)).Count);
        Assert.Equal(
            PermanentExpeditionPolicy.RewardConquestPoint,
            (await assets.GetAssetsAsync(userId, CancellationToken.None)).ConquestPoint);

        var secondAcceptedAt = acceptedAt.AddDays(1);
        var second = await store.AcceptAsync(
            CreateAcceptCommand(userId, "accept-two", secondAcceptedAt),
            CancellationToken.None);
        Assert.NotEqual(first.State.RunId, second.State.RunId);
        await store.FinishAsync(
            CreateFinishCommand(
                userId,
                "finish-two",
                secondAcceptedAt.AddSeconds(PermanentExpeditionPolicy.DurationSeconds)),
            CancellationToken.None);

        var finalAssets = await assets.GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(400, finalAssets.OrdinaryCoin);
        Assert.Equal(2, Assert.Single(finalAssets.Items).Amount);
        Assert.Equal(6, (await assets.ListAssetLedgerAsync(userId, CancellationToken.None)).Count);
        Assert.Equal(2 * PermanentExpeditionPolicy.RewardConquestPoint, finalAssets.ConquestPoint);

        const long otherUserId = 702;
        var otherAcceptedAt = acceptedAt.AddDays(2);
        await store.AcceptAsync(
            CreateAcceptCommand(otherUserId, "accept-other", otherAcceptedAt),
            CancellationToken.None);
        await store.FinishAsync(
            CreateFinishCommand(
                otherUserId,
                "finish-other",
                otherAcceptedAt.AddSeconds(PermanentExpeditionPolicy.DurationSeconds)),
            CancellationToken.None);
        Assert.Equal(400, (await assets.GetAssetsAsync(userId, CancellationToken.None)).OrdinaryCoin);
        Assert.Equal(200, (await assets.GetAssetsAsync(otherUserId, CancellationToken.None)).OrdinaryCoin);
    }

    [Fact]
    public async Task LocalPostgresLifecyclePersistsReplayAndAddsASeparateLedgerForEachRun()
    {
        await using var scope = await PostgresScope.CreateAsync();
        var player = await scope.PlayerStore.GetOrCreatePendingAsync(
            $"expedition-pg-{Guid.NewGuid():N}",
            CancellationToken.None);
        var acceptedAt = new DateTimeOffset(2030, 5, 6, 12, 0, 0, TimeSpan.FromHours(9));
        var first = await scope.Store.AcceptAsync(
            CreateAcceptCommand(player.UserId, "accept-one", acceptedAt),
            CancellationToken.None);
        Assert.Equal(acceptedAt.ToUniversalTime(), first.State.ReceivedAtUtc);
        Assert.Equal(
            acceptedAt.ToUniversalTime().AddSeconds(PermanentExpeditionPolicy.DurationSeconds),
            first.State.EndAtUtc);
        var firstFinish = await scope.Store.FinishAsync(
            CreateFinishCommand(
                player.UserId,
                "finish-one",
                acceptedAt.AddSeconds(PermanentExpeditionPolicy.DurationSeconds)),
            CancellationToken.None);

        var reloadedAssets = new PostgresPlayerAssetStore(scope.Configuration);
        await reloadedAssets.InitializeAsync(CancellationToken.None);
        var reloaded = new PostgresExpeditionStore(scope.Configuration, reloadedAssets);
        await reloaded.InitializeAsync(CancellationToken.None);
        var replay = await reloaded.FinishAsync(
            CreateFinishCommand(
                player.UserId,
                "finish-one",
                acceptedAt.AddSeconds(PermanentExpeditionPolicy.DurationSeconds + 1)),
            CancellationToken.None);
        Assert.True(replay.Replayed);
        Assert.Equal(firstFinish.ResponseJson, replay.ResponseJson);

        var secondAcceptedAt = acceptedAt.AddDays(1);
        var second = await reloaded.AcceptAsync(
            CreateAcceptCommand(player.UserId, "accept-two", secondAcceptedAt),
            CancellationToken.None);
        Assert.NotEqual(first.State.RunId, second.State.RunId);
        await reloaded.FinishAsync(
            CreateFinishCommand(
                player.UserId,
                "finish-two",
                secondAcceptedAt.AddSeconds(PermanentExpeditionPolicy.DurationSeconds)),
            CancellationToken.None);

        var assets = await ReadAssetsAsync(scope.ConnectionString, player.UserId);
        Assert.Equal(400, assets.OrdinaryCoin);
        Assert.Equal(2, Assert.Single(assets.Items).Amount);
        Assert.Equal(6, await CountExpeditionLedgerRowsAsync(scope.ConnectionString, player.UserId));
    }

    [Fact]
    public async Task LocalPostgresCompatibilityClockAnchorSurvivesStoreReconstruction()
    {
        await using var scope = await PostgresScope.CreateAsync();
        var firstFallback = new DateTimeOffset(
            2030,
            5,
            6,
            3,
            0,
            0,
            TimeSpan.Zero);
        var firstStore = new PostgresCompatibilityClockAnchorStore(scope.Configuration);
        await firstStore.InitializeAsync(CancellationToken.None);
        var first = await firstStore.GetOrCreateAsync(
            firstFallback,
            CancellationToken.None);

        var rebuiltStore = new PostgresCompatibilityClockAnchorStore(scope.Configuration);
        var second = await rebuiltStore.GetOrCreateAsync(
            firstFallback.AddHours(1),
            CancellationToken.None);

        Assert.Equal(firstFallback, first);
        Assert.Equal(first, second);
    }

    [Fact]
    public async Task LocalPostgresCompatibilityClockKeepsResolverTimeAcrossReconstruction()
    {
        await using var scope = await PostgresScope.CreateAsync();
        var clock = new ManualTimeProvider(
            new DateTimeOffset(2030, 5, 6, 3, 0, 0, TimeSpan.Zero));
        var catalog = RecoveredEventCatalog.LoadFromContentRoot(
            Path.Combine(AppContext.BaseDirectory, "Content"));
        var eventNativeCombatDependencies = EventNativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
            AppContext.BaseDirectory,
            catalog);
        var releases = new InMemoryEventReleaseStore(catalog, eventNativeCombatDependencies);
        var eventOptions = Options.Create(new EventOptions());
        var lostFlagOptions = Options.Create(new LostFlagOptions());

        var firstAnchor = new PostgresCompatibilityClockAnchorStore(scope.Configuration);
        await firstAnchor.InitializeAsync(CancellationToken.None);
        var firstResolver = new EventCompatibilityTimeResolver(
            releases,
            catalog,
            eventOptions,
            lostFlagOptions,
            clock,
            clockAnchorStore: firstAnchor);
        var before = await firstResolver.ResolveAsync(CancellationToken.None);

        clock.Advance(TimeSpan.FromHours(1));
        var rebuiltAnchor = new PostgresCompatibilityClockAnchorStore(scope.Configuration);
        await rebuiltAnchor.InitializeAsync(CancellationToken.None);
        var rebuiltResolver = new EventCompatibilityTimeResolver(
            releases,
            catalog,
            eventOptions,
            lostFlagOptions,
            clock,
            clockAnchorStore: rebuiltAnchor);
        var after = await rebuiltResolver.ResolveAsync(CancellationToken.None);

        Assert.Equal(TimeSpan.FromHours(1), after.ServerTime - before.ServerTime);
        Assert.Equal(
            lostFlagOptions.Value.CompatibilityServerTime.AddHours(1),
            after.ServerTime);
    }

    [Fact]
    public async Task LocalPostgresConcurrentFinishSettlesOneRewardAndReplaysTheStoredResponse()
    {
        await using var scope = await PostgresScope.CreateAsync();
        var player = await scope.PlayerStore.GetOrCreatePendingAsync(
            $"expedition-concurrent-pg-{Guid.NewGuid():N}",
            CancellationToken.None);
        var acceptedAt = new DateTimeOffset(2030, 5, 7, 12, 0, 0, TimeSpan.Zero);
        await scope.Store.AcceptAsync(
            CreateAcceptCommand(player.UserId, "accept-concurrent", acceptedAt),
            CancellationToken.None);
        var finish = CreateFinishCommand(
            player.UserId,
            "finish-concurrent",
            acceptedAt.AddSeconds(PermanentExpeditionPolicy.DurationSeconds));

        var results = await Task.WhenAll(
            scope.Store.FinishAsync(finish, CancellationToken.None),
            scope.Store.FinishAsync(finish, CancellationToken.None));

        Assert.Single(results, result => !result.Replayed);
        Assert.Single(results, result => result.Replayed);
        Assert.Equal(results[0].ResponseJson, results[1].ResponseJson);
        var assets = await ReadAssetsAsync(scope.ConnectionString, player.UserId);
        Assert.Equal(200, assets.OrdinaryCoin);
        Assert.Equal(1, Assert.Single(assets.Items).Amount);
        Assert.Equal(3, await CountExpeditionLedgerRowsAsync(scope.ConnectionString, player.UserId));
    }

    [Fact]
    public async Task LocalPostgresCheckExpiredPersistsClaimableStateAcrossStoreReconstruction()
    {
        await using var scope = await PostgresScope.CreateAsync();
        var player = await scope.PlayerStore.GetOrCreatePendingAsync(
            $"expedition-expiry-pg-{Guid.NewGuid():N}",
            CancellationToken.None);
        var acceptedAt = new DateTimeOffset(2030, 5, 8, 12, 0, 0, TimeSpan.Zero);
        var accepted = await scope.Store.AcceptAsync(
            CreateAcceptCommand(player.UserId, "accept-expiry", acceptedAt),
            CancellationToken.None);

        var expired = await scope.Store.CheckExpiredAsync(
            player.UserId,
            accepted.State.EndAtUtc,
            CancellationToken.None);
        Assert.NotNull(expired);
        Assert.Equal(ExpeditionLifecycleStatus.Claimable, expired!.Status);
        Assert.False(expired.IsExpired);

        var reloadedAssets = new PostgresPlayerAssetStore(scope.Configuration);
        await reloadedAssets.InitializeAsync(CancellationToken.None);
        var reloaded = new PostgresExpeditionStore(scope.Configuration, reloadedAssets);
        await reloaded.InitializeAsync(CancellationToken.None);
        var restored = await reloaded.GetAsync(
            player.UserId,
            accepted.State.EndAtUtc.AddSeconds(1),
            CancellationToken.None);

        Assert.NotNull(restored);
        Assert.Equal(ExpeditionLifecycleStatus.Claimable, restored!.Status);
        Assert.False(restored.IsExpired);
        Assert.Equal(accepted.State.EndAtUtc, restored.EndAtUtc);
        Assert.Equal(0, await CountExpeditionLedgerRowsAsync(scope.ConnectionString, player.UserId));
    }

    [Fact]
    public async Task InMemoryFinishRejectsAnotherRewardRevisionWithoutSettling()
    {
        var assets = new InMemoryBattleSettlementStore();
        var store = new InMemoryExpeditionStore(assets);
        var acceptedAt = DateTimeOffset.UtcNow;
        await store.AcceptAsync(
            CreateAcceptCommand(801, "accept-revision", acceptedAt),
            CancellationToken.None);

        var exception = await Assert.ThrowsAsync<ExpeditionStateException>(
            () => store.FinishAsync(
                CreateFinishCommand(
                    801,
                    "finish-revision",
                    acceptedAt.AddSeconds(PermanentExpeditionPolicy.DurationSeconds),
                    "another-reward-revision"),
                CancellationToken.None));

        Assert.Equal("expedition_reward_revision_unavailable", exception.Code);
        var state = await store.GetAsync(
            801,
            acceptedAt.AddSeconds(PermanentExpeditionPolicy.DurationSeconds),
            CancellationToken.None);
        Assert.NotNull(state);
        Assert.Equal(ExpeditionLifecycleStatus.Claimable, state!.Status);
        Assert.False(state.IsExpired);
        Assert.Equal(0, (await assets.GetAssetsAsync(801, CancellationToken.None)).OrdinaryCoin);
        Assert.Empty(await assets.ListAssetLedgerAsync(801, CancellationToken.None));
    }

    [Fact]
    public async Task LocalPostgresUnboundLegacyRunFailsClosedBeforeSettlement()
    {
        await using var scope = await PostgresScope.CreateAsync();
        var player = await scope.PlayerStore.GetOrCreatePendingAsync(
            $"expedition-pg-unbound-{Guid.NewGuid():N}",
            CancellationToken.None);
        var acceptedAt = new DateTimeOffset(2030, 5, 9, 12, 0, 0, TimeSpan.Zero);
        await scope.Store.AcceptAsync(
            CreateAcceptCommand(player.UserId, "accept-unbound", acceptedAt),
            CancellationToken.None);

        await using (var connection = new NpgsqlConnection(scope.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "UPDATE player_expeditions SET reward_revision = NULL WHERE user_id = @user_id;",
                connection);
            command.Parameters.AddWithValue("user_id", player.UserId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        var exception = await Assert.ThrowsAsync<ExpeditionStateException>(
            () => scope.Store.FinishAsync(
                CreateFinishCommand(
                    player.UserId,
                    "finish-unbound",
                    acceptedAt.AddSeconds(PermanentExpeditionPolicy.DurationSeconds)),
                CancellationToken.None));

        Assert.Equal("expedition_reward_revision_unavailable", exception.Code);
        var restored = await scope.Store.GetAsync(
            player.UserId,
            acceptedAt.AddSeconds(PermanentExpeditionPolicy.DurationSeconds),
            CancellationToken.None);
        Assert.NotNull(restored);
        Assert.Equal(ExpeditionLifecycleStatus.Claimable, restored!.Status);
        Assert.Null(restored.RewardRevision);
        Assert.Equal(0, await CountExpeditionLedgerRowsAsync(scope.ConnectionString, player.UserId));
    }

    [Fact]
    public async Task LocalPostgresFinishRejectsAnotherRewardRevisionWithoutSettling()
    {
        await using var scope = await PostgresScope.CreateAsync();
        var player = await scope.PlayerStore.GetOrCreatePendingAsync(
            $"expedition-pg-mismatch-{Guid.NewGuid():N}",
            CancellationToken.None);
        var acceptedAt = new DateTimeOffset(2030, 5, 10, 12, 0, 0, TimeSpan.Zero);
        await scope.Store.AcceptAsync(
            CreateAcceptCommand(player.UserId, "accept-mismatch", acceptedAt),
            CancellationToken.None);

        var exception = await Assert.ThrowsAsync<ExpeditionStateException>(
            () => scope.Store.FinishAsync(
                CreateFinishCommand(
                    player.UserId,
                    "finish-mismatch",
                    acceptedAt.AddSeconds(PermanentExpeditionPolicy.DurationSeconds),
                    "another-reward-revision"),
                CancellationToken.None));

        Assert.Equal("expedition_reward_revision_unavailable", exception.Code);
        var state = await scope.Store.GetAsync(
            player.UserId,
            acceptedAt.AddSeconds(PermanentExpeditionPolicy.DurationSeconds),
            CancellationToken.None);
        Assert.NotNull(state);
        Assert.Equal(ExpeditionLifecycleStatus.Claimable, state!.Status);
        Assert.Equal(RewardReleaseCatalog.Revision, state.RewardRevision);
        Assert.Equal(0, await CountExpeditionLedgerRowsAsync(scope.ConnectionString, player.UserId));
    }

    private static ExpeditionAcceptCommand CreateAcceptCommand(
        long userId,
        string fingerprint,
        DateTimeOffset acceptedAtUtc) =>
        new(
            userId,
            userId,
            1,
            "[{\"deck_id\":\"1\",\"positions\":[]}]",
            fingerprint,
            RewardReleaseCatalog.Revision,
            acceptedAtUtc);

    private static ExpeditionFinishCommand CreateFinishCommand(
        long userId,
        string fingerprint,
        DateTimeOffset finishedAtUtc,
        string? rewardRevision = null) =>
        new(
            userId,
            userId,
            fingerprint,
            rewardRevision ?? RewardReleaseCatalog.Revision,
            finishedAtUtc,
            outcome => JsonSerializer.Serialize(
                new
                {
                    before_coin = outcome.BeforeAssets.OrdinaryCoin,
                    after_coin = outcome.AfterAssets.OrdinaryCoin,
                    run_id = outcome.State.RunId
                }));

    private static async Task<int> CountExpeditionLedgerRowsAsync(
        string connectionString,
        long userId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id AND source_kind = 'expedition';",
            connection);
        command.Parameters.AddWithValue("user_id", userId);
        return checked(Convert.ToInt32(await command.ExecuteScalarAsync()));
    }

    private static async Task<PlayerAssetBalances> ReadAssetsAsync(
        string connectionString,
        long userId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT assortment_type, asset_id, amount FROM player_asset_balances WHERE user_id = @user_id ORDER BY assortment_type, asset_id;",
            connection);
        command.Parameters.AddWithValue("user_id", userId);
        await using var reader = await command.ExecuteReaderAsync();
        long ordinaryCoin = 0;
        var items = new List<PlayerAssetItemBalance>();
        while (await reader.ReadAsync())
        {
            if (reader.GetInt32(0) == FirstNormalStageSettlementPolicy.OrdinaryCoinAssortmentType &&
                reader.GetInt64(1) == 0)
            {
                ordinaryCoin = reader.GetInt64(2);
            }
            else if (reader.GetInt32(0) == FirstNormalStageSettlementPolicy.ItemAssortmentType)
            {
                items.Add(new PlayerAssetItemBalance(reader.GetInt64(1), reader.GetInt64(2)));
            }
        }

        return new PlayerAssetBalances(0, ordinaryCoin, 0, items);
    }

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset current = utcNow;

        public override DateTimeOffset GetUtcNow() => current;

        public void Advance(TimeSpan elapsed) => current = current.Add(elapsed);
    }

    private sealed class PostgresScope : IAsyncDisposable
    {
        private PostgresScope(
            string schemaName,
            string schemaConnectionString,
            string connectionString,
            IConfiguration configuration,
            PostgresPlayerStore playerStore,
            PostgresPlayerAssetStore assetStore,
            PostgresExpeditionStore store)
        {
            this.schemaName = schemaName;
            this.schemaConnectionString = schemaConnectionString;
            ConnectionString = connectionString;
            Configuration = configuration;
            PlayerStore = playerStore;
            AssetStore = assetStore;
            Store = store;
        }

        private readonly string schemaName;
        private readonly string schemaConnectionString;

        public string ConnectionString { get; }

        public IConfiguration Configuration { get; }

        public PostgresPlayerStore PlayerStore { get; }

        public PostgresPlayerAssetStore AssetStore { get; }

        public PostgresExpeditionStore Store { get; }

        public static async Task<PostgresScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_expedition_test_{Guid.NewGuid():N}";
            await using (var connection = new NpgsqlConnection(schemaConnectionString))
            {
                await connection.OpenAsync();
                await using var createSchema = new NpgsqlCommand(
                    $"CREATE SCHEMA \"{schemaName}\";",
                    connection);
                await createSchema.ExecuteNonQueryAsync();
            }

            var connectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
            {
                SearchPath = schemaName
            }.ConnectionString;
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:LostFlag"] = connectionString
                    })
                .Build();
            await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
            var playerStore = new PostgresPlayerStore(configuration);
            await playerStore.InitializeAsync(CancellationToken.None);
            var assetStore = new PostgresPlayerAssetStore(configuration);
            await assetStore.InitializeAsync(CancellationToken.None);
            var store = new PostgresExpeditionStore(configuration, assetStore);
            await store.InitializeAsync(CancellationToken.None);
            return new PostgresScope(
                schemaName,
                schemaConnectionString,
                connectionString,
                configuration,
                playerStore,
                assetStore,
                store);
        }

        public async ValueTask DisposeAsync()
        {
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using var dropSchema = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;",
                connection);
            await dropSchema.ExecuteNonQueryAsync();
        }
    }
}
