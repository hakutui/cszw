using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresTrainingStoreTests
{
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 10000)]
    [InlineData(true, 10000)]
    public async Task GrowthIsAtomicDurableAndCreditedOnlyOnce(bool legacySnapshot, int bonus)
    {
        await using var scope = await PostgresScope.CreateAsync();
        var user = await scope.CreatePlayerAsync("training-growth");
        await ExecuteAsync(scope.ScopedConnectionString,
            $"INSERT INTO player_units(user_id,unit_id,level,exp) VALUES({user},101,1,0);");
        using var factory = new LostFlagFactory();
        var template = await factory.Services.GetRequiredService<IPlayerStore>()
            .GetOrCreatePendingAsync("growth-template", CancellationToken.None);
        var player = template with { UserId = user, UserRank = 1, UserExp = 0,
            Units = [template.Units.Single(u => u.UnitId == 101)] };
        var catalog = factory.Services.GetRequiredService<BattleGrowthCatalog>();
        var store = new PostgresTrainingStore(scope.Configuration, scope.Assets, catalog);
        var start = StartCommand(user, "training-session", Now, "start", null);
        start = start with { Deck = start.Deck.Select(p => p with { ExperienceBasisPoints = bonus }).ToArray() };
        await store.StartAsync(start, CancellationToken.None);
        if (legacySnapshot)
            await ExecuteAsync(scope.ScopedConnectionString,
                $"UPDATE training_tickets SET reward_snapshot_json=reward_snapshot_json-'UserExperience'-'UnitExperience' WHERE user_id={user};");
        var finish = FinishCommand(user, "training-session", Now.AddMinutes(1), "finish", "growth-finish")
            with { PlayerSnapshot = player, ResponseFactory = o =>
                new JsonObject { ["exp"] = o.Growth?.AfterPlayer.Exp ?? 0 }.ToJsonString() };
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.FinishAsync(
            finish with { ResponseFactory = _ => throw new InvalidOperationException("rollback") }, CancellationToken.None));
        Assert.Equal(0, await scope.ScalarInt64Async($"SELECT user_exp FROM players WHERE user_id={user};"));
        Assert.Equal(0, await scope.ScalarInt64Async($"SELECT COUNT(*) FROM training_reward_ledger WHERE user_id={user};"));
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            new PostgresTrainingStore(scope.Configuration, scope.Assets, catalog).FinishAsync(finish, CancellationToken.None)));
        Assert.Single(results, r => !r.Replayed);
        Assert.Equal(legacySnapshot ? 0 : 660 * (bonus == 0 ? 1 : 2), await scope.ScalarInt64Async($"SELECT user_exp FROM players WHERE user_id={user};"));
        Assert.Equal(legacySnapshot ? 0 : bonus == 0 ? 23 : 47, await scope.ScalarInt64Async($"SELECT exp FROM player_units WHERE user_id={user} AND unit_id=101;"));
        Assert.Equal(legacySnapshot ? 0 : 1, await scope.ScalarInt64Async($"SELECT COUNT(*) FROM player_battle_stamina WHERE user_id={user};"));
        if (legacySnapshot) return;
        Assert.Equal(40, await scope.ScalarInt64Async($"SELECT current_stamina FROM player_battle_stamina WHERE user_id={user};"));
        await ExecuteAsync(scope.ScopedConnectionString,
            $"UPDATE player_battle_stamina SET current_stamina=123 WHERE user_id={user};");
        var skip = SkipCommand(user, Now.AddMinutes(2), "skip", "growth-skip", null)
            with { PlayerSnapshot = player, ResponseFactory = o =>
                new JsonObject { ["exp"] = o.Growth!.AfterPlayer.Exp }.ToJsonString() };
        var skipped = await store.SkipAsync(skip, CancellationToken.None);
        var replay = await new PostgresTrainingStore(scope.Configuration, scope.Assets, catalog).SkipAsync(skip, CancellationToken.None);
        Assert.Equal(skipped.ResponseJson, replay.ResponseJson);
        Assert.Equal(1320 * (bonus == 0 ? 1 : 2), await scope.ScalarInt64Async($"SELECT user_exp FROM players WHERE user_id={user};"));
        Assert.Equal(bonus == 0 ? 47 : 95, await scope.ScalarInt64Async($"SELECT exp FROM player_units WHERE user_id={user} AND unit_id=101;"));
        Assert.Equal(123, await scope.ScalarInt64Async($"SELECT current_stamina FROM player_battle_stamina WHERE user_id={user};"));
    }

    private static readonly DateTimeOffset Now =
        new(2026, 8, 31, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ConcurrentLifecyclePersistsFrozenContentAndReplaysAfterReconstruction()
    {
        await using var scope = await PostgresScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync("training-lifecycle");
        await SeedRecoveryItemsAsync(scope.Assets, userId, 2);
        var release = await scope.ContentReleases.CreateDraftAsync(
            Snapshot("training-lifecycle-release"),
            "training-test",
            Now.AddMinutes(-1),
            CancellationToken.None);
        var first = new PostgresTrainingStore(scope.Configuration, scope.Assets);
        var second = new PostgresTrainingStore(scope.Configuration, scope.Assets);

        var startCommand = StartCommand(
            userId,
            "training-session",
            Now,
            "training-start-401",
            release.RevisionId);
        var starts = await Task.WhenAll(
            Enumerable.Range(0, 6)
                .Select(index => (index % 2 == 0 ? first : second)
                    .StartAsync(startCommand, CancellationToken.None)));

        Assert.Single(starts, result => !result.Replayed);
        Assert.Equal(5, starts.Count(result => result.Replayed));
        Assert.All(starts, result => Assert.Equal(2, result.Status.RemainingCount));
        Assert.Equal(
            TrainingReleaseCatalog.Revision,
            await scope.ScalarTextAsync(
                $"SELECT training_revision FROM training_tickets WHERE user_id = {userId};"));
        Assert.Equal(
            RewardReleaseCatalog.Revision,
            await scope.ScalarTextAsync(
                $"SELECT reward_revision FROM training_tickets WHERE user_id = {userId};"));
        Assert.Equal(
            release.RevisionId.ToString("D"),
            await scope.ScalarTextAsync(
                $"SELECT content_release_revision_id::text FROM training_tickets WHERE user_id = {userId};"));

        var reloadedOne = new PostgresTrainingStore(scope.Configuration);
        var reloadedTwo = new PostgresTrainingStore(scope.Configuration);
        await reloadedOne.InitializeAsync(CancellationToken.None);
        await reloadedTwo.InitializeAsync(CancellationToken.None);
        var finishCommand = FinishCommand(
            userId,
            "training-session",
            Now.AddMinutes(1),
            "training-finish-401",
            "finish-401");
        var finishes = await Task.WhenAll(
            Enumerable.Range(0, 6)
                .Select(index => (index % 2 == 0 ? reloadedOne : reloadedTwo)
                    .FinishAsync(finishCommand, CancellationToken.None)));

        Assert.Single(finishes, result => !result.Replayed);
        Assert.Equal(5, finishes.Count(result => result.Replayed));
        Assert.Single(finishes.Select(result => result.ResponseJson).Distinct(StringComparer.Ordinal));

        var skipCommand = SkipCommand(
            userId,
            Now.AddMinutes(2),
            "training-skip-401",
            "skip-401",
            release.RevisionId);
        var skips = await Task.WhenAll(
            reloadedOne.SkipAsync(skipCommand, CancellationToken.None),
            reloadedTwo.SkipAsync(skipCommand, CancellationToken.None));
        Assert.Single(skips, result => !result.Replayed);
        Assert.Single(skips, result => result.Replayed);
        Assert.Equal(skips[0].ResponseJson, skips[1].ResponseJson);

        var recoveryCommand = RecoveryCommand(
            userId,
            Now.AddMinutes(3),
            "training-recovery-one",
            "recovery-one");
        var recoveries = await Task.WhenAll(
            reloadedOne.RecoverAsync(recoveryCommand, CancellationToken.None),
            reloadedTwo.RecoverAsync(recoveryCommand, CancellationToken.None));
        Assert.Single(recoveries, result => !result.Replayed);
        Assert.Single(recoveries, result => result.Replayed);
        Assert.Equal(recoveries[0].ResponseJson, recoveries[1].ResponseJson);

        var finalStore = new PostgresTrainingStore(scope.Configuration);
        var finalAssets = await scope.Assets.GetAssetsAsync(userId, CancellationToken.None);
        var projection = await finalStore.GetProjectionAsync(
            userId,
            Now.AddMinutes(4),
            CancellationToken.None);

        Assert.Equal(140, finalAssets.SkillPoints);
        // Two drop payouts, plus the native first-clear missions exactly once.
        // Replay and the following skip must not pay those missions again.
        Assert.Equal(10_400 + 5_000, finalAssets.OrdinaryCoin);
        Assert.Equal(20 + 30, finalAssets.FreeCoin);
        Assert.Equal(6, ItemAmount(finalAssets, 3_000_001));
        Assert.Equal(5, ItemAmount(finalAssets, 30_000_006));
        Assert.Equal(1, ItemAmount(finalAssets, TrainingContentCatalog.RecoveryItemId));
        Assert.Equal(2, Assert.Single(projection.Categories).RemainingCount);
        Assert.Equal(
            2,
            Assert.Single(projection.Stages, stage => stage.StageId == 401).ClearCount);
        Assert.Equal(
            3,
            await scope.ScalarInt64Async(
                $"SELECT COUNT(*) FROM training_operations WHERE user_id = {userId};"));
        Assert.Equal(
            8,
            await scope.ScalarInt64Async(
                $"SELECT COUNT(*) FROM training_reward_ledger WHERE user_id = {userId};"));
        Assert.Equal(
            1,
            await scope.ScalarInt64Async(
                $"SELECT COUNT(*) FROM training_tickets WHERE user_id = {userId} AND state = 'completed';"));

        var nextDayRecoveryReplay = await finalStore.RecoverAsync(
            recoveryCommand with { RecoveredAtUtc = Now.AddDays(1) },
            CancellationToken.None);
        Assert.True(nextDayRecoveryReplay.Replayed);
        Assert.Equal(
            1,
            await scope.ScalarInt64Async(
                $"SELECT COUNT(*) FROM player_training_daily_usage WHERE user_id = {userId};"));

        await finalStore.StartAsync(
            StartCommand(
                userId,
                "training-session",
                Now.AddMinutes(5),
                "training-second-start",
                release.RevisionId),
            CancellationToken.None);
        var skipReplayDuringBattle = await finalStore.SkipAsync(
            skipCommand,
            CancellationToken.None);
        Assert.True(skipReplayDuringBattle.Replayed);
        var freshSkip = await Assert.ThrowsAsync<TrainingStateException>(() =>
            finalStore.SkipAsync(
                skipCommand with
                {
                    RequestFingerprint = "training-skip-during-active",
                    OperationId = "skip-during-active"
                },
                CancellationToken.None));
        Assert.Equal("training_battle_already_active", freshSkip.Code);
        Assert.Equal(
            1,
            await scope.ScalarInt64Async(
                $"SELECT COUNT(*) FROM training_tickets WHERE user_id = {userId} AND state = 'active';"));
    }

    [Fact]
    public async Task TokyoResetAndExpiredTicketsSurvivePostgresReload()
    {
        await using var scope = await PostgresScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync("training-reset");
        var store = new PostgresTrainingStore(scope.Configuration, scope.Assets);
        var beforeReset = new DateTimeOffset(2026, 8, 31, 19, 59, 59, TimeSpan.Zero);
        var afterReset = beforeReset.AddSeconds(2);

        var startCommand = StartCommand(
            userId,
            "training-reset-session",
            beforeReset,
            "training-before-reset",
            null);
        var start = await store.StartAsync(
            startCommand,
            CancellationToken.None);
        Assert.Equal(new DateOnly(2026, 8, 31), start.Status.BusinessDate);
        Assert.Equal(2, start.Status.RemainingCount);

        var reloaded = new PostgresTrainingStore(scope.Configuration);
        var resetProjection = await reloaded.GetProjectionAsync(
            userId,
            afterReset,
            CancellationToken.None);
        var resetStatus = Assert.Single(resetProjection.Categories);
        Assert.Equal(new DateOnly(2026, 9, 1), resetStatus.BusinessDate);
        Assert.Equal(3, resetStatus.RemainingCount);

        var replayedStart = await reloaded.StartAsync(
            startCommand with { StartedAtUtc = afterReset },
            CancellationToken.None);
        Assert.True(replayedStart.Replayed);
        Assert.Equal(new DateOnly(2026, 9, 1), replayedStart.Status.BusinessDate);
        Assert.Equal(3, replayedStart.Status.RemainingCount);

        var finish = await reloaded.FinishAsync(
            FinishCommand(
                userId,
                "training-reset-session",
                afterReset,
                "training-after-reset",
                "finish-after-reset"),
            CancellationToken.None);
        Assert.Equal(
            "3",
            JsonNode.Parse(finish.ResponseJson)!["remaining_count"]!.GetValue<string>());

        var expiringUserId = await scope.CreatePlayerAsync("training-expired");
        await reloaded.StartAsync(
            StartCommand(
                expiringUserId,
                "training-expired-session",
                Now,
                "training-expiring-ticket",
                null),
            CancellationToken.None);
        var expired = await Assert.ThrowsAsync<TrainingStateException>(() =>
            new PostgresTrainingStore(scope.Configuration).FinishAsync(
                FinishCommand(
                    expiringUserId,
                    "training-expired-session",
                    Now + TrainingContentCatalog.TicketLifetime,
                    "training-expired-finish",
                    "finish-expired"),
                CancellationToken.None));

        Assert.Equal("training_battle_expired", expired.Code);
        Assert.Equal(
            "expired",
            await scope.ScalarTextAsync(
                $"SELECT state FROM training_tickets WHERE user_id = {expiringUserId};"));

        var skipUserId = await scope.CreatePlayerAsync("training-expired-skip");
        await reloaded.StartAsync(
            StartCommand(
                skipUserId,
                "training-expired-skip-session",
                Now,
                "training-expired-skip-first-start",
                null),
            CancellationToken.None);
        await reloaded.FinishAsync(
            FinishCommand(
                skipUserId,
                "training-expired-skip-session",
                Now.AddMinutes(1),
                "training-expired-skip-first-finish",
                "training-expired-skip-first-operation"),
            CancellationToken.None);
        var activeAt = Now.AddMinutes(2);
        await reloaded.StartAsync(
            StartCommand(
                skipUserId,
                "training-expired-skip-session",
                activeAt,
                "training-expired-skip-active-start",
                null),
            CancellationToken.None);
        var expiredTicketSkip = await reloaded.SkipAsync(
            SkipCommand(
                skipUserId,
                activeAt + TrainingContentCatalog.TicketLifetime,
                "training-expired-skip-fresh",
                "training-expired-skip-fresh-operation",
                null),
            CancellationToken.None);
        Assert.False(expiredTicketSkip.Replayed);
        Assert.Equal(
            1,
            await scope.ScalarInt64Async(
                $"SELECT COUNT(*) FROM training_tickets WHERE user_id = {skipUserId} AND state = 'expired';"));
    }

    [Fact]
    public async Task LegacySkipAndRecoveryReplayAcrossStoreReconstructionOnlyWithinWindow()
    {
        await using var scope = await PostgresScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync("training-legacy-transport");
        await SeedRecoveryItemsAsync(scope.Assets, userId, 3);
        var store = new PostgresTrainingStore(scope.Configuration, scope.Assets);
        await store.StartAsync(
            StartCommand(
                userId,
                "training-legacy-session",
                Now,
                "training-legacy-start",
                null),
            CancellationToken.None);
        await store.FinishAsync(
            FinishCommand(
                userId,
                "training-legacy-session",
                Now.AddMinutes(1),
                "training-legacy-finish",
                "training-legacy-finish-operation"),
            CancellationToken.None);

        var skipAt = Now.AddMinutes(2);
        var concurrentSkips = await Task.WhenAll(
            store.SkipAsync(
                SkipCommand(
                    userId,
                    skipAt,
                    "training-legacy-skip",
                    "training-legacy-skip-one",
                    null,
                    isLegacyOperation: true),
                CancellationToken.None),
            new PostgresTrainingStore(scope.Configuration).SkipAsync(
                SkipCommand(
                    userId,
                    skipAt,
                    "training-legacy-skip",
                    "training-legacy-skip-two",
                    null,
                    isLegacyOperation: true),
                CancellationToken.None));
        var firstSkip = Assert.Single(concurrentSkips, result => !result.Replayed);
        var concurrentSkipReplay = Assert.Single(concurrentSkips, result => result.Replayed);
        Assert.Equal(firstSkip.ResponseJson, concurrentSkipReplay.ResponseJson);
        var boundarySkip = await new PostgresTrainingStore(scope.Configuration).SkipAsync(
            SkipCommand(
                userId,
                skipAt + TrainingOperationPolicy.LegacyReplayWindow,
                "training-legacy-skip",
                "training-legacy-skip-boundary",
                null,
                isLegacyOperation: true),
            CancellationToken.None);
        var freshSkip = await new PostgresTrainingStore(scope.Configuration).SkipAsync(
            SkipCommand(
                userId,
                skipAt + TrainingOperationPolicy.LegacyReplayWindow +
                    TimeSpan.FromMilliseconds(1),
                "training-legacy-skip",
                "training-legacy-skip-three",
                null,
                isLegacyOperation: true),
            CancellationToken.None);
        Assert.True(boundarySkip.Replayed);
        Assert.Equal(firstSkip.ResponseJson, boundarySkip.ResponseJson);
        Assert.False(freshSkip.Replayed);

        var recoveryAt = Now.AddMinutes(3);
        var concurrentRecoveries = await Task.WhenAll(
            store.RecoverAsync(
                RecoveryCommand(
                    userId,
                    recoveryAt,
                    "training-legacy-recovery",
                    "training-legacy-recovery-one",
                    isLegacyOperation: true),
                CancellationToken.None),
            new PostgresTrainingStore(scope.Configuration).RecoverAsync(
                RecoveryCommand(
                    userId,
                    recoveryAt,
                    "training-legacy-recovery",
                    "training-legacy-recovery-two",
                    isLegacyOperation: true),
                CancellationToken.None));
        var firstRecovery = Assert.Single(concurrentRecoveries, result => !result.Replayed);
        var concurrentRecoveryReplay = Assert.Single(
            concurrentRecoveries,
            result => result.Replayed);
        Assert.Equal(firstRecovery.ResponseJson, concurrentRecoveryReplay.ResponseJson);
        var boundaryRecovery = await new PostgresTrainingStore(scope.Configuration).RecoverAsync(
            RecoveryCommand(
                userId,
                recoveryAt + TrainingOperationPolicy.LegacyReplayWindow,
                "training-legacy-recovery",
                "training-legacy-recovery-boundary",
                isLegacyOperation: true),
            CancellationToken.None);
        var freshRecovery = await new PostgresTrainingStore(scope.Configuration).RecoverAsync(
            RecoveryCommand(
                userId,
                recoveryAt + TrainingOperationPolicy.LegacyReplayWindow +
                    TimeSpan.FromMilliseconds(1),
                "training-legacy-recovery",
                "training-legacy-recovery-three",
                isLegacyOperation: true),
            CancellationToken.None);
        Assert.True(boundaryRecovery.Replayed);
        Assert.Equal(firstRecovery.ResponseJson, boundaryRecovery.ResponseJson);
        Assert.False(freshRecovery.Replayed);

        Assert.Equal(
            4,
            await scope.ScalarInt64Async(
                $"SELECT COUNT(*) FROM training_operations WHERE user_id = {userId} AND is_legacy_operation;"));
        Assert.Equal(
            4,
            await scope.ScalarInt64Async(
                $"SELECT COUNT(*) FROM training_operations WHERE user_id = {userId} AND replay_until IS NOT NULL;"));
        var projection = await new PostgresTrainingStore(scope.Configuration).GetProjectionAsync(
            userId,
            recoveryAt.AddMinutes(1),
            CancellationToken.None);
        Assert.Equal(2, Assert.Single(projection.Categories).RemainingCount);
        Assert.Equal(
            3,
            Assert.Single(projection.Stages, stage => stage.StageId == 401).ClearCount);
        Assert.Equal(
            1,
            ItemAmount(
                await scope.Assets.GetAssetsAsync(userId, CancellationToken.None),
                TrainingContentCatalog.RecoveryItemId));
    }

    [Fact]
    public async Task DummyZeroCountLifecycleRemainsFreeAcrossPostgresReload()
    {
        await using var scope = await PostgresScope.CreateAsync();
        var userId = await scope.CreatePlayerAsync("training-dummy");
        var store = new PostgresTrainingStore(scope.Configuration, scope.Assets);
        await TrainingStoreTests.AssertDummyLifecycleAsync(store, scope.Assets, userId,
            (at, key) => StartCommand(userId, "training-session", at, key, null),
            (at, key) => FinishCommand(userId, "training-session", at, key, key));
        Assert.Equal(3, await scope.ScalarInt64Async(
            $"SELECT used_count FROM player_training_daily_usage WHERE user_id={userId}"));
        var reloaded = new PostgresTrainingStore(scope.Configuration, scope.Assets);
        var projection = await reloaded.GetProjectionAsync(userId, Now.AddHours(3), CancellationToken.None);
        Assert.Equal(0, Assert.Single(projection.Categories).RemainingCount);
    }

    [Fact]
    public async Task DummyGuestValidatesPersistedSupportWithoutOwnershipCooldownOrRewardWrites()
    {
        await using var scope = await PostgresScope.CreateAsync();
        var borrower = await scope.CreatePlayerAsync("dummy-borrower");
        var owner = await scope.CreatePlayerAsync("dummy-owner");
        await ExecuteAsync(scope.ScopedConnectionString,
            $"INSERT INTO player_units(user_id,unit_id,unit_rank,level) VALUES({owner},101,1,30);" +
            $"INSERT INTO player_mercenary_supports(user_id,mercenary_id,unit_id,revision,updated_at) " +
            $"VALUES({owner},1,101,'{MercenarySupportPolicy.Revision}',now());");
        var auth = await scope.ScalarInt64Async(
            $"SELECT auth_id FROM player_mercenary_supports WHERE user_id={owner}");
        var positions = new JsonArray(new JsonObject
        {
            ["pos"] = 6, ["unit_id"] = 0, ["equipments"] = new JsonArray(),
            ["mercenary"] = new JsonObject
            {
                ["user_id"] = (int)owner, ["mercenary_id"] = 1, ["auth_id"] = (int)auth,
                ["mercenary_info"] = new JsonObject { ["unit_id"] = 101, ["level"] = 99999 }
            }
        });
        using var factory = new LostFlagFactory();
        var catalog = factory.Services.GetRequiredService<AlphaPlayableUnitCatalog>();
        var config = new ConfigurationBuilder().AddConfiguration(scope.Configuration)
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:Provider"] = "Postgres" }).Build();
        await TrainingDummyMercenaryPolicy.ValidateAsync(positions, borrower, config, catalog, CancellationToken.None);
        Assert.Equal(0, await scope.ScalarInt64Async($"SELECT count(*) FROM player_units WHERE user_id={borrower}"));
        Assert.Equal(30, await scope.ScalarInt64Async($"SELECT level FROM player_units WHERE user_id={owner} AND unit_id=101"));
        foreach (var table in new[] { "mercenary_battle_uses", "mercenary_gameplay_uses", "mercenary_expedition_uses" })
            Assert.Equal(0, await scope.ScalarInt64Async($"SELECT count(*) FROM {table}"));
        positions[0]!["mercenary"]!["auth_id"] = (int)auth + 1;
        var invalid = await Assert.ThrowsAsync<LostFlag.Server.Protocol.ProtocolException>(() =>
            TrainingDummyMercenaryPolicy.ValidateAsync(positions, borrower, config, catalog, CancellationToken.None));
        Assert.Equal("invalid_battle_start_mercenary", invalid.Code);
    }

    private static ContentReleaseSnapshot Snapshot(string releaseId) =>
        new(
            releaseId,
            "training-client",
            "training-master",
            "training-resource",
            "training-translation",
            MainlineReleaseCatalog.Revision,
            "training-activity",
            "training-gacha",
            "training-shop",
            "training-mission",
            RewardReleaseCatalog.Revision,
            TrainingReleaseCatalog.Revision);

    private static TrainingStartCommand StartCommand(
        long userId,
        string sessionId,
        DateTimeOffset startedAtUtc,
        string fingerprint,
        Guid? contentReleaseRevisionId) =>
        new(
            userId,
            sessionId,
            TrainingContentCatalog.CategoryId,
            401,
            [new TrainingDeckPosition(1, 101)],
            fingerprint,
            startedAtUtc,
            TrainingReleaseCatalog.Revision,
            RewardReleaseCatalog.Revision,
            contentReleaseRevisionId);

    private static TrainingFinishCommand FinishCommand(
        long userId,
        string sessionId,
        DateTimeOffset finishedAtUtc,
        string fingerprint,
        string operationId,
        int survivorCount = 4) =>
        new(
            userId,
            sessionId,
            fingerprint,
            operationId,
            IsVictory: true,
            ElapsedSeconds: 30,
            [
                new TrainingEnemyResult(1, 0),
                new TrainingEnemyResult(2, 0),
                new TrainingEnemyResult(3, 0)
            ],
            survivorCount,
            finishedAtUtc,
            SettlementResponse);

    private static TrainingSkipCommand SkipCommand(
        long userId,
        DateTimeOffset skippedAtUtc,
        string fingerprint,
        string operationId,
        Guid? contentReleaseRevisionId,
        bool isLegacyOperation = false) =>
        new(
            userId,
            401,
            SkipCount: 1,
            fingerprint,
            operationId,
            skippedAtUtc,
            TrainingReleaseCatalog.Revision,
            RewardReleaseCatalog.Revision,
            contentReleaseRevisionId,
            SettlementResponse,
            isLegacyOperation);

    private static TrainingRecoveryCommand RecoveryCommand(
        long userId,
        DateTimeOffset recoveredAtUtc,
        string fingerprint,
        string operationId,
        bool isLegacyOperation = false) =>
        new(
            userId,
            TrainingContentCatalog.CategoryId,
            UseCount: 1,
            fingerprint,
            operationId,
            recoveredAtUtc,
            outcome => new JsonObject
            {
                ["remaining_count"] = outcome.Status.RemainingCount.ToString(),
                ["recovery_item_count"] = ItemAmount(
                    outcome.AfterAssets,
                    TrainingContentCatalog.RecoveryItemId).ToString()
            }.ToJsonString(),
            isLegacyOperation);

    private static string SettlementResponse(TrainingSettlementOutcome outcome) =>
        new JsonObject
        {
            ["clear_count"] = outcome.AfterProgress.ClearCount.ToString(),
            ["remaining_count"] = outcome.Status.RemainingCount.ToString(),
            ["is_first_clear"] = outcome.IsFirstClear ? "1" : "0"
        }.ToJsonString();

    private static async Task SeedRecoveryItemsAsync(
        PostgresPlayerAssetStore assets,
        long userId,
        int amount)
    {
        var result = await assets.TransactAsync(
            new PlayerAssetTransactionCommand(
                userId,
                "training-recovery-seed",
                "training-recovery-seed",
                "training_test",
                1,
                [new PlayerAssetMutation(
                    FirstNormalStageSettlementPolicy.ItemAssortmentType,
                    TrainingContentCatalog.RecoveryItemId,
                    amount)],
                "{}",
                Now.AddMinutes(-2)),
            CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, result.Status);
    }

    private static long ItemAmount(PlayerAssetBalances assets, long itemId) =>
        assets.Items.SingleOrDefault(item => item.ItemId == itemId)?.Amount ?? 0;

    private sealed class PostgresScope : IAsyncDisposable
    {
        private PostgresScope(
            string schemaName,
            string schemaConnectionString,
            string scopedConnectionString,
            IConfiguration configuration,
            PostgresPlayerAssetStore assets,
            PostgresContentReleaseStore contentReleases)
        {
            this.schemaName = schemaName;
            this.schemaConnectionString = schemaConnectionString;
            ScopedConnectionString = scopedConnectionString;
            Configuration = configuration;
            Assets = assets;
            ContentReleases = contentReleases;
        }

        private readonly string schemaName;
        private readonly string schemaConnectionString;

        public string ScopedConnectionString { get; }

        public IConfiguration Configuration { get; }

        public PostgresPlayerAssetStore Assets { get; }

        public PostgresContentReleaseStore ContentReleases { get; }

        public static async Task<PostgresScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_training_{Guid.NewGuid():N}";
            await ExecuteAsync(schemaConnectionString, $"CREATE SCHEMA \"{schemaName}\";");
            try
            {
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
                await PostgresTestEnvironment.MigrateAsync(
                    configuration,
                    CancellationToken.None);
                var assets = new PostgresPlayerAssetStore(configuration);
                var releases = new PostgresContentReleaseStore(configuration);
                await assets.InitializeAsync(CancellationToken.None);
                await releases.InitializeAsync(CancellationToken.None);
                await new PostgresTrainingStore(configuration, assets)
                    .InitializeAsync(CancellationToken.None);
                return new PostgresScope(
                    schemaName,
                    schemaConnectionString,
                    connectionString,
                    configuration,
                    assets,
                    releases);
            }
            catch
            {
                await ExecuteAsync(
                    schemaConnectionString,
                    $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;");
                throw;
            }
        }

        public async Task<long> CreatePlayerAsync(string identity)
        {
            const string sql =
                """
                INSERT INTO players
                    (device_uuid, alias_id, user_name, crypto_key, access_token,
                     session_id, is_created)
                VALUES
                    (@identity, @identity, 'Training Player', 'training-key',
                     'training-token', 'training-session', TRUE)
                RETURNING user_id;
                """;
            await using var connection = new NpgsqlConnection(ScopedConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("identity", identity);
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }

        public async Task<long> ScalarInt64Async(string sql)
        {
            await using var connection = new NpgsqlConnection(ScopedConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }

        public async Task<string> ScalarTextAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(ScopedConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            return Convert.ToString(await command.ExecuteScalarAsync())
                ?? throw new InvalidOperationException("Expected a scalar text value.");
        }

        public async ValueTask DisposeAsync()
        {
            await ExecuteAsync(
                schemaConnectionString,
                $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;");
        }
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
