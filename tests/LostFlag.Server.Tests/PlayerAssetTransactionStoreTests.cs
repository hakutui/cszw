using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PlayerAssetTransactionStoreTests
{
    [Fact]
    public async Task InMemoryInventoryFactoryIsAtomicAndReplaysItsSavedSnapshot() =>
        await VerifyInventoryFactoryAsync(new InMemoryBattleSettlementStore(), 1001);

    [Fact]
    public async Task PostgresInventoryFactoryIsAtomicAndReplaysItsSavedSnapshot()
    {
        await using var scope = await PostgresAssetScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await VerifyInventoryFactoryAsync(scope.Store, player.UserId);
    }

    private static async Task VerifyInventoryFactoryAsync(IPlayerAssetTransactionStore store, long userId)
    {
        var calls = 0;
        var command = new PlayerAssetTransactionCommand(userId, "inventory-factory", "inventory-factory",
            "inventory_test", 1, [new(2201, 4000601, 3)], "{}", DateTimeOffset.UtcNow)
        {
            ResponseFactory = after =>
            {
                calls++;
                return new System.Text.Json.Nodes.JsonObject
                {
                    ["user_items"] = LostFlag.Server.Application.PlayerProtocolProjection.BuildUserItems(after)
                }.ToJsonString();
            }
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.TransactAsync(command with
        {
            ResponseFactory = _ => throw new InvalidOperationException("response failed")
        }, CancellationToken.None));
        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() => store.TransactAsync(command with
        {
            ResponseFactory = _ => "invalid JSON"
        }, CancellationToken.None));
        Assert.DoesNotContain((await store.GetAssetsAsync(userId, CancellationToken.None)).Items,
            item => item.ItemId == 4000601);
        var completed = await store.TransactAsync(command, CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, completed.Status);
        var body = System.Text.Json.Nodes.JsonNode.Parse(completed.ResponseJson!)!;
        Assert.Equal("3", body["user_items"]![0]!["item_num"]!.GetValue<string>());
        await store.TransactAsync(command with
        {
            OperationKey = "inventory-later", RequestFingerprint = "inventory-later",
            Mutations = [new(2201, 4000601, 2)], ResponseFactory = null
        }, CancellationToken.None);
        var replay = await store.TransactAsync(command with
        {
            ResponseFactory = _ => throw new InvalidOperationException("replay must not regenerate")
        }, CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Replayed, replay.Status);
        Assert.Equal(completed.ResponseJson, replay.ResponseJson);
        Assert.Equal(1, calls);
        Assert.Equal(5, Assert.Single((await store.GetAssetsAsync(userId, CancellationToken.None)).Items,
            item => item.ItemId == 4000601).Amount);
    }

    [Fact]
    public void ActivityStoryRewardRequiresThePublishedSwordSlaveFirstEpisode()
    {
        var now = DateTimeOffset.UtcNow;

        Assert.NotNull(ActivityStoryRewardPolicy.CreateFirstEpisodeReward(
            1001,
            ActivityStoryRewardPolicy.FirstSwordSlaveEpisodeId,
            ActivityStoryRewardPolicy.SwordSlaveEventGroupId,
            activeEpisodePublished: true,
            now));
        Assert.Null(ActivityStoryRewardPolicy.CreateFirstEpisodeReward(
            1001,
            ActivityStoryRewardPolicy.FirstSwordSlaveEpisodeId,
            ActivityStoryRewardPolicy.SwordSlaveEventGroupId,
            activeEpisodePublished: false,
            now));
        Assert.Null(ActivityStoryRewardPolicy.CreateFirstEpisodeReward(
            1001,
            ActivityStoryRewardPolicy.FirstSwordSlaveEpisodeId,
            activeEventGroupId: 3,
            activeEpisodePublished: true,
            now));
        Assert.Null(ActivityStoryRewardPolicy.CreateFirstEpisodeReward(
            1001,
            ActivityStoryRewardPolicy.FirstSwordSlaveEpisodeId + 1,
            ActivityStoryRewardPolicy.SwordSlaveEventGroupId,
            activeEpisodePublished: true,
            now));
    }

    [Fact]
    public async Task InMemoryTransactionStoresSnapshotsAndRejectsReplayConflicts()
    {
        var store = new InMemoryBattleSettlementStore();
        var command = FreeCoinCommand(1001, "story:30010001", 50);

        var completed = await store.TransactAsync(command, CancellationToken.None);
        var replay = await store.TransactAsync(command, CancellationToken.None);
        var conflict = await store.TransactAsync(
            command with { RequestFingerprint = "different-request" },
            CancellationToken.None);

        Assert.Equal(PlayerAssetTransactionStatus.Completed, completed.Status);
        Assert.Equal(PlayerAssetTransactionStatus.Replayed, replay.Status);
        Assert.Equal(PlayerAssetTransactionStatus.Conflict, conflict.Status);
        Assert.Equal(0, completed.BeforeAssets.FreeCoin);
        Assert.Equal(50, completed.AfterAssets.FreeCoin);
        Assert.Equal(completed.AfterAssets, replay.AfterAssets);
        Assert.Null(conflict.ResponseJson);
        Assert.Equal(
            50,
            (await store.GetAssetsAsync(1001, CancellationToken.None)).FreeCoin);
        Assert.Single(
            await store.ListAssetLedgerAsync(1001, CancellationToken.None),
            entry => entry.SourceKind == "story_episode_reward");
    }

    [Fact]
    public async Task InMemoryTransactionSupportsAtomicDebitAndInsufficientBalance()
    {
        var store = new InMemoryBattleSettlementStore();
        await store.TransactAsync(
            FreeCoinCommand(1001, "grant", 50),
            CancellationToken.None);

        var debit = await store.TransactAsync(
            FreeCoinCommand(1001, "debit", -20),
            CancellationToken.None);
        var insufficient = await store.TransactAsync(
            FreeCoinCommand(1001, "overdraw", -31),
            CancellationToken.None);

        Assert.Equal(PlayerAssetTransactionStatus.Completed, debit.Status);
        Assert.Equal(30, debit.AfterAssets.FreeCoin);
        Assert.Equal(PlayerAssetTransactionStatus.InsufficientBalance, insufficient.Status);
        Assert.Equal(30, insufficient.AfterAssets.FreeCoin);
        Assert.Equal(
            2,
            (await store.ListAssetLedgerAsync(1001, CancellationToken.None)).Count);
    }

    [Fact]
    public async Task PostgresConcurrentReplayCommitsOnceAndSurvivesStoreRestart()
    {
        await using var scope = await PostgresAssetScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var command = FreeCoinCommand(player.UserId, "story:30010001", 50);

        var attempts = await Task.WhenAll(
            Enumerable.Range(0, 8)
                .Select(_ => scope.Store.TransactAsync(command, CancellationToken.None)));

        Assert.Single(
            attempts,
            result => result.Status == PlayerAssetTransactionStatus.Completed);
        Assert.Equal(
            7,
            attempts.Count(result => result.Status == PlayerAssetTransactionStatus.Replayed));

        var reloaded = new PostgresPlayerAssetStore(scope.Configuration);
        await reloaded.InitializeAsync(CancellationToken.None);
        var replay = await reloaded.TransactAsync(command, CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Replayed, replay.Status);
        Assert.Equal(50, replay.AfterAssets.FreeCoin);
        var debit = await reloaded.TransactAsync(
            FreeCoinCommand(player.UserId, "normal-gacha-cost", -20),
            CancellationToken.None);
        var insufficient = await reloaded.TransactAsync(
            FreeCoinCommand(player.UserId, "normal-gacha-overdraw", -31),
            CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, debit.Status);
        Assert.Equal(30, debit.AfterAssets.FreeCoin);
        Assert.Equal(PlayerAssetTransactionStatus.InsufficientBalance, insufficient.Status);
        Assert.Equal(30, insufficient.AfterAssets.FreeCoin);
        Assert.Equal(
            30,
            (await reloaded.GetAssetsAsync(player.UserId, CancellationToken.None)).FreeCoin);
        Assert.Equal(
            2,
            await scope.ScalarAsync(
                "SELECT COUNT(*)::integer FROM player_asset_transactions WHERE user_id = @user_id;",
                player.UserId));
        Assert.Equal(
            2,
            await scope.ScalarAsync(
                "SELECT COUNT(*)::integer FROM player_asset_ledger WHERE user_id = @user_id;",
                player.UserId));
    }

    [Fact]
    public void GrowthEquipmentMutationsAllowDebitsButRejectNegativeAndOverflowBalances()
    {
        var atLimit = new PlayerAssetBalances(0, 0, 0, [])
        {
            GrowthEquipments = [new PlayerAssetGrowthEquipmentBalance(12_001, int.MaxValue)]
        };

        Assert.Throws<InvalidOperationException>(() => PlayerAssetPolicy.ApplyMutations(
            atLimit,
            [new PlayerAssetMutation(PlayerAssetPolicy.GrowthEquipmentAssortmentType, 12_001, 1)]));
        Assert.Throws<InvalidOperationException>(() => PlayerAssetPolicy.ApplyMutations(
            PlayerAssetBalances.Empty,
            [new PlayerAssetMutation(PlayerAssetPolicy.GrowthEquipmentAssortmentType, 12_001, -1)]));
    }

    [Fact]
    public async Task InMemoryGrowthEquipmentTransactionRetainsZeroBalanceAcrossOtherMutations()
    {
        var store = new InMemoryBattleSettlementStore();
        await store.TransactAsync(
            GrowthEquipmentCommand(1001, "growth-grant", 13_001, 2),
            CancellationToken.None);

        var debit = await store.TransactAsync(
            GrowthEquipmentCommand(1001, "growth-debit", 13_001, -2),
            CancellationToken.None);
        await store.TransactAsync(
            FreeCoinCommand(1001, "free-coin-grant", 50),
            CancellationToken.None);

        Assert.Equal(PlayerAssetTransactionStatus.Completed, debit.Status);
        Assert.Equal(
            [new PlayerAssetGrowthEquipmentBalance(13_001, 0)],
            debit.AfterAssets.GrowthEquipments);
        Assert.Equal(
            [new PlayerAssetGrowthEquipmentBalance(13_001, 0)],
            (await store.GetAssetsAsync(1001, CancellationToken.None)).GrowthEquipments);
    }

    [Fact]
    public async Task PostgresGrowthEquipmentTransactionGrantsApprovedStack()
    {
        await using var scope = await PostgresAssetScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();

        var completed = await scope.Store.TransactAsync(
            GrowthEquipmentCommand(player.UserId, "growth-grant", 33_001, 3),
            CancellationToken.None);

        Assert.Equal(PlayerAssetTransactionStatus.Completed, completed.Status);
        Assert.Equal(
            [new PlayerAssetGrowthEquipmentBalance(33_001, 3)],
            completed.AfterAssets.GrowthEquipments);
        Assert.Equal(
            [new PlayerAssetGrowthEquipmentBalance(33_001, 3)],
            (await scope.Store.GetAssetsAsync(player.UserId, CancellationToken.None)).GrowthEquipments);
    }

    [Fact]
    public async Task PostgresGrowthEquipmentTransactionDebitsToZeroAndRetainsClearBalance()
    {
        await using var scope = await PostgresAssetScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.Store.TransactAsync(
            GrowthEquipmentCommand(player.UserId, "growth-grant", 13_001, 2),
            CancellationToken.None);

        var debit = await scope.Store.TransactAsync(
            GrowthEquipmentCommand(player.UserId, "growth-debit", 13_001, -2),
            CancellationToken.None);

        Assert.Equal(PlayerAssetTransactionStatus.Completed, debit.Status);
        Assert.Equal(
            [new PlayerAssetGrowthEquipmentBalance(13_001, 0)],
            debit.AfterAssets.GrowthEquipments);
        Assert.Equal(
            [new PlayerAssetGrowthEquipmentBalance(13_001, 0)],
            (await scope.Store.GetAssetsAsync(player.UserId, CancellationToken.None)).GrowthEquipments);
        Assert.Equal(
            1,
            await scope.ScalarAsync(
                """
                SELECT COUNT(*)::integer
                FROM player_asset_balances
                WHERE user_id = @user_id
                  AND assortment_type = 2501
                  AND asset_id = 13001
                  AND amount = 0;
                """,
                player.UserId));
    }

    [Fact]
    public async Task PostgresGrowthEquipmentTransactionReplaysIdempotently()
    {
        await using var scope = await PostgresAssetScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var command = GrowthEquipmentCommand(player.UserId, "growth-replay", 23_001, 4);

        var completed = await scope.Store.TransactAsync(command, CancellationToken.None);
        var replayed = await scope.Store.TransactAsync(command, CancellationToken.None);

        Assert.Equal(PlayerAssetTransactionStatus.Completed, completed.Status);
        Assert.Equal(PlayerAssetTransactionStatus.Replayed, replayed.Status);
        Assert.Equal(completed.AfterAssets.SkillPoints, replayed.AfterAssets.SkillPoints);
        Assert.Equal(completed.AfterAssets.OrdinaryCoin, replayed.AfterAssets.OrdinaryCoin);
        Assert.Equal(completed.AfterAssets.FreeCoin, replayed.AfterAssets.FreeCoin);
        Assert.Equal(completed.AfterAssets.Items, replayed.AfterAssets.Items);
        Assert.Equal(
            completed.AfterAssets.GrowthEquipments,
            replayed.AfterAssets.GrowthEquipments);
        Assert.Equal(
            1,
            await scope.ScalarAsync(
                "SELECT COUNT(*)::integer FROM player_asset_ledger WHERE user_id = @user_id;",
                player.UserId));
    }

    [Fact]
    public async Task PostgresGrowthEquipmentTransactionRebuildsBalancesAndReadsLegacySnapshots()
    {
        await using var scope = await PostgresAssetScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var command = GrowthEquipmentCommand(player.UserId, "growth-rebuild", 32_001, 5);
        await scope.Store.TransactAsync(command, CancellationToken.None);
        await scope.ExecuteAsync(
            """
            UPDATE player_asset_transactions
            SET before_assets_json = '{"SkillPoints":0,"OrdinaryCoin":0,"FreeCoin":0,"Items":[]}',
                after_assets_json = '{"SkillPoints":0,"OrdinaryCoin":0,"FreeCoin":0,"Items":[]}'
            WHERE user_id = @user_id AND operation_key = 'growth-rebuild';
            """,
            player.UserId);

        var reloaded = new PostgresPlayerAssetStore(scope.Configuration);
        await reloaded.InitializeAsync(CancellationToken.None);
        var replayed = await reloaded.TransactAsync(command, CancellationToken.None);

        Assert.Equal(PlayerAssetTransactionStatus.Replayed, replayed.Status);
        Assert.Empty(replayed.BeforeAssets.GrowthEquipments);
        Assert.Empty(replayed.AfterAssets.GrowthEquipments);
        Assert.Equal(
            [new PlayerAssetGrowthEquipmentBalance(32_001, 5)],
            (await reloaded.GetAssetsAsync(player.UserId, CancellationToken.None)).GrowthEquipments);
    }

    [Fact]
    public async Task PostgresGrowthEquipmentTransactionRejectsOrdinaryEquipmentId()
    {
        await using var scope = await PostgresAssetScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => scope.Store.TransactAsync(
            GrowthEquipmentCommand(player.UserId, "growth-ordinary-equipment", 11_001, 1),
            CancellationToken.None));

        Assert.Equal(
            0,
            await scope.ScalarAsync(
                "SELECT COUNT(*)::integer FROM player_asset_ledger WHERE user_id = @user_id;",
                player.UserId));
    }

    [Fact]
    public async Task PostgresStoryCompletionCommitsProgressRewardAndReplayTogether()
    {
        await using var scope = await PostgresAssetScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var story = await scope.CreateStoryStoreAsync();
        var command = ActivityStoryRewardPolicy.CreateFirstEpisodeReward(
            player.UserId,
            ActivityStoryRewardPolicy.FirstSwordSlaveEpisodeId,
            ActivityStoryRewardPolicy.SwordSlaveEventGroupId,
            activeEpisodePublished: true,
            DateTimeOffset.UtcNow)!;

        var completed = await story.CompleteEpisodeAsync(
            player.UserId,
            ActivityStoryRewardPolicy.FirstSwordSlaveEpisodeId,
            checkpoint: 1,
            command,
            CancellationToken.None);
        var replay = await story.CompleteEpisodeAsync(
            player.UserId,
            ActivityStoryRewardPolicy.FirstSwordSlaveEpisodeId,
            checkpoint: 1,
            command,
            CancellationToken.None);

        Assert.True(completed.IsCompleted);
        Assert.True(replay.IsCompleted);
        Assert.Equal(
            ActivityStoryRewardPolicy.FirstEpisodeRewardAmount,
            (await scope.Store.GetAssetsAsync(player.UserId, CancellationToken.None)).FreeCoin);
        Assert.Equal(
            1,
            await scope.ScalarAsync(
                "SELECT COUNT(*)::integer FROM player_asset_transactions WHERE user_id = @user_id;",
                player.UserId));
        Assert.Equal(
            1,
            await scope.ScalarAsync(
                "SELECT COUNT(*)::integer FROM player_asset_ledger WHERE user_id = @user_id;",
                player.UserId));
    }

    [Fact]
    public async Task PostgresStoryCompletionRollsBackRewardWhenProgressCannotBeStored()
    {
        await using var scope = await PostgresAssetScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var story = await scope.CreateStoryStoreAsync();
        await scope.DeleteStoryEpisodeAsync(
            ActivityStoryRewardPolicy.FirstSwordSlaveEpisodeId);
        var command = ActivityStoryRewardPolicy.CreateFirstEpisodeReward(
            player.UserId,
            ActivityStoryRewardPolicy.FirstSwordSlaveEpisodeId,
            ActivityStoryRewardPolicy.SwordSlaveEventGroupId,
            activeEpisodePublished: true,
            DateTimeOffset.UtcNow)!;

        await Assert.ThrowsAsync<PostgresException>(() => story.CompleteEpisodeAsync(
            player.UserId,
            ActivityStoryRewardPolicy.FirstSwordSlaveEpisodeId,
            checkpoint: 1,
            command,
            CancellationToken.None));

        Assert.Equal(
            0,
            (await scope.Store.GetAssetsAsync(player.UserId, CancellationToken.None)).FreeCoin);
        Assert.Equal(
            0,
            await scope.ScalarAsync(
                "SELECT COUNT(*)::integer FROM player_asset_transactions WHERE user_id = @user_id;",
                player.UserId));
        Assert.Equal(
            0,
            await scope.ScalarAsync(
                "SELECT COUNT(*)::integer FROM player_asset_ledger WHERE user_id = @user_id;",
                player.UserId));
    }

    private static PlayerAssetTransactionCommand FreeCoinCommand(
        long userId,
        string operationKey,
        long delta) =>
        new(
            userId,
            operationKey,
            $"request:{operationKey}",
            "story_episode_reward",
            ActivityStoryRewardPolicy.FirstSwordSlaveEpisodeId,
            [new PlayerAssetMutation(
                ActivityStoryRewardPolicy.FreeCoinAssortmentType,
                ActivityStoryRewardPolicy.FreeCoinAssetId,
                delta)],
            "{\"result\":\"stored\"}",
            DateTimeOffset.UtcNow);

    private static PlayerAssetTransactionCommand GrowthEquipmentCommand(
        long userId,
        string operationKey,
        int equipmentId,
        long delta) =>
        new(
            userId,
            operationKey,
            $"request:{operationKey}",
            "growth_equipment_test",
            equipmentId,
            [new PlayerAssetMutation(
                PlayerAssetPolicy.GrowthEquipmentAssortmentType,
                equipmentId,
                delta)],
            "{\"result\":\"stored\"}",
            DateTimeOffset.UtcNow);

    private sealed class PostgresAssetScope : IAsyncDisposable
    {
        private readonly string schemaName;
        private readonly string schemaConnectionString;

        private PostgresAssetScope(
            string schemaName,
            string schemaConnectionString,
            IConfiguration configuration,
            PostgresPlayerStore players,
            PostgresPlayerAssetStore store)
        {
            this.schemaName = schemaName;
            this.schemaConnectionString = schemaConnectionString;
            Configuration = configuration;
            Players = players;
            Store = store;
        }

        public IConfiguration Configuration { get; }

        public PostgresPlayerStore Players { get; }

        public PostgresPlayerAssetStore Store { get; }

        public static async Task<PostgresAssetScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_asset_tx_{Guid.NewGuid():N}";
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
                SearchPath = schemaName
            }.ConnectionString;
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:LostFlag"] = connectionString
                })
                .Build();
            await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
            var players = new PostgresPlayerStore(configuration);
            await players.InitializeAsync(CancellationToken.None);
            var store = new PostgresPlayerAssetStore(configuration);
            await store.InitializeAsync(CancellationToken.None);
            return new PostgresAssetScope(
                schemaName,
                schemaConnectionString,
                configuration,
                players,
                store);
        }

        public async Task<PlayerRecord> CreatePlayerAsync()
        {
            var pending = await Players.GetOrCreatePendingAsync(
                $"asset-tx-{Guid.NewGuid():N}",
                CancellationToken.None);
            await Players.MarkCreatedAsync(
                pending.UserId,
                pending.AccessToken,
                CancellationToken.None);
            return await Players.LoginAsync(pending.UserId, CancellationToken.None);
        }

        public async Task<PostgresStoryStore> CreateStoryStoreAsync()
        {
            var archive = RecoveredEventStoryArchive.Load(FindEventStoryArchivePath());
            var story = new PostgresStoryStore(
                Configuration,
                Options.Create(new StoryOptions()),
                Options.Create(new EventOptions()),
                archive,
                Store);
            await story.InitializeAsync(CancellationToken.None);
            return story;
        }

        public async Task DeleteStoryEpisodeAsync(int episodeId)
        {
            await using var connection = new NpgsqlConnection(
                Configuration.GetConnectionString("LostFlag"));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "DELETE FROM story_episodes WHERE episode_id = @episode_id;",
                connection);
            command.Parameters.AddWithValue("episode_id", episodeId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        public async Task<int> ScalarAsync(string sql, long userId)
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
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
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
    }

    private static string FindEventStoryArchivePath()
    {
        var repository = Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH");
        if (!string.IsNullOrWhiteSpace(repository))
        {
            var configured = Path.Combine(repository, "src", "LostFlag.Server", "Content", RecoveredEventStoryArchive.FileName);
            if (File.Exists(configured)) return configured;
        }
        foreach (var startingDirectory in new[]
                 {
                     AppContext.BaseDirectory,
                     Directory.GetCurrentDirectory()
                 })
        {
            for (var directory = new DirectoryInfo(startingDirectory);
                 directory is not null;
                 directory = directory.Parent)
            {
                var path = Path.Combine(
                    directory.FullName,
                    "src",
                    "LostFlag.Server",
                    "Content",
                    RecoveredEventStoryArchive.FileName);
                if (File.Exists(path))
                {
                    return path;
                }
            }
        }

        throw new FileNotFoundException(
            $"Could not find {RecoveredEventStoryArchive.FileName}.");
    }
}
